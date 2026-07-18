using System.Security.Cryptography;
using System.Text;
using Tapal.Core.Contracts;
using Tapal.Platform;

namespace Tapal.App.Services;

public sealed record MailReminderScheduleReconciliation(
    int OpenReminderCount,
    int ScheduledCount,
    int NativeOwnedDueCount,
    int PolicyHeldCount,
    int CapacityHeldCount,
    NotificationAuthorizationStatus AuthorizationStatus,
    bool Reconciled,
    string Detail);

public sealed class MailReminderNotificationScheduler
{
    public const string IdentifierPrefix = "tapal.mail-reminder.";
    public const int MaxScheduledReminders = 48;

    private readonly IPlatformServices platformServices;
    private readonly MailReminderService reminderService;
    private readonly NotificationPreferenceService preferenceService;
    private readonly AccountConfigurationStore accountConfigurationStore;
    private readonly IMailQueryService queryService;
    private readonly NotificationReceiptStore receiptStore;
    private readonly TimeProvider timeProvider;
    private readonly TimeZoneInfo timeZone;
    private readonly SemaphoreSlim reconciliationGate = new(1, 1);

    public MailReminderNotificationScheduler(
        IPlatformServices platformServices,
        MailReminderService reminderService,
        NotificationPreferenceService preferenceService,
        AccountConfigurationStore accountConfigurationStore,
        IMailQueryService queryService,
        TimeProvider? timeProvider = null,
        TimeZoneInfo? timeZone = null,
        NotificationReceiptStore? receiptStore = null)
    {
        this.platformServices = platformServices;
        this.reminderService = reminderService;
        this.preferenceService = preferenceService;
        this.accountConfigurationStore = accountConfigurationStore;
        this.queryService = queryService;
        this.receiptStore = receiptStore ?? new NotificationReceiptStore(platformServices);
        this.timeProvider = timeProvider ?? TimeProvider.System;
        this.timeZone = timeZone ?? TimeZoneInfo.Local;
    }

