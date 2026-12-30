using Tapal.App.Services;

namespace Tapal.App.ViewModels;

internal enum MailContentActorPublicationKind
{
    CommittedCurrent,
    CommittedSuperseded,
    SupersededBeforePublication,
    ActorStepsHeld,
    AdmissionHeld,
    ActorHeld
}

/// <summary>
/// Joins an admitted content producer with every accepted actor publication
/// before the captured query/session/detail dependencies may be released.
/// This is a composition primitive, not permission to publish a partial page:
/// each actor callback must recheck the flight between observable steps and
/// retain candidate resources until publication or an explicit held outcome.
/// </summary>
internal sealed class MailContentActorProducerCoordinator
{
    private readonly FilesPageProducerCoordinator producers = new();
    private readonly ActorResultPublicationHandoff publication;
    private readonly SemaphoreSlim publicationSlot = new(1, 1);
    private readonly object gate = new();
    private TaskCompletionSource<bool>? closeSettlement;

    internal MailContentActorProducerCoordinator(ActorResultPublicationHandoff publication) =>
        this.publication = publication ?? throw new ArgumentNullException(nameof(publication));

    // The existing Files coordinator registers an actual task before invoking
    // the body or cancellation callbacks. Its latest-flight and close joins
    // are suitable here until a common, neutral coordinator name is adopted.
    internal FilesPageProducerStart TryStartLatest(
        Func<FilesPageProducerCoordinator.Flight, Task> body) =>
        producers.TryStartLatest(body);

    internal void RevokeCurrent() => producers.RevokeCurrent();

    // Sender-settings invalidation may retire an older automatic image
    // producer, but it must not revoke a newer explicit Load Once producer.
    internal void RevokeCurrentIf(FilesPageProducerCoordinator.Flight expected) =>
        producers.RevokeCurrentIf(expected);

    /// <summary>
    /// An accepted turn's receipt is always awaited by the producer. Busy,
    /// Closed and pre-admission cancellation retain the caller's result and
    /// must be presented as a hold; they never authorize a direct off-actor
    /// fallback. A claimed actor turn checks the latest flight again before
    /// the synchronous callback. The callback must check its supplied owner
    /// predicate after each notification that can reenter selection.
    /// </summary>
    internal async Task<MailContentActorPublicationKind> TryPublishAsync(
        FilesPageProducerCoordinator.Flight flight,
        Func<Func<bool>, bool> actorSteps)
    {
        ArgumentNullException.ThrowIfNull(flight);
        ArgumentNullException.ThrowIfNull(actorSteps);
        if (!flight.IsCurrent) return MailContentActorPublicationKind.SupersededBeforePublication;

        try
        {
            await publicationSlot.WaitAsync(flight.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (flight.Token.IsCancellationRequested)
        {
            return MailContentActorPublicationKind.SupersededBeforePublication;
        }
        try
        {
            if (!flight.IsCurrent)
                return MailContentActorPublicationKind.SupersededBeforePublication;
            var claimed = false;
            var committed = false;
            // A producer can complete synchronously inside an older Reset
            // subscriber. Submitting from that actor would execute inline and
            // claim B before its Reset is delivered. This joined hop queues
            // B after the actor's current callback on live and headless hosts.
            var submission = await Task.Run(() => publication.TrySubmit(() =>
            {
                if (!flight.IsCurrent) return;
                claimed = true;
                // True means all page/reader steps and exact owner checks committed.
                committed = actorSteps(() => flight.IsCurrent);
            }, flight.Token)).ConfigureAwait(false);
            if (submission.Admission != StatusActorAdmission.Accepted ||
                submission.Receipt is null)
                return MailContentActorPublicationKind.AdmissionHeld;

            // Hold this slot through settlement. B waits asynchronously until
            // A releases the handoff's one pending turn; it cannot be lost as
            // a Busy admission just because A was already queued.
            var outcome = await submission.Receipt.Settlement.ConfigureAwait(false);
            if (outcome != StatusActorTurnOutcome.Completed)
                return MailContentActorPublicationKind.ActorHeld;
            if (!claimed)
                return MailContentActorPublicationKind.SupersededBeforePublication;
            if (!committed)
                return MailContentActorPublicationKind.ActorStepsHeld;
            return flight.IsCurrent
                ? MailContentActorPublicationKind.CommittedCurrent
                : MailContentActorPublicationKind.CommittedSuperseded;
        }
        finally
        {
            publicationSlot.Release();
        }
    }

    /// <summary>
    /// Close both admissions before waiting. A queued actor turn may settle as
    /// HeldBeforeClaim; a claimed callback and its actual producer both join.
    /// Await this outside the presentation actor, producer body and any token
    /// cancellation callback; awaiting a join from one of its own participants
    /// would self-deadlock. The caller closes admission, then returns to its
    /// outer lifetime owner, which awaits this result before disposing reads.
    /// </summary>
    internal Task CloseAsync()
    {
        TaskCompletionSource<bool> settlement;
        lock (gate)
        {
            if (closeSettlement is not null) return closeSettlement.Task;
            settlement = new(TaskCreationOptions.RunContinuationsAsynchronously);
            closeSettlement = settlement;
        }
        // Do not hold our gate while cancellation callbacks or a claimed
        // actor turn may synchronously reenter this coordinator.
        _ = CompleteCloseAsync(settlement);
        return settlement.Task;
    }

    private async Task CompleteCloseAsync(TaskCompletionSource<bool> settlement)
    {
        try
        {
            var publications = publication.CloseAdmission();
            var producerJoin = producers.CloseAsync();
            await Task.WhenAll(publications, producerJoin).ConfigureAwait(false);
            settlement.TrySetResult(true);
        }
        catch (Exception error)
        {
            settlement.TrySetException(error);
            _ = settlement.Task.Exception;
        }
    }
}
