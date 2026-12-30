namespace Tapal.Platform;

public enum LocalSourceTraversalScope { Shallow, Recursive }

/// <summary>Local work policy, not filesystem maxima. Root directory depth is zero.</summary>
public sealed record LocalSourceTraversalLimits(
    int MaximumEntries,
    int MaximumDirectories,
    int MaximumDepth,
    int MaximumFiles,
    int MaximumPathCharacters,
    int MaximumRetainedPathCharacters,
    int MaximumDiagnostics)
{
    public static LocalSourceTraversalLimits Default { get; } = new(
        100_000, 10_000, 64, 50_000, 32_768, 16 * 1024 * 1024, 256);

    public void Validate()
    {
        if (MaximumEntries <= 0 || MaximumDirectories <= 0 || MaximumDepth < 0 ||
            MaximumFiles <= 0 || MaximumPathCharacters <= 0 ||
            MaximumRetainedPathCharacters < MaximumPathCharacters ||
            MaximumRetainedPathCharacters > Array.MaxLength || MaximumDiagnostics <= 0 ||
            MaximumEntries > Array.MaxLength || MaximumDirectories > Array.MaxLength ||
            MaximumFiles > Array.MaxLength || MaximumDiagnostics > Array.MaxLength)
            throw new ArgumentOutOfRangeException(nameof(LocalSourceTraversalLimits));
    }
}

public enum LocalSourceDiscoveryCode
{
    Unavailable, UnsupportedPath, LinkOrReparse, UnsupportedEntry,
    SourceChanged, EntryLimit, DirectoryLimit, DepthLimit,
    FileLimit, PathLimit, RetainedPathLimit
}

/// <summary>Private diagnostic. Paths must not be included in routine notifications.</summary>
public sealed record LocalSourceDiscoveryDiagnostic(LocalSourceDiscoveryCode Code, string? PrivatePath);

/// <summary>
/// Files and CandidateDirectories are empty whenever IsComplete is false; counts
/// report observed work only. No estimate of unseen entries is made. Collections
/// are read-only snapshots. Directory paths are lexical discovery evidence, not
/// retained native identity or authority to read directory contents later.
/// </summary>
public sealed record LocalSourceDiscoveryResult(
    IReadOnlyList<string> Files,
    bool IsComplete,
    int ExaminedEntryCount,
    int VisitedDirectoryCount,
    int ReviewCount,
    int LimitObservationCount,
    IReadOnlyList<LocalSourceDiscoveryDiagnostic> Diagnostics)
{
    public IReadOnlyList<string> CandidateDirectories { get; init; } = [];
}
