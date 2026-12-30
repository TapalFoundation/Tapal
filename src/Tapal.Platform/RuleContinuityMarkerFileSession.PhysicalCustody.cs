using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;

namespace Tapal.Platform;

public sealed partial class RuleContinuityMarkerFileSession
{
    private const int MaximumMarkerOperations = 64;
    private static readonly AsyncLocal<MarkerOperation?> currentMarkerOperation = new();
    private readonly List<MarkerOperation> markerOperations = new();
    private readonly TaskCompletionSource markerPhysicalCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task? markerPhysicalRunner;

    internal Task? ActualCachedPhysicalRetirement => Volatile.Read(ref closeTask);
    internal bool HasActualNativeOwner(RuleContinuityNativeLeaseOwner actual) => ReferenceEquals(native, actual);
    internal void RequireNotCurrentMarkerProducer()
    {
        for (var frame = currentMarkerOperation.Value; frame is not null; frame = frame.Parent)
        if (ReferenceEquals(frame.Owner, this) && !frame.Settlement.Task.IsCompleted)
        lock (closeGate)
        if (markerOperations.Contains(frame))
        throw new InvalidOperationException("A Rules marker producer cannot join its own retirement.");
    }
    private MarkerOperation ActualMarkerOperation()
    {
        var actual = currentMarkerOperation.Value;
        if (actual is null || !ReferenceEquals(actual.Owner, this) || actual.Settlement.Task.IsCompleted)
        throw new InvalidOperationException("Rules marker producer custody is unavailable.");
        lock (closeGate)
        if (!markerOperations.Contains(actual)) throw new InvalidOperationException("Rules marker producer custody is unavailable.");
        return actual;
    }

    private sealed class MarkerOperation(RuleContinuityMarkerFileSession owner)
    {
        internal readonly RuleContinuityMarkerFileSession Owner = owner;
        internal MarkerOperation? Parent;
        internal readonly TaskCompletionSource Start = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Settlement = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly MarkerResourceGroup Resources = new();
        internal readonly PlatformPhysicalResourceCustody SourceHelpers = new();
        internal Task? ActualNativeProducer, ActualBody, ActualGateAcquisition, ActualGateChoice, Runner;
        private Task? resourcesJoin;
        private Task? resourcesRunner;
        internal Exception? FirstBodyFailure;
        internal SourceInspectionRead? SourceObservation;
        internal bool GateHeld;
        internal void RecordBody(Exception error) { FirstBodyFailure ??= error; }
        internal async Task WaitGateAsync()
        {
            if (ActualGateAcquisition is not null) throw new InvalidOperationException("Rules marker gate is already admitted.");
            ActualGateAcquisition = Owner.operationGate.WaitAsync();
            ActualGateChoice = Task.WhenAny(ActualGateAcquisition, Owner.sharedOwner.PhysicalDebt.Task);
            await ActualGateChoice.ConfigureAwait(false);
            if (!ActualGateAcquisition.IsCompleted)
            {
                var debt = await Owner.sharedOwner.PhysicalDebt.Task.ConfigureAwait(false);
                Resources.RecordRetirementFailure(debt);
                throw debt;
            }
            await ActualGateAcquisition.ConfigureAwait(false);
            GateHeld = true;
        }
        internal Task JoinResourcesAsync()
        {
            if (resourcesJoin is not null) return resourcesJoin;
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            resourcesJoin = completion.Task;
            resourcesRunner = JoinResourcesActualAsync(completion);
            return resourcesJoin;
        }
        private async Task JoinResourcesActualAsync(TaskCompletionSource completion)
        {
            Exception? first = null;
            try
            {
                if (ActualGateAcquisition is { } actualGate && !actualGate.IsCompleted)
                Resources.RecordRetirementFailure(new InvalidOperationException("The actual shared marker gate acquisition remains unsettled."));
                else if (ActualGateAcquisition is { IsCompletedSuccessfully: true }) GateHeld = true;
                try { await SourceHelpers.DisposeAsync().ConfigureAwait(false); }
                catch (Exception error) { first = error; Resources.RecordRetirementFailure(error); }
                try { await Resources.DisposeAsync().ConfigureAwait(false); }
                catch (Exception error) { first ??= error; }
                first = Resources.FirstRetirementFailure ?? first;
                if (first is null) completion.TrySetResult();
                else completion.TrySetException(first);
            }
            catch (Exception error) { Resources.RecordRetirementFailure(error); completion.TrySetException(first ?? error); }
        }
        internal void ReleaseActualGate()
        {
            if (!GateHeld) return;
            // Called only after the genuine resources' cached join succeeded.
            Owner.operationGate.Release();
            GateHeld = false;
        }
    }

