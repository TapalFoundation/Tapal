// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Text.Json.Serialization;
using Tapal.Core.Domain;

namespace Tapal.Core.Contracts;

/// <summary>Immutable command DATA. The original publisher, account and store
/// still supply live admission. None is meaningful only in the future-only UI.</summary>
public sealed record MailSubscriptionCurrentActionBatchLink(
    [property: JsonRequired] string CohortId,
    [property: JsonRequired] string BatchId,
    [property: JsonRequired] long ParentRevision,
    [property: JsonRequired] long ReviewGeneration,
    [property: JsonRequired] string MembershipFingerprint,
    [property: JsonRequired] string ReviewFingerprint,
    [property: JsonRequired] long FirstOrdinal,
    [property: JsonRequired] int MemberCount,
    [property: JsonRequired] MailSubscriptionCurrentActions Actions,
    [property: JsonRequired] bool UsesPublishedHeaders,
    [property: JsonRequired] string? DestinationFolderId,
    [property: JsonRequired] string? DestinationProviderPath,
    [property: JsonRequired] string? DestinationDisplayName);

/// <summary>The original clicked-source contract is reused. Its boolean is
/// an observed precondition, not permission to synthesize a post-read source.</summary>
public sealed record MailSubscriptionReadActionIntent(
    [property: JsonRequired] string OperationId,
    [property: JsonRequired] MessageStateEffectRequest Request,
    [property: JsonRequired] string SourcePlacementGeneration,
    [property: JsonRequired] QueueCreationIdentity? SelectedQueueWriterIdentity)
{
    public override string ToString() => "Original Read intent; identities omitted.";
}

public sealed record MailSubscriptionCurrentActionRowIntent(
    [property: JsonRequired] long Ordinal,
    [property: JsonRequired] string AccountId,
    [property: JsonRequired] string MessageId,
    [property: JsonRequired] string MessageLocalIncarnationToken,
    [property: JsonRequired] string ReviewFingerprint,
    [property: JsonRequired] MailSubscriptionReadActionIntent? Read,
    [property: JsonRequired] string? MoveOperationId,
    [property: JsonRequired] CleaningOperationBatchIntentItem? Move);

/// <summary>The sole operational row-action value of a new-format intent.
/// Its legacy Items/CohortLink fields must be empty/null, never mirrors.</summary>
public sealed record MailSubscriptionCurrentActionPlan(
    [property: JsonRequired] MailSubscriptionCurrentActionBatchLink Link,
    [property: JsonRequired] OriginalMailingListCleaningScope Scope,
    [property: JsonRequired] string SourceDatabaseEpoch,
    [property: JsonRequired] IReadOnlyList<MailSubscriptionCurrentActionRowIntent> Rows)
{
    public override string ToString() => "Subscription current-action plan; source identities omitted.";
}

public enum MailSubscriptionReadLocalOutcome
{ NotRequested, Unentered, Excluded, AlreadyRead, Committed, NoEffect, Unconfirmed }

public enum MailSubscriptionReadProviderObservation
{ NotQueued, Pending, Acknowledged, PresentRead, Held, Unconfirmed }

public enum MailSubscriptionCurrentActionLeg { Read, Move }

/// <summary>Live retained state-specific witness. It is neither a Move route
/// nor a portable provider grant. Actual original queue/claim ownership is required.</summary>
public sealed record MailSubscriptionReadReplayWitness(
    [property: JsonRequired] int Version,
    [property: JsonRequired] string QueueOperationId,
    [property: JsonRequired] DateTimeOffset CreatedAtUtc,
    [property: JsonRequired] string PayloadSha256,
    [property: JsonRequired] QueueCreationIdentity Writer,
    [property: JsonRequired] ExplicitMessageStateSource Source,
    [property: JsonRequired] string SourceFolderId,
    [property: JsonRequired] RemoteMessageLocation SourceLocation,
    [property: JsonRequired] string SourcePlacementGeneration,
    [property: JsonRequired] string ReviewFingerprint)
{
    public override string ToString() => "Original subscription Read witness; provider identities omitted.";
}

