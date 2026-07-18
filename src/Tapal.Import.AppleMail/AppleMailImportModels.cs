using Tapal.Core.Domain;
using Tapal.Core.Mime;

namespace Tapal.Import.AppleMail;

public sealed record AppleMailLayout(
    string RootDirectory,
    int Version,
    string? EnvelopeIndexPath);

public sealed record AppleMailImportOptions(
    string RootDirectory,
    string AccountDisplayName = "Apple Mail Import",
    int? MaxMessages = null,
    string? OwnershipRunFingerprint = null);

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
    IReadOnlyList<string> Errors);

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
}
