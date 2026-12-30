using CommunityToolkit.Mvvm.Input;
using System.Text;
using Tapal.App.Services;
using Tapal.Core.Domain;
using Tapal.Core.Contracts;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private const string OriginalMailReminderStatusSourceHeld =
        "The original message changed. Refresh before reviewing its reminders.";
    private long selectedMessageReminderStatusIntentRevision;
    private OriginalMailReminderAdmission? selectedMessageReminderStatusOriginalOwner;
    private int selectedMessageReminderStatusNotificationDepth;
    private bool selectedMessageReminderStatusNotificationDebt;
    private bool selectedMessageReminderStatusDerivedDebt;
    private long selectedMessageReminderStatusLookupHeldIntent = -1;
    private const string OriginalMailReminderStatusLookupHeld =
        "Reminder status could not be published. Refresh this message to review its current reminders.";

    private void RetainSelectedMessageReminderStatusLookupHold(long expectedIntent)
    {
        if (Volatile.Read(ref selectedMessageReminderStatusIntentRevision) == expectedIntent)
            Interlocked.Exchange(ref selectedMessageReminderStatusLookupHeldIntent, expectedIntent);
    }

    // Keep ordinary direct writes observable in the same Changing, storage,
    // Changed-hook, PropertyChanged order. The intent advances before equality
    // so an equal direct choice can supersede an older owned publication.
    public string SelectedMessageReminderStatus
    {
        get
        {
            if (Volatile.Read(ref selectedMessageReminderStatusLookupHeldIntent) ==
                Volatile.Read(ref selectedMessageReminderStatusIntentRevision))
                return OriginalMailReminderStatusLookupHeld;
            var owner = selectedMessageReminderStatusOriginalOwner;
            return owner is null || OwnsOriginalMailReminderAdmission(owner)
                ? selectedMessageReminderStatus
                : OriginalMailReminderStatusSourceHeld;
        }
        set => _ = SetSelectedMessageReminderStatusCore(value, null, null, null);
    }

    private bool TrySetOwnedSelectedMessageReminderStatus(
        string value, OriginalMailReminderAdmission? owner,
        Func<bool> ownsSelection, long expectedStatusIntent)
    {
        try
        {
            return SetSelectedMessageReminderStatusCore(
                value, owner, ownsSelection, expectedStatusIntent);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // The owned raw-event debt remains available for an exact later
            // refresh. A faulted observer cannot make this old status a fact.
            System.Diagnostics.Debug.WriteLine(
                $"Selected reminder status notification held: {error.GetType().Name}");
            return false;
        }
    }

    private bool OwnsSelectedMessageReminderStatusPublication(
        long revision, string visibleValue, Func<bool>? ownsSelection = null) =>
        !disposed &&
        revision == Volatile.Read(ref selectedMessageReminderStatusIntentRevision) &&
        (ownsSelection is null || ownsSelection()) &&
        string.Equals(visibleValue, SelectedMessageReminderStatus,
            StringComparison.Ordinal);

    private bool SetSelectedMessageReminderStatusCore(
        string value, OriginalMailReminderAdmission? owner,
        Func<bool>? ownsSelection, long? expectedStatusIntent)
    {
        if (disposed) return false;
        if (expectedStatusIntent is { } expected &&
            Volatile.Read(ref selectedMessageReminderStatusIntentRevision) != expected)
            return false;
        if (ownsSelection is not null && !ownsSelection()) return false;
        var revision = Interlocked.Increment(ref selectedMessageReminderStatusIntentRevision);
        // A refused off-actor handoff may set the old intent immediately
        // before this increment. Read its marker afterward so an equal-value
        // owner still publishes the now-unmasked current value.
        var lookupHeld = Volatile.Read(ref selectedMessageReminderStatusLookupHeldIntent) ==
            revision - 1;
        var changed = !EqualityComparer<string>.Default.Equals(
            selectedMessageReminderStatus, value) || lookupHeld;
        var ownerChanged = !ReferenceEquals(selectedMessageReminderStatusOriginalOwner, owner);
        var callbackFaulted = false;
        var staged = false;
        selectedMessageReminderStatusNotificationDepth++;
        try
        {
            if (changed || ownerChanged)
            {
                OnPropertyChanging(nameof(SelectedMessageReminderStatus));
                if (disposed ||
                    revision != Volatile.Read(ref selectedMessageReminderStatusIntentRevision) ||
                    ownsSelection is not null && !ownsSelection())
                {
                    // The getter may now mask an earlier original owner. Give
                    // the latest value one bounded current-value event.
                    selectedMessageReminderStatusNotificationDebt = true;
                    selectedMessageReminderStatusDerivedDebt = true;
                    return false;
                }
                selectedMessageReminderStatus = value;
                selectedMessageReminderStatusOriginalOwner = owner;
                selectedMessageReminderStatusNotificationDebt = true;
                selectedMessageReminderStatusDerivedDebt = true;
                if (disposed) return false;
                var visible = SelectedMessageReminderStatus;
                bool OwnsDerived() => OwnsSelectedMessageReminderStatusPublication(
                    revision, visible, ownsSelection);
                if (!OnSelectedMessageReminderStatusChanged(value, OwnsDerived) ||
                    !OwnsDerived()) return false;
                selectedMessageReminderStatusDerivedDebt = false;
            }
            staged = true;
        }
        catch
        {
            callbackFaulted = true;
            throw;
        }
        finally
        {
            selectedMessageReminderStatusNotificationDepth--;
            if (selectedMessageReminderStatusNotificationDepth == 0)
            {
                if (!callbackFaulted)
                    DrainSelectedMessageReminderStatusNotification();
                else
                {
                    // Preserve the first observer fault while still giving a
                    // newer nested status one finite chance to publish.
                    try { DrainSelectedMessageReminderStatusNotification(); }
                    catch (Exception replayError) when (replayError is not OutOfMemoryException)
                    {
                        System.Diagnostics.Debug.WriteLine(
                            $"Selected reminder status replay held: {replayError.GetType().Name}");
                    }
                }
            }
        }
        return !disposed && staged &&
            revision == Volatile.Read(ref selectedMessageReminderStatusIntentRevision) &&
            (ownsSelection is null || ownsSelection());
    }

    private void DrainSelectedMessageReminderStatusNotification()
    {
        if (disposed || selectedMessageReminderStatusNotificationDepth != 0) return;
        selectedMessageReminderStatusNotificationDepth++;
        try
        {
            for (var attempt = 0;
                attempt < 8 && (selectedMessageReminderStatusNotificationDebt ||
                    selectedMessageReminderStatusDerivedDebt);
                attempt++)
            {
                if (disposed) return;
                var revision = Volatile.Read(ref selectedMessageReminderStatusIntentRevision);
                if (selectedMessageReminderStatusDerivedDebt)
                {
                    if (disposed) return;
                    var derivedVisible = SelectedMessageReminderStatus;
                    bool OwnsDerived() => OwnsSelectedMessageReminderStatusPublication(
                        revision, derivedVisible);
                    if (!OnSelectedMessageReminderStatusChanged(
                            selectedMessageReminderStatus, OwnsDerived) ||
                        !OwnsDerived())
                        continue;
                    selectedMessageReminderStatusDerivedDebt = false;
                }
                if (!selectedMessageReminderStatusNotificationDebt) continue;
                var visible = SelectedMessageReminderStatus;
                if (disposed) return;
                OnPropertyChanged(nameof(SelectedMessageReminderStatus));
                if (disposed) return;
                if (revision != Volatile.Read(ref selectedMessageReminderStatusIntentRevision) ||
                    !string.Equals(visible, SelectedMessageReminderStatus,
                        StringComparison.Ordinal))
                {
                    selectedMessageReminderStatusDerivedDebt = true;
                    continue;
                }
                selectedMessageReminderStatusNotificationDebt = false;
            }
        }
        finally { selectedMessageReminderStatusNotificationDepth--; }
    }

    private const int MaximumOriginalMailReminderOutcomes = 32;
    private readonly object originalMailReminderGate = new();
    private readonly List<OriginalMailReminderOutcome> originalMailReminderOutcomes = [];
    // This is the actual whole producer Task, reserved before its start gate
    // opens and retained through save, native follow-up and final publication.
    private Task? originalMailReminderProducer;
    private bool originalMailReminderClosed;
    private long originalMailReminderRevision;
    private long originalMailReminderAnnouncedRevision;
    private int originalMailReminderNotificationDepth;
    private bool originalMailReminderNotificationDebt;
    private string? originalMailReminderAdmissionHeld;

    private enum OriginalMailReminderSaveState
    {
        CheckingSource, SourceHeld, MayHaveSaved, Saved, ExistingSourceHeld, Unknown
    }

    private enum OriginalMailReminderNativeState
    {
        NotStarted, MayHaveStarted, Reconciled, NeedsReview, Unknown
    }

    private sealed record OriginalMailReminderAdmission(
        MailReaderAdmissionWitness ReaderWitness,
        VerifiedMailReaderReceipt Reader,
        MessageDetailViewModel Detail,
        AccountNodeViewModel Account,
        MailSourceLifetimeClaim Source,
        string AccountName,
        string AccountAddress,
        string Subject,
        string Sender);

    // Captured before an action waits on a native queue or an actor handoff.
    // The app-root review never borrows the currently selected B message.
    private sealed record OriginalMailReminderReviewContext(
        string Account,
        string Subject,
        string Sender,
        DateTimeOffset DueAt);

    private sealed class OriginalMailReminderOutcome(
        long revision, MailReminderKind kind, MailSourceLifetimeClaim? source,
        OriginalMailReminderReviewContext review)
    {
        public long Revision { get; } = revision;
        public MailReminderKind Kind { get; } = kind;
        public MailSourceLifetimeClaim? Source { get; } = source;
        public OriginalMailReminderReviewContext Review { get; } = review;
        public OriginalMailReminderSaveState SaveState { get; set; } =
            OriginalMailReminderSaveState.CheckingSource;
        public OriginalMailReminderNativeState NativeState { get; set; } =
            OriginalMailReminderNativeState.NotStarted;
        public MailReminder? Saved { get; set; }
        public MailReminderScheduleReconciliation? Schedule { get; set; }
        public string? FailureType { get; set; }
        public bool Settled { get; set; }
    }

    private static string BoundedMailReminderReviewText(string? text, int maximum)
    {
        if (string.IsNullOrEmpty(text)) return "(unknown)";
        var copy = new StringBuilder(maximum);
        // Never allocate an unbounded status string from a provider subject or
        // sender. Control/line-break characters cannot create extra UI rows.
        for (var index = 0; index < text.Length && index < maximum * 4 &&
             copy.Length < maximum; index++)
        {
            var c = text[index];
            if (char.IsControl(c) || char.IsWhiteSpace(c))
            {
                if (copy.Length != 0 && copy[copy.Length - 1] != ' ') copy.Append(' ');
            }
            else copy.Append(c);
        }
        var result = copy.ToString().TrimEnd();
        return result.Length == 0 ? "(unknown)" : result;
    }

    private static OriginalMailReminderReviewContext CaptureOriginalMailReminderReview(
        ReminderActionIntent intent, DateTimeOffset dueAt)
    {
        var source = intent.OriginalSource;
        var accountId = BoundedMailReminderReviewText(
            source?.Source.AccountId ?? intent.Message?.AccountId, 64);
        var account = source is null
            ? $"unverified account {accountId}"
            : $"{BoundedMailReminderReviewText(source.AccountName, 72)} " +
              $"<{BoundedMailReminderReviewText(source.AccountAddress, 96)}> " +
              $"({accountId})";
        return new OriginalMailReminderReviewContext(
            account,
            BoundedMailReminderReviewText(source?.Subject ?? intent.Message?.Subject, 160),
            BoundedMailReminderReviewText(source?.Sender ?? intent.Message?.Sender, 96),
            dueAt);
    }

    private OriginalMailReminderAdmission? CaptureOriginalMailReminderAdmission()
    {
        if (disposed || mailContentActorHandoffUnavailable ||
            statusPresentationActor is { IsCurrentActor: false } ||
            CaptureCurrentVerifiedMailReader() is not
                { Completion.Kind: MailReaderCompletionKind.VerifiedContent } reader ||
            reader.Completion.Row is not { } row ||
            !ReferenceEquals(reader.Completion.VerifiedDetail, SelectedMessageDetail) ||
            string.IsNullOrWhiteSpace(row.Summary.LocalIncarnationToken))
            return null;
        var matches = Accounts.Where(account =>
                !account.IsUnified &&
                string.Equals(account.Id, row.AccountId, StringComparison.Ordinal))
            .Take(2).ToArray();
        if (matches.Length != 1 ||
            string.IsNullOrWhiteSpace(matches[0].AccountIncarnationId))
            return null;
        var claim = new MailSourceLifetimeClaim(row.AccountId,
            matches[0].AccountIncarnationId!, row.Id,
            row.Summary.LocalIncarnationToken!);
        var admission = new OriginalMailReminderAdmission(
            CaptureMailReaderAdmissionWitness(), reader, SelectedMessageDetail,
            matches[0], claim, matches[0].Name, matches[0].Address,
            row.Subject, row.Sender);
        return OwnsOriginalMailReminderAdmission(admission) ? admission : null;
    }

    private bool OwnsOriginalMailReminderAdmission(OriginalMailReminderAdmission claim)
    {
        if (disposed || mailContentActorHandoffUnavailable ||
            statusPresentationActor is { IsCurrentActor: false } ||
            !OwnsMailReaderAdmissionWitness(claim.ReaderWitness) ||
            !ReferenceEquals(CaptureCurrentVerifiedMailReader(), claim.Reader) ||
            !ReferenceEquals(SelectedMessageDetail, claim.Detail) ||
            claim.Reader.Completion.Row is not { } row ||
            !ReferenceEquals(selectedMessage, row) ||
            !string.Equals(row.AccountId, claim.Source.AccountId, StringComparison.Ordinal) ||
            !string.Equals(row.Id, claim.Source.MessageId, StringComparison.Ordinal) ||
            !string.Equals(row.Summary.LocalIncarnationToken,
                claim.Source.MessageLocalIncarnationToken, StringComparison.Ordinal) ||
            !string.Equals(row.Subject, claim.Subject, StringComparison.Ordinal) ||
            !string.Equals(row.Sender, claim.Sender, StringComparison.Ordinal))
            return false;
        var matches = Accounts.Where(account =>
                !account.IsUnified &&
                string.Equals(account.Id, claim.Source.AccountId, StringComparison.Ordinal))
            .Take(2).ToArray();
        return matches.Length == 1 &&
            ReferenceEquals(matches[0], claim.Account) &&
            string.Equals(matches[0].AccountIncarnationId,
                claim.Source.AccountIncarnationId, StringComparison.Ordinal);
    }

    public bool HasOriginalMailReminderOutcomes
    {
        get { lock (originalMailReminderGate) return originalMailReminderOutcomes.Count != 0; }
    }

    public string OriginalMailReminderActionSummary
    {
        get
        {
            lock (originalMailReminderGate)
            {
                if (originalMailReminderOutcomes.Count == 0)
                    return originalMailReminderAdmissionHeld ??
                        "No recent Snooze or Follow Up save needs review.";
                var outcome = originalMailReminderOutcomes[0];
                var action = outcome.Kind == MailReminderKind.Snooze ? "Snooze" : "Follow Up";
                var save = outcome.SaveState switch
                {
                    OriginalMailReminderSaveState.CheckingSource => "checking its original message",
                    OriginalMailReminderSaveState.SourceHeld => "held before save; verify the original account and message",
                    OriginalMailReminderSaveState.MayHaveSaved => "save may have started; review private reminders before retrying",
                    OriginalMailReminderSaveState.Saved => "saved for the original message",
                    OriginalMailReminderSaveState.ExistingSourceHeld => "held; a same-ID reminder belongs to an unverified or different source",
                    _ => "save outcome unconfirmed; review private reminders before retrying"
                };
                var native = outcome.NativeState switch
                {
                    OriginalMailReminderNativeState.MayHaveStarted => "; device schedule may have started",
                    OriginalMailReminderNativeState.Reconciled => "; device schedule pass completed",
                    OriginalMailReminderNativeState.NeedsReview => "; device schedule needs review",
                    OriginalMailReminderNativeState.Unknown => "; device schedule unconfirmed",
                    _ => string.Empty
                };
                var more = originalMailReminderOutcomes.Count - 1;
                var review = outcome.Review;
                return (originalMailReminderAdmissionHeld is null
                        ? string.Empty : originalMailReminderAdmissionHeld + " ") +
                    $"Reminder result {outcome.Revision}: {action} for {review.Account}; " +
                    $"subject “{review.Subject}”; from {review.Sender}; " +
                    $"due {review.DueAt.ToLocalTime():MMM d, yyyy HH:mm:ss}: " +
                    $"{save}{native}. " +
                    (outcome.Settled ? "Open Reminders in Settings to refresh the current local list. " : string.Empty) +
                    (more == 0 ? string.Empty : $"{more} other result(s) also need review.");
            }
        }
    }

    private bool TryStartOriginalMailReminder(
        ReminderActionIntent intent, MailReminderKind kind,
        DateTimeOffset dueAt, string note, out Task? producer)
    {
        TaskCompletionSource<bool>? start = null;
        lock (originalMailReminderGate)
        {
            producer = null;
            if (!AllowsAppEffect(TapalAppEffect.PersonalInformation) ||
                disposed || originalMailReminderClosed)
                return false;
            if (originalMailReminderProducer is { IsCompleted: false } ||
                originalMailReminderOutcomes.Count >= MaximumOriginalMailReminderOutcomes)
            {
                originalMailReminderAdmissionHeld =
                    originalMailReminderOutcomes.Count >= MaximumOriginalMailReminderOutcomes
                        ? "No new reminder save started: review and acknowledge retained results first."
                        : "No new reminder save started while an earlier reminder action is still settling.";
                originalMailReminderRevision++;
                originalMailReminderNotificationDebt = true;
                return false;
            }
            originalMailReminderAdmissionHeld = null;
            start = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var outcome = new OriginalMailReminderOutcome(
                checked(++originalMailReminderRevision), kind, intent.OriginalSource?.Source,
                CaptureOriginalMailReminderReview(intent, dueAt));
            originalMailReminderOutcomes.Add(outcome);
            originalMailReminderNotificationDebt = true;
            producer = ExecuteOriginalMailReminderSaveAsync(
                intent, kind, dueAt, note, outcome, start.Task);
            originalMailReminderProducer = producer;
        }
        start!.TrySetResult(true);
        return true;
    }

    private void UpdateOriginalMailReminderOutcome(
        OriginalMailReminderOutcome outcome, Action<OriginalMailReminderOutcome> update)
    {
        lock (originalMailReminderGate)
        {
            if (!originalMailReminderOutcomes.Contains(outcome)) return;
            update(outcome);
            originalMailReminderRevision++;
            originalMailReminderNotificationDebt = true;
        }
    }

    private Task RunOriginalMailReminderSaveAsync(
        ReminderActionIntent intent, MailReminderKind kind,
        DateTimeOffset dueAt, string note)
    {
        return TryStartOriginalMailReminder(intent, kind, dueAt, note, out var producer)
            ? producer!
            : AnnounceOriginalMailReminderAdmissionHoldAsync();
    }

    private async Task AnnounceOriginalMailReminderAdmissionHoldAsync()
    {
        try { await PublishOriginalMailReminderOutcomeAsync().ConfigureAwait(false); }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine(
                $"Mail reminder admission hold notification failed: {error.GetType().Name}");
        }
    }

    private async Task ExecuteOriginalMailReminderSaveAsync(
        ReminderActionIntent intent, MailReminderKind kind,
        DateTimeOffset dueAt, string note,
        OriginalMailReminderOutcome outcome, Task startGate)
    {
        await startGate.ConfigureAwait(false);
        var claim = intent.OriginalSource;
        try
        {
            if (claim is null || intent.Message is null ||
                !string.Equals(intent.Message.Id, claim.Source.MessageId, StringComparison.Ordinal) ||
                !string.Equals(intent.Message.AccountId, claim.Source.AccountId, StringComparison.Ordinal) ||
                localStore is not IMailSourceLifetimeVerificationService verifier)
            {
                UpdateOriginalMailReminderOutcome(outcome, item =>
                    item.SaveState = OriginalMailReminderSaveState.SourceHeld);
                return;
            }

            // The final actor turn owns the original reader and starts the
            // actual private-document Task before returning. A failed handoff
            // cannot turn a started save into a claim that no write occurred.
            Task<ExactMailReminderSaveResult>? saveTask = null;
            try
            {
                _ = await PublishMailContentRefreshProjectionAsync(() =>
                {
                    lock (originalMailReminderGate)
                    {
                        if (originalMailReminderClosed ||
                            !OwnsOriginalMailReminderAdmission(claim)) return false;
                        outcome.SaveState = OriginalMailReminderSaveState.MayHaveSaved;
                        originalMailReminderRevision++;
                        originalMailReminderNotificationDebt = true;
                        saveTask = mailReminderService.SaveForOriginalSourceAsync(
                            claim.Source, verifier, claim.Subject, claim.Sender, kind,
                            dueAt, note, CancellationToken.None);
                        return true;
                    }
                }, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                if (saveTask is null)
                    UpdateOriginalMailReminderOutcome(outcome, item =>
                    {
                        item.SaveState = OriginalMailReminderSaveState.SourceHeld;
                        item.FailureType = error.GetType().Name;
                    });
            }
            if (saveTask is null)
            {
                UpdateOriginalMailReminderOutcome(outcome, item =>
                    item.SaveState = OriginalMailReminderSaveState.SourceHeld);
                return;
            }

            ExactMailReminderSaveResult saved;
            try { saved = await saveTask.ConfigureAwait(false); }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                UpdateOriginalMailReminderOutcome(outcome, item =>
                {
                    item.SaveState = OriginalMailReminderSaveState.Unknown;
                    item.FailureType = error.GetType().Name;
                });
                return;
            }
            if (saved is null || saved.Disposition == ExactMailReminderSaveDisposition.Committed &&
                (saved.Reminder is null ||
                 saved.Reminder.Kind != kind ||
                 string.IsNullOrWhiteSpace(saved.Reminder.Id) ||
                 !string.Equals(saved.Reminder.AccountId, claim.Source.AccountId, StringComparison.Ordinal) ||
                 !string.Equals(saved.Reminder.AccountIncarnationId, claim.Source.AccountIncarnationId, StringComparison.Ordinal) ||
                 !string.Equals(saved.Reminder.MessageId, claim.Source.MessageId, StringComparison.Ordinal) ||
                 !string.Equals(saved.Reminder.MessageLocalIncarnationToken,
                     claim.Source.MessageLocalIncarnationToken, StringComparison.Ordinal)))
            {
                UpdateOriginalMailReminderOutcome(outcome, item =>
                    item.SaveState = OriginalMailReminderSaveState.Unknown);
                return;
            }
            if (saved.Disposition == ExactMailReminderSaveDisposition.HeldSource)
            {
                UpdateOriginalMailReminderOutcome(outcome, item =>
                    item.SaveState = OriginalMailReminderSaveState.SourceHeld);
                return;
            }
            if (saved.Disposition == ExactMailReminderSaveDisposition.HeldExistingSource)
            {
                UpdateOriginalMailReminderOutcome(outcome, item =>
                    item.SaveState = OriginalMailReminderSaveState.ExistingSourceHeld);
                return;
            }
            if (saved.Disposition != ExactMailReminderSaveDisposition.Committed)
            {
                UpdateOriginalMailReminderOutcome(outcome, item =>
                    item.SaveState = OriginalMailReminderSaveState.Unknown);
                return;
            }
            UpdateOriginalMailReminderOutcome(outcome, item =>
            {
                item.SaveState = OriginalMailReminderSaveState.Saved;
                item.Saved = saved.Reminder;
                item.NativeState = OriginalMailReminderNativeState.MayHaveStarted;
            });
            try
            {
                var schedule = await mailReminderNotificationScheduler
                    .ReconcileAsync(CancellationToken.None).ConfigureAwait(false);
                UpdateOriginalMailReminderOutcome(outcome, item =>
                {
                    item.Schedule = schedule;
                    item.NativeState = schedule.Reconciled &&
                        schedule.NativeHandoffFailureCount == 0 &&
                        schedule.CapacityHeldCount == 0
                            ? OriginalMailReminderNativeState.Reconciled
                            : OriginalMailReminderNativeState.NeedsReview;
                });
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                UpdateOriginalMailReminderOutcome(outcome, item =>
                {
                    item.NativeState = OriginalMailReminderNativeState.Unknown;
                    item.FailureType = error.GetType().Name;
                });
            }
        }
        finally
        {
            UpdateOriginalMailReminderOutcome(outcome, item => item.Settled = true);
            try { await PublishOriginalMailReminderOutcomeAsync().ConfigureAwait(false); }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                System.Diagnostics.Debug.WriteLine(
                    $"Mail reminder outcome notification held: {error.GetType().Name}");
            }
        }
    }

    private async Task PublishOriginalMailReminderOutcomeAsync()
    {
        long revision;
        lock (originalMailReminderGate)
        {
            if (!originalMailReminderNotificationDebt || originalMailReminderClosed)
                return;
            revision = originalMailReminderRevision;
        }
        _ = await PublishMailContentRefreshProjectionAsync(() =>
        {
            if (disposed || originalMailReminderNotificationDepth != 0) return false;
            bool OwnsRevision()
            {
                lock (originalMailReminderGate)
                    return !disposed && !originalMailReminderClosed &&
                        revision == originalMailReminderRevision;
            }
            if (!OwnsRevision()) return false;
            originalMailReminderNotificationDepth++;
            try
            {
                OnPropertyChanged(nameof(OriginalMailReminderActionSummary));
                if (!OwnsRevision()) return false;
                OnPropertyChanged(nameof(HasOriginalMailReminderOutcomes));
                if (!OwnsRevision()) return false;
                AcknowledgeOriginalMailReminderOutcomeCommand.NotifyCanExecuteChanged();
                if (!OwnsRevision()) return false;
                lock (originalMailReminderGate)
                {
                    if (!disposed && !originalMailReminderClosed &&
                        revision == originalMailReminderRevision)
                    {
                        originalMailReminderAnnouncedRevision = revision;
                        originalMailReminderNotificationDebt = false;
                    }
                }
                return true;
            }
            finally { originalMailReminderNotificationDepth--; }
        }, CancellationToken.None).ConfigureAwait(false);
    }

    private bool CanAcknowledgeOriginalMailReminderOutcome()
    {
        lock (originalMailReminderGate)
            return !disposed && !originalMailReminderClosed &&
                originalMailReminderOutcomes.Count > 0 &&
                originalMailReminderOutcomes[0].Settled &&
                originalMailReminderAnnouncedRevision == originalMailReminderRevision &&
                originalMailReminderNotificationDepth == 0;
    }

    [RelayCommand(CanExecute = nameof(CanAcknowledgeOriginalMailReminderOutcome))]
    private async Task AcknowledgeOriginalMailReminderOutcomeAsync()
    {
        if (disposed || statusPresentationActor is { IsCurrentActor: false } ||
            originalMailReminderNotificationDepth != 0) return;
        lock (originalMailReminderGate)
        {
            if (disposed || originalMailReminderClosed || originalMailReminderOutcomes.Count == 0 ||
                !originalMailReminderOutcomes[0].Settled ||
                originalMailReminderAnnouncedRevision != originalMailReminderRevision) return;
            originalMailReminderOutcomes.RemoveAt(0);
            originalMailReminderRevision++;
            originalMailReminderNotificationDebt = true;
        }
        try { await PublishOriginalMailReminderOutcomeAsync().ConfigureAwait(false); }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine(
                $"Mail reminder acknowledgment notification held: {error.GetType().Name}");
        }
    }

    [RelayCommand]
    private async Task RefreshOriginalMailReminderOutcomeAsync()
    {
        try { await PublishOriginalMailReminderOutcomeAsync().ConfigureAwait(false); }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine(
                $"Mail reminder result review notification held: {error.GetType().Name}");
        }
    }

    private Task CloseOriginalMailReminderOwnership()
    {
        lock (originalMailReminderGate)
        {
            originalMailReminderClosed = true;
            return originalMailReminderProducer ?? Task.CompletedTask;
        }
    }
}
