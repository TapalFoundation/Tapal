// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using Tapal.App.Services;
using Tapal.Core.Domain;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private TapalInboxCorrectionAndBatchFreezeService? inboxCorrectionService;

    internal TapalInboxCorrectionAndBatchFreezeService InboxCorrectionService =>
        inboxCorrectionService ??= new TapalInboxCorrectionAndBatchFreezeService();

    public InboxCorrectionCommitResult ApplyLocalInboxCorrection(
        InboxCorrectionRecord request,
        InboxCorrectionGeneration currentStoreGeneration,
        InboxCorrectionAction? currentAction) =>
        InboxCorrectionService.ApplyCorrection(request, currentStoreGeneration, currentAction);

    public ReviewedBatchDiffReceipt ComputeReviewedBatchDiff(
        IReadOnlySet<string> frozenMessageIds,
        IReadOnlySet<string> currentSnapshotMessageIds,
        InboxCorrectionGeneration capturedGeneration,
        InboxCorrectionGeneration currentGeneration) =>
        InboxCorrectionService.ComputeReviewedBatchDiff(
            frozenMessageIds, currentSnapshotMessageIds, capturedGeneration, currentGeneration);
}
