namespace Tapal.App.ViewModels;

public enum NativeMailAttemptDisposition
{
    None, HeldBeforeStart, HandlerReturned, InterruptedAfterStart, UnconfirmedAfterStart
}

public sealed record NativeMailAttemptResult(
    long AttemptId, string Action, NativeMailAttemptDisposition Disposition,
    bool MayHaveStarted, string? FailureType = null);

public sealed partial class MainWindowViewModel
{
    private const int MaximumNativeMailQueuedWork = 32;
    private readonly object nativeMailQueueGate = new();
    private readonly CancellationTokenSource nativeMailQueueClose = new();
    private readonly HashSet<Task> nativeMailQueueRunners = [];
    private bool nativeMailQueueClosed;
    private Task? nativeMailQueueDrain;
    private long nativeMailPublicationRevision;
    private long nativeMailAttemptId;
    private Task<NativeMailAttemptResult> latestNativeMailAttempt = Task.FromResult(
        new NativeMailAttemptResult(0, string.Empty, NativeMailAttemptDisposition.None, false));

    private sealed record NativeMailPresentationScope(
        AccountNodeViewModel? Account, long AccountSetter, long AccountIntent,
        string? AccountId, string? AccountIncarnation,
        MessageRowViewModel? Row, long RowSetter, long RowStorage,
        long RowSummaryRevision, string? RowAccountId, string? RowMessageId,
        string? RowLocalIncarnation,
        object? Detail, long DetailSetter, long DetailStorage,
        object? ReaderReceipt, long ReaderGeneration,
        long View, long Load, long PresentationGeneration, object? ListReceipt);

    private NativeMailPresentationScope CaptureNativeMailPresentationScope() => new(
        selectedAccount, selectedAccountSetterRevision,
        selectedAccountSelectionIntentRevision, selectedAccount?.Id,
        selectedAccount?.AccountIncarnationId, selectedMessage,
        selectedMessageSetterRevision, selectedMessageStorageRevision,
        selectedMessage?.SummaryRevision ?? -1,
        selectedMessage?.AccountId, selectedMessage?.Id,
        selectedMessage?.Summary.LocalIncarnationToken,
        selectedMessageDetail, selectedMessageDetailSetterRevision,
        selectedMessageDetailStorageRevision,
        Volatile.Read(ref verifiedMailReaderReceipt), mailWorkspaceSession.ReaderGeneration,
        mailWorkspaceSession.ViewGeneration, mailWorkspaceSession.LoadGeneration,
        mailContentPresentationLeaseGate.Generation, mailContentListReceipt);

    public Task<NativeMailAttemptResult> WaitForLatestNativeMailAttemptAsync(
        CancellationToken cancellationToken = default)
    {
        Task<NativeMailAttemptResult> task;
        lock (nativeMailQueueGate) task = latestNativeMailAttempt;
        return task.WaitAsync(cancellationToken);
    }

    private static async Task ObserveNativeMailTaskAsync(Task task)
    {
        try { await task.ConfigureAwait(false); }
        catch { /* The original task retains its typed failure observation. */ }
    }

