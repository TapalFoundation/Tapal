using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Tapal.Platform;

namespace Tapal.App.Services;

public sealed record EncryptedPrivateJsonDocument(
    int EnvelopeVersion,
    string Algorithm,
    string Nonce,
    string Ciphertext,
    string Tag);

public sealed class EncryptedPrivateJsonFileStore
{
    private const int CurrentEnvelopeVersion = 1;
    private const int EncryptionKeySize = 32;
    private const int NonceSize = 12;
    private const int AuthenticationTagSize = 16;
    private const string EncryptionAlgorithm = "AES-256-GCM";

    private readonly string path;
    private readonly string keyName;
    private readonly byte[] encryptionContext;
    private readonly ISecretStore secretStore;
    private readonly SemaphoreSlim mutationGate = new(1, 1);
    private long latestIssuedMutation;

    public EncryptedPrivateJsonFileStore(
        IPlatformServices platformServices,
        string path,
        string keyName,
        string encryptionContext)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentException.ThrowIfNullOrWhiteSpace(keyName);
        ArgumentException.ThrowIfNullOrWhiteSpace(encryptionContext);
        this.path = path;
        this.keyName = keyName;
        this.encryptionContext = Encoding.UTF8.GetBytes(encryptionContext);
        secretStore = platformServices.SecretStore;
    }

    public async Task<T?> LoadAsync<T>(
        JsonTypeInfo<T> jsonTypeInfo,
        Func<T, bool> validator,
        CancellationToken cancellationToken)
        where T : class
    {
        return await LoadAsync(
            jsonTypeInfo,
            validator,
            legacyMigration: null,
            cancellationToken);
    }

    internal async Task<T?> LoadAsync<T>(
        JsonTypeInfo<T> jsonTypeInfo,
        Func<T, bool> validator,
        Func<T, CancellationToken, Task>? legacyMigration,
        CancellationToken cancellationToken)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(jsonTypeInfo);
        ArgumentNullException.ThrowIfNull(validator);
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
            EncryptedPrivateJsonDocument? encrypted = null;
            try
            {
                encrypted = AppJsonSerializer.Deserialize<EncryptedPrivateJsonDocument>(
                    fileContent,
                    jsonTypeInfo.Options);
            }
            catch (JsonException)
            {
                // Legacy documents may be top-level arrays or another validated JSON shape.
            }

            if (IsSupportedEnvelope(encrypted))
            {
                return await DecryptAsync(encrypted!, jsonTypeInfo, validator, cancellationToken);
            }

            if (encrypted is { EnvelopeVersion: > 0 } || !string.IsNullOrWhiteSpace(encrypted?.Algorithm))
            {
                throw new InvalidDataException("The encrypted private document has an unsupported envelope.");
            }

            var legacy = JsonSerializer.Deserialize(fileContent, jsonTypeInfo);
            if (legacy is null || !validator(legacy))
            {
                throw new InvalidDataException("The private document has an unsupported schema.");
            }

            if (legacyMigration is null)
            {
                await SaveAsync(legacy, jsonTypeInfo, cancellationToken);
            }
            else
            {
                await legacyMigration(legacy, cancellationToken);
            }

            return legacy;
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("The private document is malformed and was left unchanged.", exception);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(fileContent);
        }
    }

    public async Task SaveAsync<T>(
        T value,
        JsonTypeInfo<T> jsonTypeInfo,
        CancellationToken cancellationToken)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(value);
        ArgumentNullException.ThrowIfNull(jsonTypeInfo);
        var mutation = Interlocked.Increment(ref latestIssuedMutation);
        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            if (mutation != Volatile.Read(ref latestIssuedMutation))
            {
                return;
            }

            await WriteEncryptedAsync(value, jsonTypeInfo, cancellationToken);
        }
        finally
        {
            mutationGate.Release();
        }
    }

    public async Task ClearAsync(CancellationToken cancellationToken)
    {
        var mutation = Interlocked.Increment(ref latestIssuedMutation);
        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            if (mutation != Volatile.Read(ref latestIssuedMutation))
            {
                return;
            }

            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        finally
        {
            mutationGate.Release();
        }
    }

    private async Task WriteEncryptedAsync<T>(
        T value,
        JsonTypeInfo<T> jsonTypeInfo,
        CancellationToken cancellationToken)
    {
        var encryptedBytes = await EncryptToUtf8JsonAsync(value, jsonTypeInfo, cancellationToken);
        try
        {
            await OwnerOnlyFileWriter.WriteAllBytesAtomicAsync(
                path,
                encryptedBytes,
                cancellationToken);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(encryptedBytes);
        }
    }

    internal async Task<byte[]> EncryptToUtf8JsonAsync<T>(
        T value,
        JsonTypeInfo<T> jsonTypeInfo,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(value);
        ArgumentNullException.ThrowIfNull(jsonTypeInfo);
        var plaintext = JsonSerializer.SerializeToUtf8Bytes(value, jsonTypeInfo);
        var key = await ReadEncryptionKeyAsync(createIfMissing: true, cancellationToken);
        var nonce = RandomNumberGenerator.GetBytes(NonceSize);
        var ciphertext = new byte[plaintext.Length];
        var tag = new byte[AuthenticationTagSize];
        try
        {
            using var aes = new AesGcm(key, AuthenticationTagSize);
            aes.Encrypt(nonce, plaintext, ciphertext, tag, encryptionContext);
            var encrypted = new EncryptedPrivateJsonDocument(
                CurrentEnvelopeVersion,
                EncryptionAlgorithm,
                Convert.ToBase64String(nonce),
                Convert.ToBase64String(ciphertext),
                Convert.ToBase64String(tag));
            return AppJsonSerializer.SerializeToUtf8Bytes(encrypted, jsonTypeInfo.Options);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    private async Task<T> DecryptAsync<T>(
        EncryptedPrivateJsonDocument encrypted,
        JsonTypeInfo<T> jsonTypeInfo,
        Func<T, bool> validator,
        CancellationToken cancellationToken)
        where T : class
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
            aes.Decrypt(nonce, ciphertext, tag, plaintext, encryptionContext);

            var value = JsonSerializer.Deserialize(plaintext, jsonTypeInfo);
            if (value is null || !validator(value))
            {
                throw new InvalidDataException("The encrypted private document has an unsupported schema.");
            }

            return value;
        }
        catch (Exception exception) when (
            exception is FormatException or JsonException or CryptographicException)
        {
            throw new InvalidDataException(
                "The encrypted private document could not be authenticated and was left unchanged.",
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
        var encoded = await secretStore.ReadAsync(keyName, cancellationToken);
        if (string.IsNullOrWhiteSpace(encoded) && createIfMissing)
        {
            var generated = RandomNumberGenerator.GetBytes(EncryptionKeySize);
            try
            {
                encoded = Convert.ToBase64String(generated);
                await secretStore.SaveAsync(keyName, encoded, cancellationToken);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(generated);
            }
        }

        if (string.IsNullOrWhiteSpace(encoded))
        {
            throw new InvalidDataException(
                "The private document encryption key is unavailable. The file was left unchanged.");
        }

        try
        {
            return DecodeExact(encoded, EncryptionKeySize, "encryption key");
        }
        catch (FormatException exception)
        {
            throw new InvalidDataException(
                "The private document encryption key is invalid. The file was left unchanged.",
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
        throw new InvalidDataException($"The private document {label} has an invalid length.");
    }

    private static bool IsSupportedEnvelope(EncryptedPrivateJsonDocument? document) =>
        document is not null &&
        document.EnvelopeVersion == CurrentEnvelopeVersion &&
        string.Equals(document.Algorithm, EncryptionAlgorithm, StringComparison.Ordinal) &&
        !string.IsNullOrWhiteSpace(document.Nonce) &&
        !string.IsNullOrWhiteSpace(document.Ciphertext) &&
        !string.IsNullOrWhiteSpace(document.Tag);

}
