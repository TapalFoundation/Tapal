namespace Tapal.Mcp;

public enum HelperAccessPermission
{
    Paused,
    Allowed,
    Unavailable
}

public interface IMcpRequestAdmission
{
    Task<HelperAccessPermission> ReadAsync(CancellationToken cancellationToken);
}

public sealed record HelperAccessSaveResult(HelperAccessPermission Permission, bool Succeeded);

public interface IHelperAccessPreferences : IMcpRequestAdmission
{
    Task<HelperAccessSaveResult> SaveAsync(bool allowHelpers, CancellationToken cancellationToken);
}

public static class HelperAccessAdmission
{
    public const string PausedMessage = "Helper access is paused in Tapal. Allow Helpers in Settings to accept new requests.";
    public const string UnavailableMessage = "Helper access settings could not be read. New helper requests are blocked.";

    public static string DenialMessage(HelperAccessPermission permission) =>
        permission == HelperAccessPermission.Paused ? PausedMessage : UnavailableMessage;
}

public enum HelperAccessFailure
{
    None,
    Read,
    Save,
    Start,
    Stop
}

public sealed record HelperAccessStatus(
    HelperAccessPermission Permission,
    bool ListenerRunning,
    Uri? Endpoint,
    HelperAccessFailure Failure);

/// <summary>Serializes startup and user intent. Tool operations do not retain this gate.</summary>
public sealed class HelperAccessCoordinator(
    IHelperAccessPreferences preferences,
    IMcpLoopbackServer listener) : IDisposable, IAsyncDisposable
{
    private int disposing;
    private readonly object shutdownGate = new();
    private readonly TaskCompletionSource shutdownCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool shutdownStarted;
    private Task? shutdownRunner;

    // Before Dispose is requested this remains pending. Success means the
    // reconciliation StopAsync joined the selected listener and its handlers.
    public Task ShutdownTask => shutdownCompletion.Task;
    private readonly SemaphoreSlim transitions = new(1, 1);

    public HelperAccessStatus Current { get; private set; } =
        new(HelperAccessPermission.Paused, false, null, HelperAccessFailure.None);

    public Task<HelperAccessStatus> InitializeAsync(CancellationToken cancellationToken) =>
        TransitionAsync(null, cancellationToken);

    public Task<HelperAccessStatus> SetAllowedAsync(bool allowed, CancellationToken cancellationToken) =>
        TransitionAsync(allowed, cancellationToken);

    private async Task<HelperAccessStatus> TransitionAsync(bool? allowed, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposing) != 0, this);
        await transitions.WaitAsync(cancellationToken);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref disposing) != 0, this);
            HelperAccessPermission permission;
            var failure = HelperAccessFailure.None;
            if (allowed.HasValue)
            {
                var saved = await preferences.SaveAsync(allowed.Value, cancellationToken);
                permission = saved.Permission;
                if (!saved.Succeeded)
                {
                    failure = HelperAccessFailure.Save;
                }
            }
            else
            {
                permission = await preferences.ReadAsync(cancellationToken);
                if (permission == HelperAccessPermission.Unavailable)
                {
                    failure = HelperAccessFailure.Read;
                }
            }

            // After publication, finish reconciling the listener even if the caller cancels.
            // A failed write may have committed: use its observed permission, never assume rollback.
            if (permission != HelperAccessPermission.Allowed)
            {
                try
                {
                    await listener.StopAsync(CancellationToken.None);
                }
                catch (Exception)
                {
                    if (failure == HelperAccessFailure.None)
                    {
                        failure = HelperAccessFailure.Stop;
                    }
                }
            }
            else if (failure == HelperAccessFailure.None && Volatile.Read(ref disposing) == 0)
            {
                try
                {
                    var started = await listener.StartAsync("127.0.0.1", 17873, CancellationToken.None);
                    if (!started.IsRunning)
                    {
                        failure = HelperAccessFailure.Start;
                    }
                }
                catch (Exception)
                {
                    failure = HelperAccessFailure.Start;
                }
            }

            Current = new(permission, listener.IsRunning, listener.Endpoint, failure);
            return Current;
        }
        finally
        {
            transitions.Release();
        }
    }
    // The application's exit owner is synchronous. Signal immediately without blocking its
    // dispatcher; retain shutdown for async owners/tests and never discard a faulted task.
    public void Dispose()
    {
        lock (shutdownGate)
        {
            if (shutdownStarted) return;
            shutdownStarted = true;
            Interlocked.Exchange(ref disposing, 1);
        }
        var runner = CompleteShutdownAsync();
        lock (shutdownGate)
        {
            shutdownRunner = runner;
        }
    }

    public async ValueTask DisposeAsync()
    {
        Dispose();
        await ShutdownTask.ConfigureAwait(false);
    }

    private async Task CompleteShutdownAsync()
    {
        try
        {
            await ShutdownAsync().ConfigureAwait(false);
            shutdownCompletion.TrySetResult();
        }
        catch (Exception exception)
        {
            try
            {
                Current = Current with
                {
                    ListenerRunning = listener.IsRunning,
                    Endpoint = listener.Endpoint,
                    Failure = HelperAccessFailure.Stop
                };
            }
            catch (Exception)
            {
                // Failure to inspect the listener must not strand shutdown waiters.
                Current = Current with { Failure = HelperAccessFailure.Stop };
            }
            shutdownCompletion.TrySetException(exception);
        }
    }

    private async Task ShutdownAsync()
    {
        // Stop the currently listening endpoint immediately, then reconcile any start
        // already admitted by the transition owner. Saved permission is unchanged.
        Exception? stopFailure = null;
        try { await listener.StopAsync(CancellationToken.None).ConfigureAwait(false); }
        catch (TimeoutException)
        {
            // Only the bounded caller wait is allowed to be transient. The
            // exact shared drain is joined after transition reconciliation.
        }
        catch (Exception exception) { stopFailure = exception; }
        await transitions.WaitAsync().ConfigureAwait(false);
        try
        {
            Exception? reconciliationFailure = null;
            try
            {
                await listener.StopAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // StopAsync bounds only this wait. The shared drain may still
                // own handlers and their DI dependencies; join it below.
            }
            catch (Exception exception) { reconciliationFailure = exception; }

            try { await listener.JoinStoppedAsync(CancellationToken.None).ConfigureAwait(false); }
            catch (Exception exception)
            {
                reconciliationFailure = reconciliationFailure is null
                    ? exception : new AggregateException(reconciliationFailure, exception);
            }

            // Preserve a non-timeout failure from the first stop even when a
            // later stop and drain join succeed. A second success proves the
            // work has ended, but does not erase that earlier failure.
            if (reconciliationFailure is not null)
                stopFailure = stopFailure is null ? reconciliationFailure
                    : new AggregateException(stopFailure, reconciliationFailure);
            Current = Current with
            {
                ListenerRunning = listener.IsRunning,
                Endpoint = listener.Endpoint,
                Failure = stopFailure is not null ? HelperAccessFailure.Stop
                    : Current.Failure == HelperAccessFailure.Stop ? HelperAccessFailure.None : Current.Failure
            };
        }
        finally
        {
            transitions.Release();
        }
        if (stopFailure is not null)
            throw new InvalidOperationException("Helper listener shutdown did not complete cleanly.", stopFailure);
    }
}
