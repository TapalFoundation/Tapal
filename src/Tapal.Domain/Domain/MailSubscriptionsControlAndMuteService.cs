// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Collections.Immutable;
using System.Net;
using Tapal.Core.Contracts;

namespace Tapal.Core.Domain;

public enum MailSubscriptionLensState
{
    Active = 0,
    Unsubscribed = 1,
    Blocked = 2,
    Muted = 3,
    NeedsReview = 4
}

public enum MailIntakeClassificationKind
{
    AuthenticNewArrival = 1,
    HistoricalBackfill = 2,
    LocalImport = 3
}

public enum ManualWebUnsubscribeOutcomeKind
{
    Requested = 0,
    Opened = 1,
    Confirmed = 2,
    Cancelled = 3,
    Failed = 4
}

public sealed record MailSubscriptionAccountOverviewItem(
    string AccountId,
    string VerifiedListId,
    string SenderDisplay,
    MailSubscriptionLensState State,
    int MessageCount,
    int ReadCount,
    int DaysSinceLastMessage,
    bool HasVerifiedListId);

public sealed record AccountListOperationalMutePolicy(
    string AccountId,
    string NormalizedListId,
    long Revision,
    bool SuppressNotifications,
    bool ReducePrimaryInboxVisibility,
    bool ConfiguredOwnerActive);

public sealed record OperationalMuteUpdateResult(
    bool Succeeded,
    string StatusLabel,
    AccountListOperationalMutePolicy? Policy,
    string? RefusalCode);

public sealed record CurrentActionsPredecessorVerdict(
    bool Admitted,
    MailSubscriptionCurrentActions EffectiveActions,
    string? RefusalCode);

public sealed record ValidatedReadMoveOutcomeNotification(
    bool EligibleToNotify,
    string AccountId,
    int MovedCount,
    int MarkedReadCount,
    bool AckUncertainHeld,
    string SummaryText);

public sealed record ManualWebUnsubscribeCandidate(
    string AccountId,
    string MessageId,
    string AccountIncarnationId,
    string CapturedMessageIncarnationId,
    string DestinationUri,
    string SenderDomain);

public sealed record ManualWebUnsubscribeEvaluation(
    bool AdmittedToOpen,
    string? NormalizedHttpsUri,
    string SenderRiskSummary,
    string ExternalSiteWarning,
    string? RefusalCode);

public sealed record NarrowWorkerFirstErrorOutcome<T>(
    bool Succeeded,
    T? Value,
    Exception? FirstError,
    bool CancelledByCaller);

/// <summary>
/// Pure-software Mail Subscriptions Control Center (<c>CMP-004</c>) domain service:
/// read-only per-account overview projection, account+List-ID operational mute CAS state,
/// closed-122 Read-before-Move predecessor ordering, authentic live-arrival gating,
/// L2 manual-web HTTPS witness verification, and narrow worker-read FIRST-error preservation.
/// </summary>
public sealed class MailSubscriptionsControlAndMuteService
{
    private readonly object _gate = new();
    private readonly Dictionary<(string AccountId, string ListId), AccountListOperationalMutePolicy> _mutePolicies = new();
    private readonly Dictionary<(string AccountId, string MessageId), ManualWebUnsubscribeOutcomeKind> _manualWebStates = new();

