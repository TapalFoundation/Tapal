using System.Globalization;
using System.Security.Cryptography;
using CommunityToolkit.Mvvm.Input;
using Tapal.App.Services;
using Tapal.Core.Domain;
using Tapal.Platform;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    [RelayCommand]
    private async Task SendDueCalendarReminderNotificationsAsync() =>
        await DispatchDueCalendarReminderNotificationsAsync(userInitiated: true, CancellationToken.None);

    public async Task CheckDueCalendarReminderNotificationsAsync(CancellationToken cancellationToken) =>
        await DispatchDueCalendarReminderNotificationsAsync(userInitiated: false, cancellationToken);

    private Task DispatchDueCalendarReminderNotificationsAsync(bool userInitiated, CancellationToken cancellationToken) =>
        AllowsAppEffect(TapalAppEffect.NativeIntegration) ? AdmitCalendarNotificationAsync(userInitiated, cancellationToken) : Task.CompletedTask;

    private async Task DispatchDueCalendarReminderNotificationsCoreAsync(CalendarNotificationFlight flight)
    {
        var userInitiated = flight.UserInitiated;
        var cancellationToken = flight.Token;
        var receiptFailures = 0;
        if (!initialized || isCalendarReminderNotificationDispatching)
        {
            return;
        }

        if (calendarReminderReceiptUncertain)
        {
            CalendarReminderNotificationStatus = calendarReminderHoldReason ?? CalendarReminderUncertainReceiptNotice;
            return;
        }

        isCalendarReminderNotificationDispatching = true;
        try
        {
            var snapshot = await LoadCalendarReminderAlertsAsync(cancellationToken);
            var alerts = snapshot.Alerts;
            var dueAlerts = alerts
                .Where(alert => alert.CanNotify)
                .ToArray();
            if (dueAlerts.Length == 0)
            {
                if (userInitiated)
                {
                    CalendarReminderNotificationStatus = snapshot.UncertainClaims > 0 ||
                        alerts.Any(alert => alert.IsLegacyHistoryAmbiguous)
                        ? "Some calendar reminders are held because earlier history or uncertain delivery needs review."
                        : "No due calendar reminders need notification.";
                    StatusText = CalendarReminderNotificationStatus;
                }

                return;
            }

            var notificationPreferences = await notificationPreferenceService.LoadAsync(cancellationToken);
            var configuredSoundAccounts = (await accountConfigurationStore.ListAsync(cancellationToken))
                .ToDictionary(account => account.AccountId, StringComparer.Ordinal);
            var deliveredKeys = new List<string>();
            var heldReasons = new List<string>();
            var authorizationStatus = await platformServices.GetNotificationAuthorizationStatusAsync(cancellationToken);
            if (userInitiated && authorizationStatus == NotificationAuthorizationStatus.NotDetermined)
            {
                authorizationStatus = await platformServices.RequestNotificationAuthorizationAsync(cancellationToken);
            }

            var consideredDueCount = 0;
            if (!userInitiated)
            {
                var accountFilter = await FilterAccountNotificationCandidatesAsync(
                    dueAlerts,
                    alert => string.IsNullOrWhiteSpace(alert.Event.Event.SourceAccountId)
                        ? []
                        : [alert.Event.Event.SourceAccountId],
                    alert => alert.Key,
                    NotificationPolicyCategory.CalendarReminder,
                    "calendar",
                    notificationPreferences,
                    authorizationStatus,
                    cancellationToken);
                dueAlerts = accountFilter.Eligible.ToArray();
                consideredDueCount = accountFilter.HeldCount;
                receiptFailures += accountFilter.ReceiptFailures;
                if (accountFilter.HeldCount > 0)
                {
                    heldReasons.Add("Held by account notification settings.");
                }
            }

            dueAlerts = dueAlerts.Take(CalendarReminderAlertLimit).ToArray();
            consideredDueCount += dueAlerts.Length;
            foreach (var alert in dueAlerts)
            {
                var decision = NotificationPolicyEvaluator.Evaluate(
                    new NotificationPolicyRequest(
                        NotificationPolicyCategory.CalendarReminder,
                        alert.NotificationTitle,
                        alert.NotificationBody,
                        "Tapal has a calendar reminder",
                        "Open Tapal to review the event.",
                        "Calendar"),
                    notificationPreferences,
                    DateTimeOffset.UtcNow,
                    TimeZoneInfo.Local,
                    userInitiated);
                if (!decision.ShouldDeliver)
                {
                    if (!await RecordNotificationReceiptAsync(
                            alert.Key,
                            NotificationPolicyCategory.CalendarReminder,
                            "calendar",
                            notificationPreferences,
                            NotificationReceiptStatus.Suppressed,
                            NotificationReceiptStore.FromPolicyReason(decision.ReasonCode),
                            authorizationStatus,
                            userInitiated,
                            cancellationToken))
                    {
                        receiptFailures++;
                    }

                    heldReasons.Add(decision.Reason);
                    continue;
                }

                if (authorizationStatus is not (
                    NotificationAuthorizationStatus.Authorized or
                    NotificationAuthorizationStatus.Provisional or
                    NotificationAuthorizationStatus.Ephemeral))
                {
                    var permissionReason = authorizationStatus switch
                    {
                        NotificationAuthorizationStatus.Denied => NotificationReceiptReasonCode.PermissionDenied,
                        NotificationAuthorizationStatus.NotDetermined => NotificationReceiptReasonCode.PermissionNotDetermined,
                        _ => NotificationReceiptReasonCode.PlatformUnavailable
                    };
                    if (!await RecordNotificationReceiptAsync(
                            alert.Key,
                            NotificationPolicyCategory.CalendarReminder,
                            "calendar",
                            notificationPreferences,
                            NotificationReceiptStatus.PermissionRequired,
                            permissionReason,
                            authorizationStatus,
                            userInitiated,
                            cancellationToken))
                    {
                        receiptFailures++;
                    }

                    heldReasons.Add(authorizationStatus == NotificationAuthorizationStatus.Denied
                        ? "Device notifications are disabled for Tapal in system settings."
                        : "Enable device notification permission in Tapal Settings.");
                    continue;
                }

                // The claim is committed under the cross-process document lease
                // before the native API can observe this reminder. A second Tapal
                // process must re-read that claim at admission, even if its UI
                // preview was computed earlier.
                var attemptId = await calendarReminderNotificationService.TryBeginDeliveryV2Async(
                    alert.Identity, cancellationToken);
                if (attemptId is null)
                {
                    heldReasons.Add("A delivery record changed; review reminder history before retrying.");
                    continue;
                }

                var nativeAttempt = new CalendarNotificationAttempt(alert.Key, attemptId);
                flight.Attempts.Add(nativeAttempt);
                NotificationDeliveryResult delivery;
                try
                {
                    delivery = await platformServices.ShowNotificationAsync(
                        new NotificationRequest(
                            decision.Title,
                            decision.Body,
                            $"calendar-reminder:{alert.Key}",
                            NotificationActivationTarget.Calendar,
                            EffectiveSound(notificationPreferences,
                                alert.Event.Event.SourceAccountId is { } soundAccountId
                                    ? configuredSoundAccounts.GetValueOrDefault(soundAccountId)
                                    : null)),
                        CancellationToken.None);
                }
                catch (Exception exception)
                {
                    // A thrown native call may have submitted the request. The
                    // durable claim deliberately remains unresolved.
                    delivery = NotificationDeliveryResult.Indeterminate(
                        authorizationStatus,
                        $"Native calendar notification admission could not be confirmed ({exception.GetType().Name}).");
                }

                nativeAttempt.Delivery = delivery;
                var accepted = delivery.Succeeded &&
                    delivery.ScheduleOutcome == NotificationScheduleOutcome.Accepted;
                var rejected = !delivery.Succeeded &&
                    delivery.ScheduleOutcome == NotificationScheduleOutcome.Rejected;
                if (!accepted && !rejected)
                {
                    calendarReminderReceiptUncertain = true;
                    Interlocked.Increment(ref calendarReminderLoadGeneration);
                    calendarReminderHoldReason =
                        "A calendar reminder may have been sent. Its durable delivery claim is held for review before retrying.";
                    CalendarReminderNotificationStatus = calendarReminderHoldReason;
                    NotifyCalendarCompanionChanged();
                    try
                    {
                        if (!await RecordNotificationReceiptAsync(
                                alert.Key,
                                NotificationPolicyCategory.CalendarReminder,
                                "calendar",
                                notificationPreferences,
                                NotificationReceiptStatus.Uncertain,
                                NotificationReceiptReasonCode.NativeDisplayUncertain,
                                delivery.AuthorizationStatus,
                                userInitiated,
                                CancellationToken.None))
                        {
                            receiptFailures++;
                        }
                    }
                    catch (Exception)
                    {
                        receiptFailures++;
                    }

                    AddAudit(
                        "TAPAL",
                        "Calendar reminder outcome uncertain",
                        $"Native acceptance unconfirmed; {receiptFailures.ToString(CultureInfo.InvariantCulture)} receipt failure(s); private event details omitted");
                    return;
                }
                try
                {
                    await calendarReminderNotificationService.ResolveDeliveryV2Async(
                        alert.Key, attemptId,
                        accepted ? NotificationScheduleOutcome.Accepted : NotificationScheduleOutcome.Rejected,
                        CancellationToken.None);
                    nativeAttempt.OutcomeCommitted = true;
                }
                catch (Exception exception)
                {
                    calendarReminderReceiptUncertain = true;
                    Interlocked.Increment(ref calendarReminderLoadGeneration);
                    calendarReminderHoldReason = accepted
                        ? "The device accepted a calendar reminder, but its durable acknowledgment could not be saved. Delivery remains held for review."
                        : "The device rejected a calendar reminder, but its durable claim could not be cleared. Delivery remains held for review.";
                    CalendarReminderNotificationStatus = calendarReminderHoldReason;
                    NotifyCalendarCompanionChanged();
                    AddAudit("TAPAL", "Calendar delivery outcome commit uncertain", exception.GetType().Name);
                    return;
                }

                if (accepted)
                {
                    deliveredKeys.Add(alert.Key);
                }
                else
                {
                    heldReasons.Add(delivery.Detail);
                }

                if (!await TryRecordImmediateNotificationReceiptAsync(
                        alert.Key,
                        NotificationPolicyCategory.CalendarReminder,
                        "calendar",
                        notificationPreferences,
                        ImmediateDeliveryReceiptStatus(delivery),
                        ImmediateDeliveryReasonCode(
                            delivery,
                            NotificationReceiptStore.FromPolicyReason(decision.ReasonCode)),
                        delivery.AuthorizationStatus,
                        userInitiated,
                        delivery.Succeeded || IsImmediateDisplayUncertain(delivery)
                            ? CancellationToken.None : cancellationToken))
                {
                    receiptFailures++;
                }
            }

            if (deliveredKeys.Count > 0)
            {
                if (userInitiated || IsCalendarInspector || CalendarReminderAlerts.Count > 0)
                {
                    // This is an inline awaited child of the accepted dispatch,
                    // never a queued range request that could await this native flight.
                    await ReloadCalendarReminderAlertsAsync(cancellationToken,
                        () => ReferenceEquals(calendarNotificationFlight, flight) && !disposed);
                }
            }

            var heldCount = consideredDueCount - deliveredKeys.Count;
            if (deliveredKeys.Count > 0)
            {
                var heldSuffix = heldCount > 0
                    ? $" {CountPhrase(heldCount, "due reminder was held", "due reminders were held")} by saved notification policy."
                    : string.Empty;
                CalendarReminderNotificationStatus = userInitiated
                    ? $"Sent {CountPhrase(deliveredKeys.Count, "local calendar reminder notification", "local calendar reminder notifications")}.{heldSuffix}"
                    : $"Automatically sent {CountPhrase(deliveredKeys.Count, "local calendar reminder notification", "local calendar reminder notifications")} while Tapal was open.{heldSuffix}";
                StatusText = "Calendar reminders notified";
                AddAudit(
                    userInitiated ? "User" : "TAPAL",
                    userInitiated ? "Calendar reminders notified" : "Calendar reminders auto-notified",
                    $"{deliveredKeys.Count.ToString(CultureInfo.InvariantCulture)} local reminder notification(s); private event details omitted");
            }
            else
            {
                var reason = heldReasons
                    .Distinct(StringComparer.Ordinal)
                    .FirstOrDefault() ?? "Held by saved notification policy.";
                CalendarReminderNotificationStatus =
                    $"Held {CountPhrase(heldCount, "due calendar reminder", "due calendar reminders")}. {reason} Tapal will check again while open.";
                StatusText = "Calendar reminders held by notification policy";
                AddAudit(
                    "TAPAL",
                    "Calendar reminders held",
                    $"{heldCount.ToString(CultureInfo.InvariantCulture)} due reminder(s); device permission {authorizationStatus}; policy or native delivery held");
            }

            if (receiptFailures > 0)
            {
                AddAudit(
                    "TAPAL",
                    "Notification receipts unavailable",
                    $"{receiptFailures.ToString(CultureInfo.InvariantCulture)} notification decision receipt(s) could not be saved; private event details omitted");
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception) when (IsNotificationDispatchFailure(exception) || exception is System.Data.Common.DbException or CryptographicException)
        {
            CalendarReminderNotificationStatus = "Calendar reminders could not be notified. Review notification settings, then retry or restart Tapal.";
            if (userInitiated)
            {
                StatusText = "Calendar reminder notification failed";
            }

            AddAudit("TAPAL", "Calendar reminder notification failed", exception.GetType().Name);
        }
        finally
        {
            flight.ReceiptFailures = receiptFailures;
            isCalendarReminderNotificationDispatching = false;
        }
    }

    private Task<bool> RecordNotificationReceiptAsync(
        string eventKey,
        NotificationPolicyCategory category,
        string route,
        NotificationPreferences preferences,
        NotificationReceiptStatus status,
        NotificationReceiptReasonCode reasonCode,
        NotificationAuthorizationStatus authorizationStatus,
        bool userInitiated,
        CancellationToken cancellationToken) =>
        notificationReceiptStore.RecordAsync(
            new NotificationReceiptDraft(
                eventKey,
                category,
                status,
                reasonCode,
                preferences.PrivacyMode,
                route,
                authorizationStatus,
                userInitiated,
                DateTimeOffset.UtcNow),
            cancellationToken);

    private async Task<bool> TryRecordImmediateNotificationReceiptAsync(
        string eventKey,
        NotificationPolicyCategory category,
        string route,
        NotificationPreferences preferences,
        NotificationReceiptStatus status,
        NotificationReceiptReasonCode reasonCode,
        NotificationAuthorizationStatus authorizationStatus,
        bool userInitiated,
        CancellationToken cancellationToken)
    {
        try
        {
            return await RecordNotificationReceiptAsync(
                eventKey, category, route, preferences, status, reasonCode,
                authorizationStatus, userInitiated, cancellationToken);
        }
        catch (Exception)
        {
            // The native result has already been observed. Receipt storage must
            // not replace that result with a claim that delivery failed.
            return false;
        }
    }

    private static bool IsImmediateDisplayUncertain(NotificationDeliveryResult delivery) =>
        !delivery.Succeeded &&
        delivery.ScheduleOutcome == NotificationScheduleOutcome.Indeterminate;

    private static NotificationReceiptStatus ImmediateDeliveryReceiptStatus(
        NotificationDeliveryResult delivery,
        bool dedupeCommitted = true) =>
        IsImmediateDisplayUncertain(delivery)
            ? NotificationReceiptStatus.Uncertain
            : delivery.Succeeded
                ? dedupeCommitted ? NotificationReceiptStatus.Delivered : NotificationReceiptStatus.Uncertain
                : NotificationReceiptStatus.DeliveryFailed;

    private static NotificationReceiptReasonCode ImmediateDeliveryReasonCode(
        NotificationDeliveryResult delivery,
        NotificationReceiptReasonCode acceptedReason,
        bool dedupeCommitted = true) =>
        IsImmediateDisplayUncertain(delivery)
            ? NotificationReceiptReasonCode.NativeDisplayUncertain
            : delivery.Succeeded
                ? dedupeCommitted ? acceptedReason : NotificationReceiptReasonCode.DedupeCommitUncertain
                : NotificationReceiptReasonCode.NativeRejected;

    public async Task CheckDueMailReminderNotificationsAsync(CancellationToken cancellationToken)
    {
        if (!AllowsAppEffect(TapalAppEffect.NativeIntegration)) return;
        if (!initialized || isMailReminderNotificationDispatching)
        {
            return;
        }

        isMailReminderNotificationDispatching = true;
        try
        {
            var nowUtc = DateTimeOffset.UtcNow;
            var openReminders = await mailReminderService.ListOpenAsync(cancellationToken);
            // An exact legacy ID collision makes both the per-row receipt key
            // and the later notified-state handoff ambiguous. Hold the whole
            // pass before filtering or displaying any due notification.
            var reminderIds = new HashSet<string>(StringComparer.Ordinal);
            if (openReminders.Any(reminder =>
                    string.IsNullOrWhiteSpace(reminder.Id) || !reminderIds.Add(reminder.Id)))
            {
                MailReminderNotificationStatus =
                    "Mail reminders contain invalid or duplicate identities. Tapal held in-app notification for review; existing device schedules were left unchanged.";
                return;
            }
            var nativeOwnedDueCount = openReminders.Count(reminder =>
                reminder.DueAtUtc <= nowUtc &&
                reminder.NotifiedAtUtc is null &&
                reminder.NativeScheduledAtUtc is not null);
            var dueReminders = openReminders
                .Where(reminder =>
                    reminder.DueAtUtc <= nowUtc &&
                    reminder.NotifiedAtUtc is null &&
                    reminder.NativeScheduledAtUtc is null)
                .ToArray();
            if (dueReminders.Length == 0)
            {
                var scheduledFutureCount = openReminders.Count(reminder =>
                    reminder.NativeScheduledForUtc > nowUtc &&
                    reminder.NotifiedAtUtc is null);
                MailReminderNotificationStatus = nativeOwnedDueCount > 0
                    ? $"{CountPhrase(nativeOwnedDueCount, "due mail reminder is", "due mail reminders are")} already handed to the operating system for closed-app notification."
                    : scheduledFutureCount > 0
                        ? $"{CountPhrase(scheduledFutureCount, "future mail reminder is", "future mail reminders are")} scheduled with the operating system."
                        : "No due Snooze or Follow Up reminders are waiting for notification.";
                return;
            }

            var enabledAccountIds = (await queryService.ListAccountsAsync(cancellationToken))
                .Where(account => account.IsEnabled &&
                    !LegacySampleMailboxIdentity.IsReservedAccountId(account.Id))
                .Select(account => account.Id)
                .ToHashSet(StringComparer.Ordinal);
            var enabledReminders = dueReminders
                .Where(reminder => enabledAccountIds.Contains(reminder.AccountId))
                .ToArray();
            if (enabledReminders.Length == 0)
            {
                MailReminderNotificationStatus =
                    "Due reminders belong to paused or unavailable accounts, so Tapal kept them local.";
                return;
            }

            var preferences = await notificationPreferenceService.LoadAsync(cancellationToken);
            var authorizationStatus = await platformServices.GetNotificationAuthorizationStatusAsync(cancellationToken);
            var accountFilter = await FilterAccountNotificationCandidatesAsync(
                enabledReminders,
                reminder => [reminder.AccountId],
                reminder => $"mail-reminder:{reminder.Id}",
                NotificationPolicyCategory.FollowUp,
                "mail",
                preferences,
                authorizationStatus,
                cancellationToken);
            var eligibleReminders = accountFilter.Eligible.ToArray();
            if (eligibleReminders.Length == 0)
            {
                MailReminderNotificationStatus = accountFilter.HeldCount > 0
                    ? $"Held {CountPhrase(accountFilter.HeldCount, "due mail reminder", "due mail reminders")} by account notification settings."
                    : "Due reminders belong to paused or unavailable accounts, so Tapal kept them local.";
                RecordNotificationReceiptFailures(accountFilter.ReceiptFailures, "mail reminder");
                return;
            }

            var privateTitle = eligibleReminders.Length == 1
                ? "Tapal has a mail reminder"
                : $"Tapal has {eligibleReminders.Length.ToString(CultureInfo.InvariantCulture)} mail reminders";
            var privateBody = eligibleReminders.Length == 1
                ? "Open Tapal to review the message reminder."
                : "Open Tapal to review the due reminders.";
            var firstReminder = eligibleReminders[0];
            var specificTitle = eligibleReminders.Length == 1
                ? $"{firstReminder.Sender}: {firstReminder.Subject}"
                : privateTitle;
            var sourceLabel = eligibleReminders.Length == 1
                ? firstReminder.Sender
                : "Follow Ups";
            var decision = NotificationPolicyEvaluator.Evaluate(
                new NotificationPolicyRequest(
                    NotificationPolicyCategory.FollowUp,
                    specificTitle,
                    privateBody,
                    privateTitle,
                    privateBody,
                    sourceLabel),
                preferences,
                nowUtc,
                TimeZoneInfo.Local);
            var receiptFailures = accountFilter.ReceiptFailures;

            if (!decision.ShouldDeliver)
            {
                foreach (var reminder in eligibleReminders)
                {
                    if (!await RecordNotificationReceiptAsync(
                            $"mail-reminder:{reminder.Id}",
                            NotificationPolicyCategory.FollowUp,
                            "mail",
                            preferences,
                            NotificationReceiptStatus.Suppressed,
                            NotificationReceiptStore.FromPolicyReason(decision.ReasonCode),
                            authorizationStatus,
                            userInitiated: false,
                            cancellationToken))
                    {
                        receiptFailures++;
                    }
                }

                MailReminderNotificationStatus =
                    $"Held {CountPhrase(eligibleReminders.Length, "due mail reminder", "due mail reminders")}. {decision.Reason} Tapal will check again while open.";
                AddAudit(
                    "TAPAL",
                    "Mail reminders held",
                    $"{eligibleReminders.Length.ToString(CultureInfo.InvariantCulture)} due reminder(s); {decision.Reason}");
                RecordNotificationReceiptFailures(receiptFailures, "mail reminder");
                return;
            }

            if (authorizationStatus is not (
                NotificationAuthorizationStatus.Authorized or
                NotificationAuthorizationStatus.Provisional or
                NotificationAuthorizationStatus.Ephemeral))
            {
                var permissionReason = authorizationStatus switch
                {
                    NotificationAuthorizationStatus.Denied => NotificationReceiptReasonCode.PermissionDenied,
                    NotificationAuthorizationStatus.NotDetermined => NotificationReceiptReasonCode.PermissionNotDetermined,
                    _ => NotificationReceiptReasonCode.PlatformUnavailable
                };
                foreach (var reminder in eligibleReminders)
                {
                    if (!await RecordNotificationReceiptAsync(
                            $"mail-reminder:{reminder.Id}",
                            NotificationPolicyCategory.FollowUp,
                            "mail",
                            preferences,
                            NotificationReceiptStatus.PermissionRequired,
                            permissionReason,
                            authorizationStatus,
                            userInitiated: false,
                            cancellationToken))
                    {
                        receiptFailures++;
                    }
                }

                var permissionDetail = authorizationStatus == NotificationAuthorizationStatus.Denied
                    ? "Device notifications are disabled for Tapal in system settings."
                    : "Enable device notification permission in Tapal Settings.";
                MailReminderNotificationStatus =
                    $"Held {CountPhrase(eligibleReminders.Length, "due mail reminder", "due mail reminders")}. {permissionDetail}";
                AddAudit(
                    "TAPAL",
                    "Mail reminders need notification permission",
                    $"{eligibleReminders.Length.ToString(CultureInfo.InvariantCulture)} due reminder(s); no mail details included");
                RecordNotificationReceiptFailures(receiptFailures, "mail reminder");
                return;
            }

            var singleSoundAccountId = SingleNotificationAccountId(
                eligibleReminders.Select(reminder => reminder.AccountId));
            var singleSoundAccount = singleSoundAccountId is not null
                ? (await accountConfigurationStore.ListAsync(cancellationToken)).FirstOrDefault(
                    account => string.Equals(account.AccountId, singleSoundAccountId, StringComparison.Ordinal))
                : null;
            var delivery = await platformServices.ShowNotificationAsync(
                new NotificationRequest(
                    decision.Title,
                    decision.Body,
                    "mail-reminders-due",
                    NotificationActivationTarget.Mail,
                    EffectiveSound(preferences, singleSoundAccount)),
                cancellationToken);
            var mailDedupeCommitted = false;
            if (delivery.Succeeded)
            {
                try
                {
                    var marked = await mailReminderService.MarkSnapshotsNotifiedAsync(
                        eligibleReminders.Select(MailReminderSnapshot.Capture).ToArray(),
                        nowUtc,
                        CancellationToken.None);
                    mailDedupeCommitted = marked == eligibleReminders.Length;
                }
                catch (Exception)
                {
                    // The device accepted the alert; its private state is uncertain.
                }
            }

            foreach (var reminder in eligibleReminders)
            {
                if (!await TryRecordImmediateNotificationReceiptAsync(
                        $"mail-reminder:{reminder.Id}",
                        NotificationPolicyCategory.FollowUp,
                        "mail",
                        preferences,
                        ImmediateDeliveryReceiptStatus(delivery, mailDedupeCommitted),
                        ImmediateDeliveryReasonCode(
                            delivery,
                            NotificationReceiptStore.FromPolicyReason(decision.ReasonCode),
                            mailDedupeCommitted),
                        delivery.AuthorizationStatus,
                        userInitiated: false,
                        delivery.Succeeded || IsImmediateDisplayUncertain(delivery)
                            ? CancellationToken.None : cancellationToken))
                {
                    receiptFailures++;
                }
            }

            if (delivery.Succeeded)
            {
                if (mailDedupeCommitted)
                {
                    try
                    {
                        await ReloadMailRemindersAsync(CancellationToken.None);
                    }
                    catch (Exception)
                    {
                        // A view refresh cannot replace the accepted native outcome.
                    }
                }
                MailReminderNotificationStatus = mailDedupeCommitted
                    ? $"Automatically sent one local notification for {CountPhrase(eligibleReminders.Length, "due mail reminder", "due mail reminders")} using the saved privacy setting while Tapal was open."
                    : "A due mail reminder notification was sent, but its private notified-state record could not be confirmed. A later alert may repeat.";
                StatusText = mailDedupeCommitted
                    ? "Mail reminders notified"
                    : "Mail reminder notification state uncertain";
                AddAudit(
                    "TAPAL",
                    mailDedupeCommitted ? "Mail reminders auto-notified" : "Mail reminder delivery state uncertain",
                    $"{eligibleReminders.Length.ToString(CultureInfo.InvariantCulture)} due reminder(s) in one local notification; private mail details omitted");
            }
            else if (IsImmediateDisplayUncertain(delivery))
            {
                MailReminderNotificationStatus =
                    "The device may have accepted a due mail reminder notification, but Tapal could not confirm it. A later alert may repeat.";
                AddAudit(
                    "TAPAL",
                    "Mail reminder notification uncertain",
                    $"{eligibleReminders.Length.ToString(CultureInfo.InvariantCulture)} due reminder(s); native acceptance unconfirmed");
            }
            else
            {
                MailReminderNotificationStatus =
                    $"Held {CountPhrase(eligibleReminders.Length, "due mail reminder", "due mail reminders")}. {delivery.Detail} Tapal will check again while open.";
                AddAudit(
                    "TAPAL",
                    "Mail reminder notification failed",
                    $"{eligibleReminders.Length.ToString(CultureInfo.InvariantCulture)} due reminder(s); native delivery was not accepted");
            }

            RecordNotificationReceiptFailures(receiptFailures, "mail reminder");
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception) when (IsNotificationDispatchFailure(exception))
        {
            MailReminderNotificationStatus = "Mail reminders could not be notified. Review notification settings, then retry or restart Tapal.";
            AddAudit("TAPAL", "Mail reminder notification failed", exception.GetType().Name);
        }
        finally
        {
            isMailReminderNotificationDispatching = false;
        }
    }

    private void RecordNotificationReceiptFailures(int count, string eventLabel)
    {
        if (count <= 0)
        {
            return;
        }

        AddAudit(
            "TAPAL",
            "Notification receipts unavailable",
            $"{count.ToString(CultureInfo.InvariantCulture)} {eventLabel} decision receipt(s) could not be saved; private details omitted");
    }

    private async Task<bool> ReconcileNativeMailReminderScheduleAsync(
        CancellationToken cancellationToken, Func<bool>? ownsEditorEffect = null)
    {
        async Task PublishAsync(Action action)
        {
            void Owned()
            {
                if (ownsEditorEffect is null || ownsEditorEffect()) action();
            }
            if (ownsEditorEffect is null) Owned();
            else await PublishNotificationEditorOnActorAsync(Owned);
        }
        // Preserve the ordinary sibling's original front-door native admission.
        // The new Calendar owner may close before an already-admitted editor
        // operation resumes, but it must not veto that older follow-up.
        var nativeIntegrationAtEntry = AllowsAppEffect(TapalAppEffect.NativeIntegration);
        // The new deadline branch belongs to the existing root-owned action
        // drain even when it can only publish a held status. Generic RelayCommand
        // callers do not themselves provide a named shutdown-joined Task.
        var deadlineObservation = new ReplyWatchDeadlineReconciliationObservation();
        var retainedFailures = new List<Exception>(3);
        var deadlineAdmitted = false;
        try
        {
            var ownedDeadline = StartCalendarEditMutationOwned(async () =>
            {
                deadlineAdmitted = true;
                try
                {
                    if (!nativeIntegrationAtEntry)
                    {
                        // Earlier accepted generations remain protected; an
                        // unavailable native owner cannot prove cancellation.
                        await PublishAsync(() =>
                        {
                            mailReplyWatchDeadlineStatusKey = "mail.awaiting.deadline-native-held";
                            OnPropertyChanged(nameof(HasAwaitingDeadlineNotificationStatus));
                            OnPropertyChanged(nameof(AwaitingDeadlineNotificationStatus));
                        });
                        return;
                    }
                    deadlineObservation.Full = mailReminderNotificationScheduler
                        .ReconcileReplyWatchDeadlinesAsync(deadlineObservation, cancellationToken);
                    var deadlines = await deadlineObservation.Full;
                    await PublishAsync(() =>
                    {
                        mailReplyWatchDeadlineStatusKey = deadlines.WaitingCount == 0 && deadlines.Reconciled
                            ? null : deadlines.Reconciled
                                ? deadlines.ScheduledCount > 0 ? "mail.awaiting.deadline-native-scheduled" :
                                    "mail.awaiting.deadline-native-local"
                                : "mail.awaiting.deadline-native-held";
                        OnPropertyChanged(nameof(HasAwaitingDeadlineNotificationStatus));
                        OnPropertyChanged(nameof(AwaitingDeadlineNotificationStatus));
                    });
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                catch (Exception originalFailure) when (IsNotificationDispatchFailure(originalFailure))
                {
                    // This producer remains the original root-owned Full task.
                    // Keep its lower failure even if held-status presentation
                    // succeeds, and preserve a second presentation failure too.
                    try
                    {
                        await PublishAsync(() =>
                        {
                            mailReplyWatchDeadlineStatusKey = deadlineObservation.Attempts.Any(KnownAcceptedDeadlineNative)
                                ? "mail.awaiting.deadline-native-returned-held" : "mail.awaiting.deadline-native-held";
                            OnPropertyChanged(nameof(HasAwaitingDeadlineNotificationStatus));
                            OnPropertyChanged(nameof(AwaitingDeadlineNotificationStatus));
                        });
                    }
                    catch (Exception presentationFailure)
                    {
                        throw new AggregateException(originalFailure, presentationFailure);
                    }
                    throw;
                }
            });
            await ownedDeadline;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception exception)
        {
            // The owning action already retained its actual failed Full task;
            // this caller also keeps that result while joining the ordinary
            // reminder sibling below.
            retainedFailures.Add(exception);
        }
        if (!nativeIntegrationAtEntry)
        {
            // Preserve the old early return when native integration was absent
            // at the original call. Do not hide an admitted action's failure.
            if (retainedFailures.Count == 1)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(retainedFailures[0]).Throw();
            if (retainedFailures.Count > 1) throw new AggregateException(retainedFailures);
            return false;
        }
        // If the new Calendar admission closed, it started neither deadline
        // native work nor a presentation tail. The ordinary sibling still runs
        // under its own previously admitted parent and existing extent policy.
        var complete = false;
        try
        {
            var result = await mailReminderNotificationScheduler.ReconcileAsync(cancellationToken);
            complete = result.Reconciled && result.NativeHandoffFailureCount == 0 &&
                result.CapacityHeldCount == 0 &&
                (result.AuthorizationStatus is NotificationAuthorizationStatus.Authorized or
                    NotificationAuthorizationStatus.Provisional or
                    NotificationAuthorizationStatus.Ephemeral || result.OpenReminderCount == 0);
            await PublishAsync(() =>
            {
                if (!complete)
                {
                    MailReminderNotificationStatus = result.Detail;
                    AddAudit("TAPAL", "Native reminder schedule needs attention", "Native reminder scheduling requires review");
                    return;
                }
                MailReminderNotificationStatus = result.ScheduledCount > 0
                    ? $"{CountPhrase(result.ScheduledCount, "future mail reminder is", "future mail reminders are")} scheduled with the operating system for closed-app notification."
                    : result.NativeOwnedDueCount > 0
                        ? $"{CountPhrase(result.NativeOwnedDueCount, "due mail reminder is", "due mail reminders are")} already owned by device notification delivery."
                        : result.Detail;
            });
        }
        catch (OperationCanceledException exception) when (cancellationToken.IsCancellationRequested)
        {
            if (retainedFailures.Count == 0) throw;
            retainedFailures.Add(exception);
        }
        catch (Exception exception) when (IsNotificationDispatchFailure(exception))
        {
            // Preserve the old ordinary-only handled result even when result
            // computation succeeded but the following status callback failed.
            complete = false;
            if (retainedFailures.Count > 0) retainedFailures.Add(exception);
            try { await PublishAsync(() =>
            {
                MailReminderNotificationStatus =
                    "Future reminders remain in Tapal because the device schedule could not be reconciled.";
                AddAudit("TAPAL", "Native reminder schedule failed", exception.GetType().Name);
            }); }
            catch (Exception presentationFailure) { retainedFailures.Add(presentationFailure); }
        }
        catch (Exception exception)
        {
            if (retainedFailures.Count == 0) throw;
            retainedFailures.Add(exception);
        }
        if (retainedFailures.Count == 1)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(retainedFailures[0]).Throw();
        if (retainedFailures.Count > 1) throw new AggregateException(retainedFailures);
        return complete && deadlineAdmitted;
    }

    public async Task CheckDueTaskReminderNotificationsAsync(CancellationToken cancellationToken)
    {
        if (!AllowsAppEffect(TapalAppEffect.NativeIntegration)) return;
        if (!Volatile.Read(ref initialized)) return;
        var attempt = BeginTaskReminderPresentationAttempt(isDue: true);
        if (attempt is null) return;
        var nativeResultRecorded = false;
        try
        {
            if (!MayStartTaskReminderNativeEffect(attempt)) return;
            var result = await taskReminderNotificationScheduler.DispatchDueAsync(cancellationToken);
            RecordTaskReminderOutcome(attempt, due: result);
            nativeResultRecorded = true;
            var reloadCurrentTasks = false;
            _ = await PublishTaskReminderOnActorAsync(attempt, () =>
            {
                if (!AuditRetainedTaskReminderOutcomes()) return;
                // The retained aggregate audit above contains the full
                // content-free native/local outcome. Do not append a second
                // audit after an observer could close this owner.
                if (!OwnsTaskReminderPresentation(attempt))
                {
                    TryAnnounceTaskReminderStatus();
                    return;
                }
                // A confirmed delivery can refresh the visible task list even
                // when an unrelated future-schedule review hold stays active.
                reloadCurrentTasks = result.DeliveredCount > 0 && IsTasksInspector;
                // A rejected platform result may carry foreign diagnostic text.
                // Use bounded app copy instead of echoing that result into UI.
                var copy = result.DeliveredCount > 0 || result.DueCount == 0
                    ? result.Detail
                    : "Due task reminder delivery is held or unconfirmed. Review notification permission and local reminder state before retrying.";
                if (!SetTaskReminderStatusFromAttempt(copy, attempt))
                {
                    TryAnnounceTaskReminderStatus();
                    return;
                }
                if (result.DeliveredCount > 0 &&
                    OwnsTaskReminderPresentation(attempt) &&
                    attempt.HeadlineAtIngress == Interlocked.Read(ref forwardStatusAssignmentVersion))
                    SetStatusText("Task reminders notified", assignment =>
                        assignment == attempt.HeadlineAtIngress + 1 &&
                        OwnsTaskReminderPresentation(attempt));
                if (OwnsTaskReminderPresentation(attempt)) NotifyTasksCompanionChanged();
            });
            if (reloadCurrentTasks)
            {
                try
                {
                    _ = await ReloadLocalTasksAsync(cancellationToken,
                        () => OwnsTaskReminderPresentation(attempt) && IsTasksInspector);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                { /* Delivery is confirmed even when its optional list refresh is canceled. */ }
                catch (Exception error) when (IsExpectedLocalTaskException(error))
                { /* The list owner retains its separate review/loading state. */ }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (!nativeResultRecorded)
                RecordTaskReminderOutcome(attempt, failureKind: nameof(OperationCanceledException));
            HoldTaskReminderPresentation(attempt);
            _ = await PublishTaskReminderOnActorAsync(attempt, () =>
            {
                if (!AuditRetainedTaskReminderOutcomes()) return;
                TryAnnounceTaskReminderStatus();
            });
            throw;
        }
        catch (Exception exception) when (
            IsNotificationDispatchFailure(exception) || IsExpectedLocalTaskException(exception))
        {
            if (!nativeResultRecorded)
                RecordTaskReminderOutcome(attempt, failureKind: exception.GetType().Name);
            HoldTaskReminderPresentation(attempt);
            _ = await PublishTaskReminderOnActorAsync(attempt, () =>
            {
                if (!AuditRetainedTaskReminderOutcomes()) return;
                TryAnnounceTaskReminderStatus();
            });
        }
        finally
        {
            EndTaskReminderPresentationAttempt(attempt);
        }
    }

    private async Task<bool> ReconcileNativeTaskReminderScheduleAsync(
        CancellationToken cancellationToken, Func<bool>? ownsEditorEffect = null,
        bool committedPolicyEffect = false)
    {
        if (!AllowsAppEffect(TapalAppEffect.NativeIntegration)) return false;
        var attempt = BeginTaskReminderPresentationAttempt(
            isDue: false, committedPolicyEffect: committedPolicyEffect);
        if (attempt is null)
        {
            // A policy write may already be committed when close begins. Its
            // admitted editor owner still joins the native effect even though
            // this reminder view can no longer accept a status publication.
            MarkUnpresentedTaskReminderEffect();
            if (!committedPolicyEffect) return false;
            TaskReminderScheduleReconciliation? committedResult = null;
            string? failureKind = null;
            try
            {
                committedResult = await taskReminderNotificationScheduler.ReconcileAsync(cancellationToken);
                return IsCompleteTaskReminderReconciliation(committedResult);
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                failureKind = error.GetType().Name;
                throw;
            }
            finally { RecordDetachedTaskReminderOutcome(committedResult, failureKind); }
        }
        try
        {
            if (!MayStartTaskReminderNativeEffect(attempt) && !committedPolicyEffect)
                return false;
            var result = await taskReminderNotificationScheduler.ReconcileAsync(cancellationToken);
            RecordTaskReminderOutcome(attempt, schedule: result);
            var complete = IsCompleteTaskReminderReconciliation(result);
            _ = await PublishTaskReminderOnActorAsync(attempt, () =>
            {
                if (!AuditRetainedTaskReminderOutcomes()) return;
                // The typed aggregate audit includes scheduling, capacity,
                // handoff and receipt outcomes without a second callback.
                if (!OwnsTaskReminderPresentation(attempt) ||
                    !OwnsTaskReminderEditorEffect(ownsEditorEffect))
                {
                    HoldTaskReminderPresentation(attempt);
                    TryAnnounceTaskReminderStatus();
                    return;
                }
                var copy = complete
                    ? result.ScheduledCount > 0
                        ? $"{CountPhrase(result.ScheduledCount, "future task reminder was", "future task reminders were")} accepted for operating-system scheduling; device delivery remains subject to its settings."
                        : result.NativeOwnedDueCount > 0
                            ? $"{CountPhrase(result.NativeOwnedDueCount, "due task reminder is", "due task reminders are")} recorded locally as device-scheduled; Tapal has not verified whether the device still holds the request."
                            : result.Detail
                    : result.Detail;
                if (SetTaskReminderStatusFromAttempt(copy, attempt, ownsEditorEffect,
                        scheduleConfirmed: complete) &&
                    OwnsTaskReminderEditorEffect(ownsEditorEffect) &&
                    OwnsTaskReminderPresentation(attempt))
                    NotifyTasksCompanionChanged();
            });
            return complete;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            RecordTaskReminderOutcome(attempt, failureKind: nameof(OperationCanceledException));
            HoldTaskReminderPresentation(attempt);
            _ = await PublishTaskReminderOnActorAsync(attempt, () =>
            {
                if (!AuditRetainedTaskReminderOutcomes()) return;
                TryAnnounceTaskReminderStatus();
            });
            throw;
        }
        catch (Exception exception) when (
            IsNotificationDispatchFailure(exception) || IsExpectedLocalTaskException(exception))
        {
            RecordTaskReminderOutcome(attempt, failureKind: exception.GetType().Name);
            HoldTaskReminderPresentation(attempt);
            _ = await PublishTaskReminderOnActorAsync(attempt, () =>
            {
                if (!AuditRetainedTaskReminderOutcomes()) return;
                TryAnnounceTaskReminderStatus();
            });
            return false;
        }
        finally { EndTaskReminderPresentationAttempt(attempt); }
    }

    private static bool IsCompleteTaskReminderReconciliation(TaskReminderScheduleReconciliation result) =>
        result.Reconciled && result.NativeHandoffFailureCount == 0 &&
        result.CapacityHeldCount == 0 &&
        (result.AuthorizationStatus is NotificationAuthorizationStatus.Authorized or
            NotificationAuthorizationStatus.Provisional or
            NotificationAuthorizationStatus.Ephemeral || result.OpenReminderCount == 0);

    private static bool OwnsTaskReminderEditorEffect(Func<bool>? ownsEditorEffect)
    {
        try { return ownsEditorEffect?.Invoke() != false; }
        catch (Exception error) when (error is not OutOfMemoryException) { return false; }
    }

    private sealed record AccountNotificationFilterResult<T>(
        IReadOnlyList<T> Eligible,
        int HeldCount,
        int ReceiptFailures);

    private sealed record CleanupNotificationAccounts(
        ILookup<string, StoredImapSmtpAccount> Configured, ILookup<string, MailAccount> Local);

    private async Task<CleanupNotificationAccounts?> ReadCleanupNotificationAccountsAsync(
        CancellationToken token, MailFollowupOrigin witness)
    {
        if (!await AdmitMailRefreshFollowupAsync(witness)) return null;
        var configured = (await accountConfigurationStore.ListAsync(token))
            .ToLookup(account => account.AccountId, StringComparer.Ordinal);
        if (!await AdmitMailRefreshFollowupAsync(witness)) return null;
        var local = (await queryService.ListAccountsAsync(token))
            .ToLookup(account => account.Id, StringComparer.Ordinal);
        return await AdmitMailRefreshFollowupAsync(witness) ? new(configured, local) : null;
    }

    private static bool CurrentCleanupSourceMatches(CleanupOutcomeNotificationCandidate candidate,
        CleanupNotificationAccounts accounts)
    {
        if (!candidate.UsesCurrentActions) return true;
        if (candidate.CurrentSourceScope is not { } scope || candidate.AccountIds is not { Count: 1 } ||
            candidate.AccountIds[0] != scope.AccountId) return false;
        var local = accounts.Local[scope.AccountId].Take(2).ToArray();
        if (local.Length != 1 || local[0].AccountIncarnationId != scope.ExpectedAccountIncarnationId ||
            local[0].ProviderKind != scope.ExpectedProviderKind) return false;
        var configured = accounts.Configured[scope.AccountId].Take(2).ToArray();
        if (configured.Length == 0) return IsImportedLocalSource(scope.ExpectedProviderKind);
        if (configured.Length != 1 || configured[0].AccountIncarnationId != scope.ExpectedAccountIncarnationId)
            return false;
        return scope.ExpectedProviderKind switch
        {
            MailProviderKind.Gmail => configured[0].ProviderProfileId == "gmail",
            MailProviderKind.MicrosoftGraph => configured[0].ProviderProfileId == "microsoft-graph",
            MailProviderKind.ImapSmtp => configured[0].ProviderProfileId is not ("gmail" or "microsoft-graph"),
            _ => false
        };
    }

    private async Task<bool> QualifyCurrentCleanupNotificationScopesAsync(
        IReadOnlyCollection<CleanupOutcomeNotificationCandidate> candidates,
        CancellationToken token, MailFollowupOrigin witness)
    {
        var accounts = await ReadCleanupNotificationAccountsAsync(token, witness);
        return accounts is not null && candidates.All(candidate => CurrentCleanupSourceMatches(candidate, accounts));
    }

    private async Task<AccountNotificationFilterResult<CleanupOutcomeNotificationCandidate>?>
        FilterCleanupOutcomeNotificationCandidatesAsync(
            IReadOnlyCollection<CleanupOutcomeNotificationCandidate> candidates,
            NotificationPreferences preferences,
            NotificationAuthorizationStatus authorizationStatus,
            CancellationToken cancellationToken,
            MailFollowupOrigin refreshWitness)
    {
        // Fresh again after dedupe/preferences/authorization awaits. The
        // earlier whole-pass qualification never grants later delivery.
        var accounts = await ReadCleanupNotificationAccountsAsync(cancellationToken, refreshWitness);
        if (accounts is null) return null;
        var configuredAccounts = accounts.Configured;
        var localAccounts = accounts.Local;
        var eligible = new List<CleanupOutcomeNotificationCandidate>(candidates.Count);
        var heldCount = 0;
        var receiptFailures = 0;

        foreach (var candidate in candidates)
        {
            if (!await AdmitMailRefreshFollowupAsync(refreshWitness)) return null;
            var sourceAccountIds = candidate.AccountIds;
            var scopeUnverified = !CurrentCleanupSourceMatches(candidate, accounts);
            if (sourceAccountIds is { Count: > 0 })
            {
                scopeUnverified |= sourceAccountIds.Any(string.IsNullOrWhiteSpace) ||
                    sourceAccountIds.Distinct(StringComparer.Ordinal).Count() !=
                    sourceAccountIds.Count;
            }
            else scopeUnverified = true;

            var policyHeld = false;
            if (!scopeUnverified)
            {
                foreach (var accountId in sourceAccountIds!)
                {
                    var matchingLocalAccounts = localAccounts[accountId].Take(2).ToArray();
                    if (matchingLocalAccounts.Length != 1)
                    {
                        scopeUnverified = true;
                        continue;
                    }

                    var localAccount = matchingLocalAccounts[0];
                    if (!localAccount.IsEnabled)
                    {
                        policyHeld = true;
                        continue;
                    }

                    var matchingConfiguredAccounts = configuredAccounts[accountId].Take(2).ToArray();
                    if (matchingConfiguredAccounts.Length > 1)
                    {
                        scopeUnverified = true;
                        continue;
                    }

                    if (matchingConfiguredAccounts.Length == 0)
                    {
                        // Imported/local mail can follow global settings; a live
                        // provider account without configuration has no current
                        // account-policy witness for this old batch.
                        if (!IsImportedLocalSource(localAccount.ProviderKind))
                        {
                            scopeUnverified = true;
                            continue;
                        }

                        if (!NotificationAccountPolicy.Allows(
                                NotificationAccountPolicy.UseGlobal,
                                preferences.FocusMode,
                                NotificationAccountPolicy.UseGlobal,
                                NotificationPolicyCategory.CleanupSummary))
                            policyHeld = true;
                        continue;
                    }

                    var configuredAccount = matchingConfiguredAccounts[0];
                    if (configuredAccount.PendingRemoval is not null ||
                        configuredAccount.SyncPolicy?.IsEnabled == false)
                    {
                        policyHeld = true;
                        continue;
                    }

                    if (!IsKnownAccountNotificationMode(configuredAccount.NotificationMode) ||
                        !IsKnownAccountNotificationMode(configuredAccount.FocusNotificationMode))
                    {
                        scopeUnverified = true;
                        continue;
                    }

                    if (!NotificationAccountPolicy.Allows(
                            configuredAccount.NotificationMode,
                            preferences.FocusMode,
                            configuredAccount.FocusNotificationMode,
                            NotificationPolicyCategory.CleanupSummary))
                        policyHeld = true;
                }
            }

            if (!scopeUnverified && !policyHeld)
            {
                eligible.Add(candidate);
                continue;
            }

            heldCount++;
            if (!await AdmitMailRefreshFollowupAsync(refreshWitness)) return null;
            if (!await RecordNotificationReceiptAsync(
                    CleanupOutcomeEventKey(candidate),
                    NotificationPolicyCategory.CleanupSummary,
                    "clean",
                    preferences,
                    NotificationReceiptStatus.Suppressed,
                    scopeUnverified
                        ? NotificationReceiptReasonCode.AccountScopeUnverified
                        : NotificationReceiptReasonCode.AccountPolicy,
                    authorizationStatus,
                    userInitiated: false,
                    cancellationToken))
            {
                receiptFailures++;
            }
        }

        if (!await AdmitMailRefreshFollowupAsync(refreshWitness)) return null;
        return new AccountNotificationFilterResult<CleanupOutcomeNotificationCandidate>(
            eligible, heldCount, receiptFailures);
    }

    private static bool IsKnownAccountNotificationMode(string? mode) =>
        mode?.Trim() is NotificationAccountPolicy.UseGlobal or
            NotificationAccountPolicy.PriorityOnly or NotificationAccountPolicy.Quiet;

    private async Task<AccountNotificationFilterResult<T>> FilterAccountNotificationCandidatesAsync<T>(
        IReadOnlyCollection<T> candidates,
        Func<T, IReadOnlyCollection<string>> accountIds,
        Func<T, string> eventKey,
        NotificationPolicyCategory category,
        string route,
        NotificationPreferences preferences,
        NotificationAuthorizationStatus authorizationStatus,
        CancellationToken cancellationToken)
    {
        var configuredAccounts = (await accountConfigurationStore.ListAsync(cancellationToken))
            .ToDictionary(account => account.AccountId, StringComparer.Ordinal);
        var enabledLocalAccountIds = (await queryService.ListAccountsAsync(cancellationToken))
            .Where(account => account.IsEnabled &&
                !LegacySampleMailboxIdentity.IsReservedAccountId(account.Id))
            .Select(account => account.Id)
            .ToHashSet(StringComparer.Ordinal);
        var eligible = new List<T>(candidates.Count);
        var heldCount = 0;
        var receiptFailures = 0;

        foreach (var candidate in candidates)
        {
            var rawAccountIds = accountIds(candidate).ToArray();
            if (rawAccountIds.Length > 0 && rawAccountIds.Any(string.IsNullOrWhiteSpace))
            {
                heldCount++;
                if (!await RecordNotificationReceiptAsync(
                        eventKey(candidate), category, route, preferences,
                        NotificationReceiptStatus.Suppressed,
                        NotificationReceiptReasonCode.AccountScopeUnverified,
                        authorizationStatus, userInitiated: false, cancellationToken))
                    receiptFailures++;
                continue;
            }
            var candidateAccountIds = rawAccountIds
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            if (candidateAccountIds.Any(LegacySampleMailboxIdentity.IsReservedAccountId))
            {
                heldCount++;
                if (!await RecordNotificationReceiptAsync(
                        eventKey(candidate), category, route, preferences,
                        NotificationReceiptStatus.Suppressed,
                        NotificationReceiptReasonCode.AccountScopeUnverified,
                        authorizationStatus, userInitiated: false, cancellationToken))
                    receiptFailures++;
                continue;
            }
            if (candidateAccountIds.Length == 0)
            {
                eligible.Add(candidate);
                continue;
            }

            var hasUnknownAccountPolicy = false;
            var enabledPolicies = new List<(bool IsEnabled, string Mode, string FocusMode)>(candidateAccountIds.Length);
            foreach (var id in candidateAccountIds)
            {
                if (configuredAccounts.TryGetValue(id, out var configured))
                {
                    if (configured.PendingRemoval is not null || configured.SyncPolicy?.IsEnabled == false)
                        continue;
                    if (!IsKnownAccountNotificationMode(configured.NotificationMode) ||
                        !IsKnownAccountNotificationMode(configured.FocusNotificationMode))
                    {
                        hasUnknownAccountPolicy = true;
                        continue;
                    }
                    enabledPolicies.Add((true, configured.NotificationMode, configured.FocusNotificationMode));
                }
                else if (enabledLocalAccountIds.Contains(id))
                {
                    enabledPolicies.Add((true, NotificationAccountPolicy.UseGlobal, NotificationAccountPolicy.UseGlobal));
                }
            }
            if (hasUnknownAccountPolicy && enabledPolicies.Count == 0)
            {
                heldCount++;
                if (!await RecordNotificationReceiptAsync(
                        eventKey(candidate), category, route, preferences,
                        NotificationReceiptStatus.Suppressed,
                        NotificationReceiptReasonCode.AccountScopeUnverified,
                        authorizationStatus, userInitiated: false, cancellationToken))
                    receiptFailures++;
                continue;
            }
            if (enabledPolicies.Count == 0)
            {
                continue;
            }

            if (enabledPolicies.Any(policy => NotificationAccountPolicy.Allows(
                    policy.Mode,
                    preferences.FocusMode,
                    policy.FocusMode,
                    category)))
            {
                eligible.Add(candidate);
                continue;
            }

            heldCount++;
            if (!await RecordNotificationReceiptAsync(
                    eventKey(candidate),
                    category,
                    route,
                    preferences,
                    NotificationReceiptStatus.Suppressed,
                    NotificationReceiptReasonCode.AccountPolicy,
                    authorizationStatus,
                    userInitiated: false,
                    cancellationToken))
            {
                receiptFailures++;
            }
        }

        return new AccountNotificationFilterResult<T>(eligible, heldCount, receiptFailures);
    }
}
