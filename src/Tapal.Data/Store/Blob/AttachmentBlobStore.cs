using System.Security.Cryptography;
using System.Text;
using Tapal.Core.Domain;
using Tapal.Platform;

namespace Tapal.Data.Store.Blob;

// Only the selected raw reader requests this typed signal. Other bounded
// readers keep their existing InvalidDataException behavior and format policy.
internal sealed class BlobReadLimitExceededException(int maximumBytes)
    : Exception($"The mailbox blob exceeds the {maximumBytes}-byte plaintext limit.");

public sealed partial class AttachmentBlobStore
{
    private const int EncryptionKeySize = 32;
    private readonly string blobRoot;
    private readonly ISecretStore? secretStore;
    private readonly bool encryptAtRest;
    private readonly string encryptionKeyName;
    private readonly bool requireExistingEncryptionKey;

    public AttachmentBlobStore(string blobRoot)
        : this(blobRoot, null, encryptAtRest: false, "tapal.local-store.blobs.key.v1")
    {
    }

    public AttachmentBlobStore(string blobRoot, ISecretStore? secretStore,
        bool encryptAtRest, string encryptionKeyName)
        : this(blobRoot, secretStore, encryptAtRest, encryptionKeyName, false) { }

    public AttachmentBlobStore(
        string blobRoot,
        ISecretStore? secretStore,
        bool encryptAtRest,
        string encryptionKeyName,
        bool requireExistingEncryptionKey)
    {
        this.blobRoot = blobRoot;
        this.secretStore = secretStore;
        this.encryptAtRest = encryptAtRest;
        this.encryptionKeyName = encryptionKeyName;
        this.requireExistingEncryptionKey = requireExistingEncryptionKey;
    }

    public static ImportBlobPublication PlanImportRaw(string creationToken, ReadOnlySpan<byte> content)
    {
        ValidateImportCreationToken(creationToken);
        return new ImportBlobPublication(
            $"raw/import-raw-{creationToken}.eml", content.Length,
            Convert.ToHexStringLower(SHA256.HashData(content)), attachment: null);
    }

    public static ImportBlobPublication PlanImportAttachment(
        string creationToken, int ordinal, string fileName, string contentType, ReadOnlySpan<byte> content)
    {
        ValidateImportCreationToken(creationToken);
        ArgumentOutOfRangeException.ThrowIfNegative(ordinal);
        ArgumentNullException.ThrowIfNull(fileName);
        ArgumentException.ThrowIfNullOrWhiteSpace(contentType);
        var blobNamespace = $"import-attachment-{creationToken}-{ordinal.ToString(System.Globalization.CultureInfo.InvariantCulture)}";
        var hash = Convert.ToHexStringLower(SHA256.HashData(content));
        // The original name remains metadata. A fixed leaf is portable across
        // filesystems and does not turn native filename rules into key identity.
        var storageKey = $"attachments/{blobNamespace}/content.blob";
        var attachment = new AttachmentMetadata($"{blobNamespace}-{hash[..24]}", fileName,
            contentType, content.Length, hash, storageKey);
        return new ImportBlobPublication(storageKey, content.Length, hash, attachment);
    }

    public async Task PublishImportBlobAsync(
        ImportBlobPublication plan, ReadOnlyMemory<byte> content, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(plan);
        await PublishPlannedBlobAsync(plan.StorageKey, plan.Length, plan.Sha256, content,
            cancellationToken).ConfigureAwait(false);
    }

    private Task PublishPlannedBlobAsync(string storageKey, int length, string sha256,
        ReadOnlyMemory<byte> content, CancellationToken cancellationToken) =>
    RunProfileMutationAsync(() => PublishPlannedBlobAsyncCore(storageKey, length, sha256, content, cancellationToken), cancellationToken);

