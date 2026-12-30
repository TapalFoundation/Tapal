using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Mime;

namespace Tapal.Providers.Gmail;

public sealed partial class GmailSyncService
{
    private enum GmailContentAttemptKind
    {
        CompleteCommitted, RawRetainedCommitted, AlreadyCommitted, Held, NotAdmitted,
        Pending, Uncertain, Unsupported, FailedBeforePublication
    }

    private sealed record GmailContentAttempt(GmailContentAttemptKind Kind,
        bool RecoveryReviewRequired = false, Exception? Failure = null)
    {
        internal ProviderCommittedInboxOriginal? ReceivedOriginal { get; init; }
    }

    private sealed class GmailContentSyncProgress(string accountId)
    {
        public int FoldersDiscovered { get; set; }
        public int MessagesImported { get; set; }
        public int IncompleteMailboxWindows { get; set; }
        private ProviderContentSyncOutcomes outcomes = ProviderContentSyncOutcomes.Empty;
        internal ProviderReceivedOriginalConsumption ReplyWatchConsumption { get; } = new();

        public void RequireRecoveryReview() => outcomes = outcomes with { RecoveryReviewRequired = true };

        public void Record(GmailContentAttempt attempt)
        {
            outcomes = attempt.Kind switch
            {
                GmailContentAttemptKind.CompleteCommitted => outcomes with { CompleteCommitted = checked(outcomes.CompleteCommitted + 1) },
                GmailContentAttemptKind.RawRetainedCommitted => outcomes with { RawRetainedCommitted = checked(outcomes.RawRetainedCommitted + 1) },
                GmailContentAttemptKind.AlreadyCommitted => outcomes with { AlreadyCommitted = checked(outcomes.AlreadyCommitted + 1) },
                GmailContentAttemptKind.Held => outcomes with { Held = checked(outcomes.Held + 1) },
                GmailContentAttemptKind.NotAdmitted => outcomes with { NotAdmitted = checked(outcomes.NotAdmitted + 1) },
                GmailContentAttemptKind.Pending => outcomes with { Pending = checked(outcomes.Pending + 1) },
                GmailContentAttemptKind.Uncertain => outcomes with { Uncertain = checked(outcomes.Uncertain + 1) },
                GmailContentAttemptKind.Unsupported => outcomes with { Unsupported = checked(outcomes.Unsupported + 1) },
                GmailContentAttemptKind.FailedBeforePublication => outcomes with { FailedBeforePublication = checked(outcomes.FailedBeforePublication + 1) },
                _ => throw new InvalidDataException("The Gmail content outcome is unsupported.")
            };
            if (attempt.RecoveryReviewRequired) RequireRecoveryReview();
        }

        public ProviderSyncSummary Snapshot() => new(accountId, FoldersDiscovered, MessagesImported,
            outcomes.CompleteCommitted, DateTimeOffset.UtcNow)
        {
            ContentOutcomes = outcomes,
            ReplyWatchChecks = ReplyWatchConsumption.Summary,
            IncompleteMailboxWindows = IncompleteMailboxWindows
        };
    }

