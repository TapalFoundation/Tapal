using System.Text;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Platform;
using Tapal.Providers.ImapSmtp.Configuration;
using Tapal.Providers.ImapSmtp.Protocol;

namespace Tapal.Providers.ImapSmtp.Sync;

public sealed record ImapSmtpSyncOptions(
    bool DownloadBodies,
    int BodyDownloadLimitPerFolder,
    bool UseIdleWhenAvailable);

public sealed record OutboxReplaySummary(
    int Processed,
    int Sent,
    int Failed,
    DateTimeOffset CompletedAt);

public sealed class ImapSmtpSyncService
{
    private readonly IImapGateway imapGateway;
    private readonly ISmtpGateway smtpGateway;
    private readonly IPop3Gateway pop3Gateway;
    private readonly ILocalMailStore store;
    private readonly ISecretStore secretStore;
    private readonly OperationReplayLeaseOptions replayLeaseOptions;

    public ImapSmtpSyncService(
        IImapGateway imapGateway,
        ISmtpGateway smtpGateway,
        IPop3Gateway pop3Gateway,
        ILocalMailStore store,
        ISecretStore secretStore,
        OperationReplayLeaseOptions? replayLeaseOptions = null)
    {
        this.imapGateway = imapGateway;
        this.smtpGateway = smtpGateway;
        this.pop3Gateway = pop3Gateway;
        this.store = store;
        this.secretStore = secretStore;
        this.replayLeaseOptions = replayLeaseOptions ?? OperationReplayLease.DefaultOptions;
        this.replayLeaseOptions.Validate();
    }

    public Task<ProviderSyncSummary> SyncAsync(
        ImapSmtpAccountSettings settings,
        ImapSmtpSyncOptions options,
        CancellationToken cancellationToken) =>
        SyncCoreAsync(settings, options, searchQuery: null, cancellationToken);

    public Task<ProviderSyncSummary> SyncSearchAsync(
        ImapSmtpAccountSettings settings,
        ImapSmtpSyncOptions options,
        MailSearchQuery query,
        CancellationToken cancellationToken) =>
        SyncCoreAsync(settings, options, ImapSearchQueryBuilder.FromMailSearchQuery(query), cancellationToken);

