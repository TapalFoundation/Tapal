using System.Buffers.Binary;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using Tapal.Core.Contracts;

namespace Tapal.Core.Domain;

/// <summary>Manual finite MAIL-SQL data framing. Neither decoding nor stream validation issues physical authority.</summary>
public static class ProfileLogicalSnapshotCodec
{
    private static readonly byte[] PageMagic = "TPLP0001"u8.ToArray();
    private static readonly byte[] SectionMagic = "TPLS0001"u8.ToArray();
    private static readonly byte[] HistoricalSectionMagic = "TPLS0002"u8.ToArray();
    private static readonly byte[] ReplyWatchSectionMagic = "TPLS0003"u8.ToArray();
    private static readonly byte[] SpecialFolderPolicySectionMagic = "TPLS0004"u8.ToArray();
    private static readonly byte[] GraphClaimInstancesSectionMagic = "TPLS0005"u8.ToArray();
    private static readonly byte[] CleaningEvidenceSectionMagic = "TPLS0006"u8.ToArray();
    private static readonly byte[] FrozenCleaningSectionMagic = "TPLS0007"u8.ToArray();
    private static readonly UTF8Encoding Utf8 = new(false, true);

    public static ProfileLogicalSqlCell CaptureCell(ProfileLogicalSqlCellKind kind, long numberBits = 0,
        ReadOnlySpan<byte> bytes = default)
    {
        if (!Enum.IsDefined(kind) || bytes.Length > ProfileLogicalSqlLimits.MaximumScalarBytes ||
            (kind is not (ProfileLogicalSqlCellKind.TextBytes or ProfileLogicalSqlCellKind.Blob) && bytes.Length != 0) ||
            ((kind is ProfileLogicalSqlCellKind.Null or ProfileLogicalSqlCellKind.TextBytes or ProfileLogicalSqlCellKind.Blob) && numberBits != 0) ||
            (kind == ProfileLogicalSqlCellKind.Real && double.IsNaN(BitConverter.Int64BitsToDouble(numberBits)))) throw Invalid();
        return new(kind, numberBits, bytes.ToArray());
    }

