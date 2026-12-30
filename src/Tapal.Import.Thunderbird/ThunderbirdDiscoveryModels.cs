namespace Tapal.Import.Thunderbird;

public enum ThunderbirdStoreKind { Berkeley, ThunderbirdMaildir, Unsupported }
public enum ThunderbirdRootState { Ready, RequiresExternalApproval, Missing, Unsupported, ConflictingConfiguration, Unavailable, Incomplete }
public enum ThunderbirdDiscoveryCode { PreferencesUnavailable, InvalidPreferences, MissingConfiguration, UnsupportedStore, UnsupportedPath, ContradictoryPaths, ExternalRootApprovalRequired, MissingRoot, DuplicateRoot, PossibleRootAlias, ConflictingRootStores, SymlinkSkipped, SourceUnavailable, LimitReached, OrphanHierarchy, InvalidMaildir, SourceChanged, UnsupportedDisplayName }
public enum ThunderbirdPreferenceKind { String, Integer, Boolean }
public sealed record ThunderbirdPreference(string Name, ThunderbirdPreferenceKind Kind, string Value)
{
    public bool IsAmbiguous { get; init; }
}
public sealed record ThunderbirdDiscoveryDiagnostic(ThunderbirdDiscoveryCode Code, string Path, string? ServerKey, string Detail, bool RequiresReview = true);

/// <summary>
/// Syntactically checked server preference components. They do not prove a
/// mailbox:// or imap:// URI authority, nor authorize a filter destination.
/// Invalid component values are omitted rather than retained in this projection.
/// </summary>
public enum ThunderbirdServerUriIdentityState { ValidatedComponents, MissingComponents, InvalidComponents, UnsupportedType, NoUniqueRoot }
public sealed record ThunderbirdServerUriIdentity(string ServerKey, string? RootKey,
    string? ServerType, string? HostName, string? UserName, int? Port, ThunderbirdServerUriIdentityState State)
{
    public IReadOnlyList<string> CandidateRootKeys { get; init; } = [];
    public bool HasInvalidComponents { get; init; }
}

/// <summary>Bounds discovery, not later message parsing. Entry budget includes ignored entries.</summary>
public sealed record ThunderbirdDiscoveryLimits(int MaximumPreferencesBytes, int MaximumPreferences,
    int MaximumServers, int MaximumEntries, int MaximumMailboxes, int MaximumDepth, int MaximumDiagnostics)
{
    public static ThunderbirdDiscoveryLimits Default { get; } = new(4 * 1024 * 1024, 100_000, 256, 200_000, 20_000, 64, 1024);
    internal void Validate()
    {
        if (MaximumPreferencesBytes <= 0 || MaximumPreferencesBytes >= Array.MaxLength || MaximumPreferences <= 0 ||
            MaximumServers <= 0 || MaximumEntries <= 0 || MaximumMailboxes <= 0 || MaximumDepth < 0 ||
            MaximumDepth > 256 || MaximumDiagnostics < 2)
            throw new ArgumentOutOfRangeException(nameof(ThunderbirdDiscoveryLimits));
    }
}

/// <summary>Lexically normalized configured root; not a race-proof native filesystem identity.</summary>
public sealed record ThunderbirdRootDiscovery(string StableKey, IReadOnlyList<string> ServerKeys,
    string? PhysicalPath, ThunderbirdStoreKind StoreKind, ThunderbirdRootState State, bool IsExternal);

/// <summary>
/// A caller's deliberate selection of one held configured root from a specific
/// profile discovery. This lexical configuration witness does not prove native
/// filesystem identity, source immutability or that the UI obtained consent.
/// </summary>
public sealed class ThunderbirdExternalRootSelection
{
    private ThunderbirdExternalRootSelection(string profileDirectory, string rootKey,
        string physicalPath, IReadOnlyList<string> serverKeys, string preferencesFingerprint)
    {
        ProfileDirectory = profileDirectory;
        RootKey = rootKey;
        PhysicalPath = physicalPath;
        ServerKeys = serverKeys;
        PreferencesFingerprint = preferencesFingerprint;
    }

    public string ProfileDirectory { get; }
    public string RootKey { get; }
    public string PhysicalPath { get; }
    public IReadOnlyList<string> ServerKeys { get; }
    internal string PreferencesFingerprint { get; }

    public static ThunderbirdExternalRootSelection Select(
        ThunderbirdMailboxDiscoveryResult discovery, ThunderbirdRootDiscovery root)
    {
        ArgumentNullException.ThrowIfNull(discovery);
        ArgumentNullException.ThrowIfNull(root);
        var preferencesFingerprint = discovery.PreferencesFingerprint;
        if (!discovery.Roots.Any(candidate => ReferenceEquals(candidate, root)) ||
            root.State != ThunderbirdRootState.RequiresExternalApproval ||
            !root.IsExternal || root.PhysicalPath is null ||
            string.IsNullOrEmpty(preferencesFingerprint))
            throw new ArgumentException("Select an external configured root held by this discovery.", nameof(root));
        return new(discovery.ProfileDirectory, root.StableKey, root.PhysicalPath,
            Array.AsReadOnly(root.ServerKeys.ToArray()), preferencesFingerprint);
    }
}
public sealed record ThunderbirdMaildirFile(string PhysicalPath, long Length, DateTimeOffset LastWriteTimeUtc);
public sealed record ThunderbirdMailboxDiscovery(string StableKey, string RootKey, IReadOnlyList<string> ServerKeys,
    string RelativeMailboxPath, string DisplayName, string QualifiedProviderPath,
    string PhysicalPath, ThunderbirdStoreKind StoreKind, long? Length, DateTimeOffset LastWriteTimeUtc,
    IReadOnlyList<ThunderbirdMaildirFile> CompletedMaildirFiles, bool IsComplete);

/// <summary>Collections returned by discovery are private read-only snapshots; no message IDs or moves are inferred.</summary>
public sealed record ThunderbirdMailboxDiscoveryResult(string ProfileDirectory,
    IReadOnlyList<ThunderbirdPreference> Preferences, IReadOnlyList<ThunderbirdRootDiscovery> Roots,
    IReadOnlyList<ThunderbirdMailboxDiscovery> Mailboxes, IReadOnlyList<ThunderbirdDiscoveryDiagnostic> Diagnostics,
    bool IsComplete, int EntriesExamined)
{
    public IReadOnlyList<ThunderbirdServerUriIdentity> ServerUriIdentities { get; init; } = [];
    public string? PreferencesFingerprint { get; init; }
}
