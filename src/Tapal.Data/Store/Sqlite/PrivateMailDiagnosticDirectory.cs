using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Tapal.Data.Store.Sqlite;

/// <summary>
/// Private, newly created scratch space for a diagnostic database and its sidecars.
/// The caller must close every connection/stream before disposing this directory.
/// This is not an authoritative database ownership or hostile same-user boundary.
/// </summary>
internal sealed class PrivateMailDiagnosticDirectory : IDisposable
{
    private readonly object lifetime = new();
    private SafeFileHandle? directoryHandle;
    private bool disposed;

    private PrivateMailDiagnosticDirectory(string path, SafeFileHandle? directoryHandle = null)
    {
        Path = path;
        this.directoryHandle = directoryHandle;
    }

    internal string Path { get; }

    internal static PrivateMailDiagnosticDirectory Create()
    {
        if (OperatingSystem.IsWindows())
        {
            try { return CreateWindows(); }
            catch (Exception failure) when (failure is System.Security.SecurityException or
                NotSupportedException or ArgumentException or System.ComponentModel.Win32Exception or
                DllNotFoundException or EntryPointNotFoundException)
            {
                throw new IOException("Private mail diagnostic storage is unavailable.", failure);
            }
        }
        if (!(OperatingSystem.IsLinux() || OperatingSystem.IsMacOS() || OperatingSystem.IsAndroid() ||
              OperatingSystem.IsIOS() || OperatingSystem.IsMacCatalyst()))
            throw new IOException("Private mail diagnostic storage is unavailable on this platform.");

        // This API creates the directory atomically with owner-only Unix mode;
        // do not create a default-permission directory and chmod it afterward.
        var directory = Directory.CreateTempSubdirectory("tapal-mail-diagnostic-");
        try
        {
            if (directory.LinkTarget is not null || File.GetUnixFileMode(directory.FullName) !=
                (UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute))
                throw new IOException("Private mail diagnostic permissions could not be established.");
            return new PrivateMailDiagnosticDirectory(directory.FullName);
        }
        catch (Exception failure)
        {
            try { Directory.Delete(directory.FullName, recursive: false); }
            catch (Exception cleanupFailure)
            {
                throw new IOException("Private mail diagnostic creation and cleanup could not be completed.",
                    new AggregateException(failure, cleanupFailure));
            }
            throw;
        }
    }

    [SupportedOSPlatform("windows")]
    private static PrivateMailDiagnosticDirectory CreateWindows()
    {
        using var impersonated = WindowsIdentity.GetCurrent(ifImpersonating: true);
        if (impersonated is not null)
            throw new IOException("Private mail diagnostics do not support an impersonated Windows identity.");
        using var identity = WindowsIdentity.GetCurrent(TokenAccessLevels.Query);
        var owner = identity.User ?? throw new IOException("Private mail diagnostic identity is unavailable.");
        var temp = System.IO.Path.TrimEndingDirectorySeparator(
            System.IO.Path.GetFullPath(System.IO.Path.GetTempPath()));
        using var parent = OpenPrivateDirectoryHandle(temp);
        RequireLocalAclVolume(parent);

        var acl = new RawAcl(2, 1);
        acl.InsertAce(0, new CommonAce(AceFlags.ObjectInherit | AceFlags.ContainerInherit,
            AceQualifier.AccessAllowed, 0x001f01ff, owner, isCallback: false, opaque: null));
        var descriptor = new RawSecurityDescriptor(ControlFlags.DiscretionaryAclPresent |
            ControlFlags.DiscretionaryAclProtected | ControlFlags.SelfRelative, owner, owner, null, acl);
        var bytes = new byte[descriptor.BinaryLength];
        descriptor.GetBinaryForm(bytes, 0);
        var path = System.IO.Path.Combine(temp, "tapal-mail-diagnostic-" + Guid.NewGuid().ToString("N"));
        var memory = Marshal.AllocHGlobal(bytes.Length);
        try
        {
            Marshal.Copy(bytes, 0, memory, bytes.Length);
            var attributes = new SecurityAttributes
            {
                Length = (uint)Marshal.SizeOf<SecurityAttributes>(),
                Descriptor = memory,
                InheritHandle = 0
            };
            // Create-new only. Collision is an error, never permission to open,
            // modify or later remove a directory owned by somebody else.
            if (!CreateDirectoryW(path, ref attributes))
                throw new IOException("Private mail diagnostic directory creation failed.");
        }
        finally { Marshal.FreeHGlobal(memory); }

        SafeFileHandle? handle = null;
        var privateOwnerConfirmed = false;
        try
        {
            handle = OpenPrivateDirectoryHandle(path);
            RequirePrivateDescriptor(handle, owner);
            privateOwnerConfirmed = true;
            RequireLocalAclVolume(handle);
            return new PrivateMailDiagnosticDirectory(path, handle);
        }
        catch (Exception failure)
        {
            handle?.Dispose();
            // A path-based reopen may have observed a replacement. Never remove
            // an unverified path merely because our earlier create succeeded.
            if (!privateOwnerConfirmed)
                throw new IOException("Private mail diagnostic creation could not be confirmed; an empty directory may remain.", failure);
            // Ownership was checked and no diagnostic data has yet been written.
            try { Directory.Delete(path, recursive: false); }
            catch (Exception cleanupFailure)
            {
                throw new IOException("Private mail diagnostic creation and cleanup could not be completed.",
                    new AggregateException(failure, cleanupFailure));
            }
            throw;
        }
    }

