using CommunityToolkit.Mvvm.Input;
using Tapal.Data.Store;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    [RelayCommand]
    private Task RefreshSyncBacklogAsync() => StartPublicSyncBacklogRefreshTask();

    [RelayCommand(CanExecute = nameof(CanLoadMoreSyncBacklogItems))]
    private Task LoadMoreSyncBacklogItemsAsync() => StartPublicSyncBacklogLoadMoreTask();

    private async Task RefreshSyncBacklogStateAsync(
        bool refreshRecovery = true, MailRefreshPublicationWitness? refreshWitness = null,
        bool publishNotificationHeadlines = true,
        OriginalStateBatchFollowup? originalBatch = null,
        PublicBacklogFollowup? publicBacklog = null)
    {
        if ((refreshWitness is not null ? 1 : 0) +
            (originalBatch is not null ? 1 : 0) +
            (publicBacklog is not null ? 1 : 0) > 1)
            throw new InvalidOperationException("A backlog follow-up has one original source.");
        if (refreshWitness is not null || originalBatch is not null || publicBacklog is not null)
        {
            await RefreshOwnedBacklogAsync(
                (MailFollowupOrigin?)refreshWitness ??
                (MailFollowupOrigin?)originalBatch ?? publicBacklog!, refreshRecovery);
            return;
        }
        if (disposed)
        {
            return;
        }
        if (refreshRecovery)
        {
            MarkProviderIdentityRecoveryCasesStale();
            if (IsSettingsSection && IsSettingsDiagnosticsSection)
            {
                await RefreshProviderIdentityRecoveryCasesAsync();
            }
        }
        await syncBacklogPageGate.WaitAsync();
        try
        {
            var collectionRevision = 0L;
            if (!await PublishSyncBacklogUiAsync(null, owns =>
                {
                    if (!owns() || !CanContinuePublicBacklogWork()) return false;
                    collectionRevision = SyncBacklogCollectionRevision;
                    return owns();
                })) return;
            var page = await localStore.ListQueuedOperationSummaryPageAsync(long.MinValue, 25, CancellationToken.None);
            if (!await PublishSyncBacklogUiAsync(null,
                    owns => PublishSyncBacklogPage(page, collectionRevision, owns))) return;
        }
        finally { syncBacklogPageGate.Release(); }
        await RefreshHeldSendItemsAsync();
        var summaryEpoch = Interlocked.Increment(ref scheduledSendSummaryPresentationEpoch);
        var latestUndoableSend = await localStore.GetLatestScheduledSendCancellationSnapshotAsync(
            undoSendClock.GetUtcNow(), CancellationToken.None);
        if (summaryEpoch == Volatile.Read(ref scheduledSendSummaryPresentationEpoch) &&
            Volatile.Read(ref scheduledSendCancellationInProgress) == 0)
            ReconcileUndoableSend(latestUndoableSend);
        await RefreshNotificationBadgeAsync(CancellationToken.None);
        await CheckSendDraftAttentionNotificationsAsync(CancellationToken.None, refreshWitness: null,
            publishHeadline: publishNotificationHeadlines);
        await CheckCleanupOutcomeNotificationsAsync(
            suppressNotifications: false,
            CancellationToken.None, refreshWitness: null, publishHeadline: publishNotificationHeadlines);
        await CheckImportRunOutcomeNotificationsAsync(CancellationToken.None);
    }

    [RelayCommand]
    private async Task CancelSelectedQueuedOperationAsync()
    {
        if (SelectedSyncBacklogItem is null)
        {
            SyncBacklogSummary = "Select pending mail work before cancelling it.";
            StatusText = "Select pending work first";
            return;
        }

        if (!CanCancelSelectedSyncBacklogItem)
        {
            SyncBacklogSummary = "This provider action is in progress or its exact local identity is unavailable. Refresh and review it before cancelling.";
            StatusText = "Queued action cannot be cancelled from this view";
            return;
        }

        var cancelledId = SelectedSyncBacklogItem.Id;
        var selected = SelectedSyncBacklogItem;
        var cancelled = selected.IsAwaitingUndoWindow
            ? await localStore.CancelHeldSendByIdentityAsync(
                cancelledId, selected.AccountId, selected.PresentationGeneration!,
                DateTimeOffset.UtcNow, CancellationToken.None)
            : await localStore.CancelOperationAsync(cancelledId, DateTimeOffset.UtcNow, CancellationToken.None);
        if (!cancelled)
        {
            await RefreshSyncBacklogStateAsync();
            StatusText = "Pending mail work changed";
            SyncBacklogSummary = "This action could not be cancelled. Review its latest state before continuing.";
            return;
        }
        StatusText = "Pending mail work cancelled";
        try
        {
            AddAudit("User", "Pending mail work cancelled", cancelledId);
            await RefreshSyncBacklogStateAsync();
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            StatusText = "Pending mail work cancelled locally; refresh the queue to update its display";
            return;
        }
        if (SyncBacklog.Count == 0)
        {
            SyncBacklogSummary = HasProviderIdentityRecoveryCases
                ? "Cancelled the queued action. Unresolved message locations still need review below."
                : "Cancelled pending mail work. No pending mail work is waiting.";
        }
    }

    [RelayCommand]
    private void RequestReviewedOperationRetry()
    {
        if (!CanRetrySelectedSyncBacklogItem)
        {
            pendingReviewedRetryDecision = null;
            IsReviewedOperationRetryConfirmationOpen = false;
            SyncBacklogSummary = "Select mail work that needs review before requesting a retry.";
            StatusText = "Select reviewed mail work first";
            return;
        }

        var selected = SelectedSyncBacklogItem!;
        pendingReviewedRetryDecision = new ReviewedOperationRetryDecision(
            selected.Id, selected.AccountId, selected.OperationKind,
            selected.ReviewGeneration, selected.MessageId, selected.AttemptCount,
            selected.LastAttemptAt, selected.ErrorPreview, selected.ErrorWasTruncated,
            DateTimeOffset.UtcNow);
        IsReviewedOperationRetryConfirmationOpen = true;
        StatusText = "Confirm reviewed mail work retry";
    }

    [RelayCommand]
    private void CancelReviewedOperationRetry()
    {
        pendingReviewedRetryDecision = null;
        IsReviewedOperationRetryConfirmationOpen = false;
        StatusText = "Reviewed mail work retry cancelled";
    }

    [RelayCommand]
    private async Task ConfirmReviewedOperationRetryAsync()
    {
        var decision = pendingReviewedRetryDecision;
        var selected = SelectedSyncBacklogItem;
        if (!IsReviewedOperationRetryConfirmationOpen || !CanRetrySelectedSyncBacklogItem ||
            decision is null || selected is null ||
            !string.Equals(decision.OperationId, selected.Id, StringComparison.Ordinal) ||
            !string.Equals(decision.AccountId, selected.AccountId, StringComparison.Ordinal) ||
            decision.Kind != selected.OperationKind ||
            decision.ReviewGeneration != selected.ReviewGeneration ||
            !string.Equals(decision.ObservedMessageId, selected.MessageId, StringComparison.Ordinal) ||
            decision.ObservedAttemptCount != selected.AttemptCount ||
            decision.ObservedLastAttemptAt != selected.LastAttemptAt ||
            !string.Equals(decision.ObservedErrorPreview, selected.ErrorPreview, StringComparison.Ordinal) ||
            decision.ObservedErrorWasTruncated != selected.ErrorWasTruncated)
        {
            pendingReviewedRetryDecision = null;
            IsReviewedOperationRetryConfirmationOpen = false;
            SyncBacklogSummary = "Review confirmation expired. Select the mail work and review its failure and affected folder again.";
            StatusText = "Review retry confirmation expired";
            return;
        }

        var operationId = decision.OperationId;
        pendingReviewedRetryDecision = null;
        var queued = await localStore.RetryOperationAfterUserReviewAsync(
            decision with { ConfirmedAt = DateTimeOffset.UtcNow },
            CancellationToken.None);
        IsReviewedOperationRetryConfirmationOpen = false;
        await RefreshSyncBacklogStateAsync();
        if (!queued)
        {
            SyncBacklogSummary = "This reviewed mail action changed or its message location remains unresolved. Refresh and review its latest state.";
            StatusText = "Reviewed mail work changed";
            return;
        }

        SyncBacklogSummary = "Reviewed mail work is pending for the next sync. Tapal has not contacted the provider yet.";
        StatusText = "Reviewed mail work queued for retry";
        AddAudit("User", "Reviewed mail work queued for retry", operationId);
    }

}
