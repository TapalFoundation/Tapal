using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Platform;
using Tapal.Providers.OAuth;
using Tapal.Providers.Shared;

namespace Tapal.Providers.Gmail;

public sealed partial class GmailSyncService
{
    private readonly IGmailApiClient client;
    private readonly ILocalMailStore store;
    private readonly IProviderReceivedOriginalConsumer? receivedOriginalConsumer;
    private readonly IProviderGmailSendResponseObserver? sendResponseObserver;
    private readonly ISecretStore secretStore;
    private readonly IOAuthAccessTokenProvider? oauthAccessTokenProvider;
    private readonly IQueueCreationIdentityIssuer? queueCreationIdentityIssuer;
    private readonly OperationReplayLeaseOptions replayLeaseOptions;

    private const int MaximumMailSyncPages = 100;
    private const int MaximumMailSyncReferences = 10_000;
    private const int MaximumMailPageJsonBytes = 16 * 1024 * 1024;
    private const int MaximumMailSyncJsonBytes = 64 * 1024 * 1024;
    private const int MaximumMailSyncBodyAttempts = 500;
    private static readonly TimeSpan MaximumMailSyncDuration = TimeSpan.FromMinutes(10);

    public GmailSyncService(
        IGmailApiClient client,
        ILocalMailStore store,
        ISecretStore secretStore,
        IOAuthAccessTokenProvider? oauthAccessTokenProvider = null,
        OperationReplayLeaseOptions? replayLeaseOptions = null,
        IQueueCreationIdentityIssuer? queueCreationIdentityIssuer = null,
        IProviderReceivedOriginalConsumer? receivedOriginalConsumer = null,
        IProviderGmailSendResponseObserver? sendResponseObserver = null)
    {
        this.client = client;
        this.store = store;
        this.receivedOriginalConsumer = receivedOriginalConsumer;
        this.sendResponseObserver = sendResponseObserver;
        this.secretStore = secretStore;
        this.oauthAccessTokenProvider = oauthAccessTokenProvider;
        this.queueCreationIdentityIssuer = queueCreationIdentityIssuer;
        this.replayLeaseOptions = replayLeaseOptions ?? OperationReplayLease.DefaultOptions;
        this.replayLeaseOptions.Validate();
    }

    public Task<ProviderSyncSummary> SyncAsync(
        GmailAccountSettings settings,
        GmailSyncOptions options,
        CancellationToken cancellationToken) =>
        SyncCoreAsync(settings, options, owner: null, cancellationToken: cancellationToken);

    // Production callers already hold this non-reentrant writer across sync.
    // Reuse it for current encrypted selection checks; never acquire it again.
    public Task<ProviderSyncSummary> SyncWithWriterAsync(
        GmailAccountSettings settings,
        GmailSyncOptions options,
        ProviderAccountWriterLease owner,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(owner);
        // The owner remains with the caller. Only the typed category page
        // command retains one operation across selected admission and commit.
        return SyncCoreAsync(settings, options, owner, cancellationToken);
    }

