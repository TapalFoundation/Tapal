using System.Security.Cryptography;
using System.Text;
using Tapal.Core.Domain;
using Tapal.Platform;

namespace Tapal.Data.Store.Blob;

public sealed class AttachmentBlobStore
{
    private const int EncryptionKeySize = 32;
    private readonly string blobRoot;
    private readonly ISecretStore? secretStore;
    private readonly bool encryptAtRest;
    private readonly string encryptionKeyName;

    public AttachmentBlobStore(string blobRoot)
        : this(blobRoot, null, encryptAtRest: false, "tapal.local-store.blobs.key.v1")
    {
    }

    public AttachmentBlobStore(
        string blobRoot,
        ISecretStore? secretStore,
        bool encryptAtRest,
        string encryptionKeyName)
    {
        this.blobRoot = blobRoot;
        this.secretStore = secretStore;
        this.encryptAtRest = encryptAtRest;
        this.encryptionKeyName = encryptionKeyName;
    }

    public async Task InitializeEncryptionAsync(CancellationToken cancellationToken)
    {
        if (!encryptAtRest)
        {
            return;
        }

        try
        {
            var key = await ReadEncryptionKeyAsync(
                createIfMissing: !ContainsEncryptedPayload(),
                cancellationToken);
            CryptographicOperations.ZeroMemory(key);
        }
        catch (Exception exception) when (TranslateBlobFailure(exception, out var translated))
        {
            throw translated;
        }
    }

    public async Task<string> SaveRawMimeAsync(
        string messageId,
        Stream rawMime,
        CancellationToken cancellationToken)
    {
        var safeMessageId = SafePathSegment(messageId);
        var storageKey = Path.Combine("raw", $"{safeMessageId}.eml");
        var targetPath = ResolveStorageKey(storageKey);

        if (encryptAtRest)
        {
            var key = await ReadEncryptionKeyAsync(createIfMissing: true, cancellationToken);
            try
            {
                await AuthenticatedBlobFileCodec.WriteAtomicallyAsync(
                    targetPath,
                    rawMime,
                    key,
                    BindingForStorageKey(storageKey),
                    cancellationToken);
            }
            catch (Exception exception) when (TranslateBlobFailure(exception, out var translated))
            {
                throw translated;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(key);
            }
        }
        else
        {
            await WriteAtomicallyAsync(targetPath, rawMime, cancellationToken);
        }

        return storageKey;
    }

    public async Task<AttachmentMetadata> SaveAttachmentAsync(
        string messageId,
        string fileName,
        string contentType,
        Stream content,
        CancellationToken cancellationToken)
    {
        var safeMessageId = SafePathSegment(messageId);
        var safeFileName = SafeFileName(fileName);
        var stagingDirectory = Path.Combine(blobRoot, ".staging");
        var tempPath = Path.Combine(stagingDirectory, $"tapal-{Guid.NewGuid():N}.blob");

        try
        {
            string hash;
            long length;
            Directory.CreateDirectory(stagingDirectory);
            if (encryptAtRest)
            {
                var key = await ReadEncryptionKeyAsync(createIfMissing: true, cancellationToken);
                try
                {
                    var binding = BindingForAttachment(safeMessageId, safeFileName);
                    var result = await AuthenticatedBlobFileCodec.WriteAtomicallyAsync(
                        tempPath,
                        content,
                        key,
                        binding,
                        cancellationToken);
                    hash = result.Sha256Hash;
                    length = result.PlaintextLength;
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(key);
                }
            }
            else
            {
                await using (var temp = new FileStream(
                                 tempPath,
                                 FileMode.CreateNew,
                                 FileAccess.Write,
                                 FileShare.None,
                                 bufferSize: 81920,
                                 FileOptions.Asynchronous | FileOptions.SequentialScan))
                {
                    RestrictPermissions(tempPath);
                    await content.CopyToAsync(temp, cancellationToken);
                    await temp.FlushAsync(cancellationToken);
                    temp.Flush(flushToDisk: true);
                }

                hash = await ComputeSha256Async(tempPath, cancellationToken);
                length = new FileInfo(tempPath).Length;
            }

            var storageKey = Path.Combine("attachments", safeMessageId, $"{hash[..16]}-{safeFileName}");
            var targetPath = ResolveStorageKey(storageKey);

            Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
            File.Move(tempPath, targetPath, overwrite: true);
            RestrictPermissions(targetPath);

            return new AttachmentMetadata(
                Id: $"{safeMessageId}-{hash[..24]}",
                FileName: safeFileName,
                ContentType: contentType,
                SizeBytes: length,
                ContentHash: hash,
                StorageKey: storageKey);
        }
        catch (Exception exception) when (TranslateBlobFailure(exception, out var translated))
        {
            throw translated;
        }
        finally
        {
            TryDelete(tempPath);
        }
    }

