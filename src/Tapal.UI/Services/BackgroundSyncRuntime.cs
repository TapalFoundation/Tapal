using System.Threading.Channels;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Platform;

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
}

public interface IBackgroundSyncRuntime
{
    bool IsRunning { get; }

    event EventHandler<BackgroundSyncCycleCompletedEventArgs>? CycleCompleted;

    void Start();

    Task StopAsync(CancellationToken cancellationToken);
}

public sealed class BackgroundSyncRuntime : IBackgroundSyncRuntime, IDisposable
{
    private readonly AccountConfigurationStore configurationStore;
    private readonly IBackgroundSyncCoordinator syncCoordinator;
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
    private bool started;
    private volatile bool systemSuspended;
    private bool disposed;

    public BackgroundSyncRuntime(
        AccountConfigurationStore configurationStore,
        IBackgroundSyncCoordinator syncCoordinator,
        IPlatformServices platformServices,
        BackgroundSyncRuntimeOptions? options = null,
        TimeProvider? timeProvider = null)
    {
        this.configurationStore = configurationStore;
        this.syncCoordinator = syncCoordinator;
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
        lock (lifecycleLock)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (started)
            {
                return;
            }

            started = true;
            lifetimeCancellation = new CancellationTokenSource();
            platformServices.NetworkAvailabilityChanged += OnNetworkAvailabilityChanged;
            platformServices.SystemSuspending += OnSystemSuspending;
            platformServices.SystemResumed += OnSystemResumed;
            worker = RunAsync(lifetimeCancellation.Token);
        }

        Signal(BackgroundSyncSignal.Startup);
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        Task workerToWait;
        lock (lifecycleLock)
        {
            if (!started)
            {
                return;
            }

            started = false;
            platformServices.NetworkAvailabilityChanged -= OnNetworkAvailabilityChanged;
            platformServices.SystemSuspending -= OnSystemSuspending;
            platformServices.SystemResumed -= OnSystemResumed;
            lifetimeCancellation?.Cancel();
            activeCycleCancellation?.Cancel();
            workerToWait = worker;
        }

        try
        {
            await workerToWait.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
        }
        finally
        {
            lock (lifecycleLock)
            {
                activeCycleCancellation?.Dispose();
                activeCycleCancellation = null;
                lifetimeCancellation?.Dispose();
                lifetimeCancellation = null;
            }
        }
    }

    public void Dispose()
    {
        lock (lifecycleLock)
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
            started = false;
            platformServices.NetworkAvailabilityChanged -= OnNetworkAvailabilityChanged;
            platformServices.SystemSuspending -= OnSystemSuspending;
            platformServices.SystemResumed -= OnSystemResumed;
            lifetimeCancellation?.Cancel();
            activeCycleCancellation?.Cancel();
        }
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        var nextCheckAt = timeProvider.GetUtcNow();
        while (!cancellationToken.IsCancellationRequested)
        {
            BackgroundSyncSignal signal;
            try
            {
                signal = await WaitForSignalOrScheduleAsync(nextCheckAt, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            if (!platformServices.IsNetworkAvailable || systemSuspended)
            {
                nextCheckAt = timeProvider.GetUtcNow() + options.MaximumIdleInterval;
                continue;
            }

            try
            {
                await RunDueAccountsAsync(signal, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (OperationCanceledException)
            {
                // A connectivity or resume transition invalidated the active provider cycle.
            }
            catch (Exception exception) when (IsConfigurationStorageFailure(exception))
            {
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
    }

    private async Task RunDueAccountsAsync(
        BackgroundSyncSignal signal,
        CancellationToken lifetimeToken)
    {
        var accounts = await configurationStore.ListAsync(lifetimeToken);
        var now = timeProvider.GetUtcNow();
        var dueAccounts = accounts
            .Where(account => IsDue(account, signal, now))
            .ToArray();
        if (dueAccounts.Length == 0)
        {
            return;
        }

        using var cycleCancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetimeToken);
        lock (lifecycleLock)
        {
            activeCycleCancellation?.Dispose();
            activeCycleCancellation = cycleCancellation;
        }

        var completed = new Dictionary<string, SyncHealth>(StringComparer.Ordinal);
        try
        {
            foreach (var account in dueAccounts)
            {
                cycleCancellation.Token.ThrowIfCancellationRequested();
                completed[account.AccountId] = await syncCoordinator.SyncAccountAsync(
                    account.AccountId,
                    cycleCancellation.Token);
            }
        }
        finally
        {
            lock (lifecycleLock)
            {
                if (ReferenceEquals(activeCycleCancellation, cycleCancellation))
                {
                    activeCycleCancellation = null;
                }
            }
        }

        if (completed.Count > 0)
        {
            CycleCompleted?.Invoke(
                this,
                new BackgroundSyncCycleCompletedEventArgs(completed));
        }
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
        if (delay <= TimeSpan.Zero)
        {
            return BackgroundSyncSignal.Schedule;
        }

        using var waitCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var signalTask = signals.Reader.ReadAsync(waitCancellation.Token).AsTask();
        var delayTask = Task.Delay(delay, timeProvider, waitCancellation.Token);
        var completed = await Task.WhenAny(signalTask, delayTask);
        waitCancellation.Cancel();
        try
        {
            // When the timer and channel complete together, WhenAny may report
            // the timer even though the channel already consumed a signal.
            return await signalTask;
        }
        catch (OperationCanceledException) when (
            ReferenceEquals(completed, delayTask) &&
            !cancellationToken.IsCancellationRequested)
        {
            return BackgroundSyncSignal.Schedule;
        }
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
