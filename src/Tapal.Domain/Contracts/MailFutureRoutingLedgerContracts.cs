// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Tapal.Core.Domain;

namespace Tapal.Core.Contracts;

/// <summary>One immutable future-list definition value. It grants no activation, writer or provider authority.</summary>
public sealed record MailFutureListRoutingScope(
    [property: System.Text.Json.Serialization.JsonRequired] string AccountId,
    [property: System.Text.Json.Serialization.JsonRequired] string AccountIncarnationId,
    [property: System.Text.Json.Serialization.JsonRequired] string ObservedListId,
    [property: System.Text.Json.Serialization.JsonRequired] string SourceFolderId,
    [property: System.Text.Json.Serialization.JsonRequired] string SourceFolderProviderPath,
    [property: System.Text.Json.Serialization.JsonRequired] string DestinationFolderId,
    [property: System.Text.Json.Serialization.JsonRequired] string DestinationFolderProviderPath)
{
    public override string ToString() => "Future-list scope; private source details omitted.";
}

public enum MailFutureRoutingPhase { Prepared = 0, Active = 1, Held = 2, Revoked = 3, ImportedInert = 4 }
public enum MailFutureRoutingWorkState
{ PendingProof = 0, SourceHeld = 1, VerifiedNoMatch = 2, ExecutionLinked = 3,
  KnownComplete = 4, ExecutionUnknown = 5, ImportedInert = 6, KnownNoEffect = 7 }
public enum MailFutureRoutingHold
{ None = 0, ProofUnavailable = 1, SourceChanged = 2, Protection = 3, ProviderPending = 4,
  OutcomeUnknown = 5, Capacity = 6, Stopped = 7, Imported = 8, Cleanup = 9, UidUnavailable = 10 }

/// <summary>Bounded inert ledger DATA; its phase and witnesses issue no current effect authority.</summary>
public sealed record MailFutureRoutingActivation(
    MailFutureListRoutingScope Scope,
    string Id,
    string OriginalActivationId,
    string OwnerAccountId,
    string SourceDatabaseEpoch,
    string RuleId,
    string RuleFingerprint,
    string ProviderKind,
    string PrimaryAddress,
    string WriterGeneration,
    string ImapAuthoritySha256,
    uint SourceUidValidity,
    uint ActivationUidnextFloor,
    uint DestinationUidValidity,
    MailFutureRoutingPhase Phase,
    MailFutureRoutingPhase OriginalPhase,
    long Revision,
    long OriginalRevision,
    uint ScannedThroughUid,
    uint HighWaterExclusive,
    MailFutureRoutingHold HoldReason,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    string ActivationInputSha256,
    string BaseFileGeneration,
    string BaseFileSha256,
    string PreparationMessageId,
    string PreparationMessageIncarnation,
    string PreparationContentWitness,
    string PreparationRawPointerWitness,
    string PreparationRawMimeSha256,
    string? PublishedFileGeneration,
    string? PublishedFileSha256,
    string? PageId,
    string? PageRequestSha256,
    string? PageInputSha256,
    string? PageCohortSha256,
    long? PageExpectedRevision,
    long? PageCommittedRevision,
    uint? PageAfterUid,
    uint? PageThroughUid,
    uint? PageHighWaterExclusive,
    uint? PageUidValidity,
    int? PageRequestedSpan,
    int? PageObservedCount)
{
    public string SourceAccountId => Scope.AccountId;
    public string SourceAccountIncarnationId => Scope.AccountIncarnationId;
    public string ObservedListId => Scope.ObservedListId;
    public string SourceFolderId => Scope.SourceFolderId;
    public string SourceFolderProviderPath => Scope.SourceFolderProviderPath;
    public string DestinationFolderId => Scope.DestinationFolderId;
    public string DestinationFolderProviderPath => Scope.DestinationFolderProviderPath;

    public override string ToString() => "Future-routing activation data; private details omitted.";
}

/// <summary>Bounded inert ledger DATA; its phase and witnesses issue no current effect authority.</summary>
public sealed record MailFutureRoutingWork(
    string ActivationId,
    uint ObservedUid,
    string OriginalPageId,
    long OriginalPageRevision,
    long Revision,
    long OriginalRevision,
    MailFutureRoutingWorkState State,
    MailFutureRoutingWorkState OriginalState,
    string? SourceMessageId,
    string? SourceMessageIncarnation,
    string? ContentWitness,
    string? RawPointerWitness,
    string? RawMimeSha256,
    string? ObservedListId,
    string? ExecutionId,
    MailFutureRoutingHold HoldReason,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt)
{
    public override string ToString() => "Future-routing work data; private details omitted.";
}