    // A finite actual memory owner is retained in its operation before factories
    // run. No path, DTO or result flag can confirm these physical resources.
    internal sealed class MarkerResourceGroup : IAsyncDisposable
    {
        private const int MaximumResources = 32768;
        private readonly object gate = new();
        private readonly List<MarkerResourceSlot> resources = new();
        private Task? close;
        private Task? closeRunner;
        private Exception? firstRetirementFailure;
        internal Exception? FirstRetirementFailure { get { lock (gate) return firstRetirementFailure; } }
        internal void RecordRetirementFailure(Exception error) { lock (gate) firstRetirementFailure ??= error; }
        internal MarkerResourceSlot Reserve(Func<object?, ValueTask> retire, bool requireActualFactoryReturn = false)
        {
            var actual = new MarkerResourceSlot(this, retire, requireActualFactoryReturn);
            lock (gate)
            {
                if (close is not null || resources.Count >= MaximumResources)
                throw new InvalidOperationException("Rules marker resource custody is closed or full.");
                resources.Add(actual);
            }
            return actual;
        }
        internal byte[] ProduceBuffer(Func<byte[]> factory)
        {
            var slot = Reserve(actual =>
            {
                    if (actual is byte[] bytes) CryptographicOperations.ZeroMemory(bytes);
                    return ValueTask.CompletedTask;
            });
            return slot.Produce(factory);
        }
        internal MarkerResourceSlot FindBuffer(byte[] actual) => MarkerResourceContext.FindBuffer(actual) ??
        throw new InvalidOperationException("The actual marker buffer has no retained slot.");
        internal void RetainTransferredBuffer(byte[] actual, MarkerResourceGroup previous)
        {
            var slot = previous.FindBuffer(actual);
            lock (gate)
            {
                if (close is not null || resources.Count >= MaximumResources)
                throw new InvalidOperationException("Shared marker receipt custody is closed or full.");
                if (!resources.Contains(slot)) resources.Add(slot);
            }
            // The receiving actual owner is strong before the source removes it.
            previous.Detach(slot);
        }
        internal void TransferReturnedBuffer(byte[]? actual)
        {
            if (actual is null) return;
            var slot = MarkerResourceContext.FindBuffer(actual);
            if (slot is not null) Detach(slot);
        }
        internal void TransferReturnedMarker(RuleContinuityWholeMarker? actual)
        {
            if (actual is null) return;
            // Materialize the finite actual graph before removing any owner.
            var buffers = new List<byte[]>();
            Add(actual);
            var exact = buffers.Distinct<byte[]>(ReferenceEqualityComparer.Instance).ToArray();
            foreach (var bytes in exact) TransferReturnedBuffer(bytes);
            void Add(RuleContinuityWholeMarker marker)
            {
                buffers.Add(marker.Bytes);
                foreach (var original in marker.Originals)
                { buffers.Add(original.Roster); if (original.Receipt is { } receipt) buffers.Add(receipt); }
                foreach (var entry in marker.ArchiveEntries)
                {
                    buffers.Add(entry.Bytes);
                    if (entry.Legacy is { } legacy)
                    {
                        Add(legacy.SourceActiveMarker);
                        foreach (var original in legacy.SourceSqlOriginals)
                        {
                            if (MarkerResourceContext.FindReadOnlyBuffer(original.Observation.RosterBytes) is { } roster) buffers.Add(roster);
                            if (MarkerResourceContext.FindReadOnlyBuffer(original.Observation.ReceiptBytes) is { } receipt) buffers.Add(receipt);
                        }
                    }
                    if (entry.SourceSnapshot is { } source)
                    {
                        buffers.Add(source.SqlBytes);
                        if (source.EncryptedMarkerBytes is { } file) buffers.Add(file);
                        if (source.AnchorBytes is { } anchor) buffers.Add(anchor);
                        if (source.SourceActiveMarker is { } active) Add(active);
                    }
                }
            }
        }
        private void Detach(MarkerResourceSlot actual) { lock (gate) resources.Remove(actual); }
        internal void RemoveActuallyClosedSlot(MarkerResourceSlot actual) { lock (gate) resources.Remove(actual); }
        internal void RetireBuffer(byte[]? actual)
        {
            if (actual is null) return;
            var slot = FindBuffer(actual);
            try { slot.DisposeSynchronous(); Detach(slot); }
            catch (Exception error) { RecordRetirementFailure(error); throw; }
        }
        internal void JoinKnownRetirementDebt()
        {
            if (FirstRetirementFailure is { } error) ExceptionDispatchInfo.Capture(error).Throw();
        }
        public ValueTask DisposeAsync()
        {
            MarkerResourceSlot.RequireNotCurrentFactory(this);
            MarkerResourceSlot[]? actual = null;
            TaskCompletionSource? start = null;
            Task retained;
            lock (gate)
            {
                if (close is null)
                {
                    actual = resources.ToArray();
                    start = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    close = start.Task;
                }
                retained = close;
            }
            if (start is not null) closeRunner = CloseActualAsync(actual!, start);
            return new(retained);
        }
        private async Task CloseActualAsync(MarkerResourceSlot[] actual, TaskCompletionSource completion)
        {
            try
            {
                for (var i = actual.Length - 1; i >= 0; i--)
                try { await actual[i].DisposeAsync().ConfigureAwait(false); }
                catch (Exception error) { RecordRetirementFailure(error); }
                if (FirstRetirementFailure is { } first) completion.TrySetException(first);
                else completion.TrySetResult();
            }
            catch (Exception error) { RecordRetirementFailure(error); completion.TrySetException(FirstRetirementFailure ?? error); }
        }
    }

