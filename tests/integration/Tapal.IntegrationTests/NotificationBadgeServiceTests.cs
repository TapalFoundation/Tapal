using System.Diagnostics;
using Tapal.App.Services;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Data.Store.Sqlite;
using Tapal.Platform;
using Tapal.Providers.ImapSmtp.Configuration;

namespace Tapal.IntegrationTests;

public sealed class NotificationBadgeServiceTests
{
    private static readonly DateTimeOffset Now =
        new(2026, 7, 12, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Badge_modes_use_complete_enabled_account_state_and_survive_restart()
    {
        var root = Directory.CreateTempSubdirectory("tapal-notification-badges-").FullName;
        try
        {
            var platform = new LocalDevelopmentPlatformServices(root);
            var store = CreateStore(platform, enableFullTextSearch: false);
            var accountStore = new AccountConfigurationStore(platform, store);
            var reminders = new MailReminderService(platform);
            await SeedBadgeFixtureAsync(platform, store, accountStore, reminders);
            var service = CreateService(store, reminders, accountStore, platform);

            var allUnread = await service.RefreshAsync("All unread", CancellationToken.None);
            var priorityUnread = await service.RefreshAsync("Priority unread", CancellationToken.None);
            var needsResponse = await service.RefreshAsync("Needs response", CancellationToken.None);
            var needsAttention = await service.RefreshAsync("Needs Attention", CancellationToken.None);

            Assert.Equal(2, allUnread.AppliedCount);
            Assert.Equal(1, priorityUnread.AppliedCount);
            Assert.Equal(1, needsResponse.AppliedCount);
            Assert.Equal(5, needsAttention.AppliedCount);
            Assert.Equal(2, needsAttention.AllUnread);
            Assert.Equal(1, needsAttention.PriorityUnread);
            Assert.Equal(1, needsAttention.NeedsResponse);
            Assert.Equal(1, needsAttention.DueSnoozed);
            Assert.Equal(1, needsAttention.OperationAttention);
            Assert.Equal(1, needsAttention.AccountAttention);
            Assert.Equal(5, platform.LastBadgeCount);

            var reopenedStore = CreateStore(platform, enableFullTextSearch: false);
            var reopened = CreateService(
                reopenedStore,
                new MailReminderService(platform),
                new AccountConfigurationStore(platform, reopenedStore),
                platform);
            var afterRestart = await reopened.RefreshAsync("Needs Attention", CancellationToken.None);

            Assert.Equal(5, afterRestart.AppliedCount);
            Assert.Equal(5, platform.LastBadgeCount);

            var priority = (await reopenedStore.ReadMessageAsync("active-priority", CancellationToken.None))!.Summary;
            await reopenedStore.UpdateMessageStateAsync(
                "active",
                "active-priority",
                priority.LocalIncarnationToken!,
                isRead: true,
                isFlagged: null,
                CancellationToken.None);
            var afterRead = await reopened.RefreshAsync("Priority unread", CancellationToken.None);
            Assert.Equal(0, afterRead.AppliedCount);

            await reopenedStore.SetAccountEnabledAsync("active", false, CancellationToken.None);
            var afterDisable = await reopened.RefreshAsync("Needs Attention", CancellationToken.None);
            Assert.Equal(0, afterDisable.AppliedCount);

            var off = await reopened.RefreshAsync("Off", CancellationToken.None);
            Assert.Equal(0, off.AppliedCount);
            Assert.Equal(0, platform.LastBadgeCount);

            platform.SetNotificationAuthorizationStatusForTesting(NotificationAuthorizationStatus.Denied);
            await reopenedStore.SetAccountEnabledAsync("active", true, CancellationToken.None);
            var denied = await reopened.RefreshAsync("All unread", CancellationToken.None);
            Assert.Equal(1, denied.AppliedCount);
            Assert.False(denied.DeliveryResult.Succeeded);
            Assert.Equal(NotificationAuthorizationStatus.Denied, denied.DeliveryResult.AuthorizationStatus);
            Assert.Equal(0, platform.LastBadgeCount);
        }
        finally
        {
            DeleteTemporaryRoot(root);
        }
    }

    [Fact]
    public async Task Badge_aggregate_counts_one_hundred_thousand_messages_without_materializing_rows()
    {
        const int messageCount = 100_000;
        var root = Directory.CreateTempSubdirectory("tapal-notification-badge-scale-").FullName;
        try
        {
            var platform = new LocalDevelopmentPlatformServices(root);
            var store = CreateStore(platform, enableFullTextSearch: false);
            await store.UpsertAccountAsync(
                new MailAccount("scale", "Scale", "scale@example.com", MailProviderKind.ImapSmtp, true),
                CancellationToken.None);
            await store.UpsertFoldersAsync(
                [new MailFolder("scale-inbox", "scale", "Inbox", WellKnownFolder.Inbox, "INBOX", messageCount, 0)],
                CancellationToken.None);

            var messages = Enumerable.Range(0, messageCount)
                .Select(index => new MailMessageSummary(
                    $"scale-{index}",
                    "scale",
                    "scale-inbox",
                    "sender@example.com",
                    ["scale@example.com"],
                    [],
                    $"Message {index}",
                    string.Empty,
                    Now.AddSeconds(-index),
                    IsRead: index % 4 == 0,
                    IsFlagged: index % 10 == 0,
                    HasAttachments: false,
                    ThreadId: null))
                .ToArray();
            await store.UpsertMessageSummariesAsync(messages, CancellationToken.None);

            _ = await store.GetNotificationBadgeMailboxStateAsync(CancellationToken.None);
            var timer = Stopwatch.StartNew();
            var state = await store.GetNotificationBadgeMailboxStateAsync(CancellationToken.None);
            timer.Stop();

            Assert.Equal(messages.LongCount(message => !message.IsRead), state.AllUnread);
            Assert.Equal(messages.LongCount(message => !message.IsRead && message.IsFlagged), state.PriorityUnread);
            Assert.Equal(0, state.OperationAttention);
            Assert.True(
                timer.Elapsed < TimeSpan.FromSeconds(2),
                $"Badge aggregate took {timer.Elapsed} for {messageCount:N0} messages.");
        }
        finally
        {
            DeleteTemporaryRoot(root);
        }
    }

    [Fact]
    public async Task Badge_aggregate_can_scope_daily_brief_counts_to_allowed_accounts()
    {
        var root = Directory.CreateTempSubdirectory("tapal-notification-account-scope-").FullName;
        try
        {
            var platform = new LocalDevelopmentPlatformServices(root);
            var store = CreateStore(platform, enableFullTextSearch: false);
            await store.UpsertAccountAsync(
                new MailAccount("allowed", "Allowed", "allowed@example.com", MailProviderKind.ImapSmtp, true),
                CancellationToken.None);
            await store.UpsertAccountAsync(
                new MailAccount("quiet", "Quiet", "quiet@example.com", MailProviderKind.ImapSmtp, true),
                CancellationToken.None);
            await store.UpsertFoldersAsync(
                [
                    new MailFolder("allowed-inbox", "allowed", "Inbox", WellKnownFolder.Inbox, "INBOX", 1, 1),
                    new MailFolder("quiet-inbox", "quiet", "Inbox", WellKnownFolder.Inbox, "INBOX", 2, 2)
                ],
                CancellationToken.None);
            await store.UpsertMessageSummariesAsync(
                [
                    Message("allowed-priority", "allowed", "allowed-inbox", isRead: false, isFlagged: true),
                    Message("quiet-priority", "quiet", "quiet-inbox", isRead: false, isFlagged: true),
                    Message("quiet-unread", "quiet", "quiet-inbox", isRead: false, isFlagged: false)
                ],
                CancellationToken.None);

            var all = await store.GetNotificationBadgeMailboxStateAsync(CancellationToken.None);
            var allowed = await store.GetNotificationBadgeMailboxStateAsync(
                ["allowed"],
                CancellationToken.None);
            var none = await store.GetNotificationBadgeMailboxStateAsync(
                [],
                CancellationToken.None);

            Assert.Equal(3, all.AllUnread);
            Assert.Equal(2, all.PriorityUnread);
            Assert.Equal(1, allowed.AllUnread);
            Assert.Equal(1, allowed.PriorityUnread);
            Assert.Equal(new NotificationBadgeMailboxState(0, 0, 0), none);
        }
        finally
        {
            DeleteTemporaryRoot(root);
        }
    }

    private static async Task SeedBadgeFixtureAsync(
        IPlatformServices platform,
        SqliteLocalMailStore store,
        AccountConfigurationStore accountStore,
        MailReminderService reminders)
    {
        await IntegrationAccountAdmissionHelper.ProvisionImapAccountAsync(
            platform,
            store,
            new ImapSmtpAccountSettings(
                AccountId: "active",
                DisplayName: "Active",
                EmailAddress: "active@example.com",
                Imap: new MailServerEndpoint("imap.example.com", 993, MailTransportSecurity.SslTls),
                Smtp: new MailServerEndpoint("smtp.example.com", 465, MailTransportSecurity.SslTls),
                Pop3: null,
                Credential: new MailCredentialReference(
                    MailAuthenticationKind.AppPassword,
                    "active@example.com",
                    "secret-active"),
                MaxMessagesPerFolder: 500),
            secretValue: "secret-value-active",
            existingConfigStore: accountStore,
            health: new SyncHealth(
                SyncHealthState.AuthExpired,
                LastSuccessfulSync: null,
                LastAttemptAt: Now,
                UserAction: "Review account",
                LastError: null),
            cancellationToken: CancellationToken.None);
        await store.UpsertAccountAsync(
            new MailAccount("disabled", "Disabled", "disabled@example.com", MailProviderKind.ImapSmtp, false),
            CancellationToken.None);
        await store.UpsertFoldersAsync(
            [
                new MailFolder("active-inbox", "active", "Inbox", WellKnownFolder.Inbox, "INBOX", 5, 2),
                new MailFolder("active-junk", "active", "Junk", WellKnownFolder.Junk, "Junk", 1, 1),
                new MailFolder("active-trash", "active", "Trash", WellKnownFolder.Trash, "Trash", 1, 1),
                new MailFolder("disabled-inbox", "disabled", "Inbox", WellKnownFolder.Inbox, "INBOX", 1, 1)
            ],
            CancellationToken.None);
        await store.UpsertMessageSummariesAsync(
            [
                Message("active-priority", "active", "active-inbox", isRead: false, isFlagged: true),
                Message("active-unread", "active", "active-inbox", isRead: false, isFlagged: false),
                Message("active-read-flagged", "active", "active-inbox", isRead: true, isFlagged: true),
                Message("active-junk-unread", "active", "active-junk", isRead: false, isFlagged: true),
                Message("active-trash-unread", "active", "active-trash", isRead: false, isFlagged: true),
                Message("disabled-unread", "disabled", "disabled-inbox", isRead: false, isFlagged: true)
            ],
            CancellationToken.None);

        await reminders.SaveAsync(
            "followup-due",
            "active",
            "Due follow-up",
            "person@example.com",
            MailReminderKind.FollowUp,
            Now.AddMinutes(-1),
            "Reply",
            CancellationToken.None);
        await reminders.SaveAsync(
            "followup-future",
            "active",
            "Future follow-up",
            "person@example.com",
            MailReminderKind.FollowUp,
            Now.AddMinutes(1),
            "Reply later",
            CancellationToken.None);
        await reminders.SaveAsync(
            "snooze-due",
            "active",
            "Due snooze",
            "person@example.com",
            MailReminderKind.Snooze,
            Now.AddMinutes(-1),
            "Return",
            CancellationToken.None);
        await reminders.SaveAsync(
            "disabled-followup",
            "disabled",
            "Disabled follow-up",
            "person@example.com",
            MailReminderKind.FollowUp,
            Now.AddMinutes(-1),
            "Do not count",
            CancellationToken.None);

        await using (var disabledOwner = await accountStore.AcquireAccountSyncLeaseAsync("disabled", CancellationToken.None))
        {
            await accountStore.SaveAsync(
                CreateConfiguredAccount("disabled", SyncHealthState.Faulted),
                CancellationToken.None,
                disabledOwner);
        }

        var operation = await IntegrationAccountAdmissionHelper.EnqueueAdmittedAsync(
            accountStore,
            store,
            new QueuedMailOperation(
                "attention-conflict",
                MessageOperationKind.MarkRead,
                "active",
                "active-unread",
                Now.AddMinutes(-5),
                "{}",
                AttemptCount: 0),
            CancellationToken.None);
        const string owner = "notification-badge-test";
        var claimed = Assert.Single(await store.ClaimPendingOperationsAsync(
            "active",
            1,
            owner,
            Now.AddMinutes(-2),
            Now.AddMinutes(10),
            CancellationToken.None));
        Assert.Equal(operation.Id, claimed.Id);
        Assert.True(await store.MarkClaimedOperationConflictAsync(
            operation.Id,
            owner,
            "Provider state changed.",
            Now,
            CancellationToken.None));
    }

    private static MailMessageSummary Message(
        string id,
        string accountId,
        string folderId,
        bool isRead,
        bool isFlagged) =>
        new(
            id,
            accountId,
            folderId,
            "person@example.com",
            [$"{accountId}@example.com"],
            [],
            id,
            string.Empty,
            Now,
            isRead,
            isFlagged,
            HasAttachments: false,
            ThreadId: null);

    private static StoredImapSmtpAccount CreateConfiguredAccount(
        string accountId,
        SyncHealthState healthState) =>
        new(
            accountId,
            accountId,
            $"{accountId}@example.com",
            "custom",
            "imap.example.com",
            993,
            MailTransportSecurity.SslTls,
            "smtp.example.com",
            465,
            MailTransportSecurity.SslTls,
            MailAuthenticationKind.AppPassword,
            $"{accountId}@example.com",
            $"secret-{accountId}",
            500,
            DownloadBodies: true,
            SyncPolicy: ProductionDefaults.DefaultSyncPolicy,
            Health: new SyncHealth(
                healthState,
                LastSuccessfulSync: null,
                LastAttemptAt: Now,
                UserAction: "Review account",
                LastError: null));

    private static SqliteLocalMailStore CreateStore(
        LocalDevelopmentPlatformServices platform,
        bool enableFullTextSearch) =>
        new(
            new TapalStoreOptions(
                Path.Combine(platform.Paths.DataDirectory, "tapal.db"),
                Path.Combine(platform.Paths.DataDirectory, "blobs"),
                EncryptAtRest: false,
                EnableFullTextSearch: enableFullTextSearch),
            platform.SecretStore);

    private static NotificationBadgeService CreateService(
        SqliteLocalMailStore store,
        MailReminderService reminders,
        AccountConfigurationStore accountStore,
        IPlatformServices platform) =>
        new(store, store, reminders, accountStore, platform, new FixedTimeProvider(Now));

    private static void DeleteTemporaryRoot(string root)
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

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
