using System.Globalization;
using System.Runtime.ExceptionServices;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Platform;

namespace Tapal.App.Services;

public sealed partial class SqliteLocalTaskStore
{
    // The returned base exposes only copied-coordinate replay and close. Its
    // actual producer class is private to this store; callers cannot name its
    // source binding/page producer methods or supply a substitute subclass.
    internal TaskCreationCapture ReserveTaskCreationCapture(
        ProfileMutationReadLease actualRead, ProfilePhysicalResourceLoan output,
        ProfileExportOutputRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(actualRead); ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(registry);
        IProfileMutationParticipant participant;
        lock (taskProfileGate) participant = taskProfileParticipant ?? throw new TaskSqlOwnershipException();
        ProfileMutationDomain.RequireConfiguredParticipant(participant, this);
        actualRead.RequireCurrentOwnership(participant, this);
        registry.ReserveCopiedDocumentOwnership(16384, 256);
        var receiver = new TaskCreationCaptureReceiver(this, actualRead, participant, output, registry);
        output.Retain(receiver); // Before this receiver or the source creates page destinations.
        return receiver;
    }

    // Copied coordinates are inert historical data, not a TaskSqlRead, native
    // handle, journal, replay decision, complete history or restore grant.
    internal readonly record struct CapturedTaskCreationCoordinate(long CanonicalPositiveOrdinal,
        int SourceTableOrdinal, long SourcePageOrdinal, long SourceRowOrdinal, long? SourceRowId, int FieldOrdinal);

    internal abstract class TaskCreationCapture : IAsyncDisposable
    {
        private protected TaskCreationCapture() { }
        internal abstract Task ReplayCapturedCoordinatesAsync(Func<CapturedTaskCreationCoordinate, CancellationToken, Task> actualConsumer,
            CancellationToken token);
        public abstract ValueTask DisposeAsync();
    }

    private sealed class TaskCreationCaptureReceiver : TaskCreationCapture
    {
        private readonly SqliteLocalTaskStore store;
        private readonly ProfileMutationReadLease read;
        private readonly IProfileMutationParticipant participant;
        private readonly ProfileExportOutputRegistry registry;
        private readonly ProfilePhysicalResourceLoan output;
        private readonly object gate = new();
        private object? source;
        private Action? requireLiveSource;
        private long[]? pages, rows, rowIds;
        private int[]? fields;
        private byte[]? rowIdPresence;
        private int count, capacity, pendingStartCount;
        private bool pendingPageWritten;
        private PendingGrowth? growth;
        private long lastTaskPage = -1;
        private sealed class PendingGrowth
        {
            internal long[]? Pages, Rows, RowIds;
            internal int[]? Fields; internal byte[]? Presence;
            internal void Clear()
            {
                if (Pages is not null) Array.Clear(Pages); if (Rows is not null) Array.Clear(Rows);
                if (RowIds is not null) Array.Clear(RowIds); if (Fields is not null) Array.Clear(Fields);
                if (Presence is not null) Array.Clear(Presence);
                Pages = Rows = RowIds = null; Fields = null; Presence = null;
            }
        }
        private long nextTaskRow;
        private int taskTableOrdinal = -1;
        private string? taskSchema;
        private bool sourceSettled, replayStarted;
        private ProfileTransferDocumentProjection? pendingProjection;
        private IReadOnlyList<ProfileTransferTaskSqlRow>? pendingOriginalRows;
        private ProfileTransferTaskSqlRow[]? pendingResolvedRows;
        private Task? projectionClose, actualReplay, close;
        private Exception? firstRetirement;
        private long pagePayloadHighWater;
        private int pageReferencesHighWater;
        private static readonly AsyncLocal<TaskCreationCaptureReceiver?> Current = new();

        internal TaskCreationCaptureReceiver(SqliteLocalTaskStore actualStore, ProfileMutationReadLease actualRead,
            IProfileMutationParticipant actualParticipant, ProfilePhysicalResourceLoan actualOutput, ProfileExportOutputRegistry actualRegistry)
        { store = actualStore; read = actualRead; participant = actualParticipant; output = actualOutput; registry = actualRegistry; }

