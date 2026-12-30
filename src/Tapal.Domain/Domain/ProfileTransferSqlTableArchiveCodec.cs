using System.Buffers.Binary;
using System.Runtime.ExceptionServices;
using System.Text;
using Tapal.Core.Contracts;

namespace Tapal.Core.Domain;

/// <summary>TPST0001 encloses unchanged TPSA/TPQA records, one table per stage.
/// The caller pre-retains the pure writer/reader and each genuine projection
/// before invoking callbacks. Sinks copy borrowed chunks into independently
/// preowned native-facing storage before SDK IO. Sources perform SDK IO into
/// their own retained buffer, then copy into the offered destination; they may
/// not retain that borrowed destination after their actual task settles.
/// No arbitrary Stream, source grant, stage adoption or global issuer is added.</summary>
public static class ProfileTransferSqlTableArchiveCodec
{
    private const byte TerminalTag = 255;
    private const int MaximumNameBytes = 128;
    private const int MaximumHeaderBytes = 84 + MaximumNameBytes; // Explicit tracked flag in120/121/122/123 headers11/12/13/14.
    // Identical to the existing TPSA decoder's closed single-row ceiling.
    private const int MaximumSqlRecordBytes = ProfileLogicalSqlLimits.MaximumScalarBytes / 2 * 3 +
        ProfileLogicalSqlLimits.MaximumColumns * (4 + 128 + 4 + 4 + 4 + 8 + 4 + 4096) + 256;
    private const int MaximumTerminalBytes = 24 + 256;

    public static Writer CreateWriter(ProfileTransferSqlTableArchiveHeader header)
    { RequireHeader(header); return new(header); }
    public static Reader CreateReader() => new();
    public static int PayloadSchemaForCatalog(int catalog) => StopRetentionAndVcardOriginFormat.IsSourceCatalog(catalog) ? StopRetentionAndVcardOriginFormat.SqlTable : MailSubscriptionCurrentActionsFormat.IsSourceCatalog(catalog) ? MailSubscriptionCurrentActionsFormat.SqlTable : MailCleaningCohortStorageFormat.IsSourceCatalog(catalog) ? MailCleaningCohortStorageFormat.SqlTable : MimeCleaningProtectionEvidenceFormat.IsSourceCatalog(catalog) ? MimeCleaningProtectionEvidenceFormat.SqlTable : ProfileTransferSqlCarrierPolicy.IsSupportedSourceCatalog(catalog) ?
        catalog is ProfileTransferSqlCarrierPolicy.GraphClaimInstancesSourceCatalog or ProfileTransferSqlCarrierPolicy.MimeImportanceSourceCatalog or ProfileTransferSqlCarrierPolicy.MailSubscriptionSourceCatalog or ProfileTransferSqlCarrierPolicy.MailSubscriptionUserMarkSourceCatalog or MailFutureRoutingLedgerStorageFormat.MinimumCatalog or FutureRuleExecutionStorageFormat.MinimumCatalog ? 6 :
        catalog == ProfileTransferSqlCarrierPolicy.SpecialFolderPolicySourceCatalog ? 5 :
        catalog == ProfileTransferSqlCarrierPolicy.ReplyWatchSourceCatalog ? 4 :
        catalog == ProfileTransferSqlCarrierPolicy.HistoricalHeadersSourceCatalog ? 3 :
        catalog == ProfileTransferSqlCarrierPolicy.FilesSearchSourceCatalog ? 2 : 1 : throw Invalid();

    public static int PayloadSchemaForHeader(ProfileTransferSqlTableArchiveHeader header)
    {
        RequireHeader(header);
        return StopRetentionAndVcardOriginFormat.IsSourceCatalog(header.SourceCatalog)?StopRetentionAndVcardOriginFormat.SqlTable:MailSubscriptionCurrentActionsFormat.IsSourceCatalog(header.SourceCatalog)?MailSubscriptionCurrentActionsFormat.SqlTable:MailCleaningCohortStorageFormat.IsSourceCatalog(header.SourceCatalog)?MailCleaningCohortStorageFormat.SqlTable:MimeCleaningProtectionEvidenceFormat.IsSourceCatalog(header.SourceCatalog)?MimeCleaningProtectionEvidenceFormat.SqlTable:header.SourceCatalog==119 && header.TableName=="operation_queue"?10:header.UsesTrackedSendSyntax ? 7 : PayloadSchemaForCatalog(header.SourceCatalog);
    }

