namespace Tapal.Data.Store;

/// <summary>Finite custody of actual physical resources and their one real retirement attempt.</summary>
/// <remarks>This owner grants no mutation, read, snapshot, restore or replay authority.</remarks>
public sealed class ProfilePhysicalResourceLoan : IAsyncDisposable
{
    private const int MaximumPhysicalOwners = 64;
    private readonly object gate = new();
    private readonly Dictionary<IAsyncDisposable, Task?> resources = new(MaximumPhysicalOwners, ReferenceEqualityComparer.Instance);
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<IAsyncDisposable, Task> actualRetirements = new();
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<IAsyncDisposable, IAsyncDisposable> physicalAliases = new();
    private readonly List<IAsyncDisposable> acquisitionOrder = new(MaximumPhysicalOwners);
    private readonly Action<Exception> recordRetirement;
    private Exception? firstRetirementFailure;
    private Task? close;

    public ProfilePhysicalResourceLoan(Action<Exception> recordRetirement)
    {
        ArgumentNullException.ThrowIfNull(recordRetirement);
        this.recordRetirement = recordRetirement;
    }

    public Exception? FirstRetirementFailure { get { lock (gate) return firstRetirementFailure; } }

    // Diagnostics only. Actual owners and their cached retirement attempts remain
    // in this loan; reporting a failure never supplies retirement confirmation.
    public void RecordRetirementFailure(Exception error)
    {
        ArgumentNullException.ThrowIfNull(error);
        lock (gate) firstRetirementFailure ??= error;
        try { recordRetirement(error); }
        catch (Exception) { /* The retained first B survives observer failure. */ }
    }

    internal void BindPhysicalAlias(IAsyncDisposable actual, IAsyncDisposable actualOwner)
    {
        lock (gate)
        {
            if (!resources.ContainsKey(actualOwner))
                throw new InvalidOperationException("The physical factory owner was not retained before acquisition.");
            physicalAliases.Add(actual, actualOwner);
        }
    }

    public void Retain(IAsyncDisposable actual)
    {
        ArgumentNullException.ThrowIfNull(actual);
        lock (gate)
        {
            if (physicalAliases.TryGetValue(actual, out var original)) actual = original;
            if (resources.ContainsKey(actual) || actualRetirements.TryGetValue(actual, out _)) return;
            if (close is not null || resources.Count >= MaximumPhysicalOwners)
                throw new InvalidOperationException("Physical resource admission is closed or full.");
            // The fixed-capacity list needs no growth after native work starts.
            // Failed dictionary insertion leaves the existing owners unchanged.
            resources.Add(actual, null);
            acquisitionOrder.Add(actual);
        }
    }

    public Task RetireAsync(IAsyncDisposable actual)
    {
        TaskCompletionSource admitted;
        lock (gate)
        {
            if (physicalAliases.TryGetValue(actual, out var original)) actual = original;
            if (!resources.TryGetValue(actual, out var existing))
            {
                if (actualRetirements.TryGetValue(actual, out var retired))
                {
                    return retired;
                }
                throw new InvalidOperationException("The exact physical resource is not retained by this loan.");
            }
            if (existing is not null) return existing;
            admitted = new(TaskCreationOptions.RunContinuationsAsynchronously);
            actualRetirements.Add(actual, admitted.Task);
            resources[actual] = admitted.Task; // retained before DisposeAsync or callbacks
        }
        _ = RetireCoreAsync(actual, admitted);
        return admitted.Task;
    }

