using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Tapal.App.Services;
using Tapal.Platform;

namespace Tapal.Data.Store.Documents;

public sealed partial class EncryptedPrivateJsonStorage
{
    internal const int CurrentEnvelopeVersion = 1;
    private const int EncryptionKeySize = 32;
    private const int NonceSize = 12;
    private const int AuthenticationTagSize = 16;
    internal const string EncryptionAlgorithm = "AES-256-GCM";

    private readonly string path;
    private readonly string keyName;
    private readonly byte[] encryptionContext;
    private readonly ISecretStore secretStore;
    private readonly IPrivateDocumentMutationAdmission mutationAdmission;
    private readonly Func<JsonSerializerOptions, JsonTypeInfo<EncryptedPrivateJsonDocument>> envelopeMetadata;
    private readonly object mutationOrderLock = new();
    private Task mutationTail = Task.CompletedTask;

    public EncryptedPrivateJsonStorage(
        IPlatformServices platformServices,
        string path,
        string keyName,
        string encryptionContext,
        IPrivateDocumentMutationAdmission mutationAdmission,
        Func<JsonSerializerOptions, JsonTypeInfo<EncryptedPrivateJsonDocument>> envelopeMetadata)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentException.ThrowIfNullOrWhiteSpace(keyName);
        ArgumentException.ThrowIfNullOrWhiteSpace(encryptionContext);
        this.path = path;
        this.keyName = keyName;
        this.encryptionContext = Encoding.UTF8.GetBytes(encryptionContext);
        secretStore = platformServices.SecretStore;
        ArgumentNullException.ThrowIfNull(mutationAdmission);
        ArgumentNullException.ThrowIfNull(envelopeMetadata);
        this.mutationAdmission = mutationAdmission;
        this.envelopeMetadata = envelopeMetadata;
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

    internal Task<T?> LoadAsync<T>(
        JsonTypeInfo<T> jsonTypeInfo,
        Func<T, bool> validator,
        Func<T, CancellationToken, Task>? legacyMigration,
        CancellationToken cancellationToken)
        where T : class => LoadAsync(jsonTypeInfo, validator, legacyMigration, cancellationToken, maximumFileBytes: null);

    internal Task<T?> LoadAsync<T>(
        JsonTypeInfo<T> jsonTypeInfo,
        Func<T, bool> validator,
        Func<T, CancellationToken, Task>? legacyMigration,
        CancellationToken cancellationToken,
        int? maximumFileBytes,
        Action<ReadOnlyMemory<byte>>? rawJsonValidator = null,
        Func<ReadOnlyMemory<byte>, JsonTypeInfo<T>>? fixedTypeInfoSelector = null)
        where T : class
        => mutationAdmission.RunAsync(
            () => LoadProfileDocumentCoreAsync(jsonTypeInfo, validator, legacyMigration, cancellationToken,
                maximumFileBytes, rawJsonValidator, fixedTypeInfoSelector), cancellationToken);

