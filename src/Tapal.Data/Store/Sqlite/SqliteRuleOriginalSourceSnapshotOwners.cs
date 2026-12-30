using System.Runtime.ExceptionServices;
using Microsoft.Data.Sqlite;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    private sealed class SourceSnapshotOperation : RuleOriginalSourceSnapshotOperation
    {
        private readonly object gate = new();
        internal readonly SqliteLocalMailStore Store;
        internal readonly IRuleOriginalSourceContinuityInspector Inspector;
        internal readonly RuleContinuityProfileBinding Binding;
        internal readonly Task? EarlierInitialization;
        internal readonly ProfileMutationReadLease? ProfileRead;
        internal readonly PortableMailCaptureOwner? PortableCapture;
        internal readonly Func<ProfileLogicalSqlTable, ReadOnlyMemory<byte>, Task>? ProfilePageConsumer;
        internal readonly SourceSnapshotResult Result;
        internal readonly SourceSnapshotPhysicalCustody Physical;
        internal readonly SourceSnapshotInvocation BodyInvocation;
        internal readonly TaskCompletionSource<bool> Start = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task? Producer;
        private readonly TaskCompletionSource connectionReadStart = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Task<SqliteConnection>? actualConnectionRead;
        internal ProfileOwnedDatabaseLease? Lifecycle;
        internal SourceSnapshotContext? Context;
        internal IProfileMutationExecution? LifecycleExecution;
        private readonly HashSet<SourceSnapshotInvocation> pageConsumers = new(64);
        private readonly TaskCompletionSource lowerAcquireStart = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Task<ProfileOwnedDatabaseLease>? lowerAcquisition, actualLowerFactory;
        private Task? executionRetirement, actualPhysicalCloseProducer, physicalClose, close;
        private bool closing, taken, transferred;
        private Task<RuleOriginalSourceSnapshotResult>? take;
        internal SourceSnapshotOperation(SqliteLocalMailStore owner, IRuleOriginalSourceContinuityInspector inspector,
            RuleContinuityProfileBinding binding, Task? earlier, ProfileMutationReadLease? profileRead = null,
            Func<ProfileLogicalSqlTable, ReadOnlyMemory<byte>, Task>? profilePageConsumer = null,
            PortableMailCaptureOwner? portableCapture = null) : base(owner)
        {
            Store = owner; Inspector = inspector; Binding = binding; EarlierInitialization = earlier;
            ProfileRead = profileRead; PortableCapture = portableCapture;
            Result = new(owner, this, binding); Physical = new(this);
            BodyInvocation = new(this, body: true, consumer: false);
            // Both owners are actual memory resources at construction. The
            // capture-only barrier is retained before Query helper factories;
            // later Encode invocations belong to the separate result lifetime.
            Physical.SqlChildren.Retain(Result.Codec.CaptureTemporaryRetirement);
            ProfilePageConsumer = profilePageConsumer is null ? null :
                (table, bytes) => RunPageConsumerAsync(profilePageConsumer, table, bytes);
        }
        public override Task ProducerSettlement => Producer ?? throw SourceSnapshotHeld();
        internal Task<SqliteConnection> StartConnectionReadAsync()
        {
            lock (gate)
            {
                if (actualConnectionRead is not null) throw SourceSnapshotHeld();
                // The actual registered parent owns this gated helper task before
                // its selected-layout or secret-provider body can begin.
                actualConnectionRead = Store.OpenOriginalSourceReadConnectionCoreAsync(Result, connectionReadStart.Task);
                connectionReadStart.TrySetResult();
                return actualConnectionRead;
            }
        }
        internal Task<ProfileOwnedDatabaseLease> AcquireLifecycleAsync()
        {
            lock (gate)
            {
                if (lowerAcquisition is not null) throw SourceSnapshotHeld();
                lowerAcquisition = AcquireLowerAsync(); lowerAcquireStart.TrySetResult(); return lowerAcquisition;
            }
        }
        private async Task<ProfileOwnedDatabaseLease> AcquireLowerAsync()
        {
            await lowerAcquireStart.Task.ConfigureAwait(false);
            try
            {
                if (ProfileRead is { } read)
                {
                    read.RetainPhysicalOwner(Physical.GuardedLoan);
                    actualLowerFactory = read.AcquireExistingOwnedDatabaseLifecycleAsync(Store.options.DatabasePath,
                        CancellationToken.None, Physical.GuardedLoan);
                }
                else actualLowerFactory = Store.AcquireExistingOperationLeaseAsync(CancellationToken.None, Physical);
                Lifecycle = await actualLowerFactory.ConfigureAwait(false); return Lifecycle;
            }
            catch (Exception error)
            {
                Result.Record(error, RuleOriginalSourceSnapshotFault.Ownership);
                // The configured/read factories retain their actual partial slot.
                // A failed return supplies no private lower-retirement promise to
                // this operation; retain this exact owner conservatively as well.
                Physical.RecordRetirementFailure(SourceSnapshotHeld());
                throw;
            }
        }
        internal void RetireLifecycleExecution()
        {
            TaskCompletionSource completion;
            lock (gate)
            {
                if (executionRetirement is not null) return;
                completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
                executionRetirement = completion.Task;
            }
            try { LifecycleExecution?.Dispose(); LifecycleExecution = null; completion.TrySetResult(); }
            catch (Exception error) { Physical.RecordRetirementFailure(error); completion.TrySetException(error); }
        }
        // Private producer-finally entry: it never joins the encompassing Producer.
        // Public operation/result/store closes guard and join that actual task first.
        internal Task CompletePhysicalFromProducerAsync()
        {
            TaskCompletionSource start, completion;
            lock (gate)
            {
                if (physicalClose is not null) return physicalClose;
                start = new(TaskCreationOptions.RunContinuationsAsynchronously);
                completion = new(TaskCreationOptions.RunContinuationsAsynchronously); physicalClose = completion.Task;
            }
            try { actualPhysicalCloseProducer = ClosePhysicalAsync(start.Task, completion); start.TrySetResult(); }
            catch (Exception error) { Physical.RecordRetirementFailure(error); start.TrySetException(error); completion.TrySetException(error); }
            return completion.Task;
        }
        private async Task ClosePhysicalAsync(Task start, TaskCompletionSource completion)
        {
            try
            {
                await start.ConfigureAwait(false);
                await Physical.DisposeAsync().ConfigureAwait(false);
                if (executionRetirement is { } execution) await execution.ConfigureAwait(false);
                if (Physical.FirstRetirementFailure is { } failure) throw failure;
                if (LifecycleExecution is not null) throw SourceSnapshotHeld();
                if (Lifecycle is { } life) { await life.DisposeAsync().ConfigureAwait(false); Lifecycle = null; }
                completion.TrySetResult();
            }
            catch (Exception error) { Physical.RecordRetirementFailure(error); completion.TrySetException(Physical.FirstRetirementFailure ?? error); }
            finally { Volatile.Write(ref Result.PhysicalCloseComplete, 1); } // Attempt settlement data only.
        }
        internal Task JoinPhysicalRetirementAsync() { lock (gate) return physicalClose ?? throw SourceSnapshotHeld(); }
        internal bool PhysicalRetirementConfirmed { get { lock (gate) return physicalClose is { IsCompletedSuccessfully: true }; } }
        internal bool PhysicalAttemptSettled { get { lock (gate) return physicalClose is { IsCompleted: true }; } }
        private Task RunPageConsumerAsync(Func<ProfileLogicalSqlTable, ReadOnlyMemory<byte>, Task> consumer,
            ProfileLogicalSqlTable table, ReadOnlyMemory<byte> bytes)
        {
            var invocation = new SourceSnapshotInvocation(this, body: false, consumer: true)
                { Parent = currentSourceSnapshotInvocation.Value };
            try
            {
                lock (gate)
                {
                    pageConsumers.RemoveWhere(value => !value.Live);
                    if (pageConsumers.Count >= 64) throw SourceSnapshotHeld();
                    pageConsumers.Add(invocation);
                    invocation.ActualTask = RunPageConsumerCoreAsync(invocation, consumer, table, bytes);
                }
                invocation.Start.TrySetResult(); return invocation.ActualTask!;
            }
            catch (Exception error)
            {
                Result.Record(error, RuleOriginalSourceSnapshotFault.Consumer);
                invocation.Start.TrySetException(error);
                if (invocation.ActualTask is null) invocation.Settlement.TrySetResult();
                throw;
            }
        }
        private async Task RunPageConsumerCoreAsync(SourceSnapshotInvocation invocation,
            Func<ProfileLogicalSqlTable, ReadOnlyMemory<byte>, Task> consumer, ProfileLogicalSqlTable table, ReadOnlyMemory<byte> bytes)
        {
            var previous = currentSourceSnapshotInvocation.Value; Exception? first = null;
            try
            {
                await invocation.Start.Task.ConfigureAwait(false);
                currentSourceSnapshotInvocation.Value = invocation;
                invocation.ActualCallback = consumer(table, bytes);
                await invocation.ActualCallback.ConfigureAwait(false);
            }
            catch (Exception error) { first = error; Result.Record(error, RuleOriginalSourceSnapshotFault.Consumer); }
            finally
            {
                try { currentSourceSnapshotInvocation.Value = previous; }
                catch (Exception error)
                { invocation.RetirementFailure ??= error; first ??= error; Physical.RecordRetirementFailure(error); }
                invocation.Settlement.TrySetResult();
            }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        }
        public override Task<RuleOriginalSourceSnapshotResult> TakeResultAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested(); Store.RequireNotCurrentSourceSnapshotProducer(this);
            lock (gate)
            {
                if (closing || taken || Producer is null) throw SourceSnapshotHeld();
                var start = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                take = TakeAsync(start.Task); taken = true; start.TrySetResult(true); return take;
            }
        }
        private async Task<RuleOriginalSourceSnapshotResult> TakeAsync(Task start)
        {
            await start.ConfigureAwait(false); await Producer!.ConfigureAwait(false);
            if (!Store.OwnsSourceSnapshotResult(Result)) throw SourceSnapshotHeld();
            lock (gate) transferred = true;
            if (Result.FirstFailure is OutOfMemoryException fatal)
                throw new RuleOriginalSourceSnapshotKnownException(Result, fatal);
            return Result;
        }
        public override ValueTask DisposeAsync()
        {
            Store.RequireNotCurrentSourceSnapshotProducer(this);
            lock (gate)
            {
                if (close is not null) return new(close);
                var start = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                close = CloseAsync(start.Task, Producer, take); closing = true; start.TrySetResult(true); return new(close);
            }
        }
        private async Task CloseAsync(Task start, Task? producer, Task? admittedTake)
        {
            await start.ConfigureAwait(false); Exception? first = null;
            if (producer is not null)
                try { await producer.ConfigureAwait(false); } catch (Exception error) { first = Result.FirstFailure ?? error; }
            if (admittedTake is not null)
                try { await admittedTake.ConfigureAwait(false); }
                catch (RuleOriginalSourceSnapshotKnownException error) { first ??= Result.FirstFailure ?? error.InnerException ?? error; }
                catch (Exception error) { first ??= Result.FirstFailure ?? error; }
            try { await JoinPhysicalRetirementAsync().ConfigureAwait(false); }
            catch (Exception error) { first ??= Result.FirstFailure ?? error; }
            bool claimed; lock (gate) claimed = transferred;
            if (!claimed)
                try { await Result.DisposeAsync().ConfigureAwait(false); } catch (Exception error) { first ??= Result.FirstFailure ?? error; }
            first ??= Result.FirstFailure;
            if (PhysicalRetirementConfirmed) Store.ForgetSourceOperation(this);
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        }
    }

    private sealed class SourceSnapshotResult : RuleOriginalSourceSnapshotResult
    {
        private readonly object gate = new();
        private readonly SqliteLocalMailStore owner;
        internal readonly SourceSnapshotOperation Operation;
        internal RuleOriginalSourceSqlSnapshot Sql = RuleOriginalExecutionCodec.CaptureSourceSqlSnapshot(
            RuleOriginalSourceSqlReadState.Unobserved, null, null, null, null, null, null, Array.Empty<RuleOriginalSourceSqlRow>());
        internal ProfileLogicalSqlSection ProfileSql = ProfileLogicalSnapshotCodec.CaptureSection(
            ProfileLogicalSqlReadState.Unobserved, null, null, null, null, null, null, Array.Empty<ProfileLogicalSqlTableObservation>());
        internal bool ProfileReadCommitKnown;
        internal RuleOriginalSourceContinuityFacts? ContinuityFacts;
        internal int PhysicalCloseComplete, Closed;
        internal bool PhysicalRetirementAttempted, PhysicalRetirementFailed;
        private Exception? firstFailure, firstBufferRetirementFailure;
        private RuleOriginalSourceSnapshotFault firstFault;
        private byte[]? sqlFrame;
        private readonly SemaphoreSlim consumerSerial = new(1, 1);
        private readonly HashSet<SourceSnapshotInvocation> consumers = new(64);
        private readonly ProfilePhysicalResourceLoan buffers;
        internal readonly RuleOriginalSourceSqlCodecOwnership Codec;
        private readonly ProfilePhysicalResourceScope<SourceSqlCodecFrameAlias> frameOwner;
        private RuleOriginalSourceSqlCodecInvocation<byte[]>? actualFrameEncoding;
        private readonly TaskCompletionSource bufferRetirement = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool closing;
        private Task? close;
        internal SourceSnapshotResult(SqliteLocalMailStore owner, SourceSnapshotOperation operation,
            RuleContinuityProfileBinding binding) : base(owner, binding)
        {
            this.owner = owner; Operation = operation;
            buffers = new(RecordBufferRetirement);
            Codec = new(RecordCodecBodyFailure, RecordCaptureCodecRetirement, RecordBufferRetirement);
            buffers.Retain(Codec); // genuine complete owner before any codec factory
            frameOwner = ProfilePhysicalResourceScope<SourceSqlCodecFrameAlias>.Create(
                () => new SourceSqlCodecFrameAlias(Codec), buffers);
        }
        public override Exception? FirstFailure { get { lock (gate) return firstFailure; } }
        internal (Exception? Failure, RuleOriginalSourceSnapshotFault Fault) FirstKnownFailure
        { get { lock (gate) return (firstFailure, firstFault); } }
        internal void Record(Exception error, RuleOriginalSourceSnapshotFault fault)
        { lock (gate) if (firstFailure is null) { firstFailure = error; firstFault = fault; } }
        internal void RecordIfPresent(Exception? error, RuleOriginalSourceSnapshotFault fault)
        { if (error is not null) Record(error, fault); }
        internal void RecordRetirement(Exception error)
        { PhysicalRetirementFailed = true; Record(error, RuleOriginalSourceSnapshotFault.PhysicalRetirement); }
        private void RecordBufferRetirement(Exception error)
        { lock (gate) firstBufferRetirementFailure ??= error; RecordRetirement(error); }
        private void RecordCodecBodyFailure(Exception error)
        {
            // Record the actual result's first A before any codec cleanup B
            // reaches its retained physical/result observers. This exact issued
            // receiver distinguishes only the original late encoding phase.
            Record(error, actualFrameEncoding is null ? RuleOriginalSourceSnapshotFault.SqlSnapshot :
                RuleOriginalSourceSnapshotFault.Encoding);
            ProfileMutationDomain.RecordCurrentBodyFailure(error);
            Operation.ProfileRead?.RecordBodyFailure(error);
        }
        private void RecordCaptureCodecRetirement(Exception error) => Operation.Physical.RecordRetirementFailure(error);
        internal void EnsureFrame()
        {
            if (sqlFrame is not null) return;
            Exception? knownRetirement;
            lock (gate) knownRetirement = firstBufferRetirementFailure;
            if (knownRetirement is not null) ExceptionDispatchInfo.Capture(knownRetirement).Throw();
            var invocation = Codec.PrepareEncode(Sql);
            actualFrameEncoding = invocation; // exact receiver retained before its factories
            try
            {
                frameOwner.Value.Bytes = invocation.Invoke();
                sqlFrame = frameOwner.Value.Bytes;
            }
            catch
            {
                // Validated actual bytes may precede temporary retirement B.
                // Retrieval is from the same preowned invocation, independent
                // of a diagnostic wrapper's allocation or successful return.
                if (invocation.ActualProduced is { } known)
                { frameOwner.Value.Bytes = known; sqlFrame = known; }
                throw;
            }
        }
        private sealed class SourceSqlCodecFrameAlias(RuleOriginalSourceSqlCodecOwnership actualOwner) : IDisposable
        {
            internal byte[]? Bytes;
            public void Dispose()
            {
                if (Bytes is { } actual) actualOwner.RetireReturnedBuffer(actual);
                Bytes = null; // only the same genuine cached zero attempt clears this alias
            }
        }
        public override Task<T> RunRetainedExportUseAsync<T>(
            Func<RuleOriginalSourceSnapshotObservation, Task<T>> consumer, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(consumer); cancellationToken.ThrowIfCancellationRequested();
            if (HasLiveSourceSnapshotConsumer()) throw SourceSnapshotHeld();
            var invocation = new SourceSnapshotInvocation(Operation, body: false, consumer: true)
                { Parent = currentSourceSnapshotInvocation.Value };
            try
            {
                lock (owner.sourceSnapshotGate)
                {
                    if (owner.sourceStoreClosing || !owner.OwnsSourceSnapshotResult(this)) throw SourceSnapshotHeld();
                    lock (gate)
                    {
                        consumers.RemoveWhere(value => !value.Live);
                        if (closing || consumers.Count >= 64 || Volatile.Read(ref Closed) != 0) throw SourceSnapshotHeld();
                        consumers.Add(invocation);
                        var actual = RunConsumerAsync(invocation, consumer); invocation.ActualTask = actual;
                        invocation.Start.TrySetResult(); return actual;
                    }
                }
            }
            catch (Exception error)
            {
                Record(error, RuleOriginalSourceSnapshotFault.Consumer); invocation.Start.TrySetException(error);
                if (invocation.ActualTask is null) invocation.Settlement.TrySetResult(); throw;
            }
        }
        private async Task<T> RunConsumerAsync<T>(SourceSnapshotInvocation invocation,
            Func<RuleOriginalSourceSnapshotObservation, Task<T>> consumer)
        {
            var serialHeld = false; var prior = currentSourceSnapshotInvocation.Value;
            Exception? consumerFirst = null; T value = default!;
            try
            {
                await invocation.Start.Task.ConfigureAwait(false);
                await consumerSerial.WaitAsync(CancellationToken.None).ConfigureAwait(false); serialHeld = true;
                currentSourceSnapshotInvocation.Value = invocation;
                if (!owner.OwnsSourceSnapshotResult(this)) throw SourceSnapshotHeld();
                EnsureFrame();
                if (ContinuityFacts is { } facts)
                {
                    if (!ReferenceEquals(facts.Inspector, Operation.Inspector) ||
                        !ReferenceEquals(facts.Context, Operation.Context) || !Operation.Inspector.OwnsSourceInspectionFacts(facts)) throw SourceSnapshotHeld();
                    var borrowedUse = facts.RunRetainedUseAsync(actual => consumer(View(actual)), CancellationToken.None);
                    invocation.ActualCallback = borrowedUse; value = await borrowedUse.ConfigureAwait(false);
                }
                else
                {
                    var actual = consumer(View(null)); invocation.ActualCallback = actual; value = await actual.ConfigureAwait(false);
                }
            }
            catch (Exception error) { consumerFirst = error; Record(error, RuleOriginalSourceSnapshotFault.Consumer); }
            finally
            {
                try { currentSourceSnapshotInvocation.Value = prior; }
                catch (Exception error)
                { invocation.RetirementFailure ??= error; consumerFirst ??= error; RecordBufferRetirement(error); }
                if (serialHeld)
                    try { consumerSerial.Release(); }
                    catch (Exception error)
                    { invocation.RetirementFailure ??= error; consumerFirst ??= error; RecordBufferRetirement(error); }
                invocation.Settlement.TrySetResult();
            }
            if (consumerFirst is not null) ExceptionDispatchInfo.Capture(consumerFirst).Throw(); return value;
        }
        private RuleOriginalSourceSnapshotObservation View(RuleOriginalSourceContinuityObservation? native)
        {
            RuleOriginalSourceSnapshotFault fault; lock (gate) fault = firstFault;
            return new(ExpectedBinding, Sql, sqlFrame!, native, fault,
                PhysicalRetirementAttempted, PhysicalRetirementFailed || native?.PhysicalOwnerRetirementFailed == true);
        }
        public override ValueTask DisposeAsync()
        {
            owner.RequireNotCurrentSourceSnapshotProducer(Operation);
            lock (gate)
            {
                if (close is not null) return new(close);
                var actual = consumers.ToArray(); // Fallible snapshot before seal/cache.
                var start = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                close = CloseAsync(start.Task, actual); closing = true; start.TrySetResult(true); return new(close);
            }
        }
        private async Task CloseAsync(Task start, SourceSnapshotInvocation[] actual)
        {
            try
            {
                await start.ConfigureAwait(false);
                if (Operation.Producer is { } producer)
                    try { await producer.ConfigureAwait(false); } catch (Exception error) { Record(error, RuleOriginalSourceSnapshotFault.Ownership); }
                foreach (var invocation in actual)
                {
                    if (invocation.ActualTask is { } task)
                        try { await task.ConfigureAwait(false); } catch (Exception error) { Record(error, RuleOriginalSourceSnapshotFault.Consumer); }
                    await invocation.Settlement.Task.ConfigureAwait(false);
                    if (invocation.RetirementFailure is { } invocationFailure) RecordBufferRetirement(invocationFailure);
                }
                if (ContinuityFacts is { } facts)
                {
                    try { await facts.DisposeAsync().ConfigureAwait(false); }
                    catch (Exception error) { Record(facts.FirstFailure ?? error, RuleOriginalSourceSnapshotFault.PhysicalRetirement); }
                    try { await facts.JoinBufferRetirementAsync().ConfigureAwait(false); ContinuityFacts = null; }
                    catch (Exception error) { RecordBufferRetirement(error); }
                }
                try { await buffers.DisposeAsync().ConfigureAwait(false); sqlFrame = null; }
                catch (Exception error) { RecordBufferRetirement(error); }
                Exception? failure; lock (gate) failure = firstBufferRetirementFailure;
                if (failure is null)
                {
                    Volatile.Write(ref Closed, 1); owner.ForgetSourceResult(this); bufferRetirement.TrySetResult();
                }
                else bufferRetirement.TrySetException(failure);
            }
            catch (Exception error) { RecordBufferRetirement(error); bufferRetirement.TrySetException(firstBufferRetirementFailure ?? error); }
            if (FirstFailure is { } first) ExceptionDispatchInfo.Capture(first).Throw();
        }
        internal Task JoinBufferRetirementAsync()
        { owner.RequireNotCurrentSourceSnapshotProducer(Operation); lock (gate) { if (close is null) throw SourceSnapshotHeld(); return bufferRetirement.Task; } }
    }
}
