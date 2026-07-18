using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Platform;

namespace Tapal.App.Services;

public sealed record TaskReminderScheduleReconciliation(
    int OpenReminderCount,
    int ScheduledCount,
    int NativeOwnedDueCount,
    int PolicyHeldCount,
    int CapacityHeldCount,
    int ReceiptFailureCount,
    NotificationAuthorizationStatus AuthorizationStatus,
    bool Reconciled,
    string Detail);

public sealed record TaskReminderDispatchResult(
    int DueCount,
    int NativeOwnedDueCount,
    int DeliveredCount,
    int HeldCount,
    int ReceiptFailureCount,
    NotificationAuthorizationStatus AuthorizationStatus,
    string Detail);

public sealed class TaskReminderNotificationScheduler
{
    public const string IdentifierPrefix = "tapal.task-reminder.";
    public const int MaxScheduledReminders = 48;
    public const int MaxForegroundReminderBatch = 500;

    private readonly IPlatformServices platformServices;
    private readonly ILocalTaskStore taskStore;
    private readonly NotificationPreferenceService preferenceService;
    private readonly NotificationReceiptStore receiptStore;
    private readonly TimeProvider timeProvider;
    private readonly TimeZoneInfo timeZone;
    private readonly SemaphoreSlim operationGate = new(1, 1);

    public TaskReminderNotificationScheduler(
        IPlatformServices platformServices,
        ILocalTaskStore taskStore,
        NotificationPreferenceService preferenceService,
        NotificationReceiptStore receiptStore,
        TimeProvider? timeProvider = null,
        TimeZoneInfo? timeZone = null)
    {
        this.platformServices = platformServices;
        this.taskStore = taskStore;
        this.preferenceService = preferenceService;
        this.receiptStore = receiptStore;
        this.timeProvider = timeProvider ?? TimeProvider.System;
        this.timeZone = timeZone ?? TimeZoneInfo.Local;
    }

