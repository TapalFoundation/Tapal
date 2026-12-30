using CommunityToolkit.Mvvm.Input;
using System.Globalization;
using Tapal.App.Services;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private sealed record LocalTaskEditorSnapshot(
        LocalTaskItemViewModel? Selection,
        bool Open,
        string Title,
        string Notes,
        string Due,
        string Reminder,
        LocalTaskStatus Status,
        string? SourceMessageId,
        string? SourceAccountId,
        string? SourceSubject,
        string? SourceSender,
        string? SourceAccountIncarnationId,
        string? SourceMessageLocalIncarnationToken,
        string? CreationOperationId)
    {
        public LocalTaskPriority Priority { get; init; } = LocalTaskPriority.None;
        public string? ListId { get; init; }
    }

    private LocalTaskPriority selectedLocalTaskPriority;
    public LocalTaskPriority SelectedLocalTaskPriority
    {
        get => selectedLocalTaskPriority;
        set
        {
            if (!LocalTaskPriorityPolicy.IsSupported(value)) return;
            SetLocalTaskEditorField(ref selectedLocalTaskPriority, value,
                nameof(SelectedLocalTaskPriority));
        }
    }

    private static LocalTaskEditorSnapshot EmptyLocalTaskEditor(bool open) =>
        new(null, open, string.Empty, string.Empty, string.Empty, string.Empty,
            LocalTaskStatus.Open, null, null, null, null, null, null, null);

    private static LocalTaskEditorSnapshot SnapshotForLocalTask(LocalTaskItemViewModel view) =>
        new(view, true, view.Item.Title, view.Item.Notes,
            FormatLocalTaskDate(view.Item.DueAtUtc), FormatLocalTaskDate(view.Item.ReminderAtUtc),
            view.Item.Status, view.Item.SourceMessageId, view.Item.SourceAccountId,
            view.Item.SourceMessageSubject, view.Item.SourceSender,
            view.Item.SourceAccountIncarnationId, view.Item.SourceMessageLocalIncarnationToken, null)
        { Priority = view.Item.Priority, ListId = view.Item.ListId };

    private bool IsCurrentLocalTaskEditorActor =>
        !disposed && (statusPresentationActor is null || statusPresentationActor.IsCurrentActor);

    private bool localTaskFeedbackNotificationDebt;
    private long localTaskFeedbackDebtRevision;

    private bool OnSelectedLocalTaskChanged(LocalTaskItemViewModel? value)
    {
        if (suppressLocalTaskSelectionChanged) return false;
        return TryProjectLocalTaskEditor(value is null
            ? EmptyLocalTaskEditor(open: false)
            : SnapshotForLocalTask(value), () => IsCurrentLocalTaskEditorActor);
    }

    // Native inputs project the original strings; only explicit edits replace them.
    private static readonly string[] DueInputProperties =
        [nameof(LocalTaskDueAt), nameof(LocalTaskDueDate), nameof(LocalTaskDueTime),
         nameof(HasLocalTaskDueInput), nameof(CanChooseLocalTaskDueTime)];
    private static readonly string[] ReminderInputProperties =
        [nameof(LocalTaskReminderAt), nameof(LocalTaskReminderDate), nameof(LocalTaskReminderTime),
         nameof(HasLocalTaskReminderInput), nameof(CanChooseLocalTaskReminderTime)];

    private (string? Property, long Intent, string? Source) localTaskDateInputChanging;
    private static string[]? TaskDateInputProperties(string property) => property switch
    {
        nameof(LocalTaskDueAt) or nameof(LocalTaskDueDate) or nameof(LocalTaskDueTime) or
            nameof(HasLocalTaskDueInput) or nameof(CanChooseLocalTaskDueTime) => DueInputProperties,
        nameof(LocalTaskReminderAt) or nameof(LocalTaskReminderDate) or nameof(LocalTaskReminderTime) or
            nameof(HasLocalTaskReminderInput) or nameof(CanChooseLocalTaskReminderTime) => ReminderInputProperties,
        _ => null
    };

    private void NotifyTaskEditorPropertyChanging(string property, long intent)
    {
        var previous = localTaskDateInputChanging;
        var dateProperty = TaskDateInputProperties(property)?[0];
        localTaskDateInputChanging = (dateProperty, intent, dateProperty switch
        {
            nameof(LocalTaskDueAt) => localTaskDueAt,
            nameof(LocalTaskReminderAt) => localTaskReminderAt,
            _ => null
        });
        try { OnPropertyChanging(property); }
        finally { localTaskDateInputChanging = previous; }
    }

    private void ReserveEqualTaskClockChoice(bool reminder, string source)
    {
        // Only the original live pre-store callback can admit a newer equal choice.
        var changing = localTaskDateInputChanging;
        if (changing.Property != (reminder ? nameof(LocalTaskReminderAt) : nameof(LocalTaskDueAt)) ||
            changing.Intent != localTaskEditorIntentRevision ||
            !string.Equals(changing.Source, source, StringComparison.Ordinal)) return;
        if (reminder) LocalTaskReminderAt = source; else LocalTaskDueAt = source;
    }

    public DateTime? LocalTaskDueDate
    { get => ReadTaskEditorClock(false)?.Date; set => ChangeTaskEditorDate(false, value); }
    public DateTime? LocalTaskReminderDate
    { get => ReadTaskEditorClock(true)?.Date; set => ChangeTaskEditorDate(true, value); }
    public TimeSpan? LocalTaskDueTime
    { get => ReadTaskEditorTime(false); set => ChangeTaskEditorTime(false, value); }
    public TimeSpan? LocalTaskReminderTime
    { get => ReadTaskEditorTime(true); set => ChangeTaskEditorTime(true, value); }
    public bool HasLocalTaskDueInput => !string.IsNullOrWhiteSpace(LocalTaskDueAt);
    public bool HasLocalTaskReminderInput => !string.IsNullOrWhiteSpace(LocalTaskReminderAt);
    public bool CanChooseLocalTaskDueTime => ReadTaskEditorClock(false) is not null;
    public bool CanChooseLocalTaskReminderTime => ReadTaskEditorClock(true) is not null;

    private DateTime? ReadTaskEditorClock(bool reminder) =>
        TryReadLocalTaskDate(reminder ? LocalTaskReminderAt : LocalTaskDueAt, out var instant) && instant is { } value
            ? TryGetLocalTaskClock(value)?.DateTime : null;

    private static TimeSpan TaskClockTime(DateTime clock) =>
        TimeSpan.FromTicks(clock.TimeOfDay.Ticks / TimeSpan.TicksPerSecond * TimeSpan.TicksPerSecond);

    private TimeSpan? ReadTaskEditorTime(bool reminder) => ReadTaskEditorClock(reminder) is { } clock
        ? TaskClockTime(clock) : null;

    private void ChangeTaskEditorDate(bool reminder, DateTime? value)
    {
        if (!IsCurrentLocalTaskEditorActor || !IsLocalTaskEditorOpen || value is not { } date) return;
        var source = reminder ? LocalTaskReminderAt : LocalTaskDueAt;
        if (!TryReadLocalTaskDate(source, out var instant)) return; // Invalid raw input remains reviewable.
        var clock = instant is { } valueAtStart ? TryGetLocalTaskClock(valueAtStart)?.DateTime : null;
        if (instant is not null && clock is null) return; // A clamped local conversion is not original clock authority.
        if (clock?.Date == date.Date)
        { ReserveEqualTaskClockChoice(reminder, source); return; } // Retain source spelling, offset and fractions.
        WriteTaskEditorClock(reminder, date.Date.AddTicks(clock?.TimeOfDay.Ticks ?? 0));
    }

    private void ChangeTaskEditorTime(bool reminder, TimeSpan? value)
    {
        if (!IsCurrentLocalTaskEditorActor || !IsLocalTaskEditorOpen || value is not { } time ||
            time < TimeSpan.Zero || time >= TimeSpan.FromDays(1) ||
            time.Ticks % TimeSpan.TicksPerSecond != 0) return;
        var source = reminder ? LocalTaskReminderAt : LocalTaskDueAt;
        if (!TryReadLocalTaskDate(source, out var instant) || instant is not { } original ||
            TryGetLocalTaskClock(original) is not { } local) return; // A time alone never invents a date.
        var clock = local.DateTime;
        if (TaskClockTime(clock) == time) { ReserveEqualTaskClockChoice(reminder, source); return; }
        WriteTaskEditorClock(reminder, clock.Date.AddTicks(time.Ticks + clock.Ticks % TimeSpan.TicksPerSecond));
    }

    private static string FormatTaskEditorClock(DateTime clock) =>
        clock.ToString(LocalTaskCivilDateFormat, CultureInfo.InvariantCulture);

    private void WriteTaskEditorClock(bool reminder, DateTime clock)
    {
        // A deliberate civil edit uses the existing AssumeLocal policy, not the prior season's offset.
        var text = FormatTaskEditorClock(clock);
        if (reminder) LocalTaskReminderAt = text; else LocalTaskDueAt = text;
    }

    [RelayCommand]
    private void ClearLocalTaskDue()
    { if (IsCurrentLocalTaskEditorActor && IsLocalTaskEditorOpen) LocalTaskDueAt = string.Empty; }

    [RelayCommand]
    private void ClearLocalTaskReminder()
    { if (IsCurrentLocalTaskEditorActor && IsLocalTaskEditorOpen) LocalTaskReminderAt = string.Empty; }

    private void SetLocalTaskEditorField<T>(ref T field, T value, string property,
        Action<T>? changed = null)
    {
        if (!IsCurrentLocalTaskEditorActor) return;
        var intent = checked(++localTaskEditorIntentRevision);
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            RetainLocalTaskUnfinishedRawCapture();
            FinishTaskAutomaticAcceptedInputTail();
            return;
        }
        NotifyTaskEditorPropertyChanging(property, intent);
        var dateProperties = TaskDateInputProperties(property);
        if (dateProperties is not null)
            for (var index = 1; index < dateProperties.Length; index++)
            {
                if (!IsCurrentLocalTaskEditorActor || intent != localTaskEditorIntentRevision) return;
                NotifyTaskEditorPropertyChanging(dateProperties[index], intent);
            }
        if (!IsCurrentLocalTaskEditorActor || intent != localTaskEditorIntentRevision) return;
        field = value;
        try
        {
            RetainLocalTaskUnfinishedRawCapture();
            changed?.Invoke(value);
            if (IsCurrentLocalTaskEditorActor &&
                EqualityComparer<T>.Default.Equals(field, value))
                OnPropertyChanged(property);
            if (dateProperties is not null)
                for (var index = 1; index < dateProperties.Length; index++)
                {
                    if (!IsCurrentLocalTaskEditorActor || intent != localTaskEditorIntentRevision) break;
                    OnPropertyChanged(dateProperties[index]);
                }
            if (IsCurrentLocalTaskEditorActor)
                OnPropertyChanged(nameof(CanReturnToLocalTaskSource));
            NotifyTaskWorkspaceAvailability(() => IsCurrentLocalTaskEditorActor &&
                intent == localTaskEditorIntentRevision);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (intent == localTaskEditorIntentRevision)
            {
                localTaskEditorViewNeedsReview = true;
                try { OnPropertyChanged(nameof(CanSaveLocalTask)); }
                catch (Exception notificationError) when (notificationError is not OutOfMemoryException)
                { /* The save gate also reads the private hold. */ }
                try { OnPropertyChanged(nameof(CanReturnToLocalTaskSource)); }
                catch (Exception notificationError) when (notificationError is not OutOfMemoryException)
                { /* Return reads the same private hold. */ }
            }
        }
        finally { FinishTaskAutomaticAcceptedInputTail(); }
    }

    public LocalTaskItemViewModel? SelectedLocalTask
    {
        get => selectedLocalTask;
        set
        {
            if (suppressLocalTaskSelectionChanged) return;
            // A binding redraw may assign the same row while the user has
            // unsaved editor fields. Keep that draft intact.
            if (ReferenceEquals(selectedLocalTask, value)) return;
            _ = TryProjectLocalTaskEditor(value is null
                ? EmptyLocalTaskEditor(open: false)
                : SnapshotForLocalTask(value), () => IsCurrentLocalTaskEditorActor);
        }
    }

    public string LocalTaskTitle
    {
        get => localTaskTitle;
        set => SetLocalTaskEditorField(ref localTaskTitle, value, nameof(LocalTaskTitle),
            _ => OnPropertyChanged(nameof(CanSaveLocalTask)));
    }
    public string LocalTaskNotes
    {
        get => localTaskNotes;
        set => SetLocalTaskEditorField(ref localTaskNotes, value, nameof(LocalTaskNotes));
    }
    public string LocalTaskDueAt
    {
        get => localTaskDueAt;
        set => SetLocalTaskEditorField(ref localTaskDueAt, value, nameof(LocalTaskDueAt));
    }
    public string LocalTaskReminderAt
    {
        get => localTaskReminderAt;
        set => SetLocalTaskEditorField(ref localTaskReminderAt, value, nameof(LocalTaskReminderAt));
    }
    public LocalTaskStatus SelectedLocalTaskStatus
    {
        get => selectedLocalTaskStatus;
        set => SetLocalTaskEditorField(ref selectedLocalTaskStatus, value,
            nameof(SelectedLocalTaskStatus));
    }
    public bool IsLocalTaskEditorOpen
    {
        get => isLocalTaskEditorOpen;
        set => SetLocalTaskEditorField(ref isLocalTaskEditorOpen, value,
            nameof(IsLocalTaskEditorOpen), OnIsLocalTaskEditorOpenChanged);
    }

    public string LocalTaskFeedback
    {
        get => localTaskFeedback;
        set => SetLocalTaskFeedback(value, stillOwns: null);
    }

    private bool SetLocalTaskFeedback(string value, Func<bool>? stillOwns)
    {
        if (!IsCurrentLocalTaskEditorActor || stillOwns?.Invoke() == false) return false;
        var assignment = checked(++localTaskFeedbackAssignmentRevision);
        var changed = !string.Equals(localTaskFeedback, value, StringComparison.Ordinal);
        if (!changed && !localTaskFeedbackNotificationDebt) return true;
        try
        {
            if (changed)
            {
                OnPropertyChanging(nameof(LocalTaskFeedback));
                if (!IsCurrentLocalTaskEditorActor ||
                    assignment != localTaskFeedbackAssignmentRevision ||
                    stillOwns?.Invoke() == false) return false;
                localTaskFeedback = value;
            }
            if (!IsCurrentLocalTaskEditorActor ||
                !string.Equals(localTaskFeedback, value, StringComparison.Ordinal)) return false;
            var debtRevision = localTaskFeedbackDebtRevision;
            OnPropertyChanged(nameof(LocalTaskFeedback));
            if (assignment == localTaskFeedbackAssignmentRevision &&
                debtRevision == localTaskFeedbackDebtRevision &&
                string.Equals(localTaskFeedback, value, StringComparison.Ordinal))
                localTaskFeedbackNotificationDebt = false;
            return assignment == localTaskFeedbackAssignmentRevision &&
                stillOwns?.Invoke() != false;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (string.Equals(localTaskFeedback, value, StringComparison.Ordinal))
            {
                localTaskFeedbackDebtRevision = checked(localTaskFeedbackDebtRevision + 1);
                localTaskFeedbackNotificationDebt = true;
                localTaskEditorViewNeedsReview = true;
                try { OnPropertyChanged(nameof(CanSaveLocalTask)); }
                catch (Exception notificationError) when (
                    notificationError is not OutOfMemoryException)
                { /* The private save gate stays held. */ }
            }
            return false;
        }
    }

    private bool TryProjectLocalTaskEditor(LocalTaskEditorSnapshot snapshot,
        Func<bool> externalOwns, Action? retainBeforeCallbacks = null, TaskAutomaticCheckpointParent? originalDecisionProjection = null)
    {
        if (!IsCurrentLocalTaskEditorActor || !externalOwns()) return false;
        var ticket = checked(++localTaskEditorIntentRevision);
        Volatile.Write(ref localTaskEditorProjectionOwner, ticket);
        bool Owns() => IsCurrentLocalTaskEditorActor &&
            ticket == localTaskEditorIntentRevision &&
            Volatile.Read(ref localTaskEditorProjectionOwner) == ticket && externalOwns();
        var replay = localTaskEditorViewNeedsReview;
        var changed = new List<string>(19);
        var notified = new HashSet<string>(StringComparer.Ordinal);
        var completed = false;
        var stored = false;
        TaskAutomaticCheckpointCapture? acceptedDecisionProjection = null;
        var feedbackReplayAttempted = false;
        bool FieldStillCurrent(string property) => property switch
        {
            nameof(SelectedLocalTask) => ReferenceEquals(selectedLocalTask, snapshot.Selection),
            nameof(IsLocalTaskEditorOpen) => isLocalTaskEditorOpen == snapshot.Open,
            nameof(LocalTaskTitle) => string.Equals(localTaskTitle, snapshot.Title, StringComparison.Ordinal),
            nameof(LocalTaskNotes) => string.Equals(localTaskNotes, snapshot.Notes, StringComparison.Ordinal),
            nameof(LocalTaskDueAt) or nameof(LocalTaskDueDate) or nameof(LocalTaskDueTime) or
                nameof(HasLocalTaskDueInput) or nameof(CanChooseLocalTaskDueTime) =>
                string.Equals(localTaskDueAt, snapshot.Due, StringComparison.Ordinal),
            nameof(LocalTaskReminderAt) or nameof(LocalTaskReminderDate) or nameof(LocalTaskReminderTime) or
                nameof(HasLocalTaskReminderInput) or nameof(CanChooseLocalTaskReminderTime) =>
                string.Equals(localTaskReminderAt, snapshot.Reminder, StringComparison.Ordinal),
            nameof(SelectedLocalTaskStatus) => selectedLocalTaskStatus == snapshot.Status,
            nameof(SelectedLocalTaskPriority) => selectedLocalTaskPriority == snapshot.Priority,
            nameof(SelectedLocalTaskListId) => selectedLocalTaskListId == snapshot.ListId,
            nameof(IsLocalTaskDeleteConfirmationOpen) => !isLocalTaskDeleteConfirmationOpen,
            nameof(LocalTaskSourceSummary) =>
                ReferenceEquals(selectedLocalTask, snapshot.Selection) &&
                isLocalTaskEditorOpen == snapshot.Open &&
                string.Equals(localTaskEditorSourceMessageId, snapshot.SourceMessageId,
                    StringComparison.Ordinal) &&
                string.Equals(localTaskEditorSourceAccountId, snapshot.SourceAccountId,
                    StringComparison.Ordinal) &&
                string.Equals(localTaskEditorSourceSubject, snapshot.SourceSubject,
                    StringComparison.Ordinal) &&
                string.Equals(localTaskEditorSourceSender, snapshot.SourceSender,
                    StringComparison.Ordinal) &&
                string.Equals(localTaskEditorSourceAccountIncarnationId,
                    snapshot.SourceAccountIncarnationId, StringComparison.Ordinal) &&
                string.Equals(localTaskEditorSourceMessageLocalIncarnationToken,
                    snapshot.SourceMessageLocalIncarnationToken, StringComparison.Ordinal),
            _ => false
        };
        void Prepare<T>(T oldValue, T newValue, string property)
        {
            if (!replay && EqualityComparer<T>.Default.Equals(oldValue, newValue)) return;
            if (!Owns()) return;
            NotifyTaskEditorPropertyChanging(property, ticket);
            if (Owns()) changed.Add(property);
        }
        try
        {
            Prepare(selectedLocalTask, snapshot.Selection, nameof(SelectedLocalTask));
            Prepare(isLocalTaskEditorOpen, snapshot.Open, nameof(IsLocalTaskEditorOpen));
            Prepare(localTaskTitle, snapshot.Title, nameof(LocalTaskTitle));
            Prepare(localTaskNotes, snapshot.Notes, nameof(LocalTaskNotes));
            foreach (var property in DueInputProperties) Prepare(localTaskDueAt, snapshot.Due, property);
            foreach (var property in ReminderInputProperties) Prepare(localTaskReminderAt, snapshot.Reminder, property);
            Prepare(selectedLocalTaskStatus, snapshot.Status, nameof(SelectedLocalTaskStatus));
            Prepare(selectedLocalTaskPriority, snapshot.Priority, nameof(SelectedLocalTaskPriority));
            Prepare(selectedLocalTaskListId, snapshot.ListId, nameof(SelectedLocalTaskListId));
            Prepare(isLocalTaskDeleteConfirmationOpen, false,
                nameof(IsLocalTaskDeleteConfirmationOpen));
            if (replay || !ReferenceEquals(selectedLocalTask, snapshot.Selection) ||
                isLocalTaskEditorOpen != snapshot.Open ||
                !string.Equals(localTaskEditorSourceMessageId, snapshot.SourceMessageId,
                    StringComparison.Ordinal) ||
                !string.Equals(localTaskEditorSourceAccountId, snapshot.SourceAccountId,
                    StringComparison.Ordinal) ||
                !string.Equals(localTaskEditorSourceSubject, snapshot.SourceSubject,
                    StringComparison.Ordinal) ||
                !string.Equals(localTaskEditorSourceSender, snapshot.SourceSender,
                    StringComparison.Ordinal) ||
                !string.Equals(localTaskEditorSourceAccountIncarnationId,
                    snapshot.SourceAccountIncarnationId, StringComparison.Ordinal) ||
                !string.Equals(localTaskEditorSourceMessageLocalIncarnationToken,
                    snapshot.SourceMessageLocalIncarnationToken, StringComparison.Ordinal))
                Prepare(false, true, nameof(LocalTaskSourceSummary));
            if (!Owns()) return false;

            selectedLocalTask = snapshot.Selection;
            isLocalTaskEditorOpen = snapshot.Open;
            localTaskTitle = snapshot.Title;
            localTaskNotes = snapshot.Notes;
            localTaskDueAt = snapshot.Due;
            localTaskReminderAt = snapshot.Reminder;
            selectedLocalTaskStatus = snapshot.Status;
            selectedLocalTaskPriority = snapshot.Priority;
            selectedLocalTaskListId = snapshot.ListId;
            localTaskEditorSourceMessageId = snapshot.SourceMessageId;
            localTaskEditorSourceAccountId = snapshot.SourceAccountId;
            localTaskEditorSourceSubject = snapshot.SourceSubject;
            localTaskEditorSourceSender = snapshot.SourceSender;
            localTaskEditorSourceAccountIncarnationId = snapshot.SourceAccountIncarnationId;
            localTaskEditorSourceMessageLocalIncarnationToken =
                snapshot.SourceMessageLocalIncarnationToken;
            localTaskEditorCreationOperationId = snapshot.CreationOperationId;
            localTaskDeleteRequest = null;
            localTaskDeleteRequestRevision = checked(localTaskDeleteRequestRevision + 1);
            isLocalTaskDeleteConfirmationOpen = false;
            localTaskEditorEpoch = checked(localTaskEditorEpoch + 1);
            localTaskEditorViewNeedsReview = localTaskFeedbackNotificationDebt;
            stored = true;
            retainBeforeCallbacks?.Invoke();
            RetainLocalTaskUnfinishedRawCapture(originalDecisionProjection);
            if (originalDecisionProjection?.OwnedProjectionOffer is { } offered &&
                ReferenceEquals(offered, taskAutomaticAcceptedOffer) &&
                offered.Owner.EditorIntent == ticket &&
                offered.Owner.EditorEpoch == localTaskEditorEpoch)
                acceptedDecisionProjection = offered;

            foreach (var property in changed)
            {
                if (!Owns()) return false;
                if (property == nameof(IsLocalTaskEditorOpen))
                    OnIsLocalTaskEditorOpenChanged(snapshot.Open);
                // A nested equal choice can supersede this projection without
                // changing storage. The raw event is still owed for the value
                // actually stored; derived/status tails remain owner-gated.
                if (IsCurrentLocalTaskEditorActor && FieldStillCurrent(property))
                {
                    OnPropertyChanged(property);
                    notified.Add(property);
                }
            }
            if (!Owns()) return false;
            if (localTaskFeedbackNotificationDebt)
            {
                var feedbackRevision = localTaskFeedbackAssignmentRevision;
                var debtRevision = localTaskFeedbackDebtRevision;
                var feedbackValue = localTaskFeedback;
                feedbackReplayAttempted = true;
                OnPropertyChanged(nameof(LocalTaskFeedback));
                feedbackReplayAttempted = false;
                if (!Owns() ||
                    feedbackRevision != localTaskFeedbackAssignmentRevision ||
                    debtRevision != localTaskFeedbackDebtRevision ||
                    !string.Equals(feedbackValue, localTaskFeedback,
                        StringComparison.Ordinal) ||
                    !localTaskFeedbackNotificationDebt) return false;
                localTaskFeedbackNotificationDebt = false;
                localTaskEditorViewNeedsReview = false;
            }
            NotifyTasksCompanionChanged();
            completed = Owns() && !localTaskFeedbackNotificationDebt &&
                !localTaskEditorViewNeedsReview;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (feedbackReplayAttempted)
            {
                localTaskFeedbackDebtRevision = checked(localTaskFeedbackDebtRevision + 1);
                localTaskFeedbackNotificationDebt = true;
                localTaskEditorViewNeedsReview = true;
            }
            if (Owns())
            {
                localTaskEditorViewNeedsReview = true;
                try { OnPropertyChanged(nameof(CanSaveLocalTask)); }
                catch (Exception) { /* The save gate reads the private hold. */ }
            }
            return false;
        }
        finally
        {
            if (stored && IsCurrentLocalTaskEditorActor)
            {
                foreach (var property in changed)
                {
                    if (notified.Contains(property) || !FieldStillCurrent(property)) continue;
                    try { OnPropertyChanged(property); }
                    catch (Exception error) when (error is not OutOfMemoryException)
                    {
                        // Even a newer equal intent may have emitted no field
                        // event. Keep the editor held until an owned replay
                        // confirms every stored field notification.
                        localTaskEditorViewNeedsReview = true;
                        completed = false;
                        try { OnPropertyChanged(nameof(CanSaveLocalTask)); }
                        catch (Exception notificationError) when (
                            notificationError is not OutOfMemoryException)
                        { /* The private save gate stays held. */ }
                    }
                }
            }
            if (Volatile.Read(ref localTaskEditorProjectionOwner) == ticket)
            {
                Volatile.Write(ref localTaskEditorProjectionOwner, 0);
                try { OnPropertyChanged(nameof(CanSaveLocalTask)); }
                catch (Exception error) when (error is not OutOfMemoryException)
                {
                    if (ticket == localTaskEditorIntentRevision)
                        localTaskEditorViewNeedsReview = true;
                    completed = false;
                }
            }
        }
        var originalReturn = completed && ticket == localTaskEditorIntentRevision && externalOwns();
        FinishTaskAutomaticAcceptedInputTail(originalReturn ? acceptedDecisionProjection : null);
        return originalReturn;
    }
}

