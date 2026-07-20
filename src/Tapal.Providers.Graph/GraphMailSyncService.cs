using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Platform;
using Tapal.Providers.OAuth;

namespace Tapal.Providers.Graph;

public sealed class GraphMailSyncService
{
    private readonly IGraphMailClient client;
    private readonly ILocalMailStore store;
    private readonly ISecretStore secretStore;
    private readonly IOAuthAccessTokenProvider? oauthAccessTokenProvider;
    private readonly OperationReplayLeaseOptions replayLeaseOptions;

    public GraphMailSyncService(
        IGraphMailClient client,
        ILocalMailStore store,
        ISecretStore secretStore,
        IOAuthAccessTokenProvider? oauthAccessTokenProvider = null,
        OperationReplayLeaseOptions? replayLeaseOptions = null)
    {
        this.client = client;
        this.store = store;
        this.secretStore = secretStore;
        this.oauthAccessTokenProvider = oauthAccessTokenProvider;
        this.replayLeaseOptions = replayLeaseOptions ?? OperationReplayLease.DefaultOptions;
        this.replayLeaseOptions.Validate();
    }

    public Task<ProviderSyncSummary> SyncAsync(
        GraphAccountSettings settings,
        GraphSyncOptions options,
        CancellationToken cancellationToken) =>
        SyncCoreAsync(settings, options, query: null, cancellationToken);

    public Task<ProviderSyncSummary> SyncSearchAsync(
        GraphAccountSettings settings,
        GraphSyncOptions options,
        MailSearchQuery query,
        CancellationToken cancellationToken) =>
        SyncCoreAsync(settings, options, GraphSearchQueryBuilder.FromMailSearchQuery(query), cancellationToken);

    private async Task<ProviderSyncSummary> SyncCoreAsync(
        GraphAccountSettings settings,
        GraphSyncOptions options,
        GraphMessageQuery? query,
        CancellationToken cancellationToken)
    {
        var accessToken = await ReadAccessTokenAsync(settings, cancellationToken);
        await store.InitializeAsync(cancellationToken);
        await store.UpsertAccountAsync(ToAccount(settings), cancellationToken);

        var folders = await client.ListFoldersAsync(settings, accessToken, cancellationToken);
        var categories = await client.ListCategoriesAsync(settings, accessToken, cancellationToken);
        await store.UpsertFoldersAsync(folders.Select(folder => ToFolder(settings, folder)).ToArray(), cancellationToken);
        await store.UpsertLabelsAsync(categories.Select(category => ToLabel(settings, category)).ToArray(), cancellationToken);

        var messageCount = 0;
        var bodyCount = 0;

        foreach (var folder in folders)
        {
            var summaries = await client.ListMessagesAsync(
                settings,
                accessToken,
                folder.Id,
                settings.MaxMessagesPerFolder,
                query,
                cancellationToken);
            var mappedSummaries = summaries.Select(summary => ToSummary(settings, summary)).ToArray();
            await store.UpsertMessageSummariesAsync(mappedSummaries, cancellationToken);

            foreach (var summary in summaries)
            {
                await store.UpsertMessageLabelsAsync(
                    MessageId(settings, summary.Id),
                    summary.CategoryIds.Select(categoryId => LabelId(settings, categoryId)).ToArray(),
                    cancellationToken);
            }

            messageCount += mappedSummaries.Length;

            if (options.DownloadBodies)
            {
                foreach (var summary in summaries.Take(options.BodyDownloadLimitPerFolder))
                {
                    var message = await client.GetMessageAsync(settings, accessToken, summary.Id, cancellationToken);
                    if (message is null)
                    {
                        continue;
                    }

                    await SaveMessageAsync(settings, message, cancellationToken);
                    bodyCount++;
                }
            }

            await store.SaveSyncCheckpointAsync(
                new SyncCheckpoint(
                    AccountId: settings.AccountId,
                    FolderId: FolderId(settings, folder.Id),
                    ProviderState: $"graph-folder={folder.Id};messages={summaries.Count};filter={query?.Filter ?? string.Empty}",
                    UpdatedAt: DateTimeOffset.UtcNow),
                cancellationToken);
        }

        return new ProviderSyncSummary(
            AccountId: settings.AccountId,
            FoldersDiscovered: folders.Count,
            MessagesImported: messageCount,
            BodiesDownloaded: bodyCount,
            CompletedAt: DateTimeOffset.UtcNow);
    }

