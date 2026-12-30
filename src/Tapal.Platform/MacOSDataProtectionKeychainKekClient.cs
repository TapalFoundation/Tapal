// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace Tapal.Platform;

internal sealed record MacOSKeychainDataResult(int Status, byte[]? Data);

internal interface IMacOSDataProtectionKeychainClient
{
    MacOSKeychainDataResult ReadGenericItem(string serviceName, string accountName);
    int AddGenericItem(string serviceName, string accountName, byte[] data);
    int UpdateGenericItem(string serviceName, string accountName, byte[] data);
    int DeleteGenericItem(string serviceName, string accountName);
}

/// <summary>
/// Modern SecItem* client targeting only the macOS Data Protection keychain
/// (kSecUseDataProtectionKeychain = true). Never touches deprecated legacy login SecKeychain* APIs.
/// </summary>
internal sealed class MacOSDataProtectionKeychainKekClient : IMacOSDataProtectionKeychainClient
{
    internal const int ErrSecSuccess = 0;
    internal const int ErrSecUserCanceled = -128;
    internal const int ErrSecAuthFailed = -25293;
    internal const int ErrSecDuplicateItem = -25299;
    internal const int ErrSecItemNotFound = -25300;
    internal const int ErrSecInteractionNotAllowed = -25308;

    private const uint CfStringEncodingUtf8 = 0x08000100u;
    private const string SecurityFrameworkPath = "/System/Library/Frameworks/Security.framework/Security";
    private const string CoreFoundationFrameworkPath = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";

    internal static readonly MacOSDataProtectionKeychainKekClient Instance = new();

    private static readonly Lazy<SecItemSymbols> Symbols =
        new(LoadSymbols, LazyThreadSafetyMode.ExecutionAndPublication);

    private MacOSDataProtectionKeychainKekClient()
    {
    }

    internal static bool IsAccessDeniedOrCanceled(int status) =>
        status is ErrSecUserCanceled or ErrSecAuthFailed or ErrSecInteractionNotAllowed;

    public MacOSKeychainDataResult ReadGenericItem(string serviceName, string accountName)
    {
        var sym = Symbols.Value;
        IntPtr serviceCf = IntPtr.Zero;
        IntPtr accountCf = IntPtr.Zero;
        IntPtr query = IntPtr.Zero;
        IntPtr result = IntPtr.Zero;

        try
        {
            serviceCf = CreateCfString(serviceName);
            accountCf = CreateCfString(accountName);
            if (serviceCf == IntPtr.Zero || accountCf == IntPtr.Zero)
            {
                return new MacOSKeychainDataResult(-50, null);
            }

            query = CreateBaseQuery(sym, serviceCf, accountCf, capacity: 6);
            CFDictionarySetValue(query, sym.SecReturnData, sym.CfBooleanTrue);
            CFDictionarySetValue(query, sym.SecMatchLimit, sym.SecMatchLimitOne);

            var status = SecItemCopyMatching(query, out result);
            if (status != ErrSecSuccess)
            {
                return new MacOSKeychainDataResult(status, null);
            }

            if (result == IntPtr.Zero || CFGetTypeID(result) != CFDataGetTypeID())
            {
                return new MacOSKeychainDataResult(ErrSecItemNotFound, null);
            }

            var length = checked((int)CFDataGetLength(result));
            var ptr = CFDataGetBytePtr(result);
            var copy = new byte[length];
            if (length > 0 && ptr != IntPtr.Zero)
            {
                Marshal.Copy(ptr, copy, 0, length);
            }

            return new MacOSKeychainDataResult(ErrSecSuccess, copy);
        }
        finally
        {
            if (result != IntPtr.Zero) CFRelease(result);
            if (query != IntPtr.Zero) CFRelease(query);
            if (accountCf != IntPtr.Zero) CFRelease(accountCf);
            if (serviceCf != IntPtr.Zero) CFRelease(serviceCf);
        }
    }

    public int AddGenericItem(string serviceName, string accountName, byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);
        var sym = Symbols.Value;
        IntPtr serviceCf = IntPtr.Zero;
        IntPtr accountCf = IntPtr.Zero;
        IntPtr valueCf = IntPtr.Zero;
        IntPtr attributes = IntPtr.Zero;
        IntPtr result = IntPtr.Zero;

