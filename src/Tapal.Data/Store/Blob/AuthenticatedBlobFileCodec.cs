using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Runtime.ExceptionServices;
using Tapal.Core.Contracts;

namespace Tapal.Data.Store.Blob;

internal sealed record AuthenticatedBlobWriteResult(long PlaintextLength, string Sha256Hash);

internal static partial class AuthenticatedBlobFileCodec
{
    // This opt-in contains observation only. Its actual caller/loan owns all
    // handles; a failed unreturned constructor remains a separate path hold.
    internal sealed class RestorePublicationCustody(SupportedRestoreFileEffectObservation observation)
    {
        internal string? TemporaryPath;
        internal bool FactoryAttempted, ActualReturned, MoveAttempted, Published, DeleteConfirmed;
        internal Exception? BodyFailure, CleanupFailure;
        internal void RecordBody(Exception error) => BodyFailure ??= error;
        internal void RecordCleanup(Exception error) => CleanupFailure ??= error;
        internal void RetainUnknown()
        {
            if (FactoryAttempted && !ActualReturned)
                observation.RetainUnconfirmedOriginalEffect(SupportedRestoreFileEffectUncertainty.ConstructorEffectUnconfirmed);
            if (MoveAttempted && !Published || ActualReturned && !Published && !DeleteConfirmed)
                observation.RetainUnconfirmedOriginalEffect(SupportedRestoreFileEffectUncertainty.TemporaryPathEffectUnconfirmed);
        }
    }
    private const int ChunkSize = 64 * 1024;
    private const int NoncePrefixSize = 8;
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private const int AuthenticatedTerminalLength = -1;
    private static readonly byte[] CurrentMagic = "TAPBLB02"u8.ToArray();
    private static readonly byte[] LegacyMagic = "TAPBLB01"u8.ToArray();
    private static readonly byte[] TerminalMarker = [0];

    public static bool IsEncryptedFile(string path) => IsEncryptedFileCore(path, requireListedEntry: false);

    // The first-key census already listed this entry. A later Exists(false)
    // cannot silently turn an I/O error or a race into proof of no ciphertext.
    internal static bool IsEncryptedFileForMissingKeyObservation(string path) =>
        IsEncryptedFileCore(path, requireListedEntry: true);

    private static bool IsEncryptedFileCore(string path, bool requireListedEntry)
    {
        if (requireListedEntry)
        {
            var attributes = File.GetAttributes(path);
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw new InvalidDataException("A mailbox blob entry is not an ordinary file; no encryption key was created.");
        }
        else if (!File.Exists(path))
        {
            return false;
        }
        if (new FileInfo(path).Length < CurrentMagic.Length)
        {
            return false;
        }

        Span<byte> prefix = stackalloc byte[CurrentMagic.Length];
        using var streamPhysicalScope = ProfilePhysicalResourceScope<FileStream>.Create(
            () => File.OpenRead(path), ProfileMutationDomain.CurrentPhysicalResources);
        var stream = streamPhysicalScope.Value;
        try
        {
            if (requireListedEntry) stream.ReadExactly(prefix);
            else if (stream.Read(prefix) != prefix.Length) return false;
            return prefix.SequenceEqual(CurrentMagic) || prefix.SequenceEqual(LegacyMagic);

        }
        catch (Exception physicalBodyFailure)
        { streamPhysicalScope.RecordBodyFailure(physicalBodyFailure); throw; }
    }

    public static bool IsCurrentEncryptedFile(string path)
    {
        if (!File.Exists(path) || new FileInfo(path).Length < CurrentMagic.Length)
        {
            return false;
        }

        Span<byte> prefix = stackalloc byte[CurrentMagic.Length];
        using var streamPhysicalScope = ProfilePhysicalResourceScope<FileStream>.Create(
            () => File.OpenRead(path), ProfileMutationDomain.CurrentPhysicalResources);
        var stream = streamPhysicalScope.Value;
        try
        {
            return stream.Read(prefix) == prefix.Length && prefix.SequenceEqual(CurrentMagic);

        }
        catch (Exception physicalBodyFailure)
        { streamPhysicalScope.RecordBodyFailure(physicalBodyFailure); throw; }
    }

