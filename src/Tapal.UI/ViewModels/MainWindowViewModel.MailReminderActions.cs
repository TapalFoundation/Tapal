using System.Globalization;
using CommunityToolkit.Mvvm.Input;
using Tapal.App.Services;
using Tapal.Core.Domain;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private bool CanChangeLocalMailReminders() =>
        AllowsAppEffect(TapalAppEffect.PersonalInformation);

    private static string BuildMailReminderDefaultsStatus(MailReminderPreferences preferences) =>
        $"Snooze defaults to {preferences.SnoozeDelayDays} day(s); follow-up defaults to {preferences.FollowUpDelayDays} day(s).";

    private async Task ReloadMailRemindersAsync(
        CancellationToken cancellationToken,
        MailReminder? savedReminder = null,
        long? selectSavedIfRevisionUnchanged = null)
    {
        var selectionBeforeLoad = SelectedMailReminder;
        var revisionBeforeLoad = Volatile.Read(ref mailReminderSelectionRevision);
        IReadOnlyList<MailReminder> reminders;
        try
        {
            reminders = await mailReminderService.ListOpenAsync(cancellationToken);
        }
        catch (Exception exception) when (
            exception is InvalidDataException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            MailReminders.Clear();
            SelectedMailReminder = null;
            MailReminderNotificationStatus =
                "Private mail reminders could not be authenticated. The original file was retained for support review.";
            AddAudit("TAPAL", "Mail reminders held", exception.GetType().Name);
            NotifyConnectedDailyBriefChanged();
            return;
        }

        // Read the live selection after storage returns. A Settings row chosen
        // while this load waited owns the next selection, not an older row ID.
        var currentSelection = SelectedMailReminder;
        var revisionAtPublication = Volatile.Read(ref mailReminderSelectionRevision);
        MailReminders.Clear();
        foreach (var reminder in reminders)
        {
            MailReminders.Add(new MailReminderViewModel(reminder));
        }

        if (savedReminder is not null &&
            selectSavedIfRevisionUnchanged == revisionAtPublication)
        {
            SelectedMailReminder = FindExactOpenMailReminder(
                MailReminderSnapshot.Capture(savedReminder), savedReminder.AccountId, savedReminder.MessageId);
        }
        else if (currentSelection is not null)
        {
            SelectedMailReminder = FindExactOpenMailReminder(
                currentSelection.Snapshot, currentSelection.AccountId, currentSelection.MessageId);
        }
        else
        {
            SelectedMailReminder = revisionBeforeLoad == revisionAtPublication && selectionBeforeLoad is null
                ? MailReminders.FirstOrDefault()
                : null;
        }
        NotifyConnectedDailyBriefChanged();
        await RefreshSelectedMessageReminderStatusAsync(cancellationToken);
        await RefreshNotificationBadgeAsync(cancellationToken);
    }

    private MailReminderViewModel? FindExactOpenMailReminder(
        MailReminderSnapshot snapshot, string accountId, string messageId)
    {
        var matches = MailReminders.Where(reminder =>
                reminder.Snapshot == snapshot &&
                string.Equals(reminder.AccountId, accountId, StringComparison.Ordinal) &&
                string.Equals(reminder.MessageId, messageId, StringComparison.Ordinal))
            .Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }

    private sealed record ReminderMessageIntent(string Id, string AccountId, string Subject, string Sender);

    private sealed record ReminderActionIntent(
        ReminderMessageIntent? Message,
        string SnoozeDelayDays,
        string FollowUpDelayDays,
        string FollowUpNote,
        long SelectedReminderRevision,
        OriginalMailReminderAdmission? OriginalSource);

    private ReminderActionIntent CaptureReminderActionIntent()
    {
        var selected = SelectedMessage;
        return new ReminderActionIntent(
            selected is null
                ? null
                : new ReminderMessageIntent(selected.Id, selected.AccountId, selected.Subject, selected.Sender),
            ReminderDelayDays,
            FollowUpDelayDays,
            FollowUpNote,
            Volatile.Read(ref mailReminderSelectionRevision),
            CaptureOriginalMailReminderAdmission());
    }

    private bool IsSelectedReminderMessage(ReminderMessageIntent? message) =>
        message is not null && SelectedMessage is { } selected &&
        string.Equals(selected.Id, message.Id, StringComparison.Ordinal) &&
        string.Equals(selected.AccountId, message.AccountId, StringComparison.Ordinal);

    [RelayCommand(CanExecute = nameof(CanCreateMailRemindersFromCurrentDefaults))]
    private Task SnoozeSelectedMessageAsync() => !CanCreateMailRemindersFromCurrentDefaults()
        ? Task.CompletedTask : SaveObservedMessageReminderAsync(CaptureReminderActionIntent(), MailReminderKind.Snooze);

    [RelayCommand(CanExecute = nameof(CanCreateMailRemindersFromCurrentDefaults))]
    private Task AddFollowUpReminderAsync() => !CanCreateMailRemindersFromCurrentDefaults()
        ? Task.CompletedTask : SaveObservedMessageReminderAsync(CaptureReminderActionIntent(), MailReminderKind.FollowUp);

    private async Task SaveObservedMessageReminderAsync(ReminderActionIntent intent, MailReminderKind kind)
    {
        if (!CanCreateMailRemindersFromCurrentDefaults()) return;
        var isSnooze = kind == MailReminderKind.Snooze;
        if (!TryReadReminderDelay(
                isSnooze ? intent.SnoozeDelayDays : intent.FollowUpDelayDays,
                isSnooze ? "snooze" : "follow-up", out var days,
                intent.Message is null ? SelectedMessage is null : IsSelectedReminderMessage(intent.Message)))
        {
            return;
        }

        await RunOriginalMailReminderSaveAsync(intent, kind,
            DateTimeOffset.UtcNow.AddDays(days),
            isSnooze
                ? $"Snoozed for {days} day(s)"
                : string.IsNullOrWhiteSpace(intent.FollowUpNote) ? "Follow up" : intent.FollowUpNote);
    }

    [RelayCommand(CanExecute = nameof(CanChangeLocalMailReminders))]
    private Task CompleteSelectedReminderAsync() =>
        CompleteObservedReminderAsync(SelectedMailReminder);

    private async Task CompleteObservedReminderAsync(MailReminderViewModel? reminder)
    {
        if (!CanChangeLocalMailReminders()) return;
        // Capture the Settings row when the command or native action is
        // admitted, before any queued native action waits on its shared lock.
        if (reminder is null)
        {
            SelectedMessageReminderStatus = "No open reminder is selected.";
            StatusText = "No reminder selected";
            return;
        }

        bool completed;
        try
        {
            completed = await mailReminderService.CompleteObservedAsync(
                reminder.Snapshot, reminder.AccountId, reminder.MessageId, CancellationToken.None);
        }
        catch (Exception exception) when (IsPrivateDocumentFailure(exception))
        {
            ShowMailReminderCompletionStorageFailure(exception);
            return;
        }
        if (!completed)
        {
            SelectedMessageReminderStatus = "The selected reminder changed. Refresh Reminders and choose its current row before retrying.";
            StatusText = "Reminder changed";
            return;
        }

        await PublishCompletedMailReminderAsync(reminder.Subject);
    }

    [RelayCommand(CanExecute = nameof(CanChangeLocalMailReminders))]
    private Task CompleteSelectedMessageReminderAsync()
    {
        if (!CanChangeLocalMailReminders()) return Task.CompletedTask;
        // Even a held first admission describes the original click, never a
        // later B selection reached while a callback or actor turn settles.
        var row = selectedMessage;
        var account = BoundedMailReminderReviewText(row?.AccountId, 96);
        var subject = BoundedMailReminderReviewText(row?.Subject, 160);
        var sender = BoundedMailReminderReviewText(row?.Sender, 96);
        var statusIntent = Volatile.Read(ref selectedMessageReminderStatusIntentRevision);
        return RunOriginalMailReminderCompletionAsync(
            CaptureOriginalMailReminderAdmission(), account, subject, sender,
            statusIntent);
    }

    private void ShowMailReminderCompletionStorageFailure(Exception exception)
    {
        SelectedMessageReminderStatus =
            "The private reminder could not be changed because secure local storage needs attention.";
        StatusText = "Reminder not changed";
        AddAudit("TAPAL", "Mail reminder completion held", exception.GetType().Name);
    }

    private async Task PublishCompletedMailReminderAsync(string subject)
    {
        await ReloadMailRemindersAsync(CancellationToken.None);
        await ReconcileNativeMailReminderScheduleAsync(CancellationToken.None);
        SelectedMessageReminderStatus = $"Completed reminder for {subject}.";
        StatusText = "Reminder completed";
        AddAudit("User", "Reminder completed", "One message reminder");
    }

    private async Task RefreshSelectedMessageReminderStatusAsync(CancellationToken cancellationToken)
    {
        // Pin ingress before the first actor wait. A queued A refresh cannot
        // capture B after a selection callback or an equal-value choice.
        var selected = selectedMessage;
        var rowSummary = selected?.SummaryRevision ?? 0;
        var rowAccountId = selected?.AccountId;
        var rowMessageId = selected?.Id;
        var rowIncarnation = selected?.Summary.LocalIncarnationToken;
        var rowIntent = selectedMessageSetterRevision;
        var rowStorage = selectedMessageStorageRevision;
        var accountSetter = selectedAccountSetterRevision;
        var accountIntent = selectedAccountSelectionIntentRevision;
        var account = selectedAccount;
        var detailIntent = selectedMessageDetailSetterRevision;
        var detailStorage = selectedMessageDetailStorageRevision;
        var detail = selectedMessageDetail;
        var readerGeneration = mailWorkspaceSession.ReaderGeneration;
        var contentGeneration = mailContentPresentationLeaseGate.Generation;
        var viewGeneration = mailWorkspaceSession.ViewGeneration;
        var loadGeneration = mailWorkspaceSession.LoadGeneration;
        var statusIntent = Volatile.Read(ref selectedMessageReminderStatusIntentRevision);
        OriginalMailReminderAdmission? original = null;
        bool OwnsIngressSource() => !disposed &&
            statusPresentationActor is not { IsCurrentActor: false } &&
            ReferenceEquals(selectedMessage, selected) &&
            (selected is null ||
                selected.SummaryRevision == rowSummary &&
                string.Equals(selected.AccountId, rowAccountId, StringComparison.Ordinal) &&
                string.Equals(selected.Id, rowMessageId, StringComparison.Ordinal) &&
                string.Equals(selected.Summary.LocalIncarnationToken,
                    rowIncarnation, StringComparison.Ordinal)) &&
            selectedMessageSetterRevision == rowIntent &&
            selectedMessageStorageRevision == rowStorage &&
            selectedAccountSetterRevision == accountSetter &&
            selectedAccountSelectionIntentRevision == accountIntent &&
            ReferenceEquals(selectedAccount, account) &&
            selectedMessageDetailSetterRevision == detailIntent &&
            selectedMessageDetailStorageRevision == detailStorage &&
            ReferenceEquals(selectedMessageDetail, detail) &&
            mailWorkspaceSession.ReaderGeneration == readerGeneration &&
            mailContentPresentationLeaseGate.Generation == contentGeneration &&
            mailWorkspaceSession.ViewGeneration == viewGeneration &&
            mailWorkspaceSession.LoadGeneration == loadGeneration;
        var captured = await PublishMailContentRefreshProjectionAsync(() =>
        {
            if (!OwnsIngressSource() ||
                Volatile.Read(ref selectedMessageReminderStatusIntentRevision) != statusIntent)
                return false;
            if (selected is null)
                return TrySetOwnedSelectedMessageReminderStatus(
                    "Select a message to add snooze or follow-up reminders.", null,
                    OwnsIngressSource, statusIntent);
            original = CaptureOriginalMailReminderAdmission();
            if (original is null)
                return TrySetOwnedSelectedMessageReminderStatus(
                    "The original message and account are not verified. Refresh before reviewing its reminders.",
                    null, OwnsIngressSource, statusIntent);
            return true;
        }, cancellationToken);
        if (!captured)
        {
            RetainSelectedMessageReminderStatusLookupHold(statusIntent);
            return;
        }
        if (original is null || selected is null) return;
        var messageId = selected.Id;
        var accountId = selected.AccountId;
        bool StillSelected() => OwnsIngressSource() &&
            OwnsOriginalMailReminderAdmission(original) &&
            ReferenceEquals(selectedMessage, selected) &&
            string.Equals(selected.Id, messageId, StringComparison.Ordinal) &&
            string.Equals(selected.AccountId, accountId, StringComparison.Ordinal);

        string status;
        string? lookupFailure = null;
        try
        {
            var matching = (await mailReminderService.ListOpenAsync(cancellationToken))
                .Where(reminder =>
                    string.Equals(reminder.MessageId, messageId, StringComparison.Ordinal) &&
                    string.Equals(reminder.AccountId, accountId, StringComparison.Ordinal))
                .ToArray();
            var exact = matching.Where(reminder =>
                    string.Equals(reminder.AccountIncarnationId,
                        original.Source.AccountIncarnationId, StringComparison.Ordinal) &&
                    string.Equals(reminder.MessageLocalIncarnationToken,
                        original.Source.MessageLocalIncarnationToken, StringComparison.Ordinal))
                .ToArray();
            status = matching.Length != exact.Length
                ? "A same-ID reminder belongs to another or unverified source. Review its exact row in Settings."
                : exact.Length switch
            {
                0 => "No open reminder for this message.",
                1 => $"{exact[0].Kind} due {exact[0].DueAtUtc.ToLocalTime():MMM d, HH:mm}: {exact[0].Note}",
                _ => "Multiple open reminders for this message. Open Reminders in Settings to choose the exact row."
            };
        }
        catch (Exception exception) when (IsPrivateDocumentFailure(exception))
        {
            status = "Private mail reminders could not be authenticated. The original file was retained for support review.";
            lookupFailure = exception.GetType().Name;
        }
        var published = await PublishMailContentRefreshProjectionAsync(() =>
        {
            if (!StillSelected() || !TrySetOwnedSelectedMessageReminderStatus(
                status, original, StillSelected, statusIntent)) return false;
            if (lookupFailure is not null && StillSelected())
                AddAudit("TAPAL", "Message reminder lookup held", lookupFailure);
            return true;
        }, cancellationToken);
        if (!published)
            RetainSelectedMessageReminderStatusLookupHold(statusIntent);
    }

    private bool TryReadReminderDelay(
        string value, string label, out int days, bool reportSelectedMessageStatus = true,
        Func<string, bool>? publishFailure = null)
    {
        if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out days) ||
            days < 1 ||
            days > 365)
        {
            var detail = $"Enter a {label} delay from 1 to 365 days.";
            if (publishFailure is not null)
            {
                _ = publishFailure(detail);
                return false;
            }
            if (reportSelectedMessageStatus)
                SelectedMessageReminderStatus = detail;
            StatusText = "Reminder delay is invalid";
            return false;
        }

        return true;
    }

}
