using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Tapal.Platform;

/// <summary>Actual owner-only read/write staging; filesystem custody, never Rules continuity authority.</summary>
[SupportedOSPlatform("windows")]
internal static class ProfileTransferPrivateWindowsStage
{
    private const int OwnerFileAccess = 0x001f01ff;
    private const uint ReadWriteReadControlDelete = 0xc0030080;
    private const uint CreateNew = 1;
    private const uint AsyncWriteThroughDeleteOnClose = 0xc4000080;
    internal static FileStream Create(string generatedPrivatePath)
    {
        WindowsIdentity? impersonated = null, identity = null;
        SafeFileHandle? handle = null; FileStream? candidate = null;
        byte[]? bytes = null; IntPtr memory = IntPtr.Zero; Exception? first = null;
        try
        {
            impersonated = WindowsIdentity.GetCurrent(ifImpersonating: true);
            if (impersonated is not null) throw new IOException("Private staging does not support impersonation.");
            identity = WindowsIdentity.GetCurrent(TokenAccessLevels.Query);
            var owner = identity.User ?? throw new IOException("Private staging identity is unavailable.");
            var acl = new RawAcl(2, 1);
            acl.InsertAce(0, new CommonAce(AceFlags.None, AceQualifier.AccessAllowed,
                OwnerFileAccess, owner, isCallback: false, opaque: null));
            var descriptor = new RawSecurityDescriptor(ControlFlags.DiscretionaryAclPresent |
                ControlFlags.DiscretionaryAclProtected | ControlFlags.SelfRelative, owner, owner, null, acl);
            bytes = new byte[descriptor.BinaryLength]; descriptor.GetBinaryForm(bytes, 0);
            memory = Marshal.AllocHGlobal(bytes.Length); Marshal.Copy(bytes, 0, memory, bytes.Length);
            var attributes = new SecurityAttributes
            { Length = (uint)Marshal.SizeOf<SecurityAttributes>(), Descriptor = memory, InheritHandle = 0 };
            handle = CreateFileW(generatedPrivatePath, ReadWriteReadControlDelete, 0, ref attributes,
                CreateNew, AsyncWriteThroughDeleteOnClose, IntPtr.Zero);
            if (handle.IsInvalid) throw new IOException("Private staging creation failed.");
            RequirePrivateDescriptor(handle, owner); RequireLocalAclVolume(handle);
            candidate = new FileStream(handle, FileAccess.ReadWrite, 4096, isAsync: true); handle = null;
        }
        catch (Exception error) { first ??= error; }
        finally
        {
            first = ProfileTransferEnvelopeWire.Retire(handle, first); handle = null;
            if (memory != IntPtr.Zero)
                try { Marshal.FreeHGlobal(memory); memory = IntPtr.Zero; } catch (Exception error) { first ??= error; }
            if (bytes is not null) CryptographicOperations.ZeroMemory(bytes);
            first = ProfileTransferEnvelopeWire.Retire(identity, first); identity = null;
            first = ProfileTransferEnvelopeWire.Retire(impersonated, first); impersonated = null;
            if (first is not null)
            { var retiring = candidate; candidate = null; first = ProfileTransferEnvelopeWire.Retire(retiring, first); }
        }
        ProfileTransferEnvelopeWire.Throw(first);
        return candidate ?? throw new IOException("Private staging was not retained.");
    }
    private static void RequirePrivateDescriptor(SafeFileHandle handle, SecurityIdentifier owner)
    {
        IntPtr descriptor = IntPtr.Zero; byte[]? bytes = null; Exception? first = null;
        try
        {
            if (GetSecurityInfo(handle, 1, 5, out _, out _, out _, out _, out descriptor) != 0 || descriptor == IntPtr.Zero)
                throw new IOException("Private staging permissions could not be read.");
            var length = GetSecurityDescriptorLength(descriptor);
            if (length == 0 || length > 1_048_576) throw new IOException("Private staging permissions are unsupported.");
            bytes = new byte[length]; Marshal.Copy(descriptor, bytes, 0, bytes.Length);
            var actual = new RawSecurityDescriptor(bytes, 0);
            if (actual.Owner != owner ||
                (actual.ControlFlags & (ControlFlags.DiscretionaryAclPresent | ControlFlags.DiscretionaryAclProtected)) !=
                    (ControlFlags.DiscretionaryAclPresent | ControlFlags.DiscretionaryAclProtected) ||
                actual.DiscretionaryAcl is not { Count: 1 } actualAcl ||
                actualAcl[0] is not CommonAce ace || ace.IsCallback || ace.OpaqueLength != 0 ||
                ace.AceQualifier != AceQualifier.AccessAllowed || ace.AceType != AceType.AccessAllowed ||
                ace.SecurityIdentifier != owner || ace.AccessMask != OwnerFileAccess || ace.AceFlags != AceFlags.None)
                throw new IOException("Private staging permissions could not be established.");
        }
        catch (Exception error) { first ??= error; }
        finally
        {
            if (descriptor != IntPtr.Zero)
                try { if (LocalFree(descriptor) != IntPtr.Zero) throw new IOException("Private staging descriptor retirement failed."); }
                catch (Exception error) { first ??= error; }
            if (bytes is not null) CryptographicOperations.ZeroMemory(bytes);
        }
        ProfileTransferEnvelopeWire.Throw(first);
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
