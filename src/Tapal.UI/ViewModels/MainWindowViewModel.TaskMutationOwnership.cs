using Tapal.App.Services;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private enum LocalTaskMutationKind
    {
        Status,
        Delete,
        RequestWritebackReview,
        KeepLocal
    }

    private sealed record LocalTaskMutationWitness(
        LocalTaskItemViewModel View,
        LocalTaskItem Expected,
        long EditorIntent,
        long EditorEpoch,
        long ListMutation,
        long QueryRevision,
        long ReadRevision,
        long SaveAdmission,
        ShellNavigationItem Navigation,
        CompanionRailItemViewModel Companion,
        long NavigationIntent,
        long CompanionIntent);

    private sealed record LocalTaskDeleteRequest(
        LocalTaskMutationWitness Witness,
        long RequestRevision);

    private sealed record LocalTaskMutationEffectReceipt(
        LocalTaskMutationKind Kind,
        string TaskId,
        LocalTaskItem? UpdatedItem,
        bool Deleted,
        long AdmissionRevision);

    private LocalTaskDeleteRequest? localTaskDeleteRequest;
    private long localTaskDeleteRequestRevision;
    private long localTaskDeleteConfirmationAssignmentRevision;
    private int localTaskDeleteReviewTransitionDepth;
    private LocalTaskMutationEffectReceipt? localTaskMutationEffectReceipt;

    public bool IsLocalTaskDeleteConfirmationOpen
    {
        get => isLocalTaskDeleteConfirmationOpen;
        set
        {
            if (!value) _ = SetLocalTaskDeleteConfirmation(false, null);
            // Only ReviewDeleteLocalTask can install an exact target and open it.
        }
    }

    private bool SetLocalTaskDeleteConfirmation(bool value, Func<bool>? stillOwns)
    {
        if (!IsCurrentLocalTaskEditorActor) return false;
        var assignment = checked(++localTaskDeleteConfirmationAssignmentRevision);
        if (!value)
        {
            localTaskDeleteRequest = null;
            localTaskDeleteRequestRevision = checked(localTaskDeleteRequestRevision + 1);
        }
        else if (localTaskDeleteRequest is null) return false;
        if (isLocalTaskDeleteConfirmationOpen == value)
            return stillOwns?.Invoke() != false;
        try
        {
            OnPropertyChanging(nameof(IsLocalTaskDeleteConfirmationOpen));
            if (!IsCurrentLocalTaskEditorActor ||
                assignment != localTaskDeleteConfirmationAssignmentRevision ||
                stillOwns?.Invoke() == false) return false;
            isLocalTaskDeleteConfirmationOpen = value;
            OnPropertyChanged(nameof(IsLocalTaskDeleteConfirmationOpen));
            return IsCurrentLocalTaskEditorActor &&
                assignment == localTaskDeleteConfirmationAssignmentRevision &&
                stillOwns?.Invoke() != false;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            localTaskEditorViewNeedsReview = true;
            return false;
        }
    }

    private LocalTaskMutationWitness? CaptureLocalTaskMutationWitness()
    {
        if (!CanAdmitTaskSourceCaptureActor || localTaskSourceCaptureClosed ||
            !IsTasksInspector || filesSurfaceTransitionDepth != 0 ||
            filesSurfaceAdmissionFaulted || taskListViewNeedsReview ||
            taskListQueryNeedsRefresh || localTaskEditorViewNeedsReview ||
            localTaskFeedbackNotificationDebt || localTaskEditorProjectionOwner != 0 ||
            localTaskSaveInFlight || localTaskMutationInFlight ||
            localTaskSourceReturnInFlight || IsLocalTaskEditorDirty() ||
            selectedLocalTask is not { } view || !LocalTasks.Contains(view) ||
            selectedNavigationItem is not { } navigation ||
            selectedCompanionItem is not { } companion ||
            localTaskStore is not ILocalTaskConditionalMutationStore)
            return null;
        var witness = new LocalTaskMutationWitness(view, view.Item,
            localTaskEditorIntentRevision, localTaskEditorEpoch,
            Interlocked.Read(ref localTaskListMutationRevision), taskListQueryRevision,
            Volatile.Read(ref taskListReadRevision),
            localTaskSaveAdmissionRevision, navigation, companion,
            filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedNavigationItem],
            filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedCompanionItem]);
        return OwnsLocalTaskMutationWitness(witness) ? witness : null;
    }

    private bool OwnsLocalTaskMutationWitness(LocalTaskMutationWitness witness) =>
        CanAdmitTaskSourceCaptureActor && !localTaskSourceCaptureClosed &&
        IsTasksInspector && filesSurfaceTransitionDepth == 0 &&
        !filesSurfaceAdmissionFaulted && !taskListViewNeedsReview &&
        !taskListQueryNeedsRefresh && !localTaskEditorViewNeedsReview &&
        !localTaskFeedbackNotificationDebt && localTaskEditorProjectionOwner == 0 &&
        !IsLocalTaskEditorDirty() &&
        ReferenceEquals(selectedLocalTask, witness.View) &&
        ReferenceEquals(witness.View.Item, witness.Expected) &&
        LocalTasks.Contains(witness.View) &&
        localTaskEditorIntentRevision == witness.EditorIntent &&
        localTaskEditorEpoch == witness.EditorEpoch &&
        Interlocked.Read(ref localTaskListMutationRevision) == witness.ListMutation &&
        taskListQueryRevision == witness.QueryRevision &&
        Volatile.Read(ref taskListReadRevision) == witness.ReadRevision &&
        localTaskSaveAdmissionRevision == witness.SaveAdmission &&
        ReferenceEquals(selectedNavigationItem, witness.Navigation) &&
        ReferenceEquals(selectedCompanionItem, witness.Companion) &&
        filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedNavigationItem] ==
            witness.NavigationIntent &&
        filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedCompanionItem] ==
            witness.CompanionIntent;

    private bool OwnsLocalTaskMutationContext(LocalTaskMutationWitness witness,
        long mutationRevision) =>
        CanAdmitTaskSourceCaptureActor && !localTaskSourceCaptureClosed &&
        mutationRevision == Volatile.Read(ref localTaskMutationAdmissionRevision) &&
        IsTasksInspector && filesSurfaceTransitionDepth == 0 &&
        !filesSurfaceAdmissionFaulted &&
        taskListQueryRevision == witness.QueryRevision &&
        ReferenceEquals(selectedNavigationItem, witness.Navigation) &&
        ReferenceEquals(selectedCompanionItem, witness.Companion) &&
        filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedNavigationItem] ==
            witness.NavigationIntent &&
        filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedCompanionItem] ==
            witness.CompanionIntent;

    private long HoldTaskListForMutationReview()
    {
        CancellationTokenSource? previous;
        long readRevision;
        lock (taskListReadGate)
        {
            readRevision = checked(++taskListReadRevision);
            previous = taskListReadCancellation;
            Volatile.Write(ref taskListViewNeedsReview, true);
        }
        try { previous?.Cancel(); }
        catch (Exception error) when (error is not OutOfMemoryException)
        { /* A revoked read remains in the exact close join. */ }
        return readRevision;
    }

    private bool OwnsCommittedLocalTaskMutationOrigin(
        LocalTaskMutationWitness witness, long mutationRevision,
        long heldReadRevision) =>
        OwnsLocalTaskMutationContext(witness, mutationRevision) &&
        Volatile.Read(ref taskListViewNeedsReview) &&
        !Volatile.Read(ref taskListQueryNeedsRefresh) &&
        heldReadRevision == Volatile.Read(ref taskListReadRevision) &&
        Interlocked.Read(ref localTaskListMutationRevision) == witness.ListMutation &&
        localTaskEditorIntentRevision == witness.EditorIntent &&
        localTaskEditorEpoch == witness.EditorEpoch &&
        localTaskSaveAdmissionRevision == witness.SaveAdmission &&
        !localTaskEditorViewNeedsReview && !localTaskFeedbackNotificationDebt &&
        localTaskEditorProjectionOwner == 0 && !IsLocalTaskEditorDirty() &&
        ReferenceEquals(selectedLocalTask, witness.View) &&
        ReferenceEquals(witness.View.Item, witness.Expected) &&
        LocalTasks.Contains(witness.View);

    private bool OpenLocalTaskDeleteRequest()
    {
        if (localTaskDeleteReviewTransitionDepth != 0) return false;
        localTaskDeleteReviewTransitionDepth++;
        try
        {
            var witness = CaptureLocalTaskMutationWitness();
            if (witness is null) return false;
            var request = new LocalTaskDeleteRequest(witness,
                checked(++localTaskDeleteRequestRevision));
            localTaskDeleteRequest = request;
            bool Owns() => ReferenceEquals(localTaskDeleteRequest, request) &&
                request.RequestRevision == localTaskDeleteRequestRevision &&
                OwnsLocalTaskMutationWitness(witness);
            if (!SetLocalTaskDeleteConfirmation(true, Owns)) return false;
            if (!Owns()) return false;
            return SetLocalTaskFeedback(
                "Confirm deletion below. This removes only the selected local task; its source message is unchanged.",
                Owns);
        }
        finally
        {
            // Confirmation becomes eligible only after every synchronous opening
            // notification, including feedback, has returned to the first review.
            localTaskDeleteReviewTransitionDepth--;
        }
    }

    private void ReportLocalTaskMutationRefusal()
    {
        if (!CanAdmitTaskSourceCaptureActor || localTaskSourceCaptureClosed ||
            localTaskSaveInFlight || localTaskMutationInFlight ||
            localTaskDeleteReviewTransitionDepth != 0) return;
        var editorIntent = localTaskEditorIntentRevision;
        bool Owns() => CanAdmitTaskSourceCaptureActor &&
            !localTaskSourceCaptureClosed &&
            editorIntent == localTaskEditorIntentRevision &&
            !localTaskSaveInFlight && !localTaskMutationInFlight;
        _ = SetLocalTaskFeedback(
            "Select a current task, save or close any edits, and refresh Tasks before trying this change again.",
            Owns);
    }

    private bool TryStartLocalTaskMutation(
        LocalTaskMutationKind kind,
        LocalTaskMutationWitness witness,
        LocalTaskStatus status,
        out Task running)
    {
        running = Task.CompletedTask;
        if (localTaskDeleteReviewTransitionDepth != 0 ||
            !OwnsLocalTaskMutationWitness(witness) ||
            localTaskStore is not ILocalTaskConditionalMutationStore store ||
            (kind != LocalTaskMutationKind.Delete && isLocalTaskDeleteConfirmationOpen))
            return false;
        var headlineAtIngress = Interlocked.Read(ref forwardStatusAssignmentVersion);
        TaskCompletionSource<bool> settlement;
        long revision;
        lock (localTaskSourceCaptureGate)
        {
            if (localTaskSourceCaptureClosed || localTaskSaveInFlight ||
                localTaskMutationInFlight || !EnsureLocalTaskActorHandoff())
                return false;
            revision = checked(++localTaskMutationAdmissionRevision);
            localTaskMutationInFlight = true;
            if (kind == LocalTaskMutationKind.Delete)
            {
                localTaskDeleteRequest = null;
                localTaskDeleteRequestRevision = checked(localTaskDeleteRequestRevision + 1);
            }
            settlement = new(TaskCreationOptions.RunContinuationsAsynchronously);
            localTaskEditorOperationJoin = localTaskEditorOperationJoin.IsCompletedSuccessfully
                ? settlement.Task : Task.WhenAll(localTaskEditorOperationJoin, settlement.Task);
        }
        // The immutable expected row and effect kind are captured before any
        // notification callback. RunAsync enters the conditional store before
        // command-availability publication can admit a newer UI action.
        running = RunAsync();
        if (kind == LocalTaskMutationKind.Delete)
            _ = SetLocalTaskDeleteConfirmation(false, null);
        NotifyLocalTaskMutationAvailability(revision);
        return true;

        async Task RunAsync()
        {
            try
            {
                LocalTaskItem? committed = null;
                var deleted = false;
                try
                {
                    switch (kind)
                    {
                        case LocalTaskMutationKind.Status:
                            committed = await store.TrySetStatusIfCurrentAsync(
                                witness.Expected, status, CancellationToken.None);
                            break;
                        case LocalTaskMutationKind.Delete:
                            deleted = await store.TryDeleteIfCurrentAsync(
                                witness.Expected, CancellationToken.None);
                            break;
                        case LocalTaskMutationKind.RequestWritebackReview:
                            committed = await store.TryRequestWritebackReviewIfCurrentAsync(
                                witness.Expected, witness.Expected.SourceAccountId,
                                CancellationToken.None);
                            break;
                        case LocalTaskMutationKind.KeepLocal:
                            committed = await store.TryKeepLocalIfCurrentAsync(
                                witness.Expected, CancellationToken.None);
                            break;
                    }
                }
                catch (Exception error) when (error is not OutOfMemoryException)
                {
                    await PublishLocalTaskMutationHeldAsync(witness, revision,
                        "The task change could not be confirmed. Refresh Tasks before retrying.",
                        error.GetType().Name);
                    return;
                }
                if (!deleted && committed is null)
                {
                    await PublishLocalTaskMutationHeldAsync(witness, revision,
                        "The selected task changed or is no longer available. Refresh Tasks before retrying.",
                        "Observed row no longer matched");
                    return;
                }

                // A confirmed conditional store return is the immutable local
                // effect receipt. Native follow-up is independent of whether
                // this older editor can still receive a view update.
                var effectReceipt = new LocalTaskMutationEffectReceipt(
                    kind, witness.Expected.Id, committed, deleted, revision);
                Volatile.Write(ref localTaskMutationEffectReceipt, effectReceipt);
                var heldReadRevision = HoldTaskListForMutationReview();
                _ = await PublishTaskSourceCaptureAsync(() =>
                {
                    if (heldReadRevision != Volatile.Read(ref taskListReadRevision)) return;
                    companionLoadedAtUtc.Remove(CompanionRailKind.Tasks);
                    try { NotifyTasksCompanionChanged(); }
                    catch (Exception error) when (error is not OutOfMemoryException)
                    { /* The private list hold remains authoritative. */ }
                });
                var scheduleComplete = true;
                var remindersPolicyPaused = IsTaskJournalPreview &&
                    (kind is LocalTaskMutationKind.Status or LocalTaskMutationKind.Delete);
                if ((kind is LocalTaskMutationKind.Status or LocalTaskMutationKind.Delete) && !remindersPolicyPaused)
                {
                    try
                    {
                        var reminderMarker = BeginTaskReminderPresentationAttempt(
                            isDue: false, isExternal: true);
                        TaskReminderScheduleReconciliation? schedule = null;
                        if (reminderMarker is not null || TaskReminderPresenterIsClosed)
                        {
                            string? failureKind = null;
                            try
                            {
                                schedule = await taskReminderNotificationScheduler.ReconcileAsync(
                                    CancellationToken.None);
                            }
                            catch (Exception error) when (error is not OutOfMemoryException)
                            {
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
                        scheduleComplete = schedule is not null && schedule.Reconciled &&
                            schedule.NativeHandoffFailureCount == 0 &&
                            schedule.CapacityHeldCount == 0 &&
                            (schedule.AuthorizationStatus is
                                global::Tapal.Platform.NotificationAuthorizationStatus.Authorized or
                                global::Tapal.Platform.NotificationAuthorizationStatus.Provisional or
                                global::Tapal.Platform.NotificationAuthorizationStatus.Ephemeral ||
                             schedule.OpenReminderCount == 0);
                    }
                    catch (Exception error) when (error is not OutOfMemoryException)
                    {
                        scheduleComplete = false;
                    }
                }
                // The policy-paused branch never interprets the native result.
                var copy = remindersPolicyPaused ? string.Empty : kind switch
                {
                    LocalTaskMutationKind.Status => scheduleComplete
                        ? "Task status saved locally. Device reminder scheduling was checked."
                        : "Task status saved locally; device reminders need review.",
                    LocalTaskMutationKind.Delete => scheduleComplete
                        ? "Local task deleted. Its source message was unchanged; device reminder scheduling was checked."
                        : "Local task deleted, but device reminders need review. Its source message was unchanged.",
                    LocalTaskMutationKind.RequestWritebackReview =>
                        "Provider writeback review recorded locally. No provider task was created or changed.",
                    _ => "Provider review cleared. The task remains local only."
                };
                _ = await PublishTaskSourceCaptureAsync(() =>
                {
                    try
                    {
                        AddAudit("User", "Local task mutation committed",
                            $"{kind}: {witness.Expected.Id}");
                    }
                    catch (Exception error) when (error is not OutOfMemoryException)
                    { /* The confirmed store effect must still reconcile its view. */ }
                    bool Owns() =>
                        ReferenceEquals(Volatile.Read(ref localTaskMutationEffectReceipt),
                            effectReceipt) &&
                        OwnsCommittedLocalTaskMutationOrigin(
                            witness, revision, heldReadRevision);
                    if (!Owns()) return;
                    if (remindersPolicyPaused)
                    {
                        var localization = ShellLocalization;
                        var pausedCopy = localization[kind == LocalTaskMutationKind.Delete
                            ? "task-journal.preview.reminders.delete" : "task-journal.preview.reminders.status"].Text;
                        bool Current() => Owns() && ReferenceEquals(ShellLocalization, localization);
                        if (!Current() || !SetLocalTaskFeedback(pausedCopy, Current) || !Current()) return;
                    }
                    else if (!SetLocalTaskFeedback(copy, Owns) || !Owns()) return;
                    if (Owns() && headlineAtIngress ==
                        Interlocked.Read(ref forwardStatusAssignmentVersion))
                        SetStatusText(kind == LocalTaskMutationKind.Delete
                                ? "Local task deleted" : "Local task changed locally",
                            assignment => assignment == headlineAtIngress + 1 && Owns());
                });
                // The list owner captures a fresh current query and refuses a
                // stale selection/editor at admission or during projection.
                // Once this old operation loses its original view, it never
                // starts a new read for a different pane or query.
                var readAdmitted = false;
                bool OwnsReload()
                {
                    if (!readAdmitted)
                    {
                        if (!OwnsCommittedLocalTaskMutationOrigin(
                                witness, revision, heldReadRevision))
                            return false;
                        readAdmitted = true;
                    }
                    return OwnsLocalTaskMutationContext(witness, revision);
                }
                try { _ = await ReloadLocalTasksAsync(CancellationToken.None, OwnsReload); }
                catch (Exception error) when (error is not OutOfMemoryException)
                { /* The confirmed effect remains saved; the private list hold requires refresh. */ }
            }
            finally
            {
                lock (localTaskSourceCaptureGate)
                {
                    if (revision == localTaskMutationAdmissionRevision)
                        localTaskMutationInFlight = false;
                }
                try
                {
                    _ = await PublishTaskSourceCaptureAsync(() =>
                        NotifyLocalTaskMutationAvailability(revision));
                }
                catch (Exception error) when (error is not OutOfMemoryException)
                { /* The private one-slot gate is already released. */ }
                settlement.TrySetResult(true);
            }
        }
    }

    private async Task PublishLocalTaskMutationHeldAsync(
        LocalTaskMutationWitness witness, long revision,
        string copy, string auditDetail)
    {
        var heldReadRevision = HoldTaskListForMutationReview();
        _ = await PublishTaskSourceCaptureAsync(() =>
        {
            if (revision != Volatile.Read(ref localTaskMutationAdmissionRevision) ||
                heldReadRevision != Volatile.Read(ref taskListReadRevision)) return;
            companionLoadedAtUtc.Remove(CompanionRailKind.Tasks);
            try { AddAudit("TAPAL", "Local task mutation needs review", auditDetail); }
            catch (Exception error) when (error is not OutOfMemoryException)
            { /* The private list hold remains authoritative. */ }
            bool Owns() => OwnsLocalTaskMutationContext(witness, revision);
            if (Owns()) _ = SetLocalTaskFeedback(copy, Owns);
            try { NotifyTasksCompanionChanged(); }
            catch (Exception error) when (error is not OutOfMemoryException)
            { /* The private list hold remains authoritative. */ }
        });
    }

    private void NotifyLocalTaskMutationAvailability(long revision)
    {
        bool Owns() => IsCurrentLocalTaskEditorActor &&
            revision == Volatile.Read(ref localTaskMutationAdmissionRevision);
        if (!Owns()) return;
        try
        {
            OnPropertyChanged(nameof(CanSaveLocalTask));
            if (!Owns()) return;
            OnPropertyChanged(nameof(CanReturnToLocalTaskSource));
            if (!Owns()) return;
            OnPropertyChanged(nameof(CanDeleteLocalTask));
            if (!Owns()) return;
            OnPropertyChanged(nameof(CanRequestLocalTaskWritebackReview));
            if (!Owns()) return;
            OnPropertyChanged(nameof(CanKeepLocalTaskLocal));
            NotifyTaskWorkspaceAvailability(Owns);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (Owns())
                localTaskEditorViewNeedsReview = true;
        }
    }
}
