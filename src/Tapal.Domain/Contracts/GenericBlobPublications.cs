namespace Tapal.Core.Contracts;

public enum GenericBlobPublicationKind { RawMime, Attachment }
public enum GenericBlobPublicationState { Capturing, Sealed, Committed, Held }
public enum GenericBlobPublicationHoldReason { Cancelled, TargetChanged, CaptureIncomplete, PublicationUncertain, EvidenceConflict }

/// <summary>
/// Proposed, unselected stable generic-file request. TargetWitnessSha256 is an
/// opaque original-target assertion; callers cannot grant target or native file
/// ownership by supplying it. A future store command must issue/check that witness
/// against its own sticky lifecycle admission. No stream is part of this record.
/// Reusing OperationId cannot authorize consuming different content after a
/// Capturing intent already exists. Sealing binds the captured bytes separately.
/// RawMime requires null file/media metadata; Attachment preserves original text.
/// </summary>
public sealed record GenericBlobPublicationRequest(
    string OperationId, string AccountId, string MessageId,
    GenericBlobPublicationKind Kind, string TargetWitnessSha256,
    long MaximumPlaintextBytes, string? FileName = null, string? ContentType = null);

public sealed record GenericBlobPublicationIdentity(
    string AccountId, string OperationId, string MessageId,
    GenericBlobPublicationKind Kind, int RequestVersion, string RequestSha256);

/// <summary>
/// Proposed historical local result; not currently produced by selected saves.
/// Sealed means a complete recorded byte plan, not proven final-file existence.
/// Committed means the future metadata transaction was acknowledged, not delivery,
/// current selection, exclusive root ownership or native deletion authority.
/// </summary>
public sealed record GenericBlobPublicationReceipt(
    GenericBlobPublicationIdentity Identity, GenericBlobPublicationState State,
    DateTimeOffset PreparedAt, DateTimeOffset? TerminalAt,
    GenericBlobPublicationHoldReason? HoldReason);

/// <summary>
/// Account-scoped observation. Null Receipt means no scoped header was observed;
/// it cannot establish absence of files or permission to repeat a stream. The
/// observer validates the complete header/plan/assertion group and rejects corrupt
/// or unsupported evidence, never converting it to absence. This is diagnostic
/// history only: no selected generic writer currently produces these records.
/// </summary>
public sealed record GenericBlobPublicationObservation(
    GenericBlobPublicationReceipt? Receipt, GenericBlobPublicationDetails? Details = null);

public sealed record GenericBlobPublicationPlan(
    long PlaintextLength, string PlaintextSha256, string? AttachmentId, DateTimeOffset SealedAt);

/// <summary>
/// Untrusted retained digests, not a verified native identity or cleanup/recovery
/// permission. Reading or matching these values cannot issue ownership authority.
/// </summary>
public sealed record GenericBlobPublicationWitnessAssertion(
    int Version, string StorageBindingSha256, string NativeObjectSha256, DateTimeOffset ObservedAt);

/// <summary>
/// Bounded immutable recorded metadata. Storage keys are untrusted recorded names;
/// the observer neither resolves nor opens them and does not prove file existence.
/// </summary>
public sealed record GenericBlobPublicationDetails(
    GenericBlobPublicationRequest Request, string PublicationToken,
    string SpoolStorageKey, string FinalStorageKey, GenericBlobPublicationPlan? Plan,
    GenericBlobPublicationWitnessAssertion? WitnessAssertion);
