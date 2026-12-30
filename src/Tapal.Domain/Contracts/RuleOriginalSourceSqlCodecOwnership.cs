using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;

namespace Tapal.Core.Contracts;

/// <summary>
/// Physical custody for pure source codecs. The actual source result retains this
/// object before calling it and joins it after its genuine consumers have drained.
/// It does not issue profile, database, restore, provider or effect authority.
/// </summary>
public sealed class RuleOriginalSourceSqlCodecOwnership : IAsyncDisposable
{
    private const int MaximumInvocations = 64;
    // Decode can simultaneously retain raw row blobs, closed-row canonical
    // scratch, and a complete canonical re-encode. The per-row upper bound
    // includes all three families plus transient writer/hash slots.
    private const int MaximumTemporaryOwners = RuleOriginalExecutionCodec.MaximumSourceSqlRows * 32;
    private const int MaximumReturnedOwners = RuleOriginalExecutionCodec.MaximumSourceSqlRows * 32;
    private const int MaximumKnownReceivers = RuleOriginalExecutionCodec.MaximumSourceSqlRows * 4 + MaximumInvocations * 4;
    private readonly object gate = new();
    private readonly Action<Exception> observeBody;
    private readonly RetirementDebt resultDebt;
    private readonly CaptureBarrier captureRetirement;
    private readonly HashSet<Invocation> invocations = new(MaximumInvocations);
    private readonly List<Resource> returned = new(RuleOriginalExecutionCodec.MaximumSourceSqlRows);
    private readonly List<Invocation> knownReceivers = new(RuleOriginalExecutionCodec.MaximumSourceSqlRows);
    private Exception? firstRetirement;
    private Task? close, actualCloseProducer;
    [ThreadStatic] private static Invocation? current;

    public RuleOriginalSourceSqlCodecOwnership(Action<Exception> recordBodyFailure,
        Action<Exception> recordCaptureRetirementFailure, Action<Exception> recordResultRetirementFailure)
    {
        observeBody = recordBodyFailure ?? throw new ArgumentNullException(nameof(recordBodyFailure));
        resultDebt = new RetirementDebt(recordResultRetirementFailure ?? throw new ArgumentNullException(nameof(recordResultRetirementFailure)));
        captureRetirement = new CaptureBarrier(this, recordCaptureRetirementFailure ?? throw new ArgumentNullException(nameof(recordCaptureRetirementFailure)));
    }

