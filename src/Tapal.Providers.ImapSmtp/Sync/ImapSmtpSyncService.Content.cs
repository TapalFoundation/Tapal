using System.Globalization;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Mime;
using Tapal.Providers.ImapSmtp.Configuration;
using Tapal.Providers.ImapSmtp.Protocol;

namespace Tapal.Providers.ImapSmtp.Sync;

public sealed partial class ImapSmtpSyncService
{
    private enum ImapContentAttemptKind
    {
        CompleteCommitted, RawRetainedCommitted, AlreadyCommitted, Held, NotAdmitted,
        Pending, Uncertain, Unsupported, FailedBeforePublication
    }

    private sealed record ImapContentAttempt(ImapContentAttemptKind Kind,
        bool RecoveryReviewRequired = false, Exception? Failure = null)
    {
        internal ProviderCommittedInboxOriginal? ReceivedOriginal { get; init; }
    }

    private sealed class ImapContentSyncProgress(string accountId)
    {
        public int FoldersDiscovered { get; set; }
        public int MessagesImported { get; set; }
        public int NotAppliedMessageSummaries { get; set; }
        public bool HasRetainedDestinationScanIntent { get; set; }
        private ProviderContentSyncOutcomes outcomes = ProviderContentSyncOutcomes.Empty;
        internal ProviderReceivedOriginalConsumption ReplyWatchConsumption { get; } = new();

        public void RequireRecoveryReview() => outcomes = outcomes with { RecoveryReviewRequired = true };

        public void Record(ImapContentAttempt attempt)
        {
            outcomes = attempt.Kind switch
            {
                ImapContentAttemptKind.CompleteCommitted => outcomes with { CompleteCommitted = checked(outcomes.CompleteCommitted + 1) },
                ImapContentAttemptKind.RawRetainedCommitted => outcomes with { RawRetainedCommitted = checked(outcomes.RawRetainedCommitted + 1) },
                ImapContentAttemptKind.AlreadyCommitted => outcomes with { AlreadyCommitted = checked(outcomes.AlreadyCommitted + 1) },
                ImapContentAttemptKind.Held => outcomes with { Held = checked(outcomes.Held + 1) },
                ImapContentAttemptKind.NotAdmitted => outcomes with { NotAdmitted = checked(outcomes.NotAdmitted + 1) },
                ImapContentAttemptKind.Pending => outcomes with { Pending = checked(outcomes.Pending + 1) },
                ImapContentAttemptKind.Uncertain => outcomes with { Uncertain = checked(outcomes.Uncertain + 1) },
                ImapContentAttemptKind.Unsupported => outcomes with { Unsupported = checked(outcomes.Unsupported + 1) },
                ImapContentAttemptKind.FailedBeforePublication => outcomes with { FailedBeforePublication = checked(outcomes.FailedBeforePublication + 1) },
                _ => throw new InvalidDataException("The IMAP content outcome is unsupported.")
            };
            if (attempt.RecoveryReviewRequired) RequireRecoveryReview();
        }

        public ProviderSyncSummary Snapshot() => new(accountId, FoldersDiscovered, MessagesImported,
            outcomes.CompleteCommitted, DateTimeOffset.UtcNow)
        {
            ContentOutcomes = outcomes,
            ReplyWatchChecks = ReplyWatchConsumption.Summary,
            NotAppliedMessageSummaries = this.NotAppliedMessageSummaries,
            HasRetainedImapDestinationScanIntent = HasRetainedDestinationScanIntent
        };
    }