    private async Task<T?> LoadProfileDocumentCoreAsync<T>(
        JsonTypeInfo<T> jsonTypeInfo,
        Func<T, bool> validator,
        Func<T, CancellationToken, Task>? legacyMigration,
        CancellationToken cancellationToken,
        int? maximumFileBytes,
        Action<ReadOnlyMemory<byte>>? rawJsonValidator = null,
        Func<ReadOnlyMemory<byte>, JsonTypeInfo<T>>? fixedTypeInfoSelector = null)
        where T : class
    {
        using var buffers = ProfileDocumentBufferScope.ReserveOptional();
        if (buffers is not null)
        {
            try
            {
                return await LoadProfileDocumentCoreAsyncWithOwnedBuffers(jsonTypeInfo, validator, legacyMigration, cancellationToken, maximumFileBytes, rawJsonValidator, buffers, fixedTypeInfoSelector);
            }
            catch (Exception body) { buffers.RecordBodyFailure(body); throw; }
        }

        ArgumentNullException.ThrowIfNull(jsonTypeInfo);
        ArgumentNullException.ThrowIfNull(validator);
        byte[] fileContent;
        if (maximumFileBytes is { } maximum)
        {
            // Opt-in for a finite retained document. Both read modes distinguish
            // genuine absence from empty or inaccessible content; this mode
            // also enforces the caller's exact byte budget.
            if (maximum <= 0) throw new ArgumentOutOfRangeException(nameof(maximumFileBytes));
            try { fileContent = await ReadBoundedFileAsync(maximum, cancellationToken); }
            catch (FileNotFoundException) { return null; }
            catch (DirectoryNotFoundException) { return null; }
        }
        else
        {
            try
            {
                fileContent = await ProfileDocumentPhysicalFile.ReadAllBytesAsync(path, cancellationToken);
            }
            catch (FileNotFoundException)
            {
                return null;
            }
            catch (DirectoryNotFoundException)
            {
                return null;
            }

            if (fileContent.Length == 0)
                throw new InvalidDataException("The private document is empty and was left unchanged.");
        }

        try
        {
            // Account configuration opts into a raw structural check before
            // either envelope or legacy payload binding can collapse members.
            rawJsonValidator?.Invoke(fileContent);
            EncryptedPrivateJsonDocument? encrypted = null;
            try
            {
                encrypted = JsonSerializer.Deserialize(
                    fileContent,
                    envelopeMetadata(jsonTypeInfo.Options));
            }
            catch (JsonException)
            {
                // Legacy documents may be top-level arrays or another validated JSON shape.
            }

            if (IsSupportedEnvelope(encrypted))
            {
                return await DecryptAsync(encrypted!, jsonTypeInfo, validator,
                    rawJsonValidator, cancellationToken, fixedTypeInfoSelector: fixedTypeInfoSelector);
            }

            if (encrypted is { EnvelopeVersion: > 0 } || !string.IsNullOrWhiteSpace(encrypted?.Algorithm))
            {
                throw new InvalidDataException("The encrypted private document has an unsupported envelope.");
            }

            var selectedTypeInfo = fixedTypeInfoSelector?.Invoke(fileContent) ?? jsonTypeInfo;
            var legacy = JsonSerializer.Deserialize(fileContent, selectedTypeInfo);
            if (legacy is null || !validator(legacy))
            {
                throw new InvalidDataException("The private document has an unsupported schema.");
            }

            if (legacyMigration is null)
            {
                await SaveLegacyIfUnchangedAsync(
                    legacy, selectedTypeInfo, fileContent, maximumFileBytes, cancellationToken);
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

    /// <summary>
    /// Observe only an authenticated envelope. Unlike LoadAsync, this method
    /// never accepts or migrates a plaintext legacy document. Its two raw
    /// validators run before the respective envelope and payload bindings.
    /// </summary>
    internal Task<T?> LoadAuthenticatedAsync<T>(
        JsonTypeInfo<T> jsonTypeInfo,
        Func<T, bool> validator,
        CancellationToken cancellationToken,
        int maximumFileBytes,
        Action<ReadOnlyMemory<byte>> validateEnvelopeJson,
        Action<ReadOnlyMemory<byte>> validatePayloadJson,
        bool classifyUnavailableKeyRead = false)
        where T : class
        => mutationAdmission.RunAsync(
            () => LoadAuthenticatedProfileDocumentCoreAsync(jsonTypeInfo, validator, cancellationToken,
                maximumFileBytes, validateEnvelopeJson, validatePayloadJson, classifyUnavailableKeyRead), cancellationToken);

    private async Task<T?> LoadAuthenticatedProfileDocumentCoreAsync<T>(
        JsonTypeInfo<T> jsonTypeInfo,
        Func<T, bool> validator,
        CancellationToken cancellationToken,
        int maximumFileBytes,
        Action<ReadOnlyMemory<byte>> validateEnvelopeJson,
        Action<ReadOnlyMemory<byte>> validatePayloadJson,
        bool classifyUnavailableKeyRead = false)
        where T : class
    {
        using var buffers = ProfileDocumentBufferScope.ReserveOptional();
        if (buffers is not null)
        {
            try
            {
                return await LoadAuthenticatedProfileDocumentCoreAsyncWithOwnedBuffers(jsonTypeInfo, validator, cancellationToken, maximumFileBytes, validateEnvelopeJson, validatePayloadJson, classifyUnavailableKeyRead, buffers);
            }
            catch (Exception body) { buffers.RecordBodyFailure(body); throw; }
        }

        ArgumentNullException.ThrowIfNull(jsonTypeInfo);
        ArgumentNullException.ThrowIfNull(validator);
        ArgumentNullException.ThrowIfNull(validateEnvelopeJson);
        ArgumentNullException.ThrowIfNull(validatePayloadJson);
        if (maximumFileBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maximumFileBytes));

        byte[] fileContent;
        try { fileContent = await ReadBoundedFileAsync(maximumFileBytes, cancellationToken); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }

        try
        {
            return await ReadAuthenticatedEnvelopeCoreAsync(
                fileContent, jsonTypeInfo, validator, validateEnvelopeJson,
                validatePayloadJson, cancellationToken, classifyUnavailableKeyRead);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(fileContent);
        }
    }

    private Task<T> ReadAuthenticatedEnvelopeCoreAsync<T>(
        ReadOnlyMemory<byte> fileContent, JsonTypeInfo<T> jsonTypeInfo,
        Func<T, bool> validator, Action<ReadOnlyMemory<byte>> validateEnvelopeJson,
        Action<ReadOnlyMemory<byte>> validatePayloadJson, CancellationToken cancellationToken,
        bool classifyUnavailableKeyRead)
        where T : class
    {
        validateEnvelopeJson(fileContent);
        EncryptedPrivateJsonDocument? encrypted;
        try
        {
            encrypted = JsonSerializer.Deserialize(
                fileContent.Span, envelopeMetadata(jsonTypeInfo.Options));
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException(
                "The private document is not an authenticated envelope and was left unchanged.", exception);
        }

        if (!IsSupportedEnvelope(encrypted))
            throw new InvalidDataException(
                "The private document has no supported authenticated envelope and was left unchanged.");
        return DecryptAsync(encrypted!, jsonTypeInfo, validator,
            validatePayloadJson, cancellationToken, classifyUnavailableKeyRead);
    }

    private async Task<byte[]> ReadBoundedFileAsync(int maximum, CancellationToken cancellationToken, ProfileDocumentBufferScope? returnedBufferOwner = null)
    {
        if (returnedBufferOwner is not null)
        {
            try { return await ReadBoundedFileAsyncWithOwnedBuffers(maximum, cancellationToken, returnedBufferOwner); }
            catch (Exception body) { returnedBufferOwner.RecordBodyFailure(body); throw; }
        }

        byte[]? bytes = null;
        try
        {
            await using var streamOwner = ProfileDocumentPhysicalScope<FileStream>.Acquire(() =>
                new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                    64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan));
            var stream = streamOwner.Actual;
            try
            {
            var length = stream.Length;
            if (length <= 0 || length > maximum)
                throw new InvalidDataException("The private document is empty or exceeds its supported size.");
            bytes = new byte[checked((int)length)];
            await stream.ReadExactlyAsync(bytes, cancellationToken);
            var extra = new byte[1];
            if (await stream.ReadAsync(extra, cancellationToken) != 0)
                throw new InvalidDataException("The private document changed while it was read.");
            return bytes;
            }
            catch (Exception body)
            {
                streamOwner.RecordBodyFailure(body);
                throw;
            }
        }
        catch { if (bytes is not null) CryptographicOperations.ZeroMemory(bytes); throw; }
    }

    public Task SaveAsync<T>(
        T value,
        JsonTypeInfo<T> jsonTypeInfo,
        CancellationToken cancellationToken)
        where T : class => SaveAsync(value, jsonTypeInfo, cancellationToken, maximumFileBytes: null);

    internal Task SaveAsync<T>(
        T value,
        JsonTypeInfo<T> jsonTypeInfo,
        CancellationToken cancellationToken,
        int? maximumFileBytes)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(value);
        ArgumentNullException.ThrowIfNull(jsonTypeInfo);
        return EnqueueMutationAsync(
            token => WriteEncryptedAsync(value, jsonTypeInfo, token, maximumFileBytes),
            cancellationToken);
    }