    public string ResolveStorageKey(string storageKey)
    {
        var fullPath = Path.GetFullPath(Path.Combine(blobRoot, storageKey));
        var root = Path.GetFullPath(blobRoot).TrimEnd(Path.DirectorySeparatorChar);
        var rootBoundary = root + Path.DirectorySeparatorChar;

        if (!fullPath.StartsWith(rootBoundary, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Blob storage key escaped the Tapal blob root.");
        }

        return fullPath;
    }

    public async Task<byte[]?> ReadBytesAsync(
        string storageKey,
        CancellationToken cancellationToken)
    {
        var path = ResolveStorageKey(storageKey);
        if (!File.Exists(path))
        {
            return null;
        }

        if (!encryptAtRest)
        {
            return await File.ReadAllBytesAsync(path, cancellationToken);
        }

        if (!AuthenticatedBlobFileCodec.IsEncryptedFile(path))
        {
            var legacy = await File.ReadAllBytesAsync(path, cancellationToken);
            var migrationKey = await ReadEncryptionKeyAsync(createIfMissing: true, cancellationToken);
            try
            {
                using var content = new MemoryStream(legacy, writable: false);
                await AuthenticatedBlobFileCodec.WriteAtomicallyAsync(
                    path,
                    content,
                    migrationKey,
                    BindingForStorageKey(storageKey),
                    cancellationToken);
                return legacy;
            }
            catch
            {
                CryptographicOperations.ZeroMemory(legacy);
                throw;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(migrationKey);
            }
        }

        byte[] key;
        try
        {
            key = await ReadEncryptionKeyAsync(createIfMissing: false, cancellationToken);
        }
        catch (Exception exception) when (TranslateBlobFailure(exception, out var translated))
        {
            throw translated;
        }

        try
        {
            var usesCurrentFormat = AuthenticatedBlobFileCodec.IsCurrentEncryptedFile(path);
            var bytes = await AuthenticatedBlobFileCodec.ReadAsync(
                path,
                key,
                BindingForStorageKey(storageKey),
                cancellationToken);
            if (!usesCurrentFormat)
            {
                try
                {
                    using var content = new MemoryStream(bytes, writable: false);
                    await AuthenticatedBlobFileCodec.WriteAtomicallyAsync(
                        path,
                        content,
                        key,
                        BindingForStorageKey(storageKey),
                        cancellationToken);
                }
                catch
                {
                    CryptographicOperations.ZeroMemory(bytes);
                    throw;
                }
            }

            return bytes;
        }
        catch (Exception exception) when (TranslateBlobFailure(exception, out var translated))
        {
            throw translated;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    public bool DeleteStorageKey(string storageKey)
    {
        var path = ResolveStorageKey(storageKey);
        if (!File.Exists(path))
        {
            return false;
        }

        File.Delete(path);
        DeleteEmptyParentDirectories(Path.GetDirectoryName(path));
        return true;
    }

    public static string SafeFileName(string fileName)
    {
        var candidate = Path.GetFileName(fileName);
        if (string.IsNullOrWhiteSpace(candidate))
        {
            candidate = "attachment";
        }

        var builder = new StringBuilder(candidate.Length);
        foreach (var character in candidate)
        {
            builder.Append(IsSafeFileNameCharacter(character) ? character : '_');
        }

        var safe = builder.ToString().Trim('.', ' ');
        return string.IsNullOrWhiteSpace(safe) ? "attachment" : safe;
    }

    public static string SafePathSegment(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "item";
        }

        var builder = new StringBuilder(value.Length);
        foreach (var character in value)
        {
            builder.Append(char.IsLetterOrDigit(character) || character is '-' or '_' ? character : '_');
        }

        return builder.ToString().Trim('_') is { Length: > 0 } safe ? safe : "item";
    }

    private static bool IsSafeFileNameCharacter(char character) =>
        char.IsLetterOrDigit(character) ||
        character is '.' or '-' or '_' or ' ';

    private void DeleteEmptyParentDirectories(string? directory)
    {
        var root = Path.GetFullPath(blobRoot).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        while (!string.IsNullOrWhiteSpace(directory))
        {
            var fullDirectory = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (!fullDirectory.StartsWith(root, StringComparison.Ordinal) ||
                string.Equals(fullDirectory, root, StringComparison.Ordinal) ||
                !Directory.Exists(directory) ||
                Directory.EnumerateFileSystemEntries(directory).Any())
            {
                return;
            }

            Directory.Delete(directory);
            directory = Path.GetDirectoryName(directory);
        }
    }

    private static async Task<string> ComputeSha256Async(
        string path,
        CancellationToken cancellationToken)
    {
        await using var stream = File.OpenRead(path);
        var hash = await SHA256.HashDataAsync(stream, cancellationToken);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static async Task WriteAtomicallyAsync(
        string targetPath,
        Stream content,
        CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(targetPath)!;
        var tempPath = Path.Combine(directory, $".{Path.GetFileName(targetPath)}.{Guid.NewGuid():N}.tmp");
        try
        {
            Directory.CreateDirectory(directory);
            await using (var output = new FileStream(
                tempPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 81920,
                FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                RestrictPermissions(tempPath);
                await content.CopyToAsync(output, cancellationToken);
                await output.FlushAsync(cancellationToken);
                output.Flush(flushToDisk: true);
            }

            File.Move(tempPath, targetPath, overwrite: true);
            RestrictPermissions(targetPath);
        }
        catch (Exception exception) when (LocalStoreFailures.TryTranslate(exception, out _))
        {
            LocalStoreFailures.TryTranslate(exception, out var translated);
            throw translated;
        }
        finally
        {
            TryDelete(tempPath);
        }
    }

    private async Task<byte[]> ReadEncryptionKeyAsync(
        bool createIfMissing,
        CancellationToken cancellationToken)
    {
        if (secretStore is null)
        {
            throw new InvalidOperationException(
                "Encrypted Tapal store requires an ISecretStore for mailbox blobs.");
        }

        var encoded = await secretStore.ReadAsync(encryptionKeyName, cancellationToken);
        if (string.IsNullOrWhiteSpace(encoded) && createIfMissing)
        {
            if (ContainsEncryptedPayload())
            {
                throw new InvalidDataException(
                    "The mailbox blob encryption key is unavailable. Existing blobs were left unchanged.");
            }

            var generated = RandomNumberGenerator.GetBytes(EncryptionKeySize);
            try
            {
                encoded = Convert.ToBase64String(generated);
                await secretStore.SaveAsync(encryptionKeyName, encoded, cancellationToken);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(generated);
            }
        }

        if (string.IsNullOrWhiteSpace(encoded))
        {
            throw new InvalidDataException(
                "The mailbox blob encryption key is unavailable. Existing blobs were left unchanged.");
        }

        try
        {
            var key = Convert.FromBase64String(encoded);
            if (key.Length == EncryptionKeySize)
            {
                return key;
            }

            CryptographicOperations.ZeroMemory(key);
            throw new InvalidDataException("The mailbox blob encryption key has an invalid length.");
        }
        catch (FormatException exception)
        {
            throw new InvalidDataException("The mailbox blob encryption key is invalid.", exception);
        }
    }

    private bool ContainsEncryptedPayload() =>
        Directory.Exists(blobRoot) &&
        Directory.EnumerateFiles(blobRoot, "*", SearchOption.AllDirectories)
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}.staging{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Any(AuthenticatedBlobFileCodec.IsEncryptedFile);

    private static string BindingForStorageKey(string storageKey)
    {
        var normalized = storageKey
            .Replace('\\', '/')
            .Replace(Path.DirectorySeparatorChar, '/');
        if (!normalized.StartsWith("attachments/", StringComparison.Ordinal))
        {
            return normalized;
        }

        var lastSeparator = normalized.LastIndexOf('/');
        var fileName = normalized[(lastSeparator + 1)..];
        if (fileName.Length > 17 &&
            fileName[16] == '-' &&
            fileName.AsSpan(0, 16).ToString().All(Uri.IsHexDigit))
        {
            fileName = fileName[17..];
        }

        return $"{normalized[..(lastSeparator + 1)]}{fileName}";
    }

    private static string BindingForAttachment(string safeMessageId, string safeFileName) =>
        $"attachments/{safeMessageId}/{safeFileName}";

    private static bool TranslateBlobFailure(
        Exception exception,
        out LocalStoreFailureException translated)
    {
        if (exception is CryptographicException or InvalidDataException or EndOfStreamException)
        {
            translated = LocalStoreFailures.Corrupt(exception);
            return true;
        }

        return LocalStoreFailures.TryTranslate(exception, out translated);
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
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