    private static async Task<bool> ImapContentRecoveryRequiredAsync(string accountId,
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

    private static async Task<ImapContentAttempt> DownloadGuardedImapContentAsync(
        ImapSmtpAccountSettings settings, string secret, MailMessageSummary target, RemoteMessageLocation location,
        HashSet<string> attemptedMessageIds, IImapRawMimeGateway rawGateway,
        IProviderContentFetchStore fetchStore, IProviderContentPublicationStore publicationStore, bool observeReceivedOriginal, ProviderReceivedOriginalConsumption replyWatchConsumption, CancellationToken ct)
    {
        ProviderContentFetchTicket? ticket = null;
        ProviderContentProjectionStatus? expectedStatus = null;
        var beginStarted = false;
        var ticketOwned = false;
        var publicationStarted = false;
        ImapContentAttempt? acknowledged = null;
        try
        {
            beginStarted = true;
            var admission = await fetchStore.BeginProviderContentFetchAsync(new(settings.AccountId, target.Id,
                target.FolderId, ProviderContentFetchRoute.Imap, location.ProviderMessageId, location), ct);
            if (!Enum.IsDefined(admission.Kind)) throw new InvalidDataException("The provider fetch admission is invalid.");
            if (admission.Kind != ProviderContentFetchAdmissionKind.Ready)
                return new(ImapContentAttemptKind.NotAdmitted);
            ticket = admission.Ticket ?? throw new InvalidDataException("The provider fetch ticket is unavailable.");
            if (ticket.AccountId != settings.AccountId || !ValidImapContentIdentity(ticket.MessageId) || ticket.FolderId != target.FolderId ||
                ticket.Route != ProviderContentFetchRoute.Imap || ticket.ProviderMessageId != location.ProviderMessageId || ticket.ImapLocation != location)
                throw new InvalidDataException("The provider fetch ticket does not match the requested IMAP target.");
            ticketOwned = true;
            if (!attemptedMessageIds.Add(ticket.MessageId))
            {
                // Another route resolved to an already attempted stable ID.
                // Decline before fetching; cancel only this newly owned ticket.
                var duplicateCleanup = await CancelFinishedImapFetchAsync(fetchStore, ticket);
                return new(ImapContentAttemptKind.NotAdmitted, RecoveryReviewRequired: duplicateCleanup is not null, Failure: duplicateCleanup);
            }
            {
                using var raw = await rawGateway.FetchRawMimeAsync(settings, secret, ticket.ImapLocation!, ct);
                if (raw.RequestedLocation != ticket.ImapLocation)
                    throw new InvalidDataException("The IMAP response owner does not match the requested route.");
                using var content = await OwnedProviderContent.ParseWithCleaningEvidenceAsync(raw.RawMime, ct);
                using var write = await OwnedProviderContentWrite.CreateAsync(content, ct);
                expectedStatus = write.Payload.Status;
                publicationStarted = true;
                var result = await replyWatchConsumption.PublishAsync(publicationStore, settings.AccountId, ticket.Token, write.Payload, observeReceivedOriginal, ct);
                if (result.MessageId is not null && result.MessageId != ticket.MessageId)
                    throw new InvalidDataException("The provider publication result does not match its target.");
                acknowledged = result.Kind switch
                {
                    ProviderContentWriteKind.Committed when result.MessageId == ticket.MessageId => new(CommittedImapContentKind(expectedStatus.Value)),
                    ProviderContentWriteKind.AlreadyCommitted when result.MessageId == ticket.MessageId => new(ImapContentAttemptKind.AlreadyCommitted),
                    ProviderContentWriteKind.Held => new(ImapContentAttemptKind.Held),
                    ProviderContentWriteKind.NotAdmitted => new(ImapContentAttemptKind.NotAdmitted),
                    ProviderContentWriteKind.Pending => new(ImapContentAttemptKind.Pending, RecoveryReviewRequired: true),
                    ProviderContentWriteKind.Conflict => new(ImapContentAttemptKind.Held, RecoveryReviewRequired: true),
                    _ => throw new InvalidDataException("The provider publication result is invalid.")
                };
                if (result.Kind == ProviderContentWriteKind.Committed &&
                    expectedStatus == ProviderContentProjectionStatus.Complete)
                    acknowledged = acknowledged with { ReceivedOriginal = result.CommittedInboxOriginal };
            }
            if (acknowledged.RecoveryReviewRequired) return acknowledged;
            var cleanup = await CancelFinishedImapFetchAsync(fetchStore, ticket);
            return cleanup is null ? acknowledged : acknowledged with { RecoveryReviewRequired = true, Failure = cleanup };
        }
        catch (Exception error)
        {
            // A returned terminal acknowledgement survives later owner-disposal
            // failure. Never downgrade a known committed publication to unknown.
            if (acknowledged is not null)
            {
                if (acknowledged.RecoveryReviewRequired) return acknowledged with { Failure = error };
                var cleanup = await CancelFinishedImapFetchAsync(fetchStore, ticket!);
                return acknowledged with { RecoveryReviewRequired = cleanup is not null, Failure = error };
            }
            if (publicationStarted && ticket is not null)
                return await ReconcileFailedImapPublicationAsync(fetchStore, publicationStore, ticket, expectedStatus!.Value, error);
            // This worker has finished before invoking publication. Only its own
            // returned ticket can be cancelled; an uncertain Begin is not guessed.
            var cancellationError = !ticketOwned ? null : await CancelFinishedImapFetchAsync(fetchStore, ticket!);
            return new(ImapContentAttemptKind.FailedBeforePublication,
                RecoveryReviewRequired: (beginStarted && !ticketOwned) || cancellationError is not null, Failure: error);
        }
    }

    private static ImapContentAttemptKind CommittedImapContentKind(ProviderContentProjectionStatus status) => status switch
    {
        ProviderContentProjectionStatus.Complete => ImapContentAttemptKind.CompleteCommitted,
        ProviderContentProjectionStatus.RawRetained => ImapContentAttemptKind.RawRetainedCommitted,
        _ => throw new InvalidDataException("A committed provider projection requires an explicit content observation.")
    };

    private static async Task<ImapContentAttempt> ReconcileFailedImapPublicationAsync(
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
            return new(ImapContentAttemptKind.Uncertain, RecoveryReviewRequired: true, Failure: original);
        }
        if (observation.Kind == ProviderContentPublicationKind.Planned)
            return new(ImapContentAttemptKind.Pending, RecoveryReviewRequired: true, Failure: original);
        ImapContentAttemptKind kind;
        switch (observation.Kind)
        {
            case ProviderContentPublicationKind.Committed:
                // This invocation obtained a fresh unique Begin token and has
                // attempted publication exactly once; this is its acknowledgement.
                kind = CommittedImapContentKind(expectedStatus);
                break;
            case ProviderContentPublicationKind.Held:
                kind = ImapContentAttemptKind.Held;
                break;
            case ProviderContentPublicationKind.Unknown:
                kind = ImapContentAttemptKind.FailedBeforePublication;
                break;
            default:
                return new(ImapContentAttemptKind.Uncertain, RecoveryReviewRequired: true, Failure: original);
        }
        var cleanup = await CancelFinishedImapFetchAsync(fetchStore, ticket);
        return new(kind, RecoveryReviewRequired: cleanup is not null, Failure: original);
    }

    private static async Task<Exception?> CancelFinishedImapFetchAsync(IProviderContentFetchStore fetchStore,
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

    private static bool ValidImapContentLocation(RemoteMessageLocation location) =>
        ValidImapContentIdentity(location.FolderProviderPath) && ValidImapContentIdentity(location.ProviderMessageId) &&
        location.UidValidity is > 0 && uint.TryParse(location.ProviderMessageId, NumberStyles.None,
            CultureInfo.InvariantCulture, out var uid) && uid > 0 && uid.ToString(CultureInfo.InvariantCulture) == location.ProviderMessageId;

    private static bool ValidImapContentIdentity(string? value)
    {
        if (value is null || value.Length is 0 or > 4096 || string.IsNullOrWhiteSpace(value)) return false;
        for (var index = 0; index < value.Length; index++)
        {
            if (char.IsControl(value[index])) return false;
            if (char.IsHighSurrogate(value[index]))
            { if (++index >= value.Length || !char.IsLowSurrogate(value[index])) return false; }
            else if (char.IsLowSurrogate(value[index])) return false;
        }
        return true;
    }
}
