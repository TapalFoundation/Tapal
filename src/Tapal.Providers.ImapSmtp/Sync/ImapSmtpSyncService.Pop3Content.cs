using System.Runtime.ExceptionServices;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Mime;
using Tapal.Providers.ImapSmtp.Configuration;
using Tapal.Providers.ImapSmtp.Protocol;

namespace Tapal.Providers.ImapSmtp.Sync;

public sealed partial class ImapSmtpSyncService
{
    public Task<ProviderSyncSummary> SyncPop3Async(Pop3ContentSyncRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Settings);
        ArgumentNullException.ThrowIfNull(request.Descriptor);
        var settings = request.Settings;
        if (settings.Pop3 is not { } endpoint)
            throw new InvalidOperationException("POP3 endpoint is not configured.");
        if (settings.Credential is not { } credential || !ValidImapContentIdentity(settings.AccountId) ||
            !ValidImapContentIdentity(endpoint.Host) || !ValidImapContentIdentity(credential.UserName) ||
            !ValidImapContentIdentity(credential.SecretName) || !ValidImapContentIdentity(request.InitialFolderId) ||
            endpoint.Port is <= 0 or > 65535 || !Enum.IsDefined(endpoint.Security) || !Enum.IsDefined(credential.Kind) ||
            !ValidPop3ContentToken(request.ScopeToken) || request.ExpectedAccountLifecycleVersion <= 0 || settings.MaxMessagesPerFolder <= 0)
            throw new ArgumentException("The bound POP request is invalid.", nameof(request));
        var descriptor = new Pop3MaildropDescriptor(endpoint.Host, endpoint.Port, Pop3ContentSecurity(endpoint.Security),
            credential.Kind, credential.UserName);
        if (request.Descriptor != descriptor)
            throw new ArgumentException("The POP settings do not match the captured source descriptor.", nameof(request));
        var limits = (request.Limits ?? Pop3RawSessionLimits.Default) with { };
        limits.Validate();
        limits = limits with { MaximumSelectedTargets = Math.Min(limits.MaximumSelectedTargets, settings.MaxMessagesPerFolder) };
        var captured = request with
        {
            Settings = settings with { Pop3 = endpoint with { }, Credential = credential with { } },
            Descriptor = descriptor, Limits = limits
        };
        ct.ThrowIfCancellationRequested();
        return SyncPop3CoreAsync(captured, ct);
    }

    private async Task<ProviderSyncSummary> SyncPop3CoreAsync(Pop3ContentSyncRequest request, CancellationToken ct)
    {
        var settings = request.Settings;
        var progress = new ImapContentSyncProgress(settings.AccountId);
        IPop3RawMimeSession? session = null;
        Exception? failure = null;
        try
        {
            if (store is not IPop3MaildropScopeStore scopes || store is not IPop3ContentTargetStore targets ||
                store is not IProviderContentFetchStore fetch || store is not IProviderContentPublicationStore publications ||
                store is not IProviderContentPublicationRecoveryStore recovery || pop3Gateway is not IPop3RawMimeGateway rawGateway)
                throw new NotSupportedException("This store and gateway do not support bound POP reception.");
            await store.InitializeAsync(ct);
            var scope = await scopes.ReadPop3ScopeStateAsync(settings.AccountId, ct);
            if (scope.AccountId != settings.AccountId || scope.AccountState != Pop3ScopeAccountState.Eligible ||
                scope.AccountLifecycleVersion != request.ExpectedAccountLifecycleVersion || scope.LatestScope is not { State: Pop3ScopeState.Active } active ||
                active.AccountId != settings.AccountId || active.ScopeToken != request.ScopeToken ||
                active.AccountLifecycleVersion != request.ExpectedAccountLifecycleVersion || active.Descriptor != request.Descriptor)
                throw new InvalidOperationException("The enrolled POP source is unavailable or no longer matches this request.");
            try
            {
                if (await ImapContentRecoveryRequiredAsync(settings.AccountId, fetch, recovery, ct))
                { progress.RequireRecoveryReview(); return progress.Snapshot(); }
            }
            catch { progress.RequireRecoveryReview(); throw; }
            // No reservation, secret, discovery or checkpoint for a no-download request.
            if (!request.DownloadBodies) return progress.Snapshot();
            var secret = await secretStore.ReadAsync(settings.Credential.SecretName, ct);
            if (string.IsNullOrWhiteSpace(secret)) throw new InvalidOperationException("The bound POP account secret is unavailable.");
            session = await rawGateway.OpenRawSessionAsync(settings, secret, request.Limits!, ct)
                ?? throw new InvalidDataException("The POP raw session is unavailable.");
            var expectedScope = new Pop3RawSessionScope(settings.AccountId, request.Descriptor.Host, request.Descriptor.Port,
                settings.Pop3!.Security, request.Descriptor.AuthenticationKind, request.Descriptor.Principal);
            if (session.Scope != expectedScope) throw new InvalidDataException("The POP session does not match the enrolled source.");
            var discovery = await session.DiscoverAsync(ct);
            var selected = CapturePop3Discovery(discovery, expectedScope, request.Limits!, ct);
            var budget = new Pop3ContentBudget(request.Limits!);
            foreach (var target in selected)
            {
                ct.ThrowIfCancellationRequested();
                var attempt = await DownloadGuardedPop3ContentAsync(request, session, target, budget, targets, fetch, publications, ct);
                progress.Record(attempt);
                if (attempt.Failure is not null) ExceptionDispatchInfo.Capture(attempt.Failure).Throw();
                if (attempt.RecoveryReviewRequired) break;
            }
        }
        catch (Exception error) { failure = error; }
        finally
        {
            if (session is not null)
            {
                try { await session.DisposeAsync(); }
                catch (Exception error)
                {
                    if (failure is null) failure = error;
                    else TryAnnotatePop3CleanupFailure(failure, "Pop3SessionCleanupFailureType", error);
                }
            }
        }
        // Counts are acknowledged before session disposal and survive its failure.
        if (failure is OperationCanceledException cancelled) throw new ProviderSyncCanceledException(progress.Snapshot(), cancelled);
        if (failure is not null) throw new ProviderSyncFailedException(progress.Snapshot(), failure);
        return progress.Snapshot();
    }

    private static Pop3RawTarget[] CapturePop3Discovery(Pop3RawDiscovery discovery, Pop3RawSessionScope scope,
        Pop3RawSessionLimits limits, CancellationToken ct)
    {
        if (discovery is null || !Enum.IsDefined(discovery.Kind) || discovery.SelectedTargets is null)
            throw new InvalidDataException("The POP discovery observation is invalid.");
        var candidates = discovery.SelectedTargets;
        var selectedCount = candidates.Count;
        if (discovery.Kind != Pop3RawDiscoveryKind.Complete)
        {
            if (selectedCount != 0) throw new InvalidDataException("Incomplete POP discovery exposed a partial target list.");
            if (discovery.Kind == Pop3RawDiscoveryKind.UidlUnsupported)
                throw new NotSupportedException("This POP maildrop does not provide supported UIDL discovery.");
            throw new InvalidDataException("The POP maildrop could not be completely admitted within the configured discovery limits.");
        }
        if (discovery.MaildropCount is not { } count || count < 0 || count > limits.MaximumMaildropEntries ||
            selectedCount != Math.Min(count, limits.MaximumSelectedTargets))
            throw new InvalidDataException("The complete POP discovery count is inconsistent.");
        var snapshot = new Pop3RawTarget[selectedCount];
        var unique = new HashSet<string>(StringComparer.Ordinal);
        var total = 0;
        object? owner = null;
        for (var index = 0; index < selectedCount; index++)
        {
            ct.ThrowIfCancellationRequested();
            var target = candidates[index];
            if (target is null || target.Scope != scope || target.Index != count - selectedCount + index ||
                target.Uidl is null || !ValidImapContentIdentity(target.Uidl) || target.Uidl.Length > limits.MaximumUidlCharacters || !unique.Add(target.Uidl) ||
                target.Uidl.Length > limits.MaximumAggregateUidlCharacters - total || target.Owner is null)
                throw new InvalidDataException("The selected POP target does not match its complete session snapshot.");
            owner ??= target.Owner;
            if (!ReferenceEquals(owner, target.Owner)) throw new InvalidDataException("POP discovery mixed session targets.");
            total += target.Uidl.Length;
            snapshot[index] = target;
        }
        if (candidates.Count != selectedCount) throw new InvalidDataException("POP discovery changed during capture.");
        return snapshot;
    }

    private static async Task<ImapContentAttempt> DownloadGuardedPop3ContentAsync(Pop3ContentSyncRequest request,
        IPop3RawMimeSession session, Pop3RawTarget target, Pop3ContentBudget budget, IPop3ContentTargetStore targetStore,
        IProviderContentFetchStore fetchStore, IProviderContentPublicationStore publicationStore, CancellationToken ct)
    {
        ProviderContentFetchTicket? ticket = null;
        ProviderContentProjectionStatus? expectedStatus = null;
        var reservationStarted = false;
        var ticketOwned = false;
        var publicationStarted = false;
        ImapContentAttempt? acknowledged = null;
        try
        {
            var attemptToken = Guid.NewGuid().ToString("N");
            reservationStarted = true;
            var admission = await targetStore.ReservePop3ContentTargetAsync(new(request.Settings.AccountId, request.ScopeToken,
                request.ExpectedAccountLifecycleVersion, request.Descriptor, target.Uidl, request.InitialFolderId, attemptToken), ct);
            if (admission is null || !Enum.IsDefined(admission.Kind)) throw new InvalidDataException("The POP reservation result is invalid.");
            if (admission.Kind != Pop3ContentTargetAdmissionKind.Ready)
            {
                if (admission.PlaceholderCreated || (admission.Kind != Pop3ContentTargetAdmissionKind.RecordedAttempt &&
                    (admission.Target is not null || admission.Ticket is not null || admission.Fetch is not null || admission.Publication is not null)))
                    throw new InvalidDataException("A refused POP reservation returned contradictory state.");
                return new(ImapContentAttemptKind.NotAdmitted,
                    RecoveryReviewRequired: admission.Kind is Pop3ContentTargetAdmissionKind.RecordedAttempt or Pop3ContentTargetAdmissionKind.RecoveryRequired or Pop3ContentTargetAdmissionKind.ResourceLimit or Pop3ContentTargetAdmissionKind.RequestMismatch,
                    Failure: admission.Kind is Pop3ContentTargetAdmissionKind.ScopeMismatch or Pop3ContentTargetAdmissionKind.FolderMismatch
                        ? new InvalidOperationException("The POP source or destination changed before retrieval.") : null);
            }
            var retained = admission.Target ?? throw new InvalidDataException("The POP target is missing from its reservation.");
            ticket = admission.Ticket ?? throw new InvalidDataException("The POP fetch ticket is missing from its reservation.");
            if (retained.AccountId != request.Settings.AccountId || retained.ScopeToken != request.ScopeToken ||
                retained.AccountLifecycleVersion != request.ExpectedAccountLifecycleVersion || retained.Uidl != target.Uidl ||
                retained.InitialFolderId != request.InitialFolderId || !retained.IsMessageCurrent || !ValidPop3ContentMessageId(retained.MessageId) ||
                retained.ReservedAtUtc.Offset != TimeSpan.Zero || !ValidPop3FirstRaw(retained) || admission.Fetch is not null || admission.Publication is not null ||
                ticket.Token != attemptToken || ticket.AccountId != retained.AccountId || ticket.MessageId != retained.MessageId ||
                !ValidImapContentIdentity(ticket.FolderId) || ticket.Route != ProviderContentFetchRoute.Pop3 ||
                ticket.ProviderMessageId != target.Uidl || ticket.ImapLocation is not null || ticket.CreatedAtUtc.Offset != TimeSpan.Zero ||
                (admission.PlaceholderCreated && (ticket.FolderId != request.InitialFolderId || retained.FirstPublicationToken is not null)))
                throw new InvalidDataException("The POP reservation does not match this invocation's exact source target.");
            ticketOwned = true;
            {
                Pop3RawMimeContent? raw = null;
                OwnedProviderContent? content = null;
                OwnedProviderContentWrite? write = null;
                Exception? ownedFailure = null;
                try
                {
                    raw = await session.FetchRawAsync(target, ct);
                    if (raw is null || !ReferenceEquals(raw.RequestedTarget, target))
                        throw new InvalidDataException("The POP raw response does not belong to the requested session target.");
                    budget.Consume(raw.RawMime.Length);
                    content = await OwnedProviderContent.ParseWithCleaningEvidenceAsync(raw.RawMime, ct);
                    write = await OwnedProviderContentWrite.CreateAsync(content, ct);
                    expectedStatus = write.Payload.Status;
                    publicationStarted = true;
                    var result = await publicationStore.ReplaceProviderContentAsync(ticket.AccountId, ticket.Token, write.Payload, ct);
                    if (result is null || !Enum.IsDefined(result.Kind) ||
                        (result.HoldCode is { } hold && !Enum.IsDefined(hold)) ||
                        (result.Kind is ProviderContentWriteKind.Committed or ProviderContentWriteKind.AlreadyCommitted or ProviderContentWriteKind.Pending && result.HoldCode is not null) ||
                        (result.Kind is ProviderContentWriteKind.Held or ProviderContentWriteKind.NotAdmitted && result.HoldCode is null) ||
                        (result.MessageId is not null && result.MessageId != ticket.MessageId))
                        throw new InvalidDataException("The POP publication result does not match its original target.");
                    var conflict = result.HoldCode == ProviderContentPublicationHoldCode.PlanMismatch;
                    acknowledged = result.Kind switch
                    {
                        ProviderContentWriteKind.Committed when result.MessageId == ticket.MessageId => new(CommittedImapContentKind(expectedStatus.Value)),
                        ProviderContentWriteKind.AlreadyCommitted when result.MessageId == ticket.MessageId => new(ImapContentAttemptKind.AlreadyCommitted),
                        ProviderContentWriteKind.Held => new(ImapContentAttemptKind.Held, RecoveryReviewRequired: conflict),
                        ProviderContentWriteKind.NotAdmitted => new(ImapContentAttemptKind.NotAdmitted, RecoveryReviewRequired: conflict),
                        ProviderContentWriteKind.Pending => new(ImapContentAttemptKind.Pending, RecoveryReviewRequired: true),
                        ProviderContentWriteKind.Conflict => new(ImapContentAttemptKind.Held, RecoveryReviewRequired: true),
                        _ => throw new InvalidDataException("The POP publication result is invalid.")
                    };
                }
                catch (Exception error) { ownedFailure = error; }
                finally
                {
                    DisposePop3ContentOwner(write, ref ownedFailure);
                    DisposePop3ContentOwner(content, ref ownedFailure);
                    DisposePop3ContentOwner(raw, ref ownedFailure);
                }
                if (ownedFailure is not null) ExceptionDispatchInfo.Capture(ownedFailure).Throw();
            }
            var outcome = acknowledged ?? throw new InvalidDataException("The POP publication returned no acknowledged outcome.");
            if (outcome.RecoveryReviewRequired) return outcome;
            var cleanup = await CancelFinishedPop3FetchAsync(fetchStore, ticket);
            return cleanup is null ? outcome : outcome with { RecoveryReviewRequired = true, Failure = cleanup };
        }
        catch (Exception error)
        {
            if (acknowledged is not null)
            {
                if (acknowledged.RecoveryReviewRequired) return acknowledged with { Failure = error };
                var cleanup = await CancelFinishedPop3FetchAsync(fetchStore, ticket!);
                return acknowledged with { RecoveryReviewRequired = cleanup is not null, Failure = error };
            }
            if (publicationStarted && ticketOwned)
                return await ReconcilePop3PublicationAsync(fetchStore, publicationStore, ticket!, expectedStatus!.Value, error);
            var cancellationError = ticketOwned ? await CancelFinishedPop3FetchAsync(fetchStore, ticket!) : null;
            return new(ImapContentAttemptKind.FailedBeforePublication,
                RecoveryReviewRequired: (reservationStarted && !ticketOwned) || cancellationError is not null, Failure: error);
        }
    }

    private static async Task<ImapContentAttempt> ReconcilePop3PublicationAsync(IProviderContentFetchStore fetch,
        IProviderContentPublicationStore publications, ProviderContentFetchTicket ticket,
        ProviderContentProjectionStatus status, Exception original)
    {
        ProviderContentPublicationObservation observed;
        try
        {
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            observed = await publications.ReadProviderContentPublicationAsync(ticket.AccountId, ticket.Token, budget.Token);
            if (observed is null || !Enum.IsDefined(observed.Kind) ||
                (observed.Kind == ProviderContentPublicationKind.Unknown ? observed.Publication is not null :
                    observed.Publication is not { } p || p.Fetch != ticket || !p.Fetch.CreatedAtUtc.EqualsExact(ticket.CreatedAtUtc) || p.ProjectionStatus != status ||
                    (observed.Kind == ProviderContentPublicationKind.Held
                        ? p.HoldCode is not { } heldCode || !Enum.IsDefined(heldCode)
                        : p.HoldCode is not null)))
                throw new InvalidDataException("POP publication recovery did not match its original ticket.");
        }
        catch { return new(ImapContentAttemptKind.Uncertain, RecoveryReviewRequired: true, Failure: original); }
        if (observed.Kind == ProviderContentPublicationKind.Planned)
            return new(ImapContentAttemptKind.Pending, RecoveryReviewRequired: true, Failure: original);
        var kind = observed.Kind switch
        {
            ProviderContentPublicationKind.Committed => CommittedImapContentKind(status),
            ProviderContentPublicationKind.Held => ImapContentAttemptKind.Held,
            _ => ImapContentAttemptKind.FailedBeforePublication
        };
        var conflict = observed.Publication?.HoldCode == ProviderContentPublicationHoldCode.PlanMismatch;
        var cleanup = await CancelFinishedPop3FetchAsync(fetch, ticket);
        return new(kind, RecoveryReviewRequired: conflict || cleanup is not null, Failure: original);
    }

    private static async Task<Exception?> CancelFinishedPop3FetchAsync(IProviderContentFetchStore fetch, ProviderContentFetchTicket ticket)
    {
        try
        {
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var observed = await fetch.CancelProviderContentFetchAsync(ticket.AccountId, ticket.Token, budget.Token);
            if (observed is null || observed.Ticket is not { } observedTicket || observedTicket != ticket || !observedTicket.CreatedAtUtc.EqualsExact(ticket.CreatedAtUtc) ||
                observed.Kind is not (ProviderContentFetchObservationKind.Cancelled or ProviderContentFetchObservationKind.Stale))
                throw new InvalidDataException("The finished POP attempt could not be reconciled.");
            return null;
        }
        catch (Exception error) { return error; }
    }

    private static void DisposePop3ContentOwner(IDisposable? owner, ref Exception? primary)
    {
        if (owner is null) return;
        try { owner.Dispose(); }
        catch (Exception error)
        {
            if (primary is null) primary = error;
            else TryAnnotatePop3CleanupFailure(primary, "Pop3ContentCleanupFailureType", error);
        }
    }

    private static void TryAnnotatePop3CleanupFailure(Exception primary, string key, Exception cleanup)
    {
        // Diagnostic annotation must never replace the primary error or stop later cleanup.
        try { primary.Data[key] = cleanup.GetType().FullName; }
        catch { }
    }

    private static bool ValidPop3FirstRaw(Pop3UidlTarget target) => target.FirstPublicationToken is null
        ? target.FirstRawSha256 is null && target.FirstRawLength is null
        : ValidPop3ContentToken(target.FirstPublicationToken) && target.FirstRawLength is >= 0 and <= 64 * 1024 * 1024 &&
          target.FirstRawSha256 is { Length: 64 } hash && hash.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'));

    private sealed class Pop3ContentBudget(Pop3RawSessionLimits limits)
    {
        private long consumed;
        public void Consume(int length)
        {
            if (length < 0 || length > limits.MaximumRawBytes || length > limits.MaximumSessionRawBytes - consumed)
                throw new InvalidDataException("The POP raw response exceeds the captured limits.");
            consumed += length;
        }
    }

    private static bool ValidPop3ContentToken(string? token) => token is { Length: 32 } &&
        token.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'));
    private static bool ValidPop3ContentMessageId(string? id) => id is { Length: 76 } && id.StartsWith("pop-uidl-v1-", StringComparison.Ordinal) &&
        id[12..].All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'));
    private static Pop3ScopeTransportSecurity Pop3ContentSecurity(MailTransportSecurity security) => security switch
    {
        MailTransportSecurity.Auto => Pop3ScopeTransportSecurity.Auto,
        MailTransportSecurity.None => Pop3ScopeTransportSecurity.None,
        MailTransportSecurity.StartTls => Pop3ScopeTransportSecurity.StartTls,
        MailTransportSecurity.SslTls => Pop3ScopeTransportSecurity.SslTls,
        _ => throw new ArgumentOutOfRangeException(nameof(security))
    };
}
