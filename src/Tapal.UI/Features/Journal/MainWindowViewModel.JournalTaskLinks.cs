// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using CommunityToolkit.Mvvm.Input;
using Tapal.App.Services;
using Tapal.Core.Contracts;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    public bool CanFindTaskJournalNotes => CanOpenJournalWorkspace && JournalStore is not null &&
        localTaskStore is ILocalTaskReferenceStore && !journal.IsBusy && !journal.EditorOpen &&
        !journalDirty && !journalWriteUncertain && !journalOriginalNeedsReview &&
        CaptureLocalTaskMutationWitness() is { } witness &&
        LocalTaskReferenceIdentity.TryCapture(witness.Expected) is not null;

    [RelayCommand(CanExecute = nameof(CanFindTaskJournalNotes))]
    private Task FindTaskJournalNotesAsync() => StartJournalActionOwned(async () =>
    {
        if (!CanFindTaskJournalNotes || JournalStore is not { } store ||
            localTaskStore is not ILocalTaskReferenceStore tasks ||
            CaptureLocalTaskMutationWitness() is not { } borrowed ||
            LocalTaskReferenceIdentity.TryCapture(borrowed.Expected) is not { } reference) return;
        var actor = statusPresentationActor; var account = selectedAccount;
        var accountIntent = selectedAccountSelectionIntentRevision;
        var previousChoice = journalLinkedSourceQuery;
        var queryIntent = journalQueryInputRevision; var nextQueryIntent = checked(queryIntent + 1);
        var choice = new JournalLinkedSourceQuery(new JournalTaskReference(reference), borrowed.Expected.Title);
        var route = journalRouteRevision; var nextRoute = checked(route+1);
        var edit = journalEditorRevision; var note = journalSelectedOriginal;
        var creation = journalCreationOperation;
        var operation = checked(journalOperationRevision+1); var readOperation = checked(operation+1);
        var oldSearch = journalSearch; var oldFrom = journalFrom; var oldThrough = journalThrough;
        var originalFeedback = localTaskFeedbackAssignmentRevision;
        var mutation = localTaskMutationAdmissionRevision;
        var sourceReturn = Interlocked.Read(ref localTaskSourceReturnRevision);
        var nextNavigationIntent = checked(borrowed.NavigationIntent+1);
        var nextCompanionIntent = checked(borrowed.CompanionIntent+1);
        var target = NavigationItems.First(item => item.Section == ShellSection.Journal);
        var sameRoute = ReferenceEquals(borrowed.Navigation,target);
        var expectedJournalEpoch = journalReadProfileEpoch ?? journalDraftProfileEpoch;
        var clearingPane = false; var marked = false; var projected = false; var reading = false;
        bool Current()
        {
            if (!IsJournalActor || !ReferenceEquals(statusPresentationActor,actor) ||
                !ReferenceEquals(JournalStore,store) || !ReferenceEquals(localTaskStore,tasks) ||
                !ReferenceEquals(selectedAccount,account) || selectedAccountSelectionIntentRevision != accountIntent ||
                localTaskSourceCaptureClosed || localTaskSaveInFlight || localTaskMutationInFlight ||
                localTaskSourceReturnInFlight || localTaskEditorViewNeedsReview || localTaskFeedbackNotificationDebt ||
                taskListViewNeedsReview || taskListQueryNeedsRefresh || localTaskEditorProjectionOwner != 0 ||
                filesSurfaceAdmissionFaulted || IsLocalTaskEditorDirty() ||
                !ReferenceEquals(selectedLocalTask,borrowed.View) || !ReferenceEquals(borrowed.View.Item,borrowed.Expected) ||
                !LocalTasks.Contains(borrowed.View) || localTaskEditorIntentRevision != borrowed.EditorIntent ||
                localTaskEditorEpoch != borrowed.EditorEpoch || localTaskSaveAdmissionRevision != borrowed.SaveAdmission ||
                localTaskMutationAdmissionRevision != mutation || sourceReturn != Interlocked.Read(ref localTaskSourceReturnRevision) ||
                borrowed.ListMutation != Interlocked.Read(ref localTaskListMutationRevision) ||
                borrowed.QueryRevision != taskListQueryRevision || borrowed.ReadRevision != Volatile.Read(ref taskListReadRevision) ||
                journalDirty || journal.EditorOpen || journalWriteUncertain || journalOriginalNeedsReview ||
                journalEditorRevision != edit || !ReferenceEquals(journalSelectedOriginal,note) || journalCreationOperation != creation ||
                !ReferenceEquals(journalLinkedSourceQuery,projected ? choice : previousChoice) ||
                journalQueryInputRevision != (projected ? nextQueryIntent : queryIntent) ||
                journalSearch != (projected ? "" : oldSearch) || journalFrom != (projected ? "" : oldFrom) ||
                journalThrough != (projected ? "" : oldThrough) ||
                (reading ? journalOperationRevision != operation && journalOperationRevision != readOperation :
                    journalOperationRevision != operation)) return false;
            var nav = filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedNavigationItem];
            var pane = filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedCompanionItem];
            var originalPane = ReferenceEquals(selectedCompanionItem,borrowed.Companion) &&
                (pane == borrowed.CompanionIntent || clearingPane && pane == nextCompanionIntent);
            var clearedPane = clearingPane && selectedCompanionItem is null && pane == nextCompanionIntent;
            if (ReferenceEquals(selectedNavigationItem,borrowed.Navigation) && journalRouteRevision == route)
                return (nav == borrowed.NavigationIntent || marked && nav == nextNavigationIntent) &&
                    (marked ? clearedPane : originalPane || clearedPane);
            // Only the marked original Journal handoff may retire the Tasks surface.
            return marked && clearedPane && nav == nextNavigationIntent &&
                ReferenceEquals(selectedNavigationItem,target) && IsJournalWorkspaceVisible && journalRouteRevision == nextRoute;
        }
        void MarkCompanionClear() { if (!clearingPane && Current()) clearingPane = true; }
        void MarkHandoff()
        {
            if (!marked && Current() && selectedCompanionItem is null &&
                filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedCompanionItem] == nextCompanionIntent) marked = true;
        }
        journalOperationRevision = operation;
        journal = journal with { IsBusy = true };
        Exception? first = null;
        try
        {
            NotifyJournal();
            if (!Current()) return;
            // Read only: never adopt a legacy Task identity or mutate a saved link.
            var observed = await tasks.ObserveReferenceAsync(reference,CancellationToken.None);
            if (!Current()) return;
            if (!LocalTaskReferenceIdentity.Matches(reference,observed))
            {
                if (localTaskFeedbackAssignmentRevision == originalFeedback)
                {
                    var feedbackWrite = checked(originalFeedback+1);
                    _ = SetLocalTaskFeedback(JournalText("task-notes-unavailable"),
                        () => Current() && (localTaskFeedbackAssignmentRevision == originalFeedback || localTaskFeedbackAssignmentRevision == feedbackWrite));
                }
                return;
            }
            OpenJournalWorkspaceOwned(Current,MarkHandoff,MarkCompanionClear);
            if (!(marked || sameRoute) || !Current() || !IsJournalWorkspaceVisible ||
                selectedCompanionItem is not null || filesSurfaceTransitionDepth != 0) return;
            SetJournalLinkedSourceQuery(choice); projected = true;
            journalSearch = journalFrom = journalThrough = "";
            NotifyJournal(nameof(JournalSearch),nameof(JournalFrom),nameof(JournalThrough),nameof(JournalLinkTarget));
            if (!Current()) return;
            journal = journal with { IsBusy = false };
            reading = true;
            await RunJournalReadAsync(0,false,reloadSelected: false,
                appliedQuery: new JournalQuery { LinkedTask = reference },applyIf: Current,
                expectedDatabaseEpoch: expectedJournalEpoch);
        }
        catch (Exception error) { first = error; }
        finally
        {
            first = FinishJournalLinkedSourceRead(reading, operation, route, Current, first);
            if (first is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
        }
    });

    public bool CanChooseJournalTask => CanLinkJournalDate && CanAdmitTaskSourceCaptureActor &&
        !localTaskSourceCaptureClosed && !IsLocalTaskEditorDirty() &&
        !localTaskSaveInFlight && !localTaskMutationInFlight && !localTaskSourceReturnInFlight;
    public bool CanLinkJournalTask => CanLinkJournalDate && localTaskStore is ILocalTaskReferenceStore &&
        CaptureLocalTaskMutationWitness() is { } task &&
        (LocalTaskReferenceIdentity.TryCapture(task.Expected) is not null || IsLocalTaskEditorActionAvailable());

    [RelayCommand(CanExecute = nameof(CanChooseJournalTask))]
    private void ChooseJournalTask()
    {
        if (!CanChooseJournalTask) return;
        var route = journalRouteRevision; var edit = journalEditorRevision;
        var original = journalSelectedOriginal; var navigation = selectedNavigationItem; var companion = selectedCompanionItem;
        var navigationIntent = filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedNavigationItem];
        var companionIntent = filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedCompanionItem];
        bool Current() => CanChooseJournalTask && journalRouteRevision == route && journalEditorRevision == edit &&
            ReferenceEquals(journalSelectedOriginal,original) && ReferenceEquals(selectedNavigationItem,navigation) &&
            ReferenceEquals(selectedCompanionItem,companion) &&
            filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedNavigationItem] == navigationIntent &&
            filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedCompanionItem] == companionIntent;
        OpenCompanion(CompanionRailKind.Tasks, Current);
    }

    [RelayCommand(CanExecute = nameof(CanLinkJournalTask))]
    private Task LinkJournalTaskAsync() => StartJournalActionOwned(async () =>
    {
        if (!CanLinkJournalTask || localTaskStore is not ILocalTaskReferenceStore tasks ||
            CaptureLocalTaskMutationWitness() is not { } borrowed || journalSelectedOriginal is not { } note ||
            JournalStore is not { } journalStore) return;
        var route = journalRouteRevision; var edit = journalEditorRevision;
        var operation = journalOperationRevision; var actor = statusPresentationActor;
        bool NoteCurrent() => IsJournalActor && ReferenceEquals(statusPresentationActor,actor) &&
            ReferenceEquals(JournalStore,journalStore) && IsJournalWorkspaceVisible &&
            journalRouteRevision == route && journalEditorRevision == edit && journalOperationRevision == operation &&
            ReferenceEquals(journalSelectedOriginal,note) && !journalDirty && !journalNotificationDebt && !journalWriteUncertain &&
            journalReadProfileEpoch == note.Version.DatabaseEpoch && journalDraftProfileEpoch == note.Version.DatabaseEpoch;
        var claim = LocalTaskReferenceIdentity.TryCapture(borrowed.Expected);
        if (claim is null)
        {
            LocalTaskReference? acknowledgedClaim = null;
            LocalTaskItemViewModel? publishedView = null;
            Tapal.Core.Domain.LocalTaskItem? publishedItem = null;
            long publishedIntent = 0, publishedEpoch = 0, publishedList = 0, publishedRead = 0, publishedSave = 0;
            // This explicitly adopts the complete original current row under the
            // existing Task mutation owner. It never adopts a saved Journal claim.
            await StartLocalTaskEditorOperation(async admission =>
            {
                var admitted = borrowed with { SaveAdmission = admission };
                bool Current() => NoteCurrent() && OwnsLocalTaskMutationWitness(admitted);
                if (!Current()) return;
                var acknowledged = await tasks.TryAdoptReferenceIfCurrentAsync(borrowed.Expected,CancellationToken.None);
                // Preserve the real acknowledged identity before any view callbacks.
                acknowledgedClaim = acknowledged is null ? null : LocalTaskReferenceIdentity.TryCapture(acknowledged);
                if (acknowledgedClaim is null || !Current()) return;
                _ = HoldTaskListForMutationReview();
                var readAdmitted = false;
                bool OwnsRead()
                {
                    if (!NoteCurrent() || !IsCurrentLocalTaskEditorActor || admission != localTaskSaveAdmissionRevision ||
                        localTaskSourceCaptureClosed || taskListQueryRevision != borrowed.QueryRevision ||
                        !ReferenceEquals(selectedNavigationItem,borrowed.Navigation) ||
                        !ReferenceEquals(selectedCompanionItem,borrowed.Companion) ||
                        filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedNavigationItem] != borrowed.NavigationIntent ||
                        filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedCompanionItem] != borrowed.CompanionIntent) return false;
                    if (!readAdmitted)
                    {
                        if (!ReferenceEquals(selectedLocalTask,borrowed.View) || !ReferenceEquals(borrowed.View.Item,borrowed.Expected) ||
                            localTaskEditorIntentRevision != borrowed.EditorIntent || localTaskEditorEpoch != borrowed.EditorEpoch ||
                            Interlocked.Read(ref localTaskListMutationRevision) != borrowed.ListMutation) return false;
                        readAdmitted = true;
                    }
                    return true; // The original Task list owner guards its own subsequent projection.
                }
                if (await ReloadLocalTasksAsync(CancellationToken.None,OwnsRead) && OwnsRead() &&
                    selectedLocalTask is { } view && LocalTaskReferenceIdentity.Matches(acknowledgedClaim,view.Item))
                {
                    publishedView = view; publishedItem = view.Item;
                    publishedIntent = localTaskEditorIntentRevision; publishedEpoch = localTaskEditorEpoch;
                    publishedList = Interlocked.Read(ref localTaskListMutationRevision);
                    publishedRead = Volatile.Read(ref taskListReadRevision); publishedSave = admission;
                }
            });
            if (!NoteCurrent() || acknowledgedClaim is null ||
                publishedView is null || !ReferenceEquals(selectedLocalTask,publishedView) ||
                !ReferenceEquals(publishedView.Item,publishedItem) || localTaskEditorIntentRevision != publishedIntent ||
                localTaskEditorEpoch != publishedEpoch || publishedList != Interlocked.Read(ref localTaskListMutationRevision) ||
                publishedRead != Volatile.Read(ref taskListReadRevision) || publishedSave != localTaskSaveAdmissionRevision ||
                CaptureLocalTaskMutationWitness() is not { } current ||
                !LocalTaskReferenceIdentity.Matches(acknowledgedClaim,current.Expected))
            {
                if (NoteCurrent())
                {
                    journal = journal with { Status = JournalText("task-review") };
                    NotifyJournal();
                }
                return;
            }
            borrowed = current; claim = acknowledgedClaim;
        }
        if (!NoteCurrent() || !OwnsLocalTaskMutationWitness(borrowed)) return;
        var before = await tasks.ObserveReferenceAsync(claim,CancellationToken.None);
        if (!NoteCurrent() || !OwnsLocalTaskMutationWitness(borrowed)) return;
        if (!LocalTaskReferenceIdentity.Matches(claim,before))
        {
            journal = journal with { Status = JournalText("source-unavailable") }; NotifyJournal(); return;
        }
        var target = new JournalTaskReference(claim);
        JournalMutationResult? acknowledgedLink = null;
        var taskAvailableAfter = false;
        await RunJournalMutationAsync(async store =>
        {
            if (!IsJournalActor || !ReferenceEquals(statusPresentationActor,actor) ||
                !ReferenceEquals(store,journalStore) || !ReferenceEquals(journalSelectedOriginal,note) ||
                route != journalRouteRevision || edit != journalEditorRevision ||
                journalOperationRevision != checked(operation+1) || !OwnsLocalTaskMutationWitness(borrowed))
                return new JournalMutationResult(JournalMutationDisposition.SourceUnavailable,null);
            var result = await store.LinkJournalTaskReferenceAsync(note.Version,target,CancellationToken.None);
            acknowledgedLink = result;
            journalAcknowledgedResult = result; journalAcknowledgedEditorRevision = edit;
            // The two original stores have separate transactions. Keep a saved
            // relationship even when the subsequent Task observation is unavailable.
            if (result.Disposition == JournalMutationDisposition.Acknowledged)
            {
                var after = await tasks.ObserveReferenceAsync(claim,CancellationToken.None);
                taskAvailableAfter = LocalTaskReferenceIdentity.Matches(claim,after);
            }
            return result;
        },CanLinkJournalTask);
        if (!taskAvailableAfter && acknowledgedLink is { Disposition: JournalMutationDisposition.Acknowledged, Entry: { } saved } &&
            IsJournalActor && IsJournalWorkspaceVisible && route == journalRouteRevision &&
            journalSelectedOriginal?.Version == saved.Version)
        {
            journal = journal with { Status = JournalText("task-link-saved-unavailable") }; NotifyJournal();
        }
    });

    private async Task ReturnToJournalTaskAsync(JournalTaskReference source, Func<bool> originOwns, Func<bool> claimsCurrent)
    {
        if (!originOwns() || localTaskStore is not ILocalTaskReferenceStore tasks ||
            !CanAdmitTaskSourceCaptureActor || IsLocalTaskEditorDirty() || localTaskSaveInFlight ||
            localTaskMutationInFlight || localTaskSourceReturnInFlight || localTaskSourceCaptureClosed ||
            localTaskEditorViewNeedsReview || localTaskFeedbackNotificationDebt ||
            filesSurfaceTransitionDepth != 0 || filesSurfaceAdmissionFaulted) return;
        var reference = LocalTaskReferenceIdentity.Capture(source.Source);
        var actor = statusPresentationActor; var navigation = selectedNavigationItem; var companion = selectedCompanionItem;
        var navigationIntent = filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedNavigationItem];
        var companionIntent = filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedCompanionItem];
        var expectedCompanionIntent = checked(companionIntent+1);
        var target = CompanionRailItems.First(item => item.Kind == CompanionRailKind.Tasks);
        var originalSelection = selectedLocalTask; var originalItem = selectedLocalTask?.Item;
        var originalEditorIntent = localTaskEditorIntentRevision; var originalEditorEpoch = localTaskEditorEpoch;
        var originalList = Interlocked.Read(ref localTaskListMutationRevision);
        var originalRead = Volatile.Read(ref taskListReadRevision); var originalQuery = taskListQueryRevision;
        var originalSave = localTaskSaveAdmissionRevision; var originalMutation = localTaskMutationAdmissionRevision;
        var originalReturn = Interlocked.Read(ref localTaskSourceReturnRevision);
        var previousCompanionReadAuthority = companionTaskListReadAuthority;
        var marked = false;
        bool RouteCurrent() => IsJournalActor && claimsCurrent() && ReferenceEquals(statusPresentationActor,actor) &&
            ReferenceEquals(localTaskStore,tasks) && ReferenceEquals(selectedNavigationItem,navigation) &&
            filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedNavigationItem] == navigationIntent &&
            !localTaskSourceCaptureClosed && !filesSurfaceAdmissionFaulted &&
            !IsLocalTaskEditorDirty() && !localTaskEditorViewNeedsReview && !localTaskFeedbackNotificationDebt &&
            !localTaskSaveInFlight && !localTaskMutationInFlight && !localTaskSourceReturnInFlight &&
            originalSave == localTaskSaveAdmissionRevision && originalMutation == localTaskMutationAdmissionRevision &&
            originalReturn == Interlocked.Read(ref localTaskSourceReturnRevision) &&
            (ReferenceEquals(selectedCompanionItem,companion) &&
                filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedCompanionItem] == companionIntent ||
             marked && ReferenceEquals(selectedCompanionItem,target) &&
                filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedCompanionItem] == expectedCompanionIntent);
        bool OriginalTaskContext() => RouteCurrent() && ReferenceEquals(originalSelection,selectedLocalTask) &&
            ReferenceEquals(originalItem,selectedLocalTask?.Item) && localTaskEditorIntentRevision == originalEditorIntent &&
            localTaskEditorEpoch == originalEditorEpoch && originalList == Interlocked.Read(ref localTaskListMutationRevision) &&
            originalRead == Volatile.Read(ref taskListReadRevision) && originalQuery == taskListQueryRevision;
        void Hold()
        {
            if (RouteCurrent())
            { journal = journal with { Status = JournalText("task-return-held") }; NotifyJournal(); }
        }
        void Mark()
        {
            if (OriginalTaskContext() && ReferenceEquals(selectedCompanionItem,companion) &&
                filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedCompanionItem] == companionIntent) marked = true;
        }
        var initial = await tasks.ObserveReferenceAsync(reference,CancellationToken.None);
        if (!originOwns() || !OriginalTaskContext()) return;
        if (!LocalTaskReferenceIdentity.Matches(reference,initial))
        { journal = journal with { Status = JournalText("source-unavailable") }; NotifyJournal(); return; }
        OpenCompanion(CompanionRailKind.Tasks,OriginalTaskContext,Mark);
        if (!marked || !RouteCurrent() || !IsTasksInspector || filesSurfaceTransitionDepth != 0) return;
        var actualCompanionLoad = companionLoadTask;
        var issuedAuthority = companionTaskListReadAuthority;
        if (!ReferenceEquals(issuedAuthority,previousCompanionReadAuthority))
        {
            // Wait the actual original caller Task, including original read finally.
            // Neither an equivalent predicate nor another newer successful read may substitute.
            await actualCompanionLoad;
            if (!RouteCurrent() || !ReferenceEquals(actualCompanionLoad,companionLoadTask) ||
                !actualCompanionLoad.IsCompletedSuccessfully || issuedAuthority is null ||
                taskListLastPublication is not { } completed ||
                !ReferenceEquals(completed.Request.ExternalOwner,issuedAuthority) ||
                completed.Request.ReadRevision != checked(originalRead+1) ||
                completed.Request.QueryRevision != originalQuery ||
                completed.Request.ListMutationRevision != originalList ||
                completed.Request.EditorIntent != originalEditorIntent || completed.Request.EditorEpoch != originalEditorEpoch ||
                !ReferenceEquals(completed.Request.Selection,originalSelection) ||
                !ReferenceEquals(completed.Request.Selection?.Item,originalItem) || !OwnsTaskListPublication(completed))
            { Hold(); return; }
        }
        else if (!OriginalTaskContext()) { Hold(); return; }
        // The original companion producer has settled. Enter the one
        // temporary exact-query scope; only its real page can select a task.
        if (!RouteCurrent()) return;
        if (!await EnterJournalTaskWorkspaceAsync(reference,RouteCurrent)) Hold();
    }
}
