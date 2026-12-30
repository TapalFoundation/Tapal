using Tapal.App.Services;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Data.Store.Sqlite;
using Tapal.Platform;
using Tapal.Providers.ImapSmtp.Configuration;

namespace Tapal.IntegrationTests;

public sealed class MailReminderNotificationSchedulerTests
{
    private static readonly DateTimeOffset Now =
        new(2030, 7, 13, 12, 0, 0, TimeSpan.Zero);

    private static readonly TimeZoneInfo UtcZone = TimeZoneInfo.CreateCustomTimeZone(
        "Tapal scheduler UTC",
        TimeSpan.Zero,
        "Tapal scheduler UTC",
        "Tapal scheduler UTC");

    [Fact]
    public async Task Future_reminder_is_privately_scheduled_replaced_and_cancelled_on_completion()
    {
        var root = Directory.CreateTempSubdirectory("tapal-native-reminder-").FullName;
        try
        {
            var fixture = await CreateFixtureAsync(root);
            var reminder = await fixture.Reminders.SaveAsync(
                "private-message-id",
                "active",
                "Private board subject",
                "private.sender@example.com",
                MailReminderKind.FollowUp,
                Now.AddHours(2),
                "Private reminder note",
                CancellationToken.None);

            var first = await fixture.Scheduler.ReconcileAsync(CancellationToken.None);
            var second = await fixture.Scheduler.ReconcileAsync(CancellationToken.None);

            Assert.True(first.Reconciled);
            Assert.Equal(1, first.ScheduledCount);
            Assert.Equal(1, second.ScheduledCount);
            var scheduled = Assert.Single(fixture.Platform.ScheduledNotifications);
            Assert.Equal("Tapal has a mail reminder", scheduled.Notification.Title);
            Assert.Equal("Open Tapal to review the message reminder.", scheduled.Notification.Body);
            Assert.Equal(NotificationActivationTarget.Mail, scheduled.Notification.ActivationTarget);
            Assert.StartsWith(MailReminderNotificationScheduler.IdentifierPrefix, scheduled.Notification.ActionId, StringComparison.Ordinal);
            Assert.DoesNotContain(reminder.Id, scheduled.Notification.ActionId, StringComparison.Ordinal);
            Assert.DoesNotContain("Private board subject", scheduled.Notification.Title, StringComparison.Ordinal);
            Assert.DoesNotContain("private.sender@example.com", scheduled.Notification.Title, StringComparison.Ordinal);

            var receipts = await fixture.Receipts.ListRecentAsync(10, CancellationToken.None);
            Assert.NotEmpty(receipts);
            Assert.Contains(
                receipts,
                receipt => receipt.Status == NotificationReceiptStatus.Scheduled &&
                           receipt.ReasonCode == NotificationReceiptReasonCode.NativeScheduled);
            Assert.All(
                receipts,
                receipt => Assert.Equal("Private", receipt.PrivacyMode));
            var receiptJson = await File.ReadAllTextAsync(
                Path.Combine(fixture.Platform.Paths.ConfigDirectory, "notification-receipts.json"));
            Assert.DoesNotContain("Private board subject", receiptJson, StringComparison.Ordinal);
            Assert.DoesNotContain("private.sender@example.com", receiptJson, StringComparison.Ordinal);
            Assert.DoesNotContain("Private reminder note", receiptJson, StringComparison.Ordinal);

            var persisted = Assert.Single(await fixture.Reminders.ListOpenAsync(CancellationToken.None));
            Assert.NotNull(persisted.NativeScheduledAtUtc);
            Assert.Equal(Now.AddHours(2), persisted.NativeScheduledForUtc);

            await fixture.Reminders.CompleteAsync(reminder.Id, CancellationToken.None);
            var afterComplete = await fixture.Scheduler.ReconcileAsync(CancellationToken.None);

            Assert.True(afterComplete.Reconciled);
            Assert.Empty(fixture.Platform.ScheduledNotifications);
            Assert.Empty(await fixture.Reminders.ListOpenAsync(CancellationToken.None));
        }
        finally
        {
            DeleteTemporaryRoot(root);
        }
    }

