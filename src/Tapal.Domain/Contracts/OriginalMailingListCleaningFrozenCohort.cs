// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Tapal.Core.Domain;
using System.Text.Json.Serialization;

namespace Tapal.Core.Contracts;

/// <summary>Recorded product DATA. None of these values is a publication,
/// account selection, current source, native or effect admission.</summary>
public enum MailCleaningCohortPhase
{
    Frozen, Reviewing, ReviewComplete, Approved, Paused, Held, Terminal, ImportedInert
}

public enum MailCleaningMemberReview
{
    Unreviewed, Eligible, Protected, Unknown, ChangedMissing
}

public enum MailCleaningCohortBatchPhase
{
    Reserved, PublicationKnown, Entered, Settling, Settled, Held, ImportedInert
}

public enum MailCleaningMemberOutcome
{
    Unentered, Excluded, LocalCommitted, ProviderQueued, NoEffect,
    EffectUnconfirmed
}

public sealed record MailCleaningCohortCounts(long Frozen, long Reviewed,
    long Eligible, long Protected, long Unknown, long ChangedMissing,
    long Unentered, long Excluded, long NoEffect, long LocalCommitted,
    long ProviderQueued, long Unconfirmed, long CleanupHeld);

public sealed record OriginalMailingListFrozenCohort(
    string Id, string OwnerAccountId, OriginalMailingListCleaningScope SourceScope,
    string SourceDatabaseEpoch, string MembershipFingerprint,
    long FolderRowCount, long UnknownListRowCount, MailCleaningCohortCounts Counts,
    long Revision, long ReviewGeneration, string? ReviewFingerprint,
    string? DestinationFolderId, string? DestinationProviderPath,
    string? DestinationDisplayName, bool UsesPublishedHeaders,
    MailCleaningCohortPhase Phase)
{
    public string? OriginalCohortId { get; init; }
    public string? OriginalDatabaseEpoch { get; init; }
    public long? OriginalRevision { get; init; }
    public MailCleaningCohortPhase? OriginalPhase { get; init; }
    public int RowActionFormat { get; init; } = 1;
    public MailSubscriptionCurrentActions CurrentActions { get; init; } = MailSubscriptionCurrentActions.Move;
    public MailSubscriptionCurrentActionCounts? CurrentActionCounts { get; init; }
    public override string ToString() => "Frozen mailing-list cohort; identities omitted.";
}

/// <summary>The immutable ordinal survives deletion/replacement of a live row.
/// Review classification is explanatory DATA, never a cached safe permission.</summary>
public sealed record OriginalMailingListFrozenMember(
    long Ordinal, string MessageId, string MessageLocalIncarnationToken,
    long ReviewGeneration, MailCleaningMemberReview Review,
    string? ReviewFingerprint, string? BatchId, MailCleaningMemberOutcome Outcome,
    string? OperationId, string? QueueOperationId, string? CommittedPlacementGeneration,
    bool PhysicalSettlementKnown, bool CleanupHeld)
{
    [JsonIgnore] public MailSubscriptionCurrentActionMemberState? CurrentActionRead { get; init; }
}

public sealed record OriginalMailingListFrozenPage(
    OriginalMailingListFrozenCohort Cohort, long FirstOrdinal,
    IReadOnlyList<OriginalMailingListFrozenMember> Members,
    IReadOnlyList<OriginalMailingListFrozenSourceObservation> CurrentRows)
{
    public long PublishedHeaderChargedCharacters { get; init; }
}

public enum MailCleaningFrozenRowDisposition
{
    Complete, ChangedMissing, CapacityHeld, Unavailable, InvalidStoredProjection
}

/// <summary>One exact frozen coordinate. This is deliberately not the legacy
/// whole-relation Complete cohort and cannot disguise a page as that result.</summary>
public sealed record OriginalMailingListFrozenSourceObservation(long Ordinal,
    MailCleaningFrozenRowDisposition Disposition, OriginalMailingListCleaningRow? Row);

