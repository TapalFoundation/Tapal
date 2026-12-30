using Tapal.Core.Domain;

namespace Tapal.Core.Contracts;

/// <summary>A live, issuer-bound rules-file admission, not a detached hash or permission flag.</summary>
public interface IRetainedMailRuleDocumentAdmission : IAsyncDisposable { }

public enum RuleApplyActionKind { MarkRead, Flag, MoveToFolder, ApplyLabel }

/// <summary>One safe preview action from the complete ordered rules document.</summary>
public sealed record RuleApplyActionProposal(
    string RuleId,
    string RuleName,
    int RuleOrder,
    RuleApplyActionKind Kind,
    string? TargetId,
    string? TargetName,
    string? TargetProviderPath,
    WellKnownFolder? TargetFolderKind);

/// <summary>
/// One message's original preview state and all its safe actions, in rule order.
/// The store compares this whole plan with its own issuer-bound fresh evaluation.
/// </summary>
public sealed record RuleApplyMessagePlan(
    MailMessageSummary ExpectedMessage,
    MailFolder ExpectedSourceFolder,
    MailProviderKind ExpectedProviderKind,
    IReadOnlyList<RuleApplyActionProposal> Actions,
    QueueCreationIdentity? CreationIdentity = null);

public enum RuleApplyDisposition { Applied, Stale, Conflict, Held }

/// <summary>Only an acknowledged transaction returns these queue and Undo facts.</summary>
public sealed record RuleApplyActionReceipt(
    string RuleId,
    RuleApplyActionKind Kind,
    string? OperationId,
    MessageOperationKind? OperationKind,
    string? PreviousFolderId)
{
    // Only the new whole-execution producer populates these exact 0094
    // placement facts for an acknowledged folder-changing action. Legacy
    // receipts remain nullable and grant no typed Undo authority.
    public string? PreviousPlacementGeneration { get; init; }
    public string? CommittedPlacementGeneration { get; init; }
}

public sealed record RuleApplyResult(
    RuleApplyDisposition Disposition,
    IReadOnlyList<RuleApplyActionReceipt> Receipts);

/// <summary>
/// One complete caller-created original Apply. The ID and every plan must be
/// captured before the first local or queued effect. A database observation
/// of this ID never grants permission to repeat an unresolved execution.
/// This dormant store boundary accepts one original account lifetime only;
/// a future caller must prove its complete preview cohort and handle a
/// multi-account or all-excluded preview before invoking it.
/// </summary>
public sealed record RuleOriginalApplyRequest(
    string ExecutionId,
    string ProfileFingerprint,
    string RequestFingerprint,
    string ExpectedDocumentGeneration,
    string ExpectedDocumentFingerprint,
    string ExpectedAccountIncarnationId,
    string ExpectedRosterSha256,
    string ExpectedDatabaseEpoch,
    long MinimumJournalHeadRevision,
    IReadOnlyList<RuleApplyMessagePlan> Plans)
{
    // The private roster serialization and stable queue IDs are versioned
    // together. A future caller needs a reviewed canonical codec before this
    // source-only store API can be activated from the UI.
    public const int RosterFormatVersion = 1;
    // Data only. The old public Apply entry refuses a nonnull future origin;
    // only the genuine future-purpose store path may invoke its shared core.
    public RuleOriginalFutureOrigin? FutureOrigin { get; init; }

    // A caller must include every excluded original preview group here. Any
    // such group holds the whole request before local or queued effects; a
    // successful eligible prefix is never represented as the whole Apply.
    public IReadOnlyList<RuleOriginalApplyHeldSource> HeldSources { get; init; } =
        Array.Empty<RuleOriginalApplyHeldSource>();

    // The UI producer must freeze its complete original preview count before
    // the first effect. The store checks this supplied cardinality, while a
    // later source owner must establish that it came from the actual preview.
    public int CompletePreviewGroupCount { get; init; }
}