    public static async Task<AuthenticatedBlobWriteResult> WriteAtomicallyAsync(
        string targetPath,
        Stream content,
        byte[] key,
        string binding,
        CancellationToken cancellationToken,
        bool overwrite = true,
        RestorePublicationCustody? restoreCustody = null)
    {
        var directory = Path.GetDirectoryName(targetPath)!;
        var temporaryPath = Path.Combine(
            directory,
            $".{Path.GetFileName(targetPath)}.{Guid.NewGuid():N}.tmp");
        var ownsTemporaryPath = false;
        if (restoreCustody is not null)
        {
            if (overwrite || restoreCustody.TemporaryPath is not null || temporaryPath.Length > 4096)
                throw new InvalidOperationException("The original restore publication is unavailable.");
            FreshProfilePhysicalClaim.RequirePrivateDirectory(directory);
            restoreCustody.TemporaryPath = temporaryPath; // exact original GUID path BEFORE factory
        }
        try
        {
            if (restoreCustody is null) Directory.CreateDirectory(directory);
            else FreshProfilePhysicalClaim.RequirePrivateDirectory(directory);
            AuthenticatedBlobWriteResult result;
            {
                var outputPhysicalScopeLoan = ProfileMutationDomain.CurrentPhysicalResources;
                await using var outputPhysicalScope = ProfilePhysicalResourceScope<FileStream>.Create(
                    () =>
                    {
                        if (restoreCustody is not null) restoreCustody.FactoryAttempted = true;
                        try
                        {
                            var actualFile = new FileStream(
                                temporaryPath,
                                FileMode.CreateNew,
                                FileAccess.Write,
                                FileShare.None,
                                bufferSize: ChunkSize,
                                FileOptions.Asynchronous | FileOptions.WriteThrough);
                            if (restoreCustody is not null) restoreCustody.ActualReturned = true;
                            if (outputPhysicalScopeLoan is not null) ownsTemporaryPath = true;
                            return actualFile;
                        }
                        catch (Exception error) { restoreCustody?.RecordBody(error); throw; }
                    }, outputPhysicalScopeLoan);
                var output = outputPhysicalScope.Value;
                try
                {
                    ownsTemporaryPath = true;
                    RestrictPermissions(temporaryPath);
                    result = await EncryptAsync(output, content, key, binding, cancellationToken);
                    await output.FlushAsync(cancellationToken);
                    output.Flush(flushToDisk: true);
                }
                catch (Exception physicalBodyFailure)
                { restoreCustody?.RecordBody(physicalBodyFailure); outputPhysicalScope.RecordBodyFailure(physicalBodyFailure); throw; }
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (restoreCustody is not null) restoreCustody.MoveAttempted = true;
            File.Move(temporaryPath, targetPath, overwrite);
            if (restoreCustody is not null) restoreCustody.Published = true; // only actual return, no callback
            ownsTemporaryPath = false;
            return result;
        }
        catch (Exception error) when (restoreCustody is not null)
        {
            if (ReferenceEquals(ProfileMutationDomain.CurrentPhysicalResources?.FirstRetirementFailure, error))
                restoreCustody.RecordCleanup(error);
            else restoreCustody.RecordBody(error);
            throw;
        }
        finally
        {
            if (restoreCustody is null)
            {
                if (ownsTemporaryPath) TryDelete(temporaryPath); // literal default swallow behavior
            }
            else
            {
                // Actual handle retirement above and path deletion below are
                // independent. Never delete an attempted/unreturned guessed file.
                if (ownsTemporaryPath && restoreCustody.ActualReturned)
                    try { File.Delete(temporaryPath); restoreCustody.DeleteConfirmed = true; }
                    catch (Exception error) { restoreCustody.RecordCleanup(error); }
                restoreCustody.RetainUnknown();
                if (restoreCustody.BodyFailure is { } body) ExceptionDispatchInfo.Capture(body).Throw();
                if (restoreCustody.CleanupFailure is { } cleanup) ExceptionDispatchInfo.Capture(cleanup).Throw();
            }
        }
    }

    public static async Task<byte[]> ReadAsync(
        string path,
        byte[] key,
        string binding,
        CancellationToken cancellationToken,
        int? maximumPlaintextBytes = null,
        bool reportLimitAsTyped = false,
        bool requireCurrentFormat = false)
    {
        if (maximumPlaintextBytes is { } configuredMaximum)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(configuredMaximum);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(configuredMaximum, Array.MaxLength);
        }
        var limit = maximumPlaintextBytes ?? int.MaxValue;
        var plaintext = new List<byte[]>();
        var plaintextLength = 0;
        byte[]? result = null;
        try
        {
            await using var inputPhysicalScope = ProfilePhysicalResourceScope<FileStream>.Create(
                () => new FileStream(
                path, FileMode.Open, FileAccess.Read, FileShare.Read,
                bufferSize: ChunkSize, FileOptions.Asynchronous | FileOptions.SequentialScan), ProfileMutationDomain.CurrentPhysicalResources);
            var input = inputPhysicalScope.Value;
            try
            {
                var magic = new byte[CurrentMagic.Length];
                await input.ReadExactlyAsync(magic, cancellationToken);
                var usesAuthenticatedTerminal = magic.AsSpan().SequenceEqual(CurrentMagic);
                if (requireCurrentFormat && !usesAuthenticatedTerminal)
                    throw new InvalidDataException("The restore outcome requires the current authenticated terminal.");
                if (!usesAuthenticatedTerminal && !magic.AsSpan().SequenceEqual(LegacyMagic))
                    throw new InvalidDataException("The mailbox blob does not use the authenticated format.");
                if (!usesAuthenticatedTerminal && OperatingSystem.IsAndroid())
                    throw new InvalidDataException(
                        "Android cannot open this legacy mailbox blob format. Explicit conversion to the current format is required; opening it on desktop does not convert it.");

                var encodedChunkSize = new byte[sizeof(int)];
                await input.ReadExactlyAsync(encodedChunkSize, cancellationToken);
                var chunkSize = BinaryPrimitives.ReadInt32LittleEndian(encodedChunkSize);
                if (chunkSize is <= 0 or > ChunkSize)
                    throw new InvalidDataException("The mailbox blob chunk size is invalid.");

                var noncePrefix = new byte[NoncePrefixSize];
                await input.ReadExactlyAsync(noncePrefix, cancellationToken);
                using var aesPhysicalScope = ProfilePhysicalResourceScope<AesGcm>.Create(
                    () => new AesGcm(key, TagSize), ProfileMutationDomain.CurrentPhysicalResources);
                var aes = aesPhysicalScope.Value;
                try
                {
                    var chunkIndex = 0u;
                    while (true)
                    {
                        var encodedLength = new byte[sizeof(int)];
                        await input.ReadExactlyAsync(encodedLength, cancellationToken);
                        var length = BinaryPrimitives.ReadInt32LittleEndian(encodedLength);
                        if (length > ChunkSize ||
                            (usesAuthenticatedTerminal && length < AuthenticatedTerminalLength) ||
                            (!usesAuthenticatedTerminal && length < 0) ||
                            (usesAuthenticatedTerminal && length == 0))
                        {
                            throw new InvalidDataException("The mailbox blob record length is invalid.");
                        }

                        var isTerminal = usesAuthenticatedTerminal
                            ? length == AuthenticatedTerminalLength
                            : length == 0;
                        var exceedsLimit = !isTerminal && length > limit - plaintextLength;
                        if (exceedsLimit && !reportLimitAsTyped)
                        {
                            throw new InvalidDataException($"The mailbox blob exceeds the {limit}-byte plaintext limit.");
                        }

                        var encryptedLength = usesAuthenticatedTerminal && isTerminal
                            ? TerminalMarker.Length
                            : length;
                        var ciphertext = new byte[encryptedLength];
                        var tag = new byte[TagSize];
                        byte[]? clear = new byte[encryptedLength];
                        try
                        {
                            await input.ReadExactlyAsync(ciphertext, cancellationToken);
                            await input.ReadExactlyAsync(tag, cancellationToken);
                            aes.Decrypt(
                                Nonce(noncePrefix, chunkIndex),
                                ciphertext,
                                tag,
                                clear,
                                AssociatedData(binding, chunkIndex, length));
                            // The selected reader authenticates the threshold-crossing
                            // record before reporting a display cutoff. Its unread tail
                            // is still unverified; the temporary clear bytes are zeroed.
                            if (exceedsLimit) throw new BlobReadLimitExceededException(limit);
                            if (isTerminal)
                            {
                                if (usesAuthenticatedTerminal && !clear.AsSpan().SequenceEqual(TerminalMarker))
                                {
                                    throw new InvalidDataException("The mailbox blob terminal record is invalid.");
                                }

                                // Reuse the owned buffer; no unbounded trailing-data read.
                                if (await input.ReadAsync(tag.AsMemory(0, 1), cancellationToken) != 0)
                                {
                                    throw new InvalidDataException("The mailbox blob has unauthenticated trailing data.");
                                }

                                result = new byte[plaintextLength];
                                var offset = 0;
                                foreach (var chunk in plaintext)
                                {
                                    cancellationToken.ThrowIfCancellationRequested();
                                    Buffer.BlockCopy(chunk, 0, result, offset, chunk.Length);
                                    offset += chunk.Length;
                                }
                                cancellationToken.ThrowIfCancellationRequested();
                                return result;
                            }
                            // Transfer each decrypted chunk into owned storage instead of
                            // abandoning plaintext arrays as a MemoryStream grows.
                            plaintext.Add(clear);
                            plaintextLength += length;
                            clear = null;
                        }
                        finally
                        {
                            CryptographicOperations.ZeroMemory(ciphertext);
                            if (clear is not null) CryptographicOperations.ZeroMemory(clear);
                            CryptographicOperations.ZeroMemory(tag);
                        }

                        if (chunkIndex == uint.MaxValue)
                        {
                            throw new InvalidDataException("The mailbox blob has too many records.");
                        }

                        chunkIndex++;
                    }

                }
                catch (Exception physicalBodyFailure)
                { aesPhysicalScope.RecordBodyFailure(physicalBodyFailure); throw; }

            }
            catch (Exception physicalBodyFailure)
            { inputPhysicalScope.RecordBodyFailure(physicalBodyFailure); throw; }
        }
        catch
        {
            if (result is not null) CryptographicOperations.ZeroMemory(result);
            throw;
        }
        finally
        {
            foreach (var chunk in plaintext) CryptographicOperations.ZeroMemory(chunk);
        }
    }