    public void Dispose()
    {
        lock (lifetime)
        {
            if (disposed) return;
            // Refuse a replaced link; do not follow it into an unrelated tree.
            var directory = new DirectoryInfo(Path);
            if (directory.LinkTarget is not null || (directory.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("The private diagnostic directory changed before cleanup.");
            directoryHandle?.Dispose();
            directoryHandle = null;
            // The path was acquired only through successful create-new. No global
            // temp scan, wildcard cleanup or default-profile files are involved.
            // Leave disposed false if removal fails so an explicit retry is possible.
            Directory.Delete(Path, recursive: true);
            disposed = true;
        }
    }

    [SupportedOSPlatform("windows")]
    private static SafeFileHandle OpenPrivateDirectoryHandle(string path)
    {
        // Deny delete sharing while the directory is in use. OPEN_REPARSE_POINT
        // lets inspection reject a leaf junction/symlink instead of following it.
        var handle = CreateFileW(path, 0x00020080, 3, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
        if (!handle.IsInvalid && GetFileInformationByHandle(handle, out var info) &&
            (info.Attributes & 0x10) != 0 && (info.Attributes & 0x400) == 0) return handle;
        handle.Dispose();
        throw new IOException("Private mail diagnostic directory metadata is unavailable.");
    }

    [SupportedOSPlatform("windows")]
    private static void RequirePrivateDescriptor(SafeFileHandle handle, SecurityIdentifier owner)
    {
        IntPtr descriptor = IntPtr.Zero;
        try
        {
            if (GetSecurityInfo(handle, 1, 5, out _, out _, out _, out _, out descriptor) != 0 ||
                descriptor == IntPtr.Zero)
                throw new IOException("Private mail diagnostic permissions could not be read.");
            var length = GetSecurityDescriptorLength(descriptor);
            if (length == 0 || length > 1048576)
                throw new IOException("Private mail diagnostic permissions are unsupported.");
            var bytes = new byte[length];
            Marshal.Copy(descriptor, bytes, 0, bytes.Length);
            var actual = new RawSecurityDescriptor(bytes, 0);
            // Verify the handle we will retain, not merely the requested ACL:
            // a path-based open must not admit an other-user replacement.
            if (actual.Owner != owner ||
                (actual.ControlFlags & (ControlFlags.DiscretionaryAclPresent | ControlFlags.DiscretionaryAclProtected)) !=
                    (ControlFlags.DiscretionaryAclPresent | ControlFlags.DiscretionaryAclProtected) ||
                actual.DiscretionaryAcl is not { Count: 1 } acl ||
                acl[0] is not CommonAce ace || ace.IsCallback || ace.OpaqueLength != 0 ||
                ace.AceQualifier != AceQualifier.AccessAllowed || ace.AceType != AceType.AccessAllowed ||
                ace.SecurityIdentifier != owner || ace.AccessMask != 0x001f01ff ||
                ace.AceFlags != (AceFlags.ObjectInherit | AceFlags.ContainerInherit))
                throw new IOException("Private mail diagnostic permissions could not be established.");
        }
        finally { if (descriptor != IntPtr.Zero) LocalFree(descriptor); }
    }

    [SupportedOSPlatform("windows")]
    private static void RequireLocalAclVolume(SafeFileHandle handle)
    {
        var fs = new StringBuilder(261);
        if (!GetVolumeInformationByHandleW(handle, IntPtr.Zero, 0, out _, out _, out var flags,
                fs, (uint)fs.Capacity) || (flags & 8) == 0 || (flags & 0x80000) != 0)
            throw new IOException("Private mail diagnostics require writable Windows ACL storage.");
        var path = new StringBuilder(32768);
        var length = GetFinalPathNameByHandleW(handle, path, (uint)path.Capacity, 1);
        var finalPath = path.ToString();
        const string prefix = @"\\?\Volume";
        const int rootLength = 49;
        if (length == 0 || length >= path.Capacity || finalPath.Length < rootLength ||
            !finalPath.StartsWith(prefix, StringComparison.Ordinal) || finalPath[48] != '\\' ||
            !Guid.TryParseExact(finalPath.AsSpan(prefix.Length, 38), "B", out _) ||
            GetDriveTypeW(finalPath[..rootLength]) != 3)
            throw new IOException("Private mail diagnostics require local fixed-volume storage.");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes { public uint Length; public IntPtr Descriptor; public int InheritHandle; }

    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleInfo
    {
        public uint Attributes, CreationLow, CreationHigh, AccessLow, AccessHigh, WriteLow, WriteHigh,
            VolumeSerial, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateDirectoryW(string path, ref SecurityAttributes attributes);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security,
        uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out ByHandleInfo info);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeInformationByHandleW(SafeFileHandle handle, IntPtr label, uint labelSize,
        out uint serial, out uint maxComponent, out uint flags, StringBuilder fs, uint fsSize);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, StringBuilder path, uint size, uint flags);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern uint GetDriveTypeW(string root);
    [DllImport("advapi32.dll")]
    private static extern uint GetSecurityInfo(SafeFileHandle handle, int type, uint information,
        out IntPtr owner, out IntPtr group, out IntPtr dacl, out IntPtr sacl, out IntPtr descriptor);
    [DllImport("advapi32.dll")]
    private static extern uint GetSecurityDescriptorLength(IntPtr descriptor);
    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr pointer);
}