    [Fact]
    public async Task Quiet_hours_defer_to_the_end_and_policy_or_account_changes_remove_pending_requests()
    {
        var root = Directory.CreateTempSubdirectory("tapal-native-reminder-policy-").FullName;
        try
        {
            var fixture = await CreateFixtureAsync(root, now: new DateTimeOffset(2030, 7, 13, 21, 0, 0, TimeSpan.Zero));
            await SavePreferencesAsync(
                fixture.Preferences,
                notifyFollowUps: true,
                quietHoursEnabled: true,
                quietHoursStart: "22:00",
                quietHoursEnd: "07:00");
            await fixture.Reminders.SaveAsync(
                "quiet-message",
                "active",
                "Quiet subject",
                "quiet@example.com",
                MailReminderKind.Snooze,
                new DateTimeOffset(2030, 7, 13, 23, 0, 0, TimeSpan.Zero),
                "Quiet note",
                CancellationToken.None);

            var deferred = await fixture.Scheduler.ReconcileAsync(CancellationToken.None);

            Assert.Equal(1, deferred.ScheduledCount);
            Assert.Equal(
                new DateTimeOffset(2030, 7, 14, 7, 0, 0, TimeSpan.Zero),
                Assert.Single(fixture.Platform.ScheduledNotifications).DeliverAtUtc);

            await SavePreferencesAsync(
                fixture.Preferences,
                notifyFollowUps: false,
                quietHoursEnabled: false);
            var categoryHeld = await fixture.Scheduler.ReconcileAsync(CancellationToken.None);

            Assert.Equal(0, categoryHeld.ScheduledCount);
            Assert.Equal(1, categoryHeld.PolicyHeldCount);
            Assert.Empty(fixture.Platform.ScheduledNotifications);
            Assert.Null(Assert.Single(await fixture.Reminders.ListOpenAsync(CancellationToken.None)).NativeScheduledAtUtc);

            await SavePreferencesAsync(
                fixture.Preferences,
                notifyFollowUps: true,
                quietHoursEnabled: false);
            await fixture.Accounts.UpdateAsync(
                "active",
                account => account with { NotificationMode = NotificationAccountPolicy.Quiet },
                CancellationToken.None);
            var accountHeld = await fixture.Scheduler.ReconcileAsync(CancellationToken.None);

            Assert.Equal(0, accountHeld.ScheduledCount);
            Assert.Equal(1, accountHeld.PolicyHeldCount);
            Assert.Empty(fixture.Platform.ScheduledNotifications);
        }
        finally
        {
            DeleteTemporaryRoot(root);
        }
    }

    [Fact]
    public async Task Scheduler_bounds_native_requests_and_retains_past_native_ownership_after_restart()
    {
        var root = Directory.CreateTempSubdirectory("tapal-native-reminder-bound-").FullName;
        try
        {
            var fixture = await CreateFixtureAsync(root);
            for (var index = 0; index < 60; index++)
            {
                await fixture.Reminders.SaveAsync(
                    $"message-{index}",
                    "active",
                    $"Private subject {index}",
                    $"sender-{index}@example.com",
                    MailReminderKind.FollowUp,
                    Now.AddMinutes(index + 1),
                    $"Private note {index}",
                    CancellationToken.None);
            }

            var bounded = await fixture.Scheduler.ReconcileAsync(CancellationToken.None);

            Assert.Equal(MailReminderNotificationScheduler.MaxScheduledReminders, bounded.ScheduledCount);
            Assert.Equal(12, bounded.CapacityHeldCount);
            Assert.Equal(MailReminderNotificationScheduler.MaxScheduledReminders, fixture.Platform.ScheduledNotifications.Count);
            Assert.All(
                fixture.Platform.ScheduledNotifications,
                request => Assert.StartsWith(
                    MailReminderNotificationScheduler.IdentifierPrefix,
                    request.Notification.ActionId,
                    StringComparison.Ordinal));

            var first = (await fixture.Reminders.ListOpenAsync(CancellationToken.None))
                .OrderBy(reminder => reminder.DueAtUtc)
                .First();
            var afterDueScheduler = new MailReminderNotificationScheduler(
                fixture.Platform,
                fixture.Reminders,
                fixture.Preferences,
                fixture.Accounts,
                fixture.Store,
                new FixedTimeProvider(first.NativeScheduledForUtc!.Value.AddSeconds(30)),
                UtcZone);
            var afterDue = await afterDueScheduler.ReconcileAsync(CancellationToken.None);

            Assert.Equal(1, afterDue.NativeOwnedDueCount);
            var retained = Assert.Single(
                await fixture.Reminders.ListOpenAsync(CancellationToken.None),
                reminder => reminder.Id == first.Id);
            Assert.NotNull(retained.NativeScheduledAtUtc);
            Assert.Equal(first.NativeScheduledForUtc, retained.NativeScheduledForUtc);
        }
        finally
        {
            DeleteTemporaryRoot(root);
        }
    }

