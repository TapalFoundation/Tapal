namespace Tapal.Core.Contracts;

/// <summary>
/// Configured Data owner of an actual existing selected lifecycle/layout read.
/// A nominal context or a successful SQL open is not this admission. The
/// concrete issuer checks its private exact operation registry and retained
/// lifecycle stream; SQL failure does not by itself revoke a valid context.
/// </summary>
public interface IRuleOriginalSourceReadOwnerIssuer
{
    bool OwnsSourceReadContext(RuleOriginalSourceReadContext context);
}

public abstract class RuleOriginalSourceReadContext
{
    protected RuleOriginalSourceReadContext(IRuleOriginalSourceReadOwnerIssuer issuer,
        RuleContinuityProfileBinding binding, string privateRulesRoot)
    {
        ArgumentNullException.ThrowIfNull(issuer); ArgumentNullException.ThrowIfNull(binding);
        ArgumentException.ThrowIfNullOrWhiteSpace(privateRulesRoot);
        Issuer = issuer; Binding = binding; PrivateRulesRoot = privateRulesRoot;
    }
    public IRuleOriginalSourceReadOwnerIssuer Issuer { get; }
    public RuleContinuityProfileBinding Binding { get; }
    public string PrivateRulesRoot { get; }
    public abstract bool IsCurrentlyOwned { get; }
}

/// <summary>
/// Trusted composition binds exactly one actual Data issuer before use. The
/// inspector borrows that issuer's live lifecycle; it never reacquires Data
/// lifecycle or interprets a parsed profile as a selected-layout admission.
/// Registration launches no native/file work. The returned lease must settle
/// its one actual read and physical cleanup before Data releases its context.
/// </summary>
public interface IRuleOriginalSourceContinuityInspector
{
    RuleContinuityProfileBinding Binding { get; }
    string PrivateRulesRoot { get; }
    void BindSourceReadOwnerIssuer(IRuleOriginalSourceReadOwnerIssuer issuer);
    Task<RuleOriginalSourceInspectionLease> AcquireSourceInspectionAsync(
        RuleOriginalSourceReadContext context, CancellationToken cancellationToken);
    bool OwnsSourceInspectionLease(RuleOriginalSourceInspectionLease lease);
    // Closed actual producer origin and live owned buffers, not live SQL/native
    // authority. This remains checkable after physical inspection retirement.
    bool OwnsSourceInspectionFacts(RuleOriginalSourceContinuityFacts facts);
}

public abstract class RuleOriginalSourceInspectionLease : IAsyncDisposable
{
    protected RuleOriginalSourceInspectionLease(IRuleOriginalSourceContinuityInspector inspector,
        RuleOriginalSourceReadContext context)
    { Inspector = inspector; Context = context; }
    public IRuleOriginalSourceContinuityInspector Inspector { get; }
    public RuleOriginalSourceReadContext Context { get; }
    public abstract Exception? FirstFailure { get; }
    // One-shot ownership transfer. The Data result adopts the returned owner,
    // including the exact owner carried by a known-failure exception.
    public abstract Task<RuleOriginalSourceContinuityFacts> ReadSourceDomainsAsync(
        CancellationToken cancellationToken);
    // Join the exact owned retirement attempt after DisposeAsync has started.
    // Read/body failure is separate from physical confirmation. Implementations
    // that do not own such a promise cannot confirm dependent lower release.
    public virtual Task JoinPhysicalRetirementAsync() => Task.FromException(
        new InvalidOperationException("Actual source physical retirement is unavailable."));
    public abstract ValueTask DisposeAsync();
}

public enum RuleOriginalSourceDomainReadState { Unobserved = 0, Unavailable = 1, Observed = 2 }
public enum RuleOriginalSourceInspectionFault
{
    None = 0, OwnershipUnavailable = 1, AdmissionCancelled = 2,
    NativeAcquisitionFailed = 3, KeyReadHeld = 4, MarkerFileReadFailed = 5,
    MarkerAuthenticationFailed = 6, AnchorReadHeld = 7,
    AnchorMalformed = 8, PhysicalRetirementFailed = 9, ConsumerFailed = 10
}