public sealed partial class MainWindowViewModel
{
    private readonly object localTaskSourceCaptureGate = new();
    private ActorResultPublicationHandoff? localTaskSourceCaptureHandoff;
    private TaskCompletionSource<bool>? localTaskSourceCaptureSettlement;
    private Task localTaskEditorOperationJoin = Task.CompletedTask;
    private LocalTaskSaveEffectReceipt? localTaskSaveEffectReceipt;
    private Task? localTaskSourceCaptureCloseJoin;
    private CancellationTokenSource? localTaskSourceCaptureCancellation;
    private bool localTaskSourceCaptureClosed;
    private long localTaskSourceCaptureRevision;
    private long localTaskSaveAdmissionRevision;
    private bool localTaskSaveInFlight;
    private bool localTaskMutationInFlight;
    private long localTaskMutationAdmissionRevision;

    private sealed record LocalTaskSaveEffectReceipt(
        string TaskId, string? CreationOperationId,
        string? SourceAccountIncarnationId,
        string? SourceMessageLocalIncarnationToken);

    private sealed record LocalTaskMailSelection(
        AccountNodeViewModel ContextAccount,
        AccountNodeViewModel Account,
        MessageRowViewModel Row,
        object ListReceipt,
        long AccountSetterRevision,
        long MessageSetterRevision,
        long LeaseGeneration,
        long ViewGeneration,
        long ReaderGeneration,
        long EditorIntent,
        long EditorEpoch,
        LocalTaskItemViewModel? EditorSelection,
        bool EditorOpen,
        string? CreationOperationId,
        MailSourceCaptureRequest Request,
        string Subject,
        string Sender);