    public async Task<MailReminderScheduleReconciliation> ReconcileAsync(
        CancellationToken cancellationToken)
    {
        await reconciliationGate.WaitAsync(cancellationToken);
        try
        {
            var nowUtc = timeProvider.GetUtcNow().ToUniversalTime();
            var reminders = await reminderService.ListOpenAsync(cancellationToken);
            var nativeOwnedDueIds = reminders
                .Where(reminder =>
                    reminder.NotifiedAtUtc is null &&
                    reminder.NativeScheduledAtUtc is not null &&
                    reminder.NativeScheduledForUtc <= nowUtc)
                .Select(reminder => reminder.Id)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var cancellation = await platformServices.CancelScheduledNotificationsAsync(
                IdentifierPrefix,
                cancellationToken);
            if (!cancellation.Succeeded)
            {
                return new MailReminderScheduleReconciliation(
                    reminders.Count,
                    ScheduledCount: 0,
                    nativeOwnedDueIds.Count,
                    PolicyHeldCount: 0,
                    CapacityHeldCount: 0,
                    cancellation.AuthorizationStatus,
                    Reconciled: false,
                    "Tapal could not safely reconcile existing macOS reminder requests.");
            }

            var preferences = await preferenceService.LoadAsync(cancellationToken);
            var configuredAccounts = (await accountConfigurationStore.ListAsync(cancellationToken))
                .ToDictionary(account => account.AccountId, StringComparer.OrdinalIgnoreCase);
            var enabledLocalAccountIds = (await queryService.ListAccountsAsync(cancellationToken))
                .Where(account => account.IsEnabled)
                .Select(account => account.Id)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var plans = reminders
                .Where(reminder => reminder.NotifiedAtUtc is null)
                .Where(reminder => !nativeOwnedDueIds.Contains(reminder.Id))
                .Where(reminder => reminder.DueAtUtc > nowUtc)
                .Select(reminder => BuildPlanDecision(
                    reminder,
                    preferences,
                    configuredAccounts,
                    enabledLocalAccountIds))
                .ToArray();
            var eligiblePlans = plans
                .Where(decision => decision.Plan is not null)
                .Select(decision => decision.Plan!)
                .OrderBy(plan => plan.DeliverAtUtc)
                .ThenBy(plan => plan.Reminder.Id, StringComparer.Ordinal)
                .ToArray();
            foreach (var held in plans.Where(decision => decision.Plan is null))
            {
                await RecordReceiptAsync(
                    held.Reminder,
                    NotificationReceiptStatus.Suppressed,
                    held.HeldReason,
                    preferences,
                    cancellation.AuthorizationStatus,
                    nowUtc,
                    cancellationToken);
            }

            var authorizationStatus = await platformServices.GetNotificationAuthorizationStatusAsync(cancellationToken);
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
                    await RecordReceiptAsync(
                        plan.Reminder,
                        NotificationReceiptStatus.PermissionRequired,
                        permissionReason,
                        preferences,
                        authorizationStatus,
                        nowUtc,
                        cancellationToken);
                }

                await reminderService.ReplaceNativeScheduleStateAsync(
                    new Dictionary<string, DateTimeOffset>(StringComparer.OrdinalIgnoreCase),
                    nowUtc,
                    nativeOwnedDueIds,
                    cancellationToken);
                return new MailReminderScheduleReconciliation(
                    reminders.Count,
                    ScheduledCount: 0,
                    nativeOwnedDueIds.Count,
                    PolicyHeldCount: plans.Length - eligiblePlans.Length,
                    CapacityHeldCount: 0,
                    authorizationStatus,
                    Reconciled: true,
                    "Future reminders remain in Tapal until macOS notification permission is available.");
            }
            var scheduledForByReminderId = new Dictionary<string, DateTimeOffset>(StringComparer.OrdinalIgnoreCase);
            foreach (var plan in eligiblePlans.Take(MaxScheduledReminders))
            {
                var result = await platformServices.ScheduleNotificationAsync(
                    new ScheduledNotificationRequest(
                        new NotificationRequest(
                            plan.Title,
                            plan.Body,
                            NotificationIdentifier(plan.Reminder.Id),
                            NotificationActivationTarget.Mail),
                        plan.DeliverAtUtc),
                    cancellationToken);
                if (result.Succeeded)
                {
                    scheduledForByReminderId[plan.Reminder.Id] = plan.DeliverAtUtc;
                }

                await RecordReceiptAsync(
                    plan.Reminder,
                    result.Succeeded
                        ? NotificationReceiptStatus.Scheduled
                        : NotificationReceiptStatus.DeliveryFailed,
                    result.Succeeded
                        ? NotificationReceiptReasonCode.NativeScheduled
                        : NotificationReceiptReasonCode.NativeRejected,
                    preferences,
                    result.AuthorizationStatus,
                    nowUtc,
                    cancellationToken);
            }

            foreach (var held in eligiblePlans.Skip(MaxScheduledReminders))
            {
                await RecordReceiptAsync(
                    held.Reminder,
                    NotificationReceiptStatus.Suppressed,
                    NotificationReceiptReasonCode.CapacityLimit,
                    preferences,
                    authorizationStatus,
                    nowUtc,
                    cancellationToken);
            }

            await reminderService.ReplaceNativeScheduleStateAsync(
                scheduledForByReminderId,
                nowUtc,
                nativeOwnedDueIds,
                cancellationToken);

