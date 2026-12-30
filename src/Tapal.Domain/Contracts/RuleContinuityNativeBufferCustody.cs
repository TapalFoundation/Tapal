using System.Runtime.ExceptionServices;
using System.Security.Cryptography;

namespace Tapal.Core.Contracts;

// Private resource ownership only. These slots never grant a native receipt,
// continuity, profile creation, restore, read or effect permission.
internal sealed class RuleContinuityNativeBufferCustody : IAsyncDisposable
{
    private const int MaximumRetainedBuffers = 64;
    private static readonly AsyncLocal<FactoryFrame?> CurrentFactory = new();
    private readonly object gate = new();
    private readonly HashSet<Slot> buffers = new();
    private Task? close;
    private Task? actualCloseRunner;
    private Exception? firstRetirementFailure;

    internal Slot Reserve()
    {
        lock (gate)
        {
            if (close is not null || buffers.Count >= MaximumRetainedBuffers)
                throw new InvalidOperationException("Rules native buffer custody is held.");
            var slot = new Slot(this);
            buffers.Add(slot);
            return slot;
        }
    }

    private void RecordRetirementFailure(Exception error)
    { lock (gate) firstRetirementFailure ??= error; }

    private void ConfirmRetired(Slot actual)
    { lock (gate) buffers.Remove(actual); }

    private void RequireNotCurrentFactory()
    {
        for (var current = CurrentFactory.Value; current is not null; current = current.Previous)
            lock (gate)
                if (ReferenceEquals(current.Owner, this) && buffers.Contains(current.Actual) &&
                    current.Actual.IsActualFrame(current) &&
                    !current.Actual.FactorySettlement.Task.IsCompleted)
                    throw new InvalidOperationException("Rules buffer close cannot wait for its own factory.");
    }

    public ValueTask DisposeAsync()
    {
        RequireNotCurrentFactory();
        TaskCompletionSource? start = null;
        Slot[]? actual = null;
        Task retained;
        lock (gate)
        {
            if (close is null)
            {
                actual = buffers.ToArray();
                start = new(TaskCreationOptions.RunContinuationsAsynchronously);
                close = start.Task;
            }
            retained = close;
        }
        if (start is not null) actualCloseRunner = CloseActualAsync(actual!, start);
        return new(retained);
    }

    private async Task CloseActualAsync(Slot[] actual, TaskCompletionSource completion)
    {
        Exception? first = null;
        try
        {
            foreach (var slot in actual)
                try { await slot.DisposeAsync().ConfigureAwait(false); }
                catch (Exception error) { first ??= error; }
            lock (gate) first = firstRetirementFailure ?? first;
            if (first is null) completion.TrySetResult();
            else completion.TrySetException(first);
        }
        catch (Exception error)
        {
            RecordRetirementFailure(error);
            completion.TrySetException(first ?? error);
        }
    }

    private sealed class FactoryFrame(RuleContinuityNativeBufferCustody owner,
        Slot actual, FactoryFrame? previous)
    {
        internal readonly RuleContinuityNativeBufferCustody Owner = owner;
        internal readonly Slot Actual = actual;
        internal readonly FactoryFrame? Previous = previous;
    }

    internal sealed class Slot(RuleContinuityNativeBufferCustody owner) : IAsyncDisposable
    {
        private readonly object gate = new();
        internal readonly TaskCompletionSource FactorySettlement =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource closeCompletion =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private FactoryFrame? actualFrame;
        private Func<byte[]?>? actualFactory;
        private byte[]? actualBytes;
        private bool factoryStarted;
        private Task? close;
        private Task? actualCloseRunner;
        private Exception? factoryRetirementFailure;
        internal bool IsActualFrame(object candidate) => ReferenceEquals(actualFrame, candidate);

        internal byte[]? Capture(Func<byte[]?> factory)
        {
            ArgumentNullException.ThrowIfNull(factory);
            var previous = CurrentFactory.Value;
            var frame = new FactoryFrame(owner, this, previous);
            lock (gate)
            {
                if (close is not null || factoryStarted)
                    throw new InvalidOperationException("Rules buffer factory is already assigned or closing.");
                actualFrame = frame;
                actualFactory = factory;
                factoryStarted = true;
            }
            Exception? first = null;
            try
            {
                CurrentFactory.Value = frame;
                // The real slot is already strongly registered. Assignment is
                // immediate, before late ownership/format validation can fail.
                actualBytes = actualFactory();
            }
            catch (Exception body) { first = body; }
            finally
            {
                try { CurrentFactory.Value = previous; }
                catch (Exception retirement)
                {
                    factoryRetirementFailure ??= retirement;
                    owner.RecordRetirementFailure(retirement);
                    first ??= retirement;
                }
                finally
                {
                    if (factoryRetirementFailure is null) FactorySettlement.TrySetResult();
                    else FactorySettlement.TrySetException(factoryRetirementFailure);
                }
            }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
            return actualBytes;
        }

        internal void TransferActualToCaller(byte[] actual)
        {
            // A returned copy is caller-owned by the established public API.
            // The actual SourceInspection caller reserves its own slot first.
            lock (owner.gate)
            {
                if (owner.close is not null)
                    throw new InvalidOperationException("Rules buffer transfer is held.");
                lock (gate)
                {
                    if (close is not null || !FactorySettlement.Task.IsCompletedSuccessfully ||
                        !ReferenceEquals(actualBytes, actual))
                        throw new InvalidOperationException("Rules buffer transfer is unconfirmed.");
                    actualBytes = null;
                    actualFactory = null;
                }
                owner.buffers.Remove(this);
            }
        }

        private (Task Retained, bool Start) ReserveClose()
        {
            owner.RequireNotCurrentFactory();
            lock (gate)
            {
                if (close is not null) return (close, false);
                if (!factoryStarted) FactorySettlement.TrySetResult();
                close = closeCompletion.Task;
                return (close, true);
            }
        }

        public ValueTask DisposeAsync()
        {
            var reserved = ReserveClose();
            if (reserved.Start) actualCloseRunner = CloseActualAsync();
            return new(reserved.Retained);
        }

        internal void DisposeSynchronous()
        {
            owner.RequireNotCurrentFactory();
            lock (gate)
                if (factoryStarted && !FactorySettlement.Task.IsCompleted)
                    throw new InvalidOperationException("Rules buffer factory settlement is still pending.");
            var reserved = ReserveClose();
            if (reserved.Start) actualCloseRunner = CloseActualAsync();
            if (reserved.Retained.Exception is { } failure)
                ExceptionDispatchInfo.Capture(failure.InnerException ?? failure).Throw();
            if (!reserved.Retained.IsCompletedSuccessfully)
                throw new InvalidOperationException("Rules buffer retirement is still pending.");
        }

        private async Task CloseActualAsync()
        {
            Exception? first = null;
            try
            {
                try { await FactorySettlement.Task.ConfigureAwait(false); }
                catch (Exception error) { first = error; }
                try { if (actualBytes is not null) CryptographicOperations.ZeroMemory(actualBytes); }
                catch (Exception error) { first ??= error; }
                if (first is not null)
                {
                    owner.RecordRetirementFailure(first);
                    closeCompletion.TrySetException(first);
                    return; // Keep the exact buffer/factory/frame and failed task.
                }
                lock (gate) { actualBytes = null; actualFactory = null; }
                owner.ConfirmRetired(this);
                closeCompletion.TrySetResult();
            }
            catch (Exception error)
            {
                owner.RecordRetirementFailure(error);
                closeCompletion.TrySetException(first ?? error);
            }
        }
    }
}
