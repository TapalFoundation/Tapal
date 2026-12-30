namespace Tapal.Core.Contracts;

/// <summary>
/// Actual configured selected Data source reader. A public data record or a
/// nominal implementation is not a physical-origin receipt: consumers must
/// use the exact issuer configured for the source and its retained registry.
/// This observes historical data only, including held and uncertain originals.
/// </summary>
public interface IRuleOriginalSourceSnapshotStore
{
    RuleOriginalSourceSnapshotOperation StartSourceSnapshot(CancellationToken cancellationToken);
    bool OwnsSourceSnapshotResult(RuleOriginalSourceSnapshotResult result);
    Task CloseSourceSnapshotReadsAsync();
}

public enum RuleOriginalSourceSnapshotFault
{
    None = 0, EarlierInitialization = 1, Ownership = 2, SqlKeyUnavailable = 3,
    SqlOpen = 4, SourceInspection = 5, SqlSnapshot = 6,
    PhysicalRetirement = 7, Encoding = 8, Consumer = 9
}

/// <summary>
/// Owned actual producer admitted before physical work. Cancellation refuses
/// only before admission; Take and Close join the admitted actual producer.
/// Take transfers the result once, including the exact result in a known-fault
/// exception. Close retires an unclaimed result; a claimed result has its own
/// drain owner. Neither operation nor result grants effect/restore authority.
/// </summary>
public abstract class RuleOriginalSourceSnapshotOperation : IAsyncDisposable
{
    protected RuleOriginalSourceSnapshotOperation(IRuleOriginalSourceSnapshotStore issuer) { Issuer = issuer; }
    public IRuleOriginalSourceSnapshotStore Issuer { get; }
    public abstract Task ProducerSettlement { get; }
    public abstract Task<RuleOriginalSourceSnapshotResult> TakeResultAsync(CancellationToken cancellationToken);
    public abstract ValueTask DisposeAsync();
}

/// <summary>
/// Bytes are borrowed only for the retained consumer. Sql contains strict
/// immutable source data; configured profile, physically observed SQL identity
/// and native/marker observations are distinct. An unavailable domain is not
/// an absent original or no-call proof. Null Continuity means no privately
/// issued completed native fact owner was transferred, never native absence.
/// No secret/key bytes or private paths
/// occur here. Copies made by a consumer have that consumer's separate custody.
/// </summary>
public sealed record RuleOriginalSourceSnapshotObservation(
    RuleContinuityProfileBinding ExpectedBinding,
    RuleOriginalSourceSqlSnapshot Sql,
    ReadOnlyMemory<byte> SqlCanonicalBytes,
    RuleOriginalSourceContinuityObservation? Continuity,
    RuleOriginalSourceSnapshotFault FirstFault,
    bool PhysicalRetirementAttempted,
    bool PhysicalRetirementFailed);

/// <summary>
/// Exact private actual Data result with owned SQL frame and native fact owner.
/// Actual producer settlement and physical retirement precede consumer use.
/// Close refuses new consumers and joins admitted consumers before zeroing
/// owned buffers. It does not publish terminal/native/SQL state. Do not close
/// this result, its operation, or source store from inside its own consumer.
/// Nested source-result consumer admission is refused before its own debt.
/// FirstFailure is internal ordering evidence, never public serialized detail.
/// </summary>
public abstract class RuleOriginalSourceSnapshotResult : IAsyncDisposable
{
    protected RuleOriginalSourceSnapshotResult(IRuleOriginalSourceSnapshotStore issuer,
        RuleContinuityProfileBinding binding) { Issuer = issuer; ExpectedBinding = binding; }
    public IRuleOriginalSourceSnapshotStore Issuer { get; }
    public RuleContinuityProfileBinding ExpectedBinding { get; }
    public abstract Exception? FirstFailure { get; }
    public abstract Task<T> RunRetainedExportUseAsync<T>(
        Func<RuleOriginalSourceSnapshotObservation, Task<T>> consumer,
        CancellationToken cancellationToken);
    public abstract ValueTask DisposeAsync();
}

/// <summary>
/// The exact actual result was retained before the first fatal producer error.
/// Only the configured issuer's private origin check can validate it. Adopt the
/// result before propagating FirstFailure; this exception is not authority.
/// </summary>
public sealed class RuleOriginalSourceSnapshotKnownException : Exception
{
    public RuleOriginalSourceSnapshotKnownException(RuleOriginalSourceSnapshotResult result,
        Exception firstFailure) : base("Rules source snapshot is held.", firstFailure) { Result = result; }
    public RuleOriginalSourceSnapshotResult Result { get; }
}
