using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Platform;
using Tapal.Providers.OAuth;
using Tapal.Providers.Shared;

namespace Tapal.Providers.Graph;

public sealed partial class GraphMailSyncService
{
    private readonly IGraphMailClient client;
    private readonly ILocalMailStore store;
    private readonly IProviderReceivedOriginalConsumer? receivedOriginalConsumer;
    private readonly IGraphTrackedSentConsumer? trackedSentConsumer;
    private readonly ISecretStore secretStore;
    private readonly IOAuthAccessTokenProvider? oauthAccessTokenProvider;
    private readonly IQueueCreationIdentityIssuer? queueCreationIdentityIssuer;
    private readonly OperationReplayLeaseOptions replayLeaseOptions;

    public GraphMailSyncService(
        IGraphMailClient client,
        ILocalMailStore store,
        ISecretStore secretStore,
        IOAuthAccessTokenProvider? oauthAccessTokenProvider = null,
        OperationReplayLeaseOptions? replayLeaseOptions = null,
        IQueueCreationIdentityIssuer? queueCreationIdentityIssuer = null,
        IProviderReceivedOriginalConsumer? receivedOriginalConsumer = null,
        IGraphTrackedSentConsumer? trackedSentConsumer = null)
    {
        this.client = client;
        this.store = store;
        this.receivedOriginalConsumer = receivedOriginalConsumer;
        this.trackedSentConsumer = trackedSentConsumer;
        this.secretStore = secretStore;
        this.oauthAccessTokenProvider = oauthAccessTokenProvider;
        this.queueCreationIdentityIssuer = queueCreationIdentityIssuer;
        this.replayLeaseOptions = replayLeaseOptions ?? OperationReplayLease.DefaultOptions;
        this.replayLeaseOptions.Validate();
    }

    public Task<ProviderSyncSummary> SyncAsync(
        GraphAccountSettings settings,
        GraphSyncOptions options,
        CancellationToken cancellationToken) =>
        RunWithSelectedAccountWriterAsync(settings, options, query: null,
            after: null, before: null, cancellationToken);

    public Task<ProviderSyncSummary> SyncWithWriterAsync(
        GraphAccountSettings settings, GraphSyncOptions options,
        ProviderAccountWriterLease owner, CancellationToken cancellationToken) =>
        SyncWithWriterCoreAsync(settings, options, query: null,
            after: null, before: null, owner, cancellationToken);

    public Task<ProviderSyncSummary> SyncSearchAsync(
        GraphAccountSettings settings,
        GraphSyncOptions options,
        MailSearchQuery query,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        // Validate the complete requested scope before SyncCoreAsync can read
        // credentials, contact Graph, or publish account/folder/message rows.
        var providerQuery = GraphSearchQueryBuilder.FromMailSearchQuery(query, settings.AccountId);
        return RunWithSelectedAccountWriterAsync(settings, options, providerQuery,
            query.After, query.Before, cancellationToken);
    }

    private async Task<ProviderSyncSummary> RunWithSelectedAccountWriterAsync(
        GraphAccountSettings settings, GraphSyncOptions options,
        GraphMessageQuery? query, DateOnly? after, DateOnly? before,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (queueCreationIdentityIssuer is not IGraphSelectedAccountAdmission selected)
            throw new InvalidOperationException("Microsoft sync requires selected current-account admission.");
        var owner = await selected.AcquireSelectedGraphAccountOwnerAsync(
            settings.AccountId, cancellationToken);
        ProviderSyncSummary? result = null;
        Exception? primary = null;
        try
        {
            result = await SyncWithWriterCoreAsync(settings, options, query,
                after, before, owner, cancellationToken);
        }
        catch (Exception error) { primary = error; }
        try { await owner.DisposeAsync(); }
        catch (Exception cleanup)
        {
            if (primary is null)
                throw new ProviderSyncFailedException(result!, cleanup);
            try { primary.Data["AccountLeaseCleanupFailureType"] = cleanup.GetType().FullName; }
            catch { }
        }
        if (primary is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(primary).Throw();
        return result!;
    }

    private async Task<ProviderSyncSummary> SyncWithWriterCoreAsync(
        GraphAccountSettings settings, GraphSyncOptions options,
        GraphMessageQuery? query, DateOnly? after, DateOnly? before,
        ProviderAccountWriterLease owner, CancellationToken cancellationToken)
    {
        if (queueCreationIdentityIssuer is not IGraphSelectedAccountAdmission selected)
            throw new InvalidOperationException("Microsoft sync requires selected current-account admission.");
        using var operation = await selected.AdmitAndRetainSelectedGraphAccountAsync(
            settings, owner, cancellationToken);
        return await SyncCoreAsync(settings, options, query, after, before, cancellationToken);
    }

    private async Task<ProviderSyncSummary> SyncCoreAsync(
        GraphAccountSettings settings,
        GraphSyncOptions options,
        GraphMessageQuery? query,
        DateOnly? after,
        DateOnly? before,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var progress = new GraphContentSyncProgress(settings.AccountId);
        try
        {
            RequireBoundGraphSettings(settings);
            await store.InitializeAsync(cancellationToken);
            // Observe unresolved history before summary/account writes can stale
            // another ticket. These snapshots never prove another worker stopped.
            if (store is IProviderContentFetchStore fetchObservations &&
                store is IProviderContentPublicationRecoveryStore recovery)
            {
                bool recoveryRequired;
                try { recoveryRequired = await GraphContentRecoveryRequiredAsync(settings.AccountId, fetchObservations, recovery, cancellationToken); }
                catch
                {
                    progress.RequireRecoveryReview();
                    throw;
                }
                if (recoveryRequired)
                {
                    progress.RequireRecoveryReview();
                    return progress.Snapshot();
                }
            }
            var accessToken = await ReadAccessTokenAsync(settings, cancellationToken);
            await RequireGraphPrincipalAsync(settings, accessToken, cancellationToken);
            await store.UpsertAccountAsync(ToAccount(settings), cancellationToken);
            var folders = await client.ListFoldersAsync(settings, accessToken, cancellationToken);
            progress.FoldersDiscovered = folders.Count;
            var categories = await client.ListCategoriesAsync(settings, accessToken, cancellationToken);
            await store.UpsertFoldersAsync(folders.Select(folder => ToFolder(settings, folder)).ToArray(), cancellationToken);
            await store.UpsertLabelsAsync(categories.Select(category => ToLabel(settings, category)).ToArray(), cancellationToken);
            var attemptedMessages = new HashSet<string>(StringComparer.Ordinal);
            foreach (var folder in folders)
            {
                cancellationToken.ThrowIfCancellationRequested();
                // The client has finished its paginated list before this folder's
                // message, label, body, or checkpoint writes. A date-scoped result
                // without a verified in-range date cannot be published as a match.
                var summaries = await client.ListMessagesAsync(settings, accessToken, folder.Id,
                    settings.MaxMessagesPerFolder, query, cancellationToken);
                if (after is not null || before is not null)
                {
                    foreach (var summary in summaries)
                    {
                        if (!summary.HasKnownDate ||
                            (after is { } lower && DateOnly.FromDateTime(summary.Date.UtcDateTime) < lower) ||
                            (before is { } upper && DateOnly.FromDateTime(summary.Date.UtcDateTime) > upper))
                            throw new InvalidDataException("Microsoft Graph returned a message outside the verified date-search scope; this folder's message batch was held.");
                    }
                }
                var mappedSummaries = summaries.Select(summary => ToSummary(settings, summary)).ToArray();
                await store.UpsertMessageSummariesAsync(mappedSummaries, cancellationToken);
                // Historical field name: this counts acknowledged summary input,
                // including existing rows, not newly created message ownership.
                progress.MessagesImported = checked(progress.MessagesImported + mappedSummaries.Length);
                foreach (var summary in summaries)
                {
                    // An omitted/null category field is not an observed empty
                    // array and cannot authorize replacing saved associations.
                    if (!summary.HasExplicitCategoryArray || summary.CategoryIds is null ||
                        summary.CategoryIds.Any(string.IsNullOrWhiteSpace))
                    {
                        progress.UnverifiedMessageLabels = checked(progress.UnverifiedMessageLabels + 1);
                        continue;
                    }

                    await store.UpsertMessageLabelsAsync(MessageId(settings, summary.Id),
                        summary.CategoryIds.Select(categoryId => LabelId(settings, categoryId)).ToArray(), cancellationToken);
                }

                if (options.DownloadBodies)
                {
                    foreach (var summary in summaries.Take(options.BodyDownloadLimitPerFolder))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var target = ToSummary(settings, summary);
                        if (!attemptedMessages.Add(target.Id)) continue;
                        GraphContentAttempt attempt;
                        if (client is IGraphRawMimeClient rawClient && store is IProviderContentFetchStore fetchStore &&
                            store is IProviderContentPublicationStore publicationStore &&
                            store is IProviderContentPublicationRecoveryStore)
                            attempt = await DownloadGuardedGraphContentAsync(settings, accessToken, target,
                                rawClient, fetchStore, publicationStore, receivedOriginalConsumer?.IsEnabled == true, progress.ReplyWatchConsumption, cancellationToken);
                        else
                            attempt = new(GraphContentAttemptKind.Unsupported);
                        progress.Record(attempt);
                        if (receivedOriginalConsumer?.IsEnabled == true &&
                            (attempt.Failure is not null || attempt.RecoveryReviewRequired) &&
                            attempt.Kind == GraphContentAttemptKind.CompleteCommitted)
                            progress.ReplyWatchConsumption.RecordHeldCommit(attempt.ReceivedOriginal);
                        if (attempt.Failure is not null)
                            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(attempt.Failure).Throw();
                        // Never issue a fresh Begin or perform later summary writes
                        // after this run encountered unresolved publication history.
                        if (attempt.RecoveryReviewRequired) return progress.Snapshot();
                        if (attempt.ReceivedOriginal is { } original && receivedOriginalConsumer is not null)
                            await progress.ReplyWatchConsumption.ObserveAsync(receivedOriginalConsumer, original, cancellationToken);
                    }
                }
                await store.SaveSyncCheckpointAsync(new SyncCheckpoint(settings.AccountId, FolderId(settings, folder.Id),
                    $"graph-folder={folder.Id};messages={summaries.Count};filter={query?.Filter ?? string.Empty}",
                    DateTimeOffset.UtcNow), cancellationToken);
            }
            if (query is null && after is null && before is null &&
                trackedSentConsumer?.IsEnabled == true && client is GraphHttpMailClient actualClient &&
                actualClient.CanObserveTrackedSentIdentity &&
                await HasTrackedGraphScopesAsync(settings, accessToken, translation: true, cancellationToken))
            {
                var originalIdentity = await RequireGraphQueueCreationIdentityAsync(settings, accessToken, cancellationToken);
                var actualSentFolders = folders.Where(folder => folder.Kind == WellKnownFolder.Sent)
                    .Select(folder => folder.Id).ToHashSet(StringComparer.Ordinal);
                async Task<bool> OriginalCurrent(CancellationToken token) =>
                    await RequireGraphQueueCreationIdentityAsync(settings, accessToken, token) == originalIdentity;
                async Task<GraphTrackedSentReadOutcome> OriginalRead(TrackedSendIntent candidate,
                    Action<GraphTrackedSentReadOutcome> retainOriginal, CancellationToken token)
                {
                    if (candidate.CreationIdentity != originalIdentity || candidate.Graph?.ImmutableId is not { } immutableId ||
                        !await OriginalCurrent(token) ||
                        !await HasTrackedGraphScopesAsync(settings, accessToken, translation: true, token))
                    {
                        // Source-owned preflight refusal, NOT a fabricated
                        // lower HTTP task or successful retirement receipt.
                        var unissued = new GraphTrackedSentReadOutcome(candidate.OperationId, originalIdentity);
                        unissued.RefuseSource();
                        retainOriginal(unissued);
                        return unissued;
                    }
                    var read = actualClient.ReadTrackedSentIdentityAsync(accessToken,
                        candidate.OperationId, originalIdentity, immutableId, actualSentFolders, retainOriginal, token);
                    var observed = await read;
                    // Lower debt is already in the SAME original flight. Do
                    // not hide it behind another fallible account/profile read.
                    if (observed.HasRetirementDebt || observed.Failure is not null || observed.Identity is null)
                        return observed; // No actionable identity needs another fallible admission read.
                    if (!await OriginalCurrent(token)) observed.RefuseSource();
                    return observed; // NEVER replace an issued outcome with NoRead.
                }
                await trackedSentConsumer.ObserveTrackedSentAsync(originalIdentity, OriginalRead,
                    OriginalCurrent, cancellationToken);
            }
            return progress.Snapshot();
        }
        catch (OperationCanceledException error)
        {
            throw new ProviderSyncCanceledException(progress.Snapshot(), error);
        }
        catch (Exception error)
        {
            throw new ProviderSyncFailedException(progress.Snapshot(), error);
        }
    }