    private async Task PublishPlannedBlobAsyncCore(string storageKey, int length, string sha256,
        ReadOnlyMemory<byte> content, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (content.Length != length)
            throw new InvalidDataException("Blob content length does not match its publication plan.");
        // ReadOnlyMemory can still wrap a caller-owned mutable array. Validate and
        // publish the same private snapshot, then clear it on every exit.
        var snapshot = content.ToArray();
        try
        {
            if (!string.Equals(Convert.ToHexStringLower(SHA256.HashData(snapshot)), sha256,
                    StringComparison.Ordinal))
                throw new InvalidDataException("Blob content hash does not match its publication plan.");
            using var source = new MemoryStream(snapshot, writable: false);
            var targetPath = ResolveStorageKey(storageKey);
            if (encryptAtRest)
            {
                var key = await ReadEncryptionKeyAsync(createIfMissing: true, cancellationToken);
                try
                {
                    await AuthenticatedBlobFileCodec.WriteAtomicallyAsync(targetPath, source, key,
                        BindingForStorageKey(storageKey), cancellationToken, overwrite: false);
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(key);
                }
            }
            else
            {
                await WriteAtomicallyAsync(targetPath, source, cancellationToken, overwrite: false);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(snapshot);
        }
    }

    /// <summary>Strict bounded read without any blob write; the caller clears returned bytes.</summary>
    public Task<byte[]?> ReadBytesWithoutMigrationAsync(
        string storageKey, int maximumPlaintextBytes, CancellationToken cancellationToken) =>
        ReadBytesWithoutMigrationCoreAsync(
            storageKey, maximumPlaintextBytes, allowLegacyPlaintext: false,
            reportLimitAsTyped: false,
            cancellationToken: cancellationToken);

    /// <summary>
    /// Bounded read of a captured legacy raw-message key, including pre-encryption
    /// plaintext; never migrates the artifact or creates an encryption key.
    /// </summary>
    internal Task<byte[]?> ReadLegacyRawBytesWithoutMigrationAsync(
        string storageKey, int maximumPlaintextBytes, CancellationToken cancellationToken) =>
        ReadBytesWithoutMigrationCoreAsync(
            storageKey, maximumPlaintextBytes, allowLegacyPlaintext: true,
            reportLimitAsTyped: true,
            cancellationToken: cancellationToken);

    private async Task<byte[]?> ReadBytesWithoutMigrationCoreAsync(
        string storageKey, int maximumPlaintextBytes, bool allowLegacyPlaintext,
        bool reportLimitAsTyped,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(storageKey);
        ArgumentOutOfRangeException.ThrowIfNegative(maximumPlaintextBytes);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maximumPlaintextBytes, Array.MaxLength);
        cancellationToken.ThrowIfCancellationRequested();
        string path;
        try
        {
            path = ResolveStorageKey(storageKey);
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or NotSupportedException)
        {
            throw new InvalidDataException("The stored mailbox blob key is invalid; no content was changed.", exception);
        }
        if (!File.Exists(path)) return null;
        if (!encryptAtRest)
            return await ReadPlainBytesBoundedAsync(path, maximumPlaintextBytes, cancellationToken,
                reportLimitAsTyped);

        try
        {
            if (!AuthenticatedBlobFileCodec.IsEncryptedFile(path))
            {
                if (!allowLegacyPlaintext)
                    throw new InvalidDataException(
                        "The encrypted mailbox blob is not in a supported authenticated format; it was left unchanged.");
                // The selected raw-message reader has a snapshot-captured key.
                // Preserve its old plaintext read within that reader's limit.
                return await ReadPlainBytesBoundedAsync(path, maximumPlaintextBytes, cancellationToken,
                    reportLimitAsTyped);
            }
            var key = await ReadEncryptionKeyAsync(createIfMissing: false, cancellationToken);
            try
            {
                return await AuthenticatedBlobFileCodec.ReadAsync(path, key, BindingForStorageKey(storageKey),
                    cancellationToken, maximumPlaintextBytes, reportLimitAsTyped);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(key);
            }
        }
        catch (Exception exception) when (exception is CryptographicException or NotSupportedException)
        {
            throw new IOException("The mailbox blob could not be authenticated or its encryption format is unsupported; it was left unchanged.", exception);
        }
    }

    private static void ValidateImportCreationToken(string creationToken)
    {
        if (!Guid.TryParseExact(creationToken, "N", out var token) ||
            !string.Equals(creationToken, token.ToString("N"), StringComparison.Ordinal))
            throw new ArgumentException("An import creation token must be a lowercase N-format GUID.", nameof(creationToken));
    }

