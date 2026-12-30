namespace Tapal.Core.Contracts;

/// <summary>
/// Immutable one-shot capture admission history. This token is not a transferable
/// stream/file capability, proof of native ownership, or permission to resume a
/// producer. No selected generic writer currently consumes it.
/// </summary>
public sealed record GenericBlobCaptureAttemptReceipt(
    GenericBlobPublicationIdentity Identity, string AttemptToken,
    int CapturePolicyVersion, DateTimeOffset ClaimedAt);

/// <summary>
/// Strict account-scoped history. Null publication receipt means scoped absence;
/// null policy means no scoped header, and policy zero denotes legacy history
/// which cannot be claimed. Currentness is a local database observation only.
/// An existing attempt must never authorize consuming another caller stream.
/// </summary>
public sealed record GenericBlobCaptureAttemptObservation(
    GenericBlobPublicationObservation Publication, int? CapturePolicyVersion = null,
    GenericBlobCaptureAttemptReceipt? Attempt = null, bool? TargetIsCurrent = null);

public enum GenericBlobCaptureClaimKind { Claimed, Existing, Conflict, NotAdmitted }
public enum GenericBlobCaptureClaimReason { IdentityConflict, Unavailable, PolicyMissing, NotCapturing, TargetChanged }

/// <summary>
/// Claimed acknowledges only the first committed attempt. Existing is historical,
/// never a renewed admission. Even Claimed does not grant physical capture rights:
/// this prerequisite has no stream, file, spool, final publication or cleanup path.
/// </summary>
public sealed record GenericBlobCaptureClaimResult(
    GenericBlobCaptureClaimKind Kind, GenericBlobCaptureAttemptObservation? Observation = null,
    GenericBlobCaptureClaimReason? Reason = null);
