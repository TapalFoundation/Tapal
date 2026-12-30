using CommunityToolkit.Mvvm.Input;
using Tapal.App.Services;
using Tapal.Core.Domain;
using Tapal.Core.Contracts;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private const int MaximumOriginalMailReminderCompletionOutcomes = 32;
    private readonly object originalMailReminderCompletionGate = new();
    private readonly List<OriginalMailReminderCompletionOutcome> originalMailReminderCompletionOutcomes = [];
    private Task? originalMailReminderCompletionProducer;
    private bool originalMailReminderCompletionClosed;
    private string? originalMailReminderCompletionAdmissionHeld;
    private long originalMailReminderCompletionRevision;
    private long originalMailReminderCompletionAnnouncedRevision;
    private bool originalMailReminderCompletionNotificationDebt;
    private int originalMailReminderCompletionNotificationDepth;

    private sealed class OriginalMailReminderCompletionOutcome(
        long revision, OriginalMailReminderAdmission? admission,
        string account, string subject, string sender, long statusIntent)
    {
        public long Revision { get; } = revision;
        public OriginalMailReminderAdmission? Admission { get; } = admission;
        public string Account { get; } = account;
        public string Subject { get; } = subject;
        public string Sender { get; } = sender;
        public long StatusIntent { get; } = statusIntent;
        public bool MayHaveCompleted { get; set; }
        public ExactMailReminderCompletionResult? Result { get; set; }
        public MailReminderScheduleReconciliation? Schedule { get; set; }
        public bool NativeMayHaveStarted { get; set; }
        public bool Settled { get; set; }
        public string? FailureType { get; set; }
    }

    public bool HasOriginalMailReminderCompletionOutcomes
    {
        get { lock (originalMailReminderCompletionGate) return originalMailReminderCompletionOutcomes.Count != 0; }
    }

    public string OriginalMailReminderCompletionSummary
    {
        get
        {
            lock (originalMailReminderCompletionGate)
            {
                if (originalMailReminderCompletionOutcomes.Count == 0)
                    return originalMailReminderCompletionAdmissionHeld ??
                        "No recent original-message reminder completion needs review.";
                var oldest = originalMailReminderCompletionOutcomes[0];
                var context = $"{oldest.Account}; {oldest.Subject}; from {oldest.Sender}";
                var state = oldest.Result?.Disposition switch
                {
                    ExactMailReminderCompletionDisposition.Completed when oldest.Result?.Reminder is { } reminder =>
                        $"Completed {reminder.Kind} due {reminder.DueAtUtc.ToLocalTime():MMM d, HH:mm} for this original message.",
                    ExactMailReminderCompletionDisposition.HeldSource =>
                        "Nothing was completed: the original account or message lifetime could not be verified.",
                    ExactMailReminderCompletionDisposition.HeldExistingSource =>
                        "Nothing was completed: the same-ID reminder belongs to another or unverified source.",
                    ExactMailReminderCompletionDisposition.Absent =>
                        "No open reminder for this original message was found; nothing was completed.",
                    ExactMailReminderCompletionDisposition.Ambiguous =>
                        "Multiple or invalid reminder identities require exact Settings-row review; nothing was completed.",
                    _ when oldest.MayHaveCompleted =>
                        "The private completion result is unconfirmed; review Reminders before retrying.",
                    _ => "Nothing was completed: original-source admission was held."
                };
                var native = oldest.Result?.Disposition == ExactMailReminderCompletionDisposition.Completed
                    ? oldest.Schedule is { } schedule
                        ? schedule.Reconciled && schedule.NativeHandoffFailureCount == 0 &&
                          schedule.CapacityHeldCount == 0
                            ? " Device schedule reconciliation completed; check device state if needed."
                            : " Device schedule reconciliation needs review."
                        : oldest.NativeMayHaveStarted
                            ? " Device schedule result is unconfirmed."
                            : " Device schedule was not started."
                    : string.Empty;
                return $"Reminder completion result {oldest.Revision}: {context}. {state}{native} " +
                    $"{originalMailReminderCompletionOutcomes.Count - 1} other result(s).";
            }
        }
    }

    private bool TryStartOriginalMailReminderCompletion(
        OriginalMailReminderAdmission? admission,
        string fallbackAccount, string fallbackSubject, string fallbackSender,
        long statusIntent,
        out Task? producer)
    {
        TaskCompletionSource<bool>? start = null;
        lock (originalMailReminderCompletionGate)
        {
            producer = null;
            if (!AllowsAppEffect(TapalAppEffect.PersonalInformation) ||
                disposed || originalMailReminderCompletionClosed) return false;
            if (originalMailReminderCompletionProducer is { IsCompleted: false } ||
                originalMailReminderCompletionOutcomes.Count >= MaximumOriginalMailReminderCompletionOutcomes)
            {
                originalMailReminderCompletionAdmissionHeld =
                    originalMailReminderCompletionOutcomes.Count >= MaximumOriginalMailReminderCompletionOutcomes
                        ? "No reminder completion started: review and acknowledge retained results first."
                        : "No reminder completion started while an earlier completion is settling.";
                originalMailReminderCompletionRevision++;
                originalMailReminderCompletionNotificationDebt = true;
                return false;
            }
            originalMailReminderCompletionAdmissionHeld = null;
            start = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var account = admission is null
                ? "Unverified original account " +
                  fallbackAccount
                : BoundedMailReminderReviewText(admission.AccountName, 72) +
                  " <" + BoundedMailReminderReviewText(admission.AccountAddress, 96) +
                  "> (" + BoundedMailReminderReviewText(admission.Source.AccountId, 96) + ")";
            var outcome = new OriginalMailReminderCompletionOutcome(
                checked(++originalMailReminderCompletionRevision), admission, account,
                admission is null ? fallbackSubject :
                    BoundedMailReminderReviewText(admission.Subject, 160),
                admission is null ? fallbackSender :
                    BoundedMailReminderReviewText(admission.Sender, 96),
                statusIntent);
            originalMailReminderCompletionOutcomes.Add(outcome);
            originalMailReminderCompletionNotificationDebt = true;
            producer = ExecuteOriginalMailReminderCompletionAsync(outcome, start.Task);
            originalMailReminderCompletionProducer = producer;
        }
        start!.TrySetResult(true);
        return true;
    }

    private Task RunOriginalMailReminderCompletionAsync(
        OriginalMailReminderAdmission? admission,
        string fallbackAccount, string fallbackSubject, string fallbackSender,
        long statusIntent) =>
        TryStartOriginalMailReminderCompletion(admission,
            fallbackAccount, fallbackSubject, fallbackSender, statusIntent,
            out var producer)
            ? producer!
            : AnnounceOriginalMailReminderCompletionAdmissionHoldAsync();

    private async Task AnnounceOriginalMailReminderCompletionAdmissionHoldAsync()
    {
        try { await PublishOriginalMailReminderCompletionOutcomeAsync().ConfigureAwait(false); }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine(
                $"Mail reminder completion admission notice held: {error.GetType().Name}");
        }
    }

    private void UpdateOriginalMailReminderCompletionOutcome(
        OriginalMailReminderCompletionOutcome outcome,
        Action<OriginalMailReminderCompletionOutcome> update)
    {
        lock (originalMailReminderCompletionGate)
        {
            if (!originalMailReminderCompletionOutcomes.Contains(outcome)) return;
            update(outcome);
            originalMailReminderCompletionRevision++;
            originalMailReminderCompletionNotificationDebt = true;
        }
    }

    private async Task ExecuteOriginalMailReminderCompletionAsync(
        OriginalMailReminderCompletionOutcome outcome, Task startGate)
    {
        await startGate.ConfigureAwait(false);
        var admission = outcome.Admission;
        try
        {
            if (admission is null ||
                localStore is not IMailSourceLifetimeVerificationService verifier)
            {
                UpdateOriginalMailReminderCompletionOutcome(outcome, item =>
                    item.Result = new(ExactMailReminderCompletionDisposition.HeldSource, null));
                return;
            }
            Task<ExactMailReminderCompletionResult>? completionTask = null;
            try
            {
                _ = await PublishMailContentRefreshProjectionAsync(() =>
                {
                    lock (originalMailReminderCompletionGate)
                    {
                        if (originalMailReminderCompletionClosed ||
                            !OwnsOriginalMailReminderAdmission(admission)) return false;
                        outcome.MayHaveCompleted = true;
                        originalMailReminderCompletionRevision++;
                        originalMailReminderCompletionNotificationDebt = true;
                        completionTask = mailReminderService.CompleteSoleOpenForOriginalSourceAsync(
                            admission.Source, verifier, CancellationToken.None);
                        return true;
                    }
                }, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                if (completionTask is null)
                    UpdateOriginalMailReminderCompletionOutcome(outcome, item =>
                        item.FailureType = error.GetType().Name);
            }
            if (completionTask is null)
            {
                UpdateOriginalMailReminderCompletionOutcome(outcome, item =>
                    item.Result = new(ExactMailReminderCompletionDisposition.HeldSource, null));
                return;
            }

            ExactMailReminderCompletionResult result;
            try { result = await completionTask.ConfigureAwait(false); }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                UpdateOriginalMailReminderCompletionOutcome(outcome, item =>
                    item.FailureType = error.GetType().Name);
                return;
            }
            if (result is null || result.Disposition == ExactMailReminderCompletionDisposition.Completed &&
                (result.Reminder is not { IsCompleted: true } reminder ||
                 string.IsNullOrWhiteSpace(reminder.Id) ||
                 !string.Equals(reminder.AccountId, admission.Source.AccountId, StringComparison.Ordinal) ||
                 !string.Equals(reminder.AccountIncarnationId, admission.Source.AccountIncarnationId, StringComparison.Ordinal) ||
                 !string.Equals(reminder.MessageId, admission.Source.MessageId, StringComparison.Ordinal) ||
                 !string.Equals(reminder.MessageLocalIncarnationToken,
                    admission.Source.MessageLocalIncarnationToken, StringComparison.Ordinal)))
            {
                UpdateOriginalMailReminderCompletionOutcome(outcome, item =>
                    item.FailureType = "UnconfirmedTypedResult");
                return;
            }
            UpdateOriginalMailReminderCompletionOutcome(outcome, item =>
            {
                item.Result = result;
                item.NativeMayHaveStarted =
                    result.Disposition == ExactMailReminderCompletionDisposition.Completed;
            });
            if (result.Disposition != ExactMailReminderCompletionDisposition.Completed) return;
            try
            {
                var schedule = await mailReminderNotificationScheduler
                    .ReconcileAsync(CancellationToken.None).ConfigureAwait(false);
                UpdateOriginalMailReminderCompletionOutcome(outcome, item => item.Schedule = schedule);
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                UpdateOriginalMailReminderCompletionOutcome(outcome, item =>
                    item.FailureType = error.GetType().Name);
            }
        }
        finally
        {
            UpdateOriginalMailReminderCompletionOutcome(outcome, item => item.Settled = true);
            await TryPublishOriginalMailReminderCompletionInlineStatusAsync(outcome)
                .ConfigureAwait(false);
            try { await PublishOriginalMailReminderCompletionOutcomeAsync().ConfigureAwait(false); }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                System.Diagnostics.Debug.WriteLine(
                    $"Mail reminder completion outcome notification held: {error.GetType().Name}");
            }
        }
    }

    private async Task TryPublishOriginalMailReminderCompletionInlineStatusAsync(
        OriginalMailReminderCompletionOutcome outcome)
    {
        var admission = outcome.Admission;
        if (admission is null || outcome.Result is null) return;
        var status = outcome.Result.Disposition switch
        {
            ExactMailReminderCompletionDisposition.Completed =>
                "Completed the reminder for this original message. Refresh Reminders in Settings for the current list.",
            ExactMailReminderCompletionDisposition.Absent =>
                "No open reminder for this original message. Refresh Reminders in Settings to review its current list.",
            ExactMailReminderCompletionDisposition.HeldExistingSource =>
                "A same-ID reminder belongs to another or unverified source. Review its exact row in Settings.",
            ExactMailReminderCompletionDisposition.Ambiguous =>
                "Ambiguous reminder identities need exact Settings-row review. Nothing was completed.",
            _ => "The original account or message changed. Nothing was completed."
        };
        try
        {
            _ = await PublishMailContentRefreshProjectionAsync(() =>
                OwnsOriginalMailReminderAdmission(admission) &&
                TrySetOwnedSelectedMessageReminderStatus(status, admission,
                    () => OwnsOriginalMailReminderAdmission(admission),
                    outcome.StatusIntent), CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine(
                $"Original reminder completion status held: {error.GetType().Name}");
        }
    }

    private async Task PublishOriginalMailReminderCompletionOutcomeAsync()
    {
        long revision;
        lock (originalMailReminderCompletionGate)
        {
            if (!originalMailReminderCompletionNotificationDebt || originalMailReminderCompletionClosed)
                return;
            revision = originalMailReminderCompletionRevision;
        }
        _ = await PublishMailContentRefreshProjectionAsync(() =>
        {
            if (disposed || originalMailReminderCompletionNotificationDepth != 0) return false;
            bool OwnsRevision()
            {
                lock (originalMailReminderCompletionGate)
                    return !disposed && !originalMailReminderCompletionClosed &&
                        revision == originalMailReminderCompletionRevision;
            }
            if (!OwnsRevision()) return false;
            originalMailReminderCompletionNotificationDepth++;
            try
            {
                OnPropertyChanged(nameof(OriginalMailReminderCompletionSummary));
                if (!OwnsRevision()) return false;
                OnPropertyChanged(nameof(HasOriginalMailReminderCompletionOutcomes));
                if (!OwnsRevision()) return false;
                AcknowledgeOriginalMailReminderCompletionOutcomeCommand.NotifyCanExecuteChanged();
                if (!OwnsRevision()) return false;
                lock (originalMailReminderCompletionGate)
                {
                    if (!disposed && !originalMailReminderCompletionClosed &&
                        revision == originalMailReminderCompletionRevision)
                    {
                        originalMailReminderCompletionAnnouncedRevision = revision;
                        originalMailReminderCompletionNotificationDebt = false;
                    }
                }
                return true;
            }
            finally { originalMailReminderCompletionNotificationDepth--; }
        }, CancellationToken.None).ConfigureAwait(false);
    }

    private bool CanAcknowledgeOriginalMailReminderCompletionOutcome()
    {
        lock (originalMailReminderCompletionGate)
            return !disposed && !originalMailReminderCompletionClosed &&
                originalMailReminderCompletionOutcomes.Count > 0 &&
                originalMailReminderCompletionOutcomes[0].Settled &&
                originalMailReminderCompletionAnnouncedRevision == originalMailReminderCompletionRevision &&
                originalMailReminderCompletionNotificationDepth == 0;
    }

    [RelayCommand(CanExecute = nameof(CanAcknowledgeOriginalMailReminderCompletionOutcome))]
    private async Task AcknowledgeOriginalMailReminderCompletionOutcomeAsync()
    {
        if (disposed || statusPresentationActor is { IsCurrentActor: false } ||
            originalMailReminderCompletionNotificationDepth != 0) return;
        lock (originalMailReminderCompletionGate)
        {
            if (disposed || originalMailReminderCompletionClosed ||
                originalMailReminderCompletionOutcomes.Count == 0 ||
                !originalMailReminderCompletionOutcomes[0].Settled ||
                originalMailReminderCompletionAnnouncedRevision != originalMailReminderCompletionRevision)
                return;
            originalMailReminderCompletionOutcomes.RemoveAt(0);
            originalMailReminderCompletionRevision++;
            originalMailReminderCompletionNotificationDebt = true;
        }
        try { await PublishOriginalMailReminderCompletionOutcomeAsync().ConfigureAwait(false); }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine(
                $"Mail reminder completion acknowledgment notification held: {error.GetType().Name}");
        }
    }

    [RelayCommand]
    private async Task RefreshOriginalMailReminderCompletionOutcomeAsync()
    {
        try { await PublishOriginalMailReminderCompletionOutcomeAsync().ConfigureAwait(false); }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine(
                $"Mail reminder completion review notification held: {error.GetType().Name}");
        }
    }

    private Task CloseOriginalMailReminderCompletionOwnership()
    {
        lock (originalMailReminderCompletionGate)
        {
            originalMailReminderCompletionClosed = true;
            return originalMailReminderCompletionProducer ?? Task.CompletedTask;
        }
    }
}
