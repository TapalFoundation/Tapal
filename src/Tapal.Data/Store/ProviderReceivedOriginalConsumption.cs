// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Tapal.Core.Contracts;

namespace Tapal.Data.Store;

/// <summary>
/// One serial provider invocation's product observation. Its original parent
/// awaits every consumer; this is neither a scheduler nor a candidate queue.
/// A consumer failure never changes the already acknowledged content outcome.
/// </summary>
public sealed class ProviderReceivedOriginalConsumption
{
    private int startedOriginals;
    private bool originalObservationUnavailable;
    private int checkedOriginals, heldOriginals, incompleteOriginals, comparedWatches, repliesObserved;
    private Task<ProviderReplyWatchCheckResult>? actualConsumer;
    private ProviderCommittedInboxOriginal? original;

    public ProviderReplyWatchCheckSummary? Summary =>
        checkedOriginals == 0 && heldOriginals == 0 && incompleteOriginals == 0 && !originalObservationUnavailable ? null :
            new(checkedOriginals, heldOriginals, incompleteOriginals, comparedWatches, repliesObserved)
                { OriginalObservationUnavailable = originalObservationUnavailable };

    public void RecordHeldCommit(ProviderCommittedInboxOriginal? candidate)
    {
        if (candidate is null) originalObservationUnavailable = true;
        else heldOriginals = checked(heldOriginals + 1);
    }

    public Task<ProviderContentWriteResult> PublishAsync(IProviderContentPublicationStore store,
        string accountId, string fetchToken, Tapal.Core.Domain.ProviderContentPayload payload,
        bool observeReceivedOriginal, CancellationToken cancellationToken)
    {
        if (observeReceivedOriginal)
        {
            if (store is IProviderCommittedInboxPublicationStore observed)
                return observed.ReplaceProviderContentWithInboxObservationAsync(accountId, fetchToken, payload, cancellationToken);
            // Preserve ordinary content publication, but explicitly report that
            // this enabled consumer received no original-source observation.
            originalObservationUnavailable = true;
        }
        return store.ReplaceProviderContentAsync(accountId, fetchToken, payload, cancellationToken);
    }

    public async Task ObserveAsync(IProviderReceivedOriginalConsumer consumer,
        ProviderCommittedInboxOriginal candidate, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(consumer);
        ArgumentNullException.ThrowIfNull(candidate);
        if (original is not null)
            throw new InvalidOperationException("The preceding reply-check consumer remains held.");
        if (startedOriginals == ProviderReplyWatchCheckResult.MaximumCandidatesPerProviderInvocation)
        {
            incompleteOriginals = checked(incompleteOriginals + 1);
            return; // This known original was not checked; no candidate list or negative claim.
        }
        startedOriginals++;
        original = candidate;
        try
        {
            actualConsumer = consumer.ConsumeAsync(candidate, cancellationToken) ??
                throw new InvalidOperationException("The original reply-check consumer returned no task.");
            var result = await actualConsumer;
            result.Validate();
            comparedWatches = checked(comparedWatches + result.ComparedWatches);
            repliesObserved = checked(repliesObserved + result.RepliesObserved);
            switch (result.Kind)
            {
                case ProviderReplyWatchCheckKind.CheckedPositiveOnly: checkedOriginals = checked(checkedOriginals + 1); break;
                case ProviderReplyWatchCheckKind.Held: heldOriginals = checked(heldOriginals + 1); break;
                case ProviderReplyWatchCheckKind.Incomplete: incompleteOriginals = checked(incompleteOriginals + 1); break;
            }
            original = null;
            actualConsumer = null;
        }
        catch
        {
            heldOriginals = checked(heldOriginals + 1);
            // Keep these facts through this original provider invocation.
            // The actual product consumer owns any longer-lived failure holder;
            // this local progress object is not durable catch-up state.
            throw;
        }
    }
}