public sealed record OriginalMailingListFrozenReviewedMember(long Ordinal,
    MailCleaningMemberReview Classification, OriginalMailingListCleaningReviewedRow? Review);

public sealed record OriginalMailingListFrozenPageReview(OriginalMailingListFrozenPage Page,
    bool UsesPublishedHeaders, IReadOnlyList<OriginalMailingListFrozenReviewedMember> Members)
{
    public bool RequiresSmallerPage { get; init; }
}

/// <summary>Mandatory linked-format DATA, not a token. The original configured
/// publisher must still retain its actual Save/readback and full operation.</summary>
public sealed record OriginalCleaningCohortBatchLink(
    [property: JsonRequired] string CohortId, [property: JsonRequired] string BatchId,
    [property: JsonRequired] long ParentRevision, [property: JsonRequired] long ReviewGeneration,
    [property: JsonRequired] string MembershipFingerprint, [property: JsonRequired] string ReviewFingerprint,
    [property: JsonRequired] long FirstOrdinal, [property: JsonRequired] int MemberCount,
    [property: JsonRequired] string DestinationFolderId, [property: JsonRequired] string DestinationProviderPath,
    [property: JsonRequired] bool UsesPublishedHeaders,
    [property: JsonRequired] IReadOnlyList<OriginalCleaningCohortMemberAttempt> Attempts);

public sealed record OriginalCleaningCohortMemberAttempt(
    [property: JsonRequired] long Ordinal, [property: JsonRequired] string AccountId,
    [property: JsonRequired] string MessageId, [property: JsonRequired] string MessageLocalIncarnationToken,
    [property: JsonRequired] string OperationId);

public sealed record OriginalMailingListFrozenBatch(
    OriginalCleaningCohortBatchLink Link, MailCleaningCohortBatchPhase Phase,
    string IntentFingerprint, string? ReceiptFingerprint,
    CleaningOperationBatchActiveIntent? Intent, CleaningOperationBatchRecord? Receipt,
    long Revision, bool FilePublicationKnown, bool PhysicalSettlementKnown, bool FileRetirementKnown)
{
    public MailCleaningCohortBatchPhase? OriginalPhase {get;init;}
}

public sealed record MailCleaningCohortCapacity(long UsedCohorts, long RequiredCohorts,
    long MaximumCohorts, long UsedParentBytes, long? RequiredParentBytes,
    long MaximumParentBytes, long UsedMembers, long RequiredMembers,
    long MaximumMembers, long UsedMemberBytes, long? RequiredMemberBytes,
    long MaximumMemberBytes, long UsedBatches, long RequiredBatches,
    long MaximumBatches, long UsedBatchBytes, long RequiredBatchBytes,
    long MaximumBatchBytes, long UsedIntentBytes, long RequiredIntentBytes,
    long MaximumIntentBytes, long UsedReceiptBytes, long RequiredReceiptBytes,
    long MaximumReceiptBytes, long UsedStoredBytes, long? RequiredStoredBytes,
    long MaximumStoredBytes, long? WorkingBytes, long? RequiredWorkingBytes,
    long MaximumWorkingBytes);

public enum MailCleaningCohortDisposition
{
    Complete, CapacityHeld, SourceChanged, CurrentnessHeld, Unavailable, ImportedInert
}

public sealed record MailCleaningCohortResult(MailCleaningCohortDisposition Disposition,
    OriginalMailingListFrozenCohort? Cohort, MailCleaningCohortCapacity? Capacity);

public sealed class MailCleaningCohortAcknowledgedCleanupException : IOException
{
    public MailCleaningCohortResult KnownResult { get; }
    public IReadOnlyList<Exception> CleanupFailures { get; }
    public MailCleaningCohortAcknowledgedCleanupException(MailCleaningCohortResult known,
        IReadOnlyList<Exception> failures)
        : base("The frozen Cleaning command committed but resource cleanup is held.",failures.FirstOrDefault())
    { KnownResult=known; CleanupFailures=Array.AsReadOnly(failures.ToArray()); }
}