    public Task ClearAsync(CancellationToken cancellationToken) =>
        EnqueueMutationAsync(token =>
        {
            token.ThrowIfCancellationRequested();
            // File.Delete succeeds for genuine absence and reports inaccessible
            // or malformed existing paths instead of File.Exists hiding them.
            File.Delete(path);
            return Task.CompletedTask;
        }, cancellationToken);

    private async Task SaveLegacyIfUnchangedAsync<T>(
        T value,
        JsonTypeInfo<T> jsonTypeInfo,
        byte[] observedBytes,
        int? maximumFileBytes,
        CancellationToken cancellationToken)
        where T : class =>
        await EnqueueMutationAsync(async token =>
        {
            using var buffers = ProfileDocumentBufferScope.ReserveOptional();
            if (buffers is not null)
            {
                try { await SaveLegacyIfUnchangedWithOwnedBuffers(value, jsonTypeInfo, observedBytes, maximumFileBytes, token, buffers); return; }
                catch (Exception body) { buffers.RecordBodyFailure(body); throw; }
            }

            var currentBytes = maximumFileBytes is { } maximum
                ? await ReadBoundedFileAsync(maximum, token)
                : await ProfileDocumentPhysicalFile.ReadAllBytesAsync(path, token);
            try
            {
                if (!currentBytes.AsSpan().SequenceEqual(observedBytes))
                    throw new InvalidDataException(
                        "The private document changed during legacy migration and was left unchanged.");

                await WriteEncryptedAsync(value, jsonTypeInfo, token, maximumFileBytes);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(currentBytes);
            }
        }, cancellationToken);

    private Task EnqueueMutationAsync(
        Func<CancellationToken, Task> mutation,
        CancellationToken cancellationToken)
        => mutationAdmission.RunAsync(
            () => EnqueueProfileMutationCoreAsync(mutation, cancellationToken), cancellationToken);

    private async Task EnqueueProfileMutationCoreAsync(
        Func<CancellationToken, Task> mutation,
        CancellationToken cancellationToken)
    {
        Task predecessor;
        var completed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (mutationOrderLock)
        {
            predecessor = mutationTail;
            mutationTail = completed.Task;
        }

        try
        {
            // A cancelled waiter must not release its successor until the
            // predecessor finishes; otherwise the successor can overlap it.
            await predecessor;
            cancellationToken.ThrowIfCancellationRequested();
            await mutation(cancellationToken);
        }
        finally
        {
            completed.TrySetResult(true);
        }
    }

    /// <summary>
    /// No-key/no-path observation for the original source-generated metadata
    /// and default encoder. This is a conservative wire bound, not encryption,
    /// an exact future ciphertext length or permission to publish a document.
    /// Existing write paths do not enter this opt-in observation.
    /// </summary>
    internal async Task<CapacityObservation> ObserveCapacityAsync<T>(T value,
        JsonTypeInfo<T> jsonTypeInfo, int maximumFileBytes, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(value);
        ArgumentNullException.ThrowIfNull(jsonTypeInfo);
        if (maximumFileBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maximumFileBytes));
        token.ThrowIfCancellationRequested();
        var envelopeInfo = envelopeMetadata(jsonTypeInfo.Options);
        bool Supported(System.Text.Json.Serialization.Metadata.JsonTypeInfo info) =>
            info.Kind == System.Text.Json.Serialization.Metadata.JsonTypeInfoKind.Object &&
            info.OriginatingResolver is System.Text.Json.Serialization.JsonSerializerContext &&
            info.OnSerializing is null && info.OnSerialized is null &&
            info.PolymorphismOptions is null &&
            !info.Properties.Any(property => property.CustomConverter is not null ||
                property.ShouldSerialize is not null || property.IsExtensionData) &&
            info.Options.Converters.Count == 0 &&
            (info.Options.Encoder is null || ReferenceEquals(info.Options.Encoder,
                System.Text.Encodings.Web.JavaScriptEncoder.Default));
        if (!Supported(jsonTypeInfo) || !Supported(envelopeInfo))
            return new(false, false, null, null, maximumFileBytes);

