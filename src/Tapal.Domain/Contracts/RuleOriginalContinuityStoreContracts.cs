namespace Tapal.Core.Contracts;

/// <summary>
/// Frozen original request and canonical whole roster observed by the actual
/// store under its document/account/lifecycle owners. These are data, never
/// continuity, creation, replay, account or Undo authority.
/// </summary>
public sealed record RuleOriginalContinuityStoreContext(
    RuleOriginalApplyRequest Request,
    RuleOriginalEncodedRoster Roster,
    long ObservedJournalHeadRevision,
    IRetainedRuleOriginalContinuityJournalReader JournalReader);

/// <summary>
/// Trusted composition binds one actual coordinator to this store. Acquisition
/// happens inside the existing document/account/lifecycle operation, before
/// reservation, and must retain native exclusion, marker and actual producers.
/// A partial acquisition must join and close its own resources before throwing.
/// No implementation or default successful provider is supplied here.
/// </summary>
public interface IRuleOriginalContinuityStoreIssuer
{
    RuleContinuityProfileBinding Binding { get; }
    Task<RuleOriginalContinuityStoreLease> AcquireAsync(
        RuleOriginalContinuityStoreContext context, CancellationToken cancellationToken);
    bool OwnsLease(RuleOriginalContinuityStoreLease lease);
    Task<MailFutureOriginalLocator> LocateFutureOriginalAsync(string activationId,uint observedUid,CancellationToken token) =>
        Task.FromResult(new MailFutureOriginalLocator(MailFutureOriginalLocatorDisposition.Unavailable));
}

/// <summary>
/// Exact live coordinator checkpoint after actual whole-marker publication and
/// native write/readback. It is not publicly constructible and the same lease
/// must still recognize it as latest. Digests or parsed data cannot mint it.
/// </summary>
public sealed class RuleOriginalContinuityStoreCheckpoint
{
    internal RuleOriginalContinuityStoreCheckpoint(object issuer,
        RuleContinuityNativeAcknowledgement native,
        IRuleContinuityMarkerAcknowledgement marker)
    { Issuer = issuer; Native = native; Marker = marker; }
    internal object Issuer { get; }
    public RuleContinuityNativeAcknowledgement Native { get; }
    public IRuleContinuityMarkerAcknowledgement Marker { get; }
}

/// <summary>
/// Mandatory continuity coordinator for the original whole-batch store writer.
/// Its implementation must preflight the entire retained history, serialize
/// stages under the same native/marker owners, compare complete original facts
/// and retain every actual operation through cleanup. The protected checkpoint
/// constructor is for a reviewed actual adapter; invoking it for nominal data
/// violates this contract. This abstract boundary does not implement that
/// protocol or activate any caller.
///
/// Fixed outer acquisition order is document, account, Data lifecycle, then this
/// native/marker coordinator. Do not acquire another Data lifecycle owner here.
/// Disposal joins admitted native/marker work before outer resources retire.
/// Close must be called outside the coordinator's own admitted producer body.
/// Cancellation cannot detach an admitted publication or its cleanup.
/// </summary>
public abstract class RuleOriginalContinuityStoreLease : IAsyncDisposable
{
    private readonly object checkpointIssuer = new();
    private RuleOriginalContinuityStoreCheckpoint? latest;

    protected RuleOriginalContinuityStoreLease(
        IRuleOriginalContinuityStoreIssuer issuer,
        RuleOriginalContinuityStoreContext context,
        RuleContinuityAuthorityLease authority,
        IRuleContinuityMarkerIssuer markerIssuer)
    {
        ArgumentNullException.ThrowIfNull(issuer);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(authority);
        ArgumentNullException.ThrowIfNull(markerIssuer);
        Issuer = issuer;
        originalContext = context;
        Authority = authority;
        MarkerIssuer = markerIssuer;
    }

    public IRuleOriginalContinuityStoreIssuer Issuer { get; }
    private readonly RuleOriginalContinuityStoreContext? originalContext;
    public RuleOriginalContinuityStoreContext Context => originalContext ??
        throw new InvalidOperationException("This is a capture-only original; no Apply context exists.");
    public RuleOriginalPreviewCaptureStoreContext? CaptureContext { get; }
    public RuleOriginalUndoStoreContext? UndoContext { get; }

    protected RuleOriginalContinuityStoreLease(
        IRuleOriginalContinuityStoreIssuer issuer,
        RuleOriginalPreviewCaptureStoreContext context,
        RuleContinuityAuthorityLease authority,
        IRuleContinuityMarkerIssuer markerIssuer)
    {
        ArgumentNullException.ThrowIfNull(issuer); ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(authority); ArgumentNullException.ThrowIfNull(markerIssuer);
        Issuer = issuer; CaptureContext = context; Authority = authority; MarkerIssuer = markerIssuer;
    }
    protected RuleOriginalContinuityStoreLease(
        IRuleOriginalContinuityStoreIssuer issuer, RuleOriginalUndoStoreContext context,
        RuleContinuityAuthorityLease authority, IRuleContinuityMarkerIssuer markerIssuer)
    {
        ArgumentNullException.ThrowIfNull(issuer); ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(authority); ArgumentNullException.ThrowIfNull(markerIssuer);
        Issuer = issuer; UndoContext = context; Authority = authority; MarkerIssuer = markerIssuer;
    }

