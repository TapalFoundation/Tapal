// SPDX-License-Identifier: Apache-2.0
// Copyright (c) 2026 Tapal contributors.

using Innvt.Framework.Abstractions.Lifecycle;
using Innvt.Framework.Abstractions.Security;
using Innvt.Framework.Profile.Desktop.Security;

namespace Tapal.Platform;

/// <summary>
/// Framework-first <see cref="ISecretStore"/> adapter backed by Framework Wave 31
/// <see cref="IInnvtSecureStorageController"/> (<see cref="InnvtSecureStorage"/>), providing
/// single-KEK AES-256-GCM envelope storage, ad-hoc local 0600 fallback, session deny latching,
/// and immediate zero-read shutdown cancellation across macOS, Windows, and Linux.
/// </summary>
public sealed class FrameworkSecureStorageSecretStoreAdapter : ISecretStore, IDisposable
{
    private readonly IInnvtSecureStorageController controller;
    private readonly string serviceName;
    private readonly string lockDirectory;
    private readonly SemaphoreSlim creationGate = new(1, 1);
    private int shutdownRequested;
    private int disposed;

    public FrameworkSecureStorageSecretStoreAdapter(
        IInnvtSecureStorageController controller,
        string serviceName,
        string vaultDirectory)
    {
        this.controller = controller ?? throw new ArgumentNullException(nameof(controller));
        ArgumentException.ThrowIfNullOrWhiteSpace(serviceName);
        ArgumentException.ThrowIfNullOrWhiteSpace(vaultDirectory);
        this.serviceName = serviceName;
        lockDirectory = Path.Combine(Path.GetFullPath(vaultDirectory), ".locks");
    }

    public InnvtSecureStorageCustodyMode CustodyMode => controller.CustodyMode;
    public MasterKeyCustodyStatus LastCustodyStatus => controller.LastCustodyStatus;
    public bool IsKeychainAccessDenied => controller.HasUserDeniedKeychain;
    public bool IsShuttingDown => Volatile.Read(ref shutdownRequested) != 0 || controller.IsShuttingDown;
    public IInnvtSecureStorageController Controller => controller;

    public static FrameworkSecureStorageSecretStoreAdapter CreateDesktop(
        InnvtAppIdentity identity,
        string vaultDirectory,
        IMasterKeyProvider? overrideMasterKeyProvider = null,
        bool allowPosixFallback = true)
    {
        var validated = InnvtAppIdentityValidator.EnsureValid(identity, nameof(identity));
        ArgumentException.ThrowIfNullOrWhiteSpace(vaultDirectory);
        var normalizedVault = Path.GetFullPath(vaultDirectory);
        var options = new InnvtSecureStorageOptions(
            validated,
            normalizedVault,
            VaultFileName: "tapal-framework-secrets.v1.enc",
            MasterKeyAccount: "tapal.master.kek.v1",
            AllowPosixFallbackWhenDesktopKeyringUnavailable: allowPosixFallback);
        var secureStorage = InnvtSecureStorage.Create(options, overrideMasterKeyProvider);
        return new FrameworkSecureStorageSecretStoreAdapter(secureStorage, validated.KeychainService, normalizedVault);
    }

    public void BeginShutdown()
    {
        Interlocked.Exchange(ref shutdownRequested, 1);
        controller.NotifyShuttingDown();
    }

    public void ResetDenyLatchForExplicitRetry()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        controller.ResetDenyLatchForExplicitRetry();
    }

    public async Task<string?> ReadAsync(string name, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();
        if (IsShuttingDown)
        {
            throw new OperationCanceledException("Secret store read cancelled due to shutdown.");
        }

        var value = await controller.GetAsync(name).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (IsShuttingDown)
        {
            throw new OperationCanceledException("Secret store read cancelled due to shutdown.");
        }

        if (value is null && controller.HasUserDeniedKeychain)
        {
            throw new UnauthorizedAccessException("OS secure storage access was denied for this session.");
        }

        return value;
    }

    public async Task SaveAsync(string name, string secret, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(secret);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();
        if (IsShuttingDown)
        {
            throw new OperationCanceledException("Secret store write cancelled due to shutdown.");
        }

        await creationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
            if (IsShuttingDown)
            {
                throw new OperationCanceledException("Secret store write cancelled due to shutdown.");
            }

            await controller.SetAsync(name, secret).ConfigureAwait(false);
        }
        finally
        {
            creationGate.Release();
        }
    }

    public async Task<string> GetOrCreateAsync(string name, string candidate, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(candidate);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();
        if (IsShuttingDown)
        {
            throw new OperationCanceledException("Secret store creation cancelled due to shutdown.");
        }

        await creationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
            if (IsShuttingDown)
            {
                throw new OperationCanceledException("Secret store creation cancelled due to shutdown.");
            }

            await using var fileLock = await DesktopSecretCreationLock.AcquireAsync(
                "innvt-framework-vault", serviceName, name, lockDirectory, cancellationToken).ConfigureAwait(false);
            var existing = await controller.GetAsync(name).ConfigureAwait(false);
            if (existing is not null)
            {
                return existing;
            }

            if (controller.HasUserDeniedKeychain)
            {
                throw new UnauthorizedAccessException("OS secure storage access was denied for this session.");
            }

            await controller.SetAsync(name, candidate).ConfigureAwait(false);
            return candidate;
        }
        finally
        {
            creationGate.Release();
        }
    }

    public async Task DeleteAsync(string name, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();
        if (IsShuttingDown)
        {
            throw new OperationCanceledException("Secret store delete cancelled due to shutdown.");
        }

        await creationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
            if (IsShuttingDown)
            {
                throw new OperationCanceledException("Secret store delete cancelled due to shutdown.");
            }

            await controller.RemoveAsync(name).ConfigureAwait(false);
        }
        finally
        {
            creationGate.Release();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            return;
        }

        Interlocked.Exchange(ref shutdownRequested, 1);
        controller.NotifyShuttingDown();
        controller.Dispose();
        if (creationGate.Wait(0))
        {
            creationGate.Release();
            creationGate.Dispose();
        }
    }
}
