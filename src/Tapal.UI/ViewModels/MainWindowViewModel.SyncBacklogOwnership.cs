using Innvt.Framework.Core.Lifetime;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    // Refresh and Load More are distinct user requests. Their original Tasks
    // can overlap while the existing page gate serializes local reads. An
    // admitted Refresh supersedes an older page; Load More never cancels a
    // Refresh that has not yet reached that gate.
    private readonly OperationAdmission publicBacklogRefreshAdmission = new(1);
    private readonly OperationAdmission publicBacklogLoadMoreAdmission = new(1);
    private readonly OperationAdmission publicBacklogNativeRefreshAdmission = new(1);
    private readonly OperationAdmission publicBacklogNativeLoadMoreAdmission = new(1);
    private long publicBacklogRefreshRevision;
    private Exception? publicBacklogRefreshFailure;
    private Exception? publicBacklogLoadMoreFailure;
    private Exception? publicBacklogNativeRefreshFailure;
    private Exception? publicBacklogNativeLoadMoreFailure;
    private long diagnosticsBundleStatusPublicationRevision;

    private enum PublicBacklogTaskKind { Refresh, LoadMore, NativeRefresh, NativeLoadMore }

    private sealed record PublicBacklogFollowup(
        MainWindowViewModel Owner, long RefreshRevision, bool TracksRefreshRevision)
        : MailFollowupOrigin
    {
        private int active = 1;
        internal override CancellationToken Token => CancellationToken.None;
        internal bool IsCurrent => Volatile.Read(ref active) == 1 &&
            Owner.CanContinuePublicBacklogWork() &&
            (!TracksRefreshRevision ||
                Interlocked.Read(ref Owner.publicBacklogRefreshRevision) == RefreshRevision);
        internal void End() => Interlocked.Exchange(ref active, 0);
    }

    private bool CanContinuePublicBacklogWork() =>
        !disposed && !Volatile.Read(ref startupShutdownRequested) &&
        !Volatile.Read(ref backgroundOwnedWorkClosed);

    private async Task RefreshPublicSyncBacklogBodyAsync(PublicBacklogFollowup source)
    {
        await RefreshProviderIdentityRecoveryCasesAsync(source);
        if (source.IsCurrent)
            await RefreshSyncBacklogStateAsync(refreshRecovery: false, publicBacklog: source);
    }

    private Task StartPublicSyncBacklogRefreshTask() =>
        StartPublicSyncBacklogOriginalTask(publicBacklogRefreshAdmission,
            RefreshPublicSyncBacklogBodyAsync, PublicBacklogTaskKind.Refresh, error =>
            {
                lock (backgroundOwnedWorkGate) publicBacklogRefreshFailure ??= error;
            }, out _);

    private Task StartPublicSyncBacklogLoadMoreTask() =>
        StartPublicSyncBacklogOriginalTask(publicBacklogLoadMoreAdmission,
            LoadMorePublicSyncBacklogPageAsync, PublicBacklogTaskKind.LoadMore, error =>
            {
                lock (backgroundOwnedWorkGate) publicBacklogLoadMoreFailure ??= error;
            }, out _);

    private bool TryStartPublicSyncBacklogNativeTask(
        string failureLabel, PublicBacklogTaskKind kind,
        out Task actual)
    {
        var nativeAdmission = kind switch
        {
            PublicBacklogTaskKind.NativeRefresh => publicBacklogNativeRefreshAdmission,
            PublicBacklogTaskKind.NativeLoadMore => publicBacklogNativeLoadMoreAdmission,
            _ => throw new InvalidOperationException("A native backlog wrapper needs its exact action kind.")
        };
        var commandAdmission = kind == PublicBacklogTaskKind.NativeRefresh
            ? publicBacklogRefreshAdmission : publicBacklogLoadMoreAdmission;
        OperationAdmission.Reservation nativeReservation;
        OperationAdmission.Reservation commandReservation;
        lock (backgroundOwnedWorkGate)
        {
            if (!CanContinuePublicBacklogWork() ||
                !nativeAdmission.TryReserve(out nativeReservation!))
            {
                actual = Task.CompletedTask;
                return false;
            }
            if (!commandAdmission.TryReserve(out commandReservation!))
            {
                // The wrapper obtained no command. Bind its actual settled
                // no-effect result; leave the earlier native waiter unchanged.
                nativeReservation.Bind(Task.CompletedTask);
                actual = Task.CompletedTask;
                return false;
            }
        }

        var enterCommand = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var commandKind = kind == PublicBacklogTaskKind.NativeRefresh
            ? PublicBacklogTaskKind.Refresh : PublicBacklogTaskKind.LoadMore;
        Func<PublicBacklogFollowup, Task> commandBody = kind == PublicBacklogTaskKind.NativeRefresh
            ? RefreshPublicSyncBacklogBodyAsync : LoadMorePublicSyncBacklogPageAsync;
        var commandActual = StartPublicSyncBacklogOriginalTask(commandAdmission,
            commandBody, commandKind, error =>
            {
                lock (backgroundOwnedWorkGate)
                {
                    if (commandKind == PublicBacklogTaskKind.Refresh)
                        publicBacklogRefreshFailure ??= error;
                    else publicBacklogLoadMoreFailure ??= error;
                }
            }, out _, commandReservation, enterCommand.Task);

        async Task NativeBody(PublicBacklogFollowup source)
        {
            try
            {
                await RunNativeDiagnosticsActionAsync(() =>
                {
                    enterCommand.TrySetResult(true);
                    return commandActual;
                }, failureLabel, source);
            }
            finally
            {
                // If close won while the wrapper waited for the native lock,
                // settle the already-bound command Full as pre-entry no effect.
                enterCommand.TrySetResult(false);
                try { await commandActual; }
                catch { /* The command's original Full and close slot retain this fault. */ }
            }
        }

        actual = StartPublicSyncBacklogOriginalTask(nativeAdmission,
            NativeBody, kind, error =>
            {
                lock (backgroundOwnedWorkGate)
                {
                    if (kind == PublicBacklogTaskKind.NativeRefresh)
                        publicBacklogNativeRefreshFailure ??= error;
                    else publicBacklogNativeLoadMoreFailure ??= error;
                }
            }, out _, nativeReservation,
            onTerminal: () => { enterCommand.TrySetResult(false); });
        return true;
    }

    partial void OnDiagnosticsBundleStatusChanging(string value) =>
        Interlocked.Increment(ref diagnosticsBundleStatusPublicationRevision);

    private bool TrySetDiagnosticsBundleStatusOwned(string value, Func<bool> owns) =>
        TrySetMailRefreshField(ref diagnosticsBundleStatus, value,
            nameof(DiagnosticsBundleStatus), ref diagnosticsBundleStatusPublicationRevision,
            () => Interlocked.Read(ref diagnosticsBundleStatusPublicationRevision), owns);

    private Task StartPublicSyncBacklogOriginalTask(
        OperationAdmission admission, Func<PublicBacklogFollowup, Task> body,
        PublicBacklogTaskKind kind, Action<Exception> rememberFailure,
        out bool admitted,
        OperationAdmission.Reservation? preReserved = null,
        Task<bool>? deferredStart = null,
        Action? onTerminal = null)
    {
        TaskCompletionSource start;
        OperationAdmission.Reservation? reservation = preReserved;
        PublicBacklogFollowup source;
        Task actual;
        lock (backgroundOwnedWorkGate)
        {
            if (reservation is null &&
                (!CanContinuePublicBacklogWork() || !admission.TryReserve(out reservation)))
            {
                // This generated command has no new producer. Its existing
                // admitted Full, if any, stays with the original reservation.
                admitted = false;
                return Task.CompletedTask;
            }
            admitted = true;
            source = new PublicBacklogFollowup(this,
                kind == PublicBacklogTaskKind.Refresh
                    ? Interlocked.Increment(ref publicBacklogRefreshRevision)
                    : Interlocked.Read(ref publicBacklogRefreshRevision),
                kind is PublicBacklogTaskKind.Refresh or PublicBacklogTaskKind.LoadMore);
            start = new(TaskCreationOptions.RunContinuationsAsynchronously);
            actual = RunBoundAsync();
        }
        try
        {
            reservation!.Bind(actual);
            start.TrySetResult();
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            start.TrySetException(error);
            try { reservation!.Bind(actual); }
            catch (Exception) { /* The same original reservation remains held. */ }
        }
        return actual;

        async Task RunBoundAsync()
        {
            try
            {
                await start.Task;
                using var invocation = new BackgroundOwnedInvocationScope(this);
                if (deferredStart is not null && !await deferredStart) return;
                // A tagged native wrapper must run its finally even when close
                // won before its first instruction: that settles the already
                // bound command Task waiting for its entry decision.
                if (source.IsCurrent || kind is PublicBacklogTaskKind.NativeRefresh
                        or PublicBacklogTaskKind.NativeLoadMore)
                    await body(source);
            }
            catch (Exception error)
            {
                rememberFailure(error);
                throw;
            }
            finally
            {
                // A native setup/marker fault may prevent NativeBody's own
                // finally from running. Its bound command still must settle.
                onTerminal?.Invoke();
                source.End();
            }
        }
    }

    private async Task LoadMorePublicSyncBacklogPageAsync(PublicBacklogFollowup source)
    {
        await syncBacklogPageGate.WaitAsync(source.Token);
        try
        {
            var cursor = 0L;
            var collectionRevision = 0L;
            if (!await PublishSyncBacklogUiAsync(source, owns =>
                {
                    if (!owns() || nextSyncBacklogRowId is not long currentCursor) return false;
                    cursor = currentCursor;
                    collectionRevision = SyncBacklogCollectionRevision;
                    return owns();
                })) return;
            var page = await localStore.ListQueuedOperationSummaryPageAsync(
                cursor, 25, source.Token);
            _ = await PublishSyncBacklogUiAsync(source, owns =>
            {
                if (!owns() || nextSyncBacklogRowId != cursor ||
                    ((MailRefreshProjectionCollection<SyncBacklogItemViewModel>)SyncBacklog)
                        .MutationRevision != collectionRevision) return false;
                foreach (var operation in page.Items)
                {
                    if (!owns()) return false;
                    if (SyncBacklog.Any(item => item.Id == operation.Id &&
                        operation.IdentityAvailable)) continue;
                    if (!MutateMailRefreshCollection(SyncBacklog,
                            () => SyncBacklog.Add(new SyncBacklogItemViewModel(operation)),
                            owns)) return false;
                }
                if (!owns()) return false;
                nextSyncBacklogRowId = page.NextRowId;
                OnPropertyChanged(nameof(HasMoreSyncBacklogItems));
                if (!owns()) return false;
                LoadMoreSyncBacklogItemsCommand.NotifyCanExecuteChanged();
                if (!owns()) return false;
                var summary = HasMoreSyncBacklogItems
                    ? $"Showing {SyncBacklog.Count} queued mail actions. Load more to inspect later entries."
                    : $"Showing {SyncBacklog.Count} queued mail actions.";
                return TrySetSyncBacklogSummaryOwned(summary, owns);
            });
        }
        finally { syncBacklogPageGate.Release(); }
    }
}
