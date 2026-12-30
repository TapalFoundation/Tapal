using Tapal.App.Services;
using Tapal.Core.Domain;
using Tapal.Platform;

namespace Tapal.IntegrationTests;

public sealed class TaskReminderNotificationSchedulerTests
{
    private static readonly DateTimeOffset Now =
        new(2030, 7, 13, 12, 0, 0, TimeSpan.Zero);

    private static readonly TimeZoneInfo UtcZone = TimeZoneInfo.CreateCustomTimeZone(
        "Tapal task reminder UTC",
        TimeSpan.Zero,
        "Tapal task reminder UTC",
        "Tapal task reminder UTC");

    [Fact]
    public async Task Future_task_is_privately_scheduled_replaced_and_cancelled_when_closed()
    {
        var root = Directory.CreateTempSubdirectory("tapal-task-reminder-").FullName;
        try
        {
            var fixture = CreateFixture(root);
            var task = await fixture.Tasks.SaveAsync(
                new LocalTaskDraft(
                    null,
                    "Private acquisition approval",
                    "Private board notes",
                    LocalTaskStatus.Open,
                    Now.AddHours(3),
                    Now.AddHours(2)),
                CancellationToken.None);

            var first = await fixture.Scheduler.ReconcileAsync(CancellationToken.None);
            var second = await fixture.Scheduler.ReconcileAsync(CancellationToken.None);

            Assert.True(first.Reconciled);
            Assert.Equal(1, first.ScheduledCount);
            Assert.Equal(1, second.ScheduledCount);
            var scheduled = Assert.Single(fixture.Platform.ScheduledNotifications);
            Assert.Equal("Tapal has a task reminder", scheduled.Notification.Title);
            Assert.Equal("Open Tapal to review the task.", scheduled.Notification.Body);
            Assert.Equal(NotificationActivationTarget.Tasks, scheduled.Notification.ActivationTarget);
            Assert.StartsWith(TaskReminderNotificationScheduler.IdentifierPrefix, scheduled.Notification.ActionId, StringComparison.Ordinal);
            Assert.DoesNotContain(task.Id, scheduled.Notification.ActionId, StringComparison.Ordinal);
            Assert.DoesNotContain(task.Title, scheduled.Notification.Title, StringComparison.Ordinal);

            var persisted = Assert.Single(await fixture.Tasks.ListAsync(false, CancellationToken.None));
            Assert.NotNull(persisted.NativeReminderScheduledAtUtc);
            Assert.Equal(Now.AddHours(2), persisted.NativeReminderScheduledForUtc);
            var receiptJson = await File.ReadAllTextAsync(
                Path.Combine(fixture.Platform.Paths.ConfigDirectory, "notification-receipts.json"));
            var receipts = await fixture.Receipts.ListRecentAsync(10, CancellationToken.None);
            Assert.Equal(4, receipts.Count);
            Assert.All(receipts, receipt => Assert.Equal("tasks", receipt.Route));
            Assert.Equal(
                [
                    NotificationReceiptStatus.Scheduled,
                    NotificationReceiptStatus.Scheduled,
                    NotificationReceiptStatus.Uncertain,
                    NotificationReceiptStatus.Uncertain
                ],
                receipts.Select(receipt => receipt.Status));
            Assert.Equal(
                2,
                receipts.Where(receipt => receipt.Status == NotificationReceiptStatus.Scheduled)
                    .Select(receipt => receipt.ScheduleGeneration)
                    .Distinct(StringComparer.Ordinal)
                    .Count());
            Assert.Equal(
                receipts.Where(receipt => receipt.Status == NotificationReceiptStatus.Scheduled)
                    .Select(receipt => receipt.ScheduleGeneration)
                    .Order(StringComparer.Ordinal),
                receipts.Where(receipt => receipt.Status == NotificationReceiptStatus.Uncertain)
                    .Select(receipt => receipt.ScheduleGeneration)
                    .Order(StringComparer.Ordinal));
            Assert.DoesNotContain(task.Title, receiptJson, StringComparison.Ordinal);
            Assert.DoesNotContain(task.Notes, receiptJson, StringComparison.Ordinal);

            await fixture.Tasks.SetStatusAsync(task.Id, LocalTaskStatus.Completed, CancellationToken.None);
            var afterComplete = await fixture.Scheduler.ReconcileAsync(CancellationToken.None);
            Assert.Equal(0, afterComplete.ScheduledCount);
            Assert.Empty(fixture.Platform.ScheduledNotifications);
        }
        finally
        {
            DeleteTemporaryRoot(root);
        }
    }

