using System.Globalization;
using System.Security.Cryptography;
using CommunityToolkit.Mvvm.Input;
using Tapal.App.Services;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private Task<bool> ReloadLocalTasksAsync(
        CancellationToken cancellationToken,
        Func<bool>? applyIf = null) =>
        LoadLocalTasksAsync(reset: true, cancellationToken, applyIf);

    private bool IsLocalTaskEditorDirty()
    {
        if (!IsLocalTaskEditorOpen) return false;
        var item = SelectedLocalTask?.Item;
        if (item is null) return true;
        return LocalTaskTitle != item.Title || LocalTaskNotes != item.Notes ||
            LocalTaskDueAt != FormatLocalTaskDate(item.DueAtUtc) ||
            LocalTaskReminderAt != FormatLocalTaskDate(item.ReminderAtUtc) ||
            SelectedLocalTaskStatus != item.Status || SelectedLocalTaskPriority != item.Priority || SelectedLocalTaskListId != item.ListId ||
            localTaskEditorSourceMessageId != item.SourceMessageId ||
            localTaskEditorSourceAccountId != item.SourceAccountId ||
            localTaskEditorSourceAccountIncarnationId != item.SourceAccountIncarnationId ||
            localTaskEditorSourceMessageLocalIncarnationToken !=
                item.SourceMessageLocalIncarnationToken ||
            localTaskEditorSourceSubject != item.SourceMessageSubject ||
            localTaskEditorSourceSender != item.SourceSender;
    }

    private LocalTaskItemViewModel? SelectLocalTaskInList(LocalTaskItem item,
        Func<LocalTaskItemViewModel, LocalTaskEditorSnapshot> editor,
        Func<bool> stillOwns,
        Action<LocalTaskItemViewModel>? beforeEditorProjection = null,
        TaskAutomaticCheckpointParent? originalDecisionProjection = null)
    {
        if (!stillOwns()) return null;
        var view = new LocalTaskItemViewModel(item, ShellLocalization);
        var index = LocalTasks
            .Select((candidate, position) => (candidate, position))
            .Where(entry => string.Equals(entry.candidate.Id, item.Id, StringComparison.OrdinalIgnoreCase))
            .Select(entry => entry.position)
            .DefaultIfEmpty(-1)
            .First();
        if (index < 0)
        {
            // Keep a committed create visible even when the current search
            // would hide it. The visible insertion is not a database page:
            // pagination must wait for a first-page refresh.
            Interlocked.Increment(ref localTaskListMutationRevision);
            taskListQueryNeedsRefresh = true;
            companionLoadedAtUtc.Remove(CompanionRailKind.Tasks);
            ((TaskListTrackedCollection)LocalTasks).MutateOwned(() => LocalTasks.Add(view));
        }
        else
        {
            Interlocked.Increment(ref localTaskListMutationRevision);
            taskListQueryNeedsRefresh = true;
            companionLoadedAtUtc.Remove(CompanionRailKind.Tasks);
            ((TaskListTrackedCollection)LocalTasks).MutateOwned(() => LocalTasks[index] = view);
        }
        if (!stillOwns()) return null;
        var snapshot = editor(view);
        beforeEditorProjection?.Invoke(view);
        Func<bool> ownsEditor = beforeEditorProjection is null
            ? () => IsCurrentLocalTaskEditorActor
            : () => IsCurrentLocalTaskEditorActor && stillOwns();
        if (beforeEditorProjection is not null && !stillOwns() ||
            !TryProjectLocalTaskEditor(snapshot, ownsEditor,
                originalDecisionProjection: originalDecisionProjection)) return null;
        return ReferenceEquals(SelectedLocalTask, view) ? view : null;
    }

    private Task<bool> LoadLocalTasksAsync(
        bool reset,
        CancellationToken cancellationToken,
        Func<bool>? applyIf = null) =>
        StartOwnedLocalTaskListReadAsync(reset, cancellationToken, applyIf);

    [RelayCommand]
    private async Task SearchLocalTasksAsync()
    {
        _ = await LoadLocalTasksAsync(reset: true, CancellationToken.None);
    }

    [RelayCommand]
    private async Task ClearLocalTaskSearchAsync()
    {
        if (!CanAdmitTaskSourceCaptureActor) return;
        var queryAtStart = taskListQueryRevision;
        var readAtStart = Volatile.Read(ref taskListReadRevision);
        var wasEmpty = string.IsNullOrEmpty(LocalTaskSearchText);
        LocalTaskSearchText = string.Empty;
        if (!CanAdmitTaskSourceCaptureActor ||
            !string.IsNullOrEmpty(LocalTaskSearchText) ||
            taskListQueryRevision != queryAtStart + (wasEmpty ? 0 : 2) ||
            readAtStart != Volatile.Read(ref taskListReadRevision)) return;
        await SearchLocalTasksAsync();
    }

    private bool CanLoadMoreLocalTasksPage() => CanLoadMoreLocalTasks;

    [RelayCommand(CanExecute = nameof(CanLoadMoreLocalTasksPage))]
    private async Task LoadMoreLocalTasksAsync()
    {
        _ = await LoadLocalTasksAsync(reset: false, CancellationToken.None);
    }

    [RelayCommand]
    private async Task RefreshLocalTasksAsync()
    {
        if (!await ReloadLocalTasksAsync(CancellationToken.None)) return;
        // Reminder delivery has a separate native effect owner. Keep its
        // presenter's lifecycle open; this list receipt does not certify it.
        if (statusPresentationActor is { IsHeadless: true }) return;
        var queryAtRefresh = taskListQueryRevision;
        var readAtRefresh = Volatile.Read(ref taskListReadRevision);
        var reconciled = false;
        try
        {
            await ReconcileNativeTaskReminderScheduleAsync(CancellationToken.None);
            reconciled = true;
            await CheckDueTaskReminderNotificationsAsync(CancellationToken.None);
        }
        catch (Exception error) when (IsExpectedLocalTaskException(error) ||
                                      IsNotificationDispatchFailure(error))
        {
            _ = await PublishTaskSourceCaptureAsync(() =>
                AddAudit("TAPAL", "Task reminder refresh needs review",
                    error.GetType().Name));
        }
        if (reconciled && !disposed &&
            queryAtRefresh == taskListQueryRevision &&
            readAtRefresh == Volatile.Read(ref taskListReadRevision) &&
            !IsLocalTaskEditorDirty())
        {
            try
            {
                _ = await ReloadLocalTasksAsync(
                    CancellationToken.None,
                    () => !disposed && queryAtRefresh == taskListQueryRevision);
            }
            catch (Exception error) when (IsExpectedLocalTaskException(error))
            {
                _ = await PublishTaskSourceCaptureAsync(() =>
                    AddAudit("TAPAL", "Task reminder refresh needs review",
                        error.GetType().Name));
            }
        }
    }

    [RelayCommand]
    private void NewLocalTask()
    {
        _ = TryPrepareIndependentNewLocalTaskEditor(CaptureIndependentNewLocalTaskEditor(string.Empty),
            "New local task. Add a title, optional dates, and save when ready.",
            () => IsCurrentLocalTaskEditorActor);
    }

    private LocalTaskEditorSnapshot CaptureIndependentNewLocalTaskEditor(string due) =>
        EmptyLocalTaskEditor(open: true) with
        {
            Due = due,
            ListId = localTaskListCatalogueConfirmed &&
                localTaskLists.Any(list => list.Id == LocalTaskListFilter?.ListId)
                ? LocalTaskListFilter?.ListId : null
        };

    private bool TryPrepareIndependentNewLocalTaskEditor(LocalTaskEditorSnapshot snapshot,
        string feedback, Func<bool> externalOwns, Action? beforeFeedback = null)
    {
        if (!TryProjectLocalTaskEditor(snapshot, externalOwns)) return false;
        var intent = localTaskEditorIntentRevision;
        bool Owns() => IsCurrentLocalTaskEditorActor && externalOwns() &&
            intent == localTaskEditorIntentRevision &&
            SelectedLocalTask is null && IsLocalTaskEditorOpen &&
            !localTaskEditorViewNeedsReview;
        if (!Owns() || !AdmitIndependentNewTaskEditor() || !Owns()) return false;
        beforeFeedback?.Invoke();
        if (!Owns() || !SetLocalTaskFeedback(feedback, Owns)) return false;
        if (!Owns()) return false;
        var statusBefore = Interlocked.Read(ref forwardStatusAssignmentVersion);
        if (Owns() && statusBefore == Interlocked.Read(ref forwardStatusAssignmentVersion))
            SetStatusText("New local task",
                assignment => assignment == statusBefore + 1 && Owns());
        return Owns();
    }

    [RelayCommand]
    private Task NewLocalTaskFromSelectedMessageAsync() => RunTaskSourceCaptureAsync();

    [RelayCommand]
    private Task SaveLocalTaskAsync() =>
        StartLocalTaskEditorOperation(SaveLocalTaskCoreAsync);

    private async Task SaveLocalTaskCoreAsync(long saveRevision)
    {
        // Capture the real original caller before any validation notification,
        // await or actor handoff. The later actor callback carries this exact
        // reference; its ExecutionContext is not the caller receipt.
        var originalSaveDecision = currentTaskAutomaticCheckpointParent.Value?.Owner is
            { Automatic: false } original && original.ActualAdmission == saveRevision
                ? original : null;
        if (!CanSaveLocalTaskDraft)
        {
            LocalTaskFeedback = taskListViewNeedsReview &&
                taskListIndependentNewEditorEpoch != localTaskEditorEpoch
                ? "Task list view needs a fresh read before saving the selected task. Refresh Tasks or start a new local task."
                : SelectedLocalTask is not null && !LocalTasks.Contains(SelectedLocalTask)
                    ? "The selected task is no longer in this list. Refresh Tasks before editing it."
                : "Enter a task title before saving.";
            return;
        }

        if (!TryParseLocalTaskDate(LocalTaskDueAt, "due date", out var dueAtUtc) ||
            !TryParseLocalTaskDate(LocalTaskReminderAt, "reminder", out var reminderAtUtc))
        {
            return;
        }

        if (dueAtUtc is not null && reminderAtUtc is not null && reminderAtUtc > dueAtUtc)
        {
            LocalTaskFeedback = "Reminder must be at or before the due date.";
            return;
        }

        var selectedViewAtStart = SelectedLocalTask;
        var selectedTaskId = selectedViewAtStart?.Id;
        var expectedTask = selectedViewAtStart?.Item;
        var linkedSaveRevalidation = CaptureJournalTaskSaveRevalidation(expectedTask, saveRevision);
        var listId = SelectedLocalTaskListId;
        var queryRevision = taskListQueryRevision;
        var readRevision = Volatile.Read(ref taskListReadRevision);
        var listAssignment = expectedTask is not null && expectedTask.ListId == listId ? null :
            new LocalTaskListAssignment(listId, listId is null ? null : localTaskLists.SingleOrDefault(list => list.Id == listId));
        // Actual bound token captured before this original Save assigns its
        // legitimate first creation operation. Equal public labels grant nothing.
        var taskCheckpointAtAdmission = BoundTaskCheckpoint(CaptureLocalTaskUnfinishedOwner());
        var creationOperationId = selectedTaskId is null
            ? localTaskEditorCreationOperationId ??= Guid.NewGuid().ToString("N")
            : null;
        var editorEpoch = localTaskEditorEpoch;
        var title = LocalTaskTitle;
        var notes = LocalTaskNotes;
        var dueText = LocalTaskDueAt;
        var reminderText = LocalTaskReminderAt;
        var status = SelectedLocalTaskStatus;
        var priority = SelectedLocalTaskPriority;
        var sourceMessageId = localTaskEditorSourceMessageId;
        var sourceAccountId = localTaskEditorSourceAccountId;
        var sourceAccountIncarnationId = localTaskEditorSourceAccountIncarnationId;
        var sourceMessageLocalIncarnationToken =
            localTaskEditorSourceMessageLocalIncarnationToken;
        var sourceSubject = localTaskEditorSourceSubject;
        var sourceSender = localTaskEditorSourceSender;
        var editorOpen = IsLocalTaskEditorOpen;
        var editorIntent = localTaskEditorIntentRevision;
        LocalTaskUnfinishedSaveFacts? unfinishedSave = null;
        bool EditorStillCurrent() =>
            (unfinishedSave is null ||
                OwnsLocalTaskUnfinishedContext(unfinishedSave.Owner) &&
                ReferenceEquals(selectedLocalTask?.Item, unfinishedSave.Owner.Item)) &&
            queryRevision == taskListQueryRevision && readRevision == Volatile.Read(ref taskListReadRevision) && SelectedLocalTaskListId == listId &&
            editorEpoch == localTaskEditorEpoch &&
            editorIntent == localTaskEditorIntentRevision &&
            ReferenceEquals(SelectedLocalTask, selectedViewAtStart) &&
            string.Equals(SelectedLocalTask?.Id, selectedTaskId, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(localTaskEditorCreationOperationId, creationOperationId, StringComparison.Ordinal) &&
            LocalTaskTitle == title && LocalTaskNotes == notes &&
            LocalTaskDueAt == dueText && LocalTaskReminderAt == reminderText &&
            SelectedLocalTaskStatus == status && SelectedLocalTaskPriority == priority &&
            IsLocalTaskEditorOpen == editorOpen &&
            string.Equals(localTaskEditorSourceMessageId, sourceMessageId, StringComparison.Ordinal) &&
            string.Equals(localTaskEditorSourceAccountId, sourceAccountId, StringComparison.Ordinal) &&
            string.Equals(localTaskEditorSourceAccountIncarnationId,
                sourceAccountIncarnationId, StringComparison.Ordinal) &&
            string.Equals(localTaskEditorSourceMessageLocalIncarnationToken,
                sourceMessageLocalIncarnationToken, StringComparison.Ordinal) &&
            string.Equals(localTaskEditorSourceSubject, sourceSubject, StringComparison.Ordinal) &&
            string.Equals(localTaskEditorSourceSender, sourceSender, StringComparison.Ordinal);

        LocalTaskItem item; IReadOnlyList<LocalTaskList>? savedLists = null;
        try
        {
            var draft = new LocalTaskDraft(
                    selectedTaskId,
                    title,
                    notes,
                    status,
                    dueAtUtc,
                    reminderAtUtc,
                    sourceMessageId,
                    sourceAccountId,
                    sourceSubject,
                    sourceSender,
                    CreationOperationId: creationOperationId)
                {
                    Priority = priority, ListAssignment = listAssignment,
                    SourceAccountIncarnationId = sourceAccountIncarnationId,
                    SourceMessageLocalIncarnationToken = sourceMessageLocalIncarnationToken
                };
            unfinishedSave = PrepareLocalTaskUnfinishedSave(saveRevision, draft, taskCheckpointAtAdmission);
            if (unfinishedSave is null) return;
            _ = await KeepPreparedTaskSaveCheckpointAsync(unfinishedSave, EditorStillCurrent);
            if (!EditorStillCurrent()) return;
            // Ordinary domain Save is independently authorized. Recovery's
            // real refusal/failure/debt stays retained; it is not a Task ACK.
            MarkLocalTaskUnfinishedStoreInvocation(unfinishedSave);
            if (localTaskStore is ILocalTaskListStore listStore)
            {
                var saving = listStore.SaveTaskWithListsAsync(expectedTask, draft, CancellationToken.None);
                unfinishedSave.StoreOperation = saving;
                var saved = await saving;
                unfinishedSave.ReturnedWorkspace = saved;
                item = saved.Task; savedLists = saved.Lists;
            }
            else
            {
                var saving = localTaskStore.SaveAsync(draft, CancellationToken.None);
                unfinishedSave.StoreOperation = saving;
                item = await saving;
            }
            RetainLocalTaskUnfinishedAcknowledgement(unfinishedSave, item,
                TaskUnfinishedAcknowledgementKind.OriginalStoreReturnedTask);
        }
        catch (LocalTaskCreateReplayConflictException conflict)
        {
            if (unfinishedSave is not null)
                RetainLocalTaskUnfinishedStoreFailure(unfinishedSave, conflict);
            LocalTaskItem? committed;
            try
            {
                var observing = localTaskStore.GetAsync(conflict.TaskId, CancellationToken.None);
                if (unfinishedSave is not null)
                    unfinishedSave.EarlierCreateObservationOperation = observing;
                committed = await observing;
            }
            catch (Exception exception) when (IsExpectedLocalTaskException(exception))
            {
                if (unfinishedSave is not null)
                    unfinishedSave.EarlierCreateObservationFailure = exception;
                _ = await PublishTaskSourceCaptureAsync(() =>
                {
                    ReportOwnedLocalTaskSaveFailure(conflict, EditorStillCurrent);
                });
                return;
            }
            if (committed is null ||
                !string.Equals(committed.CreationOperationId, creationOperationId,
                    StringComparison.Ordinal))
            {
                _ = await PublishTaskSourceCaptureAsync(() =>
                {
                    ReportOwnedLocalTaskSaveFailure(conflict, EditorStillCurrent);
                });
                return;
            }
            if (unfinishedSave is not null)
                RetainLocalTaskUnfinishedAcknowledgement(unfinishedSave, committed,
                    TaskUnfinishedAcknowledgementKind.OriginalEarlierCreateObserved);
            Volatile.Write(ref localTaskSaveEffectReceipt, new LocalTaskSaveEffectReceipt(
                committed.Id, committed.CreationOperationId,
                committed.SourceAccountIncarnationId,
                committed.SourceMessageLocalIncarnationToken));
            // The first create already committed. Only its original editor may
            // stage current fields on that identity for a deliberate next Save.
            _ = await PublishTaskSourceCaptureAsync(() =>
            {
                if (!EditorStillCurrent()) return;
                var staged = SelectLocalTaskInList(committed,
                    view => new LocalTaskEditorSnapshot(view, true, title, notes,
                        dueText, reminderText, status, sourceMessageId, sourceAccountId,
                        sourceSubject, sourceSender, sourceAccountIncarnationId,
                        sourceMessageLocalIncarnationToken, null) { Priority = priority, ListId = listId }, EditorStillCurrent);
                if (staged is null) return;
                var stagedIntent = localTaskEditorIntentRevision;
                bool OwnsStaged() => stagedIntent == localTaskEditorIntentRevision &&
                    ReferenceEquals(SelectedLocalTask, staged) &&
                    !localTaskEditorViewNeedsReview;
                if (!SetLocalTaskFeedback(
                        $"An earlier save created task {conflict.TaskId}. Your current edits are staged on that saved task. Review them, then press Save to apply the update.",
                        OwnsStaged)) return;
                if (OwnsStaged())
                {
                    var statusBefore = Interlocked.Read(ref forwardStatusAssignmentVersion);
                    if (OwnsStaged() && statusBefore == Interlocked.Read(ref forwardStatusAssignmentVersion))
                        SetStatusText("Task edits staged on saved task",
                            assignment => assignment == statusBefore + 1 && OwnsStaged());
                }
            });
            return;
        }
        catch (Exception exception) when (IsExpectedLocalTaskException(exception))
        {
            if (unfinishedSave is not null)
                RetainLocalTaskUnfinishedStoreFailure(unfinishedSave, exception);
            _ = await PublishTaskSourceCaptureAsync(() =>
            {
                ReportOwnedLocalTaskSaveFailure(exception, EditorStillCurrent);
            });
            return;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            if (unfinishedSave is not null)
                RetainLocalTaskUnfinishedStoreFailure(unfinishedSave, exception);
            throw;
        }

        Volatile.Write(ref localTaskSaveEffectReceipt, new LocalTaskSaveEffectReceipt(
            item.Id, item.CreationOperationId,
            item.SourceAccountIncarnationId,
            item.SourceMessageLocalIncarnationToken));
        // The durable effect is independent of whether this old editor can
        // still receive a committed row after the storage await. Its native
        // schedule must be reconciled even when a newer editor owns the view.
        LocalTaskItemViewModel? committedView = null;
        long committedEditorIntent = 0;
        var committedTurn = await PublishTaskSourceCaptureAsync(() =>
        {
            AddAudit("User", "Local task saved", item.Id);
            if (!EditorStillCurrent()) return;
            if (!TryProjectLocalTaskCatalogue(savedLists, EditorStillCurrent) ||
                localTaskStore is ILocalTaskListStore && !localTaskListCatalogueConfirmed)
            {
                localTaskEditorViewNeedsReview = true;
                _ = SetLocalTaskFeedback(ShellLocalization["tasks.lists.saved-refresh"].Text, EditorStillCurrent); return;
            }
            committedView = SelectLocalTaskInList(item, SnapshotForLocalTask, EditorStillCurrent,
                originalDecisionProjection: originalSaveDecision);
            if (committedView is not null)
            {
                committedEditorIntent = localTaskEditorIntentRevision;
                ArmJournalTaskSaveRevalidation(linkedSaveRevalidation, item, committedView, unfinishedSave);
            }
        });
        if (!committedTurn && unfinishedSave is not null)
            RetainLocalTaskUnfinishedCleanupAttention(unfinishedSave, LocalTaskSaveAttentionReason.ViewPublication);
        bool CommittedEditorStillCurrent() => IsCurrentLocalTaskEditorActor &&
            (unfinishedSave is null || OwnsLocalTaskUnfinishedContext(unfinishedSave.Owner)) &&
            saveRevision == Volatile.Read(ref localTaskSaveAdmissionRevision) &&
            committedTurn && committedView is not null &&
            committedEditorIntent == localTaskEditorIntentRevision &&
            ReferenceEquals(SelectedLocalTask, committedView) &&
            IsLocalTaskEditorOpen &&
            string.Equals(localTaskEditorCreationOperationId, null, StringComparison.Ordinal) &&
            string.Equals(localTaskEditorSourceMessageId, item.SourceMessageId, StringComparison.Ordinal) &&
            string.Equals(localTaskEditorSourceAccountId, item.SourceAccountId, StringComparison.Ordinal) &&
            string.Equals(localTaskEditorSourceSubject, item.SourceMessageSubject, StringComparison.Ordinal) &&
            string.Equals(localTaskEditorSourceSender, item.SourceSender, StringComparison.Ordinal) &&
            string.Equals(localTaskEditorSourceAccountIncarnationId,
                item.SourceAccountIncarnationId, StringComparison.Ordinal) &&
            string.Equals(localTaskEditorSourceMessageLocalIncarnationToken,
                item.SourceMessageLocalIncarnationToken, StringComparison.Ordinal) &&
            LocalTaskTitle == item.Title && LocalTaskNotes == item.Notes &&
            LocalTaskDueAt == FormatLocalTaskDate(item.DueAtUtc) &&
            LocalTaskReminderAt == FormatLocalTaskDate(item.ReminderAtUtc) &&
            SelectedLocalTaskStatus == item.Status && SelectedLocalTaskPriority == item.Priority && SelectedLocalTaskListId == item.ListId;
        if (unfinishedSave is not null && CommittedEditorStillCurrent())
            RetainLocalTaskSaveAttentionEditor(unfinishedSave);
        if (IsTaskJournalPreview)
        {
            // Deliberate policy omission: no reminder attempt, scheduler or
            // device API is entered, and no native success/failure is invented.
            _ = await PublishTaskSourceCaptureAsync(() =>
            {
                if (!CommittedEditorStillCurrent()) return;
                var localization = ShellLocalization;
                var copy = localization["task-journal.preview.reminders.save"].Text;
                bool Current() => CommittedEditorStillCurrent() && ReferenceEquals(ShellLocalization, localization);
                if (!Current() || !SetLocalTaskFeedback(copy, Current) || !Current()) return;
                var before = Interlocked.Read(ref forwardStatusAssignmentVersion);
                var pausedTitle = localization["task-journal.preview.saved-title"].Text;
                if (Current() && before == Interlocked.Read(ref forwardStatusAssignmentVersion))
                    SetStatusText(pausedTitle, assignment => assignment == before + 1 && Current());
            });
        }
        else
        {
            try
            {
                // Keep the native effect tied to the confirmed saved item, not
                // to a mutable editor. The existing global reminder-status
                // presenter is not an owned result of this Task source slice.
                var reminderMarker = BeginTaskReminderPresentationAttempt(
                    isDue: false, isExternal: true);
                TaskReminderScheduleReconciliation? schedule = null;
                if (reminderMarker is not null || TaskReminderPresenterIsClosed)
                {
                    string? failureKind = null;
                    try
                    {
                        if (unfinishedSave is not null) Volatile.Write(ref unfinishedSave.ReminderScheduleInvocationEntered, true);
                        schedule = await taskReminderNotificationScheduler.ReconcileAsync(
                            CancellationToken.None);
                        if (unfinishedSave is not null)
                        {
                            Volatile.Write(ref unfinishedSave.ReturnedReminderSchedule, schedule);
                            Volatile.Write(ref unfinishedSave.ReminderScheduleReturned, true);
                        }
                    }
                    catch (Exception error) when (error is not OutOfMemoryException)
                    {
                        if (unfinishedSave is not null)
                        {
                            Interlocked.CompareExchange(ref unfinishedSave.ReminderScheduleFailure, error, null);
                            Interlocked.Or(ref unfinishedSave.AttentionReasons, (int)LocalTaskSaveAttentionReason.ReminderFailure);
                        }
                        failureKind = error.GetType().Name;
                        throw;
                    }
                    finally
                    {
                        if (reminderMarker is null)
                            RecordDetachedTaskReminderOutcome(schedule, failureKind);
                        else
                            await EndExternalTaskReminderPresentationAsync(
                                reminderMarker, schedule, failureKind);
                    }
                }
                // Capacity refusal leaves the confirmed local Save intact while
                // holding its native follow-up visibly for review.
                var scheduleComplete = schedule is not null && schedule.Reconciled &&
                    schedule.NativeHandoffFailureCount == 0 &&
                    schedule.CapacityHeldCount == 0 &&
                    (schedule.AuthorizationStatus is global::Tapal.Platform.NotificationAuthorizationStatus.Authorized or
                        global::Tapal.Platform.NotificationAuthorizationStatus.Provisional or
                        global::Tapal.Platform.NotificationAuthorizationStatus.Ephemeral ||
                        schedule.OpenReminderCount == 0);
                // The immediate dispatcher has legacy live-UI status writes. A
                // headless save retains its confirmed local receipt and waits for
                // the normal owned notification/refresh path instead.
                var dueDispatchChecked = false;
                if (statusPresentationActor is { IsHeadless: false } &&
                    statusPresentationActor.IsCurrentActor)
                {
                    if (unfinishedSave is not null) Volatile.Write(ref unfinishedSave.DueCheckInvocationEntered, true);
                    await CheckDueTaskReminderNotificationsAsync(CancellationToken.None);
                    if (unfinishedSave is not null) Volatile.Write(ref unfinishedSave.DueCheckInvocationReturned, true);
                    dueDispatchChecked = true;
                }
                if ((!scheduleComplete || !dueDispatchChecked) && unfinishedSave is not null)
                    RetainLocalTaskUnfinishedCleanupAttention(unfinishedSave, LocalTaskSaveAttentionReason.ReminderReview);
                _ = await PublishTaskSourceCaptureAsync(() =>
                {
                    if (!CommittedEditorStillCurrent()) return;
                    var copy = !scheduleComplete || !dueDispatchChecked
                        ? "Task saved locally. Review device reminders from the live Tasks view; no provider was changed."
                        : "Task saved locally. Device reminder scheduling was checked; no provider was changed.";
                    if (!SetLocalTaskFeedback(copy, CommittedEditorStillCurrent)) return;
                    if (!CommittedEditorStillCurrent()) return;
                    var statusBefore = Interlocked.Read(ref forwardStatusAssignmentVersion);
                    if (CommittedEditorStillCurrent() &&
                        statusBefore == Interlocked.Read(ref forwardStatusAssignmentVersion))
                        SetStatusText(scheduleComplete && dueDispatchChecked
                                ? "Local task saved" : "Local task saved; reminders need review",
                            assignment => assignment == statusBefore + 1 &&
                                CommittedEditorStillCurrent());
                });
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                if (unfinishedSave is not null)
                    RetainLocalTaskUnfinishedFollowupFailure(unfinishedSave, exception, LocalTaskSaveAttentionReason.ReminderFailure);
                _ = await PublishTaskSourceCaptureAsync(() =>
                {
                    AddAudit("TAPAL", "Local task reminder follow-up uncertain", exception.GetType().Name);
                    if (!CommittedEditorStillCurrent()) return;
                    const string copy = "The task was saved locally, but its reminders could not be confirmed. Review Tasks before retrying.";
                    if (!SetLocalTaskFeedback(copy, CommittedEditorStillCurrent)) return;
                    if (!CommittedEditorStillCurrent()) return;
                    var statusBefore = Interlocked.Read(ref forwardStatusAssignmentVersion);
                    if (CommittedEditorStillCurrent() &&
                        statusBefore == Interlocked.Read(ref forwardStatusAssignmentVersion))
                        SetStatusText(copy, assignment => assignment == statusBefore + 1 &&
                            CommittedEditorStillCurrent());
                });
            }
        }
        // Actual callback-free post-ACK editor capture. The encompassing
        // action/final publication is not yet complete; its original runner
        // performs retirement only after genuine action and settlement.
        if (unfinishedSave is not null &&
            unfinishedSave.Attempt.Phase == TaskUnfinishedSavePhase.Acknowledged &&
            CommittedEditorStillCurrent())
            unfinishedSave.AcknowledgedRetirementOwner = CaptureLocalTaskUnfinishedOwner();
    }

    [RelayCommand]
    private Task SetSelectedLocalTaskStatusAsync(LocalTaskStatus status)
    {
        var witness = CaptureLocalTaskMutationWitness();
        if (witness is not null &&
            TryStartLocalTaskMutation(LocalTaskMutationKind.Status, witness,
                status, out var running)) return running;
        ReportLocalTaskMutationRefusal();
        return Task.CompletedTask;
    }

    [RelayCommand]
    private void ReviewDeleteLocalTask()
    {
        if (localTaskDeleteReviewTransitionDepth != 0) return;
        if (!OpenLocalTaskDeleteRequest()) ReportLocalTaskMutationRefusal();
    }

    [RelayCommand]
    private void CancelDeleteLocalTask()
    {
        if (!SetLocalTaskDeleteConfirmation(false, null)) return;
        var requestRevision = localTaskDeleteRequestRevision;
        bool Owns() => IsCurrentLocalTaskEditorActor &&
            !isLocalTaskDeleteConfirmationOpen && localTaskDeleteRequest is null &&
            requestRevision == localTaskDeleteRequestRevision;
        if (Owns()) _ = SetLocalTaskFeedback("Task deletion cancelled.", Owns);
    }

    [RelayCommand]
    private async Task ConfirmDeleteLocalTaskAsync()
    {
        // An opening PropertyChanged callback is not a second user confirmation.
        if (localTaskDeleteReviewTransitionDepth != 0) return;
        var request = localTaskDeleteRequest;
        if (request is null || !isLocalTaskDeleteConfirmationOpen ||
            request.RequestRevision != localTaskDeleteRequestRevision ||
            !OwnsLocalTaskMutationWitness(request.Witness) ||
            !TryStartLocalTaskMutation(LocalTaskMutationKind.Delete,
                request.Witness, LocalTaskStatus.Open, out var running))
        {
            ReportLocalTaskMutationRefusal();
            return;
        }
        await running;
    }

    [RelayCommand]
    private Task RequestLocalTaskWritebackReviewAsync()
    {
        var witness = CaptureLocalTaskMutationWitness();
        if (witness is not null &&
            TryStartLocalTaskMutation(LocalTaskMutationKind.RequestWritebackReview,
                witness, LocalTaskStatus.Open, out var running)) return running;
        ReportLocalTaskMutationRefusal();
        return Task.CompletedTask;
    }

    [RelayCommand]
    private Task KeepLocalTaskLocalAsync()
    {
        var witness = CaptureLocalTaskMutationWitness();
        if (witness is not null &&
            TryStartLocalTaskMutation(LocalTaskMutationKind.KeepLocal,
                witness, LocalTaskStatus.Open, out var running)) return running;
        ReportLocalTaskMutationRefusal();
        return Task.CompletedTask;
    }

    [RelayCommand]
    private Task ReturnToLocalTaskSourceAsync() => RunTaskSourceReturnAsync();

    private static string? DescribeLocalTaskStorageHold(Exception exception) => exception switch
    {
        PlaintextLocalTaskDatabaseHeldException => PlaintextLocalTaskDatabaseHeldException.RecoveryMessage,
        LocalTaskRollbackJournalHeldException => LocalTaskRollbackJournalHeldException.RecoveryMessage,
        _ => null
    };

    private static bool IsExpectedLocalTaskException(Exception exception) =>
        exception is ArgumentException or InvalidDataException or IOException or
            UnauthorizedAccessException or KeyNotFoundException or TimeoutException or
            InvalidOperationException or CryptographicException;

    private void ReportOwnedLocalTaskSaveFailure(Exception exception, Func<bool> stillOwns)
    {
        if (!stillOwns()) return;
        var detail = DescribeLocalTaskStorageHold(exception) ??
            (exception is LocalTaskCreateReplayConflictException conflict
                ? $"An earlier save created task {conflict.TaskId}. The current draft was retained. Refresh Tasks and review that saved task before retrying."
                : "The task save could not be confirmed. The current draft was retained; refresh Tasks before retrying.");
        AddAudit("TAPAL", "Local task save needs review", exception.GetType().Name);
        if (!stillOwns() || !SetLocalTaskFeedback(detail, stillOwns)) return;
        if (!stillOwns()) return;
        var statusBefore = Interlocked.Read(ref forwardStatusAssignmentVersion);
        if (statusBefore == Interlocked.Read(ref forwardStatusAssignmentVersion) && stillOwns())
            SetStatusText(detail,
                assignment => assignment == statusBefore + 1 && stillOwns());
    }

    private bool TryParseLocalTaskDate(
        string value,
        string fieldLabel,
        out DateTimeOffset? parsedUtc)
    {
        if (TryReadLocalTaskDate(value, out parsedUtc)) return true;
        LocalTaskFeedback = $"Enter the {fieldLabel} as local time in yyyy-MM-dd HH:mm format.";
        return false;
    }

    private const string LocalTaskRoundtripDateFormat = "O";
    private const string LocalTaskCivilDateFormat = "yyyy-MM-dd'T'HH:mm:ss.fffffff";
    private static readonly string[] CanonicalLocalTaskDateFormats =
        [LocalTaskRoundtripDateFormat, LocalTaskCivilDateFormat];

    private static bool TryReadLocalTaskDate(string? value, out DateTimeOffset? parsedUtc)
    {
        parsedUtc = null;
        if (string.IsNullOrWhiteSpace(value)) return true;
        // Our own precise/civil output is invariant; other supported user text keeps the original reader policy.
        if (!DateTimeOffset.TryParseExact(value.Trim(), CanonicalLocalTaskDateFormats,
                CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var parsed) &&
            !DateTimeOffset.TryParse(value.Trim(), CultureInfo.CurrentCulture,
                DateTimeStyles.AssumeLocal, out parsed) &&
            !DateTimeOffset.TryParse(value.Trim(), CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeLocal, out parsed)) return false;
        parsedUtc = parsed.ToUniversalTime();
        return true;
    }

    private static DateTimeOffset? TryGetLocalTaskClock(DateTimeOffset value)
    {
        var local = value.ToLocalTime();
        return local == value ? local : null; // ToLocalTime may clamp at the supported date limits.
    }

    private static string FormatLocalTaskDate(DateTimeOffset? value) => value is { } instant
        ? (TryGetLocalTaskClock(instant) ?? instant).ToString(LocalTaskRoundtripDateFormat, CultureInfo.InvariantCulture)
        : string.Empty;
}
