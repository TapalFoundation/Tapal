namespace Tapal.Core.Contracts;

/// <summary>
/// Exact caller-retained metadata for a proposed generic ingestion. There is no
/// supplied target witness, path, stream or native ownership capability. Retrying
/// this identity never authorizes consuming replacement bytes.
/// </summary>
public sealed record GenericBlobPublicationPreparation(
    string OperationId, string AccountId, string MessageId,
    GenericBlobPublicationKind Kind, long MaximumPlaintextBytes,
    string? FileName = null, string? ContentType = null);

public enum GenericBlobPreparationKind { Prepared, Existing, Conflict, NotAdmitted }
public enum GenericBlobPreparationReason { OperationConflict, TargetUnavailable, TargetBusy, AdmissionMissing }

/// <summary>
/// Prepared acknowledges a newly committed Capturing intent only. Existing is
/// historical and never renews its target admission or starts another capture.
/// TargetIsCurrent describes only the store's sticky local lifecycle observation,
/// not a lease after return, native object identity, or permission to open a path.
/// Null means the history has no supported store-issued admission. No selected
/// generic save currently consumes this result. No payload/file is created.
/// </summary>
public sealed record GenericBlobPreparationResult(
    GenericBlobPreparationKind Kind, GenericBlobPublicationObservation? Observation = null,
    bool? TargetIsCurrent = null, GenericBlobPreparationReason? Reason = null);