public sealed record MailSubscriptionReadActionReceipt(
    [property: JsonRequired] string OperationId,
    [property: JsonRequired] MailSubscriptionReadLocalOutcome LocalOutcome,
    [property: JsonRequired] bool? ActualBeforeIsRead,
    [property: JsonRequired] string? QueueOperationId,
    [property: JsonRequired] MailSubscriptionReadReplayWitness? OriginalWitness,
    [property: JsonRequired] bool PhysicalSettlementKnown,
    [property: JsonRequired] bool CleanupHeld,
    [property: JsonRequired] MailSubscriptionReadProviderObservation ProviderObservation,
    [property: JsonRequired] RemoteMessageLocation? ProviderSourceLocation,
    [property: JsonRequired] bool ProviderTerminalKnown,
    [property: JsonRequired] bool ProviderRetirementKnown,
    [property: JsonRequired] bool ProviderCleanupHeld)
{
    public override string ToString() => "Original Read result; identities omitted.";
}

public sealed record MailSubscriptionCurrentActionRowReceipt(
    [property: JsonRequired] long Ordinal,
    [property: JsonRequired] string AccountId,
    [property: JsonRequired] string MessageId,
    [property: JsonRequired] MailSubscriptionReadActionReceipt? Read,
    [property: JsonRequired] CleaningOperationBatchItem? Move);

/// <summary>Per-row and per-leg outcomes are separate from the legacy item
/// counters. Full live witnesses are stripped by the original portable policy.</summary>
public sealed record MailSubscriptionCurrentActionBatchReceipt(
    [property: JsonRequired] MailSubscriptionCurrentActionBatchLink Link,
    [property: JsonRequired] IReadOnlyList<MailSubscriptionCurrentActionRowReceipt> Rows)
{
    public override string ToString() => "Subscription current-action results; identities omitted.";
}

/// <summary>All-null legacy SQL columns mean an independent queue row. A
/// complete value must be matched to the actual same-store parent/member/child;
/// public construction and a version number confer no queue admission.</summary>
public sealed record MailSubscriptionCurrentActionQueueOrigin(
    [property: JsonRequired] int RowActionFormat,
    [property: JsonRequired] string CohortId,
    [property: JsonRequired] string BatchId,
    [property: JsonRequired] long MemberOrdinal,
    [property: JsonRequired] MailSubscriptionCurrentActions Actions,
    [property: JsonRequired] MailSubscriptionCurrentActionLeg Leg,
    [property: JsonRequired] string? ReadOperationId,
    [property: JsonRequired] string? MoveOperationId,
    [property: JsonRequired] string? RequiredReadOperationId)
{
    public override string ToString() => "Original subscription queue origin; identities omitted.";
}

/// <summary>Nonpersisted Read-plan operands observed in the SAME original
/// source snapshot. The request keeps UIDVALIDITY-null; the actual transaction
/// alone may bind its confirmed IMAP epoch. Not permission or a Move receipt.</summary>
public sealed record MailSubscriptionReadSourceObservation(string SourcePlacementGeneration,RemoteMessageLocation RequestedSourceLocation)
{
    public override string ToString()=>"Original Read source observation; route omitted.";
}

/// <summary>Bounded primitive cells read from the SAME original member
/// snapshot. This is not a live receipt/witness, provider proof or permission.</summary>
public sealed record MailSubscriptionCurrentActionMemberState(
    string? ReadOperationId,MailSubscriptionReadLocalOutcome ReadLocalOutcome,bool? ReadBeforeIsRead,
    string? ReadSourcePlacementGeneration,string? ReadQueueOperationId,
    bool ReadPhysicalSettlementKnown,bool ReadCleanupHeld,
    MailSubscriptionReadProviderObservation ReadProviderObservation,
    bool ReadProviderTerminalKnown,bool ReadProviderRetirementKnown,bool ReadProviderCleanupHeld,
    string? ReadProviderFolderPath,string? ReadProviderMessageId,uint? ReadProviderUidValidity)
{
    public override string ToString()=>"Recorded original Read cells; identities omitted.";
}

/// <summary>One transient request through the original transaction. Local
/// accounts have no supplied queued operations or fabricated selected issuer.</summary>
public sealed record MailSubscriptionCurrentActionEffectRequest(
    IRetainedOriginalCleaningBatchPublication Publication,
    long Ordinal,
    OriginalMailingListCleaningExpectation CurrentOriginal,
    QueuedMailOperation? ReadOperation,
    QueuedMailOperation? MoveOperation);