    internal static Invocation? Current => current;
    public IAsyncDisposable CaptureTemporaryRetirement => captureRetirement;
    public RuleOriginalSourceSqlCodecInvocation<ProfileTransferRulesArchiveData> PrepareRulesArchiveProjection(
        RuleOriginalSourceSqlSnapshot source,
        Func<ProfileTransferRulesRelationshipKey, string?> resolveHistoricalRelationship,
        CancellationToken cancellationToken) =>
        Prepare(() => Tapal.Core.Domain.ProfileTransferRulesArchiveCodec.Project(
            source, resolveHistoricalRelationship, cancellationToken), null);
    public RuleOriginalSourceSqlCodecInvocation<byte[]> PrepareEncode(RuleOriginalSourceSqlSnapshot source) =>
        Prepare(() => RuleOriginalSourceSqlSnapshotCodec.Encode(source), null);
    public RuleOriginalSourceSqlCodecInvocation<RuleOriginalSourceSqlOriginal> PrepareCaptureOriginal(
        RuleOriginalSourceSqlRow source, string epoch, long head) =>
        Prepare(() => RuleOriginalExecutionCodec.CaptureSourceSqlOriginal(source, epoch, head), captureRetirement, epoch, head);
    public RuleOriginalSourceSqlCodecInvocation<RuleOriginalSourceSqlSnapshot> PrepareCaptureSnapshot(
        RuleOriginalSourceSqlReadState state, int? maximumFormat, string? catalog, string? epoch,
        long? head, int? count, RuleOriginalSourceSqlFault? fault, IReadOnlyList<RuleOriginalSourceSqlRow> rows, int? sourceCatalogVersion=null) =>
        Prepare(() => RuleOriginalExecutionCodec.CaptureSourceSqlSnapshot(state, maximumFormat, catalog,
            epoch, head, count, fault, rows,sourceCatalogVersion), captureRetirement);
    public RuleOriginalSourceSqlCodecInvocation<RuleOriginalSourceSqlSnapshot> PrepareDecode(ReadOnlyMemory<byte> source) =>
        Prepare(() => RuleOriginalSourceSqlSnapshotCodec.Decode(source.Span), null);
    public RuleOriginalSourceSqlCodecInvocation<RuleOriginalSourceSqlSnapshot> PrepareKnownIncomplete(
        RuleOriginalSourceSqlCodecInvocation<RuleOriginalSourceSqlSnapshot> exactSnapshotReceiver,
        RuleOriginalSourceSqlFault fault) => Prepare(() =>
        {
            var source = RequireKnownCapture(exactSnapshotReceiver).ActualProduced as RuleOriginalSourceSqlSnapshot ?? throw Held();
            if (source.ReadState is not (RuleOriginalSourceSqlReadState.Complete or RuleOriginalSourceSqlReadState.Incomplete)) throw Held();
            var originals = new RuleOriginalSourceSqlOriginal[source.Originals.Count];
            for (var index = 0; index < originals.Length; index++) originals[index] = source.Originals[index];
            return RuleOriginalExecutionCodec.CreateKnownSourceSqlIncomplete(source.MaximumObservedRosterFormat!.Value,
                source.ObservedCatalogSha256!, source.ObservedDatabaseEpoch!, source.ObservedJournalHeadRevision!.Value,
                source.CompleteObservedRowCount!.Value, fault, originals,source.SourceCatalogVersion);
        }, null);
    public RuleOriginalSourceSqlCodecInvocation<RuleOriginalSourceSqlSnapshot> PrepareKnownIncomplete(
        int maximumFormat, string catalog, string epoch, long head, int count, RuleOriginalSourceSqlFault fault,
        IReadOnlyList<RuleOriginalSourceSqlCodecInvocation<RuleOriginalSourceSqlOriginal>> exactOriginalReceivers, int? sourceCatalogVersion=null) => Prepare(() =>
        {
            ArgumentNullException.ThrowIfNull(exactOriginalReceivers);
            if (exactOriginalReceivers.Count > RuleOriginalExecutionCodec.MaximumSourceSqlRows) throw Held();
            var originals = new RuleOriginalSourceSqlOriginal[exactOriginalReceivers.Count];
            for (var index = 0; index < originals.Length; index++)
            {
                var invocation = RequireKnownCapture(exactOriginalReceivers[index]);
                if (invocation.CapturedEpoch != epoch || invocation.CapturedHead != head) throw Held();
                originals[index] = invocation.ActualProduced as RuleOriginalSourceSqlOriginal ?? throw Held();
            }
            return RuleOriginalExecutionCodec.CreateKnownSourceSqlIncomplete(maximumFormat, catalog, epoch, head, count, fault, originals,sourceCatalogVersion);
        }, null);
    private Invocation RequireKnownCapture<T>(RuleOriginalSourceSqlCodecInvocation<T> exactReceiver) where T : class
    {
        ArgumentNullException.ThrowIfNull(exactReceiver);
        var invocation = exactReceiver.RequireExactOwner(this);
        lock (gate)
        {
            if (!knownReceivers.Contains(invocation) || !ReferenceEquals(invocation.Capture, captureRetirement) ||
                !invocation.Settlement.Task.IsCompleted || invocation.ActualProduced is not T) throw Held();
        }
        return invocation;
    }
    private RuleOriginalSourceSqlCodecInvocation<T> Prepare<T>(Func<T> producer, CaptureBarrier? capture,
        string? capturedEpoch = null, long? capturedHead = null) where T : class
    {
        var invocation = new Invocation(this, capture, typeof(T), capturedEpoch, capturedHead);
        var receiver = new RuleOriginalSourceSqlCodecInvocation<T>(this, invocation, producer);
        Register(invocation); return receiver;
    }

