using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using Tapal.Core.Domain;

namespace Tapal.App.Services;

// The configured service creates this real result lifetime before Main or any
// recovery producer can run. It is independent of a document writer's loan:
// attachment results legitimately outlive that writer's database/file lease.
public interface IComposerRecoveryAttachmentOutputLifetime
{
    Task CloseComposerRecoveryAttachmentOutputsAsync();
}

public sealed class ComposerRecoveryAttachmentLifetime : IAsyncDisposable
{
    private readonly object gate = new();
    private readonly ComposerRecoveryService service;
    private readonly HashSet<Producer> producers = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<ComposerRecoveryAttachmentOutput> outputs = new(ReferenceEqualityComparer.Instance);
    private readonly ConditionalWeakTable<object, ComposerRecoveryAttachmentConsumer> consumers = new();
    private readonly List<ComposerRecoveryAttachmentConsumer> actualConsumers = [];
    private static readonly AsyncLocal<Producer?> current = new();
    private Task? close, closeRunner;
    private bool closing;
    internal ComposerRecoveryAttachmentLifetime(ComposerRecoveryService actualService) => service = actualService;

    internal ComposerRecoveryAttachmentConsumer BindActualConsumer(ComposerRecoveryService actualService, Tapal.App.ViewModels.MainWindowViewModel actualConsumer)
    {
        if (!ReferenceEquals(service, actualService)) throw Held();
        ArgumentNullException.ThrowIfNull(actualConsumer);
        lock (gate)
        {
            if (closing) throw Held();
            if (consumers.TryGetValue(actualConsumer, out var existing)) return existing;
            var consumer = new ComposerRecoveryAttachmentConsumer(this, actualConsumer);
            // Retained before a partially constructed Main can receive outputs.
            actualConsumers.Add(consumer);
            consumers.Add(actualConsumer, consumer);
            return consumer;
        }
    }

    private bool HasActualCurrentProducer()
    {
        for (var p = current.Value; p is not null; p = p.Parent)
            if (ReferenceEquals(p.Lifetime, this) && producers.Contains(p) && !p.Settlement.Task.IsCompleted) return true;
        return false;
    }

    internal ComposerRecoveryAttachmentOutput ReserveOutput()
    {
        lock (gate)
        {
            if (closing && !HasActualCurrentProducer()) throw Held();
            var output = new ComposerRecoveryAttachmentOutput(this);
            outputs.Add(output); // all 256 concrete slots exist before allocation/fill
            return output;
        }
    }

    internal void ForgetActuallyRetired(ComposerRecoveryAttachmentOutput output)
    { lock (gate) outputs.Remove(output); }

    internal Task<T> RunProducerAsync<T>(Func<Task<T>> body) => RunProducerCoreAsync(body,null);

    internal Task<T> RunProducerWithContextObservationAsync<T>(Func<Task<T>> body, Action<Task> retainActualContextRetirement)
    {
        ArgumentNullException.ThrowIfNull(retainActualContextRetirement);
        return RunProducerCoreAsync(body,retainActualContextRetirement);
    }

    private Task<T> RunProducerCoreAsync<T>(Func<Task<T>> body,Action<Task>? retainActualContextRetirement)
    {
        ArgumentNullException.ThrowIfNull(body);
        var p = new Producer(this, current.Value);
        try
        {
            lock (gate)
            {
                if (closing && !HasActualCurrentProducer()) throw Held();
                producers.Add(p);
                retainActualContextRetirement?.Invoke(p.ContextRetirement.Task); // exact preexisting producer context, before start
                p.ActualTask = RunCoreAsync(p, body); // held before start permits the body
            }
            p.Start.TrySetResult();
            return (Task<T>)p.ActualTask!;
        }
        catch (Exception bodyFailure)
        {
            p.BodyFailure = bodyFailure;
            p.Start.TrySetException(bodyFailure); // a factory cannot start through this boundary
            if (p.ActualTask is null)
            {
                p.Settlement.TrySetResult();
                if (retainActualContextRetirement is not null)
                {
                    // This exact new observer admission failed before RunCore
                    // or context installation. There is no native/context debt.
                    p.ContextRetirement.TrySetResult();
                    lock (gate) producers.Remove(p);
                }
            }
            throw;
        }
    }

