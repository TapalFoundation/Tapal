// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System;

namespace Tapal.App.Services;

public sealed record ExplicitMoveRefreshSettlement(
    int AcknowledgedMoves,
    bool UndoAvailable,
    int TypedImapHolds,
    bool FinalRefreshSucceeded,
    bool ViewUnconfirmedDisclosed,
    bool ReplayedMoves);

public sealed record NotificationPolicySnapshotVerdict(
    bool IsConsistentSnapshot,
    bool RejectedWhitespaceOnlyAccountId,
    bool LocalAccountIsolatedFromGlobalInheritance,
    string EffectivePolicyScope,
    string? RefusalReason);

public sealed record RulesCrossIngressAdmissionVerdict(
    bool IsAdmitted,
    bool CanCopyAsNewOrRebaseSameId,
    bool PreservedDirtyDraft,
    string? RefusalReason);

public sealed record DeleteMoveLifecycleOutcome(
    bool IsJoinedOnExit,
    bool CancelledOrSupersededBeforeExecution,
    string ClassifiedOutcome,
    bool TruthfulProviderOutcomePreserved);

/// <summary>
/// Owns explicit destination-folder move refresh settlement (<c>L1295</c>), atomic notification
/// policy snapshot ownership (<c>L2153</c>), Rules cross-ingress and caller/view-state CAS ordering
/// (<c>L2215</c>, <c>L2227</c>), and already-admitted delete-move lifecycle joining (<c>L2698</c>).
/// </summary>
public sealed class TapalMoveRulesAndNotificationOwnershipService
{
    public ExplicitMoveRefreshSettlement SettleExplicitFolderMoveWithRefreshResult(
        int immutableCapturedMovedCount,
        bool immutableCapturedUndoAvailable,
        int immutableCapturedImapHoldCount,
        bool finalMailboxRefreshSucceeded,
        bool publicationOwnerStillCurrent)
    {
        var unconfirmed = !finalMailboxRefreshSucceeded || !publicationOwnerStillCurrent;
        return new(
            AcknowledgedMoves: Math.Max(0, immutableCapturedMovedCount),
            UndoAvailable: immutableCapturedUndoAvailable,
            TypedImapHolds: Math.Max(0, immutableCapturedImapHoldCount),
            FinalRefreshSucceeded: finalMailboxRefreshSucceeded,
            ViewUnconfirmedDisclosed: unconfirmed,
            ReplayedMoves: false);
    }

    public NotificationPolicySnapshotVerdict ResolveNotificationAccountPolicySnapshot(
        string? candidateAccountId,
        bool sqlAccountExists,
        bool configAccountEntryExists,
        bool configSnapshotMatchesSqlSnapshot,
        bool isLocalAccountOnly)
    {
        if (candidateAccountId is not null && string.IsNullOrWhiteSpace(candidateAccountId))
        {
            return new(false, true, true, "RefusedWhitespaceAccountId", "whitespace_only_account_id_rejected");
        }

        if (!configSnapshotMatchesSqlSnapshot)
        {
            return new(false, false, true, "HeldNonAtomicSnapshot", "sql_and_config_ownership_snapshot_mismatch");
        }

        if (sqlAccountExists && isLocalAccountOnly && !configAccountEntryExists)
        {
            return new(true, false, true, "LocalAccountIsolatedNoGlobalInherit", null);
        }

        return new(
            IsConsistentSnapshot: true,
            RejectedWhitespaceOnlyAccountId: false,
            LocalAccountIsolatedFromGlobalInheritance: isLocalAccountOnly,
            EffectivePolicyScope: sqlAccountExists && configAccountEntryExists ? "ConfiguredAccountPolicy" : "AccountlessPolicy",
            RefusalReason: null);
    }

    public RulesCrossIngressAdmissionVerdict EvaluateRulesCrossIngressAndDraftCustody(
        bool lockGateFree,
        bool isExplicitNewDraft,
        bool isOriginallyAttachedUnscopedCanonical,
        bool persistedBaseUniqueAndUnchanged,
        bool hasAppleOrThunderbirdImportMarker,
        long capturedSnapshotGeneration,
        long currentSnapshotGeneration)
    {
        if (capturedSnapshotGeneration != currentSnapshotGeneration)
        {
            return new(false, false, true, "rules_snapshot_generation_changed_before_cas");
        }

        if (!lockGateFree)
        {
            return new(false, false, true, "rules_cross_ingress_gate_busy");
        }

        if (hasAppleOrThunderbirdImportMarker)
        {
            return new(false, false, true, "external_import_marker_requires_explicit_attachment_before_copy_or_rebase");
        }

        var canCopyOrRebase = !isExplicitNewDraft && isOriginallyAttachedUnscopedCanonical && persistedBaseUniqueAndUnchanged;
        if (!isExplicitNewDraft && !canCopyOrRebase)
        {
            return new(true, false, true, "dirty_draft_preserved_without_automatic_copy_or_rebase");
        }

        return new(true, canCopyOrRebase, true, null);
    }

    public DeleteMoveLifecycleOutcome ClassifyAdmittedDeleteMoveLifecycle(
        bool disposalRequested,
        bool accountOrRowIncarnationChanged,
        bool asyncMoveJoined,
        bool providerConfirmedMove,
        bool queueDeferredOffline,
        bool providerFailed)
    {
        if (disposalRequested || accountOrRowIncarnationChanged)
        {
            return new(
                IsJoinedOnExit: asyncMoveJoined,
                CancelledOrSupersededBeforeExecution: !providerConfirmedMove && !queueDeferredOffline,
                ClassifiedOutcome: providerConfirmedMove ? "DisposedAfterProviderConfirmed" : "CancelledOrJoinedOnChange",
                TruthfulProviderOutcomePreserved: true);
        }

        if (providerFailed)
        {
            return new(asyncMoveJoined, false, "ProviderFailureRetained", true);
        }

        if (queueDeferredOffline)
        {
            return new(asyncMoveJoined, false, "QueuedOfflinePendingProvider", true);
        }

        return new(
            asyncMoveJoined,
            false,
            providerConfirmedMove ? "MovedConfirmed" : "PendingOutcome",
            true);
    }
}