        internal void RequireExactCapture(SqliteLocalTaskStore actualStore, ProfileMutationReadLease actualRead, ProfilePhysicalResourceLoan actualOutput)
        {
            if (!ReferenceEquals(store, actualStore) || !ReferenceEquals(read, actualRead) || !ReferenceEquals(output, actualOutput))
                throw new TaskSqlOwnershipException();
            RequireRead();
        }
        private void RequireRead()
        { ProfileMutationDomain.RequireConfiguredParticipant(participant, store); read.RequireCurrentOwnership(participant, store); }
        private void RequireSource(object actualSource)
        {
            RequireRead();
            if (!ReferenceEquals(source, actualSource) || requireLiveSource is null || sourceSettled || close is not null)
                throw new TaskSqlOwnershipException();
            requireLiveSource();
        }

        internal void BindActualSource(object actualSource, Action actualSourceGuard)
        {
            RequireRead(); ArgumentNullException.ThrowIfNull(actualSourceGuard);
            lock (gate)
            {
                if (source is not null || close is not null || sourceSettled) throw new TaskSqlOwnershipException();
                source = actualSource; requireLiveSource = actualSourceGuard;
            }
        }

        internal void ReserveActualPage(object actualSource, ProfileLogicalSqlTable table, int actualFrameBytes)
        {
            RequireSource(actualSource);
            lock (gate)
            {
                if (pendingProjection is not null || firstRetirement is not null || actualFrameBytes < 0)
                    throw new TaskSqlOwnershipException();
                // Separate queue, source model, resolver replacements, TPTC
                // snapshots and writer controls. Borrowed source bytes are not
                // assumed to be the codec's copied writer buffer. These are
                // finite known owned destination allowances, not CLR heap proof.
                // Each row streaming writer retains its own 64KiB byte array
                // until this whole page projection closes; short source rows
                // do not make those 512 simultaneous chunks smaller.
                var payload = checked(128L * 1024 + 8L * actualFrameBytes +
                    512L * ProfileTransferEnvelopeLimits.PlaintextChunkBytes +
                    512L * (1024 + 1024L * table.Columns.Count));
                var references = checked(4096 + 512 * (128 + 16 * table.Columns.Count));
                var heldPayload = Math.Max(pagePayloadHighWater, payload);
                var heldReferences = Math.Max(pageReferencesHighWater, references);
                registry.ReserveCopiedDocumentOwnership(heldPayload - pagePayloadHighWater,
                    heldReferences - pageReferencesHighWater);
                pagePayloadHighWater = heldPayload; pageReferencesHighWater = heldReferences;
            }
        }

        private void Grow(int needed)
        {
            if (needed <= capacity) return;
            if (needed > ProfileTaskSqlSnapshotCodec.MaximumRows) throw new TaskSqlOwnershipException();
            var maximum = checked((int)ProfileTaskSqlSnapshotCodec.MaximumRows);
            var size = Math.Min(maximum, Math.Max(512, checked(capacity * 2)));
            while (size < needed) size = Math.Min(maximum, checked(size * 2));
            // Old and new scalar arrays coexist during copy. Conservative
            // Registry-lifetime credit is never returned by a GC assumption.
            registry.ReserveCopiedDocumentOwnership(checked(29L * size + 512), 8);
            growth = new PendingGrowth(); // Adopt the holder before array factories/copy begin.
            growth.Pages = new long[size]; growth.Rows = new long[size]; growth.RowIds = new long[size];
            growth.Fields = new int[size]; growth.Presence = new byte[size];
            var newPages = growth.Pages; var newRows = growth.Rows; var newRowIds = growth.RowIds;
            var newFields = growth.Fields; var newPresence = growth.Presence;
            if (count != 0)
            {
                Array.Copy(pages!, newPages, count); Array.Copy(rows!, newRows, count);
                Array.Copy(rowIds!, newRowIds, count); Array.Copy(fields!, newFields, count);
                Array.Copy(rowIdPresence!, newPresence, count);
            }
            if (pages is not null) Array.Clear(pages); if (rows is not null) Array.Clear(rows);
            if (rowIds is not null) Array.Clear(rowIds); if (fields is not null) Array.Clear(fields);
            if (rowIdPresence is not null) Array.Clear(rowIdPresence);
            pages = newPages; rows = newRows; rowIds = newRowIds; fields = newFields;
            rowIdPresence = newPresence; capacity = size; growth = null;
        }

