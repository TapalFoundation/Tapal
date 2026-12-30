namespace Tapal.Core.Contracts;

public enum RuleContinuityAuthorityHeldReason
{
    Unsupported = 0,
    MissingPriorAuthority,
    ForeignBinding,
    ChangedOrMissingKey,
    RestoredOrRegressedHistory,
    PublicationUncertain,
    EnrollmentUncertain,
    RestoreFenceRequired,
    OwnershipUnavailable
}

/// <summary>
/// Trusted composition selects a dedicated installation/profile Rules namespace.
/// No arbitrary name/path, generic secret-cache GetOrCreate, raw Save/Delete or
/// helper-registry namespace is an authority operation. Absence means held,
/// never fresh enrollment. Unsupported backends have no successful fallback.
/// </summary>
public interface IRuleContinuityAuthority
{
    Task<RuleContinuityAuthorityLeaseAdmission> AcquireAsync(
        RuleContinuityProfileBinding expectedBinding, CancellationToken cancellationToken);
}

/// <summary>
/// Any held reason, missing lease or inconsistent shape is held. A nonnull
/// lease is accepted only from the trusted composed provider, never from data
/// parsing; retained handles still require owned close even on a held result.
/// </summary>
public sealed record RuleContinuityAuthorityLeaseAdmission(
    RuleContinuityAuthorityHeldReason? HeldReason, RuleContinuityAuthorityLease? Lease);

public enum RuleContinuityNativeAcknowledgementKind
{
    ExistingRead = 0,
    PublishedAndReadBack,
    FreshEnrollmentAndReadBack,
    RestoreFenceAndReadBack
}

/// <summary>
/// An issuer-bound observation from an actual retained native operation, never
/// constructible by the data codec. It alone grants no Rule effect or Undo.
/// The issuing live lease must still own this exact latest acknowledgement;
/// consumers must also reconcile the actual whole marker/journal/original
/// request and all caller/account/document/producer prerequisites.
/// </summary>
public sealed class RuleContinuityNativeAcknowledgement
{
    internal RuleContinuityNativeAcknowledgement(object issuer,
        RuleContinuityNativeAcknowledgementKind kind, RuleContinuityEncodedAnchor anchor)
    { Issuer = issuer; Kind = kind; Anchor = anchor; }

    internal object Issuer { get; }
    public RuleContinuityNativeAcknowledgementKind Kind { get; }
    public RuleContinuityEncodedAnchor Anchor { get; }
}

/// <summary>
/// ObservedData remains untrusted data. A held reason or absent/stale/foreign
/// acknowledgement holds the operation. A current native acknowledgement is
/// still only one prerequisite, not an exact SQL receipt or effect permission.
/// </summary>
public sealed record RuleContinuityAuthorityObservation(
    RuleContinuityAuthorityHeldReason? HeldReason,
    RuleContinuityAnchorData? ObservedData,
    RuleContinuityNativeAcknowledgement? Acknowledgement);

/// <summary>
/// A receipt from the trusted owned exclusive fresh-profile creator, with a
/// distinct installation/profile/DB binding, its retained actual creation
/// attempt and no imported/restored original history. A data implementation
/// or boolean from empty SQL/absent files/keys does not satisfy this contract.
/// Enrollment must validate the actual creator issuer and live ownership.
/// </summary>
public interface IRuleFreshProfileCreationReceipt
{
    IRuleFreshProfileCreationIssuer Issuer { get; }
    RuleContinuityProfileBinding Binding { get; }
    string CreationAttemptId { get; }
    bool IsCurrentlyOwned { get; }
}

/// <summary>
/// Retained actual creation owner selected by trusted composition. OwnsReceipt
/// must recognize this exact issued receipt/attempt by identity while the real
/// creation lease is live; field equality or a caller's boolean is insufficient.
/// No implementation is supplied by this neutral contract.
/// </summary>
public interface IRuleFreshProfileCreationIssuer
{
    bool OwnsReceipt(IRuleFreshProfileCreationReceipt receipt);
}

/// <summary>
/// Actual retained existing-key authenticated whole-marker publication/readback
/// from the trusted marker owner. The adapter must validate that issuer and its
/// retained ownership, not merely compare these publicly readable data fields.
/// A digest or successful parser is insufficient; full original facts remain
/// in the bounded marker/SQL, and lost history is never reconstructed here.
/// </summary>
public interface IRuleContinuityMarkerAcknowledgement
{
    IRuleContinuityMarkerIssuer Issuer { get; }
    RuleContinuityProfileBinding Binding { get; }
    string WholeMarkerSha256 { get; }
    string MarkerKeyBindingSha256 { get; }
    bool IsCurrentlyOwned { get; }
}

/// <summary>
/// Retained actual existing-key marker owner selected by trusted composition.
/// Recognize the exact actual publication/readback receipt, never merely its
/// digest or a parsed marker. Native authority must retain this owner through
/// publication/cleanup and reject an unknown or disposed issuer.
/// </summary>
public interface IRuleContinuityMarkerIssuer
{
    bool OwnsAcknowledgement(IRuleContinuityMarkerAcknowledgement acknowledgement);
}