    internal sealed class MarkerResourceSlot : IAsyncDisposable
    {
        private readonly MarkerResourceGroup owner;
        private readonly Func<object?, ValueTask> retire;
        private readonly bool requireActualFactoryReturn;
        internal MarkerResourceSlot(MarkerResourceGroup owner, Func<object?, ValueTask> retire,
            bool requireActualFactoryReturn)
        {
            this.owner = owner; this.retire = retire; this.requireActualFactoryReturn = requireActualFactoryReturn;
            invocation = new(this);
        }
        private static readonly AsyncLocal<FactoryInvocation?> currentFactory = new();
        private sealed class FactoryInvocation(MarkerResourceSlot slot)
        {
            internal readonly MarkerResourceSlot Slot = slot;
            internal FactoryInvocation? Parent;
        }
        private readonly FactoryInvocation invocation;
        private readonly object gate = new();
        private readonly TaskCompletionSource factorySettlement = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private object? actual;
        private Task? actualFactory;
        private MarkerResourceSlot? actualBufferAlias;
        private Delegate? actualFactoryDelegate;
        private Exception? factoryPhysicalDebt;
        private Task? close;
        private Task? closeRunner;
        private bool started;
        internal T Produce<T>(Func<T> factory) where T : class
        {
            lock (gate)
            {
                if (started || close is not null) throw new InvalidOperationException("Rules marker factory is already admitted or closing.");
                actualFactoryDelegate = factory;
                started = true;
            }
            var previous = currentFactory.Value; invocation.Parent = previous;
            Exception? first = null;
            T? result = default;
            try
            {
                currentFactory.Value = invocation;
                actual = factory(); // Plain adoption before any registration/validation.
                if (actual is byte[] bytes)
                {
                    var registered = MarkerResourceContext.RegisterBuffer(bytes, this);
                    if (!ReferenceEquals(registered, this)) actualBufferAlias = registered;
                }
                result = (T)actual!;
            }
            catch (Exception error)
            {
                first = error; MarkerResourceContext.RecordBodyFailure(error);
                if (requireActualFactoryReturn && actual is null)
                {
                    factoryPhysicalDebt ??= new InvalidOperationException("A native marker resource factory returned no owned resource; physical retirement is unconfirmed.", error);
                    owner.RecordRetirementFailure(factoryPhysicalDebt);
                }
            }
            finally
            {
                try { currentFactory.Value = previous; }
                catch (Exception error) { owner.RecordRetirementFailure(error); first ??= error; }
                finally { factorySettlement.TrySetResult(); }
            }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
            return result!;
        }
        internal async Task<T> ProduceAsync<T>(Func<Task<T>> factory) where T : class
        {
            lock (gate)
            {
                if (started || close is not null) throw new InvalidOperationException("Rules marker factory is already admitted or closing.");
                actualFactoryDelegate = factory;
                started = true;
            }
            var previous = currentFactory.Value; invocation.Parent = previous;
            Exception? first = null;
            T? result = default;
            try
            {
                currentFactory.Value = invocation;
                actualFactory = factory();
                actual = await ((Task<T>)actualFactory).ConfigureAwait(false);
                if (actual is byte[] bytes)
                {
                    var registered = MarkerResourceContext.RegisterBuffer(bytes, this);
                    if (!ReferenceEquals(registered, this)) actualBufferAlias = registered;
                }
                result = (T)actual!;
            }
            catch (Exception error)
            {
                first = error; MarkerResourceContext.RecordBodyFailure(error);
                if (requireActualFactoryReturn && actual is null)
                {
                    factoryPhysicalDebt ??= new InvalidOperationException("A native marker resource factory returned no owned resource; physical retirement is unconfirmed.", error);
                    owner.RecordRetirementFailure(factoryPhysicalDebt);
                }
            }
            finally
            {
                try { currentFactory.Value = previous; }
                catch (Exception error) { owner.RecordRetirementFailure(error); first ??= error; }
                finally { factorySettlement.TrySetResult(); }
            }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
            return result!;
        }
        internal static void RequireNotCurrentFactory(MarkerResourceGroup group)
        {
            for (var frame = currentFactory.Value; frame is not null; frame = frame.Parent)
            if (ReferenceEquals(frame.Slot.owner, group) && !frame.Slot.factorySettlement.Task.IsCompleted)
            throw new InvalidOperationException("A marker resource factory cannot join its own retirement.");
        }
        private void RequireNotCurrentFactory()
        {
            for (var frame = currentFactory.Value; frame is not null; frame = frame.Parent)
            if (ReferenceEquals(frame.Slot, this) && !factorySettlement.Task.IsCompleted)
            throw new InvalidOperationException("A marker resource factory cannot join its own retirement.");
        }
        internal void AdoptExternal(object resource)
        {
            lock (gate)
            {
                if (started || close is not null) throw new InvalidOperationException("Rules marker slot is already admitted or closing.");
                actual = resource; started = true;
                factorySettlement.TrySetResult();
            }
        }
        public ValueTask DisposeAsync()
        {
            RequireNotCurrentFactory();
            TaskCompletionSource? start = null;
            Task retained;
            lock (gate)
            {
                if (close is null)
                {
                    start = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    close = start.Task;
                    if (!started) factorySettlement.TrySetResult();
                }
                retained = close;
            }
            if (start is not null) closeRunner = CloseActualAsync(start);
            return new(retained);
        }
        private async Task CloseActualAsync(TaskCompletionSource completion)
        {
            try
            {
                await factorySettlement.Task.ConfigureAwait(false);
                if (factoryPhysicalDebt is { } debt) ExceptionDispatchInfo.Capture(debt).Throw();
                if (actualBufferAlias is { } alias) await alias.DisposeAsync().ConfigureAwait(false);
                else await retire(actual).ConfigureAwait(false);
                actual = null; actualBufferAlias = null; actualFactoryDelegate = null; actualFactory = null;
                owner.RemoveActuallyClosedSlot(this);
                completion.TrySetResult();
            }
            catch (Exception error) { owner.RecordRetirementFailure(error); completion.TrySetException(error); }
        }
        internal void DisposeSynchronous()
        {
            var task = DisposeAsync().AsTask();
            if (!task.IsCompleted) throw new InvalidOperationException("Asynchronous marker resource retirement cannot be joined synchronously.");
            if (task.Exception is { } failure) ExceptionDispatchInfo.Capture(failure.InnerException ?? failure).Throw();
            if (!task.IsCompletedSuccessfully) throw new InvalidOperationException("Rules marker retirement is unconfirmed.");
        }
    }

