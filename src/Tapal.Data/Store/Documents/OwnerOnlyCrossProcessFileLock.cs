using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Tapal.Data.Store;

namespace Tapal.App.Services;

/// <summary>
/// Cooperative cross-process exclusive file lock for owner-only preference and
/// notification documents. Pairs FileShare.None (Windows/intra-process) with
/// nonblocking native flock (Unix) and registers the handle with any active
/// ProfileDocumentPhysicalScope custody loan.
/// </summary>
internal sealed class OwnerOnlyCrossProcessFileLock : IAsyncDisposable, IDisposable
{
    private const int LockExclusive = 2;
    private const int LockNonBlocking = 4;
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan InitialRetryDelay = TimeSpan.FromMilliseconds(10);
    private static readonly TimeSpan MaximumRetryDelay = TimeSpan.FromMilliseconds(50);

    private readonly ProfileDocumentPhysicalScope<FileStream> physicalScope;
    private int disposed;

    private OwnerOnlyCrossProcessFileLock(ProfileDocumentPhysicalScope<FileStream> physicalScope)
    {
        this.physicalScope = physicalScope;
    }

    internal static async Task<OwnerOnlyCrossProcessFileLock> AcquireAsync(
        string targetPath,
        CancellationToken cancellationToken,
        string lockExtension = ".lock",
        TimeSpan? timeout = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(lockExtension);

        var fullTarget = Path.GetFullPath(targetPath);
        var lockPath = fullTarget + lockExtension;
        var directory = Path.GetDirectoryName(lockPath)
            ?? throw new InvalidDataException("A lock file requires a parent directory.");

        Directory.CreateDirectory(directory);
        RestrictDirectoryPermissions(directory);

        var waitLimit = timeout ?? DefaultTimeout;
        var retryDelay = InitialRetryDelay;
        var stopwatch = Stopwatch.StartNew();

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ValidateControlPaths(directory, lockPath);

            var handle = await TryAcquireOnceAsync(directory, lockPath, cancellationToken);
            if (handle is not null)
            {
                if (!cancellationToken.IsCancellationRequested)
                {
                    return handle;
                }

                await handle.DisposeAsync().ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
            }

            if (stopwatch.Elapsed >= waitLimit)
            {
                throw new TimeoutException(
                    $"Could not acquire cross-process lock for '{Path.GetFileName(fullTarget)}' within {waitLimit.TotalSeconds:0.#}s.");
            }

            await Task.Delay(retryDelay, cancellationToken).ConfigureAwait(false);
            retryDelay = TimeSpan.FromMilliseconds(
                Math.Min(MaximumRetryDelay.TotalMilliseconds, retryDelay.TotalMilliseconds * 1.5));
        }
    }

    private static async Task<OwnerOnlyCrossProcessFileLock?> TryAcquireOnceAsync(
        string directory,
        string lockPath,
        CancellationToken cancellationToken)
    {
        var scope = ProfileDocumentPhysicalScope<FileStream>.ReserveFactory(
            beforePhysicalRetirement: ProfileMutationDomain.CaptureCurrentLowerPhysicalRetirementGuard());
        FileStream? stream = null;
        var established = false;
        try
        {
            var options = new FileStreamOptions
            {
                Mode = FileMode.OpenOrCreate,
                Access = FileAccess.ReadWrite,
                Share = FileShare.None,
                BufferSize = 1,
                Options = FileOptions.Asynchronous | FileOptions.WriteThrough
            };
            if (!OperatingSystem.IsWindows())
            {
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            }

            stream = new FileStream(lockPath, options);
            if (!OperatingSystem.IsWindows())
            {
                var lockResult = OperatingSystem.IsIOS() || OperatingSystem.IsMacCatalyst()
                    ? FlockAppleMobile(stream.SafeFileHandle, LockExclusive | LockNonBlocking)
                    : FlockUnix(stream.SafeFileHandle, LockExclusive | LockNonBlocking);
                if (lockResult != 0)
                {
                    var errno = Marshal.GetLastPInvokeError();
                    if (IsUnixContentionErrno(errno))
                    {
                        await stream.DisposeAsync().ConfigureAwait(false);
                        stream = null;
                        await scope.DisposeAsync().ConfigureAwait(false);
                        return null;
                    }

                    throw new IOException(
                        $"Failed to flock '{Path.GetFileName(lockPath)}' (errno {errno}).",
                        errno);
                }
            }

            ValidateControlPaths(directory, lockPath);
            scope.EstablishActual(stream);
            established = true;
            return new OwnerOnlyCrossProcessFileLock(scope);
        }
        catch (IOException error) when (!established && IsContention(error))
        {
            if (stream is not null)
            {
                try
                {
                    await stream.DisposeAsync().ConfigureAwait(false);
                }
                catch
                {
                    // Best-effort cleanup of unestablished stream on contention retry.
                }
            }

            await scope.DisposeAsync().ConfigureAwait(false);
            return null;
        }
        catch (Exception error)
        {
            if (!established)
            {
                if (stream is not null)
                {
                    try
                    {
                        await stream.DisposeAsync().ConfigureAwait(false);
                    }
                    catch
                    {
                        // Best-effort cleanup before closing failed scope.
                    }
                }

                await scope.CloseFailedAcquisitionAsync(error, ordinaryCleanupWasIgnored: true).ConfigureAwait(false);
            }
            else
            {
                await scope.CloseFailedAcquisitionAsync(error).ConfigureAwait(false);
            }

            throw;
        }
    }

    private static void ValidateControlPaths(string directory, string lockPath)
    {
        if (new DirectoryInfo(directory).LinkTarget is not null ||
            (File.GetAttributes(directory) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
        {
            throw new IOException("The lock directory is unavailable or a symbolic link.");
        }

        if (new FileInfo(lockPath).LinkTarget is not null)
        {
            throw new IOException("A cross-process lock file cannot be a symbolic link.");
        }

        try
        {
            if ((File.GetAttributes(lockPath) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            {
                throw new IOException("The cross-process lock target is not a regular file.");
            }
        }
        catch (FileNotFoundException)
        {
            // Lock file will be created atomically on OpenOrCreate.
        }
    }

    private static void RestrictDirectoryPermissions(string directory)
    {
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(
                directory,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    private static bool IsContention(IOException error)
    {
        var code = error.HResult & 0xffff;
        if (OperatingSystem.IsWindows())
        {
            return code is 32 or 33;
        }

        return IsUnixContentionErrno(code);
    }

    private static bool IsUnixContentionErrno(int code) =>
        OperatingSystem.IsMacOS() || OperatingSystem.IsIOS() || OperatingSystem.IsMacCatalyst()
            ? code == 35
            : code is 11 or 35;

    [DllImport("libc", EntryPoint = "flock", SetLastError = true)]
    private static extern int FlockUnix(SafeFileHandle file, int operation);

    [DllImport("__Internal", EntryPoint = "flock", SetLastError = true)]
    private static extern int FlockAppleMobile(SafeFileHandle file, int operation);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) == 0)
        {
            physicalScope.Dispose();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) == 0)
        {
            await physicalScope.DisposeAsync().ConfigureAwait(false);
        }
    }
}
