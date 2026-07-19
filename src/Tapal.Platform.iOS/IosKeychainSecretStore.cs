using System.Security.Cryptography;
using System.Text;
using Foundation;
using Security;
using Tapal.Platform;

namespace Tapal.Platform.iOS;

public sealed class IosKeychainSecretStore : ISecretStore, IDisposable
{
    private const string ServiceName = "com.tapal.app.secrets.v1";
    private readonly SemaphoreSlim gate = new(1, 1);
    private bool disposed;

    public async Task SaveAsync(string name, string secret, CancellationToken cancellationToken)
    {
        ValidateName(name);
        ArgumentNullException.ThrowIfNull(secret);
        ObjectDisposedException.ThrowIf(disposed, this);

        await gate.WaitAsync(cancellationToken);
        try
        {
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

    public async Task<string?> ReadAsync(string name, CancellationToken cancellationToken)
    {
        ValidateName(name);
        ObjectDisposedException.ThrowIf(disposed, this);

        await gate.WaitAsync(cancellationToken);
        try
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

            var bytes = data.ToArray();
            try
            {
                return Encoding.UTF8.GetString(bytes);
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

    public async Task DeleteAsync(string name, CancellationToken cancellationToken)
    {
        ValidateName(name);
        ObjectDisposedException.ThrowIf(disposed, this);

        await gate.WaitAsync(cancellationToken);
        try
        {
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
        if (disposed)
        {
            return;
        }

        disposed = true;
        gate.Dispose();
    }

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
