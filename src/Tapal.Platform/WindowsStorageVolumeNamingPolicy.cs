using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace Tapal.Platform;

/// <summary>
/// Read-only observation of a caller-verified volume's persistent short-name setting.
/// Not a volume identity, missing-name comparator or guarantee about existing aliases.
/// The authority/session must retain and bind the volume to its resolved locations.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class WindowsStorageVolumeNamingPolicy
{
    // CTL_CODE(FILE_DEVICE_FILE_SYSTEM=9, 143, METHOD_BUFFERED=0, FILE_ANY_ACCESS=0).
    private const uint QueryPersistentVolumeState = 0x0009023c;
    private const uint ShortNameCreationDisabled = 0x00000001;

    internal readonly record struct Observation(bool PersistentShortNameCreationDisabled);

    // Requires a synchronous user-volume handle, not a directory/file handle or
    // a FILE_FLAG_OVERLAPPED handle. Its owner establishes that precondition and
    // keeps it alive; SafeHandle marshalling retains it during the native call.
    // FILE_ANY_ACCESS in the control code does not promise permission to open a
    // volume. Denied/unsupported queries fail without elevation or fallback.
    internal static Observation Read(SafeFileHandle volume, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(volume);
        cancellationToken.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows() || volume.IsClosed || volume.IsInvalid) throw Unavailable();
        var request = new PersistentVolumeInformation
        {
            VolumeFlags = 0,
            FlagMask = ShortNameCreationDisabled,
            Version = 1,
            Reserved = 0
        };
        var size = checked((uint)Marshal.SizeOf<PersistentVolumeInformation>());
        if (!DeviceIoControl(volume, QueryPersistentVolumeState, in request, size,
                out var response, size, out var returned, IntPtr.Zero) || returned != size)
            throw Unavailable();
        cancellationToken.ThrowIfCancellationRequested();
        // Only interpret the requested bit. The query contract does not promise
        // echoes of input Version/FlagMask/Reserved; other volume settings are not
        // naming evidence. A disabled bit does not remove any existing 8.3 names
        // or freeze this policy against a later external change.
        return new Observation((response.VolumeFlags & ShortNameCreationDisabled) != 0);
    }

    private static IOException Unavailable() =>
        new("The Windows volume naming policy could not be read.");

    [StructLayout(LayoutKind.Sequential)]
    private struct PersistentVolumeInformation
    {
        public uint VolumeFlags, FlagMask, Version, Reserved;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint controlCode,
        in PersistentVolumeInformation input, uint inputSize,
        out PersistentVolumeInformation output, uint outputSize,
        out uint bytesReturned, IntPtr overlapped);
}
