namespace Tapal.Core.Contracts;

public enum DraftPublicationAbandonmentKind
{
    NotObserved,
    AlreadyCommitted,
    Held,
    Cancelled,
    Conflict,
    Prevented
}

/// <summary>
/// Result for the supplied complete original draft request. Cancelled acknowledges
/// this call's atomic Planned to Held(Cancelled) transition. Held observes existing
/// terminal history and retains its original reason, including Cancelled.
/// Prevented acknowledges an exact immutable fence written before any plan;
/// its reason is Cancelled and the original identity cannot later be prepared.
/// AlreadyCommitted observes the original local transaction, not current rows,
/// files or provider delivery. No result deletes files or queued work.
/// NotObserved means unresolved legacy/local occupancy prevented a fence; it
/// must not authorize dropping recovery or minting another intent.
/// Conflict exposes only the supplied identity, never another account's history.
/// Held/Cancelled/Prevented/Conflict have a finite reason; other kinds have no reason.
/// </summary>
public sealed record DraftPublicationAbandonmentResult(DraftPublicationAbandonmentKind Kind,
    DraftPublicationIdentity Identity, DraftPublicationReason? Reason = null);

/// <summary>
/// A coherent abandonment result was acknowledged or observed before owned-resource
/// cleanup failed. Preserve Result separately from cleanup attention. This does not
/// convert an uncertain commit into Cancelled or authorize retry with a new identity.
/// </summary>
public sealed class DraftPublicationAbandonmentAcknowledgedException : Exception
{
    public DraftPublicationAbandonmentResult Result { get; }

    public DraftPublicationAbandonmentAcknowledgedException(
        DraftPublicationAbandonmentResult result, Exception cleanupFailure)
        : base("The draft review result was recorded, but local cleanup did not finish. Preserve the original save intent.", cleanupFailure)
    {
        ArgumentNullException.ThrowIfNull(result);
        ArgumentNullException.ThrowIfNull(cleanupFailure);
        if (!Enum.IsDefined(result.Kind))
            throw new ArgumentException("The retained draft abandonment result kind is unsupported.", nameof(result));
        Result = result;
    }
}
