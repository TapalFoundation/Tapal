using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Tapal.Data.Store;

/// <summary>
/// Excludes cooperating operations on one local database until their connections
/// have closed. Every participant must use the same database filename and this
/// protocol; raw SQLite clients and older Tapal versions do not participate.
/// </summary>
public static class LocalDatabaseLease
{
    /// <remarks>
    /// The adjacent lock follows directory aliases and filesystem case semantics.
    /// Database and sidecar symlinks are rejected; hard-linked files and replacement
    /// of directories while in use are unsupported. Never delete the lock file:
    /// replacing its inode would allow two independent owners.
    /// </remarks>
    public static Task<FileStream> AcquireAsync(
        string databasePath, CancellationToken cancellationToken) =>
        AcquireCoreAsync(databasePath, cancellationToken, requireExisting: false);

    // Observation-only caller: refuse an absent database, directory or retained
    // lifecycle lock. The normal writer path above retains its create behavior.
    public static Task<FileStream> AcquireExistingAsync(
        string databasePath, CancellationToken cancellationToken) =>
        AcquireCoreAsync(databasePath, cancellationToken, requireExisting: true);

    internal static Task<FileStream> AcquireExistingOwnedAsync(string databasePath,
        CancellationToken cancellationToken, Tapal.Data.Store.Sqlite.ClaimedProviderDiagnosticFaultScope diagnostics) =>
        AcquireCoreAsync(databasePath, cancellationToken, requireExisting: true, diagnostics);

    internal static Task<FileStream> AcquireForProfileAsync(string databasePath,
        CancellationToken cancellationToken, bool requireExisting,
        Tapal.Data.Store.Sqlite.ClaimedProviderDiagnosticFaultScope diagnostics, Action<FileStream>? retainActualResource = null, Action<FileStream>? confirmAttemptRetired = null,
        bool requireNewLock = false, ProfileOwnedDatabaseLease.FreshDocumentLockObservation? freshLockObservation = null,
        bool requireExistingParent = false) =>
        AcquireCoreAsync(databasePath, cancellationToken, requireExisting, diagnostics, retainActualResource, confirmAttemptRetired, requireNewLock, freshLockObservation, requireExistingParent);

