using System.Buffers.Binary;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.Platform;

public sealed partial class ProfileExportOutputRegistry
{
    internal sealed partial class ProjectedSqlTableRead
    {
        // These boundaries are issued only while the existing complete TPST
        // decoder validates the real sealed payload. No row DTO is retained.
        [StructLayout(LayoutKind.Explicit, Size = 48)]
        private struct RowBoundary
        {
            [FieldOffset(0)] internal long Start;
            [FieldOffset(8)] internal long End;
            [FieldOffset(16)] internal long Page;
            [FieldOffset(24)] internal long RowId;
            [FieldOffset(32)] internal byte HasRowId;
            [FieldOffset(33)] internal byte PhotoOccurrenceObserved;
            [FieldOffset(40)] internal long PhotoOccurrenceOffset;
        }
        private RowBoundary[]? rowIndex;
        private long indexedRecordStart, indexedRows;
        private bool rowIndexAdmitted, rowIndexReady, indexedRowBusy;
        private Task? rowIndexDriver, indexedRowBody, indexedRowBridge;
        private ProfileTransferSqlArchiveRow? indexedRow;
        private Func<ProfileTransferSqlArchiveRow, CancellationToken, Task>? indexedRowConsumer;

        internal Task BuildRowIndexAsync(CancellationToken token)
        {
            RequireNotCurrentUse(); requireSource(); token.ThrowIfCancellationRequested();
            lock (entry.Owner.gate) lock (readGate)
            {
                RequireExactRegistry(entry.Owner);
                if (rowIndexDriver is not null || use is not null || close is not null || rowIndexAdmitted) throw Invalid();
                entry.Owner.scopedSchedule!.ReserveProjectedSqlRowIndex(this, observedTable.DeliveredRowCount);
                rowIndexAdmitted = true;
                rowIndex = new RowBoundary[checked((int)observedTable.DeliveredRowCount)];
                var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                rowIndexDriver = BuildIndexActualAsync(start.Task, token);
                start.TrySetResult(); return rowIndexDriver;
            }
        }
        private async Task BuildIndexActualAsync(Task start, CancellationToken token)
        {
            await start.ConfigureAwait(false);
            Exception? first = null;
            try
            {
                await ReadRowsAsync(_ => Task.CompletedTask, token).ConfigureAwait(false);
                if (KnownSummary is not { } summary || summary.EmittedRows != indexedRows ||
                    summary.EmittedRows != observedTable.DeliveredRowCount || summary.EmittedPages != observedTable.DeliveredPageCount)
                    throw Invalid();
                rowIndexReady = true;
            }
            catch (Exception error) { first = error; RecordBody(error); }
            await RetireReusablePeakAsync().ConfigureAwait(false);
            first = firstBody ?? firstRetirement ?? first;
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        }
        private void ObserveIndexBoundary(ProfileTransferSqlArchiveRow row, long start, long end)
        {
            if (!rowIndexAdmitted) return; // Existing ordinary sequential API remains unchanged.
            var index = rowIndex ?? throw Invalid();
            if (row.SourceRowOrdinal != indexedRows || indexedRows >= index.LongLength || start < 0 || end <= start + 9 ||
                end > expectedSeal.PlaintextLength || row.TableName != observedTable.Table.Name ||
                row.SourceRowId.HasValue != observedTable.Table.HasSourceRowId) throw Invalid();
            index[checked((int)indexedRows++)] = new RowBoundary { Start = start, End = end, Page = row.SourcePageOrdinal,
                RowId = row.SourceRowId ?? 0, HasRowId = row.SourceRowId.HasValue ? (byte)1 : (byte)0 };
        }
        // Pure selection from this already-issued actual closed reader; ordinal
        // input never supplies a SQL/native read or current-account certificate.
        internal long IndexedRowWireLength(long ordinal)
        {
            RequireNotCurrentUse(); requireSource();
            lock (readGate)
            {
                if (!rowIndexReady || rowIndexDriver is not { IsCompletedSuccessfully: true } || close is not null ||
                    ordinal < 0 || ordinal >= indexedRows || firstBody is not null || firstRetirement is not null) throw Invalid();
                var item = rowIndex![checked((int)ordinal)]; return item.End - item.Start - 9;
            }
        }
        internal ProfileTransferPhotoSqlTableDeclaration ObservedPhotoTableDeclaration(long sourceNamespace)
        {
            if (sourceNamespace != 0) throw Invalid(); // This issuer is the genuine current SQL source only.
            RequireNotCurrentUse(); requireSource();
            if (!rowIndexReady || rowIndexDriver is not { IsCompletedSuccessfully: true } || close is not null) throw Invalid();
            return new(entry.Declaration.ItemId, sourceNamespace, expectedHeader.SourceCatalog,
                checked((ushort)observedTable.Table.Ordinal), observedTable.Table.Name, observedTable.Table.SchemaSha256);
        }
        internal ProfileTransferItem ObservedArchiveItem()
        {
            RequireExactRegistry(entry.Owner); requireSource();
            if (!rowIndexReady || rowIndexDriver is not { IsCompletedSuccessfully: true }) throw Invalid();
            return new(entry.Declaration.ItemId, entry.Declaration.Kind, entry.Declaration.PayloadSchemaVersion,
                expectedSeal.PlaintextLength, expectedSeal.PlaintextSha256);
        }
        internal long ObservedRows => observedTable.DeliveredRowCount;
        internal long ObservedPages => observedTable.DeliveredPageCount;
        internal void ObserveCurrentPhotoOccurrence(ProfileExportAssetLedger.LedgerReader.CurrentSqlPhotoOccurrence query,
            PhotoContextSpool actualSpool, ReadOnlyMemory<byte> actualBinding)
        {
            actualSpool.RequireCurrentOccurrenceLookup(entry.Owner); query.Require(entry.Owner);
            _ = IndexedRowWireLength(query.SourceRow);
            var bytes = actualBinding.Span;
            if (expectedHeader.TableName != "contacts" || query.Catalog != expectedHeader.SourceCatalog ||
                query.Table != observedTable.Table.Ordinal || query.Route != 2 || bytes.Length != 160 ||
                BinaryPrimitives.ReadUInt16LittleEndian(bytes[10..]) != 6 ||
                BinaryPrimitives.ReadInt64LittleEndian(bytes[48..]) != 0 ||
                BinaryPrimitives.ReadUInt32LittleEndian(bytes[56..]) != 1 ||
                BinaryPrimitives.ReadInt32LittleEndian(bytes[60..]) != 0 ||
                BinaryPrimitives.ReadInt32LittleEndian(bytes[64..]) != query.Catalog ||
                BinaryPrimitives.ReadInt32LittleEndian(bytes[68..]) != query.Table ||
                BinaryPrimitives.ReadInt64LittleEndian(bytes[72..]) != query.SourceRow ||
                BinaryPrimitives.ReadInt64LittleEndian(bytes[88..]) != query.CopyActualSource(entry.Owner).TapeOffset) throw Invalid();
            ref var boundary = ref rowIndex![checked((int)query.SourceRow)];
            var present = (BinaryPrimitives.ReadUInt32LittleEndian(bytes[12..]) & 1) != 0;
            var rowId = BinaryPrimitives.ReadInt64LittleEndian(bytes[80..]);
            if (present != (boundary.HasRowId == 1) || present && rowId != boundary.RowId ||
                boundary.PhotoOccurrenceObserved != 0) throw Invalid();
            boundary.PhotoOccurrenceOffset = query.CopyActualSource(entry.Owner).TapeOffset;
            boundary.PhotoOccurrenceObserved = 1;
        }
        internal long RequireObservedCurrentPhotoRow(long row, long? rowId)
        {
            _ = IndexedRowWireLength(row);
            var boundary = rowIndex![checked((int)row)];
            if (boundary.PhotoOccurrenceObserved != 1 || rowId != (boundary.HasRowId == 1 ? boundary.RowId : (long?)null)) throw Invalid();
            return boundary.PhotoOccurrenceOffset;
        }
        internal Task ReadIndexedRowAsync(long ordinal,
            Func<ProfileTransferSqlArchiveRow, CancellationToken, Task> borrower, CancellationToken token)
        {
            ArgumentNullException.ThrowIfNull(borrower);
            _ = IndexedRowWireLength(ordinal); token.ThrowIfCancellationRequested();
            lock (entry.Owner.gate) lock (readGate)
            {
                if (indexedRowBusy || indexedRowBridge is { IsCompleted: false } || memoryReserved || close is not null) throw Invalid();
                ReserveReusablePeak(); indexedRowBusy = true; destinationsRetired = false;
                indexedRowConsumer = borrower;
                frame = new(this, currentRead.Value);
                var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                indexedRowBody = ReadIndexedActualAsync(frame, rowIndex![checked((int)ordinal)], ordinal, start.Task, token);
                indexedRowBridge = JoinIndexedActualAsync(indexedRowBody);
                start.TrySetResult(); return indexedRowBridge;
            }
        }
        private void ReserveReusablePeak()
        {
            var columns = ProfileTransferSqlCarrierPolicy.Specification(expectedHeader.TableName, expectedHeader.SourceCatalog).Columns.Count;
            var bytes = checked(ProfileTransferQueuedProjection.MaximumSqlRecordReadBytes +
                2L * ProfileTransferQueuedProjection.MaximumSqlRecordWireBytes + 64L * columns + 8192);
            var references = checked(3 * 4096 + 8 * columns + 128);
            entry.Owner.scopedSchedule!.ReserveProjectedSqlReadMemory(this, bytes, references); memoryReserved = true;
        }
        private async Task ReadIndexedActualAsync(ReadFrame actualFrame, RowBoundary boundary, long ordinal,
            Task start, CancellationToken token)
        {
            await start.ConfigureAwait(false);
            Exception? first = null;
            byte[]? prefix = null, bytes = null;
            try
            {
                currentRead.Value = actualFrame; actualFrame.Active = true; requireSource();
                ReserveProjection(); position = boundary.Start;
                await projection!.ConsumeAsync(async () =>
                {
                    try
                    {
                        prefix = projection.Run(() => projection.AllocateTemporaryBytes(9));
                        await ReadIndexedExactAsync(prefix, token).ConfigureAwait(false);
                        var length = BinaryPrimitives.ReadInt64LittleEndian(prefix.AsSpan(1));
                        if (prefix[0] != (byte)ProfileTransferSqlTableArchiveRecordKind.SqlRow ||
                            length != boundary.End - boundary.Start - 9 || length <= 0 ||
                            length > ProfileTransferQueuedProjection.MaximumSqlRecordWireBytes || length > int.MaxValue) throw Invalid();
                        bytes = projection.Run(() => projection.AllocateTemporaryBytes(checked((int)length)));
                        await ReadIndexedExactAsync(bytes, token).ConfigureAwait(false);
                        if (position != boundary.End) throw Invalid();
                        indexedRow = ProfileTransferSqlArchiveCodec.DecodeRow(projection, bytes, token);
                        if (indexedRow.TableName != expectedHeader.TableName || indexedRow.SourceSchemaSha256 != expectedHeader.SourceSchemaSha256 ||
                            indexedRow.SourceCatalog != expectedHeader.SourceCatalog || indexedRow.SourceRowOrdinal != ordinal ||
                            indexedRow.SourcePageOrdinal != boundary.Page ||
                            indexedRow.SourceRowId != (boundary.HasRowId == 1 ? boundary.RowId : (long?)null)) throw Invalid();
                        actualConsumer = indexedRowConsumer!(indexedRow, token) ?? throw Invalid();
                        await actualConsumer.ConfigureAwait(false);
                    }
                    catch (Exception error) { first = error; RecordBody(error); }
                    // Explicit temporary retirement B stays outside Consume's
                    // body throw path. The actual reads and borrower have settled.
                    finally
                    {
                        if (bytes is not null) try { projection.RetireTemporary(bytes); bytes = null; } catch (Exception error) { RecordRetirement(error); }
                        if (prefix is not null) try { projection.RetireTemporary(prefix); prefix = null; } catch (Exception error) { RecordRetirement(error); }
                    }
                    if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
                }).ConfigureAwait(false);
            }
            catch (Exception error) { first = error; RecordBody(error); }
            finally
            {
                if (await RetireProjectionAsync().ConfigureAwait(false)) indexedRow = null;
                actualFrame.Active = false;
                try { currentRead.Value = actualFrame.Parent; } catch (Exception error) { RecordRetirement(error); }
            }
            first = firstBody ?? firstRetirement ?? first;
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        }
        private async Task ReadIndexedExactAsync(Memory<byte> destination, CancellationToken token)
        {
            var at = 0;
            while (at < destination.Length)
            {
                var count = await CopyStagedAsync(destination[at..], token).ConfigureAwait(false);
                if (count <= 0 || count > destination.Length - at) throw Invalid();
                at = checked(at + count);
            }
        }
        private async Task JoinIndexedActualAsync(Task actual)
        {
            Exception? first = null;
            try { await actual.ConfigureAwait(false); } catch (Exception error) { first = error; }
            await RetireReusablePeakAsync().ConfigureAwait(false);
            lock (readGate) indexedRowBusy = false;
            first = firstBody ?? firstRetirement ?? first;
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        }
        private async Task RetireReusablePeakAsync()
        {
            if (!await RetireProjectionAsync().ConfigureAwait(false)) return;
            if (firstRetirement is not null) return;
            reader = null; rowConsumer = null; indexedRowConsumer = null; indexedRow = null;
            destinationsRetired = true;
            if (memoryReserved)
            {
                try { entry.Owner.scopedSchedule!.RetireProjectedSqlReadMemory(this); memoryReserved = false; }
                catch (Exception error) { RecordRetirement(error); }
            }
        }
    }
}
