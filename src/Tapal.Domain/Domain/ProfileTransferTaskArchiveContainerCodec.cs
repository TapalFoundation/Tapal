using System.Buffers.Binary;
using System.Runtime.ExceptionServices;
using Tapal.Core.Contracts;

namespace Tapal.Core.Domain;

// Pure framing/data. Actual capture and copied stage/read owners must retain
// this state and each projection before effects. No source, stage, Prepared,
// import, notification, schedule or replay authority is issued by this codec.
public static class ProfileTransferTaskArchiveContainerCodec
{
    public const int ChunkBytes = 64 * 1024;
    public const int MaximumRowsPerPage = 512;
    public const long MaximumRows = 2_000_000;
    // Original common fixed bound809 plus the 45-byte structurally excluded
    // task lifetime field = 854. Strict UTF16 expands by at most3/2.
    // Closed priority adds 4+8 bytes for its key, one kind, 4+6 bytes
    // for the longest canonical name: 23 bytes. Original tags stay unchanged.
    // The appended canonical list ID adds at most 58 wire bytes per task.
    public const int MaximumRowRecordBytes = 25_166_759;
    public const long MaximumPageRecordBytes = 25_637_376;
    public const int MaximumMetadataRecordBytes = 1024 * 1024 + 64;
    public const long MaximumContainerBytes = 2_245_701_882;
    private const byte RowTag = 1, MetadataTag = 2, TerminalTag = 255;
    private static readonly string[] TaskColumns =
    [
        "id", "title", "notes", "status", "created_at_utc", "updated_at_utc",
        "due_at_utc", "reminder_at_utc", "completed_at_utc", "source_message_id",
        "source_account_id", "source_message_subject", "source_sender",
        "writeback_review_state", "writeback_provider_account_id",
        "reminder_notified_at_utc", "native_scheduled_at_utc", "native_scheduled_for_utc",
        "reminder_version", "creation_operation_id", "source_account_incarnation_id",
        "source_message_local_incarnation_token", LocalTaskReferenceIdentity.RowIncarnationColumn, "priority", "list_id"
    ];

    public sealed class Summary
    {
        internal Summary(long rows, long pages, long innerBytes, long length,
            ProfileTransferTaskSqlMetadata metadata)
        { Rows = rows; Pages = pages; InnerRowBytes = innerBytes; Length = length; Metadata = metadata; }
        public long Rows { get; }
        public long Pages { get; }
        public long InnerRowBytes { get; }
        public long Length { get; }
        public ProfileTransferTaskSqlMetadata Metadata { get; }
    }
    public sealed class Record
    {
        internal Record(ProfileTransferTaskSqlRow? row, Summary? summary)
        { Row = row; FinalSummary = summary; }
        public ProfileTransferTaskSqlRow? Row { get; }
        public Summary? FinalSummary { get; }
    }
    public static Writer CreateWriter(Func<ReadOnlyMemory<byte>, CancellationToken, Task> actualCopiedSink)
    { ArgumentNullException.ThrowIfNull(actualCopiedSink); return new(actualCopiedSink); }
    public static Reader CreateReader(Func<Memory<byte>, CancellationToken, Task<int>> actualCopiedSource)
    { ArgumentNullException.ThrowIfNull(actualCopiedSource); return new(actualCopiedSource); }