public sealed record MailSubscriptionCurrentActionEffectResult(
    long Ordinal,
    MessageStateEffectResult? Read,
    bool ReadAlreadySatisfied,
    bool? ActualBeforeIsRead,
    MessageMoveEffectResult? Move)
{
    public Exception? Failure { get; init; }
}

public sealed record OriginalMailingListFrozenActionBatch(
    MailSubscriptionCurrentActionBatchLink Link,
    MailCleaningCohortBatchPhase Phase,
    string IntentFingerprint,
    string? ReceiptFingerprint,
    CleaningOperationBatchActiveIntent Intent,
    CleaningOperationBatchRecord? Receipt,
    long Revision,
    bool FilePublicationKnown,
    bool PhysicalSettlementKnown,
    bool FileRetirementKnown);

public sealed record MailSubscriptionCurrentActionCounts(
    long RequestedRead, long ReadUnentered, long ReadAlreadyLocal, long ReadLocalCommitted,
    long ReadNoEffect, long ReadUnconfirmed, long ReadCleanupHeld, long ReadProviderQueued,
    long ReadProviderAcknowledged, long ReadProviderHeld,
    long RequestedMove, long MoveUnentered, long MoveLocalCommitted, long MoveProviderQueued,
    long MoveNoEffect, long MoveUnconfirmed, long MoveCleanupHeld);

public sealed record MailSubscriptionCurrentActionContinuationObservation(
    OriginalMailingListFrozenCohort? Cohort,
    MailCleaningCohortContinuationDisposition Disposition,
    long? RemainingRows,
    MailSubscriptionCurrentActionCounts? Counts)
{
    public string? RecoveryBatchId { get; init; }
}

/// <summary>Retained only by the configured original publisher after the
/// actual row Task and issuer cleanup. A caller-shaped value is no ACK.</summary>
public sealed record MailSubscriptionCurrentActionRowSettlement(
    long Ordinal, MailSubscriptionCurrentActionEffectResult Effect,
    bool EffectIdentityHeld, bool IssuerCleanupHeld);

public interface IRetainedOriginalSubscriptionCurrentActionOperation : IDisposable
{
    MailSubscriptionCurrentActionPlan Plan { get; }
    CleaningOperationBatchActiveIntent Intent { get; }
    string IntentFingerprint { get; }
    bool FilePublicationKnown { get; }
    bool AllowsEffects { get; }
    CleaningOperationBatchRecord? ActualReceipt { get; }
    bool FileRetirementKnown { get; }
    bool PhysicalSettlementKnown { get; }
    bool HasUnsettledBookkeeping { get; }
    IReadOnlyList<MailSubscriptionCurrentActionRowSettlement> ActualRowSettlements { get; }
}

