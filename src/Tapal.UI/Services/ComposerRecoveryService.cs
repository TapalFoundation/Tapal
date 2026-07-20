using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using Tapal.Platform;

namespace Tapal.App.Services;

public sealed record ComposerRecoveryAttachment(
    string FileName,
    string ContentType,
    byte[] Content);

public sealed record ComposerRecoverySnapshot(
    int SchemaVersion,
    DateTimeOffset UpdatedAtUtc,
    string From,
    string To,
    string Cc,
    string Bcc,
    string Subject,
    string Body,
    IReadOnlyList<ComposerRecoveryAttachment> Attachments);

public sealed record EncryptedComposerRecoveryDocument(
    int SchemaVersion,
    string Algorithm,
    string Nonce,
    string Ciphertext,
    string Tag);

public sealed class ComposerRecoveryService
{
    public const int CurrentSchemaVersion = 1;

    private const int EncryptionKeySize = 32;
    private const int NonceSize = 12;
    private const int AuthenticationTagSize = 16;
    private const string EncryptionAlgorithm = "AES-256-GCM";
    private const string EncryptionKeyName = "tapal.composer-recovery.key.v1";

    private static readonly byte[] EncryptionContext = "Tapal.ComposerRecovery.v1"u8.ToArray();
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> PathLocks =
        new(StringComparer.Ordinal);

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private readonly string path;
    private readonly ISecretStore secretStore;
    private readonly SemaphoreSlim pathLock;

    public ComposerRecoveryService(IPlatformServices platformServices)
    {
        path = Path.Combine(platformServices.Paths.ConfigDirectory, "composer-recovery.json");
        secretStore = platformServices.SecretStore;
        pathLock = PathLocks.GetOrAdd(Path.GetFullPath(path), static _ => new SemaphoreSlim(1, 1));
    }

    public async Task<ComposerRecoverySnapshot?> LoadAsync(CancellationToken cancellationToken)
    {
        await pathLock.WaitAsync(cancellationToken);
        try
        {
            return await LoadCoreAsync(cancellationToken);
        }
        finally
        {
            pathLock.Release();
        }
    }

    private async Task<ComposerRecoverySnapshot?> LoadCoreAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        var fileContent = await File.ReadAllBytesAsync(path, cancellationToken);
        if (fileContent.Length == 0)
        {
            return null;
        }

