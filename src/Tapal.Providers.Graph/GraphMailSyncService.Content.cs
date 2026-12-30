using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Mime;

namespace Tapal.Providers.Graph;

public sealed partial class GraphMailSyncService
{
    // The raw response, MIME projection and publication payload can each retain
    // their own bounded byte arrays. Limit simultaneous production Graph content
    // pipelines across service instances, before issuing the raw-MIME request.
    private static readonly SemaphoreSlim ContentMemorySlots = new(2, 2);

    private enum GraphContentAttemptKind
    {
        CompleteCommitted, RawRetainedCommitted, AlreadyCommitted, Held, NotAdmitted,
        Pending, Uncertain, Unsupported, FailedBeforePublication
    }

    private sealed record GraphContentAttempt(GraphContentAttemptKind Kind,
        bool RecoveryReviewRequired = false, Exception? Failure = null)
    {
        internal ProviderCommittedInboxOriginal? ReceivedOriginal { get; init; }
    }

    private sealed class GraphContentSyncProgress(string accountId)
    {
        public int FoldersDiscovered { get; set; }
        public int MessagesImported { get; set; }
        public int UnverifiedMessageLabels { get; set; }
        private ProviderContentSyncOutcomes outcomes = ProviderContentSyncOutcomes.Empty;
        internal ProviderReceivedOriginalConsumption ReplyWatchConsumption { get; } = new();

        public void RequireRecoveryReview() => outcomes = outcomes with { RecoveryReviewRequired = true };

        public void Record(GraphContentAttempt attempt)
        {
            outcomes = attempt.Kind switch
            {
                GraphContentAttemptKind.CompleteCommitted => outcomes with { CompleteCommitted = checked(outcomes.CompleteCommitted + 1) },
                GraphContentAttemptKind.RawRetainedCommitted => outcomes with { RawRetainedCommitted = checked(outcomes.RawRetainedCommitted + 1) },
                GraphContentAttemptKind.AlreadyCommitted => outcomes with { AlreadyCommitted = checked(outcomes.AlreadyCommitted + 1) },
                GraphContentAttemptKind.Held => outcomes with { Held = checked(outcomes.Held + 1) },
                GraphContentAttemptKind.NotAdmitted => outcomes with { NotAdmitted = checked(outcomes.NotAdmitted + 1) },
                GraphContentAttemptKind.Pending => outcomes with { Pending = checked(outcomes.Pending + 1) },
                GraphContentAttemptKind.Uncertain => outcomes with { Uncertain = checked(outcomes.Uncertain + 1) },
                GraphContentAttemptKind.Unsupported => outcomes with { Unsupported = checked(outcomes.Unsupported + 1) },
                GraphContentAttemptKind.FailedBeforePublication => outcomes with { FailedBeforePublication = checked(outcomes.FailedBeforePublication + 1) },
                _ => throw new InvalidDataException("The Graph content outcome is unsupported.")
            };
            if (attempt.RecoveryReviewRequired) RequireRecoveryReview();
        }

        public ProviderSyncSummary Snapshot() => new(accountId, FoldersDiscovered, MessagesImported,
            outcomes.CompleteCommitted, DateTimeOffset.UtcNow)
        {
            ContentOutcomes = outcomes,
            ReplyWatchChecks = ReplyWatchConsumption.Summary,
            UnverifiedMessageLabels = this.UnverifiedMessageLabels
        };
    }

    private static async Task<bool> GraphContentRecoveryRequiredAsync(string accountId,
        IProviderContentFetchStore fetchStore, IProviderContentPublicationRecoveryStore recoveryStore, CancellationToken ct)
    {
        var unresolved = await recoveryStore.ReadUnresolvedProviderContentPublicationsAsync(accountId, ct);
        if (unresolved.AccountId != accountId || !Enum.IsDefined(unresolved.Kind) ||
            unresolved.Publications.Count > 256 ||
            (unresolved.Kind == ProviderContentUnresolvedSnapshotKind.LimitExceeded && unresolved.Publications.Count != 0))
            throw new InvalidDataException("The provider publication recovery snapshot is invalid.");
        if (unresolved.Kind == ProviderContentUnresolvedSnapshotKind.LimitExceeded || unresolved.Publications.Count != 0)
            return true;
        var current = await fetchStore.ListCurrentProviderContentFetchesAsync(accountId, ct);
        if (current.AccountId != accountId || !Enum.IsDefined(current.Kind) || current.Tickets.Count > 256 ||
            (current.Kind == ProviderContentFetchCurrentSnapshotKind.LimitExceeded && current.Tickets.Count != 0))
            throw new InvalidDataException("The provider fetch recovery snapshot is invalid.");
        // No token is cancelled based on this snapshot, its age, or the caller's
        // coordinator lease. Setup/search/direct callers may also own workers.
        return current.Kind == ProviderContentFetchCurrentSnapshotKind.LimitExceeded || current.Tickets.Count != 0;
    }

