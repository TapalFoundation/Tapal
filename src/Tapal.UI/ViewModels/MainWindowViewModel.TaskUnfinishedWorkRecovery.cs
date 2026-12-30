// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using CommunityToolkit.Mvvm.Input;
using Innvt.Framework.Abstractions.Persistence;
using Tapal.App.Services;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private IObservedDocumentState<TaskUnfinishedWorkPayload>? taskRecoveryObservation;
    private IObservedDocumentState<TaskUnfinishedWorkPayload>? taskRecoveryBoundCheckpoint;
    private TaskUnfinishedOrigin? taskRecoveryBoundOrigin;
    private long taskRecoveryBoundEditorEpoch;
    private TaskUnfinishedSaveAttempt? taskRecoveredSaveAttempt;
    private LocalTaskUnfinishedOwnerCapture? taskRecoveredGuidanceOwner;
    private IObservedDocumentState<TaskUnfinishedWorkPayload>? taskRecoveredGuidanceObservation;
    private TaskUnfinishedSaveAttempt? taskRecoveredGuidanceAttempt;
    private IAsyncDisposable? taskRecoveryRetainedOperation;
    private ProfileDocumentMutationOwnership.MutationSettlement? taskRecoveryRetainedSettlement;
    private object? taskRecoveryActualOutcome;
    private Exception? taskRecoveryFailure;
    private Exception? taskRecoveryPresentationFailure;
    private Task? taskOrdinaryCloseAutomaticJoin;
    private bool taskOrdinaryCloseAutomaticAwaitReturned;
    private string taskRecoveryStatus = "";
    private bool taskRecoveryWriteAttemptDebt;
    private bool taskRecoveryCloseProofInvalidated;
    private bool taskRecoveryUnsafeStoredInterpretation;
    private LocalTaskUnfinishedOwnerCapture? taskOrdinaryCloseCapture;

    public bool IsTaskRecoveryConfigured => taskUnfinishedWorkService?.IsConfiguredForCurrentProfile == true;
    public bool HasKeptTaskDraft => taskRecoveryObservation?.Record.State == VersionedDocumentState.Active;
    public string TaskRecoveryStatus => taskRecoveryStatus;
    public bool HasTaskSaveAttentionGuidance => TaskSaveAttentionGuidance.Length != 0;
    public string TaskSaveAttentionGuidance
    {
        get
        {
            // Read-only history; this never grants an action or ordinary close.
            var actor = statusPresentationActor; var store = localTaskStore; var profile = localStore;
            if (!CanAdmitTaskSourceCaptureActor || !IsTasksInspector || Volatile.Read(ref localTaskSourceCaptureClosed)) return "";
            var recoveryConfigured = IsTaskRecoveryConfigured;
            var facts = Volatile.Read(ref localTaskUnfinishedSaveFacts);
            var attempt = facts is null ? null : Volatile.Read(ref facts.Attempt);
            var recovered = taskRecoveredSaveAttempt;
            var historyOwner = taskRecoveredGuidanceOwner;
            var historyObservation = taskRecoveredGuidanceObservation;
            var historyAttempt = taskRecoveredGuidanceAttempt;
            var bound = taskRecoveryBoundCheckpoint; var boundOrigin = taskRecoveryBoundOrigin;
            var boundEpoch = taskRecoveryBoundEditorEpoch;
            var selection = selectedLocalTask; var item = selectedLocalTask?.Item;
            var creation = localTaskEditorCreationOperationId;
            var epoch = localTaskEditorEpoch; var intent = localTaskEditorIntentRevision;
            var reasons = facts is null ? 0 : Volatile.Read(ref facts.AttentionReasons);
            var editor = facts is null ? null : Volatile.Read(ref facts.AttentionEditor);
            var schedule = facts is null ? null : Volatile.Read(ref facts.ReturnedReminderSchedule);
            var scheduleEntered = facts is not null && Volatile.Read(ref facts.ReminderScheduleInvocationEntered);
            var dueEntered = facts is not null && Volatile.Read(ref facts.DueCheckInvocationEntered);
            var scheduleReturned = facts is not null && Volatile.Read(ref facts.ReminderScheduleReturned);
            var dueReturned = facts is not null && Volatile.Read(ref facts.DueCheckInvocationReturned);
            var scheduleFailure = facts is null ? null : Volatile.Read(ref facts.ReminderScheduleFailure);
            var preparation = facts is null ? null : Volatile.Read(ref facts.CheckpointPreparationOutcome);
            var preparationFailure = facts is null ? null : Volatile.Read(ref facts.CheckpointPreparationFailure);
            string key;
            if (facts is not null)
            {
                if (!ReferenceEquals(actor, facts.Owner.Actor) || !ReferenceEquals(store, facts.Owner.Store) ||
                    !ReferenceEquals(profile, facts.Owner.Profile) || attempt is null) return "";
                var knownAttention = (attempt.Acknowledgement?.Kind is
                        TaskUnfinishedAcknowledgementKind.OriginalStoreReturnedTask or
                        TaskUnfinishedAcknowledgementKind.OriginalEarlierCreateObserved) &&
                    (attempt.Phase == TaskUnfinishedSavePhase.AcknowledgedCleanupAttention || reasons != 0);
                if (!knownAttention && !HasUnconfirmedTaskSaveIssue(facts, attempt)) return "";
                var sameEditor = editor is not null && ReferenceEquals(selection, editor.Selection) &&
                    ReferenceEquals(item, editor.Item) && epoch == editor.Epoch && intent == editor.Intent;
                key = !knownAttention ? "unknown" : !sameEditor ? "earlier" :
                    TaskSaveAttentionReasonKey(reasons, scheduleEntered && scheduleReturned &&
                        dueEntered && dueReturned && schedule is not null);
            }
            else
            {
                // Actual restored/bound context permits historical wording only.
                if (recovered?.Phase is not (TaskUnfinishedSavePhase.PreparedForExplicitSave or
                        TaskUnfinishedSavePhase.InvocationOutcomeUnconfirmed or TaskUnfinishedSavePhase.AcknowledgedCleanupAttention) ||
                    historyOwner is null || !ReferenceEquals(recovered, historyAttempt) ||
                    !ReferenceEquals(bound, historyObservation) || bound?.Record.State != VersionedDocumentState.Active ||
                    boundEpoch != historyOwner.EditorEpoch || boundOrigin != historyOwner.Editor.Origin ||
                    !ReferenceEquals(actor, historyOwner.Actor) || !ReferenceEquals(store, historyOwner.Store) ||
                    !ReferenceEquals(profile, historyOwner.Profile) || !recoveryConfigured) return "";
                var sameHistoryEditor = epoch == historyOwner.EditorEpoch && intent == historyOwner.EditorIntent &&
                    ReferenceEquals(selection, historyOwner.Selection) && ReferenceEquals(item, historyOwner.Item) &&
                    ReferenceEquals(item, historyOwner.Editor.Origin.ExistingTask) &&
                    string.Equals(creation, historyOwner.Editor.Origin.EditorCreationOperationId, StringComparison.Ordinal);
                key = sameHistoryEditor ? "history" :
                    recovered.Phase == TaskUnfinishedSavePhase.AcknowledgedCleanupAttention ? "earlier" : "unknown";
            }
            var waiting = facts is not null && HasOriginalTaskSaveWorkPending(facts);
            var canKeep = CanKeepTaskDraft; var canCheck = CanCheckTaskDraft;
            var localization = ShellLocalization;
            bool Current() => CanAdmitTaskSourceCaptureActor && IsTasksInspector && !Volatile.Read(ref localTaskSourceCaptureClosed) &&
                ReferenceEquals(statusPresentationActor, actor) && ReferenceEquals(localTaskStore, store) &&
                ReferenceEquals(localStore, profile) && ReferenceEquals(ShellLocalization, localization) &&
                IsTaskRecoveryConfigured == recoveryConfigured &&
                ReferenceEquals(Volatile.Read(ref localTaskUnfinishedSaveFacts), facts) &&
                (facts is null || ReferenceEquals(Volatile.Read(ref facts.Attempt), attempt) &&
                    Volatile.Read(ref facts.AttentionReasons) == reasons &&
                    ReferenceEquals(Volatile.Read(ref facts.AttentionEditor), editor) &&
                    ReferenceEquals(Volatile.Read(ref facts.ReturnedReminderSchedule), schedule) &&
                    Volatile.Read(ref facts.ReminderScheduleInvocationEntered) == scheduleEntered &&
                    Volatile.Read(ref facts.DueCheckInvocationEntered) == dueEntered &&
                    Volatile.Read(ref facts.ReminderScheduleReturned) == scheduleReturned &&
                    Volatile.Read(ref facts.DueCheckInvocationReturned) == dueReturned &&
                    ReferenceEquals(Volatile.Read(ref facts.ReminderScheduleFailure), scheduleFailure) &&
                    ReferenceEquals(Volatile.Read(ref facts.CheckpointPreparationOutcome), preparation) &&
                    ReferenceEquals(Volatile.Read(ref facts.CheckpointPreparationFailure), preparationFailure)) &&
                ReferenceEquals(taskRecoveredSaveAttempt, recovered) &&
                ReferenceEquals(taskRecoveredGuidanceOwner, historyOwner) &&
                ReferenceEquals(taskRecoveredGuidanceObservation, historyObservation) &&
                ReferenceEquals(taskRecoveredGuidanceAttempt, historyAttempt) &&
                ReferenceEquals(taskRecoveryBoundCheckpoint, bound) && ReferenceEquals(taskRecoveryBoundOrigin, boundOrigin) &&
                taskRecoveryBoundEditorEpoch == boundEpoch && ReferenceEquals(selectedLocalTask, selection) &&
                ReferenceEquals(selectedLocalTask?.Item, item) && localTaskEditorEpoch == epoch &&
                localTaskEditorIntentRevision == intent && ReferenceEquals(localTaskEditorCreationOperationId, creation) &&
                (facts is null || HasOriginalTaskSaveWorkPending(facts) == waiting) &&
                CanKeepTaskDraft == canKeep && CanCheckTaskDraft == canCheck;
            if (!Current()) return "";
            var detail = localization["tasks.recovery.attention." + key].Text;
            if (!Current()) return "";
            var help = localization["tasks.recovery.attention." +
                (waiting ? "waiting" : canKeep ? "keep" : canCheck ? "check" : "held")].Text;
            return Current() ? detail + " " + help : "";
        }
    }
    private static bool HasUnconfirmedTaskSaveIssue(LocalTaskUnfinishedSaveFacts facts, TaskUnfinishedSaveAttempt attempt)
    {
        if (attempt.Acknowledgement is not null || attempt.Phase is not
            (TaskUnfinishedSavePhase.PreparedForExplicitSave or TaskUnfinishedSavePhase.InvocationOutcomeUnconfirmed)) return false;
        // A normal pre-ACK await is not an unknown outcome. Only the original
        // retained failure or genuinely returned invocation supplies this issue.
        return facts.StoreFailure is not null || facts.EarlierCreateObservationFailure is not null ||
            facts.OriginalOperationFailure is not null || facts.CheckpointPreparationFailure is not null ||
            attempt.Phase == TaskUnfinishedSavePhase.InvocationOutcomeUnconfirmed &&
                facts.OriginalOperation is { IsCompleted: true } && facts.OriginalSettlement is { IsCompleted: true };
    }

    private static string TaskSaveAttentionReasonKey(int reasons, bool reminderCallsReturned)
    {
        if ((reasons & (reasons - 1)) != 0) return "multiple";
        return (LocalTaskSaveAttentionReason)reasons switch
        {
            LocalTaskSaveAttentionReason.ReminderReview => reminderCallsReturned ? "reminder-review" : "reminder-unchecked",
            LocalTaskSaveAttentionReason.ReminderFailure => "reminder-review",
            LocalTaskSaveAttentionReason.LinkedQuery => "query",
            LocalTaskSaveAttentionReason.CheckpointRetirement => "checkpoint",
            LocalTaskSaveAttentionReason.CheckpointPreparation => "protection",
            LocalTaskSaveAttentionReason.ViewPublication or LocalTaskSaveAttentionReason.OriginalAction or
                LocalTaskSaveAttentionReason.FinalPublication => "followup",
            _ => "earlier"
        };
    }

    private static bool HasOriginalTaskSaveWorkPending(LocalTaskUnfinishedSaveFacts facts)
    {
        if (facts.StoreOperation is { IsCompleted: false } || facts.EarlierCreateObservationOperation is { IsCompleted: false } ||
            facts.OriginalOperation is { IsCompleted: false } || facts.OriginalSettlement is { IsCompleted: false } ||
            facts.CheckpointRetirementOperation is { IsCompleted: false } ||
            facts.CheckpointRetirementPublication is { IsCompleted: false }) return true;
        // This exact completion was retained before the Save body published its
        // facts. A new Check/Keep/automatic completion is never the old Save.
        // After the real primary receipt, the neutral notice is not a Save wait.
        var completion = facts.OriginalCompletion;
        return completion is not null && completion.Owner.SaveAdmission == facts.Admission &&
            ReferenceEquals(completion.Owner.Actor, facts.Owner.Actor) &&
            ReferenceEquals(completion.Owner.Store, facts.Owner.Store) && ReferenceEquals(completion.Owner.Profile, facts.Owner.Profile) &&
            (completion.PublicationOperation is { IsCompleted: false } ||
             completion.PublicationOperation is null && completion.Runner is { IsCompleted: false });
    }

    private bool HasUnsettledTaskRecovery => taskRecoveryRetainedOperation is not null || taskRecoveryFailure is not null;
    private bool HasPendingOriginalTaskAction => localTaskUnfinishedCompletionPublication is { } completion &&
        (completion.OriginalOperation is not { IsCompleted: true } || !completion.OriginalSettlement.IsCompleted);
    public bool CanCheckTaskDraft => CanAdmitTaskSourceCaptureActor && IsTasksInspector &&
        !localTaskSourceCaptureClosed && !localTaskSaveInFlight && !localTaskMutationInFlight &&
        !HasPendingOriginalTaskAction && IsLocalTaskEditorActionAvailable(recoveryOnly: true) &&
        IsTaskRecoveryConfigured && !HasUnsettledTaskRecovery;
    public bool CanKeepTaskDraft => CanCheckTaskDraft && isLocalTaskEditorOpen;
    public bool CanResumeTaskDraft => CanCheckTaskDraft && !isLocalTaskEditorOpen &&
        !HasUnresolvedLocalTaskUnfinishedSave() && !taskRecoveryUnsafeStoredInterpretation;
    public bool CanDiscardKeptTaskDraft => CanResumeTaskDraft && HasKeptTaskDraft;
    public bool CanDiscardTaskEditor => CanAdmitTaskSourceCaptureActor && IsTasksInspector &&
        isLocalTaskEditorOpen && !localTaskSourceCaptureClosed && !localTaskSaveInFlight &&
        !localTaskMutationInFlight && !HasPendingOriginalTaskAction &&
        IsLocalTaskEditorActionAvailable(recoveryOnly: true) && !HasUnresolvedLocalTaskUnfinishedSave();

    private string TaskRecoveryText(string key) => ShellLocalization["tasks.recovery." + key].Text;

    private void NotifyTaskRecoveryAvailability(Func<bool>? current = null)
    {
        foreach (var property in new[] { nameof(IsTaskRecoveryConfigured), nameof(HasKeptTaskDraft),
            nameof(TaskRecoveryStatus), nameof(TaskSaveAttentionGuidance), nameof(HasTaskSaveAttentionGuidance),
            nameof(CanCheckTaskDraft), nameof(CanKeepTaskDraft),
            nameof(CanResumeTaskDraft), nameof(CanDiscardKeptTaskDraft), nameof(CanDiscardTaskEditor) })
        {
            if (current?.Invoke() == false) return;
            OnPropertyChanged(property);
        }
        foreach (var command in new[] { CheckTaskDraftCommand, KeepTaskDraftCommand,
            ResumeTaskDraftCommand, DiscardKeptTaskDraftCommand, DiscardTaskEditorCommand })
        {
            if (current?.Invoke() == false) return;
            command.NotifyCanExecuteChanged();
        }
    }

    private TaskUnfinishedWorkPayload CaptureTaskRecoveryPayload(LocalTaskUnfinishedOwnerCapture capture) =>
        TaskUnfinishedWorkContract.Capture(new(TaskUnfinishedWorkContract.CurrentSchemaVersion,
            capture.Editor, localTaskUnfinishedSaveFacts is { } facts ? facts.Attempt : taskRecoveredSaveAttempt));

    private async Task<TResult> RunTaskRecoveryOperationAsync<TResult>(IOriginalDocumentOperation<TResult> operation,
        Func<bool> current, ProfileDocumentMutationOwnership.MutationSettlement? originalSettlement = null,
        TaskAutomaticCheckpointOperations? originalOperations = null)
        where TResult : class
    {
        taskRecoveryRetainedOperation = operation;
        var settlement = originalSettlement ?? new ProfileDocumentMutationOwnership.MutationSettlement();
        taskRecoveryRetainedSettlement = settlement;
        try
        {
            var returned = await ProfileDocumentMutationOwnership.RunConditionalDocumentOperationAsync(
                taskUnfinishedWorkService, operation, settlement);
            taskRecoveryActualOutcome = returned;
            taskRecoveryRetainedOperation = null; taskRecoveryRetainedSettlement = null;
            return returned;
        }
        catch (Exception error)
        {
            taskRecoveryFailure = error;
            try { if (current()) taskRecoveryStatus = TaskRecoveryText("held"); }
            catch (Exception later)
            {
                taskRecoveryPresentationFailure ??= later;
                if (originalOperations is not null) originalOperations.PresentationFailure ??= later;
            }
            throw;
        }
    }

    private async Task<IObservedDocumentState<TaskUnfinishedWorkPayload>?> ReadTaskCheckpointAsync(Func<bool> current)
    {
        if (!current() || taskUnfinishedWorkService is not { IsConfiguredForCurrentProfile: true } service ||
            HasUnsettledTaskRecovery) return null;
        // A later real read may reveal a changed wire. Cached earlier success
        // cannot authorize close while this observation is being refreshed.
        taskRecoveryCloseProofInvalidated = true;
        var operation = service.Store.ReserveRead();
        var outcome = await RunTaskRecoveryOperationAsync(operation, current);
        if (!current()) return null;
        if (outcome.Disposition != DocumentReadDisposition.Observed || outcome.Observation is not { } observed)
        { taskRecoveryStatus = TaskRecoveryText("held"); return null; }
        taskRecoveryObservation = observed;
        taskRecoveryStatus = TaskRecoveryText(observed.Record.State == VersionedDocumentState.Active ? "found" : "empty");
        return observed;
    }

    private IObservedDocumentState<TaskUnfinishedWorkPayload>? BoundTaskCheckpoint(LocalTaskUnfinishedOwnerCapture capture) =>
        taskRecoveryBoundCheckpoint?.Record.State == VersionedDocumentState.Active &&
        taskRecoveryBoundEditorEpoch == capture.EditorEpoch && taskRecoveryBoundOrigin == capture.Editor.Origin
            ? taskRecoveryBoundCheckpoint : null;

    [RelayCommand(CanExecute = nameof(CanCheckTaskDraft))]
    private Task CheckTaskDraftAsync() => StartLocalTaskEditorOperation(async admission =>
    {
        var capture = CaptureLocalTaskUnfinishedOwner();
        bool Current() => admission == capture.SaveAdmission && OwnsLocalTaskUnfinishedOwner(capture);
        _ = await ReadTaskCheckpointAsync(Current);
    }, recoveryOnly: true, recoveryAdmission: () => CanCheckTaskDraft);

    [RelayCommand(CanExecute = nameof(CanKeepTaskDraft))]
    private Task KeepTaskDraftAsync()
    {
        if (!CanKeepTaskDraft) return Task.CompletedTask;
        return StartLocalTaskEditorOperation(async admission =>
        {
            var capture = CaptureLocalTaskUnfinishedOwner();
            bool Current() => admission == capture.SaveAdmission && OwnsLocalTaskUnfinishedOwner(capture);
            TaskUnfinishedWorkPayload payload;
            try { payload = CaptureTaskRecoveryPayload(capture); }
            catch (Exception error) when (error is ArgumentException or InvalidDataException)
            { taskRecoveryStatus = TaskRecoveryText("unsupported"); return; }
            var bound = BoundTaskCheckpoint(capture);
            var fresh = await ReadTaskCheckpointAsync(Current); // genuine fresh read, never cached absence
            if (!Current() || fresh is null || taskUnfinishedWorkService is not { } service) return;
            if (fresh.Record is { State: VersionedDocumentState.Active, ImmutablePayload: { } prior } &&
                bound is null && prior != payload)
            { taskRecoveryStatus = TaskRecoveryText("other"); return; }
            // A prior editor binding is an actual issued observation, never
            // rebuilt from equal public record labels. Its complete original
            // private wire is compared again by the original CAS producer.
            var expected = bound ?? fresh;
            var identity = expected.Record.State == VersionedDocumentState.Active ? expected.Record.RecordIdentity! : Guid.NewGuid().ToString("N");
            taskRecoveryWriteAttemptDebt = true; // retained BEFORE actual reservation
            var operation = service.Store.ReserveReplace(expected, identity, payload);
            var outcome = await RunTaskRecoveryOperationAsync(operation, Current);
            if (!Current()) return;
            if (outcome.Disposition != DocumentChangeDisposition.ReplacedVerified ||
                !ReferenceEquals(outcome.MatchedOriginal, expected) ||
                outcome.PublishedAndVerified is not { Record.State: VersionedDocumentState.Active } published)
            { taskRecoveryStatus = TaskRecoveryText("changed"); return; }
            taskRecoveryObservation = taskRecoveryBoundCheckpoint = published;
            taskRecoveryBoundOrigin = payload.Editor.Origin; taskRecoveryBoundEditorEpoch = capture.EditorEpoch;
            if (taskRecoveredSaveAttempt is { } recovered)
            {
                taskRecoveredGuidanceOwner = capture; taskRecoveredGuidanceObservation = published;
                taskRecoveredGuidanceAttempt = recovered;
            }
            taskRecoveryWriteAttemptDebt = false; taskRecoveryCloseProofInvalidated = false;
            taskRecoveryUnsafeStoredInterpretation = false;
            taskRecoveryStatus = TaskRecoveryText("kept");
            RetainTaskAutomaticOriginalKeep(capture);
        }, recoveryOnly: true, recoveryAdmission: () => CanKeepTaskDraft);
    }

    private sealed record TaskRecoverySource(LocalTaskItem? Task, IReadOnlyList<LocalTaskList> Lists);

    private async Task<TaskRecoverySource?> ObserveTaskRecoverySourceAsync(TaskUnfinishedWorkPayload payload, Func<bool> current)
    {
        if (localTaskStore is not ILocalTaskListStore listStore) return null;
        var lists = await listStore.ListTaskListsAsync(CancellationToken.None);
        if (!current()) return null;
        if (payload.Editor.RawListId is { } listId &&
            (payload.Editor.ObservedSelectedList is not { } originalList || lists.Count(x => x.Id == listId) != 1 ||
             lists.Single(x => x.Id == listId) != originalList)) return null;
        LocalTaskItem? task = null;
        if (payload.Editor.Origin.ExistingTask is { } original)
        {
            if (localTaskStore is not ILocalTaskReferenceStore references ||
                LocalTaskReferenceIdentity.TryCapture(original) is not { } reference) return null;
            task = await references.ObserveReferenceAsync(reference, CancellationToken.None);
            if (!current() || task is null || task != original &&
                task != payload.PriorSaveAttempt?.Acknowledgement?.Task) return null;
        }
        else if (payload.Editor.Origin.EditorCreationOperationId is { } operation)
        {
            if (!Guid.TryParse(operation, out var identity) || identity == Guid.Empty || identity.ToString("N") != operation) return null;
            task = await localTaskStore.GetAsync(LocalTaskCreationIdentity.TaskId(operation), CancellationToken.None);
            if (!current() || task is not null && (!LocalTaskCreationIdentity.Matches(task, operation) ||
                payload.PriorSaveAttempt is not { } attempt || !LocalTaskCreationIdentity.MatchesDraft(task, attempt.SubmittedDraft))) return null;
        }
        var source = payload.Editor.Source;
        if (source.AccountId is not null || source.MessageId is not null ||
            source.AccountIncarnationId is not null || source.MessageLocalIncarnationToken is not null)
        {
            if (source.AccountId is null || source.MessageId is null || source.AccountIncarnationId is null ||
                source.MessageLocalIncarnationToken is null || queryService is not IMailSourceLifetimeVerificationService verifier)
                return null;
            var observed = await verifier.VerifyMailSourceLifetimeAsync(new(source.AccountId, source.AccountIncarnationId,
                source.MessageId, source.MessageLocalIncarnationToken), CancellationToken.None);
            if (!current() || observed.Status != MailSourceLifetimeVerificationStatus.Verified) return null;
        }
        return new(task, lists);
    }

    [RelayCommand(CanExecute = nameof(CanResumeTaskDraft))]
    private Task ResumeTaskDraftAsync() => StartLocalTaskEditorOperation(async admission =>
    {
        var capture = CaptureLocalTaskUnfinishedOwner();
        bool Current() => admission == capture.SaveAdmission && OwnsLocalTaskUnfinishedOwner(capture);
        var observed = await ReadTaskCheckpointAsync(Current);
        if (!Current() || observed?.Record is not { State: VersionedDocumentState.Active, ImmutablePayload: { } borrowed }) return;
        var payload = TaskUnfinishedWorkContract.Capture(borrowed);
        var source = await ObserveTaskRecoverySourceAsync(payload, Current);
        if (!Current()) return;
        if (source is null) { taskRecoveryStatus = TaskRecoveryText("original-changed"); return; }
        bool Context() => admission == capture.SaveAdmission && OwnsLocalTaskUnfinishedContext(capture);
        if (!TryProjectLocalTaskCatalogue(source.Lists, Context) || !Context()) return;
        LocalTaskItemViewModel? selection = null;
        if (source.Task is { } task)
        {
            selection = new(task, ShellLocalization);
            var index = LocalTasks.Select((row, index) => (row, index)).Where(x => x.row.Id == task.Id)
                .Select(x => x.index).DefaultIfEmpty(-1).First();
            Interlocked.Increment(ref localTaskListMutationRevision);
            taskListQueryNeedsRefresh = true;
            ((TaskListTrackedCollection)LocalTasks).MutateOwned(() =>
            { if (index < 0) LocalTasks.Add(selection); else LocalTasks[index] = selection; });
        }
        if (!Context() || capture.EditorIntent != localTaskEditorIntentRevision ||
            capture.EditorEpoch != localTaskEditorEpoch || !ReferenceEquals(selectedLocalTask, capture.Selection)) return;
        var editor = payload.Editor;
        var snapshot = new LocalTaskEditorSnapshot(selection, true, editor.RawTitle, editor.RawNotes,
            editor.RawDue, editor.RawReminder, (LocalTaskStatus)editor.RawStatus, editor.Source.MessageId,
            editor.Source.AccountId, editor.Source.Subject, editor.Source.Sender, editor.Source.AccountIncarnationId,
            editor.Source.MessageLocalIncarnationToken, selection is null ? editor.Origin.EditorCreationOperationId : null)
            { Priority = (LocalTaskPriority)editor.RawPriority, ListId = editor.RawListId };
        if (!TryProjectLocalTaskEditor(snapshot, Context, () =>
        {
            // Historical claim facts stay separate from actual Tasks/ACKs and
            // Exceptions. Restore grants no replay or native reminder effect.
            localTaskUnfinishedSaveFacts = null; taskRecoveredSaveAttempt = payload.PriorSaveAttempt;
            localTaskEditorViewNeedsReview |= editor.EditorNeedsReview ||
                payload.PriorSaveAttempt?.Phase is TaskUnfinishedSavePhase.PreparedForExplicitSave or
                    TaskUnfinishedSavePhase.InvocationOutcomeUnconfirmed or TaskUnfinishedSavePhase.AcknowledgedCleanupAttention;
            localTaskFeedbackNotificationDebt |= editor.FeedbackHasNotificationDebt;
            taskListViewNeedsReview |= editor.ListNeedsReview;
            taskRecoveryObservation = taskRecoveryBoundCheckpoint = observed;
            taskRecoveryBoundEditorEpoch = localTaskEditorEpoch;
            var recoveredOwner = CaptureLocalTaskUnfinishedOwner();
            taskRecoveryBoundOrigin = recoveredOwner.Editor.Origin;
            taskRecoveredGuidanceOwner = recoveredOwner; taskRecoveredGuidanceObservation = observed;
            taskRecoveredGuidanceAttempt = taskRecoveredSaveAttempt;
            // The actual authenticated fresh observation restores input. A
            // prior unsuccessful write still requires deliberate verified Keep.
            taskRecoveryCloseProofInvalidated = false;
        })) return;
        taskRecoveryStatus = TaskRecoveryText(payload.PriorSaveAttempt?.Phase is
            TaskUnfinishedSavePhase.PreparedForExplicitSave or TaskUnfinishedSavePhase.InvocationOutcomeUnconfirmed or
            TaskUnfinishedSavePhase.AcknowledgedCleanupAttention ? "review-save" : "resumed");
    }, recoveryOnly: true, recoveryAdmission: () => CanResumeTaskDraft);

    private async Task<bool> RetireTaskCheckpointAsync(IObservedDocumentState<TaskUnfinishedWorkPayload> expected,
        Func<bool> current)
    {
        if (!current() || HasUnsettledTaskRecovery || taskUnfinishedWorkService is not { IsConfiguredForCurrentProfile: true } service)
            return false;
        taskRecoveryWriteAttemptDebt = true;
        var outcome = await RunTaskRecoveryOperationAsync(service.Store.ReserveRetire(expected), current);
        var retired = (outcome.Disposition is DocumentChangeDisposition.RetiredVerified or DocumentChangeDisposition.AlreadyRetiredVerified) &&
            ReferenceEquals(outcome.MatchedOriginal, expected) && outcome.PublishedAndVerified is { Record.State: VersionedDocumentState.Retired };
        // Invalidate only this exact retired binding, even if input changed
        // during the await. A later editor never inherits a dead active token.
        if (retired)
        {
            taskRecoveryWriteAttemptDebt = false; taskRecoveryCloseProofInvalidated = false;
            taskRecoveryUnsafeStoredInterpretation = false;
            // The sole original Task document was verified retired. Any older
            // bound observation of this same document is now stale as well.
            taskRecoveryBoundCheckpoint = null; taskRecoveryBoundOrigin = null;
        }
        if (current())
        {
            if (retired)
            {
                taskRecoveryObservation = outcome.PublishedAndVerified;
                taskRecoveryStatus = TaskRecoveryText("retired");
            }
            else taskRecoveryStatus = TaskRecoveryText("changed");
        }
        return retired;
    }

    [RelayCommand(CanExecute = nameof(CanDiscardKeptTaskDraft))]
    private Task DiscardKeptTaskDraftAsync() => StartLocalTaskEditorOperation(async admission =>
    {
        var capture = CaptureLocalTaskUnfinishedOwner();
        bool Current() => admission == capture.SaveAdmission && OwnsLocalTaskUnfinishedOwner(capture);
        var expected = await ReadTaskCheckpointAsync(Current);
        if (!Current() || expected?.Record is not { State: VersionedDocumentState.Active, ImmutablePayload: { } payload }) return;
        if (payload.PriorSaveAttempt?.Phase is TaskUnfinishedSavePhase.PreparedForExplicitSave or
            TaskUnfinishedSavePhase.InvocationOutcomeUnconfirmed or TaskUnfinishedSavePhase.AcknowledgedCleanupAttention)
        { taskRecoveryStatus = TaskRecoveryText("review-save"); return; }
        _ = await RetireTaskCheckpointAsync(expected, Current);
    }, recoveryOnly: true, recoveryAdmission: () => CanDiscardKeptTaskDraft);

    [RelayCommand(CanExecute = nameof(CanDiscardTaskEditor))]
    private Task DiscardTaskEditorAsync() => StartLocalTaskEditorOperation(async admission =>
    {
        var capture = CaptureLocalTaskUnfinishedOwner();
        bool Current() => admission == capture.SaveAdmission && OwnsLocalTaskUnfinishedOwner(capture);
        var expected = BoundTaskCheckpoint(capture);
        var retired = expected is null;
        if (expected is not null)
        {
            try { retired = await RetireTaskCheckpointAsync(expected, Current); }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                // Original operation/settlement/first failure remains owned.
                // A failed recovery retirement is not refusal of the user's
                // independently authorized discard of this exact live input.
                taskRecoveryFailure ??= error;
            }
        }
        if (!Current()) return;
        if (!retired) taskRecoveryUnsafeStoredInterpretation = true;
        if (TryProjectLocalTaskEditor(EmptyLocalTaskEditor(open: false),
            () => OwnsLocalTaskUnfinishedContext(capture), () =>
            {
                if (!retired) return; // Never erase failed/unknown stored facts.
                taskRecoveryBoundCheckpoint = null; taskRecoveryBoundOrigin = null;
                taskRecoveredSaveAttempt = null; localTaskUnfinishedSaveFacts = null;
                taskRecoveredGuidanceOwner = null; taskRecoveredGuidanceObservation = null;
                taskRecoveredGuidanceAttempt = null;
            }, currentTaskAutomaticCheckpointParent.Value?.Owner))
        {
            RetainTaskAutomaticOriginalDiscard(capture, retired);
            taskRecoveryStatus = TaskRecoveryText(retired ? "editor-discarded" : "editor-discarded-held");
        }
    }, recoveryOnly: true, recoveryAdmission: () => CanDiscardTaskEditor);

    private async Task<bool> KeepPreparedTaskSaveCheckpointAsync(LocalTaskUnfinishedSaveFacts facts, Func<bool> current)
    {
        // First Save remains the original Save when no active checkpoint was
        // actually bound at its admission. Never provision a missing key here.
        if (facts.CheckpointAtAdmission is not { } expected) return true;
        // The old protected record cannot certify this later domain invocation
        // if its new preparation cannot be verified. Keep that debt separate.
        taskRecoveryUnsafeStoredInterpretation = true;
        var preparationCurrent = current();
        if (!preparationCurrent || HasUnsettledTaskRecovery ||
            taskUnfinishedWorkService is not { IsConfiguredForCurrentProfile: true } service)
        {
            // Retain a real pre-body protection refusal before the status
            // currentness/lookup callbacks; pure currentness refusal adds none.
            if (preparationCurrent)
                Interlocked.Or(ref facts.AttentionReasons, (int)LocalTaskSaveAttentionReason.CheckpointPreparation);
            if (current()) taskRecoveryStatus = TaskRecoveryText("save-held");
            return false;
        }
        try
        {
            var prepared = TaskUnfinishedWorkContract.Capture(new(
                TaskUnfinishedWorkContract.CurrentSchemaVersion, facts.Owner.Editor, facts.Attempt));
            taskRecoveryWriteAttemptDebt = true;
            var outcome = await RunTaskRecoveryOperationAsync(service.Store.ReserveReplace(
                expected, expected.Record.RecordIdentity!, prepared), current);
            Interlocked.CompareExchange(ref facts.CheckpointPreparationOutcome, outcome, null);
            if (outcome.Disposition != DocumentChangeDisposition.ReplacedVerified ||
                !ReferenceEquals(outcome.MatchedOriginal, expected) ||
                outcome.PublishedAndVerified is not { Record.State: VersionedDocumentState.Active } published)
            {
                Interlocked.Or(ref facts.AttentionReasons, (int)LocalTaskSaveAttentionReason.CheckpointPreparation);
                if (current()) taskRecoveryStatus = TaskRecoveryText("save-held");
                return false;
            }
            // This is a real protected preparation receipt. It is deliberately
            // not an invocation or Task ACK. No awaited gap follows marking
            // invocation in the original Save before its actual store call.
            facts.CheckpointToRetire = published;
            if (ReferenceEquals(taskRecoveryBoundCheckpoint, expected))
            {
                taskRecoveryObservation = taskRecoveryBoundCheckpoint = published;
                taskRecoveryBoundOrigin = facts.Owner.Editor.Origin;
                taskRecoveryBoundEditorEpoch = facts.Owner.EditorEpoch;
            }
            if (!current()) return false;
            taskRecoveryWriteAttemptDebt = false; taskRecoveryCloseProofInvalidated = false;
            taskRecoveryUnsafeStoredInterpretation = false;
            return true;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            facts.CheckpointPreparationFailure = error;
            Interlocked.Or(ref facts.AttentionReasons, (int)LocalTaskSaveAttentionReason.CheckpointPreparation);
            if (current()) taskRecoveryStatus = TaskRecoveryText("save-held");
            return false;
        }
    }

    private async Task RetireAcknowledgedTaskCheckpointAsync(LocalTaskUnfinishedSaveFacts facts, Func<bool> current)
    {
        if (facts.CheckpointToRetire is not { } expected || facts.Attempt.Phase != TaskUnfinishedSavePhase.Acknowledged)
            return;
        // The exact checkpoint captured at admission is the only retirement
        // target. A newer editor/payload or known cleanup attention keeps it.
        try
        {
            if (current() && !await RetireTaskCheckpointAsync(expected, current))
                RetainLocalTaskUnfinishedCleanupAttention(facts, LocalTaskSaveAttentionReason.CheckpointRetirement);
        }
        catch (Exception error)
        {
            facts.CheckpointRetirementFailure = error;
            RetainLocalTaskUnfinishedCleanupAttention(facts, LocalTaskSaveAttentionReason.CheckpointRetirement);
        }
    }

    private async Task RetireTaskCheckpointAfterOriginalSettlementAsync(
        LocalTaskUnfinishedCompletionPublication completion)
    {
        var facts = Volatile.Read(ref localTaskUnfinishedSaveFacts);
        if (facts is null || facts.Admission != completion.Owner.SaveAdmission ||
            facts.CheckpointToRetire is null || facts.Attempt.Phase != TaskUnfinishedSavePhase.Acknowledged ||
            facts.AcknowledgedRetirementOwner is not { } owner) return;
        Task? actualRetirement = null;
        Exception? first = null;
        try
        {
            var admission = completion.Handoff.TrySubmit(() =>
            {
                if (!ReferenceEquals(localTaskUnfinishedCompletionPublication, completion) ||
                    !ReferenceEquals(localTaskUnfinishedSaveFacts, facts) ||
                    !OwnsLocalTaskUnfinishedOwner(owner)) return;
                actualRetirement = RetireAcknowledgedTaskCheckpointAsync(facts,
                    () => ReferenceEquals(localTaskUnfinishedSaveFacts, facts) && OwnsLocalTaskUnfinishedOwner(owner));
                facts.CheckpointRetirementOperation = actualRetirement;
            });
            facts.CheckpointRetirementAdmission = admission;
            facts.CheckpointRetirementPublication = admission.Receipt?.Settlement;
            if (admission.Admission != StatusActorAdmission.Accepted || admission.Receipt is null)
                RetainLocalTaskUnfinishedCleanupAttention(facts, LocalTaskSaveAttentionReason.CheckpointRetirement);
            else if (await admission.Receipt.Settlement.ConfigureAwait(false) != StatusActorTurnOutcome.Completed)
                RetainLocalTaskUnfinishedCleanupAttention(facts, LocalTaskSaveAttentionReason.CheckpointRetirement);
        }
        catch (Exception error)
        { facts.CheckpointRetirementPublicationFailure = first = error; RetainLocalTaskUnfinishedCleanupAttention(facts, LocalTaskSaveAttentionReason.CheckpointRetirement); }
        // TrySubmit may run the actual callback inline and throw before returning
        // its receipt. Join any Task that really started in that callback anyway.
        try { if (actualRetirement is not null) await actualRetirement.ConfigureAwait(false); }
        catch (Exception error)
        {
            facts.CheckpointRetirementFailure = error;
            RetainLocalTaskUnfinishedCleanupAttention(facts, LocalTaskSaveAttentionReason.CheckpointRetirement);
            first = first is null ? error : ReferenceEquals(first, error) ? first : new AggregateException(first, error);
        }
        if (first is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
    }

    private bool IsExactTaskInputKept(LocalTaskUnfinishedOwnerCapture capture)
    {
        if (HasUnsettledTaskRecovery || taskRecoveryWriteAttemptDebt || taskRecoveryCloseProofInvalidated ||
            taskRecoveryUnsafeStoredInterpretation ||
            BoundTaskCheckpoint(capture)?.Record.ImmutablePayload is not { } kept) return false;
        try { return kept == CaptureTaskRecoveryPayload(capture); }
        catch (Exception error) when (error is ArgumentException or InvalidDataException) { return false; }
    }

    internal async Task<bool> PrepareTaskOrdinaryDesktopCloseAsync()
    {
        taskOrdinaryCloseCapture = null;
        taskOrdinaryCloseAutomaticJoin = null; taskOrdinaryCloseAutomaticAwaitReturned = false;
        var original = CaptureLocalTaskUnfinishedOwner();
        try
        {
            taskOrdinaryCloseAutomaticJoin = JoinTaskAutomaticCheckpointForIndependentActionAsync();
            await taskOrdinaryCloseAutomaticJoin;
            taskOrdinaryCloseAutomaticAwaitReturned = true;
        }
        catch (Exception)
        {
            // This close caller is refused; original producer failures/receivers
            // remain in their own graph. Do not poison a foreign first producer.
            if (OwnsLocalTaskUnfinishedOwner(original))
            { taskRecoveryStatus = TaskRecoveryText("close-held"); NotifyTaskRecoveryAvailability(); }
            return false;
        }
        if (!OwnsLocalTaskUnfinishedOwner(original) ||
            taskAutomaticCheckpointEntryFailure is not null ||
            taskAutomaticCheckpoints is { Held: true } ||
            taskAutomaticCheckpointParent is { FullAwaitReturned: false } ||
            taskAutomaticCheckpointStarter is { FullAwaitReturned: false }) return false;
        if (!CanAdmitTaskSourceCaptureActor || localTaskSaveInFlight || localTaskMutationInFlight ||
            HasPendingOriginalTaskAction || HasLocalTaskCompletionPublicationDebt() || HasUnsettledTaskRecovery ||
            taskRecoveryUnsafeStoredInterpretation) return false;
        var capture = CaptureLocalTaskUnfinishedOwner();
        if (!capture.Editor.WasOpen || !capture.Editor.WasDirty && !HasUnresolvedLocalTaskUnfinishedSave())
        { taskOrdinaryCloseCapture = capture; return true; }
        if (!IsExactTaskInputKept(capture))
        {
            if (!CanKeepTaskDraft) { taskRecoveryStatus = TaskRecoveryText("close-held"); NotifyTaskRecoveryAvailability(); return false; }
            await KeepTaskDraftAsync();
            capture = CaptureLocalTaskUnfinishedOwner();
        }
        if (!IsExactTaskInputKept(capture))
        { taskRecoveryStatus = TaskRecoveryText("close-held"); NotifyTaskRecoveryAvailability(); return false; }
        taskOrdinaryCloseCapture = capture;
        return true;
    }

    internal bool TryConsumeTaskOrdinaryDesktopClose() => taskOrdinaryCloseCapture is { } capture &&
        taskOrdinaryCloseAutomaticAwaitReturned && !HasTaskAutomaticCheckpointCloseDebt &&
        OwnsLocalTaskUnfinishedOwner(capture) && !localTaskSaveInFlight && !localTaskMutationInFlight &&
        !HasUnsettledTaskRecovery && !taskRecoveryUnsafeStoredInterpretation && (!capture.Editor.WasOpen ||
            !capture.Editor.WasDirty && !HasUnresolvedLocalTaskUnfinishedSave() || IsExactTaskInputKept(capture));

    internal void ReleaseTaskOrdinaryDesktopClose()
    {
        taskOrdinaryCloseCapture = null; taskOrdinaryCloseAutomaticJoin = null;
        taskOrdinaryCloseAutomaticAwaitReturned = false;
    }
}