        internal void BeginActualProjection(object actualSource, ProfileTransferDocumentProjection projection)
        {
            RequireSource(actualSource);
            lock (gate)
            {
                if (pendingProjection is not null || firstRetirement is not null || pagePayloadHighWater == 0)
                    throw new TaskSqlOwnershipException();
                pendingProjection = projection; pendingStartCount = count; pendingPageWritten = false;
            }
        }

        internal IReadOnlyList<ProfileTransferTaskSqlRow> ResolveActualPage(object actualSource,
            ProfileLogicalSqlTable table, IReadOnlyList<ProfileTransferTaskSqlRow> actualRows,
            ProfileTransferDocumentProjection projection, CancellationToken token)
        {
            RequireSource(actualSource);
            lock (gate)
            {
                if (!ReferenceEquals(pendingProjection, projection) || pendingOriginalRows is not null || firstRetirement is not null || actualRows.Count > 512)
                    throw new TaskSqlOwnershipException();
                // ReserveActualPage ran before the genuine projection factory.
                if (pagePayloadHighWater == 0 || pageReferencesHighWater == 0) throw new TaskSqlOwnershipException();
                pendingOriginalRows = actualRows;
                pendingResolvedRows = new ProfileTransferTaskSqlRow[actualRows.Count];
                for (var index = 0; index < actualRows.Count; index++)
                {
                    token.ThrowIfCancellationRequested(); var row = actualRows[index];
                    if (row.Table != table.Name || row.Content.Kind != ProfileTransferDocumentValueKind.Object)
                        throw new TaskSqlOwnershipException();
                    if (row.Table != "local_tasks") { pendingResolvedRows[index] = row; continue; }
                    if (taskTableOrdinal < 0) { taskTableOrdinal = table.Ordinal; taskSchema = table.SchemaSha256; }
                    if (index == 0)
                    {
                        if (row.SourcePageOrdinal != checked(lastTaskPage + 1)) throw new TaskSqlOwnershipException();
                        lastTaskPage = row.SourcePageOrdinal;
                    }
                    if (row.SourcePageOrdinal != lastTaskPage || row.SourceRowId.HasValue != table.HasSourceRowId)
                        throw new TaskSqlOwnershipException();
                    if (taskTableOrdinal != table.Ordinal || taskSchema != table.SchemaSha256 || row.SourceRowOrdinal != nextTaskRow)
                        throw new TaskSqlOwnershipException();
                    nextTaskRow = checked(nextTaskRow + 1);
                    var creationField = -1; string? taskId = null, account = null;
                    for (var field = 0; field < row.Content.Fields.Count; field++)
                    {
                        var value = row.Content.Fields[field];
                        if (value.Name == "creation_operation_id") creationField = field;
                        else if (value.Name == "id") taskId = value.Value.Text;
                        else if (value.Name == "source_account_id") account = value.Value.Text;
                    }
                    if (taskId is null) throw new TaskSqlOwnershipException();
                    if (creationField < 0 || row.Content.Fields[creationField].Value.Kind == ProfileTransferDocumentValueKind.Null)
                    { pendingResolvedRows[index] = row; continue; }
                    var sourceFieldOrdinal = -1;
                    for (var field = 0; field < table.Columns.Count; field++)
                        if (table.Columns[field].Name == "creation_operation_id") { sourceFieldOrdinal = field; break; }
                    if (sourceFieldOrdinal < 0) throw new TaskSqlOwnershipException();
                    var original = row.Content.Fields[creationField].Value;
                    if (original.Kind != ProfileTransferDocumentValueKind.HistoricalRelationship || original.Relationship is not { } actual ||
                        actual.Kind != ProfileTransferDocumentRelationKind.TaskCreationEpisode || actual.CapturedRelativeName != "data/local-tasks.db" ||
                        actual.SourceRole != ProfileTransferDocumentRole.Current || actual.ActualAccountContext != account ||
                        actual.ActualRunContext is not null || actual.JsonPath != "$/local_tasks/" +
                            row.SourceRowOrdinal.ToString(CultureInfo.InvariantCulture) + "/creation_operation_id")
                        throw new TaskSqlOwnershipException();
                    // The actual original key is observed but never copied into
                    // portable syntax or compared to unrelated Mail SQL tokens.
                    // Empty/non-GUID legacy keys retain their source semantics.
                    Grow(checked(count + 1)); var ordinal = checked((long)count + 1);
                    var alias = "archive-history/TaskCreationEpisode/" + ordinal.ToString(CultureInfo.InvariantCulture);
                    var resolved = ProfileTransferDocumentArchiveCodec.ResolveTaskHistoricalRelationships(projection, row, key =>
                    {
                        if (!ReferenceEquals(key, actual)) throw new TaskSqlOwnershipException(); return alias;
                    });
                    pages![count] = row.SourcePageOrdinal; rows![count] = row.SourceRowOrdinal;
                    rowIds![count] = row.SourceRowId ?? 0; rowIdPresence![count] = row.SourceRowId.HasValue ? (byte)1 : (byte)0;
                    fields![count] = sourceFieldOrdinal; count++;
                    pendingResolvedRows[index] = resolved;
                }
                return Array.AsReadOnly(pendingResolvedRows);
            }
        }