    [Fact]
    public async Task Due_task_delivers_once_and_persists_deduplication_across_restart()
    {
        var root = Directory.CreateTempSubdirectory("tapal-task-reminder-due-").FullName;
        try
        {
            var fixture = CreateFixture(root);
            var task = await fixture.Tasks.SaveAsync(
                new LocalTaskDraft(
                    null,
                    "Private due task",
                    "Never expose these notes",
                    LocalTaskStatus.InProgress,
                    Now,
                    Now.AddMinutes(-5)),
                CancellationToken.None);

            var first = await fixture.Scheduler.DispatchDueAsync(CancellationToken.None);
            var restartedScheduler = new TaskReminderNotificationScheduler(
                fixture.Platform,
                new LocalTaskStore(new LocalDevelopmentPlatformServices(root)),
                fixture.Preferences,
                fixture.Receipts,
                new FixedTimeProvider(Now.AddMinutes(1)),
                UtcZone);
            var second = await restartedScheduler.DispatchDueAsync(CancellationToken.None);

            Assert.Equal(1, first.DeliveredCount);
            Assert.Equal(0, second.DeliveredCount);
            var notification = Assert.Single(fixture.Platform.Notifications);
            Assert.Equal("Tapal has a task reminder", notification.Title);
            Assert.Equal(NotificationActivationTarget.Tasks, notification.ActivationTarget);
            Assert.DoesNotContain(task.Title, notification.Title, StringComparison.Ordinal);
            Assert.DoesNotContain(task.Notes, notification.Body, StringComparison.Ordinal);
            var persisted = await fixture.Tasks.GetAsync(task.Id, CancellationToken.None);
            Assert.NotNull(persisted?.ReminderNotifiedAtUtc);
        }
        finally
        {
            DeleteTemporaryRoot(root);
        }
    }

    [Fact]
    public async Task Permission_denial_holds_future_and_due_tasks_without_consuming_them()
    {
        var root = Directory.CreateTempSubdirectory("tapal-task-reminder-permission-").FullName;
        try
        {
            var fixture = CreateFixture(root);
            fixture.Platform.SetNotificationAuthorizationStatusForTesting(NotificationAuthorizationStatus.Denied);
            var future = await fixture.Tasks.SaveAsync(
                new LocalTaskDraft(
                    null,
                    "Private future task",
                    "Future notes",
                    LocalTaskStatus.Open,
                    Now.AddHours(2),
                    Now.AddHours(1)),
                CancellationToken.None);
            var due = await fixture.Tasks.SaveAsync(
                new LocalTaskDraft(
                    null,
                    "Private due task",
                    "Due notes",
                    LocalTaskStatus.Open,
                    Now,
                    Now.AddMinutes(-1)),
                CancellationToken.None);

            var scheduled = await fixture.Scheduler.ReconcileAsync(CancellationToken.None);
            var delivered = await fixture.Scheduler.DispatchDueAsync(CancellationToken.None);

            Assert.Equal(0, scheduled.ScheduledCount);
            Assert.Equal(1, delivered.HeldCount);
            Assert.Empty(fixture.Platform.ScheduledNotifications);
            Assert.Empty(fixture.Platform.Notifications);
            Assert.Null((await fixture.Tasks.GetAsync(future.Id, CancellationToken.None))?.NativeReminderScheduledAtUtc);
            Assert.Null((await fixture.Tasks.GetAsync(due.Id, CancellationToken.None))?.ReminderNotifiedAtUtc);
            var receipts = await fixture.Receipts.ListRecentAsync(10, CancellationToken.None);
            Assert.Contains(receipts, receipt =>
                receipt.Status == NotificationReceiptStatus.PermissionRequired &&
                receipt.ReasonCode == NotificationReceiptReasonCode.PermissionDenied);

            fixture.Platform.SetNotificationAuthorizationStatusForTesting(NotificationAuthorizationStatus.Authorized);
            var recoveredSchedule = await fixture.Scheduler.ReconcileAsync(CancellationToken.None);
            var recoveredDelivery = await fixture.Scheduler.DispatchDueAsync(CancellationToken.None);
            Assert.Equal(1, recoveredSchedule.ScheduledCount);
            Assert.Equal(1, recoveredDelivery.DeliveredCount);
        }
        finally
        {
            DeleteTemporaryRoot(root);
        }
    }