    private async Task<T> RunCoreAsync<T>(Producer p, Func<Task<T>> body)
    {
        var previous = current.Value;
        T result = default!;
        try
        {
            await p.Start.Task.ConfigureAwait(false);
            current.Value = p;
            var actualBody = body();
            p.ActualBody = actualBody;
            result = await actualBody.ConfigureAwait(false);
        }
        catch (Exception error) { p.BodyFailure ??= error; }
        finally
        {
            try { current.Value = previous; p.ContextRetirement.TrySetResult(); }
            catch (Exception error)
            { p.RetirementFailure ??= error; p.ContextRetirement.TrySetException(error); }
            p.Settlement.TrySetResult();
            if (p.RetirementFailure is null) lock (gate) producers.Remove(p);
        }
        if (p.BodyFailure is { } bodyFailure) ExceptionDispatchInfo.Capture(bodyFailure).Throw();
        if (p.RetirementFailure is { } retirement) ExceptionDispatchInfo.Capture(retirement).Throw();
        return result;
    }

    public void RequireNotCurrentProducerOrReader()
    {
        lock (gate) if (HasActualCurrentProducer()) throw Held();
        ComposerRecoveryAttachmentOutput.RequireNotCurrentUse(this);
    }

    public ValueTask DisposeAsync() => new(CloseAfterActualUiAndDocumentDrainAsync());
    public Task CloseAfterActualUiAndDocumentDrainAsync()
    {
        RequireNotCurrentProducerOrReader();
        lock (gate)
        {
            if (close is not null) return close;
            var admitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            // Admission allocations precede caching/sealing. The actual runner
            // and started children remain strongly held on every close failure.
            var pending = producers.ToArray();
            var joined = new HashSet<Producer>(ReferenceEqualityComparer.Instance);
            close = admitted.Task; closing = true;
            try { closeRunner = CloseCoreAsync(admitted, start.Task, pending, joined); start.TrySetResult(); }
            catch (Exception error) { start.TrySetException(error); admitted.TrySetException(error); throw; }
            return close;
        }
    }

    private async Task CloseCoreAsync(TaskCompletionSource completion, Task start, Producer[] pending, HashSet<Producer> joined)
    {
        Exception? first = null;
        try
        {
            await start.ConfigureAwait(false);
            // A genuine already-running parent may admit an awaited nested
            // service operation while closing. Join every admitted child not
            // yet joined, including a child whose failed context retirement
            // already settled. Exact joined identities prevent a retained
            // failure from being joined repeatedly; sealing excludes unrelated
            // later admissions.
            while (true)
            {
                foreach (var p in pending)
                {
                    try { await p.Settlement.Task.ConfigureAwait(false); } catch (Exception error) { first ??= error; }
                    if (p.ActualTask is { } task)
                        try { await task.ConfigureAwait(false); } catch (Exception) { /* Body outcome is not physical debt. */ }
                    if (p.RetirementFailure is not null) first ??= p.BodyFailure ?? p.RetirementFailure;
                    joined.Add(p);
                }
                lock (gate) pending = producers.Where(p => !joined.Contains(p)).ToArray();
                if (pending.Length == 0) break;
            }
            ComposerRecoveryAttachmentConsumer[] receiving;
            ComposerRecoveryAttachmentOutput[] owned;
            lock (gate) { receiving = actualConsumers.ToArray(); owned = outputs.ToArray(); }
            // The concrete Root calls this only after its real Main shutdown
            // and document domain joins, including failed Main construction.
            foreach (var consumer in receiving)
                try
                {
                    // Rejoin the exact service-bound Main's cached real close;
                    // a nominal post-UI call cannot clear a still-live receiver.
                    await consumer.DrainActualConsumerAsync().ConfigureAwait(false);
                    consumer.ReleaseActualSlots();
                }
                catch (Exception error) { first ??= error; }
            foreach (var output in owned)
                try { await output.CloseAfterConsumerDrainAsync().ConfigureAwait(false); }
                catch (Exception error) { first ??= error; }
            if (first is null)
            {
                lock (gate) actualConsumers.Clear();
                completion.TrySetResult();
            }
            else completion.TrySetException(first);
        }
        catch (Exception error) { completion.TrySetException(first ?? error); }
    }

    private sealed class Producer(ComposerRecoveryAttachmentLifetime lifetime, Producer? parent)
    {
        internal readonly ComposerRecoveryAttachmentLifetime Lifetime = lifetime;
        internal readonly Producer? Parent = parent;
        internal readonly TaskCompletionSource Start = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Settlement = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource ContextRetirement = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task? ActualTask, ActualBody;
        internal Exception? BodyFailure, RetirementFailure;
    }
    internal static InvalidOperationException Held() => new("Composer recovery attachment ownership is held.");
}