    public async Task<TaskReminderScheduleReconciliation> ReconcileAsync(
        CancellationToken cancellationToken)
    {
        await operationGate.WaitAsync(cancellationToken);
        try
        {
            var nowUtc = timeProvider.GetUtcNow().ToUniversalTime();
            var pending = await taskStore.SearchAsync(
                new LocalTaskQuery(PendingRemindersOnly: true),
                new PageRequest(0, 1),
                cancellationToken);
            var nativeOwnedDue = await taskStore.SearchAsync(
                new LocalTaskQuery(
                    PendingRemindersOnly: true,
                    ReminderAtOrBeforeUtc: nowUtc,
                    NativeSchedule: LocalTaskNativeScheduleFilter.Scheduled),
                new PageRequest(0, MaxScheduledReminders),
                cancellationToken);
            var nativeOwnedDueIds = nativeOwnedDue.Items
                .Select(task => task.Id)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var futureReminders = await taskStore.SearchAsync(
                new LocalTaskQuery(
                    PendingRemindersOnly: true,
                    ReminderAfterUtc: nowUtc),
                new PageRequest(0, MaxScheduledReminders + 1),
                cancellationToken);

            var cancellation = await platformServices.CancelScheduledNotificationsAsync(
                IdentifierPrefix,
                cancellationToken);
            if (!cancellation.Succeeded)
            {
                return new TaskReminderScheduleReconciliation(
                    SaturatingCount(pending.Total),
                    ScheduledCount: 0,
                    nativeOwnedDueIds.Count,
                    PolicyHeldCount: 0,
                    CapacityHeldCount: 0,
                    ReceiptFailureCount: 0,
                    cancellation.AuthorizationStatus,
                    Reconciled: false,
                    "Tapal could not safely reconcile existing macOS task reminder requests.");
            }

            var preferences = await preferenceService.LoadAsync(cancellationToken);
            var decisions = futureReminders.Items
                .Select(task => BuildPlanDecision(task, preferences))
                .ToArray();
            var eligiblePlans = decisions
                .Where(decision => decision.Plan is not null)
                .Select(decision => decision.Plan!)
                .OrderBy(plan => plan.DeliverAtUtc)
                .ThenBy(plan => plan.Task.Id, StringComparer.Ordinal)
                .ToArray();
            var receiptFailures = 0;
            foreach (var held in decisions.Where(decision => decision.Plan is null))
            {
                if (!await RecordReceiptAsync(
                        held.Task,
                        NotificationReceiptStatus.Suppressed,
                        held.HeldReason,
                        preferences,
                        cancellation.AuthorizationStatus,
                        nowUtc,
                        cancellationToken))
                {
                    receiptFailures++;
                }
            }

            var authorizationStatus =
                await platformServices.GetNotificationAuthorizationStatusAsync(cancellationToken);
            if (!IsAuthorized(authorizationStatus))
            {
                var permissionReason = authorizationStatus switch
                {
                    NotificationAuthorizationStatus.Denied => NotificationReceiptReasonCode.PermissionDenied,
                    NotificationAuthorizationStatus.NotDetermined => NotificationReceiptReasonCode.PermissionNotDetermined,
                    _ => NotificationReceiptReasonCode.PlatformUnavailable
                };
                foreach (var plan in eligiblePlans)
                {
                    if (!await RecordReceiptAsync(
                            plan.Task,
                            NotificationReceiptStatus.PermissionRequired,
                            permissionReason,
                            preferences,
                            authorizationStatus,
                            nowUtc,
                            cancellationToken))
                    {
                        receiptFailures++;
                    }
                }

                await taskStore.ReplaceNativeReminderScheduleStateAsync(
                    new Dictionary<string, DateTimeOffset>(StringComparer.OrdinalIgnoreCase),
                    nowUtc,
                    nativeOwnedDueIds,
                    cancellationToken);
                return new TaskReminderScheduleReconciliation(
                    SaturatingCount(pending.Total),
                    ScheduledCount: 0,
                    nativeOwnedDueIds.Count,
                    PolicyHeldCount: eligiblePlans.Length == 0
                        ? SaturatingCount(futureReminders.Total)
                        : decisions.Length - eligiblePlans.Length,
                    CapacityHeldCount: 0,
                    receiptFailures,
                    authorizationStatus,
                    Reconciled: true,
                    "Future task reminders remain in Tapal until macOS notification permission is available.");
            }

            var scheduledForByTaskId = new Dictionary<string, DateTimeOffset>(StringComparer.OrdinalIgnoreCase);
            foreach (var plan in eligiblePlans.Take(MaxScheduledReminders))
            {
                var result = await platformServices.ScheduleNotificationAsync(
                    new ScheduledNotificationRequest(
                        new NotificationRequest(
                            plan.Title,
                            plan.Body,
                            NotificationIdentifier(plan.Task.Id),
                            NotificationActivationTarget.Tasks),
                        plan.DeliverAtUtc),
                    cancellationToken);
                if (result.Succeeded)
                {
                    scheduledForByTaskId[plan.Task.Id] = plan.DeliverAtUtc;
                }

                if (!await RecordReceiptAsync(
                        plan.Task,
                        result.Succeeded
                            ? NotificationReceiptStatus.Scheduled
                            : NotificationReceiptStatus.DeliveryFailed,
                        result.Succeeded
                            ? NotificationReceiptReasonCode.NativeScheduled
                            : NotificationReceiptReasonCode.NativeRejected,
                        preferences,
                        result.AuthorizationStatus,
                        nowUtc,
                        cancellationToken))
                {
                    receiptFailures++;
                }
            }

            foreach (var held in eligiblePlans.Skip(MaxScheduledReminders))
            {
                if (!await RecordReceiptAsync(
                        held.Task,
                        NotificationReceiptStatus.Suppressed,
                        NotificationReceiptReasonCode.CapacityLimit,
                        preferences,
                        authorizationStatus,
                        nowUtc,
                        cancellationToken))
                {
                    receiptFailures++;
                }
            }

            await taskStore.ReplaceNativeReminderScheduleStateAsync(
                scheduledForByTaskId,
                nowUtc,
                nativeOwnedDueIds,
                cancellationToken);

            var policyHeldCount = eligiblePlans.Length == 0
                ? SaturatingCount(futureReminders.Total)
                : decisions.Length - eligiblePlans.Length;
            var capacityHeldCount = eligiblePlans.Length > 0
                ? SaturatingCount(Math.Max(0L, futureReminders.Total - MaxScheduledReminders))
                : 0;
            var failedCount = Math.Max(
                0,
                Math.Min(eligiblePlans.Length, MaxScheduledReminders) - scheduledForByTaskId.Count);
            var detail = failedCount > 0
                ? "Some future task reminders could not be handed to macOS and remain available in Tapal."
                : scheduledForByTaskId.Count > 0
                    ? "Future task reminders are scheduled with macOS and remain manageable in Tapal."
                    : "No future task reminders currently qualify for closed-app notification.";
            return new TaskReminderScheduleReconciliation(
                SaturatingCount(pending.Total),
                scheduledForByTaskId.Count,
                nativeOwnedDueIds.Count,
                Math.Max(0, policyHeldCount),
                capacityHeldCount,
                receiptFailures,
                authorizationStatus,
                Reconciled: true,
                detail);
        }
        finally
        {
            operationGate.Release();
        }
    }

