using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Tapal.Platform;

/// <summary>
/// Creates a private scratch file with a protected owner-only DACL before any content is written.
/// A successful caller must publish this same-directory file without changing its permissions.
/// </summary>
[SupportedOSPlatform("windows")]
public static partial class WindowsOwnerOnlyTemporaryFile
{
    private const int OwnerFileAccess = 0x001f01ff;
    // Querying the created handle's volume metadata also needs FILE_READ_ATTRIBUTES.
    private const uint WriteAndReadControl = 0x40020080;
    private const uint CreateNew = 1;
    private const uint AsynchronousWriteThrough = 0xc0000080;

    public static FileStream Create(string path, ref bool created)
    {
        try
        {
            return CreateCore(path, ref created);
        }
        catch (Exception failure) when (failure is SecurityException or NotSupportedException or
            ArgumentException or Win32Exception or DllNotFoundException or EntryPointNotFoundException)
        {
            throw new IOException("Private file permissions are unavailable.", failure);
        }
    }

    private static FileStream CreateCore(string path, ref bool created)
    {
        using var impersonated = WindowsIdentity.GetCurrent(ifImpersonating: true);
        if (impersonated is not null)
            throw new IOException("Private files do not support an impersonated Windows identity.");
        using var identity = WindowsIdentity.GetCurrent(TokenAccessLevels.Query);
        var owner = identity.User ?? throw new IOException("Private file identity is unavailable.");

        var acl = new RawAcl(2, 1);
        acl.InsertAce(0, new CommonAce(AceFlags.None, AceQualifier.AccessAllowed,
            OwnerFileAccess, owner, isCallback: false, opaque: null));
        var descriptor = new RawSecurityDescriptor(ControlFlags.DiscretionaryAclPresent |
            ControlFlags.DiscretionaryAclProtected | ControlFlags.SelfRelative, owner, owner, null, acl);
        var bytes = new byte[descriptor.BinaryLength];
        descriptor.GetBinaryForm(bytes, 0);
        var memory = Marshal.AllocHGlobal(bytes.Length);
        SafeFileHandle? handle = null;
        try
        {
            Marshal.Copy(bytes, 0, memory, bytes.Length);
            var attributes = new SecurityAttributes
            {
                Length = (uint)Marshal.SizeOf<SecurityAttributes>(),
                Descriptor = memory,
                InheritHandle = 0
            };
            handle = CreateFileW(path, WriteAndReadControl, 0, ref attributes,
                CreateNew, AsynchronousWriteThrough, IntPtr.Zero);
            if (handle.IsInvalid)
                throw new IOException("Private temporary file creation failed.",
                    new Win32Exception(Marshal.GetLastWin32Error()));
            created = true;

            RequirePrivateDescriptor(handle, owner);
            RequireLocalAclVolume(handle);
            var stream = new FileStream(handle, FileAccess.Write, 16 * 1024, isAsync: true);
            handle = null;
            return stream;
        }
        finally
        {
            handle?.Dispose();
            Marshal.FreeHGlobal(memory);
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    private static void RequirePrivateDescriptor(SafeFileHandle handle, SecurityIdentifier owner)
    {
        IntPtr descriptor = IntPtr.Zero;
        try
        {
            if (GetSecurityInfo(handle, 1, 5, out _, out _, out _, out _, out descriptor) != 0 ||
                descriptor == IntPtr.Zero)
                throw new IOException("Private file permissions could not be read.");
            var length = GetSecurityDescriptorLength(descriptor);
            if (length == 0 || length > 1_048_576)
                throw new IOException("Private file permissions are unsupported.");
            var bytes = new byte[length];
            Marshal.Copy(descriptor, bytes, 0, bytes.Length);
            var actual = new RawSecurityDescriptor(bytes, 0);
            if (actual.Owner != owner ||
                (actual.ControlFlags & (ControlFlags.DiscretionaryAclPresent | ControlFlags.DiscretionaryAclProtected)) !=
                    (ControlFlags.DiscretionaryAclPresent | ControlFlags.DiscretionaryAclProtected) ||
                actual.DiscretionaryAcl is not { Count: 1 } actualAcl ||
                actualAcl[0] is not CommonAce ace || ace.IsCallback || ace.OpaqueLength != 0 ||
                ace.AceQualifier != AceQualifier.AccessAllowed || ace.AceType != AceType.AccessAllowed ||
                ace.SecurityIdentifier != owner || ace.AccessMask != OwnerFileAccess || ace.AceFlags != AceFlags.None)
                throw new IOException("Private file permissions could not be established.");
        }
        finally
        {
            if (descriptor != IntPtr.Zero) LocalFree(descriptor);
        }
    }

    private static void RequireLocalAclVolume(SafeFileHandle handle)
    {
        var fs = new StringBuilder(261);
        if (!GetVolumeInformationByHandleW(handle, IntPtr.Zero, 0, out _, out _, out var flags,
                fs, (uint)fs.Capacity) || (flags & 0x8) == 0 || (flags & 0x80000) != 0)
            throw new IOException("Private files require writable Windows ACL storage.");
        var path = new StringBuilder(32768);
        var length = GetFinalPathNameByHandleW(handle, path, (uint)path.Capacity, 1);
        var finalPath = path.ToString();
        const string prefix = @"\\?\Volume";
        const int rootLength = 49;
        if (length == 0 || length >= path.Capacity || finalPath.Length < rootLength ||
            !finalPath.StartsWith(prefix, StringComparison.Ordinal) || finalPath[48] != '\\' ||
            !Guid.TryParseExact(finalPath.AsSpan(prefix.Length, 38), "B", out _) ||
            GetDriveTypeW(finalPath[..rootLength]) != 3)
            throw new IOException("Private files require local fixed-volume storage.");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        public uint Length;
        public IntPtr Descriptor;
        public int InheritHandle;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share,
        ref SecurityAttributes security, uint disposition, uint flags, IntPtr template);

    [DllImport("advapi32.dll")]
    private static extern uint GetSecurityInfo(SafeFileHandle handle, int type, uint information,
        out IntPtr owner, out IntPtr group, out IntPtr dacl, out IntPtr sacl, out IntPtr descriptor);

    [DllImport("advapi32.dll")]
    private static extern uint GetSecurityDescriptorLength(IntPtr descriptor);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr pointer);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeInformationByHandleW(SafeFileHandle handle, IntPtr label, uint labelSize,
        out uint serial, out uint maxComponent, out uint flags, StringBuilder fs, uint fsSize);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, StringBuilder path, uint size, uint flags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern uint GetDriveTypeW(string root);
}