        internal void ConfirmActualPageWritten(object actualSource, ProfileTransferDocumentProjection projection)
        {
            RequireSource(actualSource);
            lock (gate)
            {
                if (!ReferenceEquals(pendingProjection, projection) || pendingOriginalRows is null || pendingPageWritten)
                    throw new TaskSqlOwnershipException();
                // Called only after the actual retained row writer returns.
                // A failed source page cannot publish a dangling row alias.
                pendingPageWritten = true;
            }
        }

        internal void RetainActualProjectionClose(object actualSource,
            ProfileTransferDocumentProjection projection, Task actualClose)
        {
            lock (gate)
            {
                if (!ReferenceEquals(source, actualSource) || !ReferenceEquals(pendingProjection, projection) || projectionClose is not null)
                    throw new TaskSqlOwnershipException();
                projectionClose = actualClose;
            }
        }
        internal void CompleteActualPage(object actualSource, ProfileTransferDocumentProjection projection)
        {
            lock (gate)
            {
                if (!ReferenceEquals(source, actualSource) || !ReferenceEquals(pendingProjection, projection) ||
                    projectionClose?.IsCompletedSuccessfully != true) throw new TaskSqlOwnershipException();
                if (!pendingPageWritten && count > pendingStartCount)
                {
                    Array.Clear(pages!, pendingStartCount, count - pendingStartCount);
                    Array.Clear(rows!, pendingStartCount, count - pendingStartCount);
                    Array.Clear(rowIds!, pendingStartCount, count - pendingStartCount);
                    Array.Clear(fields!, pendingStartCount, count - pendingStartCount);
                    Array.Clear(rowIdPresence!, pendingStartCount, count - pendingStartCount);
                    count = pendingStartCount;
                }
                if (pendingResolvedRows is not null) Array.Clear(pendingResolvedRows);
                pendingResolvedRows = null; pendingOriginalRows = null; pendingProjection = null; projectionClose = null;
            }
        }
        internal void ConfirmActualSource(object actualSource, ProfileTaskSqlSnapshot actualResult)
        {
            RequireRead();
            lock (gate)
            {
                if (!ReferenceEquals(source, actualSource) || sourceSettled || pendingProjection is not null ||
                    actualResult.ReadState == ProfileLogicalSqlReadState.Complete && !actualResult.ActualReadCommitKnown)
                    throw new TaskSqlOwnershipException();
                // Real producer completion is distinct from source completeness.
                // Partial/unavailable observations stay explicit in its existing
                // TaskSQL outcome; aliases only name rows actually delivered.
                sourceSettled = true; requireLiveSource = null;
            }
        }