public sealed class MailCleaningCohortBatchAcknowledgedCleanupException : IOException
{
    public OriginalMailingListFrozenBatch KnownResult { get; }
    public IReadOnlyList<Exception> CleanupFailures { get; }
    public MailCleaningCohortBatchAcknowledgedCleanupException(OriginalMailingListFrozenBatch known,IReadOnlyList<Exception> failures)
        :base("The linked Cleaning child committed but resource cleanup is held.",failures.FirstOrDefault())
    {KnownResult=known;CleanupFailures=Array.AsReadOnly(failures.ToArray());}
}

public sealed class MailCleaningCohortCommitUncertainException : IOException
{
    public string CohortId { get; }
    public MailCleaningCohortCommitUncertainException(string cohortId,Exception failure)
        : base("The original frozen Cleaning commit did not return a known result. Retain its exact identity.",failure) =>
        CohortId=cohortId;
}

/// <summary>Shape only. Data accepts solely the private active object issued
/// by its actually configured original BatchStore, not a caller-shaped ACK.</summary>
public interface IRetainedOriginalCleaningBatchPublication { }

public interface IRetainedOriginalCleaningBatchOperation : IDisposable
{
    OriginalCleaningCohortBatchLink Link { get; }
    CleaningOperationBatchActiveIntent Intent { get; }
    string IntentFingerprint { get; }
    bool FilePublicationKnown { get; }
    CleaningOperationBatchRecord? ActualReceipt { get; }
    bool FileRetirementKnown { get; }
    bool PhysicalSettlementKnown { get; }
    bool AllowsEffects { get; }
    bool HasUnsettledBookkeeping { get; }
    IReadOnlyList<OriginalCleaningCohortRowSettlement> ActualRowSettlements { get; }
}

/// <summary>Actual original row-task result DATA retained by the configured
/// private publisher. It is never accepted as a standalone public certificate.</summary>
public sealed record OriginalCleaningCohortRowSettlement(long Ordinal,string OperationId,
    MessageMoveEffectResult Effect,bool EffectIdentityHeld,bool IssuerCleanupHeld);

public enum MailCleaningCohortContinuationDisposition
{Ready,Held,NoRemaining,SourceChanged,ImportedInert,Unavailable,RecoveryAvailable}
public sealed record MailCleaningCohortContinuationObservation(
    OriginalMailingListFrozenCohort? Cohort,MailCleaningCohortContinuationDisposition Disposition,long? RemainingCount)
{
    public string? RecoveryBatchId {get;init;}
}

public interface IRetainedOriginalCleaningCohortInspection { }
public interface IRetainedOriginalCleaningCohortInspectionOperation:IDisposable
{
    OriginalMailingListFrozenCohort Parent {get;}
    IReadOnlyList<CleaningOperationBatchActiveIntent> ActualFileIntents {get;}
    IReadOnlyList<CleaningOperationBatchRecord> ActualFileHistory {get;}
}

public interface IOriginalCleaningBatchPublicationIssuer
{
    IRetainedOriginalSubscriptionCurrentActionOperation RetainOriginalSubscriptionCurrentActionBatch(
        IRetainedOriginalCleaningBatchPublication publication, object actualStore) =>
        throw new NotSupportedException("Original subscription current-action publication is unavailable.");

    IRetainedOriginalCleaningCohortInspectionOperation RetainOriginalCleaningInspection(
        IRetainedOriginalCleaningCohortInspection inspection,object actualStore);

    IRetainedOriginalCleaningBatchOperation RetainOriginalCleaningBatch(
        IRetainedOriginalCleaningBatchPublication publication, object actualStore);
}

/// <summary>Transient explicit opt-in to the original move. This adds no
/// membership/protection grant to the persisted route-only replay witness.</summary>
public sealed record OriginalMailingListFrozenMoveExpectation(
    IRetainedOriginalCleaningBatchPublication Publication, long Ordinal, string OperationId,
    OriginalMailingListCleaningExpectation CurrentOriginal);

