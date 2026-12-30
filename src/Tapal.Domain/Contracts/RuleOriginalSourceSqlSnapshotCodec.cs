using Tapal.Core.Domain;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Tapal.Core.Contracts;

/// <summary>Finite canonical historical SQL data only; decoding never issues an actual read or authority receipt.</summary>
public static class RuleOriginalSourceSqlSnapshotCodec
{
    public const int MaximumBytes = RuleOriginalExecutionCodec.MaximumSourceSqlBytes;
    private static readonly byte[] Magic = "TRSS0001"u8.ToArray();
    private static readonly byte[] FutureExecutionMagic = "TRSS0003"u8.ToArray();
    private static readonly byte[] CleaningEvidenceMagic = "TRSS0004"u8.ToArray();
    private static readonly byte[] FrozenCleaningMagic = "TRSS0005"u8.ToArray();
    private static readonly byte[] CurrentActionsMagic = "TRSS0006"u8.ToArray();
    private static readonly byte[] StopRetentionAndVcardOriginMagic = "TRSS0007"u8.ToArray();
    private static readonly byte[] FuturePreviewMagic = "TRSS0002"u8.ToArray();
    private static readonly UTF8Encoding Utf8 = new(false, true);

    public static byte[] Encode(RuleOriginalSourceSqlSnapshot source)
    {
        if (RuleOriginalSourceSqlCodecOwnership.Current is { } ownership)
        {
            return EncodeWithPhysicalOwnership(ownership , source);
        }

        ArgumentNullException.ThrowIfNull(source);
        // Recapture exact closed data before writing nominal caller values.
        var snapshot = RuleOriginalExecutionCodec.CaptureSourceSqlSnapshot(source.ReadState,
            source.MaximumObservedRosterFormat, source.ObservedCatalogSha256, source.ObservedDatabaseEpoch,
            source.ObservedJournalHeadRevision, source.CompleteObservedRowCount, source.Fault,
            Array.AsReadOnly(source.Originals.Select(x => x.Row).ToArray()),source.SourceCatalogVersion);
        using var writer = new Writer(); writer.Raw(StopRetentionAndVcardOriginFormat.IsSourceCatalog(snapshot.SourceCatalogVersion)?StopRetentionAndVcardOriginMagic:MailSubscriptionCurrentActionsFormat.IsSourceCatalog(snapshot.SourceCatalogVersion)?CurrentActionsMagic:MailCleaningCohortStorageFormat.IsSourceCatalog(snapshot.SourceCatalogVersion)?FrozenCleaningMagic:MimeCleaningProtectionEvidenceFormat.IsSourceCatalog(snapshot.SourceCatalogVersion)?CleaningEvidenceMagic:snapshot.SourceCatalogVersion==119?FutureExecutionMagic:snapshot.MaximumObservedRosterFormat == 5 ? FuturePreviewMagic : Magic);
        if(StopRetentionAndVcardOriginFormat.IsSourceCatalog(snapshot.SourceCatalogVersion))writer.Int(StopRetentionAndVcardOriginFormat.SourceCatalog);
        else if(MailSubscriptionCurrentActionsFormat.IsSourceCatalog(snapshot.SourceCatalogVersion))writer.Int(MailSubscriptionCurrentActionsFormat.SourceCatalog);
        else if(MailCleaningCohortStorageFormat.IsSourceCatalog(snapshot.SourceCatalogVersion))writer.Int(MailCleaningCohortStorageFormat.SourceCatalog);
        else if(MimeCleaningProtectionEvidenceFormat.IsSourceCatalog(snapshot.SourceCatalogVersion))writer.Int(MimeCleaningProtectionEvidenceFormat.SourceCatalog);
        else if(snapshot.SourceCatalogVersion==119)writer.Int(119);
        writer.Byte((byte)snapshot.ReadState);
        writer.OptionalInt(snapshot.MaximumObservedRosterFormat); writer.Text(snapshot.ObservedCatalogSha256, 64);
        writer.Text(snapshot.ObservedDatabaseEpoch, 32); writer.OptionalLong(snapshot.ObservedJournalHeadRevision);
        writer.OptionalInt(snapshot.CompleteObservedRowCount); writer.OptionalInt(snapshot.Fault is null ? null : (int)snapshot.Fault.Value);
        writer.Int(snapshot.Originals.Count);
        foreach (var original in snapshot.Originals)
        {
            var row = original.Row; writer.Int(row.RosterFormatVersion); writer.Text(row.ExecutionId, 32);
            writer.Text(row.DatabaseEpoch, 32); writer.Text(row.ProfileFingerprint, 64); writer.Text(row.StoredRequestFingerprint, 64);
            writer.Text(row.RosterSha256, 64); writer.Blob(row.RosterBytes); writer.Int(row.GroupCount);
            writer.OptionalInt(row.StoredActionCount); writer.Text(row.State, 12); writer.Text(row.ReceiptSha256, 64);
            writer.Blob(row.ReceiptBytes); writer.Text(row.CreatedAtUtcText, 64); writer.Text(row.TerminalAtUtcText, 64);
            writer.OptionalInt(row.CapturedDisposition is null ? null : (int)row.CapturedDisposition.Value);
            writer.Text(row.SourceExecutionId, 32); writer.Text(row.PriorHeldUndoId, 32);
            writer.OptionalLong(row.ReservationRevision); writer.OptionalLong(row.TerminalRevision);
            writer.Text(row.StoredHeldReason, RuleOriginalExecutionCodec.MaximumPreviewWholeReasonUtf8Bytes);
        }
        return writer.Finish();
    }

