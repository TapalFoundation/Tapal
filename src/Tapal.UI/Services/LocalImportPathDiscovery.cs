using Tapal.Platform;

namespace Tapal.App.Services;

internal sealed record LocalImportPathSelection(
    LocalSourceDiscoveryResult Discovery,
    SourceDirectoryLinkPolicy DirectoryLinks);

/// <summary>Candidate selection only. The content reader still owns native file admission.</summary>
internal static class LocalImportPathDiscovery
{
    private static readonly LocalSourceTraversalLimits Limits = LocalSourceTraversalLimits.Default with
    {
        MaximumFiles = 4096,
        MaximumDepth = 0
    };

    internal static Task<LocalImportPathSelection> DiscoverAsync(
        string sourcePath, Func<string, bool> isCandidateFile, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sourcePath);
        ArgumentNullException.ThrowIfNull(isCandidateFile);
        cancellationToken.ThrowIfCancellationRequested();
        var currentDirectory = Environment.CurrentDirectory;
        return Task.Run(async () =>
        {
            string accessPath;
            FileAttributes attributes;
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(sourcePath))
                    return Held(LocalSourceDiscoveryCode.UnsupportedPath);
                if (sourcePath.Length > Limits.MaximumPathCharacters)
                    return Held(LocalSourceDiscoveryCode.PathLimit);
                for (var index = 0; index < sourcePath.Length; index++)
                {
                    if ((index & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
                    if (sourcePath[index] == '\0' || char.IsLowSurrogate(sourcePath[index]) ||
                        (char.IsHighSurrogate(sourcePath[index]) &&
                         (++index == sourcePath.Length || !char.IsLowSurrogate(sourcePath[index]))))
                        return Held(LocalSourceDiscoveryCode.UnsupportedPath);
                }
                if (Path.IsPathRooted(sourcePath) && !Path.IsPathFullyQualified(sourcePath))
                    return Held(LocalSourceDiscoveryCode.UnsupportedPath);
                // Capture an absolute lexical path without erasing dot/link
                // components before the owning native reader inspects them.
                accessPath = Path.IsPathFullyQualified(sourcePath)
                    ? sourcePath : Path.Combine(currentDirectory, sourcePath);
                if (accessPath.Length > Limits.MaximumPathCharacters)
                    return Held(LocalSourceDiscoveryCode.PathLimit);
                attributes = File.GetAttributes(accessPath);
                cancellationToken.ThrowIfCancellationRequested();
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or
                ArgumentException or NotSupportedException or System.Security.SecurityException)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return Held(error is PathTooLongException ? LocalSourceDiscoveryCode.PathLimit :
                    error is ArgumentException or NotSupportedException ? LocalSourceDiscoveryCode.UnsupportedPath :
                    LocalSourceDiscoveryCode.Unavailable);
            }

            if ((attributes & FileAttributes.ReparsePoint) != 0)
                return Held(LocalSourceDiscoveryCode.LinkOrReparse);
            if ((attributes & FileAttributes.Device) != 0)
                return Held(LocalSourceDiscoveryCode.UnsupportedEntry);
            if ((attributes & FileAttributes.Directory) != 0)
            {
                var discovery = await LocalSourceTraversal.DiscoverAsync(accessPath, Limits,
                    LocalSourceTraversalScope.Shallow, isCandidateFile,
                    SourceDirectoryLinkPolicy.Reject, cancellationToken).ConfigureAwait(false);
                if (discovery.IsComplete)
                {
                    // Preserve historical processing order after bounding the
                    // entire selection, including same-ID conflicting sources.
                    var ordered = discovery.Files.OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                        .ThenBy(path => path, StringComparer.Ordinal).ToArray();
                    cancellationToken.ThrowIfCancellationRequested();
                    discovery = discovery with { Files = Array.AsReadOnly(ordered) };
                }
                return new LocalImportPathSelection(discovery, SourceDirectoryLinkPolicy.Reject);
            }

            cancellationToken.ThrowIfCancellationRequested();
            // An explicitly selected single file retains the prior parent-link
            // compatibility policy. The native opener still rejects linked leaves.
            var files = isCandidateFile(accessPath) ? new[] { accessPath } : Array.Empty<string>();
            cancellationToken.ThrowIfCancellationRequested();
            return new LocalImportPathSelection(new LocalSourceDiscoveryResult(
                Array.AsReadOnly(files), true, 1, 0, 0, 0,
                Array.AsReadOnly(Array.Empty<LocalSourceDiscoveryDiagnostic>())), SourceDirectoryLinkPolicy.Follow);
        }, cancellationToken);
    }

    private static LocalImportPathSelection Held(LocalSourceDiscoveryCode code) => new(
        new LocalSourceDiscoveryResult(Array.AsReadOnly(Array.Empty<string>()), false, 0, 0, 1,
            code == LocalSourceDiscoveryCode.PathLimit ? 1 : 0,
            Array.AsReadOnly(new[] { new LocalSourceDiscoveryDiagnostic(code, null) })),
        SourceDirectoryLinkPolicy.Reject);
}
