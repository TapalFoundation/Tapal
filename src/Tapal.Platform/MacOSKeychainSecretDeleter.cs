using System.Security.Cryptography;
using System.Text;

namespace Tapal.Platform;

// Find obtains only the item reference, never a copy of the secret. Every nonzero
// reference is owned by the caller even when a native operation reports failure.
internal interface IMacOSKeychainDeleteNative
{
    int Find(byte[] service, byte[] account, out IntPtr item);
    int Delete(IntPtr item);
    void Release(IntPtr item);
}

internal static class MacOSKeychainSecretDeleter
{
    private const int ItemNotFound = -25300;

    internal static void Delete(IMacOSKeychainDeleteNative native, string service, string name,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        byte[]? serviceBytes = null;
        byte[]? accountBytes = null;
        IntPtr item = IntPtr.Zero;
        try
        {
            serviceBytes = Encoding.UTF8.GetBytes(service);
            accountBytes = Encoding.UTF8.GetBytes(name);
            var status = native.Find(serviceBytes, accountBytes, out item);
            if (status == ItemNotFound) return;
            if (status != 0) throw Failure(status);
            if (item == IntPtr.Zero)
                throw new InvalidOperationException("Could not delete secret from macOS Keychain: lookup returned no item reference.");

            cancellationToken.ThrowIfCancellationRequested();
            status = native.Delete(item);
            // External deletion after lookup is also an idempotent absent result.
            // Once native deletion is admitted, report its result without a later
            // cancellation check that could misrepresent successful deletion.
            if (status is not (0 or ItemNotFound)) throw Failure(status);
        }
        finally
        {
            try
            {
                if (item != IntPtr.Zero) native.Release(item);
            }
            finally
            {
                if (accountBytes is not null) CryptographicOperations.ZeroMemory(accountBytes);
                if (serviceBytes is not null) CryptographicOperations.ZeroMemory(serviceBytes);
            }
        }
    }

    private static InvalidOperationException Failure(int status) =>
        new($"Could not delete secret from macOS Keychain. OSStatus: {status}.");
}