    private bool CanAdmitTaskSourceCaptureActor =>
        AllowsAppEffect(TapalAppEffect.LocalTaskJournal) && !disposed && !Volatile.Read(ref startupShutdownRequested) &&
        statusPresentationActor is { IsCurrentActor: true } actor &&
        (!actor.IsHeadless ||
            (mcpHeadlessHost is not null &&
             ReferenceEquals(mcpHeadlessHost.Binding, actor)));

    private LocalTaskMailSelection? CaptureTaskMailSelection()
    {
        if (!CanAdmitTaskSourceCaptureActor || !HasVerifiedMailContentPresentation ||
            mailContentListReceipt is not { } list ||
            VisibleSelectedMessage is not { } row ||
            selectedAccount is not { } contextAccount ||
            string.IsNullOrWhiteSpace(row.Summary.LocalIncarnationToken))
            return null;
        // A unified list still displays a row from one exact local account.
        // The unique live account node supplies that account's incarnation;
        // the unified node itself cannot stand in for source identity.
        var matchingAccounts = Accounts.Where(candidate =>
            !candidate.IsUnified && !candidate.IsLegacySampleCandidate &&
            string.Equals(candidate.Id, row.AccountId, StringComparison.Ordinal))
            .Take(2).ToArray();
        if (matchingAccounts.Length != 1 ||
            string.IsNullOrWhiteSpace(matchingAccounts[0].AccountIncarnationId) ||
            (!contextAccount.IsUnified && !ReferenceEquals(contextAccount, matchingAccounts[0])))
            return null;
        var account = matchingAccounts[0];
        var selectedAccountRevision = selectedAccountSetterRevision;
        var selectedMessageRevision = selectedMessageSetterRevision;
        var lease = mailContentPresentationLeaseGate.Generation;
        var view = mailWorkspaceSession.ViewGeneration;
        var reader = mailWorkspaceSession.ReaderGeneration;
        if (!HasVerifiedMailContentPresentation ||
            !ReferenceEquals(list, mailContentListReceipt) ||
            !ReferenceEquals(row, VisibleSelectedMessage) ||
            !ReferenceEquals(contextAccount, selectedAccount) ||
            !Accounts.Any(candidate => ReferenceEquals(candidate, account)) ||
            selectedAccountRevision != selectedAccountSetterRevision ||
            selectedMessageRevision != selectedMessageSetterRevision ||
            lease != mailContentPresentationLeaseGate.Generation ||
            view != mailWorkspaceSession.ViewGeneration ||
            reader != mailWorkspaceSession.ReaderGeneration)
            return null;
        return new LocalTaskMailSelection(contextAccount, account, row, list,
            selectedAccountRevision, selectedMessageRevision, lease, view, reader,
            localTaskEditorIntentRevision, localTaskEditorEpoch, selectedLocalTask,
            isLocalTaskEditorOpen, localTaskEditorCreationOperationId,
            new MailSourceCaptureRequest(row.AccountId, account.AccountIncarnationId!,
                row.Id, row.Summary.LocalIncarnationToken!),
            row.Subject, row.Sender);
    }