/// <summary>
/// Closed historical observations. ExpectedBinding identifies the configured
/// source namespace; it is not an observed SQL epoch or an authority receipt.
/// File read and authenticated canonical marker are separate facts. Missing
/// keys can leave an observed encrypted file but no authenticated plaintext.
/// A later anchor failure cannot erase either earlier completed observation.
/// No key, credentials, arbitrary path, current checkpoint, or effect/restore
/// permission is returned. Bytes are borrowed only during RunRetainedUseAsync;
/// consumers retain and retire their own copies if they need longer custody.
/// </summary>
public sealed record RuleOriginalSourceContinuityObservation(
    RuleContinuityProfileBinding ExpectedBinding,
    RuleOriginalSourceDomainReadState KeyReadState,
    RuleContinuityAuthorityHeldReason? KeyHeldReason,
    string? MarkerKeyBindingSha256,
    RuleOriginalSourceDomainReadState MarkerFileReadState,
    ReadOnlyMemory<byte> MarkerEnvelopeBytes,
    RuleOriginalSourceDomainReadState MarkerAuthenticationState,
    ReadOnlyMemory<byte> AuthenticatedMarkerCanonicalBytes,
    string? AuthenticatedMarkerSha256,
    RuleOriginalSourceDomainReadState AnchorReadState,
    RuleContinuityAuthorityHeldReason? AnchorHeldReason,
    ReadOnlyMemory<byte> AnchorCanonicalBytes,
    RuleContinuityAnchorData? Anchor,
    RuleOriginalSourceInspectionFault FirstFault,
    bool PhysicalOwnersRetirementAttempted,
    bool PhysicalOwnerRetirementFailed);

/// <summary>
/// Sole owned finite fact buffers, independent of closed physical/native
/// owners. Data retains this owner until its actual export consumers settle.
/// Admission is retained before invoking the consumer; cancellation refuses
/// only before admission. Close joins admitted consumers before zeroing all
/// buffers. Do not close this owner from inside a consumer it must join.
/// FirstFailure is for internal ordering, never serialized as private detail.
/// These observations are data only and cannot enroll, reconcile SQL, restore,
/// acknowledge continuity, grant no-call proof, or reissue an original.
/// </summary>
public abstract class RuleOriginalSourceContinuityFacts : IAsyncDisposable
{
    protected RuleOriginalSourceContinuityFacts(IRuleOriginalSourceContinuityInspector inspector,
        RuleOriginalSourceReadContext context) { Inspector = inspector; Context = context; }
    public IRuleOriginalSourceContinuityInspector Inspector { get; }
    public RuleOriginalSourceReadContext Context { get; }
    public abstract Exception? FirstFailure { get; }
    public abstract Task<T> RunRetainedUseAsync<T>(
        Func<RuleOriginalSourceContinuityObservation, Task<T>> consumer,
        CancellationToken cancellationToken);
    // Join actual consumer drain and owned buffer retirement independently of
    // historical read/consumer A. Unknown implementations fail closed.
    public virtual Task JoinBufferRetirementAsync() => Task.FromException(
        new InvalidOperationException("Actual source buffer retirement is unavailable."));
    public abstract ValueTask DisposeAsync();
}

/// <summary>
/// The actual inspector retained these exact closed facts before a fatal first
/// failure escaped after physical retirement. The consumer must adopt Facts
/// before propagating the original failure; the exception grants no authority.
/// </summary>
public sealed class RuleOriginalSourceInspectionKnownException : Exception
{
    public RuleOriginalSourceInspectionKnownException(RuleOriginalSourceContinuityFacts facts,
        Exception firstFailure) : base("Rules source inspection is held.", firstFailure)
    { Facts = facts; }
    public RuleOriginalSourceContinuityFacts Facts { get; }
}