    public Task<QueuedMailOperation> QueueSendAsync(
        GraphAccountSettings settings,
        GraphDraftRequest request,
        CancellationToken cancellationToken) =>
        QueueOutboundAsync(settings, MessageOperationKind.Send, request, cancellationToken);

    public Task<QueuedMailOperation> QueueDraftAsync(
        GraphAccountSettings settings,
        GraphDraftRequest request,
        CancellationToken cancellationToken) =>
        QueueOutboundAsync(settings, MessageOperationKind.SaveDraft, request, cancellationToken);

    private Task<QueuedMailOperation> QueueOutboundAsync(
        GraphAccountSettings settings, MessageOperationKind kind,
        GraphDraftRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(request);
        OutboundQueuePayloadAdmission.AdmitAccountId(settings.AccountId, cancellationToken);
        using var lists = OutboundQueuePayloadAdmission.Capture(
            request.From, request.To, request.Cc, request.Bcc,
            request.Subject, request.PlainTextBody, request.HtmlBody,
            request.ClientOperationId, request.Attachments,
            static attachment => new OutboundQueuePayloadAdmission.AttachmentFields(
                attachment.Id, attachment.FileName, attachment.ContentType, attachment.Content),
            static fields => new GraphAttachment(fields.Id!, fields.FileName!, fields.ContentType!, fields.Content!),
            requireAttachmentId: true, draftsFolderProviderPath: null,
            requireDraftsFolder: false, token: cancellationToken);
        // Serialize from the bounded private copy. QueueOperationAsync creates
        // the immutable JSON before returning its persistence task.
        var admitted = request with
        {
            To = lists.To, Cc = lists.Cc, Bcc = lists.Bcc,
            Attachments = lists.Attachments
        };
        cancellationToken.ThrowIfCancellationRequested();
        return QueueOperationAsync(settings, kind, null, admitted, cancellationToken);
    }

    public Task<QueuedMailOperation> QueueMoveAsync(
        GraphAccountSettings settings,
        string providerMessageId,
        string destinationFolderId,
        string? localMessageId,
        CancellationToken cancellationToken) =>
        QueueOperationAsync(
            settings,
            MessageOperationKind.Move,
            localMessageId,
            new GraphMoveOperation(providerMessageId, destinationFolderId),
            cancellationToken);

    public Task<QueuedMailOperation> QueueDeleteAsync(
        GraphAccountSettings settings,
        string providerMessageId,
        bool permanent,
        string? localMessageId,
        CancellationToken cancellationToken) =>
        QueueOperationAsync(
            settings,
            MessageOperationKind.Delete,
            localMessageId,
            new GraphDeleteOperation(providerMessageId, permanent),
            cancellationToken);

    public Task<QueuedMailOperation> QueueMarkReadAsync(
        GraphAccountSettings settings,
        string providerMessageId,
        bool isRead,
        string? localMessageId,
        CancellationToken cancellationToken) =>
        QueueOperationAsync(
            settings,
            isRead ? MessageOperationKind.MarkRead : MessageOperationKind.MarkUnread,
            localMessageId,
            new GraphReadOperation(providerMessageId, isRead),
            cancellationToken);

    public Task<QueuedMailOperation> QueueFlagAsync(
        GraphAccountSettings settings,
        string providerMessageId,
        bool isFlagged,
        string? localMessageId,
        CancellationToken cancellationToken) =>
        QueueOperationAsync(
            settings,
            isFlagged ? MessageOperationKind.Flag : MessageOperationKind.Unflag,
            localMessageId,
            new GraphFlagOperation(providerMessageId, isFlagged),
            cancellationToken);

    public Task<ProviderOperationReplaySummary> ReplayQueuedOperationsAsync(
        GraphAccountSettings settings, int limit, CancellationToken cancellationToken) =>
        RunReplayWithSelectedAccountWriterAsync(settings, limit, cancellationToken);

    public Task<ProviderOperationReplaySummary> ReplayWithWriterAsync(
        GraphAccountSettings settings, int limit, ProviderAccountWriterLease owner,
        CancellationToken cancellationToken) =>
        ReplayWithWriterCoreAsync(settings, limit, owner, cancellationToken);

    public Task<ProviderOperationReplaySummary> ReplayWithWriterAsync(
        GraphAccountSettings settings,int limit,ProviderAccountWriterLease owner,
        OriginalSubscriptionAccountCaptureContext completionCapture,CancellationToken cancellationToken)=>
        ReplayWithWriterCoreAsync(settings,limit,owner,cancellationToken,completionCapture);

