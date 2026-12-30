using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Tapal.Core.Contracts;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    private static readonly AsyncLocal<SourceSnapshotInvocation?> currentSourceSnapshotInvocation = new();

    // Exact live invocation frames, rather than a copied context or counters,
    // identify producers whose actual task would be joined by a public close.
    private sealed class SourceSnapshotInvocation(SourceSnapshotOperation operation, bool body, bool consumer)
    {
        internal readonly SourceSnapshotOperation Operation = operation;
        internal readonly bool Body = body, Consumer = consumer;
        internal SourceSnapshotInvocation? Parent;
        internal readonly TaskCompletionSource Start = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Settlement = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task? ActualTask, ActualCallback;
        internal Exception? RetirementFailure;
        internal bool Live => !Settlement.Task.IsCompleted || ActualTask is { IsCompleted: false };
    }

    private void RequireNotCurrentSourceSnapshotProducer(SourceSnapshotOperation? operation = null)
    {
        for (var current = currentSourceSnapshotInvocation.Value; current is not null; current = current.Parent)
            if (current.Live && ReferenceEquals(current.Operation.Issuer, this) &&
                (operation is null || ReferenceEquals(current.Operation, operation)))
            {
                lock (sourceSnapshotGate)
                    if (sourceSnapshotOperations.Contains(current.Operation) || sourceSnapshotResults.Contains(current.Operation.Result))
                        throw SourceSnapshotHeld();
            }
    }

    private static bool HasLiveSourceSnapshotConsumer()
    {
        for (var current = currentSourceSnapshotInvocation.Value; current is not null; current = current.Parent)
            if (current.Live && current.Consumer) return true;
        return false;
    }

    private static ProfilePhysicalResourceLoan? GetActualProfileSqlPhysicalLoan(Type actualType)
    {
        if (currentSourceSnapshotInvocation.Value is { Body: true } current && current.Live)
        {
            var operation = current.Operation;
            var store = operation.Store;
            lock (store.sourceSnapshotGate)
                if (!store.sourceSnapshotOperations.Contains(operation)) throw SourceSnapshotHeld();
            if (operation.Context is not { } context || !store.OwnsSourceReadContext(context)) throw SourceSnapshotHeld();
            // The lower composite is never a child of its own dependency loan.
            if (actualType == typeof(ProfileOwnedDatabaseLease)) return ProfileMutationDomain.CurrentPhysicalResources;
            return actualType == typeof(SqliteConnection) ? operation.Physical.Connections : operation.Physical.SqlChildren;
        }
        return ProfileMutationDomain.CurrentPhysicalResources;
    }

    private static void RecordCurrentSourceSqlBodyFailure(Exception error)
    {
        if (currentSourceSnapshotInvocation.Value is { Body: true } current && current.Live)
        {
            var operation = current.Operation;
            lock (operation.Store.sourceSnapshotGate)
                if (operation.Store.sourceSnapshotOperations.Contains(operation))
                    operation.Result.Record(error, RuleOriginalSourceSnapshotFault.SqlSnapshot);
            operation.ProfileRead?.RecordBodyFailure(error);
        }
        ProfileMutationDomain.RecordCurrentBodyFailure(error);
    }

    private static RuleOriginalSourceSqlCodecOwnership GetActualSourceSqlCodecOwnership()
    {
        if (currentSourceSnapshotInvocation.Value is not { Body: true } current || !current.Live)
            throw SourceSnapshotHeld();
        var operation = current.Operation;
        lock (operation.Store.sourceSnapshotGate)
            if (!operation.Store.sourceSnapshotOperations.Contains(operation)) throw SourceSnapshotHeld();
        return operation.Result.Codec; // same result-owned actual codec, never a fallback clone
    }

    private sealed class SourceSqlCatalogBuffer : IDisposable
    {
        internal byte[]? Bytes;
        public void Dispose()
        {
            if (Bytes is { } actual) CryptographicOperations.ZeroMemory(actual);
            Bytes = null; // A failed zero keeps the exact buffer in the preowned scope.
        }
    }

    private sealed class SourceSnapshotPhysicalCustody : IAsyncDisposable
    {
        private readonly object gate = new();
        private readonly SourceSnapshotOperation operation;
        internal readonly ProfilePhysicalResourceLoan GuardedLoan, SqlChildren, Connections;
        private readonly ProfileDatabaseLifecycleResourceSlot ordinaryExistingSlot;
        private Task? close, actualCloseProducer;
        private Exception? firstRetirementFailure;
        private SourceSnapshotInspectionAcquisition? acquisition;
        private readonly TaskCompletionSource gateStart = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Task? actualGateAcquisition, actualGateFactory;
        private bool gateHeld;
        internal SourceSnapshotPhysicalCustody(SourceSnapshotOperation operation)
        {
            this.operation = operation;
            GuardedLoan = new(ObserveRetirementFailure);
            SqlChildren = new(RecordRetirementFailure); Connections = new(RecordRetirementFailure);
            ordinaryExistingSlot = new(RecordRetirementFailure, GuardedLoan);
            GuardedLoan.Retain(this); // No lower composite, producer or slot in this graph.
        }
        internal Exception? FirstRetirementFailure { get { lock (gate) return firstRetirementFailure; } }
        private void ObserveRetirementFailure(Exception error)
        {
            lock (gate) firstRetirementFailure ??= error;
            operation.Result.RecordRetirement(error);
            operation.ProfileRead?.RecordRetirementFailure(error);
        }
        internal void RecordRetirementFailure(Exception error)
        {
            // Exact first B is stored before any enclosing observer is invoked.
            lock (gate) firstRetirementFailure ??= error;
            GuardedLoan.RecordRetirementFailure(error);
        }
        internal Task AttachToCurrentWriterAsync()
        {
            var actual = ProfileMutationDomain.CurrentPhysicalResources ?? throw SourceSnapshotHeld();
            actual.Retain(GuardedLoan); // The genuine child producer owns this before layout/native I/O.
            return Task.CompletedTask;
        }
        internal async Task<ProfileOwnedDatabaseLease> AcquireUnconfiguredExistingLifecycleAsync(
            string path, CancellationToken token, Action beforeLower)
        {
            Exception? first = null;
            var diagnostic = new ClaimedProviderDiagnosticFaultScope(
                error => operation.Result.Record(error, RuleOriginalSourceSnapshotFault.Ownership),
                ordinaryExistingSlot.RecordRetirementFailure);
            try
            {
                beforeLower();
                var actual = await LocalDatabaseLease.AcquireForProfileAsync(path, token, requireExisting: true,
                    diagnostic, ordinaryExistingSlot.RetainActual, ordinaryExistingSlot.ConfirmAttemptRetired).ConfigureAwait(false);
                return new ProfileOwnedDatabaseLease(actual, null, ordinaryExistingSlot);
            }
            catch (Exception error) { first = error; operation.Result.Record(error, RuleOriginalSourceSnapshotFault.Ownership); }
            try { await ordinaryExistingSlot.DisposeAsync().ConfigureAwait(false); }
            catch (Exception error) { RecordRetirementFailure(error); }
            ExceptionDispatchInfo.Capture(first!).Throw(); throw first!;
        }
        internal Task AcquireGateAsync()
        {
            lock (gate)
            {
                if (close is not null || actualGateAcquisition is not null) throw SourceSnapshotHeld();
                actualGateAcquisition = AcquireGateCoreAsync(); gateStart.TrySetResult(); return actualGateAcquisition;
            }
        }
        private async Task AcquireGateCoreAsync()
        {
            await gateStart.Task.ConfigureAwait(false);
            try
            {
                actualGateFactory = operation.Store.initializationGate.WaitAsync(CancellationToken.None);
                await actualGateFactory.ConfigureAwait(false); gateHeld = true;
            }
            catch (Exception error) { RecordRetirementFailure(error); throw; }
        }
        internal Task<RuleOriginalSourceInspectionLease> AcquireInspectionAsync(SourceSnapshotContext context)
        {
            var actual = new SourceSnapshotInspectionAcquisition(operation, context); // memory before callback
            lock (gate)
            {
                if (close is not null || acquisition is not null) throw SourceSnapshotHeld();
                acquisition = actual;
            }
            return actual.StartAcquire();
        }
        internal Task<RuleOriginalSourceContinuityFacts> ReadInspectionAsync(RuleOriginalSourceInspectionLease actual)
        {
            SourceSnapshotInspectionAcquisition retained;
            lock (gate) retained = acquisition ?? throw SourceSnapshotHeld();
            if (!ReferenceEquals(retained.Actual, actual)) throw SourceSnapshotHeld();
            return retained.StartRead();
        }
        public ValueTask DisposeAsync()
        {
            TaskCompletionSource start, completion;
            lock (gate)
            {
                if (close is not null) return new(close);
                start = new(TaskCreationOptions.RunContinuationsAsynchronously);
                completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
                close = completion.Task;
            }
            try { actualCloseProducer = CloseAsync(start.Task, completion); start.TrySetResult(); }
            catch (Exception error) { RecordRetirementFailure(error); start.TrySetException(error); completion.TrySetException(FirstRetirementFailure ?? error); }
            return new(completion.Task);
        }
        private async Task CloseAsync(Task start, TaskCompletionSource completion)
        {
            try
            {
                await start.ConfigureAwait(false);
                // No encompassing Producer self-join. Its actual body awaits all
                // callbacks before entering this final physical driver. Core's
                // writer/read close independently drains that genuine execution.
                if (actualGateAcquisition is { } acquiredGate)
                    try { await acquiredGate.ConfigureAwait(false); }
                    catch (Exception error) { RecordRetirementFailure(error); }
                SourceSnapshotInspectionAcquisition? native; lock (gate) native = acquisition;
                if (native is not null)
                    try { await native.DisposeAsync().ConfigureAwait(false); }
                    catch (Exception error) { RecordRetirementFailure(error); }
                // Native failure retains children AND connection. Early child
                // resource retirement remains available throughout the read.
                if (native is null || native.PhysicalRetirement.IsCompletedSuccessfully)
                {
                    try { await SqlChildren.DisposeAsync().ConfigureAwait(false); }
                    catch (Exception error) { RecordRetirementFailure(error); }
                    if (FirstRetirementFailure is null)
                    {
                        try { await Connections.DisposeAsync().ConfigureAwait(false); }
                        catch (Exception error) { RecordRetirementFailure(error); }
                    }
                }
                if (FirstRetirementFailure is null)
                {
                    if (operation.Context is { } context) Volatile.Write(ref context.Live, 0);
                    if (gateHeld) { operation.Store.initializationGate.Release(); gateHeld = false; }
                }
                if (FirstRetirementFailure is { } first) completion.TrySetException(first);
                else completion.TrySetResult();
            }
            catch (Exception error) { RecordRetirementFailure(error); completion.TrySetException(FirstRetirementFailure ?? error); }
        }
    }

    private sealed class SourceSnapshotInspectionAcquisition : IAsyncDisposable
    {
        private readonly object gate = new();
        private readonly SourceSnapshotOperation operation;
        private readonly SourceSnapshotContext context;
        private readonly TaskCompletionSource acquireStart = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource readStart = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource physical = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Task<RuleOriginalSourceInspectionLease>? acquire, actualAcquireFactory;
        private Task<RuleOriginalSourceContinuityFacts>? read, actualReadFactory;
        private Task? close, actualCloseProducer;
        internal RuleOriginalSourceInspectionLease? Actual;
        internal Task PhysicalRetirement => physical.Task;
        internal SourceSnapshotInspectionAcquisition(SourceSnapshotOperation operation, SourceSnapshotContext context)
        { this.operation = operation; this.context = context; }
        internal Task<RuleOriginalSourceInspectionLease> StartAcquire()
        {
            lock (gate)
            {
                if (acquire is not null || close is not null) throw SourceSnapshotHeld();
                acquire = AcquireAsync(); acquireStart.TrySetResult(); return acquire;
            }
        }
        private async Task<RuleOriginalSourceInspectionLease> AcquireAsync()
        {
            await acquireStart.Task.ConfigureAwait(false);
            actualAcquireFactory = operation.Inspector.AcquireSourceInspectionAsync(context, CancellationToken.None);
            Actual = await actualAcquireFactory.ConfigureAwait(false); // Adopt before origin validation.
            return Actual ?? throw SourceSnapshotHeld();
        }
        internal Task<RuleOriginalSourceContinuityFacts> StartRead()
        {
            lock (gate)
            {
                if (read is not null || close is not null || Actual is null) throw SourceSnapshotHeld();
                read = ReadAsync(); readStart.TrySetResult(); return read;
            }
        }
        private async Task<RuleOriginalSourceContinuityFacts> ReadAsync()
        {
            await readStart.Task.ConfigureAwait(false);
            actualReadFactory = Actual!.ReadSourceDomainsAsync(CancellationToken.None);
            return await actualReadFactory.ConfigureAwait(false);
        }
        public ValueTask DisposeAsync()
        {
            TaskCompletionSource start;
            lock (gate)
            {
                if (close is not null) return new(close);
                start = new(TaskCreationOptions.RunContinuationsAsynchronously); close = physical.Task;
            }
            try { actualCloseProducer = CloseAsync(start.Task); start.TrySetResult(); }
            catch (Exception error) { start.TrySetException(error); physical.TrySetException(error); }
            return new(physical.Task);
        }
        private async Task CloseAsync(Task start)
        {
            try
            {
                await start.ConfigureAwait(false);
                if (acquire is { } acquiring)
                    try { Actual ??= await acquiring.ConfigureAwait(false); }
                    catch (Exception error) { operation.Result.Record(error, RuleOriginalSourceSnapshotFault.SourceInspection); }
                if (read is { } reading)
                    try { await reading.ConfigureAwait(false); }
                    catch (RuleOriginalSourceInspectionKnownException error)
                    { operation.Result.Record(error.Facts.FirstFailure ?? error.InnerException ?? error, RuleOriginalSourceSnapshotFault.SourceInspection); }
                    catch (Exception error) { operation.Result.Record(Actual?.FirstFailure ?? error, RuleOriginalSourceSnapshotFault.SourceInspection); }
                if (Actual is not { } actual)
                    throw SourceSnapshotHeld(); // Failed-return acquisition is not a physical proof.
                try { await actual.DisposeAsync().ConfigureAwait(false); }
                catch (Exception error) { operation.Result.Record(actual.FirstFailure ?? error, RuleOriginalSourceSnapshotFault.SourceInspection); }
                // This actual cached promise is separate from historical read A.
                await actual.JoinPhysicalRetirementAsync().ConfigureAwait(false);
                Actual = null; physical.TrySetResult();
            }
            catch (Exception error) { physical.TrySetException(error); }
        }
    }
}
