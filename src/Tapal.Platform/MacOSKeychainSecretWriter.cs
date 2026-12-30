using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace Tapal.Platform;

// Internal native seam: every nonzero returned item reference is owned by the caller.
// Find requests only the item reference, never the existing secret's data buffer.
internal interface IMacOSKeychainSaveNative
{
    int Find(byte[] service, byte[] account, out IntPtr item);
    int Add(byte[] service, byte[] account, byte[] secret, uint length, out IntPtr item);
    int Update(IntPtr item, byte[] secret, uint length);
    void Release(IntPtr item);
}

internal static class MacOSKeychainSecretWriter
{
    private const int ItemNotFound = -25300;
    private const int DuplicateItem = -25299;

    internal static void Save(IMacOSKeychainSaveNative native, string service, string name,
        string secret, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(secret);
        byte[]? serviceBytes = null;
        byte[]? accountBytes = null;
        byte[]? secretBytes = null;
        try
        {
            serviceBytes = Encoding.UTF8.GetBytes(service);
            accountBytes = Encoding.UTF8.GetBytes(name);
            var length = Encoding.UTF8.GetByteCount(secret);
            // Native NULL data means "leave data unchanged", including when length is zero.
            // A nonempty managed array supplies a non-NULL pointer for an empty replacement.
            secretBytes = new byte[Math.Max(1, length)];
            Encoding.UTF8.GetBytes(secret, secretBytes);

            if (TryUpdate(native, serviceBytes, accountBytes, secretBytes, (uint)length,
                cancellationToken))
            {
                return;
            }

            cancellationToken.ThrowIfCancellationRequested();
            // This is the publication admission boundary. Synchronous native calls cannot
            // be cancelled; after admission report their result, never a false rollback.
            IntPtr added = IntPtr.Zero;
            int status;
            try
            {
                status = native.Add(serviceBytes, accountBytes, secretBytes, (uint)length, out added);
            }
            finally
            {
                if (added != IntPtr.Zero) native.Release(added);
            }

            if (status == 0) return;
            if (status == DuplicateItem)
            {
                // Another writer won creation. One relookup/update, without deleting it,
                // bounds contention. A disappearance or failed update is surfaced to caller.
                if (TryUpdate(native, serviceBytes, accountBytes, secretBytes, (uint)length,
                    CancellationToken.None)) return;
                throw Failure(ItemNotFound);
            }

            throw Failure(status);
        }
        finally
        {
            if (secretBytes is not null) CryptographicOperations.ZeroMemory(secretBytes);
            if (accountBytes is not null) CryptographicOperations.ZeroMemory(accountBytes);
            if (serviceBytes is not null) CryptographicOperations.ZeroMemory(serviceBytes);
        }
    }

    private static bool TryUpdate(IMacOSKeychainSaveNative native, byte[] service, byte[] account,
        byte[] secret, uint length, CancellationToken cancellationToken)
    {
        IntPtr item = IntPtr.Zero;
        try
        {
            var status = native.Find(service, account, out item);
            if (status == ItemNotFound) return false;
            if (status != 0) throw Failure(status);
            if (item == IntPtr.Zero)
                throw new InvalidOperationException("Could not save secret to macOS Keychain: lookup returned no item reference.");

            cancellationToken.ThrowIfCancellationRequested();
            status = native.Update(item, secret, length);
            if (status != 0) throw Failure(status);
            return true;
        }
        finally
        {
            if (item != IntPtr.Zero) native.Release(item);
        }
    }

    private static InvalidOperationException Failure(int status) =>
        new($"Could not save secret to macOS Keychain. OSStatus: {status}.");
}

internal sealed class MacOSKeychainSaveNative : IMacOSKeychainSaveNative, IMacOSKeychainDeleteNative
{
    internal static readonly MacOSKeychainSaveNative Instance = new();
    private MacOSKeychainSaveNative() { }

    public int Find(byte[] service, byte[] account, out IntPtr item) =>
        SecKeychainFindGenericPassword(IntPtr.Zero, (uint)service.Length, service,
            (uint)account.Length, account, IntPtr.Zero, IntPtr.Zero, out item);

    public int Add(byte[] service, byte[] account, byte[] secret, uint length, out IntPtr item) =>
        SecKeychainAddGenericPassword(IntPtr.Zero, (uint)service.Length, service,
            (uint)account.Length, account, length, secret, out item);

    public int Update(IntPtr item, byte[] secret, uint length) =>
        SecKeychainItemModifyAttributesAndData(item, IntPtr.Zero, length, secret);

    public int Delete(IntPtr item) => SecKeychainItemDelete(item);

    public void Release(IntPtr item) => CFRelease(item);

    [DllImport("/System/Library/Frameworks/Security.framework/Security")]
    private static extern int SecKeychainFindGenericPassword(IntPtr keychain,
        uint serviceLength, byte[] service, uint accountLength, byte[] account,
        IntPtr passwordLength, IntPtr passwordData, out IntPtr item);

    [DllImport("/System/Library/Frameworks/Security.framework/Security")]
    private static extern int SecKeychainAddGenericPassword(IntPtr keychain,
        uint serviceLength, byte[] service, uint accountLength, byte[] account,
        uint passwordLength, byte[] passwordData, out IntPtr item);

    [DllImport("/System/Library/Frameworks/Security.framework/Security")]
    private static extern int SecKeychainItemModifyAttributesAndData(IntPtr item,
        IntPtr attributes, uint length, byte[] data);

    [DllImport("/System/Library/Frameworks/Security.framework/Security")]
    private static extern int SecKeychainItemDelete(IntPtr item);

    [DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation")]
    private static extern void CFRelease(IntPtr item);
}
