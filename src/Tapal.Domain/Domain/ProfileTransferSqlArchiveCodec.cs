using System.Buffers.Binary;
using System.Runtime.ExceptionServices;
using System.Text;
using Tapal.Core.Contracts;

namespace Tapal.Core.Domain;

/// <summary>Closed TPSA0001 historical SQL data. Parsing, measurements, schemas
/// and aliases do not confirm origin, mapping issuance, stage or restored writes.
/// The real caller retains this projection and its CaptureTemporaryRetirement
/// before source/decoder factories, and holds input through the awaited callback.
/// An independent real output loan retains the complete projection through sink
/// drain. Queue/Rules rows use their own reviewed grammar, never this fallback.</summary>
public static class ProfileTransferSqlArchiveCodec
{
    private static readonly UTF8Encoding Utf8 = new(false,true);
    private const int MaximumNormalizedSourceTextBytes = ProfileLogicalSqlLimits.MaximumScalarBytes / 2 * 3;
    private const int MaximumNameBytes = 128;
    private const int MaximumReferenceBytes = 4096;
    // A <=64MiB original page can expand to <=96MiB UTF8. Alias replacements
    // and exact field metadata are separate: <=256 columns, not a new row cap.
    private const int MaximumCanonicalRowBytes = MaximumNormalizedSourceTextBytes +
        ProfileLogicalSqlLimits.MaximumColumns * (4 + MaximumNameBytes + 4 + 4 + 4 + 8 + 4 + MaximumReferenceBytes) + 256;
    private const int MaximumObservationBytes = 256;
    private const byte RowTag = 1, ObservationTag = 2, NoRelationOrFault = 255;

