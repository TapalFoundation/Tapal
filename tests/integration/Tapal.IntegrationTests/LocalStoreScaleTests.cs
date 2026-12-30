using System.Diagnostics;
using Microsoft.Data.Sqlite;
using Tapal.App.Services;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Data.Store.Sqlite;
using Tapal.Platform;
using Tapal.Providers.ImapSmtp.Configuration;

namespace Tapal.IntegrationTests;

[Collection("TapalIntegrationHeavySequential")]
public sealed class LocalStoreScaleTests
{
    private const string ProductionScaleEnvironmentVariable = "TAPAL_RUN_PRODUCTION_SCALE_TESTS";

    [Fact]
    public async Task Store_pages_an_exact_instant_range_without_boundary_leakage()
    {
        var root = Directory.CreateTempSubdirectory("tapal-store-instant-range-").FullName;
        try
        {
            var store = new SqliteLocalMailStore(
                new TapalStoreOptions(
                    DatabasePath: Path.Combine(root, "tapal.db"),
                    BlobRoot: Path.Combine(root, "blobs"),
                    EncryptAtRest: false,
                    EnableFullTextSearch: true));
            const string accountId = "acct-instant-range";
            const string folderId = "folder-instant-range";
            await store.UpsertAccountAsync(
                new MailAccount(accountId, "Instant Range", "range@example.com", MailProviderKind.ImapSmtp, true),
                CancellationToken.None);
            await store.UpsertFoldersAsync(
                [new MailFolder(folderId, accountId, "Inbox", WellKnownFolder.Inbox, "INBOX", 0, 0)],
                CancellationToken.None);

            var startsAt = DateTimeOffset.Parse("2026-07-18T18:30:00Z");
            var endsAt = DateTimeOffset.Parse("2026-07-19T18:30:00Z");
            var dates = new[]
            {
                startsAt.AddMilliseconds(-1),
                startsAt,
                startsAt.AddHours(2),
                startsAt.AddHours(10),
                endsAt.AddMilliseconds(-1),
                endsAt,
                endsAt.AddMinutes(1)
            };
            await store.UpsertMessageSummariesAsync(
                dates.Select((date, index) => new MailMessageSummary(
                    Id: $"instant-range-{index}",
                    AccountId: accountId,
                    FolderId: folderId,
                    From: "sender@example.com",
                    To: ["range@example.com"],
                    Cc: [],
                    Subject: $"Boundary {index}",
                    BodyPreview: string.Empty,
                    Date: date,
                    IsRead: true,
                    IsFlagged: false,
                    HasAttachments: false,
                    ThreadId: $"instant-range-thread-{index}"))
                .ToArray(),
                CancellationToken.None);

            var query = new MailSearchQuery(string.Empty, [accountId], folderId, null, null, null, false, false)
            {
                AfterInstant = startsAt,
                BeforeInstantExclusive = endsAt
            };
            var first = await store.SearchAsync(query, new PageRequest(0, 2), CancellationToken.None);
            var second = await store.SearchAsync(query, new PageRequest(2, 2), CancellationToken.None);

            Assert.Equal(4, first.Total);
            Assert.True(first.HasMore);
            Assert.Equal(2, first.Items.Count);
            Assert.Equal(2, second.Items.Count);
            Assert.False(second.HasMore);
            Assert.All(first.Items.Concat(second.Items), message =>
            {
                Assert.True(message.Date >= startsAt);
                Assert.True(message.Date < endsAt);
            });
            Assert.Equal(4, first.Items.Concat(second.Items).Select(message => message.Id).Distinct().Count());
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

    [Fact]
    public async Task Store_finds_the_latest_unattempted_future_send_for_restart_undo()
    {
        var root = Directory.CreateTempSubdirectory("tapal-store-undo-send-").FullName;
        try
        {
            var platform = new LocalDevelopmentPlatformServices(root);
            var store = new SqliteLocalMailStore(
                new TapalStoreOptions(
                    DatabasePath: Path.Combine(root, "tapal.db"),
                    BlobRoot: Path.Combine(root, "blobs"),
                    EncryptAtRest: false,
                    EnableFullTextSearch: true),
                platform.SecretStore);
            var configStore = await ProvisionImapAccountAsync(platform, store, "account-a");
            await ProvisionImapAccountAsync(platform, store, "account-b", configStore);
            var now = DateTimeOffset.Parse("2026-07-18T10:00:00Z");

            const string olderSendId = "send-00000000000000000000000000000001";
            const string latestSendId = "send-00000000000000000000000000000002";
            const string attemptedSendId = "send-00000000000000000000000000000003";
            const string dueSendId = "send-00000000000000000000000000000004";

            foreach (var operation in new[]
                     {
                         new QueuedMailOperation(
                             olderSendId,
                             MessageOperationKind.Send,
                             "account-a",
                             null,
                             now.AddMinutes(-5),
                             SerializeSendPayload("account-a@example.test"),
                             0,
                             AvailableAt: now.AddMinutes(30)),
                         new QueuedMailOperation(
                             latestSendId,
                             MessageOperationKind.Send,
                             "account-b",
                             null,
                             now.AddMinutes(-1),
                             SerializeSendPayload("account-b@example.test"),
                             0,
                             AvailableAt: now.AddHours(1)),
                         new QueuedMailOperation(
                             attemptedSendId,
                             MessageOperationKind.Send,
                             "account-b",
                             null,
                             now,
                             SerializeSendPayload("account-b@example.test"),
                             1,
                             LastAttemptAt: now,
                             AvailableAt: now.AddHours(2)),
                         new QueuedMailOperation(
                             dueSendId,
                             MessageOperationKind.Send,
                             "account-b",
                             null,
                             now.AddMinutes(1),
                             SerializeSendPayload("account-b@example.test"),
                             0,
                             AvailableAt: now),
                         new QueuedMailOperation(
                             "draft-future",
                             MessageOperationKind.SaveDraft,
                             "account-b",
                             "draft-1",
                             now.AddMinutes(2),
                             ProviderNeutralMailOperationPayloads.Serialize(
                                 MessageOperationKind.SaveDraft,
                                 new SaveDraftOperation(
                                     CreateSendRequest("account-b@example.test"),
                                     "Drafts")),
                             0,
                             AvailableAt: now.AddHours(3))
                     })
            {
                await IntegrationAccountAdmissionHelper.EnqueueAdmittedAsync(
                    configStore,
                    store,
                    operation,
                    CancellationToken.None);
            }

            var latest = await store.GetLatestUndoableSendAsync(now, CancellationToken.None);

            Assert.NotNull(latest);
            Assert.Equal(latestSendId, latest.Id);
            Assert.Equal("account-b", latest.AccountId);

            Assert.True(await store.CancelOperationAsync(latest.Id, now, CancellationToken.None));
            var fallback = await store.GetLatestUndoableSendAsync(now, CancellationToken.None);

            Assert.NotNull(fallback);
            Assert.Equal(olderSendId, fallback.Id);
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

    [Fact]
    public async Task Store_pauses_provider_replay_durably_and_resumes_without_bypassing_backoff()
    {
        var root = Directory.CreateTempSubdirectory("tapal-store-pause-replay-").FullName;
        try
        {
            var platform = new LocalDevelopmentPlatformServices(root);
            var options = new TapalStoreOptions(
                DatabasePath: Path.Combine(root, "tapal.db"),
                BlobRoot: Path.Combine(root, "blobs"),
                EncryptAtRest: false,
                EnableFullTextSearch: true);
            var store = new SqliteLocalMailStore(options, platform.SecretStore);
            var configStore = await ProvisionImapAccountAsync(platform, store, "account-a");
            var now = DateTimeOffset.UtcNow;
            var retryAt = now.AddHours(1);
            await store.UpsertFoldersAsync(
                [new MailFolder("folder-a-inbox", "account-a", "Inbox", WellKnownFolder.Inbox, "INBOX", 2, 2)],
                CancellationToken.None);
            var ingest = await store.UpsertProviderMessageSummariesAsync(
                [
                    new ProviderMessageSnapshot(
                        new MailMessageSummary(
                            "message-ready",
                            "account-a",
                            "folder-a-inbox",
                            "sender@example.com",
                            ["account-a@example.test"],
                            [],
                            "Ready message",
                            "Preview",
                            now,
                            IsRead: false,
                            IsFlagged: false,
                            HasAttachments: false,
                            ThreadId: null,
                            ProviderMessageId: "1"),
                        new RemoteMessageLocation("INBOX", "1", 1)),
                    new ProviderMessageSnapshot(
                        new MailMessageSummary(
                            "message-backoff",
                            "account-a",
                            "folder-a-inbox",
                            "sender@example.com",
                            ["account-a@example.test"],
                            [],
                            "Backoff message",
                            "Preview",
                            now,
                            IsRead: false,
                            IsFlagged: false,
                            HasAttachments: false,
                            ThreadId: null,
                            ProviderMessageId: "2"),
                        new RemoteMessageLocation("INBOX", "2", 1))
                ],
                CancellationToken.None);
            Assert.Equal(2, ingest.Applied);
            await IntegrationAccountAdmissionHelper.EnqueueAdmittedAsync(
                configStore,
                store,
                new QueuedMailOperation(
                    "cleanup-ready",
                    MessageOperationKind.Archive,
                    "account-a",
                    "message-ready",
                    now,
                    ProviderNeutralMailOperationPayloads.Serialize(
                        MessageOperationKind.Archive,
                        new ArchiveMailOperation(new RemoteMessageLocation("INBOX", "1", 1), "Archive")),
                    0),
                CancellationToken.None);
            var queuedBackoff = await IntegrationAccountAdmissionHelper.EnqueueAdmittedAsync(
                configStore,
                store,
                new QueuedMailOperation(
                    "cleanup-backoff",
                    MessageOperationKind.Move,
                    "account-a",
                    "message-backoff",
                    now,
                    ProviderNeutralMailOperationPayloads.Serialize(
                        MessageOperationKind.Move,
                        new MoveMailOperation(new RemoteMessageLocation("INBOX", "2", 1), "Archive")),
                    0),
                CancellationToken.None);
            await store.MarkOperationFailedAsync(
                queuedBackoff,
                "Provider retry window. Retry after 3600 seconds",
                now,
                CancellationToken.None);

            Assert.True(await store.PauseOperationAsync("cleanup-ready", now, CancellationToken.None));
            Assert.True(await store.PauseOperationAsync("cleanup-backoff", now, CancellationToken.None));
            Assert.Empty(await store.ClaimPendingOperationsAsync(
                "account-a",
                10,
                "paused-worker",
                now.AddMinutes(1),
                now.AddMinutes(6),
                CancellationToken.None));

            var restarted = new SqliteLocalMailStore(options);
            var paused = await restarted.ReadQueuedOperationsAsync(
                ["cleanup-ready", "cleanup-backoff"],
                CancellationToken.None);
            Assert.Equal(2, paused.Count);
            Assert.All(paused, operation => Assert.True(operation.IsPaused));

            var resumedAt = now.AddMinutes(2);
            Assert.True(await restarted.ResumeOperationAsync("cleanup-ready", resumedAt, CancellationToken.None));
            Assert.True(await restarted.ResumeOperationAsync("cleanup-backoff", resumedAt, CancellationToken.None));
            var resumed = await restarted.ReadQueuedOperationsAsync(
                ["cleanup-ready", "cleanup-backoff"],
                CancellationToken.None);
            Assert.All(resumed, operation => Assert.False(operation.IsPaused));
            Assert.Equal(retryAt, Assert.Single(resumed, operation => operation.Id == "cleanup-backoff").AvailableAt);

            var claimed = await restarted.ClaimPendingOperationsAsync(
                "account-a",
                10,
                "resumed-worker",
                resumedAt,
                resumedAt.AddMinutes(5),
                CancellationToken.None);
            Assert.Equal("cleanup-ready", Assert.Single(claimed).Id);

            Assert.True(await restarted.PauseOperationAsync("cleanup-backoff", resumedAt, CancellationToken.None));
            Assert.True(await restarted.CancelOperationAsync("cleanup-backoff", resumedAt, CancellationToken.None));
            Assert.Empty(await restarted.ReadQueuedOperationsAsync(
                ["cleanup-backoff"],
                CancellationToken.None));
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

    [Fact]
    public async Task Store_ingests_100k_synthetic_messages_and_pages_mailbox_search()
    {
        var root = Directory.CreateTempSubdirectory("tapal-store-scale-").FullName;
        try
        {
            var store = new SqliteLocalMailStore(
                new TapalStoreOptions(
                    DatabasePath: Path.Combine(root, "tapal.db"),
                    BlobRoot: Path.Combine(root, "blobs"),
                    EncryptAtRest: false,
                    EnableFullTextSearch: true));

            await store.UpsertAccountAsync(
                new MailAccount("acct-scale", "Scale", "scale@example.com", MailProviderKind.ImapSmtp, true),
                CancellationToken.None);
            await store.UpsertFoldersAsync(
                [
                    new MailFolder("folder-scale", "acct-scale", "Inbox", WellKnownFolder.Inbox, "INBOX", 0, 0)
                ],
                CancellationToken.None);

            var messages = Enumerable.Range(0, 100_000)
                .Select(index => new MailMessageSummary(
                    Id: $"scale-{index:D5}",
                    AccountId: "acct-scale",
                    FolderId: "folder-scale",
                    From: $"sender{index % 25}@example.com",
                    To: ["scale@example.com"],
                    Cc: [],
                    Subject: index % 10_000 == 0 ? $"Needle project update {index}" : $"Message {index}",
                    BodyPreview: index % 10_000 == 0 ? "phase two search marker" : "ordinary synthetic message",
                    Date: DateTimeOffset.UtcNow.AddMinutes(-index),
                    IsRead: index % 3 == 0,
                    IsFlagged: index % 17 == 0,
                    HasAttachments: false,
                    ThreadId: $"thread-{index / 4}"))
                .ToArray();

            var ingestTimer = Stopwatch.StartNew();
            await store.UpsertMessageSummariesAsync(messages, CancellationToken.None);
            ingestTimer.Stop();

            var cleanupIds = messages
                .Where((_, index) => index % 7 == 0)
                .Select(message => message.Id)
                .ToArray();
            var reminderIds = messages
                .Where((_, index) => index % 11 == 0)
                .Select(message => message.Id)
                .Append("missing-reminder-message")
                .ToArray();
            var facetTimer = Stopwatch.StartNew();
            await store.ReplaceCleaningSearchCandidatesAsync(
                cleanupIds,
                DateTimeOffset.UtcNow,
                CancellationToken.None);
            var cleanupReminderPage = await store.SearchAsync(
                new MailSearchQuery(
                    Query: string.Empty,
                    AccountIds: ["acct-scale"],
                    FolderId: null,
                    LabelId: null,
                    After: null,
                    Before: null,
                    UnreadOnly: false,
                    FlaggedOnly: false)
                {
                    CleanupCandidateOnly = true,
                    IncludedMessageIds = reminderIds
                },
                new PageRequest(0, 100),
                CancellationToken.None);
            facetTimer.Stop();

            using var cancelled = new CancellationTokenSource();
            await cancelled.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                store.SearchAsync(
                    new MailSearchQuery(string.Empty, [], null, null, null, null, false, false)
                    {
                        IncludedMessageIds = reminderIds
                    },
                    new PageRequest(0, 100),
                    cancelled.Token));

            var searchTimer = Stopwatch.StartNew();
            var result = await store.SearchAsync(
                new MailSearchQuery(
                    Query: "needle",
                    AccountIds: ["acct-scale"],
                    FolderId: "folder-scale",
                    LabelId: null,
                    After: null,
                    Before: null,
                    UnreadOnly: false,
                    FlaggedOnly: false),
                new PageRequest(0, 10),
                CancellationToken.None);
            var firstPage = await store.ListUnifiedInboxAsync(
                new PageRequest(0, 100),
                CancellationToken.None);
            var secondPage = await store.ListUnifiedInboxAsync(
                new PageRequest(100, 100),
                CancellationToken.None);
            searchTimer.Stop();

            Assert.Equal(100_000, messages.Length);
            Assert.Equal(10, result.Total);
            Assert.Equal(1_299, cleanupReminderPage.Total);
            Assert.Equal(100, cleanupReminderPage.Items.Count);
            Assert.True(cleanupReminderPage.HasMore);
            Assert.All(cleanupReminderPage.Items, message =>
            {
                var index = int.Parse(message.Id.AsSpan("scale-".Length));
                Assert.Equal(0, index % 7);
                Assert.Equal(0, index % 11);
            });
            Assert.Equal(100_000, firstPage.Total);
            Assert.Equal(100, firstPage.Items.Count);
            Assert.True(firstPage.HasMore);
            Assert.Equal(100, secondPage.Items.Count);
            Assert.True(secondPage.HasMore);
            Assert.Empty(firstPage.Items.Select(message => message.Id).Intersect(secondPage.Items.Select(message => message.Id)));
            Assert.True(ingestTimer.Elapsed < TimeSpan.FromSeconds(120), $"Ingest took {ingestTimer.Elapsed}.");
            Assert.True(searchTimer.Elapsed < TimeSpan.FromSeconds(15), $"Search took {searchTimer.Elapsed}.");
            Assert.True(facetTimer.Elapsed < TimeSpan.FromSeconds(15), $"Cleanup/reminder search took {facetTimer.Elapsed}.");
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

    [Fact]
    public async Task Store_applies_advanced_search_filters_before_page_limit()
    {
        var root = Directory.CreateTempSubdirectory("tapal-store-search-filter-").FullName;
        try
        {
            var store = new SqliteLocalMailStore(
                new TapalStoreOptions(
                    DatabasePath: Path.Combine(root, "tapal.db"),
                    BlobRoot: Path.Combine(root, "blobs"),
                    EncryptAtRest: false,
                    EnableFullTextSearch: true));

            await store.UpsertAccountAsync(
                new MailAccount("acct-search-filter", "Search Filter", "search@example.com", MailProviderKind.ImapSmtp, true),
                CancellationToken.None);
            await store.UpsertFoldersAsync(
                [
                    new MailFolder("folder-search-filter", "acct-search-filter", "Inbox", WellKnownFolder.Inbox, "INBOX", 0, 0)
                ],
                CancellationToken.None);

            var now = DateTimeOffset.UtcNow;
            var filler = Enumerable.Range(0, 130)
                .Select(index => new MailMessageSummary(
                    Id: $"search-filter-filler-{index:D3}",
                    AccountId: "acct-search-filter",
                    FolderId: "folder-search-filter",
                    From: $"bulk{index:D3}@example.com",
                    To: ["search@example.com"],
                    Cc: [],
                    Subject: $"Quarterly planning filler {index:D3}",
                    BodyPreview: "quarterly planning review",
                    Date: now.AddMinutes(-index),
                    IsRead: true,
                    IsFlagged: false,
                    HasAttachments: false,
                    ThreadId: $"thread-search-filter-filler-{index:D3}",
                    ProviderMessageId: $"provider-search-filter-filler-{index:D3}"));
            var target = new MailMessageSummary(
                Id: "search-filter-needle",
                AccountId: "acct-search-filter",
                FolderId: "folder-search-filter",
                From: "needle@example.com",
                To: ["chief@example.com"],
                Cc: ["assistant@example.com"],
                Subject: "Quarterly planning hidden target",
                BodyPreview: "quarterly planning board packet",
                Date: now.AddMinutes(-500),
                IsRead: true,
                IsFlagged: false,
                HasAttachments: true,
                ThreadId: "thread-search-filter-needle",
                ProviderMessageId: "provider-search-filter-needle");
            await store.UpsertMessageSummariesAsync(filler.Append(target).ToArray(), CancellationToken.None);

            var result = await store.SearchAsync(
                new MailSearchQuery(
                    Query: "quarterly",
                    AccountIds: ["acct-search-filter"],
                    FolderId: "folder-search-filter",
                    LabelId: null,
                    After: null,
                    Before: null,
                    UnreadOnly: false,
                    FlaggedOnly: false)
                {
                    From = "needle",
                    To = "chief",
                    HasAttachments = true
                },
                new PageRequest(0, 10),
                CancellationToken.None);

            Assert.Equal(1, result.Total);
            Assert.Equal("search-filter-needle", Assert.Single(result.Items).Id);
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

    [Fact]
    public async Task Account_local_archive_and_delete_are_scoped_and_remove_blob_files()
    {
        var root = Directory.CreateTempSubdirectory("tapal-store-account-removal-").FullName;
        var blobRoot = Path.Combine(root, "blobs");
        var databasePath = Path.Combine(root, "tapal.db");
        try
        {
            var platform = new LocalDevelopmentPlatformServices(root);
            var store = new SqliteLocalMailStore(
                new TapalStoreOptions(
                    DatabasePath: databasePath,
                    BlobRoot: blobRoot,
                    EncryptAtRest: false,
                    EnableFullTextSearch: true),
                platform.SecretStore);
            const string archiveAccountId = "acct-archive";
            const string accountId = "acct-remove";
            const string retainedAccountId = "acct-retained";
            const string archiveMessageId = "archive-message";
            const string messageId = "remove-message";
            const string retainedMessageId = "retained-message";
            var configStore = await ProvisionImapAccountAsync(platform, store, archiveAccountId);
            await ProvisionImapAccountAsync(platform, store, accountId, configStore);
            await ProvisionImapAccountAsync(platform, store, retainedAccountId, configStore);
            await store.UpsertFoldersAsync(
                [
                    new MailFolder("folder-archive", archiveAccountId, "Inbox", WellKnownFolder.Inbox, "INBOX", 1, 1),
                    new MailFolder("folder-remove", accountId, "Inbox", WellKnownFolder.Inbox, "INBOX", 1, 1),
                    new MailFolder("folder-retained", retainedAccountId, "Inbox", WellKnownFolder.Inbox, "INBOX", 1, 1)
                ],
                CancellationToken.None);

            var archiveSummary = new MailMessageSummary(
                archiveMessageId,
                archiveAccountId,
                "folder-archive",
                "sender@example.com",
                ["archive@example.com"],
                [],
                "Archive fixture",
                "Local account archive fixture",
                DateTimeOffset.UtcNow,
                false,
                false,
                true,
                "thread-archive");
            var summary = new MailMessageSummary(
                messageId,
                accountId,
                "folder-remove",
                "sender@example.com",
                ["remove@example.com"],
                [],
                "Removal fixture",
                "Local account removal fixture",
                DateTimeOffset.UtcNow,
                false,
                false,
                true,
                "thread-remove");
            var retainedSummary = new MailMessageSummary(
                retainedMessageId,
                retainedAccountId,
                "folder-retained",
                "sender@example.com",
                ["retained@example.com"],
                [],
                "Retained fixture",
                "Retained account fixture",
                DateTimeOffset.UtcNow,
                false,
                false,
                true,
                "thread-retained");
            await store.UpsertMessageSummariesAsync([archiveSummary, summary, retainedSummary], CancellationToken.None);

            var archiveRawBytes = "From: sender@example.com\r\nSubject: Archive fixture\r\n\r\nArchive Body"u8.ToArray();
            await store.SaveRawMimeAsync(archiveMessageId, new MemoryStream(archiveRawBytes), CancellationToken.None);
            var archiveAttachment = await store.SaveAttachmentAsync(
                archiveMessageId,
                "archive.txt",
                "text/plain",
                new MemoryStream("archive-attachment"u8.ToArray()),
                CancellationToken.None);
            await store.UpsertMessageAsync(
                new MailMessage(archiveSummary, "Archive Body", null, [], [archiveAttachment], false),
                rawMimeStorageKey: null,
                CancellationToken.None);
            await IntegrationAccountAdmissionHelper.EnqueueAdmittedAsync(
                configStore,
                store,
                new QueuedMailOperation(
                    "operation-archive",
                    MessageOperationKind.MarkRead,
                    archiveAccountId,
                    archiveMessageId,
                    DateTimeOffset.UtcNow,
                    "{}",
                    0),
                CancellationToken.None);
            await store.SaveSyncCheckpointAsync(
                new SyncCheckpoint(archiveAccountId, "folder-archive", "checkpoint", DateTimeOffset.UtcNow),
                CancellationToken.None);

            var rawBytes = "From: sender@example.com\r\nSubject: Removal fixture\r\n\r\nBody"u8.ToArray();
            await store.SaveRawMimeAsync(messageId, new MemoryStream(rawBytes), CancellationToken.None);
            var attachment = await store.SaveAttachmentAsync(
                messageId,
                "fixture.txt",
                "text/plain",
                new MemoryStream("attachment"u8.ToArray()),
                CancellationToken.None);
            await store.UpsertMessageAsync(
                new MailMessage(summary, "Body", null, [], [attachment], false),
                rawMimeStorageKey: null,
                CancellationToken.None);
            await IntegrationAccountAdmissionHelper.EnqueueAdmittedAsync(
                configStore,
                store,
                new QueuedMailOperation(
                    "operation-remove",
                    MessageOperationKind.MarkRead,
                    accountId,
                    messageId,
                    DateTimeOffset.UtcNow,
                    "{}",
                    0),
                CancellationToken.None);
            await store.SaveSyncCheckpointAsync(
                new SyncCheckpoint(accountId, "folder-remove", "checkpoint", DateTimeOffset.UtcNow),
                CancellationToken.None);

            var retainedRawBytes = "From: sender@example.com\r\nSubject: Retained fixture\r\n\r\nRetained Body"u8.ToArray();
            await store.SaveRawMimeAsync(retainedMessageId, new MemoryStream(retainedRawBytes), CancellationToken.None);
            var retainedAttachment = await store.SaveAttachmentAsync(
                retainedMessageId,
                "retained.txt",
                "text/plain",
                new MemoryStream("retained-attachment"u8.ToArray()),
                CancellationToken.None);
            await store.UpsertMessageAsync(
                new MailMessage(retainedSummary, "Retained Body", null, [], [retainedAttachment], false),
                rawMimeStorageKey: null,
                CancellationToken.None);

            await Assert.ThrowsAsync<NotSupportedException>(() =>
                store.PrepareAccountLocalArchiveAsync(archiveAccountId, CancellationToken.None));
            await Assert.ThrowsAsync<NotSupportedException>(() =>
                store.DeleteAccountLocalDataAsync(accountId, CancellationToken.None));

            var archiveBefore = await store.GetAccountLocalDataSummaryAsync(archiveAccountId, CancellationToken.None);
            var archivePolicy = Assert.IsType<AccountSpecialFolderPolicySnapshot>(
                await store.ReadAccountSpecialFolderPolicyAsync(archiveAccountId, CancellationToken.None));
            var archiveOpId = Guid.NewGuid();
            await store.BeginAccountRemovalSqlIntentAsync(
                new AccountRemovalSqlIntentStart(
                    archiveAccountId,
                    archiveOpId,
                    archivePolicy.LocalGeneration,
                    AccountRemovalSqlMode.KeepLocalArchive),
                CancellationToken.None);
            await store.AdvanceAccountRemovalSqlIntentAsync(
                archiveAccountId,
                archiveOpId,
                archivePolicy.LocalGeneration,
                CancellationToken.None);
            await store.DeleteAccountPersonalInformationForIntentAsync(
                archiveAccountId,
                archiveOpId,
                archivePolicy.LocalGeneration,
                CancellationToken.None);
            await store.PrepareAccountLocalArchiveForIntentAsync(
                archiveAccountId,
                archiveOpId,
                archivePolicy.LocalGeneration,
                CancellationToken.None);
            var archived = await store.GetAccountLocalDataSummaryAsync(archiveAccountId, CancellationToken.None);

            Assert.True(archiveBefore.AccountExists);
            Assert.Equal(1, archiveBefore.MessageCount);
            Assert.Equal(1, archiveBefore.AttachmentCount);
            Assert.True(archiveBefore.AttachmentBytes > 0);
            Assert.Equal(1, archiveBefore.PendingOperationCount);
            Assert.Equal(1, archiveBefore.SyncCheckpointCount);
            Assert.True(archived.AccountExists);
            Assert.Equal(1, archived.MessageCount);
            Assert.Equal(1, archived.AttachmentCount);
            Assert.Equal(0, archived.PendingOperationCount);
            Assert.Equal(0, archived.SyncCheckpointCount);
            Assert.False((await store.ListAccountsAsync(CancellationToken.None)).Single(account => account.Id == archiveAccountId).IsEnabled);
            Assert.NotNull(await store.ReadRawMimeAsync(archiveMessageId, CancellationToken.None));
            Assert.NotNull(await store.ReadAttachmentAsync(archiveAttachment.Id, CancellationToken.None));

            var removePolicy = Assert.IsType<AccountSpecialFolderPolicySnapshot>(
                await store.ReadAccountSpecialFolderPolicyAsync(accountId, CancellationToken.None));
            var removeOpId = Guid.NewGuid();
            await store.BeginAccountRemovalSqlIntentAsync(
                new AccountRemovalSqlIntentStart(
                    accountId,
                    removeOpId,
                    removePolicy.LocalGeneration,
                    AccountRemovalSqlMode.DeleteLocalData),
                CancellationToken.None);
            await store.AdvanceAccountRemovalSqlIntentAsync(
                accountId,
                removeOpId,
                removePolicy.LocalGeneration,
                CancellationToken.None);
            await store.DeleteAccountPersonalInformationForIntentAsync(
                accountId,
                removeOpId,
                removePolicy.LocalGeneration,
                CancellationToken.None);
            var deletion = await store.DeleteAccountLocalDataForIntentAsync(
                accountId,
                removeOpId,
                removePolicy.LocalGeneration,
                CancellationToken.None);

            Assert.True(deletion.AccountExisted);
            Assert.Equal(1, deletion.DeletedMessageCount);
            Assert.Equal(1, deletion.DeletedAttachmentCount);
            // DeleteAccountLocalDataForIntentAsync records deleted blob references in
            // deferred_blob_deletion_candidates and defers physical file deletion until
            // ownership-safe reclamation rather than unlinking unverified paths inline.
            Assert.Equal(0, deletion.DeletedBlobFileCount);
            Assert.True(deletion.BlobCleanupDeferred);
            Assert.Equal(2, deletion.DeferredBlobReferenceCount);
            Assert.Null(await store.ReadRawMimeAsync(messageId, CancellationToken.None));
            Assert.Null(await store.ReadAttachmentAsync(attachment.Id, CancellationToken.None));
            Assert.True(File.Exists(Path.Combine(blobRoot, attachment.StorageKey)));
            Assert.Equal(2, await CountDeferredBlobDeletionCandidatesAsync(databasePath, accountId));
            Assert.DoesNotContain(await store.ListAccountsAsync(CancellationToken.None), account => account.Id == accountId);
            Assert.Contains(await store.ListAccountsAsync(CancellationToken.None), account => account.Id == retainedAccountId);
            Assert.NotNull(await store.ReadRawMimeAsync(retainedMessageId, CancellationToken.None));
            Assert.NotNull(await store.ReadAttachmentAsync(retainedAttachment.Id, CancellationToken.None));
            Assert.True(File.Exists(Path.Combine(blobRoot, retainedAttachment.StorageKey)));
            Assert.Equal(0, (await store.SearchAsync(
                new MailSearchQuery("Removal", [accountId], null, null, null, null, false, false),
                new PageRequest(0, 10),
                CancellationToken.None)).Total);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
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

    [Fact]
    [Trait("Category", "ProductionScale")]
    public async Task Store_ingests_250k_many_folders_large_attachment_and_long_thread_when_enabled()
    {
        if (!string.Equals(
                Environment.GetEnvironmentVariable(ProductionScaleEnvironmentVariable),
                "1",
                StringComparison.Ordinal))
        {
            return;
        }

        const int messageCount = 250_000;
        const int folderCount = 10;
        const int batchSize = 5_000;
        const int longThreadCount = 5_000;
        const int largeAttachmentBytes = 8 * 1024 * 1024;

        var root = Directory.CreateTempSubdirectory("tapal-store-production-scale-").FullName;
        try
        {
            var store = new SqliteLocalMailStore(
                new TapalStoreOptions(
                    DatabasePath: Path.Combine(root, "tapal.db"),
                    BlobRoot: Path.Combine(root, "blobs"),
                    EncryptAtRest: false,
                    EnableFullTextSearch: true));

            await store.UpsertAccountAsync(
                new MailAccount("acct-production-scale", "Production Scale", "scale@example.com", MailProviderKind.ImapSmtp, true),
                CancellationToken.None);
            await store.UpsertFoldersAsync(
                Enumerable.Range(0, folderCount)
                    .Select(index => new MailFolder(
                        $"folder-production-scale-{index:D2}",
                        "acct-production-scale",
                        index == 0 ? "Inbox" : $"Folder {index}",
                        index == 0 ? WellKnownFolder.Inbox : WellKnownFolder.Custom,
                        index == 0 ? "INBOX" : $"Folder/{index}",
                        0,
                        0))
                    .ToArray(),
                CancellationToken.None);

            var ingestTimer = Stopwatch.StartNew();
            for (var offset = 0; offset < messageCount; offset += batchSize)
            {
                var count = Math.Min(batchSize, messageCount - offset);
                var batch = Enumerable.Range(offset, count)
                    .Select(index => new MailMessageSummary(
                        Id: $"production-scale-{index:D6}",
                        AccountId: "acct-production-scale",
                        FolderId: $"folder-production-scale-{index % folderCount:D2}",
                        From: $"sender{index % 250}@example.com",
                        To: ["scale@example.com"],
                        Cc: [],
                        Subject: index % 50_000 == 0
                            ? $"Needle production scale update {index}"
                            : $"Production scale message {index}",
                        BodyPreview: index < longThreadCount
                            ? "long-thread-marker shared conversation history"
                            : "ordinary production scale synthetic message",
                        Date: DateTimeOffset.UtcNow.AddMinutes(-index),
                        IsRead: index % 3 == 0,
                        IsFlagged: index % 19 == 0,
                        HasAttachments: index == 42,
                        ThreadId: index < longThreadCount ? "thread-production-scale-long" : $"thread-production-scale-{index / 5:D6}"))
                    .ToArray();

                await store.UpsertMessageSummariesAsync(batch, CancellationToken.None);
            }
            ingestTimer.Stop();

            var largeAttachment = new byte[largeAttachmentBytes];
            for (var index = 0; index < largeAttachment.Length; index++)
            {
                largeAttachment[index] = (byte)(index % 251);
            }

            var attachment = await store.SaveAttachmentAsync(
                "production-scale-000042",
                "large-production-fixture.bin",
                "application/octet-stream",
                new MemoryStream(largeAttachment),
                CancellationToken.None);

            var needleTimer = Stopwatch.StartNew();
            var needle = await store.SearchAsync(
                new MailSearchQuery(
                    Query: "needle",
                    AccountIds: ["acct-production-scale"],
                    FolderId: null,
                    LabelId: null,
                    After: null,
                    Before: null,
                    UnreadOnly: false,
                    FlaggedOnly: false),
                new PageRequest(0, 10),
                CancellationToken.None);
            needleTimer.Stop();

            var longThread = await store.SearchAsync(
                new MailSearchQuery(
                    Query: "long-thread-marker",
                    AccountIds: ["acct-production-scale"],
                    FolderId: null,
                    LabelId: null,
                    After: null,
                    Before: null,
                    UnreadOnly: false,
                    FlaggedOnly: false),
                new PageRequest(0, 10),
                CancellationToken.None);
            var attachmentSearch = await store.SearchAsync(
                new MailSearchQuery(
                    Query: "large-production-fixture",
                    AccountIds: ["acct-production-scale"],
                    FolderId: null,
                    LabelId: null,
                    After: null,
                    Before: null,
                    UnreadOnly: false,
                    FlaggedOnly: false),
                new PageRequest(0, 10),
                CancellationToken.None);

            Assert.Equal(messageCount / 50_000, needle.Total);
            Assert.Equal(longThreadCount, longThread.Total);
            Assert.Equal(1, attachmentSearch.Total);
            Assert.True(attachment.SizeBytes >= largeAttachmentBytes);
            Assert.True(ingestTimer.Elapsed < TimeSpan.FromMinutes(5), $"Production-scale ingest took {ingestTimer.Elapsed}.");
            Assert.True(needleTimer.Elapsed < TimeSpan.FromSeconds(25), $"Production-scale search took {needleTimer.Elapsed}.");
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

    private static async Task<AccountConfigurationStore> ProvisionImapAccountAsync(
        IPlatformServices platform,
        SqliteLocalMailStore store,
        string accountId,
        AccountConfigurationStore? existingConfigStore = null)
    {
        var settings = new ImapSmtpAccountSettings(
            AccountId: accountId,
            DisplayName: accountId,
            EmailAddress: $"{accountId}@example.test",
            Imap: new MailServerEndpoint("imap.example.test", 993, MailTransportSecurity.SslTls),
            Smtp: new MailServerEndpoint("smtp.example.test", 465, MailTransportSecurity.SslTls),
            Pop3: null,
            Credential: new MailCredentialReference(
                MailAuthenticationKind.AppPassword,
                $"{accountId}@example.test",
                $"secret-{accountId}"),
            MaxMessagesPerFolder: 250);
        var (configStore, _) = await IntegrationAccountAdmissionHelper.ProvisionImapAccountAsync(
            platform,
            store,
            settings,
            secretValue: $"secret-value-{accountId}",
            existingConfigStore: existingConfigStore,
            cancellationToken: CancellationToken.None);
        return configStore;
    }

    private static SendMailRequest CreateSendRequest(string fromAddress) =>
        new(
            From: fromAddress,
            To: ["recipient@example.test"],
            Cc: [],
            Bcc: [],
            Subject: "Scale test send",
            PlainTextBody: "Body",
            HtmlBody: null,
            Attachments: []);

    private static string SerializeSendPayload(string fromAddress) =>
        ProviderNeutralMailOperationPayloads.Serialize(
            MessageOperationKind.Send,
            CreateSendRequest(fromAddress));

    private static async Task<long> CountDeferredBlobDeletionCandidatesAsync(string databasePath, string accountId)
    {
        await using var connection = new SqliteConnection(
            new SqliteConnectionStringBuilder
            {
                DataSource = databasePath,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false
            }.ToString());
        await connection.OpenAsync(CancellationToken.None);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT COUNT(*)
            FROM deferred_blob_deletion_candidates
            WHERE account_id = $accountId
              AND reason = 'AccountDelete'
              AND state = 'PendingVerification';
            """;
        command.Parameters.AddWithValue("$accountId", accountId);
        return Convert.ToInt64(await command.ExecuteScalarAsync(CancellationToken.None));
    }
}
