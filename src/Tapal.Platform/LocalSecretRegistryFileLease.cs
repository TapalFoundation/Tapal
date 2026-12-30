using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Tapal.Platform;

/// <summary>
/// Ownership for cooperating users of an adjacent registry on a local desktop
/// filesystem. Directory aliases follow the same lock inode. Leaf aliases,
/// hard-linked registries, network filesystems and replacement of directories while
/// in use are unsupported. Never delete or replace the retained lock file.
/// This is not a directory-fsync or power-loss durability guarantee.
/// </summary>
internal static class LocalSecretRegistryFileLease
{
    private static string LockPath(string registryPath) => registryPath + ".transaction-lock-v1";

    internal static async Task<FileStream> AcquireAsync(string registryPath, CancellationToken cancellationToken)
    {
        if (!(OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() || OperatingSystem.IsLinux()))
            throw new PlatformNotSupportedException("File registry ownership requires a supported desktop platform.");

        RequireLocalBackingDirectory(Path.GetDirectoryName(registryPath)!);
        var path = LockPath(registryPath);
        var timer = Stopwatch.StartNew();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            RejectLeafAlias(registryPath);
            RejectLeafAlias(path);
            try
            {
                var options = new FileStreamOptions
                {
                    Mode = FileMode.OpenOrCreate,
                    Access = FileAccess.ReadWrite,
                    Share = FileShare.None,
                    BufferSize = 1,
                    Options = FileOptions.Asynchronous
                };
                if (!OperatingSystem.IsWindows())
                    options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

                var stream = new FileStream(path, options);
                try
                {
                    // FileStream's Unix locking can be disabled/best effort. Require
                    // an actual exclusive nonblocking OS lock before granting access.
                    if (!OperatingSystem.IsWindows() && flock(stream.SafeFileHandle, 2 | 4) != 0)
                        throw new IOException("Could not acquire file registry ownership.", Marshal.GetLastPInvokeError());
                    cancellationToken.ThrowIfCancellationRequested();
                    ValidateHeldPaths(registryPath);
                    return stream;
                }
                catch
                {
                    await stream.DisposeAsync().ConfigureAwait(false);
                    throw;
                }
            }
            catch (IOException exception) when (IsContention(exception))
            {
                if (timer.Elapsed >= TimeSpan.FromSeconds(30))
                    throw new TimeoutException("The helper registry is busy in another operation.");
                await Task.Delay(25, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    internal static void ValidateHeldPaths(string registryPath)
    {
        RejectLeafAlias(registryPath);
        var path = LockPath(registryPath);
        // A missing lock/root while held is an ownership-domain failure, not absence
        // of registered helpers. This check does not claim hostile replacement safety.
        var attributes = File.GetAttributes(path);
        if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
            throw new IOException("The helper registry ownership path is not a regular file.");
    }

    private static void RejectLeafAlias(string path)
    {
        try
        {
            if ((File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
                throw new IOException("Helper registry and ownership paths cannot be directories or symbolic links.");
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
    }

    private static bool IsContention(IOException exception)
    {
        var code = exception.HResult & 0xffff;
        return OperatingSystem.IsWindows() ? code is 32 or 33 :
            OperatingSystem.IsMacOS() ? code == 35 : code == 11;
    }

    private static void RequireLocalBackingDirectory(string directory)
    {
        if (!OperatingSystem.IsWindows())
        {
            // On .NET 10 Unix, DriveInfo preserves this full directory path and
            // queries its actual filesystem (Linux realpath/mountinfo, macOS statfs).
            // Do not replace this with the textual path root or a mount-prefix guess.
            var drive = new DriveInfo(directory);
            var format = drive.DriveFormat.ToLowerInvariant();
            if (drive.DriveType != DriveType.Fixed || format is not
                ("apfs" or "hfs" or "hfs+" or "hfsplus" or "hfsx" or
                 "ext" or "ext2" or "ext2_old" or "ext3" or "ext2/ext3" or "ext4" or "ext4dev" or
                 "xfs" or "btrfs" or "f2fs" or
                 "jfs" or "ufs" or "ufs2" or "zfs" or "ntfs"))
                throw UnsupportedFilesystem();
            return;
        }

        // Resolve an actual opened directory before asking about its volume:
        // a local-looking path can traverse a junction/symlink onto a remote share.
        using var handle = CreateFileW(directory, 0, 7, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero);
        if (handle.IsInvalid) throw DirectoryInspectionFailure();
        var finalPath = new StringBuilder(32768);
        var length = GetFinalPathNameByHandleW(handle, finalPath, (uint)finalPath.Capacity, 0);
        if (length == 0) throw DirectoryInspectionFailure();
        if (length >= finalPath.Capacity) throw UnsupportedFilesystem();
        var volumePath = new StringBuilder(32768);
        if (!GetVolumePathNameW(finalPath.ToString(), volumePath, (uint)volumePath.Capacity))
            throw DirectoryInspectionFailure();
        if (!volumePath.ToString().EndsWith('\\') || GetDriveTypeW(volumePath.ToString()) != 3)
            throw UnsupportedFilesystem();
    }

    private static NotSupportedException UnsupportedFilesystem() =>
        new("Helper registry transactions require a supported local filesystem; network, unsupported and unidentified filesystems are unavailable.");

    private static IOException DirectoryInspectionFailure() =>
        new("Could not establish the helper registry's backing volume.", Marshal.GetLastPInvokeError());

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint desiredAccess, uint shareMode,
        IntPtr securityAttributes, uint creationDisposition, uint flagsAndAttributes, IntPtr template);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, StringBuilder path,
        uint capacity, uint flags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumePathNameW(string path, StringBuilder volumePath, uint capacity);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint GetDriveTypeW(string rootPath);

    [DllImport("libc", SetLastError = true)]
    private static extern int flock(SafeFileHandle file, int operation);
}