    private async Task<ProviderSyncSummary> SyncCoreAsync(
        ImapSmtpAccountSettings settings,
        ImapSmtpSyncOptions options,
        RemoteMessageSearchQuery? searchQuery,
        CancellationToken cancellationToken)
    {
        var secret = await ReadSecretAsync(settings, cancellationToken);
        await store.InitializeAsync(cancellationToken);
        await store.UpsertAccountAsync(ToAccount(settings), cancellationToken);

        if (settings.PreferPop3Import && settings.Pop3 is not null)
        {
            return await ImportPop3Async(settings, secret, cancellationToken);
        }

        var folders = await imapGateway.ListFoldersAsync(settings, secret, cancellationToken);
        var tapalFolders = folders.Select(folder => ToFolder(settings, folder)).ToArray();
        await store.UpsertFoldersAsync(tapalFolders, cancellationToken);

        var messageCount = 0;
        var bodyCount = 0;

        foreach (var folder in folders)
        {
            var summaries = searchQuery is null
                ? await imapGateway.FetchMessageSummariesAsync(
                    settings,
                    secret,
                    folder,
                    settings.MaxMessagesPerFolder,
                    cancellationToken)
                : await imapGateway.SearchMessageSummariesAsync(
                    settings,
                    secret,
                    folder,
                    settings.MaxMessagesPerFolder,
                    searchQuery,
                    cancellationToken);
            var mappedSummaries = summaries
                .Select(summary => ToSummary(settings, folder, summary))
                .ToArray();

            await store.UpsertMessageSummariesAsync(mappedSummaries, cancellationToken);
            messageCount += mappedSummaries.Length;

            if (options.DownloadBodies)
            {
                foreach (var summary in summaries.Take(options.BodyDownloadLimitPerFolder))
                {
                    var message = await imapGateway.FetchMessageAsync(
                        settings,
                        secret,
                        folder,
                        summary.ProviderMessageId,
                        cancellationToken);
                    if (message is null)
                    {
                        continue;
                    }

                    await SaveRemoteMessageAsync(settings, folder, message, cancellationToken);
                    bodyCount++;
                }
            }

            await store.SaveSyncCheckpointAsync(
                new SyncCheckpoint(
                    AccountId: settings.AccountId,
                    FolderId: FolderId(settings, folder),
                    ProviderState: $"path={folder.ProviderPath};total={folder.TotalCount};unread={folder.UnreadCount};idle={folder.SupportsIdle && options.UseIdleWhenAvailable};search={searchQuery is not null}",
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

    public async Task<OutboxReplaySummary> ReplayOutboxAsync(
        ImapSmtpAccountSettings settings,
        int limit,
        CancellationToken cancellationToken)
    {
        var replay = await ReplayQueuedOperationsAsync(settings, limit, cancellationToken);
        return new OutboxReplaySummary(
            Processed: replay.Processed,
            Sent: replay.Succeeded,
            Failed: replay.Failed,
            CompletedAt: replay.CompletedAt);
    }

    public async Task<ProviderOperationReplaySummary> ReplayQueuedOperationsAsync(
        ImapSmtpAccountSettings settings,
        int limit,
        CancellationToken cancellationToken)
    {
        var secret = await ReadSecretAsync(settings, cancellationToken);
        await ReconcileReviewRequiredOperationsAsync(settings, secret, limit, cancellationToken);
        var leaseOwner = OperationReplayLease.CreateOwner("imap-smtp", settings.AccountId);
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
                    providerCancellation => ReplayOrVerifyOperationAsync(
                        settings,
                        secret,
                        operation,
                        providerCancellation),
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
                    exception.Message,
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
        ImapSmtpAccountSettings settings,
        string secret,
        int limit,
        CancellationToken cancellationToken)
    {
        if (imapGateway is not IImapOperationReconciliationGateway reconciliationGateway)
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
                found = await reconciliationGateway.ContainsOperationIdentityAsync(
                    settings,
                    secret,
                    identity,
                    operation.Kind,
                    cancellationToken);
                if (!found &&
                    ProviderOperationFallbackFingerprint.TryCreate(operation, out var criteria))
                {
                    var fallback = await reconciliationGateway.FindFallbackMatchesAsync(
                        settings,
                        secret,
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
        ImapSmtpAccountSettings settings,
        string secret,
        QueuedMailOperation operation,
        CancellationToken cancellationToken)
    {
        if (OperationReplayRecovery.RequiresProviderStateVerification(operation))
        {
            var match = await MatchProviderStateAsync(settings, secret, operation, cancellationToken);
            if (match == ProviderOperationStateMatch.Applied)
            {
                return;
            }

            if (match == ProviderOperationStateMatch.Unknown)
            {
                throw new ProviderOperationStateVerificationException("IMAP", operation.Id);
            }
        }

        await ReplayOperationAsync(settings, secret, operation, cancellationToken);
    }

    private async Task<ProviderOperationStateMatch> MatchProviderStateAsync(
        ImapSmtpAccountSettings settings,
        string secret,
        QueuedMailOperation operation,
        CancellationToken cancellationToken)
    {
        if (imapGateway is not IImapOperationStateGateway stateGateway)
        {
            return ProviderOperationStateMatch.Unknown;
        }

        var message = operation.Kind switch
        {
            MessageOperationKind.Move or MessageOperationKind.Restore =>
                DeserializeOperation<MoveMailOperation>(operation).Message,
            MessageOperationKind.Delete => DeserializeOperation<DeleteMailOperation>(operation).Message,
            MessageOperationKind.Flag or MessageOperationKind.Unflag =>
                DeserializeOperation<FlagMailOperation>(operation).Message,
            MessageOperationKind.MarkRead or MessageOperationKind.MarkUnread =>
                DeserializeOperation<MarkReadMailOperation>(operation).Message,
            MessageOperationKind.Archive => DeserializeOperation<ArchiveMailOperation>(operation).Message,
            _ => null
        };
        if (message is null)
        {
            return ProviderOperationStateMatch.Unknown;
        }

        var state = await stateGateway.GetMessageStateAsync(
            settings,
            secret,
            message,
            cancellationToken);
        if (!state.Exists)
        {
            return ProviderOperationStateMatch.Applied;
        }

        var applied = operation.Kind switch
        {
            MessageOperationKind.Flag or MessageOperationKind.Unflag =>
                state.IsFlagged == DeserializeOperation<FlagMailOperation>(operation).IsFlagged,
            MessageOperationKind.MarkRead or MessageOperationKind.MarkUnread =>
                state.IsRead == DeserializeOperation<MarkReadMailOperation>(operation).IsRead,
            MessageOperationKind.Delete =>
                !DeserializeOperation<DeleteMailOperation>(operation).Permanent && state.IsDeleted,
            _ => false
        };
        return applied ? ProviderOperationStateMatch.Applied : ProviderOperationStateMatch.NotApplied;
    }

    public async Task<QueuedMailOperation> QueueSendAsync(
        ImapSmtpAccountSettings settings,
        SendMailRequest request,
        CancellationToken cancellationToken)
    {
        var operation = new QueuedMailOperation(
            Id: $"send-{Guid.NewGuid():N}",
            Kind: MessageOperationKind.Send,
            AccountId: settings.AccountId,
            MessageId: null,
            CreatedAt: DateTimeOffset.UtcNow,
            SerializedPayload: ProviderNeutralMailOperationPayloads.Serialize(MessageOperationKind.Send, request),
            AttemptCount: 0);

        return await store.EnqueueOperationAsync(operation, cancellationToken);
    }

    public Task<QueuedMailOperation> QueueDraftAsync(
        ImapSmtpAccountSettings settings,
        SendMailRequest draft,
        string draftsFolderProviderPath,
        CancellationToken cancellationToken) =>
        QueueProviderOperationAsync(
            settings,
            MessageOperationKind.SaveDraft,
            null,
            new SaveDraftOperation(draft, draftsFolderProviderPath),
            cancellationToken);

    public Task<QueuedMailOperation> QueueMoveAsync(
        ImapSmtpAccountSettings settings,
        RemoteMessageLocation message,
        string destinationFolderProviderPath,
        string? localMessageId,
        CancellationToken cancellationToken) =>
        QueueProviderOperationAsync(
            settings,
            MessageOperationKind.Move,
            localMessageId,
            new MoveMailOperation(message, destinationFolderProviderPath),
            cancellationToken);

    public Task<QueuedMailOperation> QueueDeleteAsync(
        ImapSmtpAccountSettings settings,
        RemoteMessageLocation message,
        bool permanent,
        string? localMessageId,
        CancellationToken cancellationToken) =>
        QueueProviderOperationAsync(
            settings,
            MessageOperationKind.Delete,
            localMessageId,
            new DeleteMailOperation(message, permanent),
            cancellationToken);

    public Task<QueuedMailOperation> QueueFlagAsync(
        ImapSmtpAccountSettings settings,
        RemoteMessageLocation message,
        bool isFlagged,
        string? localMessageId,
        CancellationToken cancellationToken) =>
        QueueProviderOperationAsync(
            settings,
            isFlagged ? MessageOperationKind.Flag : MessageOperationKind.Unflag,
            localMessageId,
            new FlagMailOperation(message, isFlagged),
            cancellationToken);

    public Task<QueuedMailOperation> QueueMarkReadAsync(
        ImapSmtpAccountSettings settings,
        RemoteMessageLocation message,
        bool isRead,
        string? localMessageId,
        CancellationToken cancellationToken) =>
        QueueProviderOperationAsync(
            settings,
            isRead ? MessageOperationKind.MarkRead : MessageOperationKind.MarkUnread,
            localMessageId,
            new MarkReadMailOperation(message, isRead),
            cancellationToken);

    public Task<QueuedMailOperation> QueueArchiveAsync(
        ImapSmtpAccountSettings settings,
        RemoteMessageLocation message,
        string archiveFolderProviderPath,
        string? localMessageId,
        CancellationToken cancellationToken) =>
        QueueProviderOperationAsync(
            settings,
            MessageOperationKind.Archive,
            localMessageId,
            new ArchiveMailOperation(message, archiveFolderProviderPath),
            cancellationToken);

    public Task<QueuedMailOperation> QueueRestoreAsync(
        ImapSmtpAccountSettings settings,
        RemoteMessageLocation message,
        string destinationFolderProviderPath,
        string? localMessageId,
        CancellationToken cancellationToken) =>
        QueueProviderOperationAsync(
            settings,
            MessageOperationKind.Restore,
            localMessageId,
            new MoveMailOperation(message, destinationFolderProviderPath),
            cancellationToken);

    private async Task ReplayOperationAsync(
        ImapSmtpAccountSettings settings,
        string secret,
        QueuedMailOperation operation,
        CancellationToken cancellationToken)
    {
        switch (operation.Kind)
        {
            case MessageOperationKind.Send:
                var send = DeserializeOperation<SendMailRequest>(operation) with
                {
                    ClientOperationId = ProviderOperationIdentity.FromQueueOperation(operation.Id)
                };
                var result = await smtpGateway.SendAsync(settings, secret, send, cancellationToken);
                if (!result.Sent)
                {
                    throw new ProviderOperationRejectedException(result.ErrorMessage ?? "SMTP send failed.");
                }

                break;

            case MessageOperationKind.SaveDraft:
                var draft = DeserializeOperation<SaveDraftOperation>(operation);
                await imapGateway.SaveDraftAsync(
                    settings,
                    secret,
                    draft.Draft with
                    {
                        ClientOperationId = ProviderOperationIdentity.FromQueueOperation(operation.Id)
                    },
                    draft.DraftsFolderProviderPath,
                    cancellationToken);
                break;

            case MessageOperationKind.Move:
            case MessageOperationKind.Restore:
                var move = DeserializeOperation<MoveMailOperation>(operation);
                await imapGateway.MoveMessageAsync(
                    settings,
                    secret,
                    move.Message,
                    move.DestinationFolderProviderPath,
                    cancellationToken);
                break;

            case MessageOperationKind.Delete:
                var delete = DeserializeOperation<DeleteMailOperation>(operation);
                await imapGateway.DeleteMessageAsync(
                    settings,
                    secret,
                    delete.Message,
                    delete.Permanent,
                    cancellationToken);
                break;

            case MessageOperationKind.Flag:
            case MessageOperationKind.Unflag:
                var flag = DeserializeOperation<FlagMailOperation>(operation);
                await imapGateway.SetMessageFlagsAsync(
                    settings,
                    secret,
                    flag.Message,
                    isRead: null,
                    isFlagged: flag.IsFlagged,
                    cancellationToken);
                break;

            case MessageOperationKind.MarkRead:
            case MessageOperationKind.MarkUnread:
                var read = DeserializeOperation<MarkReadMailOperation>(operation);
                await imapGateway.SetMessageFlagsAsync(
                    settings,
                    secret,
                    read.Message,
                    isRead: read.IsRead,
                    isFlagged: null,
                    cancellationToken);
                break;

            case MessageOperationKind.Archive:
                var archive = DeserializeOperation<ArchiveMailOperation>(operation);
                await imapGateway.MoveMessageAsync(
                    settings,
                    secret,
                    archive.Message,
                    archive.ArchiveFolderProviderPath,
                    cancellationToken);
                break;

            default:
                throw new NotSupportedException($"Operation kind '{operation.Kind}' is not supported by IMAP/SMTP replay.");
        }
    }

    private static TOperation DeserializeOperation<TOperation>(QueuedMailOperation operation)
    {
        return ProviderNeutralMailOperationPayloads.Deserialize<TOperation>(operation);
    }

    private Task<QueuedMailOperation> QueueProviderOperationAsync<TPayload>(
        ImapSmtpAccountSettings settings,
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
            SerializedPayload: ProviderNeutralMailOperationPayloads.Serialize(kind, payload!),
            AttemptCount: 0);

        return store.EnqueueOperationAsync(operation, cancellationToken);
    }

    private async Task<ProviderSyncSummary> ImportPop3Async(
        ImapSmtpAccountSettings settings,
        string secret,
        CancellationToken cancellationToken)
    {
        var folder = new RemoteMailFolder(
            Id: "pop3-inbox",
            DisplayName: "POP3 Import",
            ProviderPath: "POP3",
            Kind: WellKnownFolder.Inbox,
            TotalCount: 0,
            UnreadCount: 0,
            SupportsIdle: false);
        await store.UpsertFoldersAsync([ToFolder(settings, folder)], cancellationToken);

        var messages = await pop3Gateway.ImportMessagesAsync(
            settings,
            secret,
            settings.MaxMessagesPerFolder,
            cancellationToken);
        foreach (var message in messages)
        {
            await SaveRemoteMessageAsync(settings, folder, message, cancellationToken);
        }

        await store.SaveSyncCheckpointAsync(
            new SyncCheckpoint(
                AccountId: settings.AccountId,
                FolderId: FolderId(settings, folder),
                ProviderState: $"pop3-imported={messages.Count}",
                UpdatedAt: DateTimeOffset.UtcNow),
            cancellationToken);

        return new ProviderSyncSummary(
            AccountId: settings.AccountId,
            FoldersDiscovered: 1,
            MessagesImported: messages.Count,
            BodiesDownloaded: messages.Count,
            CompletedAt: DateTimeOffset.UtcNow);
    }

    private async Task SaveRemoteMessageAsync(
        ImapSmtpAccountSettings settings,
        RemoteMailFolder folder,
        RemoteMessage message,
        CancellationToken cancellationToken)
    {
        var summary = ToSummary(settings, folder, message.Summary);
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
    }

    private async Task<string> ReadSecretAsync(
        ImapSmtpAccountSettings settings,
        CancellationToken cancellationToken)
    {
        var secret = await secretStore.ReadAsync(settings.Credential.SecretName, cancellationToken);
        if (string.IsNullOrWhiteSpace(secret))
        {
            throw new InvalidOperationException($"Missing secret '{settings.Credential.SecretName}' for {settings.DisplayName}.");
        }

        return secret;
    }

    private static MailAccount ToAccount(ImapSmtpAccountSettings settings) =>
        new(
            Id: settings.AccountId,
            DisplayName: settings.DisplayName,
            PrimaryAddress: settings.EmailAddress,
            ProviderKind: settings.PreferPop3Import ? MailProviderKind.Pop3 : MailProviderKind.ImapSmtp,
            IsEnabled: true);

    private static MailFolder ToFolder(
        ImapSmtpAccountSettings settings,
        RemoteMailFolder folder) =>
        new(
            Id: FolderId(settings, folder),
            AccountId: settings.AccountId,
            Name: folder.DisplayName,
            Kind: folder.Kind,
            ProviderPath: folder.ProviderPath,
            TotalCount: folder.TotalCount,
            UnreadCount: folder.UnreadCount);

    private static MailMessageSummary ToSummary(
        ImapSmtpAccountSettings settings,
        RemoteMailFolder folder,
        RemoteMessageSummary summary) =>
        new(
            Id: MessageId(settings, folder, summary.ProviderMessageId),
            AccountId: settings.AccountId,
            FolderId: FolderId(settings, folder),
            From: summary.From,
            To: summary.To,
            Cc: summary.Cc,
            Subject: summary.Subject,
            BodyPreview: summary.BodyPreview,
            Date: summary.Date,
            IsRead: summary.IsRead,
            IsFlagged: summary.IsFlagged,
            HasAttachments: summary.HasAttachments,
            ThreadId: summary.ThreadId is null ? null : StableId(settings.AccountId, summary.ThreadId),
            ProviderMessageId: summary.ProviderMessageId);

    private static string FolderId(ImapSmtpAccountSettings settings, RemoteMailFolder folder) =>
        StableId(settings.AccountId, "folder", folder.ProviderPath);

    private static string MessageId(
        ImapSmtpAccountSettings settings,
        RemoteMailFolder folder,
        string providerMessageId) =>
        StableId(settings.AccountId, folder.ProviderPath, providerMessageId);

    private static string StableId(params string[] parts)
    {
        var joined = string.Join('\u001f', parts);
        var bytes = System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(joined));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }
}
