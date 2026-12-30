using System.Runtime.ExceptionServices;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.Platform;

public sealed partial class ProfileExportOutputRegistry
{
    // Persistent finite credit covers this retained owner, its read gate,
    // source observer/barrier delegates and one-shot run/close frame, promises
    // and bridges. Admission precedes even Data's delegate/owner factories.
    internal void ReserveProjectedSqlReadOwner(StageProducer actualProducer)
    {
        RequireNotCurrentProducer(); ArgumentNullException.ThrowIfNull(actualProducer);
        lock (gate)
        {
            var entry = actualProducer.entry; RequireStage(entry);
            if (!ReferenceEquals(entry.Producer, actualProducer) || scopedSchedule is null ||
                closing || captureFrozen || envelope is not null || firstBodyFailure is not null ||
                firstRetirementFailure is not null || entry.ProjectedRead is not null ||
                entry.ProjectedOwnerAdmitted || entry.Pack is not null || entry.FileOwner is not null ||
                entry.LastProducer is { Active: true } ||
                entry.LastProducer?.Actual is not { IsCompletedSuccessfully: true } ||
                entry.Fact is null || entry.Declaration.Kind != ProfileTransferPayloadKind.LogicalMailboxData)
                throw Invalid();
            scopedSchedule.ReserveProjectedSqlReadOwner(entry, 8192, 128);
        }
    }

    // Only the genuine Data TableSlot calls this seam. Its private source
    // barrier is retained with the exact producer/seal before any decoder runs.
    internal ProjectedSqlTableRead ReserveProjectedSqlTableRead(StageProducer actualProducer,
        object actualSourceOwner, Action requirePhysicalSourceClosed,
        ProfileTransferSqlTableArchiveHeader actualWriterHeader,
        ProfileLogicalSqlTableObservation actualTable,
        ProfileTransferSqlTableObservation actualObservation,
        ProfileExportPrivateStage.StageFact actualSeal,
        Action<Exception> sourceBody, Action<Exception> sourceRetirement)
    {
        RequireNotCurrentProducer();
        ArgumentNullException.ThrowIfNull(actualProducer);
        ArgumentNullException.ThrowIfNull(actualSourceOwner);
        ArgumentNullException.ThrowIfNull(requirePhysicalSourceClosed);
        ArgumentNullException.ThrowIfNull(actualWriterHeader);
        ArgumentNullException.ThrowIfNull(actualObservation);
        ArgumentNullException.ThrowIfNull(actualTable);
        ArgumentNullException.ThrowIfNull(actualSeal);
        ArgumentNullException.ThrowIfNull(sourceBody);
        ArgumentNullException.ThrowIfNull(sourceRetirement);
        requirePhysicalSourceClosed();
        lock (gate)
        {
            var entry = actualProducer.entry; RequireStage(entry);
            if (!ReferenceEquals(entry.Producer, actualProducer) || scopedSchedule is null ||
                closing || captureFrozen || envelope is not null || firstBodyFailure is not null ||
                firstRetirementFailure is not null || entry.ProjectedRead is not null ||
                !entry.ProjectedOwnerAdmitted ||
                entry.Pack is not null || entry.FileOwner is not null ||
                entry.LastProducer is { Active: true } ||
                entry.LastProducer?.Actual is not { IsCompletedSuccessfully: true } ||
                !ReferenceEquals(entry.Fact, actualSeal) ||
                entry.Declaration.Kind != ProfileTransferPayloadKind.LogicalMailboxData ||
                entry.Declaration.PayloadSchemaVersion != ProfileTransferSqlTableArchiveCodec.PayloadSchemaForCatalog(actualWriterHeader.SourceCatalog) ||
                actualWriterHeader.RecordKind != ProfileTransferSqlTableArchiveRecordKind.SqlRow ||
                actualObservation.TableName != actualWriterHeader.TableName ||
                actualObservation.SourceSchemaSha256 != actualWriterHeader.SourceSchemaSha256 ||
                actualObservation.SourceClassification != ProfileLogicalSqlTableClass.Persisted ||
                actualTable.Table.Classification != ProfileLogicalSqlTableClass.Persisted ||
                (actualTable.Table.Ordinal<0 || actualTable.Table.Ordinal>=ProfileLogicalSqlLimits.MaximumTablesForCatalog(actualWriterHeader.SourceCatalog)) ||
                actualTable.Table.Name != actualWriterHeader.TableName ||
                actualTable.Table.SchemaSha256 != actualWriterHeader.SourceSchemaSha256 ||
                actualTable.DeliveredRowCount != actualObservation.DeliveredRowCount ||
                actualTable.DeliveredPageCount != actualObservation.DeliveredPageCount)
                throw Invalid();
            var actual = new ProjectedSqlTableRead(entry, actualSourceOwner, requirePhysicalSourceClosed,
                actualWriterHeader, actualTable, actualObservation, actualSeal, sourceBody, sourceRetirement);
            entry.ProjectedRead = actual; // Retain the actual child before its stage binding.
            entry.Stage.BindProjectedSqlRead(entry, actual);
            return actual;
        }
    }