    private static async Task<FileStream> AcquireCoreAsync(
        string databasePath, CancellationToken cancellationToken, bool requireExisting,
        Tapal.Data.Store.Sqlite.ClaimedProviderDiagnosticFaultScope? diagnostics = null,
        Action<FileStream>? retainActualResource = null, Action<FileStream>? confirmAttemptRetired = null,
        bool requireNewLock = false, ProfileOwnedDatabaseLease.FreshDocumentLockObservation? freshLockObservation = null,
        bool requireExistingParent = false)
    {
        if (!(OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() || OperatingSystem.IsLinux() ||
            OperatingSystem.IsAndroid() || OperatingSystem.IsIOS() || OperatingSystem.IsMacCatalyst()))
            throw new PlatformNotSupportedException("Database lifecycle ownership is unavailable on this platform.");
        cancellationToken.ThrowIfCancellationRequested();
        if ((requireNewLock && (requireExisting || freshLockObservation is null || freshLockObservation.FactoryAttempted)) ||
            (!requireNewLock && freshLockObservation is not null))
            throw new InvalidOperationException("The fresh exclusive lifecycle observation is unavailable.");
        var path = Path.GetFullPath(databasePath);
        var lockPath = path + ".lifecycle.lock";
        if (requireExisting)
        {
            if (!Directory.Exists(Path.GetDirectoryName(path)) ||
                !File.Exists(path) || !File.Exists(lockPath))
                throw new FileNotFoundException(
                    "The established database or its lifecycle lease is unavailable.");
        }
        else if (requireExistingParent) RequireExistingParent(path);
        else Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var timer = Stopwatch.StartNew();
        var ownedRetirementFailed = false;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ValidatePaths(path, lockPath);
            if (requireExistingParent) RequireExistingParent(path);
            try
            {
                var options = new FileStreamOptions
                {
                    Mode = requireNewLock ? FileMode.CreateNew : requireExisting ? FileMode.Open : FileMode.OpenOrCreate,
                    Access = FileAccess.ReadWrite,
                    Share = FileShare.None,
                    Options = FileOptions.Asynchronous,
                    BufferSize = 1
                };
                if (!requireExisting && !OperatingSystem.IsWindows())
                {
                    options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                }

                freshLockObservation?.ObserveFactoryAttempted(); // retained Unknown BEFORE the actual constructor
                var stream = new FileStream(lockPath, options);
                freshLockObservation?.ObserveActualStreamReturned(); // bookkeeping only; no resource ownership/close claim
                try
                {
                    retainActualResource?.Invoke(stream);
                    // FileStream's Unix lock can be disabled by runtime settings or
                    // treated as best effort. Require a successful OS lock on the
                    // retained handle before admitting a database lifecycle action.
                    if (!OperatingSystem.IsWindows())
                    {
                        var result = OperatingSystem.IsIOS() || OperatingSystem.IsMacCatalyst()
                            ? FlockAppleMobile(stream.SafeFileHandle, 2 | 4)
                            : FlockUnix(stream.SafeFileHandle, 2 | 4);
                        if (result != 0)
                            throw new IOException("Could not acquire database lifecycle ownership.", Marshal.GetLastPInvokeError());
                    }
                    cancellationToken.ThrowIfCancellationRequested();
                    ValidatePaths(path, lockPath);
                    if (requireExistingParent) RequireExistingParent(path);
                    return stream;
                }
                catch (Exception error)
                {
                    if (diagnostics is null)
                    {
                        await stream.DisposeAsync();
                        throw;
                    }
                    // Expected contention may still retry after confirmed close;
                    // a failed close is a retained debt, never another attempt.
                    var expectedContention = error is IOException io && IsContention(io);
                    if (!expectedContention) diagnostics.RecordBodyFailure(error);
                    try { await stream.DisposeAsync(); confirmAttemptRetired?.Invoke(stream); }
                    catch (Exception cleanup)
                    {
                        if (expectedContention) diagnostics.RecordBodyFailure(error);
                        diagnostics.RecordRetirementFailure(cleanup);
                        ownedRetirementFailed = true;
                        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
                        throw;
                    }
                    throw;
                }
            }
            catch (IOException exception) when (!requireNewLock && IsContention(exception) && !ownedRetirementFailed)
            {
                if (timer.Elapsed >= TimeSpan.FromSeconds(30))
                {
                    throw new LocalStoreFailureException(
                        LocalStoreFailureKind.Busy,
                        "Tapal's local database is busy in another operation.",
                        "Wait for the current Tapal operation to finish, then retry.",
                        exception);
                }

                await Task.Delay(25, cancellationToken);
            }
        }
    }

    // The actual lease/root retains this handle. This observer never opens,
    // duplicates, closes or mutates it and never issues durable path authority.
    internal static void RequireActualNamedFreshLock(SafeFileHandle actualHandle, string exactLockPath)
    {
        ArgumentNullException.ThrowIfNull(actualHandle);
        if (actualHandle.IsClosed || actualHandle.IsInvalid || !Path.IsPathFullyQualified(exactLockPath) ||
            exactLockPath.Length > 4096 || new System.Text.UTF8Encoding(false, true).GetByteCount(exactLockPath) > 4096)
            throw new IOException("The original bounded lifecycle lock is unavailable.");
        var retained = false;
        try
        {
            actualHandle.DangerousAddRef(ref retained);
            if (OperatingSystem.IsWindows())
                Tapal.Platform.WindowsStorageHandleMetadata.RequireActualNamedFreshLock(actualHandle, exactLockPath);
            else
            {
                var descriptor = checked((int)actualHandle.DangerousGetHandle());
                var result = OperatingSystem.IsIOS() || OperatingSystem.IsMacCatalyst()
                    ? RequireNamedFreshLockApple(descriptor, exactLockPath)
                    : RequireNamedFreshLockUnix(descriptor, exactLockPath);
                if (result != 0) throw new IOException("The actual retained lifecycle lock's named edge differs.", result);
            }
        }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        { throw new PlatformNotSupportedException("The original lifecycle identity observer is unavailable.", error); }
        finally { if (retained) actualHandle.DangerousRelease(); }
    }

    [DllImport("tapal_source", EntryPoint = "tapal_lifecycle_lock_require_named_v1", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int RequireNamedFreshLockUnix(int descriptor, [MarshalAs(UnmanagedType.LPUTF8Str)] string exactPath);
    [DllImport("__Internal", EntryPoint = "tapal_lifecycle_lock_require_named_v1", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int RequireNamedFreshLockApple(int descriptor, [MarshalAs(UnmanagedType.LPUTF8Str)] string exactPath);

    private static bool IsContention(IOException exception)
    {
        var code = exception.HResult & 0xFFFF;
        if (OperatingSystem.IsWindows())
        {
            return code is 32 or 33; // ERROR_SHARING_VIOLATION / ERROR_LOCK_VIOLATION.
        }

        // FileStream propagates native EWOULDBLOCK in IOException.HResult on Unix.
        // Do not retry unrelated I/O errors (especially disk-full or path errors).
        return OperatingSystem.IsMacOS() || OperatingSystem.IsIOS() || OperatingSystem.IsMacCatalyst()
            ? code == 35
            : code == 11; // Linux/Android.
    }

    // This optional document mode never manufactures an absent parent.
    // A path attribute observation is not native parent-edge/alias authority.
    private static void RequireExistingParent(string path)
    {
        if ((File.GetAttributes(Path.GetDirectoryName(path)!) & FileAttributes.Directory) == 0)
            throw new IOException("The established document directory is unavailable.");
    }

    private static void ValidatePaths(string databasePath, string lockPath)
    {
        RejectSymbolicLink(databasePath);
        RejectSymbolicLink(databasePath + "-wal");
        RejectSymbolicLink(databasePath + "-shm");
        RejectSymbolicLink(lockPath);
    }

    private static void RejectSymbolicLink(string path)
    {
        if (new FileInfo(path).LinkTarget is not null)
        {
            throw new IOException("Tapal database and ownership files cannot be symbolic links.");
        }
    }

    [DllImport("libc", EntryPoint = "flock", SetLastError = true)]
    private static extern int FlockUnix(SafeFileHandle file, int operation);

    [DllImport("__Internal", EntryPoint = "flock", SetLastError = true)]
    private static extern int FlockAppleMobile(SafeFileHandle file, int operation);
}
