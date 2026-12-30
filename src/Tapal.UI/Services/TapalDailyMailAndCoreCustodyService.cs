// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using Tapal.Core.Contracts;
using Tapal.Platform;

namespace Tapal.App.Services;

public sealed record AllMailVisibilityDraftState(
    bool IncludeSent,
    bool IncludeDrafts,
    bool IncludeSpam,
    bool IncludeTrash,
    string ScopePreviewLabel,
    int ActivePageIndex,
    string PolicyCohortToken,
    IReadOnlyList<string> PreservedSelectedMessageIds);

public sealed record UndoSendCaptureReceipt(
    string SendOperationId,
    string AccountId,
    int HoldWindowSeconds,
    bool IsLocalPreDispatchOnly,
    string DisclosureText);

public sealed record ReminderAttemptSettlementReceipt(
    string AttemptId,
    string AccountId,
    string ItemId,
    long Generation,
    bool PreflightReverified,
    bool SuppressedDuplicateAlert,
    string OutcomeState);

public sealed record SelectedEmlQueryTracker(
    string QueryFingerprint,
    string DisplayedRowsRevision,
    long CohortEpoch);

/// <summary>
/// Pure-software Daily Mail &amp; Core Custody service (<c>L1029, L1400..L1409, L1450,
/// L2023, L2025, L2085, L2734..L2753, L2779..L2781, L3011..L3022</c>):
/// All Mail staged visibility preview/reset preserving page &amp; bulk selection cohorts,
/// Undo Send bounded window capture + file repair coordination, strict headless StatusText
/// actor coordination, Rules continuity enrollment admission, Reminder AttemptId settlement,
/// and semantic query-change EML invalidation.
/// </summary>
public sealed class TapalDailyMailAndCoreCustodyService
{
    private readonly object _gate = new();
    private readonly Dictionary<string, ReminderAttemptSettlementReceipt> _reminderSettlements = new(StringComparer.Ordinal);
    private SelectedEmlQueryTracker? _currentEmlQuery;
    private long _statusOperationToken;
    private string _statusText = "Ready";

    public string CurrentStatusText
    {
        get
        {
            lock (_gate)
                return _statusText;
        }
    }

    public AllMailVisibilityDraftState CreateStagedAllMailVisibility(
        bool includeSent,
        bool includeDrafts,
        bool includeSpam,
        bool includeTrash,
        int activePageIndex,
        string policyCohortToken,
        IEnumerable<string> preservedSelectedIds)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(policyCohortToken);
        var selected = (preservedSelectedIds ?? Array.Empty<string>())
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        var scopeParts = new List<string> { "Inbox" };
        if (includeSent) scopeParts.Add("Sent");
        if (includeDrafts) scopeParts.Add("Drafts");
        if (includeSpam) scopeParts.Add("Spam");
        if (includeTrash) scopeParts.Add("Trash");