    public async Task<TaskReminderDispatchResult> DispatchDueAsync(
        CancellationToken cancellationToken)
    {
        await operationGate.WaitAsync(cancellationToken);
        try
        {
            var nowUtc = timeProvider.GetUtcNow().ToUniversalTime();
            var nativeOwnedDue = await taskStore.SearchAsync(
                new LocalTaskQuery(
                    PendingRemindersOnly: true,
                    ReminderAtOrBeforeUtc: nowUtc,
                    NativeSchedule: LocalTaskNativeScheduleFilter.Scheduled),
                new PageRequest(0, 1),
                cancellationToken);
            var nativeOwnedDueCount = SaturatingCount(nativeOwnedDue.Total);
            var duePage = await taskStore.SearchAsync(
                new LocalTaskQuery(
                    PendingRemindersOnly: true,
                    ReminderAtOrBeforeUtc: nowUtc,
                    NativeSchedule: LocalTaskNativeScheduleFilter.Unscheduled),
                new PageRequest(0, MaxForegroundReminderBatch),
                cancellationToken);
            var dueTasks = duePage.Items.ToArray();
            var authorizationStatus =
                await platformServices.GetNotificationAuthorizationStatusAsync(cancellationToken);
            if (dueTasks.Length == 0)
            {
                var future = await taskStore.SearchAsync(
                    new LocalTaskQuery(
                        PendingRemindersOnly: true,
                        ReminderAfterUtc: nowUtc),
                    new PageRequest(0, 1),
                    cancellationToken);
                var futureCount = SaturatingCount(future.Total);
                var detail = nativeOwnedDueCount > 0
                    ? CountPhrase(nativeOwnedDueCount, "due task reminder is", "due task reminders are") +
                      " already handed to macOS for closed-app notification."
                    : futureCount > 0
                        ? CountPhrase(futureCount, "future task reminder is", "future task reminders are") +
                          " scheduled with macOS."
                        : "No due task reminders are waiting for notification.";
                return new TaskReminderDispatchResult(
                    DueCount: 0,
                    nativeOwnedDueCount,
                    DeliveredCount: 0,
                    HeldCount: 0,
                    ReceiptFailureCount: 0,
                    authorizationStatus,
                    detail);
            }

            var preferences = await preferenceService.LoadAsync(cancellationToken);
            var firstTask = dueTasks[0];
            var privateTitle = dueTasks.Length == 1
                ? "Tapal has a task reminder"
                : $"Tapal has {dueTasks.Length.ToString(CultureInfo.InvariantCulture)} task reminders";
            var privateBody = dueTasks.Length == 1
                ? "Open Tapal to review the task."
                : "Open Tapal to review the due tasks.";
            var decision = NotificationPolicyEvaluator.Evaluate(
                new NotificationPolicyRequest(
                    NotificationPolicyCategory.TaskReminder,
                    dueTasks.Length == 1 ? firstTask.Title : privateTitle,
                    privateBody,
                    privateTitle,
                    privateBody),
                preferences,
                nowUtc,
                timeZone);
            var receiptFailures = 0;
            if (!decision.ShouldDeliver)
            {
                foreach (var task in dueTasks)
                {
                    if (!await RecordReceiptAsync(
                            task,
                            NotificationReceiptStatus.Suppressed,
                            NotificationReceiptStore.FromPolicyReason(decision.ReasonCode),
                            preferences,
                            authorizationStatus,
                            nowUtc,
                            cancellationToken))
                    {
                        receiptFailures++;
                    }
                }

                return new TaskReminderDispatchResult(
                    SaturatingCount(duePage.Total),
                    nativeOwnedDueCount,
                    DeliveredCount: 0,
                    HeldCount: dueTasks.Length,
                    receiptFailures,
                    authorizationStatus,
                    $"Held {CountPhrase(dueTasks.Length, "due task reminder", "due task reminders")}. " +
                    $"{decision.Reason} Tapal will check again while open.");
            }

            if (!IsAuthorized(authorizationStatus))
            {
                var permissionReason = authorizationStatus switch
                {
                    NotificationAuthorizationStatus.Denied => NotificationReceiptReasonCode.PermissionDenied,
                    NotificationAuthorizationStatus.NotDetermined => NotificationReceiptReasonCode.PermissionNotDetermined,
                    _ => NotificationReceiptReasonCode.PlatformUnavailable
                };
                foreach (var task in dueTasks)
                {
                    if (!await RecordReceiptAsync(
                            task,
                            NotificationReceiptStatus.PermissionRequired,
                            permissionReason,
                            preferences,
                            authorizationStatus,
                            nowUtc,
                            cancellationToken))
                    {
                        receiptFailures++;
                    }
                }

                return new TaskReminderDispatchResult(
                    SaturatingCount(duePage.Total),
                    nativeOwnedDueCount,
                    DeliveredCount: 0,
                    HeldCount: dueTasks.Length,
                    receiptFailures,
                    authorizationStatus,
                    $"Held {CountPhrase(dueTasks.Length, "due task reminder", "due task reminders")}. " +
                    "macOS notification permission is unavailable.");
            }

            var delivery = await platformServices.ShowNotificationAsync(
                new NotificationRequest(
                    decision.Title,
                    decision.Body,
                    "task-reminders-due",
                    NotificationActivationTarget.Tasks),
                cancellationToken);
            if (delivery.Succeeded)
            {
                await taskStore.MarkRemindersNotifiedAsync(
                    dueTasks.Select(task => task.Id).ToArray(),
                    nowUtc,
                    cancellationToken);
            }

            foreach (var task in dueTasks)
            {
                if (!await RecordReceiptAsync(
                        task,
                        delivery.Succeeded
                            ? NotificationReceiptStatus.Delivered
                            : NotificationReceiptStatus.DeliveryFailed,
                        delivery.Succeeded
                            ? NotificationReceiptStore.FromPolicyReason(decision.ReasonCode)
                            : NotificationReceiptReasonCode.NativeRejected,
                        preferences,
                        delivery.AuthorizationStatus,
                        nowUtc,
                        cancellationToken))
                {
                    receiptFailures++;
                }
            }

            return new TaskReminderDispatchResult(
                    SaturatingCount(duePage.Total),
                nativeOwnedDueCount,
                delivery.Succeeded ? dueTasks.Length : 0,
                delivery.Succeeded ? 0 : dueTasks.Length,
                receiptFailures,
                delivery.AuthorizationStatus,
                delivery.Succeeded
                    ? "Automatically sent one local notification for " +
                      CountPhrase(dueTasks.Length, "due task reminder", "due task reminders") +
                      " using the saved privacy setting while Tapal was open."
                    : $"Held {CountPhrase(dueTasks.Length, "due task reminder", "due task reminders")}. " +
                      $"{delivery.Detail} Tapal will check again while open.");
        }
        finally
        {
            operationGate.Release();
        }
    }