    [Fact]
    public async Task Account_focus_mode_tightens_reminder_scheduling_without_widening_quiet_accounts()
    {
        var root = Directory.CreateTempSubdirectory("tapal-native-reminder-account-focus-").FullName;
        try
        {
            var fixture = await CreateFixtureAsync(root);
            await SavePreferencesAsync(
                fixture.Preferences,
                notifyFollowUps: true,
                quietHoursEnabled: false,
                focusMode: "Deep Work");
            await fixture.Accounts.UpdateAsync(
                "active",
                account => account with { FocusNotificationMode = NotificationAccountPolicy.Quiet },
                CancellationToken.None);
            await fixture.Reminders.SaveAsync(
                "focus-message",
                "active",
                "Focus subject",
                "focus@example.com",
                MailReminderKind.FollowUp,
                Now.AddHours(1),
                "Focus note",
                CancellationToken.None);

            var focusHeld = await fixture.Scheduler.ReconcileAsync(CancellationToken.None);

            Assert.Equal(0, focusHeld.ScheduledCount);
            Assert.Equal(1, focusHeld.PolicyHeldCount);
            Assert.Empty(fixture.Platform.ScheduledNotifications);
            Assert.Contains(
                await fixture.Receipts.ListRecentAsync(10, CancellationToken.None),
                receipt => receipt.ReasonCode == NotificationReceiptReasonCode.AccountPolicy);

            await fixture.Accounts.UpdateAsync(
                "active",
                account => account with { FocusNotificationMode = NotificationAccountPolicy.PriorityOnly },
                CancellationToken.None);
            var priorityAllowed = await fixture.Scheduler.ReconcileAsync(CancellationToken.None);

            Assert.Equal(1, priorityAllowed.ScheduledCount);
            Assert.Single(fixture.Platform.ScheduledNotifications);

            await fixture.Accounts.UpdateAsync(
                "active",
                account => account with
                {
                    NotificationMode = NotificationAccountPolicy.Quiet,
                    FocusNotificationMode = NotificationAccountPolicy.UseGlobal
                },
                CancellationToken.None);
            var baseQuiet = await fixture.Scheduler.ReconcileAsync(CancellationToken.None);

            Assert.Equal(0, baseQuiet.ScheduledCount);
            Assert.Empty(fixture.Platform.ScheduledNotifications);
        }
        finally
        {
            DeleteTemporaryRoot(root);
        }
    }

    private static async Task<SchedulerFixture> CreateFixtureAsync(
        string root,
        DateTimeOffset? now = null)
    {
        var platform = new LocalDevelopmentPlatformServices(root);
        var store = new SqliteLocalMailStore(
            new TapalStoreOptions(
                Path.Combine(platform.Paths.DataDirectory, "tapal.db"),
                Path.Combine(platform.Paths.DataDirectory, "blobs"),
                EncryptAtRest: false,
                EnableFullTextSearch: false),
            platform.SecretStore);
        var accounts = new AccountConfigurationStore(platform, store);
        await IntegrationAccountAdmissionHelper.ProvisionImapAccountAsync(
            platform,
            store,
            CreateConfiguredAccountSettings(),
            secretValue: "secret-active",
            existingConfigStore: accounts,
            health: ProductionDefaults.NotConfiguredHealth,
            cancellationToken: CancellationToken.None);
        var reminders = new MailReminderService(platform);
        var preferences = new NotificationPreferenceService(platform);
        var receipts = new NotificationReceiptStore(platform);
        var scheduler = new MailReminderNotificationScheduler(
            platform,
            reminders,
            preferences,
            accounts,
            store,
            new FixedTimeProvider(now ?? Now),
            UtcZone,
            receipts);
        return new SchedulerFixture(platform, store, accounts, reminders, preferences, receipts, scheduler);
    }

    private static ImapSmtpAccountSettings CreateConfiguredAccountSettings() =>
        new(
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
            MaxMessagesPerFolder: 500);

    private static Task<NotificationPreferences> SavePreferencesAsync(
        NotificationPreferenceService service,
        bool notifyFollowUps,
        bool quietHoursEnabled,
        string quietHoursStart = "18:00",
        string quietHoursEnd = "08:00",
        string focusMode = NotificationPreferenceService.DefaultFocusMode) =>
        service.SaveAsync(
            NotificationPreferenceService.DefaultBadgeMode,
            NotificationPreferenceService.DefaultPrivacyMode,
            focusMode,
            quietHoursEnabled,
            quietHoursStart,
            quietHoursEnd,
            notifyPriorityPeople: true,
            notifyFollowUps,
            notifyCleanupSummaries: true,
            notifyTransactions: false,
            notifyNewslettersAndPromotions: false,
            notifyAccountHealth: true,
            notifySendAndDraftFailures: true,
            notifySecurityAlerts: true,
            notifyDailyBrief: false,
            CancellationToken.None);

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

    private sealed record SchedulerFixture(
        LocalDevelopmentPlatformServices Platform,
        SqliteLocalMailStore Store,
        AccountConfigurationStore Accounts,
        MailReminderService Reminders,
        NotificationPreferenceService Preferences,
        NotificationReceiptStore Receipts,
        MailReminderNotificationScheduler Scheduler);

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
