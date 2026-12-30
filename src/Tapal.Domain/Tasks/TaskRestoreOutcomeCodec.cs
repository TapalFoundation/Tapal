using System.Globalization;
using System.Text;
using Tapal.Core.Contracts;

namespace Tapal.Core.Domain;

// Local inert grammar only. Native crypto and every file/key/SQL owner remain
// in the original Data/UI caller; these values never issue effect authority.
public static class TaskRestoreOutcomeCodec
{
    public const int HeaderMaximumBytes = 16 * 1024;
    public const int MaximumMapRecordBytes = 8 * 1024;
    public const int MaximumRows = (int.MaxValue - HeaderMaximumBytes) / MaximumMapRecordBytes;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    public static int MaximumPlaintext(SupportedRestoreTaskOutcomeRole role, long rows) =>
        role == SupportedRestoreTaskOutcomeRole.Precommit ?
            checked(HeaderMaximumBytes + checked((int)rows) * MaximumMapRecordBytes) : HeaderMaximumBytes;
    private static string Magic(SupportedRestoreTaskOutcomeRole role, bool lists = false, bool extendedManifest = false) => (role switch
    { SupportedRestoreTaskOutcomeRole.Intent => "TPTI1", SupportedRestoreTaskOutcomeRole.Precommit => "TPTP1",
        SupportedRestoreTaskOutcomeRole.Acknowledgement => "TPTA1", _ => throw Invalid() })[..4] + (extendedManifest ? lists ? "4" : "3" : lists ? "2" : "1");
    private static InvalidDataException Invalid() => new("The local Task outcome is malformed or unsupported.");
    private static bool Hex(string value, int length) => value.Length == length &&
        value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
    private static void Need(bool value) { if (!value) throw Invalid(); }
    private static void WriteText(BinaryWriter writer, string value, int maximum)
    {
        Need(!value.Contains('\0') && Utf8.GetByteCount(value) <= maximum);
        var bytes = Utf8.GetBytes(value);
        try { writer.Write(bytes.Length); writer.Write(bytes); }
        finally { Array.Clear(bytes); }
    }
    private static string ReadText(BinaryReader reader, int maximum)
    {
        var count = reader.ReadInt32(); Need(count >= 0 && count <= maximum && count <= reader.BaseStream.Length - reader.BaseStream.Position);
        var bytes = reader.ReadBytes(count);
        try { var text = Utf8.GetString(bytes); Need(bytes.Length == count && !text.Contains('\0')); return text; }
        finally { Array.Clear(bytes); }
    }
    public static void ValidateBinding(SupportedRestoreTaskOutcomeBinding binding, int maximumRows = MaximumRows)
    {
        Need(Hex(binding.InstallationId, 32) && Hex(binding.ProfileId, 64) && Hex(binding.CreationAttemptId, 32) &&
            Hex(binding.TargetEpoch, 32) && Hex(binding.MainAttemptId, 32) && Hex(binding.FenceSha256, 64) &&
            Hex(binding.SourceEpoch, 32) && binding.SourceEpoch != binding.TargetEpoch && Hex(binding.ManifestSha256, 64) &&
            binding.ManifestItems is >= 1 and <= ProfileTransferEnvelopeLimits.MaximumItems && binding.ExpectedMappings >= 0 &&
            binding.QuarantineItems >= 1 && binding.QuarantineItems <= binding.ManifestItems);
        var carrier = binding.Carrier;
        Need(carrier.ManifestOrdinal >= 0 && carrier.ManifestOrdinal < binding.ManifestItems && carrier.SourceId < 256 &&
            carrier.RowsGroup != 0 && carrier.MetadataGroup != 0 && carrier.RowsGroup != carrier.MetadataGroup &&
            Hex(carrier.ItemId, 64) && Hex(carrier.PlaintextSha256, 64) &&
            carrier.TaskRows >= 0 && carrier.ListRows >= 0 && carrier.ContentRows > 0 &&
            carrier.ContentRows <= Math.Min(maximumRows, MaximumRows) &&
            carrier.ReceiverBytes == TaskRestoreProjection.ReceiverCharge(carrier.TaskRows, carrier.ListRows));
    }
    public static byte[] Encode(SupportedRestoreTaskOutcomeRecord record)
    {
        ValidateBinding(record.Binding); Validate(record);
        var capacity = MaximumPlaintext(record.Role, record.Binding.Carrier.ContentRows);
        var backing = new byte[capacity];
        try
        {
            using var stream = new MemoryStream(backing, 0, backing.Length, true, true); stream.SetLength(0);
            using var writer = new BinaryWriter(stream, Utf8, true);
            var lists = record.Binding.Carrier.ListRows > 0;
            writer.Write(Encoding.ASCII.GetBytes(Magic(record.Role, lists, record.Binding.ManifestItems > 129)));
            var b = record.Binding;
            foreach (var value in new[] { b.InstallationId, b.ProfileId, b.CreationAttemptId, b.TargetEpoch,
                b.MainAttemptId, b.FenceSha256, b.SourceEpoch, b.ManifestSha256 }) WriteText(writer, value, 64);
            writer.Write(b.ManifestItems); writer.Write(b.ExpectedMappings); writer.Write(b.QuarantineItems);
            var c = b.Carrier; writer.Write(c.ManifestOrdinal); writer.Write(c.SourceId); writer.Write(c.RowsGroup);
            writer.Write(c.MetadataGroup); WriteText(writer, c.ItemId, 64); WriteText(writer, c.PlaintextSha256, 64); writer.Write(c.TaskRows); if (lists) writer.Write(c.ListRows);
            WriteText(writer, record.TaskNamespace, 32); writer.Write(record.BaselineCounter); writer.Write(record.FinalCounter);
            writer.Write(record.PrecommitSha256 is not null); if (record.PrecommitSha256 is { } precommit) WriteText(writer, precommit, 64);
            writer.Write(record.Maps.Count);
            foreach (var map in record.Maps)
            {
                var row = map.Correspondence; writer.Write(row.SourcePage); writer.Write(row.SourceRow);
                writer.Write(row.SourceRowId.HasValue); if (row.SourceRowId is { } rowId) writer.Write(rowId);
                WriteText(writer, row.OriginalId, 4000); WriteText(writer, row.Target.TaskStoreIncarnationId, 32);
                WriteText(writer, row.Target.TaskId, 1000); writer.Write(row.Target.Incarnation);
                writer.Write((byte)row.SourceLifetime); WriteText(writer, map.PhysicalContentSha256, 64);
            }
            if (lists)
            {
                writer.Write(record.ListMaps.Count);
                foreach (var map in record.ListMaps)
                {
                    var row = map.Correspondence; writer.Write(row.SourcePage); writer.Write(row.SourceRow);
                    writer.Write(row.SourceRowId.HasValue); if (row.SourceRowId is { } rowId) writer.Write(rowId);
                    WriteText(writer, row.OriginalId, 168); WriteText(writer, row.TargetId, 168);
                    WriteText(writer, row.TargetStoreIncarnationId, 32); writer.Write(row.TargetRevision);
                    WriteText(writer, map.PhysicalContentSha256, 64);
                }
            }
            writer.Flush(); Need(stream.Length <= capacity); return stream.ToArray();
        }
        finally { Array.Clear(backing); }
    }
    public static SupportedRestoreTaskOutcomeRecord Decode(byte[] bytes, SupportedRestoreTaskOutcomeRole role, int maximumRows)
    {
        Need(maximumRows > 0 && maximumRows <= MaximumRows && bytes.Length >= 5 && bytes.Length <= MaximumPlaintext(role, maximumRows));
        using var stream = new MemoryStream(bytes, false); using var reader = new BinaryReader(stream, Utf8, true);
        var magic = Encoding.ASCII.GetString(reader.ReadBytes(5));
        var extendedManifest = magic == Magic(role, false, true) || magic == Magic(role, true, true);
        var lists = magic == Magic(role, true) || magic == Magic(role, true, true);
        Need(lists || magic == Magic(role) || magic == Magic(role, false, true));
        var ids = new string[8]; for (var i = 0; i < ids.Length; i++) ids[i] = ReadText(reader, 64);
        var items = reader.ReadInt32(); var mappings = reader.ReadInt64(); var q = reader.ReadInt32();
        // Old1/2 grammar retains its129-item ceiling;3/4 explicitly carries
        // a larger authenticated manifest without changing any field layout.
        Need(extendedManifest ? items > 129 && items <= ProfileTransferEnvelopeLimits.MaximumItems : items is >= 1 and <= 129);
        var ordinal = reader.ReadInt32(); var source = reader.ReadUInt16(); var rowsGroup = reader.ReadUInt32(); var metadataGroup = reader.ReadUInt32();
        var item = ReadText(reader, 64); var sha = ReadText(reader, 64); var count = reader.ReadInt64();
        var listCount = lists ? reader.ReadInt64() : 0;
        Need(count >= 0 && listCount >= 0 && (!lists || listCount > 0) && checked(count + listCount) is > 0 && checked(count + listCount) <= maximumRows);
        var carrier = new SupportedRestoreTaskCarrier(ordinal, source, rowsGroup, metadataGroup, item, sha, count,
            TaskRestoreProjection.ReceiverCharge(count, listCount)) { ListRows = listCount };
        var binding = new SupportedRestoreTaskOutcomeBinding(ids[0], ids[1], ids[2], ids[3], ids[4], ids[5], ids[6], ids[7], items, mappings, q, carrier);
        ValidateBinding(binding, maximumRows);
        var ns = ReadText(reader, 32); var baseline = reader.ReadInt64(); var final = reader.ReadInt64();
        var hasHash = ReadBoolean(reader); var hash = hasHash ? ReadText(reader, 64) : null;
        var mapCount = reader.ReadInt32();
        Need(mapCount == (role == SupportedRestoreTaskOutcomeRole.Precommit ? count : 0) &&
            bytes.Length <= MaximumPlaintext(role, carrier.ContentRows));
        var maps = new SupportedRestoreTaskOutcomeMap[mapCount];
        for (var i = 0; i < mapCount; i++)
        {
            var page = reader.ReadInt64(); var row = reader.ReadInt64(); var hasId = ReadBoolean(reader);
            long? rowId = hasId ? reader.ReadInt64() : null;
            var original = ReadText(reader, 4000); var targetNs = ReadText(reader, 32); var targetId = ReadText(reader, 1000);
            var incarnation = reader.ReadInt64(); var lifetime = reader.ReadByte(); Need(lifetime == 0);
            maps[i] = new(new(page, row, rowId, original, new(targetNs, targetId, incarnation), SupportedRestoreTaskSourceLifetime.Unavailable), ReadText(reader, 64));
        }
        var listMapCount = lists ? reader.ReadInt32() : 0;
        Need(listMapCount == (role == SupportedRestoreTaskOutcomeRole.Precommit ? listCount : 0));
        var listMaps = new SupportedRestoreTaskListOutcomeMap[listMapCount];
        for (var i = 0; i < listMaps.Length; i++)
        {
            var page = reader.ReadInt64(); var row = reader.ReadInt64(); var hasId = ReadBoolean(reader);
            long? rowId = hasId ? reader.ReadInt64() : null;
            var original = ReadText(reader, 168); var targetId = ReadText(reader, 168); var targetNs = ReadText(reader, 32);
            var revision = reader.ReadInt64();
            listMaps[i] = new(new(page, row, rowId, original, targetId, targetNs, revision), ReadText(reader, 64));
        }
        Need(stream.Position == stream.Length);
        var result = new SupportedRestoreTaskOutcomeRecord(role, binding, ns, baseline, final, Array.AsReadOnly(maps), hash)
            { ListMaps = Array.AsReadOnly(listMaps) };
        Validate(result); return result;
    }
    private static bool ReadBoolean(BinaryReader reader)
    { var value = reader.ReadByte(); Need(value is 0 or 1); return value == 1; }
    public static void Validate(SupportedRestoreTaskOutcomeRecord record)
    {
        ValidateBinding(record.Binding);
        Need(LocalTaskReferenceIdentity.IsNamespace(record.TaskNamespace) && record.BaselineCounter == 0 &&
            record.FinalCounter == (record.Role == SupportedRestoreTaskOutcomeRole.Intent ? 0 : record.Binding.Carrier.TaskRows));
        Need(record.Maps.Count == (record.Role == SupportedRestoreTaskOutcomeRole.Precommit ? record.Binding.Carrier.TaskRows : 0) &&
            record.ListMaps.Count == (record.Role == SupportedRestoreTaskOutcomeRole.Precommit ? record.Binding.Carrier.ListRows : 0));
        Need(record.Role == SupportedRestoreTaskOutcomeRole.Acknowledgement ? record.PrecommitSha256 is { } h && Hex(h, 64) : record.PrecommitSha256 is null);
        Need(record.Role is SupportedRestoreTaskOutcomeRole.Intent or SupportedRestoreTaskOutcomeRole.Precommit or
            SupportedRestoreTaskOutcomeRole.Acknowledgement);
        long previousPage = -1, previousRowId = 0; var pageRows = 0;
        bool? hasRowId = null;
        var freshIds = new HashSet<string>(record.Maps.Count, StringComparer.Ordinal);
        for (var i = 0; i < record.Maps.Count; i++)
        {
            var m = record.Maps[i]; var r = m.Correspondence;
            ValidateSourcePosition(r.SourcePage, r.SourceRow, r.SourceRowId, i,
                ref previousPage, ref previousRowId, ref pageRows, ref hasRowId);
            Need(freshIds.Add(r.Target.TaskId) && r.SourceRow == i && r.SourceLifetime == SupportedRestoreTaskSourceLifetime.Unavailable &&
                r.OriginalId.Length is > 0 and <= 1000 && Utf8.GetByteCount(r.OriginalId) <= 4000 && !r.OriginalId.Contains('\0') &&
                r.Target.TaskStoreIncarnationId == record.TaskNamespace && r.Target.Incarnation == i + 1 &&
                r.Target.TaskId.Length == 37 && r.Target.TaskId.StartsWith("task-", StringComparison.Ordinal) && Hex(r.Target.TaskId[5..], 32) &&
                Hex(m.PhysicalContentSha256, 64));
        }
        previousPage = -1; previousRowId = 0; pageRows = 0; hasRowId = null;
        freshIds.Clear(); var originalIds = new HashSet<string>(record.ListMaps.Count, StringComparer.Ordinal);
        for (var i = 0; i < record.ListMaps.Count; i++)
        {
            var m = record.ListMaps[i]; var r = m.Correspondence;
            ValidateSourcePosition(r.SourcePage, r.SourceRow, r.SourceRowId, i,
                ref previousPage, ref previousRowId, ref pageRows, ref hasRowId);
            Need(LocalTaskListPolicy.IsId(r.OriginalId) && originalIds.Add(r.OriginalId) &&
                LocalTaskListPolicy.IsId(r.TargetId) && freshIds.Add(r.TargetId) &&
                r.TargetStoreIncarnationId == record.TaskNamespace && r.TargetRevision == 1 && Hex(m.PhysicalContentSha256, 64));
        }
    }
    private static void ValidateSourcePosition(long page, long row, long? rowId, int index,
        ref long previousPage, ref long previousRowId, ref int pageRows, ref bool? hasRowId)
    {
        Need(row == index && (index == 0 ? page == 0 : page == previousPage || page == previousPage + 1));
        pageRows = page == previousPage ? checked(pageRows + 1) : 1;
        Need(pageRows <= ProfileTransferTaskArchiveContainerCodec.MaximumRowsPerPage &&
            (hasRowId is null || hasRowId == rowId.HasValue));
        hasRowId ??= rowId.HasValue;
        if (rowId is { } actual) { Need(index == 0 || actual > previousRowId); previousRowId = actual; }
        previousPage = page;
    }
    public static byte[] CanonicalPhysicalValues(IReadOnlyList<string?> values)
    {
        Need((values.Count is 23 or 24 or 25) && values[0] is { Length: 37 } id && id.StartsWith("task-", StringComparison.Ordinal) && Hex(id[5..], 32) &&
            values[1] is { Length: <= 500 } title && !string.IsNullOrWhiteSpace(title) && values[2] is { Length: <= 8000 } &&
            values[3] is "Open" or "InProgress" or "Completed" or "Cancelled" && values[13] == "LocalOnly" &&
            values[22] is { } incarnation && long.TryParse(incarnation, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) && parsed > 0 &&
            parsed.ToString(CultureInfo.InvariantCulture) == incarnation);
        foreach (var i in new[] { 4, 5, 6, 8 })
        {
            if (values[i] is null) { Need(i is 6 or 8); continue; }
            Need(DateTimeOffset.TryParseExact(values[i], "O", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var instant) &&
                instant.Offset == TimeSpan.Zero && instant.ToString("O", CultureInfo.InvariantCulture) == values[i]);
        }
        Need((values[3] == "Completed") == (values[8] is not null));
        for (var i = 7; i < 22; i++) if (i is not (8 or 13)) Need(values[i] is null);
        if (values.Count >= 24) Need(LocalTaskPriorityPolicy.TryParse(values[23], out _));
        if (values.Count == 25) Need(values[24] is null || LocalTaskListPolicy.IsId(values[24]));
        // Preserve historical 23-field receipts for a migrated/default None.
        // Any non-None priority contributes its terminal field to the digest.
        var count = values.Count == 25 && values[24] is null ? 24 : values.Count;
        if (count == 24 && values[23] == "None") count = 23;
        return CanonicalValues(values, count);
    }
    public static byte[] CanonicalPhysicalListValues(IReadOnlyList<string?> values)
    {
        Need(values.Count == 5 && LocalTaskListPolicy.IsId(values[0]) &&
            LocalTaskListPolicy.IsName(values[1]) && values[4] == "1");
        foreach (var i in new[] { 2, 3 })
            Need(DateTimeOffset.TryParseExact(values[i], "O", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var instant) &&
                instant.Offset == TimeSpan.Zero && instant.ToString("O", CultureInfo.InvariantCulture) == values[i]);
        return CanonicalValues(values, values.Count);
    }
    private static byte[] CanonicalValues(IReadOnlyList<string?> values, int count)
    {
        var backing = new byte[48 * 1024];
        try
        {
            using var stream = new MemoryStream(backing, 0, backing.Length, true, true); stream.SetLength(0);
            using var writer = new BinaryWriter(stream, Utf8, true);
            for (var i = 0; i < count; i++) { var value = values[i]; writer.Write(value is not null); if (value is not null) WriteText(writer, value, 32 * 1024); }
            writer.Flush(); Need(stream.Length <= backing.Length); return stream.ToArray();
        }
        finally { Array.Clear(backing); }
    }
}