    private static async Task<GraphContentAttempt> DownloadGuardedGraphContentAsync(
        GraphAccountSettings settings, string accessToken, MailMessageSummary target, IGraphRawMimeClient rawClient,
        IProviderContentFetchStore fetchStore, IProviderContentPublicationStore publicationStore, bool observeReceivedOriginal, ProviderReceivedOriginalConsumption replyWatchConsumption, CancellationToken ct)
    {
        ProviderContentFetchTicket? ticket = null;
        ProviderContentProjectionStatus? expectedStatus = null;
        var beginStarted = false;
        var ticketOwned = false;
        var publicationStarted = false;
        var memorySlotOwned = false;
        GraphContentAttempt? acknowledged = null;
        try
        {
            // Reserve before a durable Begin ticket: waiting must not create an
            // unresolved fetch that has not yet issued any raw-content request.
            await ContentMemorySlots.WaitAsync(ct);
            memorySlotOwned = true;
            beginStarted = true;
            var admission = await fetchStore.BeginProviderContentFetchAsync(new(settings.AccountId, target.Id,
                target.FolderId, ProviderContentFetchRoute.Graph, target.ProviderMessageId!), ct);
            if (!Enum.IsDefined(admission.Kind)) throw new InvalidDataException("The provider fetch admission is invalid.");
            if (admission.Kind != ProviderContentFetchAdmissionKind.Ready)
                return new(GraphContentAttemptKind.NotAdmitted);
            ticket = admission.Ticket ?? throw new InvalidDataException("The provider fetch ticket is unavailable.");
            if (ticket.AccountId != settings.AccountId || ticket.MessageId != target.Id || ticket.FolderId != target.FolderId ||
                ticket.Route != ProviderContentFetchRoute.Graph || ticket.ProviderMessageId != target.ProviderMessageId || ticket.ImapLocation is not null)
                throw new InvalidDataException("The provider fetch ticket does not match the requested Graph target.");
            ticketOwned = true;
            {
                using var raw = await rawClient.GetRawMimeAsync(settings, accessToken, ticket.ProviderMessageId, ct);
                if (raw.RequestedMessageId != ticket.ProviderMessageId)
                    throw new InvalidDataException("The Graph response owner does not match the requested route.");
                using var content = await OwnedProviderContent.ParseWithCleaningEvidenceAsync(raw.RawMime, ct);
                using var write = await OwnedProviderContentWrite.CreateAsync(content, ct);
                expectedStatus = write.Payload.Status;
                publicationStarted = true;
                var result = await replyWatchConsumption.PublishAsync(publicationStore, settings.AccountId, ticket.Token, write.Payload, observeReceivedOriginal, ct);
                if (result.MessageId is not null && result.MessageId != ticket.MessageId)
                    throw new InvalidDataException("The provider publication result does not match its target.");
                acknowledged = result.Kind switch
                {
                    ProviderContentWriteKind.Committed when result.MessageId == ticket.MessageId => new(CommittedGraphContentKind(expectedStatus.Value)),
                    ProviderContentWriteKind.AlreadyCommitted when result.MessageId == ticket.MessageId => new(GraphContentAttemptKind.AlreadyCommitted),
                    ProviderContentWriteKind.Held => new(GraphContentAttemptKind.Held),
                    ProviderContentWriteKind.NotAdmitted => new(GraphContentAttemptKind.NotAdmitted),
                    ProviderContentWriteKind.Pending => new(GraphContentAttemptKind.Pending, RecoveryReviewRequired: true),
                    ProviderContentWriteKind.Conflict => new(GraphContentAttemptKind.Held, RecoveryReviewRequired: true),
                    _ => throw new InvalidDataException("The provider publication result is invalid.")
                };
                if (result.Kind == ProviderContentWriteKind.Committed &&
                    expectedStatus == ProviderContentProjectionStatus.Complete)
                    acknowledged = acknowledged with { ReceivedOriginal = result.CommittedInboxOriginal };
            }
            if (acknowledged.RecoveryReviewRequired) return acknowledged;
            var cleanup = await CancelFinishedGraphFetchAsync(fetchStore, ticket);
            return cleanup is null ? acknowledged : acknowledged with { RecoveryReviewRequired = true, Failure = cleanup };
        }
        catch (Exception error)
        {
            // A returned terminal acknowledgement survives later owner-disposal
            // failure. Never downgrade a known committed publication to unknown.
            if (acknowledged is not null)
            {
                if (acknowledged.RecoveryReviewRequired) return acknowledged with { Failure = error };
                var cleanup = await CancelFinishedGraphFetchAsync(fetchStore, ticket!);
                return acknowledged with { RecoveryReviewRequired = cleanup is not null, Failure = error };
            }
            if (publicationStarted && ticket is not null)
                return await ReconcileFailedGraphPublicationAsync(fetchStore, publicationStore, ticket, expectedStatus!.Value, error);
            // This worker has finished before invoking publication. Only its own
            // returned ticket can be cancelled; an uncertain Begin is not guessed.
            var cancellationError = !ticketOwned ? null : await CancelFinishedGraphFetchAsync(fetchStore, ticket!);
            return new(GraphContentAttemptKind.FailedBeforePublication,
                RecoveryReviewRequired: (beginStarted && !ticketOwned) || cancellationError is not null, Failure: error);
        }
        finally { if (memorySlotOwned) ContentMemorySlots.Release(); }
    }

