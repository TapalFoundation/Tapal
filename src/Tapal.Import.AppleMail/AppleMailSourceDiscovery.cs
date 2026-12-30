using Tapal.Platform;

namespace Tapal.Import.AppleMail;

public sealed record AppleMailSourceDiscoveryResult(
    IReadOnlyList<string> EmlxFiles,
    IReadOnlyList<string> RuleFiles,
    IReadOnlyList<string> SignatureFiles,
    bool RootMissing,
    LocalSourceDiscoveryResult Traversal)
{
    public bool IsComplete => Traversal.IsComplete;
    /// <summary>Bounded lexical .mbox paths from the same complete walk, including empty mailboxes.</summary>
    public IReadOnlyList<string> CandidateMailboxDirectories => Traversal.CandidateDirectories;
}

/// <summary>One bounded classified library walk. Paths remain candidates, not admitted handles.</summary>
public static class AppleMailSourceDiscovery
{
    public static Task<AppleMailSourceDiscoveryResult> DiscoverAsync(string rootDirectory,
        LocalSourceTraversalLimits limits, CancellationToken cancellationToken) =>
        DiscoverAsync(rootDirectory, limits, Environment.CurrentDirectory, cancellationToken);

    internal static Task<AppleMailSourceDiscoveryResult> DiscoverAsync(string rootDirectory,
        LocalSourceTraversalLimits limits, string currentDirectory, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(currentDirectory);
        if (!Path.IsPathFullyQualified(currentDirectory))
            throw new ArgumentException("The captured working directory must be absolute.", nameof(currentDirectory));
        ArgumentNullException.ThrowIfNull(limits);
        limits.Validate();
        cancellationToken.ThrowIfCancellationRequested();
        // The admitted native reader does not accept parent components. Reject
        // the entire library before account/folder writes rather than discovering
        // candidates that would all be skipped at the source-open boundary.
        if (rootDirectory.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar])
            .Any(component => component == ".."))
        {
            var held = new LocalSourceDiscoveryResult([], false, 0, 0, 1, 0,
                [new LocalSourceDiscoveryDiagnostic(LocalSourceDiscoveryCode.UnsupportedPath, null)]);
            return Task.FromResult(new AppleMailSourceDiscoveryResult([], [], [], false, held));
        }
        var captured = limits with { };
        var accessRoot = rootDirectory.Length > limits.MaximumPathCharacters || Path.IsPathFullyQualified(rootDirectory)
            ? rootDirectory : Path.Combine(currentDirectory, rootDirectory);
        // The shared entry point captures relative meaning now, before dispatch.
        var traversal = LocalSourceTraversal.DiscoverWithDirectoriesAsync(rootDirectory, captured,
            LocalSourceTraversalScope.Recursive, IsCandidate, IsCandidateMailboxDirectory,
            SourceDirectoryLinkPolicy.Reject, currentDirectory, cancellationToken);
        // Always observe the already-started traversal task, even if cancellation
        // arrives before this continuation can be scheduled.
        return Task.Run(() => CompleteAsync(accessRoot, traversal, captured, cancellationToken), CancellationToken.None);
    }

    private static async Task<AppleMailSourceDiscoveryResult> CompleteAsync(string accessRoot,
        Task<LocalSourceDiscoveryResult> traversal, LocalSourceTraversalLimits limits, CancellationToken cancellationToken)
    {
        var walk = await traversal.ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (!walk.IsComplete)
        {
            var rootMissing = false;
            // Classify currently missing roots only after the bounded walker has
            // admitted the path syntax. No extra metadata probe for rejected paths.
            if (walk.Diagnostics.Any(item => item.Code == LocalSourceDiscoveryCode.SourceChanged))
            {
                try { _ = File.GetAttributes(accessRoot); }
                catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { rootMissing = true; }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or
                    NotSupportedException or System.Security.SecurityException) { }
            }
            cancellationToken.ThrowIfCancellationRequested();
            return new([], [], [], rootMissing, walk);
        }

        var messages = new List<string>();
        var rules = new List<string>();
        var signatures = new List<string>();
        var ruleLimit = false;
        var signatureLimit = false;
        foreach (var file in walk.Files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (file.EndsWith(".emlx", StringComparison.OrdinalIgnoreCase)) messages.Add(file);
            else if (file.EndsWith(".mailsignature", StringComparison.OrdinalIgnoreCase))
            {
                if (signatures.Count == AppleMailSignatureLimits.Default.MaximumFiles) signatureLimit = true;
                else signatures.Add(file);
            }
            else
            {
                if (rules.Count == AppleMailRuleParseLimits.Default.MaximumFiles) ruleLimit = true;
                else rules.Add(file);
            }
        }
        if (ruleLimit || signatureLimit)
        {
            var observations = (ruleLimit ? 1 : 0) + (signatureLimit ? 1 : 0);
            var diagnostics = Enumerable.Range(0, Math.Min(observations, limits.MaximumDiagnostics))
                .Select(_ => new LocalSourceDiscoveryDiagnostic(LocalSourceDiscoveryCode.FileLimit, null)).ToArray();
            return new([], [], [], false, new([], false, walk.ExaminedEntryCount, walk.VisitedDirectoryCount,
                observations, observations, Array.AsReadOnly(diagnostics)));
        }
        // Historical selection order, applied only to a complete bounded snapshot.
        static int Compare(string left, string right)
        {
            var primary = StringComparer.OrdinalIgnoreCase.Compare(left, right);
            return primary == 0 ? StringComparer.Ordinal.Compare(left, right) : primary;
        }
        messages.Sort(Compare);
        rules.Sort(Compare);
        signatures.Sort(Compare);
        cancellationToken.ThrowIfCancellationRequested();
        return new(Array.AsReadOnly(messages.ToArray()), Array.AsReadOnly(rules.ToArray()),
            Array.AsReadOnly(signatures.ToArray()), false, walk);
    }

    private static bool IsCandidate(string path) =>
        path.EndsWith(".emlx", StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".mailsignature", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(Path.GetFileName(path), "SyncedRules.plist", StringComparison.OrdinalIgnoreCase);

    // This is lexical classification of a visited directory, not a proof of
    // native identity or of correspondence with a rule target.
    private static bool IsCandidateMailboxDirectory(string path) =>
        Path.GetFileName(Path.TrimEndingDirectorySeparator(path))
            .EndsWith(".mbox", StringComparison.OrdinalIgnoreCase);
}
