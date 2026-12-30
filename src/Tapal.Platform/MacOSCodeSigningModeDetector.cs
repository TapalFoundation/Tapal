// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Runtime.InteropServices;

namespace Tapal.Platform;

public enum MacOSSecretCustodyMode
{
    DataProtectionKeychainMasterKek = 0,
    AdHocLocalEnvelope = 1,
    InjectedTestSeam = 2
}

public sealed record MacOSCodeSigningInspection(
    bool IsMacOS,
    bool IsSigned,
    bool IsAdHocSigned,
    string? TeamIdentifier,
    bool HasKeychainAccessGroupsEntitlement,
    MacOSSecretCustodyMode CustodyMode);

/// <summary>
/// Inspects macOS code signing identity and keychain-access-groups entitlements
/// so ad-hoc local builds never touch the legacy login Keychain.
/// </summary>
public static class MacOSCodeSigningModeDetector
{
    public const uint SecCodeSignatureAdhocFlag = 0x0002u;
    private const uint SecCSSigningInformationFlag = 1u << 1;
    private const uint CfStringEncodingUtf8 = 0x08000100u;
    private const nint CfNumberSInt32Type = 3;
    private const string SecurityFrameworkPath = "/System/Library/Frameworks/Security.framework/Security";
    private const string CoreFoundationFrameworkPath = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";

    private static readonly Lazy<MacOSCodeSigningInspection> CachedCurrentProcess =
        new(InspectCurrentProcessCore, LazyThreadSafetyMode.ExecutionAndPublication);

    public static MacOSCodeSigningInspection DetectCurrentProcess() => CachedCurrentProcess.Value;

    internal static MacOSCodeSigningInspection Evaluate(
        bool isMacOS,
        bool isSigned,
        uint codeSignatureFlags,
        string? teamIdentifier,
        bool hasKeychainAccessGroupsEntitlement)
    {
        var normalizedTeamId = string.IsNullOrWhiteSpace(teamIdentifier) ? null : teamIdentifier.Trim();
        var isAdHoc = !isSigned ||
            (codeSignatureFlags & SecCodeSignatureAdhocFlag) != 0 ||
            normalizedTeamId is null;
        var custodyMode = isMacOS && isSigned && !isAdHoc && hasKeychainAccessGroupsEntitlement
            ? MacOSSecretCustodyMode.DataProtectionKeychainMasterKek
            : MacOSSecretCustodyMode.AdHocLocalEnvelope;

        return new MacOSCodeSigningInspection(
            IsMacOS: isMacOS,
            IsSigned: isSigned,
            IsAdHocSigned: isAdHoc,
            TeamIdentifier: normalizedTeamId,
            HasKeychainAccessGroupsEntitlement: hasKeychainAccessGroupsEntitlement,
            CustodyMode: custodyMode);
    }