    private static GraphContentAttemptKind CommittedGraphContentKind(ProviderContentProjectionStatus status) => status switch
    {
        ProviderContentProjectionStatus.Complete => GraphContentAttemptKind.CompleteCommitted,
        ProviderContentProjectionStatus.RawRetained => GraphContentAttemptKind.RawRetainedCommitted,
        _ => throw new InvalidDataException("A committed provider projection requires an explicit content observation.")
    };

    private static async Task<GraphContentAttempt> ReconcileFailedGraphPublicationAsync(
        IProviderContentFetchStore fetchStore, IProviderContentPublicationStore publicationStore,
        ProviderContentFetchTicket ticket, ProviderContentProjectionStatus expectedStatus, Exception original)
    {
        ProviderContentPublicationObservation observation;
        try
        {
            using var recoveryBudget = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            observation = await publicationStore.ReadProviderContentPublicationAsync(ticket.AccountId, ticket.Token, recoveryBudget.Token);
            if (observation.Kind != ProviderContentPublicationKind.Unknown &&
                (observation.Publication is not { } publication || publication.Fetch != ticket || publication.ProjectionStatus != expectedStatus))
                throw new InvalidDataException("Provider publication recovery does not match this invocation's original ticket.");
        }
        catch (Exception)
        {
            // Retain the original failure for authentication/storage classification;
            // a failed observation cannot turn uncertainty into an empty outcome.
            return new(GraphContentAttemptKind.Uncertain, RecoveryReviewRequired: true, Failure: original);
        }
        if (observation.Kind == ProviderContentPublicationKind.Planned)
            return new(GraphContentAttemptKind.Pending, RecoveryReviewRequired: true, Failure: original);
        GraphContentAttemptKind kind;
        switch (observation.Kind)
        {
            case ProviderContentPublicationKind.Committed:
                // This invocation obtained a fresh unique Begin token and has
                // attempted publication exactly once; this is its acknowledgement.
                kind = CommittedGraphContentKind(expectedStatus);
                break;
            case ProviderContentPublicationKind.Held:
                kind = GraphContentAttemptKind.Held;
                break;
            case ProviderContentPublicationKind.Unknown:
                kind = GraphContentAttemptKind.FailedBeforePublication;
                break;
            default:
                return new(GraphContentAttemptKind.Uncertain, RecoveryReviewRequired: true, Failure: original);
        }
        var cleanup = await CancelFinishedGraphFetchAsync(fetchStore, ticket);
        return new(kind, RecoveryReviewRequired: cleanup is not null, Failure: original);
    }

    private static async Task<Exception?> CancelFinishedGraphFetchAsync(IProviderContentFetchStore fetchStore,
        ProviderContentFetchTicket ticket)
    {
        try
        {
            using var cleanupBudget = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var result = await fetchStore.CancelProviderContentFetchAsync(ticket.AccountId, ticket.Token, cleanupBudget.Token);
            if (result.Ticket != ticket || result.Kind is not (ProviderContentFetchObservationKind.Cancelled or ProviderContentFetchObservationKind.Stale))
                throw new InvalidDataException("The finished provider fetch could not be reconciled.");
            return null;
        }
        catch (Exception error) { return error; }
    }
}
