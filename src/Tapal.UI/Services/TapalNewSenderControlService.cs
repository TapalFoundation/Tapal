// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

namespace Tapal.App.Services;

public enum NewSenderScreeningMode
{
    BeforeInbox = 0,
    InsideInbox = 1
}

public enum NewSenderDecisionAction
{
    Accept = 0,
    ProtectVip = 1,
    Defer = 2,
    BlockSender = 3,
    BlockDomain = 4,
    MarkCurrentSpam = 5,
    PreviewFutureRule = 6
}

public enum NewSenderDispositionStatus
{
    PendingReview = 0,
    Accepted = 1,
    ProtectedVip = 2,
    Deferred = 3,
    BlockedSender = 4,
    BlockedDomain = 5
}

public sealed record NewSenderConsequencePreview(
    string AccountId,
    string SenderAddress,
    string SenderDomain,
    NewSenderDecisionAction Action,
    string ThisMessageConsequence,
    string ExistingMessagesConsequence,
    string FutureMailConsequence,
    string DataSourceDisclosure,
    bool RequiresExplicitProviderConfirmation);

public sealed record ManagedNewSenderRecord(
    string RecordKey,
    string AccountId,
    string SenderAddress,
    string SenderDomain,
    NewSenderDispositionStatus Status,
    NewSenderScreeningMode ScreeningMode,
    bool HasProtectedFutureRulePreview,
    DateTimeOffset UpdatedAtUtc,
    string Notes);

/// <summary>
/// Implements CMP-003 local New Sender control center (canonical plan section 10.4):
/// per-account before/inside-inbox screening, explicit separation of This message / Existing
/// messages / Future mail consequences, searchable deferred/blocked directory, unblock/recovery,
/// using only encrypted local sender history and explicitly granted contacts.
/// </summary>
public sealed class TapalNewSenderControlService
{
    public const string LocalHistoryOnlyDisclosure =
        "Evaluated from encrypted local sender history and explicitly granted provider contacts only.";

    private readonly Dictionary<string, NewSenderScreeningMode> screeningModesByAccount =
        new(StringComparer.Ordinal);

    private readonly Dictionary<string, ManagedNewSenderRecord> recordsByKey =
        new(StringComparer.OrdinalIgnoreCase);

    public NewSenderScreeningMode GetAccountScreeningMode(string accountId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        return screeningModesByAccount.TryGetValue(accountId.Trim(), out var mode)
            ? mode
            : NewSenderScreeningMode.BeforeInbox;
    }

