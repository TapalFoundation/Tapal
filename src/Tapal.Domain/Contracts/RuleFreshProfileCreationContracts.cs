namespace Tapal.Core.Contracts;

/// <summary>Actual observed local facts only, never an enrollment or effect receipt.</summary>
public sealed record RuleFreshProfileJournalObservation(
    string DatabaseEpoch, long JournalHead, int CompleteOriginalCount, bool AccountsEmpty);

/// <summary>
/// A trusted creator privately issues this lease only after positively claiming
/// a distinct profile and CreateNew database, initializing that database under
/// its retained lifecycle, and observing its actual new epoch and empty journal.
/// No missing database/key, generic initializer, rebuild, restore or parsed data
/// can issue it. The configured installation namespace is not inferred from
/// absence. Current fixed-path startup and supported restore are separate routes.
/// </summary>
public abstract class RuleFreshProfileCreationLease : IRuleFreshProfileCreationReceipt, IAsyncDisposable
{
    public abstract IRuleFreshProfileCreationIssuer Issuer { get; }
    public abstract RuleContinuityProfileBinding Binding { get; }
    public abstract string CreationAttemptId { get; }
    public abstract bool IsCurrentlyOwned { get; }

    /// <summary>Exact creator-owned root; its string alone grants no creation right.</summary>
    public abstract string PrivateRulesRoot { get; }

    /// <summary>
    /// Admit exactly one actual enrollment producer and retain its promise before
    /// launch. The positive receipt is consumed on every exit, including held
    /// results and setup/cleanup faults; there is no reenrollment/retry/reset.
    /// Close refuses new work, joins all admitted work, then releases the real
    /// database connection, lifecycle and creation claim. Never close this lease
    /// from inside its own producer. Cancellation cannot detach admitted work.
    /// </summary>
    public abstract Task<T> RunEnrollmentOnceAsync<T>(Func<Task<T>> actualProducer,
        CancellationToken cancellationToken);

    /// <summary>
    /// Read the actual private retained connection with no nested lifecycle
    /// acquisition. Serialize and join reads before connection/lifecycle close.
    /// These data facts never create authority; enrollment also requires the
    /// configured exact issuer, live claim and actual native/marker readbacks.
    /// </summary>
    public abstract Task<RuleFreshProfileJournalObservation> ObserveJournalAsync(
        CancellationToken cancellationToken);

    public abstract ValueTask DisposeAsync();
}
