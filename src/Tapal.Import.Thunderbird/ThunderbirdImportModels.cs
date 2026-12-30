using Tapal.Core.Domain;
using Tapal.Core.Mime;
using Tapal.Mime;
using Tapal.Platform;

namespace Tapal.Import.Thunderbird;

public sealed record ThunderbirdProfile(
    string Name,
    string Path,
    bool IsDefault,
    IReadOnlyList<string> AddressBookFiles);

public sealed record ThunderbirdImportOptions(
    string ProfileDirectory,
    string AccountDisplayName = "Thunderbird Import",
    int? MaxMessages = null,
    string? OwnershipRunFingerprint = null)
{
    public MboxImportOptions MessageOptions { get; init; } =
        MboxImportOptions.ForLocalFile(MboxImportPolicy.ThunderbirdConservativeV1);
    public ThunderbirdDiscoveryLimits DiscoveryLimits { get; init; } = ThunderbirdDiscoveryLimits.Default;
    /// <summary>Exact held roots deliberately selected from a prior discovery; the UI must obtain explicit approval.</summary>
    public IReadOnlyList<ThunderbirdExternalRootSelection> SelectedExternalRoots { get; init; } = [];
    public LocalSourceTraversalLimits AncillaryTraversalLimits { get; init; } =
        LocalSourceTraversalLimits.Default with
        {
            MaximumFiles = ThunderbirdAddressBookLimits.Default.MaximumFiles +
                ThunderbirdFilterRuleLimits.Default.MaximumFiles
        };
    public DateTimeOffset? SourceRunStartedAtUtc { get; init; }
}

public sealed record ThunderbirdImportResult(
    MailAccount Account,
    IReadOnlyList<MailFolder> Folders,
    int ImportedMessages,
    int DuplicateMessages,
    int ConflictMessages,
    int VerifiedMessages,
    int ImportedContacts,
    int ImportedFilterRules,
    int UnsupportedFilterRules,
    IReadOnlyList<string> AddressBookFiles,
    IReadOnlyList<string> FilterRuleFiles,
    IReadOnlyList<ThunderbirdFilterRule> FilterRules,
    IReadOnlyList<string> Errors)
{
    public ThunderbirdMessageCounts MessageCounts { get; init; } = ThunderbirdMessageCounts.Empty;
    public IReadOnlyList<ThunderbirdDiscoveryDiagnostic> DiscoveryDiagnostics { get; init; } = [];
    public int MissingDateImportedMessages { get; init; }
    public int AncillaryReviewCount { get; init; }
    public bool DiscoveryIsComplete { get; init; }
    /// <summary>
    /// The ancillary candidate traversal completed within its category limits.
    /// This does not certify parser completeness or configured message discovery.
    /// </summary>
    public bool AncillarySourcesComplete { get; init; }
    public IReadOnlyList<ThunderbirdFolderSourceIdentity> FolderSourceIdentities { get; init; } = [];
    /// <summary>Read-only source evidence; no imported MOVE rule uses this yet.</summary>
    public IReadOnlyList<ThunderbirdServerUriIdentity> ServerUriIdentities { get; init; } = [];
    public IReadOnlyList<ThunderbirdFilterSourceRootIdentity> FilterSourceRootIdentities { get; init; } = [];
}

public sealed record ThunderbirdParsedMessage(
    MailMessage Message,
    string RawMime,
    IReadOnlyList<ParsedMimeAttachment> Attachments);

public enum ThunderbirdFilterRuleMatchField
{
    From,
    To,
    Subject,
    Body,
    AnyText
}

public enum ThunderbirdFilterRuleActionKind
{
    MarkRead,
    Flag,
    MoveToFolder,
    ApplyLabel
}

/// <summary>Source evidence only; no automatic Thunderbird executor is selected.</summary>
public enum ThunderbirdFilterSourceScope { Unassociated, AccountEquivalentAtImport, RequiresReview }

public sealed record ThunderbirdFilterRule(
    string SourceId,
    string SourceFile,
    string Name,
    int Order,
    bool IsEnabled,
    ThunderbirdFilterRuleMatchField MatchField,
    string Pattern,
    ThunderbirdFilterRuleActionKind ActionKind,
    string? TargetName,
    string? TargetProviderPath,
    bool StopProcessing,
    string UnsupportedReason)
{
    /// <summary>Decoded source values without trimming; empty means no file version was present.</summary>
    public IReadOnlyList<string> SourceFileVersionValues { get; init; } = [];
    /// <summary>All source type values, including empty or duplicate values.</summary>
    public IReadOnlyList<string> ExecutionTypeValues { get; init; } = [];
    /// <summary>Unambiguous numeric flags only; this does not choose incoming/manual behavior.</summary>
    public uint? ExecutionTypeFlags { get; init; }
    public ThunderbirdFilterSourceRootIdentity? SourceRootIdentity { get; init; }
    /// <summary>Import-time evidence only; not a durable root restriction in the local rule evaluator.</summary>
    public ThunderbirdFilterSourceScope SourceScope { get; init; }
    public bool IsSupported => string.IsNullOrWhiteSpace(UnsupportedReason);
}

/// <summary>Acknowledged results; held remainders never estimate unseen messages.</summary>
public sealed record ThunderbirdMessageCounts(
    int CreatedMessageCount,
    int VerifiedDuplicateMessageCount,
    int HeldRecordCount,
    int HeldRemainderCount,
    int SkippedSourceFileCount,
    int WarningObservationCount,
    int PreservedLegacyCandidateCount)
{
    public static ThunderbirdMessageCounts Empty { get; } = new(0, 0, 0, 0, 0, 0, 0);
}

public sealed record ThunderbirdImportProgress(
    int ProcessedRecords,
    ThunderbirdMessageCounts Messages,
    int ImportedContacts,
    int AncillaryReviewCount,
    int MissingDateImportedMessages);

/// <summary>Stable destination and decoded source leaf; no private physical path.</summary>
public sealed record ThunderbirdFolderSourceIdentity(
    string FolderId, string DisplayName, string RelativeMailboxPath, string RootKey);

/// <summary>Exact lexical parent match only; no native filesystem identity or URI authority.</summary>
public enum ThunderbirdFilterSourceAssociationState { ExactRoot, PartialRoot, AmbiguousRoots, Unmatched, UnverifiablePath }
public sealed record ThunderbirdFilterSourceRootIdentity(
    string SourceFile, IReadOnlyList<string> RootKeys, IReadOnlyList<string> ServerKeys,
    ThunderbirdFilterSourceAssociationState State, bool DiscoveryIsComplete)
{
    public bool HasMultipleServers => ServerKeys.Count > 1;
}
