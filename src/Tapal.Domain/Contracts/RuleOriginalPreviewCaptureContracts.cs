using Tapal.Core.Domain;
using System.Text.Json.Serialization;

namespace Tapal.Core.Contracts;

// These snapshots deliberately admit unverified/missing lifetime and provider
// values as historical data. They never become RuleApplyMessagePlan or issuers.
public enum RuleOriginalPreviewCaptureDisposition { NoAction = 0, HeldWholePreview = 1 }

public sealed record RuleOriginalPreviewSummary(
    string? Id, string? AccountId, string? FolderId, string? From,
    IReadOnlyList<string?>? To, IReadOnlyList<string?>? Cc,
    string? Subject, string? BodyPreview, DateTimeOffset Date,
    bool IsRead, bool IsFlagged, bool HasAttachments, string? ThreadId,
    string? ProviderMessageId, bool HasKnownDate, string? LocalIncarnationToken);

// ActionKind and TargetFolderKind preserve the caller's preview integers,
// including an unsupported value, without mapping it into an effect proposal.
public sealed record RuleOriginalPreviewAction(
    string? RuleId, string? RuleName, int RuleOrder, int ActionKind,
    string? TargetId, string? TargetName, string? TargetProviderPath,
    int? TargetFolderKind, bool HasConflict, string? ConflictReason,
    string? PreviewMessageId, string? PreviewAccountId, string? PreviewSubject, string? PreviewSummary);

public sealed record RuleOriginalPreviewSource(
    int OriginalOrdinal, RuleOriginalPreviewSummary Summary,
    int AccountMatchCount, bool IsLocalArchive, string? ProviderName,
    string? AccountIncarnationId, MailProviderKind? ProviderKind,
    MailFolder? UniquelyObservedSourceFolder,
    IReadOnlyList<RuleOriginalPreviewAction> PreviewActions, string? HeldReason);

/// <summary>The complete admitted projection of the document retained by its actual issuer, as historical data.</summary>
public sealed record RuleOriginalPreviewDocumentRule(
    string Id, string Name, int Order, bool IsEnabled, int MatchField, string Pattern,
    int ActionKind, string? TargetId, string? TargetName, string? TargetProviderPath,
    string? TargetAccountId, bool StopProcessing, string? MatchAccountId,
    IReadOnlyList<string>? MatchFolderIds, string? ThunderbirdImportRunFingerprint,
    string? ThunderbirdImportCreationToken, bool ThunderbirdImportCustody)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public MailFutureListRoutingScope? FutureListRoutingScope { get; init; }
}

// A held imported definition has no manufactured message/group identity.
public sealed record RuleOriginalPreviewHeldRule(
    string? RuleId, int RuleOrder, string? MatchAccountId,
    string? ThunderbirdRunFingerprint, string Reason);

/// <summary>
/// Finite version-2 complete capture. Bytes are private immutable data, not a
/// command, no-call receipt, profile enrollment or permission to retry Apply.
/// Original order and duplicate/unsafe sources are retained as supplied.
/// </summary>
public sealed class RuleOriginalEncodedPreviewCapture
{
    private readonly byte[] bytes;
    internal RuleOriginalPreviewCaptureWire Wire { get; }
    internal RuleOriginalEncodedPreviewCapture(RuleOriginalPreviewCaptureWire wire, byte[] ownedBytes)
    {
        Wire = wire; bytes = ownedBytes; Bytes = Array.AsReadOnly(bytes);
        Sha256 = RuleOriginalExecutionCodec.Hash(bytes);
        Sources = wire.Sources; HeldRules = wire.HeldRules;
        ActionCount = Sources.Sum(source => source.PreviewActions.Count);
    }
    public const int FormatVersion = 2;
    public const int FutureDefinitionsFormatVersion = 5;
    public int ActualFormatVersion => Wire.FormatVersion;
    public string DocumentGeneration => Wire.DocumentGeneration;
    public string DocumentFingerprint => Wire.DocumentFingerprint;
    public RuleOriginalPreviewCaptureDisposition Disposition => Wire.Disposition;
    public string WholeReason => Wire.WholeReason;
    public IReadOnlyList<RuleOriginalPreviewDocumentRule> SavedRules => Wire.SavedRules;
    public IReadOnlyList<RuleOriginalPreviewSource> Sources { get; }
    public IReadOnlyList<RuleOriginalPreviewHeldRule> HeldRules { get; }
    public int GroupCount => Sources.Count;
    public int ActionCount { get; }
    public IReadOnlyList<byte> Bytes { get; }
    public string Sha256 { get; }
    public byte[] CopyBytes() => (byte[])bytes.Clone();
}

public sealed record RuleOriginalPreviewCaptureRequest(
    string ExecutionId, string ProfileFingerprint, string RequestFingerprint,
    string ExpectedDatabaseEpoch, long MinimumJournalHeadRevision,
    RuleOriginalEncodedPreviewCapture Capture);

/// <summary>
/// Actual committed capture-only history. The separate Data producer never
/// invokes local/queue/Undo actions. Parsed data with the same shape is not this
/// producer's retained result and never supplies replay or no-effect authority.
/// </summary>
public sealed record RuleOriginalPreviewCaptureResult(
    string ExecutionId, string DatabaseEpoch, long JournalHeadRevision,
    string RequestFingerprint, string CaptureSha256,
    RuleOriginalPreviewCaptureDisposition Disposition,
    RuleOriginalEncodedPreviewCapture Capture);

public sealed class RuleOriginalPreviewCaptureKnownException(
    RuleOriginalPreviewCaptureResult actualKnownResult, Exception firstFailure)
    : Exception("The original capture is known; later publication or retirement requires review.", firstFailure)
{
    public RuleOriginalPreviewCaptureResult Result { get; } = actualKnownResult;
}
