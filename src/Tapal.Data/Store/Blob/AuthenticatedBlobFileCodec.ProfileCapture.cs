using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Tapal.Data.Store.Blob;

internal static partial class AuthenticatedBlobFileCodec
{
    // Implemented only by the two concrete pre-retained Store owners in this
    // assembly. No caller stream/delegate can replace source or output custody.
    internal interface IProfileCaptureInput
    {
        long? ExpectedLength { get; }
        long MaximumLength { get; }
        bool ZeroConsumedChunks { get; }
        bool RequireCurrentAuthenticatedFormat => false;
        byte[] Prefix { get; } byte[] Integer { get; } byte[] NoncePrefix { get; } byte[] Nonce { get; }
        byte[] Aad { get; } byte[] BindingDigest { get; } byte[] Ciphertext { get; } byte[] Plaintext { get; }
        byte[] Tag { get; } byte[] Trailing { get; } byte[] Digest { get; }
        AttachmentBlobStore.ManagedBlobCaptureFact? KnownContent { set; }
        void RequireSource(FileStream exact);
        long SourceLength(FileStream exact);
        void ResetSource(FileStream exact);
        Task<int> ReadAsync(FileStream exact, Memory<byte> destination, CancellationToken token);
        Task WriteAsync(ReadOnlyMemory<byte> bytes, CancellationToken token);
        Task<AesGcm> ReadExistingCipherAsync(string binding, CancellationToken token);
        void RecordBody(Exception error); void RecordRetirement(Exception error);
    }

    /// <summary>
    /// Existing content only, under the exact Store-bound retained producer.
    /// Writes verified chunks only to that producer's issued copied-stage sink.
    /// No migration, key generation, ordinary reader or output publication.
    /// </summary>
    internal static async Task<AttachmentBlobStore.ManagedBlobCaptureFact> CopyProfileCaptureAsync(
        AttachmentBlobStore.BlobCaptureOwner owned, FileStream source, string binding,
        bool encryptAtRest, IncrementalHash hash, CancellationToken token)
    {
        owned.CodecInput = new AttachmentBlobStore.NamedProfileCaptureInput(owned);
        return await CopyBorrowedProfileCaptureAsync(owned.CodecInput, source, binding, encryptAtRest, hash, token).ConfigureAwait(false);
    }