internal sealed class ComposerRecoveryAttachmentConsumer
{
    private readonly ComposerRecoveryAttachmentLifetime lifetime;
    private readonly Tapal.App.ViewModels.MainWindowViewModel actualConsumer;
    private readonly object gate = new();
    private bool closed;
    private readonly Slot[] slots = [new(), new(), new(), new()];
    internal ComposerRecoveryAttachmentConsumer(ComposerRecoveryAttachmentLifetime lifetime, Tapal.App.ViewModels.MainWindowViewModel actualConsumer)
    { this.lifetime = lifetime; this.actualConsumer = actualConsumer; }
    private Task? actualUiDrain, drainRunner, drainCompletion;
    internal Task DrainActualConsumerAsync()
    {
        lock (gate)
        {
            if (drainCompletion is not null) return drainCompletion;
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            drainCompletion = completion.Task;
            try { drainRunner = DrainActualConsumerCoreAsync(completion, start.Task); start.TrySetResult(); }
            catch (Exception error) { start.TrySetException(error); completion.TrySetException(error); throw; }
            return drainCompletion;
        }
    }
    private async Task DrainActualConsumerCoreAsync(TaskCompletionSource completion, Task start)
    {
        try
        {
            await start.ConfigureAwait(false);
            // The exact Main owns its native/async close before returning this
            // cached ValueTask. Keep both the actual consumer and this join.
            actualUiDrain = actualConsumer.DisposeAsync().AsTask();
            await actualUiDrain.ConfigureAwait(false);
            completion.TrySetResult();
        }
        catch (Exception error) { completion.TrySetException(error); }
    }
    internal void RequireActualLifetime(ComposerRecoveryAttachmentLifetime actual)
    { if (!ReferenceEquals(lifetime, actual)) throw ComposerRecoveryAttachmentLifetime.Held(); }
    internal ComposerRecoverySnapshot? Get(int index) { lock (gate) return slots[index].Snapshot; }
    internal void Set(int index, ComposerRecoverySnapshot? value)
    {
        lock (gate)
        {
            if (closed) throw ComposerRecoveryAttachmentLifetime.Held();
            SetCore(index, value);
        }
    }
    private void SetCore(int index, ComposerRecoverySnapshot? value)
    {
        var slot = slots[index];
        if (ReferenceEquals(slot.Snapshot, value)) return;
        var incoming = value is null ? null : ComposerRecoveryAttachmentOutput.RetainActualReceivingSlot(value, lifetime, actualConsumer, slot);
        var outgoing = slot.Retention;
        slot.Retention = incoming;
        slot.Snapshot = value; // incoming custody precedes the actual field store
        incoming?.AcceptActualFieldStore();
        outgoing?.Dispose();
    }
    internal void ReleaseActualSlots()
    {
        lock (gate)
        {
            closed = true;
            for (var i = 0; i < slots.Length; i++) SetCore(i, null);
        }
    }
    private sealed class Slot
    {
        internal ComposerRecoverySnapshot? Snapshot;
        internal ComposerRecoveryAttachmentOutput.ReceivingRetention? Retention;
    }
}

