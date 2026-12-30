using System.Threading.Channels;
using System.Runtime.ExceptionServices;
using Innvt.Framework.Core.Lifetime;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Platform;
using Tapal.Data.Store;

namespace Tapal.App.Services;

public sealed record BackgroundSyncRuntimeOptions(
    TimeSpan MinimumPollInterval,
    TimeSpan MaximumIdleInterval)
{
    public static BackgroundSyncRuntimeOptions Production { get; } =
        new(TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5));
}

public sealed class BackgroundSyncCycleCompletedEventArgs(
    IReadOnlyDictionary<string, SyncHealth> accountHealth) : EventArgs
{
    public IReadOnlyDictionary<string, SyncHealth> AccountHealth { get; } = accountHealth;
    // Separate supplemental facts; never a replacement for known ordinary sync health.
    public IReadOnlyDictionary<string, MailFutureRoutingIntakeObservation> FutureRoutingIntake { get; init; } =
        new System.Collections.ObjectModel.ReadOnlyDictionary<string, MailFutureRoutingIntakeObservation>(
            new Dictionary<string, MailFutureRoutingIntakeObservation>(StringComparer.Ordinal));
}

public interface IBackgroundSyncRuntime
{
    bool IsRunning { get; }

    event EventHandler<BackgroundSyncCycleCompletedEventArgs>? CycleCompleted;

    void Start();

    Task StopAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Permanently closes worker admission and joins the current worker before
    /// its dependencies may be disposed. Ordinary StopAsync still allows restart.
    /// </summary>
    Task QuiesceAsync(CancellationToken cancellationToken);
}

