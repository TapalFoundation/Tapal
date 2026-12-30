namespace Tapal.Core.Contracts;

/// <summary>Configured actual target creator, never selected from parsed transfer metadata.</summary>
public interface IRuleSupportedRestoreTargetIssuer
{
    bool OwnsTargetLease(RuleSupportedRestoreTargetLease lease);
}

/// <summary>
/// Positive distinct target only. The actual Data issuer retains its catalog,
/// initialized connection/lifecycle and transferred authenticated input owner.
/// No nominal owner, empty SQL or routing record can issue this actual lease.
/// There is deliberately no arbitrary imported writer or completion operation.
/// </summary>
public abstract class RuleSupportedRestoreTargetLease : IRuleSupportedRestoreFenceOwner, IAsyncDisposable
{
    public abstract IRuleSupportedRestoreTargetIssuer Issuer { get; }
    public abstract RuleContinuityProfileBinding TargetBinding { get; }
    public abstract string CreationAttemptId { get; }
    public abstract string AuthorityGeneration { get; }
    public abstract string EnrollmentWholeMarkerSha256 { get; }
    public abstract string PrivateRulesRoot { get; }
    public abstract bool IsCurrentlyOwned { get; }
    public abstract Task<RuleFreshProfileJournalObservation> ObservePristineTargetAsync(CancellationToken cancellationToken);
    public abstract ValueTask DisposeAsync();
}

/// <summary>
/// Closed durable fence data. It is not an import, completion, replay, current
/// effect/Undo, provider setup or ordinary startup acknowledgement. Retained
/// physical owners and the configured issuer remain mandatory independently.
/// </summary>
public sealed record RuleSupportedRestoreFenceFact(
    RuleContinuityProfileBinding TargetBinding, string CreationAttemptId,
    string AuthorityGeneration, long NativeSequence, long TargetJournalHead,
    string WholeMarkerSha256, string MarkerKeyBindingSha256);
