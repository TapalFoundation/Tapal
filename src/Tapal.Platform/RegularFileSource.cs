using Microsoft.Win32.SafeHandles;

namespace Tapal.Platform;

public enum SourceAdmissionFailureReason
{
    UnsupportedPlatform,
    UnsupportedPath,
    NotRegular,
    LinkOrReparse,
    TooLarge,
    Unavailable
}

public enum SourceDirectoryLinkPolicy
{
    Follow,
    Reject
}

/// <summary>A source could not be admitted as an ordinary readable file.</summary>
public sealed class SourceAdmissionException : IOException
{
    public SourceAdmissionException(SourceAdmissionFailureReason reason, string message, Exception? inner = null)
        : base(message, inner) => Reason = reason;

    public SourceAdmissionFailureReason Reason { get; }
}

/// <summary>
/// Opens a local import source through retained native handles. The returned stream
/// owns the admitted handle; it never reopens the source pathname. Leaf links are
/// unsupported; parent-directory links follow the explicit caller policy.
/// Admission does not establish path containment, make source contents immutable or
/// impose a deadline on native filesystem calls. Callers must still bound reads.
/// </summary>
public static class RegularFileSource
{
    public static FileStream OpenRead(string path, long? maximumLength, CancellationToken cancellationToken,
        SourceDirectoryLinkPolicy directoryLinks = SourceDirectoryLinkPolicy.Follow)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (maximumLength is < 0)
            throw new ArgumentOutOfRangeException(nameof(maximumLength));
        if (directoryLinks is not SourceDirectoryLinkPolicy.Follow and not SourceDirectoryLinkPolicy.Reject)
            throw new ArgumentOutOfRangeException(nameof(directoryLinks));
        path = PreparePath(path);

        SafeFileHandle? handle = null;
        FileStream? source = null;
        try
        {
            // Preserve supplied absolute syntax. Normalization before native
            // admission could erase unsupported dot/device/component spellings.
            if (OperatingSystem.IsWindows())
                handle = WindowsRegularFileSource.Open(path,
                    directoryLinks == SourceDirectoryLinkPolicy.Follow, cancellationToken);
            else if (OperatingSystem.IsMacOS() || OperatingSystem.IsIOS() ||
                     OperatingSystem.IsLinux() || OperatingSystem.IsAndroid())
                handle = UnixRegularFileSource.Open(path,
                    directoryLinks == SourceDirectoryLinkPolicy.Follow, cancellationToken);
            else
                throw new SourceAdmissionException(SourceAdmissionFailureReason.UnsupportedPlatform,
                    "Regular-file source admission is unavailable on this platform.");

            cancellationToken.ThrowIfCancellationRequested();
            // Native backends return synchronous handles. ReadAsync can use them,
            // but this does not promise overlapped I/O or native-call deadlines.
            source = new FileStream(handle, FileAccess.Read, 32 * 1024, isAsync: false);
            handle = null; // FileStream now owns exactly this admitted handle.
            var length = source.Length;
            if (length < 0)
                throw new SourceAdmissionException(SourceAdmissionFailureReason.Unavailable,
                    "The source file length could not be established.");
            if (maximumLength is { } maximum && length > maximum)
                throw new SourceAdmissionException(SourceAdmissionFailureReason.TooLarge,
                    "The source file exceeds the configured byte limit.");
            cancellationToken.ThrowIfCancellationRequested();
            var result = source;
            source = null;
            return result;
        }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new SourceAdmissionException(SourceAdmissionFailureReason.UnsupportedPlatform,
                "The native regular-file source component is unavailable or incompatible.", error);
        }
        finally
        {
            try { source?.Dispose(); }
            finally { handle?.Dispose(); }
        }
    }

    private static string PreparePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new SourceAdmissionException(SourceAdmissionFailureReason.UnsupportedPath,
                "A local source-file path is required.");
        // UTF-8 interop must never repair a malformed UTF-16 path into another name.
        for (var index = 0; index < path.Length; index++)
        {
            var current = path[index];
            if (current == '\0' || char.IsLowSurrogate(current))
                throw InvalidPath();
            if (char.IsHighSurrogate(current) &&
                (++index >= path.Length || !char.IsLowSurrogate(path[index])))
                throw InvalidPath();
        }
        if (Path.IsPathFullyQualified(path)) return path;
        // Existing import text fields and parser APIs also accept relative paths.
        // Resolve their current-directory meaning once before native admission;
        // the native backend still validates the resulting complete namespace.
        try { return Path.GetFullPath(path); }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new SourceAdmissionException(SourceAdmissionFailureReason.UnsupportedPath,
                "The source-file path could not be resolved.", error);
        }
    }

    private static SourceAdmissionException InvalidPath() =>
        new(SourceAdmissionFailureReason.UnsupportedPath, "The source-file path contains invalid text.");
}