    private static async Task<AuthenticatedBlobWriteResult> EncryptAsync(
        Stream output,
        Stream content,
        byte[] key,
        string binding,
        CancellationToken cancellationToken)
    {
        await output.WriteAsync(CurrentMagic, cancellationToken);
        var encodedChunkSize = new byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(encodedChunkSize, ChunkSize);
        await output.WriteAsync(encodedChunkSize, cancellationToken);
        var noncePrefix = RandomNumberGenerator.GetBytes(NoncePrefixSize);
        await output.WriteAsync(noncePrefix, cancellationToken);

        using var hashPhysicalScope = ProfilePhysicalResourceScope<IncrementalHash>.Create(
            () => IncrementalHash.CreateHash(HashAlgorithmName.SHA256), ProfileMutationDomain.CurrentPhysicalResources);
        var hash = hashPhysicalScope.Value;
        try
        {
            using var aesPhysicalScope = ProfilePhysicalResourceScope<AesGcm>.Create(
                () => new AesGcm(key, TagSize), ProfileMutationDomain.CurrentPhysicalResources);
            var aes = aesPhysicalScope.Value;
            try
            {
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
                                TerminalMarker,
                                AuthenticatedTerminalLength,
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
                            read,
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
            catch (Exception physicalBodyFailure)
            { aesPhysicalScope.RecordBodyFailure(physicalBodyFailure); throw; }

        }
        catch (Exception physicalBodyFailure)
        { hashPhysicalScope.RecordBodyFailure(physicalBodyFailure); throw; }
    }

    private static async Task WriteRecordAsync(
        Stream output,
        AesGcm aes,
        string binding,
        byte[] noncePrefix,
        uint chunkIndex,
        ReadOnlyMemory<byte> clear,
        int encodedLength,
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
                AssociatedData(binding, chunkIndex, encodedLength));
            var encodedLengthBytes = new byte[sizeof(int)];
            BinaryPrimitives.WriteInt32LittleEndian(encodedLengthBytes, encodedLength);
            await output.WriteAsync(encodedLengthBytes, cancellationToken);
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
