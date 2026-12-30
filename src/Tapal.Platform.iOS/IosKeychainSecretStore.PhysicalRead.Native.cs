using System.Runtime.InteropServices;

namespace Tapal.Platform.iOS;

public sealed partial class IosKeychainSecretStore
{
    // The selected helper uses the same documented query as QueryAsData,
    // without its hidden dictionary copy or native-object wrapper factories.
    private static class SelectedKeychainNative
    {
        internal const string SecurityLibrary =
            "/System/Library/Frameworks/Security.framework/Security";
        internal const string CoreFoundationLibrary =
            "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";

        [DllImport(CoreFoundationLibrary)]
        internal static extern IntPtr CFStringCreateWithCharacters(
            IntPtr allocator, IntPtr characters, nint count);

        [DllImport(CoreFoundationLibrary)]
        internal static extern IntPtr CFDictionaryCreateMutable(
            IntPtr allocator, nint capacity, IntPtr keyCallbacks, IntPtr valueCallbacks);

        [DllImport(CoreFoundationLibrary)]
        internal static extern void CFDictionarySetValue(
            IntPtr dictionary, IntPtr key, IntPtr value);

        [DllImport(SecurityLibrary)]
        internal static extern int SecItemCopyMatching(IntPtr query, out IntPtr result);

        [DllImport(CoreFoundationLibrary)]
        internal static extern nint CFDataGetLength(IntPtr data);

        [DllImport(CoreFoundationLibrary)]
        internal static extern IntPtr CFDataGetBytePtr(IntPtr data);

        [DllImport(CoreFoundationLibrary)]
        internal static extern void CFRelease(IntPtr actual);

        internal static IntPtr BorrowConstant(IntPtr actualLibrary, string exportName) =>
            Marshal.ReadIntPtr(NativeLibrary.GetExport(actualLibrary, exportName));
    }
}
