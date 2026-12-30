using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using Tapal.Data.Store;

namespace Tapal.App.Services;

// Physical custody only. The caller must already be inside a genuine private
// execution; this type cannot admit a writer, capture or restore operation.
internal sealed class ProfileDocumentBufferScope : IDisposable, IAsyncDisposable
{
    private readonly BufferGroup actual;
    private ProfileDocumentPhysicalScope<BufferGroup>? physical;
    private readonly ProfilePhysicalResourceLoan loan;
    private Exception? bodyFailure;
    private ProfileDocumentBufferScope(ProfilePhysicalResourceLoan loan, int maximumBuffers)
    { this.loan = loan; actual = new BufferGroup(maximumBuffers); }

    internal static ProfileDocumentBufferScope? ReserveOptional(int maximumBuffers = 8)
    {
        var loan = ProfileMutationDomain.CurrentPhysicalResources;
        if (loan is null) return null;
        var result = new ProfileDocumentBufferScope(loan, maximumBuffers);
        result.physical = ProfileDocumentPhysicalScope<BufferGroup>.ReserveFactory();
        result.physical.EstablishActual(result.actual);
        return result;
    }

    internal byte[] Produce(Func<byte[]> producer)
    {
        try
        {
            var slot = actual.Reserve(); // actual group was retained before this slot or array factory
            var value = producer();
            slot.Establish(value); // plain custody before any caller validation or callback
            return value;
        }
        catch (Exception body) { RecordBodyFailure(body); throw; }
    }

    internal async Task<byte[]> ProduceAsync(Func<Task<byte[]>> producer)
    {
        try
        {
            var slot = actual.Reserve();
            var task = producer();
            slot.Producer = task; // retain the exact producer before awaiting it
            var value = await task.ConfigureAwait(false);
            slot.Establish(value);
            return value;
        }
        catch (Exception body) { RecordBodyFailure(body); throw; }
    }

    internal void RecordBodyFailure(Exception error)
    {
        bodyFailure ??= error;
        physical!.RecordBodyFailure(error);
    }

    internal void Clear(byte[] bytes)
    {
        try { actual.Find(bytes).Close(); }
        catch (Exception retirement)
        {
            if (bodyFailure is not null) ProfileMutationDomain.RecordCurrentBodyFailure(bodyFailure);
            loan.RecordRetirementFailure(retirement);
            if (bodyFailure is null) throw;
        }
    }

    public void Dispose() => physical!.Dispose();
    public ValueTask DisposeAsync() => physical!.DisposeAsync();

    private sealed class BufferGroup : IDisposable, IAsyncDisposable
    {
        private readonly BufferSlot[] slots;
        private bool closing;
        internal BufferGroup(int maximum)
        {
            if (maximum is < 1 or > 264) throw new ArgumentOutOfRangeException(nameof(maximum));
            slots = new BufferSlot[maximum];
            for (var i = 0; i < slots.Length; i++) slots[i] = new BufferSlot();
        }
        internal BufferSlot Reserve()
        {
            if (closing) throw new InvalidOperationException("The actual document buffer owner is retiring.");
            foreach (var slot in slots)
                if (slot.CanReserve) { slot.Reserve(); return slot; }
            throw new InvalidOperationException("The actual document buffer owner is full.");
        }
        internal BufferSlot Find(byte[] value)
        {
            foreach (var slot in slots) if (ReferenceEquals(slot.Actual, value)) return slot;
            throw new InvalidOperationException("The exact document buffer was not produced by this owner.");
        }
        public void Dispose()
        {
            closing = true;
            Exception? first = null;
            foreach (var slot in slots)
                try { slot.Close(); } catch (Exception error) { first ??= error; }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        }
        public async ValueTask DisposeAsync()
        {
            closing = true;
            Exception? first = null;
            foreach (var slot in slots)
                try { await slot.CloseAsync().ConfigureAwait(false); }
                catch (Exception error) { first ??= error; }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        }
    }

    private sealed class BufferSlot
    {
        internal byte[]? Actual;
        internal Task<byte[]>? Producer;
        private TaskCompletionSource<bool>? retirement;
        private Exception? retirementFailure;
        private bool started;
        internal bool CanReserve => Actual is null && Producer is null &&
            (retirement is null || (retirement.Task.IsCompletedSuccessfully && retirementFailure is null));
        internal void Reserve()
        {
            // A failed zero retains this same cached task and concrete array;
            // successful slots alone may host a later, different actual array.
            retirement = new(TaskCreationOptions.RunContinuationsAsynchronously);
            started = false;
        }
        internal void Establish(byte[] value) => Actual = value;
        internal void Close()
        {
            if (retirement is null) return;
            if (started)
            {
                retirement.Task.GetAwaiter().GetResult();
                if (retirementFailure is { } prior) ExceptionDispatchInfo.Capture(prior).Throw();
                return;
            }
            started = true;
            try
            {
                if (Producer is { } producer)
                {
                    if (!producer.IsCompleted)
                        throw new InvalidOperationException("The actual document buffer producer is still running.");
                    if (producer.IsCompletedSuccessfully && Actual is null) Actual = producer.GetAwaiter().GetResult();
                }
                if (Actual is { } bytes) CryptographicOperations.ZeroMemory(bytes);
                Actual = null; Producer = null;
                retirement.TrySetResult(true);
            }
            catch (Exception error)
            {
                retirementFailure ??= error; // concrete first B before settling the cached attempt
                retirement.TrySetResult(false);
                throw;
            }
        }
        internal async ValueTask CloseAsync()
        {
            if (retirement is null) return;
            if (started)
            {
                await retirement.Task.ConfigureAwait(false);
                if (retirementFailure is { } prior) ExceptionDispatchInfo.Capture(prior).Throw();
                return;
            }
            started = true;
            try
            {
                if (Producer is { } producer)
                {
                    try { var value = await producer.ConfigureAwait(false); Actual ??= value; }
                    catch when (producer.IsFaulted || producer.IsCanceled) { /* The caller owns the producer's A. */ }
                }
                if (Actual is { } bytes) CryptographicOperations.ZeroMemory(bytes);
                Actual = null; Producer = null;
                retirement.TrySetResult(true);
            }
            catch (Exception error)
            {
                retirementFailure ??= error; // concrete first B before settling the cached attempt
                retirement.TrySetResult(false);
                throw;
            }
        }
    }
}