    private bool OwnsTaskMailSelection(LocalTaskMailSelection selection,
        bool checkEditor)
    {
        if (!CanAdmitTaskSourceCaptureActor || !HasVerifiedMailContentPresentation ||
            !ReferenceEquals(mailContentListReceipt, selection.ListReceipt) ||
            !ReferenceEquals(VisibleSelectedMessage, selection.Row) ||
            !ReferenceEquals(selectedAccount, selection.ContextAccount) ||
            !Accounts.Any(candidate => ReferenceEquals(candidate, selection.Account)) ||
            selectedAccountSetterRevision != selection.AccountSetterRevision ||
            selectedMessageSetterRevision != selection.MessageSetterRevision ||
            mailContentPresentationLeaseGate.Generation != selection.LeaseGeneration ||
            mailWorkspaceSession.ViewGeneration != selection.ViewGeneration ||
            mailWorkspaceSession.ReaderGeneration != selection.ReaderGeneration ||
            !string.Equals(selection.Account.Id, selection.Request.AccountId,
                StringComparison.Ordinal) ||
            !string.Equals(selection.Account.AccountIncarnationId,
                selection.Request.ExpectedAccountIncarnationId, StringComparison.Ordinal) ||
            !string.Equals(selection.Row.Id, selection.Request.MessageId,
                StringComparison.Ordinal) ||
            !string.Equals(selection.Row.Summary.LocalIncarnationToken,
                selection.Request.ExpectedMessageLocalIncarnationToken,
                StringComparison.Ordinal)) return false;
        return !checkEditor ||
            (localTaskEditorIntentRevision == selection.EditorIntent &&
             localTaskEditorEpoch == selection.EditorEpoch &&
             ReferenceEquals(selectedLocalTask, selection.EditorSelection) &&
             isLocalTaskEditorOpen == selection.EditorOpen &&
             string.Equals(localTaskEditorCreationOperationId,
                 selection.CreationOperationId, StringComparison.Ordinal));
    }