    public static RuleOriginalSourceSqlSnapshot Decode(ReadOnlySpan<byte> source)
    {
        if (RuleOriginalSourceSqlCodecOwnership.Current is { } ownership)
        {
            return DecodeWithPhysicalOwnership(ownership , source);
        }

        if (source.Length is < 1 or > MaximumBytes) throw Invalid();
        var buffers = new List<byte[]>();
        try
        {
        var reader = new Reader(source);
        var framing = reader.Fixed(Magic.Length);
        var futureExecutionFrame=framing.SequenceEqual(FutureExecutionMagic);
        var cleaningEvidenceFrame=framing.SequenceEqual(CleaningEvidenceMagic);
        var frozenCleaningFrame=framing.SequenceEqual(FrozenCleaningMagic);
        var stopRetentionFrame=framing.SequenceEqual(StopRetentionAndVcardOriginMagic);
        var currentActionsFrame=framing.SequenceEqual(CurrentActionsMagic);
        var futurePreviewFrame = framing.SequenceEqual(FuturePreviewMagic);
        if (!stopRetentionFrame && !currentActionsFrame && !frozenCleaningFrame && !cleaningEvidenceFrame && !futureExecutionFrame && !futurePreviewFrame && !framing.SequenceEqual(Magic)) throw Invalid();
        int? sourceCatalogVersion=(stopRetentionFrame || currentActionsFrame || frozenCleaningFrame || cleaningEvidenceFrame || futureExecutionFrame)?reader.Int():null;
        if(stopRetentionFrame && !StopRetentionAndVcardOriginFormat.IsSourceCatalog(sourceCatalogVersion) || currentActionsFrame && !MailSubscriptionCurrentActionsFormat.IsSourceCatalog(sourceCatalogVersion) || frozenCleaningFrame && !MailCleaningCohortStorageFormat.IsSourceCatalog(sourceCatalogVersion) || futureExecutionFrame && sourceCatalogVersion!=119 || cleaningEvidenceFrame && !MimeCleaningProtectionEvidenceFormat.IsSourceCatalog(sourceCatalogVersion))throw Invalid();
        var state = (RuleOriginalSourceSqlReadState)reader.Byte(); var maximumFormat = reader.OptionalInt();
        if ((futurePreviewFrame || futureExecutionFrame || cleaningEvidenceFrame || frozenCleaningFrame || currentActionsFrame || stopRetentionFrame) != (maximumFormat == 5)) throw Invalid();
        var catalog = reader.Text(64); var epoch = reader.Text(32); var head = reader.OptionalLong(); var count = reader.OptionalInt();
        var rawFault = reader.OptionalInt(); var length = reader.Int();
        if (length is < 0 or > RuleOriginalExecutionCodec.MaximumSourceSqlRows) throw Invalid();
        var rows = new RuleOriginalSourceSqlRow[length];
        for (var i = 0; i < length; i++)
        {
            var format = reader.Int(); var id = reader.RequiredText(32); var rowEpoch = reader.RequiredText(32);
            var profile = reader.RequiredText(64); var request = reader.Text(64); var rosterSha = reader.RequiredText(64);
            var roster = reader.Blob(required: true)!; buffers.Add(roster); var groups = reader.Int(); var actions = reader.OptionalInt();
            var rowState = reader.RequiredText(12); var receiptSha = reader.Text(64); var receipt = reader.Blob(required: false);
            if (receipt is not null) buffers.Add(receipt);
            var created = reader.RequiredText(64); var terminal = reader.Text(64); var captured = reader.OptionalInt();
            var sourceId = reader.Text(32); var previous = reader.Text(32); var reserved = reader.OptionalLong(); var ended = reader.OptionalLong();
            var reason = reader.Text(RuleOriginalExecutionCodec.MaximumPreviewWholeReasonUtf8Bytes);
            rows[i] = new(format, id, rowEpoch, profile, request, rosterSha, Array.AsReadOnly(roster), groups, actions, rowState,
                receiptSha, receipt is null ? null : Array.AsReadOnly(receipt), created, terminal,
                captured is null ? null : (RuleOriginalPreviewCaptureDisposition)captured.Value, sourceId, previous, reserved, ended, reason);
        }
        if (!reader.Done) throw Invalid();
        var snapshot = RuleOriginalExecutionCodec.CaptureSourceSqlSnapshot(state, maximumFormat, catalog, epoch, head, count,
            rawFault is null ? null : (RuleOriginalSourceSqlFault)rawFault.Value, Array.AsReadOnly(rows),sourceCatalogVersion);
        var canonical = Encode(snapshot);
        try { if (!source.SequenceEqual(canonical)) throw Invalid(); }
        finally { CryptographicOperations.ZeroMemory(canonical); }
        return snapshot;
        }
        finally { foreach (var buffer in buffers) CryptographicOperations.ZeroMemory(buffer); }
    }