    public NewSenderScreeningMode SetAccountScreeningMode(string accountId, NewSenderScreeningMode mode)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        var normalized = accountId.Trim();
        screeningModesByAccount[normalized] = mode;
        return mode;
    }

    public NewSenderConsequencePreview BuildConsequencePreview(
        string accountId,
        string senderAddress,
        NewSenderDecisionAction action,
        bool allowProviderContactsLookup = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        var normalizedEmail = SenderPreferenceService.NormalizeEmail(senderAddress);
        if (string.IsNullOrWhiteSpace(normalizedEmail) || !normalizedEmail.Contains('@', StringComparison.Ordinal))
        {
            throw new ArgumentException("A valid sender email address is required.", nameof(senderAddress));
        }

        var domain = normalizedEmail[(normalizedEmail.IndexOf('@') + 1)..];
        var disclosure = allowProviderContactsLookup
            ? LocalHistoryOnlyDisclosure + " Granted contacts checked read-only."
            : "Evaluated from encrypted local sender history only; ungranted provider contacts were not queried.";

        return action switch
        {
            NewSenderDecisionAction.Accept => new(
                accountId.Trim(), normalizedEmail, domain, action,
                "Moves this message to Inbox.",
                "Existing messages from this sender remain unchanged unless moved separately.",
                "Future messages from this sender enter Inbox directly under normal rules.",
                disclosure, RequiresExplicitProviderConfirmation: false),
            NewSenderDecisionAction.ProtectVip => new(
                accountId.Trim(), normalizedEmail, domain, action,
                "Allows this message and marks the sender as protected VIP locally.",
                "Existing messages gain VIP priority visibility locally.",
                "Future mail bypasses unknown-sender deferral while honoring quiet hours unless opted in.",
                disclosure, RequiresExplicitProviderConfirmation: false),
            NewSenderDecisionAction.Defer => new(
                accountId.Trim(), normalizedEmail, domain, action,
                "Holds this message in Screened / Deferred without deleting or notifying.",
                "Existing messages stay where they were already filed.",
                "Future messages from this sender remain held for calm batch review.",
                disclosure, RequiresExplicitProviderConfirmation: false),
            NewSenderDecisionAction.BlockSender => new(
                accountId.Trim(), normalizedEmail, domain, action,
                "Removes this message from primary Inbox view locally.",
                "Existing messages stay recoverable from Blocked/History unless explicitly moved.",
                $"Blocks future deliveries from {normalizedEmail} according to local policy or confirmed provider rule.",
                disclosure, RequiresExplicitProviderConfirmation: true),
            NewSenderDecisionAction.BlockDomain => new(
                accountId.Trim(), normalizedEmail, domain, action,
                $"Removes this message from primary view for @{domain}.",
                $"Existing messages from @{domain} stay recoverable until reviewed.",
                $"Blocks future deliveries from any address at @{domain} after confirmation.",
                disclosure, RequiresExplicitProviderConfirmation: true),
            NewSenderDecisionAction.MarkCurrentSpam => new(
                accountId.Trim(), normalizedEmail, domain, action,
                "Marks only this current message for spam review.",
                "Does not sweep existing messages automatically.",
                "Does not block future mail from this sender or domain unless separately chosen.",
                disclosure, RequiresExplicitProviderConfirmation: true),
            NewSenderDecisionAction.PreviewFutureRule => new(
                accountId.Trim(), normalizedEmail, domain, action,
                "Makes zero change to this message while previewing.",
                "Makes zero change to existing messages.",
                $"Prepares an editable future rule preview for {normalizedEmail}; requires explicit save before taking effect.",
                disclosure, RequiresExplicitProviderConfirmation: false),
            _ => throw new ArgumentOutOfRangeException(nameof(action))
        };
    }

    public ManagedNewSenderRecord ApplyDecision(
        string accountId,
        string senderAddress,
        NewSenderDecisionAction action,
        DateTimeOffset nowUtc)
    {
        var preview = BuildConsequencePreview(accountId, senderAddress, action);
        var key = BuildKey(preview.AccountId, preview.SenderAddress);
        var mode = GetAccountScreeningMode(preview.AccountId);

        var nextStatus = action switch
        {
            NewSenderDecisionAction.Accept => NewSenderDispositionStatus.Accepted,
            NewSenderDecisionAction.ProtectVip => NewSenderDispositionStatus.ProtectedVip,
            NewSenderDecisionAction.Defer => NewSenderDispositionStatus.Deferred,
            NewSenderDecisionAction.BlockSender => NewSenderDispositionStatus.BlockedSender,
            NewSenderDecisionAction.BlockDomain => NewSenderDispositionStatus.BlockedDomain,
            NewSenderDecisionAction.MarkCurrentSpam => recordsByKey.TryGetValue(key, out var cur) ? cur.Status : NewSenderDispositionStatus.PendingReview,
            NewSenderDecisionAction.PreviewFutureRule => recordsByKey.TryGetValue(key, out var prev) ? prev.Status : NewSenderDispositionStatus.PendingReview,
            _ => NewSenderDispositionStatus.PendingReview
        };

        var record = new ManagedNewSenderRecord(
            key,
            preview.AccountId,
            preview.SenderAddress,
            preview.SenderDomain,
            nextStatus,
            mode,
            HasProtectedFutureRulePreview: action == NewSenderDecisionAction.PreviewFutureRule,
            nowUtc,
            $"{preview.ThisMessageConsequence} {preview.FutureMailConsequence}");

        recordsByKey[key] = record;
        return record;
    }

    public IReadOnlyList<ManagedNewSenderRecord> SearchManagedSenders(
        string? query = null,
        bool includeOnlyDeferredOrBlocked = true)
    {
        var q = query?.Trim() ?? string.Empty;
        return recordsByKey.Values
            .Where(r => !includeOnlyDeferredOrBlocked || r.Status is NewSenderDispositionStatus.Deferred
                or NewSenderDispositionStatus.BlockedSender
                or NewSenderDispositionStatus.BlockedDomain)
            .Where(r => string.IsNullOrEmpty(q) ||
                        r.SenderAddress.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                        r.SenderDomain.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                        r.AccountId.Contains(q, StringComparison.OrdinalIgnoreCase))
            .OrderBy(r => r.SenderAddress, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public ManagedNewSenderRecord? UnblockOrRecoverSender(
        string accountId,
        string senderAddress,
        DateTimeOffset nowUtc)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        var normalized = SenderPreferenceService.NormalizeEmail(senderAddress);
        var key = BuildKey(accountId.Trim(), normalized);
        if (!recordsByKey.TryGetValue(key, out var existing))
        {
            return null;
        }

        var recovered = existing with
        {
            Status = NewSenderDispositionStatus.Accepted,
            UpdatedAtUtc = nowUtc,
            Notes = "Recovered by user from deferred/blocked New Sender directory; prior blocked history cleared locally."
        };
        recordsByKey[key] = recovered;
        return recovered;
    }

    private static string BuildKey(string accountId, string senderEmail) =>
        $"{accountId}::{senderEmail}";
}