    private bool TryBeginTaskSourceCapture(
        out long revision, out TaskCompletionSource<bool>? settlement,
        out CancellationToken cancellationToken)
    {
        revision = 0;
        settlement = null;
        cancellationToken = default;
        if (!CanAdmitTaskSourceCaptureActor) return false;
        lock (localTaskSourceCaptureGate)
        {
            if (localTaskSourceCaptureClosed || localTaskSourceCaptureSettlement is not null)
                return false;
            if (!EnsureLocalTaskActorHandoff()) return false;
            localTaskSourceCaptureCancellation =
                CancellationTokenSource.CreateLinkedTokenSource(startupLifetimeCancellation.Token);
            cancellationToken = localTaskSourceCaptureCancellation.Token;
            revision = checked(++localTaskSourceCaptureRevision);
            settlement = new(TaskCreationOptions.RunContinuationsAsynchronously);
            localTaskSourceCaptureSettlement = settlement;
            return true;
        }
    }

    private bool EnsureLocalTaskActorHandoff()
    {
        if (localTaskSourceCaptureHandoff is not null) return true;
        if (statusPresentationActor is { IsHeadless: false } live && live.IsCurrentActor)
            localTaskSourceCaptureHandoff =
                ActorResultPublicationHandoff.ForCurrentLiveActor(live);
        else if (statusPresentationActor is { IsHeadless: true } headless &&
                 headless.IsCurrentActor && mcpHeadlessHost is { } host &&
                 ReferenceEquals(host.Binding, headless))
            localTaskSourceCaptureHandoff =
                ActorResultPublicationHandoff.ForHeadlessHost(host);
        return localTaskSourceCaptureHandoff is not null;
    }

