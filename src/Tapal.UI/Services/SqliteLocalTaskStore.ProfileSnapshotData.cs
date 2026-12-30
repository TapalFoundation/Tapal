using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.App.Services;

// Closed historical data. None of these values is a capture lease, export
// receipt, migration decision or permission to restore a task.
public sealed record ProfileTaskSqlSchemaObject(string Name, string Kind, string Table, long RootPage, string? Sql);
public sealed record ProfileTaskSqlColumn(string Name, string DeclaredType, int PrimaryKeyOrder,
    bool NotNull, int Hidden, string? DefaultSql);
public enum ProfileTaskSqlTableObservationState { SchemaOnly = 0, Counted = 1, RowsRead = 2 }
public sealed record ProfileTaskSqlTable(ProfileLogicalSqlTable PageSchema, string PhysicalKind,
    IReadOnlyList<ProfileTaskSqlColumn> ObservedColumns, ProfileLogicalSqlTableObservation Observation)
{
    public ProfileTaskSqlTableObservationState ObservationState { get; init; }
}
public enum ProfileTaskSqlStoragePresence { Unobserved = 0, Absent = 1, Existing = 2, Unavailable = 3 }
public sealed record ProfileTaskSqlSnapshot(ProfileLogicalSqlReadState ReadState, ProfileLogicalSqlFault? Fault,
    ProfileLogicalSqlTextEncoding? TextEncoding, long? UserVersion,
    IReadOnlyList<ProfileTaskSqlSchemaObject> Schema, IReadOnlyList<ProfileTaskSqlTable> Tables,
    bool ActualReadCommitKnown, Exception? FirstFailure, IReadOnlyList<Exception> RetirementFailures)
{
    public ProfileTaskSqlStoragePresence StoragePresence { get; init; }
    public bool RequiresIndependentLegacyTaskDocumentAndProfileCapture => true;
}

/// <summary>Finite task-SQL section framing; row frames use the reviewed TPLP0001 scalar codec.</summary>
public static class ProfileTaskSqlSnapshotCodec
{
    public const int MaximumTables = 32;
    public const int MaximumSchemaObjects = 256;
    public const int MaximumColumns = 128;
    public const int MaximumMetadataBytes = 1024 * 1024;
    public const int MaximumScalarBytes = 8 * 1024 * 1024;
    public const int MaximumPageBytes = 16 * 1024 * 1024;
    public const int MaximumRowsPerPage = 512;
    public const long MaximumRows = 2_000_000;
    public const long MaximumAggregateBytes = 256L * 1024 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    public static byte[] Encode(ProfileTaskSqlSnapshot value)
    {
        Validate(value);
        long size = 8 + 1 + 1 + 1 + 1 + 1 + 1 + 8 + 4 + 4;
        foreach (var s in value.Schema) size = checked(size + TextSize(s.Name) + TextSize(s.Kind) + TextSize(s.Table) + 8 + TextSize(s.Sql));
        foreach (var t in value.Tables)
        {
            size = checked(size + 4 + TextSize(t.PageSchema.Name) + 1 + 1 + TextSize(t.PhysicalKind) + TextSize(t.PageSchema.SchemaSha256) + 4 + 7 * 8 + TextSize(t.Observation.DeliveredPageSequenceSha256));
            foreach (var c in t.ObservedColumns) size = checked(size + TextSize(c.Name) + TextSize(c.DeclaredType) + 4 + 1 + 4 + TextSize(c.DefaultSql));
        }
        if (size > MaximumMetadataBytes) throw new InvalidDataException("Task SQL metadata exceeds finite capacity.");
        byte[]? result = null;
        try
        {
            result = new byte[checked((int)size)]; var w = new Writer(result);
            w.Raw("TPTM0001"u8); w.Byte((byte)value.ReadState); w.Byte(value.Fault is null ? (byte)255 : (byte)value.Fault);
            w.Byte(value.TextEncoding is null ? (byte)255 : (byte)value.TextEncoding); w.Byte(value.ActualReadCommitKnown ? (byte)1 : (byte)0);
            w.Byte((byte)value.StoragePresence); w.Byte(value.UserVersion.HasValue ? (byte)1 : (byte)0); w.I64(value.UserVersion ?? 0); w.I32(value.Schema.Count);
            foreach (var s in value.Schema) { w.Text(s.Name); w.Text(s.Kind); w.Text(s.Table); w.I64(s.RootPage); w.Text(s.Sql); }
            w.I32(value.Tables.Count);
            foreach (var t in value.Tables)
            {
                w.I32(t.PageSchema.Ordinal); w.Text(t.PageSchema.Name); w.Byte(t.PageSchema.HasSourceRowId ? (byte)1 : (byte)0); w.Byte((byte)t.ObservationState);
                w.Text(t.PhysicalKind); w.Text(t.PageSchema.SchemaSha256); w.I32(t.ObservedColumns.Count);
                foreach (var c in t.ObservedColumns) { w.Text(c.Name); w.Text(c.DeclaredType); w.I32(c.PrimaryKeyOrder); w.Byte(c.NotNull ? (byte)1 : (byte)0); w.I32(c.Hidden); w.Text(c.DefaultSql); }
                var o = t.Observation; w.I64(o.ObservedRowCount); w.I64(o.ObservedRawBytes); w.I64(o.DeliveredRowCount);
                w.I64(o.DeliveredPageCount); w.I64(o.DeliveredEncodedBytes); w.I64(o.DirectBlobCarrierCount); w.I64(o.SerializedOrInlineCarrierCount);
                w.Text(o.DeliveredPageSequenceSha256);
            }
            if (w.Position != result.Length) throw Invalid(); return result;
        }
        catch { if (result is not null) CryptographicOperations.ZeroMemory(result); throw; }
    }