    public byte[] Encode(RuleOriginalSourceSqlSnapshot source) => Run(() => RuleOriginalSourceSqlSnapshotCodec.Encode(source));
    public RuleOriginalSourceSqlOriginal CaptureOriginal(RuleOriginalSourceSqlRow source, string epoch, long head) =>
        Run(() => RuleOriginalExecutionCodec.CaptureSourceSqlOriginal(source, epoch, head), captureRetirement);
    public RuleOriginalSourceSqlSnapshot CaptureSnapshot(RuleOriginalSourceSqlReadState state,
        int? maximumFormat, string? catalog, string? epoch, long? head, int? count,
        RuleOriginalSourceSqlFault? fault, IReadOnlyList<RuleOriginalSourceSqlRow> rows, int? sourceCatalogVersion=null) =>
        Run(() => RuleOriginalExecutionCodec.CaptureSourceSqlSnapshot(state, maximumFormat, catalog,
            epoch, head, count, fault, rows,sourceCatalogVersion), captureRetirement);
    public RuleOriginalSourceSqlSnapshot Decode(ReadOnlySpan<byte> source)
    {
        var invocation = Begin(); var prior = current; current = invocation;
        Exception? body = null;
        try { var produced = RuleOriginalSourceSqlSnapshotCodec.Decode(source); invocation.ActualProduced = produced; return produced; }
        catch (Exception error) { body = error; if (error is not RuleOriginalSourceSqlCodecRetirementException) ObserveBody(error); throw; }
        finally { try { invocation.Finish(body); } finally { current = prior; } }
    }
    private T Run<T>(Func<T> producer, CaptureBarrier? capture = null) where T : class =>
        Prepare(producer, capture).Invoke();
    internal T InvokePrepared<T>(Invocation invocation, Func<T> producer) where T : class
    {
        invocation.Activate(); var prior = current; current = invocation;
        Exception? body = null;
        try { var produced = producer(); invocation.ActualProduced = produced; return produced; }
        catch (Exception error)
        { body = error; if (error is not RuleOriginalSourceSqlCodecRetirementException) ObserveBody(error); throw; }
        finally { try { invocation.Finish(body); } finally { current = prior; } }
    }
    private Invocation Begin()
    {
        var invocation = new Invocation(this, null, typeof(RuleOriginalSourceSqlSnapshot));
        Register(invocation); invocation.Activate(); return invocation;
    }
    private void Register(Invocation invocation)
    {
        lock (gate)
        {
            if (close is not null || (invocation.Capture is null ? resultDebt.FirstFailure : invocation.Capture.FirstFailure) is not null ||
                invocations.Count >= MaximumInvocations || knownReceivers.Count >= MaximumKnownReceivers) throw Held();
            // Every fallible registration allocation precedes real helper factories.
            knownReceivers.Add(invocation);
            try
            {
                invocations.Add(invocation);
                invocation.Capture?.Admit(invocation);
            }
            catch (Exception)
            {
                invocations.Remove(invocation); knownReceivers.Remove(invocation);
                invocation.TryAbandonInactive(); throw;
            }
        }
    }
    private void ObserveBody(Exception error)
    { try { observeBody(error); } catch (Exception) { /* Diagnostics cannot replace actual A. */ } }
    private void RetainReturned(Resource actual)
    {
        lock (gate)
        {
            if (returned.Count >= MaximumReturnedOwners) throw Held();
            actual.Debt = resultDebt; returned.Add(actual);
        }
    }
    private void RecordRetirement(Exception error)
    { lock (gate) firstRetirement ??= error; }
    private void PublishRetirement()
    { captureRetirement.Publish(); resultDebt.Publish(); }
    public void RetireReturnedBuffer(byte[] exactProducedBuffer)
    {
        ArgumentNullException.ThrowIfNull(exactProducedBuffer);
        for (var producer = current; producer is not null; producer = producer.Parent)
            if (ReferenceEquals(producer.Owner, this)) throw Held();
        Buffer? actual = null;
        lock (gate)
        {
            foreach (var invocation in invocations)
                if (!invocation.Settlement.Task.IsCompleted) throw Held();
            foreach (var resource in returned)
                if (resource is Buffer buffer && ReferenceEquals(buffer.ExactProduced, exactProducedBuffer))
                { actual = buffer; break; }
        }
        if (actual is null) throw Held(); // Borrowed/nominal arrays never acquire a fallback zero path.
        try { actual.JoinRetirement(); }
        catch (Exception) { PublishRetirement(); throw; }
    }
    public ValueTask DisposeAsync()
    {
        for (var producer = current; producer is not null; producer = producer.Parent)
            if (ReferenceEquals(producer.Owner, this)) throw Held();
        Task actual; bool failed = false;
        lock (gate)
        {
            if (close is not null) return new(close);
            var retained = invocations.ToArray();
            var start = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            close = completion.Task;
            try { actualCloseProducer = CloseAsync(start.Task, completion, retained); start.TrySetResult(true); }
            catch (Exception error)
            { RecordRetirement(error); start.TrySetException(error); completion.TrySetException(error); failed = true; }
            actual = close;
        }
        if (failed) PublishRetirement();
        return new(actual);
    }
    private async Task CloseAsync(Task start, TaskCompletionSource<bool> completion, Invocation[] actual)
    {
        try
        {
            await start.ConfigureAwait(false);
            foreach (var invocation in actual)
            { invocation.TryAbandonInactive(); await invocation.Settlement.Task.ConfigureAwait(false); }
            try { await captureRetirement.DisposeAsync().ConfigureAwait(false); } catch (Exception error) { RecordRetirement(error); }
            Resource[] resources; lock (gate) resources = returned.ToArray();
            foreach (var resource in resources)
                try { resource.Retire(); } catch (Exception error) { RecordRetirement(error); }
            Exception? failure; lock (gate) failure = firstRetirement;
            if (failure is not null) { PublishRetirement(); completion.TrySetException(failure); }
            else { lock (gate) invocations.Clear(); completion.TrySetResult(true); }
        }
        catch (Exception error) { RecordRetirement(error); PublishRetirement(); completion.TrySetException(error); }
    }
    private static InvalidOperationException Held() => new("Source codec physical ownership is unavailable or still held.");