        return new AllMailVisibilityDraftState(
            IncludeSent: includeSent,
            IncludeDrafts: includeDrafts,
            IncludeSpam: includeSpam,
            IncludeTrash: includeTrash,
            ScopePreviewLabel: $"All Mail ({string.Join(" + ", scopeParts)})",
            ActivePageIndex: Math.Max(0, activePageIndex),
            PolicyCohortToken: policyCohortToken.Trim(),
            PreservedSelectedMessageIds: Array.AsReadOnly(selected));
    }

    public AllMailVisibilityDraftState ApplyAllMailVisibilityPreservingCohort(
        AllMailVisibilityDraftState current,
        bool includeSent,
        bool includeDrafts,
        bool includeSpam,
        bool includeTrash)
    {
        ArgumentNullException.ThrowIfNull(current);
        return CreateStagedAllMailVisibility(
            includeSent,
            includeDrafts,
            includeSpam,
            includeTrash,
            current.ActivePageIndex,
            current.PolicyCohortToken,
            current.PreservedSelectedMessageIds);
    }

    public AllMailVisibilityDraftState ResetAllMailVisibilityToDefaults(AllMailVisibilityDraftState current)
    {
        ArgumentNullException.ThrowIfNull(current);
        return CreateStagedAllMailVisibility(
            includeSent: false,
            includeDrafts: false,
            includeSpam: false,
            includeTrash: false,
            current.ActivePageIndex,
            current.PolicyCohortToken,
            current.PreservedSelectedMessageIds);
    }

    public async Task<UndoSendCaptureReceipt> CaptureImmutableUndoSendWindowAsync(
        UndoSendWindowPreferenceService preferenceService,
        string accountId,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(preferenceService);
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);

        var prefs = await preferenceService.LoadAsync(ct).ConfigureAwait(false);
        var seconds = UndoSendWindowPreferenceService.IsAllowed(prefs.Seconds)
            ? prefs.Seconds
            : UndoSendWindowPreferenceService.DefaultSeconds;

        return new UndoSendCaptureReceipt(
            SendOperationId: Guid.NewGuid().ToString("N"),
            AccountId: accountId.Trim(),
            HoldWindowSeconds: seconds,
            IsLocalPreDispatchOnly: true,
            DisclosureText: $"Held locally for {seconds}s before provider dispatch; cannot recall after provider send.");
    }

    /// <summary>
    /// Enforces actor-bound V2 operation-scoped StatusText updates using <see cref="StatusPresentationHeadlessActor"/>
    /// and rejects un-enrolled off-actor mutations when strict mode is enabled (<c>L1029</c>, <c>L1450</c>).
    /// </summary>
    public async Task<long> PublishStatusOnHeadlessActorAsync(
        StatusPresentationHeadlessActor actor,
        string newStatusText,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(actor);
        ArgumentException.ThrowIfNullOrWhiteSpace(newStatusText);

        var token = Interlocked.Increment(ref _statusOperationToken);
        var submission = actor.TrySubmitNormal(() =>
        {
            if (!actor.Binding.IsCurrentActor)
                throw new InvalidOperationException("Strict StatusText mutation attempted off the owning actor thread.");

            lock (_gate)
            {
                if (token >= _statusOperationToken)
                    _statusText = newStatusText.Trim();
            }
        }, ct);

        if (submission.Admission != StatusActorAdmission.Accepted || submission.Receipt is null)
            throw new InvalidOperationException($"Status actor refused update: {submission.Admission}.");

        var outcome = await submission.Receipt.Settlement.ConfigureAwait(false);
        if (outcome != StatusActorTurnOutcome.Completed)
            throw new InvalidOperationException($"Status actor turn did not complete: {outcome}.");

        return token;
    }

    public bool TryAdmitRuleContinuityEnrollment(
        RuleContinuityAnchorData anchor,
        long observedJournalFloor,
        out string? refusalCode)
    {
        ArgumentNullException.ThrowIfNull(anchor);
        if (anchor.Sequence < 0 || anchor.JournalHeadFloor < observedJournalFloor)
        {
            refusalCode = "regressing_journal_floor_refused";
            return false;
        }
        if (anchor.Stage == RuleContinuityAnchorStage.EnrollmentPending && anchor.Original is not null)
        {
            refusalCode = "pending_enrollment_cannot_carry_original";
            return false;
        }
        if (string.IsNullOrWhiteSpace(anchor.AuthorityGeneration))
        {
            refusalCode = "absent_authority_generation";
            return false;
        }

        refusalCode = null;
        return true;
    }

    public ReminderAttemptSettlementReceipt SettleReminderAttempt(
        string attemptId,
        string accountId,
        string itemId,
        long expectedGeneration,
        long observedGeneration,
        bool preflightStillDue)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(attemptId);
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        ArgumentException.ThrowIfNullOrWhiteSpace(itemId);

        var key = $"{accountId.Trim()}:{itemId.Trim()}:{expectedGeneration}";
        lock (_gate)
        {
            if (_reminderSettlements.TryGetValue(key, out var existing) &&
                existing.OutcomeState is "Settled" or "SuppressedDuplicate")
            {
                return existing with { SuppressedDuplicateAlert = true, OutcomeState = "SuppressedDuplicate" };
            }

            var preflightOk = preflightStillDue && expectedGeneration == observedGeneration;
            var outcome = preflightOk ? "Settled" : "HeldBeforeNativeAlert";
            var receipt = new ReminderAttemptSettlementReceipt(
                AttemptId: attemptId.Trim(),
                AccountId: accountId.Trim(),
                ItemId: itemId.Trim(),
                Generation: expectedGeneration,
                PreflightReverified: preflightOk,
                SuppressedDuplicateAlert: false,
                OutcomeState: outcome);
            _reminderSettlements[key] = receipt;
            return receipt;
        }
    }

    public (SelectedEmlQueryTracker Tracker, bool InvalidatedPrevious) AdvanceSelectedEmlQuery(
        string queryFingerprint,
        string displayedRowsRevision)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(queryFingerprint);
        ArgumentException.ThrowIfNullOrWhiteSpace(displayedRowsRevision);

        lock (_gate)
        {
            var prev = _currentEmlQuery;
            var changed = prev is null ||
                          !string.Equals(prev.QueryFingerprint, queryFingerprint.Trim(), StringComparison.Ordinal) ||
                          !string.Equals(prev.DisplayedRowsRevision, displayedRowsRevision.Trim(), StringComparison.Ordinal);

            var nextEpoch = checked((prev?.CohortEpoch ?? 0L) + 1L);
            var next = new SelectedEmlQueryTracker(queryFingerprint.Trim(), displayedRowsRevision.Trim(), nextEpoch);
            _currentEmlQuery = next;
            return (next, prev is not null && changed);
        }
    }

    public IReadOnlyList<string> GetRightRailOrderedVisibleModuleIds(RightRailModulePreferenceDocument doc)
    {
        var normalized = RightRailModulePreferenceService.Normalize(doc);
        var hidden = new HashSet<string>(normalized.HiddenModuleIds, StringComparer.Ordinal);
        return normalized.ModuleOrder
            .Where(id => !hidden.Contains(id) &&
                         RightRailModuleCatalog.All.Any(m => string.Equals(m.Id, id, StringComparison.Ordinal)))
            .ToArray();
    }
}