            var policyHeldCount = plans.Length - eligiblePlans.Length;
            var capacityHeldCount = Math.Max(0, eligiblePlans.Length - MaxScheduledReminders);
            var failedCount = Math.Max(
                0,
                Math.Min(eligiblePlans.Length, MaxScheduledReminders) - scheduledForByReminderId.Count);
            var detail = failedCount > 0
                ? "Some future reminders could not be handed to macOS and remain available in Tapal."
                : scheduledForByReminderId.Count > 0
                    ? "Future reminders are scheduled with macOS and remain manageable in Tapal."
                    : "No future reminders currently qualify for closed-app notification.";
            return new MailReminderScheduleReconciliation(
                reminders.Count,
                scheduledForByReminderId.Count,
                nativeOwnedDueIds.Count,
                Math.Max(0, policyHeldCount),
                capacityHeldCount,
                authorizationStatus,
                Reconciled: true,
                detail);
        }
        finally
        {
            reconciliationGate.Release();
        }
    }

    public static string NotificationIdentifier(string reminderId)
    {
        var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(reminderId)))
            .ToLowerInvariant();
        return IdentifierPrefix + fingerprint;
    }

    private ScheduledPlanDecision BuildPlanDecision(
        MailReminder reminder,
        NotificationPreferences preferences,
        IReadOnlyDictionary<string, StoredImapSmtpAccount> configuredAccounts,
        IReadOnlySet<string> enabledLocalAccountIds)
    {
        if (!AccountAllowsNotification(
                reminder.AccountId,
                preferences.FocusMode,
                configuredAccounts,
                enabledLocalAccountIds))
        {
            return new ScheduledPlanDecision(
                reminder,
                Plan: null,
                NotificationReceiptReasonCode.AccountPolicy);
        }

        var request = new NotificationPolicyRequest(
            NotificationPolicyCategory.FollowUp,
            $"{reminder.Sender}: {reminder.Subject}",
            "Open Tapal to review the message reminder.",
            "Tapal has a mail reminder",
            "Open Tapal to review the message reminder.",
            reminder.Sender);
        var deliverAtUtc = reminder.DueAtUtc.ToUniversalTime();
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
                    reminder,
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
                reminder,
                new ScheduledPlan(reminder, deliverAtUtc, decision.Title, decision.Body),
                NotificationReceiptReasonCode.SavedPolicy)
            : new ScheduledPlanDecision(
                reminder,
                Plan: null,
                NotificationReceiptStore.FromPolicyReason(decision.ReasonCode));
    }

    private Task<bool> RecordReceiptAsync(
        MailReminder reminder,
        NotificationReceiptStatus status,
        NotificationReceiptReasonCode reasonCode,
        NotificationPreferences preferences,
        NotificationAuthorizationStatus authorizationStatus,
        DateTimeOffset occurredAtUtc,
        CancellationToken cancellationToken) =>
        receiptStore.RecordAsync(
            new NotificationReceiptDraft(
                $"mail-reminder:{reminder.Id}",
                NotificationPolicyCategory.FollowUp,
                status,
                reasonCode,
                preferences.PrivacyMode,
                "mail",
                authorizationStatus,
                IsUserInitiated: false,
                occurredAtUtc),
            cancellationToken);

    private static bool AccountAllowsNotification(
        string accountId,
        string focusMode,
        IReadOnlyDictionary<string, StoredImapSmtpAccount> configuredAccounts,
        IReadOnlySet<string> enabledLocalAccountIds)
    {
        if (configuredAccounts.TryGetValue(accountId, out var configured))
        {
            return (configured.SyncPolicy?.IsEnabled ?? true) &&
                   NotificationAccountPolicy.Allows(
                       configured.NotificationMode,
                       focusMode,
                       configured.FocusNotificationMode,
                       NotificationPolicyCategory.FollowUp);
        }

        return enabledLocalAccountIds.Contains(accountId);
    }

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

    private sealed record ScheduledPlan(
        MailReminder Reminder,
        DateTimeOffset DeliverAtUtc,
        string Title,
        string Body);

    private sealed record ScheduledPlanDecision(
        MailReminder Reminder,
        ScheduledPlan? Plan,
        NotificationReceiptReasonCode HeldReason);
}
