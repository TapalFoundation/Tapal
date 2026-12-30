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
    string Detail,
    int NativeHandoffFailureCount = 0);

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
    private bool immediateDispatchUncertain;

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
            await using var processLease = await ReminderSchedulerProcessLease.AcquireAsync(
                platformServices.Paths.ConfigDirectory, ReminderScheduleRoute.Task, cancellationToken);
            var nowUtc = timeProvider.GetUtcNow().ToUniversalTime();
            var pending = await taskStore.SearchAsync(
                new LocalTaskQuery(PendingRemindersOnly: true),
                new PageRequest(0, 1),
                cancellationToken);
            var observedScheduledReminders = await CaptureScheduledReminderSnapshotsAsync(cancellationToken);
            var nativeOwnedDue = await taskStore.SearchAsync(
                new LocalTaskQuery(
                    PendingRemindersOnly: true,
                    ReminderAtOrBeforeUtc: nowUtc,
                    NativeSchedule: LocalTaskNativeScheduleFilter.Scheduled),
                new PageRequest(0, MaxScheduledReminders),
                cancellationToken);
            var nativeOwnedDueReminders = nativeOwnedDue.Items
                .Select(LocalTaskReminderSnapshot.Capture)
                .ToArray();
            var futureReminders = await taskStore.SearchAsync(
                new LocalTaskQuery(
                    PendingRemindersOnly: true,
                    ReminderAfterUtc: nowUtc),
                new PageRequest(0, MaxScheduledReminders + 1),
                cancellationToken);

            var receipts = await receiptStore.ListRecentAsync(
                NotificationReceiptStore.MaxReceipts, cancellationToken);
            var legacyUnknownOwner = receipts.FirstOrDefault(receipt =>
                    receipt.Status == NotificationReceiptStatus.Uncertain &&
                    receipt.ReasonCode == NotificationReceiptReasonCode.NativeUncertain &&
                    receipt.Category == NotificationPolicyCategory.TaskReminder &&
                    string.Equals(receipt.Route, "tasks", StringComparison.Ordinal) &&
                    string.IsNullOrWhiteSpace(receipt.ScheduleIdentifier));
            if (legacyUnknownOwner is not null)
                return new TaskReminderScheduleReconciliation(
                    SaturatingCount(pending.Total), 0, nativeOwnedDueReminders.Length,
                    0, 0, 0, legacyUnknownOwner.AuthorizationStatus, false,
                    "An earlier device task reminder has no recoverable native identifier; Tapal is retaining its schedule until ownership can be reviewed.");

            var inconsistentOwner = receipts.FirstOrDefault(receipt =>
                receipt.Status == NotificationReceiptStatus.Uncertain &&
                receipt.ScheduleIdentifier?.StartsWith(
                    IdentifierPrefix, StringComparison.Ordinal) == true &&
                (receipt.Category != NotificationPolicyCategory.TaskReminder ||
                 receipt.ReasonCode != NotificationReceiptReasonCode.NativeUncertain ||
                 !string.Equals(receipt.Route, "tasks", StringComparison.Ordinal)));
            if (inconsistentOwner is not null)
                return new TaskReminderScheduleReconciliation(
                    SaturatingCount(pending.Total), 0, nativeOwnedDueReminders.Length,
                    0, 0, 0, inconsistentOwner.AuthorizationStatus, false,
                    "A device task reminder receipt has inconsistent ownership metadata; Tapal is retaining its native schedule for review.");

            // A wall-clock rollback can put a new attempt before an older receipt.
            // Only an exact task route/identifier/generation settlement discharges
            // an uncertain native attempt before prefix cancellation.
            var settledReceiptAttempts = receipts
                .Where(receipt =>
                    (receipt.Status is NotificationReceiptStatus.Scheduled or
                        NotificationReceiptStatus.DeliveryFailed) &&
                    receipt.Category == NotificationPolicyCategory.TaskReminder &&
                    string.Equals(receipt.Route, "tasks", StringComparison.Ordinal) &&
                    receipt.ScheduleIdentifier is not null &&
                    receipt.ScheduleGeneration is not null)
                .Select(receipt => (receipt.ScheduleIdentifier!, receipt.ScheduleGeneration!))
                .ToHashSet();
            var uncertainReceipts = receipts
                .Where(receipt =>
                    receipt.Status == NotificationReceiptStatus.Uncertain &&
                    receipt.ReasonCode == NotificationReceiptReasonCode.NativeUncertain &&
                    receipt.Category == NotificationPolicyCategory.TaskReminder &&
                    string.Equals(receipt.Route, "tasks", StringComparison.Ordinal) &&
                    receipt.ScheduleIdentifier?.StartsWith(
                        IdentifierPrefix, StringComparison.Ordinal) == true &&
                    (receipt.ScheduleGeneration is null ||
                     !settledReceiptAttempts.Contains((receipt.ScheduleIdentifier!, receipt.ScheduleGeneration))))
                .ToArray();
            if (uncertainReceipts.Length > 0)
            {
                var dueForProbe = await taskStore.SearchAsync(
                    new LocalTaskQuery(
                        PendingRemindersOnly: true,
                        ReminderAtOrBeforeUtc: nowUtc),
                    new PageRequest(0, MaxForegroundReminderBatch),
                    cancellationToken);
                var candidates = futureReminders.Items.Concat(dueForProbe.Items)
                    .ToDictionary(NotificationIdentifier, StringComparer.Ordinal);
                foreach (var receipt in uncertainReceipts)
                {
                    // The receipt has only a one-way native identifier, not a
                    // task ID. A task outside these bounded pages, edited or
                    // deleted task, or older unresolved generation cannot be
                    // treated as an inactive native alarm.
                    if (!candidates.TryGetValue(receipt.ScheduleIdentifier!, out var task))
                        return new TaskReminderScheduleReconciliation(
                            SaturatingCount(pending.Total), 0, nativeOwnedDueReminders.Length,
                            0, 0, 0, receipt.AuthorizationStatus, false,
                            "A previously uncertain device task reminder cannot be matched in the bounded task window; Tapal is retaining its native schedule for review.");
                    var status = await platformServices.ProbeScheduledNotificationAsync(
                        receipt.ScheduleIdentifier!, receipt.ScheduleGeneration, cancellationToken);
                    var boundToReceipt = IsBoundProbe(
                        status, receipt.ScheduleIdentifier!, receipt.ScheduleGeneration);
                    var isDue = task.ReminderAtUtc is { } reminderAtUtc &&
                                reminderAtUtc <= nowUtc;
                    // Completed may be an older delivery while a later due
                    // attempt remains active. Only a bound inactive attempt or
                    // a future active attempt can proceed to prefix cancellation.
                    if (!boundToReceipt ||
                        (status.Outcome != NotificationScheduleOutcome.Rejected &&
                         !(status.Outcome == NotificationScheduleOutcome.Accepted && !isDue)))
                        return new TaskReminderScheduleReconciliation(
                            SaturatingCount(pending.Total), 0, nativeOwnedDueReminders.Length,
                            0, 0, 0, receipt.AuthorizationStatus, false,
                            "A previously uncertain device task reminder remains unresolved; Tapal will retry reconciliation.");
                }
            }

            // The local schedule snapshot has no persisted attempt generation.
            // A due alarm can remain active even when an older generation
            // probes Completed, so retain it before any prefix-wide cancellation.
            if (nativeOwnedDue.Total > 0)
            {
                var dueAuthorization = await platformServices.GetNotificationAuthorizationStatusAsync(
                    cancellationToken);
                return new TaskReminderScheduleReconciliation(
                    SaturatingCount(pending.Total), 0, SaturatingCount(nativeOwnedDue.Total),
                    0, 0, 0, dueAuthorization, false,
                    "A due device task reminder may still be active; Tapal retained it and held prefix cancellation for review.");
            }

            var cancellation = await platformServices.CancelScheduledNotificationsAsync(
                IdentifierPrefix,
                cancellationToken);
            if (!cancellation.Succeeded)
            {
                return new TaskReminderScheduleReconciliation(
                    SaturatingCount(pending.Total),
                    ScheduledCount: 0,
                    nativeOwnedDueReminders.Length,
                    PolicyHeldCount: 0,
                    CapacityHeldCount: 0,
                    ReceiptFailureCount: 0,
                    cancellation.AuthorizationStatus,
                    Reconciled: false,
                    "Tapal could not safely reconcile existing device task reminder requests.");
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
                    return ReceiptUnavailable(SaturatingCount(pending.Total), 0,
                        nativeOwnedDueReminders.Length, decisions.Length - eligiblePlans.Length,
                        0, cancellation.AuthorizationStatus);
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
                        return ReceiptUnavailable(SaturatingCount(pending.Total), 0,
                            nativeOwnedDueReminders.Length, decisions.Length - eligiblePlans.Length,
                            0, authorizationStatus);
                }

                await taskStore.ReplaceNativeReminderSnapshotScheduleStateAsync(
                    new Dictionary<LocalTaskReminderSnapshot, DateTimeOffset>(),
                    nowUtc,
                    observedScheduledReminders,
                    nativeOwnedDueReminders,
                    cancellationToken);
                return new TaskReminderScheduleReconciliation(
                    SaturatingCount(pending.Total),
                    ScheduledCount: 0,
                    nativeOwnedDueReminders.Length,
                    PolicyHeldCount: eligiblePlans.Length == 0
                        ? SaturatingCount(futureReminders.Total)
                        : decisions.Length - eligiblePlans.Length,
                    CapacityHeldCount: 0,
                    receiptFailures,
                    authorizationStatus,
                    Reconciled: true,
                    "Future task reminders remain in Tapal until device notification permission is available.");
            }

            var scheduledForByReminder = new Dictionary<LocalTaskReminderSnapshot, DateTimeOffset>();
            var settledNativeAttempts = new List<(LocalTaskItem Task, NotificationDeliveryResult Result,
                DateTimeOffset SettledAtUtc, string AttemptId)>();
            // Record bounded capacity outcomes before the first native handoff,
            // so they cannot displace this pass's unsettled attempt markers.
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
                    return ReceiptUnavailable(SaturatingCount(pending.Total), 0,
                        nativeOwnedDueReminders.Length, decisions.Length - eligiblePlans.Length,
                        Math.Max(0, eligiblePlans.Length - MaxScheduledReminders), authorizationStatus);
            }

            foreach (var plan in eligiblePlans.Take(MaxScheduledReminders))
            {
                var identifier = NotificationIdentifier(plan.Task);
                var attemptId = Guid.NewGuid().ToString("N");
                var attemptedAtUtc = timeProvider.GetUtcNow().ToUniversalTime();
                // Persist and reread the exact caller attempt before native
                // handoff. A crash after OS acceptance then retains ownership.
                if (!await RecordReceiptAsync(
                        plan.Task,
                        NotificationReceiptStatus.Uncertain,
                        NotificationReceiptReasonCode.NativeUncertain,
                        preferences,
                        authorizationStatus,
                        attemptedAtUtc,
                        cancellationToken,
                        attemptId) ||
                    !await HasRetainedPreflightAsync(identifier, attemptId, cancellationToken))
                    return ReceiptUnavailable(SaturatingCount(pending.Total),
                        scheduledForByReminder.Count, nativeOwnedDueReminders.Length,
                        decisions.Length - eligiblePlans.Length, 0, authorizationStatus);

                var result = await platformServices.ScheduleNotificationAsync(
                    new ScheduledNotificationRequest(
                        new NotificationRequest(
                            plan.Title,
                            plan.Body,
                            identifier,
                            NotificationActivationTarget.Tasks,
                            NotificationPreferenceService.EffectiveSound(preferences)),
                        plan.DeliverAtUtc,
                        attemptId),
                    cancellationToken);
                // Only this persisted caller attempt identifies the OS request.
                // A missing, mismatched or uncertain result needs a bound probe.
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
                            "The device confirmed this task reminder attempt is inactive.") with
                        {
                            ScheduleGeneration = attemptId
                        };
                    else
                        result = NotificationDeliveryResult.Indeterminate(
                            result.AuthorizationStatus,
                            "The device could not prove ownership of this task reminder attempt.",
                            attemptId);
                }

                var settledAtUtc = timeProvider.GetUtcNow().ToUniversalTime();
                if (settledAtUtc <= attemptedAtUtc && attemptedAtUtc < DateTimeOffset.MaxValue)
                    settledAtUtc = attemptedAtUtc.AddTicks(1);
                if (result.ScheduleOutcome == NotificationScheduleOutcome.Indeterminate)
                {
                    if (!await RecordReceiptAsync(
                            plan.Task,
                            NotificationReceiptStatus.Uncertain,
                            NotificationReceiptReasonCode.NativeUncertain,
                            preferences,
                            result.AuthorizationStatus,
                            settledAtUtc,
                            cancellationToken,
                            attemptId))
                        return ReceiptUnavailable(SaturatingCount(pending.Total),
                            scheduledForByReminder.Count, nativeOwnedDueReminders.Length,
                            decisions.Length - eligiblePlans.Length, 0,
                            result.AuthorizationStatus, nativeAttempted: true);
                    return new TaskReminderScheduleReconciliation(
                        SaturatingCount(pending.Total),
                        scheduledForByReminder.Count,
                        nativeOwnedDueReminders.Length,
                        PolicyHeldCount: decisions.Length - eligiblePlans.Length,
                        CapacityHeldCount: 0,
                        ReceiptFailureCount: 0,
                        result.AuthorizationStatus,
                        Reconciled: false,
                        "Device task reminder ownership is uncertain; Tapal will retry a bound probe on the next pass.");
                }
                settledNativeAttempts.Add((plan.Task, result, settledAtUtc, attemptId));
                if (result.Succeeded)
                    scheduledForByReminder[LocalTaskReminderSnapshot.Capture(plan.Task)] = plan.DeliverAtUtc;
            }

            await taskStore.ReplaceNativeReminderSnapshotScheduleStateAsync(
                scheduledForByReminder,
                nowUtc,
                observedScheduledReminders,
                nativeOwnedDueReminders,
                cancellationToken);

            // Retain preflight ownership until the local schedule state is
            // saved. A crash during that write cannot erase the OS attempt.
            foreach (var settled in settledNativeAttempts)
            {
                if (!await RecordReceiptAsync(
                        settled.Task,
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
                    return ReceiptUnavailable(SaturatingCount(pending.Total),
                        scheduledForByReminder.Count, nativeOwnedDueReminders.Length,
                        decisions.Length - eligiblePlans.Length,
                        Math.Max(0, eligiblePlans.Length - MaxScheduledReminders),
                        settled.Result.AuthorizationStatus, nativeAttempted: true);
            }

            var policyHeldCount = eligiblePlans.Length == 0
                ? SaturatingCount(futureReminders.Total)
                : decisions.Length - eligiblePlans.Length;
            var capacityHeldCount = eligiblePlans.Length > 0
                ? SaturatingCount(Math.Max(0L, futureReminders.Total - MaxScheduledReminders))
                : 0;
            var failedCount = Math.Max(
                0,
                Math.Min(eligiblePlans.Length, MaxScheduledReminders) - scheduledForByReminder.Count);
            var detail = failedCount > 0
                ? "Some future task reminders could not be handed to the operating system and remain available in Tapal."
                : capacityHeldCount > 0
                    ? "Some eligible future task reminders exceed the device schedule limit and remain available in Tapal."
                : scheduledForByReminder.Count > 0
                    ? "Future task reminders are scheduled with the operating system and remain manageable in Tapal."
                    : "No future task reminders currently qualify for closed-app notification.";
            return new TaskReminderScheduleReconciliation(
                SaturatingCount(pending.Total),
                scheduledForByReminder.Count,
                nativeOwnedDueReminders.Length,
                Math.Max(0, policyHeldCount),
                capacityHeldCount,
                receiptFailures,
                authorizationStatus,
                Reconciled: true,
                detail,
                NativeHandoffFailureCount: failedCount);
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
            await using var processLease = await ReminderSchedulerProcessLease.AcquireAsync(
                platformServices.Paths.ConfigDirectory, ReminderScheduleRoute.Task, cancellationToken);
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
                      " recorded as device-scheduled locally. This foreground check has not verified whether the device still holds the request."
                    : futureCount > 0
                        ? CountPhrase(futureCount, "future task reminder is", "future task reminders are") +
                          " saved in Tapal; device scheduling is checked separately."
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

            if (immediateDispatchUncertain)
            {
                return new TaskReminderDispatchResult(
                    SaturatingCount(duePage.Total),
                    nativeOwnedDueCount,
                    DeliveredCount: 0,
                    HeldCount: dueTasks.Length,
                    ReceiptFailureCount: 0,
                    authorizationStatus,
                    "A prior task notification or its saved delivery state is uncertain. Further foreground task alerts are held for this session to avoid an immediate duplicate; review task reminders before retrying.");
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
                    "Device notification permission is unavailable.");
            }

            var request = new NotificationRequest(
                decision.Title,
                decision.Body,
                "task-reminders-due",
                NotificationActivationTarget.Tasks,
                NotificationPreferenceService.EffectiveSound(preferences));
            // Cancellation before entering the platform call establishes no
            // handoff. Once it is entered, an escaping fault or cancellation
            // cannot establish that the operating system rejected the request.
            cancellationToken.ThrowIfCancellationRequested();
            immediateDispatchUncertain = true;
            var delivery = await platformServices.ShowNotificationAsync(request, cancellationToken);
            var nativeAccepted = delivery.Succeeded &&
                delivery.ScheduleOutcome == NotificationScheduleOutcome.Accepted;
            var nativeRejected = !delivery.Succeeded &&
                delivery.ScheduleOutcome == NotificationScheduleOutcome.Rejected;
            var nativeDisplayUncertain = !nativeAccepted && !nativeRejected;
            if (nativeRejected)
                immediateDispatchUncertain = false;
            else if (nativeDisplayUncertain)
                // An inconsistent/unsupported result is not proof of either
                // acceptance or rejection. Retain the session hold and emit an
                // uncertain receipt rather than a false delivered count.
                delivery = NotificationDeliveryResult.Indeterminate(
                    delivery.AuthorizationStatus,
                    "The device notification handoff outcome is unconfirmed.");
            var notifiedStateCommitted = false;
            if (delivery.Succeeded)
            {
                try
                {
                    var originalSnapshots = dueTasks
                        .Select(LocalTaskReminderSnapshot.Capture).ToArray();
                    if (taskStore is ILocalTaskReminderNotificationCommitStore acknowledgedStore)
                    {
                        var commit = await acknowledgedStore.MarkReminderSnapshotsNotifiedWithReceiptAsync(
                            originalSnapshots, nowUtc, CancellationToken.None);
                        notifiedStateCommitted = commit.RequestedSnapshotCount == originalSnapshots.Length &&
                            commit.AllSnapshotsAcknowledged;
                    }
                    else
                    {
                        // Legacy stores may still record notified state, but a
                        // void return cannot acknowledge every original version.
                        await taskStore.MarkReminderSnapshotsNotifiedAsync(
                            originalSnapshots, nowUtc, CancellationToken.None);
                    }
                    // Only a complete matched-generation receipt releases the
                    // session hold after the native request was acknowledged.
                    if (notifiedStateCommitted) immediateDispatchUncertain = false;
                }
                catch (Exception)
                {
                    // The native call already succeeded. Hold further foreground
                    // attempts when the private notified state cannot be confirmed.
                    immediateDispatchUncertain = true;
                }
            }

            foreach (var task in dueTasks)
            {
                try
                {
                    if (!await RecordReceiptAsync(
                            task,
                            nativeDisplayUncertain || (delivery.Succeeded && !notifiedStateCommitted)
                                ? NotificationReceiptStatus.Uncertain
                                : delivery.Succeeded
                                    ? NotificationReceiptStatus.Delivered
                                    : NotificationReceiptStatus.DeliveryFailed,
                            nativeDisplayUncertain
                                ? NotificationReceiptReasonCode.NativeDisplayUncertain
                                : delivery.Succeeded && !notifiedStateCommitted
                                    ? NotificationReceiptReasonCode.DedupeCommitUncertain
                                    : delivery.Succeeded
                                        ? NotificationReceiptStore.FromPolicyReason(decision.ReasonCode)
                                        : NotificationReceiptReasonCode.NativeRejected,
                            preferences,
                            delivery.AuthorizationStatus,
                            nowUtc,
                            immediateDispatchUncertain ? CancellationToken.None : cancellationToken))
                    {
                        receiptFailures++;
                    }
                }
                catch (Exception) when (delivery.Succeeded || nativeDisplayUncertain)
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
                nativeDisplayUncertain
                    ? "The device may have accepted a task reminder notification. Further foreground task alerts are held for this session; a later alert may repeat after restart."
                    : delivery.Succeeded && !notifiedStateCommitted
                        ? "A task reminder notification was sent, but its private notified state could not be confirmed. Further foreground task alerts are held for this session; a later alert may repeat after restart."
                    : delivery.Succeeded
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

    private async Task<IReadOnlyList<LocalTaskReminderSnapshot>> CaptureScheduledReminderSnapshotsAsync(
        CancellationToken cancellationToken)
    {
        const int pageSize = 500;
        var snapshots = new List<LocalTaskReminderSnapshot>();
        while (true)
        {
            var page = await taskStore.SearchAsync(
                new LocalTaskQuery(
                    PendingRemindersOnly: true,
                    NativeSchedule: LocalTaskNativeScheduleFilter.Scheduled),
                new PageRequest(snapshots.Count, pageSize),
                cancellationToken);
            snapshots.AddRange(page.Items.Select(LocalTaskReminderSnapshot.Capture));
            if (!page.HasMore || page.Items.Count == 0) return snapshots;
        }
    }

    private static string NotificationIdentifier(LocalTaskItem task)
    {
        var snapshot = LocalTaskReminderSnapshot.Capture(task);
        var identity = string.Join("\0", snapshot.TaskId, snapshot.ReminderVersion ?? "",
            snapshot.ReminderAtUtc.ToUniversalTime().Ticks.ToString(CultureInfo.InvariantCulture));
        var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)))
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
        CancellationToken cancellationToken,
        string? scheduleGeneration = null) =>
        receiptStore.RecordAsync(
            new NotificationReceiptDraft(
                $"task-reminder:{NotificationIdentifier(task)}",
                NotificationPolicyCategory.TaskReminder,
                status,
                reasonCode,
                preferences.PrivacyMode,
                "tasks",
                authorizationStatus,
                IsUserInitiated: false,
                occurredAtUtc,
                reasonCode == NotificationReceiptReasonCode.NativeUncertain || scheduleGeneration is not null
                    ? NotificationIdentifier(task) : null,
                scheduleGeneration),
            cancellationToken);

    private async Task<bool> HasRetainedPreflightAsync(
        string identifier,
        string attemptId,
        CancellationToken cancellationToken)
    {
        try
        {
            var receipts = await receiptStore.ListRecentAsync(
                NotificationReceiptStore.MaxReceipts, cancellationToken);
            return receipts.Any(receipt =>
                       receipt.Status == NotificationReceiptStatus.Uncertain &&
                       receipt.ReasonCode == NotificationReceiptReasonCode.NativeUncertain &&
                       receipt.Category == NotificationPolicyCategory.TaskReminder &&
                       string.Equals(receipt.Route, "tasks", StringComparison.Ordinal) &&
                       string.Equals(receipt.ScheduleIdentifier, identifier, StringComparison.Ordinal) &&
                       string.Equals(receipt.ScheduleGeneration, attemptId, StringComparison.Ordinal)) &&
                   !receipts.Any(receipt =>
                       (receipt.Status is NotificationReceiptStatus.Scheduled or
                           NotificationReceiptStatus.DeliveryFailed) &&
                       receipt.Category == NotificationPolicyCategory.TaskReminder &&
                       string.Equals(receipt.Route, "tasks", StringComparison.Ordinal) &&
                       string.Equals(receipt.ScheduleIdentifier, identifier, StringComparison.Ordinal) &&
                       string.Equals(receipt.ScheduleGeneration, attemptId, StringComparison.Ordinal));
        }
        catch (Exception exception) when (exception is InvalidDataException or IOException or
                   UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static TaskReminderScheduleReconciliation ReceiptUnavailable(
        int openCount,
        int scheduledCount,
        int nativeOwnedDueCount,
        int policyHeldCount,
        int capacityHeldCount,
        NotificationAuthorizationStatus authorizationStatus,
        bool nativeAttempted = false) =>
        new(openCount, scheduledCount, nativeOwnedDueCount,
            Math.Max(0, policyHeldCount), Math.Max(0, capacityHeldCount),
            ReceiptFailureCount: 1, authorizationStatus, Reconciled: false,
            nativeAttempted
                ? "A device task reminder result could not be recorded. Tapal retained uncertain ownership and stopped scheduling for review."
                : "The private task reminder receipt could not be verified. Tapal held further device scheduling for review.");

    private static bool IsBoundProbe(
        NotificationScheduleStatus status,
        string identifier,
        string? generation) =>
        NativeNotificationContract.IsSafeScheduleAttemptId(generation) &&
        string.Equals(status.Identifier, identifier, StringComparison.Ordinal) &&
        string.Equals(status.Generation, generation, StringComparison.Ordinal);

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
