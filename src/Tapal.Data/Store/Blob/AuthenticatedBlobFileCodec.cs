using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Tapal.Data.Store.Blob;

internal sealed record AuthenticatedBlobWriteResult(long PlaintextLength, string Sha256Hash);

internal static class AuthenticatedBlobFileCodec
{
    private const int ChunkSize = 64 * 1024;
    private const int NoncePrefixSize = 8;
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private static readonly byte[] Magic = "TAPBLB01"u8.ToArray();

    public static bool IsEncryptedFile(string path)
    {
        if (!File.Exists(path) || new FileInfo(path).Length < Magic.Length)
        {
            return false;
        }

        Span<byte> prefix = stackalloc byte[Magic.Length];
        using var stream = File.OpenRead(path);
        return stream.Read(prefix) == prefix.Length && prefix.SequenceEqual(Magic);
    }

    public static async Task<AuthenticatedBlobWriteResult> WriteAtomicallyAsync(
        string targetPath,
        Stream content,
        byte[] key,
        string binding,
        CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(targetPath)!;
        var temporaryPath = Path.Combine(
            directory,
            $".{Path.GetFileName(targetPath)}.{Guid.NewGuid():N}.tmp");
        try
        {
            Directory.CreateDirectory(directory);
            AuthenticatedBlobWriteResult result;
            await using (var output = new FileStream(
                             temporaryPath,
                             FileMode.CreateNew,
                             FileAccess.Write,
                             FileShare.None,
                             bufferSize: ChunkSize,
                             FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                RestrictPermissions(temporaryPath);
                result = await EncryptAsync(output, content, key, binding, cancellationToken);
                await output.FlushAsync(cancellationToken);
                output.Flush(flushToDisk: true);
            }

            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporaryPath, targetPath, overwrite: true);
            RestrictPermissions(targetPath);
            return result;
        }
        finally
        {
            TryDelete(temporaryPath);
        }
    }

    public static async Task<byte[]> ReadAsync(
        string path,
        byte[] key,
        string binding,
        CancellationToken cancellationToken)
    {
        await using var input = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: ChunkSize,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        var magic = new byte[Magic.Length];
        await input.ReadExactlyAsync(magic, cancellationToken);
        if (!magic.AsSpan().SequenceEqual(Magic))
        {
            throw new InvalidDataException("The mailbox blob does not use the authenticated format.");
        }

        var encodedChunkSize = new byte[sizeof(int)];
        await input.ReadExactlyAsync(encodedChunkSize, cancellationToken);
        var chunkSize = BinaryPrimitives.ReadInt32LittleEndian(encodedChunkSize);
        if (chunkSize is <= 0 or > ChunkSize)
        {
            throw new InvalidDataException("The mailbox blob chunk size is invalid.");
        }

        var noncePrefix = new byte[NoncePrefixSize];
        await input.ReadExactlyAsync(noncePrefix, cancellationToken);
        using var plaintext = new MemoryStream();
        using var aes = new AesGcm(key, TagSize);
        var chunkIndex = 0u;
        while (true)
        {
            var encodedLength = new byte[sizeof(int)];
            await input.ReadExactlyAsync(encodedLength, cancellationToken);
            var length = BinaryPrimitives.ReadInt32LittleEndian(encodedLength);
            if (length is < 0 or > ChunkSize)
            {
                throw new InvalidDataException("The mailbox blob record length is invalid.");
            }

            var ciphertext = new byte[length];
            var tag = new byte[TagSize];
            await input.ReadExactlyAsync(ciphertext, cancellationToken);
            await input.ReadExactlyAsync(tag, cancellationToken);
            var clear = new byte[length];
            try
            {
                aes.Decrypt(
                    Nonce(noncePrefix, chunkIndex),
                    ciphertext,
                    tag,
                    clear,
                    AssociatedData(binding, chunkIndex, length));
                if (length == 0)
                {
                    if (input.ReadByte() != -1)
                    {
                        throw new InvalidDataException("The mailbox blob has unauthenticated trailing data.");
                    }

                    return plaintext.ToArray();
                }

                if (plaintext.Length + length > int.MaxValue)
                {
                    throw new InvalidDataException("The mailbox blob is too large to open safely.");
                }

                await plaintext.WriteAsync(clear, cancellationToken);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(ciphertext);
                CryptographicOperations.ZeroMemory(clear);
                CryptographicOperations.ZeroMemory(tag);
            }

            if (chunkIndex == uint.MaxValue)
            {
                throw new InvalidDataException("The mailbox blob has too many records.");
            }

            chunkIndex++;
        }
    }