    // One exact sealed payload, one serial row consumer, no source/Stream grant.
    internal sealed partial class ProjectedSqlTableRead : IAsyncDisposable
    {
        private readonly object readGate = new();
        private readonly StageEntry entry;
        private readonly object sourceOwner;
        private readonly Action requireSource;
        private readonly Action<Exception> sourceBody, sourceRetirement;
        private readonly ProfileTransferSqlTableArchiveHeader expectedHeader;
        private readonly ProfileLogicalSqlTableObservation observedTable;
        private readonly ProfileTransferSqlTableObservation expectedObservation;
        private readonly ProfileExportPrivateStage.StageFact expectedSeal;
        private static readonly AsyncLocal<ReadFrame?> currentRead = new();
        private ReadFrame? frame;
        private Task? use, close, actualCloseProducer, actualConsumer;
        private Task<int>? actualCopiedRead;
        private Task<ProfileTransferSqlTableArchiveHeader>? actualHeader;
        private Task<ProfileTransferSqlTableArchiveRecord>? actualRecord;
        private Task? actualProjectionClose;
        private ProfileTransferQueuedProjection? projection;
        private ProfileTransferSqlTableArchiveCodec.Reader? reader;
        private ProfileTransferSqlTableArchiveRecord? heldRecord;
        private Func<ProfileTransferSqlArchiveRow, Task>? rowConsumer;
        private long position;
        private bool memoryReserved, destinationsRetired;
        private Exception? firstBody, firstRetirement;
        // Only scalar counts and the already-held genuine header/observation
        // survive row-loan retirement. Fresh decoder metadata is not retained.
        internal readonly record struct ClosedTableSummary(ProfileTransferSqlTableArchiveHeader Header,
            long EmittedRows, long EmittedPages, long CanonicalRecordBytes, long EncodedBytes,
            ProfileTransferSqlTableObservation SourceObservation);
        internal ClosedTableSummary? KnownSummary { get; private set; }