    public static ProfileTaskSqlSnapshot Decode(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length > MaximumMetadataBytes) throw Invalid(); var r = new Reader(bytes); r.Expect("TPTM0001"u8);
        var state = (ProfileLogicalSqlReadState)r.Byte(); var f = r.Byte(); var e = r.Byte(); var committed = r.Boolean();
        var presence = (ProfileTaskSqlStoragePresence)r.Byte();
        var hasVersion = r.Boolean(); var version = r.I64(); if (!hasVersion && version != 0) throw Invalid();
        var schema = new ProfileTaskSqlSchemaObject[r.Count(MaximumSchemaObjects)];
        for (var i = 0; i < schema.Length; i++) schema[i] = new(r.Required(), r.Required(), r.Required(), r.I64(), r.Text());
        var tables = new ProfileTaskSqlTable[r.Count(MaximumTables)];
        for (var i = 0; i < tables.Length; i++)
        {
            var ordinal = r.I32(); var name = r.Required(); var rowId = r.Boolean();
            var observationState = (ProfileTaskSqlTableObservationState)r.Byte(); var physical = r.Required(); var sha = r.Required();
            var columns = new ProfileTaskSqlColumn[r.Count(MaximumColumns)];
            for (var c = 0; c < columns.Length; c++) columns[c] = new(r.Required(), r.Required(), r.I32(), r.Boolean(), r.I32(), r.Text());
            var page = ProfileLogicalSnapshotCodec.CaptureTable(ordinal, name, rowId, ProfileLogicalSqlTableClass.Persisted, sha, PageColumns(columns));
            var observation = new ProfileLogicalSqlTableObservation(page, r.I64(), r.I64(), r.I64(), r.I64(), r.I64(), r.TextAfterTwoNumbers(out var direct, out var carrier), direct, carrier);
            tables[i] = new(page, physical, Array.AsReadOnly(columns), observation) { ObservationState = observationState };
        }
        r.End(); var result = new ProfileTaskSqlSnapshot(state, f == 255 ? null : (ProfileLogicalSqlFault)f,
            e == 255 ? null : (ProfileLogicalSqlTextEncoding)e, hasVersion ? version : null,
            Array.AsReadOnly(schema), Array.AsReadOnly(tables), committed, null, Array.Empty<Exception>()) { StoragePresence = presence };
        Validate(result); return result;
    }

    /// <summary>Validates the whole closed task-SQL section, including the final frame EOF.</summary>
    public static void ValidateCompleteSnapshotFrames(ProfileTaskSqlSnapshot snapshot,
        IEnumerable<ReadOnlyMemory<byte>> borrowedFrames)
    {
        ArgumentNullException.ThrowIfNull(borrowedFrames); Validate(snapshot);
        if (snapshot.ReadState != ProfileLogicalSqlReadState.Complete || snapshot.TextEncoding is null) throw Invalid();
        IEnumerator<ReadOnlyMemory<byte>>? iterator = null; IncrementalHash? hash = null;
        ProfileLogicalSqlPage? previous = null, page = null; byte[]? capturedFrame = null; Exception? first = null;
        long aggregateBytes = 0, aggregateRows = 0;
        try
        {
            iterator = borrowedFrames.GetEnumerator();
            foreach (var table in snapshot.Tables)
            {
                var observed = table.Observation; long rows = 0, bytes = 0, rawBytes = 0;
                hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                for (long ordinal = 0; ordinal < observed.DeliveredPageCount; ordinal++)
                {
                    if (!iterator.MoveNext()) throw Invalid();
                    var frame = iterator.Current;
                    if (frame.Length > MaximumPageBytes) throw Invalid();
                    bytes = checked(bytes + frame.Length + 4L); aggregateBytes = checked(aggregateBytes + frame.Length + 4L);
                    if (aggregateBytes > MaximumAggregateBytes) throw Invalid();
                    capturedFrame = frame.ToArray(); // The caller's borrowed memory is never zeroed.
                    page = ProfileLogicalSnapshotCodec.DecodePage(capturedFrame, table.PageSchema);
                    if (page.Rows.Count > MaximumRowsPerPage || page.PageOrdinal != ordinal || page.FirstRowOrdinal != rows ||
                        page.TextEncoding != snapshot.TextEncoding ||
                        (previous is not null && ProfileLogicalSnapshotCodec.CompareRows(table.PageSchema, previous.Rows[0], page.Rows[0]) >= 0)) throw Invalid();
                    foreach (var row in page.Rows)
                        foreach (var cell in row.Values)
                            if (cell.Kind is ProfileLogicalSqlCellKind.TextBytes or ProfileLogicalSqlCellKind.Blob)
                            {
                                if (cell.Bytes.Count > MaximumScalarBytes) throw Invalid();
                                rawBytes = checked(rawBytes + cell.Bytes.Count);
                            }
                    rows = checked(rows + page.Rows.Count); aggregateRows = checked(aggregateRows + page.Rows.Count);
                    if (rows > observed.ObservedRowCount || aggregateRows > MaximumRows) throw Invalid();
                    var prefix = new byte[4]; BinaryPrimitives.WriteInt32LittleEndian(prefix, frame.Length);
                    hash.AppendData(prefix); hash.AppendData(capturedFrame);
                    if (previous is not null) { ProfileLogicalSnapshotCodec.RetirePageBuffers(previous); previous = null; }
                    previous = ProfileLogicalSnapshotCodec.CapturePage(table.PageSchema, page.TextEncoding, 0, 0,
                        new[] { (page.Rows[^1].SourceRowId, page.Rows[^1].Values) });
                    ProfileLogicalSnapshotCodec.RetirePageBuffers(page); page = null;
                    CryptographicOperations.ZeroMemory(capturedFrame); capturedFrame = null;
                }
                if (rows != observed.ObservedRowCount || bytes != observed.DeliveredEncodedBytes || rawBytes != observed.ObservedRawBytes ||
                    Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant() != observed.DeliveredPageSequenceSha256) throw Invalid();
                if (previous is not null) { ProfileLogicalSnapshotCodec.RetirePageBuffers(previous); previous = null; }
                hash.Dispose(); hash = null;
            }
            if (iterator.MoveNext()) throw Invalid();
        }
        catch (Exception error) { first = error; }
        finally
        {
            if (capturedFrame is not null) try { CryptographicOperations.ZeroMemory(capturedFrame); } catch (Exception error) { first ??= error; }
            if (page is not null) try { ProfileLogicalSnapshotCodec.RetirePageBuffers(page); } catch (Exception error) { first ??= error; }
            if (previous is not null) try { ProfileLogicalSnapshotCodec.RetirePageBuffers(previous); } catch (Exception error) { first ??= error; }
            if (hash is not null) try { hash.Dispose(); } catch (Exception error) { first ??= error; }
            if (iterator is not null) try { iterator.Dispose(); } catch (Exception error) { first ??= error; }
        }
        if (first is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
    }

    internal static ProfileLogicalSqlColumn[] PageColumns(IReadOnlyList<ProfileTaskSqlColumn> columns) => columns
        .Where(c => c.Hidden != 1).Select(c => new ProfileLogicalSqlColumn(c.Name, PageType(c.DeclaredType), c.PrimaryKeyOrder,
            c.Name is "source_message_id" or "source_account_id" or "source_account_incarnation_id" or "source_message_local_incarnation_token" or LocalTaskReferenceIdentity.RowIncarnationColumn
                ? ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute : ProfileLogicalSqlReferenceKind.None, null)).ToArray();
    private static string PageType(string raw) => raw.ToLowerInvariant() switch
    { "" => "", "text" => "text", "integer" => "integer", "real" => "real", "blob" => "blob", _ => throw Invalid() };

    private static void Validate(ProfileTaskSqlSnapshot value)
    {
        if (!Enum.IsDefined(value.ReadState) || !Enum.IsDefined(value.StoragePresence) || (value.Fault is { } f && !Enum.IsDefined(f)) ||
            (value.TextEncoding is { } e && !Enum.IsDefined(e)) ||
            (value.UserVersion is { } version && (version < int.MinValue || version > int.MaxValue)) ||
            value.Schema.Count > MaximumSchemaObjects || value.Tables.Count > MaximumTables ||
            (value.ReadState == ProfileLogicalSqlReadState.Complete) != value.ActualReadCommitKnown ||
            (value.ReadState == ProfileLogicalSqlReadState.Complete && (value.Fault is not null || value.TextEncoding is null || value.UserVersion is null)) ||
            (value.ReadState != ProfileLogicalSqlReadState.Complete && value.Fault is null && value.ReadState != ProfileLogicalSqlReadState.Unobserved)) throw Invalid();
        if ((value.ReadState == ProfileLogicalSqlReadState.Complete && value.StoragePresence != ProfileTaskSqlStoragePresence.Existing) ||
            (value.StoragePresence == ProfileTaskSqlStoragePresence.Absent &&
                (value.ReadState != ProfileLogicalSqlReadState.Unobserved || value.Fault is not null || value.TextEncoding is not null ||
                 value.UserVersion is not null || value.Schema.Count != 0 || value.Tables.Count != 0)) ||
            (value.ReadState == ProfileLogicalSqlReadState.Unobserved &&
                (value.Fault is not null || value.TextEncoding is not null || value.UserVersion is not null || value.Schema.Count != 0 || value.Tables.Count != 0))) throw Invalid();
        string? previous = null;
        foreach (var s in value.Schema)
        {
            if (s.Name.Length is < 1 or > 128 || s.Table.Length is < 1 or > 128 || s.RootPage < 0 ||
                s.Kind is not ("table" or "index" or "view" or "trigger") || (previous is not null && StringComparer.Ordinal.Compare(previous, s.Name) >= 0)) throw Invalid();
            previous = s.Name;
        }
        previous = null; long rows = 0, encoded = 0;
        if (value.ReadState == ProfileLogicalSqlReadState.Complete &&
            (value.Tables.Count != value.Schema.Count(s => s.Kind == "table") ||
             !value.Tables.Any(t => t.PageSchema.Name == "local_tasks") ||
             !value.Tables.Any(t => t.PageSchema.Name == "local_task_metadata"))) throw Invalid();
        for (var i = 0; i < value.Tables.Count; i++)
        {
            var t = value.Tables[i]; var o = t.Observation;
            if (t.PageSchema.Ordinal != i || !Enum.IsDefined(t.ObservationState) || t.PhysicalKind is not ("table" or "virtual" or "shadow") ||
                !ReferenceEquals(o.Table, t.PageSchema) || t.ObservedColumns.Count is < 1 or > MaximumColumns ||
                !PageColumns(t.ObservedColumns).SequenceEqual(t.PageSchema.Columns) ||
                (previous is not null && StringComparer.Ordinal.Compare(previous, t.PageSchema.Name) >= 0) ||
                o.ObservedRowCount < 0 || o.ObservedRawBytes < 0 || o.DeliveredRowCount < 0 || o.DeliveredRowCount > o.ObservedRowCount ||
                o.DeliveredPageCount < 0 || o.DeliveredPageCount > o.DeliveredRowCount || o.DeliveredEncodedBytes < 0 ||
                o.DirectBlobCarrierCount != 0 || o.SerializedOrInlineCarrierCount != 0 ||
                (o.DeliveredPageSequenceSha256 is { } digest && (digest.Length != 64 || digest.Any(c => !char.IsAsciiHexDigitLower(c)))) ||
                (value.ReadState == ProfileLogicalSqlReadState.Complete &&
                    (t.ObservationState != ProfileTaskSqlTableObservationState.RowsRead ||
                     o.DeliveredRowCount != o.ObservedRowCount || o.DeliveredPageSequenceSha256 is null ||
                     (o.DeliveredRowCount == 0) != (o.DeliveredPageCount == 0)))) throw Invalid();
            if (t.ObservationState == ProfileTaskSqlTableObservationState.SchemaOnly &&
                (o.ObservedRowCount != 0 || o.ObservedRawBytes != 0 || o.DeliveredRowCount != 0 || o.DeliveredPageCount != 0 ||
                 o.DeliveredEncodedBytes != 0 || o.DeliveredPageSequenceSha256 is not null)) throw Invalid();
            if (t.ObservationState == ProfileTaskSqlTableObservationState.RowsRead &&
                (o.DeliveredRowCount != o.ObservedRowCount || o.DeliveredPageSequenceSha256 is null)) throw Invalid();
            var schema = value.Schema.SingleOrDefault(s => s.Kind == "table" && s.Name == t.PageSchema.Name);
            if (schema?.Sql is null) throw Invalid();
            var schemaBytes = Utf8.GetBytes(schema.Sql);
            try { if (Convert.ToHexString(SHA256.HashData(schemaBytes)).ToLowerInvariant() != t.PageSchema.SchemaSha256) throw Invalid(); }
            finally { CryptographicOperations.ZeroMemory(schemaBytes); }
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var c in t.ObservedColumns) if (!names.Add(c.Name) || c.Hidden is < 0 or > 3 || c.PrimaryKeyOrder < 0) throw Invalid();
            rows = checked(rows + o.ObservedRowCount); encoded = checked(encoded + o.DeliveredEncodedBytes); previous = t.PageSchema.Name;
        }
        if (value.ReadState == ProfileLogicalSqlReadState.Complete && (rows > MaximumRows || encoded > MaximumAggregateBytes)) throw Invalid();
    }

    private static int TextSize(string? value) => checked(4 + (value is null ? 0 : Utf8.GetByteCount(value)));
    private static InvalidDataException Invalid() => new("Task SQL metadata is malformed or unsupported.");
    private ref struct Writer(Span<byte> destination)
    {
        private Span<byte> buffer = destination;
        public int Position; public void Raw(ReadOnlySpan<byte> value) { value.CopyTo(buffer[Position..]); Position += value.Length; }
        public void Byte(byte value) => buffer[Position++] = value;
        public void I32(int value) { BinaryPrimitives.WriteInt32LittleEndian(buffer[Position..], value); Position += 4; }
        public void I64(long value) { BinaryPrimitives.WriteInt64LittleEndian(buffer[Position..], value); Position += 8; }
        public void Text(string? value) { if (value is null) { I32(-1); return; } var n = Utf8.GetByteCount(value); I32(n); Position += Utf8.GetBytes(value, buffer[Position..]); }
    }
    private ref struct Reader(ReadOnlySpan<byte> source)
    {
        private ReadOnlySpan<byte> data = source;
        private int position;
        private ReadOnlySpan<byte> Take(int n) { if (n < 0 || n > data.Length - position) throw Invalid(); var result = data.Slice(position, n); position += n; return result; }
        public byte Byte() => Take(1)[0]; public bool Boolean() => Byte() switch { 0 => false, 1 => true, _ => throw Invalid() };
        public int I32() => BinaryPrimitives.ReadInt32LittleEndian(Take(4)); public long I64() => BinaryPrimitives.ReadInt64LittleEndian(Take(8));
        public int Count(int maximum) { var n = I32(); if (n < 0 || n > maximum) throw Invalid(); return n; }
        public string? Text() { var n = I32(); if (n == -1) return null; if (n < 0 || n > MaximumMetadataBytes) throw Invalid(); return Utf8.GetString(Take(n)); }
        public string Required() => Text() ?? throw Invalid();
        public string? TextAfterTwoNumbers(out long first, out long second) { first = I64(); second = I64(); return Text(); }
        public void Expect(ReadOnlySpan<byte> value) { if (!Take(value.Length).SequenceEqual(value)) throw Invalid(); }
        public void End() { if (position != data.Length) throw Invalid(); }
    }
}
