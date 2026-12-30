namespace Tapal.Platform;

/// <summary>
/// Bounded managed discovery of candidate paths, not admitted file handles.
/// Link/attribute checks race with replacement and establish neither retained
/// directory authority nor containment. Native filesystem calls have no deadline.
/// Consumers must apply their own regular-file admission when reading contents.
/// </summary>
public static class LocalSourceTraversal
{
    /// <param name="isCandidateFile">Trusted, pure lexical-path classification;
    /// no content/storage I/O. Exceptions propagate as caller failures.</param>
    /// <param name="directoryLinks">Only Reject is implemented. Follow is rejected
    /// before dispatch, rather than implying native alias/containment guarantees.</param>
    public static Task<LocalSourceDiscoveryResult> DiscoverAsync(
        string rootDirectory,
        LocalSourceTraversalLimits limits,
        LocalSourceTraversalScope scope,
        Func<string, bool> isCandidateFile,
        SourceDirectoryLinkPolicy directoryLinks,
        CancellationToken cancellationToken) =>
        DiscoverAsync(rootDirectory, limits, scope, isCandidateFile, directoryLinks,
            Environment.CurrentDirectory, cancellationToken);

    /// <summary>
    /// Uses a caller-captured absolute working directory for relative lexical
    /// paths, so discovery and later retained-handle reads agree if process cwd
    /// changes while an asynchronous walk is in progress.
    /// </summary>
    public static Task<LocalSourceDiscoveryResult> DiscoverAsync(
        string rootDirectory,
        LocalSourceTraversalLimits limits,
        LocalSourceTraversalScope scope,
        Func<string, bool> isCandidateFile,
        SourceDirectoryLinkPolicy directoryLinks,
        string currentDirectory,
        CancellationToken cancellationToken) =>
        DiscoverCoreAsync(rootDirectory, limits, scope, isCandidateFile, null,
            directoryLinks, currentDirectory, cancellationToken);

    /// <summary>
    /// Opt-in lexical directory evidence from the same bounded traversal as
    /// candidate files. The trusted predicate does no content/storage I/O.
    /// A candidate is returned only after its directory was visited, and no
    /// prefix of either collection is returned on incomplete discovery.
    /// </summary>
    public static Task<LocalSourceDiscoveryResult> DiscoverWithDirectoriesAsync(
        string rootDirectory,
        LocalSourceTraversalLimits limits,
        LocalSourceTraversalScope scope,
        Func<string, bool> isCandidateFile,
        Func<string, bool> isCandidateDirectory,
        SourceDirectoryLinkPolicy directoryLinks,
        string currentDirectory,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(isCandidateDirectory);
        return DiscoverCoreAsync(rootDirectory, limits, scope, isCandidateFile,
            isCandidateDirectory, directoryLinks, currentDirectory, cancellationToken);
    }

    private static Task<LocalSourceDiscoveryResult> DiscoverCoreAsync(
        string rootDirectory,
        LocalSourceTraversalLimits limits,
        LocalSourceTraversalScope scope,
        Func<string, bool> isCandidateFile,
        Func<string, bool>? isCandidateDirectory,
        SourceDirectoryLinkPolicy directoryLinks,
        string currentDirectory,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(currentDirectory);
        if (!Path.IsPathFullyQualified(currentDirectory))
            throw new ArgumentException("The captured working directory must be absolute.", nameof(currentDirectory));
        ArgumentNullException.ThrowIfNull(limits);
        ArgumentNullException.ThrowIfNull(isCandidateFile);
        limits.Validate();
        if (!Enum.IsDefined(scope)) throw new ArgumentOutOfRangeException(nameof(scope));
        if (!Enum.IsDefined(directoryLinks)) throw new ArgumentOutOfRangeException(nameof(directoryLinks));
        if (directoryLinks != SourceDirectoryLinkPolicy.Reject)
            throw new NotSupportedException("This discovery policy does not follow directory links.");
        cancellationToken.ThrowIfCancellationRequested();
        // Capture relative access meaning before dispatch while keeping the
        // original lexical prefix in returned paths for historical source IDs.
        var captured = limits with { };
        return Task.Run(() => new Walker(captured, scope, isCandidateFile, isCandidateDirectory, cancellationToken)
            .Run(rootDirectory, currentDirectory), cancellationToken);
    }

    private sealed record DirectoryWork(string LexicalPath, string AccessPath, int Depth);
    private sealed record Entry(string LexicalPath, string AccessPath, FileAttributes Attributes);

