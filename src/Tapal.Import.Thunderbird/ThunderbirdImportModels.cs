using Tapal.Core.Domain;
using Tapal.Core.Mime;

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
    string? OwnershipRunFingerprint = null);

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
    IReadOnlyList<string> Errors);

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
    public bool IsSupported => string.IsNullOrWhiteSpace(UnsupportedReason);
}