    private static InvalidDataException Invalid() => new("The bounded source SQL snapshot is invalid.");
    private sealed class SelectedWriter(MemoryStream stream)
    {
        private void Reserve(int count) { if (count < 0 || stream.Length + count > MaximumBytes) throw Invalid(); }
        internal void Raw(ReadOnlySpan<byte> bytes) { Reserve(bytes.Length); stream.Write(bytes); }
        internal void Byte(byte value) { Reserve(1); stream.WriteByte(value); }
        internal void Int(int value) { Span<byte> bytes = stackalloc byte[4]; BinaryPrimitives.WriteInt32LittleEndian(bytes, value); Raw(bytes); }
        internal void Long(long value) { Span<byte> bytes = stackalloc byte[8]; BinaryPrimitives.WriteInt64LittleEndian(bytes, value); Raw(bytes); }
        internal void OptionalInt(int? value) { Byte(value is null ? (byte)0 : (byte)1); if (value is { } actual) Int(actual); }
        internal void OptionalLong(long? value) { Byte(value is null ? (byte)0 : (byte)1); if (value is { } actual) Long(actual); }
        internal void Text(string? value, int maximum)
        {
            if (value is null) { Int(-1); return; }
            var count = Utf8.GetByteCount(value); if (count is < 1 || count > maximum || value.IndexOf('\0') >= 0) throw Invalid();
            Reserve(checked(4 + count)); using var bytesOwner = RuleOriginalSourceSqlCodecOwnership.Current!.Produce(() => Utf8.GetBytes(value));
            var bytes = bytesOwner.Value;
            try { Int(bytes.Length); Raw(bytes); } catch (Exception body) { bytesOwner.RecordBodyFailure(body); throw; }
        }
        internal void Blob(IReadOnlyList<byte>? value)
        {
            if (value is null) { Int(-1); return; }
            var count = value.Count; if (count is < 1 or > RuleOriginalExecutionCodec.MaximumJsonBytes) throw Invalid();
            Reserve(checked(4 + count)); Int(count);
            for (var i = 0; i < count; i++) Byte(value[i]);
        }
        internal byte[] Finish() => stream.ToArray();

    }
    private sealed class Writer : IDisposable
    {
        private readonly MemoryStream stream = new();
        private void Reserve(int count) { if (count < 0 || stream.Length + count > MaximumBytes) throw Invalid(); }
        internal void Raw(ReadOnlySpan<byte> bytes) { Reserve(bytes.Length); stream.Write(bytes); }
        internal void Byte(byte value) { Reserve(1); stream.WriteByte(value); }
        internal void Int(int value) { Span<byte> bytes = stackalloc byte[4]; BinaryPrimitives.WriteInt32LittleEndian(bytes, value); Raw(bytes); }
        internal void Long(long value) { Span<byte> bytes = stackalloc byte[8]; BinaryPrimitives.WriteInt64LittleEndian(bytes, value); Raw(bytes); }
        internal void OptionalInt(int? value) { Byte(value is null ? (byte)0 : (byte)1); if (value is { } actual) Int(actual); }
        internal void OptionalLong(long? value) { Byte(value is null ? (byte)0 : (byte)1); if (value is { } actual) Long(actual); }
        internal void Text(string? value, int maximum)
        {
            if (value is null) { Int(-1); return; }
            var count = Utf8.GetByteCount(value); if (count is < 1 || count > maximum || value.IndexOf('\0') >= 0) throw Invalid();
            Reserve(checked(4 + count)); var bytes = Utf8.GetBytes(value);
            try { Int(bytes.Length); Raw(bytes); } finally { CryptographicOperations.ZeroMemory(bytes); }
        }
        internal void Blob(IReadOnlyList<byte>? value)
        {
            if (value is null) { Int(-1); return; }
            var count = value.Count; if (count is < 1 or > RuleOriginalExecutionCodec.MaximumJsonBytes) throw Invalid();
            Reserve(checked(4 + count)); Int(count);
            for (var i = 0; i < count; i++) Byte(value[i]);
        }
        internal byte[] Finish() => stream.ToArray();
        public void Dispose()
        { if (stream.TryGetBuffer(out var bytes)) CryptographicOperations.ZeroMemory(bytes.AsSpan()); stream.Dispose(); }
    }
    private ref struct Reader(ReadOnlySpan<byte> source)
    {
        private ReadOnlySpan<byte> bytes = source;
        internal bool Done => bytes.Length == 0;
        internal ReadOnlySpan<byte> Fixed(int count)
        { if (count < 0 || count > bytes.Length) throw Invalid(); var value = bytes[..count]; bytes = bytes[count..]; return value; }
        internal byte Byte() => Fixed(1)[0];
        private bool Present() => Byte() switch { 0 => false, 1 => true, _ => throw Invalid() };
        internal int Int() => BinaryPrimitives.ReadInt32LittleEndian(Fixed(4));
        internal long Long() => BinaryPrimitives.ReadInt64LittleEndian(Fixed(8));
        internal int? OptionalInt() => Present() ? Int() : null;
        internal long? OptionalLong() => Present() ? Long() : null;
        internal string? Text(int maximum)
        {
            var count = Int(); if (count == -1) return null;
            if (count is < 1 || count > maximum) throw Invalid();
            var value = Utf8.GetString(Fixed(count)); if (value.IndexOf('\0') >= 0) throw Invalid(); return value;
        }
        internal string RequiredText(int maximum) => Text(maximum) ?? throw Invalid();
        internal byte[]? Blob(bool required)
        {
            if (RuleOriginalSourceSqlCodecOwnership.Current is { } ownership)
                return BlobWithPhysicalOwnership(ownership, required);

            var count = Int(); if (count == -1) return required ? throw Invalid() : null;
            if (count is < 1 or > RuleOriginalExecutionCodec.MaximumJsonBytes) throw Invalid(); return Fixed(count).ToArray();
        }

        private byte[]? BlobWithPhysicalOwnership(RuleOriginalSourceSqlCodecOwnership.Invocation ownership, bool required)
        {
            var count = Int(); if (count == -1) return required ? throw Invalid() : null;
            if (count is < 1 or > RuleOriginalExecutionCodec.MaximumJsonBytes) throw Invalid();
            var source = Fixed(count); var slot = ownership.Produce(() => new byte[count]);
            try { source.CopyTo(slot.Value); return slot.Value; }
            catch (Exception body) { slot.RecordBodyFailure(body); throw; }
        }
}
    private static byte[] EncodeWithPhysicalOwnership(RuleOriginalSourceSqlCodecOwnership.Invocation ownership, RuleOriginalSourceSqlSnapshot source)
    {
        ArgumentNullException.ThrowIfNull(source);
        // Recapture exact closed data before writing nominal caller values.
        RuleOriginalSourceSqlSnapshot snapshot;
        using (ownership.TemporaryOutputs())
        snapshot = RuleOriginalExecutionCodec.CaptureSourceSqlSnapshot(source.ReadState,
            source.MaximumObservedRosterFormat, source.ObservedCatalogSha256, source.ObservedDatabaseEpoch,
            source.ObservedJournalHeadRevision, source.CompleteObservedRowCount, source.Fault,
            Array.AsReadOnly(source.Originals.Select(x => x.Row).ToArray()),source.SourceCatalogVersion);
        using var writerOwner = ownership.CreateStream(MaximumBytes);
        try
        {
        var writer = new SelectedWriter(writerOwner.Value);
        writer.Raw(StopRetentionAndVcardOriginFormat.IsSourceCatalog(snapshot.SourceCatalogVersion)?StopRetentionAndVcardOriginMagic:MailSubscriptionCurrentActionsFormat.IsSourceCatalog(snapshot.SourceCatalogVersion)?CurrentActionsMagic:MailCleaningCohortStorageFormat.IsSourceCatalog(snapshot.SourceCatalogVersion)?FrozenCleaningMagic:MimeCleaningProtectionEvidenceFormat.IsSourceCatalog(snapshot.SourceCatalogVersion)?CleaningEvidenceMagic:snapshot.SourceCatalogVersion==119?FutureExecutionMagic:snapshot.MaximumObservedRosterFormat == 5 ? FuturePreviewMagic : Magic);
        if(StopRetentionAndVcardOriginFormat.IsSourceCatalog(snapshot.SourceCatalogVersion))writer.Int(StopRetentionAndVcardOriginFormat.SourceCatalog);
        else if(MailSubscriptionCurrentActionsFormat.IsSourceCatalog(snapshot.SourceCatalogVersion))writer.Int(MailSubscriptionCurrentActionsFormat.SourceCatalog);
        else if(MailCleaningCohortStorageFormat.IsSourceCatalog(snapshot.SourceCatalogVersion))writer.Int(MailCleaningCohortStorageFormat.SourceCatalog);
        else if(MimeCleaningProtectionEvidenceFormat.IsSourceCatalog(snapshot.SourceCatalogVersion))writer.Int(MimeCleaningProtectionEvidenceFormat.SourceCatalog);
        else if(snapshot.SourceCatalogVersion==119)writer.Int(119);
        writer.Byte((byte)snapshot.ReadState);
        writer.OptionalInt(snapshot.MaximumObservedRosterFormat); writer.Text(snapshot.ObservedCatalogSha256, 64);
        writer.Text(snapshot.ObservedDatabaseEpoch, 32); writer.OptionalLong(snapshot.ObservedJournalHeadRevision);
        writer.OptionalInt(snapshot.CompleteObservedRowCount); writer.OptionalInt(snapshot.Fault is null ? null : (int)snapshot.Fault.Value);
        writer.Int(snapshot.Originals.Count);
        foreach (var original in snapshot.Originals)
        {
            var row = original.Row; writer.Int(row.RosterFormatVersion); writer.Text(row.ExecutionId, 32);
            writer.Text(row.DatabaseEpoch, 32); writer.Text(row.ProfileFingerprint, 64); writer.Text(row.StoredRequestFingerprint, 64);
            writer.Text(row.RosterSha256, 64); writer.Blob(row.RosterBytes); writer.Int(row.GroupCount);
            writer.OptionalInt(row.StoredActionCount); writer.Text(row.State, 12); writer.Text(row.ReceiptSha256, 64);
            writer.Blob(row.ReceiptBytes); writer.Text(row.CreatedAtUtcText, 64); writer.Text(row.TerminalAtUtcText, 64);
            writer.OptionalInt(row.CapturedDisposition is null ? null : (int)row.CapturedDisposition.Value);
            writer.Text(row.SourceExecutionId, 32); writer.Text(row.PriorHeldUndoId, 32);
            writer.OptionalLong(row.ReservationRevision); writer.OptionalLong(row.TerminalRevision);
            writer.Text(row.StoredHeldReason, RuleOriginalExecutionCodec.MaximumPreviewWholeReasonUtf8Bytes);
        }
        var produced = ownership.Produce(() => writer.Finish(), output: true).Value;
        ownership.StoreActualProduced(produced);
        return produced;
        }
        catch (Exception body) { writerOwner.RecordBodyFailure(body); throw; }
    }

