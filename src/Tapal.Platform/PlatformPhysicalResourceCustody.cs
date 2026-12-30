using System.Runtime.ExceptionServices;

namespace Tapal.Platform;

// Internal resource custody, never profile-read, creation or restore authority.
// The actual parent reserves a slot before creating a native/helper resource.
internal sealed class PlatformPhysicalResourceCustody : IAsyncDisposable
{
    private const int MaximumResources = 32;
    private readonly object gate = new();
    private readonly List<Slot> resources = new();
    private Task? close;
    private Exception? firstRetirementFailure;

    internal void RecordRetirementFailure(Exception error)
    {
        lock (gate) firstRetirementFailure ??= error;
    }

    internal Slot Reserve()
    {
        lock (gate)
        {
            if (close is not null || resources.Count >= MaximumResources)
                throw new InvalidOperationException("Physical helper resource admission is held.");
            var slot = new Slot(this);
            resources.Add(slot);
            return slot;
        }
    }

    private void ConfirmRetired(Slot slot)
    {
        lock (gate) resources.Remove(slot);
    }

    public ValueTask DisposeAsync()
    {
        TaskCompletionSource<bool>? start = null;
        Slot[]? actual = null;
        Task retained;
        lock (gate)
        {
            if (close is null)
            {
                actual = resources.ToArray(); // allocate before publishing a close promise
                start = new(TaskCreationOptions.RunContinuationsAsynchronously);
                close = start.Task;
            }
            retained = close;
        }
        if (start is not null) _ = CloseActualAsync(actual!, start);
        return new(retained);
    }

    private async Task CloseActualAsync(Slot[] actual, TaskCompletionSource<bool> completion)
    {
        Exception? first = null;
        // These helpers are independent. The encompassing marker/native owner
        // may release its lower exclusion only after this exact join succeeds.
        for (var index = actual.Length - 1; index >= 0; index--)
        {
            try { await actual[index].DisposeAsync().ConfigureAwait(false); }
            catch (Exception error) { first ??= error; }
        }
        lock (gate) first = firstRetirementFailure ?? first;
        if (first is null) completion.TrySetResult(true);
        else completion.TrySetException(first);
    }

    internal sealed class Slot(PlatformPhysicalResourceCustody owner) : IAsyncDisposable
    {
        private readonly object gate = new();
        private IAsyncDisposable? asynchronous;
        private IDisposable? synchronous;
        private Action? cleanup;
        private Task? close;

        internal void AdoptAsync(IAsyncDisposable actual)
        {
            lock (gate)
            {
                if (close is not null || asynchronous is not null || synchronous is not null || cleanup is not null)
                    throw new InvalidOperationException("Physical resource slot is already assigned.");
                asynchronous = actual;
            }
        }

        internal void AdoptSync(IDisposable actual)
        {
            lock (gate)
            {
                if (close is not null || asynchronous is not null || synchronous is not null || cleanup is not null)
                    throw new InvalidOperationException("Physical resource slot is already assigned.");
                synchronous = actual;
            }
        }

        internal void AdoptCleanup(Action actualCleanup)
        {
            lock (gate)
            {
                if (close is not null || asynchronous is not null || synchronous is not null || cleanup is not null)
                    throw new InvalidOperationException("Physical resource slot is already assigned.");
                cleanup = actualCleanup;
            }
        }

        internal void TransferHandleToActualStream(Microsoft.Win32.SafeHandles.SafeFileHandle handle,
            FileStream stream, Slot actualStreamSlot)
        {
            // The concrete FileStream now owns this exact handle, and its slot
            // was reserved before construction. No path, Boolean or caller ACK
            // substitutes for those actual resource references.
            lock (actualStreamSlot.gate)
                if (!ReferenceEquals(actualStreamSlot.asynchronous, stream) ||
                    !ReferenceEquals(stream.SafeFileHandle, handle))
                    throw new InvalidOperationException("Physical handle transfer is unconfirmed.");
            lock (gate)
            {
                if (close is not null || !ReferenceEquals(synchronous, handle))
                    throw new InvalidOperationException("Physical handle transfer is unconfirmed.");
                synchronous = null;
            }
            owner.ConfirmRetired(this);
        }

        internal void TransferActualStreamToRetainedCaller(FileStream stream)
        {
            // Only the private creation helper calls this after its caller's
            // genuine physical loan has retained that same stream.
            lock (gate)
            {
                if (close is not null || !ReferenceEquals(asynchronous, stream))
                    throw new InvalidOperationException("Physical stream transfer is unconfirmed.");
                asynchronous = null;
            }
            owner.ConfirmRetired(this);
        }

        public ValueTask DisposeAsync()
        {
            var reserved = ReserveClose();
            if (reserved.Start is not null) _ = CloseActualAsync(reserved.Start);
            return new(reserved.Task);
        }

        internal void DisposeSynchronous()
        {
            lock (gate)
                if (asynchronous is not null)
                    throw new InvalidOperationException("An asynchronous source helper cannot close synchronously.");
            var reserved = ReserveClose();
            if (reserved.Start is not null) CloseActualSynchronous(reserved.Start);
            // The synchronous helper's actual attempt settles before this point.
            // Never bridge an asynchronous producer or retry a failed attempt.
            if (reserved.Task.Exception is { } failure)
                ExceptionDispatchInfo.Capture(failure.InnerException ?? failure).Throw();
            if (!reserved.Task.IsCompletedSuccessfully)
                throw new InvalidOperationException("Physical helper retirement is unconfirmed.");
        }

        private (Task Task, TaskCompletionSource<bool>? Start) ReserveClose()
        {
            lock (gate)
            {
                if (close is not null) return (close, null);
                var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                close = completion.Task;
                return (close, completion);
            }
        }

        private async Task CloseActualAsync(TaskCompletionSource<bool> completion)
        {
            try
            {
                if (asynchronous is { } actual) await actual.DisposeAsync().ConfigureAwait(false);
                else { synchronous?.Dispose(); cleanup?.Invoke(); }
                ConfirmActualClose(completion);
            }
            catch (Exception error) { owner.RecordRetirementFailure(error); completion.TrySetException(error); }
        }

        private void CloseActualSynchronous(TaskCompletionSource<bool> completion)
        {
            try { synchronous?.Dispose(); cleanup?.Invoke(); ConfirmActualClose(completion); }
            catch (Exception error) { owner.RecordRetirementFailure(error); completion.TrySetException(error); }
        }

        private void ConfirmActualClose(TaskCompletionSource<bool> completion)
        {
            // Keep both the actual reference and failed promise on uncertainty.
            // Clearing/removal follows confirmed actual retirement only.
            lock (gate) { asynchronous = null; synchronous = null; cleanup = null; }
            owner.ConfirmRetired(this);
            completion.TrySetResult(true);
        }
    }
}