    [Fact]
    public async Task Explicit_sender_and_subject_privacy_shows_task_title_but_never_notes_or_receipt_content()
    {
        var root = Directory.CreateTempSubdirectory("tapal-task-reminder-specific-").FullName;
        try
        {
            var fixture = CreateFixture(root);
            await SavePreferencesAsync(
                fixture.Preferences,
                notifyFollowUps: true,
                quietHoursEnabled: false,
                privacyMode: "Sender and subject");
            const string privateTitle = "Review confidential transaction";
            const string privateNotes = "Never expose the task notes.";
            await fixture.Tasks.SaveAsync(
                new LocalTaskDraft(
                    null,
                    privateTitle,
                    privateNotes,
                    LocalTaskStatus.Open,
                    Now,
                    Now.AddMinutes(-1)),
                CancellationToken.None);

            var result = await fixture.Scheduler.DispatchDueAsync(CancellationToken.None);

            Assert.Equal(1, result.DeliveredCount);
            var notification = Assert.Single(fixture.Platform.Notifications);
            Assert.Equal(privateTitle, notification.Title);
            Assert.Equal("Open Tapal to review the task.", notification.Body);
            Assert.DoesNotContain(privateNotes, notification.Body, StringComparison.Ordinal);
            var receiptJson = await File.ReadAllTextAsync(
                Path.Combine(fixture.Platform.Paths.ConfigDirectory, "notification-receipts.json"));
            Assert.DoesNotContain(privateTitle, receiptJson, StringComparison.Ordinal);
            Assert.DoesNotContain(privateNotes, receiptJson, StringComparison.Ordinal);
        }
        finally
        {
            DeleteTemporaryRoot(root);
        }
    }

    [Fact]
    public async Task Quiet_hours_defer_future_tasks_and_deletion_removes_pending_requests()
    {
        var root = Directory.CreateTempSubdirectory("tapal-task-reminder-quiet-").FullName;
        try
        {
            var fixture = CreateFixture(root, new DateTimeOffset(2030, 7, 13, 21, 0, 0, TimeSpan.Zero));
            await SavePreferencesAsync(
                fixture.Preferences,
                notifyFollowUps: true,
                quietHoursEnabled: true,
                quietHoursStart: "22:00",
                quietHoursEnd: "07:00");
            var task = await fixture.Tasks.SaveAsync(
                new LocalTaskDraft(
                    null,
                    "Quiet private task",
                    string.Empty,
                    LocalTaskStatus.Open,
                    new DateTimeOffset(2030, 7, 14, 8, 0, 0, TimeSpan.Zero),
                    new DateTimeOffset(2030, 7, 13, 23, 0, 0, TimeSpan.Zero)),
                CancellationToken.None);

            var deferred = await fixture.Scheduler.ReconcileAsync(CancellationToken.None);
            Assert.Equal(1, deferred.ScheduledCount);
            Assert.Equal(
                new DateTimeOffset(2030, 7, 14, 7, 0, 0, TimeSpan.Zero),
                Assert.Single(fixture.Platform.ScheduledNotifications).DeliverAtUtc);

            await fixture.Tasks.DeleteAsync(task.Id, CancellationToken.None);
            var afterDelete = await fixture.Scheduler.ReconcileAsync(CancellationToken.None);
            Assert.Equal(0, afterDelete.ScheduledCount);
            Assert.Empty(fixture.Platform.ScheduledNotifications);
        }
        finally
        {
            DeleteTemporaryRoot(root);
        }
    }