    private sealed class Walker(LocalSourceTraversalLimits limits, LocalSourceTraversalScope scope,
        Func<string, bool> isCandidateFile, Func<string, bool>? isCandidateDirectory,
        CancellationToken cancellationToken)
    {
        private readonly List<string> files = [];
        private readonly List<string> directories = [];
        private readonly List<LocalSourceDiscoveryDiagnostic> diagnostics = [];
        private readonly Stack<DirectoryWork> pending = new();
        private int entries;
        private int visited;
        private int scheduled;
        private int reviews;
        private int limitObservations;
        private long retainedCharacters;
        private bool stopped;

        internal LocalSourceDiscoveryResult Run(string root, string currentDirectory)
        {
            try
            {
                if (!ValidPath(root)) return Result();
                if (Path.IsPathRooted(root) && !Path.IsPathFullyQualified(root))
                { Observe(LocalSourceDiscoveryCode.UnsupportedPath, root); return Result(); }
                var access = Path.IsPathFullyQualified(root) ? root : Path.Combine(currentDirectory, root);
                if (!ValidPath(access) || !CheckDirectoryComponents(access)) return Result();
                if (!Retain(root, access)) return Result();
                pending.Push(new(root, access, 0));
                scheduled = 1;
            }
            catch (Exception error) when (IsSourceError(error))
            { cancellationToken.ThrowIfCancellationRequested(); Observe(Classify(error), root); return Result(); }

            while (pending.Count > 0 && !stopped)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var directory = pending.Pop();
                List<Entry?> staged;
                try
                {
                    if (!CheckDirectoryComponents(directory.AccessPath)) break;
                    visited++;
                    staged = Stage(directory);
                }
                catch (Exception error) when (IsSourceError(error))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    Observe(Classify(error), directory.LexicalPath);
                    break;
                }
                if (stopped) break;
                cancellationToken.ThrowIfCancellationRequested();
                // No unbounded lazy source is sorted. Native enumeration order
                // does not choose the accepted prefix: incomplete => no Files.
                staged.Sort((left, right) => StringComparer.Ordinal.Compare(left!.LexicalPath, right!.LexicalPath));
                cancellationToken.ThrowIfCancellationRequested();
                for (var index = 0; index < staged.Count; index++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var entry = staged[index];
                    // Relinquish this staging reference as ownership transfers
                    // to pending/candidates or is discarded. Otherwise a prior
                    // directory snapshot could remain live during the next scan.
                    staged[index] = null;
                    if (entry is null) continue;
                    if ((entry.Attributes & FileAttributes.Directory) != 0)
                    {
                        if (scope == LocalSourceTraversalScope.Shallow)
                        { Release(entry.LexicalPath, entry.AccessPath); continue; }
                        if (directory.Depth >= limits.MaximumDepth)
                        { Observe(LocalSourceDiscoveryCode.DepthLimit, entry.LexicalPath); stopped = true; break; }
                        if (scheduled >= limits.MaximumDirectories)
                        { Observe(LocalSourceDiscoveryCode.DirectoryLimit, entry.LexicalPath); stopped = true; break; }
                        scheduled++;
                        pending.Push(new(entry.LexicalPath, entry.AccessPath, directory.Depth + 1));
                    }
                    else
                    {
                        // Keep trusted classification outside source-error catches.
                        if (!isCandidateFile(entry.LexicalPath))
                        { Release(entry.LexicalPath, entry.AccessPath); continue; }
                        if (files.Count >= limits.MaximumFiles)
                        { Observe(LocalSourceDiscoveryCode.FileLimit, entry.LexicalPath); stopped = true; break; }
                        files.Add(entry.LexicalPath);
                        // Candidate output retains only lexical spelling.
                        retainedCharacters -= entry.AccessPath.Length;
                    }
                }
                if (!stopped && isCandidateDirectory is not null &&
                    isCandidateDirectory(directory.LexicalPath))
                {
                    // The pending directory already occupies lexical+access
                    // budget. Retain one additional lexical copy for output;
                    // release the pending copy below. Visited directories are
                    // bounded by MaximumDirectories.
                    if (directory.LexicalPath.Length > limits.MaximumRetainedPathCharacters - retainedCharacters)
                    { Observe(LocalSourceDiscoveryCode.RetainedPathLimit, directory.LexicalPath); stopped = true; }
                    else
                    {
                        retainedCharacters += directory.LexicalPath.Length;
                        directories.Add(directory.LexicalPath);
                    }
                }
                Release(directory.LexicalPath, directory.AccessPath);
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (reviews == 0)
            {
                files.Sort(StringComparer.Ordinal);
                directories.Sort(StringComparer.Ordinal);
                cancellationToken.ThrowIfCancellationRequested();
            }
            return Result();
        }