public sealed record MailFutureRoutingLedgerQuery(string? OwnerAccountId = null,string? ActivationId = null)
{ public override string ToString()=>"Future ledger query; private owner omitted."; }
public sealed record MailFutureRoutingWorkQuery(string ActivationId)
{ public override string ToString()=>"Future work query; private identity omitted."; }
public sealed record MailFutureRoutingCapacity(long Activations, long PositiveWorkRows, long EncodedMetadataBytes,
    int MaximumActivations, int MaximumPositiveWorkRows, long MaximumEncodedMetadataBytes);
public sealed record MailFutureRoutingObservation<T>(string DatabaseEpoch, PageResult<T> Rows,
    MailFutureRoutingCapacity Capacity);

/// <summary>New purpose policy; neither a reservation nor inherited rules/native credit.</summary>
public static class MailFutureRoutingLedgerLimits
{
    public const int MaximumActivations = 4096, MaximumPositiveWorkRows = 8192, MaximumPageSize = 256;
    public const long MaximumEncodedMetadataBytes = 64L * 1024 * 1024;
    // Independent original provider-page mapping destinations; not persistent metadata or upstream MailKit credit.
    public const int MaximumProviderPageRecipients = 4096, MaximumProviderFieldBytes = 16384;
    public const long MaximumProviderPageTextBytes = 16L * 1024 * 1024;
    public const long MaximumProviderPageTextCharacters = 8L * 1024 * 1024;
    public const long ProviderObservationWorkingBytes = 2L * MaximumProviderPageTextBytes +
        4L * MaximumProviderPageTextCharacters + 256L * 4096 + 65536;
    public const long MaximumOutputEncodedBytes = 64L * 1024 * 1024;
    public const long MaximumOutputUtf16Characters = 64L * 1024 * 1024;
}

/// <summary>Exact requested stored cursor, not a provider observation or permission to scan.</summary>
public sealed record MailFutureRoutingPageWindow(uint UidValidity, uint HighWaterExclusive, uint ScannedThroughUid);

/// <summary>Sequential original-provider DATA. Only the bound account issuer can validate its actual nonescaping observation.</summary>
public sealed record MailFutureRoutingProviderObservation(uint SourceUidValidity, uint SourceUidNext,
    uint DestinationUidValidity, uint DestinationUidNext, MailFutureRoutingObservedPage? Page)
{
    public override string ToString() => "Future routing provider observation; private details omitted.";
}
public sealed record MailFutureRoutingObservedPage(uint UidValidity, uint HighWaterExclusive,
    uint RequestedAfterUid, int RequestedUidSpan, uint ScannedThroughUid,
    IReadOnlyList<ProviderMessageSnapshot> PositiveSnapshots);

/// <summary>Interface shape alone grants nothing. The bound issuer requires its private original object,
/// SAME admission/store/scope, current callback and one consumption, after actual provider retirement.</summary>
public interface IRetainedMailFutureRoutingObservation
{
    MailFutureListRoutingScope Scope { get; }
    QueueCreationIdentity Identity { get; }
    MailFutureRoutingPageWindow? RequestedWindow { get; }
    MailFutureRoutingProviderObservation Provider { get; }
}