    internal sealed class Invocation
    {
        internal readonly RuleOriginalSourceSqlCodecOwnership Owner;
        internal Invocation? Parent;
        internal readonly CaptureBarrier? Capture;
        internal object? ActualProduced;
        private readonly Type expectedResultType;
        internal readonly string? CapturedEpoch;
        internal readonly long? CapturedHead;
        internal readonly TaskCompletionSource<bool> Settlement = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly List<Resource> temporary = new(MaximumInvocations);
        private int phase; // private actual reservation: inactive, producing, settled, abandoned
        private Exception? firstTemporaryRetirement;
        private List<Resource>? outputTemporary;
        internal Invocation(RuleOriginalSourceSqlCodecOwnership owner, CaptureBarrier? capture, Type expectedResultType,
            string? capturedEpoch = null, long? capturedHead = null)
        { Owner = owner; Capture = capture; this.expectedResultType = expectedResultType;
          CapturedEpoch = capturedEpoch; CapturedHead = capturedHead; }
        internal void StoreActualProduced<T>(T actual) where T : class
        { if (expectedResultType == typeof(T)) ActualProduced = actual; }
        internal void Activate()
        {
            lock (Owner.gate)
            {
                if (Owner.close is not null || phase != 0 || !Owner.invocations.Contains(this)) throw Held();
                Capture?.RequireAdmitted(this);
                Parent = current; phase = 1;
            }
        }
        internal void TryAbandonInactive()
        {
            bool abandoned;
            lock (Owner.gate)
            {
                abandoned = phase == 0;
                if (abandoned)
                { phase = 3; Owner.invocations.Remove(this); Settlement.TrySetResult(true); }
            }
            if (abandoned) Capture?.Forget(this);
        }
        internal void Abandon()
        {
            for (var producer = current; producer is not null; producer = producer.Parent)
                if (ReferenceEquals(producer, this)) throw Held();
            lock (Owner.gate) if (phase == 1) throw Held();
            TryAbandonInactive();
        }
        private void Retain(Resource actual, bool output)
        {
            if (output && outputTemporary is null) { Owner.RetainReturned(actual); return; }
            if (temporary.Count >= MaximumTemporaryOwners) throw Held();
            actual.Debt = Capture is not null ? Capture : Owner.resultDebt; actual.TemporaryOwner = this; temporary.Add(actual);
        }
        internal IDisposable TemporaryOutputs()
        {
            var prior = outputTemporary;
            var scope = new OutputScope(this, prior);
            outputTemporary = temporary; return scope;
        }
        private sealed class OutputScope(Invocation actual, List<Resource>? prior) : IDisposable
        { public void Dispose() { actual.outputTemporary = prior; } }
        internal Buffer Produce(Func<byte[]> factory, bool output = false)
        {
            try
            {
                var slot = new Buffer(this); Retain(slot, output);
                slot.Establish(factory()); return slot;
            }
            catch (Exception error) { RecordBodyFailure(error); throw; }
        }
        internal ObjectOwner<T> Acquire<T>(Func<T> factory, Action<T> retire) where T : class
        {
            try
            {
                var slot = new ObjectOwner<T>(this, retire); Retain(slot, false);
                slot.Actual = factory(); return slot;
            }
            catch (Exception error) { RecordBodyFailure(error); throw; }
        }
        internal OwnedStream CreateStream(int maximum)
        {
            try
            {
                var slot = new OwnedStream(this); Retain(slot, false);
                slot.Initialize(maximum); return slot;
            }
            catch (Exception error) { RecordBodyFailure(error); throw; }
        }
        internal void Clear(byte[] bytes)
        {
            foreach (var resource in temporary)
                if (resource is Buffer buffer && ReferenceEquals(buffer.Bytes, bytes))
                { buffer.Retire(); return; }
            throw Held();
        }
        internal void RecordBodyFailure(Exception error)
        { foreach (var resource in temporary) resource.RecordBodyFailure(error); }
        internal void Forget(Resource actual) { temporary.Remove(actual); }
        internal void RecordTemporaryRetirement(Exception error) { firstTemporaryRetirement ??= error; }
        internal void Finish(Exception? body)
        {
            Exception? first = body;
            try
            {
                // Use the actual retained list directly: no fallible close snapshot.
                for (var index = temporary.Count - 1; index >= 0; index--)
                    try { temporary[index].Retire(); } catch (Exception error) { first ??= error; }
                if (body is null && first is not null && first is not RuleOriginalSourceSqlCodecRetirementException) Owner.ObserveBody(first);
                Owner.PublishRetirement();
            }
            catch (Exception error) { first ??= error; Owner.RecordRetirement(error); Owner.PublishRetirement(); }
            finally
            {
                lock (Owner.gate)
                { phase = 2; if (firstTemporaryRetirement is null) Owner.invocations.Remove(this); }
                Capture?.Forget(this);
                Settlement.TrySetResult(true);
            }
            if (body is null && first is not null)
            {
                if (first is RuleOriginalSourceSqlCodecRetirementException) ExceptionDispatchInfo.Capture(first).Throw();
                throw new RuleOriginalSourceSqlCodecRetirementException(Owner, first, ActualProduced);
            }
        }
    }
    internal abstract class Resource(Invocation actual) : IDisposable
    {
        protected readonly Invocation Invocation = actual;
        private readonly object gate = new();
        private readonly TaskCompletionSource<bool> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool started;
        private Exception? body, retirement;
        internal RetirementDebt? Debt;
        internal Invocation? TemporaryOwner;
        internal void RecordBodyFailure(Exception error) { body ??= error; }
        private void StartRetirement()
        {
            lock (gate)
            {
                if (started) return;
                started = true;
                try { CloseActual(); completion.TrySetResult(true); Invocation.Forget(this); }
                catch (Exception error)
                { retirement ??= error; TemporaryOwner?.RecordTemporaryRetirement(error); Debt!.Record(error); Invocation.Owner.RecordRetirement(error); completion.TrySetException(error); }
            }
        }
        internal void Retire()
        {
            StartRetirement();
            lock (gate)
                if (retirement is not null && body is null)
                    throw new RuleOriginalSourceSqlCodecRetirementException(Invocation.Owner, retirement, Invocation.ActualProduced);
        }
        internal void JoinRetirement()
        { StartRetirement(); completion.Task.GetAwaiter().GetResult(); }
        protected abstract void CloseActual();
        public void Dispose() => Retire();
    }
    internal sealed class Buffer(Invocation actual) : Resource(actual)
    {
        internal byte[]? Bytes;
        internal byte[]? ExactProduced;
        internal void Establish(byte[] actual) { Bytes = actual; ExactProduced = actual; }
        internal byte[] Value => Bytes ?? throw Held();
        protected override void CloseActual()
        { if (Bytes is { } bytes) CryptographicOperations.ZeroMemory(bytes); Bytes = null; }
    }
    internal sealed class ObjectOwner<T>(Invocation actual, Action<T> retire) : Resource(actual) where T : class
    {
        internal T? Actual;
        internal T Value => Actual ?? throw Held();
        protected override void CloseActual() { if (Actual is { } value) retire(value); Actual = null; }
    }
    internal sealed class OwnedStream(Invocation actual) : Resource(actual)
    {
        private byte[]? backing;
        private MemoryStream? stream;
        internal MemoryStream Value => stream ?? throw Held();
        internal void Initialize(int maximum)
        {
            backing = new byte[maximum];
            stream = new MemoryStream(backing, 0, backing.Length, true, true);
            stream.SetLength(0);
        }
        protected override void CloseActual()
        {
            if (backing is { } bytes) CryptographicOperations.ZeroMemory(bytes);
            stream?.Dispose(); stream = null; backing = null;
        }
    }
    internal class RetirementDebt(Action<Exception> observer)
    {
        private readonly object gate = new();
        private Exception? first;
        internal Exception? FirstFailure { get { lock (gate) return first; } }
        internal void Record(Exception error) { lock (gate) first ??= error; }
        internal void Publish()
        { if (FirstFailure is { } failure) try { observer(failure); } catch (Exception) { } }
    }
    internal sealed class CaptureBarrier(RuleOriginalSourceSqlCodecOwnership owner,
        Action<Exception> observer) : RetirementDebt(observer), IAsyncDisposable
    {
        private readonly HashSet<Invocation> actual = new(MaximumInvocations);
        private Task? close, actualCloseProducer;
        internal void Admit(Invocation invocation)
        {
            lock (owner.gate)
            {
                if (close is not null || FirstFailure is not null || actual.Count >= MaximumInvocations) throw Held();
                actual.Add(invocation);
            }
        }
        internal void RequireAdmitted(Invocation invocation)
        { lock (owner.gate) if (close is not null || FirstFailure is not null || !actual.Contains(invocation)) throw Held(); }
        internal void Forget(Invocation invocation)
        { lock (owner.gate) if (FirstFailure is null) actual.Remove(invocation); }
        public ValueTask DisposeAsync()
        {
            for (var producer = current; producer is not null; producer = producer.Parent)
                if (ReferenceEquals(producer.Owner, owner)) throw Held();
            Task task; bool failed = false;
            lock (owner.gate)
            {
                if (close is not null) return new(close);
                var retained = actual.ToArray();
                var start = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                close = completion.Task;
                try { actualCloseProducer = CloseAsync(start.Task, completion, retained); start.TrySetResult(true); }
                catch (Exception error)
                { Record(error); owner.RecordRetirement(error); start.TrySetException(error); completion.TrySetException(error); failed = true; }
                task = close;
            }
            if (failed) Publish();
            return new(task);
        }
        private async Task CloseAsync(Task start, TaskCompletionSource<bool> completion, Invocation[] retained)
        {
            try
            {
                await start.ConfigureAwait(false);
                foreach (var invocation in retained)
                { invocation.TryAbandonInactive(); await invocation.Settlement.Task.ConfigureAwait(false); }
                if (FirstFailure is { } failure) { Publish(); completion.TrySetException(failure); }
                else { lock (owner.gate) actual.Clear(); completion.TrySetResult(true); }
            }
            catch (Exception error)
            { Record(error); owner.RecordRetirement(error); Publish(); completion.TrySetException(FirstFailure ?? error); }
        }
    }
    internal sealed class OwnedBinaryWriter(Stream output, Encoding encoding,
        Invocation actual) : BinaryWriter(output, encoding, leaveOpen: true)
    {
        private readonly Encoding textEncoding = encoding;
        public override void Write(string value)
        {
            ArgumentNullException.ThrowIfNull(value);
            using var bytes = actual.Produce(() => textEncoding.GetBytes(value));
            try
            {
                var count = bytes.Value.Length; var remainder = (uint)count;
                while (remainder >= 128) { base.Write((byte)(remainder | 128)); remainder >>= 7; }
                base.Write((byte)remainder); base.Write(bytes.Value);
            }
            catch (Exception error) { bytes.RecordBodyFailure(error); throw; }
        }
    }
}