/// <summary>Additional used operations on the SAME original store. Current121
/// methods remain Move-only. No supplied phase or observation enables effects.</summary>
public interface IOriginalMailSubscriptionCurrentActionsStore
{
    Task<MailSubscriptionCurrentActionContinuationObservation> InspectOriginalMailingListCurrentActionContinuationAsync(
        IRetainedOriginalCleaningCohortInspection inspection, CancellationToken cancellationToken);
    Task<MailCleaningCohortResult> FreezeOriginalMailingListCurrentActionsAsync(
        OriginalMailingListCleaningScope scope, MailSubscriptionCurrentActions actions,
        CancellationToken cancellationToken);
    Task<MailCleaningCohortResult> ApproveOriginalMailingListCurrentActionsAsync(
        string cohortId, long expectedRevision, long reviewGeneration, string reviewFingerprint,
        string? destinationFolderId, string? destinationProviderPath, string? destinationDisplayName,
        CancellationToken cancellationToken);
    Task<OriginalMailingListFrozenActionBatch> ReserveOriginalMailingListCurrentActionBatchAsync(
        CleaningOperationBatchActiveIntent intent, CancellationToken cancellationToken);
    Task<OriginalMailingListFrozenActionBatch> ReadOriginalMailingListCurrentActionBatchAsync(
        string cohortId, string batchId, CancellationToken cancellationToken);
    /// <summary>One original read snapshot of a complete recorded child and
    /// its typed descriptive sync observations. No control/FullClose permission.</summary>
    Task<MailSubscriptionRecordedBatchSnapshot> ReadOriginalMailingListCurrentActionRecordedSnapshotAsync(
        string cohortId, string batchId, CancellationToken cancellationToken) =>
        Task.FromException<MailSubscriptionRecordedBatchSnapshot>(new NotSupportedException(
            "The original recorded mail-action observation is unavailable."));
    Task<OriginalMailingListFrozenActionBatch> AcknowledgeOriginalMailingListCurrentActionPublicationAsync(
        IRetainedOriginalCleaningBatchPublication publication, CancellationToken cancellationToken);
    Task<OriginalMailingListFrozenActionBatch> RegisterOriginalMailingListCurrentActionEntryAsync(
        IRetainedOriginalCleaningBatchPublication publication, long ordinal, CancellationToken cancellationToken);
    Task<OriginalMailingListFrozenActionBatch> SettleOriginalMailingListCurrentActionEntryAsync(
        IRetainedOriginalCleaningBatchPublication publication, long ordinal, CancellationToken cancellationToken);
    Task<OriginalMailingListFrozenActionBatch> RetainOriginalMailingListCurrentActionReceiptAsync(
        IRetainedOriginalCleaningBatchPublication publication, CleaningOperationBatchRecord receipt,
        CancellationToken cancellationToken);
    Task<OriginalMailingListFrozenActionBatch> AcknowledgeOriginalMailingListCurrentActionRetirementAsync(
        IRetainedOriginalCleaningBatchPublication publication, CancellationToken cancellationToken);
    Task<MailCleaningCohortResult> ResumeOriginalMailingListCurrentActionsAsync(
        string cohortId, long expectedRevision, CancellationToken cancellationToken);
    Task<MailCleaningCohortResult> CompleteOriginalMailingListCurrentActionsAsync(
        string cohortId, long expectedRevision, CancellationToken cancellationToken);
}

/// <summary>Known original Data commit retained before its physical cleanup.
/// Only the actual configured store Task is consumed; this value is no grant.</summary>
public sealed class MailSubscriptionCurrentActionBatchAcknowledgedCleanupException : IOException
{
    public OriginalMailingListFrozenActionBatch KnownBatch { get; }
    public IReadOnlyList<Exception> CleanupFailures { get; }
    public MailSubscriptionCurrentActionBatchAcknowledgedCleanupException(OriginalMailingListFrozenActionBatch knownBatch,
        IReadOnlyList<Exception> cleanupFailures)
        : base("The original subscription record committed; cleanup needs review.",cleanupFailures.FirstOrDefault())
    { KnownBatch=knownBatch;CleanupFailures=cleanupFailures; }
}

/// <summary>Actual original attempted Commit did not return known. Fingerprints
/// identify the prepared request, never a successful publication or no effect.</summary>
public sealed class MailSubscriptionCurrentActionBatchCommitUncertainException : IOException
{
    public string CohortId { get; }
    public string BatchId { get; }
    public string? IntentFingerprint { get; }
    public string? ReceiptFingerprint { get; }
    public MailSubscriptionCurrentActionBatchCommitUncertainException(string cohortId,string batchId,
        string? intentFingerprint,string? receiptFingerprint,Exception failure)
        : base("The original subscription record commit is unconfirmed. Preserve its exact identity.",failure)
    {CohortId=cohortId;BatchId=batchId;IntentFingerprint=intentFingerprint;ReceiptFingerprint=receiptFingerprint;}
}

/// <summary>Transient original replay-control DATA. The exact child roots,
/// epoch, ordinal and separate typed leg witnesses are rechecked by the SAME
/// native owner. Public construction supplies no status-change permission.
/// Missing witness is not proof that a queued operation never existed.</summary>
public sealed record MailSubscriptionReplayControlSource(
    MailSubscriptionCurrentActionBatchLink Link,
    long Ordinal,
    string SourceDatabaseEpoch,
    MailSubscriptionReadReplayWitness? ReadWitness,
    OriginalCleaningReplayWitness? MoveWitness)
{
    public override string ToString() => "Original subscription sync-control source; identities omitted.";
}