        // All 64 Base64 symbols AND padding are qualified through the SAME
        // selected BCL encoder. No arbitrary/custom-encoder guarantee follows.
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/=";
        var maximumSymbolBytes = 0;
        foreach (var symbol in alphabet)
            maximumSymbolBytes = Math.Max(maximumSymbolBytes,
                JsonEncodedText.Encode(symbol.ToString(), envelopeInfo.Options.Encoder).EncodedUtf8Bytes.Length);
        using var structural = new CapacityCountingStream(maximumFileBytes);
        using var payload = new CapacityCountingStream(maximumFileBytes);
        try
        {
            // SAME original envelope metadata supplies exact structural spelling,
            // whitespace, naming and version/algorithm constants. Empty strings
            // count their quotes; nonempty encoded contents are added below.
            await JsonSerializer.SerializeAsync(structural,
                new EncryptedPrivateJsonDocument(CurrentEnvelopeVersion, EncryptionAlgorithm, "", "", ""),
                envelopeInfo, token).ConfigureAwait(false);
            await JsonSerializer.SerializeAsync(payload, value, jsonTypeInfo, token).ConfigureAwait(false);
            static long Base64Characters(long bytes) => checked(4 * ((bytes + 2) / 3));
            var symbols = checked(Base64Characters(NonceSize) + Base64Characters(payload.Written) +
                Base64Characters(AuthenticationTagSize));
            var upper = checked(structural.Written + symbols * maximumSymbolBytes);
            return new(true, upper <= maximumFileBytes, payload.Written, upper, maximumFileBytes);
        }
        catch (CapacityObservationLimitException)
        {
            // A bounded observation stopped before allocating a whole payload or
            // envelope byte array. This says fit was NOT confirmed, not that
            // actual randomly encrypted bytes necessarily exceed the limit.
            return new(true, false, null, null, maximumFileBytes);
        }
    }

    internal readonly record struct CapacityObservation(bool MetadataSupported,
        bool GuaranteedFits, long? EncodedPayloadBytes, long? EncryptedWireUpperBound,
        int MaximumWireBytes);

    private sealed class CapacityObservationLimitException : IOException { }

    // Count-only serializer destination. It owns no payload, file, key, native
    // handle or path and refuses before accepting bytes beyond its finite cap.
    private sealed class CapacityCountingStream(long maximum) : Stream
    {
        internal long Written { get; private set; }
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => Written;
        public override long Position { get => Written; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));
        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (buffer.Length > maximum - Written) throw new CapacityObservationLimitException();
            Written += buffer.Length;
        }
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Write(buffer.Span);
            return ValueTask.CompletedTask;
        }
    }

    private async Task WriteEncryptedAsync<T>(
        T value,
        JsonTypeInfo<T> jsonTypeInfo,
        CancellationToken cancellationToken,
        int? maximumFileBytes)
    {
        using var buffers = ProfileDocumentBufferScope.ReserveOptional();
        if (buffers is not null)
        {
            try
            {
                await WriteEncryptedAsyncWithOwnedBuffers(value, jsonTypeInfo, cancellationToken, maximumFileBytes, buffers);
                return;
            }
            catch (Exception body) { buffers.RecordBodyFailure(body); throw; }
        }

        var encryptedBytes = await EncryptToUtf8JsonAsync(value, jsonTypeInfo, cancellationToken);
        try
        {
            if (maximumFileBytes is { } maximum && (maximum <= 0 || encryptedBytes.Length > maximum))
                throw new InvalidDataException("The private document exceeds its supported size.");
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

    internal Task<byte[]> EncryptToUtf8JsonAsync<T>(
        T value,
        JsonTypeInfo<T> jsonTypeInfo,
        CancellationToken cancellationToken, ProfileDocumentBufferScope? returnedBufferOwner = null, bool createIfMissing = true)
        => mutationAdmission.RunAsync(
            () => EncryptProfileDocumentCoreAsync(value, jsonTypeInfo, cancellationToken, returnedBufferOwner, createIfMissing), cancellationToken);

    private async Task<byte[]> EncryptProfileDocumentCoreAsync<T>(
        T value,
        JsonTypeInfo<T> jsonTypeInfo,
        CancellationToken cancellationToken, ProfileDocumentBufferScope? returnedBufferOwner = null, bool createIfMissing = true)
    {
        using var buffers = ProfileDocumentBufferScope.ReserveOptional();
        if (buffers is not null)
        {
            try
            {
                return await EncryptProfileDocumentCoreAsyncWithOwnedBuffers(value, jsonTypeInfo, cancellationToken, returnedBufferOwner ?? throw new InvalidOperationException("The selected encrypted output has no actual receiving buffer owner."), buffers, createIfMissing);
            }
            catch (Exception body) { buffers.RecordBodyFailure(body); throw; }
        }

        ArgumentNullException.ThrowIfNull(value);
        ArgumentNullException.ThrowIfNull(jsonTypeInfo);
        var plaintext = JsonSerializer.SerializeToUtf8Bytes(value, jsonTypeInfo);
        byte[]? key = null;
        try
        {
            key = await ReadEncryptionKeyAsync(createIfMissing, cancellationToken);
            var nonce = RandomNumberGenerator.GetBytes(NonceSize);
            var ciphertext = new byte[plaintext.Length];
            var tag = new byte[AuthenticationTagSize];
            using var aesOwner = ProfileDocumentPhysicalScope<AesGcm>.Acquire(() => new AesGcm(key, AuthenticationTagSize));
            var aes = aesOwner.Actual;
            try
            {
                aes.Encrypt(nonce, plaintext, ciphertext, tag, encryptionContext);
                var encrypted = new EncryptedPrivateJsonDocument(
                    CurrentEnvelopeVersion,
                    EncryptionAlgorithm,
                    Convert.ToBase64String(nonce),
                    Convert.ToBase64String(ciphertext),
                    Convert.ToBase64String(tag));
                return JsonSerializer.SerializeToUtf8Bytes(encrypted, envelopeMetadata(jsonTypeInfo.Options));
            }
            catch (Exception body)
            {
                aesOwner.RecordBodyFailure(body);
                throw;
            }
        }
        finally
        {
            if (key is not null)
            {
                CryptographicOperations.ZeroMemory(key);
            }
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    private async Task<T> DecryptAsync<T>(
        EncryptedPrivateJsonDocument encrypted,
        JsonTypeInfo<T> jsonTypeInfo,
        Func<T, bool> validator,
        Action<ReadOnlyMemory<byte>>? rawJsonValidator,
        CancellationToken cancellationToken,
        bool classifyUnavailableKeyRead = false,
        Func<ReadOnlyMemory<byte>, T?>? readCanonicalPayload = null,
        Func<ReadOnlyMemory<byte>, JsonTypeInfo<T>>? fixedTypeInfoSelector = null)
        where T : class
    {
        using var buffers = ProfileDocumentBufferScope.ReserveOptional();
        if (buffers is not null)
        {
            try
            {
                return await DecryptAsyncWithOwnedBuffers(encrypted, jsonTypeInfo, validator, rawJsonValidator,
                    cancellationToken, classifyUnavailableKeyRead, buffers, readCanonicalPayload, fixedTypeInfoSelector);
            }
            catch (Exception body) { buffers.RecordBodyFailure(body); throw; }
        }

        var key = await ReadEncryptionKeyAsync(
            createIfMissing: false, cancellationToken, classifyUnavailableKeyRead);
        byte[]? plaintext = null;
        try
        {
            var nonce = DecodeExact(encrypted.Nonce, NonceSize, "nonce");
            var ciphertext = Convert.FromBase64String(encrypted.Ciphertext);
            var tag = DecodeExact(encrypted.Tag, AuthenticationTagSize, "authentication tag");
            plaintext = new byte[ciphertext.Length];
            using var aesOwner = ProfileDocumentPhysicalScope<AesGcm>.Acquire(() => new AesGcm(key, AuthenticationTagSize));
            var aes = aesOwner.Actual;
            try
            {
                aes.Decrypt(nonce, ciphertext, tag, plaintext, encryptionContext);

                T? value;
                if (readCanonicalPayload is null)
                {
                    rawJsonValidator?.Invoke(plaintext);
                    value = JsonSerializer.Deserialize(plaintext, fixedTypeInfoSelector?.Invoke(plaintext) ?? jsonTypeInfo);
                }
                else value = readCanonicalPayload(plaintext);
                if (value is null || !validator(value))
                {
                    throw new InvalidDataException("The encrypted private document has an unsupported schema.");
                }

                return value;
            }
            catch (Exception body)
            {
                aesOwner.RecordBodyFailure(body is FormatException or JsonException or CryptographicException
                    ? new InvalidDataException("The encrypted private document could not be authenticated and was left unchanged.", body)
                    : body);
                throw;
            }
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
        CancellationToken cancellationToken,
        bool classifyUnavailableKeyRead = false, ProfileDocumentBufferScope? returnedBufferOwner = null)
    {
        if (returnedBufferOwner is not null)
        {
            using var temporary = ProfileDocumentBufferScope.ReserveOptional() ??
                throw new InvalidOperationException("The actual selected key producer has no private physical custody.");
            try { return await ReadEncryptionKeyAsyncWithOwnedBuffers(createIfMissing, cancellationToken, classifyUnavailableKeyRead, temporary, returnedBufferOwner); }
            catch (Exception body) { temporary.RecordBodyFailure(body); returnedBufferOwner.RecordBodyFailure(body); throw; }
        }

        string? encoded;
        try
        {
            encoded = await secretStore.ReadAsync(keyName, cancellationToken);
        }
        catch (InvalidOperationException exception) when (classifyUnavailableKeyRead)
        {
            // Secure-store adapters use this type for locked/unavailable reads.
            // Scope the conversion to the exact authenticated observation;
            // other private-file callers retain their existing exception API.
            throw new InvalidDataException(
                "The private document encryption key could not be read. The file was left unchanged.",
                exception);
        }
        if (string.IsNullOrWhiteSpace(encoded) && createIfMissing)
        {
            var generated = RandomNumberGenerator.GetBytes(EncryptionKeySize);
            try
            {
                encoded = await secretStore.GetOrCreateAsync(
                    keyName, Convert.ToBase64String(generated), cancellationToken);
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

    private static byte[] DecodeExact(string encoded, int expectedLength, string label, ProfileDocumentBufferScope? returnedBufferOwner = null)
    {
        if (returnedBufferOwner is not null)
        {
            try
            {
                var decoded = returnedBufferOwner.Produce(() => Convert.FromBase64String(encoded));
                if (decoded.Length == expectedLength) return decoded;
                var invalid = new InvalidDataException($"The private document {label} has an invalid length.");
                returnedBufferOwner.RecordBodyFailure(invalid); returnedBufferOwner.Clear(decoded); throw invalid;
            }
            catch (Exception body) { returnedBufferOwner.RecordBodyFailure(body); throw; }
        }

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

    private async Task<T?> LoadProfileDocumentCoreAsyncWithOwnedBuffers<T>(
        JsonTypeInfo<T> jsonTypeInfo, Func<T, bool> validator, Func<T, CancellationToken, Task>? legacyMigration,
        CancellationToken cancellationToken, int? maximumFileBytes, Action<ReadOnlyMemory<byte>>? rawJsonValidator,
        ProfileDocumentBufferScope buffers, Func<ReadOnlyMemory<byte>, JsonTypeInfo<T>>? fixedTypeInfoSelector = null) where T : class
    {
        ArgumentNullException.ThrowIfNull(jsonTypeInfo);
        ArgumentNullException.ThrowIfNull(validator);
        byte[] fileContent;
        if (maximumFileBytes is { } maximum)
        {
            // Opt-in for a finite retained document. Both read modes distinguish
            // genuine absence from empty or inaccessible content; this mode
            // also enforces the caller's exact byte budget.
            if (maximum <= 0) throw new ArgumentOutOfRangeException(nameof(maximumFileBytes));
            try { fileContent = await ReadBoundedFileAsync(maximum, cancellationToken, buffers); }
            catch (FileNotFoundException) { return null; }
            catch (DirectoryNotFoundException) { return null; }
        }
        else
        {
            try
            {
                fileContent = await ProfileDocumentPhysicalFile.ReadAllBytesAsync(path, cancellationToken, buffers);
            }
            catch (FileNotFoundException)
            {
                return null;
            }
            catch (DirectoryNotFoundException)
            {
                return null;
            }

            if (fileContent.Length == 0)
                throw new InvalidDataException("The private document is empty and was left unchanged.");
        }

        try
        {
            // Account configuration opts into a raw structural check before
            // either envelope or legacy payload binding can collapse members.
            rawJsonValidator?.Invoke(fileContent);
            EncryptedPrivateJsonDocument? encrypted = null;
            try
            {
                encrypted = JsonSerializer.Deserialize(
                    fileContent,
                    envelopeMetadata(jsonTypeInfo.Options));
            }
            catch (JsonException)
            {
                // Legacy documents may be top-level arrays or another validated JSON shape.
            }

            if (IsSupportedEnvelope(encrypted))
            {
                return await DecryptAsync(encrypted!, jsonTypeInfo, validator,
                    rawJsonValidator, cancellationToken, fixedTypeInfoSelector: fixedTypeInfoSelector);
            }

            if (encrypted is { EnvelopeVersion: > 0 } || !string.IsNullOrWhiteSpace(encrypted?.Algorithm))
            {
                throw new InvalidDataException("The encrypted private document has an unsupported envelope.");
            }

            var selectedTypeInfo = fixedTypeInfoSelector?.Invoke(fileContent) ?? jsonTypeInfo;
            var legacy = JsonSerializer.Deserialize(fileContent, selectedTypeInfo);
            if (legacy is null || !validator(legacy))
            {
                throw new InvalidDataException("The private document has an unsupported schema.");
            }

            if (legacyMigration is null)
            {
                await SaveLegacyIfUnchangedAsync(
                    legacy, selectedTypeInfo, fileContent, maximumFileBytes, cancellationToken);
            }
            else
            {
                await legacyMigration(legacy, cancellationToken);
            }

            return legacy;
        }
        catch (JsonException exception)
        {
            var classified = new InvalidDataException("The private document is malformed and was left unchanged.", exception);
            buffers.RecordBodyFailure(classified); throw classified;
        }
        catch (Exception body) { buffers.RecordBodyFailure(body); throw; }
        finally
        {
            buffers.Clear(fileContent);
        }
    }

    private async Task<T?> LoadAuthenticatedProfileDocumentCoreAsyncWithOwnedBuffers<T>(
        JsonTypeInfo<T> jsonTypeInfo, Func<T, bool> validator, CancellationToken cancellationToken,
        int maximumFileBytes, Action<ReadOnlyMemory<byte>> validateEnvelopeJson,
        Action<ReadOnlyMemory<byte>> validatePayloadJson, bool classifyUnavailableKeyRead,
        ProfileDocumentBufferScope buffers) where T : class
    {
        ArgumentNullException.ThrowIfNull(jsonTypeInfo);
        ArgumentNullException.ThrowIfNull(validator);
        ArgumentNullException.ThrowIfNull(validateEnvelopeJson);
        ArgumentNullException.ThrowIfNull(validatePayloadJson);
        if (maximumFileBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maximumFileBytes));

        byte[] fileContent;
        try { fileContent = await ReadBoundedFileAsync(maximumFileBytes, cancellationToken, buffers); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }

        try
        {
            return await ReadAuthenticatedEnvelopeCoreAsync(
                fileContent, jsonTypeInfo, validator, validateEnvelopeJson,
                validatePayloadJson, cancellationToken, classifyUnavailableKeyRead);
        }
        catch (Exception body) { buffers.RecordBodyFailure(body); throw; }
        finally
        {
            buffers.Clear(fileContent);
        }
    }

    private async Task<byte[]> ReadBoundedFileAsyncWithOwnedBuffers(
        int maximum, CancellationToken cancellationToken, ProfileDocumentBufferScope returnedBufferOwner)
    {
        byte[]? bytes = null;
        try
        {
            await using var streamOwner = ProfileDocumentPhysicalScope<FileStream>.Acquire(() =>
                new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                    64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan));
            var stream = streamOwner.Actual;
            try
            {
            var length = stream.Length;
            if (length <= 0 || length > maximum)
                throw new InvalidDataException("The private document is empty or exceeds its supported size.");
            bytes = returnedBufferOwner.Produce(() => new byte[checked((int)length)]);
            await stream.ReadExactlyAsync(bytes, cancellationToken);
            var extra = returnedBufferOwner.Produce(() => new byte[1]);
            if (await stream.ReadAsync(extra, cancellationToken) != 0)
                throw new InvalidDataException("The private document changed while it was read.");
            return bytes;
            }
            catch (Exception body)
            {
                streamOwner.RecordBodyFailure(body);
                throw;
            }
        }
        catch (Exception body)
        {
            returnedBufferOwner.RecordBodyFailure(body);
            if (bytes is not null) returnedBufferOwner.Clear(bytes);
            throw;
        }
    }

    private async Task WriteEncryptedAsyncWithOwnedBuffers<T>(
        T value, JsonTypeInfo<T> jsonTypeInfo, CancellationToken cancellationToken, int? maximumFileBytes,
        ProfileDocumentBufferScope buffers)
    {
        var encryptedBytes = await EncryptToUtf8JsonAsync(value, jsonTypeInfo, cancellationToken, buffers);
        try
        {
            if (maximumFileBytes is { } maximum && (maximum <= 0 || encryptedBytes.Length > maximum))
                throw new InvalidDataException("The private document exceeds its supported size.");
            await OwnerOnlyFileWriter.WriteAllBytesAtomicAsync(
                path,
                encryptedBytes,
                cancellationToken);
        }
        catch (Exception body) { buffers.RecordBodyFailure(body); throw; }
        finally
        {
            buffers.Clear(encryptedBytes);
        }
    }

    private async Task<byte[]> EncryptProfileDocumentCoreAsyncWithOwnedBuffers<T>(
        T value, JsonTypeInfo<T> jsonTypeInfo, CancellationToken cancellationToken,
        ProfileDocumentBufferScope returnedBufferOwner, ProfileDocumentBufferScope buffers, bool createIfMissing = true)
    {
        ArgumentNullException.ThrowIfNull(value);
        ArgumentNullException.ThrowIfNull(jsonTypeInfo);
        var plaintext = buffers.Produce(() => JsonSerializer.SerializeToUtf8Bytes(value, jsonTypeInfo));
        byte[]? key = null;
        try
        {
            key = await ReadEncryptionKeyAsync(createIfMissing, cancellationToken, returnedBufferOwner: buffers);
            var nonce = buffers.Produce(() => RandomNumberGenerator.GetBytes(NonceSize));
            var ciphertext = buffers.Produce(() => new byte[plaintext.Length]);
            var tag = buffers.Produce(() => new byte[AuthenticationTagSize]);
            using var aesOwner = ProfileDocumentPhysicalScope<AesGcm>.Acquire(() => new AesGcm(key, AuthenticationTagSize));
            var aes = aesOwner.Actual;
            try
            {
                aes.Encrypt(nonce, plaintext, ciphertext, tag, encryptionContext);
                var encrypted = new EncryptedPrivateJsonDocument(
                    CurrentEnvelopeVersion,
                    EncryptionAlgorithm,
                    Convert.ToBase64String(nonce),
                    Convert.ToBase64String(ciphertext),
                    Convert.ToBase64String(tag));
                return returnedBufferOwner.Produce(() => JsonSerializer.SerializeToUtf8Bytes(encrypted, envelopeMetadata(jsonTypeInfo.Options)));
            }
            catch (Exception body)
            {
                aesOwner.RecordBodyFailure(body);
                throw;
            }
        }
        catch (Exception body) { buffers.RecordBodyFailure(body); throw; }
        finally
        {
            if (key is not null)
            {
                buffers.Clear(key);
            }
            buffers.Clear(plaintext);
        }
    }

    private async Task<T> DecryptAsyncWithOwnedBuffers<T>(
        EncryptedPrivateJsonDocument encrypted, JsonTypeInfo<T> jsonTypeInfo, Func<T, bool> validator,
        Action<ReadOnlyMemory<byte>>? rawJsonValidator, CancellationToken cancellationToken,
        bool classifyUnavailableKeyRead, ProfileDocumentBufferScope buffers,
        Func<ReadOnlyMemory<byte>, T?>? readCanonicalPayload = null,
        Func<ReadOnlyMemory<byte>, JsonTypeInfo<T>>? fixedTypeInfoSelector = null) where T : class
    {
        var key = await ReadEncryptionKeyAsync(
            createIfMissing: false, cancellationToken, classifyUnavailableKeyRead, buffers);
        byte[]? plaintext = null;
        try
        {
            var nonce = DecodeExact(encrypted.Nonce, NonceSize, "nonce", buffers);
            var ciphertext = buffers.Produce(() => Convert.FromBase64String(encrypted.Ciphertext));
            var tag = DecodeExact(encrypted.Tag, AuthenticationTagSize, "authentication tag", buffers);
            plaintext = buffers.Produce(() => new byte[ciphertext.Length]);
            using var aesOwner = ProfileDocumentPhysicalScope<AesGcm>.Acquire(() => new AesGcm(key, AuthenticationTagSize));
            var aes = aesOwner.Actual;
            try
            {
                aes.Decrypt(nonce, ciphertext, tag, plaintext, encryptionContext);

                T? value;
                if (readCanonicalPayload is null)
                {
                    rawJsonValidator?.Invoke(plaintext);
                    value = JsonSerializer.Deserialize(plaintext, fixedTypeInfoSelector?.Invoke(plaintext) ?? jsonTypeInfo);
                }
                else value = readCanonicalPayload(plaintext);
                if (value is null || !validator(value))
                {
                    throw new InvalidDataException("The encrypted private document has an unsupported schema.");
                }

                return value;
            }
            catch (Exception body)
            {
                aesOwner.RecordBodyFailure(body is FormatException or JsonException or CryptographicException
                    ? new InvalidDataException("The encrypted private document could not be authenticated and was left unchanged.", body)
                    : body);
                throw;
            }
        }
        catch (Exception exception) when (
            exception is FormatException or JsonException or CryptographicException)
        {
            var classified = new InvalidDataException(
                "The encrypted private document could not be authenticated and was left unchanged.",
                exception);
            buffers.RecordBodyFailure(classified); throw classified;
        }
        catch (Exception body) { buffers.RecordBodyFailure(body); throw; }
        finally
        {
            buffers.Clear(key);
            if (plaintext is not null)
            {
                buffers.Clear(plaintext);
            }
        }
    }

    private async Task SaveLegacyIfUnchangedWithOwnedBuffers<T>(
        T value, JsonTypeInfo<T> jsonTypeInfo, byte[] observedBytes, int? maximumFileBytes,
        CancellationToken token, ProfileDocumentBufferScope buffers) where T : class
    {
            var currentBytes = maximumFileBytes is { } maximum
                ? await ReadBoundedFileAsync(maximum, token, buffers)
                : await ProfileDocumentPhysicalFile.ReadAllBytesAsync(path, token, buffers);
            try
            {
                if (!currentBytes.AsSpan().SequenceEqual(observedBytes))
                    throw new InvalidDataException(
                        "The private document changed during legacy migration and was left unchanged.");

                await WriteEncryptedAsync(value, jsonTypeInfo, token, maximumFileBytes);
            }
            catch (Exception body) { buffers.RecordBodyFailure(body); throw; }
            finally
            {
                buffers.Clear(currentBytes);
            }
    }

    private async Task<byte[]> ReadEncryptionKeyAsyncWithOwnedBuffers(
        bool createIfMissing, CancellationToken cancellationToken, bool classifyUnavailableKeyRead,
        ProfileDocumentBufferScope temporary, ProfileDocumentBufferScope returnedBufferOwner)
    {
        string? encoded;
        try
        {
            encoded = await secretStore.ReadAsync(keyName, cancellationToken);
        }
        catch (InvalidOperationException exception) when (classifyUnavailableKeyRead)
        {
            // Secure-store adapters use this type for locked/unavailable reads.
            // Scope the conversion to the exact authenticated observation;
            // other private-file callers retain their existing exception API.
            throw new InvalidDataException(
                "The private document encryption key could not be read. The file was left unchanged.",
                exception);
        }
        if (string.IsNullOrWhiteSpace(encoded) && createIfMissing)
        {
            var generated = temporary.Produce(() => RandomNumberGenerator.GetBytes(EncryptionKeySize));
            try
            {
                encoded = await secretStore.GetOrCreateAsync(
                    keyName, Convert.ToBase64String(generated), cancellationToken);
            }
            catch (Exception body) { temporary.RecordBodyFailure(body); throw; }
            finally
            {
                temporary.Clear(generated);
            }
        }

        if (string.IsNullOrWhiteSpace(encoded))
        {
            throw new InvalidDataException(
                "The private document encryption key is unavailable. The file was left unchanged.");
        }

        try
        {
            return DecodeExact(encoded, EncryptionKeySize, "encryption key", returnedBufferOwner);
        }
        catch (FormatException exception)
        {
            throw new InvalidDataException(
                "The private document encryption key is invalid. The file was left unchanged.",
                exception);
        }
    }

}
