using System.Buffers.Binary;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Platform;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    // Copied inert source coordinates only. A dense episode ordinal is never a
    // SQL row, an alias or permission to obtain either a source or a target.
    internal readonly record struct ProfileRulesEpisodeCoordinate(int EpisodeOrdinal,
        int RosterFormat, int SourceTableOrdinal, ushort KnownTableId, int KeyFieldOrdinal,
        long PageOrdinal, long RowOrdinal, long? SourceRowId);
    internal readonly record struct ProfileRulesEpisodeCorrespondenceSummary(
        RuleOriginalSourceSqlReadState RulesState, ProfileLogicalSqlReadState SqlState,
        bool ReadCommitKnown, int CapturedEpisodes, int MatchedEpisodes,
        long ObservedEpisodeRows, long UnmatchedSourceRows, bool CompleteCorrespondence);

    internal Task ObserveProfileRulesEpisodeCorrespondenceAsync(ProfilePortableMailCapture capture,
        Func<ProfileExportOutputRegistry.StageProducer, ProfileRulesEpisodeCorrespondenceSummary, CancellationToken, Task> summaryConsumer,
        Func<ProfileRulesEpisodeCoordinate, CancellationToken, Task> coordinateConsumer, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(summaryConsumer); ArgumentNullException.ThrowIfNull(coordinateConsumer);
        if (capture is not PortableMailCaptureOwner actual || !ReferenceEquals(actual.Store, this)) throw SourceSnapshotHeld();
        RequirePortableMailOwner(actual);
        return actual.ObserveRulesEpisodeCorrespondenceAsync(summaryConsumer, coordinateConsumer, token);
    }

    private sealed partial class PortableMailCaptureOwner
    {
        private RulesEpisodeCorrespondence? rulesCorrespondence;
        private void ReserveRulesEpisodeCorrespondence()
        {
            Store.RequirePortableMailOwner(this);
            read.RequireCurrentOwnership(Store.ProfileMutationParticipant ?? throw SourceSnapshotHeld(), Store);
            if (started || closing || rulesCorrespondence is not null) throw SourceSnapshotHeld();
            registry.ReserveRulesEpisodeCorrespondenceOwnership(RulesEpisodeCorrespondence.PayloadBytes,
                RulesEpisodeCorrespondence.ReferenceDestinations);
            var actual = new RulesEpisodeCorrespondence(this);
            rulesCorrespondence = actual; // Strong child custody before backing-array factories.
            actual.Allocate();
        }
        private void CopyRulesEpisodePageBeforeOmission(ProfileSqlBorrowedRead retained,
            ProfileLogicalSqlTable table, ReadOnlyMemory<byte> borrowedPage)
        {
            if (rulesCorrespondence is not { } actual) return;
            Store.RequirePortableMailOwner(this); Store.RequireProfileLogicalSqlRead(retained);
            read.RequireCurrentOwnership(Store.ProfileMutationParticipant ?? throw SourceSnapshotHeld(), Store);
            var operation = source ?? throw SourceSnapshotHeld();
            if (!ReferenceEquals(logical, retained) || !ReferenceEquals(operation, retained.Context.Operation) ||
                !ReferenceEquals(operation.Context, retained.Context) || closing) throw SourceSnapshotHeld();
            var observed = retained.ObservedTables.SingleOrDefault(value => ReferenceEquals(value.Table, table)) ?? throw SourceSnapshotHeld();
            actual.CopyPage(retained, observed, borrowedPage.Span);
        }
        internal Task ObserveRulesEpisodeCorrespondenceAsync(
            Func<ProfileExportOutputRegistry.StageProducer, ProfileRulesEpisodeCorrespondenceSummary, CancellationToken, Task> summaryConsumer,
            Func<ProfileRulesEpisodeCoordinate, CancellationToken, Task> coordinateConsumer, CancellationToken token)
        {
            token.ThrowIfCancellationRequested(); RequireNotCurrentPortableMailProducer(this);
            Store.RequirePortableMailOwner(this);
            read.RequireCurrentOwnership(Store.ProfileMutationParticipant ?? throw SourceSnapshotHeld(), Store);
            lock (gate)
            {
                var actual = rulesCorrespondence ?? throw SourceSnapshotHeld();
                var slot = rulesArchive ?? throw SourceSnapshotHeld();
                if (closing || slot.ActualCapture is not { IsCompletedSuccessfully: true } ||
                    slot.Producer is null || slot.Receiver is null || slot.KnownSeal is null || slot.KnownData is null)
                    throw SourceSnapshotHeld();
                return actual.Observe(slot, summaryConsumer, coordinateConsumer, token);
            }
        }

        private sealed class RulesEpisodeCorrespondence(PortableMailCaptureOwner owner) : IAsyncDisposable
        {
            internal const int ReferenceDestinations = 128;
            internal const long PayloadBytes = 32L * RuleOriginalExecutionCodec.MaximumSourceSqlRows +
                RuleOriginalExecutionCodec.MaximumSourceSqlRows + 4 * 32 + 16384;
            // Four Int32 + two Int64 fields: 32 scalar bytes per element. No raw
            // ID, roster, receipt, authority bytes or live page is copied here.
            private struct Coordinate
            {
                internal int Format, Table, KnownTable, Field;
                internal long Page, Row;
            }
            private struct TableState
            {
                internal ProfileLogicalSqlTable? Table;
                internal int KnownTable;
                internal long Pages, Rows;
            }
            private Coordinate[]? coordinates;
            private byte[]? matched;
            private TableState[]? tables;
            private RuleOriginalSourceSqlSnapshot? candidate;
            private Task? observation, close, actualClose;
            private readonly TaskCompletionSource observationStart = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly TaskCompletionSource closeStart = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly TaskCompletionSource closeResult = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private Exception? firstRetirement;
            private int matchedCount;
            private long unmatchedRows;
            private bool allocated, closing;

            internal void Allocate()
            {
                if (allocated || closing) throw SourceSnapshotHeld();
                coordinates = new Coordinate[RuleOriginalExecutionCodec.MaximumSourceSqlRows];
                matched = new byte[RuleOriginalExecutionCodec.MaximumSourceSqlRows];
                tables = new TableState[4]; allocated = true;
            }
            internal void BindCandidate(RuleOriginalSourceSqlSnapshot? actual)
            {
                if (!allocated || closing) throw SourceSnapshotHeld();
                if (actual is null) return;
                if (candidate is not null && !ReferenceEquals(candidate, actual)) throw SourceSnapshotHeld();
                candidate = actual; // Only the private actual producer calls this hook.
            }
            internal bool IsKnownRetirement(Exception error) => ReferenceEquals(error, firstRetirement);
            private static int TableIndex(string name) => name switch
            {
                "rule_original_executions" => 0, "rule_original_preview_captures" => 1,
                "rule_original_undos" => 2, "rule_original_journal_identity" => 3,
                _ => throw SourceSnapshotHeld()
            };
            private static int Format(int table) => table < 3 ? table + 1 : 0;
            private static int KnownTable(ProfileLogicalSqlTable table)
            {
                for (var index = 0; index < ProfileSqlTables.Length; index++)
                    if (ProfileSqlTables[index].Name == table.Name) return index;
                throw SourceSnapshotHeld();
            }
            internal void CopyPage(ProfileSqlBorrowedRead retained, ProfileLogicalSqlTableObservation observed,
                ReadOnlySpan<byte> bytes)
            {
                if (!allocated || closing || observation is not null || bytes.Length > ProfileLogicalSqlLimits.MaximumPageBytes ||
                    retained.ObservedCatalog is not { } catalog || retained.TextEncoding is not { } encoding)
                    throw SourceSnapshotHeld();
                var table = observed.Table;
                ProfileTransferSqlCarrierPolicy.RequireShape(table, catalog);
                if (table.HasSourceRowId || table.Classification != ProfileLogicalSqlTableClass.Persisted) throw SourceSnapshotHeld();
                var index = TableIndex(table.Name); ref var state = ref tables![index];
                var known = KnownTable(table);
                if (state.Table is not null && (!ReferenceEquals(state.Table, table) || state.KnownTable != known)) throw SourceSnapshotHeld();
                state.Table = table; state.KnownTable = known;
                var reader = new ScalarReader(bytes); reader.Expect("TPLP0001"u8);
                if (reader.I32() != table.Ordinal) throw new ProfileSqlMalformedException();
                foreach (var character in table.SchemaSha256) if (reader.Byte() != character) throw new ProfileSqlMalformedException();
                var page = reader.I64(); var first = reader.I64(); var count = reader.I32();
                if (reader.I32() != table.Columns.Count || reader.Byte() != 0 || reader.Byte() != (byte)encoding ||
                    count is < 1 or > ProfileLogicalSqlLimits.MaximumRowsPerPage || page != observed.DeliveredPageCount ||
                    first != observed.DeliveredRowCount || page != state.Pages || first != state.Rows ||
                    first < 0 || count > observed.ObservedRowCount - first) throw new ProfileSqlMalformedException();
                var keyField = -1; var formatField = -1;
                if (index < 3)
                {
                    var name = index == 2 ? "undo_id" : "execution_id";
                    for (var column = 0; column < table.Columns.Count; column++) if (table.Columns[column].Name == name)
                    { if (keyField >= 0) throw new ProfileSqlMalformedException(); keyField = column; }
                    if (keyField < 0) throw new ProfileSqlMalformedException();
                    if (index == 1 || index == 0 && catalog == FutureRuleExecutionStorageFormat.MinimumCatalog)
                    {
                        var formatName = index == 0 ? "roster_format" : "format_version";
                        for (var column = 0; column < table.Columns.Count; column++)
                            if (table.Columns[column].Name == formatName)
                            { if (formatField >= 0) throw new ProfileSqlMalformedException(); formatField = column; }
                        if (formatField < 0) throw new ProfileSqlMalformedException();
                    }
                }
                for (var row = 0; row < count; row++)
                {
                    ReadOnlySpan<byte> key = default; var actualFormat = Format(index);
                    for (var column = 0; column < table.Columns.Count; column++)
                    {
                        var kind = (ProfileLogicalSqlCellKind)reader.Byte();
                        if (kind is ProfileLogicalSqlCellKind.Integer or ProfileLogicalSqlCellKind.Real)
                        {
                            var value = reader.I64();
                            if (column == formatField)
                            {
                                if (kind != ProfileLogicalSqlCellKind.Integer ||
                                    (index == 0 ? value is not (1 or 4) : value is not (2 or 5))) throw new ProfileSqlMalformedException();
                                actualFormat = (int)value;
                            }
                        }
                        else if (kind is ProfileLogicalSqlCellKind.TextBytes or ProfileLogicalSqlCellKind.Blob)
                        {
                            var length = reader.I32();
                            if (length < 0 || length > ProfileLogicalSqlLimits.MaximumScalarBytes) throw new ProfileSqlMalformedException();
                            var value = reader.Take(length); if (column == keyField) key = value;
                        }
                        else if (kind != ProfileLogicalSqlCellKind.Null) throw new ProfileSqlMalformedException();
                        var declared = table.Columns[column].DeclaredType;
                        if (kind != ProfileLogicalSqlCellKind.Null && (declared == "integer" ? kind != ProfileLogicalSqlCellKind.Integer :
                            declared == "text" ? kind != ProfileLogicalSqlCellKind.TextBytes : declared == "blob" ? kind != ProfileLogicalSqlCellKind.Blob : true))
                            throw new ProfileSqlMalformedException();
                        if (column == keyField && kind != ProfileLogicalSqlCellKind.TextBytes) throw new ProfileSqlMalformedException();
                        if (index == 0 && column == formatField && kind != ProfileLogicalSqlCellKind.Integer)
                            throw new ProfileSqlMalformedException();
                    }
                    if (index == 3) continue; // Journal identity is observed, never an episode.
                    ValidateKey(key, encoding);
                    var episode = FindEpisode(key, encoding);
                    if (episode < 0)
                    {
                        if (candidate?.ReadState == RuleOriginalSourceSqlReadState.Complete) throw new ProfileSqlMalformedException();
                        unmatchedRows = checked(unmatchedRows + 1); continue;
                    }
                    var original = candidate!.Originals[episode];
                    if (original.Row.RosterFormatVersion != actualFormat || matched![episode] != 0)
                        throw new ProfileSqlMalformedException();
                    coordinates![episode] = new() { Format = actualFormat, Table = table.Ordinal, KnownTable = known,
                        Field = keyField, Page = page, Row = checked(first + row) };
                    matched[episode] = 1; matchedCount++;
                }
                reader.End(); state.Rows = checked(first + count); state.Pages = checked(page + 1);
            }
            private static ushort Code(ReadOnlySpan<byte> value, ProfileLogicalSqlTextEncoding encoding, int index) =>
                encoding == ProfileLogicalSqlTextEncoding.Utf8 ? value[index] :
                encoding == ProfileLogicalSqlTextEncoding.Utf16LittleEndian ? BinaryPrimitives.ReadUInt16LittleEndian(value.Slice(index * 2, 2)) :
                encoding == ProfileLogicalSqlTextEncoding.Utf16BigEndian ? BinaryPrimitives.ReadUInt16BigEndian(value.Slice(index * 2, 2)) : throw new ProfileSqlMalformedException();
            private static void ValidateKey(ReadOnlySpan<byte> value, ProfileLogicalSqlTextEncoding encoding)
            {
                var width = encoding == ProfileLogicalSqlTextEncoding.Utf8 ? 1 : 2;
                if (value.Length != 32 * width) throw new ProfileSqlMalformedException();
                for (var index = 0; index < 32; index++)
                    if (Code(value, encoding, index) is not (>= '0' and <= '9' or >= 'a' and <= 'f')) throw new ProfileSqlMalformedException();
            }
            private int FindEpisode(ReadOnlySpan<byte> key, ProfileLogicalSqlTextEncoding encoding)
            {
                if (candidate is null) return -1;
                var lower = 0; var upper = candidate.Originals.Count;
                while (lower < upper)
                {
                    var middle = lower + (upper - lower) / 2; var expected = candidate.Originals[middle].Row.ExecutionId; var comparison = 0;
                    for (var index = 0; index < 32; index++)
                    { var actual = Code(key, encoding, index); comparison = actual < expected[index] ? -1 : actual > expected[index] ? 1 : 0; if (comparison != 0) break; }
                    if (comparison == 0) return middle;
                    if (comparison < 0) upper = middle; else lower = middle + 1;
                }
                return -1;
            }
            internal Task Observe(RulesArchiveSlot slot,
                Func<ProfileExportOutputRegistry.StageProducer, ProfileRulesEpisodeCorrespondenceSummary, CancellationToken, Task> summaryConsumer,
                Func<ProfileRulesEpisodeCoordinate, CancellationToken, Task> coordinateConsumer, CancellationToken token)
            {
                if (!allocated || closing || observation is not null) throw SourceSnapshotHeld();
                observation = ObserveCoreAsync(slot, summaryConsumer, coordinateConsumer, token);
                observationStart.TrySetResult(); return observation;
            }
            private async Task ObserveCoreAsync(RulesArchiveSlot slot,
                Func<ProfileExportOutputRegistry.StageProducer, ProfileRulesEpisodeCorrespondenceSummary, CancellationToken, Task> summaryConsumer,
                Func<ProfileRulesEpisodeCoordinate, CancellationToken, Task> coordinateConsumer, CancellationToken token)
            {
                await observationStart.Task.ConfigureAwait(false);
                await owner.RunRetainedRulesSourceUseAsync(async actualCandidate =>
                {
                    if (!ReferenceEquals(candidate, actualCandidate) || !ReferenceEquals(owner.rulesArchive, slot) ||
                        slot.ActualCapture is not { IsCompletedSuccessfully: true } || slot.KnownData is not { } archive ||
                        slot.KnownSeal is null || slot.Producer is null || slot.Receiver is null || closing)
                        throw SourceSnapshotHeld();
                    var result = owner.result ?? throw SourceSnapshotHeld(); var section = result.ProfileSql;
                    long episodeRows = 0; var tablesComplete = section.ObservedCatalogCount is not null;
                    var requiredMask = section.ObservedCatalogCount switch { 94 => 9, 95 => 11, 96 or 97 or 98 or 99 or 100 => 15, _ => 0 };
                    var observedMask = 0;
                    foreach (var observed in section.Tables)
                    {
                        if (!IsPortableRulesTable(observed.Table.Name)) continue;
                        var index = TableIndex(observed.Table.Name); ref var state = ref tables![index];
                        var bit = 1 << index; if ((observedMask & bit) != 0) throw new ProfileSqlMalformedException();
                        observedMask |= bit;
                        ProfileTransferSqlCarrierPolicy.RequireShape(observed.Table, section.ObservedCatalogCount ?? throw SourceSnapshotHeld());
                        if (state.Table is null && observed.DeliveredPageCount == 0 && observed.DeliveredRowCount == 0)
                        { state.Table = observed.Table; state.KnownTable = KnownTable(observed.Table); }
                        if (!ReferenceEquals(state.Table, observed.Table) || state.KnownTable != KnownTable(observed.Table) ||
                            state.Pages != observed.DeliveredPageCount || state.Rows != observed.DeliveredRowCount)
                            throw new ProfileSqlMalformedException();
                        tablesComplete &= observed.ObservedRowCount == observed.DeliveredRowCount;
                        if (index < 3) episodeRows = checked(episodeRows + observed.ObservedRowCount);
                    }
                    tablesComplete &= requiredMask != 0 && observedMask == requiredMask;
                    var count = actualCandidate.Originals.Count;
                    if (!ReferenceEquals(slot.Receiver.ActualProduced, archive) || archive.Episodes.Count != count ||
                        archive.ReadState != actualCandidate.ReadState || archive.SourceFault != actualCandidate.Fault ||
                        archive.ObservedRowCount != actualCandidate.CompleteObservedRowCount) throw new ProfileSqlMalformedException();
                    for (var index = 0; index < count; index++) if (archive.Episodes[index].SourceOrdinal != index)
                        throw new ProfileSqlMalformedException();
                    var complete = ReferenceEquals(result.Sql, actualCandidate) && result.ProfileReadCommitKnown &&
                        actualCandidate.ReadState == RuleOriginalSourceSqlReadState.Complete && actualCandidate.Fault is null &&
                        actualCandidate.CompleteObservedRowCount == count && section.ReadState == ProfileLogicalSqlReadState.Complete &&
                        section.Fault is null && tablesComplete && episodeRows == count && unmatchedRows == 0 && matchedCount == count &&
                        owner.firstRetirementFailure is null && owner.firstBodyFailure is null;
                    var summary = new ProfileRulesEpisodeCorrespondenceSummary(actualCandidate.ReadState, section.ReadState,
                        result.ProfileReadCommitKnown, count, matchedCount, episodeRows, unmatchedRows, complete);
                    await summaryConsumer(slot.Producer, summary, token).ConfigureAwait(false);
                    for (var index = 0; index < count; index++)
                    {
                        if (matched![index] == 0) continue; var value = coordinates![index];
                        await coordinateConsumer(new(index, value.Format, value.Table, checked((ushort)value.KnownTable),
                            value.Field, value.Page, value.Row, null), token).ConfigureAwait(false);
                    }
                    return true;
                }, token).ConfigureAwait(false);
            }
            public ValueTask DisposeAsync()
            {
                if (close is not null) return new(close);
                closing = true; close = closeResult.Task;
                try { actualClose = CloseAsync(); closeStart.TrySetResult(); }
                catch (Exception error) { RecordRetirement(error); closeStart.TrySetException(error); closeResult.TrySetException(firstRetirement!); }
                return new(close);
            }
            private async Task CloseAsync()
            {
                try
                {
                    await closeStart.Task.ConfigureAwait(false);
                    if (observation is { } task)
                        try { await task.ConfigureAwait(false); } catch (Exception error) { owner.RecordBody(error); }
                    if (owner.firstRetirementFailure is { } ownerFailure) RecordRetirement(ownerFailure);
                    if (firstRetirement is { } failure) throw failure;
                    if (coordinates is { } values) Array.Clear(values);
                    if (matched is { } bits) Array.Clear(bits);
                    if (tables is { } states) Array.Clear(states);
                    coordinates = null; matched = null; tables = null; candidate = null;
                    closeResult.TrySetResult();
                }
                catch (Exception error) { RecordRetirement(error); closeResult.TrySetException(firstRetirement!); }
            }
            private void RecordRetirement(Exception error)
            { firstRetirement ??= error; owner.RecordRetirement(firstRetirement); }
            private ref struct ScalarReader(ReadOnlySpan<byte> source)
            {
                private readonly ReadOnlySpan<byte> source = source; private int position;
                internal ReadOnlySpan<byte> Take(int length)
                { if (length < 0 || length > source.Length - position) throw new ProfileSqlMalformedException(); var value = source.Slice(position, length); position += length; return value; }
                internal byte Byte() => Take(1)[0];
                internal int I32() => BinaryPrimitives.ReadInt32LittleEndian(Take(4));
                internal long I64() => BinaryPrimitives.ReadInt64LittleEndian(Take(8));
                internal void Expect(ReadOnlySpan<byte> expected) { if (!Take(expected.Length).SequenceEqual(expected)) throw new ProfileSqlMalformedException(); }
                internal void End() { if (position != source.Length) throw new ProfileSqlMalformedException(); }
            }
        }
    }
}
