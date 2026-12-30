// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using Tapal.Core.Domain;

namespace Tapal.App.Services;

public enum InboxCorrectionAction
{
    ManualPriority = 0,
    ManualNormal = 1,
    ManualLater = 2,
    UseAutomatic = 3
}

public enum InboxCorrectionScope
{
    ThisMessage = 0,
    ExistingMessages = 1,
    FutureMail = 2
}

public sealed record InboxCorrectionRecord(
    string AccountId,
    string AccountIncarnationId,
    string MessageId,
    string MessageLocalIncarnationToken,
    InboxCorrectionAction Action,
    InboxCorrectionScope Scope,
    InboxCorrectionGeneration Generation,
    bool HasSeparateRulePreviewApproval);

public sealed record InboxCorrectionUndoSlot(
    string AccountId,
    string MessageId,
    string MessageLocalIncarnationToken,
    InboxCorrectionAction PreviousAction,
    InboxCorrectionGeneration SupersedingGeneration);

public sealed record InboxCorrectionCommitResult(
    bool IsCommitted,
    InboxCorrectionGeneration NewGeneration,
    InboxFocusPlacement? ResultingPlacement,
    InboxClassificationSource? ResultingSource,
    InboxCorrectionUndoSlot? DurableUndoSlot,
    string? RefusalReason);

public sealed record ReviewedBatchDiffReceipt(
    bool SnapshotMatched,
    int FrozenMemberCount,
    IReadOnlyList<string> AddedDuringConcurrentSync,
    IReadOnlyList<string> RemovedDuringConcurrentSync,
    bool RequiresRefreshBeforeApply);

/// <summary>
/// Authenticated local inbox correction CAS/Undo/scope coordinator (<c>L3280</c>)
/// and immutable reviewed-batch snapshot diff guard (<c>L3281</c>).
/// </summary>
public sealed class TapalInboxCorrectionAndBatchFreezeService
{
    public InboxCorrectionCommitResult ApplyCorrection(
        InboxCorrectionRecord request,
        InboxCorrectionGeneration currentStoreGeneration,
        InboxCorrectionAction? currentAction)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (string.IsNullOrWhiteSpace(request.AccountId) ||
            string.IsNullOrWhiteSpace(request.AccountIncarnationId) ||
            string.IsNullOrWhiteSpace(request.MessageId) ||
            string.IsNullOrWhiteSpace(request.MessageLocalIncarnationToken))
        {
            return new(false, currentStoreGeneration, null, null, null, "missing_account_or_message_incarnation");
        }

        if (request.Generation.Value != currentStoreGeneration.Value)
        {
            return new(false, currentStoreGeneration, null, null, null, "cas_generation_mismatch");
        }

        if (request.Scope == InboxCorrectionScope.FutureMail && !request.HasSeparateRulePreviewApproval)
        {
            return new(false, currentStoreGeneration, null, null, null, "future_mail_requires_explicit_rule_preview_approval");
        }

        var nextGen = new InboxCorrectionGeneration(currentStoreGeneration.Value + 1);
        var (placement, source) = request.Action switch
        {
            InboxCorrectionAction.ManualPriority => (InboxFocusPlacement.Priority, InboxClassificationSource.UserCorrection),
            InboxCorrectionAction.ManualNormal => (InboxFocusPlacement.Normal, InboxClassificationSource.UserCorrection),
            InboxCorrectionAction.ManualLater => (InboxFocusPlacement.Later, InboxClassificationSource.UserCorrection),
            _ => (InboxFocusPlacement.Normal, InboxClassificationSource.Unknown)
        };

        var undoSlot = new InboxCorrectionUndoSlot(
            request.AccountId,
            request.MessageId,
            request.MessageLocalIncarnationToken,
            currentAction ?? InboxCorrectionAction.UseAutomatic,
            nextGen);

        return new(true, nextGen, placement, source, undoSlot, null);
    }

    public ReviewedBatchDiffReceipt ComputeReviewedBatchDiff(
        IReadOnlySet<string> frozenMessageIds,
        IReadOnlySet<string> currentSnapshotMessageIds,
        InboxCorrectionGeneration capturedGeneration,
        InboxCorrectionGeneration currentGeneration)
    {
        ArgumentNullException.ThrowIfNull(frozenMessageIds);
        ArgumentNullException.ThrowIfNull(currentSnapshotMessageIds);

        var added = currentSnapshotMessageIds.Except(frozenMessageIds, StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToArray();
        var removed = frozenMessageIds.Except(currentSnapshotMessageIds, StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToArray();
        var generationChanged = capturedGeneration.Value != currentGeneration.Value;

        return new ReviewedBatchDiffReceipt(
            SnapshotMatched: !generationChanged && added.Length == 0 && removed.Length == 0,
            FrozenMemberCount: frozenMessageIds.Count,
            AddedDuringConcurrentSync: added,
            RemovedDuringConcurrentSync: removed,
            RequiresRefreshBeforeApply: generationChanged || added.Length > 0 || removed.Length > 0);
    }
}