    private static async Task<byte[]> ReadPlainBytesBoundedAsync(
        string path, int maximumBytes, CancellationToken cancellationToken,
        bool reportLimitAsTyped = false)
    {
        byte[]? result = null;
        var trailingByte = new byte[1];
        try
        {
            await using var inputPhysicalScope = ProfilePhysicalResourceScope<FileStream>.Create(
                () => new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                bufferSize: 81920, FileOptions.Asynchronous | FileOptions.SequentialScan), ProfileMutationDomain.CurrentPhysicalResources);
            var input = inputPhysicalScope.Value;
            try
            {
                var length = input.Length;
                if (length > maximumBytes)
                {
                    if (reportLimitAsTyped) throw new BlobReadLimitExceededException(maximumBytes);
                    throw new InvalidDataException($"The mailbox blob exceeds the {maximumBytes}-byte plaintext limit.");
                }
                result = new byte[(int)length];
                await input.ReadExactlyAsync(result, cancellationToken);
                if (await input.ReadAsync(trailingByte.AsMemory(), cancellationToken) != 0)
                    throw new InvalidDataException("The mailbox blob changed length while being read.");
                return result;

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
            CryptographicOperations.ZeroMemory(trailingByte);
        }
    }

    public Task InitializeEncryptionAsync(CancellationToken cancellationToken) =>
    RunProfileMutationAsync(() => InitializeEncryptionAsyncCore(cancellationToken), cancellationToken);

    private async Task InitializeEncryptionAsyncCore(CancellationToken cancellationToken)
    {
        if (!encryptAtRest)
        {
            return;
        }

        try
        {
            if (ProfileMutationDomain.CurrentPhysicalResources is { } initializationPhysicalLoan)
            {
                await InitializeOwnedProfileEncryptionAsync(initializationPhysicalLoan,
                    cancellationToken).ConfigureAwait(false);
                return;
            }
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

    public Task<string> SaveRawMimeAsync(
        string messageId,
        Stream rawMime,
        CancellationToken cancellationToken) =>
    RunProfileMutationAsync(() => SaveRawMimeAsyncCore(messageId, rawMime, cancellationToken), cancellationToken);

    private async Task<string> SaveRawMimeAsyncCore(
        string messageId,
        Stream rawMime,
        CancellationToken cancellationToken)
    {
        // A logical message identity is not physical publication ownership.
        // Preserve previous generations and fail rather than replace a collision.
        var storageKey = $"raw/generic-raw-{Guid.NewGuid():N}.eml";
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
                    cancellationToken,
                    overwrite: false);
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
            await WriteAtomicallyAsync(targetPath, rawMime, cancellationToken, overwrite: false);
        }

        return storageKey;
    }

    public Task<AttachmentMetadata> SaveAttachmentAsync(
        string messageId,
        string fileName,
        string contentType,
        Stream content,
        CancellationToken cancellationToken) =>
    RunProfileMutationAsync(() => SaveAttachmentAsyncCore(messageId, fileName, contentType, content, cancellationToken), cancellationToken);

    private async Task<AttachmentMetadata> SaveAttachmentAsyncCore(
        string messageId,
        string fileName,
        string contentType,
        Stream content,
        CancellationToken cancellationToken)
    {
        var safeMessageId = SafePathSegment(messageId);
        var safeFileName = SafeFileName(fileName);
        var publicationNamespace = $"generic-attachment-{Guid.NewGuid():N}";
        var stagingDirectory = Path.Combine(blobRoot, ".staging");
        var tempPath = Path.Combine(stagingDirectory, $"tapal-{Guid.NewGuid():N}.blob");
        var ownsTempPath = false;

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
                    var binding = BindingForAttachment(publicationNamespace, "content.blob");
                    var result = await AuthenticatedBlobFileCodec.WriteAtomicallyAsync(
                        tempPath,
                        content,
                        key,
                        binding,
                        cancellationToken,
                        overwrite: false);
                    ownsTempPath = true;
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
                {
                    var tempPhysicalScopeLoan = ProfileMutationDomain.CurrentPhysicalResources;
                    await using var tempPhysicalScope = ProfilePhysicalResourceScope<FileStream>.Create(
                        () =>
                        {
                            var actualFile = new FileStream(
                                tempPath,
                                FileMode.CreateNew,
                                FileAccess.Write,
                                FileShare.None,
                                bufferSize: 81920,
                                FileOptions.Asynchronous | FileOptions.SequentialScan);
                            if (tempPhysicalScopeLoan is not null) ownsTempPath = true;
                            return actualFile;
                        }, tempPhysicalScopeLoan);
                    var temp = tempPhysicalScope.Value;
                    try
                    {
                        ownsTempPath = true;
                        RestrictPermissions(tempPath);
                        await content.CopyToAsync(temp, cancellationToken);
                        await temp.FlushAsync(cancellationToken);
                        temp.Flush(flushToDisk: true);
                    }
                    catch (Exception physicalBodyFailure)
                    { tempPhysicalScope.RecordBodyFailure(physicalBodyFailure); throw; }
                }

                hash = await ComputeSha256Async(tempPath, cancellationToken);
                length = new FileInfo(tempPath).Length;
            }