    private Task StartLocalTaskEditorOperation(Func<long, Task> operation, bool recoveryOnly = false,
        Func<bool>? recoveryAdmission = null, TaskAutomaticCheckpointParent? originalAutomaticParent = null,
        bool afterAutomaticJoin = false)
    {
        if (originalAutomaticParent is null && !afterAutomaticJoin && taskAutomaticCheckpoints is not null)
            return StartTaskActionAfterAutomaticCheckpointAsync(operation, recoveryOnly, recoveryAdmission);
        if (!CanAdmitTaskSourceCaptureActor)
        {
            if (originalAutomaticParent?.Automatic == true)
                originalAutomaticParent.KnownPreBodyRefusal = true;
            return Task.CompletedTask;
        }
        if (recoveryOnly && recoveryAdmission?.Invoke() != true)
        {
            if (originalAutomaticParent?.Automatic == true)
                originalAutomaticParent.KnownPreBodyRefusal = true;
            return Task.CompletedTask;
        }
        if (!recoveryOnly && !Volatile.Read(ref localTaskSaveInFlight) && HasUnresolvedLocalTaskUnfinishedSave())
        {
            _ = SetLocalTaskFeedback(
                "An earlier save still needs review. Keep this draft open; another Save is held until that result can be confirmed.",
                () => CanAdmitTaskSourceCaptureActor && HasUnresolvedLocalTaskUnfinishedSave());
            return Task.CompletedTask;
        }
        TaskCompletionSource<bool> settlement;
        LocalTaskUnfinishedCompletionPublication completionPublication;
        long revision;
        lock (localTaskSourceCaptureGate)
        {
            if (localTaskSourceCaptureClosed || localTaskSaveInFlight ||
                localTaskMutationInFlight || HasUnresolvedLocalTaskCompletionPublication())
            {
                if (originalAutomaticParent?.Automatic == true)
                    originalAutomaticParent.KnownPreBodyRefusal = true;
                return Task.CompletedTask;
            }
            if (!EnsureLocalTaskActorHandoff())
            {
                if (originalAutomaticParent?.Automatic == true)
                    originalAutomaticParent.EntryFailure ??= new InvalidOperationException(
                        "The original Task actor handoff was not confirmed; this is not a clean body refusal.");
                return Task.CompletedTask;
            }
            revision = originalAutomaticParent?.Automatic == true
                ? Volatile.Read(ref localTaskSaveAdmissionRevision)
                : checked(++localTaskSaveAdmissionRevision);
            localTaskSaveInFlight = true;
            settlement = new(TaskCreationOptions.RunContinuationsAsynchronously);
            completionPublication = new(CaptureLocalTaskUnfinishedOwner(),
                localTaskSourceCaptureHandoff!, settlement.Task);
            localTaskUnfinishedCompletionPublication = completionPublication;
            if (originalAutomaticParent is not null)
            {
                originalAutomaticParent.ActualAdmission = revision;
                originalAutomaticParent.Completion = completionPublication;
                completionPublication.AutomaticCheckpoint = originalAutomaticParent.Automatic;
            }
            // The actual runner is retained before its start receipt is
            // released, so close cannot miss its later actor publication.
            completionPublication.Runner = RunLocalTaskCompletionPublicationAsync(completionPublication);
            var admitted = Task.WhenAll(settlement.Task, completionPublication.Runner);
            localTaskEditorOperationJoin = localTaskEditorOperationJoin.IsCompletedSuccessfully
                ? admitted : Task.WhenAll(localTaskEditorOperationJoin, admitted);
        }
        // RunAsync executes Save's validation and immutable input capture
        // synchronously up to its first awaited store operation. Only then
        // notify bindings that a write is in flight; an observer cannot
        // substitute a different draft into the already admitted write.
        var running = RunAsync();
        if (originalAutomaticParent?.Automatic != true)
            RetainLocalTaskUnfinishedOriginalTasks(revision, running, settlement.Task);
        completionPublication.OriginalOperation = running;
        completionPublication.Start.TrySetResult(running);
        if (Volatile.Read(ref localTaskSaveInFlight))
        {
            var editorIntentAtNotice = localTaskEditorIntentRevision;
            try
            {
                OnPropertyChanged(nameof(CanSaveLocalTask));
                OnPropertyChanged(nameof(CanReturnToLocalTaskSource));
                OnPropertyChanged(nameof(CanDeleteLocalTask));
                OnPropertyChanged(nameof(CanRequestLocalTaskWritebackReview));
                OnPropertyChanged(nameof(CanKeepLocalTaskLocal));
                NotifyTaskWorkspaceAvailability(() => IsCurrentLocalTaskEditorActor &&
                    revision == Volatile.Read(ref localTaskSaveAdmissionRevision) &&
                    editorIntentAtNotice == localTaskEditorIntentRevision);
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                if (originalAutomaticParent?.Automatic == true)
                    originalAutomaticParent.EntryNotificationFailure ??= error;
                if (revision == Volatile.Read(ref localTaskSaveAdmissionRevision) &&
                    editorIntentAtNotice == localTaskEditorIntentRevision)
                    Volatile.Write(ref localTaskEditorViewNeedsReview, true);
            }
        }
        return running;
        async Task RunAsync()
        {
            try { await operation(revision); }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                if (originalAutomaticParent?.Automatic != true)
                    RetainLocalTaskUnfinishedOriginalFailure(revision, error);
                throw;
            }
            finally
            {
                lock (localTaskSourceCaptureGate)
                {
                    if (revision == localTaskSaveAdmissionRevision)
                        localTaskSaveInFlight = false;
                }
                try
                {
                    var published = await PublishTaskSourceCaptureAsync(() =>
                    {
                        OnPropertyChanged(nameof(CanSaveLocalTask));
                        OnPropertyChanged(nameof(CanReturnToLocalTaskSource));
                        OnPropertyChanged(nameof(CanDeleteLocalTask));
                        OnPropertyChanged(nameof(CanRequestLocalTaskWritebackReview));
                        OnPropertyChanged(nameof(CanKeepLocalTaskLocal));
                        NotifyTaskWorkspaceAvailability(() => IsCurrentLocalTaskEditorActor &&
                            revision == Volatile.Read(ref localTaskSaveAdmissionRevision));
                    }, originalAutomaticParent?.Automatic == true ? originalAutomaticParent : null);
                    if (!published && revision == Volatile.Read(ref localTaskSaveAdmissionRevision))
                    {
                        Volatile.Write(ref localTaskEditorViewNeedsReview, true);
                        var facts = Volatile.Read(ref localTaskUnfinishedSaveFacts);
                        if (originalAutomaticParent?.Automatic != true && facts is not null && facts.Admission == revision)
                            RetainLocalTaskUnfinishedCleanupAttention(facts, LocalTaskSaveAttentionReason.FinalPublication);
                    }
                }
                catch (Exception error) when (error is not OutOfMemoryException)
                {
                    if (originalAutomaticParent?.Automatic == true)
                        originalAutomaticParent.CorePublicationFailure ??= error;
                    if (revision == Volatile.Read(ref localTaskSaveAdmissionRevision))
                        Volatile.Write(ref localTaskEditorViewNeedsReview, true);
                    if (originalAutomaticParent?.Automatic != true)
                        RetainLocalTaskUnfinishedFinalPublicationFailure(revision, error);
                }
                settlement.TrySetResult(true);
            }
        }
    }

    private bool OwnsTaskSourceCapture(long revision) =>
        !disposed && !Volatile.Read(ref startupShutdownRequested) &&
        revision == Volatile.Read(ref localTaskSourceCaptureRevision) &&
        !localTaskSourceCaptureClosed;

    private async Task<bool> PublishTaskSourceCaptureAsync(Action action,
        TaskAutomaticCheckpointParent? originalAutomaticParent = null)
    {
        // Default callers retain their original Boolean/exception behavior.
        // The supplied automatic receiver is already rooted before this entry.
        if (originalAutomaticParent is not null) originalAutomaticParent.CorePublicationEntered = true;
        var handoff = localTaskSourceCaptureHandoff;
        if (handoff is null || disposed) return Returned(false);
        StatusActorSubmission admission;
        try
        {
            if (originalAutomaticParent is not null) originalAutomaticParent.CoreActorSubmissionEntered = true;
            admission = handoff.TrySubmit(() =>
            {
                if (disposed) return;
                if (originalAutomaticParent is not null) originalAutomaticParent.CorePublicationActionEntered = true;
                try
                {
                    action();
                    if (originalAutomaticParent is not null) originalAutomaticParent.CorePublicationActionReturned = true;
                }
                catch (Exception error) when (error is not OutOfMemoryException)
                {
                    if (originalAutomaticParent is not null) originalAutomaticParent.CorePublicationCallbackFailure ??= error;
                    throw;
                }
            });
            if (originalAutomaticParent is not null) originalAutomaticParent.CorePublicationSubmission = admission;
        }
        catch (Exception error) when (error is not OutOfMemoryException) { return Returned(false, error); }
        if (admission.Admission != StatusActorAdmission.Accepted || admission.Receipt is null)
            return Returned(false);
        var actual = admission.Receipt.Settlement;
        if (originalAutomaticParent is not null) originalAutomaticParent.CorePublicationTask = actual;
        try
        {
            var outcome = await actual;
            if (originalAutomaticParent is not null) originalAutomaticParent.CorePublicationOutcome = outcome;
            return Returned(outcome == StatusActorTurnOutcome.Completed);
        }
        catch (Exception error) when (error is not OutOfMemoryException) { return Returned(false, error); }
        bool Returned(bool published, Exception? failure = null)
        {
            if (originalAutomaticParent is not null)
            {
                originalAutomaticParent.CorePublicationFailure ??= failure;
                originalAutomaticParent.CorePublicationResult = published;
                originalAutomaticParent.CorePublicationReturned = true;
            }
            return published;
        }
    }

    private async Task RunTaskSourceCaptureAsync()
    {
        // Refusal is effect-free. Capture the UI/account/editor cohort before
        // verifier IO or any callback-capable status/actor-handoff setup.
        var selection = CaptureTaskMailSelection();
        if (selection is null || queryService is not IMailSourceLifetimeVerificationService verifier)
        {
            if (CanAdmitTaskSourceCaptureActor)
                LocalTaskFeedback = "This message's original local source cannot be confirmed. Create an unlinked local task if needed.";
            return;
        }
        if (!TryBeginTaskSourceCapture(out var revision, out var settlement,
                out var cancellationToken))
            return;
        try
        {
            if (!OwnsTaskSourceCapture(revision) ||
                !OwnsTaskMailSelection(selection, checkEditor: true)) return;
            MailSourceCaptureReceipt observation;
            try
            {
                observation = await verifier.CaptureMailSourceLifetimeAsync(
                    selection.Request, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            { return; }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                _ = await PublishTaskSourceCaptureAsync(() =>
                {
                    bool Owns() => OwnsTaskSourceCapture(revision) &&
                        OwnsTaskMailSelection(selection, checkEditor: true);
                    _ = SetLocalTaskFeedback(
                        "The local source could not be verified. Your current task draft was retained.",
                        Owns);
                });
                return;
            }
            _ = await PublishTaskSourceCaptureAsync(() =>
            {
                if (!OwnsTaskSourceCapture(revision) ||
                    !OwnsTaskMailSelection(selection, checkEditor: true)) return;
                var source = observation.Source;
                if (source is null ||
                    !string.Equals(source.AccountId, selection.Request.AccountId,
                        StringComparison.Ordinal) ||
                    !string.Equals(source.AccountIncarnationId,
                        selection.Request.ExpectedAccountIncarnationId, StringComparison.Ordinal) ||
                    !string.Equals(source.MessageId, selection.Request.MessageId,
                        StringComparison.Ordinal) ||
                    !string.Equals(source.MessageLocalIncarnationToken,
                        selection.Request.ExpectedMessageLocalIncarnationToken,
                        StringComparison.Ordinal))
                {
                    _ = SetLocalTaskFeedback(
                        "The original local source is unavailable. Your current task draft was retained.",
                        () => OwnsTaskSourceCapture(revision) &&
                              OwnsTaskMailSelection(selection, checkEditor: true));
                    return;
                }
                var snapshot = new LocalTaskEditorSnapshot(null, true,
                    selection.Subject, $"Follow up with {selection.Sender}.",
                    string.Empty, string.Empty, LocalTaskStatus.Open,
                    source.MessageId, source.AccountId, selection.Subject, selection.Sender,
                    source.AccountIncarnationId, source.MessageLocalIncarnationToken, null);
                if (!TryProjectLocalTaskEditor(snapshot,
                        () => OwnsTaskSourceCapture(revision) &&
                              OwnsTaskMailSelection(selection, checkEditor: false))) return;
                if (!AdmitIndependentNewTaskEditor()) return;
                if (!OwnsTaskSourceCapture(revision) ||
                    !OwnsTaskMailSelection(selection, checkEditor: false) ||
                    !ReferenceEquals(selectedLocalTask, null) ||
                    localTaskEditorSourceMessageId != source.MessageId ||
                    localTaskEditorSourceAccountIncarnationId != source.AccountIncarnationId ||
                    localTaskEditorSourceMessageLocalIncarnationToken !=
                        source.MessageLocalIncarnationToken) return;
                var projectedIntent = localTaskEditorIntentRevision;
                bool OwnsProjected() => OwnsTaskSourceCapture(revision) &&
                    OwnsTaskMailSelection(selection, checkEditor: false) &&
                    projectedIntent == localTaskEditorIntentRevision &&
                    localTaskEditorSourceAccountIncarnationId == source.AccountIncarnationId &&
                    localTaskEditorSourceMessageLocalIncarnationToken ==
                        source.MessageLocalIncarnationToken;
                if (!SetLocalTaskFeedback(
                        "Linked to the verified local message. Saving creates only a local task.",
                        OwnsProjected)) return;
                if (!OwnsProjected()) return;
                NotifyTasksCompanionChanged();
                if (!OwnsProjected()) return;
                var statusBefore = Interlocked.Read(ref forwardStatusAssignmentVersion);
                if (statusBefore == Interlocked.Read(ref forwardStatusAssignmentVersion) &&
                    OwnsProjected())
                    SetStatusText("Task prepared from verified local mail",
                        assignment => assignment == statusBefore + 1 && OwnsProjected());
            });
        }
        finally
        {
            CancellationTokenSource? retired = null;
            lock (localTaskSourceCaptureGate)
            {
                if (ReferenceEquals(localTaskSourceCaptureSettlement, settlement))
                {
                    localTaskSourceCaptureSettlement = null;
                    retired = localTaskSourceCaptureCancellation;
                    localTaskSourceCaptureCancellation = null;
                }
                settlement?.TrySetResult(true);
            }
            retired?.Dispose();
        }
    }

    private Task CloseTaskSourceCaptureOwnership() => CloseTaskSourceCaptureAfterAutomaticCheckpoint();

    private Task CloseTaskSourceCaptureOwnershipCore()
    {
        CancellationTokenSource? cancellation;
        CancellationTokenSource? returnCancellation;
        CancellationTokenSource? listCancellation;
        Task[] listSettlements;
        Task completion;
        lock (localTaskSourceCaptureGate)
        {
            if (localTaskSourceCaptureCloseJoin is not null)
                return localTaskSourceCaptureCloseJoin;
            localTaskSourceCaptureClosed = true;
            Interlocked.Increment(ref localTaskSourceCaptureRevision);
            cancellation = localTaskSourceCaptureCancellation;
            returnCancellation = localTaskSourceReturnCancellation;
            lock (taskListReadGate)
            {
                listCancellation = taskListReadCancellation;
                listSettlements = taskListActiveSettlements.ToArray();
            }
            completion = localTaskSourceCaptureSettlement?.Task ?? Task.CompletedTask;
            Task publication = localTaskSourceCaptureHandoff?.Completion ?? Task.CompletedTask;
            try { publication = localTaskSourceCaptureHandoff?.CloseAdmission() ?? publication; }
            catch (Exception error) when (error is not OutOfMemoryException)
            { publication = Task.WhenAll(publication, Task.FromException(error)); }
            localTaskSourceCaptureCloseJoin = Task.WhenAll(
                completion, localTaskEditorOperationJoin,
                Task.WhenAll(listSettlements),
                publication);
        }
        try { cancellation?.Cancel(); }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            lock (localTaskSourceCaptureGate)
                localTaskSourceCaptureCloseJoin = Task.WhenAll(
                    localTaskSourceCaptureCloseJoin!, Task.FromException(error));
        }
        try { returnCancellation?.Cancel(); }
        catch (ObjectDisposedException)
        { /* The completed Return retired its CTS before close reached Cancel. */ }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            lock (localTaskSourceCaptureGate)
                localTaskSourceCaptureCloseJoin = Task.WhenAll(
                    localTaskSourceCaptureCloseJoin!, Task.FromException(error));
        }
        try { listCancellation?.Cancel(); }
        catch (ObjectDisposedException)
        { /* The read may have completed while close captured its source. */ }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            lock (localTaskSourceCaptureGate)
                localTaskSourceCaptureCloseJoin = Task.WhenAll(
                    localTaskSourceCaptureCloseJoin!, Task.FromException(error));
        }
        return localTaskSourceCaptureCloseJoin!;
    }
}
