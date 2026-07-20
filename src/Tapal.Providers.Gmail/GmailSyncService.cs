using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Platform;
using Tapal.Providers.OAuth;

namespace Tapal.Providers.Gmail;

public sealed class GmailSyncService
{
    private readonly IGmailApiClient client;
    private readonly ILocalMailStore store;
    private readonly ISecretStore secretStore;
    private readonly IOAuthAccessTokenProvider? oauthAccessTokenProvider;
    private readonly OperationReplayLeaseOptions replayLeaseOptions;

    public GmailSyncService(
        IGmailApiClient client,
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

    public async Task<ProviderSyncSummary> SyncAsync(
        GmailAccountSettings settings,
        GmailSyncOptions options,
        CancellationToken cancellationToken)
    {
        var accessToken = await ReadAccessTokenAsync(settings, cancellationToken);
        await store.InitializeAsync(cancellationToken);
        await store.UpsertAccountAsync(ToAccount(settings), cancellationToken);

        var labels = await client.ListLabelsAsync(settings, accessToken, cancellationToken);
        await store.UpsertLabelsAsync(labels.Select(label => ToLabel(settings, label)).ToArray(), cancellationToken);
        await store.UpsertFoldersAsync(labels.Select(label => ToFolder(settings, label, 0, 0)).ToArray(), cancellationToken);

        var importedMessages = new HashSet<string>(StringComparer.Ordinal);
        var messagesImported = 0;
        var bodiesDownloaded = 0;

        foreach (var label in labels)
        {
            var summaries = await client.ListMessageSummariesAsync(
                settings,
                accessToken,
                label.Id,
                settings.MaxMessagesPerLabel,
                settings.SearchQuery,
                cancellationToken);
            var mappedSummaries = summaries.Select(summary => ToSummary(settings, summary)).ToArray();

            await store.UpsertFoldersAsync(
                [ToFolder(settings, label, summaries.Count, summaries.Count(summary => summary.IsUnread))],
                cancellationToken);
            await store.UpsertMessageSummariesAsync(mappedSummaries, cancellationToken);

            foreach (var summary in summaries)
            {
                await store.UpsertMessageLabelsAsync(
                    MessageId(settings, summary.Id),
                    summary.LabelIds.Select(labelId => LabelId(settings, labelId)).ToArray(),
                    cancellationToken);
            }

            messagesImported += mappedSummaries.Length;

            if (options.DownloadBodies)
            {
                foreach (var summary in summaries.Take(options.BodyDownloadLimitPerLabel))
                {
                    if (!importedMessages.Add(summary.Id))
                    {
                        continue;
                    }

                    var message = await client.GetMessageAsync(settings, accessToken, summary.Id, cancellationToken);
                    if (message is null)
                    {
                        continue;
                    }

                    await SaveMessageAsync(settings, message, cancellationToken);
                    bodiesDownloaded++;
                }
            }

            await store.SaveSyncCheckpointAsync(
                new SyncCheckpoint(
                    AccountId: settings.AccountId,
                    FolderId: FolderId(settings, label.Id),
                    ProviderState: $"gmail-label={label.Id};messages={summaries.Count};query={settings.SearchQuery ?? string.Empty}",
                    UpdatedAt: DateTimeOffset.UtcNow),
                cancellationToken);
        }

        return new ProviderSyncSummary(
            AccountId: settings.AccountId,
            FoldersDiscovered: labels.Count,
            MessagesImported: messagesImported,
            BodiesDownloaded: bodiesDownloaded,
            CompletedAt: DateTimeOffset.UtcNow);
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
        QueueOperationAsync(settings, MessageOperationKind.Send, null, request, cancellationToken);

    public Task<QueuedMailOperation> QueueDraftAsync(
        GmailAccountSettings settings,
        GmailDraftRequest request,
        CancellationToken cancellationToken) =>
        QueueOperationAsync(settings, MessageOperationKind.SaveDraft, null, request, cancellationToken);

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
        var accessToken = await ReadAccessTokenAsync(settings, cancellationToken);
        await ReconcileReviewRequiredOperationsAsync(settings, accessToken, limit, cancellationToken);
        var leaseOwner = OperationReplayLease.CreateOwner("gmail", settings.AccountId);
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
                    "Gmail sign-in needs to be renewed before Tapal retries this queued action.",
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
            catch (GmailRateLimitException exception)
            {
                await store.MarkClaimedOperationFailedAsync(
                    operation,
                    leaseOwner,
                    ActionableProviderError("Gmail", exception),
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
                    ActionableProviderError("Gmail", exception),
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
        GmailAccountSettings settings,
        string accessToken,
        int limit,
        CancellationToken cancellationToken)
    {
        if (client is not IGmailOperationReconciliationClient reconciliationClient)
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
        GmailAccountSettings settings,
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
                throw new ProviderOperationStateVerificationException("Gmail", operation.Id);
            }
        }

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
            await ReplayOrVerifyOperationAsync(settings, accessToken, operation, cancellationToken);
            return accessToken;
        }
        catch (ProviderAuthenticationRejectedException exception)
        {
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
            return ProviderOperationStateMatch.Applied;
        }

        var labels = state.LabelIds;
        var applied = operation.Kind == MessageOperationKind.Delete
            ? labels.Contains("TRASH", StringComparer.Ordinal)
            : ToGmailLabelMutation(operation).AddLabelIds.All(label => labels.Contains(label, StringComparer.Ordinal)) &&
              ToGmailLabelMutation(operation).RemoveLabelIds.All(label => !labels.Contains(label, StringComparer.Ordinal));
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
                var send = ToGmailDraftRequest(DeserializeProviderNeutral<SendMailRequest>(operation)) with
                {
                    ClientOperationId = ProviderOperationIdentity.FromQueueOperation(operation.Id)
                };
                var sendResult = await client.SendAsync(settings, accessToken, send, cancellationToken);
                if (!sendResult.Sent)
                {
                    throw new ProviderOperationRejectedException(sendResult.ErrorMessage ?? "Gmail send failed.");
                }

                break;

            case MessageOperationKind.SaveDraft:
                var draft = (PayloadHasProperty(operation, "Draft")
                    ? ToGmailDraftRequest(DeserializeProviderNeutral<SaveDraftOperation>(operation).Draft)
                    : Deserialize<GmailDraftRequest>(operation)) with
                {
                    ClientOperationId = ProviderOperationIdentity.FromQueueOperation(operation.Id)
                };
                await client.CreateDraftAsync(settings, accessToken, draft, cancellationToken);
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
                await client.ModifyLabelsAsync(
                    settings,
                    accessToken,
                    ToGmailLabelMutation(operation),
                    cancellationToken);
                break;

            case MessageOperationKind.Delete:
                var delete = ToGmailDeleteOperation(operation);
                if (delete.Permanent)
                {
                    await client.DeleteAsync(settings, accessToken, delete.MessageId, cancellationToken);
                }
                else
                {
                    await client.TrashAsync(settings, accessToken, delete.MessageId, cancellationToken);
                }

                break;

            default:
                throw new NotSupportedException($"Operation kind '{operation.Kind}' is not supported by Gmail replay.");
        }
    }

    private async Task SaveMessageAsync(
        GmailAccountSettings settings,
        GmailMessage message,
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
            message.Summary.LabelIds.Select(labelId => LabelId(settings, labelId)).ToArray(),
            cancellationToken);
    }

    private async Task<string> ReadAccessTokenAsync(
        GmailAccountSettings settings,
        CancellationToken cancellationToken)
    {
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

    private Task<QueuedMailOperation> QueueOperationAsync<TPayload>(
        GmailAccountSettings settings,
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
            SerializedPayload: GmailJsonSerializer.Serialize(payload),
            AttemptCount: 0);

        return store.EnqueueOperationAsync(operation, cancellationToken);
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

    private static TPayload DeserializeProviderNeutral<TPayload>(QueuedMailOperation operation) =>
        ProviderNeutralMailOperationPayloads.Deserialize<TPayload>(operation);

    private static bool PayloadHasProperty(QueuedMailOperation operation, string propertyName)
    {
        using var document = JsonDocument.Parse(operation.SerializedPayload);
        return document.RootElement.ValueKind == JsonValueKind.Object &&
            document.RootElement.TryGetProperty(propertyName, out _);
    }

    private static MailAccount ToAccount(GmailAccountSettings settings) =>
        new(settings.AccountId, settings.DisplayName, settings.EmailAddress, MailProviderKind.Gmail, true);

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
        exception is GmailRateLimitException
            ? exception.Message
            : $"{provider} operation failed: {exception.Message}";
}