    private async Task<ProviderSyncSummary> SyncCoreAsync(
        GmailAccountSettings settings,
        GmailSyncOptions options,
        ProviderAccountWriterLease? owner,
        CancellationToken cancellationToken)
    {
        var progress = new GmailContentSyncProgress(settings.AccountId);
        var callerCancellationToken = cancellationToken;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(MaximumMailSyncDuration);
        cancellationToken = deadline.Token;
        try
        {
            RequireBoundGmailSettings(settings);
            if (settings.MaxMessagesPerLabel is < 1 or > 500)
                throw new InvalidDataException("Gmail message page size is outside its admitted scope.");
            await store.InitializeAsync(cancellationToken);
            // Observe unresolved history before account, summary or label writes
            // can stale another worker's ticket. Never infer worker death here.
            if (store is IProviderContentFetchStore fetchObservations &&
                store is IProviderContentPublicationRecoveryStore recovery)
            {
                bool recoveryRequired;
                try { recoveryRequired = await GmailContentRecoveryRequiredAsync(settings.AccountId, fetchObservations, recovery, cancellationToken); }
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
            await RequireGmailPrincipalAsync(settings, accessToken, cancellationToken);
            await store.UpsertAccountAsync(ToAccount(settings), cancellationToken);
            var labels = await client.ListLabelsAsync(settings, accessToken, cancellationToken);
            progress.FoldersDiscovered = labels.Count;
            // Treat every discovered label as incomplete until this invocation
            // has published and acknowledged its terminal observation.
            progress.IncompleteMailboxWindows = labels.Count;
            var searchScoped = !string.IsNullOrWhiteSpace(settings.SearchQuery);
            var existingFolders = await store.ListFoldersAsync(settings.AccountId, cancellationToken);
            var existingById = existingFolders
                .Where(folder => string.Equals(folder.AccountId, settings.AccountId, StringComparison.Ordinal))
                .ToDictionary(folder => folder.Id, StringComparer.Ordinal);
            if (searchScoped)
            {
                // Filtered results cannot supply folder counts or checkpoints.
                // Admit only the newly discovered folder identities through the
                // account-scoped atomic metadata writer before any matching
                // message is published. A concurrent normal sync may have
                // inserted one already; that writer preserves its counts.
                var missingFolders = labels
                    .Select(label => ToFolder(settings, label, 0, 0))
                    .Where(folder => !existingById.ContainsKey(folder.Id))
                    .ToArray();
                if (missingFolders.Length != 0)
                {
                    if (store is not IFolderMetadataWriteStore metadataStore)
                        throw new InvalidOperationException(
                            "Sync this Gmail account normally before running a filtered provider search.");
                    await metadataStore.UpsertFolderMetadataPreservingCountsAsync(
                        missingFolders, cancellationToken);
                }
            }
            await store.UpsertLabelsAsync(labels.Select(label => ToLabel(settings, label)).ToArray(), cancellationToken);
            if (!searchScoped)
            {
                var discoveredFolders = labels
                    .Select(label => ToFolder(settings, label, 0, 0))
                    .ToArray();
                if (store is IFolderMetadataWriteStore metadataStore)
                {
                    // The store updates every discovered name/path under its
                    // writer lock without replacing counts from another sync.
                    await metadataStore.UpsertFolderMetadataPreservingCountsAsync(
                        discoveredFolders, cancellationToken);
                }
                else
                {
                    // Older injected stores cannot atomically preserve counts.
                    // Keep their previous missing-only admission rather than
                    // read/copy/write stale counts for unvisited labels.
                    var missingFolders = discoveredFolders
                        .Where(folder => !existingById.ContainsKey(folder.Id))
                        .ToArray();
                    if (missingFolders.Length != 0)
                        await store.UpsertFoldersAsync(missingFolders, cancellationToken);
                }
            }

            var attemptedMessages = new HashSet<string>(StringComparer.Ordinal);
            var totalPages = 0;
            var totalReferences = 0;
            var totalJsonBytes = 0;
            var totalBodyAttempts = 0;
            foreach (var label in labels)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!searchScoped)
                {
                    // This is a fresh traversal marker, not a resumable cursor.
                    // An interruption in this label must not leave its previous
                    // terminal observation as this attempt's completion.
                    await store.SaveSyncCheckpointAsync(new SyncCheckpoint(
                        settings.AccountId, FolderId(settings, label.Id),
                        $"gmail-window-v2;coverage=in-progress;observed=unknown;limit={settings.MaxMessagesPerLabel}",
                        DateTimeOffset.UtcNow), cancellationToken);
                }

                var seenMessageIds = new HashSet<string>(StringComparer.Ordinal);
                var seenPageTokens = new HashSet<string>(StringComparer.Ordinal);
                var observed = 0;
                var observedUnread = 0;
                var labelPages = 0;
                var bodyAttemptsForLabel = 0;
                string? pageToken = null;
                while (totalPages < MaximumMailSyncPages &&
                       totalReferences <= MaximumMailSyncReferences - settings.MaxMessagesPerLabel &&
                       totalJsonBytes < MaximumMailSyncJsonBytes)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    IReadOnlyList<GmailMessageSummary> summaries;
                    bool? hasContinuation;
                    string? nextPageToken = null;
                    var pageBytes = 0;
                    if (client is IGmailMessagePageClient pageClient)
                    {
                        var budget = Math.Min(MaximumMailPageJsonBytes, MaximumMailSyncJsonBytes - totalJsonBytes);
                        var page = await pageClient.ListMessagePageAsync(settings, accessToken, label.Id,
                            settings.MaxMessagesPerLabel, settings.SearchQuery, pageToken, budget, cancellationToken);
                        if (page?.Summaries is null || page.JsonBytes is < 1 or > MaximumMailPageJsonBytes ||
                            page.JsonBytes > budget)
                            throw new InvalidDataException("Gmail returned an invalid bounded message page.");
                        summaries = page.Summaries;
                        nextPageToken = page.NextPageToken;
                        pageBytes = page.JsonBytes;
                        hasContinuation = nextPageToken is not null;
                    }
                    else
                    {
                        // Legacy injected clients still supply one first-page
                        // window; their unknown coverage remains unknown.
                        var window = client is IGmailMessageWindowClient windowClient
                            ? await windowClient.ListMessageWindowAsync(settings, accessToken, label.Id,
                                settings.MaxMessagesPerLabel, settings.SearchQuery, cancellationToken)
                            : new GmailMessageSummaryWindow(
                                await client.ListMessageSummariesAsync(settings, accessToken, label.Id,
                                    settings.MaxMessagesPerLabel, settings.SearchQuery, cancellationToken),
                                HasContinuation: null);
                        if (window?.Summaries is null)
                            throw new InvalidDataException("Gmail returned an invalid bounded message window.");
                        summaries = window.Summaries;
                        hasContinuation = window.HasContinuation;
                    }
                    if (summaries.Count > settings.MaxMessagesPerLabel || summaries.Count > 500 ||
                        (nextPageToken is not null && (string.IsNullOrWhiteSpace(nextPageToken) ||
                            nextPageToken.Length > 4096 || summaries.Count == 0 ||
                            !seenPageTokens.Add(nextPageToken))))
                        throw new InvalidDataException("Gmail returned an invalid or repeated message page.");
                    foreach (var summary in summaries)
                    {
                        if (summary is null || string.IsNullOrWhiteSpace(summary.Id) ||
                            summary.Id.Length > 4096 || !seenMessageIds.Add(summary.Id))
                            throw new InvalidDataException("Gmail returned a missing or repeated message identity across pages.");
                    }
                    totalPages = checked(totalPages + 1);
                    labelPages = checked(labelPages + 1);
                    totalReferences = checked(totalReferences + summaries.Count);
                    totalJsonBytes = checked(totalJsonBytes + pageBytes);
                    var mappedSummaries = summaries.Select(summary => ToSummary(settings, summary)).ToArray();
                    // The private HTTP observation is bound to this exact mapped row.
                    // Direct and injected callers keep their existing generic route.
                    var categoryProofs = owner is not null &&
                        client is GmailHttpApiClient &&
                        store is IGmailCategorySummaryPageStore &&
                        queueCreationIdentityIssuer is IGmailCategoryCurrentIssuer
                        ? summaries.Select((summary, index) =>
                            TryCreateCategoryProof(settings, summary, mappedSummaries[index])).ToArray()
                        : null;
                    var categoryWritten = false;
                    if (categoryProofs is not null && categoryProofs.Any(proof => proof is not null) &&
                        store is IGmailCategorySummaryPageStore categoryStore &&
                        queueCreationIdentityIssuer is IGmailCategoryCurrentIssuer categoryIssuer &&
                        settings.WriterGeneration is { } selectedGeneration)
                    {
                        categoryWritten = await categoryStore.TryUpsertGmailCategorySummaryPageAsync(
                            RequireGmailQueueIdentitySettings(settings),
                            settings.CredentialSecretName, selectedGeneration,
                            categoryIssuer, owner!, mappedSummaries, categoryProofs, cancellationToken);
                    }
                    if (!categoryWritten)
                        await store.UpsertMessageSummariesAsync(mappedSummaries, cancellationToken);
                    // Historical name: acknowledged summary inputs, including
                    // rows already seen under another label, not new ownership.
                    progress.MessagesImported = checked(progress.MessagesImported + mappedSummaries.Length);
                    foreach (var summary in summaries)
                        await store.UpsertMessageLabelsAsync(MessageId(settings, summary.Id),
                            summary.LabelIds.Select(labelId => LabelId(settings, labelId)).ToArray(), cancellationToken);

                    if (options.DownloadBodies)
                    {
                        foreach (var target in mappedSummaries)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            if (bodyAttemptsForLabel >= options.BodyDownloadLimitPerLabel ||
                                totalBodyAttempts >= MaximumMailSyncBodyAttempts) break;
                            // ToSummary selects PrimaryFolderLabel. The enumerated
                            // label cannot relocate a message. One quota applies
                            // across pages; the run-wide set avoids refetching.
                            if (!attemptedMessages.Add(target.Id)) continue;
                            bodyAttemptsForLabel = checked(bodyAttemptsForLabel + 1);
                            totalBodyAttempts = checked(totalBodyAttempts + 1);
                            GmailContentAttempt attempt;
                            if (client is IGmailRawMimeClient rawClient && store is IProviderContentFetchStore fetchStore &&
                                store is IProviderContentPublicationStore publicationStore &&
                                store is IProviderContentPublicationRecoveryStore)
                                attempt = await DownloadGuardedGmailContentAsync(settings, accessToken, target,
                                    rawClient, fetchStore, publicationStore, receivedOriginalConsumer?.IsEnabled == true, progress.ReplyWatchConsumption, cancellationToken);
                            else
                                attempt = new(GmailContentAttemptKind.Unsupported);
                            progress.Record(attempt);
                            if (receivedOriginalConsumer?.IsEnabled == true &&
                                (attempt.Failure is not null || attempt.RecoveryReviewRequired) &&
                                attempt.Kind == GmailContentAttemptKind.CompleteCommitted)
                                progress.ReplyWatchConsumption.RecordHeldCommit(attempt.ReceivedOriginal);
                            if (attempt.Failure is not null)
                                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(attempt.Failure).Throw();
                            // Do not issue later metadata writes or renew authority
                            // after unresolved publication history.
                            if (attempt.RecoveryReviewRequired) return progress.Snapshot();
                            if (attempt.ReceivedOriginal is { } original && receivedOriginalConsumer is not null)
                                await progress.ReplyWatchConsumption.ObserveAsync(receivedOriginalConsumer, original, cancellationToken);
                        }
                    }

                    observed = checked(observed + summaries.Count);
                    observedUnread = checked(observedUnread + summaries.Count(summary => summary.IsUnread));
                    if (!searchScoped)
                    {
                        // Count only unique references published during this run.
                        // Terminal means the traversal ended, never that Gmail
                        // supplied a stable snapshot or an exact provider total.
                        await store.UpsertFoldersAsync(
                            [ToFolder(settings, label, observed, observedUnread)], cancellationToken);
                        var coverage = hasContinuation switch
                        {
                            true => "more-pages",
                            null => "unknown",
                            false => "traversal-terminal-observed"
                        };
                        await store.SaveSyncCheckpointAsync(new SyncCheckpoint(
                            settings.AccountId, FolderId(settings, label.Id),
                            $"gmail-window-v2;coverage={coverage};observed={observed};limit={settings.MaxMessagesPerLabel};pages={labelPages}",
                            DateTimeOffset.UtcNow), cancellationToken);
                    }
                    if (hasContinuation != true || client is not IGmailMessagePageClient)
                    {
                        if (hasContinuation == false && !searchScoped)
                            progress.IncompleteMailboxWindows--;
                        break;
                    }
                    pageToken = nextPageToken;
                }
            }
            cancellationToken.ThrowIfCancellationRequested();
            return progress.Snapshot();
        }
        catch (OperationCanceledException error) when (!callerCancellationToken.IsCancellationRequested)
        {
            throw new ProviderSyncFailedException(progress.Snapshot(),
                new TimeoutException("Gmail sync exceeded its whole-run deadline.", error));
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

    public Task<ProviderSyncSummary> SyncSearchAsync(
        GmailAccountSettings settings,
        GmailSyncOptions options,
        MailSearchQuery query,
        CancellationToken cancellationToken)
    {
        var providerQuery = GmailSearchQueryBuilder.Merge(
            settings.SearchQuery,
            GmailSearchQueryBuilder.FromMailSearchQuery(query));
        return SyncAsync(settings with { SearchQuery = providerQuery }, options, cancellationToken);
    }

    public Task<QueuedMailOperation> QueueSendAsync(
        GmailAccountSettings settings,
        GmailDraftRequest request,
        CancellationToken cancellationToken) =>
        QueueOutboundAsync(settings, MessageOperationKind.Send, request, cancellationToken);

    public Task<QueuedMailOperation> QueueDraftAsync(
        GmailAccountSettings settings,
        GmailDraftRequest request,
        CancellationToken cancellationToken) =>
        QueueOutboundAsync(settings, MessageOperationKind.SaveDraft, request, cancellationToken);

    private Task<QueuedMailOperation> QueueOutboundAsync(
        GmailAccountSettings settings, MessageOperationKind kind,
        GmailDraftRequest request, CancellationToken cancellationToken)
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
            static fields => new GmailAttachment(fields.Id!, fields.FileName!, fields.ContentType!, fields.Content!),
            requireAttachmentId: true, draftsFolderProviderPath: null,
            requireDraftsFolder: false, token: cancellationToken);
        // Serialize from the bounded private copy. QueueOperationAsync creates
        // the immutable JSON before returning its persistence task.
        var admitted = GmailMimeHeaderAdmission.Capture(request with
        {
            To = lists.To, Cc = lists.Cc, Bcc = lists.Bcc,
            Attachments = lists.Attachments
        }, cancellationToken);
        GmailMimeSizeAdmission.Validate(admitted, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        return QueueOperationAsync(settings, kind, null, admitted, cancellationToken);
    }

    public Task<QueuedMailOperation> QueueMarkReadAsync(
        GmailAccountSettings settings,
        string providerMessageId,
        bool isRead,
        string? localMessageId,
        CancellationToken cancellationToken) =>
        QueueOperationAsync(
            settings,
            isRead ? MessageOperationKind.MarkRead : MessageOperationKind.MarkUnread,
            localMessageId,
            new GmailLabelMutation(
                providerMessageId,
                AddLabelIds: isRead ? [] : ["UNREAD"],
                RemoveLabelIds: isRead ? ["UNREAD"] : []),
            cancellationToken);

    public Task<QueuedMailOperation> QueueFlagAsync(
        GmailAccountSettings settings,
        string providerMessageId,
        bool isFlagged,
        string? localMessageId,
        CancellationToken cancellationToken) =>
        QueueOperationAsync(
            settings,
            isFlagged ? MessageOperationKind.Flag : MessageOperationKind.Unflag,
            localMessageId,
            new GmailLabelMutation(
                providerMessageId,
                AddLabelIds: isFlagged ? ["STARRED"] : [],
                RemoveLabelIds: isFlagged ? [] : ["STARRED"]),
            cancellationToken);

    public Task<QueuedMailOperation> QueueArchiveAsync(
        GmailAccountSettings settings,
        string providerMessageId,
        string? localMessageId,
        CancellationToken cancellationToken) =>
        QueueOperationAsync(
            settings,
            MessageOperationKind.Archive,
            localMessageId,
            new GmailLabelMutation(providerMessageId, AddLabelIds: [], RemoveLabelIds: ["INBOX"]),
            cancellationToken);

    public Task<QueuedMailOperation> QueueDeleteAsync(
        GmailAccountSettings settings,
        string providerMessageId,
        bool permanent,
        string? localMessageId,
        CancellationToken cancellationToken) =>
        QueueOperationAsync(
            settings,
            MessageOperationKind.Delete,
            localMessageId,
            new GmailDeleteOperation(providerMessageId, permanent),
            cancellationToken);

    public async Task<ProviderOperationReplaySummary> ReplayQueuedOperationsAsync(
        GmailAccountSettings settings,
        int limit,
        CancellationToken cancellationToken)
    {
        RequireBoundGmailSettings(settings);
        var identity = RequireGmailQueueIdentitySettings(settings);
        if (queueCreationIdentityIssuer is not IRetainedQueueCreationIdentityIssuer issuer)
            throw new InvalidOperationException("Gmail replay requires a retained current-account admission.");
        if (store is IClaimedProviderCompletionStore { RequiresOwnedClaimedCompletion: true })
        {
            var completionAdmission = await issuer.AcquireSameCurrentAdmissionAsync(
                identity,settings.CredentialSecretName,settings.WriterGeneration,cancellationToken);
            ProviderOperationReplaySummary? result=null; Exception? first=null;
            try { result=await ReplayQueuedOperationsCoreAsync(settings,limit,cancellationToken,completionAdmission); }
            catch (Exception error) { first=error; }
            try { await completionAdmission.DisposeAsync(); }
            catch (Exception cleanup) { first ??= cleanup; }
            if (first is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
            return result!;
        }
        await using var admission = await issuer.AcquireSameCurrentAdmissionAsync(
            identity, settings.CredentialSecretName, settings.WriterGeneration, cancellationToken);
        return await ReplayQueuedOperationsCoreAsync(settings, limit, cancellationToken);
    }

    internal Task<ProviderOperationReplaySummary> ReplayWithWriterAsync(
        GmailAccountSettings settings,int limit,ProviderAccountWriterLease owner,CancellationToken cancellationToken)=>
        ReplayWithWriterCoreAsync(settings,limit,owner,cancellationToken);

    internal Task<ProviderOperationReplaySummary> ReplayWithWriterAsync(
        GmailAccountSettings settings,int limit,ProviderAccountWriterLease owner,
        OriginalSubscriptionAccountCaptureContext completionCapture,CancellationToken cancellationToken)=>
        ReplayWithWriterCoreAsync(settings,limit,owner,cancellationToken,completionCapture);

    private async Task<ProviderOperationReplaySummary> ReplayWithWriterCoreAsync(
        GmailAccountSettings settings,int limit,ProviderAccountWriterLease owner,
        CancellationToken cancellationToken,OriginalSubscriptionAccountCaptureContext? completionCapture=null)
    {
        RequireBoundGmailSettings(settings);
        if (queueCreationIdentityIssuer is not IGmailSelectedReplayAdmission selected)
            throw new InvalidOperationException("Gmail replay requires the selected current-account writer.");
        await selected.RequireSelectedCurrentAsync(settings, owner, cancellationToken);
        if (store is IClaimedProviderCompletionStore { RequiresOwnedClaimedCompletion: true })
        {
            using var retainedCompletion = owner.RetainOperation(((IProviderAccountWriterStore)store).AccountWriter, settings.AccountId);
            return await ReplayQueuedOperationsCoreAsync(settings, limit, cancellationToken, owner,completionCapture);
        }
        return await ReplayQueuedOperationsCoreAsync(settings, limit, cancellationToken);
    }

    private async Task<ProviderOperationReplaySummary> ReplayQueuedOperationsCoreAsync(
        GmailAccountSettings settings,
        int limit,
        CancellationToken cancellationToken, object? completionAccountOwner = null,
        OriginalSubscriptionAccountCaptureContext? completionCapture=null)
    {
        var localAccount = (await store.ListAccountsAsync(cancellationToken))
            .SingleOrDefault(account => string.Equals(account.Id, settings.AccountId, StringComparison.Ordinal));
        if (localAccount is null || !localAccount.IsEnabled ||
            localAccount.ProviderKind != MailProviderKind.Gmail ||
            !string.Equals(localAccount.PrimaryAddress, settings.EmailAddress, StringComparison.Ordinal) ||
            !string.Equals(localAccount.AccountIncarnationId, settings.AccountIncarnationId, StringComparison.Ordinal))
            throw new InvalidOperationException("The Gmail queue belongs to a different account incarnation.");
        if (settings.GooglePrincipal?.IsValid != true ||
            string.IsNullOrWhiteSpace(settings.AccountIncarnationId))
            throw new InvalidOperationException(
                "Gmail queued actions require a verified Google principal and account incarnation. Reconnect and rebind this account before retrying queued actions.");
        // Claimed callbacks read and verify the selected token inside the
        // bounded authentication-recovery path before any provider work.
        var leaseOwner = OperationReplayLease.CreateOwner("gmail", settings.AccountId);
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
                Func<ClaimedProviderCompletionContext,CancellationToken,Task> originalBody=async (completion, bodyCancellation)=>
                {
                    var counts=await ReplayOwnedClaimBodyAsync(settings,completion,bodyCancellation);
                    succeeded+=counts.Succeeded;failed+=counts.Failed;
                };
                var flight=completionCapture is null
                    ?completions.StartNextClaimedReplay(settings.AccountId,leaseOwner,replayLeaseOptions,
                        completionIssuer,completionAccountOwner!,originalBody,cancellationToken)
                    :completionCapture.StartNextClaimedReplay(completions,settings.AccountId,leaseOwner,replayLeaseOptions,
                        completionIssuer,completionAccountOwner!,originalBody,cancellationToken);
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
                if (!string.Equals(operation.AccountId, settings.AccountId, StringComparison.Ordinal) ||
                    operation.CreationIdentity != RequireGmailQueueIdentitySettings(settings))
                    throw new OperationReplayLeaseLostException(operation.Id);
                await OperationReplayLeaseRunner.RunAsync(
                    store,
                    operation,
                    leaseOwner,
                    replayLeaseOptions,
                    async providerCancellation =>
                    {
                        // The credential may have rotated since the preceding claim.
                        var claimAccessToken = await ReadAccessTokenAsync(settings, providerCancellation);
                        await ReplayOrVerifyWithAuthenticationRecoveryAsync(
                            settings,
                            claimAccessToken,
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
                    failed++;
                }
            }
            catch (OperationReplayLeaseLostException)
            {
                var reason = OperationReplayRecovery.RequiresManualReview(operation.Kind)
                    ? OperationReplayRecovery.ReviewReason(operation.Kind)
                    : "Tapal could not verify this queued action’s local message owner, provider item, or replay lease. Review it before retrying.";
                if (!await store.MarkClaimedOperationRequiresReviewAsync(
                        operation.Id, leaseOwner, reason, DateTimeOffset.UtcNow, CancellationToken.None))
                    throw;
                failed++;
            }
            catch (OAuthReconnectRequiredException exception)
            {
                if (!await store.MarkClaimedOperationFailedAsync(
                    operation,
                    leaseOwner,
                    "Gmail sign-in needs to be renewed before Tapal retries this queued action.",
                    DateTimeOffset.UtcNow,
                    CancellationToken.None))
                    throw new OperationReplayLeaseLostException(operation.Id, exception);
                throw;
            }
            catch (ProviderMessageNotFoundException) when (
                !OperationReplayRecovery.RequiresManualReview(operation.Kind))
            {
                var resolvedAt = DateTimeOffset.UtcNow;
                if (OperationReplayRecovery.MissingMessageSatisfiesOperation(operation))
                {
                    if (await store.MarkClaimedOperationCompletedAsync(
                            operation.Id,
                            leaseOwner,
                            resolvedAt,
                            CancellationToken.None))
                    {
                        succeeded++;
                    }
                    else
                    {
                        failed++;
                    }
                }
                else if (!await store.MarkClaimedOperationConflictAsync(
                             operation.Id,
                             leaseOwner,
                             OperationReplayRecovery.ConflictReason(operation.Kind),
                             resolvedAt,
                             CancellationToken.None))
                {
                    failed++;
                }
            }
            catch (ProviderDestinationNotFoundException) when (
                !OperationReplayRecovery.RequiresManualReview(operation.Kind))
            {
                if (!await store.MarkClaimedOperationConflictAsync(
                        operation.Id,
                        leaseOwner,
                        OperationReplayRecovery.ConflictReason(operation.Kind),
                        DateTimeOffset.UtcNow,
                        CancellationToken.None))
                {
                    failed++;
                }
            }
            catch (GmailRateLimitException exception) when (
                operation.Kind != MessageOperationKind.Send ||
                QueuedOutboundPayloadAdmission.Admit(operation, cancellationToken) != QueuedOutboundPayloadShape.TrackedSend)
            {
                if (!await store.MarkClaimedOperationFailedAsync(
                    operation,
                    leaseOwner,
                    ActionableProviderError("Gmail", exception),
                    DateTimeOffset.UtcNow,
                    cancellationToken))
                    throw new OperationReplayLeaseLostException(operation.Id, exception);
                failed++;
            }
            catch (Exception exception) when (
                OperationReplayRecovery.RequiresManualReview(operation.Kind) &&
                exception is not OperationCanceledException &&
                exception is not ProviderOperationRejectedException)
            {
                await store.MarkClaimedOperationRequiresReviewAsync(
                    operation.Id,
                    leaseOwner,
                    OperationReplayRecovery.ReviewReason(operation.Kind),
                    DateTimeOffset.UtcNow,
                    cancellationToken);
                failed++;
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                if (!await store.MarkClaimedOperationFailedAsync(
                    operation,
                    leaseOwner,
                    ActionableProviderError("Gmail", exception),
                    DateTimeOffset.UtcNow,
                    cancellationToken))
                    throw new OperationReplayLeaseLostException(operation.Id, exception);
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
        GmailAccountSettings settings,
        string accessToken,
        QueuedMailOperation operation,
        CancellationToken cancellationToken)
    {
        OperationReplayCompletionFlight.RequireOriginalSubscriptionReadSource(store,operation);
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
                throw new ProviderOperationStateVerificationException("Gmail", operation.Id);
            }
        }

        // A prior durable Read marker is historical after process loss. Only
        // this exact original Move flight may obtain a fresh read-only fact;
        // it is deliberately separate from the Move's ACK/recovery result.
        await OperationReplayCompletionFlight.VerifyRequiredSubscriptionReadBeforeMoveAsync(
            store, operation, async (source, token) =>
            {
                if (client is not IGmailOperationStateClient stateClient) return false;
                var state = await stateClient.GetMessageStateAsync(settings, accessToken,
                    source.ProviderMessageId, token).ConfigureAwait(false);
                return state.Exists && state.HasPositiveReadObservation &&
                    state.LabelIds.Contains(source.FolderProviderPath, StringComparer.Ordinal) &&
                    !state.LabelIds.Contains("UNREAD", StringComparer.Ordinal);
            }, cancellationToken).ConfigureAwait(false);
        await ReplayOperationAsync(settings, accessToken, operation, cancellationToken);
    }

    private async Task<string> ReplayOrVerifyWithAuthenticationRecoveryAsync(
        GmailAccountSettings settings,
        string accessToken,
        QueuedMailOperation operation,
        CancellationToken cancellationToken)
    {
        try
        {
            await RequireGmailReplayCreationIdentityAsync(
                settings, accessToken, operation, cancellationToken);
            await ReplayOrVerifyOperationAsync(settings, accessToken, operation, cancellationToken);
            return accessToken;
        }
        catch (ProviderAuthenticationRejectedException exception)
        {
            bool marked;
            try
            {
                marked = operation.Kind == MessageOperationKind.Send &&
                    QueuedOutboundPayloadAdmission.Admit(operation, cancellationToken) == QueuedOutboundPayloadShape.TrackedSend;
            }
            catch (Exception)
            {
                // Classification can itself observe late caller cancellation.
                // Keep the actual preceding auth FIRST; never auth-reenter
                // from an unreceived classification result.
                OperationReplayCompletionFlight.RecordFailure(exception);
                throw;
            }
            if (marked)
            {
                OperationReplayCompletionFlight.RecordFailure(exception);
                throw new ProviderOperationStateVerificationException("Gmail", operation.Id);
            }
            if (oauthAccessTokenProvider is null)
            {
                throw new OAuthReconnectRequiredException(
                    "gmail",
                    "Gmail rejected the saved sign-in session. Sign in again before Tapal retries queued actions.",
                    exception);
            }

            var refreshedAccessToken = await oauthAccessTokenProvider.RefreshRejectedAccessTokenAsync(
                "gmail",
                settings.CredentialSecretName,
                accessToken,
                cancellationToken);
            try
            {
                await RequireGmailReplayCreationIdentityAsync(
                    settings, refreshedAccessToken, operation, cancellationToken);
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
                    "gmail",
                    "Gmail rejected the renewed sign-in session. Sign in again before Tapal retries queued actions.",
                    refreshedException);
            }
        }
    }

    private async Task<ProviderOperationStateMatch> MatchProviderStateAsync(
        GmailAccountSettings settings,
        string accessToken,
        QueuedMailOperation operation,
        CancellationToken cancellationToken)
    {
        if (client is not IGmailOperationStateClient stateClient)
        {
            return ProviderOperationStateMatch.Unknown;
        }

        var messageId = operation.Kind == MessageOperationKind.Delete
            ? ToGmailDeleteOperation(operation).MessageId
            : ToGmailLabelMutation(operation).MessageId;
        var state = await stateClient.GetMessageStateAsync(
            settings,
            accessToken,
            messageId,
            cancellationToken);
        if (!state.Exists)
        {
            return OperationReplayRecovery.IsSubscriptionRead(operation)?ProviderOperationStateMatch.Unknown:ProviderOperationStateMatch.Applied;
        }

        var labels = state.LabelIds;
        var applied = operation.Kind == MessageOperationKind.Delete
            ? labels.Contains("TRASH", StringComparer.Ordinal)
            : ToGmailLabelMutation(operation).AddLabelIds.All(label => labels.Contains(label, StringComparer.Ordinal)) &&
              ToGmailLabelMutation(operation).RemoveLabelIds.All(label => !labels.Contains(label, StringComparer.Ordinal));
        if(applied && OperationReplayRecovery.IsSubscriptionRead(operation))
            OperationReplayCompletionFlight.RecordOriginalSubscriptionReadObservation(operation,MailSubscriptionReadProviderObservation.PresentRead);
        return applied ? ProviderOperationStateMatch.Applied : ProviderOperationStateMatch.NotApplied;
    }

    private async Task ReplayOperationAsync(
        GmailAccountSettings settings,
        string accessToken,
        QueuedMailOperation operation,
        CancellationToken cancellationToken)
    {
        switch (operation.Kind)
        {
            case MessageOperationKind.Send:
                var marked = QueuedOutboundPayloadAdmission.Admit(operation, cancellationToken) == QueuedOutboundPayloadShape.TrackedSend;
                var sendIdentity = ProviderOperationIdentity.FromQueueOperation(operation.Id);
                var send = (await Task.Run(
                    () => ToGmailDraftRequest(marked
                        ? TrackedSendOperationPayloads.Deserialize(operation, MailProviderKind.Gmail, cancellationToken).Request
                        : DeserializeProviderNeutral<SendMailRequest>(operation, cancellationToken)),
                    cancellationToken)) with
                {
                    ClientOperationId = sendIdentity
                };
                try
                {
                    var admittedSend = GmailMimeHeaderAdmission.Capture(send, cancellationToken);
                    ClaimedProviderCompletionContext? originalMarkedClaim = null;
                    if (marked)
                    {
                        originalMarkedClaim = OperationReplayCompletionFlight.RequireOriginalClaim(store, operation);
                        if (store is not IClaimedProviderCompletionStore { RequiresOwnedClaimedCompletion: true } ||
                            sendResponseObserver is not IProviderTrackedSendIntentAdmission originalHistory ||
                            !await originalHistory.HasOriginalTrackedSendAdmissionAsync(operation, cancellationToken))
                            throw new ProviderOperationStateVerificationException("Gmail", operation.Id);
                    }
                    await RequireGmailReplayCreationIdentityAsync(
                        settings, accessToken, operation, cancellationToken);
                    if (originalMarkedClaim is not null)
                    {
                        var at = DateTimeOffset.UtcNow;
                        if (!await originalMarkedClaim.RenewAsync(at, at + replayLeaseOptions.Duration))
                            throw new OperationReplayLeaseLostException(operation.Id);
                    }
                    var sendResult = await client.SendAsync(settings, accessToken, admittedSend, cancellationToken);
                    OperationReplayCompletionFlight.Record(sendResult.Sent ? ClaimedProviderObservation.Acknowledged : ClaimedProviderObservation.Rejected);
                    if (!sendResult.Sent)
                    {
                        var rejected = new ProviderOperationRejectedException(sendResult.ErrorMessage ?? "Gmail send failed.");
                        OperationReplayCompletionFlight.RecordFailure(rejected);
                        throw rejected;
                    }
                    // Transport acceptance is already a known lower result.
                    // Optional reply tracking can fail or be cancelled without
                    // making this original Send retryable or claiming local Sent.
                    if (sendResponseObserver is not null)
                    {
                        try
                        {
                            await sendResponseObserver.ObserveGmailSendResponseAsync(
                                operation, sendResult.ProviderMessageId, cancellationToken);
                        }
                        catch (Exception error) when (error is not OutOfMemoryException)
                        {
                            // The original pending opt-in remains unknown for
                            // explicit review. Do not record a Send failure.
                        }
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
                // Historical Gmail draft rows used a direct request shape.
                // Admit either exact shape before any DTO/base64 allocation.
                var draftIdentity = ProviderOperationIdentity.FromQueueOperation(operation.Id);
                var draft = (await Task.Run(() =>
                    QueuedOutboundPayloadAdmission.Admit(operation, cancellationToken) == QueuedOutboundPayloadShape.NeutralDraft
                        ? ToGmailDraftRequest(DeserializeProviderNeutral<SaveDraftOperation>(operation, cancellationToken).Draft)
                        : Deserialize<GmailDraftRequest>(operation), cancellationToken)) with
                {
                    ClientOperationId = draftIdentity
                };
                try
                {
                    var admittedDraft = GmailMimeHeaderAdmission.Capture(draft, cancellationToken);
                    await RequireGmailReplayCreationIdentityAsync(
                        settings, accessToken, operation, cancellationToken);
                    await client.CreateDraftAsync(settings, accessToken, admittedDraft, cancellationToken);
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
            case MessageOperationKind.MarkRead:
            case MessageOperationKind.MarkUnread:
            case MessageOperationKind.Flag:
            case MessageOperationKind.Unflag:
            case MessageOperationKind.Archive:
            case MessageOperationKind.ApplyLabel:
            case MessageOperationKind.RemoveLabel:
                var mutation = ToGmailLabelMutation(operation);
                await RequireGmailReplayCreationIdentityAsync(
                    settings, accessToken, operation, cancellationToken);
                OperationReplayCompletionFlight.RequireKnownSubscriptionReadBeforeMove(store, operation);
                await client.ModifyLabelsAsync(
                    settings,
                    accessToken,
                    mutation,
                    cancellationToken);
                if(OperationReplayRecovery.IsSubscriptionRead(operation))
                    OperationReplayCompletionFlight.RecordOriginalSubscriptionReadObservation(operation,MailSubscriptionReadProviderObservation.Acknowledged);
                OperationReplayCompletionFlight.Record(ClaimedProviderObservation.Acknowledged);
                break;

            case MessageOperationKind.Delete:
                var delete = ToGmailDeleteOperation(operation);
                await RequireGmailReplayCreationIdentityAsync(
                    settings, accessToken, operation, cancellationToken);
                OperationReplayCompletionFlight.RequireKnownSubscriptionReadBeforeMove(store, operation);
                if (delete.Permanent)
                {
                    await client.DeleteAsync(settings, accessToken, delete.MessageId, cancellationToken);
                    OperationReplayCompletionFlight.Record(ClaimedProviderObservation.Acknowledged);
                }
                else
                {
                    await client.TrashAsync(settings, accessToken, delete.MessageId, cancellationToken);
                    OperationReplayCompletionFlight.Record(ClaimedProviderObservation.Acknowledged);
                }

                break;

            default:
                throw new NotSupportedException($"Operation kind '{operation.Kind}' is not supported by Gmail replay.");
        }
    }

    private async Task<string> ReadAccessTokenAsync(
        GmailAccountSettings settings,
        CancellationToken cancellationToken)
    {
        HostOAuthInteractiveCapability.RequireProviderAccess(cancellationToken);
        if (oauthAccessTokenProvider is not null)
        {
            return await oauthAccessTokenProvider.GetAccessTokenAsync(
                "gmail",
                settings.CredentialSecretName,
                cancellationToken);
        }

        var token = await secretStore.ReadAsync(settings.CredentialSecretName, cancellationToken);
        if (string.IsNullOrWhiteSpace(token))
        {
            throw new InvalidOperationException($"Missing OAuth token '{settings.CredentialSecretName}' for Gmail account {settings.DisplayName}.");
        }

        return token;
    }

    private async Task<QueuedMailOperation> QueueOperationAsync<TPayload>(
        GmailAccountSettings settings,
        MessageOperationKind kind,
        string? localMessageId,
        TPayload payload,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        cancellationToken.ThrowIfCancellationRequested();
        // Serialize before the first await: QueueOutboundAsync disposes its
        // bounded attachment capture when this call first yields.
        var serializedPayload = GmailJsonSerializer.Serialize(payload);
        if (kind is MessageOperationKind.Send or MessageOperationKind.SaveDraft)
            OutboundQueuePayloadAdmission.VerifySerializedLength(serializedPayload, cancellationToken);
        var canonicalIdentity = RequireGmailQueueIdentitySettings(settings);
        if (queueCreationIdentityIssuer is not IRetainedQueueCreationIdentityIssuer issuer)
            throw new InvalidOperationException(
                "Gmail queue creation requires a retained current-account admission.");
        await using var admission = await issuer.AcquireSameCurrentAdmissionAsync(
            canonicalIdentity, settings.CredentialSecretName, settings.WriterGeneration,
            cancellationToken);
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

    private static QueueCreationIdentity RequireGmailQueueIdentitySettings(GmailAccountSettings settings)
    {
        var principal = settings.GooglePrincipal;
        if (principal is not { IsValid: true } ||
            settings.AccountIncarnationId is not { } incarnation ||
            !Guid.TryParseExact(incarnation, "N", out var parsed) ||
            parsed == Guid.Empty || parsed.ToString("N") != incarnation ||
            string.IsNullOrWhiteSpace(settings.AccountId) ||
            string.IsNullOrWhiteSpace(settings.EmailAddress))
            throw new InvalidOperationException(
                "Gmail queued actions require a verified Google principal and canonical account incarnation.");
        return new QueueCreationIdentity(
            settings.AccountId, incarnation, MailProviderKind.Gmail, settings.EmailAddress,
            PrincipalIssuer: principal.Issuer,
            PrincipalSubject: principal.Subject);
    }

    private async Task RequireCurrentGmailQueueAccountAsync(
        GmailAccountSettings settings, CancellationToken cancellationToken)
    {
        var local = (await store.ListAccountsAsync(cancellationToken))
            .SingleOrDefault(account => string.Equals(account.Id, settings.AccountId, StringComparison.Ordinal));
        if (local is null || !local.IsEnabled || local.ProviderKind != MailProviderKind.Gmail ||
            !string.Equals(local.PrimaryAddress, settings.EmailAddress, StringComparison.Ordinal) ||
            !string.Equals(local.AccountIncarnationId, settings.AccountIncarnationId, StringComparison.Ordinal))
            throw new InvalidOperationException(
                "The Gmail queued action belongs to a different or unavailable account incarnation.");
    }

    private async Task RequireGmailReplayCreationIdentityAsync(
        GmailAccountSettings settings, string accessToken, QueuedMailOperation operation,
        CancellationToken cancellationToken)
    {
        if (operation.CreationIdentity != RequireGmailQueueIdentitySettings(settings))
            throw new OperationReplayLeaseLostException(operation.Id);
        await RequireCurrentGmailQueueAccountAsync(settings, cancellationToken);
        await RequireGmailPrincipalAsync(settings, accessToken, cancellationToken);
        await RequireCurrentGmailQueueAccountAsync(settings, cancellationToken);
    }

    private static GmailDraftRequest ToGmailDraftRequest(SendMailRequest request) =>
        new(
            request.From,
            request.To,
            request.Cc,
            request.Bcc,
            request.Subject,
            request.PlainTextBody,
            request.HtmlBody,
            request.Attachments
                .Select(attachment => new GmailAttachment(
                    Id: string.Empty,
                    attachment.FileName,
                    attachment.ContentType,
                    attachment.Content))
                .ToArray(),
            request.ClientOperationId);

    private static void ClearDraftAttachmentBytes(GmailDraftRequest request)
    {
        foreach (var attachment in request.Attachments)
            if (attachment?.Content is { } content) CryptographicOperations.ZeroMemory(content);
    }

    private static GmailLabelMutation ToGmailLabelMutation(QueuedMailOperation operation)
    {
        if (!PayloadHasProperty(operation, "Message"))
        {
            return Deserialize<GmailLabelMutation>(operation);
        }

        return operation.Kind switch
        {
            MessageOperationKind.MarkRead or MessageOperationKind.MarkUnread =>
                ToGmailLabelMutation(DeserializeProviderNeutral<MarkReadMailOperation>(operation)),
            MessageOperationKind.Flag or MessageOperationKind.Unflag =>
                ToGmailLabelMutation(DeserializeProviderNeutral<FlagMailOperation>(operation)),
            MessageOperationKind.Archive =>
                ToGmailLabelMutation(DeserializeProviderNeutral<ArchiveMailOperation>(operation)),
            MessageOperationKind.Move or MessageOperationKind.Restore =>
                ToGmailLabelMutation(DeserializeProviderNeutral<MoveMailOperation>(operation)),
            MessageOperationKind.ApplyLabel or MessageOperationKind.RemoveLabel =>
                ToGmailLabelMutation(DeserializeProviderNeutral<LabelMailOperation>(operation), operation.Kind),
            _ => throw new NotSupportedException($"Operation kind '{operation.Kind}' cannot be converted to a Gmail label mutation.")
        };
    }

    private static GmailLabelMutation ToGmailLabelMutation(MarkReadMailOperation operation) =>
        new(
            operation.Message.ProviderMessageId,
            AddLabelIds: operation.IsRead ? [] : ["UNREAD"],
            RemoveLabelIds: operation.IsRead ? ["UNREAD"] : []);

    private static GmailLabelMutation ToGmailLabelMutation(FlagMailOperation operation) =>
        new(
            operation.Message.ProviderMessageId,
            AddLabelIds: operation.IsFlagged ? ["STARRED"] : [],
            RemoveLabelIds: operation.IsFlagged ? [] : ["STARRED"]);

    private static GmailLabelMutation ToGmailLabelMutation(ArchiveMailOperation operation) =>
        new(
            operation.Message.ProviderMessageId,
            AddLabelIds: [],
            RemoveLabelIds: ["INBOX"]);

    private static GmailLabelMutation ToGmailLabelMutation(MoveMailOperation operation) =>
        new(
            operation.Message.ProviderMessageId,
            AddLabelIds: [operation.DestinationFolderProviderPath],
            RemoveLabelIds: []);

    private static GmailLabelMutation ToGmailLabelMutation(
        LabelMailOperation operation,
        MessageOperationKind kind) =>
        new(
            operation.Message.ProviderMessageId,
            AddLabelIds: kind == MessageOperationKind.ApplyLabel ? [operation.LabelProviderPath] : [],
            RemoveLabelIds: kind == MessageOperationKind.RemoveLabel ? [operation.LabelProviderPath] : []);

    private static GmailDeleteOperation ToGmailDeleteOperation(QueuedMailOperation operation)
    {
        if (!PayloadHasProperty(operation, "Message"))
        {
            return Deserialize<GmailDeleteOperation>(operation);
        }

        var delete = DeserializeProviderNeutral<DeleteMailOperation>(operation);
        return new GmailDeleteOperation(delete.Message.ProviderMessageId, delete.Permanent);
    }

    private static TPayload Deserialize<TPayload>(QueuedMailOperation operation)
    {
        var payload = GmailJsonSerializer.Deserialize<TPayload>(operation.SerializedPayload);
        return payload ?? throw new InvalidOperationException($"Operation '{operation.Id}' has an invalid Gmail payload.");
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

    private static MailAccount ToAccount(GmailAccountSettings settings) =>
        new MailAccount(settings.AccountId, settings.DisplayName, settings.EmailAddress, MailProviderKind.Gmail, true)
        { AccountIncarnationId = settings.AccountIncarnationId,
          InitialSpecialFolderPolicy = settings.InitialSpecialFolderPolicy ?? MailSpecialFolderViewPolicy.NewInstall,
          InitialSpecialFolderBaselineNewInstall = settings.InitialSpecialFolderBaselineNewInstall ??
              (settings.InitialSpecialFolderPolicy is null) };

    private static void RequireBoundGmailSettings(GmailAccountSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (settings.GooglePrincipal?.IsValid != true ||
            !Guid.TryParseExact(settings.AccountIncarnationId, "N", out var incarnation) ||
            incarnation == Guid.Empty ||
            !string.Equals(incarnation.ToString("N"), settings.AccountIncarnationId, StringComparison.Ordinal))
            throw new InvalidOperationException("The Gmail account principal is not admitted for this sync.");
    }

    private async Task RequireGmailPrincipalAsync(GmailAccountSettings settings, string accessToken,
        CancellationToken cancellationToken)
    {
        RequireBoundGmailSettings(settings);
        if (settings.GooglePrincipal?.IsValid != true || settings.AccountIncarnationId is null ||
            client is not IGmailMailboxIdentityObservationClient mailbox ||
            client is not IGmailGoogleSubjectObservationClient subject)
            throw new InvalidOperationException("The Gmail account principal is not admitted for this sync.");
        var mailboxIdentity = await mailbox.ObserveCurrentMailboxIdentityAsync(accessToken, cancellationToken);
        if (mailboxIdentity.Issue == GmailMailboxIdentityObservationIssue.AuthorizationUnavailable)
            throw new ProviderAuthenticationRejectedException("gmail", "Gmail");
        var googleIdentity = await subject.ObserveGoogleSubjectAsync(accessToken, cancellationToken);
        if (googleIdentity.Issue == GmailMailboxIdentityObservationIssue.AuthorizationUnavailable)
            throw new ProviderAuthenticationRejectedException("gmail", "Gmail");
        if (mailboxIdentity.Outcome != GmailMailboxIdentityObservationOutcome.Observed ||
            mailboxIdentity.Issue != GmailMailboxIdentityObservationIssue.None ||
            googleIdentity.Outcome != GmailMailboxIdentityObservationOutcome.Observed ||
            googleIdentity.Issue != GmailMailboxIdentityObservationIssue.None ||
            !string.Equals(mailboxIdentity.EmailAddress, settings.EmailAddress, StringComparison.Ordinal) ||
            !string.Equals(googleIdentity.Subject, settings.GooglePrincipal.Subject, StringComparison.Ordinal))
            throw new InvalidOperationException("The selected Gmail credential no longer matches this account's admitted Google subject.");
    }

    private static MailLabel ToLabel(GmailAccountSettings settings, GmailLabel label) =>
        new(LabelId(settings, label.Id), settings.AccountId, label.Name, label.Color, label.Id);

    private static MailFolder ToFolder(
        GmailAccountSettings settings,
        GmailLabel label,
        long totalCount,
        long unreadCount) =>
        new(
            Id: FolderId(settings, label.Id),
            AccountId: settings.AccountId,
            Name: DisplayLabelName(label),
            Kind: FolderKind(label.Id),
            ProviderPath: label.Id,
            TotalCount: totalCount,
            UnreadCount: unreadCount);

    private static MailMessageSummary ToSummary(
        GmailAccountSettings settings,
        GmailMessageSummary summary) =>
        new(
            Id: MessageId(settings, summary.Id),
            AccountId: settings.AccountId,
            FolderId: FolderId(settings, PrimaryFolderLabel(summary.LabelIds)),
            From: summary.From,
            To: summary.To,
            Cc: summary.Cc,
            Subject: summary.Subject,
            BodyPreview: summary.Snippet,
            Date: summary.Date,
            IsRead: !summary.IsUnread,
            IsFlagged: summary.IsStarred,
            HasAttachments: summary.HasAttachments,
            ThreadId: StableId(settings.AccountId, "gmail-thread", summary.ThreadId),
            ProviderMessageId: summary.Id);

    private static string PrimaryFolderLabel(IReadOnlyList<string> labels)
    {
        foreach (var candidate in new[] { "INBOX", "SENT", "DRAFT", "TRASH", "SPAM", "CATEGORY_PERSONAL", "CATEGORY_UPDATES" })
        {
            if (labels.Contains(candidate, StringComparer.Ordinal))
            {
                return candidate;
            }
        }

        return labels.FirstOrDefault(label => !label.Equals("UNREAD", StringComparison.Ordinal) && !label.Equals("STARRED", StringComparison.Ordinal)) ?? "INBOX";
    }

    private static WellKnownFolder FolderKind(string labelId) =>
        labelId switch
        {
            "INBOX" => WellKnownFolder.Inbox,
            "SENT" => WellKnownFolder.Sent,
            "DRAFT" => WellKnownFolder.Drafts,
            "TRASH" => WellKnownFolder.Trash,
            "SPAM" => WellKnownFolder.Junk,
            "CHAT" => WellKnownFolder.Custom,
            "CATEGORY_PERSONAL" => WellKnownFolder.Inbox,
            "CATEGORY_UPDATES" => WellKnownFolder.Custom,
            "CATEGORY_PROMOTIONS" => WellKnownFolder.Custom,
            "CATEGORY_SOCIAL" => WellKnownFolder.Custom,
            "CATEGORY_FORUMS" => WellKnownFolder.Custom,
            "IMPORTANT" => WellKnownFolder.Custom,
            "STARRED" => WellKnownFolder.Custom,
            _ => WellKnownFolder.Custom
        };

    private static string DisplayLabelName(GmailLabel label) =>
        label.Id switch
        {
            "INBOX" => "Inbox",
            "SENT" => "Sent",
            "DRAFT" => "Drafts",
            "TRASH" => "Trash",
            "SPAM" => "Spam",
            "STARRED" => "Starred",
            "IMPORTANT" => "Important",
            "CATEGORY_PERSONAL" => "Personal",
            "CATEGORY_UPDATES" => "Updates",
            "CATEGORY_PROMOTIONS" => "Promotions",
            "CATEGORY_SOCIAL" => "Social",
            "CATEGORY_FORUMS" => "Forums",
            _ => label.Name
        };

    private static string FolderId(GmailAccountSettings settings, string labelId) =>
        StableId(settings.AccountId, "gmail-folder", labelId);

    private static string LabelId(GmailAccountSettings settings, string labelId) =>
        StableId(settings.AccountId, "gmail-label", labelId);

    private static string MessageId(GmailAccountSettings settings, string messageId) =>
        StableId(settings.AccountId, "gmail-message", messageId);

    private static string StableId(params string[] parts)
    {
        var joined = string.Join('\u001f', parts);
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(joined));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    private static string ActionableProviderError(string provider, Exception exception) =>
        exception switch
        {
            GmailRateLimitException => $"{provider} is rate limiting this action. Retry later.",
            TimeoutException => $"{provider} operation timed out. Review the outcome before retrying.",
            _ => $"{provider} operation failed. Review the account and retry."
        };
    private async Task<(int Succeeded, int Failed)> ReplayOwnedClaimBodyAsync(
        GmailAccountSettings settings, ClaimedProviderCompletionContext completion,
        CancellationToken cancellationToken)
    {
        var operation = completion.Claim;
        var leaseOwner = completion.LeaseOwner;
        var succeeded = 0; var failed = 0;
            try
            {
                if (!string.Equals(operation.AccountId, settings.AccountId, StringComparison.Ordinal) ||
                    operation.CreationIdentity != RequireGmailQueueIdentitySettings(settings))
                    throw new OperationReplayLeaseLostException(operation.Id);
                await OperationReplayLeaseRunner.RunAsync(
                    store,
                    operation,
                    leaseOwner,
                    replayLeaseOptions,
                    async providerCancellation =>
                    {
                        // The credential may have rotated since the preceding claim.
                        var claimAccessToken = await ReadAccessTokenAsync(settings, providerCancellation);
                        await ReplayOrVerifyWithAuthenticationRecoveryAsync(
                            settings,
                            claimAccessToken,
                            operation,
                            providerCancellation);
                    },
                    cancellationToken);
                if (await completion.CompleteAsync(DateTimeOffset.UtcNow))
                {
                    succeeded++;
                }
                else
                {
                    failed++;
                }
            }
            catch (OperationReplayLeaseLostException caught)
            {
                completion.RecordFirstFailure(caught);
                var reason = OperationReplayRecovery.RequiresManualReview(operation.Kind)
                    ? OperationReplayRecovery.ReviewReason(operation.Kind)
                    : "Tapal could not verify this queued action’s local message owner, provider item, or replay lease. Review it before retrying.";
                if (!await completion.HoldAsync(reason, DateTimeOffset.UtcNow))
                    throw;
                failed++;
            }
            catch (OAuthReconnectRequiredException exception)
            {
                completion.RecordFirstFailure(exception);
                if (!await completion.FailAsync("Gmail sign-in needs to be renewed before Tapal retries this queued action.", DateTimeOffset.UtcNow))
                    throw new OperationReplayLeaseLostException(operation.Id, exception);
                throw;
            }
            catch (ProviderMessageNotFoundException) when (
                !OperationReplayRecovery.RequiresManualReview(operation.Kind))
            {
                var resolvedAt = DateTimeOffset.UtcNow;
                if (OperationReplayRecovery.MissingMessageSatisfiesOperation(operation))
                {
                    if (await completion.CompleteAsync(resolvedAt))
                    {
                        succeeded++;
                    }
                    else
                    {
                        failed++;
                    }
                }
                else if (!await completion.ConflictAsync(OperationReplayRecovery.ConflictReason(operation.Kind), resolvedAt))
                {
                    failed++;
                }
            }
            catch (ProviderDestinationNotFoundException) when (
                !OperationReplayRecovery.RequiresManualReview(operation.Kind))
            {
                if (!await completion.ConflictAsync(OperationReplayRecovery.ConflictReason(operation.Kind), DateTimeOffset.UtcNow))
                {
                    failed++;
                }
            }
            catch (GmailRateLimitException exception) when (
                operation.Kind != MessageOperationKind.Send ||
                QueuedOutboundPayloadAdmission.Admit(operation, cancellationToken) != QueuedOutboundPayloadShape.TrackedSend)
            {
                completion.RecordFirstFailure(exception);
                if (!await completion.FailAsync(ActionableProviderError("Gmail", exception), DateTimeOffset.UtcNow))
                    throw new OperationReplayLeaseLostException(operation.Id, exception);
                failed++;
            }
            catch (Exception exception) when (
                OperationReplayRecovery.RequiresManualReview(operation.Kind) &&
                exception is not OperationCanceledException &&
                exception is not ProviderOperationRejectedException)
            {
                completion.RecordFirstFailure(exception);
                await completion.HoldAsync(OperationReplayRecovery.ReviewReason(operation.Kind), DateTimeOffset.UtcNow);
                failed++;
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                completion.RecordFirstFailure(exception);
                if (!await completion.FailAsync(ActionableProviderError("Gmail", exception), DateTimeOffset.UtcNow))
                    throw new OperationReplayLeaseLostException(operation.Id, exception);
                failed++;
            }
        if (!completion.TerminalCommitted) throw new OperationReplayLeaseLostException(operation.Id);
        return (succeeded, failed);
    }

}