public sealed partial class BackgroundSyncRuntime : IBackgroundSyncRuntime, IDisposable
{
    private readonly AccountConfigurationStore configurationStore;
    private readonly IBackgroundSyncCoordinator syncCoordinator;
    private readonly IBackgroundFutureRoutingIntake? futureRoutingIntake;
    private readonly MailReplyWatchReceiveService? replyWatchReceiveService;
    private readonly MailReplyWatchSentActivationService? sentActivationService;
    private readonly IPlatformServices platformServices;
    private readonly BackgroundSyncRuntimeOptions options;
    private readonly TimeProvider timeProvider;
    private readonly Channel<BackgroundSyncSignal> signals = Channel.CreateBounded<BackgroundSyncSignal>(
        new BoundedChannelOptions(8)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });
    private readonly object lifecycleLock = new();
    private CancellationTokenSource? lifetimeCancellation;
    private CancellationTokenSource? activeCycleCancellation;
    private Task worker = Task.CompletedTask;
    private Task? stoppingTask;
    private bool restartAfterStop;
    private bool quiescing;
    private bool started;
    private volatile bool systemSuspended;
    private bool disposed;
    private object? cycleConsumerOwner;
    private Func<IReadOnlyDictionary<string, SyncHealth>, Task>? cycleConsumer;
    // One producer-owned immutable batch; failure cannot become a newest-only
    // queue or disappear merely because the scheduling channel drops signals.
    private IReadOnlyDictionary<string, SyncHealth>? heldCycleHealth;
    private CleanupOutcomeNotificationStateStore? completionNotificationOwner;
    private Func<OriginalSyncCycleResult,Task>? completionCycleConsumer;
    private OriginalSyncCycleResult? heldCompletionCycle;
    private Exception? cyclePublicationFailure;
    private WorkerStart? currentWorkerStart;
    private static readonly AsyncLocal<InvocationMarker<BackgroundSyncRuntime>?> currentWorkerStartCallback = new();
    private static readonly AsyncLocal<InvocationMarker<BackgroundSyncRuntime>?> currentWorkerRetirementCallback = new();

    internal void RequireIndependentShutdown()
    {
        if (currentProfileWorker.Value?.IsActiveFor(this) == true ||
            currentWorkerStartCallback.Value?.IsActiveFor(this) == true ||
            currentWorkerRetirementCallback.Value?.IsActiveFor(this) == true ||
            (currentPauseCallback.Value is { IsActive: true } pause && ReferenceEquals(pause.Owner.RuntimeOwner, this)))
            throw new InvalidOperationException("A background worker/start/retirement/pause callback cannot close its encompassing owner.");
    }

    internal void BindCycleConsumer(object owner, Func<IReadOnlyDictionary<string, SyncHealth>, Task> consumer)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(consumer);
        lock (lifecycleLock)
        {
            if (cycleConsumerOwner is not null && !ReferenceEquals(cycleConsumerOwner, owner))
                throw new InvalidOperationException("The previous background result consumer still owns its worker.");
            if (quiescing || disposed) throw new InvalidOperationException("Background result binding is closed.");
            cycleConsumerOwner = owner;
            cycleConsumer = consumer;
        }
    }

    internal void BindCycleConsumer(object owner, CleanupOutcomeNotificationStateStore notifications,
        Func<OriginalSyncCycleResult,Task> consumer)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(notifications);
        ArgumentNullException.ThrowIfNull(consumer);
        lock(lifecycleLock)
        {
            if(cycleConsumerOwner is not null && !ReferenceEquals(cycleConsumerOwner,owner))
                throw new InvalidOperationException("The previous background result consumer still owns its worker.");
            if(quiescing || disposed)throw new InvalidOperationException("Background result binding is closed.");
            cycleConsumerOwner=owner;
            cycleConsumer=null;
            completionNotificationOwner=notifications;
            completionCycleConsumer=consumer;
        }
    }

    internal void ReleaseCycleConsumer(object owner)
    {
        lock (lifecycleLock)
        {
            if (!ReferenceEquals(cycleConsumerOwner, owner)) return;
            if (!worker.IsCompleted || stoppingTask is { IsCompleted: false })
                throw new InvalidOperationException("The result consumer must survive its actual worker/stop join.");
            cycleConsumer = null;
            completionCycleConsumer = null;
            completionNotificationOwner = null;
            cycleConsumerOwner = null;
        }
    }

    public BackgroundSyncRuntime(
        AccountConfigurationStore configurationStore,
        IBackgroundSyncCoordinator syncCoordinator,
        IPlatformServices platformServices,
        BackgroundSyncRuntimeOptions? options = null,
        TimeProvider? timeProvider = null,
        MailReplyWatchReceiveService? replyWatchReceiveService = null,
        MailReplyWatchSentActivationService? sentActivationService = null,
        IBackgroundFutureRoutingIntake? futureRoutingIntake = null)
    {
        this.configurationStore = configurationStore;
        this.syncCoordinator = syncCoordinator;
        this.futureRoutingIntake = futureRoutingIntake;
        this.replyWatchReceiveService = replyWatchReceiveService;
        this.sentActivationService = sentActivationService;
        this.platformServices = platformServices;
        this.options = options ?? BackgroundSyncRuntimeOptions.Production;
        this.timeProvider = timeProvider ?? TimeProvider.System;
    }

    public bool IsRunning
    {
        get
        {
            lock (lifecycleLock)
            {
                return started && !worker.IsCompleted;
            }
        }
    }

    public event EventHandler<BackgroundSyncCycleCompletedEventArgs>? CycleCompleted;

    public void Start()
    {
        WorkerStart? start = null;
        lock (lifecycleLock)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (quiescing)
                throw new InvalidOperationException("Background sync is shutting down.");
            if (cyclePublicationFailure is not null || heldCycleHealth is not null || heldCompletionCycle is not null)
                throw new InvalidOperationException("A background account-health batch remains held.", cyclePublicationFailure);
            if (profileWorkerStartFailure is not null || stoppingTask is { IsFaulted: true } or { IsCanceled: true })
                throw new InvalidOperationException("The previous background start/retirement remains held.", profileWorkerStartFailure);
            if (profileCapturePause is { } capturePause)
            {
                capturePause.ResumeRequested = true;
                return;
            }

            if (started)
            {
                return;
            }

            if (stoppingTask is { IsCompleted: false })
            {
                // A reattached view can request a restart before the old provider
                // cycle has drained. Start only after that worker has exited.
                restartAfterStop = true;
                return;
            }

            start = StartWorker();
        }
        CompleteWorkerStart(start);
    }

    private WorkerStart PrepareWorkerStartLocked()
    {
        var start = new WorkerStart(new CancellationTokenSource(), profileWorkerDiagnostic!);
        lifetimeCancellation = start.Lifetime;
        currentWorkerStart = start;
        worker = RunStartedWorkerAsync(start);
        started = true;
        return start;
    }

    private sealed class WorkerStart(CancellationTokenSource lifetime, ProfileWorkerDiagnostic diagnostic)
    {
        internal readonly CancellationTokenSource Lifetime = lifetime;
        internal readonly ProfileWorkerDiagnostic Diagnostic = diagnostic;
        internal readonly TaskCompletionSource Ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Exception? Failure;
    }

    private async Task RunStartedWorkerAsync(WorkerStart start)
    {
        await start.Ready.Task.ConfigureAwait(false);
        if (start.Failure is { } error)
        {
            start.Diagnostic.RecordBodyFailure(error);
            ExceptionDispatchInfo.Capture(error).Throw();
        }
        await RunAsync(start.Lifetime.Token).ConfigureAwait(false);
    }

    private void CompleteWorkerStart(WorkerStart start)
    {
        var prior = currentWorkerStartCallback.Value;
        var invocation = new InvocationMarker<BackgroundSyncRuntime>(this);
        currentWorkerStartCallback.Value = invocation;
        try
        {
            platformServices.NetworkAvailabilityChanged += OnNetworkAvailabilityChanged;
            platformServices.SystemSuspending += OnSystemSuspending;
            platformServices.SystemResumed += OnSystemResumed;
            Signal(BackgroundSyncSignal.Startup);
        }
        catch (Exception error)
        {
            start.Failure = error;
            lock (lifecycleLock) profileWorkerStartFailure ??= error;
            throw;
        }
        finally
        {
            lock (lifecycleLock) profileWorkerStarting = false;
            start.Ready.TrySetResult();
            invocation.End();
            currentWorkerStartCallback.Value = prior;
        }
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        RequireIndependentShutdown();
        Task stop;
        TaskCompletionSource begin;
        lock (lifecycleLock)
        {
            restartAfterStop = false;
            if (profileCapturePause is { } capturePause)
            {
                RefuseProfilePauseSelfWait(capturePause);
                capturePause.ResumeRequested = false;
                return capturePause.ActualStopJoin.WaitAsync(cancellationToken);
            }
            if (stoppingTask is { } pendingStop) return pendingStop.WaitAsync(cancellationToken);
            if (!started)
                return worker.IsCompleted ? worker.WaitAsync(cancellationToken)
                    : Task.FromException(new InvalidOperationException("The existing worker stop is unconfirmed."));
            started = false;
            begin = new(TaskCreationOptions.RunContinuationsAsynchronously);
            stop = StopWorkerAsync(worker, lifetimeCancellation!, begin.Task,
                currentWorkerStart?.Ready.Task ?? Task.CompletedTask,
                currentWorkerStart?.Diagnostic ?? profileWorkerDiagnostic);
            stoppingTask = stop;
        }
        begin.TrySetResult();
        return stop.WaitAsync(cancellationToken);
    }

    public Task QuiesceAsync(CancellationToken cancellationToken)
    {
        RequireIndependentShutdown();
        lock (lifecycleLock)
        {
            // Close Start before taking the stop snapshot. An already admitted
            // Start is joined below; a deferred restart is revoked here.
            quiescing = true;
            profileCaptureLifecycleRevision++;
            if (profileCapturePause is { } capturePause) capturePause.ResumeRequested = false;
            restartAfterStop = false;
        }

        return StopAsync(cancellationToken);
    }

    private async Task StopWorkerAsync(Task workerToWait, CancellationTokenSource workerLifetime,
        Task begin, Task startReady, ProfileWorkerDiagnostic? diagnostic)
    {
        Exception? first = null;
        void RecordRetirementFailure(Exception error)
        {
            first ??= error;
            diagnostic?.RecordRetirementFailure(error);
        }
        WorkerStart? restart = null;
        CancellationTokenSource? cycle = null;
        try
        {
            try { await begin.ConfigureAwait(false); } catch (Exception error) { first = error; }
            try { await startReady.ConfigureAwait(false); } catch (Exception error) { RecordRetirementFailure(error); }
            var priorCallback = currentWorkerRetirementCallback.Value;
            var invocation = new InvocationMarker<BackgroundSyncRuntime>(this);
            currentWorkerRetirementCallback.Value = invocation;
            try
            {
                try { platformServices.NetworkAvailabilityChanged -= OnNetworkAvailabilityChanged; }
                catch (Exception error) { RecordRetirementFailure(error); }
                try { platformServices.SystemSuspending -= OnSystemSuspending; }
                catch (Exception error) { RecordRetirementFailure(error); }
                try { platformServices.SystemResumed -= OnSystemResumed; }
                catch (Exception error) { RecordRetirementFailure(error); }
                try { workerLifetime.Cancel(); } catch (Exception error) { RecordRetirementFailure(error); }
            }
            finally { invocation.End(); currentWorkerRetirementCallback.Value = priorCallback; }
            try { await workerToWait.ConfigureAwait(false); }
            catch (OperationCanceledException) when (workerLifetime.IsCancellationRequested && cyclePublicationFailure is null) { }
            catch (Exception error) { first ??= error; }
        }
        finally
        {
            lock (lifecycleLock)
            {
                if (ReferenceEquals(lifetimeCancellation, workerLifetime))
                {
                    cycle = activeCycleCancellation;
                    activeCycleCancellation = null;
                    lifetimeCancellation = null;
                }
            }
            try { cycle?.Dispose(); } catch (Exception error) { RecordRetirementFailure(error); }
            try { workerLifetime.Dispose(); } catch (Exception error) { RecordRetirementFailure(error); }
            first = diagnostic?.FirstFailure ?? first;
            lock (lifecycleLock)
            {
                // A failed retirement stays in this exact cached stop slot.
                if (first is null)
                {
                    stoppingTask = null;
                    if (restartAfterStop && !quiescing && !disposed && profileCapturePause is null &&
                        heldCycleHealth is null && heldCompletionCycle is null && cyclePublicationFailure is null)
                    {
                        restartAfterStop = false;
                        restart = StartWorker();
                    }
                }
            }
            if (restart is not null)
                try { CompleteWorkerStart(restart); } catch (Exception error) { RecordRetirementFailure(error); }
        }
        // Prefer the exact original worker body A after every independently
        // attempted cleanup B. The diagnostic keeps all B outcomes as well.
        first = diagnostic?.FirstFailure ?? first;
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
    }

    public void Dispose()
    {
        RequireIndependentShutdown();
        lock (lifecycleLock)
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
            quiescing = true;
            profileCaptureLifecycleRevision++;
            if (profileCapturePause is { } capturePause) capturePause.ResumeRequested = false;
            restartAfterStop = false;
        }

        // Synchronous disposal cannot wait for an in-flight provider cycle, but
        // it must retain that join for a concurrent QuiesceAsync caller rather
        // than erase the started state and make shutdown appear complete.
        var stop = StopAsync(CancellationToken.None);
        _ = stop.ContinueWith(
            static completed => _ = completed.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        var prior = currentProfileWorker.Value;
        var diagnostic = profileWorkerDiagnostic;
        var invocation = new InvocationMarker<BackgroundSyncRuntime>(this);
        currentProfileWorker.Value = invocation;
        try { await RunWorkerBodyAsync(cancellationToken).ConfigureAwait(false); }
        catch (Exception error)
        {
            if (error is not OperationCanceledException || !cancellationToken.IsCancellationRequested || cyclePublicationFailure is not null)
                diagnostic?.RecordBodyFailure(error);
            throw;
        }
        finally { invocation.End(); currentProfileWorker.Value = prior; }
    }

    private async Task RunWorkerBodyAsync(CancellationToken cancellationToken)
    {
        var nextCheckAt = timeProvider.GetUtcNow();
        while (!cancellationToken.IsCancellationRequested)
        {
            BackgroundSyncSignal signal;
            try
            {
                signal = await WaitForSignalOrScheduleAsync(nextCheckAt, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested && cyclePublicationFailure is null)
            {
                break;
            }

            if (systemSuspended)
            {
                nextCheckAt = timeProvider.GetUtcNow() + options.MaximumIdleInterval;
                continue;
            }

            // The same actual worker and active-cycle cancellation own local
            // catch-up and the optional provider cycle. Local replay is useful
            // while offline, but suspension, connectivity changes, Stop and
            // profile capture still cancel and join its full task.
            using var cycleCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            lock (lifecycleLock)
            {
                if (activeCycleCancellation is not null)
                    throw new InvalidOperationException("The previous background cycle has not retired.");
                activeCycleCancellation = cycleCancellation;
            }
            try
            {
                if (sentActivationService is { IsEnabled: true } sent)
                {
                    if (syncCoordinator is not BackgroundSyncCoordinator sentCoordinator)
                        throw new InvalidOperationException(
                            "Local Sent checking requires the configured account coordinator.");
                    try
                    {
                        await sent.CatchUpAsync(sentCoordinator.RunLocalPendingSentTurnAsync,
                            cycleCancellation.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (
                        cancellationToken.IsCancellationRequested && cyclePublicationFailure is null)
                    {
                        break;
                    }
                    catch (OperationCanceledException) when (
                        cycleCancellation.IsCancellationRequested && cyclePublicationFailure is null)
                    {
                        // A network or suspend transition invalidated this turn.
                    }
                }
                if (replyWatchReceiveService is { IsEnabled: true } receiver)
                {
                    if (syncCoordinator is not BackgroundSyncCoordinator actualCoordinator)
                        throw new InvalidOperationException(
                            "Local reply catch-up requires the configured account coordinator.");
                    try
                    {
                        await receiver.CatchUpAsync(
                            actualCoordinator.RunLocalReplyWatchTurnAsync,
                            cycleCancellation.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (
                        cancellationToken.IsCancellationRequested && cyclePublicationFailure is null)
                    {
                        break;
                    }
                    catch (OperationCanceledException) when (
                        cycleCancellation.IsCancellationRequested && cyclePublicationFailure is null)
                    {
                        // A network or suspend transition invalidated this turn.
                    }
                }

                if (cycleCancellation.IsCancellationRequested ||
                    !platformServices.IsNetworkAvailable || systemSuspended)
                {
                    nextCheckAt = timeProvider.GetUtcNow() + options.MaximumIdleInterval;
                    continue;
                }

                try
                {
                    await RunDueAccountsAsync(signal, cycleCancellation.Token);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested && cyclePublicationFailure is null)
                {
                    break;
                }
                catch (OperationCanceledException) when (cyclePublicationFailure is null)
                {
                    // A connectivity or resume transition invalidated the active provider cycle.
                }
                catch (Exception exception) when (IsConfigurationStorageFailure(exception))
                {
                    // A delivery/observation failure is retained producer debt,
                    // never a storage scheduling retry that can replay native work.
                    lock (lifecycleLock)
                        if (cyclePublicationFailure is not null) ExceptionDispatchInfo.Capture(exception).Throw();
                    nextCheckAt = timeProvider.GetUtcNow() + options.MaximumIdleInterval;
                    continue;
                }

                try
                {
                    nextCheckAt = await FindNextCheckAtAsync(cancellationToken);
                }
                catch (Exception exception) when (IsConfigurationStorageFailure(exception))
                {
                    nextCheckAt = timeProvider.GetUtcNow() + options.MaximumIdleInterval;
                }
            }
            finally
            {
                lock (lifecycleLock)
                    if (ReferenceEquals(activeCycleCancellation, cycleCancellation))
                        activeCycleCancellation = null;
            }
        }
    }

    private async Task RunDueAccountsAsync(
        BackgroundSyncSignal signal,
        CancellationToken cancellationToken)
    {
        var accounts = await configurationStore.ListAsync(cancellationToken);
        var now = timeProvider.GetUtcNow();
        var dueAccounts = accounts
            .Where(account => IsDue(account, signal, now))
            .ToArray();
        if (dueAccounts.Length == 0)
            return;

        var completed = new Dictionary<string, SyncHealth>(StringComparer.Ordinal);
        var intake = new Dictionary<string, MailFutureRoutingIntakeObservation>(StringComparer.Ordinal);
        OriginalSubscriptionCompletionInvocation? completionInvocation=null;
        CleanupOutcomeNotificationStateStore? completionOwner;
        Func<OriginalSyncCycleResult,Task>? completionConsumer;
        lock(lifecycleLock)
        {
            completionOwner=completionNotificationOwner;
            completionConsumer=completionCycleConsumer;
        }
        Exception? first = null;
        try
        {
            if(completionOwner is not null && syncCoordinator is BackgroundSyncCoordinator)
                completionInvocation=await completionOwner.CreateOriginalCompletionInvocationAsync().ConfigureAwait(false);
            foreach (var account in dueAccounts)
            {
                cancellationToken.ThrowIfCancellationRequested();
                completed[account.AccountId] = completionInvocation is not null && syncCoordinator is BackgroundSyncCoordinator actualCoordinator
                    ? await actualCoordinator.SyncAccountWithOriginalCompletionAsync(account.AccountId,completionInvocation,cancellationToken)
                    : await syncCoordinator.SyncAccountAsync(account.AccountId,cancellationToken);
            }
            // Finish ALL ordinary due accounts first. A supplemental failure cannot
            // skip a later account's ordinary sync or erase already committed health.
            if (futureRoutingIntake is not null)
                foreach (var account in dueAccounts)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var delivered = false;
                    try
                    {
                        intake[account.AccountId] = await futureRoutingIntake.RunFutureRoutingIntakeAsync(
                            account.AccountId, completed[account.AccountId], cancellationToken).ConfigureAwait(false);
                        delivered = true;
                    }
                    finally
                    {
                        if (!delivered && futureRoutingIntake.ObserveFutureRoutingIntake(account.AccountId) is { } observation)
                            intake[account.AccountId] = observation;
                    }
                }
        }
        catch (Exception error) { first = error; }
        finally
        {
            // Earlier completed account facts survive a later error/cancellation.
            // The original worker owns one genuine awaited consumer on every exit.
            if (completed.Count > 0)
            {
                var immutable = new System.Collections.ObjectModel.ReadOnlyDictionary<string, SyncHealth>(completed);
                Func<IReadOnlyDictionary<string, SyncHealth>, Task>? consumer;
                var purposeResult=completionConsumer is null?null:new OriginalSyncCycleResult(immutable,completionInvocation);
                lock (lifecycleLock)
                {
                    if(purposeResult is null)heldCycleHealth=immutable;
                    else heldCompletionCycle=purposeResult;
                    consumer = cycleConsumer;
                }
                var receivedConsumerTask=false;
                try
                {
                    Task actual;
                    if(purposeResult is not null)
                        actual=completionConsumer!(purposeResult) ??
                            throw new InvalidOperationException("The background completion consumer returned no actual task.");
                    else
                    {
                        if (consumer is null)
                            throw new InvalidOperationException("No awaitable background account-health consumer is bound.");
                        actual=consumer(immutable) ??
                            throw new InvalidOperationException("The background result consumer returned no actual task.");
                    }
                    receivedConsumerTask=true;
                    await actual.ConfigureAwait(false);
                    lock (lifecycleLock)
                    {
                        heldCycleHealth=null;
                        heldCompletionCycle=null;
                    }
                }
                catch (Exception error)
                {
                    lock (lifecycleLock) cyclePublicationFailure ??= error;
                    profileWorkerDiagnostic?.RecordRetirementFailure(error);
                    // Preserve body A as first even if publication B fails.
                    first ??= error;
                }
                // Only a genuinely received/returned consumer Task permits
                // this negative settlement. Unknown callback reception retains
                // the original carrier and its actual native custody.
                if(receivedConsumerTask && completionInvocation is not null)
                    try {await completionOwner!.RejectOriginalCompletionInvocationAsync(completionInvocation).ConfigureAwait(false);}
                    catch(Exception error)
                    {
                        lock(lifecycleLock){cyclePublicationFailure??=error;heldCompletionCycle=purposeResult;}
                        profileWorkerDiagnostic?.RecordRetirementFailure(error);
                        first??=error;
                    }
                try { CycleCompleted?.Invoke(this, new BackgroundSyncCycleCompletedEventArgs(immutable)
                    { FutureRoutingIntake = new System.Collections.ObjectModel.ReadOnlyDictionary<string, MailFutureRoutingIntakeObservation>(intake) }); }
                catch (Exception error)
                {
                    lock (lifecycleLock)
                    {
                        cyclePublicationFailure ??= error;
                        if(purposeResult is null)heldCycleHealth = immutable;
                        else heldCompletionCycle=purposeResult;
                    }
                    profileWorkerDiagnostic?.RecordRetirementFailure(error);
                    first ??= error;
                }
            }
            else if(completionInvocation is not null)
            {
                // Retain the SAME original typed custody even when the first
                // account produced no health result. Failed/unknown cleanup is
                // not represented by an exception or numeric credit alone.
                var emptyResult=new OriginalSyncCycleResult(
                    new System.Collections.ObjectModel.ReadOnlyDictionary<string,SyncHealth>(completed),completionInvocation);
                lock(lifecycleLock)heldCompletionCycle=emptyResult;
                try
                {
                    await completionOwner!.RejectOriginalCompletionInvocationAsync(completionInvocation).ConfigureAwait(false);
                    lock(lifecycleLock)
                        if(ReferenceEquals(heldCompletionCycle,emptyResult))heldCompletionCycle=null;
                }
                catch(Exception error)
                {
                    first??=error;
                    lock(lifecycleLock)cyclePublicationFailure??=error;
                    profileWorkerDiagnostic?.RecordRetirementFailure(error);
                }
            }
        }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
    }

    private async Task<DateTimeOffset> FindNextCheckAtAsync(CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var accounts = await configurationStore.ListAsync(cancellationToken);
        var nextDueAt = accounts
            .Where(IsAutomaticCandidate)
            .Select(account => DueAt(account, now))
            .DefaultIfEmpty(now + options.MaximumIdleInterval)
            .Min();
        var minimum = now + options.MinimumPollInterval;
        var maximum = now + options.MaximumIdleInterval;
        return nextDueAt < minimum
            ? minimum
                : nextDueAt > maximum
                    ? maximum
                    : nextDueAt;
    }

    private static bool IsConfigurationStorageFailure(Exception exception) =>
        exception is InvalidDataException or IOException or UnauthorizedAccessException or InvalidOperationException;

    private bool IsDue(
        StoredImapSmtpAccount account,
        BackgroundSyncSignal signal,
        DateTimeOffset now)
    {
        if (!IsAutomaticCandidate(account))
        {
            return false;
        }

        if (signal == BackgroundSyncSignal.ConnectivityRestored &&
            account.Health?.State == SyncHealthState.Offline)
        {
            return true;
        }

        return DueAt(account, now) <= now;
    }

    private bool IsAutomaticCandidate(StoredImapSmtpAccount account)
    {
        if (!(account.SyncPolicy?.IsEnabled ?? true))
        {
            return false;
        }

        return account.Health?.State is not (
            SyncHealthState.AuthExpired or
            SyncHealthState.NeedsAppPassword or
            SyncHealthState.ServerRejected or
            SyncHealthState.ManualActionRequired or
            SyncHealthState.Paused);
    }

    private DateTimeOffset DueAt(StoredImapSmtpAccount account, DateTimeOffset now)
    {
        if (account.Health?.NextRetryAt is { } retryAt)
        {
            return retryAt;
        }

        var pollInterval = account.SyncPolicy?.PollInterval ?? ProductionDefaults.DefaultSyncPolicy.PollInterval;
        if (pollInterval < options.MinimumPollInterval)
        {
            pollInterval = options.MinimumPollInterval;
        }

        return account.Health?.LastAttemptAt is { } attemptedAt
            ? attemptedAt + pollInterval
            : now;
    }

    private async Task<BackgroundSyncSignal> WaitForSignalOrScheduleAsync(
        DateTimeOffset scheduledAt,
        CancellationToken cancellationToken)
    {
        var delay = scheduledAt - timeProvider.GetUtcNow();
        if (delay <= TimeSpan.Zero) return BackgroundSyncSignal.Schedule;

        var diagnostic = profileWorkerDiagnostic;
        var waitCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task<BackgroundSyncSignal>? signalTask = null;
        Task? delayTask = null;
        BackgroundSyncSignal? knownSignal = null;
        Exception? first = null;
        try
        {
            // Keep both actual children in the worker's scope even when creating
            // the timer or invoking cancellation callbacks throws.
            signalTask = signals.Reader.ReadAsync(waitCancellation.Token).AsTask();
            delayTask = Task.Delay(delay, timeProvider, waitCancellation.Token);
            var completed = await Task.WhenAny(signalTask, delayTask);
            waitCancellation.Cancel();
            try
            {
                // A simultaneous timer/channel completion must preserve the
                // signal that the channel may already have consumed.
                knownSignal = await signalTask;
            }
            catch (OperationCanceledException) when (
                ReferenceEquals(completed, delayTask) && !cancellationToken.IsCancellationRequested)
            {
                knownSignal = BackgroundSyncSignal.Schedule;
            }
        }
        catch (Exception error)
        {
            first = error;
            if (error is not OperationCanceledException || !cancellationToken.IsCancellationRequested || cyclePublicationFailure is not null)
                diagnostic?.RecordBodyFailure(error);
        }
        finally
        {
            try { waitCancellation.Cancel(); }
            catch (Exception error) { first ??= error; diagnostic?.RecordRetirementFailure(error); }
            if (signalTask is not null)
                try { await signalTask.ConfigureAwait(false); }
                catch (OperationCanceledException) when (waitCancellation.IsCancellationRequested) { }
                catch (Exception error) { first ??= error; diagnostic?.RecordRetirementFailure(error); }
            if (delayTask is not null)
                try { await delayTask.ConfigureAwait(false); }
                catch (OperationCanceledException) when (waitCancellation.IsCancellationRequested) { }
                catch (Exception error) { first ??= error; diagnostic?.RecordRetirementFailure(error); }
            try { waitCancellation.Dispose(); }
            catch (Exception error) { first ??= error; diagnostic?.RecordRetirementFailure(error); }
        }
        if (first is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
        return knownSignal ?? throw new InvalidOperationException("The background signal was not observed.");
    }

    private void OnNetworkAvailabilityChanged(
        object? sender,
        NetworkAvailabilityChangedEventArgs args)
    {
        CancelActiveCycle();
        Signal(args.IsAvailable
            ? BackgroundSyncSignal.ConnectivityRestored
            : BackgroundSyncSignal.ConnectivityLost);
    }

    private void OnSystemResumed(object? sender, SystemResumedEventArgs args)
    {
        systemSuspended = false;
        CancelActiveCycle();
        Signal(BackgroundSyncSignal.SystemResumed);
    }

    private void OnSystemSuspending(object? sender, EventArgs args)
    {
        systemSuspended = true;
        CancelActiveCycle();
        Signal(BackgroundSyncSignal.SystemSuspending);
    }

    private void CancelActiveCycle()
    {
        lock (lifecycleLock)
        {
            activeCycleCancellation?.Cancel();
        }
    }

    private void Signal(BackgroundSyncSignal signal) => signals.Writer.TryWrite(signal);

    private enum BackgroundSyncSignal
    {
        Startup,
        Schedule,
        ConnectivityLost,
        ConnectivityRestored,
        SystemSuspending,
        SystemResumed
    }
}
