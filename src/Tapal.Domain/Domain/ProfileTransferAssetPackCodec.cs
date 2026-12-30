using System.Buffers.Binary;
using Tapal.Core.Contracts;

namespace Tapal.Core.Domain;

/// <summary>Pure incremental TPAP0001 framing over caller-owned fixed memory.
/// IO callbacks must be real retained copied producers. No source/target issuer,
/// stream factory, hash factory, whole-pack array or physical credit exists here.</summary>
public static class ProfileTransferAssetPackCodec
{
    public const int ControlBytes = 89, ChunkBytes = 65536;
    public static void ValidateHeader(ProfileTransferAssetPackHeader value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (!Hex(value.ArchiveOperationNamespace) || value.Root is not
            (ProfileTransferAssetRootKind.ManagedMailboxBlob or ProfileTransferAssetRootKind.ContactPhotoCache or ProfileTransferAssetRootKind.HistoricalRecovery or ProfileTransferAssetRootKind.MailOutcomeHistory)) throw Invalid();
    }
    public static void ValidateRecord(ProfileTransferAssetRootKind root, ProfileTransferAssetRecordHeader value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.RecordOrdinal < 0 || !ContentSchemaAllowed(root, value.Type,
            value.ReferenceDisposition, value.PortableContentSchemaVersion) ||
            !Enum.IsDefined(value.ReferenceDisposition) || !TypeAllowed(root, value.Type)) throw Invalid();
    }
    // Pure syntax only. Schema2 is scoped photo metadata inside unchanged
    // TPAP0001 framing; its existing Self grammar requires Historical disposition.
    // Photo15 is still only a Historical authenticated sidecar. Its actual 123
    // anchors and matching capture110-115 are checked by their original owners.
    public static bool ContentSchemaAllowed(ProfileTransferAssetRootKind root, ProfileTransferAssetType type,
        ProfileTransferAssetReferenceDisposition disposition, int schema)
    {
        if (!TypeAllowed(root, type) || !Enum.IsDefined(disposition)) return false;
        if (root == ProfileTransferAssetRootKind.MailOutcomeHistory)
            return disposition == ProfileTransferAssetReferenceDisposition.Historical &&
                (type==ProfileTransferAssetType.MailOutcomeHistory&&schema==1 || type==ProfileTransferAssetType.MailOutcomeBodyCoverage&&schema==2);
        return schema == 1 || (schema is 3 or 4 or 5 or 6 or 7 or 8 or 9 or 10 or 11 or MimeCleaningProtectionEvidenceFormat.PhotoScope or MailCleaningCohortStorageFormat.PhotoScope or MailSubscriptionCurrentActionsFormat.PhotoScope or StopRetentionAndVcardOriginFormat.PhotoScope) && root == ProfileTransferAssetRootKind.ContactPhotoCache &&
            type == ProfileTransferAssetType.AuthenticatedPhotoSidecar && disposition == ProfileTransferAssetReferenceDisposition.Historical ||
            schema == 2 && disposition == ProfileTransferAssetReferenceDisposition.Historical &&
            (root switch
            {
                ProfileTransferAssetRootKind.ContactPhotoCache => type is
                    ProfileTransferAssetType.AuthenticatedPhotoSidecar or ProfileTransferAssetType.RemovalOrHistoricalPhoto,
                ProfileTransferAssetRootKind.HistoricalRecovery => type == ProfileTransferAssetType.RecoveryMetadata,
                _ => false
            });
    }
    public static bool TypeAllowed(ProfileTransferAssetRootKind root, ProfileTransferAssetType type) => root switch
    {
        ProfileTransferAssetRootKind.ManagedMailboxBlob => type is ProfileTransferAssetType.Attachment or ProfileTransferAssetType.RawMime or ProfileTransferAssetType.GenericContent or ProfileTransferAssetType.PublicationOrHistoricalBlob,
        ProfileTransferAssetRootKind.ContactPhotoCache => type is ProfileTransferAssetType.PhotoImage or ProfileTransferAssetType.AuthenticatedPhotoSidecar or ProfileTransferAssetType.RemovalOrHistoricalPhoto,
        ProfileTransferAssetRootKind.HistoricalRecovery => type is ProfileTransferAssetType.RecoveryDatabase or ProfileTransferAssetType.RecoveryWal or ProfileTransferAssetType.RecoveryShm or ProfileTransferAssetType.HistoricalBlob or ProfileTransferAssetType.RecoveryMetadata,
        ProfileTransferAssetRootKind.MailOutcomeHistory => type is ProfileTransferAssetType.MailOutcomeHistory or ProfileTransferAssetType.MailOutcomeBodyCoverage,
        _ => false
    };
    private static string AsciiText(Memory<byte> exactBytes) => string.Create(exactBytes.Length, exactBytes,
        static (text, bytes) => { for (var i = 0; i < text.Length; i++) text[i] = (char)bytes.Span[i]; });
    private static bool Hex(string value) => value is { Length: 64 } && value.All(static c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
    private static void Bound(long length) { if (length < 0 || length > ProfileTransferEnvelopeLimits.MaximumPayloadBytes) throw Invalid(); }
    private static long Add(long a, long b) { var sum = checked(a + b); Bound(sum); return sum; }
    private static long Chunks(long bytes) => checked((bytes + ChunkBytes - 1) / ChunkBytes);
    private static InvalidDataException Invalid() => new("The portable asset pack is invalid, incomplete or outside its finite framing limits.");
    public static Writer CreateWriter(ProfileTransferAssetPackHeader header, Memory<byte> callerOwnedControl)
    {
        ValidateHeader(header); if (callerOwnedControl.Length != ControlBytes) throw Invalid();
        return new(header with { }, callerOwnedControl);
    }
    public static Reader CreateReader(Memory<byte> callerOwnedControl, Memory<byte> callerOwnedChunk)
    {
        if (callerOwnedControl.Length != ControlBytes || callerOwnedChunk.Length != ChunkBytes) throw Invalid();
        return new(callerOwnedControl, callerOwnedChunk);
    }
    public sealed class Writer
    {
        private readonly object gate = new();
        private readonly ProfileTransferAssetPackHeader header;
        private readonly Memory<byte> control;
        private Task? actualSink, actualCommand;
        private Exception? first;
        private bool busy, headerWritten, ended, shortChunk;
        private ProfileTransferAssetRecordHeader? record;
        private long encoded, records, bytes, chunks, recordBytes, recordChunks;
        internal Writer(ProfileTransferAssetPackHeader header, Memory<byte> control) { this.header = header; this.control = control; }
        public Task WriteHeaderAsync(Func<ReadOnlyMemory<byte>, CancellationToken, Task> copiedSink, CancellationToken token) => RunAsync(async () =>
        {
            if (headerWritten || ended) throw Invalid();
            "TPAP0001"u8.CopyTo(control.Span);
            for (var i = 0; i < 64; i++) control.Span[8 + i] = (byte)header.ArchiveOperationNamespace[i];
            control.Span[72] = (byte)header.Root;
            await EmitAsync(copiedSink, control[..73], token).ConfigureAwait(false); headerWritten = true;
        }, token);
        public Task BeginRecordAsync(ProfileTransferAssetRecordHeader next,
            Func<ReadOnlyMemory<byte>, CancellationToken, Task> copiedSink, CancellationToken token) => RunAsync(async () =>
        {
            ValidateRecord(header.Root, next);
            if (!headerWritten || ended || record is not null || next.RecordOrdinal != records) throw Invalid();
            record = next with { }; recordBytes = recordChunks = 0; shortChunk = false;
            control.Span[0] = 1; BinaryPrimitives.WriteInt64LittleEndian(control.Span[1..], next.RecordOrdinal);
            control.Span[9] = (byte)next.Type; control.Span[10] = (byte)next.ReferenceDisposition;
            BinaryPrimitives.WriteInt32LittleEndian(control.Span[11..], next.PortableContentSchemaVersion);
            await EmitAsync(copiedSink, control[..15], token).ConfigureAwait(false);
        }, token);
        public Task WriteCanonicalChunkAsync(ReadOnlyMemory<byte> callerOwnedChunk,
            Func<ReadOnlyMemory<byte>, CancellationToken, Task> copiedSink, CancellationToken token) => RunAsync(async () =>
        {
            if (record is null || ended || shortChunk || callerOwnedChunk.Length is <= 0 or > ChunkBytes) throw Invalid();
            var nextBytes = Add(recordBytes, callerOwnedChunk.Length); var nextChunks = checked(recordChunks + 1);
            _ = Add(encoded, checked(5L + callerOwnedChunk.Length));
            control.Span[0] = 2; BinaryPrimitives.WriteInt32LittleEndian(control.Span[1..], callerOwnedChunk.Length);
            await EmitAsync(copiedSink, control[..5], token).ConfigureAwait(false);
            await EmitAsync(copiedSink, callerOwnedChunk, token).ConfigureAwait(false);
            recordBytes = nextBytes; recordChunks = nextChunks; shortChunk = callerOwnedChunk.Length < ChunkBytes;
        }, token);
        public Task EndRecordAsync(ProfileTransferAssetRecordTerminal terminal,
            Func<ReadOnlyMemory<byte>, CancellationToken, Task> copiedSink, CancellationToken token) => RunAsync(async () =>
        {
            ArgumentNullException.ThrowIfNull(terminal);
            if (record is null || terminal.RecordOrdinal != record.RecordOrdinal || terminal.ActualPlaintextLength != recordBytes ||
                terminal.ActualContentChunkCount != recordChunks || recordChunks != Chunks(recordBytes) || !Hex(terminal.PlaintextSha256)) throw Invalid();
            control.Span[0] = 3; BinaryPrimitives.WriteInt64LittleEndian(control.Span[1..], terminal.RecordOrdinal);
            BinaryPrimitives.WriteInt64LittleEndian(control.Span[9..], terminal.ActualPlaintextLength);
            BinaryPrimitives.WriteInt64LittleEndian(control.Span[17..], terminal.ActualContentChunkCount);
            for (var i = 0; i < 64; i++) control.Span[25 + i] = (byte)terminal.PlaintextSha256[i];
            var nextBytes = Add(bytes, recordBytes); var nextChunks = checked(chunks + recordChunks);
            await EmitAsync(copiedSink, control, token).ConfigureAwait(false);
            bytes = nextBytes; chunks = nextChunks; records = checked(records + 1); record = null;
        }, token);
        public Task<ProfileTransferAssetPackSummary> EndPackAsync(Func<ReadOnlyMemory<byte>, CancellationToken, Task> copiedSink,
            CancellationToken token) => RunAsync(async () =>
        {
            if (!headerWritten || ended || record is not null) throw Invalid();
            var length = Add(encoded, 33); var formula = checked(106 + 104 * records + bytes + 5 * chunks);
            if (length != formula) throw Invalid();
            var terminal = new ProfileTransferAssetPackTerminal(records, bytes, chunks, length);
            control.Span[0] = 255; BinaryPrimitives.WriteInt64LittleEndian(control.Span[1..], records);
            BinaryPrimitives.WriteInt64LittleEndian(control.Span[9..], bytes); BinaryPrimitives.WriteInt64LittleEndian(control.Span[17..], chunks);
            BinaryPrimitives.WriteInt64LittleEndian(control.Span[25..], length);
            await EmitAsync(copiedSink, control[..33], token).ConfigureAwait(false); ended = true;
            return new ProfileTransferAssetPackSummary(header, terminal);
        }, token);
        private async Task EmitAsync(Func<ReadOnlyMemory<byte>, CancellationToken, Task> sink, ReadOnlyMemory<byte> memory, CancellationToken token)
        {
            ArgumentNullException.ThrowIfNull(sink); token.ThrowIfCancellationRequested(); var next = Add(encoded, memory.Length);
            actualSink = sink(memory, token); ArgumentNullException.ThrowIfNull(actualSink);
            await actualSink.ConfigureAwait(false); encoded = next;
        }
        private Task RunAsync(Func<Task> body, CancellationToken token) => RunAsync(async () => { await body().ConfigureAwait(false); return true; }, token);
        private Task<T> RunAsync<T>(Func<Task<T>> body, CancellationToken token)
        {
            TaskCompletionSource start; Task<T> actual;
            lock (gate)
            {
                token.ThrowIfCancellationRequested(); if (busy || first is not null || actualCommand is { IsCompleted: false }) throw Invalid();
                start = new(TaskCreationOptions.RunContinuationsAsynchronously); actual = RunActualAsync(start.Task, body);
                busy = true; actualCommand = actual;
            }
            start.TrySetResult(); return actual;
        }
        private async Task<T> RunActualAsync<T>(Task start, Func<Task<T>> body)
        {
            try { await start.ConfigureAwait(false); return await body().ConfigureAwait(false); }
            catch (Exception error) { lock (gate) first ??= error; throw; }
            finally { lock (gate) busy = false; }
        }
    }
    public sealed class Reader
    {
        private readonly object gate = new();
        private readonly Memory<byte> control, chunk;
        private Task? actualInput, actualSink, actualDigest, actualCommand;
        private Exception? first;
        private bool busy, ended;
        private ProfileTransferAssetPackHeader? header;
        private long encoded, records, bytes, chunks;
        public ProfileTransferAssetPackSummary? KnownSummary { get; private set; }
        internal Reader(Memory<byte> control, Memory<byte> chunk) { this.control = control; this.chunk = chunk; }
        public Task<ProfileTransferAssetPackHeader> ReadHeaderAsync(Func<Memory<byte>, CancellationToken, Task<int>> copiedInput,
            CancellationToken token) => RunAsync(async () =>
        {
            if (header is not null || ended) throw Invalid();
            await ExactAsync(copiedInput, control[..73], token).ConfigureAwait(false);
            if (!control.Span[..8].SequenceEqual("TPAP0001"u8)) throw Invalid();
            var text = AsciiText(control.Slice(8, 64));
            var value = new ProfileTransferAssetPackHeader(text, (ProfileTransferAssetRootKind)control.Span[72]);
            ValidateHeader(value); header = value; return value;
        }, token);
        public Task<ProfileTransferAssetRecordSummary?> ReadNextRecordAsync(
            Func<Memory<byte>, CancellationToken, Task<int>> copiedInput,
            Func<ProfileTransferAssetRecordHeader, ReadOnlyMemory<byte>, CancellationToken, Task> copiedContent,
            Func<ProfileTransferAssetRecordHeader, CancellationToken, Task<string>> actualComputedSha256,
            CancellationToken token) => RunAsync<ProfileTransferAssetRecordSummary?>(async () =>
        {
            ArgumentNullException.ThrowIfNull(copiedContent); ArgumentNullException.ThrowIfNull(actualComputedSha256);
            if (header is null || ended) throw Invalid();
            await ExactAsync(copiedInput, control[..1], token).ConfigureAwait(false);
            if (control.Span[0] == 255)
            {
                await ExactAsync(copiedInput, control.Slice(1, 32), token).ConfigureAwait(false);
                var terminal = new ProfileTransferAssetPackTerminal(BinaryPrimitives.ReadInt64LittleEndian(control.Span[1..]),
                    BinaryPrimitives.ReadInt64LittleEndian(control.Span[9..]), BinaryPrimitives.ReadInt64LittleEndian(control.Span[17..]),
                    BinaryPrimitives.ReadInt64LittleEndian(control.Span[25..]));
                if (terminal.RecordCount != records || terminal.TotalPlaintextLength != bytes || terminal.TotalContentChunkCount != chunks ||
                    terminal.CompleteEncodedPackLength != encoded || encoded != checked(106 + 104 * records + bytes + 5 * chunks)) throw Invalid();
                token.ThrowIfCancellationRequested();
                var eof = copiedInput(control[..1], token); actualInput = eof; ArgumentNullException.ThrowIfNull(eof);
                var extra = await eof.ConfigureAwait(false);
                if (extra != 0) throw Invalid();
                KnownSummary = new(header, terminal); ended = true; return null;
            }
            if (control.Span[0] != 1) throw Invalid();
            await ExactAsync(copiedInput, control.Slice(1, 14), token).ConfigureAwait(false);
            var record = new ProfileTransferAssetRecordHeader(BinaryPrimitives.ReadInt64LittleEndian(control.Span[1..]),
                (ProfileTransferAssetType)control.Span[9], (ProfileTransferAssetReferenceDisposition)control.Span[10],
                BinaryPrimitives.ReadInt32LittleEndian(control.Span[11..]));
            ValidateRecord(header.Root, record); if (record.RecordOrdinal != records) throw Invalid();
            long recordBytes = 0, recordChunks = 0; var shortChunk = false;
            while (true)
            {
                await ExactAsync(copiedInput, control[..1], token).ConfigureAwait(false);
                if (control.Span[0] == 3) break;
                if (control.Span[0] != 2 || shortChunk) throw Invalid();
                await ExactAsync(copiedInput, control.Slice(1, 4), token).ConfigureAwait(false);
                var count = BinaryPrimitives.ReadInt32LittleEndian(control.Span[1..]); if (count is <= 0 or > ChunkBytes) throw Invalid();
                await ExactAsync(copiedInput, chunk[..count], token).ConfigureAwait(false);
                actualSink = copiedContent(record, chunk[..count], token); ArgumentNullException.ThrowIfNull(actualSink);
                await actualSink.ConfigureAwait(false);
                recordBytes = Add(recordBytes, count); recordChunks = checked(recordChunks + 1); shortChunk = count < ChunkBytes;
            }
            await ExactAsync(copiedInput, control.Slice(1, 88), token).ConfigureAwait(false);
            var text = AsciiText(control.Slice(25, 64));
            var observed = new ProfileTransferAssetRecordTerminal(BinaryPrimitives.ReadInt64LittleEndian(control.Span[1..]),
                BinaryPrimitives.ReadInt64LittleEndian(control.Span[9..]), BinaryPrimitives.ReadInt64LittleEndian(control.Span[17..]), text);
            if (observed.RecordOrdinal != record.RecordOrdinal || observed.ActualPlaintextLength != recordBytes ||
                observed.ActualContentChunkCount != recordChunks || recordChunks != Chunks(recordBytes) || !Hex(observed.PlaintextSha256)) throw Invalid();
            var digestTask = actualComputedSha256(record, token); actualDigest = digestTask; ArgumentNullException.ThrowIfNull(digestTask);
            var digest = await digestTask.ConfigureAwait(false); if (!Hex(digest) || !string.Equals(digest, observed.PlaintextSha256, StringComparison.Ordinal)) throw Invalid();
            bytes = Add(bytes, recordBytes); chunks = checked(chunks + recordChunks); records = checked(records + 1);
            return new ProfileTransferAssetRecordSummary(record, observed);
        }, token);
        private async Task ExactAsync(Func<Memory<byte>, CancellationToken, Task<int>> input, Memory<byte> destination, CancellationToken token)
        {
            ArgumentNullException.ThrowIfNull(input); var offset = 0;
            while (offset < destination.Length)
            {
                token.ThrowIfCancellationRequested(); var actual = input(destination[offset..], token); actualInput = actual; ArgumentNullException.ThrowIfNull(actual);
                var amount = await actual.ConfigureAwait(false); if (amount <= 0 || amount > destination.Length - offset) throw Invalid();
                offset += amount; encoded = Add(encoded, amount);
            }
        }
        private Task<T> RunAsync<T>(Func<Task<T>> body, CancellationToken token)
        {
            TaskCompletionSource start; Task<T> actual;
            lock (gate)
            {
                token.ThrowIfCancellationRequested(); if (busy || first is not null || actualCommand is { IsCompleted: false }) throw Invalid();
                start = new(TaskCreationOptions.RunContinuationsAsynchronously); actual = RunActualAsync(start.Task, body); busy = true; actualCommand = actual;
            }
            start.TrySetResult(); return actual;
        }
        private async Task<T> RunActualAsync<T>(Task start, Func<Task<T>> body)
        {
            try { await start.ConfigureAwait(false); return await body().ConfigureAwait(false); }
            catch (Exception error) { lock (gate) first ??= error; throw; }
            finally { lock (gate) busy = false; }
        }
    }
}