    private sealed class Page(ProfileTransferTaskSqlRow[] rows, long[] lengths, long total)
    {
        internal readonly ProfileTransferTaskSqlRow[] Rows = rows;
        internal readonly long[] Lengths = lengths;
        internal readonly long Total = total;
    }
    private static Page SnapshotPage(IReadOnlyList<ProfileTransferTaskSqlRow> supplied, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(supplied); token.ThrowIfCancellationRequested();
        var count = supplied.Count;
        if (count is < 0 or > MaximumRowsPerPage) throw Invalid();
        var rows = new ProfileTransferTaskSqlRow[count]; var lengths = new long[count]; long total = 0;
        for (var i = 0; i < count; i++)
        {
            token.ThrowIfCancellationRequested(); rows[i] = supplied[i] ?? throw Invalid();
            var length = ProfileTransferDocumentArchiveCodec.MeasureTaskRow(rows[i], token);
            if (length <= 0 || length > MaximumRowRecordBytes) throw Invalid();
            lengths[i] = length; total = checked(total + 9 + length);
            if (total > MaximumPageRecordBytes) throw Invalid();
            if (i > 0 && (rows[i].Table != rows[0].Table || rows[i].SourcePageOrdinal != rows[0].SourcePageOrdinal ||
                rows[i].SourceRowOrdinal != checked(rows[i - 1].SourceRowOrdinal + 1))) throw Invalid();
        }
        return new(rows, lengths, total);
    }
    public static long MeasurePage(ProfileTransferDocumentProjection owner,
        IReadOnlyList<ProfileTransferTaskSqlRow> rows, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(owner);
        var page = owner.RunOutput(() => SnapshotPage(rows, token));
        owner.RememberActualProducedData(page); return page.Total;
    }
    private static int TableIndex(string table) => table switch
    { "local_task_lists" => 0, "local_task_metadata" => 1, "local_tasks" => 2, _ => throw Invalid() };
    private static uint FieldMask(ProfileTransferTaskSqlRow row)
    {
        uint result = 0;
        foreach (var field in row.Content.Fields)
        {
            var index = row.Table == "local_task_metadata" ? field.Name switch
                { "key" => 0, "value" => 1, _ => throw Invalid() } : row.Table == "local_task_lists"
                    ? LocalTaskListPolicy.StorageColumnIndex(field.Name) : Array.IndexOf(TaskColumns, field.Name);
            if (index < 0 || (result & (1u << index)) != 0) throw Invalid();
            result |= 1u << index;
        }
        return result;
    }
    private static uint ColumnMask(ProfileTransferTaskSqlTableObservation table)
    {
        uint result = 0;
        foreach (var column in table.Columns)
        {
            var index = table.Name == "local_task_metadata" ? column.Name switch
                { "key" => 0, "value" => 1, _ => throw Invalid() } : table.Name == "local_task_lists"
                    ? LocalTaskListPolicy.StorageColumnIndex(column.Name) : Array.IndexOf(TaskColumns, column.Name);
            if (index < 0 || (result & (1u << index)) != 0) throw Invalid();
            result |= 1u << index;
        }
        return result;
    }
    private sealed class TableState
    {
        internal long Rows, Pages, LastPage = -1, PageBytes;
        internal int PageRows;
        internal long? LastRowId;
        internal bool RowIds;
        internal uint Mask;
        internal TableState Copy() => (TableState)MemberwiseClone();
    }
    private sealed class Sequence
    {
        internal TableState Lists = new(), Metadata = new(), Tasks = new();
        internal long Rows, Pages, InnerBytes, EncodedBytes = 8, EmptyCallbacks;
        internal int LastTable = -1;
        internal Sequence Copy() => new()
        {
            Lists = Lists.Copy(), Metadata = Metadata.Copy(), Tasks = Tasks.Copy(), Rows = Rows, Pages = Pages,
            InnerBytes = InnerBytes, EncodedBytes = EncodedBytes, EmptyCallbacks = EmptyCallbacks, LastTable = LastTable
        };
        internal long Charge(long bytes)
        {
            if (bytes < 0) throw Invalid();
            var value = checked(EncodedBytes + bytes); if (value > MaximumContainerBytes) throw Invalid(); return value;
        }
        internal void AdoptRow(ProfileTransferTaskSqlRow row, long length)
        {
            var index = TableIndex(row.Table); var state = index == 0 ? Lists : index == 1 ? Metadata : Tasks;
            var mask = FieldMask(row);
            if (index < LastTable || row.SourceRowOrdinal != state.Rows || Rows >= MaximumRows || row.SourcePageOrdinal < 0 ||
                (state.Rows == 0 ? row.SourcePageOrdinal != 0 : row.SourcePageOrdinal != state.LastPage && row.SourcePageOrdinal != state.LastPage + 1) ||
                state.Rows != 0 && (row.SourceRowId.HasValue != state.RowIds || mask != state.Mask) ||
                row.SourceRowId.HasValue && state.LastRowId.HasValue && row.SourceRowId.Value <= state.LastRowId.Value) throw Invalid();
            if (row.SourcePageOrdinal != state.LastPage)
            { state.Pages = checked(state.Pages + 1); Pages = checked(Pages + 1); state.PageRows = 0; state.PageBytes = 0; }
            if (++state.PageRows > MaximumRowsPerPage) throw Invalid();
            state.PageBytes = checked(state.PageBytes + 9 + length);
            if (state.PageBytes > MaximumPageRecordBytes) throw Invalid();
            state.Rows++; state.LastPage = row.SourcePageOrdinal; state.LastRowId = row.SourceRowId;
            state.RowIds = row.SourceRowId.HasValue; state.Mask = mask; LastTable = index;
            Rows++; InnerBytes = checked(InnerBytes + length); EncodedBytes = Charge(checked(9 + length));
        }
        internal void Reconcile(ProfileTransferTaskSqlMetadata metadata, bool captureCallbacksKnown)
        {
            long primaryRows = 0, primaryPages = 0, derivedPages = 0; bool seenLists = false, seenMetadata = false, seenTasks = false;
            foreach (var table in metadata.Tables)
            {
                if (ProfileTransferDocumentArchiveCodec.IsDerivedTaskTable(table.Name))
                { derivedPages = checked(derivedPages + table.DeliveredPageCount); continue; }
                var index = TableIndex(table.Name); var state = index == 0 ? Lists : index == 1 ? Metadata : Tasks;
                if (index == 0) seenLists = true; else if (index == 1) seenMetadata = true; else seenTasks = true;
                if (state.Rows != table.DeliveredRowCount || state.Pages != table.DeliveredPageCount ||
                    state.Rows > 0 && (state.RowIds != table.HasSourceRowId || state.Mask != ColumnMask(table))) throw Invalid();
                primaryRows = checked(primaryRows + table.DeliveredRowCount); primaryPages = checked(primaryPages + table.DeliveredPageCount);
            }
            if (!seenLists && Lists.Rows != 0 || !seenMetadata && Metadata.Rows != 0 || !seenTasks && Tasks.Rows != 0 ||
                Rows != primaryRows || Pages != primaryPages || captureCallbacksKnown && EmptyCallbacks != derivedPages) throw Invalid();
        }
        internal Summary Summary(ProfileTransferTaskSqlMetadata metadata) => new(Rows, Pages, InnerBytes, EncodedBytes, metadata);
    }

