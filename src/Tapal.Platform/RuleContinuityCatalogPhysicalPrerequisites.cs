using System.Security.Cryptography;
using Tapal.Core.Contracts;

namespace Tapal.Platform;

// Actual resource custody only. The genuine Data producer retains this memory
// owner before native acquisition starts; neither its binding nor its presence
// issues a profile, marker, fence, restore or effect acknowledgement.
internal sealed class RuleContinuityCatalogPhysicalPrerequisites : IAsyncDisposable
{
    private readonly DesktopRuleContinuityNativeBacking backing;
    private readonly PlatformPhysicalResourceCustody buffers = new();
    private readonly Dictionary<byte[], PlatformPhysicalResourceCustody.Slot> actualBuffers =
        new(16, ReferenceEqualityComparer.Instance);
    private readonly object gate = new();
    private static readonly AsyncLocal<ProducerFrame?> currentProducer = new();
    private ProducerFrame? producerFrame;
    private Task? producer;
    private RuleContinuityNativeAcquisitionCustody? acquisition;
    private RuleContinuityMarkerFileSession? marker;
    private Task? markerRetirement;
    private Task? close;
    private Action? requireLowerPhysicalRetirement;

    internal RuleContinuityCatalogPhysicalPrerequisites(DesktopRuleContinuityNativeBacking actualBacking)
    { backing = actualBacking; }

    internal void RetainLowerPhysicalRetirementGuard(Action actualGuard)
    {
        ArgumentNullException.ThrowIfNull(actualGuard);
        lock (gate)
        {
            if (producer is not null || close is not null || requireLowerPhysicalRetirement is not null)
                throw new InvalidOperationException("Catalog physical retirement dependency is already admitted or closing.");
            requireLowerPhysicalRetirement = actualGuard;
        }
    }

    internal Task<T> RunProducerAsync<T>(Func<Task<T>> actualProducer)
    {
        ArgumentNullException.ThrowIfNull(actualProducer);
        lock (gate)
        {
            if (producer is not null || close is not null)
                throw new InvalidOperationException("Catalog prerequisite producer is already admitted or closing.");
            var start = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var frame = new ProducerFrame(this, currentProducer.Value);
            var actual = RunActualAsync(start.Task, frame, actualProducer);
            producerFrame = frame;
            producer = actual; // cached actual promise before releasing its start
            start.TrySetResult(true);
            return actual;
        }
    }

