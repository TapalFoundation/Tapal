namespace Tapal.Data.Store;

/// <summary>
/// Frozen path layout and local overlap admission for one mail-store wrapper.
/// This does not register global ownership, prove native file identity or replace
/// the database lifecycle lease. Persistent cross-store claims are separate work.
/// </summary>
internal sealed class MailStoreLayout
{
    private readonly object admission = new();
    private ResolvedLayout? admitted;

    internal MailStoreLayout(TapalStoreOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        Options = options with
        {
            DatabasePath = Path.GetFullPath(options.DatabasePath),
            BlobRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(options.BlobRoot))
        };
        if (Path.GetFileName(Options.DatabasePath).Length == 0 ||
            string.Equals(Options.BlobRoot, Path.GetPathRoot(Options.BlobRoot), StringComparison.Ordinal))
            throw Unavailable();
        ValidateOverlap(new ResolvedLayout(Options.DatabasePath, Options.BlobRoot));
    }

    internal TapalStoreOptions Options { get; }

    // Inspect before acquiring the DB lease to reject invalid layouts before any
    // lock-directory creation; inspect again after acquisition before payload I/O.
    internal ResolvedLayout Inspect()
    {
        RejectLinkedLeaf(Options.DatabasePath, directory: false);
        RejectLinkedLeaf(Options.BlobRoot, directory: true);
        RejectLinkedLeaf(Options.DatabasePath + ".account-writers", directory: true);
        foreach (var suffix in DatabaseSuffixes)
            RejectLinkedLeaf(Options.DatabasePath + suffix, directory: false);
        RejectLinkedLeaf(Path.Combine(Path.GetDirectoryName(Options.DatabasePath)!, "recovery"), directory: true);

        var database = Path.Combine(
            LocalStorageDirectoryAliases.Resolve(Path.GetDirectoryName(Options.DatabasePath)!),
            Path.GetFileName(Options.DatabasePath));
        var blobs = LocalStorageDirectoryAliases.Resolve(Options.BlobRoot);
        var resolved = new ResolvedLayout(database, blobs);
        ValidateOverlap(resolved);
        // A linked recovery root could move the destination beneath the blob root
        // even when its spelling is outside. Its leaf is rejected above; ancestor
        // aliases resolve through the database parent in the resolved layout.
        lock (admission)
        {
            if (admitted is not null && admitted != resolved) throw Unavailable();
        }
        return resolved;
    }

    internal void Admit(ResolvedLayout beforeLease)
    {
        var afterLease = Inspect();
        if (afterLease != beforeLease) throw Unavailable();
        lock (admission)
        {
            if (admitted is not null && admitted != afterLease) throw Unavailable();
            admitted = afterLease;
        }
    }

    private static readonly string[] DatabaseSuffixes =
        ["-wal", "-shm", "-journal", ".lifecycle.lock"];

    private static void ValidateOverlap(ResolvedLayout layout)
    {
        // Check both directions: neither a blob directory containing a DB/control
        // file nor a blob path nested beneath such a file is a coherent layout.
        if (PathsOverlap(layout.DatabasePath, layout.BlobRoot)) throw Unavailable();
        if (PathsOverlap(layout.DatabasePath + ".account-writers", layout.BlobRoot)) throw Unavailable();
        foreach (var suffix in DatabaseSuffixes)
            if (PathsOverlap(layout.DatabasePath + suffix, layout.BlobRoot)) throw Unavailable();
        var recoveryRoot = Path.Combine(Path.GetDirectoryName(layout.DatabasePath)!, "recovery");
        if (PathsOverlap(recoveryRoot, layout.BlobRoot)) throw Unavailable();
    }

    internal static bool PathsOverlap(string first, string second)
    {
        first = Path.TrimEndingDirectorySeparator(first);
        second = Path.TrimEndingDirectorySeparator(second);
        // Case-insensitive comparison is used only to DENY a possibly overlapping
        // configuration, including case-insensitive macOS volumes. It must never
        // unify ownership identities on case-sensitive directories. Native Unicode
        // filesystem equality remains part of the future ownership adapter.
        const StringComparison comparison = StringComparison.OrdinalIgnoreCase;
        return string.Equals(first, second, comparison) ||
            HasDirectoryPrefix(first, second, comparison) || HasDirectoryPrefix(second, first, comparison);
    }

    private static bool HasDirectoryPrefix(string path, string parent, StringComparison comparison) =>
        path.StartsWith(Path.EndsInDirectorySeparator(parent) ? parent : parent + Path.DirectorySeparatorChar, comparison);

    private static void RejectLinkedLeaf(string path, bool directory)
    {
        FileSystemInfo entry = directory ? new DirectoryInfo(path) : new FileInfo(path);
        if (entry.LinkTarget is not null) throw Unavailable();
        try
        {
            var attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.ReparsePoint) != 0 ||
                ((attributes & FileAttributes.Directory) != 0) != directory) throw Unavailable();
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
    }

    private static LocalStoreFailureException Unavailable() => new(
        LocalStoreFailureKind.Unavailable,
        "Tapal cannot use the configured mailbox and attachment locations together.",
        "Use separate mailbox, attachment and recovery locations without linked payload files, then reopen Tapal.",
        new InvalidOperationException("The mail-store layout overlaps, is linked, or changed after admission."));

    internal sealed record ResolvedLayout(string DatabasePath, string BlobRoot);
}

/// <summary>
/// Resolves existing directory aliases for placement checks. Not native identity,
/// hard-link detection, a case-comparison oracle or an ancestor-retention protocol.
/// </summary>
internal static class LocalStorageDirectoryAliases
{
    internal static string Resolve(string path)
    {
        var remainingLinks = 64;
        // Caller paths use the same full-path normalization as subsequent I/O.
        // Raw link contents below must NOT be normalized ahead of component lookup.
        var full = Path.GetFullPath(path);
        var root = Path.GetPathRoot(full)!;
        return ResolveComponents(root, full[root.Length..], ref remainingLinks);
    }

    private static string ResolveComponents(string resolved, string remaining, ref int remainingLinks)
    {
        var components = remaining.Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        foreach (var component in components)
        {
            if (component == ".") continue;
            if (component == "..")
            {
                // Apply dot-dot AFTER preceding aliases have resolved. Collapsing
                // raw 'bridge/../x' first would use the wrong parent when bridge links
                // elsewhere. At a filesystem root, dot-dot remains that root.
                resolved = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(resolved)) ?? resolved;
                continue;
            }
            var directory = new DirectoryInfo(Path.Combine(resolved, component));
            var rawTarget = directory.LinkTarget;
            if (rawTarget is null)
            {
                resolved = directory.FullName;
                continue;
            }
            if (--remainingLinks < 0)
                throw new IOException("Storage directory aliases are cyclic or exceed the supported depth.");
            if (rawTarget.Length == 0 || (Path.IsPathRooted(rawTarget) && !Path.IsPathFullyQualified(rawTarget)))
                throw new IOException("A storage directory alias has an unsupported target.");
            // Use raw target text. ResolveLinkTarget(...).FullName can collapse
            // dot segments before aliases in the target's ancestors are visited.
            if (Path.IsPathFullyQualified(rawTarget))
            {
                var root = Path.GetPathRoot(rawTarget)!;
                resolved = ResolveComponents(root, rawTarget[root.Length..], ref remainingLinks);
            }
            else
            {
                resolved = ResolveComponents(resolved, rawTarget, ref remainingLinks);
            }
        }
        return Path.TrimEndingDirectorySeparator(resolved);
    }
}