    [Fact]
    public async Task Native_schedule_is_bounded_and_due_native_ownership_survives_restart_reconciliation()
    {
        var root = Directory.CreateTempSubdirectory("tapal-task-reminder-bound-").FullName;
        try
        {
            var fixture = CreateFixture(root);
            for (var index = 0; index < 60; index++)
            {
                await fixture.Tasks.SaveAsync(
                    new LocalTaskDraft(
                        null,
                        $"Private task {index}",
                        string.Empty,
                        LocalTaskStatus.Open,
                        Now.AddMinutes(index + 2),
                        Now.AddMinutes(index + 1)),
                    CancellationToken.None);
            }

            var bounded = await fixture.Scheduler.ReconcileAsync(CancellationToken.None);
            Assert.Equal(TaskReminderNotificationScheduler.MaxScheduledReminders, bounded.ScheduledCount);
            Assert.Equal(12, bounded.CapacityHeldCount);
            Assert.Equal(TaskReminderNotificationScheduler.MaxScheduledReminders, fixture.Platform.ScheduledNotifications.Count);

            var first = (await fixture.Tasks.ListAsync(false, CancellationToken.None))
                .Where(task => task.NativeReminderScheduledForUtc is not null)
                .OrderBy(task => task.NativeReminderScheduledForUtc)
                .First();
            var restarted = new TaskReminderNotificationScheduler(
                fixture.Platform,
                new LocalTaskStore(new LocalDevelopmentPlatformServices(root)),
                fixture.Preferences,
                fixture.Receipts,
                new FixedTimeProvider(first.NativeReminderScheduledForUtc!.Value.AddSeconds(30)),
                UtcZone);
            var afterDue = await restarted.ReconcileAsync(CancellationToken.None);

            Assert.Equal(1, afterDue.NativeOwnedDueCount);
            var retained = await fixture.Tasks.GetAsync(first.Id, CancellationToken.None);
            Assert.NotNull(retained?.NativeReminderScheduledAtUtc);
            Assert.Equal(first.NativeReminderScheduledForUtc, retained?.NativeReminderScheduledForUtc);
        }
        finally
        {
            DeleteTemporaryRoot(root);
        }
    }

    private static SchedulerFixture CreateFixture(string root, DateTimeOffset? now = null)
    {
        var platform = new LocalDevelopmentPlatformServices(root);
        var tasks = new LocalTaskStore(platform);
        var preferences = new NotificationPreferenceService(platform);
        var receipts = new NotificationReceiptStore(platform);
        var scheduler = new TaskReminderNotificationScheduler(
            platform,
            tasks,
            preferences,
            receipts,
            new FixedTimeProvider(now ?? Now),
            UtcZone);
        return new SchedulerFixture(platform, tasks, preferences, receipts, scheduler);
    }

    private static Task<NotificationPreferences> SavePreferencesAsync(
        NotificationPreferenceService service,
        bool notifyFollowUps,
        bool quietHoursEnabled,
        string quietHoursStart = "18:00",
        string quietHoursEnd = "08:00",
        string privacyMode = NotificationPreferenceService.DefaultPrivacyMode) =>
        service.SaveAsync(
            NotificationPreferenceService.DefaultBadgeMode,
            privacyMode,
            NotificationPreferenceService.DefaultFocusMode,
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
        LocalTaskStore Tasks,
        NotificationPreferenceService Preferences,
        NotificationReceiptStore Receipts,
        TaskReminderNotificationScheduler Scheduler);

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