    public Task<QueuedMailOperation> QueueSendAsync(
        GraphAccountSettings settings,
        GraphDraftRequest request,
        CancellationToken cancellationToken) =>
        QueueOperationAsync(settings, MessageOperationKind.Send, null, request, cancellationToken);

    public Task<QueuedMailOperation> QueueDraftAsync(
        GraphAccountSettings settings,
        GraphDraftRequest request,
        CancellationToken cancellationToken) =>
        QueueOperationAsync(settings, MessageOperationKind.SaveDraft, null, request, cancellationToken);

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

    public async Task<ProviderOperationReplaySummary> ReplayQueuedOperationsAsync(
        GraphAccountSettings settings,
        int limit,
        CancellationToken cancellationToken)
    {
        var accessToken = await ReadAccessTokenAsync(settings, cancellationToken);
        await ReconcileReviewRequiredOperationsAsync(settings, accessToken, limit, cancellationToken);
        var leaseOwner = OperationReplayLease.CreateOwner("graph", settings.AccountId);
        var replayLimit = Math.Max(1, limit);
        var processed = 0;
        var succeeded = 0;
        var failed = 0;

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
                await OperationReplayLeaseRunner.RunAsync(
                    store,
                    operation.Id,
                    leaseOwner,
                    replayLeaseOptions,
                    async providerCancellation =>
                    {
                        accessToken = await ReplayOrVerifyWithAuthenticationRecoveryAsync(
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
                    failed++;
                }
            }
            catch (OperationReplayLeaseLostException)
            {
                if (OperationReplayRecovery.RequiresManualReview(operation.Kind))
                {
                    await store.MarkClaimedOperationRequiresReviewAsync(
                        operation.Id,
                        leaseOwner,
                        OperationReplayRecovery.ReviewReason(operation.Kind),
                        DateTimeOffset.UtcNow,
                        CancellationToken.None);
                }

                failed++;
            }
            catch (OAuthReconnectRequiredException)
            {
                await store.MarkClaimedOperationFailedAsync(
                    operation,
                    leaseOwner,
                    "Microsoft sign-in needs to be renewed before Tapal retries this queued action.",
                    DateTimeOffset.UtcNow,
                    CancellationToken.None);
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
            catch (GraphRateLimitException exception)
            {
                await store.MarkClaimedOperationFailedAsync(
                    operation,
                    leaseOwner,
                    ActionableProviderError("Microsoft Graph", exception),
                    DateTimeOffset.UtcNow,
                    cancellationToken);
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
                await store.MarkClaimedOperationFailedAsync(
                    operation,
                    leaseOwner,
                    ActionableProviderError("Microsoft Graph", exception),
                    DateTimeOffset.UtcNow,
                    cancellationToken);
                failed++;
            }
        }

        var unresolvedConflicts = await store.CountOperationConflictsAsync(
            settings.AccountId,
            cancellationToken);
        return new ProviderOperationReplaySummary(
            Processed: processed,
            Succeeded: succeeded,
            Failed: failed,
            CompletedAt: DateTimeOffset.UtcNow,
            Conflicted: unresolvedConflicts);
    }

    private async Task ReconcileReviewRequiredOperationsAsync(
        GraphAccountSettings settings,
        string accessToken,
        int limit,
        CancellationToken cancellationToken)
    {
        if (client is not IGraphOperationReconciliationClient reconciliationClient)
        {
            return;
        }

        var reviewOperations = await store.ListReviewRequiredOperationsAsync(
            settings.AccountId,
            Math.Clamp(limit, 1, OperationReplayRecovery.MaxReconciliationsPerRun),
            cancellationToken);
        foreach (var operation in reviewOperations.Where(operation =>
                     OperationReplayRecovery.RequiresManualReview(operation.Kind)))
        {
            var identity = ProviderOperationIdentity.FromQueueOperation(operation.Id);
            bool found;
            try
            {
                found = await reconciliationClient.ContainsOperationIdentityAsync(
                    settings,
                    accessToken,
                    identity,
                    operation.Kind,
                    cancellationToken);
                if (!found &&
                    ProviderOperationFallbackFingerprint.TryCreate(operation, out var criteria))
                {
                    var fallback = await reconciliationClient.FindFallbackMatchesAsync(
                        settings,
                        accessToken,
                        criteria,
                        operation.Kind,
                        cancellationToken);
                    found = fallback.HasUniqueExactMatch;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception)
            {
                continue;
            }

            if (found)
            {
                await store.MarkOperationReconciledAsync(
                    operation.Id,
                    DateTimeOffset.UtcNow,
                    cancellationToken);
            }
        }
    }

    private async Task ReplayOrVerifyOperationAsync(
        GraphAccountSettings settings,
        string accessToken,
        QueuedMailOperation operation,
        CancellationToken cancellationToken)
    {
        if (OperationReplayRecovery.RequiresProviderStateVerification(operation))
        {
            var match = await MatchProviderStateAsync(settings, accessToken, operation, cancellationToken);
            if (match == ProviderOperationStateMatch.Applied)
            {
                return;
            }

            if (match == ProviderOperationStateMatch.Unknown)
            {
                throw new ProviderOperationStateVerificationException("Microsoft Graph", operation.Id);
            }
        }

        await ReplayOperationAsync(settings, accessToken, operation, cancellationToken);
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

        var state = await stateClient.GetMessageStateAsync(
            settings,
            accessToken,
            messageId,
            cancellationToken);
        if (!state.Exists)
        {
            return ProviderOperationStateMatch.Applied;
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
                var send = ToGraphDraftRequest(DeserializeProviderNeutral<SendMailRequest>(operation)) with
                {
                    ClientOperationId = ProviderOperationIdentity.FromQueueOperation(operation.Id)
                };
                var sendResult = await client.SendAsync(settings, accessToken, send, cancellationToken);
                if (!sendResult.Sent)
                {
                    throw new ProviderOperationRejectedException(
                        sendResult.ErrorMessage ?? "Microsoft Graph send failed.");
                }

                break;

            case MessageOperationKind.SaveDraft:
                await client.CreateDraftAsync(
                    settings,
                    accessToken,
                    (PayloadHasProperty(operation, "Draft")
                        ? ToGraphDraftRequest(DeserializeProviderNeutral<SaveDraftOperation>(operation).Draft)
                        : Deserialize<GraphDraftRequest>(operation)) with
                    {
                        ClientOperationId = ProviderOperationIdentity.FromQueueOperation(operation.Id)
                    },
                    cancellationToken);
                break;

            case MessageOperationKind.Move:
            case MessageOperationKind.Restore:
            case MessageOperationKind.Archive:
                await client.MoveAsync(
                    settings,
                    accessToken,
                    ToGraphMoveOperation(operation),
                    cancellationToken);
                break;

            case MessageOperationKind.Delete:
                await client.DeleteAsync(
                    settings,
                    accessToken,
                    ToGraphDeleteOperation(operation),
                    cancellationToken);
                break;

            case MessageOperationKind.MarkRead:
            case MessageOperationKind.MarkUnread:
                await client.SetReadAsync(
                    settings,
                    accessToken,
                    ToGraphReadOperation(operation),
                    cancellationToken);
                break;

            case MessageOperationKind.Flag:
            case MessageOperationKind.Unflag:
                await client.SetFlagAsync(
                    settings,
                    accessToken,
                    ToGraphFlagOperation(operation),
                    cancellationToken);
                break;

            case MessageOperationKind.ApplyLabel:
            case MessageOperationKind.RemoveLabel:
                await ReplayCategoryMutationAsync(settings, accessToken, operation, cancellationToken);
                break;

            default:
                throw new NotSupportedException($"Operation kind '{operation.Kind}' is not supported by Microsoft Graph replay.");
        }
    }

    private async Task SaveMessageAsync(
        GraphAccountSettings settings,
        GraphMessage message,
        CancellationToken cancellationToken)
    {
        var summary = ToSummary(settings, message.Summary);
        await store.UpsertMessageAsync(
            new MailMessage(
                Summary: summary with { HasAttachments = message.Attachments.Count > 0 },
                PlainTextBody: message.PlainTextBody,
                HtmlBody: message.HtmlBody,
                Parts: message.Parts,
                Attachments: [],
                IsBodyTruncated: false),
            rawMimeStorageKey: $"raw/{summary.Id}.eml",
            cancellationToken);

        var attachments = new List<AttachmentMetadata>();
        foreach (var attachment in message.Attachments)
        {
            attachments.Add(await store.SaveAttachmentAsync(
                summary.Id,
                attachment.FileName,
                attachment.ContentType,
                new MemoryStream(attachment.Content),
                cancellationToken));
        }

        if (attachments.Count > 0)
        {
            await store.UpsertMessageAsync(
                new MailMessage(
                    Summary: summary with { HasAttachments = true },
                    PlainTextBody: message.PlainTextBody,
                    HtmlBody: message.HtmlBody,
                    Parts: message.Parts,
                    Attachments: attachments,
                    IsBodyTruncated: false),
                rawMimeStorageKey: $"raw/{summary.Id}.eml",
                cancellationToken);
        }

        await store.SaveRawMimeAsync(summary.Id, new MemoryStream(message.RawMime), cancellationToken);
        await store.UpsertMessageLabelsAsync(
            summary.Id,
            message.Summary.CategoryIds.Select(categoryId => LabelId(settings, categoryId)).ToArray(),
            cancellationToken);
    }

    private async Task<string> ReadAccessTokenAsync(
        GraphAccountSettings settings,
        CancellationToken cancellationToken)
    {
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

    private Task<QueuedMailOperation> QueueOperationAsync<TPayload>(
        GraphAccountSettings settings,
        MessageOperationKind kind,
        string? localMessageId,
        TPayload payload,
        CancellationToken cancellationToken)
    {
        var operation = new QueuedMailOperation(
            Id: $"{kind.ToString().ToLowerInvariant()}-{Guid.NewGuid():N}",
            Kind: kind,
            AccountId: settings.AccountId,
            MessageId: localMessageId,
            CreatedAt: DateTimeOffset.UtcNow,
            SerializedPayload: GraphJsonSerializer.Serialize(payload),
            AttemptCount: 0);

        return store.EnqueueOperationAsync(operation, cancellationToken);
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
        var message = await client.GetMessageAsync(
            settings,
            accessToken,
            label.Message.ProviderMessageId,
            cancellationToken);
        if (message is null)
        {
            throw new InvalidOperationException($"Microsoft Graph message '{label.Message.ProviderMessageId}' was not found for category update.");
        }

        var categories = message.Summary.CategoryIds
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

        await client.SetCategoriesAsync(
            settings,
            accessToken,
            new GraphCategoryUpdateOperation(label.Message.ProviderMessageId, categories),
            cancellationToken);
    }

    private static TPayload Deserialize<TPayload>(QueuedMailOperation operation)
    {
        var payload = GraphJsonSerializer.Deserialize<TPayload>(operation.SerializedPayload);
        return payload ?? throw new InvalidOperationException($"Operation '{operation.Id}' has an invalid Microsoft Graph payload.");
    }

    private static TPayload DeserializeProviderNeutral<TPayload>(QueuedMailOperation operation) =>
        ProviderNeutralMailOperationPayloads.Deserialize<TPayload>(operation);

    private static bool PayloadHasProperty(QueuedMailOperation operation, string propertyName)
    {
        using var document = JsonDocument.Parse(operation.SerializedPayload);
        return document.RootElement.ValueKind == JsonValueKind.Object &&
            document.RootElement.TryGetProperty(propertyName, out _);
    }

    private static MailAccount ToAccount(GraphAccountSettings settings) =>
        new(settings.AccountId, settings.DisplayName, settings.EmailAddress, MailProviderKind.MicrosoftGraph, true);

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
            ProviderMessageId: summary.Id);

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
        exception is GraphRateLimitException
            ? exception.Message
            : $"{provider} operation failed: {exception.Message}";
}
