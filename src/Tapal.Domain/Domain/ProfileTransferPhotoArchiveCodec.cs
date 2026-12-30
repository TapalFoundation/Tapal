using System.Buffers.Binary;
using System.Runtime.ExceptionServices;
using System.Text;
using Tapal.Core.Contracts;

namespace Tapal.Core.Domain;

/// <summary>Closed inert photo metadata framing. Source, RecordProducer and
/// projection custody are retained by the actual caller before invocation.</summary>
public static class ProfileTransferPhotoArchiveCodec
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly string[] Names = ["AccountId", "ProviderProfileId", "ContactId", "ExternalUid",
        "ContentType", "ByteLength", "CachedAtUtc", "ExpiresAtUtc", "ContentSha256",
        "AccountIncarnationId", "WriterGeneration", "ProviderPrincipalWitness", "SourcePhotoUri"];
    private static ProfileTransferPhotoFieldKind Kind(int index) => index switch
    { 5 => ProfileTransferPhotoFieldKind.Integer, 6 or 7 => ProfileTransferPhotoFieldKind.Timestamp,
        >= 9 => ProfileTransferPhotoFieldKind.Excluded, _ => ProfileTransferPhotoFieldKind.Text };

    public static long Measure(ProfileTransferPhotoArchiveData data, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (data.Fields.Count != Names.Length) throw Invalid();
        long size = 9; // TPPH0001, fixed field count.
        for (var i = 0; i < Names.Length; i++)
        {
            token.ThrowIfCancellationRequested(); var field = data.Fields[i] ?? throw Invalid();
            if (field.Name != Names[i] || field.Kind != Kind(i) || !Enum.IsDefined(field.Presence)) throw Invalid();
            size = checked(size + 2); // Exact ordinal and observed presence, including omissions.
            switch (field.Kind)
            {
                case ProfileTransferPhotoFieldKind.Text:
                    if (field.Integer != 0 || field.Timestamp != default) throw Invalid();
                    if (field.Presence is ProfileTransferPhotoPresence.Absent or ProfileTransferPhotoPresence.Null)
                    { if (field.Text is not null) throw Invalid(); size = checked(size + 8); }
                    else
                    {
                        if (field.Text is null || (field.Presence == ProfileTransferPhotoPresence.Empty) != (field.Text.Length == 0)) throw Invalid();
                        size = checked(size + 8 + Utf8.GetByteCount(field.Text));
                    }
                    if (i is 0 or 1 or 2 or 4 && string.IsNullOrWhiteSpace(field.Text)) throw Invalid();
                    if (i == 8 && field.Text is not null && (field.Text.Length != 64 ||
                        !field.Text.All(static c => c is >= '0' and <= '9' or >= 'a' and <= 'f'))) throw Invalid();
                    break;
                case ProfileTransferPhotoFieldKind.Integer:
                    if (field.Text is not null || field.Timestamp != default || field.Presence != ProfileTransferPhotoPresence.Present ||
                        field.Integer is <= 0 or > 5 * 1024 * 1024) throw Invalid();
                    size = checked(size + 4); break;
                case ProfileTransferPhotoFieldKind.Timestamp:
                    if (field.Text is not null || field.Integer != 0 || field.Presence is ProfileTransferPhotoPresence.Null or ProfileTransferPhotoPresence.Empty ||
                        field.Presence == ProfileTransferPhotoPresence.Absent && field.Timestamp != default) throw Invalid();
                    size = checked(size + 10); break;
                case ProfileTransferPhotoFieldKind.Excluded:
                    // A nonempty SourcePhotoUri needs a genuine scoped relation
                    // policy. Presence alone cannot silently discard that history.
                    if (i == 12 && field.Presence == ProfileTransferPhotoPresence.Present)
                        throw new InvalidOperationException("The authenticated photo source URI requires scoped archival resolution.");
                    if (field.Text is not null || field.Integer != 0 || field.Timestamp != default) throw Invalid();
                    break;
                default: throw Invalid();
            }
        }
        if (data.Fields[7].Timestamp < data.Fields[6].Timestamp) throw Invalid();
        return size; // Length is data, not source/output admission.
    }

    public static async Task<long> WriteStreamingAsync(ProfileTransferDocumentProjection actualProjection,
        ProfileTransferPhotoArchiveData data, Func<ReadOnlyMemory<byte>, CancellationToken, Task> copiedSink,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(actualProjection); ArgumentNullException.ThrowIfNull(copiedSink);
        long measured = 0, written = 0;
        await actualProjection.ConsumeAsync(async () =>
        {
            measured = Measure(data, token); // Complete immutable preflight before the first sink.
            var writer = new Writer(actualProjection.Memory.AllocateBytes(65536), copiedSink, token);
            foreach (var value in "TPPH0001") await writer.ByteAsync((byte)value).ConfigureAwait(false);
            await writer.ByteAsync(13).ConfigureAwait(false);
            for (var i = 0; i < Names.Length; i++)
            {
                var field = data.Fields[i]; await writer.ByteAsync((byte)i).ConfigureAwait(false);
                await writer.ByteAsync((byte)field.Presence).ConfigureAwait(false);
                if (field.Kind == ProfileTransferPhotoFieldKind.Text)
                {
                    await writer.IntegerAsync(field.Text is null ? -1 : Utf8.GetByteCount(field.Text), 8).ConfigureAwait(false);
                    if (field.Text is not null) await writer.TextAsync(field.Text).ConfigureAwait(false);
                }
                else if (field.Kind == ProfileTransferPhotoFieldKind.Integer)
                    await writer.IntegerAsync(field.Integer, 4).ConfigureAwait(false);
                else if (field.Kind == ProfileTransferPhotoFieldKind.Timestamp)
                {
                    await writer.IntegerAsync(field.Timestamp.Ticks, 8).ConfigureAwait(false);
                    await writer.IntegerAsync((short)field.Timestamp.Offset.TotalMinutes, 2).ConfigureAwait(false);
                }
            }
            written = await writer.FinishAsync().ConfigureAwait(false);
            if (written != measured) throw Invalid();
        }).ConfigureAwait(false);
        return written;
    }

    public static ProfileTransferPhotoArchiveData Decode(ProfileTransferDocumentProjection actualProjection,
        ReadOnlyMemory<byte> actualHeldInput, CancellationToken token) => actualProjection.RunCapture(() =>
    {
        var reader = new Reader(actualProjection, actualHeldInput);
        if (!reader.Take(8).SequenceEqual("TPPH0001"u8) || reader.Byte() != 13) throw Invalid();
        var fields = new ProfileTransferPhotoArchiveField[13];
        for (var i = 0; i < fields.Length; i++)
        {
            token.ThrowIfCancellationRequested(); if (reader.Byte() != i) throw Invalid();
            var presence = (ProfileTransferPhotoPresence)reader.Byte(); string? text = null;
            var integer = 0; DateTimeOffset date = default;
            if (Kind(i) == ProfileTransferPhotoFieldKind.Text) text = reader.Text();
            else if (Kind(i) == ProfileTransferPhotoFieldKind.Integer) integer = reader.Int32();
            else if (Kind(i) == ProfileTransferPhotoFieldKind.Timestamp)
                date = new DateTimeOffset(reader.Int64(), TimeSpan.FromMinutes(reader.Int16()));
            fields[i] = new(Names[i], Kind(i), presence, text, integer, date);
        }
        if (!reader.End) throw Invalid(); var data = new ProfileTransferPhotoArchiveData(fields);
        _ = Measure(data, token); actualProjection.RememberActualProducedData(data); return data;
    });

    private sealed class Writer(byte[] chunk, Func<ReadOnlyMemory<byte>, CancellationToken, Task> sink, CancellationToken token)
    {
        private int used; private long length; private Task? actualWrite;
        internal async Task ByteAsync(byte value) { if (used == chunk.Length) await FlushAsync().ConfigureAwait(false); chunk[used++] = value; }
        internal async Task IntegerAsync(long value, int width)
        {
            for (var i = 0; i < width; i++) await ByteAsync((byte)(value >> (8 * i))).ConfigureAwait(false);
        }
        internal async Task BytesAsync(ReadOnlyMemory<byte> bytes)
        {
            var offset = 0;
            while (offset < bytes.Length)
            {
                token.ThrowIfCancellationRequested(); if (used == chunk.Length) await FlushAsync().ConfigureAwait(false);
                var amount = Math.Min(chunk.Length - used, bytes.Length - offset);
                bytes.Span.Slice(offset, amount).CopyTo(chunk.AsSpan(used)); used += amount; offset += amount;
            }
        }
        internal async Task TextAsync(string text)
        {
            var offset = 0;
            while (offset < text.Length)
            {
                token.ThrowIfCancellationRequested(); if (chunk.Length - used < 4) await FlushAsync().ConfigureAwait(false);
                var chars = Math.Min((chunk.Length - used) / 3, text.Length - offset);
                if (chars < text.Length - offset && char.IsHighSurrogate(text[offset + chars - 1])) chars--;
                if (chars == 0) chars = 2; // One prevalidated surrogate pair, at least four free bytes.
                used += Utf8.GetBytes(text.AsSpan(offset, chars), chunk.AsSpan(used)); offset += chars;
            }
        }
        private async Task FlushAsync()
        {
            if (used == 0) return; token.ThrowIfCancellationRequested();
            actualWrite = sink(chunk.AsMemory(0, used), token) ?? throw Invalid();
            await actualWrite.ConfigureAwait(false); length = checked(length + used); used = 0;
        }
        internal async Task<long> FinishAsync() { await FlushAsync().ConfigureAwait(false); return length; }
    }
    private sealed class Reader(ProfileTransferDocumentProjection owner, ReadOnlyMemory<byte> input)
    {
        private int position;
        internal ReadOnlySpan<byte> Take(int size)
        { if (size < 0 || size > input.Length - position) throw Invalid(); var value = input.Span.Slice(position, size); position += size; return value; }
        internal byte Byte() => Take(1)[0];
        internal short Int16() => BinaryPrimitives.ReadInt16LittleEndian(Take(2));
        internal int Int32() => BinaryPrimitives.ReadInt32LittleEndian(Take(4));
        internal long Int64() => BinaryPrimitives.ReadInt64LittleEndian(Take(8));
        internal string? Text()
        {
            var size = Int64(); if (size == -1) return null;
            if (size < 0 || size > input.Length - position) throw Invalid();
            var bytes = Take(checked((int)size)); var chars = owner.AllocateCharacters(Utf8.GetCharCount(bytes));
            Exception? first = null; string? result = null;
            try { Utf8.GetChars(bytes, chars); result = new string(chars); }
            catch (Exception error) { first = error; owner.RecordBodyFailure(error); }
            finally { try { owner.RetireTemporary(chars); } catch (Exception error) { first ??= error; } }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw(); return result!;
        }
        internal bool End => position == input.Length;
    }
    private static InvalidDataException Invalid() => new("The closed inert photo metadata archive is invalid or incomplete.");
}
