using System.Security.Cryptography;
using System.Text;
using Foundation;
using Security;
using Tapal.Platform;

namespace Tapal.Platform.iOS;

public sealed partial class IosKeychainSecretStore : ISecretStore, IDisposable
{
    private const string ServiceName = "com.tapal.app.secrets.v1";
    // Match the helper registry codec's document maxima. This bounds managed
    // copies only; QueryAsData materializes native NSData before this check.
    private const int MaximumRegistryUtf16Units = 1_048_576;
    private const int MaximumRegistryUtf8Bytes = 1_048_576;
    private static readonly UTF8Encoding StrictRegistryUtf8 = new(false, true);
    // Native Add arbitrates publication across processes; this gate also orders
    // this process's Save/Delete operations across wrapper instances.
    private static readonly SemaphoreSlim gate = new(1, 1);
    private int disposed;

    public IosKeychainSecretStore()
    {
        PlatformSecretReadProviderBridge.Register(this, ReservePhysicalRead, ReservePhysicalRead);
        PlatformSecretCreationProviderBridge.Register(this, ReservePhysicalCreation);
    }

    public async Task SaveAsync(string name, string secret, CancellationToken cancellationToken)
    {
        ValidateName(name);
        ArgumentNullException.ThrowIfNull(secret);
        ThrowIfDisposed();

        await gate.WaitAsync(cancellationToken);
        try
        {
            ThrowIfDisposed();
            cancellationToken.ThrowIfCancellationRequested();
            RequireBoundedRegistryPublication(name, secret);
            var bytes = Encoding.UTF8.GetBytes(secret);
            try
            {
                using var query = CreateQuery(name);
                using var data = NSData.FromArray(bytes);
                using var record = CreateRecord(name, data);
                var status = SecKeyChain.Add(record);
                if (status == SecStatusCode.DuplicateItem)
                {
                    using var attributes = new SecRecord
                    {
                        ValueData = data,
                        Accessible = SecAccessible.AfterFirstUnlockThisDeviceOnly,
                    };
                    status = SecKeyChain.Update(query, attributes);
                }

                if (status != SecStatusCode.Success)
                {
                    throw SecureStorageFailure("save", status);
                }
            }
            finally
            {
                CryptographicOperations.ZeroMemory(bytes);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<string> GetOrCreateAsync(string name, string candidate, CancellationToken cancellationToken)
    {
        ValidateName(name);
        ArgumentNullException.ThrowIfNull(candidate);
        ThrowIfDisposed();
        await gate.WaitAsync(cancellationToken);
        try
        {
            ThrowIfDisposed();
            cancellationToken.ThrowIfCancellationRequested();
            RequireBoundedRegistryPublication(name, candidate);
            var bytes = Encoding.UTF8.GetBytes(candidate);
            try
            {
                using var data = NSData.FromArray(bytes);
                using var record = CreateRecord(name, data);
                var status = SecKeyChain.Add(record);
                if (status == SecStatusCode.Success)
                {
                    return candidate;
                }

                if (status == SecStatusCode.DuplicateItem)
                {
                    // Another publisher won. Never update its value or treat a failed
                    // lookup (including a concurrent deletion) as permission to replace it.
                    return ReadCore(name) ?? throw new InvalidOperationException(
                        "iOS Keychain's existing Tapal secret disappeared during creation.");
                }

                throw SecureStorageFailure("create", status);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(bytes);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<string?> ReadAsync(string name, CancellationToken cancellationToken)
    {
        ValidateName(name);
        ThrowIfDisposed();

        await gate.WaitAsync(cancellationToken);
        try
        {
            ThrowIfDisposed();
            cancellationToken.ThrowIfCancellationRequested();
            return ReadCore(name);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task DeleteAsync(string name, CancellationToken cancellationToken)
    {
        ValidateName(name);
        ThrowIfDisposed();

        await gate.WaitAsync(cancellationToken);
        try
        {
            ThrowIfDisposed();
            cancellationToken.ThrowIfCancellationRequested();
            using var query = CreateQuery(name);
            var status = SecKeyChain.Remove(query);
            if (status is not (SecStatusCode.Success or SecStatusCode.ItemNotFound))
            {
                throw SecureStorageFailure("delete", status);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    public void Dispose()
    {
        Interlocked.Exchange(ref disposed, 1);
        // The process-wide gate remains available to other wrappers and in-flight calls.
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);

    private static string? ReadCore(string name)
    {
        using var query = CreateQuery(name);
        using var data = SecKeyChain.QueryAsData(query, false, out var status);
        if (status == SecStatusCode.ItemNotFound)
        {
            return null;
        }

        if (status != SecStatusCode.Success || data is null)
        {
            throw SecureStorageFailure("read", status);
        }

        var registry = string.Equals(name, SecretRegistryStorage.Name, StringComparison.Ordinal);
        var nativeLength = data.Length;
        if (registry && nativeLength > (nuint)MaximumRegistryUtf8Bytes)
            throw RegistryUnavailable();
        var bytes = data.ToArray();
        try
        {
            if (!registry) return Encoding.UTF8.GetString(bytes);
            if (bytes.Length > MaximumRegistryUtf8Bytes || (nuint)bytes.Length != nativeLength)
                throw RegistryUnavailable();
            try
            {
                var value = StrictRegistryUtf8.GetString(bytes);
                if (value.Length > MaximumRegistryUtf16Units) throw RegistryUnavailable();
                return value;
            }
            catch (DecoderFallbackException) { throw RegistryUnavailable(); }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    private static void RequireBoundedRegistryPublication(string name, string value)
    {
        if (!string.Equals(name, SecretRegistryStorage.Name, StringComparison.Ordinal)) return;
        if (value.Length > MaximumRegistryUtf16Units) throw RegistryUnavailable();
        try
        {
            if (StrictRegistryUtf8.GetByteCount(value) > MaximumRegistryUtf8Bytes)
                throw RegistryUnavailable();
        }
        catch (EncoderFallbackException) { throw RegistryUnavailable(); }
    }

    private static InvalidDataException RegistryUnavailable() =>
        new("The helper authorization registry is malformed or unsupported.");

    private static SecRecord CreateQuery(string name) =>
        new(SecKind.GenericPassword)
        {
            Service = ServiceName,
            Account = StorageKey(name),
        };

    private static SecRecord CreateRecord(string name, NSData data) =>
        new(SecKind.GenericPassword)
        {
            Service = ServiceName,
            Account = StorageKey(name),
            ValueData = data,
            Accessible = SecAccessible.AfterFirstUnlockThisDeviceOnly,
        };

    private static string StorageKey(string name) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(name)));

    private static void ValidateName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 512 || name.Any(char.IsControl))
        {
            throw new ArgumentException("A valid secure-storage name is required.", nameof(name));
        }
    }

    private static InvalidOperationException SecureStorageFailure(string operation, SecStatusCode status) =>
        new($"iOS Keychain could not {operation} the requested Tapal secret (status {(int)status}).");
}