    internal static async Task<AttachmentBlobStore.ManagedBlobCaptureFact> CopyBorrowedProfileCaptureAsync(
        IProfileCaptureInput owned, FileStream source, string binding,
        bool encryptAtRest, IncrementalHash hash, CancellationToken token)
    {
        try
        {
            owned.RequireSource(source);
            var prefix = owned.Prefix!;
            var prefixLength = 0;
            while (prefixLength < prefix.Length)
            {
                var amount = await owned.ReadAsync(source, prefix.AsMemory(prefixLength), token).ConfigureAwait(false);
                if (amount == 0) break;
                if (amount < 0 || amount > prefix.Length - prefixLength) throw Invalid();
                prefixLength += amount;
            }
            var current = prefixLength == CurrentMagic.Length && prefix.AsSpan().SequenceEqual(CurrentMagic);
            var legacy = prefixLength == LegacyMagic.Length && prefix.AsSpan().SequenceEqual(LegacyMagic);
            if (owned.RequireCurrentAuthenticatedFormat && (!encryptAtRest || !current)) throw Invalid();
            if (!encryptAtRest || (!current && !legacy))
            {
                owned.ResetSource(source); // The same admitted descriptor, never a path reopen/migration.
                var length = owned.SourceLength(source);
                if (length < 0 || length > owned.MaximumLength || owned.ExpectedLength is { } expected && length != expected) throw LengthMismatch();
                long observed = 0;
                while (observed < length)
                {
                    token.ThrowIfCancellationRequested();
                    var count = (int)Math.Min(ChunkSize, length - observed);
                    var amount = await owned.ReadAsync(source, owned.Plaintext!.AsMemory(0, count), token).ConfigureAwait(false);
                    if (amount <= 0 || amount > count) throw new EndOfStreamException("The managed blob source is truncated.");
                    hash.AppendData(owned.Plaintext!.AsSpan(0, amount));
                    await owned.WriteAsync(owned.Plaintext.AsMemory(0, amount), token).ConfigureAwait(false);
                    observed = checked(observed + amount);
                    ZeroUsed(owned, owned.Plaintext, amount);
                }
                await RequirePhysicalEofAsync(owned, source, token).ConfigureAwait(false);
                return ContentFact(owned, hash, observed, 0, false);
            }
            if (legacy && OperatingSystem.IsAndroid())
                throw new InvalidDataException("The selected raw source uses an unsupported legacy encrypted format.");
            await ReadExactAsync(owned, source, owned.Integer!, token).ConfigureAwait(false);
            var declaredChunkSize = BinaryPrimitives.ReadInt32LittleEndian(owned.Integer);
            if (declaredChunkSize is <= 0 or > ChunkSize)
                throw new InvalidDataException("The selected raw source has an invalid encrypted chunk size.");
            await ReadExactAsync(owned, source, owned.NoncePrefix!, token).ConfigureAwait(false);
            var aes = await owned.ReadExistingCipherAsync(binding, token).ConfigureAwait(false);
            owned.NoncePrefix!.CopyTo(owned.Nonce!, 0);
            owned.BindingDigest!.CopyTo(owned.Aad!, 0);
            long total = 0; var chunkIndex = 0u;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                await ReadExactAsync(owned, source, owned.Integer!, token).ConfigureAwait(false);
                var length = BinaryPrimitives.ReadInt32LittleEndian(owned.Integer);
                if (length > ChunkSize || (current && length < AuthenticatedTerminalLength) ||
                    (legacy && length < 0) || (current && length == 0))
                    throw new InvalidDataException("The selected raw source has an invalid encrypted record length.");
                var terminal = current ? length == AuthenticatedTerminalLength : length == 0;
                if (!terminal && length > owned.MaximumLength - total) throw LengthMismatch();
                var encryptedLength = current && terminal ? TerminalMarker.Length : length;
                await ReadExactAsync(owned, source, owned.Ciphertext!.AsMemory(0, encryptedLength), token).ConfigureAwait(false);
                await ReadExactAsync(owned, source, owned.Tag!, token).ConfigureAwait(false);
                BinaryPrimitives.WriteUInt32BigEndian(owned.Nonce!.AsSpan(NoncePrefixSize), chunkIndex);
                BinaryPrimitives.WriteUInt32BigEndian(owned.Aad!.AsSpan(BindingHashSize), chunkIndex);
                BinaryPrimitives.WriteInt32BigEndian(owned.Aad.AsSpan(BindingHashSize + sizeof(uint)), length);
                aes.Decrypt(owned.Nonce, owned.Ciphertext!.AsSpan(0, encryptedLength), owned.Tag!,
                    owned.Plaintext!.AsSpan(0, encryptedLength), owned.Aad);
                if (terminal)
                {
                    if (current && !owned.Plaintext.AsSpan(0, encryptedLength).SequenceEqual(TerminalMarker))
                        throw new InvalidDataException("The selected raw source has an invalid terminal record.");
                    await RequirePhysicalEofAsync(owned, source, token).ConfigureAwait(false);
                    if (owned.ExpectedLength is { } expected && total != expected) throw LengthMismatch();
                    return ContentFact(owned, hash, total, current ? 2 : 1, true);
                }
                hash.AppendData(owned.Plaintext.AsSpan(0, length));
                await owned.WriteAsync(owned.Plaintext.AsMemory(0, length), token).ConfigureAwait(false);
                total = checked(total + length);
                ZeroUsed(owned, owned.Plaintext, length); ZeroUsed(owned, owned.Ciphertext, length);
                if (chunkIndex == uint.MaxValue)
                    throw new InvalidDataException("The selected raw source has too many records.");
                chunkIndex++;
            }
        }
        catch (Exception error) { owned.RecordBody(error); throw; }
    }

    private static async Task ReadExactAsync(IProfileCaptureInput owned,
        FileStream source, Memory<byte> destination, CancellationToken token)
    {
        var offset = 0;
        while (offset < destination.Length)
        {
            var amount = await owned.ReadAsync(source, destination[offset..], token).ConfigureAwait(false);
            if (amount <= 0 || amount > destination.Length - offset)
                throw new EndOfStreamException("The managed blob encrypted source is truncated.");
            offset += amount;
        }
    }
    private static async Task RequirePhysicalEofAsync(IProfileCaptureInput owned,
        FileStream source, CancellationToken token)
    {
        if (await owned.ReadAsync(source, owned.Trailing!, token).ConfigureAwait(false) != 0)
            throw new InvalidDataException("The selected raw source has trailing data.");
    }
    private static AttachmentBlobStore.ManagedBlobCaptureFact ContentFact(
        IProfileCaptureInput owned, IncrementalHash hash, long length, int format, bool authenticated)
    {
        var amount = hash.GetHashAndReset(owned.Digest!);
        if (amount != 32) throw Invalid();
        var fact = new AttachmentBlobStore.ManagedBlobCaptureFact(length,
            Convert.ToHexStringLower(owned.Digest!), format, authenticated);
        owned.KnownContent = fact; // Actual EOF/hash knowledge before later cleanup; never effect authority.
        return fact;
    }
    private static void ZeroUsed(IProfileCaptureInput owned, byte[] actual, int count)
    {
        if (!owned.ZeroConsumedChunks) return;
        try { CryptographicOperations.ZeroMemory(actual.AsSpan(0, count)); }
        catch (Exception error) { owned.RecordRetirement(error); throw; }
    }
    private static InvalidDataException Invalid() => new("The admitted managed blob source could not be confirmed.");
    private static InvalidDataException LengthMismatch() => new("The managed blob plaintext does not match its source-plan length.");
}
