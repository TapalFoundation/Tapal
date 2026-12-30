using Tapal.Core.Domain;

namespace Tapal.Data.Store;

public enum ProviderSummaryIngestOutcome
{
    NotApplied,
    Applied
}

public sealed record ProviderSummaryIngestResult
{
    public const int MaximumBatchSize = 100_000;

    public ProviderSummaryIngestResult(int applied, int notApplied, IReadOnlyList<ProviderSummaryIngestOutcome> outcomes)
    {
        ArgumentNullException.ThrowIfNull(outcomes);
        ArgumentOutOfRangeException.ThrowIfNegative(applied);
        ArgumentOutOfRangeException.ThrowIfNegative(notApplied);
        var count = outcomes.Count;
        if (count > MaximumBatchSize || count < 0 || (long)applied + notApplied != count)
            throw new ArgumentException("The provider summary outcomes do not match the bounded batch.", nameof(outcomes));

        var captured = new ProviderSummaryIngestOutcome[count];
        var observedApplied = 0;
        for (var index = 0; index < count; index++)
        {
            var outcome = outcomes[index];
            if (outcome is not (ProviderSummaryIngestOutcome.Applied or ProviderSummaryIngestOutcome.NotApplied))
                throw new ArgumentException("The provider summary outcome is invalid.", nameof(outcomes));
            captured[index] = outcome;
            if (outcome == ProviderSummaryIngestOutcome.Applied) observedApplied++;
        }
        if (observedApplied != applied)
            throw new ArgumentException("The provider summary outcome counts are inconsistent.", nameof(outcomes));

        Applied = applied;
        NotApplied = notApplied;
        Outcomes = Array.AsReadOnly(captured);
    }

    public int Applied { get; }
    public int NotApplied { get; }
    public int Observed => Outcomes.Count;
    /// <summary>One immutable outcome per submitted snapshot, in the original request order.</summary>
    public IReadOnlyList<ProviderSummaryIngestOutcome> Outcomes { get; }
}

public sealed class ProviderMessageLocationUncertainException : InvalidOperationException
{
    public ProviderMessageLocationUncertainException(string messageId)
        : base($"The confirmed provider location of message '{messageId}' is unresolved. Review the earlier move before further provider actions.") { }
}

public interface IProviderMessageIdentityStore
{
    Task<IReadOnlyList<ProviderIdentityRecoveryCase>> ListProviderIdentityRecoveryCasesAsync(
        string? accountId, int limit, CancellationToken cancellationToken);
    Task<string?> FindProviderMessageLocalIdAsync(string accountId, RemoteMessageLocation location, CancellationToken cancellationToken);
    // At most MaximumBatchSize snapshots; reject oversized batches rather than truncate.
    Task<ProviderSummaryIngestResult> UpsertProviderMessageSummariesAsync(
        IReadOnlyList<ProviderMessageSnapshot> messages, CancellationToken cancellationToken);
    Task<MailMessageSummary?> UpsertProviderMessageAsync(MailMessage message, RemoteMessageLocation location,
        string? rawMimeStorageKey, CancellationToken cancellationToken);
    Task<RemoteMessageLocation> ResolveProviderMessageLocationAsync(string accountId, string messageId,
        RemoteMessageLocation fallback, CancellationToken cancellationToken);
    Task<bool> BeginClaimedProviderMoveAsync(QueuedMailOperation operation, string leaseOwner,
        RemoteMessageLocation source, string destinationFolderProviderPath, DateTimeOffset now, CancellationToken cancellationToken);
    Task<bool> CompleteClaimedProviderMoveAsync(QueuedMailOperation operation, string leaseOwner,
        RemoteMessageLocation destination, DateTimeOffset now, CancellationToken cancellationToken);
    // Call only with provider proof that no move command was submitted. Atomically
    // release this intent and require explicit review; never infer proof from a timeout.
    Task<bool> AbortClaimedProviderMoveAsync(QueuedMailOperation operation, string leaseOwner,
        RemoteMessageLocation source, string destinationFolderProviderPath, string reason,
        DateTimeOffset now, CancellationToken cancellationToken);
}