        private List<Entry?> Stage(DirectoryWork directory)
        {
            var staged = new List<Entry?>();
            var options = new EnumerationOptions
            {
                RecurseSubdirectories = false, IgnoreInaccessible = false,
                AttributesToSkip = 0, ReturnSpecialDirectories = false
            };
            using var enumerator = Directory.EnumerateFileSystemEntries(directory.AccessPath, "*", options).GetEnumerator();
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var next = enumerator.MoveNext();
                cancellationToken.ThrowIfCancellationRequested();
                if (!next) break;
                // One extra, unretained entry detects an over-budget directory.
                entries++;
                if (entries > limits.MaximumEntries)
                { Observe(LocalSourceDiscoveryCode.EntryLimit, directory.LexicalPath); stopped = true; break; }
                var access = enumerator.Current;
                var lexical = Path.Combine(directory.LexicalPath, Path.GetFileName(access));
                if (!ValidPath(access) || !ValidPath(lexical)) { stopped = true; break; }
                var attributes = File.GetAttributes(access);
                cancellationToken.ThrowIfCancellationRequested();
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                { Observe(LocalSourceDiscoveryCode.LinkOrReparse, lexical); stopped = true; break; }
                if ((attributes & FileAttributes.Device) != 0)
                { Observe(LocalSourceDiscoveryCode.UnsupportedEntry, lexical); stopped = true; break; }
                if (!Retain(lexical, access)) { stopped = true; break; }
                staged.Add(new(lexical, access, attributes));
            }
            return staged;
        }

        private bool CheckDirectoryComponents(string access)
        {
            // Preserve dot components until each lexical predecessor is checked;
            // normalization must not erase an observed link before rejection.
            var root = Path.GetPathRoot(access);
            if (string.IsNullOrEmpty(root)) { Observe(LocalSourceDiscoveryCode.UnsupportedPath, access); return false; }
            var current = root;
            if (!CheckDirectory(current)) return false;
            foreach (var component in access[root.Length..].Split(
                         [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries))
            {
                cancellationToken.ThrowIfCancellationRequested();
                current = Path.Combine(current, component);
                if (!CheckDirectory(current)) return false;
            }
            return true;
        }

        private bool CheckDirectory(string path)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var attributes = File.GetAttributes(path);
            cancellationToken.ThrowIfCancellationRequested();
            if ((attributes & FileAttributes.ReparsePoint) != 0)
            { Observe(LocalSourceDiscoveryCode.LinkOrReparse, path); return false; }
            if ((attributes & FileAttributes.Directory) == 0 || (attributes & FileAttributes.Device) != 0)
            { Observe(LocalSourceDiscoveryCode.UnsupportedEntry, path); return false; }
            return true;
        }

        private bool ValidPath(string path)
        {
            if (path.Length > limits.MaximumPathCharacters)
            { Observe(LocalSourceDiscoveryCode.PathLimit, null); return false; }
            if (string.IsNullOrWhiteSpace(path))
            { Observe(LocalSourceDiscoveryCode.UnsupportedPath, null); return false; }
            for (var index = 0; index < path.Length; index++)
            {
                if ((index & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
                if (path[index] == '\0' || char.IsLowSurrogate(path[index]) ||
                    (char.IsHighSurrogate(path[index]) &&
                     (++index == path.Length || !char.IsLowSurrogate(path[index]))))
                { Observe(LocalSourceDiscoveryCode.UnsupportedPath, null); return false; }
            }
            return true;
        }

        private bool Retain(string lexical, string access)
        {
            var added = (long)lexical.Length + access.Length;
            if (added > limits.MaximumRetainedPathCharacters - retainedCharacters)
            { Observe(LocalSourceDiscoveryCode.RetainedPathLimit, lexical); return false; }
            retainedCharacters += added;
            return true;
        }

        private void Release(string lexical, string access) =>
            retainedCharacters -= (long)lexical.Length + access.Length;

        private void Observe(LocalSourceDiscoveryCode code, string? path)
        {
            reviews = checked(reviews + 1);
            if (code is LocalSourceDiscoveryCode.EntryLimit or LocalSourceDiscoveryCode.DirectoryLimit or
                LocalSourceDiscoveryCode.DepthLimit or LocalSourceDiscoveryCode.FileLimit or
                LocalSourceDiscoveryCode.PathLimit or LocalSourceDiscoveryCode.RetainedPathLimit)
                limitObservations = checked(limitObservations + 1);
            if (diagnostics.Count < limits.MaximumDiagnostics)
                diagnostics.Add(new(code, path is { Length: > 2048 } ? path[..2047] + "…" : path));
        }

        private LocalSourceDiscoveryResult Result() => new(
            reviews == 0 ? Array.AsReadOnly(files.ToArray()) : Array.AsReadOnly(Array.Empty<string>()),
            reviews == 0, entries, visited, reviews, limitObservations, Array.AsReadOnly(diagnostics.ToArray()))
        {
            CandidateDirectories = reviews == 0
                ? Array.AsReadOnly(directories.ToArray()) : Array.AsReadOnly(Array.Empty<string>())
        };

        private static bool IsSourceError(Exception error) => error is IOException or UnauthorizedAccessException or
            ArgumentException or NotSupportedException or System.Security.SecurityException;

        private static LocalSourceDiscoveryCode Classify(Exception error) => error switch
        {
            FileNotFoundException or DirectoryNotFoundException => LocalSourceDiscoveryCode.SourceChanged,
            PathTooLongException => LocalSourceDiscoveryCode.PathLimit,
            ArgumentException or NotSupportedException => LocalSourceDiscoveryCode.UnsupportedPath,
            _ => LocalSourceDiscoveryCode.Unavailable
        };
    }
}
