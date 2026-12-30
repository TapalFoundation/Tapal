using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Tapal.Data.Store.Blob;

internal static partial class AuthenticatedBlobFileCodec
{
    // Only the actual privately Store-issued writer supplies this receiver.
    // Existing EncryptAsync/ReadAsync/public atomic writers remain unchanged.
    internal static async Task<AuthenticatedBlobWriteResult> WriteOwnedStagingAsync(
        AttachmentBlobStore.StagingPublication owned, CancellationToken token)
    {
        try
        {
            owned.RequireCurrent();
            var hash = await owned.ContentHash.CreateAsync(() => IncrementalHash.CreateHash(HashAlgorithmName.SHA256)).ConfigureAwait(false);
            AesGcm? cipher = null;
            if (owned.Encrypted)
            {
                cipher = await owned.PrepareCipherAsync(token).ConfigureAwait(false);
                CurrentMagic.CopyTo(owned.Header, 0);
                BinaryPrimitives.WriteInt32LittleEndian(owned.Header.AsSpan(8), ChunkSize);
                RandomNumberGenerator.Fill(owned.NoncePrefix);
                owned.NoncePrefix.CopyTo(owned.Header, 12);
                await owned.WriteCopiedAsync(owned.Header, token).ConfigureAwait(false);
                owned.NoncePrefix.CopyTo(owned.Nonce, 0);
                owned.BindingDigest.CopyTo(owned.Aad, 0);
            }
            uint index = 0; long total = 0;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var read = await owned.ReadActualInputAsync(token).ConfigureAwait(false);
                // The original selected MemoryStream behavior stays exact.
                // Target copied reads can be short: fill one fixed chunk before
                // emitting a record so the prepaid ciphertext bound is exact.
                if (owned.IsRestore)
                    while (read > 0 && read < ChunkSize)
                    {
                        var next = await owned.ReadActualInputAsync(read, token).ConfigureAwait(false);
                        if (next < 0 || next > ChunkSize - read) throw new InvalidDataException("Invalid copied restore read length.");
                        if (next == 0) break;
                        read = checked(read + next);
                    }
                if (read < 0 || read > ChunkSize) throw new InvalidDataException("The memory source returned an invalid read length.");
                if (read == 0)
                {
                    if (cipher is not null) await WriteOwnedRecordAsync(owned, cipher, index,
                        owned.Terminal, AuthenticatedTerminalLength, token).ConfigureAwait(false);
                    if (hash.GetHashAndReset(owned.ContentDigest) != 32) throw new InvalidDataException("The actual content hash did not return SHA256.");
                    var known = new AuthenticatedBlobWriteResult(total, Convert.ToHexStringLower(owned.ContentDigest));
                    owned.KnownContent = known; // Actual EOF knowledge before physical cleanup or observers.
                    return known;
                }
                hash.AppendData(owned.Plaintext.AsSpan(0, read));
                total = checked(total + read);
                if (cipher is null) await owned.WriteCopiedAsync(owned.Plaintext.AsMemory(0, read), token).ConfigureAwait(false);
                else
                {
                    await WriteOwnedRecordAsync(owned, cipher, index, owned.Plaintext.AsMemory(0, read), read, token).ConfigureAwait(false);
                    if (index == uint.MaxValue) throw new InvalidDataException("The mailbox blob is too large to encrypt safely.");
                    index++;
                }
            }
        }
        catch (Exception error) { owned.RecordBody(error); throw; }
    }

    private static async Task WriteOwnedRecordAsync(AttachmentBlobStore.StagingPublication owned,
        AesGcm cipher, uint index, ReadOnlyMemory<byte> plain, int declaredLength, CancellationToken token)
    {
        owned.RequireCurrent();
        BinaryPrimitives.WriteUInt32BigEndian(owned.Nonce.AsSpan(NoncePrefixSize), index);
        BinaryPrimitives.WriteUInt32BigEndian(owned.Aad.AsSpan(BindingHashSize), index);
        BinaryPrimitives.WriteInt32BigEndian(owned.Aad.AsSpan(BindingHashSize + sizeof(uint)), declaredLength);
        cipher.Encrypt(owned.Nonce, plain.Span, owned.Ciphertext.AsSpan(0, plain.Length), owned.Tag, owned.Aad);
        BinaryPrimitives.WriteInt32LittleEndian(owned.Integer, declaredLength);
        await owned.WriteCopiedAsync(owned.Integer, token).ConfigureAwait(false);
        await owned.WriteCopiedAsync(owned.Ciphertext.AsMemory(0, plain.Length), token).ConfigureAwait(false);
        await owned.WriteCopiedAsync(owned.Tag, token).ConfigureAwait(false);
    }
}