    public void RetireSynchronously(IAsyncDisposable actual)
    {
        TaskCompletionSource admitted;
        lock (gate)
        {
            if (physicalAliases.TryGetValue(actual, out var original)) actual = original;
            if (!resources.TryGetValue(actual, out var existing))
            {
                if (!actualRetirements.TryGetValue(actual, out existing))
                    throw new InvalidOperationException("The exact physical resource is not retained by this loan.");
            }
            if (existing is not null)
            {
                if (!existing.IsCompleted)
                    throw new InvalidOperationException("The actual asynchronous retirement is still running.");
                existing.GetAwaiter().GetResult();
                return;
            }
            if (actual is not IDisposable)
                throw new InvalidOperationException("This physical resource has no synchronous retirement API.");
            admitted = new(TaskCreationOptions.RunContinuationsAsynchronously);
            actualRetirements.Add(actual, admitted.Task);
            resources[actual] = admitted.Task;
        }
        try
        {
            ((IDisposable)actual).Dispose();
            lock (gate) { resources.Remove(actual); acquisitionOrder.Remove(actual); }
            admitted.TrySetResult();
        }
        catch (Exception error)
        {
            lock (gate) firstRetirementFailure ??= error;
            try { recordRetirement(error); }
            catch (Exception) { /* The exact failed physical owner remains held. */ }
            finally { admitted.TrySetException(error); }
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
        }
    }

    private async Task RetireCoreAsync(IAsyncDisposable actual, TaskCompletionSource completion)
    {
        try
        {
            await actual.DisposeAsync().ConfigureAwait(false);
            lock (gate)
            {
                resources.Remove(actual);
                acquisitionOrder.Remove(actual);
            }
            completion.TrySetResult();
        }
        catch (Exception error)
        {
            // Plain first-known storage precedes a potentially fallible observer.
            // This exact failed object and its actual retirement Task remain in
            // the registry. No retry or nominal confirmation can erase that debt.
            lock (gate) firstRetirementFailure ??= error;
            try { recordRetirement(error); }
            catch (Exception) { /* An observer cannot detach the already retained native debt. */ }
            finally { completion.TrySetException(error); }
        }
    }

    // Synchronous callers may retire only actual synchronous resources. Never
    // block an unfinished async producer or repeat a failed physical close.
    public void DisposeSynchronously()
    {
        IAsyncDisposable[] actual;
        TaskCompletionSource admitted;
        lock (gate)
        {
            if (close is not null)
            {
                if (!close.IsCompleted)
                    throw new InvalidOperationException("The actual physical retirement is still running.");
                close.GetAwaiter().GetResult(); return;
            }
            actual = acquisitionOrder.AsEnumerable().Reverse().ToArray();
            admitted = new(TaskCreationOptions.RunContinuationsAsynchronously);
            close = admitted.Task;
        }
        foreach (var resource in actual)
            try { RetireSynchronously(resource); }
            catch (Exception error)
            {
                lock (gate) firstRetirementFailure ??= error;
                try { recordRetirement(error); } catch (Exception) { }
            }
        Exception? first; lock (gate) first = firstRetirementFailure;
        if (first is null) admitted.TrySetResult();
        else
        {
            admitted.TrySetException(first);
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
        }
    }

    public ValueTask DisposeAsync()
    {
        TaskCompletionSource admitted;
        IAsyncDisposable[] actual;
        lock (gate)
        {
            if (close is not null) return new(close);
            admitted = new(TaskCreationOptions.RunContinuationsAsynchronously);
            actual = acquisitionOrder.AsEnumerable().Reverse().ToArray();
            close = admitted.Task;
        }
        _ = CloseAsync(actual, admitted);
        return new(admitted.Task);
    }

    private async Task CloseAsync(IAsyncDisposable[] actual, TaskCompletionSource completion)
    {
        foreach (var resource in actual)
            try { await RetireAsync(resource).ConfigureAwait(false); }
            catch (Exception error)
            {
                // Admission itself may fail before the actual retirement task
                // starts. That failure must also prevent lower exclusion from
                // retiring while the exact resource is still in this registry.
                lock (gate) firstRetirementFailure ??= error;
                try { recordRetirement(error); }
                catch (Exception) { /* The exact resource and failure remain held. */ }
            }
        Exception? first;
        lock (gate) first = firstRetirementFailure;
        if (first is null) completion.TrySetResult(); else completion.TrySetException(first);
    }
}