/// <summary>Changes only remaining eligible queued sync for one original
/// message. It never changes the already-known local or provider mail result.</summary>
public sealed record MailSubscriptionReplayTransitionRequest(
    MailSubscriptionReplayControlSource Source,
    OriginalCleaningReplayTransition Transition);

/// <summary>Queue-control outcomes, not mail-effect outcomes. Terminal means
/// an exact terminal QUEUE status, never positive provider delivery/read or
/// physical FullClose. NotQueued requires the actual stored no-queue shape;
/// a missing expected original is Held or Unconfirmed.</summary>
public enum MailSubscriptionReplayControlOutcome
{ Changed, Terminal, NotQueued, Processing, Held, Unchanged, Unconfirmed }

public sealed record MailSubscriptionReplayLegTransitionResult(
    MailSubscriptionCurrentActionLeg Leg,
    string? OriginalQueueOperationId,
    MailSubscriptionReplayControlOutcome Outcome,
    string? ObservedQueueStatus,
    bool CleanupHeld,
    string? ReviewDetail);

/// <summary>Both actual selected leg results share one original native
/// transaction/commit. A partial or unknown control never means all mail stopped.</summary>
public sealed record MailSubscriptionReplayRowTransitionResult(
    long Ordinal,
    string MessageId,
    OriginalCleaningReplayTransition Transition,
    MailSubscriptionReplayLegTransitionResult? Read,
    MailSubscriptionReplayLegTransitionResult? Move)
{
    public bool CleanupHeld { get; init; }
    public override string ToString() => "Original subscription sync-control result; identities omitted.";
}

/// <summary>Exact metadata observation only. HasQueuedOperation=false is a
/// native same-member fact only when ExactOriginalMatched=true; null/missing
/// operation is never a successful provider result or transition grant.</summary>
public sealed record MailSubscriptionReplayLegSummary(
    MailSubscriptionCurrentActionLeg Leg,
    string? OriginalQueueOperationId,
    bool ExactOriginalMatched,
    bool HasQueuedOperation,
    QueuedMailOperationSummary? Operation);

public sealed record MailSubscriptionReplayRowSummary(
    long Ordinal,
    string MessageId,
    MailSubscriptionReplayLegSummary? Read,
    MailSubscriptionReplayLegSummary? Move);

/// <summary>Transient read-purpose DATA only; never persisted or actionable.</summary>
public enum MailSubscriptionRecordedObservationPurpose { RecordedResults }

public enum MailSubscriptionRecordedQueueObservation
{
    ExactQueued,
    KnownNotQueued,
    // A genuinely stored negative is known, while queue presence/result is
    // not positively established. This is NOT NoEffect or NotQueued.
    KnownNegativeQueueUnknown,
    Unavailable
}

public sealed record MailSubscriptionRecordedLegObservation(
    MailSubscriptionCurrentActionLeg Leg,
    string? OriginalQueueOperationId,
    MailSubscriptionRecordedQueueObservation QueueObservation,
    bool KnownNegative,
    QueuedMailOperationSummary? Operation)
{
    public override string ToString() => "Recorded sync observation; source identities omitted.";
}

public sealed record MailSubscriptionRecordedRowObservation(
    long Ordinal,
    string MessageId,
    bool SourceSnapshotMatched,
    MailSubscriptionRecordedLegObservation? Read,
    MailSubscriptionRecordedLegObservation? Move)
{
    public override string ToString() => "Recorded row observation; source identities omitted.";
}

/// <summary>Returned only after the original readonly native snapshot and its
/// own resource retirement. It does not certify an earlier effect/provider
/// full Close; a caller-shaped value grants no effect, replay or notification.</summary>
public sealed record MailSubscriptionRecordedBatchSnapshot(
    OriginalMailingListFrozenActionBatch Child,
    string ObservedDatabaseEpoch,
    bool CompleteRecordedSet,
    IReadOnlyList<MailSubscriptionRecordedRowObservation> Rows)
{
    public MailSubscriptionRecordedObservationPurpose Purpose =>
        MailSubscriptionRecordedObservationPurpose.RecordedResults;
    public bool RecordingSettlementHeld => Child.Phase!=MailCleaningCohortBatchPhase.Settled ||
        !Child.FileRetirementKnown || !Child.PhysicalSettlementKnown;
    public override string ToString() => "Recorded mail-action observation; identities omitted.";
}
