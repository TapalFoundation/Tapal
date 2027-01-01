// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Innvt.Framework.Abstractions.Lifecycle;
using Innvt.Framework.Abstractions.Security;
using Innvt.Framework.Core.Protection;

namespace Tapal.Platform;

public sealed class MacOSKeychainAccessDeniedException : InvalidOperationException
{
    public MacOSKeychainAccessDeniedException(int osStatus)
        : base($"macOS Keychain access was denied or canceled for this session. OSStatus: {osStatus}.")
    {
        OsStatus = osStatus;
    }

    public int OsStatus { get; }
}

/// <summary>
/// Single-KEK AES-256-GCM envelope vault backing MacOSKeychainSecretStore.
/// Consolidates Keychain access to at most one Master KEK (tapal.master.kek.v1),
/// caches it in-process, latches session Deny (-128/-25293/-25308), avoids legacy login keychain
/// for ad-hoc local builds, and cancels waits immediately on shutdown.
/// </summary>
internal sealed class MacOSEnvelopeSecretVault : IDisposable
{
    public const string MasterKekAccountName = "tapal.master.kek.v1";
    private const int MasterKekBytes = 32;
    private const int NonceBytes = 12;
    private const int TagBytes = 16;
    private const int CurrentEnvelopeVersion = 1;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false
    };

    private readonly string serviceName;
    private readonly string vaultDirectory;
    private readonly string envelopeFilePath;
    private readonly string localKekFilePath;
    private readonly string lockDirectory;
    private readonly MacOSCodeSigningInspection signingInspection;
    private readonly IMacOSDataProtectionKeychainClient keychainClient;
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly object waitLock = new();
    private CancellationTokenSource shutdownCts = new();
    private CancellationTokenSource pendingWaitCts = new();
    private byte[]? cachedMasterKek;
    private int deniedStatus;
    private int keychainCallCount;
    private bool shutdownRequested;
    private bool disposed;

    internal MacOSEnvelopeSecretVault(
        string serviceName,
        string vaultDirectory,
        MacOSCodeSigningInspection signingInspection,
        IMacOSDataProtectionKeychainClient? keychainClient = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serviceName);
        ArgumentException.ThrowIfNullOrWhiteSpace(vaultDirectory);
        this.serviceName = serviceName;
        this.vaultDirectory = Path.GetFullPath(vaultDirectory);
        envelopeFilePath = Path.Combine(this.vaultDirectory, "tapal-secrets.envelope.v1.json");
        localKekFilePath = Path.Combine(this.vaultDirectory, "tapal-master.kek.v1");
        lockDirectory = Path.Combine(this.vaultDirectory, ".locks");
        this.signingInspection = signingInspection ?? throw new ArgumentNullException(nameof(signingInspection));
        this.keychainClient = keychainClient ?? MacOSDataProtectionKeychainKekClient.Instance;
    }

    public MacOSSecretCustodyMode CustodyMode => signingInspection.CustodyMode;

    public bool IsKeychainAccessDenied => Volatile.Read(ref deniedStatus) != 0;

    public bool IsShutdownRequested => Volatile.Read(ref shutdownRequested);

    public int KeychainCallCount => Volatile.Read(ref keychainCallCount);

    public void BeginShutdown()
    {
        Volatile.Write(ref shutdownRequested, true);
        CancellationTokenSource? shutdownToCancel;
        CancellationTokenSource? pendingToCancel;
        lock (waitLock)
        {
            if (disposed)
            {
                return;
            }

            shutdownToCancel = shutdownCts;
            pendingToCancel = pendingWaitCts;
        }

        TryCancel(pendingToCancel);
        TryCancel(shutdownToCancel);
    }

    public void CancelPendingKeychainWait()
    {
        CancellationTokenSource? oldPending = null;
        lock (waitLock)
        {
            if (disposed)
            {
                return;
            }

            oldPending = pendingWaitCts;
            if (!Volatile.Read(ref shutdownRequested))
            {
                pendingWaitCts = new CancellationTokenSource();
            }
        }

        TryCancel(oldPending);
        if (!Volatile.Read(ref shutdownRequested) && oldPending is not null)
        {
            oldPending.Dispose();
        }
    }

    public async Task<string?> ReadAsync(string name, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ThrowIfUnavailable(cancellationToken);

        // Cold Welcome reads when no envelope exists must perform zero Keychain I/O.
        if (cachedMasterKek is null && !File.Exists(envelopeFilePath))
        {
            return null;
        }

        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfUnavailable(cancellationToken);
            var envelope = await ReadEnvelopeUnlockedAsync(cancellationToken).ConfigureAwait(false);
            if (!envelope.Entries.TryGetValue(name, out var entry))
            {
                return null;
            }

            var masterKek = await EnsureMasterKekUnlockedAsync(createIfMissing: false, cancellationToken).ConfigureAwait(false);
            if (masterKek is null)
            {
                return null;
            }

            return DecryptSecret(masterKek, serviceName, name, entry);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task SaveAsync(string name, string secret, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(secret);
        ThrowIfUnavailable(cancellationToken);

        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfUnavailable(cancellationToken);
            await using var fileLock = await DesktopSecretCreationLock.AcquireAsync(
                "macos-envelope", serviceName, "vault", lockDirectory, cancellationToken).ConfigureAwait(false);

            var masterKek = await EnsureMasterKekUnlockedAsync(createIfMissing: true, cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException("macOS master encryption key is unavailable.");
            var envelope = await ReadEnvelopeUnlockedAsync(cancellationToken).ConfigureAwait(false);
            envelope.Entries[name] = EncryptSecret(masterKek, serviceName, name, secret);
            await WriteEnvelopeUnlockedAsync(envelope, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<string> GetOrCreateAsync(string name, string candidate, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(candidate);
        ThrowIfUnavailable(cancellationToken);

        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfUnavailable(cancellationToken);
            await using var fileLock = await DesktopSecretCreationLock.AcquireAsync(
                "macos-envelope", serviceName, "vault", lockDirectory, cancellationToken).ConfigureAwait(false);

            var envelope = await ReadEnvelopeUnlockedAsync(cancellationToken).ConfigureAwait(false);
            if (envelope.Entries.TryGetValue(name, out var existingEntry))
            {
                var existingKek = await EnsureMasterKekUnlockedAsync(createIfMissing: false, cancellationToken).ConfigureAwait(false)
                    ?? throw new InvalidOperationException("Existing macOS secret envelope could not obtain its master key.");
                return DecryptSecret(existingKek, serviceName, name, existingEntry);
            }

            var masterKek = await EnsureMasterKekUnlockedAsync(createIfMissing: true, cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException("macOS master encryption key is unavailable.");
            envelope.Entries[name] = EncryptSecret(masterKek, serviceName, name, candidate);
            await WriteEnvelopeUnlockedAsync(envelope, cancellationToken).ConfigureAwait(false);
            return candidate;
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task DeleteAsync(string name, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ThrowIfUnavailable(cancellationToken);

        if (!File.Exists(envelopeFilePath))
        {
            return;
        }

        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfUnavailable(cancellationToken);
            if (!File.Exists(envelopeFilePath))
            {
                return;
            }

            await using var fileLock = await DesktopSecretCreationLock.AcquireAsync(
                "macos-envelope", serviceName, "vault", lockDirectory, cancellationToken).ConfigureAwait(false);
            var envelope = await ReadEnvelopeUnlockedAsync(cancellationToken).ConfigureAwait(false);
            if (!envelope.Entries.Remove(name))
            {
                return;
            }

            await WriteEnvelopeUnlockedAsync(envelope, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    private void ThrowIfUnavailable(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Volatile.Read(ref shutdownRequested))
        {
            throw new OperationCanceledException("macOS secret access was canceled during shutdown.");
        }

        var denied = Volatile.Read(ref deniedStatus);
        if (denied != 0)
        {
            throw new MacOSKeychainAccessDeniedException(denied);
        }

        if (Volatile.Read(ref disposed))
        {
            throw new ObjectDisposedException(nameof(MacOSEnvelopeSecretVault));
        }
    }

    private async Task<byte[]?> EnsureMasterKekUnlockedAsync(bool createIfMissing, CancellationToken cancellationToken)
    {
        if (cachedMasterKek is not null)
        {
            return cachedMasterKek;
        }

        if (signingInspection.CustodyMode == MacOSSecretCustodyMode.AdHocLocalEnvelope)
        {
            var localKek = await EnsureLocalAdHocKekAsync(createIfMissing, cancellationToken).ConfigureAwait(false);
            if (localKek is not null)
            {
                cachedMasterKek = localKek;
            }

            return cachedMasterKek;
        }

        using var linked = CreateLinkedWaitTokenSource(cancellationToken);
        var identity = new InnvtAppIdentity(
            brandId: "tapal",
            displayName: "Tapal",
            applicationId: "com.tapal.app",
            keychainService: serviceName);
        var transferAdapter = new KeychainClientTransferAdapter(this);
        var legacyLocalProvider = new Local0600MasterKeyProvider(
            vaultDirectory,
            InnvtSecureStorageCustodyMode.MacOsAdHocLocal0600,
            Path.GetFileName(localKekFilePath));
        var upgradeProvider = new CustodyUpgradeMasterKeyProvider(
            transferAdapter,
            legacyLocalProvider,
            vaultDirectory);

        using var readOutcome = await RunKeychainOffUiAsync(
            () => upgradeProvider.TryReadMasterKey(identity, MasterKekAccountName),
            linked.Token).ConfigureAwait(false);

        if (readOutcome.Status is MasterKeyCustodyStatus.UserDenied or MasterKeyCustodyStatus.InteractionNotAllowed)
        {
            LatchDeniedAndThrow(readOutcome.OsStatus, null);
        }

        if (readOutcome.IsSucceeded)
        {
            var loadedKey = new byte[MasterKekBytes];
            readOutcome.CopyKeyTo(loadedKey);
            cachedMasterKek = loadedKey;
            return cachedMasterKek;
        }

        if (readOutcome.Status != MasterKeyCustodyStatus.NotFound)
        {
            throw new InvalidOperationException(
                $"Could not read master key from macOS Data Protection Keychain. OSStatus: {readOutcome.OsStatus}.");
        }

        if (!createIfMissing)
        {
            return null;
        }

        var candidate = RandomNumberGenerator.GetBytes(MasterKekBytes);
        int addStatus;
        try
        {
            addStatus = await RunKeychainOffUiAsync(
                () => keychainClient.AddGenericItem(serviceName, MasterKekAccountName, candidate),
                linked.Token).ConfigureAwait(false);
        }
        catch
        {
            CryptographicOperations.ZeroMemory(candidate);
            throw;
        }

        if (MacOSDataProtectionKeychainKekClient.IsAccessDeniedOrCanceled(addStatus))
        {
            CryptographicOperations.ZeroMemory(candidate);
            LatchDeniedAndThrow(addStatus, null);
        }

        if (addStatus == MacOSDataProtectionKeychainKekClient.ErrSecSuccess)
        {
            cachedMasterKek = candidate;
            return cachedMasterKek;
        }

        CryptographicOperations.ZeroMemory(candidate);
        if (addStatus == MacOSDataProtectionKeychainKekClient.ErrSecDuplicateItem)
        {
            var reread = await RunKeychainOffUiAsync(
                () => keychainClient.ReadGenericItem(serviceName, MasterKekAccountName),
                linked.Token).ConfigureAwait(false);

            if (MacOSDataProtectionKeychainKekClient.IsAccessDeniedOrCanceled(reread.Status))
            {
                LatchDeniedAndThrow(reread.Status, reread.Data);
            }

            if (reread.Status == MacOSDataProtectionKeychainKekClient.ErrSecSuccess &&
                reread.Data is { Length: MasterKekBytes } winner)
            {
                cachedMasterKek = winner;
                return cachedMasterKek;
            }

            if (reread.Data is not null)
            {
                CryptographicOperations.ZeroMemory(reread.Data);
            }

            throw new InvalidOperationException(
                $"Existing macOS Data Protection Keychain master key became unavailable. OSStatus: {reread.Status}.");
        }

        throw new InvalidOperationException(
            $"Could not create master key in macOS Data Protection Keychain. OSStatus: {addStatus}.");
    }

    private sealed class KeychainClientTransferAdapter(MacOSEnvelopeSecretVault owner) : ICustodyTransferMasterKeyProvider
    {
        public InnvtSecureStorageCustodyMode CustodyMode => InnvtSecureStorageCustodyMode.MacOsDataProtectionKeychain;

        public MasterKeyOutcome TryReadMasterKey(InnvtAppIdentity identity, string accountName)
        {
            var result = owner.keychainClient.ReadGenericItem(identity.KeychainService, accountName);
            if (MacOSDataProtectionKeychainKekClient.IsAccessDeniedOrCanceled(result.Status))
            {
                if (result.Data is not null)
                {
                    CryptographicOperations.ZeroMemory(result.Data);
                }

                var status = result.Status == MacOSDataProtectionKeychainKekClient.ErrSecInteractionNotAllowed
                    ? MasterKeyCustodyStatus.InteractionNotAllowed
                    : MasterKeyCustodyStatus.UserDenied;
                return MasterKeyOutcome.Denied(CustodyMode, status, result.Status);
            }

            if (result.Status == MacOSDataProtectionKeychainKekClient.ErrSecSuccess &&
                result.Data is { Length: MasterKekBytes } key)
            {
                try
                {
                    return MasterKeyOutcome.Success(key, CustodyMode);
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(key);
                }
            }

            if (result.Data is not null)
            {
                CryptographicOperations.ZeroMemory(result.Data);
            }

            if (result.Status == MacOSDataProtectionKeychainKekClient.ErrSecItemNotFound)
            {
                return MasterKeyOutcome.NotFound(CustodyMode);
            }

            return MasterKeyOutcome.Failed(
                CustodyMode,
                result.Status,
                diagnosticMessage: $"Could not read master key from macOS Data Protection Keychain. OSStatus: {result.Status}.");
        }

        public MasterKeyOutcome TryStoreExistingMasterKey(
            InnvtAppIdentity identity,
            string accountName,
            ReadOnlySpan<byte> existingKeyBytes32)
        {
            if (existingKeyBytes32.Length != MasterKekBytes)
            {
                return MasterKeyOutcome.Failed(CustodyMode, diagnosticMessage: "Unexpected master key length.");
            }

            var copy = existingKeyBytes32.ToArray();
            try
            {
                var status = owner.keychainClient.AddGenericItem(identity.KeychainService, accountName, copy);
                if (MacOSDataProtectionKeychainKekClient.IsAccessDeniedOrCanceled(status))
                {
                    var denied = status == MacOSDataProtectionKeychainKekClient.ErrSecInteractionNotAllowed
                        ? MasterKeyCustodyStatus.InteractionNotAllowed
                        : MasterKeyCustodyStatus.UserDenied;
                    return MasterKeyOutcome.Denied(CustodyMode, denied, status);
                }

                if (status == MacOSDataProtectionKeychainKekClient.ErrSecSuccess)
                {
                    return MasterKeyOutcome.Success(copy, CustodyMode);
                }

                if (status == MacOSDataProtectionKeychainKekClient.ErrSecDuplicateItem)
                {
                    return TryReadMasterKey(identity, accountName);
                }

                return MasterKeyOutcome.Failed(
                    CustodyMode,
                    status,
                    diagnosticMessage: $"Could not store master key in macOS Data Protection Keychain. OSStatus: {status}.");
            }
            finally
            {
                CryptographicOperations.ZeroMemory(copy);
            }
        }

        public MasterKeyOutcome GetOrCreateMasterKey(InnvtAppIdentity identity, string accountName)
        {
            var existing = TryReadMasterKey(identity, accountName);
            if (existing.IsSucceeded || existing.Status != MasterKeyCustodyStatus.NotFound)
            {
                return existing;
            }

            existing.Dispose();
            var generated = RandomNumberGenerator.GetBytes(MasterKekBytes);
            try
            {
                return TryStoreExistingMasterKey(identity, accountName, generated);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(generated);
            }
        }

        public bool TryDeleteMasterKey(
            InnvtAppIdentity identity,
            string accountName,
            out MasterKeyCustodyStatus status,
            out int osStatus)
        {
            osStatus = owner.keychainClient.DeleteGenericItem(identity.KeychainService, accountName);
            if (osStatus == MacOSDataProtectionKeychainKekClient.ErrSecSuccess)
            {
                status = MasterKeyCustodyStatus.Success;
                return true;
            }

            status = osStatus == MacOSDataProtectionKeychainKekClient.ErrSecItemNotFound
                ? MasterKeyCustodyStatus.NotFound
                : MasterKeyCustodyStatus.Error;
            return false;
        }
    }

    private async Task<byte[]?> EnsureLocalAdHocKekAsync(bool createIfMissing, CancellationToken cancellationToken)
    {
        if (File.Exists(localKekFilePath))
        {
            var existing = await ReadLocalKekFileAsync(cancellationToken).ConfigureAwait(false);
            if (existing is not null)
            {
                return existing;
            }
        }

        if (!createIfMissing)
        {
            return null;
        }

        await using var kekLock = await DesktopSecretCreationLock.AcquireAsync(
            "macos-envelope-kek", serviceName, MasterKekAccountName, lockDirectory, cancellationToken).ConfigureAwait(false);

        if (File.Exists(localKekFilePath))
        {
            var winner = await ReadLocalKekFileAsync(cancellationToken).ConfigureAwait(false);
            if (winner is not null)
            {
                return winner;
            }
        }

        EnsurePrivateDirectory();
        var candidate = RandomNumberGenerator.GetBytes(MasterKekBytes);
        var tempPath = $"{localKekFilePath}.{Guid.NewGuid():N}.tmp";
        var published = false;
        try
        {
            var options = CreatePrivateWriteOptions();
            await using (var stream = new FileStream(tempPath, options))
            {
                await stream.WriteAsync(candidate, cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }

            cancellationToken.ThrowIfCancellationRequested();
            File.Move(tempPath, localKekFilePath, overwrite: false);
            published = true;
            return candidate;
        }
        catch (IOException) when (File.Exists(localKekFilePath))
        {
            CryptographicOperations.ZeroMemory(candidate);
            return await ReadLocalKekFileAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            CryptographicOperations.ZeroMemory(candidate);
            throw;
        }
        finally
        {
            if (!published)
            {
                TryDeleteFile(tempPath);
            }
        }
    }

    private async Task<byte[]?> ReadLocalKekFileAsync(CancellationToken cancellationToken)
    {
        try
        {
            var bytes = await File.ReadAllBytesAsync(localKekFilePath, cancellationToken).ConfigureAwait(false);
            if (bytes.Length != MasterKekBytes)
            {
                CryptographicOperations.ZeroMemory(bytes);
                throw new InvalidDataException("Local macOS envelope master key has an unexpected length.");
            }

            return bytes;
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
    }

    private CancellationTokenSource CreateLinkedWaitTokenSource(CancellationToken cancellationToken)
    {
        lock (waitLock)
        {
            return CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken,
                shutdownCts.Token,
                pendingWaitCts.Token);
        }
    }

    private async Task<T> RunKeychainOffUiAsync<T>(Func<T> call, CancellationToken waitToken)
    {
        waitToken.ThrowIfCancellationRequested();
        var task = Task.Run(() =>
        {
            Interlocked.Increment(ref keychainCallCount);
            return call();
        }, CancellationToken.None);

        // Observe abandoned task exceptions when a pending UI-close cancellation wins first.
        _ = task.ContinueWith(
            static t => _ = t.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

        return await task.WaitAsync(waitToken).ConfigureAwait(false);
    }

    private void LatchDeniedAndThrow(int status, byte[]? scratch)
    {
        if (scratch is not null)
        {
            CryptographicOperations.ZeroMemory(scratch);
        }

        Interlocked.Exchange(ref deniedStatus, status);
        throw new MacOSKeychainAccessDeniedException(status);
    }

    private async Task<VaultEnvelopeDocument> ReadEnvelopeUnlockedAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(envelopeFilePath))
        {
            return new VaultEnvelopeDocument(CurrentEnvelopeVersion, new Dictionary<string, EncryptedEnvelopeEntry>(StringComparer.Ordinal));
        }

        try
        {
            var json = await File.ReadAllTextAsync(envelopeFilePath, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(json))
            {
                return new VaultEnvelopeDocument(CurrentEnvelopeVersion, new Dictionary<string, EncryptedEnvelopeEntry>(StringComparer.Ordinal));
            }

            var parsed = JsonSerializer.Deserialize<VaultEnvelopeDocument>(json, JsonOptions);
            if (parsed is null || parsed.Version != CurrentEnvelopeVersion || parsed.Entries is null)
            {
                throw new InvalidDataException("macOS secret envelope format is unsupported or corrupted.");
            }

            return new VaultEnvelopeDocument(
                parsed.Version,
                new Dictionary<string, EncryptedEnvelopeEntry>(parsed.Entries, StringComparer.Ordinal));
        }
        catch (FileNotFoundException)
        {
            return new VaultEnvelopeDocument(CurrentEnvelopeVersion, new Dictionary<string, EncryptedEnvelopeEntry>(StringComparer.Ordinal));
        }
        catch (DirectoryNotFoundException)
        {
            return new VaultEnvelopeDocument(CurrentEnvelopeVersion, new Dictionary<string, EncryptedEnvelopeEntry>(StringComparer.Ordinal));
        }
    }

    private async Task WriteEnvelopeUnlockedAsync(VaultEnvelopeDocument envelope, CancellationToken cancellationToken)
    {
        EnsurePrivateDirectory();
        var serialized = JsonSerializer.SerializeToUtf8Bytes(envelope, JsonOptions);
        var tempPath = $"{envelopeFilePath}.{Guid.NewGuid():N}.tmp";
        var published = false;
        try
        {
            var options = CreatePrivateWriteOptions();
            await using (var stream = new FileStream(tempPath, options))
            {
                await stream.WriteAsync(serialized, cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }

            cancellationToken.ThrowIfCancellationRequested();
            File.Move(tempPath, envelopeFilePath, overwrite: true);
            published = true;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(serialized);
            if (!published)
            {
                TryDeleteFile(tempPath);
            }
        }
    }

    private static EncryptedEnvelopeEntry EncryptSecret(byte[] masterKek, string serviceName, string name, string secret)
    {
        var plaintext = Encoding.UTF8.GetBytes(secret);
        var nonce = RandomNumberGenerator.GetBytes(NonceBytes);
        var ciphertext = new byte[plaintext.Length];
        var tag = new byte[TagBytes];
        var aad = Encoding.UTF8.GetBytes($"{serviceName}\0{name}");
        try
        {
            using var aes = new AesGcm(masterKek, TagBytes);
            aes.Encrypt(nonce, plaintext, ciphertext, tag, aad);
            return new EncryptedEnvelopeEntry(
                Convert.ToBase64String(nonce),
                Convert.ToBase64String(ciphertext),
                Convert.ToBase64String(tag));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
            CryptographicOperations.ZeroMemory(aad);
        }
    }

    private static string DecryptSecret(byte[] masterKek, string serviceName, string name, EncryptedEnvelopeEntry entry)
    {
        var nonce = Convert.FromBase64String(entry.NonceBase64);
        var ciphertext = Convert.FromBase64String(entry.CiphertextBase64);
        var tag = Convert.FromBase64String(entry.TagBase64);
        var plaintext = new byte[ciphertext.Length];
        var aad = Encoding.UTF8.GetBytes($"{serviceName}\0{name}");
        try
        {
            using var aes = new AesGcm(masterKek, TagBytes);
            aes.Decrypt(nonce, ciphertext, tag, plaintext, aad);
            return Encoding.UTF8.GetString(plaintext);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
            CryptographicOperations.ZeroMemory(aad);
        }
    }

    private void EnsurePrivateDirectory()
    {
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(vaultDirectory);
            return;
        }

        const UnixFileMode dirMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        Directory.CreateDirectory(vaultDirectory, dirMode);
        File.SetUnixFileMode(vaultDirectory, dirMode);
    }

    private static FileStreamOptions CreatePrivateWriteOptions()
    {
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None,
            BufferSize = 4096,
            Options = FileOptions.Asynchronous | FileOptions.WriteThrough
        };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        return options;
    }

    private static void TryCancel(CancellationTokenSource? cts)
    {
        if (cts is null)
        {
            return;
        }

        try { cts.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    public void Dispose()
    {
        CancellationTokenSource shutdown;
        CancellationTokenSource pending;
        lock (waitLock)
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
            Volatile.Write(ref shutdownRequested, true);
            shutdown = shutdownCts;
            pending = pendingWaitCts;
        }

        TryCancel(pending);
        TryCancel(shutdown);
        pending.Dispose();
        shutdown.Dispose();

        if (cachedMasterKek is not null)
        {
            CryptographicOperations.ZeroMemory(cachedMasterKek);
            cachedMasterKek = null;
        }

        gate.Dispose();
    }

    private sealed record VaultEnvelopeDocument(
        int Version,
        Dictionary<string, EncryptedEnvelopeEntry> Entries);

    private sealed record EncryptedEnvelopeEntry(
        string NonceBase64,
        string CiphertextBase64,
        string TagBase64);
}
