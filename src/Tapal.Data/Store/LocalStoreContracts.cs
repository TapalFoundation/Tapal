using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Core.Intelligence;

namespace Tapal.Data.Store;

public sealed record TapalStoreOptions(
    string DatabasePath,
    string BlobRoot,
    bool EncryptAtRest,
    bool EnableFullTextSearch,
    string EncryptionKeyName = "tapal.local-store.key");

public sealed record StoreHealth(
    bool DatabaseAvailable,
    bool FullTextSearchAvailable,
    bool EncryptionAvailable,
    string Summary);

public sealed record AccountLocalDataSummary(
    bool AccountExists,
    long FolderCount,
    long MessageCount,
    long AttachmentCount,
    long AttachmentBytes,
    long PendingOperationCount,
    long SyncCheckpointCount,
    long ContactCount = 0,
    long CalendarEventCount = 0);

public sealed record AccountLocalDataDeletionResult(
    bool AccountExisted,
    long DeletedFolderCount,
    long DeletedMessageCount,
    long DeletedAttachmentCount,
    long DeletedAttachmentBytes,
    long DeletedPendingOperationCount,
    long DeletedSyncCheckpointCount,
    int DeletedBlobFileCount,
    long DeletedContactCount = 0,
    long DeletedCalendarEventCount = 0);

public sealed record AccountPersonalInformationDeletionResult(
    long DeletedContactCount,
    long DeletedCalendarEventCount,
    int DeletedPhotoCount = 0,
    int DeletedPhotoMetadataCount = 0,
    int DeletedMergeResolutionCount = 0);

public sealed record NotificationBadgeMailboxState(
    long AllUnread,
    long PriorityUnread,
    long OperationAttention);

public interface INotificationBadgeStore
{
    Task<NotificationBadgeMailboxState> GetNotificationBadgeMailboxStateAsync(
        CancellationToken cancellationToken);

    Task<NotificationBadgeMailboxState> GetNotificationBadgeMailboxStateAsync(
        IReadOnlyCollection<string> accountIds,
        CancellationToken cancellationToken);
}

public static class OperationReplayLease
{
    public static OperationReplayLeaseOptions DefaultOptions { get; } = new(
        Duration: TimeSpan.FromMinutes(15),
        RenewalInterval: TimeSpan.FromMinutes(5));

    public static TimeSpan Duration => DefaultOptions.Duration;

    public static string CreateOwner(string provider, string accountId) =>
        $"{provider}:{accountId}:{Environment.ProcessId}:{Guid.NewGuid():N}";
}

public sealed record OperationReplayLeaseOptions(
    TimeSpan Duration,
    TimeSpan RenewalInterval)
{
    public void Validate()
    {
        if (Duration <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(Duration), "Replay lease duration must be positive.");
        }

        if (RenewalInterval <= TimeSpan.Zero || RenewalInterval >= Duration)
        {
            throw new ArgumentOutOfRangeException(
                nameof(RenewalInterval),
                "Replay lease renewal must be positive and shorter than the lease duration.");
        }
    }
}

public interface ILocalMailStore : IMailQueryService, IPersonalInformationService
{
    Task InitializeAsync(CancellationToken cancellationToken);

    Task<StoreHealth> CheckHealthAsync(CancellationToken cancellationToken);

    Task UpsertAccountAsync(MailAccount account, CancellationToken cancellationToken);

    Task<AccountLocalDataSummary> GetAccountLocalDataSummaryAsync(
        string accountId,
        CancellationToken cancellationToken);

    Task SetAccountEnabledAsync(
        string accountId,
        bool isEnabled,
        CancellationToken cancellationToken);

    async Task<IReadOnlyList<MailMessageSummary>> ListUnreadInboxFromSendersAsync(
        IReadOnlyCollection<string> senderEmailAddresses,
        int limit,
        CancellationToken cancellationToken)
    {
        var normalized = senderEmailAddresses
            .Select(MailAddressIdentity.Normalize)
            .Where(address => !string.IsNullOrWhiteSpace(address))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(256)
            .ToArray();
        var messages = new Dictionary<string, MailMessageSummary>(StringComparer.Ordinal);
        foreach (var sender in normalized)
        {
            var page = await SearchAsync(
                new MailSearchQuery(
                    string.Empty,
                    [],
                    FolderId: null,
                    LabelId: null,
                    After: null,
                    Before: null,
                    UnreadOnly: true,
                    FlaggedOnly: false)
                {
                    FolderKind = WellKnownFolder.Inbox,
                    From = sender
                },
                new PageRequest(0, Math.Clamp(limit, 1, 512)),
                cancellationToken);
            foreach (var message in page.Items.Where(message =>
                         normalized.Contains(MailAddressIdentity.Normalize(message.From), StringComparer.OrdinalIgnoreCase)))
            {
                messages[message.Id] = message;
            }
        }

        return messages.Values
            .OrderByDescending(message => message.Date)
            .Take(Math.Clamp(limit, 1, 512))
            .ToArray();
    }