    internal sealed class MarkerOwnedDisposable<T> : IDisposable where T : class, IDisposable
    {
        private readonly MarkerResourceSlot? slot;
        private T? ordinary;
        internal MarkerOwnedDisposable(Func<T> factory)
        {
            if (MarkerResourceContext.CurrentResources is { } owner)
            {
                slot = owner.Reserve(actual => { (actual as IDisposable)?.Dispose(); return ValueTask.CompletedTask; }, requireActualFactoryReturn: true);
                Value = slot.Produce(factory);
            }
            else Value = ordinary = factory();
        }
        internal T Value { get; }
        public void Dispose()
        {
            if (slot is not null)
            {
                try { slot.DisposeSynchronous(); }
                catch (Exception error) { MarkerResourceContext.RecordRetirementFailure(error); }
            }
            else { ordinary?.Dispose(); ordinary = null; }
        }
    }

    internal static class MarkerResourceContext
    {
        private static readonly ConditionalWeakTable<byte[], MarkerResourceSlot> actualBuffers = new();
        private static readonly ConditionalWeakTable<object, byte[]> actualReadOnlyBuffers = new();
        internal static MarkerResourceGroup? CurrentResources
        {
            get
            {
                var actual = currentMarkerOperation.Value;
                if (actual is null || actual.Settlement.Task.IsCompleted) return null;
                return actual.Owner.ActualMarkerOperation().Resources;
            }
        }
        internal static MarkerResourceSlot RegisterBuffer(byte[] actual, MarkerResourceSlot slot) => actualBuffers.GetValue(actual, _ => slot);
        internal static System.Collections.ObjectModel.ReadOnlyCollection<byte> ReadOnlyBuffer(byte[] actual)
        {
            var wrapper = Array.AsReadOnly(actual);
            actualReadOnlyBuffers.Add(wrapper, actual);
            return wrapper;
        }
        internal static byte[]? FindReadOnlyBuffer(IReadOnlyList<byte>? actual) =>
        actual is not null && actualReadOnlyBuffers.TryGetValue(actual, out var bytes) ? bytes : null;
        internal static MarkerResourceSlot? FindBuffer(byte[] actual) => actualBuffers.TryGetValue(actual, out var slot) ? slot : null;
        internal static void RecordBodyFailure(Exception error) => currentMarkerOperation.Value?.RecordBody(error);
        internal static void RecordRetirementFailure(Exception error) => CurrentResources?.RecordRetirementFailure(error);
        internal static byte[] ProduceBuffer(Func<byte[]> factory) => CurrentResources is { } actual ? actual.ProduceBuffer(factory) : factory();
        internal static byte[] Copy(ReadOnlySpan<byte> source)
        {
            if (CurrentResources is not { } owner) return source.ToArray();
            var slot = owner.Reserve(actual => { if (actual is byte[] bytes) CryptographicOperations.ZeroMemory(bytes); return ValueTask.CompletedTask; });
            // Span cannot be captured by a delegate. Copy from the preallocated
            // actual target field, which is retained before copying can fail.
            var length = source.Length;
            var target = slot.Produce(() => new byte[length]);
            source.CopyTo(target);
            return target;
        }
        internal static void ZeroMemory(byte[]? actual)
        {
            if (actual is null) return;
            if (FindBuffer(actual) is { } slot)
            {
                try { slot.DisposeSynchronous(); }
                catch (Exception error) { RecordRetirementFailure(error); }
            }
            else if (CurrentResources is { } owner)
            {
                // Reached returned buffer adoption: retain before its one actual
                // zeroing attempt. Factories in this unit reserve before return.
                var adoptedSlot = owner.Reserve(value => { if (value is byte[] bytes) CryptographicOperations.ZeroMemory(bytes); return ValueTask.CompletedTask; });
                adoptedSlot.AdoptExternal(actual);
                RegisterBuffer(actual, adoptedSlot);
                try { adoptedSlot.DisposeSynchronous(); }
                catch (Exception error) { owner.RecordRetirementFailure(error); }
            }
            else CryptographicOperations.ZeroMemory(actual);
        }
    }
}
