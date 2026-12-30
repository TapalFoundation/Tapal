namespace Tapal.Platform;

/// <summary>
/// A private cache copy made from the retained handle of the admitted regular file.
/// Native viewers receive this copy's pathname; the original path is never reopened.
/// A same-user writer can still mutate a source during copying or a staged copy later.
/// </summary>
public sealed class LocalFileHandoffStage
{
    internal LocalFileHandoffStage(string fullPath, string directory)
    {
        FullPath = fullPath;
        Directory = directory;
    }

    public string FullPath { get; }
    private string Directory { get; }

    /// <summary>Remove only this unsuccessful handoff's own cache file and empty directory.</summary>
    public void Discard()
    {
        try
        {
            if ((File.GetAttributes(Directory) & FileAttributes.ReparsePoint) != 0)
                return;
            File.Delete(FullPath);
            System.IO.Directory.Delete(Directory);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            // Best effort. The next handoff prunes old copies in the dedicated cache namespace.
        }
    }
}

/// <summary>
/// Binds a native file handoff to the accepted object by copying its retained handle
/// into an owner-only cache location. Copies remain for up to 24 hours because an OS
/// chooser may hand the pathname to another process after this method returns.
/// </summary>
public static class LocalFileHandoffStaging
{
    public const long MaximumBytes = 64L * 1024L * 1024L;
    private static readonly TimeSpan CopyDeadline = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan Retention = TimeSpan.FromHours(24);
    private static readonly TimeSpan CleanupInterval = TimeSpan.FromHours(1);
    private static readonly object CleanupTimerLock = new();
    private static readonly Dictionary<string, Timer> CleanupTimers = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private const UnixFileMode PrivateDirectoryMode =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private const UnixFileMode PrivateFileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    /// <summary>Prune copies from a previous process when this app starts again.</summary>
    public static void PruneExistingCopies(string cacheDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(cacheDirectory);
        PruneExpired(Path.Combine(cacheDirectory, "handoff", "retained-v2"));
    }

    public static async Task<LocalFileHandoffStage> StageAsync(
        string sourcePath,
        string cacheDirectory,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(cacheDirectory);
        if (!Path.IsPathFullyQualified(sourcePath))
            throw new IOException("A fully qualified local file path is required for handoff.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(CopyDeadline);
        var token = deadline.Token;
        LocalFileHandoffStage? stage = null;
        try
        {
            // Admission retains the leaf handle and rejects links and non-regular
            // objects. Only the admitted handle supplies bytes to the staged copy.
            await using var source = RegularFileSource.OpenRead(
                sourcePath, MaximumBytes, token, SourceDirectoryLinkPolicy.Follow);
            var length = source.Length;
            if (length > MaximumBytes)
                throw new SourceAdmissionException(SourceAdmissionFailureReason.TooLarge,
                    "The admitted file exceeds the handoff byte limit.");
            var root = Path.Combine(cacheDirectory, "handoff", "retained-v2");
            System.IO.Directory.CreateDirectory(root);
            PruneExpired(root);
            token.ThrowIfCancellationRequested();

            var directory = Path.Combine(root, Guid.NewGuid().ToString("N"));
            if (OperatingSystem.IsWindows())
                System.IO.Directory.CreateDirectory(directory);
            else
                System.IO.Directory.CreateDirectory(directory, PrivateDirectoryMode);
            stage = new LocalFileHandoffStage(
                Path.Combine(directory, Path.GetFileName(sourcePath)), directory);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(directory, PrivateDirectoryMode);

            await using (var destination = CreateOwnerOnlyFile(stage.FullPath))
            {
                var buffer = new byte[81920];
                var remaining = length;
                while (remaining > 0)
                {
                    var read = await source.ReadAsync(
                        buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)), token);
                    if (read == 0)
                        throw new IOException("The admitted file changed while preparing its handoff.");
                    await destination.WriteAsync(buffer.AsMemory(0, read), token);
                    remaining -= read;
                }
                await destination.FlushAsync(token);
            }
            token.ThrowIfCancellationRequested();
            EnsureScheduledCleanup(root);
            return stage;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            stage?.Discard();
            throw new IOException("Preparing the inspected file exceeded the handoff time limit.");
        }
        catch
        {
            stage?.Discard();
            throw;
        }
    }

    private static void EnsureScheduledCleanup(string root)
    {
        lock (CleanupTimerLock)
        {
            if (CleanupTimers.ContainsKey(root))
                return;
            CleanupTimers.Add(root, new Timer(static state => PruneExpired((string)state!),
                root, CleanupInterval, CleanupInterval));
        }
    }

    private static FileStream CreateOwnerOnlyFile(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            var created = false;
            return WindowsOwnerOnlyTemporaryFile.Create(path, ref created);
        }

        var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write,
            FileShare.None, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
        try
        {
            File.SetUnixFileMode(path, PrivateFileMode);
            return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    private static void PruneExpired(string root)
    {
        try
        {
            var cutoff = DateTime.UtcNow - Retention;
            foreach (var directory in System.IO.Directory.EnumerateDirectories(root))
            {
                try
                {
                    if (!Guid.TryParseExact(Path.GetFileName(directory), "N", out _) ||
                        (File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0 ||
                        System.IO.Directory.GetLastWriteTimeUtc(directory) >= cutoff)
                        continue;
                    // Never recursively delete unknown cache content. A stage owns one
                    // regular file; extra files or subdirectories leave it untouched.
                    var entries = System.IO.Directory.EnumerateFileSystemEntries(directory).Take(2).ToArray();
                    if (entries.Length != 1 ||
                        (File.GetAttributes(entries[0]) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                        continue;
                    File.Delete(entries[0]);
                    System.IO.Directory.Delete(directory);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException)
                {
                    // Cleanup cannot block a user-initiated open.
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            // Cache cleanup is best effort.
        }
    }
}