// One finite owner per actual captured/parsed payload. No original valid payload
// gets a new smaller cap: its slot count is exactly the existing format limit.
internal sealed class ComposerRecoveryAttachmentOutput
{
    private static readonly ConditionalWeakTable<ComposerRecoverySnapshot, Alias> aliases = new();
    private static readonly object aliasGate = new();
    private static readonly AsyncLocal<Use?> currentUse = new();
    private static readonly AsyncLocal<Production?> currentProduction = new();
    private readonly object gate = new();
    private readonly ComposerRecoveryAttachmentLifetime lifetime;
    private readonly BufferSlot[] buffers = new BufferSlot[DraftRequestCapture.MaximumAttachments];
    private readonly HashSet<Use> uses = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<ReceivingRetention> receivers = new(ReferenceEqualityComparer.Instance);
    private readonly TaskCompletionSource productionSettled = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private ComposerRecoverySnapshot? actualProduced;
    private Exception? firstBody, firstRetirement;
    private Task? close, closeRunner;
    private bool bufferRetirementAdmitted;
    private int nextBuffer, productionAdmission;
    private readonly ReturnedReceiver capturedReturn = new();
    private readonly ReturnedReceiver serviceResult = new();
    private readonly Production production;
    private bool clearRequested;
    internal ComposerRecoveryAttachmentOutput(ComposerRecoveryAttachmentLifetime lifetime)
    {
        this.lifetime = lifetime;
        production = new Production(this);
        for (var i = 0; i < buffers.Length; i++) buffers[i] = new BufferSlot();
    }
    internal ComposerRecoverySnapshot? ActualProduced { get { lock (gate) return actualProduced; } }
    internal Production BeginProduction()
    {
        if (Interlocked.CompareExchange(ref productionAdmission, 1, 0) != 0) throw ComposerRecoveryAttachmentLifetime.Held();
        try { production.Parent = currentProduction.Value; currentProduction.Value = production; return production; }
        catch (Exception error)
        {
            RecordBodyFailure(error);
            try { CompleteProduction(); } catch (Exception) { /* Original admission A stays outward. */ }
            throw;
        }
    }
    internal byte[] Allocate(int size)
    {
        BufferSlot slot;
        lock (gate)
        {
            if (productionSettled.Task.IsCompleted || nextBuffer == buffers.Length) throw ComposerRecoveryAttachmentLifetime.Held();
            slot = buffers[nextBuffer++];
        }
        // Slot and zeroing promise already exist. Raw allocation/fill failures
        // leave every earlier produced array in this exact owner.
        slot.Actual = new byte[size];
        return slot.Actual;
    }
    internal void RecordBodyFailure(Exception error)
    { lock (gate) firstBody ??= error; }
    internal void RecordProduced(ComposerRecoverySnapshot snapshot)
    {
        lock (gate) { actualProduced = snapshot; capturedReturn.ActualProduced = snapshot; } // known result before fallible alias admission
        lock (aliasGate) aliases.Add(snapshot, new Alias(this));
    }
    private void CompleteProduction()
    {
        if (production.ContextRetirement.Task.IsCompleted)
        {
            if (firstBody is null) production.ContextRetirement.Task.GetAwaiter().GetResult();
            return;
        }
        Exception? retirement = null;
        try { currentProduction.Value = production.Parent; production.ContextRetirement.TrySetResult(); }
        catch (Exception error)
        { retirement = error; lock (gate) firstRetirement ??= error; production.ContextRetirement.TrySetException(error); }
        finally { productionSettled.TrySetResult(); }
        TryRetireUnused();
        if (retirement is not null && firstBody is null) ExceptionDispatchInfo.Capture(retirement).Throw();
    }

