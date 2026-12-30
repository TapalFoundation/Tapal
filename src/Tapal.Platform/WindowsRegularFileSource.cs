using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace Tapal.Platform;

/// <summary>
/// Opens an existing ordinary DOS/UNC source under retained directory handles.
/// Always rejects leaf reparses; directory links follow an explicit caller policy.
/// Does not establish original-path containment, root authorization, a content
/// snapshot, native alias uniqueness or a deadline for filesystem/network calls.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class WindowsRegularFileSource
{
    private const uint ReadAttributes = 0x80;
    private const uint Synchronize = 0x00100000;
    private const uint Traverse = 0x20;
    private const uint ReadData = 1;
    private const uint ShareRead = 1;
    private const uint ShareWrite = 2;
    private const uint DirectoryAttribute = 0x10;
    private const uint DeviceAttribute = 0x40;
    private const uint ReparseAttribute = 0x400;
    private const uint UnavailableAttributes = 0x1000 | 0x40000 | 0x400000;
    // OFFLINE, RECALL_ON_OPEN and RECALL_ON_DATA_ACCESS, respectively.

    internal static SafeFileHandle Open(string fullPath, bool allowDirectoryLinks, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows())
            throw Failure(SourceAdmissionFailureReason.UnsupportedPlatform,
                "Windows source admission is unavailable on this platform.");

        var (root, components) = ParsePath(fullPath);
        // Keep the complete resolved chain alive until the leaf has passed admission.
        var parents = new List<SafeFileHandle>();
        SafeFileHandle? pending = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Only a validated drive or server/share root reaches CreateFileW.
            // BACKUP_SEMANTICS is required for a directory handle; no privilege is enabled.
            pending = CreateFileW(root, ReadAttributes | Synchronize | Traverse,
                ShareRead | ShareWrite, IntPtr.Zero, 3,
                0x02000000u | 0x00100000u | (allowDirectoryLinks ? 0u : 0x00200000u), IntPtr.Zero);
            var rootError = Marshal.GetLastWin32Error();
            cancellationToken.ThrowIfCancellationRequested();
            if (pending.IsInvalid)
                throw NativeFailure(rootError, "The source filesystem root could not be opened.");
            Verify(pending, directory: true, cancellationToken);
            parents.Add(pending);
            pending = null;

            for (var index = 0; index < components.Length; index++)
            {
                var directory = index < components.Length - 1;
                pending = OpenComponent(parents[^1], components[index], directory,
                    allowDirectoryLinks, cancellationToken);
                Verify(pending, directory, cancellationToken);
                if (!directory)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var result = pending;
                    pending = null; // Transfer exactly once; caller owns the synchronous handle.
                    return result;
                }
                parents.Add(pending);
                pending = null;
            }

            throw Failure(SourceAdmissionFailureReason.NotRegular, "A directory cannot be imported as a source file.");
        }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw Failure(SourceAdmissionFailureReason.UnsupportedPlatform,
                "The required Windows source-admission APIs are unavailable.", error);
        }
        finally
        {
            pending?.Dispose();
            for (var index = parents.Count - 1; index >= 0; index--)
                parents[index].Dispose();
        }
    }

    private static (string Root, string[] Components) ParsePath(string fullPath)
    {
        // Bound managed parsing and retained handle count separately. Reject rather
        // than silently canonicalizing dot, trailing-dot/space or device syntax.
        if (string.IsNullOrEmpty(fullPath) || fullPath.Length > 32760 || fullPath.Contains('\0'))
            throw UnsupportedPath();
        // Ordinary Win32 paths accept either separator. This does not fold names,
        // erase dot components, or admit a device/extended namespace.
        fullPath = fullPath.Replace('/', '\\');

        string root;
        string tail;
        if (fullPath.Length >= 3 && char.IsAsciiLetter(fullPath[0]) &&
            fullPath[1] == ':' && fullPath[2] == '\\')
        {
            root = "\\\\?\\" + fullPath[..3];
            tail = fullPath[3..];
        }
        else if (fullPath.StartsWith("\\\\", StringComparison.Ordinal))
        {
            var serverEnd = fullPath.IndexOf('\\', 2);
            if (serverEnd < 0) throw UnsupportedPath();
            var shareEnd = fullPath.IndexOf('\\', serverEnd + 1);
            if (shareEnd < 0) throw UnsupportedPath();
            var server = fullPath[2..serverEnd];
            var share = fullPath[(serverEnd + 1)..shareEnd];
            ValidateComponent(server);
            ValidateComponent(share);
            if (server.Equals("GLOBALROOT", StringComparison.OrdinalIgnoreCase) ||
                share.Equals("IPC$", StringComparison.OrdinalIgnoreCase))
                throw UnsupportedPath();
            root = "\\\\?\\UNC\\" + server + "\\" + share + "\\";
            tail = fullPath[(shareEnd + 1)..];
        }
        else
        {
            throw UnsupportedPath();
        }

        if (tail.Length == 0)
            throw Failure(SourceAdmissionFailureReason.NotRegular, "A filesystem root is not a source file.");
        var components = tail.Split('\\');
        if (components.Length > 1024) throw UnsupportedPath();
        foreach (var component in components) ValidateComponent(component);
        return (root, components);
    }

    private static void ValidateComponent(string component)
    {
        if (component.Length == 0 || component.Length > 32766 || component is "." or ".." ||
            component[^1] is '.' or ' ' || component.IndexOfAny(['\\', '/', ':', '*', '?', '"', '<', '>', '|']) >= 0)
            throw UnsupportedPath();
        for (var index = 0; index < component.Length; index++)
        {
            var character = component[index];
            if (char.IsControl(character)) throw UnsupportedPath();
            if (char.IsHighSurrogate(character))
            {
                if (index + 1 >= component.Length || !char.IsLowSurrogate(component[++index]))
                    throw UnsupportedPath();
            }
            else if (char.IsLowSurrogate(character)) throw UnsupportedPath();
        }

        var dot = component.IndexOf('.');
        var stem = dot < 0 ? component : component[..dot];
        if (stem.Equals("CON", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("PRN", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("AUX", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("NUL", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("CONIN$", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("CONOUT$", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("CLOCK$", StringComparison.OrdinalIgnoreCase) ||
            (stem.Length == 4 &&
             (stem.StartsWith("COM", StringComparison.OrdinalIgnoreCase) || stem.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)) &&
             (stem[3] is >= '1' and <= '9' or '¹' or '²' or '³')))
            throw UnsupportedPath();
    }

    private static SafeFileHandle OpenComponent(SafeFileHandle parent, string name,
        bool directory, bool allowDirectoryLinks, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var text = IntPtr.Zero;
        var unicodePointer = IntPtr.Zero;
        var parentRetained = false;
        SafeFileHandle? handle = null;
        try
        {
            var caseSensitive = ReadDirectoryCaseSensitivity(parent, cancellationToken);
            var followDirectory = directory && allowDirectoryLinks;
            text = Marshal.StringToHGlobalUni(name);
            var unicode = new UnicodeString
            {
                Length = checked((ushort)(name.Length * 2)),
                MaximumLength = checked((ushort)((name.Length + 1) * 2)),
                Buffer = text
            };
            unicodePointer = Marshal.AllocHGlobal(Marshal.SizeOf<UnicodeString>());
            Marshal.StructureToPtr(unicode, unicodePointer, false);
            parent.DangerousAddRef(ref parentRetained);
            var attributes = new ObjectAttributes
            {
                Length = (uint)Marshal.SizeOf<ObjectAttributes>(),
                RootDirectory = parent.DangerousGetHandle(),
                ObjectName = unicodePointer,
                // Directory traversal may resolve a link only under explicit policy.
                // Lookup follows the retained parent's case policy, not managed folding.
                Attributes = (followDirectory ? 0u : 0x1000u) | (caseSensitive ? 0u : 0x40u)
            };
            cancellationToken.ThrowIfCancellationRequested();
            // SYNCHRONOUS_IO_NONALERT | OPEN_NO_RECALL, optionally OPEN_REPARSE_POINT,
            // and exactly DIRECTORY_FILE or NON_DIRECTORY_FILE. Leaf never follows links.
            var options = 0x20u | 0x00400000u | (followDirectory ? 0u : 0x00200000u) |
                (directory ? 1u : 0x40u);
            var access = Synchronize | ReadAttributes | (directory ? Traverse : ReadData);
            var status = NtOpenFile(out handle, access, ref attributes, out _,
                directory ? ShareRead | ShareWrite : ShareRead, options);
            cancellationToken.ThrowIfCancellationRequested();
            if (status != 0 || handle is null || handle.IsInvalid)
            {
                var reason = status is unchecked((int)0xC000050B) or unchecked((int)0x8000002D)
                    ? SourceAdmissionFailureReason.LinkOrReparse
                    : status is unchecked((int)0xC00000BA) or unchecked((int)0xC0000103)
                        ? SourceAdmissionFailureReason.NotRegular
                        : SourceAdmissionFailureReason.Unavailable;
                throw Failure(reason, "The source component could not be opened as an ordinary filesystem object.",
                    new IOException($"Windows source open returned NTSTATUS 0x{unchecked((uint)status):X8}."));
            }
            var result = handle;
            handle = null;
            return result;
        }
        finally
        {
            handle?.Dispose();
            if (parentRetained) parent.DangerousRelease();
            Marshal.FreeHGlobal(unicodePointer);
            Marshal.FreeHGlobal(text);
        }
    }

    private static bool ReadDirectoryCaseSensitivity(SafeFileHandle parent, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var queried = GetDirectoryCaseInformation(parent, 23, out var flags, sizeof(uint));
        var error = Marshal.GetLastWin32Error();
        cancellationToken.ThrowIfCancellationRequested();
        if (queried)
        {
            if ((flags & ~1u) != 0)
                throw Failure(SourceAdmissionFailureReason.Unavailable, "The directory case policy is not supported.");
            return (flags & 1) != 0;
        }

        // Only an explicitly unsupported query can use a filesystem-capability
        // fallback. FAT/exFAT have no case-sensitive search; NTFS capability alone
        // cannot establish a particular directory's policy and must not be guessed.
        if (error is not (1 or 50 or 87 or 120))
            throw NativeFailure(error, "The source directory case policy could not be read.");
        var gotVolume = GetVolumeInformationByHandleW(parent, IntPtr.Zero, 0,
            out _, out _, out var volumeFlags, IntPtr.Zero, 0);
        var volumeError = Marshal.GetLastWin32Error();
        cancellationToken.ThrowIfCancellationRequested();
        if (!gotVolume)
            throw NativeFailure(volumeError, "The source filesystem case capability could not be read.");
        if ((volumeFlags & 1) == 0) return false; // No FILE_CASE_SENSITIVE_SEARCH capability.
        throw Failure(SourceAdmissionFailureReason.Unavailable,
            "This filesystem supports case-sensitive names but its directory case policy is unavailable.");
    }

    private static void Verify(SafeFileHandle handle, bool directory, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var type = GetFileType(handle);
        cancellationToken.ThrowIfCancellationRequested();
        if (type != 1) // FILE_TYPE_DISK is necessary, not sufficient.
            throw Failure(SourceAdmissionFailureReason.NotRegular, "The source is not a disk filesystem object.");
        var gotInfo = GetFileInformationByHandle(handle, out var info);
        var infoError = Marshal.GetLastWin32Error();
        cancellationToken.ThrowIfCancellationRequested();
        if (!gotInfo) throw NativeFailure(infoError, "The source file metadata could not be verified.");
        // AttributeTagInfo also exposes recall attributes which legacy metadata may omit.
        var gotTag = GetFileInformationByHandleEx(handle, 9, out var tag,
            (uint)Marshal.SizeOf<AttributeTagInfo>());
        var tagError = Marshal.GetLastWin32Error();
        cancellationToken.ThrowIfCancellationRequested();
        if (!gotTag) throw NativeFailure(tagError, "The source reparse and availability metadata could not be verified.");
        var attributes = info.Attributes | tag.Attributes;
        if ((attributes & ReparseAttribute) != 0 || tag.ReparseTag != 0)
            throw Failure(SourceAdmissionFailureReason.LinkOrReparse, "Links and reparse-point sources are not admitted.");
        if ((attributes & UnavailableAttributes) != 0)
            throw Failure(SourceAdmissionFailureReason.Unavailable,
                "The source must be locally available before importing; offline or recall-required files are not admitted.");
        if ((attributes & DeviceAttribute) != 0 || ((attributes & DirectoryAttribute) != 0) != directory)
            throw Failure(SourceAdmissionFailureReason.NotRegular, "The source is not the required ordinary filesystem object.");
        // No NTFS, writable-volume, ACL-owner, file-ID or one-hard-link requirement.
    }

    private static SourceAdmissionException UnsupportedPath() =>
        Failure(SourceAdmissionFailureReason.UnsupportedPath,
            "Use an ordinary absolute DOS or UNC file path without device names, streams, dot components or trailing spaces/dots.");

    private static SourceAdmissionException NativeFailure(int error, string message) =>
        Failure(SourceAdmissionFailureReason.Unavailable, message, new Win32Exception(error));

    private static SourceAdmissionException Failure(SourceAdmissionFailureReason reason, string message, Exception? inner = null) =>
        new(reason, message, inner);

    [StructLayout(LayoutKind.Sequential)]
    private struct UnicodeString { public ushort Length, MaximumLength; public IntPtr Buffer; }
    [StructLayout(LayoutKind.Sequential)]
    private struct ObjectAttributes
    {
        public uint Length;
        public IntPtr RootDirectory, ObjectName;
        public uint Attributes;
        public IntPtr SecurityDescriptor, SecurityQualityOfService;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct IoStatusBlock { public IntPtr Status; public UIntPtr Information; }
    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleInfo
    {
        public uint Attributes, CreationLow, CreationHigh, AccessLow, AccessHigh, WriteLow, WriteHigh,
            VolumeSerial, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct AttributeTagInfo { public uint Attributes, ReparseTag; }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share,
        IntPtr security, uint disposition, uint flags, IntPtr template);
    [DllImport("ntdll.dll", ExactSpelling = true)]
    private static extern int NtOpenFile(out SafeFileHandle handle, uint access,
        ref ObjectAttributes attributes, out IoStatusBlock ioStatus, uint share, uint options);
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern uint GetFileType(SafeFileHandle handle);
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out ByHandleInfo info);
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int kind,
        out AttributeTagInfo info, uint size);
    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDirectoryCaseInformation(SafeFileHandle handle, int kind, out uint flags, uint size);
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeInformationByHandleW(SafeFileHandle handle, IntPtr label, uint labelSize,
        out uint serial, out uint maximumComponentLength, out uint flags, IntPtr fileSystemName, uint fileSystemNameSize);
}