/// <summary>A retained pure-helper cleanup failure; it is never malformed-data or physical-success proof.</summary>
public sealed class RuleOriginalSourceSqlCodecRetirementException : Exception
{
    internal RuleOriginalSourceSqlCodecRetirementException(RuleOriginalSourceSqlCodecOwnership owner,
        Exception actualRetirementFailure, object? actualProduced)
        : base("The actual source codec helper retirement is still held.", actualRetirementFailure)
    { Ownership = owner; ActualProduced = actualProduced; }
    public RuleOriginalSourceSqlCodecOwnership Ownership { get; }
    internal object? ActualProduced { get; }
}

/// <summary>Exact owner-issued prepared pure producer; ActualProduced is historical data, never physical authority.</summary>
public sealed class RuleOriginalSourceSqlCodecInvocation<T> where T : class
{
    private readonly RuleOriginalSourceSqlCodecOwnership owner;
    private readonly RuleOriginalSourceSqlCodecOwnership.Invocation actual;
    private readonly Func<T> producer;
    internal RuleOriginalSourceSqlCodecInvocation(RuleOriginalSourceSqlCodecOwnership owner,
        RuleOriginalSourceSqlCodecOwnership.Invocation actual, Func<T> producer)
    { this.owner = owner; this.actual = actual; this.producer = producer; }
    internal RuleOriginalSourceSqlCodecOwnership.Invocation RequireExactOwner(RuleOriginalSourceSqlCodecOwnership exactOwner)
    { if (!ReferenceEquals(owner, exactOwner)) throw new InvalidOperationException("The source codec receiver belongs to another actual owner."); return actual; }
    public T? ActualProduced => actual.ActualProduced as T;
    public T Invoke() => owner.InvokePrepared(actual, producer);
    public void Abandon() => actual.Abandon();
}