    private static async Task<AuthenticatedBlobWriteResult> EncryptAsync(
        Stream output,
        Stream content,
        byte[] key,
        string binding,
        CancellationToken cancellationToken)
    {
        await output.WriteAsync(Magic, cancellationToken);
        var encodedChunkSize = new byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(encodedChunkSize, ChunkSize);
        await output.WriteAsync(encodedChunkSize, cancellationToken);
        var noncePrefix = RandomNumberGenerator.GetBytes(NoncePrefixSize);
        await output.WriteAsync(noncePrefix, cancellationToken);

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var aes = new AesGcm(key, TagSize);
        var buffer = new byte[ChunkSize];
        var chunkIndex = 0u;
        long totalLength = 0;
        try
        {
            while (true)
            {
                var read = await content.ReadAsync(buffer, cancellationToken);
                if (read == 0)
                {
                    await WriteRecordAsync(
                        output,
                        aes,
                        binding,
                        noncePrefix,
                        chunkIndex,
                        ReadOnlyMemory<byte>.Empty,
                        cancellationToken);
                    break;
                }

                hash.AppendData(buffer, 0, read);
                totalLength = checked(totalLength + read);
                await WriteRecordAsync(
                    output,
                    aes,
                    binding,
                    noncePrefix,
                    chunkIndex,
                    buffer.AsMemory(0, read),
                    cancellationToken);
                if (chunkIndex == uint.MaxValue)
                {
                    throw new InvalidDataException("The mailbox blob is too large to encrypt safely.");
                }

                chunkIndex++;
            }

            return new AuthenticatedBlobWriteResult(
                totalLength,
                Convert.ToHexStringLower(hash.GetHashAndReset()));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(buffer);
        }
    }

    private static async Task WriteRecordAsync(
        Stream output,
        AesGcm aes,
        string binding,
        byte[] noncePrefix,
        uint chunkIndex,
        ReadOnlyMemory<byte> clear,
        CancellationToken cancellationToken)
    {
        var ciphertext = new byte[clear.Length];
        var tag = new byte[TagSize];
        try
        {
            aes.Encrypt(
                Nonce(noncePrefix, chunkIndex),
                clear.Span,
                ciphertext,
                tag,
                AssociatedData(binding, chunkIndex, clear.Length));
            var encodedLength = new byte[sizeof(int)];
            BinaryPrimitives.WriteInt32LittleEndian(encodedLength, clear.Length);
            await output.WriteAsync(encodedLength, cancellationToken);
            await output.WriteAsync(ciphertext, cancellationToken);
            await output.WriteAsync(tag, cancellationToken);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(ciphertext);
            CryptographicOperations.ZeroMemory(tag);
        }
    }

    private static byte[] Nonce(byte[] prefix, uint chunkIndex)
    {
        var nonce = new byte[NonceSize];
        prefix.CopyTo(nonce, 0);
        BinaryPrimitives.WriteUInt32BigEndian(nonce.AsSpan(NoncePrefixSize), chunkIndex);
        return nonce;
    }

    private static byte[] AssociatedData(string binding, uint chunkIndex, int length)
    {
        var bindingHash = SHA256.HashData(Encoding.UTF8.GetBytes(binding));
        var associatedData = new byte[bindingHash.Length + sizeof(uint) + sizeof(int)];
        bindingHash.CopyTo(associatedData, 0);
        BinaryPrimitives.WriteUInt32BigEndian(associatedData.AsSpan(bindingHash.Length), chunkIndex);
        BinaryPrimitives.WriteInt32BigEndian(
            associatedData.AsSpan(bindingHash.Length + sizeof(uint)),
            length);
        CryptographicOperations.ZeroMemory(bindingHash);
        return associatedData;
    }

    private static void RestrictPermissions(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }
}
