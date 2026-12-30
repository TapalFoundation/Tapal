using System.Diagnostics;
using Tapal.App.Services;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Platform;

namespace Tapal.IntegrationTests;

public sealed class CleaningAssistantScaleTests
{
    [Theory]
    [InlineData(100_000)]
    [InlineData(250_000)]
    [InlineData(1_000_000)]
    public async Task Cleaning_assistant_scans_large_local_summary_sets_with_paged_store(int messageCount)
    {
        const int pageSize = 5_000;
        var store = new SyntheticCleaningScaleStore(messageCount);
        var service = new CleaningAssistantService(store);
        var progressReports = new List<CleaningAssistantScanProgress>();

        var timer = Stopwatch.StartNew();
        var result = await service.ScanAsync(
            new CleaningAssistantScanRequest(
                MaxMessages: messageCount,
                PageSize: pageSize,
                MaxRawHeaderReads: 0,
                MaxGroups: 10),
            CancellationToken.None,
            new InlineProgress<CleaningAssistantScanProgress>(progressReports.Add));
        timer.Stop();

        var expectedCleanupCount = messageCount / SyntheticCleaningScaleStore.NewsletterInterval;
        var expectedDomainId =
            $"domain:{Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("example.com"))).ToLowerInvariant()}";
        var newsletters = Assert.Single(result.Groups, group => group.Id == "category:newsletters");
        var domain = Assert.Single(result.Groups, group => group.Id == expectedDomainId);
        var campaign = Assert.Single(result.Groups, group => group.Id == "campaign:weekly-digests");

        Assert.Equal(messageCount, result.TotalAvailable);
        Assert.Equal(messageCount, result.TotalScanned);
        Assert.Equal(0, result.RawHeadersInspected);
        Assert.Equal((int)Math.Ceiling(messageCount / (double)pageSize), store.PagesRead);
        Assert.True(progressReports.Count >= store.PagesRead);
        Assert.Equal(500, progressReports[0].TotalScanned);
        Assert.Equal(result.TotalAvailable, progressReports[^1].TotalAvailable);
        Assert.Equal(result.TotalScanned, progressReports[^1].TotalScanned);
        Assert.Equal(result.RawHeadersInspected, progressReports[^1].RawHeadersInspected);
        Assert.All(progressReports, report => Assert.InRange(report.TotalScanned, 1, messageCount));
        Assert.Equal(expectedCleanupCount, newsletters.Count);
        Assert.Equal(expectedCleanupCount, newsletters.EligibleCount);
        Assert.Equal(0, newsletters.ProtectedCount);
        Assert.Equal(expectedCleanupCount, newsletters.MessageIds.Count);
        Assert.Equal(expectedCleanupCount, newsletters.EligibleMessageIds.Count);
        Assert.Empty(newsletters.ProtectedMessageIds);
        Assert.Contains(newsletters.Signals, signal => signal.Contains("newsletter", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(CleaningGroupKind.Domain, domain.Kind);
        Assert.Equal(expectedCleanupCount, domain.Count);
        Assert.Contains(domain.Signals, signal => signal.Contains("sender domain", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(CleaningGroupKind.Campaign, campaign.Kind);
        Assert.Equal(expectedCleanupCount, campaign.Count);
        Assert.Equal(expectedCleanupCount, campaign.EligibleCount);
        Assert.Contains(campaign.Signals, signal => signal.Contains("weekly digest", StringComparison.OrdinalIgnoreCase));
        Assert.Contains("Grouped by repeated campaign wording", campaign.EvidenceSummary, StringComparison.Ordinal);
        Assert.Contains("weekly digest pattern", campaign.EvidenceSummary, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("recommendation", campaign.EvidenceSummary, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(result.Groups, group =>
            group.Kind == CleaningGroupKind.Folder &&
            group.Title.Contains("Scale Folder", StringComparison.OrdinalIgnoreCase));
        Assert.InRange(store.LastIndexedCandidateCount, expectedCleanupCount, messageCount);
        Assert.Equal(result.GeneratedAtUtc, store.LastIndexedAtUtc);
        Assert.True(timer.Elapsed < TimeSpan.FromSeconds(30), $"Cleaning Assistant scan took {timer.Elapsed} for {messageCount} summaries.");
    }

    [Fact]
    public async Task Cleaning_assistant_250k_cross_account_scan_does_not_block_ui_and_groups_remain_stable_and_explainable()
    {
        const int messageCount = 250_000;
        const int pageSize = 5_000;
        var store = new SyntheticCleaningScaleStore(messageCount, includeProtectedNewsletters: true);
        var service = new CleaningAssistantService(store);
        var progressReports = new List<CleaningAssistantScanProgress>();

        using var scanCompleteCts = new CancellationTokenSource();
        var uiHeartbeatCount = 0;
        var uiHeartbeatMaxGap = TimeSpan.Zero;
        var heartbeatTask = Task.Run(async () =>
        {
            var gapWatch = Stopwatch.StartNew();
            while (!scanCompleteCts.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(5, scanCompleteCts.Token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                var elapsed = gapWatch.Elapsed;
                if (elapsed > uiHeartbeatMaxGap)
                {
                    uiHeartbeatMaxGap = elapsed;
                }

                gapWatch.Restart();
                uiHeartbeatCount++;
            }
        });

        var firstResult = await service.ScanAsync(
            new CleaningAssistantScanRequest(
                MaxMessages: messageCount,
                PageSize: pageSize,
                MaxRawHeaderReads: 0,
                MaxGroups: 12),
            CancellationToken.None,
            new InlineProgress<CleaningAssistantScanProgress>(progressReports.Add));

        scanCompleteCts.Cancel();
        await heartbeatTask;

        Assert.True(uiHeartbeatCount >= 1, $"Expected concurrent UI heartbeat loop to stay responsive during 250k scan (ticks={uiHeartbeatCount}).");
        Assert.True(uiHeartbeatMaxGap < TimeSpan.FromSeconds(5), $"UI heartbeat stalled for {uiHeartbeatMaxGap}.");
        Assert.Equal(messageCount, firstResult.TotalScanned);
        Assert.NotEmpty(progressReports);
        for (var i = 1; i < progressReports.Count; i++)
        {
            Assert.True(progressReports[i].TotalScanned >= progressReports[i - 1].TotalScanned);
        }

        // Re-scan identical cross-account dataset to prove deterministic, explainable group stability.
        var secondStore = new SyntheticCleaningScaleStore(messageCount, includeProtectedNewsletters: true);
        var secondResult = await new CleaningAssistantService(secondStore).ScanAsync(
            new CleaningAssistantScanRequest(
                MaxMessages: messageCount,
                PageSize: pageSize,
                MaxRawHeaderReads: 0,
                MaxGroups: 12),
            CancellationToken.None);

        Assert.Equal(firstResult.Groups.Count, secondResult.Groups.Count);
        for (var i = 0; i < firstResult.Groups.Count; i++)
        {
            var a = firstResult.Groups[i];
            var b = secondResult.Groups[i];
            Assert.Equal(a.Id, b.Id);
            Assert.Equal(a.Kind, b.Kind);
            Assert.Equal(a.Count, b.Count);
            Assert.Equal(a.EligibleCount, b.EligibleCount);
            Assert.Equal(a.ProtectedCount, b.ProtectedCount);
            Assert.Equal(a.AccountIds, b.AccountIds);
            Assert.False(string.IsNullOrWhiteSpace(a.EvidenceSummary));
            Assert.NotEmpty(a.Signals);
        }

        // Note: newsletters match when index % 10 == 0 across index % 4 accounts, which deterministically spans 2 accounts (0 and 2),
        // while old-unread spans all 4 configured accounts (scale-account-0..3).
        var newsletters = Assert.Single(firstResult.Groups, group => group.Id == "category:newsletters");
        Assert.Equal(2, newsletters.AccountCount);
        Assert.Equal(2, newsletters.AccountIds.Count);
        Assert.Contains("newsletter", newsletters.EvidenceSummary, StringComparison.OrdinalIgnoreCase);
        var oldUnread = Assert.Single(firstResult.Groups, group => group.Id == "category:old-unread");
        Assert.Equal(4, oldUnread.AccountCount);
        Assert.Equal(4, oldUnread.AccountIds.Count);
    }

    [Fact]
    public async Task Cleaning_assistant_cancels_between_pages_without_publishing_partial_candidates()
    {
        const int messageCount = 1_000_000;
        const int pageSize = 5_000;
        var store = new SyntheticCleaningScaleStore(messageCount);
        var service = new CleaningAssistantService(store);
        using var cancellation = new CancellationTokenSource();
        CleaningAssistantScanProgress? lastProgress = null;
        var progress = new InlineProgress<CleaningAssistantScanProgress>(report =>
        {
            lastProgress = report;
            if (report.TotalScanned >= pageSize * 2)
            {
                cancellation.Cancel();
            }
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.ScanAsync(
            new CleaningAssistantScanRequest(
                MaxMessages: messageCount,
                PageSize: pageSize,
                MaxRawHeaderReads: 0,
                MaxGroups: 10),
            cancellation.Token,
            progress));

        Assert.NotNull(lastProgress);
        Assert.Equal(messageCount, lastProgress.TotalAvailable);
        Assert.Equal(pageSize * 2, lastProgress.TotalScanned);
        Assert.Equal(2, store.PagesRead);
        Assert.Equal(0, store.LastIndexedCandidateCount);
        Assert.Null(store.LastIndexedAtUtc);
    }

    [Fact]
    public void Cleaning_assistant_default_scan_limit_is_one_million_messages()
    {
        Assert.Equal(1_000_000, new CleaningAssistantScanRequest().MaxMessages);
    }

    [Fact]
    public async Task Cleaning_assistant_keeps_mixed_groups_actionable_while_counting_protected_messages()
    {
        const int messageCount = 300;
        var store = new SyntheticCleaningScaleStore(messageCount, includeProtectedNewsletters: true);
        var service = new CleaningAssistantService(store);

        var result = await service.ScanAsync(
            new CleaningAssistantScanRequest(
                MaxMessages: messageCount,
                PageSize: 100,
                MaxRawHeaderReads: 0,
                MaxGroups: 10),
            CancellationToken.None);

        var newsletters = Assert.Single(result.Groups, group => group.Id == "category:newsletters");
        var campaign = Assert.Single(result.Groups, group => group.Id == "campaign:weekly-digests");
        var expectedCleanupCount = messageCount / SyntheticCleaningScaleStore.NewsletterInterval;
        var expectedProtectedCount = expectedCleanupCount / SyntheticCleaningScaleStore.ProtectedNewsletterEvery;

        Assert.Equal(CleaningRiskLevel.Medium, newsletters.Risk);
        Assert.Equal(expectedCleanupCount, newsletters.Count);
        Assert.Equal(expectedProtectedCount, newsletters.ProtectedCount);
        Assert.Equal(expectedCleanupCount - expectedProtectedCount, newsletters.EligibleCount);
        Assert.Equal(newsletters.EligibleCount, newsletters.EligibleMessageIds.Count);
        Assert.Equal(newsletters.ProtectedCount, newsletters.ProtectedMessageIds.Count);
        Assert.DoesNotContain(newsletters.ProtectedMessageIds, id => newsletters.EligibleMessageIds.Contains(id, StringComparer.Ordinal));
        Assert.Equal(CleaningRiskLevel.Medium, campaign.Risk);
        Assert.Equal(expectedProtectedCount, campaign.ProtectedCount);
        Assert.Equal(expectedCleanupCount - expectedProtectedCount, campaign.EligibleCount);
        Assert.Contains("protected message", campaign.EvidenceSummary, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("bank", campaign.EvidenceSummary, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("eligible message", campaign.EvidenceSummary, StringComparison.OrdinalIgnoreCase);

        var review = Assert.Single(result.Groups, group => group.Id == "review:high-risk");
        Assert.Equal(CleaningRiskLevel.High, review.Risk);
        Assert.Equal(0, review.EligibleCount);
        Assert.Equal(expectedProtectedCount, review.ProtectedCount);
        Assert.Empty(review.EligibleMessageIds);
    }

    [Fact]
    public async Task Cleaning_assistant_persists_bounded_large_group_snapshots()
    {
        const int messageCount = 100_000;
        var root = Directory.CreateTempSubdirectory("tapal-cleaning-scale-snapshot-").FullName;
        try
        {
            var store = new SyntheticCleaningScaleStore(messageCount);
            var platform = new LocalDevelopmentPlatformServices(root);
            var runStore = new CleaningAssistantRunStore(platform);
            var service = new CleaningAssistantService(store, runStore);

            var result = await service.ScanAsync(
                new CleaningAssistantScanRequest(
                    MaxMessages: messageCount,
                    PageSize: 5_000,
                    MaxRawHeaderReads: 0,
                    MaxGroups: 10),
                CancellationToken.None);
            var recent = await runStore.ListRecentAsync(CancellationToken.None);
            var persistedRun = Assert.Single(recent);
            var persistedNewsletters = Assert.Single(
                persistedRun.Groups,
                group => group.Id == "category:newsletters");
            var liveNewsletters = Assert.Single(result.Groups, group => group.Id == "category:newsletters");

            Assert.Equal(messageCount / SyntheticCleaningScaleStore.NewsletterInterval, liveNewsletters.Count);
            Assert.Equal(liveNewsletters.Count, liveNewsletters.MessageIds.Count);
            Assert.Equal(liveNewsletters.Count, persistedNewsletters.Count);
            Assert.Equal(CleaningAssistantRunStore.MaxPersistedMessageIdsPerGroup, persistedNewsletters.MessageIds.Count);
            Assert.True(persistedNewsletters.MessageIds.Count < liveNewsletters.MessageIds.Count);

            var snapshotJson = await File.ReadAllTextAsync(
                Path.Combine(root, "config", "cleaning-assistant-runs.json"),
                CancellationToken.None);
            Assert.Contains("AES-256-GCM", snapshotJson, StringComparison.Ordinal);
            Assert.DoesNotContain("category:newsletters", snapshotJson, StringComparison.Ordinal);
            Assert.DoesNotContain(persistedNewsletters.MessageIds[0], snapshotJson, StringComparison.Ordinal);
            Assert.DoesNotContain("Weekly newsletter digest 99990", snapshotJson, StringComparison.Ordinal);
        }
        finally
        {
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    private sealed class InlineProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }

    private sealed class SyntheticCleaningScaleStore : ILocalMailStore
    {
        public const int NewsletterInterval = 10;
        public const int ProtectedNewsletterEvery = 3;
        private const int FolderCount = 16;

        private readonly int messageCount;
        private readonly bool includeProtectedNewsletters;

        public SyntheticCleaningScaleStore(int messageCount, bool includeProtectedNewsletters = false)
        {
            this.messageCount = messageCount;
            this.includeProtectedNewsletters = includeProtectedNewsletters;
        }

        public int PagesRead { get; private set; }

        public int LastIndexedCandidateCount { get; private set; }

        public DateTimeOffset? LastIndexedAtUtc { get; private set; }

        public Task<PageResult<MailMessageSummary>> SearchAsync(
            MailSearchQuery query,
            PageRequest page,
            CancellationToken cancellationToken)
        {
            PagesRead++;
            var offset = Math.Clamp(page.Offset, 0, messageCount);
            var count = Math.Min(page.Limit, messageCount - offset);
            var items = Enumerable.Range(offset, count)
                .Select(CreateSummary)
                .ToArray();

            return Task.FromResult(new PageResult<MailMessageSummary>(
                items,
                page.Offset,
                page.Limit,
                messageCount,
                offset + count < messageCount));
        }

        public Task<string?> ReadRawMimeAsync(string messageId, CancellationToken cancellationToken) =>
            Task.FromResult<string?>(null);

        private MailMessageSummary CreateSummary(int index)
        {
            var isNewsletter = index % NewsletterInterval == 0;
            var isProtectedNewsletter =
                includeProtectedNewsletters &&
                isNewsletter &&
                index % (NewsletterInterval * ProtectedNewsletterEvery) == 0;
            return new MailMessageSummary(
                Id: $"scale-cleaning-{index:D7}",
                AccountId: $"scale-account-{index % 4}",
                FolderId: $"scale-folder-{index % FolderCount}",
                From: isNewsletter ? "newsletter@example.com" : string.Empty,
                To: ["reader@example.com"],
                Cc: [],
                Subject: isProtectedNewsletter
                    ? $"Weekly bank statement newsletter digest {index}"
                    : isNewsletter
                        ? $"Weekly newsletter digest {index}"
                        : $"Message {index}",
                BodyPreview: isProtectedNewsletter
                    ? "Weekly newsletter digest with unsubscribe footer and bank statement review signal."
                    : isNewsletter
                    ? "Weekly newsletter digest with unsubscribe footer."
                    : "Ordinary message that should not become a cleanup group.",
                Date: DateTimeOffset.UtcNow.AddMinutes(-index),
                IsRead: index % 3 == 0,
                IsFlagged: false,
                HasAttachments: false,
                ThreadId: $"scale-thread-{index / 5}",
                ProviderMessageId: $"provider-scale-cleaning-{index:D7}");
        }

        public Task InitializeAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<StoreHealth> CheckHealthAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new StoreHealth(true, true, true, "Synthetic scale store"));

        public Task<IReadOnlyList<MailAccount>> ListAccountsAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<MailAccount>>([]);

        public Task<IReadOnlyList<MailFolder>> ListFoldersAsync(string? accountId, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<MailFolder>>(
                Enumerable.Range(0, FolderCount)
                    .Select(index => new MailFolder(
                        $"scale-folder-{index}",
                        $"scale-account-{index % 4}",
                        $"Scale Folder {index}",
                        index == 0 ? WellKnownFolder.Inbox : WellKnownFolder.Custom,
                        index == 0 ? "INBOX" : $"Scale/{index}",
                        0,
                        0))
                    .ToArray());

        public Task<IReadOnlyList<MailLabel>> ListLabelsAsync(string? accountId, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<MailLabel>>([]);

        public Task<IReadOnlyList<MailLabel>> ListMessageLabelsAsync(string messageId, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<MailLabel>>([]);

        public Task<PageResult<MailMessageSummary>> ListUnifiedInboxAsync(PageRequest page, CancellationToken cancellationToken) =>
            SearchAsync(new MailSearchQuery(string.Empty, [], null, null, null, null, false, false), page, cancellationToken);

        public Task<PageResult<MailMessageSummary>> ListMessagesAsync(
            string accountId,
            string folderId,
            PageRequest page,
            CancellationToken cancellationToken) =>
            SearchAsync(new MailSearchQuery(string.Empty, [accountId], folderId, null, null, null, false, false), page, cancellationToken);

        public Task<MailMessage?> ReadMessageAsync(string messageId, CancellationToken cancellationToken) =>
            Task.FromResult<MailMessage?>(null);

        public Task UpsertAccountAsync(MailAccount account, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<AccountLocalDataSummary> GetAccountLocalDataSummaryAsync(
            string accountId,
            CancellationToken cancellationToken) =>
            Task.FromResult(new AccountLocalDataSummary(false, 0, 0, 0, 0, 0, 0));

        public Task SetAccountEnabledAsync(
            string accountId,
            bool isEnabled,
            CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public Task PrepareAccountLocalArchiveAsync(
            string accountId,
            CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public Task<AccountPersonalInformationDeletionResult> DeleteAccountPersonalInformationAsync(
            string accountId,
            CancellationToken cancellationToken) =>
            Task.FromResult(new AccountPersonalInformationDeletionResult(0, 0));

        public Task<AccountLocalDataDeletionResult> DeleteAccountLocalDataAsync(
            string accountId,
            CancellationToken cancellationToken) =>
            Task.FromResult(new AccountLocalDataDeletionResult(false, 0, 0, 0, 0, 0, 0, 0));

        public Task UpsertFoldersAsync(IReadOnlyList<MailFolder> folders, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task UpsertLabelsAsync(IReadOnlyList<MailLabel> labels, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task UpsertMessageLabelsAsync(string messageId, IReadOnlyList<string> labelIds, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task UpsertMessageSummariesAsync(IReadOnlyList<MailMessageSummary> messages, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task ReplaceCleaningSearchCandidatesAsync(
            IReadOnlyCollection<string> messageIds,
            DateTimeOffset generatedAtUtc,
            CancellationToken cancellationToken)
        {
            LastIndexedCandidateCount = messageIds.Count;
            LastIndexedAtUtc = generatedAtUtc;
            return Task.CompletedTask;
        }

        public Task UpsertMessageAsync(MailMessage message, string rawMimeStorageKey, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task SaveRawMimeAsync(string messageId, Stream rawMime, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<AttachmentMetadata> SaveAttachmentAsync(
            string messageId,
            string fileName,
            string contentType,
            Stream content,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<byte[]?> ReadAttachmentAsync(string attachmentId, CancellationToken cancellationToken) =>
            Task.FromResult<byte[]?>(null);

        public Task<QueuedMailOperation> EnqueueOperationAsync(QueuedMailOperation operation, CancellationToken cancellationToken) =>
            Task.FromResult(operation);

        public Task<IReadOnlyList<QueuedMailOperation>> GetPendingOperationsAsync(int limit, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<QueuedMailOperation>>([]);

        public Task<IReadOnlyList<QueuedMailOperation>> ClaimPendingOperationsAsync(
            string accountId,
            int limit,
            string leaseOwner,
            DateTimeOffset claimedAt,
            DateTimeOffset leaseExpiresAt,
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<QueuedMailOperation>>([]);

        public Task<bool> RenewClaimedOperationLeaseAsync(
            string operationId,
            string leaseOwner,
            DateTimeOffset renewedAt,
            DateTimeOffset leaseExpiresAt,
            CancellationToken cancellationToken) =>
            Task.FromResult(false);

        public Task<IReadOnlyList<QueuedMailOperation>> ListQueuedOperationsAsync(int limit, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<QueuedMailOperation>>([]);

        public Task<int> CountOperationConflictsAsync(string accountId, CancellationToken cancellationToken) =>
            Task.FromResult(0);

        public Task<IReadOnlyList<QueuedMailOperation>> ReadQueuedOperationsAsync(
            IReadOnlyCollection<string> operationIds,
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<QueuedMailOperation>>([]);

        public Task<IReadOnlyList<QueuedMailOperation>> ListReviewRequiredOperationsAsync(
            string accountId,
            int limit,
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<QueuedMailOperation>>([]);

        public Task MarkOperationCompletedAsync(string operationId, DateTimeOffset completedAt, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<bool> MarkClaimedOperationCompletedAsync(
            string operationId,
            string leaseOwner,
            DateTimeOffset completedAt,
            CancellationToken cancellationToken) =>
            Task.FromResult(false);

        public Task MarkOperationFailedAsync(
            QueuedMailOperation operation,
            string error,
            DateTimeOffset attemptedAt,
            CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public Task<bool> MarkClaimedOperationFailedAsync(
            QueuedMailOperation operation,
            string leaseOwner,
            string error,
            DateTimeOffset attemptedAt,
            CancellationToken cancellationToken) =>
            Task.FromResult(false);

        public Task<bool> MarkClaimedOperationRequiresReviewAsync(
            string operationId,
            string leaseOwner,
            string reason,
            DateTimeOffset detectedAt,
            CancellationToken cancellationToken) =>
            Task.FromResult(false);

        public Task<bool> MarkClaimedOperationConflictAsync(
            string operationId,
            string leaseOwner,
            string reason,
            DateTimeOffset detectedAt,
            CancellationToken cancellationToken) =>
            Task.FromResult(false);

        public Task<bool> MarkOperationReconciledAsync(
            string operationId,
            DateTimeOffset reconciledAt,
            CancellationToken cancellationToken) =>
            Task.FromResult(false);

        public Task<bool> RetryOperationAfterReviewAsync(
            string operationId,
            DateTimeOffset requestedAt,
            CancellationToken cancellationToken) =>
            Task.FromResult(false);

        public Task<bool> CancelOperationAsync(string operationId, DateTimeOffset cancelledAt, CancellationToken cancellationToken) => Task.FromResult(true);

        public Task SaveSyncCheckpointAsync(SyncCheckpoint checkpoint, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<SyncCheckpoint?> ReadSyncCheckpointAsync(
            string accountId,
            string folderId,
            CancellationToken cancellationToken) =>
            Task.FromResult<SyncCheckpoint?>(null);

        public Task UpsertContactsAsync(IReadOnlyList<Contact> contacts, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task DeleteContactsAsync(IReadOnlyList<string> contactIds, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<PageResult<Contact>> ListContactsAsync(ContactQuery query, PageRequest page, CancellationToken cancellationToken) =>
            Task.FromResult(new PageResult<Contact>([], page.Offset, page.Limit, 0, false));

        public Task<ContactCard?> GetContactCardAsync(string emailAddress, CancellationToken cancellationToken) =>
            Task.FromResult<ContactCard?>(null);

        public Task UpsertCalendarEventsAsync(IReadOnlyList<CalendarEvent> events, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<PageResult<CalendarEvent>> ListCalendarEventsAsync(
            CalendarEventQuery query,
            PageRequest page,
            CancellationToken cancellationToken) =>
            Task.FromResult(new PageResult<CalendarEvent>([], page.Offset, page.Limit, 0, false));

        public Task DeleteCalendarEventAsync(string eventId, CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