    private async Task<ProviderOperationReplaySummary> RunReplayWithSelectedAccountWriterAsync(
        GraphAccountSettings settings, int limit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (queueCreationIdentityIssuer is not IGraphSelectedAccountAdmission selected)
            throw new InvalidOperationException("Microsoft replay requires selected current-account admission.");
        var owner = await selected.AcquireSelectedGraphAccountOwnerAsync(
            settings.AccountId, cancellationToken);
        ProviderOperationReplaySummary? result = null;
        Exception? primary = null;
        try { result = await ReplayWithWriterCoreAsync(settings, limit, owner, cancellationToken); }
        catch (Exception error) { primary = error; }
        try { await owner.DisposeAsync(); }
        catch (Exception cleanup)
        {
            if (primary is null)
            {
                var failure = new InvalidOperationException(
                    "Microsoft replay returned, but releasing account ownership failed. Review acknowledged work before retrying.",
                    cleanup);
                if (result is not null)
                {
                    failure.Data["AcknowledgedProcessed"] = result.Processed;
                    failure.Data["AcknowledgedSucceeded"] = result.Succeeded;
                    failure.Data["AcknowledgedFailed"] = result.Failed;
                    failure.Data["AcknowledgedConflicted"] = result.Conflicted;
                    failure.Data["AcknowledgedCompletedAt"] = result.CompletedAt;
                }
                throw failure;
            }
            try { primary.Data["AccountLeaseCleanupFailureType"] = cleanup.GetType().FullName; }
            catch { }
        }
        if (primary is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(primary).Throw();
        return result!;
    }

    private async Task<ProviderOperationReplaySummary> ReplayWithWriterCoreAsync(
        GraphAccountSettings settings, int limit, ProviderAccountWriterLease owner,
        CancellationToken cancellationToken,OriginalSubscriptionAccountCaptureContext? completionCapture=null)
    {
        if (queueCreationIdentityIssuer is not IGraphSelectedAccountAdmission selected)
            throw new InvalidOperationException("Microsoft replay requires selected current-account admission.");
        using var retained = await selected.AdmitAndRetainSelectedGraphAccountAsync(
            settings, owner, cancellationToken);
        return await ReplayQueuedOperationsCoreAsync(settings, limit, cancellationToken, owner,completionCapture);
    }

    private async Task<ProviderOperationReplaySummary> ReplayQueuedOperationsCoreAsync(
        GraphAccountSettings settings, int limit, CancellationToken cancellationToken, ProviderAccountWriterLease owner,
        OriginalSubscriptionAccountCaptureContext? completionCapture=null)
    {
        var localAccount = (await store.ListAccountsAsync(cancellationToken))
            .SingleOrDefault(account => string.Equals(account.Id, settings.AccountId, StringComparison.Ordinal));
        if (localAccount is null || !localAccount.IsEnabled ||
            localAccount.ProviderKind != MailProviderKind.MicrosoftGraph ||
            !string.Equals(localAccount.PrimaryAddress, settings.EmailAddress, StringComparison.Ordinal) ||
            !string.Equals(localAccount.AccountIncarnationId, settings.AccountIncarnationId, StringComparison.Ordinal))
            throw new InvalidOperationException("The Microsoft queue belongs to a different account incarnation.");
        if (settings.MicrosoftPrincipal is null ||
            string.IsNullOrWhiteSpace(settings.AccountIncarnationId))
            throw new InvalidOperationException(
                "Microsoft queued actions require a verified principal and account incarnation. Reconnect and rebind this account before retrying queued actions.");
        // A rejected cached token must reach the bounded per-claim refresh path.
        // Each claimed callback re-reads the token and verifies the complete
        // queued tenant, user, mailbox and account lifetime before provider work.
        var leaseOwner = OperationReplayLease.CreateOwner("graph", settings.AccountId);
        var replayLimit = Math.Max(1, limit);
        var processed = 0;
        var succeeded = 0;
        var failed = 0;

        if (store is IClaimedProviderCompletionStore { RequiresOwnedClaimedCompletion: true } completions)
        {
            if (queueCreationIdentityIssuer is not IRetainedQueueCreationIdentityIssuer completionIssuer)
                throw new InvalidOperationException("Selected replay requires actual retained completion ownership.");
            while (processed < replayLimit)
            {
                Func<ClaimedProviderCompletionContext,CancellationToken,Task> originalBody=async (completion,bodyCancellation)=>
                {
                    var counts=await ReplayOwnedClaimBodyAsync(settings,completion,bodyCancellation);
                    succeeded+=counts.Succeeded;failed+=counts.Failed;
                };
                var flight=completionCapture is null
                    ?completions.StartNextClaimedReplay(settings.AccountId,leaseOwner,replayLeaseOptions,completionIssuer,owner,originalBody,cancellationToken)
                    :completionCapture.StartNextClaimedReplay(completions,settings.AccountId,leaseOwner,replayLeaseOptions,completionIssuer,owner,originalBody,cancellationToken);
                if (!completions.OwnsClaimedCompletionOperation(flight))
                    throw new InvalidOperationException("Selected completion origin is unconfirmed.");
                ClaimedProviderCompletionResult? result = null; Exception? first = null;
                try { result = await flight.TakeResultAsync(); } catch (Exception error) { first = error; }
                try { await flight.CloseAsync(); } catch (Exception error) { first ??= result?.FirstFailure ?? error; }
                if(completionCapture is not null)
                    first=completionCapture.ObserveClosedOperationPreservingFailure(flight,result,first);
                if (first is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
                if (result is null || !result.ClaimSnapshotCommitted)
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(result?.FirstFailure ??
                        new InvalidOperationException("The actual claim observation is unconfirmed.")).Throw();
                if (!result.HadClaim) break;
                processed++;
                if (!result.TerminalCommitted || result.RetirementFailure is not null || result.BodyFailed)
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(result.FirstFailure ??
                        new InvalidOperationException("Selected completion is held.")).Throw();
            }
        }
        else
        {
        while (processed < replayLimit)
        {
            var claimedAt = DateTimeOffset.UtcNow;
            var operation = (await store.ClaimPendingOperationsAsync(
                    settings.AccountId,
                    1,
                    leaseOwner,
                    claimedAt,
                    claimedAt + replayLeaseOptions.Duration,
                    cancellationToken))
                .SingleOrDefault();
            if (operation is null)
            {
                break;
            }

            processed++;
            try
            {
                if (!string.Equals(operation.AccountId, settings.AccountId, StringComparison.Ordinal))
                    throw new OperationReplayLeaseLostException(operation.Id);
                await OperationReplayLeaseRunner.RunAsync(
                    store,
                    operation,
                    leaseOwner,
                    replayLeaseOptions,
                    async providerCancellation =>
                    {
                        // A token can rotate between claims. Re-read it before
                        // observing identity and issuing either provider callback.
                        var accessToken = await ReadAccessTokenAsync(settings, providerCancellation);
                        _ = await ReplayOrVerifyWithAuthenticationRecoveryAsync(
                            settings,
                            accessToken,
                            operation,
                            providerCancellation);
                    },
                    cancellationToken);
                if (await store.MarkClaimedOperationCompletedAsync(
                        operation.Id,
                        leaseOwner,
                        DateTimeOffset.UtcNow,
                        cancellationToken))
                {
                    succeeded++;
                }
                else
                {
                    throw new OperationReplayLeaseLostException(operation.Id);
                }
            }
            catch (OperationReplayLeaseLostException)
            {
                var reason = OperationReplayRecovery.RequiresManualReview(operation.Kind)
                    ? OperationReplayRecovery.ReviewReason(operation.Kind)
                    : "Tapal could not verify this queued action’s local message owner, provider item, or replay lease. Review it before retrying.";
                if (!await store.MarkClaimedOperationRequiresReviewAsync(
                        operation.Id, leaseOwner, reason, DateTimeOffset.UtcNow, CancellationToken.None))
                {
                    // The expired-claim quarantine may hold it, but this
                    // worker has not proved that disposition.
                    throw;
                }

                failed++;
            }
            catch (OAuthReconnectRequiredException exception)
            {
                if (!await store.MarkClaimedOperationFailedAsync(
                        operation,
                        leaseOwner,
                        "Microsoft sign-in needs to be renewed before Tapal retries this queued action.",
                        DateTimeOffset.UtcNow,
                        CancellationToken.None))
                {
                    throw new OperationReplayLeaseLostException(operation.Id, exception);
                }

                throw;
            }
            catch (GraphDraftScopeHeldException exception)
            {
                if (!await store.MarkClaimedOperationRequiresReviewAsync(
                        operation.Id, leaseOwner, exception.Message, DateTimeOffset.UtcNow,
                        CancellationToken.None))
                    throw new OperationReplayLeaseLostException(operation.Id, exception);
                failed++;
            }
            catch (ProviderMessageNotFoundException exception) when (
                !OperationReplayRecovery.RequiresManualReview(operation.Kind))
            {
                // Graph's ordinary message ID can change after MOVE. A 404 on
                // the queued ID proves neither the requested state nor DELETE.
                // Keep the original payload for explicit identity review.
                if (!await store.MarkClaimedOperationRequiresReviewAsync(
                        operation.Id,
                        leaseOwner,
                        MissingGraphMessageReviewReason(operation.Kind),
                        DateTimeOffset.UtcNow,
                        CancellationToken.None))
                {
                    throw new OperationReplayLeaseLostException(operation.Id, exception);
                }

                failed++;
            }
            catch (GraphCategoryStateResponseException exception)
            {
                // A prior attempt may have changed this message, but the
                // category state used to verify it cannot be trusted. Keep
                // the queued payload and stop automatic retries.
                if (!await store.MarkClaimedOperationRequiresReviewAsync(
                        operation.Id,
                        leaseOwner,
                        "Microsoft Graph returned incomplete, malformed, or oversized message category state. Review this queued label action before retrying it.",
                        DateTimeOffset.UtcNow,
                        CancellationToken.None))
                {
                    // Another disposition now owns the row. Never report this
                    // failed write as a durable review hold.
                    throw new OperationReplayLeaseLostException(operation.Id, exception);
                }

                failed++;
            }
            catch (ProviderDestinationNotFoundException exception) when (
                !OperationReplayRecovery.RequiresManualReview(operation.Kind))
            {
                if (!await store.MarkClaimedOperationConflictAsync(
                        operation.Id,
                        leaseOwner,
                        OperationReplayRecovery.ConflictReason(operation.Kind),
                        DateTimeOffset.UtcNow,
                        CancellationToken.None))
                {
                    throw new OperationReplayLeaseLostException(operation.Id, exception);
                }
            }
            catch (GraphRateLimitException exception) when (!IsTrackedGraphSend(operation))
            {
                if (!await store.MarkClaimedOperationFailedAsync(
                        operation,
                        leaseOwner,
                        ActionableProviderError("Microsoft Graph", exception),
                        DateTimeOffset.UtcNow,
                        cancellationToken))
                {
                    throw new OperationReplayLeaseLostException(operation.Id, exception);
                }

                failed++;
            }
            catch (Exception exception) when (
                OperationReplayRecovery.RequiresManualReview(operation.Kind) &&
                exception is not OperationCanceledException &&
                exception is not ProviderOperationRejectedException)
            {
                if (!await store.MarkClaimedOperationRequiresReviewAsync(
                        operation.Id,
                        leaseOwner,
                        OperationReplayRecovery.ReviewReason(operation.Kind),
                        DateTimeOffset.UtcNow,
                        cancellationToken))
                {
                    throw new OperationReplayLeaseLostException(operation.Id, exception);
                }

                failed++;
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                if (!await store.MarkClaimedOperationFailedAsync(
                        operation,
                        leaseOwner,
                        ActionableProviderError("Microsoft Graph", exception),
                        DateTimeOffset.UtcNow,
                        cancellationToken))
                {
                    throw new OperationReplayLeaseLostException(operation.Id, exception);
                }

                failed++;
            }
        }

        }

        var unresolvedConflicts = await store.CountOperationConflictsAsync(
            settings.AccountId,
            cancellationToken);
        var hasHeldReview = await store.HasReviewRequiredOperationsAsync(
            settings.AccountId, cancellationToken);
        return new ProviderOperationReplaySummary(
            Processed: processed,
            Succeeded: succeeded,
            Failed: failed,
            CompletedAt: DateTimeOffset.UtcNow,
            Conflicted: unresolvedConflicts,
            HasHeldReview: hasHeldReview);
    }

    private async Task ReplayOrVerifyOperationAsync(
        GraphAccountSettings settings,
        string accessToken,
        QueuedMailOperation operation,
        CancellationToken cancellationToken)
    {
        OperationReplayCompletionFlight.RequireOriginalSubscriptionReadSource(store,operation);
        // The claimed SQL row must carry the identity observed when it was
        // created. A legacy/null or different principal cannot reach a Graph
        // state read or mutation, even after an authentication refresh.
        await RequireGraphReplayCreationIdentityAsync(
            settings, accessToken, operation, cancellationToken);

        if (OperationReplayRecovery.RequiresProviderStateVerification(operation))
        {
            var match = await OperationReplayCompletionFlight.ObserveSubscriptionMoveRecoveryStateAsync(
                store, operation, token => MatchProviderStateAsync(settings, accessToken, operation, token),
                cancellationToken);
            if (match == ProviderOperationStateMatch.Applied)
            {
                OperationReplayCompletionFlight.Record(ClaimedProviderObservation.RecoveredApplied);
                return;
            }

            if (match == ProviderOperationStateMatch.Unknown)
            {
                throw new ProviderOperationStateVerificationException("Microsoft Graph", operation.Id);
            }

            // The state read awaited Graph; reobserve before a later mutation.
            await RequireGraphReplayCreationIdentityAsync(
                settings, accessToken, operation, cancellationToken);
        }

        await OperationReplayCompletionFlight.VerifyRequiredSubscriptionReadBeforeMoveAsync(
            store, operation, async (source, token) =>
            {
                if (client is not IGraphOperationStateClient stateClient) return false;
                var state = await stateClient.GetMessageStateAsync(settings, accessToken,
                    source.ProviderMessageId, token).ConfigureAwait(false);
                return state.Exists && state.HasPositiveReadObservation && state.IsRead &&
                    string.Equals(state.FolderId, source.FolderProviderPath, StringComparison.Ordinal);
            }, cancellationToken).ConfigureAwait(false);
        await ReplayOperationAsync(settings, accessToken, operation, cancellationToken);
    }

    private async Task RequireGraphReplayCreationIdentityAsync(
        GraphAccountSettings settings,
        string accessToken,
        QueuedMailOperation operation,
        CancellationToken cancellationToken)
    {
        if (operation.CreationIdentity is null)
            throw new OperationReplayLeaseLostException(operation.Id);
        QueueCreationIdentity currentIdentity;
        try
        {
            currentIdentity = await RequireGraphQueueCreationIdentityAsync(
                settings, accessToken, cancellationToken);
        }
        catch (ProviderAuthenticationRejectedException)
        {
            throw;
        }
        catch (InvalidOperationException exception)
        {
            throw new OperationReplayLeaseLostException(operation.Id, exception);
        }
        if (operation.CreationIdentity != currentIdentity)
            throw new OperationReplayLeaseLostException(operation.Id);
    }

    private async Task<string> ReplayOrVerifyWithAuthenticationRecoveryAsync(
        GraphAccountSettings settings,
        string accessToken,
        QueuedMailOperation operation,
        CancellationToken cancellationToken)
    {
        try
        {
            await ReplayOrVerifyOperationAsync(settings, accessToken, operation, cancellationToken);
            return accessToken;
        }
        catch (ProviderAuthenticationRejectedException exception)
        {
            // Marked sends retain their original phase. Re-entering the whole
            // create/send method after an authentication response could repeat
            // a remote mutation; renewal is a separate explicit review.
            if (IsTrackedGraphSend(operation, cancellationToken))
                throw new GraphTrackedSendHeldException(exception);
            if (oauthAccessTokenProvider is null)
            {
                throw new OAuthReconnectRequiredException(
                    "microsoft-graph",
                    "Microsoft Graph rejected the saved sign-in session. Sign in again before Tapal retries queued actions.",
                    exception);
            }

            var refreshedAccessToken = await oauthAccessTokenProvider.RefreshRejectedAccessTokenAsync(
                "microsoft-graph",
                settings.CredentialSecretName,
                accessToken,
                cancellationToken);
            try
            {
                await RequireGraphPrincipalAsync(settings, refreshedAccessToken, cancellationToken);
                await ReplayOrVerifyOperationAsync(
                    settings,
                    refreshedAccessToken,
                    operation,
                    cancellationToken);
                return refreshedAccessToken;
            }
            catch (ProviderAuthenticationRejectedException refreshedException)
            {
                throw new OAuthReconnectRequiredException(
                    "microsoft-graph",
                    "Microsoft Graph rejected the renewed sign-in session. Sign in again before Tapal retries queued actions.",
                    refreshedException);
            }
        }
    }

    private async Task<ProviderOperationStateMatch> MatchProviderStateAsync(
        GraphAccountSettings settings,
        string accessToken,
        QueuedMailOperation operation,
        CancellationToken cancellationToken)
    {
        if (client is not IGraphOperationStateClient stateClient)
        {
            return ProviderOperationStateMatch.Unknown;
        }

        var messageId = operation.Kind switch
        {
            MessageOperationKind.Move or MessageOperationKind.Restore or MessageOperationKind.Archive =>
                ToGraphMoveOperation(operation).MessageId,
            MessageOperationKind.Delete => ToGraphDeleteOperation(operation).MessageId,
            MessageOperationKind.MarkRead or MessageOperationKind.MarkUnread => ToGraphReadOperation(operation).MessageId,
            MessageOperationKind.Flag or MessageOperationKind.Unflag => ToGraphFlagOperation(operation).MessageId,
            MessageOperationKind.ApplyLabel or MessageOperationKind.RemoveLabel =>
                DeserializeProviderNeutral<LabelMailOperation>(operation).Message.ProviderMessageId,
            _ => string.Empty
        };
        if (string.IsNullOrWhiteSpace(messageId))
        {
            return ProviderOperationStateMatch.Unknown;
        }

        var state = operation.Kind is MessageOperationKind.ApplyLabel or MessageOperationKind.RemoveLabel
            ? await ReadCategoryStateAsync(stateClient, settings, accessToken, messageId, cancellationToken)
            : await stateClient.GetMessageStateAsync(settings, accessToken, messageId, cancellationToken);
        if (!state.Exists)
        {
            throw new ProviderMessageNotFoundException("microsoft-graph", "Microsoft Graph");
        }

        var applied = operation.Kind switch
        {
            MessageOperationKind.Move or MessageOperationKind.Restore or MessageOperationKind.Archive =>
                string.Equals(
                    state.FolderId,
                    ToGraphMoveOperation(operation).DestinationFolderId,
                    StringComparison.Ordinal),
            MessageOperationKind.Delete =>
                !ToGraphDeleteOperation(operation).Permanent &&
                string.Equals(state.FolderId, "deleteditems", StringComparison.OrdinalIgnoreCase),
            MessageOperationKind.MarkRead or MessageOperationKind.MarkUnread =>
                state.IsRead == ToGraphReadOperation(operation).IsRead,
            MessageOperationKind.Flag or MessageOperationKind.Unflag =>
                state.IsFlagged == ToGraphFlagOperation(operation).IsFlagged,
            MessageOperationKind.ApplyLabel =>
                state.CategoryIds.Contains(
                    DeserializeProviderNeutral<LabelMailOperation>(operation).LabelProviderPath,
                    StringComparer.Ordinal),
            MessageOperationKind.RemoveLabel =>
                !state.CategoryIds.Contains(
                    DeserializeProviderNeutral<LabelMailOperation>(operation).LabelProviderPath,
                    StringComparer.Ordinal),
            _ => false
        };
        if(applied && OperationReplayRecovery.IsSubscriptionRead(operation))
            OperationReplayCompletionFlight.RecordOriginalSubscriptionReadObservation(operation,MailSubscriptionReadProviderObservation.PresentRead);
        return applied ? ProviderOperationStateMatch.Applied : ProviderOperationStateMatch.NotApplied;
    }

    private async Task ReplayOperationAsync(
        GraphAccountSettings settings,
        string accessToken,
        QueuedMailOperation operation,
        CancellationToken cancellationToken)
    {
        switch (operation.Kind)
        {
            case MessageOperationKind.Send:
                if (IsTrackedGraphSend(operation, cancellationToken))
                {
                    await ReplayTrackedGraphSendAsync(settings, accessToken, operation, cancellationToken);
                    break;
                }
                var sendIdentity = ProviderOperationIdentity.FromQueueOperation(operation.Id);
                var send = (await Task.Run(
                    () => ToGraphDraftRequest(DeserializeProviderNeutral<SendMailRequest>(operation, cancellationToken)),
                    cancellationToken)) with
                {
                    ClientOperationId = sendIdentity
                };
                try
                {
                    // Payload decoding awaited a worker; reobserve the exact
                    // queued principal immediately before sending.
                    await RequireGraphReplayCreationIdentityAsync(
                        settings, accessToken, operation, cancellationToken);
                    var sendResult = await client.SendAsync(settings, accessToken, send, cancellationToken);
                    // The durable queue completion records only the actual
                    // transport acknowledgement, never delivery or Sent proof.
                    OperationReplayCompletionFlight.Record(sendResult.Accepted ? ClaimedProviderObservation.Acknowledged : ClaimedProviderObservation.Rejected);
                    if (!sendResult.Accepted)
                    {
                        var rejected = new ProviderOperationRejectedException(sendResult.ErrorMessage ?? "Microsoft Graph did not accept the Send request.");
                        OperationReplayCompletionFlight.RecordFailure(rejected);
                        throw rejected;
                    }
                }
                catch (Exception error)
                {
                    OperationReplayCompletionFlight.RecordFailure(error);
                    throw;
                }
                finally { ClearDraftAttachmentBytes(send); }

                break;

            case MessageOperationKind.SaveDraft:
                // Historical Graph draft rows used a direct request shape.
                // Admit either exact shape before any DTO/base64 allocation.
                var draftIdentity = ProviderOperationIdentity.FromQueueOperation(operation.Id);
                var draft = (await Task.Run(() =>
                    QueuedOutboundPayloadAdmission.Admit(operation, cancellationToken) == QueuedOutboundPayloadShape.NeutralDraft
                        ? ToGraphDraftRequest(DeserializeProviderNeutral<SaveDraftOperation>(operation, cancellationToken).Draft)
                        : Deserialize<GraphDraftRequest>(operation), cancellationToken)) with
                    {
                        ClientOperationId = draftIdentity
                    };
                try
                {
                    // The original OAuth owner observes the exact selected
                    // token; recheck this queued principal after that await.
                    await ObserveGraphDraftScopeAsync(settings, accessToken, cancellationToken);
                    await RequireGraphReplayCreationIdentityAsync(
                        settings, accessToken, operation, cancellationToken);
                    await client.CreateDraftAsync(settings, accessToken, draft, cancellationToken);
                    OperationReplayCompletionFlight.Record(ClaimedProviderObservation.Acknowledged);
                }
                catch (Exception error)
                {
                    OperationReplayCompletionFlight.RecordFailure(error);
                    throw;
                }
                finally { ClearDraftAttachmentBytes(draft); }
                break;

            case MessageOperationKind.Move:
            case MessageOperationKind.Restore:
            case MessageOperationKind.Archive:
                OperationReplayCompletionFlight.RequireKnownSubscriptionReadBeforeMove(store, operation);
                await client.MoveAsync(
                    settings,
                    accessToken,
                    ToGraphMoveOperation(operation),
                    cancellationToken);
                OperationReplayCompletionFlight.Record(ClaimedProviderObservation.Acknowledged);
                break;

            case MessageOperationKind.Delete:
                OperationReplayCompletionFlight.RequireKnownSubscriptionReadBeforeMove(store, operation);
                await client.DeleteAsync(
                    settings,
                    accessToken,
                    ToGraphDeleteOperation(operation),
                    cancellationToken);
                OperationReplayCompletionFlight.Record(ClaimedProviderObservation.Acknowledged);
                break;

            case MessageOperationKind.MarkRead:
            case MessageOperationKind.MarkUnread:
                await client.SetReadAsync(
                    settings,
                    accessToken,
                    ToGraphReadOperation(operation),
                    cancellationToken);
                if(OperationReplayRecovery.IsSubscriptionRead(operation))
                    OperationReplayCompletionFlight.RecordOriginalSubscriptionReadObservation(operation,MailSubscriptionReadProviderObservation.Acknowledged);
                OperationReplayCompletionFlight.Record(ClaimedProviderObservation.Acknowledged);
                break;

            case MessageOperationKind.Flag:
            case MessageOperationKind.Unflag:
                await client.SetFlagAsync(
                    settings,
                    accessToken,
                    ToGraphFlagOperation(operation),
                    cancellationToken);
                OperationReplayCompletionFlight.Record(ClaimedProviderObservation.Acknowledged);
                break;

            case MessageOperationKind.ApplyLabel:
            case MessageOperationKind.RemoveLabel:
                await ReplayCategoryMutationAsync(settings, accessToken, operation, cancellationToken);
                break;

            default:
                throw new NotSupportedException($"Operation kind '{operation.Kind}' is not supported by Microsoft Graph replay.");
        }
    }

    private async Task<string> ReadAccessTokenAsync(
        GraphAccountSettings settings,
        CancellationToken cancellationToken)
    {
        HostOAuthInteractiveCapability.RequireProviderAccess(cancellationToken);
        if (oauthAccessTokenProvider is not null)
        {
            return await oauthAccessTokenProvider.GetAccessTokenAsync(
                "microsoft-graph",
                settings.CredentialSecretName,
                cancellationToken);
        }

        var token = await secretStore.ReadAsync(settings.CredentialSecretName, cancellationToken);
        if (string.IsNullOrWhiteSpace(token))
        {
            throw new InvalidOperationException($"Missing OAuth token '{settings.CredentialSecretName}' for Microsoft Graph account {settings.DisplayName}.");
        }

        return token;
    }

    private static void RequireBoundGraphSettings(GraphAccountSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        try
        {
            // Use the same canonical principal and incarnation admission as Graph queue creation.
            _ = CanonicalGraphQueueCreationIdentity(settings);
        }
        catch (InvalidOperationException error)
        {
            throw new InvalidOperationException("The Microsoft account principal is not admitted for this sync.", error);
        }
    }

    private async Task RequireGraphPrincipalAsync(GraphAccountSettings settings, string accessToken,
        CancellationToken cancellationToken)
    {
        RequireBoundGraphSettings(settings);
        await RequireGraphTokenPrincipalAsync(settings, accessToken,
            CanonicalGraphQueueCreationIdentity(settings), cancellationToken);
    }

    private Task<QueuedMailOperation> QueueOperationAsync<TPayload>(
        GraphAccountSettings settings,
        MessageOperationKind kind,
        string? localMessageId,
        TPayload payload,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        cancellationToken.ThrowIfCancellationRequested();
        // This must finish before QueueOutboundAsync disposes and clears its
        // private attachment copy. Identity observation happens afterward.
        var serializedPayload = GraphJsonSerializer.Serialize(payload);
        if (kind is MessageOperationKind.Send or MessageOperationKind.SaveDraft)
            OutboundQueuePayloadAdmission.VerifySerializedLength(serializedPayload, cancellationToken);
        return EnqueueVerifiedGraphOperationAsync(
            settings, kind, localMessageId, serializedPayload, cancellationToken);
    }

    private async Task<QueuedMailOperation> EnqueueVerifiedGraphOperationAsync(
        GraphAccountSettings settings,
        MessageOperationKind kind,
        string? localMessageId,
        string serializedPayload,
        CancellationToken cancellationToken)
    {
        if (queueCreationIdentityIssuer is not IRetainedQueueCreationIdentityIssuer issuer)
            throw new InvalidOperationException(
                "Microsoft Graph queue creation requires a retained current-account admission.");
        var canonicalIdentity = CanonicalGraphQueueCreationIdentity(settings);
        await using var admission = await issuer.AcquireSameCurrentAdmissionAsync(
            canonicalIdentity, settings.CredentialSecretName, settings.WriterGeneration,
            cancellationToken);
        if (issuer is not IGraphSelectedAccountAdmission selected)
            throw new InvalidOperationException(
                "Microsoft queue creation requires exact selected-principal admission.");
        await selected.RequireExactSelectedGraphQueuePrincipalAsync(
            settings, admission, cancellationToken);
        var creationIdentity = admission.Identity;
        var operation = new QueuedMailOperation(
            Id: $"{kind.ToString().ToLowerInvariant()}-{Guid.NewGuid():N}",
            Kind: kind,
            AccountId: settings.AccountId,
            MessageId: localMessageId,
            CreatedAt: DateTimeOffset.UtcNow,
            SerializedPayload: serializedPayload,
            AttemptCount: 0)
        {
            CreationIdentity = creationIdentity
        };
        return await store.EnqueueOperationAsync(operation, admission, cancellationToken);
    }

    private async Task<QueueCreationIdentity> RequireGraphQueueCreationIdentityAsync(
        GraphAccountSettings settings,
        string accessToken,
        CancellationToken cancellationToken)
    {
        var creationIdentity = CanonicalGraphQueueCreationIdentity(settings);
        await RequireCurrentGraphQueueAccountAsync(creationIdentity, cancellationToken);

        await RequireGraphTokenPrincipalAsync(
            settings, accessToken, creationIdentity, cancellationToken);

        // This second local read narrows the observation/enqueue race. The SQL
        // enqueue gate still has to compare inside BEGIN IMMEDIATE.
        await RequireCurrentGraphQueueAccountAsync(creationIdentity, cancellationToken);
        return creationIdentity;
    }

    private async Task RequireGraphTokenPrincipalAsync(
        GraphAccountSettings settings, string accessToken,
        QueueCreationIdentity creationIdentity, CancellationToken cancellationToken)
    {
        if (client is not IGraphMailboxIdentityObservationClient mailboxObserver)
            throw new InvalidOperationException(
                "Microsoft account work requires a fresh mailbox identity observation.");

        // Both observations use the same immutable token string that will be
        // passed to subsequent provider work.
        var mailbox = await mailboxObserver.ObserveCurrentMailboxIdentityAsync(
            accessToken, cancellationToken);
        if (mailbox.Issue == GraphMailboxIdentityObservationIssue.AuthorizationUnavailable)
            throw new ProviderAuthenticationRejectedException("microsoft-graph", "Microsoft Graph");
        if (mailbox.Outcome != GraphMailboxIdentityObservationOutcome.Observed ||
            mailbox.Issue != GraphMailboxIdentityObservationIssue.None ||
            !Guid.TryParseExact(mailbox.ProviderUserId, "D", out var mailboxUser) ||
            mailboxUser == Guid.Empty ||
            !string.Equals(mailboxUser.ToString("D"), creationIdentity.PrincipalSubject,
                StringComparison.Ordinal) ||
            !string.Equals(mailbox.Mail, creationIdentity.PrimaryAddress,
                StringComparison.Ordinal))
            throw new InvalidOperationException(
                "The current Microsoft mailbox identity does not match the selected account.");

        var principal = settings.MicrosoftPrincipal!;
        if (creationIdentity.PrincipalTenantId == MicrosoftOAuthPrincipal.ConsumerTenantId)
        {
            // /organization does not serve delegated personal accounts. The
            // subject was captured from this app's tenant-qualified, nonce- and
            // audience-checked code-exchange ID token. Microsoft defines it as
            // pairwise across app, tenant and user; UserInfo must return that
            // exact subject for the same bearer used by /me and the action.
            // A legacy saved principal without it stays held.
            if (!principal.HasValidPairwiseSubject() ||
                client is not IGraphUserInfoSubjectObservationClient userInfoObserver)
                throw new InvalidOperationException(
                    "Microsoft personal account work requires a saved pairwise sign-in subject and UserInfo observation.");
            var userInfo = await userInfoObserver.ObserveUserInfoSubjectAsync(
                accessToken, cancellationToken);
            if (userInfo.Issue == GraphTenantUserObservationIssue.AuthorizationUnavailable)
                throw new ProviderAuthenticationRejectedException("microsoft-graph", "Microsoft Graph");
            if (!userInfo.IsObserved ||
                !string.Equals(userInfo.PairwiseSubject, principal.PairwiseSubject,
                    StringComparison.Ordinal))
                throw new InvalidOperationException(
                    "The current Microsoft token does not match the selected personal-account subject.");
        }
        else
        {
            if (client is not IGraphTenantUserObservationClient tenantObserver)
                throw new InvalidOperationException(
                    "Microsoft account work requires a fresh tenant/user observation.");
            var tenantUser = await tenantObserver.ObserveTenantUserAsync(
                accessToken, cancellationToken);
            if (tenantUser.Issue == GraphTenantUserObservationIssue.AuthorizationUnavailable)
                throw new ProviderAuthenticationRejectedException("microsoft-graph", "Microsoft Graph");
            if (!tenantUser.IsObserved ||
                !string.Equals(tenantUser.TenantId, creationIdentity.PrincipalTenantId,
                    StringComparison.Ordinal) ||
                !string.Equals(tenantUser.UserObjectId, creationIdentity.PrincipalSubject,
                    StringComparison.Ordinal))
                throw new InvalidOperationException(
                    "The current Microsoft token does not match the selected tenant and user.");
        }
    }

    private async Task RequireCurrentGraphQueueAccountAsync(
        QueueCreationIdentity creationIdentity,
        CancellationToken cancellationToken)
    {
        var localAccount = (await store.ListAccountsAsync(cancellationToken))
            .SingleOrDefault(account => string.Equals(
                account.Id, creationIdentity.AccountId, StringComparison.Ordinal));
        if (localAccount is null || !localAccount.IsEnabled ||
            localAccount.ProviderKind != creationIdentity.ProviderKind ||
            !string.Equals(localAccount.PrimaryAddress, creationIdentity.PrimaryAddress,
                StringComparison.Ordinal) ||
            !string.Equals(localAccount.AccountIncarnationId,
                creationIdentity.AccountIncarnationId, StringComparison.Ordinal))
            throw new InvalidOperationException(
                "The Microsoft queued action no longer belongs to the current local account.");
    }

    private static QueueCreationIdentity CanonicalGraphQueueCreationIdentity(
        GraphAccountSettings settings)
    {
        var principal = settings.MicrosoftPrincipal;
        if (string.IsNullOrWhiteSpace(settings.AccountId) ||
            settings.AccountId.Length > 512 ||
            string.IsNullOrWhiteSpace(settings.EmailAddress) ||
            settings.EmailAddress.Length > 320 ||
            !Guid.TryParseExact(settings.AccountIncarnationId, "N", out var incarnation) ||
            incarnation == Guid.Empty ||
            !string.Equals(settings.AccountIncarnationId, incarnation.ToString("N"),
                StringComparison.Ordinal) ||
            principal is null ||
            !Guid.TryParseExact(principal.TenantId, "D", out var tenant) ||
            tenant == Guid.Empty ||
            !string.Equals(principal.TenantId, tenant.ToString("D"),
                StringComparison.Ordinal) ||
            !Guid.TryParseExact(principal.UserObjectId, "D", out var user) ||
            user == Guid.Empty ||
            !string.Equals(principal.UserObjectId, user.ToString("D"),
                StringComparison.Ordinal) ||
            !string.Equals(principal.Issuer,
                $"https://login.microsoftonline.com/{tenant:D}/v2.0",
                StringComparison.Ordinal) ||
            (principal.TenantId == MicrosoftOAuthPrincipal.ConsumerTenantId &&
             !principal.HasValidPairwiseSubject()))
            throw new InvalidOperationException(
                "Microsoft queued actions require a canonical saved principal and account incarnation.");

        return new QueueCreationIdentity(
            settings.AccountId,
            incarnation.ToString("N"),
            MailProviderKind.MicrosoftGraph,
            settings.EmailAddress,
            principal.Issuer,
            principal.UserObjectId,
            principal.TenantId);
    }

    private static GraphDraftRequest ToGraphDraftRequest(SendMailRequest request) =>
        new(
            request.From,
            request.To,
            request.Cc,
            request.Bcc,
            request.Subject,
            request.PlainTextBody,
            request.HtmlBody,
            request.Attachments
                .Select(attachment => new GraphAttachment(
                    Id: string.Empty,
                    attachment.FileName,
                    attachment.ContentType,
                    attachment.Content))
                .ToArray(),
            request.ClientOperationId);

    private static void ClearDraftAttachmentBytes(GraphDraftRequest request)
    {
        foreach (var attachment in request.Attachments)
            if (attachment?.Content is { } content) CryptographicOperations.ZeroMemory(content);
    }

    private static GraphMoveOperation ToGraphMoveOperation(QueuedMailOperation operation)
    {
        if (!PayloadHasProperty(operation, "Message"))
        {
            return Deserialize<GraphMoveOperation>(operation);
        }

        return operation.Kind == MessageOperationKind.Archive
            ? ToGraphMoveOperation(DeserializeProviderNeutral<ArchiveMailOperation>(operation))
            : ToGraphMoveOperation(DeserializeProviderNeutral<MoveMailOperation>(operation));
    }

    private static GraphMoveOperation ToGraphMoveOperation(MoveMailOperation operation) =>
        new(operation.Message.ProviderMessageId, operation.DestinationFolderProviderPath);

    private static GraphMoveOperation ToGraphMoveOperation(ArchiveMailOperation operation) =>
        new(operation.Message.ProviderMessageId, operation.ArchiveFolderProviderPath);

    private static GraphDeleteOperation ToGraphDeleteOperation(QueuedMailOperation operation)
    {
        if (!PayloadHasProperty(operation, "Message"))
        {
            return Deserialize<GraphDeleteOperation>(operation);
        }

        var delete = DeserializeProviderNeutral<DeleteMailOperation>(operation);
        return new GraphDeleteOperation(delete.Message.ProviderMessageId, delete.Permanent);
    }

    private static GraphReadOperation ToGraphReadOperation(QueuedMailOperation operation)
    {
        if (!PayloadHasProperty(operation, "Message"))
        {
            return Deserialize<GraphReadOperation>(operation);
        }

        var read = DeserializeProviderNeutral<MarkReadMailOperation>(operation);
        return new GraphReadOperation(read.Message.ProviderMessageId, read.IsRead);
    }

    private static GraphFlagOperation ToGraphFlagOperation(QueuedMailOperation operation)
    {
        if (!PayloadHasProperty(operation, "Message"))
        {
            return Deserialize<GraphFlagOperation>(operation);
        }

        var flag = DeserializeProviderNeutral<FlagMailOperation>(operation);
        return new GraphFlagOperation(flag.Message.ProviderMessageId, flag.IsFlagged);
    }

    private async Task ReplayCategoryMutationAsync(
        GraphAccountSettings settings,
        string accessToken,
        QueuedMailOperation operation,
        CancellationToken cancellationToken)
    {
        var label = DeserializeProviderNeutral<LabelMailOperation>(operation);
        if (client is not IGraphOperationStateClient stateClient)
        {
            throw new ProviderOperationStateVerificationException("Microsoft Graph", operation.Id);
        }

        // Categories are message state. Fetching expanded attachments and raw
        // MIME here made a small label change depend on the entire message size.
        var state = await ReadCategoryStateAsync(
            stateClient,
            settings,
            accessToken,
            label.Message.ProviderMessageId,
            cancellationToken);
        if (!state.Exists)
        {
            throw new ProviderMessageNotFoundException("microsoft-graph", "Microsoft Graph");
        }

        var categories = state.CategoryIds
            .Where(category => !string.IsNullOrWhiteSpace(category))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (operation.Kind == MessageOperationKind.ApplyLabel)
        {
            if (!categories.Contains(label.LabelProviderPath, StringComparer.Ordinal))
            {
                categories.Add(label.LabelProviderPath);
            }
        }
        else
        {
            categories.RemoveAll(category => string.Equals(category, label.LabelProviderPath, StringComparison.Ordinal));
        }

        // The category state read also awaited Graph; check the exact queued
        // principal again before the category write.
        await RequireGraphReplayCreationIdentityAsync(
            settings, accessToken, operation, cancellationToken);
        await client.SetCategoriesAsync(
            settings,
            accessToken,
            new GraphCategoryUpdateOperation(label.Message.ProviderMessageId, categories),
            cancellationToken);
        OperationReplayCompletionFlight.Record(ClaimedProviderObservation.Acknowledged);
    }

    private static async Task<GraphMessageState> ReadCategoryStateAsync(
        IGraphOperationStateClient stateClient,
        GraphAccountSettings settings,
        string accessToken,
        string messageId,
        CancellationToken cancellationToken)
    {
        try
        {
            var state = await stateClient.GetMessageStateAsync(
                settings, accessToken, messageId, cancellationToken);
            if (state.Exists &&
                (!state.HasExplicitCategoryArray ||
                 state.CategoryIds is null ||
                 state.CategoryIds.Any(string.IsNullOrWhiteSpace)))
            {
                throw new InvalidDataException(
                    "Microsoft Graph message state did not include an explicit, valid categories array.");
            }

            return state;
        }
        catch (InvalidDataException error)
        {
            throw new GraphCategoryStateResponseException(error);
        }
    }

    private sealed class GraphCategoryStateResponseException : InvalidOperationException
    {
        public GraphCategoryStateResponseException(InvalidDataException innerException)
            : base("Microsoft Graph returned untrusted message category state.", innerException)
        {
        }
    }

    private static TPayload Deserialize<TPayload>(QueuedMailOperation operation)
    {
        var payload = GraphJsonSerializer.Deserialize<TPayload>(operation.SerializedPayload);
        return payload ?? throw new InvalidOperationException($"Operation '{operation.Id}' has an invalid Microsoft Graph payload.");
    }

    private static TPayload DeserializeProviderNeutral<TPayload>(
        QueuedMailOperation operation, CancellationToken cancellationToken = default) =>
        ProviderNeutralMailOperationPayloads.Deserialize<TPayload>(operation, cancellationToken);

    private static bool PayloadHasProperty(QueuedMailOperation operation, string propertyName)
    {
        using var document = JsonDocument.Parse(operation.SerializedPayload);
        return document.RootElement.ValueKind == JsonValueKind.Object &&
            document.RootElement.TryGetProperty(propertyName, out _);
    }

    private static string MissingGraphMessageReviewReason(MessageOperationKind kind) =>
        $"Microsoft Graph could not verify this queued {kind} action using its saved message ID. " +
        "A move, deletion, or missing destination may explain the response; Tapal cannot confirm whether the action applied. " +
        "Review the message and queued action before retrying or discarding it.";

    private static MailAccount ToAccount(GraphAccountSettings settings) =>
        new(settings.AccountId, settings.DisplayName, settings.EmailAddress, MailProviderKind.MicrosoftGraph, true)
        { AccountIncarnationId = settings.AccountIncarnationId,
          InitialSpecialFolderPolicy = settings.InitialSpecialFolderPolicy ?? MailSpecialFolderViewPolicy.NewInstall,
          InitialSpecialFolderBaselineNewInstall = settings.InitialSpecialFolderBaselineNewInstall ??
              (settings.InitialSpecialFolderPolicy is null) };

    private static MailFolder ToFolder(GraphAccountSettings settings, GraphMailFolder folder) =>
        new(
            Id: FolderId(settings, folder.Id),
            AccountId: settings.AccountId,
            Name: folder.DisplayName,
            Kind: folder.Kind,
            ProviderPath: folder.Id,
            TotalCount: folder.TotalCount,
            UnreadCount: folder.UnreadCount);

    private static MailLabel ToLabel(GraphAccountSettings settings, GraphCategory category) =>
        new(LabelId(settings, category.Id), settings.AccountId, category.DisplayName, category.Color, category.Id);

    private static MailMessageSummary ToSummary(GraphAccountSettings settings, GraphMessageSummary summary) =>
        new(
            Id: MessageId(settings, summary.Id),
            AccountId: settings.AccountId,
            FolderId: FolderId(settings, summary.FolderId),
            From: summary.From,
            To: summary.To,
            Cc: summary.Cc,
            Subject: summary.Subject,
            BodyPreview: summary.BodyPreview,
            Date: summary.Date,
            IsRead: summary.IsRead,
            IsFlagged: summary.IsFlagged,
            HasAttachments: summary.HasAttachments,
            ThreadId: summary.ConversationId is null ? null : StableId(settings.AccountId, "graph-conversation", summary.ConversationId),
            ProviderMessageId: summary.Id)
        { HasKnownDate = summary.HasKnownDate };

    private static string FolderId(GraphAccountSettings settings, string folderId) =>
        StableId(settings.AccountId, "graph-folder", folderId);

    private static string LabelId(GraphAccountSettings settings, string categoryId) =>
        StableId(settings.AccountId, "graph-category", categoryId);

    private static string MessageId(GraphAccountSettings settings, string messageId) =>
        StableId(settings.AccountId, "graph-message", messageId);

    private static string StableId(params string[] parts)
    {
        var joined = string.Join('\u001f', parts);
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(joined));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    private static string ActionableProviderError(string provider, Exception exception) =>
        exception switch
        {
            GraphRateLimitException => $"{provider} is rate limiting this action. Retry later.",
            TimeoutException => $"{provider} operation timed out. Review the outcome before retrying.",
            _ => $"{provider} operation failed. Review the account and retry."
        };
    private async Task<(int Succeeded, int Failed)> ReplayOwnedClaimBodyAsync(
        GraphAccountSettings settings, ClaimedProviderCompletionContext completion,
        CancellationToken cancellationToken)
    {
        var operation = completion.Claim;
        var leaseOwner = completion.LeaseOwner;
        var succeeded = 0; var failed = 0;
            try
            {
                if (!string.Equals(operation.AccountId, settings.AccountId, StringComparison.Ordinal))
                    throw new OperationReplayLeaseLostException(operation.Id);
                try
                {
                await OperationReplayLeaseRunner.RunAsync(
                    store,
                    operation,
                    leaseOwner,
                    replayLeaseOptions,
                    async providerCancellation =>
                    {
                        // A token can rotate between claims. Re-read it before
                        // observing identity and issuing either provider callback.
                        var accessToken = await ReadAccessTokenAsync(settings, providerCancellation);
                        _ = await ReplayOrVerifyWithAuthenticationRecoveryAsync(
                            settings,
                            accessToken,
                            operation,
                            providerCancellation);
                    },
                    cancellationToken);
                }
                catch (Exception first)
                {
                    completion.RecordFirstFailure(first);
                    // This is OUTSIDE the containing actual provider task.
                    // Its original runner has joined that task before these
                    // conservative pre-entry records may be settled.
                    if (completion.RetainedGraphTrackedSendPhase is { } phase)
                    {
                        try { await ConfirmTrackedGraphNotEnteredAsync(phase, CancellationToken.None); }
                        catch (Exception cleanup) { completion.RecordFirstFailure(cleanup); }
                    }
                    throw;
                }
                if (await completion.CompleteAsync(DateTimeOffset.UtcNow))
                {
                    succeeded++;
                }
                else
                {
                    throw new OperationReplayLeaseLostException(operation.Id);
                }
            }
            catch (OperationReplayLeaseLostException caught)
            {
                completion.RecordFirstFailure(caught);
                var reason = OperationReplayRecovery.RequiresManualReview(operation.Kind)
                    ? OperationReplayRecovery.ReviewReason(operation.Kind)
                    : "Tapal could not verify this queued action’s local message owner, provider item, or replay lease. Review it before retrying.";
                if (!await completion.HoldAsync(reason, DateTimeOffset.UtcNow))
                {
                    // The expired-claim quarantine may hold it, but this
                    // worker has not proved that disposition.
                    throw;
                }

                failed++;
            }
            catch (OAuthReconnectRequiredException exception)
            {
                completion.RecordFirstFailure(exception);
                if (!await completion.FailAsync("Microsoft sign-in needs to be renewed before Tapal retries this queued action.", DateTimeOffset.UtcNow))
                {
                    throw new OperationReplayLeaseLostException(operation.Id, exception);
                }

                throw;
            }
            catch (GraphDraftScopeHeldException exception)
            {
                completion.RecordFirstFailure(exception);
                if (!await completion.HoldAsync(exception.Message, DateTimeOffset.UtcNow))
                    throw new OperationReplayLeaseLostException(operation.Id, exception);
                failed++;
            }
            catch (ProviderMessageNotFoundException exception) when (
                !OperationReplayRecovery.RequiresManualReview(operation.Kind))
            {
                // Graph's ordinary message ID can change after MOVE. A 404 on
                // the queued ID proves neither the requested state nor DELETE.
                // Keep the original payload for explicit identity review.
                if (!await completion.HoldAsync(MissingGraphMessageReviewReason(operation.Kind), DateTimeOffset.UtcNow))
                {
                    throw new OperationReplayLeaseLostException(operation.Id, exception);
                }

                failed++;
            }
            catch (GraphCategoryStateResponseException exception)
            {
                completion.RecordFirstFailure(exception);
                // A prior attempt may have changed this message, but the
                // category state used to verify it cannot be trusted. Keep
                // the queued payload and stop automatic retries.
                if (!await completion.HoldAsync("Microsoft Graph returned incomplete, malformed, or oversized message category state. Review this queued label action before retrying it.", DateTimeOffset.UtcNow))
                {
                    // Another disposition now owns the row. Never report this
                    // failed write as a durable review hold.
                    throw new OperationReplayLeaseLostException(operation.Id, exception);
                }

                failed++;
            }
            catch (ProviderDestinationNotFoundException exception) when (
                !OperationReplayRecovery.RequiresManualReview(operation.Kind))
            {
                if (!await completion.ConflictAsync(OperationReplayRecovery.ConflictReason(operation.Kind), DateTimeOffset.UtcNow))
                {
                    throw new OperationReplayLeaseLostException(operation.Id, exception);
                }
            }
            catch (GraphRateLimitException exception) when (!IsTrackedGraphSend(operation))
            {
                completion.RecordFirstFailure(exception);
                if (!await completion.FailAsync(ActionableProviderError("Microsoft Graph", exception), DateTimeOffset.UtcNow))
                {
                    throw new OperationReplayLeaseLostException(operation.Id, exception);
                }

                failed++;
            }
            catch (Exception exception) when (
                OperationReplayRecovery.RequiresManualReview(operation.Kind) &&
                exception is not OperationCanceledException &&
                exception is not ProviderOperationRejectedException)
            {
                completion.RecordFirstFailure(exception);
                if (!await completion.HoldAsync(OperationReplayRecovery.ReviewReason(operation.Kind), DateTimeOffset.UtcNow))
                {
                    throw new OperationReplayLeaseLostException(operation.Id, exception);
                }

                failed++;
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                completion.RecordFirstFailure(exception);
                if (!await completion.FailAsync(ActionableProviderError("Microsoft Graph", exception), DateTimeOffset.UtcNow))
                {
                    throw new OperationReplayLeaseLostException(operation.Id, exception);
                }

                failed++;
            }
        if (!completion.TerminalCommitted) throw new OperationReplayLeaseLostException(operation.Id);
        return (succeeded, failed);
    }

}