    public static long Measure(ProfileTransferQueuedProjection actualProjection,ProfileTransferSqlArchiveRow row,CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(actualProjection); ArgumentNullException.ThrowIfNull(row);
        return actualProjection.RunCapture(() => MeasureRow(actualProjection,row,token));
    }
    public static long Measure(ProfileTransferQueuedProjection actualProjection,ProfileTransferSqlTableObservation observation,CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(actualProjection); ArgumentNullException.ThrowIfNull(observation);
        return actualProjection.RunCapture(() => MeasureObservation(observation,token));
    }
    /// <summary>The sink copies each borrowed <=64KiB chunk into its independent
    /// preowned stage buffer before SDK IO, then retains/joins its actual IO and
    /// cached B. The codec awaits that real task before reusing its own chunk.
    /// No file, flush, Prepared publication or physical transfer is issued here.</summary>
    public static async Task<long> WriteStreamingAsync(ProfileTransferQueuedProjection actualProjection,
        ProfileTransferSqlArchiveRow row,Func<ReadOnlyMemory<byte>,CancellationToken,Task> actualCopiedStageSink,CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(actualProjection); ArgumentNullException.ThrowIfNull(row);
        ArgumentNullException.ThrowIfNull(actualCopiedStageSink); long offered = 0;
        await actualProjection.ConsumeAsync(async () =>
        {
            var expected = Measure(actualProjection,row,token); // All nested JSON/privacy/UTF8 checks before first sink.
            var writer = actualProjection.Run(() => new StreamingWriter(
                actualProjection.AllocateBytes(ProfileTransferEnvelopeLimits.PlaintextChunkBytes),actualCopiedStageSink,expected,token));
            var table = ProfileTransferSqlCarrierPolicy.Specification(row.TableName,row.SourceCatalog);
            await writer.HeaderAsync(RowTag, ProfileTransferSqlTableArchiveCodec.PayloadSchemaForCatalog(row.SourceCatalog)).ConfigureAwait(false);
            await writer.TextAsync(row.TableName).ConfigureAwait(false);
            await writer.SchemaAsync(row.SourceSchemaSha256).ConfigureAwait(false);
            await writer.I32Async(row.SourceCatalog).ConfigureAwait(false);
            await writer.I64Async(row.SourcePageOrdinal).ConfigureAwait(false);
            await writer.I64Async(row.SourceRowOrdinal).ConfigureAwait(false);
            await writer.ByteAsync(row.SourceRowId.HasValue ? (byte)1 : (byte)0).ConfigureAwait(false);
            if (row.SourceRowId is { } rowId) await writer.I64Async(rowId).ConfigureAwait(false);
            await writer.I32Async(row.Fields.Count).ConfigureAwait(false);
            for (var index = 0; index < row.Fields.Count; index++)
            {
                var field = row.Fields[index];
                await writer.I32Async(index).ConfigureAwait(false);
                await writer.TextAsync(field.Name).ConfigureAwait(false);
                await writer.I32Async((int)table.Columns[index].ReferenceKind).ConfigureAwait(false);
                await writer.ValueAsync(field.Value).ConfigureAwait(false);
            }
            await writer.FinishAsync().ConfigureAwait(false); offered = writer.OfferedBytes;
        }).ConfigureAwait(false);
        return offered; // Historical measurement only; genuine stage/global close remains outside.
    }
    public static async Task<long> WriteStreamingAsync(ProfileTransferQueuedProjection actualProjection,
        ProfileTransferSqlTableObservation observation,Func<ReadOnlyMemory<byte>,CancellationToken,Task> actualCopiedStageSink,CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(actualProjection); ArgumentNullException.ThrowIfNull(observation);
        ArgumentNullException.ThrowIfNull(actualCopiedStageSink); long offered = 0;
        await actualProjection.ConsumeAsync(async () =>
        {
            var expected = Measure(actualProjection,observation,token);
            var writer = actualProjection.Run(() => new StreamingWriter(
                actualProjection.AllocateBytes(ProfileTransferEnvelopeLimits.PlaintextChunkBytes),actualCopiedStageSink,expected,token));
            await writer.HeaderAsync(ObservationTag).ConfigureAwait(false);
            await writer.TextAsync(observation.TableName).ConfigureAwait(false);
            await writer.SchemaAsync(observation.SourceSchemaSha256).ConfigureAwait(false);
            await writer.ByteAsync((byte)observation.SourceClassification).ConfigureAwait(false);
            await writer.I64Async(observation.ObservedRowCount).ConfigureAwait(false);
            await writer.I64Async(observation.DeliveredRowCount).ConfigureAwait(false);
            await writer.I64Async(observation.DeliveredPageCount).ConfigureAwait(false);
            await writer.I64Async(observation.DeliveredEncodedBytes).ConfigureAwait(false);
            await writer.ByteAsync((byte)observation.SourceReadState).ConfigureAwait(false);
            await writer.ByteAsync(observation.SourceFault.HasValue ? (byte)observation.SourceFault.Value : NoRelationOrFault).ConfigureAwait(false);
            await writer.FinishAsync().ConfigureAwait(false); offered = writer.OfferedBytes;
        }).ConfigureAwait(false);
        return offered;
    }
    public static ProfileTransferSqlArchiveRow DecodeRow(ProfileTransferQueuedProjection actualProjection,
        ReadOnlyMemory<byte> borrowedCanonicalBytes,CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(actualProjection);
        return actualProjection.RunCapture(() =>
        {
            if (borrowedCanonicalBytes.Length > MaximumCanonicalRowBytes) throw Capacity();
            var reader = new Reader(borrowedCanonicalBytes.Span,actualProjection,token);
            var receivedSchema = reader.Header(RowTag, allowCatalogFrames: true); var name = reader.Text(MaximumNameBytes);
            var schema = reader.SchemaBytes(); var catalog = reader.I32();
            if (receivedSchema != ProfileTransferSqlTableArchiveCodec.PayloadSchemaForCatalog(catalog)) throw Invalid();
            var table = RequirePortableTable(name,catalog);
            if (!SchemaMatches(schema,table.SchemaSha256)) throw Invalid();
            var page = reader.I64(); var ordinal = reader.I64(); var hasRowId = reader.Byte();
            if (hasRowId > 1 || (hasRowId == 1) != table.HasSourceRowId) throw Invalid();
            long? rowId = hasRowId == 1 ? reader.I64() : null;
            var count = reader.Count(ProfileLogicalSqlLimits.MaximumColumns); if (count != table.Columns.Count) throw Invalid();
            var fields = new ProfileTransferSqlField[count];
            for (var index = 0; index < count; index++)
            {
                if (reader.I32() != index) throw Invalid(); var fieldName = reader.Text(MaximumNameBytes);
                if (fieldName != table.Columns[index].Name || reader.I32() != (int)table.Columns[index].ReferenceKind) throw Invalid();
                var boundedLedger = MailFutureRoutingLedgerStorageFormat.IsLedgerTable(name);
                var column = table.Columns[index];
                var maximum = boundedLedger && column.DeclaredType=="text" ?
                    MailFutureRoutingLedgerStorageFormat.MaximumEncodedTextBytes(name,column.Name) : 0;
                fields[index] = new(fieldName,reader.Value(boundedLedger ? maximum : null,
                    boundedLedger ? column.DeclaredType : null,
                    column.Disposition == ProfileTransferSqlDisposition.InertCleaningBatchDocument
                        ? MailCleaningCohortTransferFormat.MaximumRetainedJsonBytes(column.Name) : 0));
            }
            reader.End();
            var row = new ProfileTransferSqlArchiveRow(name,table.SchemaSha256,catalog,page,ordinal,rowId,fields);
            if (MeasureRow(actualProjection,row,token) != borrowedCanonicalBytes.Length) throw Invalid();
            return row; // Data only; no source read, mapping issuance or P4 effect.
        });
    }
    public static ProfileTransferSqlTableObservation DecodeObservation(ProfileTransferQueuedProjection actualProjection,
        ReadOnlyMemory<byte> borrowedCanonicalBytes,CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(actualProjection);
        return actualProjection.RunCapture(() =>
        {
            if (borrowedCanonicalBytes.Length > MaximumObservationBytes) throw Capacity();
            var reader = new Reader(borrowedCanonicalBytes.Span,actualProjection,token);
            reader.Header(ObservationTag); var name = reader.Text(MaximumNameBytes);
            var table = RequireKnownSchema(name,reader.SchemaBytes());
            var classification = (ProfileLogicalSqlTableClass)reader.Byte();
            var observed = reader.I64(); var delivered = reader.I64(); var pages = reader.I64(); var bytes = reader.I64();
            var state = (ProfileLogicalSqlReadState)reader.Byte(); var fault = reader.Byte(); reader.End();
            var result = new ProfileTransferSqlTableObservation(name,table.SchemaSha256,classification,observed,delivered,pages,bytes,state,
                fault == NoRelationOrFault ? null : (ProfileLogicalSqlFault)fault);
            if (MeasureObservation(result,token) != borrowedCanonicalBytes.Length) throw Invalid(); return result;
        });
    }
    private static ProfileTransferSqlTablePolicy RequirePortableTable(string name)
    {
        var table = ProfileTransferSqlCarrierPolicy.Specification(name);
        if (table.Derived || table.Columns.Any(column => column.Disposition is ProfileTransferSqlDisposition.ExistingQueuedPolicy or
            ProfileTransferSqlDisposition.ExistingActualRulesProjection or ProfileTransferSqlDisposition.DerivedCountObservationOnly)) throw Invalid();
        return table;
    }
    private static ProfileTransferSqlTablePolicy RequirePortableTable(string name,int catalog)
    {
        if (!ProfileTransferSqlCarrierPolicy.IsSelectedTable(name, catalog)) throw Invalid();
        var table = ProfileTransferSqlCarrierPolicy.Specification(name,catalog);
        if (table.Derived || table.Columns.Any(column => column.Disposition is ProfileTransferSqlDisposition.ExistingQueuedPolicy or
            ProfileTransferSqlDisposition.ExistingActualRulesProjection or ProfileTransferSqlDisposition.DerivedCountObservationOnly)) throw Invalid();
        return table;
    }
    private static ProfileTransferSqlTablePolicy RequireKnownSchema(string name,ReadOnlySpan<byte> schema)
    {
        // The observation wire deliberately has no catalog. Match only an
        // exact compiled schema, retaining the borrowed 64-byte input slice.
        var legacy = ProfileTransferSqlCarrierPolicy.Specification(name);
        if (SchemaMatches(schema,legacy.SchemaSha256)) return legacy;
        var current = ProfileTransferSqlCarrierPolicy.Specification(name,97);
        if (SchemaMatches(schema,current.SchemaSha256)) return current;
        var replyWatch = ProfileTransferSqlCarrierPolicy.Specification(name,
            ProfileTransferSqlCarrierPolicy.ReplyWatchSourceCatalog);
        if (SchemaMatches(schema,replyWatch.SchemaSha256)) return replyWatch;
        var specialFolders = ProfileTransferSqlCarrierPolicy.Specification(name,
            ProfileTransferSqlCarrierPolicy.SpecialFolderPolicySourceCatalog);
        if (SchemaMatches(schema,specialFolders.SchemaSha256)) return specialFolders;
        var graphInstances = ProfileTransferSqlCarrierPolicy.Specification(name,
            ProfileTransferSqlCarrierPolicy.GraphClaimInstancesSourceCatalog);
        if (SchemaMatches(schema,graphInstances.SchemaSha256)) return graphInstances;
        var importance = ProfileTransferSqlCarrierPolicy.Specification(name,
            ProfileTransferSqlCarrierPolicy.MimeImportanceSourceCatalog);
        if (SchemaMatches(schema,importance.SchemaSha256)) return importance;
        var subscriptions = ProfileTransferSqlCarrierPolicy.Specification(name, ProfileTransferSqlCarrierPolicy.MailSubscriptionSourceCatalog);
        if (SchemaMatches(schema,subscriptions.SchemaSha256)) return subscriptions;
        var userMarks = ProfileTransferSqlCarrierPolicy.Specification(name, ProfileTransferSqlCarrierPolicy.MailSubscriptionUserMarkSourceCatalog);
        if (SchemaMatches(schema,userMarks.SchemaSha256)) return userMarks;
        var future = ProfileTransferSqlCarrierPolicy.Specification(name, MailFutureRoutingLedgerStorageFormat.MinimumCatalog);
        if (SchemaMatches(schema,future.SchemaSha256)) return future;
        var execution = ProfileTransferSqlCarrierPolicy.Specification(name, FutureRuleExecutionStorageFormat.MinimumCatalog);
        if (SchemaMatches(schema, execution.SchemaSha256)) return execution;
        var cleaning = ProfileTransferSqlCarrierPolicy.Specification(name, MimeCleaningProtectionEvidenceFormat.SourceCatalog);
        if (SchemaMatches(schema, cleaning.SchemaSha256)) return cleaning;
        var cohorts = ProfileTransferSqlCarrierPolicy.Specification(name, MailCleaningCohortStorageFormat.SourceCatalog);
        if (SchemaMatches(schema, cohorts.SchemaSha256)) return cohorts;
        var currentActions = ProfileTransferSqlCarrierPolicy.Specification(name, MailSubscriptionCurrentActionsFormat.SourceCatalog);
        if (SchemaMatches(schema, currentActions.SchemaSha256)) return currentActions;
        var stopRetention = ProfileTransferSqlCarrierPolicy.Specification(name, StopRetentionAndVcardOriginFormat.SourceCatalog);
        if (SchemaMatches(schema, stopRetention.SchemaSha256)) return stopRetention;
        throw Invalid();
    }
    private static bool SchemaMatches(ReadOnlySpan<byte> schema,string expected)
    {
        if (schema.Length != 64 || expected.Length != 64) return false;
        for (var index = 0; index < 64; index++) if (schema[index] != expected[index]) return false;
        return true;
    }
    private static long MeasureRow(ProfileTransferQueuedProjection owner,ProfileTransferSqlArchiveRow row,CancellationToken token)
    {
        token.ThrowIfCancellationRequested(); var table = RequirePortableTable(row.TableName,row.SourceCatalog);
        if (row.SourceSchemaSha256 != table.SchemaSha256 || !ProfileTransferSqlCarrierPolicy.IsSelectedTable(row.TableName, row.SourceCatalog) || row.SourceCatalog < table.MinimumCatalog ||
            row.SourcePageOrdinal < 0 || row.SourceRowOrdinal < 0 || row.SourceRowOrdinal >= ProfileLogicalSqlLimits.MaximumRows ||
            row.SourcePageOrdinal > row.SourceRowOrdinal || row.SourceRowId.HasValue != table.HasSourceRowId || row.Fields.Count != table.Columns.Count) throw Invalid();
        if (row.TableName == "imap_history_sessions") _ = ImapHistoryLedgerPolicy.CaptureSession(row);
        else if (row.TableName == "imap_history_intervals") _ = ImapHistoryLedgerPolicy.CaptureRecord(row);
        if (row.TableName == MailFutureRoutingLedgerStorageFormat.ActivationTable) _ = MailFutureRoutingLedgerStorageFormat.CaptureActivation(row);
        else if (row.TableName == MailFutureRoutingLedgerStorageFormat.WorkTable) _ = MailFutureRoutingLedgerStorageFormat.CaptureWork(row);
        var rowActionFormat = 1;
        if ((MailSubscriptionCurrentActionsFormat.IsSourceCatalog(row.SourceCatalog) ||
                StopRetentionAndVcardOriginFormat.IsSourceCatalog(row.SourceCatalog)) &&
            row.TableName == MailCleaningCohortStorageFormat.BatchesTable)
        {
            // The full actual scalar row is already decoded/retained. Check
            // exact23 fields and INTEGER/PRESENT format before nested TPDD
            // inspection, without guessing from a BLOB tag or outer maximum.
            MailCleaningCohortRestorePolicy.RequireRow(row);
            rowActionFormat = MailCleaningCohortRestorePolicy.RowActionFormat(row);
        }
        long length = checked(8 + 1 + TextSize(row.TableName,MaximumNameBytes) + 64 + 4 + 8 + 8 + 1 + (row.SourceRowId.HasValue ? 8 : 0) + 4);
        long sourceText = 0;
        for (var index = 0; index < row.Fields.Count; index++)
        {
            token.ThrowIfCancellationRequested(); var field = row.Fields[index]; var column = table.Columns[index];
            if (field is null || field.Name != column.Name) throw Invalid();
            ProfileTransferSqlCarrierPolicy.ValidateArchiveValue(owner,column,field.Value,token,
                sourceCatalog:row.SourceCatalog,rowActionFormat:rowActionFormat);
            var value = field.Value; long content = 0;
            if (value.Kind is ProfileTransferSqlValueKind.Integer or ProfileTransferSqlValueKind.RealBits) content = 8;
            else if (CarriesText(value.Kind))
            {
                var isReference = value.Kind is ProfileTransferSqlValueKind.AssetReference or ProfileTransferSqlValueKind.ArchivalRelationship;
                content = TextSize(value.Text!,isReference ? MaximumReferenceBytes : MaximumNormalizedSourceTextBytes);
                if (!isReference) sourceText = checked(sourceText + content - 4);
            }
            else if (value.Kind == ProfileTransferSqlValueKind.Blob)
            {
                content = checked(4L + value.Bytes.Length);
                sourceText = checked(sourceText + value.Bytes.Length);
            }
            if (sourceText > MaximumNormalizedSourceTextBytes) throw Capacity();
            length = checked(length + 4 + TextSize(field.Name,MaximumNameBytes) + 4 + 4 + content);
        }
        if (length > MaximumCanonicalRowBytes) throw Capacity(); return length;
    }
    private static long MeasureObservation(ProfileTransferSqlTableObservation observation,CancellationToken token)
    {
        token.ThrowIfCancellationRequested(); var table = ProfileTransferSqlCarrierPolicy.Specification(observation.TableName,observation.SourceSchemaSha256);
        var derived = table.Derived;
        if (observation.SourceSchemaSha256 != table.SchemaSha256 ||
            observation.SourceClassification != (derived ? ProfileLogicalSqlTableClass.DerivedCountOnly : ProfileLogicalSqlTableClass.Persisted) ||
            !Enum.IsDefined(observation.SourceReadState) || observation.SourceReadState == ProfileLogicalSqlReadState.Unobserved ||
            observation.SourceFault.HasValue && !Enum.IsDefined(observation.SourceFault.Value) ||
            observation.SourceReadState == ProfileLogicalSqlReadState.Complete && observation.SourceFault.HasValue ||
            observation.SourceReadState is ProfileLogicalSqlReadState.Incomplete or ProfileLogicalSqlReadState.Unavailable && !observation.SourceFault.HasValue ||
            observation.ObservedRowCount < 0 || observation.DeliveredRowCount < 0 || observation.DeliveredRowCount > observation.ObservedRowCount ||
            observation.DeliveredPageCount < 0 || observation.DeliveredPageCount > observation.DeliveredRowCount ||
            observation.DeliveredEncodedBytes < 0 || observation.DeliveredEncodedBytes > ProfileLogicalSqlLimits.MaximumAggregateBytes) throw Invalid();
        if (derived && (observation.DeliveredRowCount != 0 || observation.DeliveredPageCount != 0 || observation.DeliveredEncodedBytes != 0)) throw Invalid();
        if (!derived && observation.SourceReadState == ProfileLogicalSqlReadState.Complete &&
            (observation.ObservedRowCount > ProfileLogicalSqlLimits.MaximumRows || observation.DeliveredRowCount != observation.ObservedRowCount ||
             (observation.DeliveredRowCount == 0) != (observation.DeliveredPageCount == 0))) throw Invalid();
        var length = checked(8 + 1 + TextSize(observation.TableName,MaximumNameBytes) + 64 + 1 + 4 * 8 + 1 + 1);
        if (length > MaximumObservationBytes) throw Capacity(); return length;
    }
    private static bool CarriesText(ProfileTransferSqlValueKind kind) => kind is ProfileTransferSqlValueKind.Text or
        ProfileTransferSqlValueKind.ClosedStringListJson or ProfileTransferSqlValueKind.ClosedInt32ListJson or
        ProfileTransferSqlValueKind.ClosedCalendarTemporalJson or ProfileTransferSqlValueKind.AssetReference or ProfileTransferSqlValueKind.ArchivalRelationship;
    private static long TextSize(string value,int maximum)
    { var count = Utf8.GetByteCount(value); if (count > maximum) throw Capacity(); return checked(4L + count); }
    private static InvalidDataException Invalid() => new("SQL archive canonical data is invalid or unsupported.");
    private static ProfileTransferQueuedCapacityException Capacity() => new();