    private static RuleOriginalSourceSqlSnapshot DecodeWithPhysicalOwnership(RuleOriginalSourceSqlCodecOwnership.Invocation ownership, ReadOnlySpan<byte> source)
    {
        if (source.Length is < 1 or > MaximumBytes) throw Invalid();
        var buffers = new List<byte[]>();
        try
        {
        var reader = new Reader(source);
        var framing = reader.Fixed(Magic.Length);
        var futureExecutionFrame=framing.SequenceEqual(FutureExecutionMagic);
        var cleaningEvidenceFrame=framing.SequenceEqual(CleaningEvidenceMagic);
        var frozenCleaningFrame=framing.SequenceEqual(FrozenCleaningMagic);
        var stopRetentionFrame=framing.SequenceEqual(StopRetentionAndVcardOriginMagic);
        var currentActionsFrame=framing.SequenceEqual(CurrentActionsMagic);
        var futurePreviewFrame = framing.SequenceEqual(FuturePreviewMagic);
        if (!stopRetentionFrame && !currentActionsFrame && !frozenCleaningFrame && !cleaningEvidenceFrame && !futureExecutionFrame && !futurePreviewFrame && !framing.SequenceEqual(Magic)) throw Invalid();
        int? sourceCatalogVersion=(stopRetentionFrame || currentActionsFrame || frozenCleaningFrame || cleaningEvidenceFrame || futureExecutionFrame)?reader.Int():null;
        if(stopRetentionFrame && !StopRetentionAndVcardOriginFormat.IsSourceCatalog(sourceCatalogVersion) || currentActionsFrame && !MailSubscriptionCurrentActionsFormat.IsSourceCatalog(sourceCatalogVersion) || frozenCleaningFrame && !MailCleaningCohortStorageFormat.IsSourceCatalog(sourceCatalogVersion) || futureExecutionFrame && sourceCatalogVersion!=119 || cleaningEvidenceFrame && !MimeCleaningProtectionEvidenceFormat.IsSourceCatalog(sourceCatalogVersion))throw Invalid();
        var state = (RuleOriginalSourceSqlReadState)reader.Byte(); var maximumFormat = reader.OptionalInt();
        if ((futurePreviewFrame || futureExecutionFrame || cleaningEvidenceFrame || frozenCleaningFrame || currentActionsFrame || stopRetentionFrame) != (maximumFormat == 5)) throw Invalid();
        var catalog = reader.Text(64); var epoch = reader.Text(32); var head = reader.OptionalLong(); var count = reader.OptionalInt();
        var rawFault = reader.OptionalInt(); var length = reader.Int();
        if (length is < 0 or > RuleOriginalExecutionCodec.MaximumSourceSqlRows) throw Invalid();
        var rows = new RuleOriginalSourceSqlRow[length];
        for (var i = 0; i < length; i++)
        {
            var format = reader.Int(); var id = reader.RequiredText(32); var rowEpoch = reader.RequiredText(32);
            var profile = reader.RequiredText(64); var request = reader.Text(64); var rosterSha = reader.RequiredText(64);
            var roster = reader.Blob(required: true)!; buffers.Add(roster); var groups = reader.Int(); var actions = reader.OptionalInt();
            var rowState = reader.RequiredText(12); var receiptSha = reader.Text(64); var receipt = reader.Blob(required: false);
            if (receipt is not null) buffers.Add(receipt);
            var created = reader.RequiredText(64); var terminal = reader.Text(64); var captured = reader.OptionalInt();
            var sourceId = reader.Text(32); var previous = reader.Text(32); var reserved = reader.OptionalLong(); var ended = reader.OptionalLong();
            var reason = reader.Text(RuleOriginalExecutionCodec.MaximumPreviewWholeReasonUtf8Bytes);
            rows[i] = new(format, id, rowEpoch, profile, request, rosterSha, Array.AsReadOnly(roster), groups, actions, rowState,
                receiptSha, receipt is null ? null : Array.AsReadOnly(receipt), created, terminal,
                captured is null ? null : (RuleOriginalPreviewCaptureDisposition)captured.Value, sourceId, previous, reserved, ended, reason);
        }
        if (!reader.Done) throw Invalid();
        var snapshot = RuleOriginalExecutionCodec.CaptureSourceSqlSnapshot(state, maximumFormat, catalog, epoch, head, count,
            rawFault is null ? null : (RuleOriginalSourceSqlFault)rawFault.Value, Array.AsReadOnly(rows),sourceCatalogVersion);
        byte[] canonical;
        using (ownership.TemporaryOutputs()) canonical = Encode(snapshot);
        try
        {
            if (!source.SequenceEqual(canonical)) throw Invalid();
            ownership.StoreActualProduced(snapshot);
        }
        catch (Exception body) { ownership.RecordBodyFailure(body); throw; }
        finally { ownership.Clear(canonical); }
        return snapshot;
        }
        catch (Exception body) { ownership.RecordBodyFailure(body); throw; }
        finally { foreach (var buffer in buffers) ownership.Clear(buffer); }
    }

}