    async Task<IReadOnlyList<MailMessageSummary>> ListUnreadInboxSecurityCandidatesAsync(
        int limit,
        CancellationToken cancellationToken)
    {
        var page = await SearchAsync(
            new MailSearchQuery(
                string.Empty,
                [],
                FolderId: null,
                LabelId: null,
                After: null,
                Before: null,
                UnreadOnly: true,
                FlaggedOnly: false)
            {
                FolderKind = WellKnownFolder.Inbox
            },
            new PageRequest(0, Math.Clamp(limit, 1, 512)),
            cancellationToken);
        return page.Items
            .Where(SecurityAttentionClassifier.IsCandidate)
            .Take(Math.Clamp(limit, 1, 512))
            .ToArray();
    }

    Task PrepareAccountLocalArchiveAsync(
        string accountId,
        CancellationToken cancellationToken);

    Task<AccountPersonalInformationDeletionResult> DeleteAccountPersonalInformationAsync(
        string accountId,
        CancellationToken cancellationToken);

    Task<AccountLocalDataDeletionResult> DeleteAccountLocalDataAsync(
        string accountId,
        CancellationToken cancellationToken);

    Task UpsertFoldersAsync(
        IReadOnlyList<MailFolder> folders,
        CancellationToken cancellationToken);

    Task UpsertLabelsAsync(
        IReadOnlyList<MailLabel> labels,
        CancellationToken cancellationToken);

    Task UpsertMessageLabelsAsync(
        string messageId,
        IReadOnlyList<string> labelIds,
        CancellationToken cancellationToken);

    Task UpsertMessageSummariesAsync(
        IReadOnlyList<MailMessageSummary> messages,
        CancellationToken cancellationToken);

    Task ReplaceCleaningSearchCandidatesAsync(
        IReadOnlyCollection<string> messageIds,
        DateTimeOffset generatedAtUtc,
        CancellationToken cancellationToken) => Task.CompletedTask;

    Task UpsertMessageAsync(
        MailMessage message,
        string rawMimeStorageKey,
        CancellationToken cancellationToken);

    Task SaveRawMimeAsync(
        string messageId,
        Stream rawMime,
        CancellationToken cancellationToken);

    Task<string?> ReadRawMimeAsync(
        string messageId,
        CancellationToken cancellationToken);

    Task<string?> ResolveLocalImportMessageIdAsync(
        string canonicalId,
        IReadOnlyList<string> legacyCandidateIds,
        string accountId,
        string folderId,
        string contentFingerprint,
        DateTimeOffset verifiedAtUtc,
        CancellationToken cancellationToken) => Task.FromResult<string?>(null);

    Task RecordLocalImportOwnershipAsync(
        string runFingerprint,
        LocalImportOwnedItemKind kind,
        string localId,
        string contentFingerprint,
        LocalImportOwnedItemState state,
        DateTimeOffset recordedAtUtc,
        CancellationToken cancellationToken) => Task.CompletedTask;