    private static MacOSCodeSigningInspection InspectCurrentProcessCore()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return Evaluate(
                isMacOS: false,
                isSigned: false,
                codeSignatureFlags: SecCodeSignatureAdhocFlag,
                teamIdentifier: null,
                hasKeychainAccessGroupsEntitlement: false);
        }

        IntPtr selfCode = IntPtr.Zero;
        IntPtr staticCode = IntPtr.Zero;
        IntPtr infoDict = IntPtr.Zero;
        IntPtr entitlementKey = IntPtr.Zero;
        IntPtr securityLib = IntPtr.Zero;

        try
        {
            if (SecCodeCopySelf(0, out selfCode) != 0 || selfCode == IntPtr.Zero)
            {
                return AdHocFallback();
            }

            if (SecCodeCopyStaticCode(selfCode, 0, out staticCode) != 0 || staticCode == IntPtr.Zero)
            {
                return AdHocFallback();
            }

            if (SecCodeCopySigningInformation(staticCode, SecCSSigningInformationFlag, out infoDict) != 0 ||
                infoDict == IntPtr.Zero)
            {
                return AdHocFallback();
            }

            if (!NativeLibrary.TryLoad(SecurityFrameworkPath, out securityLib))
            {
                return AdHocFallback();
            }

            uint flags = SecCodeSignatureAdhocFlag;
            if (TryReadExportedPointer(securityLib, "kSecCodeInfoFlags", out var flagsKey))
            {
                var flagsVal = CFDictionaryGetValue(infoDict, flagsKey);
                if (flagsVal != IntPtr.Zero &&
                    CFGetTypeID(flagsVal) == CFNumberGetTypeID() &&
                    CFNumberGetValue(flagsVal, CfNumberSInt32Type, out var rawFlags))
                {
                    flags = unchecked((uint)rawFlags);
                }
            }

            string? teamIdentifier = null;
            if (TryReadExportedPointer(securityLib, "kSecCodeInfoTeamIdentifier", out var teamKey))
            {
                var teamVal = CFDictionaryGetValue(infoDict, teamKey);
                teamIdentifier = ReadCfString(teamVal);
            }

            var hasKeychainEntitlement = false;
            if (TryReadExportedPointer(securityLib, "kSecCodeInfoEntitlementsDict", out var entitlementsKey))
            {
                var entitlementsDict = CFDictionaryGetValue(infoDict, entitlementsKey);
                if (entitlementsDict != IntPtr.Zero && CFGetTypeID(entitlementsDict) == CFDictionaryGetTypeID())
                {
                    entitlementKey = CreateCfString("keychain-access-groups");
                    if (entitlementKey != IntPtr.Zero)
                    {
                        var groupsVal = CFDictionaryGetValue(entitlementsDict, entitlementKey);
                        if (groupsVal != IntPtr.Zero)
                        {
                            hasKeychainEntitlement = CFGetTypeID(groupsVal) != CFArrayGetTypeID() ||
                                CFArrayGetCount(groupsVal) > 0;
                        }
                    }
                }
            }

            return Evaluate(
                isMacOS: true,
                isSigned: true,
                codeSignatureFlags: flags,
                teamIdentifier: teamIdentifier,
                hasKeychainAccessGroupsEntitlement: hasKeychainEntitlement);
        }
        catch (DllNotFoundException)
        {
            return AdHocFallback();
        }
        catch (EntryPointNotFoundException)
        {
            return AdHocFallback();
        }
        finally
        {
            if (entitlementKey != IntPtr.Zero) CFRelease(entitlementKey);
            if (infoDict != IntPtr.Zero) CFRelease(infoDict);
            if (staticCode != IntPtr.Zero) CFRelease(staticCode);
            if (selfCode != IntPtr.Zero) CFRelease(selfCode);
            if (securityLib != IntPtr.Zero) NativeLibrary.Free(securityLib);
        }
    }

    private static MacOSCodeSigningInspection AdHocFallback() =>
        Evaluate(
            isMacOS: OperatingSystem.IsMacOS(),
            isSigned: false,
            codeSignatureFlags: SecCodeSignatureAdhocFlag,
            teamIdentifier: null,
            hasKeychainAccessGroupsEntitlement: false);

    private static bool TryReadExportedPointer(IntPtr handle, string symbol, out IntPtr value)
    {
        if (NativeLibrary.TryGetExport(handle, symbol, out var address) && address != IntPtr.Zero)
        {
            value = Marshal.ReadIntPtr(address);
            return value != IntPtr.Zero;
        }

        value = IntPtr.Zero;
        return false;
    }

    private static IntPtr CreateCfString(string value)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(value + '\0');
        return CFStringCreateWithCString(IntPtr.Zero, bytes, CfStringEncodingUtf8);
    }

    private static string? ReadCfString(IntPtr cfString)
    {
        if (cfString == IntPtr.Zero || CFGetTypeID(cfString) != CFStringGetTypeID())
        {
            return null;
        }

        var charCount = CFStringGetLength(cfString);
        if (charCount <= 0)
        {
            return null;
        }

        var maxBytes = checked((int)CFStringGetMaximumSizeForEncoding(charCount, CfStringEncodingUtf8) + 1);
        var buffer = new byte[Math.Max(64, maxBytes)];
        if (!CFStringGetCString(cfString, buffer, buffer.Length, CfStringEncodingUtf8))
        {
            return null;
        }

        var nulIndex = Array.IndexOf(buffer, (byte)0);
        var length = nulIndex >= 0 ? nulIndex : buffer.Length;
        return System.Text.Encoding.UTF8.GetString(buffer, 0, length);
    }

    [DllImport(SecurityFrameworkPath)]
    private static extern int SecCodeCopySelf(uint flags, out IntPtr self);

    [DllImport(SecurityFrameworkPath)]
    private static extern int SecCodeCopyStaticCode(IntPtr code, uint flags, out IntPtr staticCode);

    [DllImport(SecurityFrameworkPath)]
    private static extern int SecCodeCopySigningInformation(IntPtr staticCode, uint flags, out IntPtr information);

    [DllImport(CoreFoundationFrameworkPath)]
    private static extern IntPtr CFDictionaryGetValue(IntPtr theDict, IntPtr key);

    [DllImport(CoreFoundationFrameworkPath)]
    private static extern ulong CFGetTypeID(IntPtr cf);

    [DllImport(CoreFoundationFrameworkPath)]
    private static extern ulong CFNumberGetTypeID();

    [DllImport(CoreFoundationFrameworkPath)]
    private static extern ulong CFStringGetTypeID();

    [DllImport(CoreFoundationFrameworkPath)]
    private static extern ulong CFDictionaryGetTypeID();

    [DllImport(CoreFoundationFrameworkPath)]
    private static extern ulong CFArrayGetTypeID();

    [DllImport(CoreFoundationFrameworkPath)]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool CFNumberGetValue(IntPtr number, nint theType, out int valuePtr);

    [DllImport(CoreFoundationFrameworkPath)]
    private static extern nint CFArrayGetCount(IntPtr theArray);

    [DllImport(CoreFoundationFrameworkPath)]
    private static extern IntPtr CFStringCreateWithCString(IntPtr alloc, byte[] cString, uint encoding);

    [DllImport(CoreFoundationFrameworkPath)]
    private static extern nint CFStringGetLength(IntPtr theString);

    [DllImport(CoreFoundationFrameworkPath)]
    private static extern nint CFStringGetMaximumSizeForEncoding(nint length, uint encoding);

    [DllImport(CoreFoundationFrameworkPath)]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool CFStringGetCString(IntPtr theString, byte[] buffer, nint bufferSize, uint encoding);

    [DllImport(CoreFoundationFrameworkPath)]
    private static extern void CFRelease(IntPtr cf);
}