    public static string NotificationIdentifier(string taskId)
    {
        var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(taskId)))
            .ToLowerInvariant();
        return IdentifierPrefix + fingerprint;
    }

    private ScheduledPlanDecision BuildPlanDecision(
        LocalTaskItem task,
        NotificationPreferences preferences)
    {
        var request = new NotificationPolicyRequest(
            NotificationPolicyCategory.TaskReminder,
            task.Title,
            "Open Tapal to review the task.",
            "Tapal has a task reminder",
            "Open Tapal to review the task.");
        var deliverAtUtc = task.ReminderAtUtc!.Value.ToUniversalTime();
        var decision = NotificationPolicyEvaluator.Evaluate(
            request,
            preferences,
            deliverAtUtc,
            timeZone);
        if (!decision.ShouldDeliver && decision.IsHeldByQuietHours)
        {
            var quietHoursEnd = FindQuietHoursEndUtc(preferences, deliverAtUtc, timeZone);
            if (quietHoursEnd is null)
            {
                return new ScheduledPlanDecision(
                    task,
                    Plan: null,
                    NotificationReceiptReasonCode.QuietHours);
            }

            deliverAtUtc = quietHoursEnd.Value;
            decision = NotificationPolicyEvaluator.Evaluate(
                request,
                preferences,
                deliverAtUtc,
                timeZone);
        }

        return decision.ShouldDeliver
            ? new ScheduledPlanDecision(
                task,
                new ScheduledPlan(task, deliverAtUtc, decision.Title, decision.Body),
                NotificationReceiptReasonCode.SavedPolicy)
            : new ScheduledPlanDecision(
                task,
                Plan: null,
                NotificationReceiptStore.FromPolicyReason(decision.ReasonCode));
    }

    private Task<bool> RecordReceiptAsync(
        LocalTaskItem task,
        NotificationReceiptStatus status,
        NotificationReceiptReasonCode reasonCode,
        NotificationPreferences preferences,
        NotificationAuthorizationStatus authorizationStatus,
        DateTimeOffset occurredAtUtc,
        CancellationToken cancellationToken) =>
        receiptStore.RecordAsync(
            new NotificationReceiptDraft(
                $"task-reminder:{task.Id}",
                NotificationPolicyCategory.TaskReminder,
                status,
                reasonCode,
                preferences.PrivacyMode,
                "tasks",
                authorizationStatus,
                IsUserInitiated: false,
                occurredAtUtc),
            cancellationToken);

    private static DateTimeOffset? FindQuietHoursEndUtc(
        NotificationPreferences preferences,
        DateTimeOffset dueAtUtc,
        TimeZoneInfo timeZone)
    {
        if (!preferences.QuietHoursEnabled ||
            !TimeOnly.TryParse(preferences.QuietHoursStart, out var start) ||
            !TimeOnly.TryParse(preferences.QuietHoursEnd, out var end) ||
            start == end)
        {
            return null;
        }

        var localDue = TimeZoneInfo.ConvertTime(dueAtUtc, timeZone);
        var localDate = DateOnly.FromDateTime(localDue.DateTime);
        var localTime = TimeOnly.FromDateTime(localDue.DateTime);
        DateOnly endDate;
        if (start < end)
        {
            if (localTime < start || localTime >= end)
            {
                return null;
            }

            endDate = localDate;
        }
        else if (localTime >= start)
        {
            endDate = localDate.AddDays(1);
        }
        else if (localTime < end)
        {
            endDate = localDate;
        }
        else
        {
            return null;
        }

        var localEnd = endDate.ToDateTime(end, DateTimeKind.Unspecified);
        while (timeZone.IsInvalidTime(localEnd))
        {
            localEnd = localEnd.AddMinutes(1);
        }

        return new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(localEnd, timeZone), TimeSpan.Zero);
    }

    private static bool IsAuthorized(NotificationAuthorizationStatus status) =>
        status is
            NotificationAuthorizationStatus.Authorized or
            NotificationAuthorizationStatus.Provisional or
            NotificationAuthorizationStatus.Ephemeral;

    private static string CountPhrase(int value, string singular, string plural) =>
        $"{value.ToString(CultureInfo.InvariantCulture)} {(value == 1 ? singular : plural)}";

    private static int SaturatingCount(long value) =>
        value >= int.MaxValue ? int.MaxValue : Math.Max(0, (int)value);

    private sealed record ScheduledPlan(
        LocalTaskItem Task,
        DateTimeOffset DeliverAtUtc,
        string Title,
        string Body);

    private sealed record ScheduledPlanDecision(
        LocalTaskItem Task,
        ScheduledPlan? Plan,
        NotificationReceiptReasonCode HeldReason);
}