    Task<IReadOnlyList<LocalImportOwnedItem>> ListLocalImportOwnedItemsAsync(
        string runFingerprint,
        CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<LocalImportOwnedItem>>([]);

    Task<IReadOnlyList<LocalImportOwnershipSummary>> ListLocalImportOwnershipSummariesAsync(
        int limit,
        CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<LocalImportOwnershipSummary>>([]);

    Task<bool> SetLocalImportOwnedItemStateAsync(
        string runFingerprint,
        LocalImportOwnedItemKind kind,
        string localId,
        string contentFingerprint,
        LocalImportOwnedItemState expectedState,
        LocalImportOwnedItemState newState,
        DateTimeOffset updatedAtUtc,
        CancellationToken cancellationToken) => Task.FromResult(false);

    Task<int> DeleteMessagesAsync(
        IReadOnlyList<string> messageIds,
        CancellationToken cancellationToken) => Task.FromResult(0);

    async Task<Contact?> ReadContactAsync(
        string contactId,
        CancellationToken cancellationToken)
    {
        var page = await ListContactsAsync(
            new ContactQuery(string.Empty, 512),
            new PageRequest(0, 512),
            cancellationToken);
        return page.Items.FirstOrDefault(contact =>
            string.Equals(contact.Id, contactId, StringComparison.Ordinal));
    }

    Task<AttachmentMetadata> SaveAttachmentAsync(
        string messageId,
        string fileName,
        string contentType,
        Stream content,
        CancellationToken cancellationToken);

    Task<byte[]?> ReadAttachmentAsync(
        string attachmentId,
        CancellationToken cancellationToken);

    Task<QueuedMailOperation> EnqueueOperationAsync(
        QueuedMailOperation operation,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<QueuedMailOperation>> GetPendingOperationsAsync(
        int limit,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<QueuedMailOperation>> ClaimPendingOperationsAsync(
        string accountId,
        int limit,
        string leaseOwner,
        DateTimeOffset claimedAt,
        DateTimeOffset leaseExpiresAt,
        CancellationToken cancellationToken);

    Task<bool> RenewClaimedOperationLeaseAsync(
        string operationId,
        string leaseOwner,
        DateTimeOffset renewedAt,
        DateTimeOffset leaseExpiresAt,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<QueuedMailOperation>> ListQueuedOperationsAsync(
        int limit,
        CancellationToken cancellationToken);

    async Task<QueuedMailOperation?> GetLatestUndoableSendAsync(
        DateTimeOffset now,
        CancellationToken cancellationToken) =>
        (await ListQueuedOperationsAsync(500, cancellationToken))
            .Where(operation =>
                operation.Kind == MessageOperationKind.Send &&
                operation.AttemptCount == 0 &&
                operation.LastAttemptAt is null &&
                operation.ReplayLeaseExpiresAt is null &&
                !operation.RequiresReview &&
                !operation.HasConflict &&
                operation.AvailableAt > now)
            .OrderByDescending(operation => operation.CreatedAt)
            .FirstOrDefault();

    async Task<IReadOnlyList<QueuedMailOperation>> ListOutgoingOperationsAsync(
        int limit,
        CancellationToken cancellationToken) =>
        (await ListQueuedOperationsAsync(limit, cancellationToken))
            .Where(operation => operation.Kind is MessageOperationKind.Send or MessageOperationKind.SaveDraft)
            .ToArray();

    Task<int> CountOperationConflictsAsync(
        string accountId,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<QueuedMailOperation>> ReadQueuedOperationsAsync(
        IReadOnlyCollection<string> operationIds,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<QueuedMailOperation>> ListReviewRequiredOperationsAsync(
        string accountId,
        int limit,
        CancellationToken cancellationToken);

    Task MarkOperationCompletedAsync(
        string operationId,
        DateTimeOffset completedAt,
        CancellationToken cancellationToken);

    Task<bool> MarkClaimedOperationCompletedAsync(
        string operationId,
        string leaseOwner,
        DateTimeOffset completedAt,
        CancellationToken cancellationToken);

    Task MarkOperationFailedAsync(
        QueuedMailOperation operation,
        string error,
        DateTimeOffset attemptedAt,
        CancellationToken cancellationToken);

    Task<bool> MarkClaimedOperationFailedAsync(
        QueuedMailOperation operation,
        string leaseOwner,
        string error,
        DateTimeOffset attemptedAt,
        CancellationToken cancellationToken);

    Task<bool> MarkClaimedOperationRequiresReviewAsync(
        string operationId,
        string leaseOwner,
        string reason,
        DateTimeOffset detectedAt,
        CancellationToken cancellationToken);

    Task<bool> MarkClaimedOperationConflictAsync(
        string operationId,
        string leaseOwner,
        string reason,
        DateTimeOffset detectedAt,
        CancellationToken cancellationToken);

    Task<bool> MarkOperationReconciledAsync(
        string operationId,
        DateTimeOffset reconciledAt,
        CancellationToken cancellationToken);

    Task<bool> RetryOperationAfterReviewAsync(
        string operationId,
        DateTimeOffset requestedAt,
        CancellationToken cancellationToken);

    Task<bool> PauseOperationAsync(
        string operationId,
        DateTimeOffset pausedAt,
        CancellationToken cancellationToken) =>
        Task.FromResult(false);

    Task<bool> ResumeOperationAsync(
        string operationId,
        DateTimeOffset resumedAt,
        CancellationToken cancellationToken) =>
        Task.FromResult(false);

    Task<bool> CancelOperationAsync(
        string operationId,
        DateTimeOffset cancelledAt,
        CancellationToken cancellationToken);

    Task SaveSyncCheckpointAsync(
        SyncCheckpoint checkpoint,
        CancellationToken cancellationToken);

    Task<SyncCheckpoint?> ReadSyncCheckpointAsync(
        string accountId,
        string folderId,
        CancellationToken cancellationToken);
}