    private static async Task<bool> GmailContentRecoveryRequiredAsync(string accountId,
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

    private static async Task<GmailContentAttempt> DownloadGuardedGmailContentAsync(
        GmailAccountSettings settings, string accessToken, MailMessageSummary target, IGmailRawMimeClient rawClient,
        IProviderContentFetchStore fetchStore, IProviderContentPublicationStore publicationStore, bool observeReceivedOriginal, ProviderReceivedOriginalConsumption replyWatchConsumption, CancellationToken ct)
    {
        ProviderContentFetchTicket? ticket = null;
        ProviderContentProjectionStatus? expectedStatus = null;
        var beginStarted = false;
        var ticketOwned = false;
        var publicationStarted = false;
        GmailContentAttempt? acknowledged = null;
        try
        {
            beginStarted = true;
            var admission = await fetchStore.BeginProviderContentFetchAsync(new(settings.AccountId, target.Id,
                target.FolderId, ProviderContentFetchRoute.Gmail, target.ProviderMessageId!), ct);
            if (!Enum.IsDefined(admission.Kind)) throw new InvalidDataException("The provider fetch admission is invalid.");
            if (admission.Kind != ProviderContentFetchAdmissionKind.Ready)
                return new(GmailContentAttemptKind.NotAdmitted);
            ticket = admission.Ticket ?? throw new InvalidDataException("The provider fetch ticket is unavailable.");
            if (ticket.AccountId != settings.AccountId || ticket.MessageId != target.Id || ticket.FolderId != target.FolderId ||
                ticket.Route != ProviderContentFetchRoute.Gmail || ticket.ProviderMessageId != target.ProviderMessageId || ticket.ImapLocation is not null)
                throw new InvalidDataException("The provider fetch ticket does not match the requested Gmail target.");
            ticketOwned = true;
            {
                using var raw = await rawClient.GetRawMimeAsync(settings, accessToken, ticket.ProviderMessageId, ct);
                if (raw.RequestedMessageId != ticket.ProviderMessageId)
                    throw new InvalidDataException("The Gmail response owner does not match the requested route.");
                using var content = await OwnedProviderContent.ParseWithCleaningEvidenceAsync(raw.RawMime, ct);
                using var write = await OwnedProviderContentWrite.CreateAsync(content, ct);
                expectedStatus = write.Payload.Status;
                publicationStarted = true;
                var result = await replyWatchConsumption.PublishAsync(publicationStore, settings.AccountId, ticket.Token, write.Payload, observeReceivedOriginal, ct);
                if (result.MessageId is not null && result.MessageId != ticket.MessageId)
                    throw new InvalidDataException("The provider publication result does not match its target.");
                acknowledged = result.Kind switch
                {
                    ProviderContentWriteKind.Committed when result.MessageId == ticket.MessageId => new(CommittedGmailContentKind(expectedStatus.Value)),
                    ProviderContentWriteKind.AlreadyCommitted when result.MessageId == ticket.MessageId => new(GmailContentAttemptKind.AlreadyCommitted),
                    ProviderContentWriteKind.Held => new(GmailContentAttemptKind.Held),
                    ProviderContentWriteKind.NotAdmitted => new(GmailContentAttemptKind.NotAdmitted),
                    ProviderContentWriteKind.Pending => new(GmailContentAttemptKind.Pending, RecoveryReviewRequired: true),
                    ProviderContentWriteKind.Conflict => new(GmailContentAttemptKind.Held, RecoveryReviewRequired: true),
                    _ => throw new InvalidDataException("The provider publication result is invalid.")
                };
                if (result.Kind == ProviderContentWriteKind.Committed &&
                    expectedStatus == ProviderContentProjectionStatus.Complete)
                    acknowledged = acknowledged with { ReceivedOriginal = result.CommittedInboxOriginal };
            }
            if (acknowledged.RecoveryReviewRequired) return acknowledged;
            var cleanup = await CancelFinishedGmailFetchAsync(fetchStore, ticket);
            return cleanup is null ? acknowledged : acknowledged with { RecoveryReviewRequired = true, Failure = cleanup };
        }
        catch (Exception error)
        {
            // A returned terminal acknowledgement survives later owner-disposal
            // failure. Never downgrade a known committed publication to unknown.
            if (acknowledged is not null)
            {
                if (acknowledged.RecoveryReviewRequired) return acknowledged with { Failure = error };
                var cleanup = await CancelFinishedGmailFetchAsync(fetchStore, ticket!);
                return acknowledged with { RecoveryReviewRequired = cleanup is not null, Failure = error };
            }
            if (publicationStarted && ticket is not null)
                return await ReconcileFailedGmailPublicationAsync(fetchStore, publicationStore, ticket, expectedStatus!.Value, error);
            // This worker has finished before invoking publication. Only its own
            // returned ticket can be cancelled; an uncertain Begin is not guessed.
            var cancellationError = !ticketOwned ? null : await CancelFinishedGmailFetchAsync(fetchStore, ticket!);
            return new(GmailContentAttemptKind.FailedBeforePublication,
                RecoveryReviewRequired: (beginStarted && !ticketOwned) || cancellationError is not null, Failure: error);
        }
    }

    private static GmailContentAttemptKind CommittedGmailContentKind(ProviderContentProjectionStatus status) => status switch
    {
        ProviderContentProjectionStatus.Complete => GmailContentAttemptKind.CompleteCommitted,
        ProviderContentProjectionStatus.RawRetained => GmailContentAttemptKind.RawRetainedCommitted,
        _ => throw new InvalidDataException("A committed provider projection requires an explicit content observation.")
    };

    private static async Task<GmailContentAttempt> ReconcileFailedGmailPublicationAsync(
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
            return new(GmailContentAttemptKind.Uncertain, RecoveryReviewRequired: true, Failure: original);
        }
        if (observation.Kind == ProviderContentPublicationKind.Planned)
            return new(GmailContentAttemptKind.Pending, RecoveryReviewRequired: true, Failure: original);
        GmailContentAttemptKind kind;
        switch (observation.Kind)
        {
            case ProviderContentPublicationKind.Committed:
                // This invocation obtained a fresh unique Begin token and has
                // attempted publication exactly once; this is its acknowledgement.
                kind = CommittedGmailContentKind(expectedStatus);
                break;
            case ProviderContentPublicationKind.Held:
                kind = GmailContentAttemptKind.Held;
                break;
            case ProviderContentPublicationKind.Unknown:
                kind = GmailContentAttemptKind.FailedBeforePublication;
                break;
            default:
                return new(GmailContentAttemptKind.Uncertain, RecoveryReviewRequired: true, Failure: original);
        }
        var cleanup = await CancelFinishedGmailFetchAsync(fetchStore, ticket);
        return new(kind, RecoveryReviewRequired: cleanup is not null, Failure: original);
    }

    private static async Task<Exception?> CancelFinishedGmailFetchAsync(IProviderContentFetchStore fetchStore,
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
