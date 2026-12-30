// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Tapal.App.Services;
using Innvt.Framework.Abstractions.Persistence;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    // Original editor/action facts. Durable recovery retains issued document
    // observations separately; historical copied claims never become ACKs.
    private LocalTaskUnfinishedOwnerCapture? localTaskUnfinishedRawCapture;
    private LocalTaskUnfinishedSaveFacts? localTaskUnfinishedSaveFacts;
    private TaskUnfinishedWorkPayload? localTaskUnfinishedBoundedPayload;
    private Exception? localTaskUnfinishedCaptureFailure;

    private sealed record LocalTaskUnfinishedOwnerCapture(
        TaskUnfinishedEditor Editor, object? Actor, object Store, object Profile,
        LocalTaskItemViewModel? Selection, LocalTaskItem? Item,
        IReadOnlyList<LocalTaskList> Catalogue, long CatalogueRevision,
        long EditorIntent, long EditorEpoch, long ProjectionOwner,
        long SaveAdmission, long SourceCapture, long ListMutation,
        long QueryRevision, long ReadRevision, ShellNavigationItem? Navigation,
        CompanionRailItemViewModel? Companion, long NavigationIntent,
        long CompanionIntent);

    [Flags]
    private enum LocalTaskSaveAttentionReason
    {
        Unclassified = 1, ViewPublication = 2, ReminderReview = 4,
        ReminderFailure = 8, LinkedQuery = 16, CheckpointRetirement = 32,
        OriginalAction = 64, FinalPublication = 128, CheckpointPreparation = 256
    }

    private sealed record LocalTaskSaveAttentionEditor(
        LocalTaskItemViewModel Selection, LocalTaskItem Item, long Epoch, long Intent);

    private sealed class LocalTaskUnfinishedSaveFacts(
        long admission, LocalTaskUnfinishedOwnerCapture owner,
        TaskUnfinishedSaveAttempt attempt, LocalTaskUnfinishedCompletionPublication? originalCompletion)
    {
        internal readonly long Admission = admission;
        internal readonly LocalTaskUnfinishedCompletionPublication? OriginalCompletion = originalCompletion;
        internal readonly LocalTaskUnfinishedOwnerCapture Owner = owner;
        internal TaskUnfinishedSaveAttempt Attempt = attempt;
        // Keep actual Tasks/results/exception objects until their original
        // effect and cleanup are resolved. They are never serialized/rebuilt.
        internal Task? StoreOperation;
        internal Task? EarlierCreateObservationOperation;
        internal LocalTaskWorkspaceSave? ReturnedWorkspace;
        internal Exception? StoreFailure;
        internal Exception? EarlierCreateObservationFailure;
        internal Exception? OriginalOperationFailure;
        internal Exception? FollowupFailure;
        internal Exception? FinalPublicationFailure;
        internal Task? OriginalOperation;
        internal Task? OriginalSettlement;
        internal IObservedDocumentState<TaskUnfinishedWorkPayload>? CheckpointAtAdmission;
        internal IObservedDocumentState<TaskUnfinishedWorkPayload>? CheckpointToRetire;
        internal LocalTaskUnfinishedOwnerCapture? AcknowledgedRetirementOwner;
        internal Exception? CheckpointPreparationFailure;
        internal Task? CheckpointRetirementOperation;
        internal StatusActorSubmission? CheckpointRetirementAdmission;
        internal Task<StatusActorTurnOutcome>? CheckpointRetirementPublication;
        internal Exception? CheckpointRetirementPublicationFailure;
        internal Exception? CheckpointRetirementFailure;
        // Passive original witnesses only; never serialized or used for admission.
        internal int AttentionReasons;
        internal LocalTaskSaveAttentionEditor? AttentionEditor;
        internal TaskReminderScheduleReconciliation? ReturnedReminderSchedule;
        internal Exception? ReminderScheduleFailure;
        internal DocumentChangeOutcome<TaskUnfinishedWorkPayload>? CheckpointPreparationOutcome;
        internal bool ReminderScheduleInvocationEntered, ReminderScheduleReturned;
        internal bool DueCheckInvocationEntered, DueCheckInvocationReturned;
    }

    private LocalTaskUnfinishedOwnerCapture CaptureLocalTaskUnfinishedOwner()
    {
        LocalTaskList? observedList = null;
        var ambiguousList = false;
        if (localTaskListCatalogueConfirmed && selectedLocalTaskListId is { } listId)
            foreach (var list in localTaskLists)
                if (string.Equals(list.Id, listId, StringComparison.Ordinal))
                {
                    if (observedList is not null) { ambiguousList = true; break; }
                    observedList = list;
                }
        if (ambiguousList) observedList = null;
        var editor = new TaskUnfinishedEditor(
            new TaskUnfinishedOrigin(selectedLocalTask?.Item,
                localTaskEditorCreationOperationId), isLocalTaskEditorOpen,
            localTaskTitle, localTaskNotes, localTaskDueAt, localTaskReminderAt,
            (int)selectedLocalTaskStatus, (int)selectedLocalTaskPriority,
            selectedLocalTaskListId, observedList,
            new TaskUnfinishedMailSource(localTaskEditorSourceAccountId,
                localTaskEditorSourceAccountIncarnationId,
                localTaskEditorSourceMessageId,
                localTaskEditorSourceMessageLocalIncarnationToken,
                localTaskEditorSourceSubject, localTaskEditorSourceSender),
            IsLocalTaskEditorDirty(), localTaskEditorViewNeedsReview,
            taskListViewNeedsReview || taskListQueryNeedsRefresh ||
                !localTaskListCatalogueConfirmed || ambiguousList,
            localTaskFeedbackNotificationDebt);
        return new(editor, statusPresentationActor, localTaskStore, localStore,
            selectedLocalTask, selectedLocalTask?.Item, localTaskLists,
            localTaskCatalogueRevision, localTaskEditorIntentRevision,
            localTaskEditorEpoch, Volatile.Read(ref localTaskEditorProjectionOwner),
            Volatile.Read(ref localTaskSaveAdmissionRevision),
            Volatile.Read(ref localTaskSourceCaptureRevision),
            Interlocked.Read(ref localTaskListMutationRevision), taskListQueryRevision,
            Volatile.Read(ref taskListReadRevision), selectedNavigationItem,
            selectedCompanionItem,
            filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedNavigationItem],
            filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedCompanionItem]);
    }

    private bool OwnsLocalTaskUnfinishedContext(LocalTaskUnfinishedOwnerCapture owner) =>
        CanAdmitTaskSourceCaptureActor && !localTaskSourceCaptureClosed &&
        ReferenceEquals(statusPresentationActor, owner.Actor) &&
        ReferenceEquals(localTaskStore, owner.Store) && ReferenceEquals(localStore, owner.Profile) &&
        Volatile.Read(ref localTaskSaveAdmissionRevision) == owner.SaveAdmission &&
        Volatile.Read(ref localTaskSourceCaptureRevision) == owner.SourceCapture &&
        ReferenceEquals(selectedNavigationItem, owner.Navigation) &&
        ReferenceEquals(selectedCompanionItem, owner.Companion) &&
        filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedNavigationItem] == owner.NavigationIntent &&
        filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedCompanionItem] == owner.CompanionIntent;

    private bool OwnsLocalTaskUnfinishedOwner(LocalTaskUnfinishedOwnerCapture owner) =>
        OwnsLocalTaskUnfinishedContext(owner) &&
        ReferenceEquals(selectedLocalTask, owner.Selection) &&
        ReferenceEquals(selectedLocalTask?.Item, owner.Item) &&
        (owner.Selection is null || LocalTasks.Contains(owner.Selection)) &&
        ReferenceEquals(localTaskLists, owner.Catalogue) &&
        localTaskCatalogueRevision == owner.CatalogueRevision &&
        localTaskEditorIntentRevision == owner.EditorIntent &&
        localTaskEditorEpoch == owner.EditorEpoch &&
        Volatile.Read(ref localTaskEditorProjectionOwner) == owner.ProjectionOwner &&
        Interlocked.Read(ref localTaskListMutationRevision) == owner.ListMutation &&
        taskListQueryRevision == owner.QueryRevision &&
        Volatile.Read(ref taskListReadRevision) == owner.ReadRevision;

    private void RetainLocalTaskUnfinishedRawCapture(TaskAutomaticCheckpointParent? originalDecisionProjection = null)
    {
        // Called after the original accepted backing-field/atomic projection
        // store and before its first notification callback. No parse/trim.
        var raw = CaptureLocalTaskUnfinishedOwner();
        Volatile.Write(ref localTaskUnfinishedRawCapture, raw);
        RefreshLocalTaskUnfinishedBoundedPayload(originalDecisionProjection);
    }

    private void RefreshLocalTaskUnfinishedBoundedPayload(TaskAutomaticCheckpointParent? originalDecisionProjection = null)
    {
        var raw = Volatile.Read(ref localTaskUnfinishedRawCapture);
        if (raw is null) return;
        var facts = Volatile.Read(ref localTaskUnfinishedSaveFacts);
        try
        {
            var copy = TaskUnfinishedWorkContract.Capture(new(
                TaskUnfinishedWorkContract.CurrentSchemaVersion, raw.Editor,
                facts is null ? taskRecoveredSaveAttempt : Volatile.Read(ref facts.Attempt)));
            Volatile.Write(ref localTaskUnfinishedBoundedPayload, copy);
            Volatile.Write(ref localTaskUnfinishedCaptureFailure, null);
            AcceptTaskAutomaticCheckpoint(raw, copy, originalDecisionProjection);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // The exact unbounded raw capture and live editor still exist.
            // A previous successful copy cannot certify newer input. This is
            // an update hold; no original Save or input is silently truncated.
            Volatile.Write(ref localTaskUnfinishedBoundedPayload, null);
            Volatile.Write(ref localTaskUnfinishedCaptureFailure, error);
        }
    }

    private bool HasUnresolvedLocalTaskUnfinishedSave()
    {
        var facts = Volatile.Read(ref localTaskUnfinishedSaveFacts);
        return taskRecoveredSaveAttempt?.Phase is
                TaskUnfinishedSavePhase.PreparedForExplicitSave or
                TaskUnfinishedSavePhase.InvocationOutcomeUnconfirmed or
                TaskUnfinishedSavePhase.AcknowledgedCleanupAttention || facts is not null &&
            (facts.OriginalOperation is not { IsCompleted: true } ||
             facts.OriginalSettlement is not { IsCompleted: true } ||
             Volatile.Read(ref facts.Attempt).Phase is
                TaskUnfinishedSavePhase.InvocationOutcomeUnconfirmed or
                TaskUnfinishedSavePhase.AcknowledgedCleanupAttention);
    }

    private LocalTaskUnfinishedSaveFacts? PrepareLocalTaskUnfinishedSave(
        long admission, LocalTaskDraft draft,
        IObservedDocumentState<TaskUnfinishedWorkPayload>? checkpointAtAdmission)
    {
        if (HasUnresolvedLocalTaskUnfinishedSave()) return null;
        RetainLocalTaskUnfinishedRawCapture();
        var owner = Volatile.Read(ref localTaskUnfinishedRawCapture)!;
        if (admission != owner.SaveAdmission || !OwnsLocalTaskUnfinishedOwner(owner)) return null;
        var attempt = new TaskUnfinishedSaveAttempt(owner.Editor, draft,
            TaskUnfinishedSavePhase.PreparedForExplicitSave, null, null);
        var facts = new LocalTaskUnfinishedSaveFacts(admission, owner, attempt,
            Volatile.Read(ref localTaskUnfinishedCompletionPublication))
            { CheckpointAtAdmission = checkpointAtAdmission };
        Volatile.Write(ref localTaskUnfinishedSaveFacts, facts);
        RefreshLocalTaskUnfinishedBoundedPayload();
        return facts;
    }

    private void MarkLocalTaskUnfinishedStoreInvocation(LocalTaskUnfinishedSaveFacts facts)
    {
        Volatile.Write(ref facts.Attempt, facts.Attempt with
            { Phase = TaskUnfinishedSavePhase.InvocationOutcomeUnconfirmed });
        RefreshLocalTaskUnfinishedBoundedPayload();
    }

    private void RetainLocalTaskUnfinishedStoreFailure(LocalTaskUnfinishedSaveFacts facts,
        Exception error)
    {
        facts.StoreFailure = error;
        if (error is LocalTaskCreateOutcomeException actual)
            Volatile.Write(ref facts.Attempt, facts.Attempt with
            {
                CreationOutcomeReport = new(actual.TaskId,
                    actual.CreationOperationId, actual.Committed)
            });
        RefreshLocalTaskUnfinishedBoundedPayload();
    }

    private void RetainLocalTaskUnfinishedAcknowledgement(LocalTaskUnfinishedSaveFacts facts,
        LocalTaskItem actual, TaskUnfinishedAcknowledgementKind kind)
    {
        // Only the full original store return or its genuine earlier-create
        // Get observation reaches this method. A Committed report does not.
        Volatile.Write(ref facts.Attempt, facts.Attempt with
        {
            Phase = TaskUnfinishedSavePhase.Acknowledged,
            Acknowledgement = new(kind, actual)
        });
        RefreshLocalTaskUnfinishedBoundedPayload();
    }

    private void RetainLocalTaskUnfinishedCleanupAttention(LocalTaskUnfinishedSaveFacts facts,
        LocalTaskSaveAttentionReason reason = LocalTaskSaveAttentionReason.Unclassified)
    {
        if (facts.Attempt.Acknowledgement is not null)
        {
            Interlocked.Or(ref facts.AttentionReasons, (int)reason);
            Volatile.Write(ref facts.Attempt, facts.Attempt with
                { Phase = TaskUnfinishedSavePhase.AcknowledgedCleanupAttention });
        }
        RefreshLocalTaskUnfinishedBoundedPayload();
    }

    private void RetainLocalTaskSaveAttentionEditor(LocalTaskUnfinishedSaveFacts facts)
    {
        // Called only at the original verified committed-editor point, before
        // reminder awaits/callbacks. Later B input cannot become A's witness.
        if (IsCurrentLocalTaskEditorActor && !localTaskSourceCaptureClosed &&
            ReferenceEquals(localTaskUnfinishedSaveFacts, facts) &&
            ReferenceEquals(statusPresentationActor, facts.Owner.Actor) &&
            ReferenceEquals(localTaskStore, facts.Owner.Store) && ReferenceEquals(localStore, facts.Owner.Profile) &&
            facts.Attempt.Acknowledgement is { } acknowledged && selectedLocalTask is { } selected &&
            ReferenceEquals(selected.Item, acknowledged.Task))
            Interlocked.CompareExchange(ref facts.AttentionEditor,
                new(selected, selected.Item, localTaskEditorEpoch, localTaskEditorIntentRevision), null);
    }

    private void RetainLocalTaskUnfinishedOriginalFailure(long admission, Exception error)
    {
        var facts = Volatile.Read(ref localTaskUnfinishedSaveFacts);
        if (facts is null || facts.Admission != admission) return;
        facts.OriginalOperationFailure ??= error;
        RetainLocalTaskUnfinishedCleanupAttention(facts, LocalTaskSaveAttentionReason.OriginalAction);
    }

    private void RetainLocalTaskUnfinishedOriginalTasks(long admission,
        Task operation, Task settlement)
    {
        var facts = Volatile.Read(ref localTaskUnfinishedSaveFacts);
        if (facts is null || facts.Admission != admission) return;
        // Retain the actual original enclosing Task and existing join. Their
        // real completion is read; no flag claims that finally means settled.
        facts.OriginalOperation = operation;
        facts.OriginalSettlement = settlement;
    }

    private void RetainLocalTaskUnfinishedFollowupFailure(
        LocalTaskUnfinishedSaveFacts facts, Exception error, LocalTaskSaveAttentionReason reason)
    {
        facts.FollowupFailure ??= error;
        RetainLocalTaskUnfinishedCleanupAttention(facts, reason);
    }

    private void RetainLocalTaskUnfinishedFinalPublicationFailure(long admission,
        Exception error)
    {
        var facts = Volatile.Read(ref localTaskUnfinishedSaveFacts);
        if (facts is null || facts.Admission != admission) return;
        facts.FinalPublicationFailure ??= error;
        RetainLocalTaskUnfinishedCleanupAttention(facts, LocalTaskSaveAttentionReason.FinalPublication);
    }


    // A single original Task action's completion publication. This owns no
    // scheduler, storage writer or checkpoint. The original action never joins
    // this runner, and the runner never joins the aggregate close operation.
    private LocalTaskUnfinishedCompletionPublication? localTaskUnfinishedCompletionPublication;

    private sealed class LocalTaskUnfinishedCompletionPublication(
        LocalTaskUnfinishedOwnerCapture owner, ActorResultPublicationHandoff handoff,
        Task originalSettlement)
    {
        internal readonly LocalTaskUnfinishedOwnerCapture Owner = owner;
        internal readonly ActorResultPublicationHandoff Handoff = handoff;
        internal readonly Task OriginalSettlement = originalSettlement;
        internal readonly TaskCompletionSource<Task> Start =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task? OriginalOperation;
        internal Task? Runner;
        internal StatusActorSubmission? Admission;
        internal Task<StatusActorTurnOutcome>? PublicationOperation;
        internal StatusActorTurnOutcome? Outcome;
        internal Exception? OriginalOperationFailure;
        internal Exception? OriginalSettlementFailure;
        internal Exception? PublicationFailure;
        internal bool OwnerChanged;
        internal bool ClosedBeforePublication;
        internal bool NotificationReturned;
        internal bool AutomaticCheckpoint;
        internal JournalTaskSaveRevalidation? LinkedSaveRevalidation;
        internal StatusActorSubmission? AvailabilityAdmission;
        internal Task<StatusActorTurnOutcome>? AvailabilityPublication;
        internal StatusActorTurnOutcome? AvailabilityOutcome;
        internal Exception? AvailabilityFailure;
    }

    private bool HasUnresolvedLocalTaskCompletionPublication()
    {
        var completion = Volatile.Read(ref localTaskUnfinishedCompletionPublication);
        if (completion is null) return false;
        if (HasLocalTaskCompletionPublicationDebt()) return true;
        // Read the genuine actor receipt after its callback has returned. The
        // runner's continuation may still be pending; close still owns it.
        // Inside callback reentry this actual receipt cannot yet be settled.
        if (completion.PublicationOperation is { IsCompletedSuccessfully: true } publication)
            return publication.Result != StatusActorTurnOutcome.Completed ||
                !(completion.NotificationReturned || completion.OwnerChanged);
        if (completion.Runner is not { IsCompletedSuccessfully: true }) return true;
        return !(completion.ClosedBeforePublication || completion.OwnerChanged);
    }

    private bool HasLocalTaskCompletionPublicationDebt()
    {
        var completion = Volatile.Read(ref localTaskUnfinishedCompletionPublication);
        if (completion is null) return false;
        // This debt predicate records actual fault, refusal or held receipt
        // outcomes. Manual action availability separately holds pending delivery
        // until the genuine primary receipt settles, then re-notifies.
        return completion.OriginalSettlementFailure is not null ||
            completion.PublicationFailure is not null ||
            completion.Runner is { IsFaulted: true } ||
            completion.Admission is { Admission: not StatusActorAdmission.Accepted } ||
            completion.PublicationOperation is { IsFaulted: true } ||
            completion.PublicationOperation is { IsCanceled: true } ||
            completion.PublicationOperation is { IsCompletedSuccessfully: true } publication &&
                publication.Result != StatusActorTurnOutcome.Completed;
    }

    // UI capability only. The original command still performs its real actor,
    // currentness, recovery-admission, handoff and effect checks at entry.
    private bool IsLocalTaskEditorActionAvailable(bool recoveryOnly = false)
    {
        if (HasLocalTaskCompletionPublicationDebt() ||
            (!recoveryOnly && HasUnresolvedLocalTaskUnfinishedSave())) return false;
        // A manual command joins the genuine automatic coalescer before core
        // admission. Do not change that automatic-only takeover path.
        return Volatile.Read(ref localTaskUnfinishedCompletionPublication) is not { AutomaticCheckpoint: false } ||
            !HasUnresolvedLocalTaskCompletionPublication();
    }

    private async Task NotifyLocalTaskEditorAvailabilityAsync(
        LocalTaskUnfinishedCompletionPublication completion)
    {
        if (completion.AutomaticCheckpoint || completion.Outcome != StatusActorTurnOutcome.Completed) return;
        try
        {
            var admission = completion.Handoff.TrySubmit(() =>
            {
                using var invocation = new BackgroundOwnedInvocationScope(this);
                // Re-read current availability without projecting an older
                // action into a newer editor or queuing/replaying Save.
                bool Current() => ReferenceEquals(localTaskUnfinishedCompletionPublication, completion) &&
                    CanAdmitTaskSourceCaptureActor && (IsTasksInspector || IsCalendarWorkspaceVisible) &&
                    !localTaskSourceCaptureClosed &&
                    ReferenceEquals(statusPresentationActor, completion.Owner.Actor) &&
                    ReferenceEquals(localTaskStore, completion.Owner.Store) &&
                    ReferenceEquals(localStore, completion.Owner.Profile) &&
                    !HasUnresolvedLocalTaskCompletionPublication();
                if (!Current()) return;
                OnPropertyChanged(nameof(CanSaveLocalTask));
                if (Current()) NotifyTaskWorkspaceAvailability(Current);
            });
            completion.AvailabilityAdmission = admission;
            completion.AvailabilityPublication = admission.Receipt?.Settlement;
            if (admission.Admission == StatusActorAdmission.Accepted && admission.Receipt is not null)
                completion.AvailabilityOutcome = await admission.Receipt.Settlement.ConfigureAwait(false);
        }
        catch (Exception error)
        {
            // This distinct, retained availability notice does not replace the
            // original final receipt or reclassify its successful return.
            completion.AvailabilityFailure = error;
        }
    }

    private async Task RunLocalTaskCompletionPublicationAsync(
        LocalTaskUnfinishedCompletionPublication completion)
    {
        var original = await completion.Start.Task.ConfigureAwait(false);
        try { await original.ConfigureAwait(false); }
        catch (Exception error)
        {
            // Observe the genuine enclosing action, preserving its actual
            // exception independently of this later publication's failure.
            completion.OriginalOperationFailure = error;
        }
        try { await completion.OriginalSettlement.ConfigureAwait(false); }
        catch (Exception error)
        {
            completion.OriginalSettlementFailure = error;
            throw;
        }
        if (Volatile.Read(ref localTaskSourceCaptureClosed))
        {
            completion.ClosedBeforePublication = true;
            return;
        }
        try
        {
            // TrySubmit may execute an actor-inline callback before returning
            // its receipt. The runner/close join already exists; the genuine
            // receipt is retained only when the original API actually returns it.
            if (!completion.AutomaticCheckpoint)
                await RetireTaskCheckpointAfterOriginalSettlementAsync(completion).ConfigureAwait(false);
            // The original action and settlement, including its checkpoint
            // retirement attempt, precede this local-query followup. Admission
            // stays held until the original final notice below actually returns.
            if (!completion.AutomaticCheckpoint && completion.OriginalOperationFailure is null &&
                completion.LinkedSaveRevalidation is { } linkedSave)
                await RevalidateJournalTaskAfterSaveAsync(linkedSave).ConfigureAwait(false);
            var admission = completion.Handoff.TrySubmit(() =>
            {
                RetainJournalTaskSaveRevalidationFailure(completion.LinkedSaveRevalidation);
                if (!ReferenceEquals(localTaskUnfinishedCompletionPublication, completion) ||
                    !OwnsLocalTaskUnfinishedContext(completion.Owner))
                {
                    completion.OwnerChanged = true;
                    return;
                }
                // A manual action stays unavailable until this original
                // receipt settles. The same Runner then re-notifies current
                // capabilities without re-entering or replaying Save.
                OnPropertyChanged(nameof(CanSaveLocalTask));
                bool Current() => ReferenceEquals(localTaskUnfinishedCompletionPublication, completion) &&
                    OwnsLocalTaskUnfinishedContext(completion.Owner);
                if (!Current()) { completion.OwnerChanged = true; return; }
                NotifyTaskRecoveryAvailability(Current);
                if (!Current()) { completion.OwnerChanged = true; return; }
                PublishJournalTaskSaveRevalidation(completion.LinkedSaveRevalidation);
                completion.NotificationReturned = true;
            });
            completion.Admission = admission;
            completion.PublicationOperation = admission.Receipt?.Settlement;
            if (admission.Admission != StatusActorAdmission.Accepted || admission.Receipt is null)
                return;
            completion.Outcome = await admission.Receipt.Settlement.ConfigureAwait(false);
        }
        catch (Exception error)
        {
            completion.PublicationFailure = error;
            throw;
        }
        // The original receipt is settled now, so manual action availability
        // can truthfully release while this same Runner owns its neutral notice.
        if (!completion.AutomaticCheckpoint)
            await NotifyLocalTaskEditorAvailabilityAsync(completion).ConfigureAwait(false);
    }
}