    public static ProfileLogicalSqlTable CaptureTable(int ordinal, string name, bool rowId,
        ProfileLogicalSqlTableClass classification, string schemaSha, IReadOnlyList<ProfileLogicalSqlColumn> columns, int? sourceCatalog = null)
    {
        if (ordinal < 0 || ordinal >= (sourceCatalog is null ? ProfileLogicalSqlLimits.MaximumTables : ProfileLogicalSqlLimits.MaximumTablesForCatalog(sourceCatalog)) || !Identifier(name) ||
            !Enum.IsDefined(classification) || !Hex(schemaSha, 64) || columns.Count is < 1 or > ProfileLogicalSqlLimits.MaximumColumns) throw Invalid();
        var copy = columns.ToArray(); var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var c in copy)
            if (c is null || !Identifier(c.Name) || !names.Add(c.Name) || c.DeclaredType is not ("" or "integer" or "real" or "text" or "blob") ||
                c.PrimaryKeyOrder < 0 || c.PrimaryKeyOrder > copy.Length || ((int)c.ReferenceKind & ~15) != 0 ||
                (c.ReferencedTable is not null && !Identifier(c.ReferencedTable)) ||
                ((c.ReferenceKind & ProfileLogicalSqlReferenceKind.ForeignRow) == 0) != (c.ReferencedTable is null)) throw Invalid();
        var orders = copy.Where(c => c.PrimaryKeyOrder > 0).Select(c => c.PrimaryKeyOrder).Order().ToArray();
        if ((!rowId && orders.Length == 0) || !orders.SequenceEqual(Enumerable.Range(1, orders.Length))) throw Invalid();
        return new(ordinal, name, rowId, classification, schemaSha, copy);
    }

    public static ProfileLogicalSqlPage CapturePage(ProfileLogicalSqlTable table, ProfileLogicalSqlTextEncoding textEncoding, long pageOrdinal, long firstRow,
        IReadOnlyList<(long? RowId, IReadOnlyList<ProfileLogicalSqlCell> Values)> rows)
    {
        if (!Enum.IsDefined(textEncoding) || table.Classification != ProfileLogicalSqlTableClass.Persisted || pageOrdinal < 0 || firstRow < 0 ||
            rows.Count is < 1 or > ProfileLogicalSqlLimits.MaximumRowsPerPage || firstRow > ProfileLogicalSqlLimits.MaximumRows - rows.Count) throw Invalid();
        long encoded = PageHeaderBytes(table); var result = new ProfileLogicalSqlRow[rows.Count]; var adopted = 0;
        try
        {
            for (var i = 0; i < rows.Count; i++)
            {
                var raw = rows[i];
                if (raw.Values.Count != table.Columns.Count || table.HasSourceRowId != raw.RowId.HasValue) throw Invalid();
                foreach (var cell in raw.Values)
                {
                    if (cell.Kind == ProfileLogicalSqlCellKind.TextBytes) ValidateRawText(textEncoding, cell.Buffer);
                    encoded = checked(encoded + CellBytes(cell));
                }
                if (raw.RowId.HasValue) encoded = checked(encoded + 8);
                if (encoded > ProfileLogicalSqlLimits.MaximumPageBytes) throw Capacity();
            }
            foreach (var raw in rows)
            {
                var cells = new ProfileLogicalSqlCell[raw.Values.Count]; var cellCount = 0;
                try
                {
                    for (; cellCount < cells.Length; cellCount++)
                    {
                        var c = raw.Values[cellCount]; cells[cellCount] = CaptureCell(c.Kind, c.NumberBits, c.Buffer);
                    }
                    result[adopted++] = new(raw.RowId, cells);
                }
                catch { foreach (var c in cells.Take(cellCount)) RetireCell(c); throw; }
            }
            for (var i = 1; i < result.Length; i++) if (CompareRows(table, result[i - 1], result[i]) >= 0) throw Invalid();
            return new(table, textEncoding, pageOrdinal, firstRow, result);
        }
        catch { foreach (var row in result.Take(adopted)) foreach (var c in row.Values) RetireCell(c); throw; }
    }

    public static byte[] EncodePage(ProfileLogicalSqlPage page)
    {
        var size = PageHeaderBytes(page.Table);
        foreach (var row in page.Rows)
        {
            size = checked(size + (row.SourceRowId.HasValue ? 8 : 0));
            foreach (var c in row.Values) size = checked(size + CellBytes(c));
        }
        if (size > ProfileLogicalSqlLimits.MaximumPageBytes) throw Capacity();
        byte[]? bytes = null;
        try
        {
            bytes = new byte[checked((int)size)]; var w = new Writer(bytes);
            w.Raw(PageMagic); w.I32(page.Table.Ordinal); w.Raw(Encoding.ASCII.GetBytes(page.Table.SchemaSha256));
            w.I64(page.PageOrdinal); w.I64(page.FirstRowOrdinal); w.I32(page.Rows.Count);
            w.I32(page.Table.Columns.Count); w.Byte(page.Table.HasSourceRowId ? (byte)1 : (byte)0); w.Byte((byte)page.TextEncoding);
            foreach (var row in page.Rows)
            {
                if (row.SourceRowId is { } id) w.I64(id);
                foreach (var c in row.Values)
                {
                    w.Byte((byte)c.Kind);
                    if (c.Kind is ProfileLogicalSqlCellKind.Integer or ProfileLogicalSqlCellKind.Real) w.I64(c.NumberBits);
                    else if (c.Kind is ProfileLogicalSqlCellKind.TextBytes or ProfileLogicalSqlCellKind.Blob) { w.I32(c.Buffer.Length); w.Raw(c.Buffer); }
                }
            }
            if (w.Position != bytes.Length) throw Invalid(); return bytes;
        }
        catch { if (bytes is not null) CryptographicOperations.ZeroMemory(bytes); throw; }
    }

    public static ProfileLogicalSqlPage DecodePage(ReadOnlySpan<byte> bytes, ProfileLogicalSqlTable exactDataSchema)
    {
        if (bytes.Length > ProfileLogicalSqlLimits.MaximumPageBytes) throw Capacity();
        var r = new Reader(bytes); r.Expect(PageMagic);
        if (r.I32() != exactDataSchema.Ordinal || r.Ascii(64) != exactDataSchema.SchemaSha256) throw Invalid();
        var page = r.I64(); var first = r.I64(); var count = r.I32();
        if (count is < 1 or > ProfileLogicalSqlLimits.MaximumRowsPerPage || r.I32() != exactDataSchema.Columns.Count ||
            r.Byte() != (exactDataSchema.HasSourceRowId ? 1 : 0)) throw Invalid();
        var textEncoding = (ProfileLogicalSqlTextEncoding)r.Byte(); if (!Enum.IsDefined(textEncoding)) throw Invalid();
        var raw = new List<(long?, IReadOnlyList<ProfileLogicalSqlCell>)>(count);
        try
        {
            for (var i = 0; i < count; i++)
            {
                long? rowId = exactDataSchema.HasSourceRowId ? r.I64() : null;
                var cells = new List<ProfileLogicalSqlCell>(exactDataSchema.Columns.Count);
                try
                {
                    for (var j = 0; j < exactDataSchema.Columns.Count; j++)
                    {
                        var kind = (ProfileLogicalSqlCellKind)r.Byte();
                        cells.Add(kind switch
                        {
                            ProfileLogicalSqlCellKind.Null => CaptureCell(kind),
                            ProfileLogicalSqlCellKind.Integer or ProfileLogicalSqlCellKind.Real => CaptureCell(kind, r.I64()),
                            ProfileLogicalSqlCellKind.TextBytes or ProfileLogicalSqlCellKind.Blob => CaptureCell(kind, 0, r.Blob()),
                            _ => throw Invalid()
                        });
                    }
                    raw.Add((rowId, cells));
                }
                catch { foreach (var c in cells) RetireCell(c); throw; }
            }
            r.End(); return CapturePage(exactDataSchema, textEncoding, page, first, raw);
        }
        finally { foreach (var row in raw) foreach (var c in row.Item2) RetireCell(c); }
    }

    public static ProfileLogicalSqlSection CaptureSection(ProfileLogicalSqlReadState state, ProfileLogicalSqlFault? fault,
        int? catalog, string? schemaSha, string? epoch, long? head, ProfileLogicalSqlTextEncoding? textEncoding,
        IReadOnlyList<ProfileLogicalSqlTableObservation> tables)
    {
        if (!Enum.IsDefined(state) || (fault.HasValue && !Enum.IsDefined(fault.Value)) ||
            catalog is not (null or 94 or 95 or 96 or 97 or 98 or 99 or 100 or 101 or 102 or 103 or 104 or 105 or 106 or 107 or 108 or 109 or 110 or 111 or 112 or 113 or 114 or 115 or 116 or 117 or 118 or 119 or MimeCleaningProtectionEvidenceFormat.SourceCatalog or MailCleaningCohortStorageFormat.SourceCatalog or MailSubscriptionCurrentActionsFormat.SourceCatalog or StopRetentionAndVcardOriginFormat.SourceCatalog) || (schemaSha is not null && !Hex(schemaSha, 64)) ||
            (epoch is not null && !Hex(epoch, 32)) || head < 0 || (epoch is null) != (head is null) ||
            (textEncoding is not null && !Enum.IsDefined(textEncoding.Value)) || tables.Count > ProfileLogicalSqlLimits.MaximumTablesForCatalog(catalog)) throw Invalid();
        if (state == ProfileLogicalSqlReadState.Unobserved && (fault is not null || catalog is not null || schemaSha is not null || epoch is not null || textEncoding is not null || tables.Count != 0)) throw Invalid();
        if ((state is ProfileLogicalSqlReadState.Unavailable or ProfileLogicalSqlReadState.Incomplete) && fault is null) throw Invalid();
        if (state == ProfileLogicalSqlReadState.Complete && (fault is not null || catalog is null || schemaSha is null || epoch is null || textEncoding is null || tables.Count == 0)) throw Invalid();
        var copy = tables.ToArray(); long aggregateRows = 0, aggregateBytes = 0, aggregateRawBytes = 0;
        for (var i = 0; i < copy.Length; i++)
        {
            var x = copy[i];
            if (x.Table.Ordinal != i || ((catalog is null or < 98) && i > 0 && string.CompareOrdinal(copy[i - 1].Table.Name, x.Table.Name) >= 0) ||
                x.ObservedRowCount < 0 || x.ObservedRawBytes < 0 || x.DeliveredRowCount < 0 || x.DeliveredRowCount > x.ObservedRowCount ||
                x.DeliveredPageCount < 0 || x.DeliveredPageCount > x.DeliveredRowCount || x.DeliveredEncodedBytes < 0 || x.DirectBlobCarrierCount < 0 || x.SerializedOrInlineCarrierCount < 0 ||
                (x.DeliveredPageSequenceSha256 is not null && !Hex(x.DeliveredPageSequenceSha256, 64))) throw Invalid();
            if (catalog is >= 98)
                ProfileTransferSqlCarrierPolicy.RequireCapturedSectionTable(x.Table, catalog.Value, i, copy.Length,
                    state == ProfileLogicalSqlReadState.Complete);
            if (x.Table.Classification == ProfileLogicalSqlTableClass.DerivedCountOnly)
            {
                if (x.ObservedRawBytes != 0 || x.DeliveredRowCount != 0 || x.DeliveredPageCount != 0 || x.DeliveredEncodedBytes != 0 ||
                    x.DeliveredPageSequenceSha256 is not null || x.DirectBlobCarrierCount != 0 || x.SerializedOrInlineCarrierCount != 0) throw Invalid();
            }
            else
            {
                aggregateRows = checked(aggregateRows + x.ObservedRowCount); aggregateBytes = checked(aggregateBytes + x.DeliveredEncodedBytes);
                aggregateRawBytes = checked(aggregateRawBytes + x.ObservedRawBytes);
                if (aggregateBytes > ProfileLogicalSqlLimits.MaximumAggregateBytes ||
                    (state == ProfileLogicalSqlReadState.Complete && (x.ObservedRowCount > ProfileLogicalSqlLimits.MaximumRows ||
                    aggregateRows > ProfileLogicalSqlLimits.MaximumRows || aggregateRawBytes > ProfileLogicalSqlLimits.MaximumAggregateBytes))) throw Capacity();
                if (state == ProfileLogicalSqlReadState.Complete && (x.DeliveredRowCount != x.ObservedRowCount || x.DeliveredPageSequenceSha256 is null ||
                    (x.DeliveredRowCount == 0) != (x.DeliveredPageCount == 0))) throw Invalid();
            }
        }
        return new(state, fault, catalog, schemaSha, epoch, head, textEncoding, copy);
    }

    public static byte[] EncodeSection(ProfileLogicalSqlSection section)
    {
        using var output = new MemoryStream(); using var writer = new BinaryWriter(output, Utf8, leaveOpen: true);
        if (StopRetentionAndVcardOriginFormat.IsSourceCatalog(section.ObservedCatalogCount)) writer.Write("TPLS0009"u8);
        else if (MailSubscriptionCurrentActionsFormat.IsSourceCatalog(section.ObservedCatalogCount)) writer.Write("TPLS0008"u8);
        else writer.Write(MailCleaningCohortStorageFormat.IsSourceCatalog(section.ObservedCatalogCount) ? FrozenCleaningSectionMagic : MimeCleaningProtectionEvidenceFormat.IsSourceCatalog(section.ObservedCatalogCount) ? CleaningEvidenceSectionMagic : ProfileTransferSqlCarrierPolicy.UsesSqlArchiveSchema6(section.ObservedCatalogCount) ? GraphClaimInstancesSectionMagic : section.ObservedCatalogCount == ProfileTransferSqlCarrierPolicy.SpecialFolderPolicySourceCatalog ? SpecialFolderPolicySectionMagic : section.ObservedCatalogCount == ProfileTransferSqlCarrierPolicy.ReplyWatchSourceCatalog ? ReplyWatchSectionMagic : section.ObservedCatalogCount == ProfileTransferSqlCarrierPolicy.HistoricalHeadersSourceCatalog ? HistoricalSectionMagic : SectionMagic); writer.Write((byte)section.ReadState); writer.Write(section.Fault is null ? (byte)255 : (byte)section.Fault.Value);
        writer.Write(section.ObservedCatalogCount ?? 0); WriteText(writer, section.ObservedSchemaSha256);
        WriteText(writer, section.ObservedDatabaseEpoch); writer.Write(section.ObservedJournalHeadRevision ?? -1);
        writer.Write(section.ObservedTextEncoding is null ? (byte)255 : (byte)section.ObservedTextEncoding.Value);
        writer.Write(section.Tables.Count);
        foreach (var x in section.Tables)
        {
            var t = x.Table; writer.Write(t.Ordinal); WriteText(writer, t.Name); writer.Write(t.HasSourceRowId); writer.Write((byte)t.Classification);
            WriteText(writer, t.SchemaSha256); writer.Write(t.Columns.Count);
            foreach (var c in t.Columns)
            { WriteText(writer, c.Name); WriteText(writer, c.DeclaredType); writer.Write(c.PrimaryKeyOrder); writer.Write((byte)c.ReferenceKind); WriteText(writer, c.ReferencedTable); }
            writer.Write(x.ObservedRowCount); writer.Write(x.ObservedRawBytes); writer.Write(x.DeliveredRowCount); writer.Write(x.DeliveredPageCount);
            writer.Write(x.DeliveredEncodedBytes); WriteText(writer, x.DeliveredPageSequenceSha256); writer.Write(x.DirectBlobCarrierCount); writer.Write(x.SerializedOrInlineCarrierCount);
            if (output.Length > ProfileLogicalSqlLimits.MaximumSectionBytes) throw Capacity();
        }
        writer.Flush(); if (output.Length > ProfileLogicalSqlLimits.MaximumSectionBytes) throw Capacity(); return output.ToArray();
    }

    public static ProfileLogicalSqlSection DecodeSection(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length > ProfileLogicalSqlLimits.MaximumSectionBytes) throw Capacity();
        var r = new Reader(bytes); var sectionSchema = r.SectionHeader(); var state = (ProfileLogicalSqlReadState)r.Byte(); var faultByte = r.Byte();
        ProfileLogicalSqlFault? fault = faultByte == 255 ? null : (ProfileLogicalSqlFault)faultByte;
        var catalogNumber = r.I32(); int? catalog = catalogNumber == 0 ? null : catalogNumber;
        if (sectionSchema != (StopRetentionAndVcardOriginFormat.IsSourceCatalog(catalog) ? StopRetentionAndVcardOriginFormat.LogicalSection : MailSubscriptionCurrentActionsFormat.IsSourceCatalog(catalog) ? MailSubscriptionCurrentActionsFormat.LogicalSection : MailCleaningCohortStorageFormat.IsSourceCatalog(catalog) ? MailCleaningCohortStorageFormat.LogicalSection : MimeCleaningProtectionEvidenceFormat.IsSourceCatalog(catalog) ? MimeCleaningProtectionEvidenceFormat.LogicalSection : ProfileTransferSqlCarrierPolicy.UsesSqlArchiveSchema6(catalog) ? 5 :
            catalog == ProfileTransferSqlCarrierPolicy.SpecialFolderPolicySourceCatalog ? 4 :
            catalog == ProfileTransferSqlCarrierPolicy.ReplyWatchSourceCatalog ? 3 :
            catalog == ProfileTransferSqlCarrierPolicy.HistoricalHeadersSourceCatalog ? 2 : 1)) throw Invalid();
        var schemaSha = r.Text(); var epoch = r.Text(); var headNumber = r.I64(); long? head = headNumber == -1 ? null : headNumber;
        var encodingByte = r.Byte(); ProfileLogicalSqlTextEncoding? encoding = encodingByte == 255 ? null : (ProfileLogicalSqlTextEncoding)encodingByte;
        var count = r.Count(ProfileLogicalSqlLimits.MaximumTablesForCatalog(catalog)); var tables = new ProfileLogicalSqlTableObservation[count];
        for (var i = 0; i < count; i++)
        {
            var ordinal = r.I32(); var name = r.Text() ?? throw Invalid(); var rowIdByte = r.Byte(); if (rowIdByte > 1) throw Invalid();
            var kind = (ProfileLogicalSqlTableClass)r.Byte(); var sha = r.Text() ?? throw Invalid(); var columnCount = r.Count(ProfileLogicalSqlLimits.MaximumColumns);
            var columns = new ProfileLogicalSqlColumn[columnCount];
            for (var j = 0; j < columns.Length; j++)
                columns[j] = new(r.Text() ?? throw Invalid(), r.Text() ?? throw Invalid(), r.I32(), (ProfileLogicalSqlReferenceKind)r.Byte(), r.Text());
            var table = CaptureTable(ordinal, name, rowIdByte == 1, kind, sha, columns, catalog);
            tables[i] = new(table, r.I64(), r.I64(), r.I64(), r.I64(), r.I64(), r.Text(), r.I64(), r.I64());
        }
        r.End(); return CaptureSection(state, fault, catalog, schemaSha, epoch, head, encoding, tables);
    }

    /// <summary>Validates all finite frames against closed MAIL-SQL metadata. Parse success conveys no physical rights.</summary>
    public static void ValidateCompleteSectionFrames(ProfileLogicalSqlSection section, IEnumerable<ReadOnlyMemory<byte>> borrowedFrames)
    {
        ArgumentNullException.ThrowIfNull(borrowedFrames);
        if (section.ReadState != ProfileLogicalSqlReadState.Complete || section.ObservedTextEncoding is null) throw Invalid();
        IEnumerator<ReadOnlyMemory<byte>>? iterator = null; IncrementalHash? hash = null;
        ProfileLogicalSqlPage? previous = null, page = null; byte[]? capturedFrame = null; Exception? first = null;
        long aggregate = 0;
        try
        {
            iterator = borrowedFrames.GetEnumerator();
            foreach (var observed in section.Tables)
            {
                if (observed.Table.Classification == ProfileLogicalSqlTableClass.DerivedCountOnly) continue;
                hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                long rows = 0, bytes = 0, rawBytes = 0, direct = 0, carriers = 0;
                for (long ordinal = 0; ordinal < observed.DeliveredPageCount; ordinal++)
                {
                    if (!iterator.MoveNext()) throw Invalid();
                    var frame = iterator.Current;
                    if (frame.Length > ProfileLogicalSqlLimits.MaximumPageBytes) throw Capacity();
                    bytes = checked(bytes + frame.Length + 4L); aggregate = checked(aggregate + frame.Length + 4L);
                    if (aggregate > ProfileLogicalSqlLimits.MaximumAggregateBytes) throw Capacity();
                    capturedFrame = frame.ToArray(); // Owned canonical snapshot; borrowed input is never zeroed.
                    page = DecodePage(capturedFrame, observed.Table);
                    if (page.PageOrdinal != ordinal || page.FirstRowOrdinal != rows || page.TextEncoding != section.ObservedTextEncoding ||
                        (previous is not null && CompareRows(observed.Table, previous.Rows[0], page.Rows[0]) >= 0)) throw Invalid();
                    foreach (var row in page.Rows)
                        for (var c = 0; c < row.Values.Count; c++)
                        {
                            var cell = row.Values[c];
                            if (cell.Kind is ProfileLogicalSqlCellKind.TextBytes or ProfileLogicalSqlCellKind.Blob) rawBytes = checked(rawBytes + cell.Buffer.Length);
                            if (cell.Kind == ProfileLogicalSqlCellKind.Null) continue;
                            if (observed.Table.Columns[c].ReferenceKind.HasFlag(ProfileLogicalSqlReferenceKind.DirectBlobKey)) direct++;
                            if (observed.Table.Columns[c].ReferenceKind.HasFlag(ProfileLogicalSqlReferenceKind.SerializedOrInlineCarrier)) carriers++;
                        }
                    rows = checked(rows + page.Rows.Count);
                    if (rows > ProfileLogicalSqlLimits.MaximumRows || rows > observed.ObservedRowCount) throw Capacity();
                    var length = new byte[4]; BinaryPrimitives.WriteInt32LittleEndian(length, frame.Length);
                    hash.AppendData(length); hash.AppendData(capturedFrame);
                    if (previous is not null) { RetirePageBuffers(previous); previous = null; }
                    previous = CapturePage(observed.Table, page.TextEncoding, 0, 0,
                        new[] { (page.Rows[^1].SourceRowId, page.Rows[^1].Values) });
                    RetirePageBuffers(page); page = null;
                    CryptographicOperations.ZeroMemory(capturedFrame); capturedFrame = null;
                }
                if (rows != observed.ObservedRowCount || bytes != observed.DeliveredEncodedBytes || rawBytes != observed.ObservedRawBytes ||
                    direct != observed.DirectBlobCarrierCount || carriers != observed.SerializedOrInlineCarrierCount ||
                    Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant() != observed.DeliveredPageSequenceSha256) throw Invalid();
                if (previous is not null) { RetirePageBuffers(previous); previous = null; }
                hash.Dispose(); hash = null;
            }
            if (iterator.MoveNext()) throw Invalid(); // Whole section EOF; no prefix acceptance.
        }
        catch (Exception error) { first = error; }
        finally
        {
            if (capturedFrame is not null) try { CryptographicOperations.ZeroMemory(capturedFrame); } catch (Exception error) { first ??= error; }
            if (page is not null) try { RetirePageBuffers(page); } catch (Exception error) { first ??= error; }
            if (previous is not null) try { RetirePageBuffers(previous); } catch (Exception error) { first ??= error; }
            if (hash is not null) try { hash.Dispose(); } catch (Exception error) { first ??= error; }
            if (iterator is not null) try { iterator.Dispose(); } catch (Exception error) { first ??= error; }
        }
        if (first is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
    }

    public static long EncodedPageHeaderBytes(ProfileLogicalSqlTable table) => PageHeaderBytes(table);
    public static long EncodedCellBytes(ProfileLogicalSqlCell cell) => CellBytes(cell);
    public static int CompareRows(ProfileLogicalSqlTable table, ProfileLogicalSqlRow a, ProfileLogicalSqlRow b)
    {
        if (table.HasSourceRowId) return a.SourceRowId!.Value.CompareTo(b.SourceRowId!.Value);
        foreach (var column in table.Columns.Select((c, i) => (c, i)).Where(x => x.c.PrimaryKeyOrder > 0).OrderBy(x => x.c.PrimaryKeyOrder))
        { var comparison = CompareCells(a.Values[column.i], b.Values[column.i]); if (comparison != 0) return comparison; }
        return 0;
    }
    public static void RetireCell(ProfileLogicalSqlCell cell) => CryptographicOperations.ZeroMemory(cell.Buffer);
    public static void RetirePageBuffers(ProfileLogicalSqlPage page)
    { for (var r = 0; r < page.Rows.Count; r++) for (var c = 0; c < page.Rows[r].Values.Count; c++) RetireCell(page.Rows[r].Values[c]); }
    private static long PageHeaderBytes(ProfileLogicalSqlTable table) => 8 + 4 + 64 + 8 + 8 + 4 + 4 + 1 + 1;
    public static void ValidateRawText(ProfileLogicalSqlTextEncoding encoding, ReadOnlySpan<byte> bytes)
    {
        Encoding decoder = encoding switch
        {
            ProfileLogicalSqlTextEncoding.Utf8 => Utf8,
            ProfileLogicalSqlTextEncoding.Utf16LittleEndian => new UnicodeEncoding(false, false, true),
            ProfileLogicalSqlTextEncoding.Utf16BigEndian => new UnicodeEncoding(true, false, true),
            _ => throw Invalid()
        };
        decoder.GetCharCount(bytes); // Strict validation without normalization or plaintext string materialization.
    }
    private static long CellBytes(ProfileLogicalSqlCell c) => c.Kind switch
    { ProfileLogicalSqlCellKind.Null => 1, ProfileLogicalSqlCellKind.Integer or ProfileLogicalSqlCellKind.Real => 9,
      ProfileLogicalSqlCellKind.TextBytes or ProfileLogicalSqlCellKind.Blob => checked(5L + c.Buffer.Length), _ => throw Invalid() };
    private static int CompareCells(ProfileLogicalSqlCell a, ProfileLogicalSqlCell b)
    {
        int Rank(ProfileLogicalSqlCellKind k) => k switch { ProfileLogicalSqlCellKind.Null => 0,
            ProfileLogicalSqlCellKind.Integer or ProfileLogicalSqlCellKind.Real => 1, ProfileLogicalSqlCellKind.TextBytes => 2, ProfileLogicalSqlCellKind.Blob => 3, _ => throw Invalid() };
        var rank = Rank(a.Kind).CompareTo(Rank(b.Kind)); if (rank != 0) return rank;
        if (a.Kind == ProfileLogicalSqlCellKind.Null) return 0;
        if (a.Kind is ProfileLogicalSqlCellKind.TextBytes or ProfileLogicalSqlCellKind.Blob) return a.Buffer.AsSpan().SequenceCompareTo(b.Buffer);
        if (a.Kind == ProfileLogicalSqlCellKind.Real && double.IsInfinity(BitConverter.Int64BitsToDouble(a.NumberBits)))
            return BitConverter.Int64BitsToDouble(a.NumberBits).CompareTo(b.Kind == ProfileLogicalSqlCellKind.Real ? BitConverter.Int64BitsToDouble(b.NumberBits) : (double)b.NumberBits);
        if (b.Kind == ProfileLogicalSqlCellKind.Real && double.IsInfinity(BitConverter.Int64BitsToDouble(b.NumberBits))) return -CompareCells(b, a);
        return ExactNumber(a).CompareTo(ExactNumber(b));
    }
    private static BigInteger ExactNumber(ProfileLogicalSqlCell c)
    {
        if (c.Kind == ProfileLogicalSqlCellKind.Integer) return new BigInteger(c.NumberBits) << 1074;
        var bits = unchecked((ulong)c.NumberBits); var exponent = (int)((bits >> 52) & 2047); var mantissa = bits & 0x000fffffffffffffUL;
        var value = exponent == 0 ? new BigInteger(mantissa) : new BigInteger(mantissa | (1UL << 52)) << (exponent - 1);
        return (bits >> 63) == 0 ? value : -value;
    }
    private static bool Identifier(string s) => s.Length is > 0 and <= 128 && s.All(c => char.IsAsciiLetterOrDigit(c) || c == '_') && (char.IsAsciiLetter(s[0]) || s[0] == '_');
    private static bool Hex(string s, int length) => s.Length == length && s.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
    private static void WriteText(BinaryWriter writer, string? text)
    { if (text is null) { writer.Write(-1); return; } var bytes = Utf8.GetBytes(text); if (bytes.Length > 128) throw Invalid(); writer.Write(bytes.Length); writer.Write(bytes); }
    private static InvalidDataException Invalid() => new("The closed mail SQL data frame is invalid.");
    private static InvalidDataException Capacity() => new("The mail SQL data frame exceeds its finite capacity.");
    private ref struct Writer(Span<byte> bytes)
    {
        private Span<byte> data = bytes; public int Position;
        public void Raw(ReadOnlySpan<byte> value) { value.CopyTo(data[Position..]); Position += value.Length; }
        public void Byte(byte value) => data[Position++] = value;
        public void I32(int value) { BinaryPrimitives.WriteInt32LittleEndian(data[Position..], value); Position += 4; }
        public void I64(long value) { BinaryPrimitives.WriteInt64LittleEndian(data[Position..], value); Position += 8; }
    }
    private ref struct Reader(ReadOnlySpan<byte> bytes)
    {
        private ReadOnlySpan<byte> data = bytes; private int position;
        private ReadOnlySpan<byte> Take(int count) { if (count < 0 || count > data.Length - position) throw Invalid(); var value = data.Slice(position, count); position += count; return value; }
        public byte Byte() => Take(1)[0]; public int I32() => BinaryPrimitives.ReadInt32LittleEndian(Take(4)); public long I64() => BinaryPrimitives.ReadInt64LittleEndian(Take(8));
        public int Count(int max) { var n = I32(); if (n < 0 || n > max) throw Invalid(); return n; }
        public ReadOnlySpan<byte> Blob() { var n = Count(ProfileLogicalSqlLimits.MaximumScalarBytes); return Take(n); }
        public string Ascii(int count) { var b = Take(count); if (b.IndexOfAnyExceptInRange((byte)32, (byte)126) >= 0) throw Invalid(); return Encoding.ASCII.GetString(b); }
        public string? Text() { var n = I32(); if (n == -1) return null; if (n < 0 || n > 128) throw Invalid(); return Utf8.GetString(Take(n)); }
        public int SectionHeader()
        { var magic = Take(8); return magic.SequenceEqual("TPLS0009"u8) ? StopRetentionAndVcardOriginFormat.LogicalSection : magic.SequenceEqual("TPLS0008"u8) ? MailSubscriptionCurrentActionsFormat.LogicalSection : magic.SequenceEqual(FrozenCleaningSectionMagic) ? MailCleaningCohortStorageFormat.LogicalSection : magic.SequenceEqual(CleaningEvidenceSectionMagic) ? MimeCleaningProtectionEvidenceFormat.LogicalSection : magic.SequenceEqual(GraphClaimInstancesSectionMagic) ? 5 : magic.SequenceEqual(SpecialFolderPolicySectionMagic) ? 4 : magic.SequenceEqual(ReplyWatchSectionMagic) ? 3 : magic.SequenceEqual(HistoricalSectionMagic) ? 2 : magic.SequenceEqual(SectionMagic) ? 1 : throw Invalid(); }
        public void Expect(ReadOnlySpan<byte> value) { if (!Take(value.Length).SequenceEqual(value)) throw Invalid(); }
        public void End() { if (position != data.Length) throw Invalid(); }
    }
}