    public IReadOnlyList<MailSubscriptionAccountOverviewItem> FilterLensItems(
        IEnumerable<MailSubscriptionAccountOverviewItem> items,
        MailSubscriptionLensState? requiredState = null,
        string? accountIdFilter = null)
    {
        ArgumentNullException.ThrowIfNull(items);

        return items
            .Where(item =>
                item.HasVerifiedListId &&
                !string.IsNullOrWhiteSpace(item.AccountId) &&
                !string.IsNullOrWhiteSpace(item.VerifiedListId) &&
                (requiredState is null || item.State == requiredState.Value) &&
                (string.IsNullOrWhiteSpace(accountIdFilter) ||
                 string.Equals(item.AccountId, accountIdFilter.Trim(), StringComparison.Ordinal)))
            .OrderByDescending(i => i.MessageCount)
            .ThenBy(i => i.VerifiedListId, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public bool AdmitAuthenticNewArrivalRouting(
        MailIntakeClassificationKind intakeKind,
        bool hasVerifiedListId,
        bool accountLiveRoutingEnabled) =>
        intakeKind == MailIntakeClassificationKind.AuthenticNewArrival &&
        hasVerifiedListId &&
        accountLiveRoutingEnabled;

    public OperationalMuteUpdateResult ApplyAccountListOperationalMute(
        string accountId,
        string verifiedListId,
        long expectedRevision,
        bool suppressNotifications,
        bool reducePrimaryInboxVisibility,
        bool configuredOwnerActive)
    {
        if (string.IsNullOrWhiteSpace(accountId) || string.IsNullOrWhiteSpace(verifiedListId))
            return new(false, "Invalid", null, "missing_account_or_list_identity");

        var normAccount = accountId.Trim();
        var normList = verifiedListId.Trim().ToLowerInvariant();
        var key = (normAccount, normList);

        lock (_gate)
        {
            _mutePolicies.TryGetValue(key, out var current);
            var currentRev = current?.Revision ?? 0L;
            if (expectedRevision != currentRev)
                return new(false, current?.ConfiguredOwnerActive == true ? "Active" : "NeedsSettings", current, "revision_cas_conflict");

            var updated = new AccountListOperationalMutePolicy(
                AccountId: normAccount,
                NormalizedListId: normList,
                Revision: checked(currentRev + 1L),
                SuppressNotifications: suppressNotifications,
                ReducePrimaryInboxVisibility: reducePrimaryInboxVisibility,
                ConfiguredOwnerActive: configuredOwnerActive);
            _mutePolicies[key] = updated;

            var status = configuredOwnerActive ? "Active" : "NeedsSettings";
            return new(true, status, updated, null);
        }
    }

    public IReadOnlyList<AccountListOperationalMutePolicy> GetDiscoverableMutedPolicies(string accountId)
    {
        if (string.IsNullOrWhiteSpace(accountId))
            return Array.Empty<AccountListOperationalMutePolicy>();

        lock (_gate)
        {
            return _mutePolicies.Values
                .Where(p => string.Equals(p.AccountId, accountId.Trim(), StringComparison.Ordinal) &&
                            (p.SuppressNotifications || p.ReducePrimaryInboxVisibility))
                .OrderBy(p => p.NormalizedListId, StringComparer.Ordinal)
                .ToArray();
        }
    }

    public CurrentActionsPredecessorVerdict ValidateCurrentActionsOrder(
        MailSubscriptionCurrentActions requestedActions,
        bool readCommittedBeforeMove,
        bool accountHasRemovalReadDebt,
        bool coldRestartUnconfirmedRow)
    {
        if (coldRestartUnconfirmedRow)
            return new(false, MailSubscriptionCurrentActions.None, "cold_restart_unconfirmed_row_held");
        if (accountHasRemovalReadDebt)
            return new(false, MailSubscriptionCurrentActions.None, "account_removal_read_debt_held");

        if (requestedActions.HasFlag(MailSubscriptionCurrentActions.Move) &&
            requestedActions.HasFlag(MailSubscriptionCurrentActions.MarkRead) &&
            !readCommittedBeforeMove)
        {
            return new(false, MailSubscriptionCurrentActions.MarkRead, "mark_read_predecessor_required_before_move");
        }

        return new(true, requestedActions, null);
    }

    public ValidatedReadMoveOutcomeNotification BuildReadMoveOutcomeNotification(
        string accountId,
        int movedCount,
        int markedReadCount,
        bool rowAccountScopeValidated,
        bool ackUncertainHeld)
    {
        if (string.IsNullOrWhiteSpace(accountId) || !rowAccountScopeValidated || (movedCount <= 0 && markedReadCount <= 0))
            return new(false, accountId ?? string.Empty, 0, 0, ackUncertainHeld, string.Empty);

        var summary = ackUncertainHeld
            ? $"Updated {markedReadCount} read / {movedCount} moved (acknowledgement uncertainty retained)."
            : $"Marked {markedReadCount} read and moved {movedCount} messages.";

        return new(true, accountId.Trim(), movedCount, markedReadCount, ackUncertainHeld, summary);
    }

    public ManualWebUnsubscribeEvaluation EvaluateManualWebUnsubscribe(
        ManualWebUnsubscribeCandidate candidate,
        string currentAccountIncarnationId)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        if (string.IsNullOrWhiteSpace(candidate.AccountId) ||
            string.IsNullOrWhiteSpace(candidate.MessageId) ||
            string.IsNullOrWhiteSpace(candidate.AccountIncarnationId) ||
            !string.Equals(candidate.AccountIncarnationId, currentAccountIncarnationId, StringComparison.Ordinal) ||
            !string.Equals(candidate.CapturedMessageIncarnationId, currentAccountIncarnationId, StringComparison.Ordinal))
        {
            return new(false, null, "Unverified incarnation", "Cannot open external link without matching current account/message incarnation.", "incarnation_mismatch");
        }

        if (!Uri.TryCreate(candidate.DestinationUri?.Trim(), UriKind.Absolute, out var uri) ||
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            !string.IsNullOrEmpty(uri.UserInfo) ||
            IsUnsafeLocalHost(uri))
        {
            return new(false, null, "Blocked destination", "Only public HTTPS destinations without userinfo are permitted for manual-web unsubscribe.", "unsafe_unsubscribe_destination");
        }

        var warning = $"Tapal will open {uri.Host} in your browser without scraping or auto-submitting forms.";
        var risk = $"Sender domain: {candidate.SenderDomain}. Verify the destination domain matches before confirming.";
        return new(true, uri.AbsoluteUri, risk, warning, null);
    }

    public ManualWebUnsubscribeOutcomeKind RecordManualWebOutcome(
        string accountId,
        string messageId,
        ManualWebUnsubscribeOutcomeKind nextOutcome)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
        if (!Enum.IsDefined(nextOutcome))
            throw new ArgumentOutOfRangeException(nameof(nextOutcome));

        lock (_gate)
        {
            // Preserve Opened distinct from Confirmed/Cancelled/Failed.
            _manualWebStates[(accountId.Trim(), messageId.Trim())] = nextOutcome;
            return nextOutcome;
        }
    }

