using System.Security.Cryptography;
using System.Text;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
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
    string Detail,
    int NativeHandoffFailureCount = 0);

public sealed partial class MailReminderNotificationScheduler
{
    public const string IdentifierPrefix = "tapal.mail-reminder.";
    public const int MaxScheduledReminders = 48;

    private readonly IPlatformServices platformServices;
    private readonly MailReminderService reminderService;
    private readonly NotificationPreferenceService preferenceService;
    private readonly AccountConfigurationStore accountConfigurationStore;
    private readonly IMailQueryService queryService;
    private readonly NotificationReceiptStore receiptStore;
    private readonly TapalApplicationExtent? replyWatchExtent;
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
        NotificationReceiptStore? receiptStore = null,
        TapalApplicationExtent? replyWatchExtent = null)
    {
        this.platformServices = platformServices;
        this.reminderService = reminderService;
        this.preferenceService = preferenceService;
        this.accountConfigurationStore = accountConfigurationStore;
        this.queryService = queryService;
        this.receiptStore = receiptStore ?? new NotificationReceiptStore(platformServices);
        this.replyWatchExtent = replyWatchExtent;
        this.timeProvider = timeProvider ?? TimeProvider.System;
        this.timeZone = timeZone ?? TimeZoneInfo.Local;
    }

    public async Task<MailReminderScheduleReconciliation> ReconcileAsync(
        CancellationToken cancellationToken)
    {
        await reconciliationGate.WaitAsync(cancellationToken);
        try
        {
            await using var processLease = await ReminderSchedulerProcessLease.AcquireAsync(
                platformServices.Paths.ConfigDirectory, ReminderScheduleRoute.Mail, cancellationToken);
            var nowUtc = timeProvider.GetUtcNow().ToUniversalTime();
            var reminders = await reminderService.ListOpenAsync(cancellationToken);
            // Legacy documents can contain two open rows with the same text ID.
            // Even if their versions make distinct native identifiers, the
            // schedule-state handoff is keyed only by reminder ID. Preserve all
            // existing native requests and rows until ownership is reviewed.
            var reminderIds = new HashSet<string>(StringComparer.Ordinal);
            if (reminders.Any(reminder =>
                    string.IsNullOrWhiteSpace(reminder.Id) || !reminderIds.Add(reminder.Id)))
                return new MailReminderScheduleReconciliation(
                    reminders.Count, 0, 0, 0, 0,
                    NotificationAuthorizationStatus.Unavailable, false,
                    "Mail reminders contain invalid or duplicate identities; Tapal retained device schedules and held reconciliation for review.");
            var observedSnapshots = reminders.Select(MailReminderSnapshot.Capture).ToArray();
            var nativeOwnedDueIds = reminders
                .Where(reminder =>
                    reminder.NotifiedAtUtc is null &&
                    reminder.NativeScheduledAtUtc is not null &&
                    reminder.NativeScheduledForUtc <= nowUtc)
                .Select(reminder => reminder.Id)
                .ToHashSet(StringComparer.Ordinal);

            var receipts = await receiptStore.ListRecentAsync(
                NotificationReceiptStore.MaxReceipts, cancellationToken);
            var legacyUnknownOwner = receipts.FirstOrDefault(receipt =>
                    receipt.Status == NotificationReceiptStatus.Uncertain &&
                    receipt.ReasonCode == NotificationReceiptReasonCode.NativeUncertain &&
                    receipt.Category == NotificationPolicyCategory.FollowUp &&
                    string.Equals(receipt.Route, "mail", StringComparison.Ordinal) &&
                    string.IsNullOrWhiteSpace(receipt.ScheduleIdentifier));
            if (legacyUnknownOwner is not null)
                return new MailReminderScheduleReconciliation(
                    reminders.Count, 0, nativeOwnedDueIds.Count, 0, 0,
                    legacyUnknownOwner.AuthorizationStatus, false,
                    "An earlier device reminder has no recoverable native identifier; Tapal is retaining its schedule until ownership can be reviewed.");

            // A wall-clock rollback can make a newly admitted attempt older
            // than prior receipts. Settle only the same identifier/generation;
            // inspect every other uncertain attempt before prefix cancellation.
            var settledReceiptAttempts = receipts
                .Where(receipt =>
                    (receipt.Status is NotificationReceiptStatus.Scheduled or
                        NotificationReceiptStatus.DeliveryFailed) &&
                    receipt.Category == NotificationPolicyCategory.FollowUp &&
                    string.Equals(receipt.Route, "mail", StringComparison.Ordinal) &&
                    receipt.ScheduleIdentifier is not null &&
                    receipt.ScheduleGeneration is not null)
                .Select(receipt => (receipt.ScheduleIdentifier!, receipt.ScheduleGeneration!))
                .ToHashSet();
            var uncertainReceipts = receipts
                .Where(receipt =>
                    receipt.Status == NotificationReceiptStatus.Uncertain &&
                    receipt.ReasonCode == NotificationReceiptReasonCode.NativeUncertain &&
                    receipt.Category == NotificationPolicyCategory.FollowUp &&
                    string.Equals(receipt.Route, "mail", StringComparison.Ordinal) &&
                    receipt.ScheduleIdentifier?.StartsWith(
                        IdentifierPrefix, StringComparison.Ordinal) == true &&
                    (receipt.ScheduleGeneration is null ||
                     !settledReceiptAttempts.Contains((receipt.ScheduleIdentifier!, receipt.ScheduleGeneration))));
            var remindersByNotificationId = reminders
                .Where(reminder => reminder.NotifiedAtUtc is null)
                .ToDictionary(NotificationIdentifier, StringComparer.Ordinal);
            foreach (var receipt in uncertainReceipts)
            {
                if (!remindersByNotificationId.TryGetValue(
                        receipt.ScheduleIdentifier!, out var reminder)) continue;
                // Pre-v3 receipts carry only an ID-derived native identifier.
                // A later pre-v3 edit can reuse that ID, so even a bound
                // Completed result cannot identify the current reminder.
                if (string.IsNullOrWhiteSpace(reminder.Version))
                    return new MailReminderScheduleReconciliation(
                        reminders.Count, 0, nativeOwnedDueIds.Count, 0, 0,
                        receipt.AuthorizationStatus, false,
                        "An earlier device reminder generation cannot be matched to this reminder; Tapal is retaining it for recovery.");
                var status = await platformServices.ProbeScheduledNotificationAsync(
                    receipt.ScheduleIdentifier!, receipt.ScheduleGeneration, cancellationToken);
                var boundToReceipt = IsBoundProbe(
                    status, receipt.ScheduleIdentifier!, receipt.ScheduleGeneration);
                // A Completed probe can belong to an older generation while
                // another due generation is still active. Only a bound inactive
                // attempt or a future active attempt can pass to cancellation.
                if (!boundToReceipt ||
                    (status.Outcome != NotificationScheduleOutcome.Rejected &&
                     !(status.Outcome == NotificationScheduleOutcome.Accepted &&
                       reminder.DueAtUtc > nowUtc)))
                    return new MailReminderScheduleReconciliation(
                        reminders.Count, 0, nativeOwnedDueIds.Count, 0, 0,
                        receipt.AuthorizationStatus, false,
                        "A previously uncertain device reminder remains unresolved; Tapal will retry reconciliation.");
            }

            // Local schedule state has no persisted attempt generation. An old
            // receipt might probe Completed while a newer due attempt remains
            // active, so prefix cancellation and automatic retirement must wait
            // for a durable generation-bound recovery protocol.
            if (nativeOwnedDueIds.Count > 0)
            {
                var dueAuthorization = await platformServices.GetNotificationAuthorizationStatusAsync(
                    cancellationToken);
                return new MailReminderScheduleReconciliation(
                    reminders.Count, 0, nativeOwnedDueIds.Count, 0, 0,
                    dueAuthorization, false,
                    "A due device reminder may still be active; Tapal retained it and held prefix cancellation for review.");
            }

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
                    "Tapal could not safely reconcile existing device reminder requests.");
            }

            var preferences = await preferenceService.LoadAsync(cancellationToken);
            var configuredAccounts = (await accountConfigurationStore.ListAsync(cancellationToken))
                .ToDictionary(account => account.AccountId, StringComparer.Ordinal);
            var enabledLocalAccountIds = (await queryService.ListAccountsAsync(cancellationToken))
                .Where(account => account.IsEnabled)
                .Select(account => account.Id)
                .ToHashSet(StringComparer.Ordinal);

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
                if (!await RecordReceiptAsync(
                        held.Reminder,
                        NotificationReceiptStatus.Suppressed,
                        held.HeldReason,
                        preferences,
                        cancellation.AuthorizationStatus,
                        nowUtc,
                        cancellationToken))
                    return ReceiptUnavailable(reminders.Count, 0, nativeOwnedDueIds.Count,
                        plans.Length - eligiblePlans.Length, 0, cancellation.AuthorizationStatus);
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
                    if (!await RecordReceiptAsync(
                            plan.Reminder,
                            NotificationReceiptStatus.PermissionRequired,
                            permissionReason,
                            preferences,
                            authorizationStatus,
                            nowUtc,
                            cancellationToken))
                        return ReceiptUnavailable(reminders.Count, 0, nativeOwnedDueIds.Count,
                            plans.Length - eligiblePlans.Length, 0, authorizationStatus);
                }

                await reminderService.ReplaceNativeScheduleStateAsync(
                    new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal),
                    nowUtc,
                    nativeOwnedDueIds,
                    cancellationToken,
                    observedSnapshots);
                return new MailReminderScheduleReconciliation(
                    reminders.Count,
                    ScheduledCount: 0,
                    nativeOwnedDueIds.Count,
                    PolicyHeldCount: plans.Length - eligiblePlans.Length,
                    CapacityHeldCount: 0,
                    authorizationStatus,
                    Reconciled: true,
                    "Future reminders remain in Tapal until device notification permission is available.");
            }
            var scheduledForByReminderId = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
            var settledAttempts = new List<(MailReminder Reminder, NotificationDeliveryResult Result,
                DateTimeOffset SettledAtUtc, string AttemptId)>();
            // Capacity receipts can be numerous. Record them before native handoff
            // so they cannot evict this pass's uncertain attempt markers.
            foreach (var held in eligiblePlans.Skip(MaxScheduledReminders))
            {
                if (!await RecordReceiptAsync(
                        held.Reminder,
                        NotificationReceiptStatus.Suppressed,
                        NotificationReceiptReasonCode.CapacityLimit,
                        preferences,
                        authorizationStatus,
                        nowUtc,
                        cancellationToken))
                    return ReceiptUnavailable(reminders.Count, 0,
                        nativeOwnedDueIds.Count, plans.Length - eligiblePlans.Length,
                        eligiblePlans.Length - MaxScheduledReminders, authorizationStatus);
            }

            foreach (var plan in eligiblePlans.Take(MaxScheduledReminders))
            {
                var identifier = NotificationIdentifier(plan.Reminder);
                var attemptId = Guid.NewGuid().ToString("N");
                var attemptedAtUtc = timeProvider.GetUtcNow().ToUniversalTime();
                // A retained uncertain marker must precede the native handoff.
                // If the process stops after OS acceptance but before its result
                // receipt, the next run cannot cancel a possibly owned request.
                if (!await RecordReceiptAsync(
                        plan.Reminder,
                        NotificationReceiptStatus.Uncertain,
                        NotificationReceiptReasonCode.NativeUncertain,
                        preferences,
                        authorizationStatus,
                        attemptedAtUtc,
                        cancellationToken,
                        attemptId) ||
                    !await HasRetainedPreflightAsync(identifier, attemptId, cancellationToken))
                    return ReceiptUnavailable(reminders.Count, scheduledForByReminderId.Count,
                        nativeOwnedDueIds.Count, plans.Length - eligiblePlans.Length, 0,
                        authorizationStatus);
                var result = await platformServices.ScheduleNotificationAsync(
                    new ScheduledNotificationRequest(
                        new NotificationRequest(
                            plan.Title,
                            plan.Body,
                            identifier,
                            NotificationActivationTarget.Mail,
                            NotificationPreferenceService.EffectiveSound(
                                preferences,
                                configuredAccounts.GetValueOrDefault(plan.Reminder.AccountId))),
                        plan.DeliverAtUtc,
                        attemptId),
                    cancellationToken);
                // Only the persisted caller attempt can identify the OS request.
                // A missing, mismatched or uncertain native result must be probed
                // against that attempt; another generation cannot settle it.
                if (!string.Equals(result.ScheduleGeneration, attemptId, StringComparison.Ordinal) ||
                    result.ScheduleOutcome is not (NotificationScheduleOutcome.Accepted or
                        NotificationScheduleOutcome.Rejected) ||
                    result.Succeeded != (result.ScheduleOutcome == NotificationScheduleOutcome.Accepted))
                {
                    var status = await platformServices.ProbeScheduledNotificationAsync(
                        identifier, attemptId, cancellationToken);
                    if (IsBoundProbe(status, identifier, attemptId) &&
                        status.Outcome == NotificationScheduleOutcome.Accepted)
                        result = NotificationDeliveryResult.Scheduled(
                            result.AuthorizationStatus, attemptId);
                    else if (IsBoundProbe(status, identifier, attemptId) &&
                             status.Outcome == NotificationScheduleOutcome.Rejected)
                        result = NotificationDeliveryResult.NotDelivered(
                            result.AuthorizationStatus,
                            "The device confirmed this reminder attempt is inactive.") with
                        {
                            ScheduleGeneration = attemptId
                        };
                    else
                        result = NotificationDeliveryResult.Indeterminate(
                            result.AuthorizationStatus,
                            "The device could not prove ownership of this reminder attempt.",
                            attemptId);
                }

                // Fixed clocks and OS callbacks can report the same instant as
                // the pre-dispatch marker. The settled receipt must sort later.
                var settledAtUtc = timeProvider.GetUtcNow().ToUniversalTime();
                if (settledAtUtc <= attemptedAtUtc && attemptedAtUtc < DateTimeOffset.MaxValue)
                    settledAtUtc = attemptedAtUtc.AddTicks(1);
                if (result.ScheduleOutcome == NotificationScheduleOutcome.Indeterminate)
                {
                    if (!await RecordReceiptAsync(
                            plan.Reminder,
                            NotificationReceiptStatus.Uncertain,
                            NotificationReceiptReasonCode.NativeUncertain,
                            preferences,
                            result.AuthorizationStatus,
                            settledAtUtc,
                            cancellationToken,
                            attemptId))
                        return ReceiptUnavailable(reminders.Count, scheduledForByReminderId.Count,
                            nativeOwnedDueIds.Count, plans.Length - eligiblePlans.Length, 0,
                            result.AuthorizationStatus, nativeAttempted: true);
                    return new MailReminderScheduleReconciliation(
                        reminders.Count,
                        scheduledForByReminderId.Count,
                        nativeOwnedDueIds.Count,
                        PolicyHeldCount: plans.Length - eligiblePlans.Length,
                        CapacityHeldCount: 0,
                        result.AuthorizationStatus,
                        Reconciled: false,
                        "Device reminder ownership is uncertain; Tapal will retry a bound probe on the next pass.");
                }
                settledAttempts.Add((plan.Reminder, result, settledAtUtc, attemptId));
                if (result.Succeeded)
                    scheduledForByReminderId[plan.Reminder.Id] = plan.DeliverAtUtc;
            }

            await reminderService.ReplaceNativeScheduleStateAsync(
                scheduledForByReminderId,
                nowUtc,
                nativeOwnedDueIds,
                cancellationToken,
                observedSnapshots);

            // The uncertain marker remains authoritative until the local
            // schedule state is saved. A crash during that write must not let
            // the next pass cancel a possibly accepted due notification.
            foreach (var settled in settledAttempts)
            {
                if (!await RecordReceiptAsync(
                        settled.Reminder,
                        settled.Result.Succeeded
                            ? NotificationReceiptStatus.Scheduled
                            : NotificationReceiptStatus.DeliveryFailed,
                        settled.Result.Succeeded
                            ? NotificationReceiptReasonCode.NativeScheduled
                            : NotificationReceiptReasonCode.NativeRejected,
                        preferences,
                        settled.Result.AuthorizationStatus,
                        settled.SettledAtUtc,
                        cancellationToken,
                        settled.AttemptId))
                    return ReceiptUnavailable(reminders.Count, scheduledForByReminderId.Count,
                        nativeOwnedDueIds.Count, plans.Length - eligiblePlans.Length,
                        Math.Max(0, eligiblePlans.Length - MaxScheduledReminders),
                        settled.Result.AuthorizationStatus, nativeAttempted: true);
            }

            var policyHeldCount = plans.Length - eligiblePlans.Length;
            var capacityHeldCount = Math.Max(0, eligiblePlans.Length - MaxScheduledReminders);
            var failedCount = Math.Max(
                0,
                Math.Min(eligiblePlans.Length, MaxScheduledReminders) - scheduledForByReminderId.Count);
            var detail = failedCount > 0
                ? "Some future reminders could not be handed to the operating system and remain available in Tapal."
                : capacityHeldCount > 0
                    ? "Some eligible future reminders exceed the device schedule limit and remain available in Tapal."
                : scheduledForByReminderId.Count > 0
                    ? "Future reminders are scheduled with the operating system and remain manageable in Tapal."
                    : "No future reminders currently qualify for closed-app notification.";
            return new MailReminderScheduleReconciliation(
                reminders.Count,
                scheduledForByReminderId.Count,
                nativeOwnedDueIds.Count,
                Math.Max(0, policyHeldCount),
                capacityHeldCount,
                authorizationStatus,
                Reconciled: true,
                detail,
                NativeHandoffFailureCount: failedCount);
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

    public static string NotificationIdentifier(MailReminder reminder)
    {
        if (string.IsNullOrWhiteSpace(reminder.Version))
            return NotificationIdentifier(reminder.Id);

        var identity = string.Join("\0", "v3", reminder.Id, reminder.Version);
        var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)))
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
        CancellationToken cancellationToken,
        string? scheduleGeneration = null) =>
        receiptStore.RecordAsync(
            new NotificationReceiptDraft(
                $"mail-reminder:{NotificationIdentifier(reminder)}",
                NotificationPolicyCategory.FollowUp,
                status,
                reasonCode,
                preferences.PrivacyMode,
                "mail",
                authorizationStatus,
                IsUserInitiated: false,
                occurredAtUtc,
                (status is NotificationReceiptStatus.Scheduled or
                    NotificationReceiptStatus.DeliveryFailed or NotificationReceiptStatus.Uncertain) ||
                    scheduleGeneration is not null
                    ? NotificationIdentifier(reminder) : null,
                scheduleGeneration),
            cancellationToken);

    private async Task<bool> HasRetainedPreflightAsync(
        string identifier,
        string attemptId,
        CancellationToken cancellationToken) =>
        await HasRetainedPreflightAsync(identifier, attemptId, "mail", cancellationToken);

    private async Task<bool> HasRetainedPreflightAsync(
        string identifier, string attemptId, string route,
        CancellationToken cancellationToken)
    {
        try
        {
            var receipts = await receiptStore.ListRecentAsync(
                NotificationReceiptStore.MaxReceipts, cancellationToken);
            return receipts.Any(receipt =>
                       receipt.Status == NotificationReceiptStatus.Uncertain &&
                       receipt.ReasonCode == NotificationReceiptReasonCode.NativeUncertain &&
                       receipt.Category == NotificationPolicyCategory.FollowUp &&
                       string.Equals(receipt.Route, route, StringComparison.Ordinal) &&
                       string.Equals(receipt.ScheduleIdentifier, identifier, StringComparison.Ordinal) &&
                       string.Equals(receipt.ScheduleGeneration, attemptId, StringComparison.Ordinal)) &&
                   !receipts.Any(receipt =>
                       (receipt.Status is NotificationReceiptStatus.Scheduled or
                           NotificationReceiptStatus.DeliveryFailed) &&
                       receipt.Category == NotificationPolicyCategory.FollowUp &&
                       string.Equals(receipt.Route, route, StringComparison.Ordinal) &&
                       string.Equals(receipt.ScheduleIdentifier, identifier, StringComparison.Ordinal) &&
                       string.Equals(receipt.ScheduleGeneration, attemptId, StringComparison.Ordinal));
        }
        catch (Exception exception) when (exception is InvalidDataException or IOException or
                   UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static MailReminderScheduleReconciliation ReceiptUnavailable(
        int openCount,
        int scheduledCount,
        int nativeOwnedDueCount,
        int policyHeldCount,
        int capacityHeldCount,
        NotificationAuthorizationStatus authorizationStatus,
        bool nativeAttempted = false) =>
        new(openCount, scheduledCount, nativeOwnedDueCount,
            Math.Max(0, policyHeldCount), Math.Max(0, capacityHeldCount),
            authorizationStatus, Reconciled: false,
            nativeAttempted
                ? "A device reminder result could not be recorded. Tapal retained uncertain ownership and stopped scheduling for review."
                : "The private reminder receipt could not be verified. Tapal held further device scheduling for review.");

    private static bool IsReceiptScheduleGeneration(string? generation) =>
        generation is { Length: 32 } &&
        generation.All(character => char.IsAsciiDigit(character) ||
            character is >= 'a' and <= 'f');

    private static bool IsBoundProbe(
        NotificationScheduleStatus status,
        string identifier,
        string? generation) =>
        IsReceiptScheduleGeneration(generation) &&
        string.Equals(status.Identifier, identifier, StringComparison.Ordinal) &&
        string.Equals(status.Generation, generation, StringComparison.Ordinal);

    private static bool AccountAllowsNotification(
        string accountId,
        string focusMode,
        IReadOnlyDictionary<string, StoredImapSmtpAccount> configuredAccounts,
        IReadOnlySet<string> enabledLocalAccountIds)
    {
        if (LegacySampleMailboxIdentity.IsReservedAccountId(accountId) ||
            !enabledLocalAccountIds.Contains(accountId))
            return false;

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