public interface IOriginalMailingListFrozenCohortStore
{
    Task<MailCleaningCohortContinuationObservation> InspectOriginalMailingListFrozenContinuationAsync(
        IRetainedOriginalCleaningCohortInspection inspection,CancellationToken cancellationToken);
    Task<bool> HasUnfinishedOriginalCleaningFrozenOverlapAsync(
        CleaningOperationBatchActiveIntent proposed,CancellationToken cancellationToken);
    Task<IReadOnlyList<OriginalMailingListFrozenCohort>> ListOriginalMailingListFrozenCohortsAsync(
        string ownerAccountId,string? afterCohortId,int count,CancellationToken cancellationToken);
    Task<OriginalMailingListFrozenCohort?> ReadOriginalMailingListFrozenCohortAsync(
        string cohortId,CancellationToken cancellationToken);
    Task<MailCleaningCohortResult> FreezeOriginalMailingListAsync(
        OriginalMailingListCleaningScope scope, CancellationToken cancellationToken);
    Task<MailCleaningCohortResult> BeginOriginalMailingListFrozenReviewAsync(
        string cohortId, long expectedRevision, bool publishedHeaders,
        CancellationToken cancellationToken);
    Task<OriginalMailingListFrozenPage> ReadOriginalMailingListFrozenPageAsync(
        string cohortId, long expectedRevision, long firstOrdinal, int count,
        CancellationToken cancellationToken);
    Task<MailCleaningCohortResult> RecordOriginalMailingListFrozenReviewAsync(
        OriginalMailingListFrozenPageReview review,
        CancellationToken cancellationToken);
    Task<MailCleaningCohortResult> ApproveOriginalMailingListFrozenCohortAsync(
        string cohortId, long expectedRevision, long reviewGeneration,
        string reviewFingerprint, string destinationFolderId,
        string destinationProviderPath, string destinationDisplayName,
        CancellationToken cancellationToken);
    Task<OriginalMailingListFrozenBatch> ReserveOriginalMailingListFrozenBatchAsync(
        OriginalCleaningCohortBatchLink link, CleaningOperationBatchActiveIntent intent,
        CancellationToken cancellationToken);
    Task<OriginalMailingListFrozenBatch> ObserveOriginalMailingListFrozenBatchAsync(
        string cohortId, string batchId, CancellationToken cancellationToken);
    Task<OriginalMailingListFrozenBatch> AcknowledgeOriginalMailingListFrozenPublicationAsync(
        IRetainedOriginalCleaningBatchPublication publication,CancellationToken cancellationToken);
    Task<OriginalMailingListFrozenBatch> RegisterOriginalMailingListFrozenEntryAsync(
        IRetainedOriginalCleaningBatchPublication publication,long ordinal,string operationId,
        CancellationToken cancellationToken);
    Task<OriginalMailingListFrozenBatch> AcknowledgeOriginalMailingListFrozenRetirementAsync(
        IRetainedOriginalCleaningBatchPublication publication,CancellationToken cancellationToken);
    Task<MailCleaningCohortResult> ResumeOriginalMailingListFrozenCohortAsync(
        string cohortId,long expectedRevision,CancellationToken cancellationToken);
    Task<OriginalMailingListFrozenBatch> SettleOriginalMailingListFrozenEntryAsync(
        IRetainedOriginalCleaningBatchPublication publication,long ordinal,CancellationToken cancellationToken);
    Task<OriginalMailingListFrozenBatch> RetainOriginalMailingListFrozenReceiptAsync(
        IRetainedOriginalCleaningBatchPublication publication,
        CleaningOperationBatchRecord actualReceipt, CancellationToken cancellationToken);
    Task<MailCleaningCohortResult> HoldOriginalMailingListFrozenCohortAsync(string cohortId,long expectedRevision,CancellationToken cancellationToken);
    Task<MailCleaningCohortResult> CompleteOriginalMailingListFrozenCohortAsync(string cohortId,long expectedRevision,CancellationToken cancellationToken);
    Task<MailCleaningCohortResult> SetOriginalMailingListFrozenPauseAsync(
        string cohortId, long expectedRevision, bool stopRemaining,
        CancellationToken cancellationToken);
}