        private sealed class ReadFrame(ProjectedSqlTableRead owner, ReadFrame? parent)
        {
            internal readonly ProjectedSqlTableRead Owner = owner;
            internal readonly ReadFrame? Parent = parent;
            internal bool Active;
        }
        internal ProjectedSqlTableRead(StageEntry entry, object sourceOwner, Action requireSource,
            ProfileTransferSqlTableArchiveHeader header, ProfileLogicalSqlTableObservation table,
            ProfileTransferSqlTableObservation observation,
            ProfileExportPrivateStage.StageFact seal, Action<Exception> sourceBody, Action<Exception> sourceRetirement)
        {
            this.entry = entry; this.sourceOwner = sourceOwner; this.requireSource = requireSource;
            expectedHeader = header; observedTable = table; expectedObservation = observation; expectedSeal = seal;
            this.sourceBody = sourceBody; this.sourceRetirement = sourceRetirement;
        }
        internal void RequireExactRegistry(ProfileExportOutputRegistry registry)
        {
            if (!ReferenceEquals(entry.Owner, registry)) throw Invalid();
            lock (registry.gate)
            {
                registry.RequireStage(entry);
                if (!ReferenceEquals(entry.ProjectedRead, this) || !ReferenceEquals(entry.Fact, expectedSeal)) throw Invalid();
            }
        }
        internal void RequireExactSourceOwner(object actual)
        { if (!ReferenceEquals(sourceOwner, actual)) throw Invalid(); }
        internal void RequireExactStage(StageEntry actualEntry, ProfileExportPrivateStage actualStage)
        {
            RequireExactRegistry(entry.Owner);
            if (!ReferenceEquals(entry, actualEntry) || !ReferenceEquals(entry.Stage, actualStage)) throw Invalid();
        }
        internal void RequireCurrentStageCommand(ProfileExportPrivateStage actualStage)
        {
            RequireExactStage(entry, actualStage);
            var actual = currentRead.Value;
            lock (readGate)
                if (actual is null || !ReferenceEquals(actual.Owner, this) || !ReferenceEquals(actual, frame) ||
                    !actual.Active || use is null || firstRetirement is not null) throw Invalid();
            requireSource(); // Genuine immutable Data source/result barrier, not caller-supplied data.
        }
        internal void RequireNotCurrentUse()
        {
            for (var actual = currentRead.Value; actual is not null; actual = actual.Parent)
                if (ReferenceEquals(actual.Owner, this) && actual.Active) throw Invalid();
        }
        private void RecordBody(Exception error)
        {
            // The Stage bridge can return its exact cached context-retirement
            // B after its native read body settled. Preserve that classification.
            bool stageRetirement;
            lock (entry.Owner.gate) stageRetirement = ReferenceEquals(error, entry.Owner.firstRetirementFailure);
            if (stageRetirement) { RecordRetirement(error); return; }
            lock (readGate)
            {
                if (ReferenceEquals(error, firstRetirement)) return;
                firstBody ??= error;
            }
            entry.Owner.RecordBodyFailure(error);
            try { sourceBody(error); } catch { }
        }
        private void RecordRetirement(Exception error)
        {
            lock (readGate) firstRetirement ??= error;
            entry.Owner.RecordRetirementFailure(error);
            try { sourceRetirement(error); } catch { }
        }