    private sealed class StreamingWriter(byte[] chunk,Func<ReadOnlyMemory<byte>,CancellationToken,Task> sink,long expected,CancellationToken token)
    {
        private readonly byte[] buffer = chunk;
        private readonly Func<ReadOnlyMemory<byte>,CancellationToken,Task> actualSink = sink;
        private readonly long expectedLength = expected;
        private readonly CancellationToken cancellationToken = token;
        private Task? actualSinkTask;
        private int position;
        internal long OfferedBytes { get; private set; }
        private async Task EnsureAsync(int count)
        {
            cancellationToken.ThrowIfCancellationRequested(); if (count < 0 || count > buffer.Length) throw Invalid();
            if (count > buffer.Length-position) await FlushAsync().ConfigureAwait(false);
        }
        private async Task FlushAsync()
        {
            cancellationToken.ThrowIfCancellationRequested(); if (position == 0) return;
            var count = position;
            actualSinkTask = actualSink(buffer.AsMemory(0,count),cancellationToken) ?? throw new InvalidOperationException("Copied SQL stage sink returned no producer.");
            await actualSinkTask.ConfigureAwait(false); OfferedBytes = checked(OfferedBytes + count); position = 0;
        }
        internal async Task HeaderAsync(byte tag, int schema = 1)
        { await EnsureAsync(9).ConfigureAwait(false); (schema == StopRetentionAndVcardOriginFormat.SqlTable ? "TPSA0014"u8 : schema == MailSubscriptionCurrentActionsFormat.SqlTable ? "TPSA0013"u8 : schema == MailCleaningCohortStorageFormat.SqlTable ? "TPSA0012"u8 : schema == MimeCleaningProtectionEvidenceFormat.SqlTable ? "TPSA0011"u8 : schema == 6 ? "TPSA0006"u8 : schema == 5 ? "TPSA0005"u8 : schema == 4 ? "TPSA0004"u8 : schema == 3 ? "TPSA0003"u8 : schema == 2 ? "TPSA0002"u8 : "TPSA0001"u8).CopyTo(buffer.AsSpan(position,8)); position += 8; buffer[position++] = tag; }
        internal async Task SchemaAsync(string value)
        { await EnsureAsync(64).ConfigureAwait(false); foreach (var c in value) buffer[position++] = checked((byte)c); }
        internal async Task ByteAsync(byte value)
        { await EnsureAsync(1).ConfigureAwait(false); buffer[position++] = value; }
        internal async Task I32Async(int value)
        { await EnsureAsync(4).ConfigureAwait(false); BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(position,4),value); position += 4; }
        internal async Task I64Async(long value)
        { await EnsureAsync(8).ConfigureAwait(false); BinaryPrimitives.WriteInt64LittleEndian(buffer.AsSpan(position,8),value); position += 8; }
        internal async Task TextAsync(string value)
        {
            await I32Async(Utf8.GetByteCount(value)).ConfigureAwait(false); var offset = 0;
            while (offset < value.Length)
            {
                var count = Math.Min(buffer.Length/3,value.Length-offset);
                if (offset+count < value.Length && char.IsHighSurrogate(value[offset+count-1])) count--;
                if (count <= 0) throw Invalid(); var encoded = Utf8.GetByteCount(value.AsSpan(offset,count));
                await EnsureAsync(encoded).ConfigureAwait(false);
                if (Utf8.GetBytes(value.AsSpan(offset,count),buffer.AsSpan(position,encoded)) != encoded) throw Invalid();
                position += encoded; offset += count;
            }
        }
        private async Task BytesAsync(ReadOnlyMemory<byte> value)
        {
            await I32Async(value.Length).ConfigureAwait(false);
            var offset = 0;
            while (offset < value.Length)
            {
                var count = Math.Min(buffer.Length, value.Length - offset);
                await EnsureAsync(count).ConfigureAwait(false);
                value.Span.Slice(offset, count).CopyTo(buffer.AsSpan(position, count));
                position += count; offset += count;
            }
        }
        internal async Task ValueAsync(ProfileTransferSqlValue value)
        {
            await ByteAsync((byte)value.Disposition).ConfigureAwait(false); await ByteAsync((byte)value.Kind).ConfigureAwait(false);
            await ByteAsync((byte)value.Presence).ConfigureAwait(false);
            await ByteAsync(value.RelationKind.HasValue ? (byte)value.RelationKind.Value : NoRelationOrFault).ConfigureAwait(false);
            if (value.Kind is ProfileTransferSqlValueKind.Integer or ProfileTransferSqlValueKind.RealBits) await I64Async(value.NumberBits).ConfigureAwait(false);
            else if (CarriesText(value.Kind)) await TextAsync(value.Text!).ConfigureAwait(false);
            else if (value.Kind == ProfileTransferSqlValueKind.Blob) await BytesAsync(value.Bytes).ConfigureAwait(false);
        }
        internal async Task FinishAsync()
        { await FlushAsync().ConfigureAwait(false); if (OfferedBytes != expectedLength) throw Invalid(); }
    }
    private ref struct Reader(ReadOnlySpan<byte> source,ProfileTransferQueuedProjection owner,CancellationToken token)
    {
        private readonly ReadOnlySpan<byte> bytes = source;
        private int position;
        private ReadOnlySpan<byte> Take(int count)
        { token.ThrowIfCancellationRequested(); if (count < 0 || count > bytes.Length-position) throw Invalid(); var value = bytes.Slice(position,count); position += count; return value; }
        internal byte Byte() => Take(1)[0]; internal int I32() => BinaryPrimitives.ReadInt32LittleEndian(Take(4));
        internal long I64() => BinaryPrimitives.ReadInt64LittleEndian(Take(8));
        internal int Count(int maximum) { var count = I32(); if (count < 0 || count > maximum) throw Invalid(); return count; }
        internal int Header(byte tag, bool allowCatalogFrames = false)
        { var magic = Take(8); var schema = allowCatalogFrames && magic.SequenceEqual("TPSA0014"u8) ? StopRetentionAndVcardOriginFormat.SqlTable :
            allowCatalogFrames && magic.SequenceEqual("TPSA0013"u8) ? MailSubscriptionCurrentActionsFormat.SqlTable :
            allowCatalogFrames && magic.SequenceEqual("TPSA0012"u8) ? MailCleaningCohortStorageFormat.SqlTable :
            allowCatalogFrames && magic.SequenceEqual("TPSA0011"u8) ? MimeCleaningProtectionEvidenceFormat.SqlTable :
            allowCatalogFrames && magic.SequenceEqual("TPSA0006"u8) ? 6 :
            allowCatalogFrames && magic.SequenceEqual("TPSA0005"u8) ? 5 :
                allowCatalogFrames && magic.SequenceEqual("TPSA0004"u8) ? 4 :
                allowCatalogFrames && magic.SequenceEqual("TPSA0003"u8) ? 3 :
                allowCatalogFrames && magic.SequenceEqual("TPSA0002"u8) ? 2 : magic.SequenceEqual("TPSA0001"u8) ? 1 : throw Invalid();
            if (Byte() != tag) throw Invalid(); return schema; }
        internal void Schema(string expected) { foreach (var c in expected) if (Byte() != c) throw Invalid(); }
        internal ReadOnlySpan<byte> SchemaBytes() => Take(64);
        internal string Text(int maximum, int? maximumCharacters = null)
        {
            var wire = Take(Count(maximum)); var count = Utf8.GetCharCount(wire);
            if (maximumCharacters is { } characterMaximum && count>characterMaximum) throw Capacity();
            var scratch = owner.AllocateCharacters(count); Exception? first = null; string? value = null;
            try { var written = Utf8.GetChars(wire,scratch); value = new string(scratch,0,written); }
            catch (Exception error) { first = error; owner.RecordBodyFailure(error); }
            finally { try { owner.RetireTemporary(scratch); } catch (Exception error) { first ??= error; } }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw(); return value!;
        }
        internal ProfileTransferSqlValue Value(int? maximumTextBytes = null, string? declaredType = null, int maximumBlobBytes = 0)
        {
            var disposition = (ProfileTransferSqlDisposition)Byte(); var kind = (ProfileTransferSqlValueKind)Byte();
            var presence = (ProfileTransferSqlPresence)Byte(); var relation = Byte();
            if (!Enum.IsDefined(disposition) || !Enum.IsDefined(kind) || !Enum.IsDefined(presence) ||
                relation != NoRelationOrFault && !Enum.IsDefined((ProfileTransferSqlRelationKind)relation)) throw Invalid();
            if (declaredType=="text" && kind is not (ProfileTransferSqlValueKind.Null or ProfileTransferSqlValueKind.Text) ||
                declaredType=="integer" && kind is not (ProfileTransferSqlValueKind.Null or ProfileTransferSqlValueKind.Integer)) throw Invalid();
            long number = 0; string? text = null;
            if (kind is ProfileTransferSqlValueKind.Integer or ProfileTransferSqlValueKind.RealBits) number = I64();
            else if (CarriesText(kind)) text = Text(maximumTextBytes ?? (kind is ProfileTransferSqlValueKind.AssetReference or ProfileTransferSqlValueKind.ArchivalRelationship ? MaximumReferenceBytes : MaximumNormalizedSourceTextBytes),
                maximumTextBytes is { } maximum ? maximum/4 : null);
            else if (kind == ProfileTransferSqlValueKind.Blob)
            {
                if (maximumBlobBytes <= 0 || disposition != ProfileTransferSqlDisposition.InertCleaningBatchDocument) throw Invalid();
                var payload = Take(Count(maximumBlobBytes));
                return new(kind, number, text, presence, disposition,
                    relation == NoRelationOrFault ? null : (ProfileTransferSqlRelationKind)relation)
                    { Bytes = owner.CopyBytes(payload) };
            }
            else if (kind is not (ProfileTransferSqlValueKind.Null or ProfileTransferSqlValueKind.DetailsOmitted)) throw Invalid();
            return new(kind,number,text,presence,disposition,relation == NoRelationOrFault ? null : (ProfileTransferSqlRelationKind)relation);
        }
        internal void End() { if (position != bytes.Length) throw Invalid(); }
    }
}
