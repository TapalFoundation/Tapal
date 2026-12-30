// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System;

namespace Tapal.App.Services;

public sealed record CompositeTransitionWitness(
    long TransitionGeneration,
    string AccountId,
    string FolderId,
    string InboxMode,
    string SearchText,
    string SourceFilter,
    long SearchFieldIntentRevision,
    long ViewGeneration,
    bool HasReturnPending);

public sealed record CompositeTransitionAdmissionVerdict(
    bool IsAdmitted,
    bool AdvancedOwnedStoreOnly,
    bool SupersededByEqualOrAbaChoice,
    string? RefusalReason);

public sealed record ModeReceiptSettlementVerdict(
    bool IsSettled,
    bool EnteredInsideSynchronousCallback,
    bool HoldPreviousPresentationUntilFreshCommit,
    long? CommittedOrdinal,
    bool EffectUnconfirmed,
    string? RefusalReason);

/// <summary>
/// Owns C1 composite control/query transition witnesses (<c>L3270</c>) and C4 All Mail Return /
/// Save-Reset synchronous-callback and durable-commit receipt settlement (<c>L3275</c>).
/// </summary>
public sealed class TapalSearchAndReturnTransitionCustodyService
{
    public const int MaxModeAccountSaveKeys = 1024;

    public CompositeTransitionWitness CapturePreStartingWitness(
        long transitionGeneration,
        string accountId,
        string folderId,
        string inboxMode,
        string searchText,
        string sourceFilter,
        long searchFieldIntentRevision,
        long viewGeneration,
        bool hasReturnPending) =>
        new(
            transitionGeneration,
            accountId ?? string.Empty,
            folderId ?? string.Empty,
            inboxMode ?? string.Empty,
            searchText ?? string.Empty,
            sourceFilter ?? string.Empty,
            searchFieldIntentRevision,
            viewGeneration,
            hasReturnPending);

    public CompositeTransitionAdmissionVerdict EvaluateCompositeTransitionContinuation(
        CompositeTransitionWitness captured,
        CompositeTransitionWitness current,
        bool ownedAdvanceOnly,
        bool hostIsReady)
    {
        ArgumentNullException.ThrowIfNull(captured);
        ArgumentNullException.ThrowIfNull(current);

        if (!hostIsReady || !ownedAdvanceOnly)
        {
            return new(false, ownedAdvanceOnly, false, "unowned_or_unready_transition_host");
        }

        if (captured.TransitionGeneration != current.TransitionGeneration ||
            captured.ViewGeneration != current.ViewGeneration ||
            captured.SearchFieldIntentRevision != current.SearchFieldIntentRevision)
        {
            return new(false, true, true, "superseded_control_or_field_intent_generation");
        }

        if (!string.Equals(captured.AccountId, current.AccountId, StringComparison.Ordinal) ||
            !string.Equals(captured.FolderId, current.FolderId, StringComparison.Ordinal) ||
            !string.Equals(captured.InboxMode, current.InboxMode, StringComparison.Ordinal) ||
            !string.Equals(captured.SourceFilter, current.SourceFilter, StringComparison.Ordinal))
        {
            return new(false, true, true, "superseded_navigation_or_mode_selection");
        }

        return new(true, true, false, null);
    }

    public ModeReceiptSettlementVerdict AdmitSaveOrResetRequest(
        bool insideSynchronousStartingOrNotifyCallback,
        bool hasValidHostOrUnboundPublisher,
        bool coreReachedPreparedStartBarrier,
        long pendingAccountKeysCount)
    {
        if (insideSynchronousStartingOrNotifyCallback)
        {
            return new(
                IsSettled: false,
                EnteredInsideSynchronousCallback: true,
                HoldPreviousPresentationUntilFreshCommit: true,
                CommittedOrdinal: null,
                EffectUnconfirmed: false,
                RefusalReason: "synchronous_callback_extent_refused_before_ticket");
        }

        if (!hasValidHostOrUnboundPublisher || !coreReachedPreparedStartBarrier)
        {
            return new(false, false, true, null, false, "missing_host_or_unprepared_start_barrier");
        }

        if (pendingAccountKeysCount > MaxModeAccountSaveKeys)
        {
            return new(false, false, true, null, false, "mode_account_key_capacity_held");
        }

        return new(true, false, false, null, false, null);
    }

    public ModeReceiptSettlementVerdict SettleModeOrReturnReceipt(
        long presentedCommitOrdinal,
        long latestCommittedOrdinal,
        bool priorSaveMovedBeforeFailureWithoutConfirm,
        bool currentCommitFromSameSerialPump,
        bool canCurrentMailModuleReceive)
    {
        if (priorSaveMovedBeforeFailureWithoutConfirm && !currentCommitFromSameSerialPump)
        {
            return new(
                IsSettled: false,
                EnteredInsideSynchronousCallback: false,
                HoldPreviousPresentationUntilFreshCommit: true,
                CommittedOrdinal: null,
                EffectUnconfirmed: true,
                RefusalReason: "uncertain_effect_holds_older_commit_presentation");
        }

        if (!canCurrentMailModuleReceive)
        {
            return new(
                IsSettled: false,
                EnteredInsideSynchronousCallback: false,
                HoldPreviousPresentationUntilFreshCommit: latestCommittedOrdinal > presentedCommitOrdinal,
                CommittedOrdinal: latestCommittedOrdinal,
                EffectUnconfirmed: false,
                RefusalReason: "retained_committed_receipt_for_next_receiver");
        }

        var holdsForAdvance = latestCommittedOrdinal > presentedCommitOrdinal && !currentCommitFromSameSerialPump;
        return new(
            IsSettled: !holdsForAdvance,
            EnteredInsideSynchronousCallback: false,
            HoldPreviousPresentationUntilFreshCommit: holdsForAdvance,
            CommittedOrdinal: latestCommittedOrdinal,
            EffectUnconfirmed: false,
            RefusalReason: holdsForAdvance ? "presented_commit_ordinal_requires_reload" : null);
    }
}
