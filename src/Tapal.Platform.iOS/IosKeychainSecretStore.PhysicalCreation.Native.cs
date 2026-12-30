using System.Runtime.InteropServices;

namespace Tapal.Platform.iOS;

public sealed partial class IosKeychainSecretStore
{
    private static class SelectedKeychainCreationNative
    {
        [DllImport(SelectedKeychainNative.CoreFoundationLibrary)]
        internal static extern IntPtr CFDataCreate(IntPtr allocator, IntPtr bytes, nint count);

        [DllImport(SelectedKeychainNative.SecurityLibrary)]
        internal static extern int SecItemAdd(IntPtr attributes, IntPtr result);
    }
}