    public ManualWebUnsubscribeOutcomeKind GetManualWebOutcome(string accountId, string messageId)
    {
        lock (_gate)
        {
            return _manualWebStates.TryGetValue((accountId, messageId), out var state)
                ? state
                : ManualWebUnsubscribeOutcomeKind.Requested;
        }
    }

    /// <summary>
    /// Runs a narrow worker-read body without a swallowing outer catch so unexpected,
    /// foreign-token, or pre-entry faults surface as FIRST error while cooperative cancellation
    /// of the worker's linked token is tracked distinctly.
    /// </summary>
    public async Task<NarrowWorkerFirstErrorOutcome<T>> ExecuteNarrowWorkerReadPreservingFirstErrorAsync<T>(
        Func<CancellationToken, Task<T>> workerRead,
        CancellationToken callerToken)
    {
        ArgumentNullException.ThrowIfNull(workerRead);

        Exception? firstError = null;
        var cancelledByCaller = false;
        try
        {
            var value = await workerRead(callerToken).ConfigureAwait(false);
            return new(true, value, null, false);
        }
        catch (OperationCanceledException oce) when (callerToken.IsCancellationRequested && oce.CancellationToken == callerToken)
        {
            firstError = oce;
            cancelledByCaller = true;
            return new(false, default, firstError, cancelledByCaller);
        }
        catch (Exception ex)
        {
            firstError = ex;
            return new(false, default, firstError, false);
        }
    }

    private static bool IsUnsafeLocalHost(Uri uri)
    {
        var host = uri.DnsSafeHost.TrimEnd('.').ToLowerInvariant();
        if (string.IsNullOrEmpty(host) || host is "localhost" || host.EndsWith(".localhost", StringComparison.Ordinal) || host.EndsWith(".internal", StringComparison.Ordinal))
            return true;
        if (IPAddress.TryParse(host, out var ip))
        {
            if (ip.IsIPv4MappedToIPv6)
                ip = ip.MapToIPv4();
            if (IPAddress.IsLoopback(ip))
                return true;
            if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
            {
                var b = ip.GetAddressBytes();
                return b[0] == 10 || b[0] == 0 || (b[0] == 172 && b[1] >= 16 && b[1] <= 31) ||
                       (b[0] == 192 && b[1] == 168) || (b[0] == 169 && b[1] == 254);
            }
        }
        return false;
    }
}