    private static ProfileTransferSqlTablePolicy RequireHeader(ProfileTransferSqlTableArchiveHeader header)
    {
        ArgumentNullException.ThrowIfNull(header);
        if (header.UsesTrackedSendSyntax &&
            (!StopRetentionAndVcardOriginFormat.IsSourceCatalog(header.SourceCatalog) && !MailSubscriptionCurrentActionsFormat.IsSourceCatalog(header.SourceCatalog) && !MailCleaningCohortStorageFormat.IsSourceCatalog(header.SourceCatalog) && !MimeCleaningProtectionEvidenceFormat.IsSourceCatalog(header.SourceCatalog) && header.SourceCatalog is not (ProfileTransferSqlCarrierPolicy.GraphClaimInstancesSourceCatalog or ProfileTransferSqlCarrierPolicy.MimeImportanceSourceCatalog or ProfileTransferSqlCarrierPolicy.MailSubscriptionSourceCatalog or ProfileTransferSqlCarrierPolicy.MailSubscriptionUserMarkSourceCatalog or MailFutureRoutingLedgerStorageFormat.MinimumCatalog or FutureRuleExecutionStorageFormat.MinimumCatalog) ||
             header.RecordKind != ProfileTransferSqlTableArchiveRecordKind.QueuedRow)) throw Invalid();
        var table = ProfileTransferSqlCarrierPolicy.Specification(header.TableName,header.SourceCatalog);
        if (!ProfileTransferSqlCarrierPolicy.IsSelectedTable(header.TableName, header.SourceCatalog) ||
            header.SourceSchemaSha256 != table.SchemaSha256 || table.Derived ||
            table.Columns.Any(column => column.Disposition is ProfileTransferSqlDisposition.ExistingActualRulesProjection or
                ProfileTransferSqlDisposition.DerivedCountObservationOnly)) throw Invalid();
        var queued = table.Columns.Any(column => column.Disposition == ProfileTransferSqlDisposition.ExistingQueuedPolicy);
        if (header.RecordKind != (queued ? ProfileTransferSqlTableArchiveRecordKind.QueuedRow : ProfileTransferSqlTableArchiveRecordKind.SqlRow) ||
            table.Name.Length is < 1 or > MaximumNameBytes || table.Name.Any(c => c > 127)) throw Invalid();
        return table;
    }

    private sealed class Sequence(ProfileTransferSqlTableArchiveHeader header)
    {
        internal readonly ProfileTransferSqlTableArchiveHeader Header = header;
        internal long Rows, Pages, CanonicalBytes, EncodedBytes;
        private long lastPage = -1;
        private long? lastRowId;
        private int pageRows;
        internal void RequireRow(string table, int catalog, long page, long ordinal, long? rowId)
        {
            var specification = RequireHeader(Header);
            if (table != Header.TableName || catalog != Header.SourceCatalog || ordinal != Rows ||
                Rows >= ProfileLogicalSqlLimits.MaximumRows || page < 0 ||
                (Rows == 0 ? page != 0 : page != lastPage && page != lastPage + 1) ||
                rowId.HasValue != specification.HasSourceRowId ||
                rowId.HasValue && lastRowId.HasValue && rowId.Value <= lastRowId.Value ||
                page == lastPage && pageRows >= ProfileLogicalSqlLimits.MaximumRowsPerPage) throw Invalid();
        }
        internal void AdoptRow(long page, long? rowId, long canonicalLength)
        {
            if (page != lastPage) { Pages = checked(Pages + 1); pageRows = 0; }
            pageRows++; lastPage = page; lastRowId = rowId;
            Rows = checked(Rows + 1); CanonicalBytes = checked(CanonicalBytes + canonicalLength);
        }
        internal void RequireObservation(ProfileTransferSqlTableObservation observation)
        {
            if (observation.TableName != Header.TableName || observation.SourceSchemaSha256 != Header.SourceSchemaSha256 ||
                observation.SourceClassification != ProfileLogicalSqlTableClass.Persisted ||
                observation.DeliveredRowCount != Rows || observation.DeliveredPageCount != Pages) throw Invalid();
        }
        internal long Charge(long bytes)
        {
            if (bytes < 0) throw Invalid();
            var total = checked(EncodedBytes + bytes);
            if (total > ProfileTransferEnvelopeLimits.MaximumPayloadBytes) throw Capacity();
            return total;
        }
        internal ProfileTransferSqlTableArchiveSummary Summary(ProfileTransferSqlTableObservation observation) =>
            new(Header, Rows, Pages, CanonicalBytes, EncodedBytes, observation);
    }