    public RuleContinuityAuthorityLease Authority { get; }
    public IRuleContinuityMarkerIssuer MarkerIssuer { get; }
    public abstract bool IsCurrentlyOwned { get; }

    public bool OwnsCheckpoint(RuleOriginalContinuityStoreCheckpoint? checkpoint) =>
        checkpoint is not null && IsCurrentlyOwned &&
        ReferenceEquals(checkpoint.Issuer, checkpointIssuer) &&
        ReferenceEquals(Volatile.Read(ref latest), checkpoint) &&
        Authority.OwnsAcknowledgement(checkpoint.Native) &&
        ReferenceEquals(checkpoint.Marker.Issuer, MarkerIssuer) &&
        checkpoint.Marker.IsCurrentlyOwned &&
        MarkerIssuer.OwnsAcknowledgement(checkpoint.Marker);

    /// <summary>Preflight full history and publish Prepared before SQL reservation.</summary>
    public abstract Task<RuleOriginalContinuityStoreCheckpoint> PrepareAsync(
        CancellationToken cancellationToken);

    /// <summary>
    /// Called only after actual pending SQL commit returns. Publish Reserved for
    /// this same original and the actual acknowledged journal head. It grants no
    /// mail effects. Ambiguity remains held; never substitute a new original ID.
    /// </summary>
    public abstract Task<RuleOriginalContinuityStoreCheckpoint> ConfirmReservationAsync(
        long acknowledgedJournalHeadRevision, CancellationToken cancellationToken);

    /// <summary>
    /// Publish and acknowledge EffectMayHaveStarted for the complete original
    /// before the store begins its effect transaction. Require exact actual
    /// predecessor/history/native/marker ownership, not a caller's boolean.
    /// </summary>
    public abstract Task<RuleOriginalContinuityStoreCheckpoint> ConfirmEffectsMayStartAsync(
        long acknowledgedJournalHeadRevision, CancellationToken cancellationToken);

    /// <summary>
    /// Retain exact known local/held result and publish LocalOutcomeKnown without
    /// erasing it if publication/readback/cleanup fails. Provider delivery is
    /// separate. This method never resolves absent/ambiguous SQL or grants retry.
    /// </summary>
    public abstract Task<RuleOriginalContinuityStoreCheckpoint> RecordKnownOutcomeAsync(
        RuleOriginalApplyResult knownResult, CancellationToken cancellationToken);

    /// <summary>Separate capture-only result. An unimplemented adapter holds.</summary>
    public virtual Task<RuleOriginalContinuityStoreCheckpoint> RecordCapturedPreviewOutcomeAsync(
        RuleOriginalPreviewCaptureResult knownResult, CancellationToken cancellationToken) =>
        throw new NotSupportedException("Capture-only original continuity is not configured.");

    /// <summary>Separate actual whole-move Undo outcome. An old adapter holds.</summary>
    public virtual Task<RuleOriginalContinuityStoreCheckpoint> RecordOriginalUndoOutcomeAsync(
        RuleOriginalUndoResult knownResult, CancellationToken cancellationToken) =>
        throw new NotSupportedException("Original Rules move Undo continuity is not configured.");

    /// <summary>
    /// Publish the already known local outcome as a durable terminal fact using
    /// this same live latest LocalOutcomeKnown checkpoint and retained owners.
    /// Require complete actual history reconciliation before native intent;
    /// preserve SQL head and advance only the cooperating native sequence.
    /// This grants no UI ACK, provider delivery, cleanup, replay or Undo right.
    /// An unimplemented adapter holds and must preserve the known SQL result.
    /// </summary>
    public virtual Task<RuleOriginalContinuityStoreCheckpoint> PublishTerminalOutcomeAsync(
        RuleOriginalContinuityStoreCheckpoint exactKnownCheckpoint,
        CancellationToken cancellationToken) =>
        throw new NotSupportedException("Original Rules terminal publication is not configured.");

    protected RuleOriginalContinuityStoreCheckpoint RetainActualCheckpoint(
        RuleContinuityNativeAcknowledgement native,
        IRuleContinuityMarkerAcknowledgement marker)
    {
        ArgumentNullException.ThrowIfNull(native);
        ArgumentNullException.ThrowIfNull(marker);
        if (!IsCurrentlyOwned || !Authority.OwnsAcknowledgement(native) ||
            !ReferenceEquals(marker.Issuer, MarkerIssuer) ||
            !marker.IsCurrentlyOwned || !MarkerIssuer.OwnsAcknowledgement(marker))
            throw new InvalidOperationException("Original Rules continuity checkpoint is held.");
        var checkpoint = new RuleOriginalContinuityStoreCheckpoint(checkpointIssuer, native, marker);
        Volatile.Write(ref latest, checkpoint);
        return checkpoint;
    }

    public abstract ValueTask DisposeAsync();
}
