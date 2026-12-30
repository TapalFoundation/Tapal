using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Tapal.Data.Store.Blob;

internal static partial class AuthenticatedBlobFileCodec
{
    private const int BindingHashSize = 32;

    internal static bool HasRecognizedMagic(ReadOnlySpan<byte> prefix) =>
        prefix.SequenceEqual(CurrentMagic) || prefix.SequenceEqual(LegacyMagic);

    /// <summary>
    /// Streams verified clear chunks to an unpublished destination and returns
    /// only after authenticated terminal validation and physical EOF.
    /// </summary>
    internal static async Task<long> CopyAuthenticatedToAsync(
        Stream input,
        Stream destination,
        byte[] key,
        string binding,
        int maximumPlaintextBytes,
        CancellationToken cancellationToken,
        Action<long, int>? reserveOwnership = null,
        ProfilePhysicalResourceLoan? actualLoan = null)
    {
        reserveOwnership?.Invoke(checked(131164L + Encoding.UTF8.GetByteCount(binding) + 16384L), 256);
        var magic = new byte[CurrentMagic.Length];
        var encodedChunkSize = new byte[sizeof(int)];
        var noncePrefix = new byte[NoncePrefixSize];
        var encodedLength = new byte[sizeof(int)];
        var ciphertext = new byte[ChunkSize];
        var clear = new byte[ChunkSize];
        var tag = new byte[TagSize];
        var nonce = new byte[NonceSize];
        var associatedData = new byte[BindingHashSize + sizeof(uint) + sizeof(int)];
        var bindingBytes = Encoding.UTF8.GetBytes(binding);
        try
        {
            await input.ReadExactlyAsync(magic, cancellationToken);
            var usesAuthenticatedTerminal = magic.AsSpan().SequenceEqual(CurrentMagic);
            if (!usesAuthenticatedTerminal && !magic.AsSpan().SequenceEqual(LegacyMagic))
                throw new InvalidDataException("The selected raw source has an invalid encrypted format.");
            if (!usesAuthenticatedTerminal && OperatingSystem.IsAndroid())
                throw new InvalidDataException("The selected raw source uses an unsupported legacy encrypted format.");

            await input.ReadExactlyAsync(encodedChunkSize, cancellationToken);
            var declaredChunkSize = BinaryPrimitives.ReadInt32LittleEndian(encodedChunkSize);
            if (declaredChunkSize is <= 0 or > ChunkSize)
                throw new InvalidDataException("The selected raw source has an invalid encrypted chunk size.");
            await input.ReadExactlyAsync(noncePrefix, cancellationToken);
            noncePrefix.CopyTo(nonce, 0);
            SHA256.HashData(bindingBytes, associatedData.AsSpan(0, BindingHashSize));

            using var aesPhysicalScope = ProfilePhysicalResourceScope<AesGcm>.Create(
                () => new AesGcm(key, TagSize), actualLoan ?? ProfileMutationDomain.CurrentPhysicalResources);
            var aes = aesPhysicalScope.Value;
            try
            {
                long total = 0;
                var chunkIndex = 0u;
                while (true)
                {
                    await input.ReadExactlyAsync(encodedLength, cancellationToken);
                    var length = BinaryPrimitives.ReadInt32LittleEndian(encodedLength);
                    if (length > ChunkSize ||
                        (usesAuthenticatedTerminal && length < AuthenticatedTerminalLength) ||
                        (!usesAuthenticatedTerminal && length < 0) ||
                        (usesAuthenticatedTerminal && length == 0))
                        throw new InvalidDataException("The selected raw source has an invalid encrypted record length.");

                    var isTerminal = usesAuthenticatedTerminal
                        ? length == AuthenticatedTerminalLength
                        : length == 0;
                    if (!isTerminal && length > maximumPlaintextBytes - total)
                        throw new InvalidDataException("The selected raw source exceeds the recovery limit.");

                    var encryptedLength = usesAuthenticatedTerminal && isTerminal
                        ? TerminalMarker.Length
                        : length;
                    await input.ReadExactlyAsync(ciphertext.AsMemory(0, encryptedLength), cancellationToken);
                    await input.ReadExactlyAsync(tag, cancellationToken);
                    BinaryPrimitives.WriteUInt32BigEndian(nonce.AsSpan(NoncePrefixSize), chunkIndex);
                    BinaryPrimitives.WriteUInt32BigEndian(
                        associatedData.AsSpan(BindingHashSize), chunkIndex);
                    BinaryPrimitives.WriteInt32BigEndian(
                        associatedData.AsSpan(BindingHashSize + sizeof(uint)), length);
                    aes.Decrypt(nonce, ciphertext.AsSpan(0, encryptedLength), tag,
                        clear.AsSpan(0, encryptedLength), associatedData);

                    if (isTerminal)
                    {
                        if (usesAuthenticatedTerminal &&
                            !clear.AsSpan(0, encryptedLength).SequenceEqual(TerminalMarker))
                            throw new InvalidDataException("The selected raw source has an invalid terminal record.");
                        if (await input.ReadAsync(tag.AsMemory(0, 1), cancellationToken) != 0)
                            throw new InvalidDataException("The selected raw source has trailing data.");
                        return total;
                    }

                    await destination.WriteAsync(clear.AsMemory(0, length), cancellationToken);
                    total += length;
                    CryptographicOperations.ZeroMemory(clear.AsSpan(0, length));
                    CryptographicOperations.ZeroMemory(ciphertext.AsSpan(0, length));
                    if (chunkIndex == uint.MaxValue)
                        throw new InvalidDataException("The selected raw source has too many records.");
                    chunkIndex++;
                }

            }
            catch (Exception physicalBodyFailure)
            { aesPhysicalScope.RecordBodyFailure(physicalBodyFailure); throw; }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(magic);
            CryptographicOperations.ZeroMemory(encodedChunkSize);
            CryptographicOperations.ZeroMemory(noncePrefix);
            CryptographicOperations.ZeroMemory(encodedLength);
            CryptographicOperations.ZeroMemory(ciphertext);
            CryptographicOperations.ZeroMemory(clear);
            CryptographicOperations.ZeroMemory(tag);
            CryptographicOperations.ZeroMemory(nonce);
            CryptographicOperations.ZeroMemory(associatedData);
            CryptographicOperations.ZeroMemory(bindingBytes);
        }
    }
}
