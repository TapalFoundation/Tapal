namespace Tapal.Data.Store;

// This slot is retained before acquisition starts. Successful contention-attempt
// close clears only that exact handle. Failed close keeps it and forbids a retry.
internal sealed class ProfileDatabaseLifecycleResourceSlot : IAsyncDisposable
{
    private readonly object gate = new();
    private readonly TaskCompletionSource retired = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Action<Exception> recordRetirement;
    private readonly ProfilePhysicalResourceLoan physicalDependencies;
    private readonly Func<Task>? retireActualHigherOwners;
    private readonly Action? retireActualHigherOwnersSynchronously;
    private FileStream? actual;
    private Exception? retirementFailure;
    private bool closing;

    internal ProfileDatabaseLifecycleResourceSlot(Action<Exception> recordRetirement,
        ProfilePhysicalResourceLoan physicalDependencies, Func<Task>? retireActualHigherOwners = null,
        Action? retireActualHigherOwnersSynchronously = null)
    {
        this.recordRetirement = recordRetirement;
        this.physicalDependencies = physicalDependencies;
        this.retireActualHigherOwners = retireActualHigherOwners;
        this.retireActualHigherOwnersSynchronously = retireActualHigherOwnersSynchronously;
    }

    internal void RetainActual(FileStream resource)
    {
        lock (gate)
        {
            if (closing || retirementFailure is not null || actual is not null)
                throw new InvalidOperationException("The lifecycle descriptor slot is not available.");
            actual = resource; // plain strong custody before native callbacks
        }
    }

    internal void ConfirmAttemptRetired(FileStream resource)
    {
        lock (gate)
        {
            if (!ReferenceEquals(actual, resource) || retirementFailure is not null)
                throw new InvalidOperationException("A different or uncertain descriptor cannot be confirmed retired.");
            actual = null; // called only after the actual lower DisposeAsync succeeded
        }
    }

    internal void RecordRetirementFailure(Exception error)
    {
        lock (gate) { retirementFailure ??= error; closing = true; }
        try { recordRetirement(error); }
        finally { retired.TrySetException(retirementFailure!); }
    }

    public ValueTask DisposeAsync()
    {
        FileStream? captured;
        lock (gate)
        {
            if (closing) return new(retired.Task);
            closing = true; captured = actual;
        }
        _ = RetireAsync(captured);
        return new(retired.Task);
    }

    internal void DisposeSynchronously()
    {
        FileStream? captured;
        lock (gate)
        {
            if (closing)
            {
                if (!retired.Task.IsCompleted)
                    throw new InvalidOperationException("The actual lifecycle retirement is still running.");
                retired.Task.GetAwaiter().GetResult(); return;
            }
            closing = true; captured = actual;
        }
        try
        {
            retireActualHigherOwnersSynchronously?.Invoke();
            physicalDependencies.DisposeSynchronously();
            captured?.Dispose();
            lock (gate) actual = null;
            retired.TrySetResult();
        }
        catch (Exception error)
        {
            try { RecordRetirementFailure(error); } catch (Exception) { }
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
        }
    }

    private async Task RetireAsync(FileStream? captured)
    {
        try
        {
            // This is an actual dependency retirement, never a caller-supplied
            // confirmation. Failed SQLite/helper retirement retains this native
            // descriptor even when an outer owner closes its registry first.
            if (retireActualHigherOwners is not null)
                await retireActualHigherOwners().ConfigureAwait(false);
            await physicalDependencies.DisposeAsync().ConfigureAwait(false);
            if (captured is not null) await captured.DisposeAsync().ConfigureAwait(false);
            lock (gate) actual = null;
            retired.TrySetResult();
        }
        catch (Exception error)
        {
            try { RecordRetirementFailure(error); }
            catch (Exception) { /* The exact descriptor, raw failure and settlement retain custody. */ }
        }
    }
}