    private bool TryTrackNativeMailRunner(Task runner,
        Task<NativeMailAttemptResult>? genericResult = null,
        bool replaceLatestAccessibility = true)
    {
        // The registered join Task cannot complete before its actual runner;
        // an unexpected runner fault remains on that Task without aborting the
        // rest of the VM's bounded close sequence.
        var joined = ObserveNativeMailTaskAsync(runner);
        lock (nativeMailQueueGate)
        {
            if (nativeMailQueueClosed || disposed ||
                nativeMailQueueRunners.Count >= MaximumNativeMailQueuedWork)
                return false;
            nativeMailQueueRunners.Add(joined);
            if (genericResult is not null) latestNativeMailAttempt = genericResult;
            if (replaceLatestAccessibility)
            {
                lock (nativeAccessibilityActionGate)
                    latestNativeAccessibilityAction = runner;
            }
        }
        _ = joined.ContinueWith(static (task, state) =>
        {
            var owner = (MainWindowViewModel)state!;
            lock (owner.nativeMailQueueGate)
                owner.nativeMailQueueRunners.Remove(task);
            // Observe even an unexpected fault in this custody continuation.
            _ = task.Exception;
        }, this, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        return true;
    }

    private bool CanStartNativeMailWork() =>
        !disposed && !Volatile.Read(ref nativeMailQueueClosed) &&
        !mailContentActorHandoffUnavailable &&
        statusPresentationActor is { IsCurrentActor: true };

    private bool CanPresentNativeMailResult(
        long revision, NativeMailPresentationScope scope) =>
        CanStartNativeMailWork() &&
        Interlocked.Read(ref nativeMailPublicationRevision) == revision &&
        ReferenceEquals(selectedAccount, scope.Account) &&
        selectedAccountSetterRevision == scope.AccountSetter &&
        selectedAccountSelectionIntentRevision == scope.AccountIntent &&
        string.Equals(selectedAccount?.Id, scope.AccountId, StringComparison.Ordinal) &&
        string.Equals(selectedAccount?.AccountIncarnationId,
            scope.AccountIncarnation, StringComparison.Ordinal) &&
        ReferenceEquals(selectedMessage, scope.Row) &&
        selectedMessageSetterRevision == scope.RowSetter &&
        selectedMessageStorageRevision == scope.RowStorage &&
        (selectedMessage?.SummaryRevision ?? -1) == scope.RowSummaryRevision &&
        string.Equals(selectedMessage?.AccountId, scope.RowAccountId,
            StringComparison.Ordinal) &&
        string.Equals(selectedMessage?.Id, scope.RowMessageId,
            StringComparison.Ordinal) &&
        string.Equals(selectedMessage?.Summary.LocalIncarnationToken,
            scope.RowLocalIncarnation, StringComparison.Ordinal) &&
        ReferenceEquals(selectedMessageDetail, scope.Detail) &&
        selectedMessageDetailSetterRevision == scope.DetailSetter &&
        selectedMessageDetailStorageRevision == scope.DetailStorage &&
        ReferenceEquals(Volatile.Read(ref verifiedMailReaderReceipt),
            scope.ReaderReceipt) &&
        mailWorkspaceSession.ReaderGeneration == scope.ReaderGeneration &&
        mailWorkspaceSession.ViewGeneration == scope.View &&
        mailWorkspaceSession.LoadGeneration == scope.Load &&
        mailContentPresentationLeaseGate.Generation == scope.PresentationGeneration &&
        ReferenceEquals(mailContentListReceipt, scope.ListReceipt);

    private Task CloseNativeMailQueueOwnershipAsync()
    {
        Task drain;
        lock (nativeMailQueueGate)
        {
            if (nativeMailQueueDrain is { } existing) return existing;
            Volatile.Write(ref nativeMailQueueClosed, true);
            // The result observers join each real runner and any accepted
            // actor publication. Closing cannot discard an older typed result
            // merely because a later native action replaced the latest Task.
            drain = Task.WhenAll(nativeMailQueueRunners.Concat(nativeMailOutcomeWorkers).ToArray());
            nativeMailQueueDrain = drain;
        }
        // Cancels only admission and semaphore waits. An already-started
        // action is joined through its real runner and keeps its own receipt.
        try { nativeMailQueueClose.Cancel(); }
        catch (ObjectDisposedException) { }
        return drain;
    }

    private async Task PublishNativeMailFailureAsync(
        string failureLabel, string failureType, long revision, long statusVersion,
        NativeMailPresentationScope scope)
    {
        try
        {
            await PublishMailContentRefreshProjectionAsync(() =>
            {
                bool Owns() => CanPresentNativeMailResult(revision, scope);
                if (!Owns()) return false;
                var loading = MailLoading.TrySetErrorOwned(
                    $"{failureLabel} could not finish. Review the affected item before retrying.",
                    Owns);
                if (!loading.IsConfirmed || !Owns()) return false;
                if (Interlocked.Read(ref forwardStatusAssignmentVersion) == statusVersion)
                    _ = SetStatusText($"{failureLabel} failed",
                        proposed => proposed == statusVersion + 1 && Owns());
                if (!Owns()) return false;
                AddAudit("TAPAL", $"{failureLabel} native action failed", failureType);
                if (!Owns()) return false;
                NotifyMailStateChanged();
                return Owns();
            }, CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // The typed action result is retained before this best-effort
            // actor presentation. A callback fault cannot reclassify it.
        }
    }

    private async Task PublishNativeRulesCompletionStatusAsync(
        NativeRulesAttemptResult result, string status)
    {
        try
        {
            await PublishMailContentRefreshProjectionAsync(() =>
            {
                if (!CanStartNativeMailWork() ||
                    result.AttemptId != Volatile.Read(ref latestNativeRulesAttemptId))
                    return false;
                PublishNativeRulesAttemptStatus(result.AttemptId, status);
                return CanStartNativeMailWork() &&
                    result.AttemptId == Volatile.Read(ref latestNativeRulesAttemptId);
            }, CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // The independently retained typed result remains available when
            // a Rules status observer faults.
        }
    }
}
