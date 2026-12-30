using Tapal.Core.Domain;
using Tapal.Core.Mime;
using Tapal.Mime;
using Tapal.Platform;

namespace Tapal.Import.AppleMail;

public sealed record AppleMailLayout(
    string RootDirectory,
    int Version,
    string? EnvelopeIndexPath);

public sealed record AppleMailImportOptions(
    string RootDirectory,
    string AccountDisplayName = "Apple Mail Import",
    int? MaxMessages = null,
    string? OwnershipRunFingerprint = null)
{
    public MimeImportLimits MimeLimits { get; init; } = MimeImportLimits.LocalFileDefault;
    public LocalSourceTraversalLimits DiscoveryLimits { get; init; } = LocalSourceTraversalLimits.Default;
    /// <summary>Maximum opaque metadata bytes after the declared MIME range.</summary>
    public int MaximumEmlxTrailerBytes { get; init; } = 4 * 1024 * 1024;
}

public enum AppleMailFolderSourceKind
{
    Mailbox,
    RootMailbox,
    Unfiled
}

/// <summary>
/// Exact lexical source identity within the selected library. RelativeSourcePath
/// names the mailbox, or the parent directory for unfiled messages; it is empty
/// for the selected root itself. This does not establish native alias identity.
/// </summary>
public sealed record AppleMailFolderSourceIdentity(
    string FolderId,
    string DisplayName,
    string RelativeSourcePath,
    AppleMailFolderSourceKind Kind);

/// <summary>
/// Exact selected lexical root and the path spelling used for this discovery.
/// A V-number leaf is only a layout hint, not a Mail schema or native identity.
/// </summary>
public sealed record AppleMailLibrarySelectionObservation(
    string SelectedRootLexicalPath,
    string AccessRootLexicalPath,
    string? VersionDirectoryNameCandidate);

/// <summary>Observed only after the bounded reader admits and validates the source file.</summary>
public sealed record AppleMailRuleSourceObservation(string SourceFile, string? AdmittedSourceSha256);

public enum AppleMailMoveMappingStatus
{
    MappingUnavailable,
    Ambiguous
}

public enum AppleMailMoveTargetValueKind
{
    String,
    Boolean,
    Integer,
    Real,
    Date,
    Data,
    Array,
    Dictionary,
    Other
}

/// <summary>Literal plist type and scalar text; container values have no scalar text.</summary>
public sealed record AppleMailMoveTargetFieldObservation(
    string FieldName,
    AppleMailMoveTargetValueKind ValueKind,
    string RawPlistType,
    string? RawScalarValue);

/// <summary>No source-to-folder correspondence is established by this observation.</summary>
public sealed record AppleMailMoveTargetObservation(
    IReadOnlyList<AppleMailMoveTargetFieldObservation> Fields,
    AppleMailMoveMappingStatus MappingStatus);

public sealed record AppleMailImportResult(
    MailAccount Account,
    IReadOnlyList<MailFolder> Folders,
    int ImportedMessages,
    int DuplicateMessages,
    int ConflictMessages,
    int VerifiedMessages,
    int ImportedRules,
    int UnsupportedRules,
    IReadOnlyList<string> RuleFiles,
    IReadOnlyList<AppleMailRule> Rules,
    int ImportedSignatures,
    IReadOnlyList<string> SignatureFiles,
    IReadOnlyList<AppleMailSignature> Signatures,
    IReadOnlyList<string> Errors)
{
    public int SkippedMessages { get; init; }
    public int UnavailableMessages { get; init; }
    public int AmbiguousMessages { get; init; }
    public int PreservedLegacyCandidateCount { get; init; }
    /// <summary>Freshly created messages with an explicit epoch fallback and HasKnownDate=false.</summary>
    public int MissingDateImportedMessages { get; init; }
    /// <summary>Uncapped acknowledged source observations; null for legacy results.</summary>
    public int? ReviewObservationCount { get; init; }
    public bool SignatureSourcesComplete { get; init; } = true;
    public bool RuleSourcesComplete { get; init; } = true;
    public bool SourceDiscoveryComplete { get; init; } = true;
    public bool SourceRootMissing { get; init; }
    public int DiscoveryReviewCount { get; init; }
    public int DiscoveryLimitObservationCount { get; init; }
    public IReadOnlyList<LocalSourceDiscoveryDiagnostic> DiscoveryDiagnostics { get; init; } = [];
    public int DiscoveredMessageCount { get; init; }
    public int IntentionallyUnselectedMessageCount { get; init; }
    /// <summary>Current selected source destinations; historical folders remain in Folders.</summary>
    public IReadOnlyList<AppleMailFolderSourceIdentity> FolderSourceIdentities { get; init; } = [];
    /// <summary>Complete-walk lexical .mbox candidates, including empty directories; no native identity or rule mapping.</summary>
    public IReadOnlyList<string> CandidateMailboxDirectories { get; init; } = [];
    /// <summary>Complete-discovery selection context for rule and mailbox observations.</summary>
    public AppleMailLibrarySelectionObservation? LibrarySelection { get; init; }
    /// <summary>Rule files admitted and parsed during this import; null hashes mean reader-owned admission is unknown.</summary>
    public IReadOnlyList<AppleMailRuleSourceObservation> RuleSourceObservations { get; init; } = [];
    /// <summary>True only when every selected EMLX source has a durable complete-container observation.</summary>
    public bool CompleteEmlxSourceProvenance { get; init; }
}

public sealed record AppleMailParsedMessage(
    MailMessage Message,
    string RawMime,
    string SourcePath,
    IReadOnlyList<ParsedMimeAttachment> Attachments);

public sealed record AppleMailSignature(
    string SourceId,
    string SourceFile,
    string Name,
    string SignatureHtml);

public enum AppleMailRuleMatchField
{
    From,
    To,
    Subject,
    Body,
    AnyText
}

public enum AppleMailRuleActionKind
{
    MarkRead,
    Flag,
    MoveToFolder
}

public sealed record AppleMailRule(
    string SourceId,
    string SourceFile,
    string Name,
    int Order,
    bool IsEnabled,
    AppleMailRuleMatchField MatchField,
    string Pattern,
    AppleMailRuleActionKind ActionKind,
    string? TargetName,
    string? TargetProviderPath,
    bool StopProcessing,
    string UnsupportedReason)
{
    public bool IsSupported => string.IsNullOrWhiteSpace(UnsupportedReason);
    /// <summary>Raw typed MOVE fields for review only; never a resolved folder identity.</summary>
    public IReadOnlyList<AppleMailMoveTargetObservation> MoveTargetObservations { get; init; } = [];
}