public sealed record MailFutureRoutingPrepareRequest(string ActivationId, string RuleId,
    MailFutureListRoutingScope ProposedScope, bool StopProcessing, SelectedOriginalMessageSource PreparationSource,
    string ExpectedContentWitness, string ExpectedRawPointerWitness, string ExpectedRawMimeSha256,
    string ExpectedDocumentGeneration, string ExpectedDocumentFingerprint, string ExpectedDatabaseEpoch)
{ public override string ToString()=>"Future ledger request; private source details omitted."; }
public sealed record MailFutureRoutingPageRequest(string ActivationId, long ExpectedRevision, string PageId,
    string ExpectedDocumentGeneration, string ExpectedDocumentFingerprint, string ExpectedDatabaseEpoch)
{ public override string ToString()=>"Future ledger request; private source details omitted."; }
public sealed record MailFutureRoutingTerminalRequest(string ActivationId, long ExpectedRevision, int MaximumRows,
    string ExpectedDocumentGeneration, string ExpectedDocumentFingerprint, string ExpectedDatabaseEpoch)
{
    /// <summary>Transient scan position only; zero preserves the original whole-prefix selection. No proof or durable cursor.</summary>
    public uint AfterUid { get; init; }
    public override string ToString()=>"Future ledger request; private source details omitted.";
}
public enum MailFutureRoutingMutationDisposition
{
    PreparedAcknowledged, PageAcknowledged, NoNewPage, TerminalWorkAcknowledged,
    SourceChanged, DefinitionChanged, Conflict, StaleAlreadyCovered, CapacityHeld, ProofUnavailable,
    ActivationAcknowledged, RevocationAcknowledged, LifecycleObserved, PublicationHeld, HoldAcknowledged
}
/// <summary>Exact additional row counts and the encoded increment required by this purpose admission.
/// Pages label their conservative complete-cohort bound; this is not actual committed byte growth or arrival authority.</summary>
public sealed record MailFutureRoutingCapacityNeed(long AdditionalActivations,long AdditionalPositiveWorkRows,
    long EncodedMetadataAdmissionBytes,bool EncodedMetadataIsConservativeUpperBound);
/// <summary>Known original ledger facts; file acknowledgement comes from the bound issuer, never a queue/native/provider effect.</summary>
public sealed record MailFutureRoutingMutationResult(MailFutureRoutingMutationDisposition Disposition,
    MailFutureRoutingActivation? Activation, int ObservedPositiveUids, int RetiredWorkRows,
    MailFutureRoutingCapacity? Capacity)
{
    public MailFutureRoutingCapacityNeed? RequiredCapacity { get; init; }
    /// <summary>Terminal scan DATA only: actual visited rows, last visited UID and query exhaustion. Never effect/proof authority.</summary>
    public int TerminalExaminedRows { get; init; }
    public uint? TerminalLastExaminedUid { get; init; }
    public bool TerminalReachedEnd { get; init; }
    public override string ToString() => "Future routing ledger result; no effect acknowledgement.";
}
public sealed class MailFutureRoutingAcknowledgedCleanupException(
    MailFutureRoutingMutationResult acknowledged, IReadOnlyList<Exception> failures)
    : IOException("The future ledger commit is known but its original cleanup needs attention. Do not replay.", new AggregateException(failures))
{ public MailFutureRoutingMutationResult Acknowledged { get; } = acknowledged; }
public sealed class MailFutureRoutingCommitUncertainException(string requestId, Exception failure)
    : IOException("The future ledger commit is unconfirmed. Reconcile the same original request; do not repeat it blindly.", failure)
{ public string RequestId { get; } = requestId; }

/// <summary>Deliberate pre-Data refusal from this purpose observation; genuine provider/cleanup faults keep their original exception.</summary>
public sealed class MailFutureRoutingObservationRefusedException(MailFutureRoutingHold reason)
    : InvalidOperationException("The original future-routing observation is unavailable for this exact scope.")
{ public MailFutureRoutingHold Reason { get; } = reason; }

/// <summary>One exact selected source and destination purpose; caller strings grant no read or activation authority.</summary>
public sealed record MailFutureRoutingPreparationReadRequest(MailFutureListRoutingScope Scope,SelectedOriginalMessageSource Source)
{ public override string ToString()=>"Future preparation read; private source omitted."; }
public enum MailFutureRoutingPreparationReadStatus { Complete,Unavailable,SourceChanged,ProofUnavailable }
/// <summary>Bounded current source DATA. Prepare MUST recheck every witness; this is not a publication or effect grant.</summary>
public sealed record MailFutureRoutingPreparationObservation(SelectedOriginalMessageSource Source,string DatabaseEpoch,
    string ContentWitness,string RawPointerWitness,string RawMimeSha256,string ObservedListId)
{ public override string ToString()=>"Future preparation observation; private witnesses omitted."; }
public sealed record MailFutureRoutingPreparationReadResult(MailFutureRoutingPreparationReadStatus Status,
    MailFutureRoutingPreparationObservation? Observation);

/// <summary>Exact DATA coordinates only. The bound original file issuer must also validate its nonescaping publication.</summary>
public sealed record MailFutureRoutingLifecycleRequest(string ActivationId,long ExpectedRevision,string ExpectedDatabaseEpoch)
{ public override string ToString()=>"Future lifecycle coordinates; private identity omitted."; }