    /// <summary>Pure sequential framing state. Failed writes cannot be retried
    /// or terminated successfully. It owns no descriptor and closes no caller.</summary>
    public sealed class Writer
    {
        private readonly object gate = new();
        private readonly Sequence sequence;
        private bool busy, started, finished;
        private Exception? firstFailure;
        private Task? actualSinkTask, actualRecordTask;
        internal Writer(ProfileTransferSqlTableArchiveHeader header) => sequence = new(header);
        public ProfileTransferSqlTableArchiveHeader Header => sequence.Header;

        public Task<long> WriteHeaderAsync(ProfileTransferQueuedProjection owner,
            Func<ReadOnlyMemory<byte>, CancellationToken, Task> copiedSink, CancellationToken token) =>
            RunAsync(owner, async () =>
            {
                if (started) throw Invalid();
                var table = RequireHeader(Header); var futureQueue=PayloadSchemaForHeader(Header)==10;
                var cleaningEvidence=MimeCleaningProtectionEvidenceFormat.IsSourceCatalog(Header.SourceCatalog);
                var stopRetention=StopRetentionAndVcardOriginFormat.IsSourceCatalog(Header.SourceCatalog);
                var currentActions=MailSubscriptionCurrentActionsFormat.IsSourceCatalog(Header.SourceCatalog);
                var frozenCleaning=MailCleaningCohortStorageFormat.IsSourceCatalog(Header.SourceCatalog); var extendedHeader=stopRetention || currentActions || frozenCleaning || futureQueue || cleaningEvidence;
                var length = checked(83 + (extendedHeader?1:0) + table.Name.Length);
                var total = sequence.Charge(length);
                await WriteControlAsync(owner, length, bytes =>
                {
                    (stopRetention?"TPST0014"u8:currentActions?"TPST0013"u8:frozenCleaning?"TPST0012"u8:cleaningEvidence?"TPST0011"u8:futureQueue?"TPST0010"u8:Header.UsesTrackedSendSyntax ? "TPST0007"u8 : PayloadSchemaForCatalog(Header.SourceCatalog) == 6 ? "TPST0006"u8 : PayloadSchemaForCatalog(Header.SourceCatalog) == 5 ? "TPST0005"u8 : PayloadSchemaForCatalog(Header.SourceCatalog) == 4 ? "TPST0004"u8 : PayloadSchemaForCatalog(Header.SourceCatalog) == 3 ? "TPST0003"u8 : PayloadSchemaForCatalog(Header.SourceCatalog) == 2 ? "TPST0002"u8 : "TPST0001"u8).CopyTo(bytes); BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(8, 4), table.Name.Length);
                    for (var i = 0; i < table.Name.Length; i++) bytes[12 + i] = (byte)table.Name[i];
                    var offset = 12 + table.Name.Length;
                    for (var i = 0; i < 64; i++) bytes[offset + i] = (byte)table.SchemaSha256[i];
                    offset += 64; BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(offset, 4), Header.SourceCatalog);
                    bytes[offset + 4] = (byte)Header.RecordKind;
                    bytes[offset + 5] = (byte)ProfileLogicalSqlTableClass.Persisted;
                    bytes[offset + 6] = table.HasSourceRowId ? (byte)1 : (byte)0;
                    if(extendedHeader)bytes[offset+7]=Header.UsesTrackedSendSyntax?(byte)1:(byte)0;
                }, copiedSink, token).ConfigureAwait(false);
                sequence.EncodedBytes = total; started = true; return length;
            }, token);

        public Task<long> WriteRowAsync(ProfileTransferQueuedProjection owner, ProfileTransferSqlArchiveRow row,
            Func<ReadOnlyMemory<byte>, CancellationToken, Task> copiedSink, CancellationToken token) =>
            RunAsync(owner, async () =>
            {
                RequireStarted(ProfileTransferSqlTableArchiveRecordKind.SqlRow);
                sequence.RequireRow(row.TableName, row.SourceCatalog, row.SourcePageOrdinal, row.SourceRowOrdinal, row.SourceRowId);
                var length = ProfileTransferSqlArchiveCodec.Measure(owner, row, token);
                var total = sequence.Charge(checked(9 + length));
                await WritePrefixAsync(owner, (byte)Header.RecordKind, length, copiedSink, token).ConfigureAwait(false);
                actualRecordTask = ProfileTransferSqlArchiveCodec.WriteStreamingAsync(owner, row, copiedSink, token);
                var written = await ((Task<long>)actualRecordTask).ConfigureAwait(false);
                if (written != length) throw Invalid();
                sequence.AdoptRow(row.SourcePageOrdinal, row.SourceRowId, length); sequence.EncodedBytes = total;
                return checked(9 + length);
            }, token);

        public Task<long> WriteQueuedRowAsync(ProfileTransferQueuedProjection owner, ProfileTransferQueuedArchiveEntry row,
            Func<ReadOnlyMemory<byte>, CancellationToken, Task> copiedSink, CancellationToken token) =>
            RunAsync(owner, async () =>
            {
                RequireStarted(ProfileTransferSqlTableArchiveRecordKind.QueuedRow);
                if (row.Carrier == ProfileTransferQueuedCarrier.ComposerRecovery ||
                    row.UsesTrackedSendSyntax != Header.UsesTrackedSendSyntax) throw Invalid();
                sequence.RequireRow(row.SourceName, row.SourceSchemaVersion, row.PageOrdinal, row.RowOrdinal, row.SourceRowId);
                var length = ProfileTransferQueuedArchiveCodec.Measure(row, token);
                var total = sequence.Charge(checked(9 + length));
                await WritePrefixAsync(owner, (byte)Header.RecordKind, length, copiedSink, token).ConfigureAwait(false);
                actualRecordTask = ProfileTransferQueuedArchiveCodec.WriteStreamingAsync(owner, row, copiedSink, token);
                var written = await ((Task<long>)actualRecordTask).ConfigureAwait(false);
                if (written != length) throw Invalid();
                sequence.AdoptRow(row.PageOrdinal, row.SourceRowId, length); sequence.EncodedBytes = total;
                return checked(9 + length);
            }, token);

        public Task<long> WriteTerminalAsync(ProfileTransferQueuedProjection owner, ProfileTransferSqlTableObservation observation,
            Func<ReadOnlyMemory<byte>, CancellationToken, Task> copiedSink, CancellationToken token) =>
            RunAsync(owner, async () =>
            {
                RequireStarted(Header.RecordKind); sequence.RequireObservation(observation);
                var observationLength = ProfileTransferSqlArchiveCodec.Measure(owner, observation, token);
                var length = checked(24 + observationLength); var total = sequence.Charge(checked(9 + length));
                await WritePrefixAsync(owner, TerminalTag, length, copiedSink, token).ConfigureAwait(false);
                await WriteControlAsync(owner, 24, bytes =>
                {
                    BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(0, 8), sequence.Rows);
                    BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(8, 8), sequence.Pages);
                    BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(16, 8), sequence.CanonicalBytes);
                }, copiedSink, token).ConfigureAwait(false);
                actualRecordTask = ProfileTransferSqlArchiveCodec.WriteStreamingAsync(owner, observation, copiedSink, token);
                if (await ((Task<long>)actualRecordTask).ConfigureAwait(false) != observationLength) throw Invalid();
                sequence.EncodedBytes = total; finished = true; return checked(9 + length);
            }, token);

        private void RequireStarted(ProfileTransferSqlTableArchiveRecordKind kind)
        { if (!started || finished || Header.RecordKind != kind) throw Invalid(); }
        private Task WritePrefixAsync(ProfileTransferQueuedProjection owner, byte tag, long length,
            Func<ReadOnlyMemory<byte>, CancellationToken, Task> sink, CancellationToken token) =>
            WriteControlAsync(owner, 9, bytes =>
            { bytes[0] = tag; BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(1, 8), length); }, sink, token);

        private async Task WriteControlAsync(ProfileTransferQueuedProjection owner, int length, Action<byte[]> fill,
            Func<ReadOnlyMemory<byte>, CancellationToken, Task> sink, CancellationToken token)
        {
            byte[]? bytes = null; Exception? first = null;
            try
            {
                ArgumentNullException.ThrowIfNull(sink); token.ThrowIfCancellationRequested();
                bytes = owner.Run(() => { var actual = owner.AllocateTemporaryBytes(length); fill(actual); return actual; });
                actualSinkTask = sink(bytes, token) ?? throw Invalid(); await actualSinkTask.ConfigureAwait(false);
            }
            catch (Exception error) { first = error; owner.RecordBodyFailure(error); }
            finally
            {
                // Controls retire before the existing row codec reserves its one
                // output chunk: no extra retained slot narrows a full SQL page.
                if (bytes is not null)
                    try { owner.RetireTemporary(bytes); } catch (Exception error) { first ??= error; }
            }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        }
        private async Task<long> RunAsync(ProfileTransferQueuedProjection owner, Func<Task<long>> body, CancellationToken token)
        {
            ArgumentNullException.ThrowIfNull(owner);
            lock (gate) { if (busy || firstFailure is not null || finished) throw Invalid(); busy = true; }
            long known = 0;
            try
            {
                await owner.ConsumeAsync(async () => { token.ThrowIfCancellationRequested(); known = await body().ConfigureAwait(false); }).ConfigureAwait(false);
                return known;
            }
            catch (Exception error) { lock (gate) firstFailure ??= error; owner.RecordBodyFailure(error); throw; }
            finally { lock (gate) busy = false; }
        }
    }

    /// <summary>Streaming, one-record-at-a-time decoder. Supply an externally
    /// pre-retained projection for each record and drain its actual consumers
    /// before retirement. No whole table or unbounded record roster is kept.</summary>
    public sealed class Reader
    {
        private readonly object gate = new();
        private Sequence? sequence;
        private bool busy, finished;
        private Exception? firstFailure;
        private Task<int>? actualSourceTask;
        public ProfileTransferSqlTableArchiveHeader Header => sequence?.Header ?? throw Invalid();
        internal Reader() { }

        public Task<ProfileTransferSqlTableArchiveHeader> ReadHeaderAsync(ProfileTransferQueuedProjection owner,
            Func<Memory<byte>, CancellationToken, Task<int>> copiedSource, CancellationToken token) =>
            RunAsync(owner, async () =>
            {
                if (sequence is not null) throw Invalid();
                var header = await ReadTemporaryAsync(owner, MaximumHeaderBytes, async bytes =>
                {
                    await FillAsync(bytes.AsMemory(0, 12), copiedSource, token).ConfigureAwait(false);
                    var receivedSchema = bytes.AsSpan(0,8).SequenceEqual("TPST0014"u8)?StopRetentionAndVcardOriginFormat.SqlTable:bytes.AsSpan(0,8).SequenceEqual("TPST0013"u8)?MailSubscriptionCurrentActionsFormat.SqlTable:bytes.AsSpan(0,8).SequenceEqual("TPST0012"u8)?MailCleaningCohortStorageFormat.SqlTable:bytes.AsSpan(0,8).SequenceEqual("TPST0011"u8)?MimeCleaningProtectionEvidenceFormat.SqlTable:bytes.AsSpan(0,8).SequenceEqual("TPST0010"u8)?10:bytes.AsSpan(0, 8).SequenceEqual("TPST0007"u8) ? 7 :
                        bytes.AsSpan(0, 8).SequenceEqual("TPST0006"u8) ? 6 :
                        bytes.AsSpan(0, 8).SequenceEqual("TPST0005"u8) ? 5 :
                        bytes.AsSpan(0, 8).SequenceEqual("TPST0004"u8) ? 4 :
                        bytes.AsSpan(0, 8).SequenceEqual("TPST0003"u8) ? 3 :
                        bytes.AsSpan(0, 8).SequenceEqual("TPST0002"u8) ? 2 : bytes.AsSpan(0, 8).SequenceEqual("TPST0001"u8) ? 1 : throw Invalid();
                    var length = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(8, 4));
                    if (length is < 1 or > MaximumNameBytes) throw Invalid();
                    await FillAsync(bytes.AsMemory(12, length + (receivedSchema is 10 or MimeCleaningProtectionEvidenceFormat.SqlTable or MailCleaningCohortStorageFormat.SqlTable or MailSubscriptionCurrentActionsFormat.SqlTable or StopRetentionAndVcardOriginFormat.SqlTable?72:71)), copiedSource, token).ConfigureAwait(false);
                    for (var i = 0; i < length; i++) if (bytes[12 + i] > 127) throw Invalid();
                    var name = Encoding.ASCII.GetString(bytes, 12, length); var offset = 12 + length;
                    var schema = Encoding.ASCII.GetString(bytes, offset, 64); offset += 64;
                    var value = new ProfileTransferSqlTableArchiveHeader(name, schema,
                        BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(offset, 4)), (ProfileTransferSqlTableArchiveRecordKind)bytes[offset + 4])
                        { UsesTrackedSendSyntax = receivedSchema is 10 or MimeCleaningProtectionEvidenceFormat.SqlTable or MailCleaningCohortStorageFormat.SqlTable or MailSubscriptionCurrentActionsFormat.SqlTable or StopRetentionAndVcardOriginFormat.SqlTable?bytes[offset+7]==1:receivedSchema == 7 };
                    if(receivedSchema is 10 or MimeCleaningProtectionEvidenceFormat.SqlTable or MailCleaningCohortStorageFormat.SqlTable or MailSubscriptionCurrentActionsFormat.SqlTable or StopRetentionAndVcardOriginFormat.SqlTable && bytes[offset+7]>1)throw Invalid();
                    var table = RequireHeader(value);
                    if (receivedSchema != PayloadSchemaForHeader(value)) throw Invalid();
                    if (bytes[offset + 5] != (byte)ProfileLogicalSqlTableClass.Persisted || bytes[offset + 6] != (table.HasSourceRowId ? 1 : 0)) throw Invalid();
                    sequence = new(value) { EncodedBytes = 83 + (receivedSchema is 10 or MimeCleaningProtectionEvidenceFormat.SqlTable or MailCleaningCohortStorageFormat.SqlTable or MailSubscriptionCurrentActionsFormat.SqlTable or StopRetentionAndVcardOriginFormat.SqlTable?1:0) + length }; // Actual known data before zero B.
                    return value;
                }).ConfigureAwait(false);
                return header;
            }, token);

        public Task<ProfileTransferSqlTableArchiveRecord> ReadNextAsync(ProfileTransferQueuedProjection owner,
            Func<Memory<byte>, CancellationToken, Task<int>> copiedSource, CancellationToken token) =>
            RunAsync(owner, async () =>
            {
                var actual = sequence ?? throw Invalid();
                var prefix = await ReadTemporaryAsync(owner, 9, async bytes =>
                {
                    await FillAsync(bytes, copiedSource, token).ConfigureAwait(false);
                    return (Tag: bytes[0], Length: BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(1, 8)));
                }).ConfigureAwait(false);
                if (prefix.Length <= 0) throw Invalid();
                var terminal = prefix.Tag == TerminalTag;
                if (!terminal && prefix.Tag != (byte)Header.RecordKind) throw Invalid();
                var maximum = terminal ? MaximumTerminalBytes : Header.RecordKind == ProfileTransferSqlTableArchiveRecordKind.SqlRow ?
                    MaximumSqlRecordBytes : ProfileTransferQueuedPayloadPolicy.MaximumWireBytes;
                if (prefix.Length > maximum) throw Capacity(); // Existing inner decoder ceiling, never a whole-table RAM cap.
                var total = actual.Charge(checked(9 + prefix.Length));
                return await ReadTemporaryAsync(owner, checked((int)prefix.Length), async bytes =>
                {
                    await FillAsync(bytes, copiedSource, token).ConfigureAwait(false);
                    if (terminal)
                    {
                        if (bytes.Length < 24 || BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(0, 8)) != actual.Rows ||
                            BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(8, 8)) != actual.Pages ||
                            BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(16, 8)) != actual.CanonicalBytes) throw Invalid();
                        var observation = ProfileTransferSqlArchiveCodec.DecodeObservation(owner, bytes.AsMemory(24), token);
                        actual.RequireObservation(observation);
                        await ReadTemporaryAsync(owner, 1, async eof =>
                        {
                            token.ThrowIfCancellationRequested(); actualSourceTask = copiedSource(eof, token) ?? throw Invalid();
                            if (await actualSourceTask.ConfigureAwait(false) != 0) throw Invalid(); return true;
                        }).ConfigureAwait(false);
                        actual.EncodedBytes = total; finished = true;
                        return new ProfileTransferSqlTableArchiveRecord(null, null, actual.Summary(observation));
                    }
                    if (Header.RecordKind == ProfileTransferSqlTableArchiveRecordKind.SqlRow)
                    {
                        var row = ProfileTransferSqlArchiveCodec.DecodeRow(owner, bytes, token);
                        actual.RequireRow(row.TableName, row.SourceCatalog, row.SourcePageOrdinal, row.SourceRowOrdinal, row.SourceRowId);
                        actual.AdoptRow(row.SourcePageOrdinal, row.SourceRowId, prefix.Length); actual.EncodedBytes = total;
                        return new ProfileTransferSqlTableArchiveRecord(row, null, null);
                    }
                    var queued = ProfileTransferQueuedArchiveCodec.Decode(owner, bytes, token);
                    if (queued.Carrier == ProfileTransferQueuedCarrier.ComposerRecovery ||
                        queued.UsesTrackedSendSyntax != Header.UsesTrackedSendSyntax) throw Invalid();
                    actual.RequireRow(queued.SourceName, queued.SourceSchemaVersion, queued.PageOrdinal, queued.RowOrdinal, queued.SourceRowId);
                    actual.AdoptRow(queued.PageOrdinal, queued.SourceRowId, prefix.Length); actual.EncodedBytes = total;
                    return new ProfileTransferSqlTableArchiveRecord(null, queued, null);
                }).ConfigureAwait(false);
            }, token);

        private async Task FillAsync(Memory<byte> destination,
            Func<Memory<byte>, CancellationToken, Task<int>> source, CancellationToken token)
        {
            ArgumentNullException.ThrowIfNull(source); var offset = 0;
            while (offset < destination.Length)
            {
                token.ThrowIfCancellationRequested(); var remaining = destination.Slice(offset);
                actualSourceTask = source(remaining, token) ?? throw Invalid();
                var count = await actualSourceTask.ConfigureAwait(false);
                if (count <= 0 || count > remaining.Length) throw Invalid(); offset = checked(offset + count);
            }
        }
        private static async Task<T> ReadTemporaryAsync<T>(ProfileTransferQueuedProjection owner, int length, Func<byte[], Task<T>> body)
        {
            byte[]? bytes = null; Exception? first = null; T known = default!;
            try { bytes = owner.Run(() => owner.AllocateTemporaryBytes(length)); known = await body(bytes).ConfigureAwait(false); }
            catch (Exception error) { first = error; owner.RecordBodyFailure(error); }
            finally { if (bytes is not null) try { owner.RetireTemporary(bytes); } catch (Exception error) { first ??= error; } }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw(); return known;
        }
        private async Task<T> RunAsync<T>(ProfileTransferQueuedProjection owner, Func<Task<T>> body, CancellationToken token)
        {
            ArgumentNullException.ThrowIfNull(owner);
            lock (gate) { if (busy || finished || firstFailure is not null) throw Invalid(); busy = true; }
            T known = default!;
            try
            {
                await owner.ConsumeAsync(async () => { token.ThrowIfCancellationRequested(); known = await body().ConfigureAwait(false); }).ConfigureAwait(false);
                return known;
            }
            catch (Exception error) { lock (gate) firstFailure ??= error; owner.RecordBodyFailure(error); throw; }
            finally { lock (gate) busy = false; }
        }
    }
    private static InvalidDataException Invalid() => new("The closed SQL table archive is invalid or incomplete.");
    private static ProfileTransferQueuedCapacityException Capacity() => new();
}