            var storageKey = $"attachments/{publicationNamespace}/content.blob";
            var targetPath = ResolveStorageKey(storageKey);

            Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(tempPath, targetPath, overwrite: false);
            ownsTempPath = false;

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
            if (ownsTempPath) TryDelete(tempPath);
        }
    }

    public string ResolveStorageKey(string storageKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(storageKey);
        var fullPath = Path.GetFullPath(Path.Combine(blobRoot, storageKey));
        var root = Path.GetFullPath(blobRoot).TrimEnd(Path.DirectorySeparatorChar);
        var rootBoundary = root + Path.DirectorySeparatorChar;

        if (!fullPath.StartsWith(rootBoundary, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Blob storage key escaped the Tapal blob root.");
        }

        if (OperatingSystem.IsWindows() || !storageKey.Contains('\\')) return fullPath;

        // Historic Windows Path.Combine keys contain backslash separators. On
        // POSIX those are ordinary filename characters. Only exact old writer
        // shapes may select the corresponding directory tree; a competing
        // literal file makes ownership ambiguous and must be held.
        if (!IsLegacyWindowsStorageKey(storageKey))
            throw new InvalidOperationException("The legacy Windows blob key has an unsupported shape.");
        var portablePath = Path.GetFullPath(Path.Combine(blobRoot, storageKey.Replace('\\', '/')));
        if (!portablePath.StartsWith(rootBoundary, StringComparison.Ordinal))
            throw new InvalidOperationException("The legacy Windows blob key escaped the Tapal blob root.");
        var literalExists = File.Exists(fullPath);
        var portableExists = File.Exists(portablePath);
        if (literalExists && portableExists)
            throw new InvalidOperationException("The legacy Windows blob key has two possible files.");
        return literalExists ? fullPath : portablePath;
    }

    private static bool IsLegacyWindowsStorageKey(string storageKey)
    {
        if (storageKey.Length > 4096 || storageKey.Contains('/') || storageKey.Contains(':')) return false;
        var components = storageKey.Split('\\');
        if (components.Length == 2 && components[0] == "raw")
            return components[1].EndsWith(".eml", StringComparison.Ordinal) &&
                   IsLegacySegment(components[1]);
        if (components.Length == 3 && components[0] == "attachments")
            return IsLegacySegment(components[1]) && IsLegacySegment(components[2]);
        return false;
    }

    private static bool IsLegacySegment(string segment) =>
        segment.Length is > 0 and <= 255 && segment is not "." and not ".." &&
        segment.All(character => char.IsLetterOrDigit(character) || character is '.' or '-' or '_' or ' ');

    public async Task<byte[]?> ReadBytesAsync(
        string storageKey,
        CancellationToken cancellationToken)
    {
        // Ordinary readers preserve legacy plaintext compatibility, including
        // an encrypted store's pre-encryption files. Bound each materialized
        // artifact to the generic publication budget; export has a stricter
        // account-bound reader and its own smaller budget.
        const int maximumOrdinaryReadBytes = 256 * 1024 * 1024;
        var path = ResolveStorageKey(storageKey);
        if (!File.Exists(path))
        {
            return null;
        }

        if (!encryptAtRest)
        {
            return await ReadPlainBytesBoundedAsync(path, maximumOrdinaryReadBytes, cancellationToken);
        }

        if (!AuthenticatedBlobFileCodec.IsEncryptedFile(path))
        {
            // Preserve legacy plaintext without publishing a replacement or
            // creating a key. Format conversion needs its own durable intent.
            return await ReadPlainBytesBoundedAsync(path, maximumOrdinaryReadBytes, cancellationToken);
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
            // The codec reads supported legacy and current authenticated formats.
            // Keep its platform restrictions; successful reads never migrate.
            return await AuthenticatedBlobFileCodec.ReadAsync(
                path,
                key,
                BindingForStorageKey(storageKey),
                cancellationToken,
                maximumOrdinaryReadBytes);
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

    public bool DeleteStorageKey(string storageKey) =>
    RunProfileMutationSynchronous(() => DeleteStorageKeyCore(storageKey));

    private bool DeleteStorageKeyCore(string storageKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(storageKey);
        // A restored Windows key can alias the same physical file as an
        // invariant key on POSIX. Destructive cleanup requires a DB-wide
        // canonical-reference proof, which this file-only primitive lacks.
        if (!OperatingSystem.IsWindows() && storageKey.Contains('\\'))
            throw new InvalidOperationException(
                "Legacy Windows blob keys require alias-aware ownership review before deletion.");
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
        ArgumentNullException.ThrowIfNull(fileName);
        var lastSeparator = Math.Max(fileName.LastIndexOf('/'), fileName.LastIndexOf('\\'));
        return SanitizeFileName(fileName[(lastSeparator + 1)..]);
    }

    internal static string LegacyPosixSafeFileName(string fileName)
    {
        ArgumentNullException.ThrowIfNull(fileName);
        return SanitizeFileName(fileName[(fileName.LastIndexOf('/') + 1)..]);
    }

    private static string SanitizeFileName(string candidate)
    {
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
                HasFileSystemEntries(directory))
            {
                return;
            }

            Directory.Delete(directory);
            directory = Path.GetDirectoryName(directory);
        }
    }

    private static bool HasFileSystemEntries(string directory)
    {
        var loan = ProfileMutationDomain.CurrentPhysicalResources;
        if (loan is null) return Directory.EnumerateFileSystemEntries(directory).Any();
        using var entries = ProfilePhysicalResourceScope<IEnumerator<string>>.Create(
            () => Directory.EnumerateFileSystemEntries(directory).GetEnumerator(), loan);
        try { return entries.Value.MoveNext(); }
        catch (Exception bodyFailure) { entries.RecordBodyFailure(bodyFailure); throw; }
    }

    private static async Task<string> ComputeSha256Async(
        string path,
        CancellationToken cancellationToken)
    {
        await using var streamPhysicalScope = ProfilePhysicalResourceScope<FileStream>.Create(
            () => File.OpenRead(path), ProfileMutationDomain.CurrentPhysicalResources);
        var stream = streamPhysicalScope.Value;
        try
        {
            var hash = await ProfilePhysicalHash.HashDataAsync(stream, cancellationToken, ProfileMutationDomain.CurrentPhysicalResources);
            return Convert.ToHexString(hash).ToLowerInvariant();

        }
        catch (Exception physicalBodyFailure)
        { streamPhysicalScope.RecordBodyFailure(physicalBodyFailure); throw; }
    }

    private static async Task WriteAtomicallyAsync(
        string targetPath,
        Stream content,
        CancellationToken cancellationToken,
        bool overwrite = true)
    {
        var directory = Path.GetDirectoryName(targetPath)!;
        var tempPath = Path.Combine(directory, $".{Path.GetFileName(targetPath)}.{Guid.NewGuid():N}.tmp");
        var ownsTempPath = false;
        try
        {
            Directory.CreateDirectory(directory);
            {
                var outputPhysicalScopeLoan = ProfileMutationDomain.CurrentPhysicalResources;
                await using var outputPhysicalScope = ProfilePhysicalResourceScope<FileStream>.Create(
                    () =>
                    {
                        var actualFile = new FileStream(
                            tempPath,
                            FileMode.CreateNew,
                            FileAccess.Write,
                            FileShare.None,
                            bufferSize: 81920,
                            FileOptions.Asynchronous | FileOptions.SequentialScan);
                        if (outputPhysicalScopeLoan is not null) ownsTempPath = true;
                        return actualFile;
                    }, outputPhysicalScopeLoan);
                var output = outputPhysicalScope.Value;
                try
                {
                    ownsTempPath = true;
                    RestrictPermissions(tempPath);
                    await content.CopyToAsync(output, cancellationToken);
                    await output.FlushAsync(cancellationToken);
                    output.Flush(flushToDisk: true);
                }
                catch (Exception physicalBodyFailure)
                { outputPhysicalScope.RecordBodyFailure(physicalBodyFailure); throw; }
            }

            cancellationToken.ThrowIfCancellationRequested();
            File.Move(tempPath, targetPath, overwrite);
            ownsTempPath = false;
        }
        catch (Exception exception) when (LocalStoreFailures.TryTranslate(exception, out _))
        {
            LocalStoreFailures.TryTranslate(exception, out var translated);
            throw translated;
        }
        finally
        {
            if (ownsTempPath) TryDelete(tempPath);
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

        if (requireExistingEncryptionKey) createIfMissing = false;
        var encoded = !createIfMissing &&
            ProfileMutationDomain.CurrentPhysicalResources is { } actualKeyPhysicalLoan
            ? await ProfileSecretRead.ReadAsync(secretStore, encryptionKeyName,
                actualKeyPhysicalLoan, cancellationToken)
            : await secretStore.ReadAsync(encryptionKeyName, cancellationToken);
        if (string.IsNullOrWhiteSpace(encoded) && createIfMissing)
        {
            if (ContainsEncryptedPayload())
            {
                // A different instance can publish the key and a blob while an
                // earlier missing lookup is in flight. Resolve that observation
                // before treating existing encrypted payloads as inaccessible.
                encoded = await secretStore.ReadAsync(encryptionKeyName, cancellationToken);
                if (string.IsNullOrWhiteSpace(encoded))
                {
                    throw new InvalidDataException(
                        "The mailbox blob encryption key is unavailable. Existing blobs were left unchanged.");
                }
            }

            if (string.IsNullOrWhiteSpace(encoded))
            {
                var generated = RandomNumberGenerator.GetBytes(EncryptionKeySize);
                try
                {
                    encoded = await secretStore.GetOrCreateAsync(
                        encryptionKeyName, Convert.ToBase64String(generated), cancellationToken);
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(generated);
                }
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


    private async Task InitializeOwnedProfileEncryptionAsync(
        ProfilePhysicalResourceLoan actualLoan, CancellationToken cancellationToken)
    {
        try
        {
            // Preserve the original payload observation before the key helper's
            // missing-store check and its second post-await observation.
            var createIfMissing = !ContainsEncryptedPayload();
            if (secretStore is null)
                throw new InvalidOperationException(
                    "Encrypted Tapal store requires an ISecretStore for mailbox blobs.");
            if (requireExistingEncryptionKey) createIfMissing = false;
            var encoded = await ProfileSecretRead.ReadAsync(secretStore, encryptionKeyName,
                actualLoan, cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(encoded) && createIfMissing)
            {
                if (ContainsEncryptedPayload())
                {
                    encoded = await ProfileSecretRead.ReadAsync(secretStore, encryptionKeyName,
                        actualLoan, cancellationToken).ConfigureAwait(false);
                    if (string.IsNullOrWhiteSpace(encoded))
                        throw new InvalidDataException(
                            "The mailbox blob encryption key is unavailable. Existing blobs were left unchanged.");
                }
                if (string.IsNullOrWhiteSpace(encoded))
                    encoded = await ProfileSelectedSecretKeyBuffers.GenerateAsync(secretStore,
                        encryptionKeyName, actualLoan, cancellationToken).ConfigureAwait(false);
            }
            if (string.IsNullOrWhiteSpace(encoded))
                throw new InvalidDataException(
                    "The mailbox blob encryption key is unavailable. Existing blobs were left unchanged.");
            await ProfileSelectedSecretKeyBuffers.ValidateAndRetireBlobKeyAsync(encoded,
                actualLoan).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            try { ProfileMutationDomain.RecordCurrentBodyFailure(error); } catch (Exception) { }
            throw;
        }
    }

    private bool ContainsEncryptedPayload()
    {
        var loan = ProfileMutationDomain.CurrentPhysicalResources;
        if (!OrdinaryKeyFileObservation.HasPossibleEntry(blobRoot, loan)) return false;
        var rootAttributes = File.GetAttributes(blobRoot);
        if ((rootAttributes & FileAttributes.Directory) == 0 ||
            (rootAttributes & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("The mailbox blob root is not an ordinary directory; no encryption key was created.");
        if (loan is null)
            return Directory.EnumerateFiles(blobRoot, "*", SearchOption.AllDirectories)
                .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}.staging{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
                .Any(AuthenticatedBlobFileCodec.IsEncryptedFileForMissingKeyObservation);
        using var entries = ProfilePhysicalResourceScope<IEnumerator<string>>.Create(
            () => Directory.EnumerateFiles(blobRoot, "*", SearchOption.AllDirectories).GetEnumerator(), loan);
        try
        {
            while (entries.Value.MoveNext())
            {
                var path = entries.Value.Current;
                if (!path.Contains($"{Path.DirectorySeparatorChar}.staging{Path.DirectorySeparatorChar}", StringComparison.Ordinal) &&
                    AuthenticatedBlobFileCodec.IsEncryptedFileForMissingKeyObservation(path)) return true;
            }
            return false;
        }
        catch (Exception bodyFailure) { entries.RecordBodyFailure(bodyFailure); throw; }
    }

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