    internal static ComposerRecoverySnapshot BindAlias(ComposerRecoverySnapshot original, ComposerRecoverySnapshot alias)
    {
        if (ReferenceEquals(original, alias)) return alias;
        lock (aliasGate)
        {
            if (!aliases.TryGetValue(original, out var known)) return alias; // original ordinary route
            if (!ReferenceEquals(original.Attachments, alias.Attachments))
            {
                // Payload-free tombstones own none of the former arrays. Their
                // caller still explicitly clears the genuine original owner.
                if (alias.Attachments.Count == 0) return alias;
                throw ComposerRecoveryAttachmentLifetime.Held();
            }
            aliases.Add(alias, new Alias(known.Output));
            return alias;
        }
    }
    internal static Use? BorrowActualBytes(ComposerRecoverySnapshot snapshot)
    {
        ComposerRecoveryAttachmentOutput? output;
        lock (aliasGate) output = aliases.TryGetValue(snapshot, out var alias) ? alias.Output : null;
        return output?.BeginUse();
    }
    private Use BeginUse()
    {
        var use = new Use(this, currentUse.Value);
        lock (gate)
        {
            if (close is not null || bufferRetirementAdmitted) throw ComposerRecoveryAttachmentLifetime.Held();
            uses.Add(use);
        }
        try { currentUse.Value = use; return use; }
        catch (Exception bodyFailure)
        {
            use.RecordBodyFailure(bodyFailure);
            try { use.Dispose(); } catch (Exception) { /* The original admission A stays outward. */ }
            throw;
        }
    }
    internal static void RequireNotCurrentUse(ComposerRecoveryAttachmentLifetime exactLifetime)
    {
        for (var producer = currentProduction.Value; producer is not null; producer = producer.Parent)
            if (ReferenceEquals(producer.Output.lifetime, exactLifetime) && !producer.Output.productionSettled.Task.IsCompleted)
                throw ComposerRecoveryAttachmentLifetime.Held();
        for (var use = currentUse.Value; use is not null; use = use.Parent)
            if (ReferenceEquals(use.Output.lifetime, exactLifetime) && !use.Settlement.Task.IsCompleted)
                throw ComposerRecoveryAttachmentLifetime.Held();
    }
    internal static ReceivingRetention? RetainActualReceivingSlot(ComposerRecoverySnapshot snapshot,
        ComposerRecoveryAttachmentLifetime exactLifetime, object actualConsumer, object actualSlot)
    {
        ComposerRecoveryAttachmentOutput? output;
        lock (aliasGate) output = aliases.TryGetValue(snapshot, out var alias) ? alias.Output : null;
        if (output is null)
        {
            // Empty payload-free records do not claim any array. Unknown
            // nonempty DTOs cannot manufacture selected receiving custody.
            if (snapshot.Attachments.Count == 0) return null;
            throw ComposerRecoveryAttachmentLifetime.Held();
        }
        if (!ReferenceEquals(output.lifetime, exactLifetime)) throw ComposerRecoveryAttachmentLifetime.Held();
        var retention = new ReceivingRetention(output, actualConsumer, actualSlot, snapshot);
        lock (output.gate)
        {
            if (output.close is not null || output.bufferRetirementAdmitted) throw ComposerRecoveryAttachmentLifetime.Held();
            output.receivers.Add(retention);
        }
        return retention;
    }
    internal void TransferCapturedToActualConsumer()
    {
        lock (gate)
        {
            if (receivers.Count == 0) throw ComposerRecoveryAttachmentLifetime.Held();
            capturedReturn.Release(); // actual receiver objects already strongly own the result
        }
    }
    internal void RetainActualServiceResult(ComposerRecoverySnapshot snapshot)
    {
        lock (aliasGate)
            if (!aliases.TryGetValue(snapshot, out var alias) || !ReferenceEquals(alias.Output, this))
                throw ComposerRecoveryAttachmentLifetime.Held();
        lock (gate) { actualProduced = snapshot; serviceResult.ActualProduced = snapshot; }
    }
    internal void ReleaseCapturedReturn()
    { lock (gate) { capturedReturn.Release(); clearRequested = true; } TryRetireUnused(); }
    internal static bool ClearOwned(ComposerRecoverySnapshot snapshot)
    {
        ComposerRecoveryAttachmentOutput? output;
        lock (aliasGate) output = aliases.TryGetValue(snapshot, out var alias) ? alias.Output : null;
        if (output is null) return false;
        lock (output.gate) { output.capturedReturn.Release(); output.serviceResult.Release(); output.clearRequested = true; }
        output.TryRetireUnused();
        return true; // only lookup result, never a physical-close receipt
    }
    private void TryRetireUnused()
    {
        lock (gate)
        {
            if (!clearRequested || capturedReturn.ActualProduced is not null || serviceResult.ActualProduced is not null || receivers.Count != 0 || uses.Count != 0 || !productionSettled.Task.IsCompleted || close is not null)
                return;
            // Seal new actual readers/receivers under the same gate as their
            // admission, before any concrete buffer starts its cached cleanup.
            bufferRetirementAdmitted = true;
        }
        // This does not join a UI/storage/actor task. All genuine short reads
        // and producer settlement are already finished, and failures stay held.
        RetireBuffers();
    }
    private void RetireBuffers()
    {
        Exception? first = null;
        foreach (var slot in buffers)
            try { slot.Clear(); } catch (Exception error) { first ??= error; lock (gate) firstRetirement ??= error; }
        bool actualRetirementConfirmed;
        lock (gate) actualRetirementConfirmed = first is null && firstRetirement is null;
        if (actualRetirementConfirmed)
        {
            lock (gate) actualProduced = null;
            lifetime.ForgetActuallyRetired(this);
        }
        // Local UI cleanup is deferred reporting: the root holds every failed
        // exact slot/task and will refuse its real output-lifetime close.
    }
    internal Task CloseAfterConsumerDrainAsync()
    {
        RequireNotCurrentUse(lifetime);
        lock (gate)
        {
            if (close is not null) return close;
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var pending = uses.ToArray();
            close = completion.Task; capturedReturn.Release(); serviceResult.Release(); clearRequested = true;
            try { closeRunner = CloseCoreAsync(completion, start.Task, pending); start.TrySetResult(); }
            catch (Exception error) { start.TrySetException(error); completion.TrySetException(error); throw; }
            return close;
        }
    }
    private async Task CloseCoreAsync(TaskCompletionSource completion, Task start, Use[] pending)
    {
        try
        {
            await start.ConfigureAwait(false);
            await productionSettled.Task.ConfigureAwait(false);
            foreach (var use in pending) await use.Settlement.Task.ConfigureAwait(false);
            lock (gate)
            {
                if (receivers.Count != 0) throw ComposerRecoveryAttachmentLifetime.Held();
                if (pending.Any(use => use.RetirementFailure is not null))
                    throw firstBody ?? firstRetirement ?? ComposerRecoveryAttachmentLifetime.Held();
                bufferRetirementAdmitted = true;
            }
            RetireBuffers();
            Exception? error; lock (gate) error = firstRetirement is null ? null : firstBody ?? firstRetirement;
            if (error is null) completion.TrySetResult(); else completion.TrySetException(error);
        }
        catch (Exception error) { completion.TrySetException(error); }
    }
    private sealed class ReturnedReceiver
    {
        internal ComposerRecoverySnapshot? ActualProduced;
        internal void Release() => ActualProduced = null; // only the exact private receiver is released
    }
    internal sealed class Production(ComposerRecoveryAttachmentOutput output) : IDisposable
    {
        internal readonly ComposerRecoveryAttachmentOutput Output = output;
        internal Production? Parent;
        internal readonly TaskCompletionSource ContextRetirement = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Dispose() => Output.CompleteProduction();
    }
    private sealed record Alias(ComposerRecoveryAttachmentOutput Output);
    internal sealed class Use : IDisposable
    {
        internal readonly ComposerRecoveryAttachmentOutput Output;
        internal readonly Use? Parent;
        internal readonly TaskCompletionSource Settlement = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource contextRetirement = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly object gate = new();
        private bool retirementStarted;
        private Exception? bodyFailure;
        internal Exception? RetirementFailure;
        internal Use(ComposerRecoveryAttachmentOutput output, Use? parent) { Output = output; Parent = parent; }
        internal void RecordBodyFailure(Exception error)
        { lock (gate) bodyFailure ??= error; Output.RecordBodyFailure(error); }
        public void Dispose()
        {
            lock (gate)
            {
                if (!retirementStarted)
                {
                    retirementStarted = true;
                    try
                    {
                        currentUse.Value = Parent;
                        lock (Output.gate) Output.uses.Remove(this);
                        contextRetirement.TrySetResult();
                    }
                    catch (Exception error)
                    {
                        RetirementFailure = error;
                        lock (Output.gate) Output.firstRetirement ??= error;
                        contextRetirement.TrySetException(error);
                    }
                    finally { Settlement.TrySetResult(); }
                }
                // Failed context retirement remains a strongly retained actual
                // Use. A body error stays outward; no second close is attempted.
                if (bodyFailure is null) contextRetirement.Task.GetAwaiter().GetResult();
            }
            Output.TryRetireUnused();
        }
    }
    internal sealed class ReceivingRetention : IDisposable
    {
        private readonly ComposerRecoveryAttachmentOutput output;
        internal readonly object ActualConsumer, ActualSlot;
        internal readonly ComposerRecoverySnapshot Snapshot;
        private int retired;
        internal ReceivingRetention(ComposerRecoveryAttachmentOutput output, object actualConsumer, object actualSlot, ComposerRecoverySnapshot snapshot)
        { this.output = output; ActualConsumer = actualConsumer; ActualSlot = actualSlot; Snapshot = snapshot; }
        internal void AcceptActualFieldStore()
        {
            lock (output.gate)
            {
                if (!output.receivers.Contains(this)) throw ComposerRecoveryAttachmentLifetime.Held();
                output.capturedReturn.Release(); output.serviceResult.Release();
            }
        }
        public void Dispose()
        {
            if (Interlocked.Exchange(ref retired, 1) != 0) return;
            lock (output.gate) output.receivers.Remove(this);
            output.TryRetireUnused();
        }
    }
    private sealed class BufferSlot
    {
        internal byte[]? Actual;
        private readonly object gate = new();
        private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool started;
        internal bool RetirementStarted { get { lock (gate) return started; } }
        internal void Clear()
        {
            lock (gate)
            {
                if (started) { completion.Task.GetAwaiter().GetResult(); return; }
                started = true;
                try { if (Actual is { } bytes) CryptographicOperations.ZeroMemory(bytes); Actual = null; completion.TrySetResult(); }
                catch (Exception error) { completion.TrySetException(error); throw; }
            }
        }
    }
}
