using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using SharedNative = Innvt.Framework.Platform.Desktop.Storage.Windows.WindowsStorageNative;
using Microsoft.Win32.SafeHandles;

namespace Tapal.Platform;

/// <summary>
/// Native observations from an already retained writable-NTFS disk handle. No path open,
/// authority selection, name comparison, mutation or durable ownership is implied.
/// The owner must prevent disposal and revalidate its ancestry/identity policy.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed record WindowsStorageHandleMetadata(
    WindowsStorageObjectIdentity Identity,
    string FinalPath,
    string FileSystem,
    uint FileSystemFlags,
    uint MaximumComponentLength,
    uint Attributes,
    uint Links)
{
    internal bool IsDirectory => (Attributes & 0x10) != 0;
    internal bool IsReparsePoint => (Attributes & 0x400) != 0;
    internal bool IsOffline => (Attributes & 0x1000) != 0;
    internal bool IsReadOnly => (Attributes & 1) != 0;

    internal static WindowsStorageHandleMetadata ReadLocalNtfsObject(
        SafeFileHandle handle, LocalStorageEntryKind expectedKind, bool requireWritableFile)
    {
        ArgumentNullException.ThrowIfNull(handle);
        if (expectedKind is not (LocalStorageEntryKind.RegularFile or LocalStorageEntryKind.Directory))
            throw Unavailable();
        var observed = SharedNative.ReadLocalNtfsObject(handle,
            expectedKind == LocalStorageEntryKind.Directory, requireWritableFile);
        return new(new() { VolumeSerial = observed.Identity.VolumeSerial, FileId = observed.Identity.FileId },
            observed.FinalPath, observed.FileSystem, observed.FileSystemFlags, observed.MaximumComponentLength,
            observed.Attributes, observed.Links);
    }

    // Fresh original lifecycle FileStream was exclusively created and retains
    // FileShare.None (no delete sharing). Native identity and current final name
    // are required together; spelling alone neither adopts nor owns a file.
    internal static void RequireActualNamedFreshLock(SafeFileHandle actualHandle, string exactFullPath) =>
        SharedNative.RequireActualNamedFreshLock(actualHandle, exactFullPath);

    // Per-directory policy, not a volume-wide assumption. A future identity session
    // must pin/recheck this value with its retained parent identity. False does not
    // authorize managed case folding of arbitrary missing Unicode components.
    internal static bool ReadDirectoryCaseSensitivity(SafeFileHandle handle) =>
        SharedNative.ReadDirectoryCaseSensitivity(handle);

    private static IOException Unavailable() =>
        new("The native Windows storage identity could not be read.");

}

// FILE_ID_INFO: 64-bit volume serial plus opaque 128-bit file ID. Guid is only a
// fixed-width carrier for those bytes, not an application-generated object UUID.
// Identity applies to retained existing objects, not a durable missing location.
[StructLayout(LayoutKind.Sequential)]
internal record struct WindowsStorageObjectIdentity
{
    public ulong VolumeSerial;
    public Guid FileId;
}