public sealed record RuleOriginalApplyHeldSource(
    string AccountId, string MessageId, string Reason);

public enum RuleOriginalApplyDisposition
{
    AcknowledgedLocal,
    HeldAfterReservation
}

public sealed record RuleOriginalApplyGroupReceipt(
    string AccountId,
    string MessageId,
    IReadOnlyList<RuleApplyActionReceipt> Actions)
{
    public string? MessageLocalIncarnationToken { get; init; }
    public string? AccountIncarnationId { get; init; }
    // Action4 only: actual same-transaction source AFTER local queue projection.
    // Never reconstruct a current parser observation from this historical hash.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? FuturePostQueueContentWitness { get; init; }
}

/// <summary>
/// Local SQLite commit truth for the complete admitted roster. Provider
/// delivery, physical durability, profile restoration and current UI remain
/// separate observations.
/// </summary>
public sealed record RuleOriginalApplyResult(
    string ExecutionId,
    string DatabaseEpoch,
    long JournalHeadRevision,
    string RosterSha256,
    RuleOriginalApplyDisposition Disposition,
    IReadOnlyList<RuleOriginalApplyGroupReceipt> Groups)
{
    public string? HeldReason { get; init; }
    public IReadOnlyList<RuleOriginalApplyHeldSource> HeldSources { get; init; } =
        Array.Empty<RuleOriginalApplyHeldSource>();
}

/// <summary>
/// The complete local transaction returned its acknowledged receipt before
/// subsequent resource cleanup failed. Review the original execution ID;
/// cleanup failure cannot reclassify its known commit as absent.
/// </summary>
public sealed class RuleOriginalApplyAcknowledgedException : Exception
{
    public RuleOriginalApplyAcknowledgedException(
        RuleOriginalApplyResult result, Exception cleanupFailure)
        : base("The original Rules execution committed; cleanup needs review.", cleanupFailure)
    {
        if (result.Disposition != RuleOriginalApplyDisposition.AcknowledgedLocal)
            throw new ArgumentException("Only a committed execution is acknowledged.", nameof(result));
        Result = result with { Groups = Array.AsReadOnly(result.Groups.ToArray()) };
    }

    public RuleOriginalApplyResult Result { get; }
}

/// <summary>
/// The complete roster was retained as held without a local/queue batch
/// commit, then local cleanup failed. The original execution ID still needs
/// read-only reconciliation; this result grants no retry.
/// </summary>
public sealed class RuleOriginalApplyHeldException : Exception
{
    public RuleOriginalApplyHeldException(
        RuleOriginalApplyResult result, Exception cleanupFailure)
        : base("The original Rules execution was held; cleanup needs review.", cleanupFailure)
    {
        if (result.Disposition != RuleOriginalApplyDisposition.HeldAfterReservation)
            throw new ArgumentException("Only a held execution has this result.", nameof(result));
        Result = result;
    }

    public RuleOriginalApplyResult Result { get; }
}

/// <summary>
/// The original rule transaction acknowledged its Applied result, then local
/// cleanup failed. This retained historical receipt does not authorize a retry
/// or prove provider delivery or current mailbox presentation.
/// </summary>
public sealed class RuleApplyAcknowledgedException : Exception
{
    public RuleApplyAcknowledgedException(RuleApplyResult result, Exception cleanupFailure)
        : base("The original rule effect was acknowledged; local cleanup requires review.", cleanupFailure)
    {
        ArgumentNullException.ThrowIfNull(result);
        ArgumentNullException.ThrowIfNull(cleanupFailure);
        ArgumentNullException.ThrowIfNull(result.Receipts);
        if (result.Disposition != RuleApplyDisposition.Applied)
            throw new ArgumentException("Only an acknowledged Applied rule result is retained.", nameof(result));
        Result = result with { Receipts = Array.AsReadOnly(result.Receipts.ToArray()) };
    }

    public RuleApplyResult Result { get; }
    public Exception CleanupFailure => InnerException!;
}