        // The actual consumer borrows the whole decoded row until its task
        // settles. It must not keep a DTO alias after that task returns.
        internal Task ReadRowsAsync(Func<ProfileTransferSqlArchiveRow, Task> actualRowConsumer,
            CancellationToken token)
        {
            ArgumentNullException.ThrowIfNull(actualRowConsumer); token.ThrowIfCancellationRequested();
            RequireNotCurrentUse(); entry.Owner.RequireNotCurrentProducer(); requireSource();
            TaskCompletionSource start; Task actual;
            lock (entry.Owner.gate)
            {
                RequireExactRegistry(entry.Owner);
                if (entry.Owner.closing || entry.Owner.captureFrozen || entry.Owner.envelope is not null ||
                    entry.Owner.firstBodyFailure is not null || entry.Owner.firstRetirementFailure is not null)
                    throw Invalid();
                lock (readGate)
                {
                    if (use is not null || close is not null) throw Invalid();
                    rowConsumer = actualRowConsumer;
                    frame = new(this, currentRead.Value);
                    start = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    actual = ReadActualAsync(frame, start.Task, token);
                    use = actual; // Blocked real consumer bridge before any decoder or read factory.
                }
            }
            start.TrySetResult(); return actual;
        }
        private async Task ReadActualAsync(ReadFrame actualFrame, Task start, CancellationToken token)
        {
            await start.ConfigureAwait(false); Exception? first = null;
            try
            {
                currentRead.Value = actualFrame; actualFrame.Active = true;
                requireSource();
                // Actual stage FD/chunk are already charged and remain held.
                // The schedule admits input+UTF8+UTF16 scratch, modeled strings,
                // field destinations and projection/close snapshots before factories.
                var columns = ProfileTransferSqlCarrierPolicy.Specification(
                    expectedHeader.TableName, expectedHeader.SourceCatalog).Columns.Count;
                var bytes = checked(ProfileTransferQueuedProjection.MaximumSqlRecordReadBytes +
                    2L * ProfileTransferQueuedProjection.MaximumSqlRecordWireBytes + 64L * columns + 8192);
                var references = checked(3 * 4096 + 8 * columns + 128);
                entry.Owner.scopedSchedule!.ReserveProjectedSqlReadMemory(this, bytes, references);
                memoryReserved = true;
                reader = ProfileTransferSqlTableArchiveCodec.CreateReader();
                ReserveProjection();
                actualHeader = reader.ReadHeaderAsync(projection!, CopyStagedAsync, token);
                if (await actualHeader.ConfigureAwait(false) != expectedHeader) throw Invalid();
                if (!await RetireProjectionAsync().ConfigureAwait(false)) throw firstRetirement ?? Invalid();
                while (true)
                {
                    token.ThrowIfCancellationRequested(); requireSource();
                    ReserveProjection();
                    indexedRecordStart = position;
                    actualRecord = reader.ReadNextAsync(projection!, CopyStagedAsync, token);
                    heldRecord = await actualRecord.ConfigureAwait(false);
                    if (heldRecord.Terminal is { } terminal)
                    {
                        if (heldRecord.SqlRow is not null || heldRecord.QueuedRow is not null ||
                            terminal.Header != expectedHeader || terminal.SourceObservation != expectedObservation ||
                            terminal.EncodedBytes != expectedSeal.PlaintextLength || position != expectedSeal.PlaintextLength)
                            throw Invalid();
                        KnownSummary = new(expectedHeader, terminal.EmittedRows, terminal.EmittedPages,
                            terminal.CanonicalRecordBytes, terminal.EncodedBytes, expectedObservation);
                    }
                    else
                    {
                        var row = heldRecord.SqlRow ?? throw Invalid();
                        if (heldRecord.QueuedRow is not null) throw Invalid();
                        ObserveIndexBoundary(row, indexedRecordStart, position);
                        actualConsumer = rowConsumer!(row) ?? throw Invalid();
                        await actualConsumer.ConfigureAwait(false);
                    }
                    var done = heldRecord.Terminal is not null;
                    if (!await RetireProjectionAsync().ConfigureAwait(false)) throw firstRetirement ?? Invalid();
                    if (done) break;
                }
            }
            catch (Exception error) { first = error; RecordBody(error); }
            finally
            {
                // Cleanup B is cached separately; it never replaces a raw A or
                // travels through Registry's body-producer classification.
                await RetireProjectionAsync().ConfigureAwait(false);
                try { currentRead.Value = actualFrame.Parent; }
                catch (Exception error) { RecordRetirement(error); }
                actualFrame.Active = false;
            }
            lock (readGate) first = firstBody ?? firstRetirement ?? first;
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        }
        private void ReserveProjection()
        {
            if (projection is not null || heldRecord is not null || actualProjectionClose is not null) throw Invalid();
            projection = ProfileTransferQueuedProjection.ForSqlRecordRead(RecordBody, RecordRetirement, RecordRetirement);
        }
        private async Task<int> CopyStagedAsync(Memory<byte> borrowedDestination, CancellationToken token)
        {
            RequireCurrentStageCommand(entry.Stage); token.ThrowIfCancellationRequested();
            if (borrowedDestination.IsEmpty) throw Invalid();
            var offered = borrowedDestination[..Math.Min(borrowedDestination.Length,
                ProfileTransferEnvelopeLimits.PlaintextChunkBytes)];
            actualCopiedRead = entry.Stage.ReadProjectedSqlChunkAsync(this, position, offered, token);
            var amount = await actualCopiedRead.ConfigureAwait(false);
            if (amount < 0 || amount > offered.Length || checked(position + amount) > expectedSeal.PlaintextLength)
                throw Invalid();
            position = checked(position + amount); return amount;
        }
        private async Task<bool> RetireProjectionAsync()
        {
            if (projection is not { } actual) return true;
            try
            {
                // The real decoder and consumer have settled before this close.
                // Unknown B retains the DTO, task results and projection alias.
                actualProjectionClose ??= CloseProjectionAsync(actual);
                await actualProjectionClose.ConfigureAwait(false);
                projection = null; heldRecord = null; actualRecord = null; actualHeader = null;
                actualConsumer = null; actualCopiedRead = null; actualProjectionClose = null;
                return true;
            }
            catch (Exception error) { RecordRetirement(error); return false; }
        }
        private static async Task CloseProjectionAsync(ProfileTransferQueuedProjection actual) =>
            await actual.DisposeAsync().ConfigureAwait(false);
        public ValueTask DisposeAsync()
        {
            RequireNotCurrentUse();
            TaskCompletionSource start, completion;
            lock (readGate)
            {
                if (close is not null) return new(close);
                start = new(TaskCreationOptions.RunContinuationsAsynchronously);
                completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
                close = completion.Task;
                actualCloseProducer = CloseActualAsync(start.Task, completion, rowIndexDriver ?? use);
            }
            start.TrySetResult(); return new(completion.Task);
        }
        private async Task CloseActualAsync(Task start, TaskCompletionSource completion, Task? actualUse)
        {
            try
            {
                await start.ConfigureAwait(false);
                if (actualUse is not null)
                    try { await actualUse.ConfigureAwait(false); } catch { /* Raw A/B already independently cached. */ }
                if (indexedRowBridge is { } indexed)
                    try { await indexed.ConfigureAwait(false); } catch { /* A/B independently cached. */ }
                await RetireProjectionAsync().ConfigureAwait(false);
                lock (readGate)
                {
                    if (firstRetirement is not null) throw firstRetirement;
                    if (projection is not null || heldRecord is not null || actualConsumer is not null ||
                        actualRecord is not null || actualHeader is not null || actualCopiedRead is not null)
                        throw Invalid();
                    reader = null; rowConsumer = null; indexedRow = null; rowIndex = null;
                    indexedRowConsumer = null; indexedRowBody = null; indexedRowBridge = null; destinationsRetired = true;
                }
                if (memoryReserved) entry.Owner.scopedSchedule!.RetireProjectedSqlReadMemory(this);
                completion.TrySetResult(); // Borrower B-only close; stage FD remains owned by Registry.
            }
            catch (Exception error) { RecordRetirement(error); completion.TrySetException(firstRetirement ?? error); }
        }
        internal void RequireMemoryDestinationsRetired()
        {
            lock (readGate)
                if (!destinationsRetired || reader is not null || projection is not null || heldRecord is not null ||
                    rowConsumer is not null || actualConsumer is not null || actualRecord is not null ||
                    actualHeader is not null || actualCopiedRead is not null || actualProjectionClose is not null ||
                    use is { IsCompleted: false } || indexedRowBody is { IsCompleted: false } ||
                    indexedRow is not null || indexedRowConsumer is not null || firstRetirement is not null) throw Invalid();
        }
        internal void RequireConfirmedBorrowerClose()
        {
            RequireNotCurrentUse();
            lock (readGate)
                if (close is not { IsCompletedSuccessfully: true } || firstRetirement is not null ||
                    !destinationsRetired) throw Invalid();
        }
        // Independent physical stage cleanup needs the actual descriptor users
        // settled. A cached projection-zero B still retains its separate model
        // graph/credit, but cannot keep an otherwise settled payload FD open.
        internal void RequireSettledReadBorrower()
        {
            RequireNotCurrentUse();
            lock (readGate)
                if (close is not { IsCompleted: true } || use is { IsCompleted: false } ||
                    frame is { Active: true } || actualCopiedRead is { IsCompleted: false } ||
                    actualRecord is { IsCompleted: false } || actualHeader is { IsCompleted: false } ||
                    actualConsumer is { IsCompleted: false } || indexedRowBody is { IsCompleted: false } ||
                    indexedRowBridge is { IsCompleted: false }) throw Invalid();
        }
    }
}