    // The enclosing owner retains this pure object before Start. A blocked actual
    // producer is cached before its body can invoke the projection or sink.
    public sealed class Writer
    {
        private readonly object gate = new();
        private readonly Func<ReadOnlyMemory<byte>, CancellationToken, Task> sink;
        private Sequence sequence = new();
        private bool busy, started, finished;
        private Exception? firstFailure;
        private Task? actualOperation, actualProjectionTask, actualBodyTask, actualInnerTask, actualSinkTask;
        private byte[]? actualControl;
        private Page? actualPage;
        private ProfileTransferTaskSqlMetadata? actualMetadata;
        private long offeredRecordBytes;
        internal Writer(Func<ReadOnlyMemory<byte>, CancellationToken, Task> sink) => this.sink = sink;

        public Task<long> WriteHeaderAsync(ProfileTransferDocumentProjection owner, CancellationToken token) =>
            Run(owner, async () =>
            {
                if (started) throw Invalid();
                await WriteControlAsync(owner, 8, bytes => "TPTC0001"u8.CopyTo(bytes), token).ConfigureAwait(false);
                started = true; return 8L;
            }, token);
        public Task<long> WritePageAsync(ProfileTransferDocumentProjection owner,
            IReadOnlyList<ProfileTransferTaskSqlRow> rows, CancellationToken token) =>
            Run(owner, async () =>
            {
                RequireStarted();
                actualPage = owner.RunOutput(() => SnapshotPage(rows, token));
                owner.RememberActualProducedData(actualPage);
                var validated = sequence.Copy();
                if (actualPage.Rows.Length == 0)
                {
                    if (validated.EmptyCallbacks >= MaximumRows) throw Invalid();
                    validated.EmptyCallbacks++; sequence = validated; actualPage = null; return 0L;
                }
                // Validate the whole fixed snapshot/order/masks/length before
                // the first offered byte, then write that exact snapshot only.
                for (var i = 0; i < actualPage.Rows.Length; i++) validated.AdoptRow(actualPage.Rows[i], actualPage.Lengths[i]);
                for (var i = 0; i < actualPage.Rows.Length; i++)
                {
                    var row = actualPage.Rows[i]; var length = actualPage.Lengths[i];
                    await WritePrefixAsync(owner, RowTag, length, token).ConfigureAwait(false); offeredRecordBytes = 0;
                    actualInnerTask = ProfileTransferDocumentArchiveCodec.WriteTaskRowStreamingAsync(owner, row, ForwardAsync, token);
                    await actualInnerTask.ConfigureAwait(false);
                    if (offeredRecordBytes != length) throw Invalid();
                }
                var written = actualPage.Total; sequence = validated; actualPage = null; return written;
            }, token);
        public Task<Summary> WriteMetadataAndTerminalAsync(ProfileTransferDocumentProjection owner,
            ProfileTransferTaskSqlMetadata metadata, CancellationToken token) =>
            Run(owner, async () =>
            {
                RequireStarted();
                actualMetadata = ProfileTransferDocumentArchiveCodec.ProjectTaskMetadata(owner, metadata);
                var length = ProfileTransferDocumentArchiveCodec.MeasureTaskMetadata(actualMetadata, token);
                if (length <= 0 || length > MaximumMetadataRecordBytes) throw Invalid();
                sequence.Reconcile(actualMetadata, true);
                var finalLength = sequence.Charge(checked(9 + length + 9 + 32));
                await WritePrefixAsync(owner, MetadataTag, length, token).ConfigureAwait(false); offeredRecordBytes = 0;
                actualInnerTask = ProfileTransferDocumentArchiveCodec.WriteTaskMetadataStreamingAsync(owner, actualMetadata, ForwardAsync, token);
                await actualInnerTask.ConfigureAwait(false); if (offeredRecordBytes != length) throw Invalid();
                await WriteControlAsync(owner, 41, bytes =>
                {
                    bytes[0] = TerminalTag; BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(1, 8), 32);
                    BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(9, 8), sequence.Rows);
                    BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(17, 8), sequence.Pages);
                    BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(25, 8), sequence.InnerBytes);
                    BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(33, 8), finalLength);
                }, token).ConfigureAwait(false);
                sequence.EncodedBytes = finalLength;
                var result = owner.RunOutput(() => sequence.Summary(actualMetadata));
                owner.RememberActualProducedData(result); finished = true; return result;
            }, token);
        private void RequireStarted() { if (!started || finished) throw Invalid(); }
        private async Task ForwardAsync(ReadOnlyMemory<byte> borrowed, CancellationToken token)
        {
            if (borrowed.Length is <= 0 or > ChunkBytes) throw Invalid();
            actualSinkTask = sink(borrowed, token) ?? throw Invalid();
            await actualSinkTask.ConfigureAwait(false); offeredRecordBytes = checked(offeredRecordBytes + borrowed.Length);
        }
        private Task WritePrefixAsync(ProfileTransferDocumentProjection owner, byte tag, long length, CancellationToken token) =>
            WriteControlAsync(owner, 9, bytes => { bytes[0] = tag; BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(1, 8), length); }, token);
        private async Task WriteControlAsync(ProfileTransferDocumentProjection owner, int length, Action<byte[]> fill, CancellationToken token)
        {
            byte[]? bytes = null; Exception? first = null;
            try
            {
                token.ThrowIfCancellationRequested();
                owner.RunOutput(() => { bytes = owner.AllocateTemporaryBytes(length); actualControl = bytes; fill(bytes); return 0; });
                token.ThrowIfCancellationRequested(); actualSinkTask = sink(bytes!, token) ?? throw Invalid(); await actualSinkTask.ConfigureAwait(false);
            }
            catch (Exception error) { first = error; owner.RecordBodyFailure(error); }
            finally
            {
                if (bytes is not null)
                    try { owner.RetireTemporary(bytes); actualControl = null; } catch (Exception error) { first ??= error; }
            }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        }
        private Task<T> Run<T>(ProfileTransferDocumentProjection owner, Func<Task<T>> body, CancellationToken token)
        {
            ArgumentNullException.ThrowIfNull(owner); TaskCompletionSource start; Task<T> actual;
            lock (gate)
            {
                if (busy || finished || firstFailure is not null) throw Invalid();
                start = new(TaskCreationOptions.RunContinuationsAsynchronously);
                actual = RunActualAsync(owner, start.Task, body, token); actualOperation = actual; busy = true;
            }
            start.TrySetResult(); return actual;
        }
        private async Task<T> RunActualAsync<T>(ProfileTransferDocumentProjection owner, Task start, Func<Task<T>> body, CancellationToken token)
        {
            T known = default!;
            try
            {
                await start.ConfigureAwait(false);
                actualProjectionTask = owner.ConsumeAsync(async () =>
                {
                    token.ThrowIfCancellationRequested(); var actual = body() ?? throw Invalid();
                    actualBodyTask = actual; known = await actual.ConfigureAwait(false);
                });
                await actualProjectionTask.ConfigureAwait(false); return known;
            }
            catch (Exception error) { lock (gate) firstFailure ??= error; owner.RecordBodyFailure(error); throw; }
            finally { lock (gate) busy = false; }
        }
    }

    // Incremental outer framing only: one bounded complete TPTR record feeds the
    // unchanged strict inner decoder. Full-record-free P4 needs a separate port.
    public sealed class Reader
    {
        private readonly object gate = new();
        private readonly Func<Memory<byte>, CancellationToken, Task<int>> source;
        private Sequence sequence = new();
        private bool busy, started, finished;
        private Exception? firstFailure;
        private Task? actualOperation, actualProjectionTask, actualBodyTask;
        private Task<int>? actualSourceTask;
        private byte[]? actualInput;
        private Record? actualProduced;
        private ProfileTransferTaskSqlMetadata? actualMetadata;
        internal Reader(Func<Memory<byte>, CancellationToken, Task<int>> source) => this.source = source;
        public Task ReadHeaderAsync(ProfileTransferDocumentProjection owner, CancellationToken token) =>
            Run(owner, async () =>
            {
                if (started) throw Invalid();
                await WithTemporaryAsync(owner, 8, async bytes =>
                {
                    await FillAsync(bytes, token).ConfigureAwait(false);
                    if (!bytes.AsSpan().SequenceEqual("TPTC0001"u8)) throw Invalid(); return true;
                }).ConfigureAwait(false);
                started = true; return true;
            }, token);
        public Task<Record> ReadNextAsync(ProfileTransferDocumentProjection owner, CancellationToken token) =>
            Run(owner, async () =>
            {
                if (!started || finished) throw Invalid();
                var prefix = await PrefixAsync(owner, token).ConfigureAwait(false);
                if (prefix.Tag == RowTag)
                {
                    if (prefix.Length <= 0 || prefix.Length > MaximumRowRecordBytes) throw Invalid();
                    sequence.Charge(checked(9 + prefix.Length));
                    return await WithTemporaryAsync(owner, checked((int)prefix.Length), async bytes =>
                    {
                        await FillAsync(bytes, token).ConfigureAwait(false);
                        var row = ProfileTransferDocumentArchiveCodec.DecodeTaskRow(owner, bytes, token);
                        if (ProfileTransferDocumentArchiveCodec.MeasureTaskRow(row, token) != prefix.Length) throw Invalid();
                        var next = sequence.Copy(); next.AdoptRow(row, prefix.Length);
                        var record = owner.RunOutput(() => new Record(row, null));
                        actualProduced = record; owner.RememberActualProducedData(record); sequence = next; return record;
                    }).ConfigureAwait(false);
                }
                if (prefix.Tag != MetadataTag || prefix.Length <= 0 || prefix.Length > MaximumMetadataRecordBytes) throw Invalid();
                var finalLength = sequence.Charge(checked(9 + prefix.Length + 9 + 32));
                actualMetadata = await WithTemporaryAsync(owner, checked((int)prefix.Length), async bytes =>
                {
                    await FillAsync(bytes, token).ConfigureAwait(false);
                    var metadata = ProfileTransferDocumentArchiveCodec.DecodeTaskMetadata(owner, bytes, token);
                    if (ProfileTransferDocumentArchiveCodec.MeasureTaskMetadata(metadata, token) != prefix.Length) throw Invalid();
                    sequence.Reconcile(metadata, false); actualMetadata = metadata; return metadata;
                }).ConfigureAwait(false);
                // Final metadata is not delivered as complete until terminal AND
                // exact actual copied-source EOF have both been checked.
                return await WithTemporaryAsync(owner, 41, async bytes =>
                {
                    await FillAsync(bytes, token).ConfigureAwait(false);
                    if (bytes[0] != TerminalTag || BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(1, 8)) != 32 ||
                        BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(9, 8)) != sequence.Rows ||
                        BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(17, 8)) != sequence.Pages ||
                        BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(25, 8)) != sequence.InnerBytes ||
                        BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(33, 8)) != finalLength) throw Invalid();
                    await WithTemporaryAsync(owner, 1, async eof =>
                    {
                        token.ThrowIfCancellationRequested(); actualSourceTask = source(eof, token) ?? throw Invalid();
                        if (await actualSourceTask.ConfigureAwait(false) != 0) throw Invalid(); return true;
                    }).ConfigureAwait(false);
                    sequence.EncodedBytes = finalLength;
                    var record = owner.RunOutput(() => new Record(null, sequence.Summary(actualMetadata!)));
                    actualProduced = record; owner.RememberActualProducedData(record); finished = true; return record;
                }).ConfigureAwait(false);
            }, token);
        private Task<(byte Tag, long Length)> PrefixAsync(ProfileTransferDocumentProjection owner, CancellationToken token) =>
            WithTemporaryAsync(owner, 9, async bytes =>
            { await FillAsync(bytes, token).ConfigureAwait(false); return (bytes[0], BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(1, 8))); });
        private async Task FillAsync(Memory<byte> destination, CancellationToken token)
        {
            var offset = 0;
            while (offset < destination.Length)
            {
                token.ThrowIfCancellationRequested(); var offered = destination.Slice(offset, Math.Min(ChunkBytes, destination.Length - offset));
                actualSourceTask = source(offered, token) ?? throw Invalid(); var count = await actualSourceTask.ConfigureAwait(false);
                if (count <= 0 || count > offered.Length) throw Invalid(); offset = checked(offset + count);
            }
        }
        private async Task<T> WithTemporaryAsync<T>(ProfileTransferDocumentProjection owner, int length, Func<byte[], Task<T>> body)
        {
            byte[]? bytes = null; Exception? first = null; T known = default!;
            try
            {
                owner.RunOutput(() => { bytes = owner.AllocateTemporaryBytes(length); actualInput = bytes; return 0; });
                known = await body(bytes!).ConfigureAwait(false);
            }
            catch (Exception error) { first = error; owner.RecordBodyFailure(error); }
            finally
            {
                if (bytes is not null)
                    try { owner.RetireTemporary(bytes); if (ReferenceEquals(actualInput, bytes)) actualInput = null; }
                    catch (Exception error) { first ??= error; }
            }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw(); return known;
        }
        private Task<T> Run<T>(ProfileTransferDocumentProjection owner, Func<Task<T>> body, CancellationToken token)
        {
            ArgumentNullException.ThrowIfNull(owner); TaskCompletionSource start; Task<T> actual;
            lock (gate)
            {
                if (busy || finished || firstFailure is not null) throw Invalid();
                start = new(TaskCreationOptions.RunContinuationsAsynchronously);
                actual = RunActualAsync(owner, start.Task, body, token); actualOperation = actual; busy = true;
            }
            start.TrySetResult(); return actual;
        }
        private async Task<T> RunActualAsync<T>(ProfileTransferDocumentProjection owner, Task start, Func<Task<T>> body, CancellationToken token)
        {
            T known = default!;
            try
            {
                await start.ConfigureAwait(false);
                actualProjectionTask = owner.ConsumeAsync(async () =>
                {
                    token.ThrowIfCancellationRequested(); var actual = body() ?? throw Invalid();
                    actualBodyTask = actual; known = await actual.ConfigureAwait(false);
                });
                await actualProjectionTask.ConfigureAwait(false); return known;
            }
            catch (Exception error) { lock (gate) firstFailure ??= error; owner.RecordBodyFailure(error); throw; }
            finally { lock (gate) busy = false; }
        }
    }
    private static InvalidDataException Invalid() => new("The closed Task archive container is invalid or incomplete.");
}