        try
        {
            serviceCf = CreateCfString(serviceName);
            accountCf = CreateCfString(accountName);
            valueCf = CFDataCreate(IntPtr.Zero, data, data.Length);
            if (serviceCf == IntPtr.Zero || accountCf == IntPtr.Zero || valueCf == IntPtr.Zero)
            {
                return -50;
            }

            attributes = CreateBaseQuery(sym, serviceCf, accountCf, capacity: 6);
            CFDictionarySetValue(attributes, sym.SecAttrAccessible, sym.SecAttrAccessibleAfterFirstUnlockThisDeviceOnly);
            CFDictionarySetValue(attributes, sym.SecValueData, valueCf);

            return SecItemAdd(attributes, out result);
        }
        finally
        {
            if (result != IntPtr.Zero) CFRelease(result);
            if (attributes != IntPtr.Zero) CFRelease(attributes);
            if (valueCf != IntPtr.Zero) CFRelease(valueCf);
            if (accountCf != IntPtr.Zero) CFRelease(accountCf);
            if (serviceCf != IntPtr.Zero) CFRelease(serviceCf);
        }
    }

    public int UpdateGenericItem(string serviceName, string accountName, byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);
        var sym = Symbols.Value;
        IntPtr serviceCf = IntPtr.Zero;
        IntPtr accountCf = IntPtr.Zero;
        IntPtr valueCf = IntPtr.Zero;
        IntPtr query = IntPtr.Zero;
        IntPtr update = IntPtr.Zero;

        try
        {
            serviceCf = CreateCfString(serviceName);
            accountCf = CreateCfString(accountName);
            valueCf = CFDataCreate(IntPtr.Zero, data, data.Length);
            if (serviceCf == IntPtr.Zero || accountCf == IntPtr.Zero || valueCf == IntPtr.Zero)
            {
                return -50;
            }

            query = CreateBaseQuery(sym, serviceCf, accountCf, capacity: 4);
            update = CFDictionaryCreateMutable(IntPtr.Zero, 2, sym.CfTypeDictionaryKeyCallBacks, sym.CfTypeDictionaryValueCallBacks);
            CFDictionarySetValue(update, sym.SecValueData, valueCf);
            CFDictionarySetValue(update, sym.SecAttrAccessible, sym.SecAttrAccessibleAfterFirstUnlockThisDeviceOnly);

            return SecItemUpdate(query, update);
        }
        finally
        {
            if (update != IntPtr.Zero) CFRelease(update);
            if (query != IntPtr.Zero) CFRelease(query);
            if (valueCf != IntPtr.Zero) CFRelease(valueCf);
            if (accountCf != IntPtr.Zero) CFRelease(accountCf);
            if (serviceCf != IntPtr.Zero) CFRelease(serviceCf);
        }
    }

    public int DeleteGenericItem(string serviceName, string accountName)
    {
        var sym = Symbols.Value;
        IntPtr serviceCf = IntPtr.Zero;
        IntPtr accountCf = IntPtr.Zero;
        IntPtr query = IntPtr.Zero;

        try
        {
            serviceCf = CreateCfString(serviceName);
            accountCf = CreateCfString(accountName);
            if (serviceCf == IntPtr.Zero || accountCf == IntPtr.Zero)
            {
                return -50;
            }

            query = CreateBaseQuery(sym, serviceCf, accountCf, capacity: 4);
            return SecItemDelete(query);
        }
        finally
        {
            if (query != IntPtr.Zero) CFRelease(query);
            if (accountCf != IntPtr.Zero) CFRelease(accountCf);
            if (serviceCf != IntPtr.Zero) CFRelease(serviceCf);
        }
    }

    private static IntPtr CreateBaseQuery(SecItemSymbols sym, IntPtr serviceCf, IntPtr accountCf, nint capacity)
    {
        var dict = CFDictionaryCreateMutable(
            IntPtr.Zero,
            capacity,
            sym.CfTypeDictionaryKeyCallBacks,
            sym.CfTypeDictionaryValueCallBacks);
        CFDictionarySetValue(dict, sym.SecClass, sym.SecClassGenericPassword);
        CFDictionarySetValue(dict, sym.SecAttrService, serviceCf);
        CFDictionarySetValue(dict, sym.SecAttrAccount, accountCf);
        CFDictionarySetValue(dict, sym.SecUseDataProtectionKeychain, sym.CfBooleanTrue);
        return dict;
    }

    private static IntPtr CreateCfString(string text)
    {
        var utf8 = Encoding.UTF8.GetBytes(text);
        try
        {
            return CFStringCreateWithBytes(IntPtr.Zero, utf8, utf8.Length, CfStringEncodingUtf8, isExternalRepresentation: false);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(utf8);
        }
    }

    private sealed record SecItemSymbols(
        IntPtr SecClass,
        IntPtr SecClassGenericPassword,
        IntPtr SecAttrService,
        IntPtr SecAttrAccount,
        IntPtr SecAttrAccessible,
        IntPtr SecAttrAccessibleAfterFirstUnlockThisDeviceOnly,
        IntPtr SecUseDataProtectionKeychain,
        IntPtr SecReturnData,
        IntPtr SecMatchLimit,
        IntPtr SecMatchLimitOne,
        IntPtr SecValueData,
        IntPtr CfBooleanTrue,
        IntPtr CfTypeDictionaryKeyCallBacks,
        IntPtr CfTypeDictionaryValueCallBacks);

    private static SecItemSymbols LoadSymbols()
    {
        var sec = NativeLibrary.Load(SecurityFrameworkPath);
        var cf = NativeLibrary.Load(CoreFoundationFrameworkPath);

        static IntPtr ReadPtr(IntPtr lib, string name) =>
            Marshal.ReadIntPtr(NativeLibrary.GetExport(lib, name));

        // Callback tables are exported C structs, passed directly by address without dereferencing.
        return new SecItemSymbols(
            SecClass: ReadPtr(sec, "kSecClass"),
            SecClassGenericPassword: ReadPtr(sec, "kSecClassGenericPassword"),
            SecAttrService: ReadPtr(sec, "kSecAttrService"),
            SecAttrAccount: ReadPtr(sec, "kSecAttrAccount"),
            SecAttrAccessible: ReadPtr(sec, "kSecAttrAccessible"),
            SecAttrAccessibleAfterFirstUnlockThisDeviceOnly: ReadPtr(sec, "kSecAttrAccessibleAfterFirstUnlockThisDeviceOnly"),
            SecUseDataProtectionKeychain: ReadPtr(sec, "kSecUseDataProtectionKeychain"),
            SecReturnData: ReadPtr(sec, "kSecReturnData"),
            SecMatchLimit: ReadPtr(sec, "kSecMatchLimit"),
            SecMatchLimitOne: ReadPtr(sec, "kSecMatchLimitOne"),
            SecValueData: ReadPtr(sec, "kSecValueData"),
            CfBooleanTrue: ReadPtr(cf, "kCFBooleanTrue"),
            CfTypeDictionaryKeyCallBacks: NativeLibrary.GetExport(cf, "kCFTypeDictionaryKeyCallBacks"),
            CfTypeDictionaryValueCallBacks: NativeLibrary.GetExport(cf, "kCFTypeDictionaryValueCallBacks"));
    }

    [DllImport(SecurityFrameworkPath)]
    private static extern int SecItemCopyMatching(IntPtr query, out IntPtr result);

    [DllImport(SecurityFrameworkPath)]
    private static extern int SecItemAdd(IntPtr attributes, out IntPtr result);

    [DllImport(SecurityFrameworkPath)]
    private static extern int SecItemUpdate(IntPtr query, IntPtr attributesToUpdate);

    [DllImport(SecurityFrameworkPath)]
    private static extern int SecItemDelete(IntPtr query);

    [DllImport(CoreFoundationFrameworkPath)]
    private static extern IntPtr CFDictionaryCreateMutable(
        IntPtr allocator, nint capacity, IntPtr keyCallBacks, IntPtr valueCallBacks);

    [DllImport(CoreFoundationFrameworkPath)]
    private static extern void CFDictionarySetValue(IntPtr theDict, IntPtr key, IntPtr value);

    [DllImport(CoreFoundationFrameworkPath)]
    private static extern IntPtr CFStringCreateWithBytes(
        IntPtr alloc, byte[] bytes, nint numBytes, uint encoding,
        [MarshalAs(UnmanagedType.I1)] bool isExternalRepresentation);

    [DllImport(CoreFoundationFrameworkPath)]
    private static extern IntPtr CFDataCreate(IntPtr allocator, byte[] bytes, nint length);

    [DllImport(CoreFoundationFrameworkPath)]
    private static extern nint CFDataGetLength(IntPtr theData);

    [DllImport(CoreFoundationFrameworkPath)]
    private static extern IntPtr CFDataGetBytePtr(IntPtr theData);

    [DllImport(CoreFoundationFrameworkPath)]
    private static extern ulong CFGetTypeID(IntPtr cf);

    [DllImport(CoreFoundationFrameworkPath)]
    private static extern ulong CFDataGetTypeID();

    [DllImport(CoreFoundationFrameworkPath)]
    private static extern void CFRelease(IntPtr cf);
}