        internal void ReserveActualMetadata(object actualSource, ProfileTaskSqlSnapshot actualResult)
        {
            RequireRead();
            lock (gate)
            {
                if (!ReferenceEquals(source, actualSource) || !sourceSettled || close is not null || pendingProjection is not null)
                    throw new TaskSqlOwnershipException();
                var columns = 0;
                foreach (var table in actualResult.Tables) columns = checked(columns + table.ObservedColumns.Count);
                // The original source codec's finite metadata ceiling covers
                // serialized scalar/text bytes. Source objects remain distinct
                // from projected snapshots, queue backing and writer controls.
                var payload = checked(128L * 1024 + 8L * ProfileTaskSqlSnapshotCodec.MaximumMetadataBytes +
                    1024L * (actualResult.Schema.Count + actualResult.Tables.Count + columns));
                var references = checked(4096 + 256 + 32 * actualResult.Schema.Count +
                    64 * actualResult.Tables.Count + 32 * columns);
                var heldPayload = Math.Max(pagePayloadHighWater, payload);
                var heldReferences = Math.Max(pageReferencesHighWater, references);
                registry.ReserveCopiedDocumentOwnership(heldPayload - pagePayloadHighWater,
                    heldReferences - pageReferencesHighWater);
                pagePayloadHighWater = heldPayload; pageReferencesHighWater = heldReferences;
            }
        }

        internal override Task ReplayCapturedCoordinatesAsync(Func<CapturedTaskCreationCoordinate, CancellationToken, Task> actualConsumer,
            CancellationToken token)
        {
            ArgumentNullException.ThrowIfNull(actualConsumer); RequireRead();
            lock (gate)
            {
                if (!sourceSettled || replayStarted || close is not null || pendingProjection is not null || firstRetirement is not null)
                    throw new TaskSqlOwnershipException();
                replayStarted = true; actualReplay = ReplayAsync(actualConsumer, token); return actualReplay;
            }
        }
        private async Task ReplayAsync(Func<CapturedTaskCreationCoordinate, CancellationToken, Task> actualConsumer,
            CancellationToken token)
        {
            var previous = Current.Value; Exception? first = null;
            try
            {
                Current.Value = this;
                for (var index = 0; index < count; index++)
                {
                    token.ThrowIfCancellationRequested(); RequireRead();
                    await actualConsumer(new(index + 1L, taskTableOrdinal, pages![index], rows![index],
                        rowIdPresence![index] == 0 ? null : rowIds![index], fields![index]), token).ConfigureAwait(false);
                }
            }
            catch (Exception error) { first = error; }
            finally
            {
                try { Current.Value = previous; }
                catch (Exception error) { firstRetirement ??= error; first ??= error; }
            }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        }
        public override ValueTask DisposeAsync()
        {
            if (ReferenceEquals(Current.Value, this)) throw new TaskSqlOwnershipException();
            lock (gate) return new(close ??= CloseAsync());
        }
        private async Task CloseAsync()
        {
            var replay = actualReplay;
            if (replay is not null) try { await replay.ConfigureAwait(false); } catch { /* Actual producer A already surfaces to the Operation. */ }
            var projection = projectionClose;
            if (projection is not null)
            {
                try { await projection.ConfigureAwait(false); }
                catch (Exception error) { firstRetirement ??= error; }
            }
            if (pendingProjection is not null || firstRetirement is not null)
            {
                firstRetirement ??= new TaskSqlOwnershipException();
                ExceptionDispatchInfo.Capture(firstRetirement).Throw();
            }
            // Copies/scalars retire only after actual producer and projection
            // callbacks have settled. No key/source is closed by this receiver.
            try
            {
                if (pages is not null) Array.Clear(pages); if (rows is not null) Array.Clear(rows);
                if (rowIds is not null) Array.Clear(rowIds); if (fields is not null) Array.Clear(fields);
                if (rowIdPresence is not null) Array.Clear(rowIdPresence);
                growth?.Clear(); growth = null;
                pages = rows = rowIds = null; fields = null; rowIdPresence = null;
                pendingResolvedRows = null; pendingOriginalRows = null; source = null; requireLiveSource = null; taskSchema = null;
            }
            catch (Exception error) { firstRetirement ??= error; ExceptionDispatchInfo.Capture(firstRetirement).Throw(); }
        }
    }
}