    private async Task<T> RunActualAsync<T>(Task start, ProducerFrame frame, Func<Task<T>> actualProducer)
    {
        await start.ConfigureAwait(false);
        T? result = default; Exception? first = null;
        try
        {
            frame.Active = true;
            currentProducer.Value = frame;
            result = await actualProducer().ConfigureAwait(false);
        }
        catch (Exception error) { first = error; }
        finally
        {
            frame.Active = false;
            try { currentProducer.Value = frame.Parent; }
            catch (Exception error) { first ??= error; buffers.RecordRetirementFailure(error); }
        }
        if (first is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
        return result!;
    }

    internal void RecordRetirementFailure(Exception error) => buffers.RecordRetirementFailure(error);

    internal Task<RuleContinuityNativeLease> AcquireNativeAsync(RuleContinuityProfileBinding binding)
    {
        RequireCurrentProducer();
        lock (gate)
        {
            if (close is not null || acquisition is not null)
                throw new InvalidOperationException("Catalog native acquisition is already admitted or closing.");
            // Reserve is memory-only. Store the genuine acquisition owner before
            // its registered factory can create any OS/native resource.
            acquisition = backing.ReserveAcquisition(binding, CancellationToken.None);
            return acquisition.AcquireAsync();
        }
    }

    internal RuleContinuityMarkerFileSession CreateMarker(string root, RuleContinuityNativeLease actualNative,
        IRuleFreshProfileCreationIssuer? actualIssuer = null)
    {
        RequireCurrentProducer();
        lock (gate)
        {
            if (close is not null || marker is not null)
                throw new InvalidOperationException("Catalog marker custody is already admitted or closing.");
            // This constructor is memory-only. The actual object is assigned
            // before any marker/file/crypto producer can start.
            marker = new(root, actualNative, actualIssuer);
            return marker;
        }
    }

    internal byte[] ProduceBuffer(Func<byte[]> actualFactory)
    {
        RequireCurrentProducer();
        ArgumentNullException.ThrowIfNull(actualFactory);
        lock (gate)
        {
            if (close is not null || actualBuffers.Count >= 16)
                throw new InvalidOperationException("Catalog buffer custody is closed or full.");
            var owner = new BufferOwner();
            var slot = buffers.Reserve();
            slot.AdoptSync(owner); // retain the owner before allocation/copy/random generation
            owner.Actual = actualFactory();
            ArgumentNullException.ThrowIfNull(owner.Actual);
            actualBuffers.Add(owner.Actual, slot); // failed insertion leaves the actual owner retained
            return owner.Actual;
        }
    }

    internal void RetireBuffer(byte[] actual)
    {
        PlatformPhysicalResourceCustody.Slot slot;
        lock (gate)
        {
            if (!actualBuffers.TryGetValue(actual, out slot!))
                throw new InvalidOperationException("The exact catalog buffer has no retained owner.");
        }
        slot.DisposeSynchronous(); // one cached actual zeroing attempt
        lock (gate) actualBuffers.Remove(actual);
    }

    internal Task RetireMarkerAsync()
    {
        marker?.RequireNotCurrentMarkerProducer();
        TaskCompletionSource admitted;
        lock (gate)
        {
            if (markerRetirement is not null) return markerRetirement;
            admitted = new(TaskCreationOptions.RunContinuationsAsynchronously);
            markerRetirement = admitted.Task;
        }
        _ = RetireMarkerActualAsync(admitted);
        return admitted.Task;
    }

    private async Task RetireMarkerActualAsync(TaskCompletionSource completion)
    {
        try
        {
            if (marker is { } actual) await actual.JoinPhysicalRetirementAsync().ConfigureAwait(false);
            marker = null; // clear only after actual retirement succeeds
            completion.TrySetResult();
        }
        catch (Exception error) { completion.TrySetException(error); }
    }

    internal void RequireNotCurrentProducer()
    {
        for (var frame = currentProducer.Value; frame is not null; frame = frame.Parent)
            if (frame.Active && ReferenceEquals(frame.Owner, this) && ReferenceEquals(frame, producerFrame))
                throw new InvalidOperationException("A catalog prerequisite producer cannot join its own retirement.");
    }

    private void RequireCurrentProducer()
    {
        var frame = currentProducer.Value;
        lock (gate)
            if (frame is null || !frame.Active || !ReferenceEquals(frame.Owner, this) ||
                !ReferenceEquals(frame, producerFrame) || producer is null || close is not null)
                throw new InvalidOperationException("The actual catalog prerequisite producer is unavailable.");
    }

    public ValueTask DisposeAsync()
    {
        RequireNotCurrentProducer();
        marker?.RequireNotCurrentMarkerProducer();
        TaskCompletionSource admitted;
        lock (gate)
        {
            if (close is not null) return new(close);
            admitted = new(TaskCreationOptions.RunContinuationsAsynchronously);
            close = admitted.Task;
        }
        _ = CloseActualAsync(admitted);
        return new(admitted.Task);
    }

    private async Task CloseActualAsync(TaskCompletionSource completion)
    {
        try
        {
            Exception? first = null;
            if (producer is { } actualProducer)
                try { await actualProducer.ConfigureAwait(false); }
                catch (Exception) { /* Historical producer A is not physical retirement B. */ }
            // Buffers and marker are independent higher physical owners. Attempt
            // both, then keep the lower native acquisition/exclusion on any debt.
            try { await buffers.DisposeAsync().ConfigureAwait(false); }
            catch (Exception error) { first = error; }
            if (first is null) lock (gate) actualBuffers.Clear();
            try { await RetireMarkerAsync().ConfigureAwait(false); }
            catch (Exception error) { first ??= error; }
            if (first is null)
                try { requireLowerPhysicalRetirement?.Invoke(); }
                catch (Exception error) { first = error; }
            if (first is null && acquisition is { } actual)
            {
                try { await actual.DisposeAsync().ConfigureAwait(false); acquisition = null; }
                catch (Exception error) { first = error; }
            }
            if (first is null) completion.TrySetResult();
            else completion.TrySetException(first);
        }
        catch (Exception error) { completion.TrySetException(error); }
    }

    private sealed class ProducerFrame(RuleContinuityCatalogPhysicalPrerequisites owner, ProducerFrame? parent)
    {
        internal readonly RuleContinuityCatalogPhysicalPrerequisites Owner = owner;
        internal readonly ProducerFrame? Parent = parent;
        internal volatile bool Active;
    }

    private sealed class BufferOwner : IDisposable
    {
        internal byte[]? Actual;
        public void Dispose()
        {
            if (Actual is { } actual) CryptographicOperations.ZeroMemory(actual);
            Actual = null; // failed zeroing retains the exact array in its cached slot
        }
    }
}