        try
        {
            var encrypted = AppJsonSerializer.Deserialize<EncryptedComposerRecoveryDocument>(fileContent, JsonOptions);
            if (IsSupportedEncryptedDocument(encrypted))
            {
                return await DecryptAsync(encrypted!, cancellationToken);
            }

            var legacy = AppJsonSerializer.Deserialize<ComposerRecoverySnapshot>(fileContent, JsonOptions);
            if (!IsSupportedSnapshot(legacy))
            {
                throw new InvalidDataException("The composer recovery snapshot has an unsupported schema.");
            }

            await SaveCoreAsync(legacy!, cancellationToken);
            return legacy;
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException(
                "The composer recovery snapshot is malformed and was left unchanged.",
                exception);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(fileContent);
        }
    }

    public async Task SaveAsync(ComposerRecoverySnapshot snapshot, CancellationToken cancellationToken)
    {
        await pathLock.WaitAsync(cancellationToken);
        try
        {
            await SaveCoreAsync(snapshot, cancellationToken);
        }
        finally
        {
            pathLock.Release();
        }
    }

    private async Task SaveCoreAsync(ComposerRecoverySnapshot snapshot, CancellationToken cancellationToken)
    {
        if (!HasRecoverableContent(snapshot))
        {
            ClearCore();
            return;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var plaintext = AppJsonSerializer.SerializeToUtf8Bytes(snapshot, JsonOptions);
        var key = await ReadEncryptionKeyAsync(createIfMissing: true, cancellationToken);
        var nonce = RandomNumberGenerator.GetBytes(NonceSize);
        var ciphertext = new byte[plaintext.Length];
        var tag = new byte[AuthenticationTagSize];
        try
        {
            using var aes = new AesGcm(key, AuthenticationTagSize);
            aes.Encrypt(nonce, plaintext, ciphertext, tag, EncryptionContext);

            var encrypted = new EncryptedComposerRecoveryDocument(
                CurrentSchemaVersion,
                EncryptionAlgorithm,
                Convert.ToBase64String(nonce),
                Convert.ToBase64String(ciphertext),
                Convert.ToBase64String(tag));
            var temporaryPath = $"{path}.{Guid.NewGuid():N}.tmp";
            try
            {
                await File.WriteAllTextAsync(
                    temporaryPath,
                    AppJsonSerializer.Serialize(encrypted, JsonOptions) + Environment.NewLine,
                    cancellationToken);
                RestrictFilePermissions(temporaryPath);
                File.Move(temporaryPath, path, overwrite: true);
                RestrictFilePermissions(path);
            }
            finally
            {
                try
                {
                    File.Delete(temporaryPath);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                }
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    public async Task ClearAsync(CancellationToken cancellationToken)
    {
        await pathLock.WaitAsync(cancellationToken);
        try
        {
            ClearCore();
        }
        finally
        {
            pathLock.Release();
        }
    }

    private void ClearCore()
    {
        if (File.Exists(path))
        {
            File.Delete(path);
        }
    }

    private async Task<ComposerRecoverySnapshot> DecryptAsync(
        EncryptedComposerRecoveryDocument encrypted,
        CancellationToken cancellationToken)
    {
        var key = await ReadEncryptionKeyAsync(createIfMissing: false, cancellationToken);
        byte[]? plaintext = null;
        try
        {
            var nonce = DecodeExact(encrypted.Nonce, NonceSize, "nonce");
            var ciphertext = Convert.FromBase64String(encrypted.Ciphertext);
            var tag = DecodeExact(encrypted.Tag, AuthenticationTagSize, "authentication tag");
            plaintext = new byte[ciphertext.Length];
            using var aes = new AesGcm(key, AuthenticationTagSize);
            aes.Decrypt(nonce, ciphertext, tag, plaintext, EncryptionContext);

            var snapshot = AppJsonSerializer.Deserialize<ComposerRecoverySnapshot>(plaintext, JsonOptions);
            if (!IsSupportedSnapshot(snapshot) || snapshot!.SchemaVersion != encrypted.SchemaVersion)
            {
                throw new InvalidDataException("The encrypted composer recovery snapshot has an unsupported schema.");
            }

            return snapshot;
        }
        catch (Exception exception) when (
            exception is FormatException or JsonException or CryptographicException)
        {
            throw new InvalidDataException(
                "The encrypted composer recovery snapshot could not be authenticated and was left unchanged.",
                exception);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            if (plaintext is not null)
            {
                CryptographicOperations.ZeroMemory(plaintext);
            }
        }
    }

    private async Task<byte[]> ReadEncryptionKeyAsync(
        bool createIfMissing,
        CancellationToken cancellationToken)
    {
        var encoded = await secretStore.ReadAsync(EncryptionKeyName, cancellationToken);
        if (string.IsNullOrWhiteSpace(encoded) && createIfMissing)
        {
            var generated = RandomNumberGenerator.GetBytes(EncryptionKeySize);
            try
            {
                encoded = Convert.ToBase64String(generated);
                await secretStore.SaveAsync(EncryptionKeyName, encoded, cancellationToken);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(generated);
            }
        }

        if (string.IsNullOrWhiteSpace(encoded))
        {
            throw new InvalidDataException(
                "The composer recovery encryption key is unavailable. The recovery file was left unchanged.");
        }

        try
        {
            return DecodeExact(encoded, EncryptionKeySize, "encryption key");
        }
        catch (FormatException exception)
        {
            throw new InvalidDataException(
                "The composer recovery encryption key is invalid. The recovery file was left unchanged.",
                exception);
        }
    }

    private static byte[] DecodeExact(string encoded, int expectedLength, string label)
    {
        var value = Convert.FromBase64String(encoded);
        if (value.Length == expectedLength)
        {
            return value;
        }

        CryptographicOperations.ZeroMemory(value);
        throw new InvalidDataException($"The composer recovery {label} has an invalid length.");
    }

    private static bool IsSupportedEncryptedDocument(EncryptedComposerRecoveryDocument? document) =>
        document is not null &&
        document.SchemaVersion == CurrentSchemaVersion &&
        string.Equals(document.Algorithm, EncryptionAlgorithm, StringComparison.Ordinal) &&
        !string.IsNullOrWhiteSpace(document.Nonce) &&
        !string.IsNullOrWhiteSpace(document.Ciphertext) &&
        !string.IsNullOrWhiteSpace(document.Tag);

    private static bool IsSupportedSnapshot(ComposerRecoverySnapshot? snapshot) =>
        snapshot is not null &&
        snapshot.SchemaVersion == CurrentSchemaVersion &&
        snapshot.Attachments is not null &&
        HasRecoverableContent(snapshot);

    private static bool HasRecoverableContent(ComposerRecoverySnapshot snapshot) =>
        !string.IsNullOrWhiteSpace(snapshot.To) ||
        !string.IsNullOrWhiteSpace(snapshot.Cc) ||
        !string.IsNullOrWhiteSpace(snapshot.Bcc) ||
        !string.IsNullOrWhiteSpace(snapshot.Subject) ||
        !string.IsNullOrWhiteSpace(snapshot.Body) ||
        snapshot.Attachments is { Count: > 0 };

    private static void RestrictFilePermissions(string filePath)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        File.SetUnixFileMode(filePath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }
}