/// <summary>
/// Positive admission from the trusted supported-restore owner before any data
/// replacement. It preserves the target native authority, imports old original
/// history only as held historical facts and never imports replay permission.
/// The actual issuer/owned restore intent must be validated; fields are not a
/// fresh creator or proof that arbitrary whole-machine rollback is detectable.
/// </summary>
public interface IRuleSupportedRestoreFenceOwner
{
    RuleContinuityProfileBinding TargetBinding { get; }
    bool IsCurrentlyOwned { get; }
}

/// <summary>
/// One cooperating authority lease, retained through the actual native/marker/
/// SQL producer and cleanup. Implementations must establish a fixed acquisition
/// order with existing Apply/document/account/lifecycle owners, reject older/raw
/// writers, and provide desktop cross-process exclusion or the reviewed mobile
/// primary-process domain. Cancellation/timeout cannot detach an admitted write.
///
/// Every successful publication must await the actual OS-backed native write,
/// validate lease/root/key identity, and read back the exact existing item bytes
/// under that same lease before issuing an acknowledgement. Sequence/head may
/// not regress in their own domains; there is no native counter or atomic
/// DB+marker+native commit promise. Missing/foreign/key-lost/restored/uncertain
/// inputs stay held, preserving original IDs and all recorded crash windows.
/// No implementation or default-success adapter is supplied by these contracts.
/// </summary>
public abstract class RuleContinuityAuthorityLease : IAsyncDisposable
{
    private readonly object acknowledgementIssuer = new();
    private RuleContinuityNativeAcknowledgement? latestAcknowledgement;

    public abstract bool IsCurrentlyOwned { get; }

    public bool OwnsAcknowledgement(RuleContinuityNativeAcknowledgement? acknowledgement) =>
        acknowledgement is not null && IsCurrentlyOwned &&
        ReferenceEquals(acknowledgement.Issuer, acknowledgementIssuer) &&
        ReferenceEquals(Volatile.Read(ref latestAcknowledgement), acknowledgement);

    /// <summary>Existing-only read; missing prior authority must not create it.</summary>
    public abstract Task<RuleContinuityAuthorityObservation> ObserveExistingAsync(
        CancellationToken cancellationToken);

    /// <summary>
    /// Require the exact currently owned predecessor and actual marker owner.
    /// Preflight the finite candidate before publication intent. Hold any
    /// partial/uncertain stage; no later generic read silently releases it.
    /// </summary>
    public abstract Task<RuleContinuityAuthorityObservation> PublishExistingAsync(
        RuleContinuityNativeAcknowledgement expected,
        RuleContinuityEncodedAnchor proposed,
        IRuleContinuityMarkerAcknowledgement actualMarker,
        CancellationToken cancellationToken);

    /// <summary>
    /// Only positive owned fresh creation may attempt native add-if-absent.
    /// Retain actual native creation/write/readback and initial marker binding.
    /// An existing/duplicate/uncertain anchor is not overwritten or reenrolled.
    /// Empty DB, absent anchor/key or unknown reinstall does not call this path.
    /// </summary>
    public abstract Task<RuleContinuityAuthorityObservation> EnrollFreshAsync(
        IRuleFreshProfileCreationReceipt actualCreation,
        IRuleContinuityMarkerAcknowledgement actualInitialMarker,
        RuleContinuityEncodedAnchor proposed,
        CancellationToken cancellationToken);

    /// <summary>
    /// Retain actual acknowledged native fence before supported replacement;
    /// preserve target authority and require owned migration/restore admission.
    /// Any uncertainty stops replacement and holds old originals without reset.
    /// </summary>
    public abstract Task<RuleContinuityAuthorityObservation> FenceSupportedRestoreAsync(
        RuleContinuityNativeAcknowledgement expected,
        IRuleSupportedRestoreFenceOwner actualRestoreOwner,
        RuleContinuityEncodedAnchor proposedHeldFence,
        CancellationToken cancellationToken);

    /// <summary>
    /// Retire the previous acknowledgement before replacing its actual native
    /// or marker predecessor. Restoring physical ownership must never revive
    /// an acknowledgement retained for an earlier publication.
    /// </summary>
    protected void RevokeActualAcknowledgement() =>
        Volatile.Write(ref latestAcknowledgement, null);

    /// <summary>
    /// For a reviewed native adapter only, after the actual operation and all
    /// required identity/exact-readback checks. Calling this for nominal data or
    /// a generic cached read violates the adapter contract. This issuer binding
    /// prevents parsed/publicly constructed data from standing in for the lease.
    /// It does not prove the implementation's native checks; those require a
    /// coupled source review and deferred platform/interruption validation.
    /// </summary>
    protected RuleContinuityNativeAcknowledgement RetainActualAcknowledgement(
        RuleContinuityNativeAcknowledgementKind kind, RuleContinuityEncodedAnchor anchor)
    {
        ArgumentNullException.ThrowIfNull(anchor);
        if (!IsCurrentlyOwned || !Enum.IsDefined(kind))
            throw new InvalidOperationException("Rules continuity ownership is held.");
        var acknowledgement = new RuleContinuityNativeAcknowledgement(acknowledgementIssuer, kind, anchor);
        Volatile.Write(ref latestAcknowledgement, acknowledgement);
        return acknowledgement;
    }

    public abstract ValueTask DisposeAsync();
}
