using CommunityToolkit.Mvvm.Input;
using Avalonia.Threading;
using Innvt.Framework.Core.Localization;
using Innvt.Framework.Modules.Calendar;
using Innvt.Framework.Avalonia.Controls;
using Tapal.Core.Calendar;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.App.Localization;
using Tapal.App.Services;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private sealed record JournalTaskWorkspaceContext(LocalTaskReference Reference,
        object Store, Func<bool> PriorFiltersCurrent);
    private JournalTaskWorkspaceContext? journalTaskWorkspace;
    public bool HasJournalTaskWorkspace => journalTaskWorkspace is not null;
    public string LocalTaskWorkspaceScopeTitle => HasJournalTaskWorkspace
        ? ShellLocalization["tasks.linked.scope-title"].Text : TasksCompanionTitle;
    public string LocalTaskWorkspaceSummary => !HasJournalTaskWorkspace ? TasksCompanionSummary :
        taskListViewNeedsReview || taskListQueryNeedsRefresh
            ? ShellLocalization["tasks.linked.pending"].Text :
        IsTasksLoadingState || IsTasksErrorState ? TasksLoading.Detail :
        ShellLocalization[localTaskTotal == 1 ? "tasks.linked.available" : "tasks.linked.empty-help"].Text;
    public bool CanReturnFromJournalTaskWorkspace => HasJournalTaskWorkspace &&
        CanAdmitTaskSourceCaptureActor && IsTasksInspector &&
        !localTaskSourceCaptureClosed && !filesSurfaceAdmissionFaulted && filesSurfaceTransitionDepth == 0 &&
        !localTaskSaveInFlight && !localTaskMutationInFlight && !localTaskSourceReturnInFlight &&
        !IsLocalTaskEditorDirty() && !localTaskEditorViewNeedsReview && !localTaskFeedbackNotificationDebt &&
        (selectedLocalTask is null || LocalTaskReferenceIdentity.TryCapture(selectedLocalTask.Item) is not null);

    private async Task<bool> EnterJournalTaskWorkspaceAsync(LocalTaskReference reference, Func<bool> originalCurrent)
    {
        if (!originalCurrent() || !CanAdmitTaskSourceCaptureActor || !IsTasksInspector ||
            IsLocalTaskEditorDirty() || localTaskSaveInFlight || localTaskMutationInFlight ||
            localTaskSourceReturnInFlight || localTaskEditorViewNeedsReview || localTaskFeedbackNotificationDebt ||
            journalDirty || journalWriteUncertain || journalOriginalNeedsReview) return false;
        var originalSelection = selectedLocalTask; var originalItem = selectedLocalTask?.Item;
        var editor = localTaskEditorIntentRevision; var editorEpoch = localTaskEditorEpoch;
        var read = Volatile.Read(ref taskListReadRevision);
        var rows = Interlocked.Read(ref localTaskListMutationRevision);
        var exact = LocalTaskReferenceIdentity.Capture(reference);
        var search = localTaskSearchText; var closed = includeClosedLocalTasks;
        var view = selectedLocalTaskView; var priority = localTaskPriorityFilter;
        var list = localTaskListFilter; var day = localTaskCalendarDay;
        var searchInput = taskListSearchAssignmentRevision; var closedInput = taskListClosedAssignmentRevision;
        var viewInput = taskListViewAssignmentRevision; var priorityInput = taskListPriorityAssignmentRevision;
        var listInput = taskListNamedAssignmentRevision; var dayInput = taskListCalendarDayAssignmentRevision;
        bool PriorFiltersCurrent() => localTaskSearchText == search && includeClosedLocalTasks == closed &&
            selectedLocalTaskView == view && localTaskPriorityFilter == priority && Equals(localTaskListFilter,list) &&
            ReferenceEquals(localTaskCalendarDay,day) && searchInput == taskListSearchAssignmentRevision &&
            closedInput == taskListClosedAssignmentRevision && viewInput == taskListViewAssignmentRevision &&
            priorityInput == taskListPriorityAssignmentRevision && listInput == taskListNamedAssignmentRevision &&
            dayInput == taskListCalendarDayAssignmentRevision;
        var context = new JournalTaskWorkspaceContext(exact,localTaskStore,PriorFiltersCurrent);
        // Same original query intent revokes old reads before any notification.
        var revision = AdvanceTaskListQueryIntent();
        journalTaskWorkspace = context;
        taskListViewNeedsReview = true; taskListQueryNeedsRefresh = true;
        companionLoadedAtUtc.Remove(CompanionRailKind.Tasks);
        bool Current() => originalCurrent() && CanAdmitTaskSourceCaptureActor &&
            ReferenceEquals(journalTaskWorkspace,context) && ReferenceEquals(localTaskStore,context.Store) &&
            revision == taskListQueryRevision && context.PriorFiltersCurrent();
        bool BeforeReadAdmission() => Current() &&
            ReferenceEquals(selectedLocalTask,originalSelection) &&
            ReferenceEquals(selectedLocalTask?.Item,originalItem) &&
            localTaskEditorIntentRevision == editor && localTaskEditorEpoch == editorEpoch &&
            Volatile.Read(ref taskListReadRevision) == read &&
            Interlocked.Read(ref localTaskListMutationRevision) == rows;
        NotifyTasksCompanionChanged(BeforeReadAdmission);
        if (!BeforeReadAdmission()) return false;
        return await StartOwnedLocalTaskListReadAsync(true,CancellationToken.None,Current,
            beforeReadAdmission: BeforeReadAdmission);
    }

    [RelayCommand(CanExecute = nameof(CanReturnFromJournalTaskWorkspace))]
    private Task ReturnFromJournalTaskWorkspaceAsync() => StartJournalActionOwned(async () =>
    {
        if (!CanReturnFromJournalTaskWorkspace || journalTaskWorkspace is not { } context) return;
        var actor = statusPresentationActor; var store = localTaskStore;
        var navigation = selectedNavigationItem; var companion = selectedCompanionItem;
        var navigationIntent = filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedNavigationItem];
        var companionIntent = filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedCompanionItem];
        var journalEdit = journalEditorRevision; var journalOperation = journalOperationRevision;
        var originalSelection = selectedLocalTask; var originalItem = selectedLocalTask?.Item;
        var read = Volatile.Read(ref taskListReadRevision);
        var rows = Interlocked.Read(ref localTaskListMutationRevision);
        var originalQuery = taskListQueryRevision;
        var save = localTaskSaveAdmissionRevision; var mutation = localTaskMutationAdmissionRevision;
        var returning = Interlocked.Read(ref localTaskSourceReturnRevision);
        var editor = localTaskEditorIntentRevision; var editorEpoch = localTaskEditorEpoch;
        if (journalDirty || journalWriteUncertain || journalOriginalNeedsReview)
        {
            bool EntryCurrent() => CanAdmitTaskSourceCaptureActor &&
                ReferenceEquals(journalTaskWorkspace,context) && ReferenceEquals(statusPresentationActor,actor) &&
                ReferenceEquals(localTaskStore,store) && ReferenceEquals(selectedNavigationItem,navigation) &&
                ReferenceEquals(selectedCompanionItem,companion) &&
                navigationIntent == filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedNavigationItem] &&
                companionIntent == filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedCompanionItem] &&
                save == localTaskSaveAdmissionRevision && mutation == localTaskMutationAdmissionRevision &&
                returning == Interlocked.Read(ref localTaskSourceReturnRevision) &&
                originalQuery == taskListQueryRevision && localTaskEditorIntentRevision == editor &&
                localTaskEditorEpoch == editorEpoch && journalEditorRevision == journalEdit &&
                journalOperationRevision == journalOperation;
            _ = SetLocalTaskFeedback(ShellLocalization["tasks.linked.return-held"].Text,EntryCurrent);
            return;
        }
        // Never restore a stale row. If retained, selection must be a fresh
        // full-reference member of the newly executed ordinary query.
        var selection = selectedLocalTask is { } selected
            ? LocalTaskReferenceIdentity.TryCapture(selected.Item) : null;
        if (selectedLocalTask is not null && selection is null) return;
        var revision = AdvanceTaskListQueryIntent();
        journalTaskWorkspace = null;
        taskListViewNeedsReview = true; taskListQueryNeedsRefresh = true;
        companionLoadedAtUtc.Remove(CompanionRailKind.Tasks);
        bool Current() => CanAdmitTaskSourceCaptureActor && journalTaskWorkspace is null &&
            revision == taskListQueryRevision && ReferenceEquals(statusPresentationActor,actor) &&
            ReferenceEquals(localTaskStore,store) && ReferenceEquals(selectedNavigationItem,navigation) &&
            ReferenceEquals(selectedCompanionItem,companion) &&
            navigationIntent == filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedNavigationItem] &&
            companionIntent == filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedCompanionItem] &&
            save == localTaskSaveAdmissionRevision && mutation == localTaskMutationAdmissionRevision &&
            returning == Interlocked.Read(ref localTaskSourceReturnRevision) &&
            !journalDirty && !journalWriteUncertain && !journalOriginalNeedsReview &&
            journalEditorRevision == journalEdit && journalOperationRevision == journalOperation &&
            context.PriorFiltersCurrent();
        bool BeforeReadAdmission() => Current() &&
            ReferenceEquals(selectedLocalTask,originalSelection) &&
            ReferenceEquals(selectedLocalTask?.Item,originalItem) &&
            localTaskEditorIntentRevision == editor && localTaskEditorEpoch == editorEpoch &&
            Volatile.Read(ref taskListReadRevision) == read &&
            Interlocked.Read(ref localTaskListMutationRevision) == rows;
        NotifyTasksCompanionChanged(BeforeReadAdmission);
        if (BeforeReadAdmission()) _ = await StartOwnedLocalTaskListReadAsync(true,CancellationToken.None,
            Current,selection,BeforeReadAdmission);
    });

    // Opt-in to one acknowledged edit of the saved task already named by this
    // temporary workspace. This is a request on the original Save frame, not a
    // new action/store owner or a persisted membership/permission claim.
    private sealed class JournalTaskSaveRevalidation(
        JournalTaskWorkspaceContext context, LocalTaskUnfinishedCompletionPublication completion,
        long queryRevision, long mutationAdmission, long sourceReturn)
    {
        internal readonly JournalTaskWorkspaceContext Context = context;
        internal readonly LocalTaskUnfinishedCompletionPublication Completion = completion;
        internal readonly long QueryRevision = queryRevision;
        internal readonly long MutationAdmission = mutationAdmission;
        internal readonly long SourceReturn = sourceReturn;
        internal LocalTaskUnfinishedOwnerCapture? AcknowledgedEditor;
        internal LocalTaskUnfinishedSaveFacts? AcknowledgedFacts;
        internal LocalTaskItem? AcknowledgedTask;
        internal StatusActorSubmission? Admission;
        internal Task<StatusActorTurnOutcome>? Publication;
        internal StatusActorTurnOutcome? PublicationOutcome;
        internal Task<bool>? Read;
        internal bool ReadReturned;
        internal bool Verified;
        internal Exception? PublicationFailure;
        internal Exception? ReadFailure;
        internal Exception? Failure => PublicationFailure ?? ReadFailure;
        internal TaskListPublicationReceipt? Projection;
        internal LocalTaskUnfinishedOwnerCapture? ProjectedOwner;
    }

    private JournalTaskSaveRevalidation? CaptureJournalTaskSaveRevalidation(
        LocalTaskItem? expected, long saveRevision)
    {
        if (expected is null || journalTaskWorkspace is not { } context ||
            localTaskUnfinishedCompletionPublication is not { AutomaticCheckpoint: false } completion ||
            !ReferenceEquals(completion.Owner.Item, expected) || completion.Owner.SaveAdmission != saveRevision ||
            !ReferenceEquals(context.Store, localTaskStore) || !context.PriorFiltersCurrent() ||
            !LocalTaskReferenceIdentity.Matches(context.Reference, expected) ||
            !OwnsLocalTaskUnfinishedContext(completion.Owner)) return null;
        return new(context, completion, taskListQueryRevision,
            localTaskMutationAdmissionRevision, Interlocked.Read(ref localTaskSourceReturnRevision));
    }

    private bool OwnsJournalTaskSaveRevalidation(JournalTaskSaveRevalidation request) =>
        IsTasksInspector && !filesSurfaceAdmissionFaulted && filesSurfaceTransitionDepth == 0 &&
        ReferenceEquals(journalTaskWorkspace, request.Context) &&
        ReferenceEquals(localTaskUnfinishedCompletionPublication, request.Completion) &&
        OwnsLocalTaskUnfinishedContext(request.Completion.Owner) &&
        ReferenceEquals(localTaskStore, request.Context.Store) && request.Context.PriorFiltersCurrent() &&
        taskListQueryRevision == request.QueryRevision &&
        localTaskMutationAdmissionRevision == request.MutationAdmission &&
        Interlocked.Read(ref localTaskSourceReturnRevision) == request.SourceReturn;

    private void ArmJournalTaskSaveRevalidation(JournalTaskSaveRevalidation? request,
        LocalTaskItem returned, LocalTaskItemViewModel committed, LocalTaskUnfinishedSaveFacts? facts)
    {
        if (request is null || facts is null || !OwnsJournalTaskSaveRevalidation(request) ||
            !ReferenceEquals(localTaskUnfinishedSaveFacts, facts) ||
            facts.Admission != request.Completion.Owner.SaveAdmission ||
            facts.Attempt.Acknowledgement is not { Kind: TaskUnfinishedAcknowledgementKind.OriginalStoreReturnedTask } acknowledged ||
            !ReferenceEquals(acknowledged.Task, returned) ||
            !LocalTaskReferenceIdentity.Matches(request.Context.Reference, returned) ||
            !ReferenceEquals(selectedLocalTask, committed) || !ReferenceEquals(committed.Item, returned) ||
            !LocalTasks.Contains(committed) || IsLocalTaskEditorDirty() ||
            localTaskEditorViewNeedsReview || localTaskFeedbackNotificationDebt) return;
        // Capture the actual known projection before Save's remaining notices.
        // A later accepted edit/selection/read cannot be silently rebaselined.
        request.AcknowledgedEditor = CaptureLocalTaskUnfinishedOwner();
        request.AcknowledgedFacts = facts;
        request.AcknowledgedTask = returned;
        request.Completion.LinkedSaveRevalidation = request;
    }

    private async Task RevalidateJournalTaskAfterSaveAsync(JournalTaskSaveRevalidation request)
    {
        try
        {
            var admission = request.Completion.Handoff.TrySubmit(() =>
            {
                using var invocation = new BackgroundOwnedInvocationScope(this);
                bool Current() => OwnsJournalTaskSaveRevalidation(request);
                bool BeforeReadAdmission() => Current() &&
                    request.AcknowledgedEditor is { } editor && OwnsLocalTaskUnfinishedOwner(editor) &&
                    !localTaskSaveInFlight && !localTaskMutationInFlight && !localTaskSourceReturnInFlight &&
                    !IsLocalTaskEditorDirty() && !localTaskEditorViewNeedsReview &&
                    !localTaskFeedbackNotificationDebt &&
                    LocalTaskReferenceIdentity.Matches(request.Context.Reference, selectedLocalTask?.Item);
                if (!BeforeReadAdmission()) return;
                // This callback is on the original actor; the ordinary reader
                // returns its real Task directly. Retain it before any later
                // transport/notice return, and join it outside the callback.
                request.Read = StartTaskListReadOnActor(true, CancellationToken.None,
                    Current, request.Context.Reference, BeforeReadAdmission, request);
            });
            request.Admission = admission;
            request.Publication = admission.Receipt?.Settlement;
            if (admission.Admission == StatusActorAdmission.Accepted && admission.Receipt is not null)
                request.PublicationOutcome = await admission.Receipt.Settlement.ConfigureAwait(false);
        }
        catch (Exception error)
        {
            request.PublicationFailure = error;
        }
        // A callback can start the genuine read before transport fails to
        // return its receipt. The read's actual Task must still be joined.
        try
        {
            if (request.Read is { } actualRead)
            {
                request.Verified = await actualRead.ConfigureAwait(false);
                request.ReadReturned = true;
            }
        }
        catch (Exception error)
        {
            request.ReadFailure = error;
        }
        // Keep the first raw followup error separately from its other actual
        // outcomes. Still attempt the original final notice: query failure is
        // neither a failed Save nor a failed completion notification.
    }

    private void RetainJournalTaskSaveRevalidationFailure(JournalTaskSaveRevalidation? request)
    {
        if (request is null || request.Failure is not { } failure || request.AcknowledgedFacts is not { } facts ||
            !IsCurrentLocalTaskEditorActor || localTaskSourceCaptureClosed ||
            !ReferenceEquals(localTaskUnfinishedCompletionPublication, request.Completion) ||
            !ReferenceEquals(statusPresentationActor, request.Completion.Owner.Actor) ||
            !ReferenceEquals(localTaskStore, request.Completion.Owner.Store) ||
            !ReferenceEquals(localStore, request.Completion.Owner.Profile) ||
            !ReferenceEquals(localTaskUnfinishedSaveFacts, facts) ||
            facts.Admission != request.Completion.Owner.SaveAdmission ||
            facts.Attempt.Acknowledgement is not { Kind: TaskUnfinishedAcknowledgementKind.OriginalStoreReturnedTask } acknowledged ||
            !ReferenceEquals(acknowledged.Task, request.AcknowledgedTask)) return;
        // Retain only the actual original acknowledged Save's cleanup attention.
        // Newer input keeps its row/editor/query; this writes none of those fields.
        // Existing explicit Check/Keep recovery remains available after a genuine
        // final notice. A later query does not certify this cleanup retired.
        RetainLocalTaskUnfinishedFollowupFailure(facts, failure, LocalTaskSaveAttentionReason.LinkedQuery);
    }

    private void PublishJournalTaskSaveRevalidation(JournalTaskSaveRevalidation? request)
    {
        if (request is null) return;
        try
        {
            using var invocation = new BackgroundOwnedInvocationScope(this);
            if (!request.ReadReturned || !request.Verified ||
                request.PublicationOutcome != StatusActorTurnOutcome.Completed ||
                request.Projection is not { } page || request.ProjectedOwner is not { } owner ||
                !OwnsJournalTaskSaveRevalidation(request) || !OwnsLocalTaskUnfinishedOwner(owner) ||
                !ReferenceEquals(taskListVerifiedQuery, page.Request.Query) ||
                !taskListViewNeedsReview || taskListQueryNeedsRefresh) return;
            // Called only inside the SAME original final completion notification,
            // after the actual read returned through its original retirement. The
            // old editor witness is no longer the read's publication authority.
            taskListViewNeedsReview = false;
            taskListLastPublication = page;
            bool Current() => OwnsJournalTaskSaveRevalidation(request) && OwnsTaskListPublication(page);
            if (Current()) NotifyTasksCompanionChanged(Current);
        }
        catch
        {
            if (request.Projection is { } page && OwnsJournalTaskSaveRevalidation(request) &&
                OwnsTaskListPublication(page)) taskListViewNeedsReview = true;
            throw;
        }
    }

    private string selectedLocalTaskView = "inbox";
    private long taskListViewAssignmentRevision;
    private LocalTaskCalendarDayFilter? localTaskCalendarDay;
    private long taskListCalendarDayAssignmentRevision;
    private sealed class LocalTaskCalendarDayFilter(DateOnly date, TimeZoneInfo context,
        DateTimeOffset startsAt, DateTimeOffset endsAt)
    {
        public DateOnly Date { get; } = date;
        public TimeZoneInfo Context { get; } = context;
        public DateTimeOffset StartsAt { get; } = startsAt;
        public DateTimeOffset EndsAt { get; } = endsAt;
    }
    private LocalTaskQuery? taskListVerifiedQuery;
    private IReadOnlyList<NavigationItem>? localTaskViewNavigation;
    private LocalTaskPriority? localTaskPriorityFilter;
    private TapalShellLocalizationState? taskPriorityOptionLocalization;
    private IReadOnlyList<LocalTaskPriorityOptionViewModel>? localTaskPriorityOptions;
    private IReadOnlyList<LocalTaskPriorityOptionViewModel>? localTaskPriorityFilterOptions;

    public bool IsTasksSection => SelectedNavigationItem.Section == ShellSection.Tasks;
    public bool IsTasksWorkspaceVisible => IsTasksSection && IsTasksInspector &&
        IsStartupComplete && IsMailWorkspaceVisible;
    public bool IsTasksCompanionVisible => IsTasksInspector && !IsTasksWorkspaceVisible;
    public bool CanOpenTasksWorkspace => CanAdmitTaskSourceCaptureActor &&
        !Volatile.Read(ref localTaskSourceCaptureClosed) &&
        !Volatile.Read(ref backgroundOwnedWorkClosed) &&
        IsStartupComplete && !IsFirstRunOnboardingActive;

    private void NotifyTasksWorkspaceRoute(Func<bool>? current = null)
    {
        foreach (var property in new[]
        {
            nameof(IsTasksSection), nameof(IsTasksWorkspaceVisible),
            nameof(IsTasksCompanionVisible), nameof(CanOpenTasksWorkspace),
            nameof(IsCompanionInspectorOpen), nameof(IsMailToolbarVisible)
        })
        {
            if (current?.Invoke() == false) return;
            OnPropertyChanged(property);
        }
        if (current?.Invoke() == false) return;
        OpenTasksCompanionCommand.NotifyCanExecuteChanged();
        if (current?.Invoke() != false) NotifyTaskWorkspaceAvailability(current);
    }

    private void OpenTasksWorkspace() => OpenTasksWorkspaceOwned();

    private void OpenTasksWorkspaceOwned(Func<bool>? current = null,
        Action? beforeNavigation = null, Action? beforeCompanion = null)
    {
        if (!CanOpenTasksWorkspace || current?.Invoke() == false) return;
        var actor = statusPresentationActor;
        var previousRoute = selectedNavigationItem;
        var navigationIntent = filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedNavigationItem];
        var companion = selectedCompanionItem;
        var companionIntent = filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedCompanionItem];
        bool MayOpen() => CanOpenTasksWorkspace && ReferenceEquals(actor, statusPresentationActor) &&
            current?.Invoke() != false;
        bool OwnsCapturedEntry() => MayOpen() && ReferenceEquals(previousRoute, selectedNavigationItem) &&
            navigationIntent == filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedNavigationItem] &&
            ReferenceEquals(companion, selectedCompanionItem) &&
            companionIntent == filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedCompanionItem];
        EnsureContentWorkspaceVisible();
        if (!OwnsCapturedEntry()) return;
        var route = NavigationItems.First(item => item.Section == ShellSection.Tasks);
        if (ReferenceEquals(route, selectedNavigationItem))
        {
            NotifyTasksWorkspaceRoute(OwnsCapturedEntry);
            if (OwnsCapturedEntry()) LoadCurrentTasksWorkspaceRoute(route, companionIntent, MayOpen, beforeCompanion);
        }
        else
        {
            var nextNavigationIntent = checked(navigationIntent + 1);
            bool OwnsCompanion() => MayOpen() && ReferenceEquals(companion, selectedCompanionItem) &&
                companionIntent == filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedCompanionItem];
            // Finish the owned navigation announcement before the deliberate
            // pane transfer, so a callback's newer pane choice refuses entry.
            beforeNavigation?.Invoke();
            if (!OwnsCapturedEntry()) return;
            if (!SetFilesSurfaceProperty(ref selectedNavigationItem, route,
                    FilesSurfaceProperty.SelectedNavigationItem, nameof(SelectedNavigationItem),
                    OnSelectedNavigationItemChanged, OwnsCompanion,
                    (value, owns) => OnSelectedNavigationItemChanged(value, owns, companionIntent,
                        loadTasksRoute: false))) return;
            bool OwnsNavigation() => MayOpen() && ReferenceEquals(route, selectedNavigationItem) &&
                nextNavigationIntent == filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedNavigationItem];
            if (OwnsNavigation() && OwnsCompanion())
                LoadCurrentTasksWorkspaceRoute(route, companionIntent, OwnsNavigation, beforeCompanion);
        }
    }

    private void OpenCompanionFromTasksWorkspace(CompanionRailKind kind,
        Func<bool>? callerCurrent, Action? beforeNavigation)
    {
        if (!CanOpenTasksWorkspace || callerCurrent?.Invoke() == false) return;
        var actor = statusPresentationActor;
        var route = selectedNavigationItem;
        var navigationIntent = filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedNavigationItem];
        var companion = selectedCompanionItem;
        var companionIntent = filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedCompanionItem];
        bool MayOpen() => CanOpenTasksWorkspace && ReferenceEquals(actor, statusPresentationActor) &&
            callerCurrent?.Invoke() != false;
        bool OwnsOrigin() => MayOpen() && ReferenceEquals(route, selectedNavigationItem) &&
            navigationIntent == filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedNavigationItem] &&
            ReferenceEquals(companion, selectedCompanionItem) &&
            companionIntent == filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedCompanionItem];
        EnsureContentWorkspaceVisible();
        if (!OwnsOrigin()) return;
        var mailRoute = NavigationItems.First(item => item.Section == ShellSection.Inbox);
        var target = CompanionRailItems.First(item => item.Kind == kind);
        var mailIntent = checked(navigationIntent + 1);
        bool OwnsCompanion() => MayOpen() && ReferenceEquals(companion, selectedCompanionItem) &&
            companionIntent == filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedCompanionItem];
        if (!SetFilesSurfaceProperty(ref selectedNavigationItem, mailRoute,
                FilesSurfaceProperty.SelectedNavigationItem, nameof(SelectedNavigationItem),
                OnSelectedNavigationItemChanged, OwnsCompanion,
                (value, owns) => OnSelectedNavigationItemChanged(value, owns))) return;
        bool OwnsMail() => MayOpen() && ReferenceEquals(mailRoute, selectedNavigationItem) &&
            mailIntent == filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedNavigationItem];
        if (!OwnsMail() || !OwnsCompanion()) return;
        beforeNavigation?.Invoke();
        if (!OwnsMail() || !OwnsCompanion()) return;
        // The original pane setter owns the actual target transfer. A newer
        // Mail navigation or pane choice cannot be overwritten by this entry.
        SetSelectedCompanionItemWithContactsReadOwnership(target, OwnsMail);
    }

    private void LoadCurrentTasksWorkspaceRoute(ShellNavigationItem route,
        long? expectedCompanionIntent = null, Func<bool>? current = null, Action? beforeCompanion = null)
    {
        if (!ReferenceEquals(route, selectedNavigationItem) || !IsTasksSection ||
            !CanOpenTasksWorkspace || current?.Invoke() == false) return;
        var actor = statusPresentationActor;
        var navigationIntent = filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedNavigationItem];
        var companionIntent = filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedCompanionItem];
        if (expectedCompanionIntent is { } expected && expected != companionIntent) return;
        bool OwnsRoute() => CanOpenTasksWorkspace && ReferenceEquals(actor, statusPresentationActor) &&
            ReferenceEquals(route, selectedNavigationItem) &&
            navigationIntent == filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedNavigationItem] &&
            current?.Invoke() != false;
        var target = CompanionRailItems.First(item => item.Kind == CompanionRailKind.Tasks);
        if (!ReferenceEquals(target, selectedCompanionItem))
        {
            // Retain the original actual Tasks pane identity. The current list,
            // mutation and typed source-return owners continue to bind it.
            beforeCompanion?.Invoke();
            if (!OwnsRoute()) return;
            SetFilesSurfaceProperty(ref selectedCompanionItem, target,
                FilesSurfaceProperty.SelectedCompanionItem, nameof(SelectedCompanionItem),
                OnSelectedCompanionItemChanged, OwnsRoute,
                (value, owns) => OnSelectedCompanionItemChanged(value, owns));
        }
        else if (OwnsRoute())
        {
            // Keep the original cache and dirty-editor refusal. Re-entering
            // To-do does not clear a draft or establish another query owner.
            companionLoadTask = LoadCompanionIfNeededAsync(CompanionRailKind.Tasks);
        }
    }

    private bool CanUseLocalTaskCalendarDay(CalendarPresentationSnapshot? snapshot)
    {
        if (HasJournalTaskWorkspace || !CanOpenTasksWorkspace || statusPresentationActor is not { IsHeadless: false } ||
            !Dispatcher.UIThread.CheckAccess() || IsCalendarLoadingState || IsCalendarErrorState ||
            filesSurfaceTransitionDepth != 0 || filesSurfaceAdmissionFaulted ||
            localTaskSaveInFlight || localTaskMutationInFlight || localTaskSourceReturnInFlight ||
            localTaskEditorViewNeedsReview || localTaskFeedbackNotificationDebt || IsLocalTaskEditorDirty() ||
            snapshot is not { State: CalendarPresentationState.Ready, Scope: CalendarWorkspaceScope scope } ||
            !(scope.Mode == CalendarViewMode.Day || scope.SingleDay) ||
            !ReferenceEquals(snapshot, calendarWorkspaceSnapshot) || !IsCurrentCalendarWorkspaceScope(scope) ||
            calendarWorkspaceData is not { } data || !ReferenceEquals(data.Scope, scope) ||
            calendarRangeCurrent is not { SourceSnapshot: { } source } request ||
            !ReferenceEquals(data.Request, request) || !ReferenceEquals(data.SourceSnapshot, source) ||
            !ReferenceEquals(request.Workspace, scope) || !IsLatestCalendarRange(request) ||
            !ReferenceEquals(request.Context, scope.Context) || !ReferenceEquals(scope.Context, TimeZoneInfo.Local)) return false;
        return true;
    }

    private bool CanNewLocalTaskForCalendarDay(CalendarPresentationSnapshot? snapshot)
    {
        if (!IsLocalTaskEditorActionAvailable() || !CanUseLocalTaskCalendarDay(snapshot)) return false;
        var scope = (CalendarWorkspaceScope)snapshot!.Scope;
        var clock = scope.Anchor.ToDateTime(TimeOnly.MinValue);
        // A due-date choice follows the original local-midnight policy. Do not
        // invent a fold choice, adjust a gap or substitute a clamped edge date.
        return !scope.Context.IsInvalidTime(clock) && !scope.Context.IsAmbiguousTime(clock) &&
            TryReadLocalTaskDate(FormatTaskEditorClock(clock), out var instant) &&
            instant is { } value && TryGetLocalTaskClock(value)?.DateTime == clock;
    }

    [RelayCommand(CanExecute = nameof(CanNewLocalTaskForCalendarDay))]
    private Task NewLocalTaskForCalendarDayAsync(CalendarPresentationSnapshot? snapshot)
    {
        if (!CanNewLocalTaskForCalendarDay(snapshot)) return Task.CompletedTask;
        var scope = (CalendarWorkspaceScope)snapshot!.Scope;
        var data = calendarWorkspaceData!; var request = data.Request; var source = data.SourceSnapshot;
        var selection = CaptureCalendarRangeSelection(); var actor = statusPresentationActor;
        var store = localTaskStore; var profile = localStore;
        var navigation = selectedNavigationItem; var companion = selectedCompanionItem;
        var navigationIntent = filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedNavigationItem];
        var companionIntent = filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedCompanionItem];
        var nextNavigationIntent = checked(navigationIntent + 1); var nextCompanionIntent = checked(companionIntent + 1);
        var calendarRoute = calendarWorkspaceRouteRevision; var nextCalendarRoute = checked(calendarRoute + 1);
        var targetRoute = NavigationItems.First(item => item.Section == ShellSection.Tasks);
        var targetPane = CompanionRailItems.First(item => item.Kind == CompanionRailKind.Tasks);
        var originalTask = selectedLocalTask; var originalItem = selectedLocalTask?.Item;
        var editorIntent = localTaskEditorIntentRevision; var editorEpoch = localTaskEditorEpoch;
        var projectedIntent = checked(editorIntent + 1); var projectedEpoch = checked(editorEpoch + 1);
        var query = taskListQueryRevision; var read = Volatile.Read(ref taskListReadRevision);
        var list = Interlocked.Read(ref localTaskListMutationRevision); var catalogue = localTaskCatalogueRevision;
        var catalogueRows = localTaskLists; var catalogueConfirmed = localTaskListCatalogueConfirmed;
        var expectedAdmission = checked(localTaskSaveAdmissionRevision + 1);
        var originalFeedback = localTaskFeedbackAssignmentRevision; var ownFeedback = checked(originalFeedback + 1);
        var mutation = localTaskMutationAdmissionRevision;
        var returning = Interlocked.Read(ref localTaskSourceReturnRevision);
        var capturing = Volatile.Read(ref localTaskSourceCaptureRevision);
        var draft = CaptureIndependentNewLocalTaskEditor(FormatTaskEditorClock(scope.Anchor.ToDateTime(TimeOnly.MinValue)));
        var feedback = ShellLocalization["calendar.workspace.new-task-draft"].Text;
        var projected = false; var markedNavigation = false; var markedCompanion = false;
        var markingFeedback = false; var feedbackReleased = false;
        return StartLocalTaskEditorOperation(async admission =>
        {
            bool Common() => CanOpenTasksWorkspace && Dispatcher.UIThread.CheckAccess() &&
                ReferenceEquals(statusPresentationActor, actor) && ReferenceEquals(localTaskStore, store) &&
                ReferenceEquals(localStore, profile) && !filesSurfaceAdmissionFaulted &&
                admission == expectedAdmission && admission == localTaskSaveAdmissionRevision && localTaskSaveInFlight &&
                !localTaskMutationInFlight && !localTaskSourceReturnInFlight &&
                mutation == localTaskMutationAdmissionRevision &&
                returning == Interlocked.Read(ref localTaskSourceReturnRevision) &&
                capturing == Volatile.Read(ref localTaskSourceCaptureRevision) &&
                query == taskListQueryRevision && read == Volatile.Read(ref taskListReadRevision) &&
                list == Interlocked.Read(ref localTaskListMutationRevision) && catalogue == localTaskCatalogueRevision &&
                ReferenceEquals(localTaskLists, catalogueRows) && localTaskListCatalogueConfirmed == catalogueConfirmed &&
                (feedbackReleased || localTaskFeedbackAssignmentRevision == originalFeedback ||
                    markingFeedback && localTaskFeedbackAssignmentRevision == ownFeedback) &&
                IsLatestCalendarRange(request) && ReferenceEquals(request.SourceSnapshot, source) &&
                OwnsCalendarRangeSelection(selection) && ReferenceEquals(scope.Context, TimeZoneInfo.Local);
            bool RouteCurrent()
            {
                if (!Common()) return false;
                var nav = filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedNavigationItem];
                var pane = filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedCompanionItem];
                var originalPane = ReferenceEquals(selectedCompanionItem, companion) &&
                    (pane == companionIntent || markedCompanion && pane == nextCompanionIntent);
                var targetPaneCurrent = markedCompanion && ReferenceEquals(selectedCompanionItem, targetPane) &&
                    pane == nextCompanionIntent;
                if (!originalPane && !targetPaneCurrent) return false;
                if (ReferenceEquals(selectedNavigationItem, navigation))
                    return !IsCalendarLoadingState && !IsCalendarErrorState &&
                        calendarWorkspaceRouteRevision == calendarRoute &&
                        (nav == navigationIntent || markedNavigation && nav == nextNavigationIntent) &&
                        ReferenceEquals(calendarWorkspaceSnapshot, snapshot) && ReferenceEquals(calendarWorkspaceData, data) &&
                        IsCurrentCalendarWorkspaceScope(scope);
                // Only the original marked navigation may retire its Calendar
                // presentation. An equal/ABA navigation or newer pane is refused.
                return markedNavigation && ReferenceEquals(selectedNavigationItem, targetRoute) &&
                    nav == nextNavigationIntent &&
                    (calendarWorkspaceRouteRevision == calendarRoute || calendarWorkspaceRouteRevision == nextCalendarRoute);
            }
            bool Current() => RouteCurrent() && !localTaskEditorViewNeedsReview && !localTaskFeedbackNotificationDebt &&
                (projected
                    ? localTaskEditorIntentRevision == projectedIntent && localTaskEditorEpoch == projectedEpoch &&
                        selectedLocalTask is null && isLocalTaskEditorOpen && localTaskDueAt == draft.Due
                    : localTaskEditorIntentRevision == editorIntent && localTaskEditorEpoch == editorEpoch &&
                        ReferenceEquals(selectedLocalTask, originalTask) && ReferenceEquals(selectedLocalTask?.Item, originalItem) &&
                        !IsLocalTaskEditorDirty());
            // Ready presentation does not substitute for the actual original
            // range receipt and physical finally. This operation remains in the
            // existing Task close join while it waits; it owns no Calendar query.
            var receipt = await request.Completion.Task;
            if (!receipt.IsComplete || !ReferenceEquals(receipt.Request, request) || !Current()) return;
            void MarkFeedback()
            {
                if (RouteCurrent() && localTaskFeedbackAssignmentRevision == originalFeedback)
                    markingFeedback = true;
            }
            if (!TryPrepareIndependentNewLocalTaskEditor(draft, feedback, RouteCurrent, MarkFeedback)) return;
            // This helper returned with its genuine one feedback assignment.
            // The later original pane loader owns any ordinary dirty-draft
            // notice; this gesture writes no further feedback after handoff.
            if (!markingFeedback || localTaskFeedbackAssignmentRevision != ownFeedback) return;
            projected = true; feedbackReleased = true;
            if (!Current()) return;
            void MarkNavigation()
            {
                if (Current() && ReferenceEquals(selectedNavigationItem, navigation) &&
                    filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedNavigationItem] == navigationIntent)
                    markedNavigation = true;
            }
            void MarkCompanion()
            {
                if (Current() && ReferenceEquals(selectedCompanionItem, companion) &&
                    filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedCompanionItem] == companionIntent)
                    markedCompanion = true;
            }
            OpenTasksWorkspaceOwned(Current, MarkNavigation, MarkCompanion);
            // The retained due draft makes the original automatic list refresh
            // refuse rather than replacing it. Save is still a separate gesture.
        });
    }

    public bool HasLocalTaskCalendarDay => !HasJournalTaskWorkspace && localTaskCalendarDay is not null;
    public string LocalTaskCalendarDayCaption => localTaskCalendarDay is { } day
        ? ShellLocalization.Format("calendar.task-day.scope", [
            LanguageTags.IsolateDisplaySegment(SafeTextFormatter.Value(day.Date,
                System.Globalization.CultureInfo.CurrentCulture, "d")),
            LanguageTags.IsolateDisplaySegment(day.Context.Id)]).Text : "";
    public bool CanClearLocalTaskCalendarDay => HasLocalTaskCalendarDay && CanSwitchLocalTaskView;

    private void OnLocalTaskCalendarDayChanged(LocalTaskCalendarDayFilter? value)
    {
        var revision = taskListQueryRevision;
        bool Owns() => IsCurrentLocalTaskEditorActor && revision == taskListQueryRevision &&
            ReferenceEquals(localTaskCalendarDay, value);
        NotifyTasksCompanionChanged(Owns);
        if (Owns()) _ = SearchLocalTasksAsync();
    }

    [RelayCommand(CanExecute = nameof(CanClearLocalTaskCalendarDay))]
    private void ClearLocalTaskCalendarDay()
    {
        if (!CanClearLocalTaskCalendarDay) return;
        SetTaskListQueryField(ref localTaskCalendarDay, null, nameof(LocalTaskCalendarDayCaption),
            () => localTaskCalendarDay, OnLocalTaskCalendarDayChanged);
    }

    private bool CanShowCalendarDayTasks(CalendarPresentationSnapshot? snapshot) =>
        CanUseLocalTaskCalendarDay(snapshot) && !taskListViewNeedsReview &&
        taskListQueryNotificationDebt.Count == 0 &&
        calendarWorkspaceData is { } data && data.Request.Range.StartsAt < data.Request.Range.EndsAt;

    [RelayCommand(CanExecute = nameof(CanShowCalendarDayTasks))]
    private Task ShowCalendarDayTasksAsync(CalendarPresentationSnapshot? snapshot) => StartCalendarEditMutationOwned(async () =>
    {
        if (!CanShowCalendarDayTasks(snapshot)) return;
        var scope = (CalendarWorkspaceScope)snapshot!.Scope;
        var data = calendarWorkspaceData!; var request = data.Request; var source = data.SourceSnapshot;
        var day = new LocalTaskCalendarDayFilter(scope.Anchor, scope.Context,
            request.Range.StartsAt, request.Range.EndsAt);
        var actor = statusPresentationActor; var store = localTaskStore; var profile = localStore;
        var account = selectedAccount; var accountIntent = selectedAccountSelectionIntentRevision;
        var selection = CaptureCalendarRangeSelection();
        var navigation = selectedNavigationItem; var companion = selectedCompanionItem;
        var navigationIntent = filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedNavigationItem];
        var companionIntent = filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedCompanionItem];
        var nextNavigation = checked(navigationIntent + 1); var nextCompanion = checked(companionIntent + 1);
        var route = calendarWorkspaceRouteRevision; var nextRoute = checked(route + 1);
        var target = NavigationItems.First(item => item.Section == ShellSection.Tasks);
        var targetPane = CompanionRailItems.First(item => item.Kind == CompanionRailKind.Tasks);
        var previousDay = localTaskCalendarDay; var dayAssignment = taskListCalendarDayAssignmentRevision;
        var expectedAssignment = checked(dayAssignment + 1);
        var originalTask = selectedLocalTask; var originalItem = selectedLocalTask?.Item;
        var editor = localTaskEditorIntentRevision; var epoch = localTaskEditorEpoch;
        var read = Volatile.Read(ref taskListReadRevision); var list = Interlocked.Read(ref localTaskListMutationRevision);
        var saving = localTaskSaveAdmissionRevision; var mutation = localTaskMutationAdmissionRevision;
        var returning = Interlocked.Read(ref localTaskSourceReturnRevision);
        var capture = Volatile.Read(ref localTaskSourceCaptureRevision); var feedback = localTaskFeedbackAssignmentRevision;
        // Reserve the existing query intent before the first callback/await. An
        // older page or another day gesture cannot publish under this choice.
        var query = AdvanceTaskListQueryIntent();
        var changingQuery = checked(query + 1); var storedQuery = checked(query + 2);
        taskListQueryNeedsRefresh = true;
        companionLoadedAtUtc.Remove(CompanionRailKind.Tasks);
        var settingDay = false; var storedDay = false; var markedNavigation = false; var markedCompanion = false;
        bool Current()
        {
            var nav = filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedNavigationItem];
            var pane = filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedCompanionItem];
            var destination = markedNavigation && ReferenceEquals(selectedNavigationItem, target) && nav == nextNavigation;
            var handedOver = destination && ReferenceEquals(selectedCompanionItem, targetPane) &&
                (markedCompanion && pane == nextCompanion || ReferenceEquals(companion, targetPane) && pane == companionIntent);
            if (!CanOpenTasksWorkspace || !Dispatcher.UIThread.CheckAccess() ||
                !ReferenceEquals(actor, statusPresentationActor) || !ReferenceEquals(store, localTaskStore) ||
                !ReferenceEquals(profile, localStore) || !ReferenceEquals(account, selectedAccount) ||
                accountIntent != selectedAccountSelectionIntentRevision || filesSurfaceAdmissionFaulted ||
                localTaskSaveInFlight || localTaskMutationInFlight || localTaskSourceReturnInFlight ||
                saving != localTaskSaveAdmissionRevision || mutation != localTaskMutationAdmissionRevision ||
                returning != Interlocked.Read(ref localTaskSourceReturnRevision) ||
                capture != Volatile.Read(ref localTaskSourceCaptureRevision) ||
                !IsLatestCalendarRange(request) || !ReferenceEquals(request.SourceSnapshot, source) ||
                !OwnsCalendarRangeSelection(selection) || !ReferenceEquals(scope.Context, TimeZoneInfo.Local)) return false;
            // The captured Task presentation gates apply until the real marked
            // pane transfer. Its original loader owns review/error/debt/editor
            // transitions after transfer; those must not poison pane admission.
            if (!handedOver && (localTaskEditorViewNeedsReview || localTaskFeedbackNotificationDebt ||
                taskListViewNeedsReview || taskListQueryNotificationDebt.Count != 0 || IsLocalTaskEditorDirty())) return false;
            if (storedDay)
            {
                if (taskListQueryRevision != storedQuery || !ReferenceEquals(localTaskCalendarDay, day) ||
                    taskListCalendarDayAssignmentRevision != expectedAssignment) return false;
            }
            else if (settingDay)
            {
                var entry = taskListQueryRevision == query && taskListCalendarDayAssignmentRevision == dayAssignment &&
                    ReferenceEquals(localTaskCalendarDay, previousDay);
                var write = (taskListQueryRevision == changingQuery || taskListQueryRevision == storedQuery) &&
                    taskListCalendarDayAssignmentRevision == expectedAssignment &&
                    (ReferenceEquals(localTaskCalendarDay, previousDay) || ReferenceEquals(localTaskCalendarDay, day));
                if (!entry && !write) return false;
            }
            else if (taskListQueryRevision != query || taskListCalendarDayAssignmentRevision != dayAssignment ||
                !ReferenceEquals(localTaskCalendarDay, previousDay)) return false;
            var originPane = ReferenceEquals(selectedCompanionItem, companion) &&
                (pane == companionIntent || markedCompanion && pane == nextCompanion);
            var destinationPane = markedCompanion && ReferenceEquals(selectedCompanionItem, targetPane) && pane == nextCompanion;
            if (!originPane && !destinationPane) return false;
            if (!destination)
            {
                if (!ReferenceEquals(selectedNavigationItem, navigation) ||
                    nav != navigationIntent && !(markedNavigation && nav == nextNavigation) ||
                    calendarWorkspaceRouteRevision != route || IsCalendarLoadingState || IsCalendarErrorState ||
                    !ReferenceEquals(calendarWorkspaceSnapshot, snapshot) || !ReferenceEquals(calendarWorkspaceData, data) ||
                    !IsCurrentCalendarWorkspaceScope(scope)) return false;
            }
            else if (calendarWorkspaceRouteRevision != route && calendarWorkspaceRouteRevision != nextRoute) return false;
            // Once the real original Tasks pane has been handed over, its original
            // read owns its list/editor projection. This gesture writes nothing
            // after that transfer and does not impose the old Calendar surface.
            if (handedOver) return true;
            return editor == localTaskEditorIntentRevision && epoch == localTaskEditorEpoch &&
                ReferenceEquals(selectedLocalTask, originalTask) && ReferenceEquals(selectedLocalTask?.Item, originalItem) &&
                read == Volatile.Read(ref taskListReadRevision) && list == Interlocked.Read(ref localTaskListMutationRevision) &&
                feedback == localTaskFeedbackAssignmentRevision;
        }
        NotifyTasksCompanionChanged(Current);
        var receipt = await request.Completion.Task;
        if (!receipt.IsComplete || !ReferenceEquals(receipt.Request, request) || !Current()) return;
        settingDay = true;
        SetTaskListQueryField(ref localTaskCalendarDay, day, nameof(LocalTaskCalendarDayCaption),
            () => localTaskCalendarDay, _ => NotifyTasksCompanionChanged(
                () => taskListQueryRevision == storedQuery && ReferenceEquals(localTaskCalendarDay, day)), Current);
        storedDay = true; settingDay = false;
        if (!Current()) return;
        void MarkNavigation() { if (Current()) markedNavigation = true; }
        void MarkCompanion() { if (Current()) markedCompanion = true; }
        OpenTasksWorkspaceOwned(Current, MarkNavigation, MarkCompanion);
    });

    public bool CanOpenLocalTaskDueDay => CanOpenCalendarWorkspace &&
        statusPresentationActor is { IsHeadless: false } && Dispatcher.UIThread.CheckAccess() &&
        localTaskStore is ILocalTaskReferenceStore && CaptureLocalTaskMutationWitness() is { } witness &&
        LocalTaskReferenceIdentity.TryCapture(witness.Expected) is not null &&
        witness.Expected.DueAtUtc is { } due && TryGetLocalTaskClock(due) is not null;

    [RelayCommand(CanExecute = nameof(CanOpenLocalTaskDueDay))]
    private Task OpenLocalTaskDueDayAsync() => StartCalendarEditMutationOwned(async () =>
    {
        var zone = TimeZoneInfo.Local;
        if (!CanOpenLocalTaskDueDay || localTaskStore is not ILocalTaskReferenceStore store ||
            CaptureLocalTaskMutationWitness() is not { } borrowed ||
            LocalTaskReferenceIdentity.TryCapture(borrowed.Expected) is not { } reference ||
            borrowed.Expected.DueAtUtc is not { } due || TryGetLocalTaskClock(due) is not { } clock ||
            !ReferenceEquals(zone, TimeZoneInfo.Local) || clock.Offset != zone.GetUtcOffset(due)) return;
        var date = DateOnly.FromDateTime(clock.DateTime);
        var targetDay = new CalendarWorkspaceNavigationTarget(CalendarWorkspaceNavigationKind.Day, date, CalendarViewMode.Day, true);
        var actor = statusPresentationActor; var profile = localStore;
        var account = selectedAccount; var accountIntent = selectedAccountSelectionIntentRevision;
        var route = calendarWorkspaceRouteRevision; var nextRoute = checked(route + 1);
        var range = Interlocked.Read(ref calendarLoadGeneration);
        var mutation = localTaskMutationAdmissionRevision; var capture = Volatile.Read(ref localTaskSourceCaptureRevision);
        var returning = Interlocked.Increment(ref localTaskSourceReturnRevision);
        var feedback = localTaskFeedbackAssignmentRevision;
        var nextNavigation = checked(borrowed.NavigationIntent + 1); var nextCompanion = checked(borrowed.CompanionIntent + 1);
        var target = NavigationItems.First(item => item.Section == ShellSection.Calendar);
        var clearingPane = false; var markedNavigation = false;
        bool Current()
        {
            if (!CanOpenCalendarWorkspace || !CanAdmitTaskSourceCaptureActor ||
                !Dispatcher.UIThread.CheckAccess() || statusPresentationActor is not { IsHeadless: false } ||
                !ReferenceEquals(actor, statusPresentationActor) || !ReferenceEquals(profile, localStore) ||
                !ReferenceEquals(store, localTaskStore) || !ReferenceEquals(zone, TimeZoneInfo.Local) ||
                !ReferenceEquals(account, selectedAccount) || accountIntent != selectedAccountSelectionIntentRevision ||
                localTaskSourceCaptureClosed || filesSurfaceAdmissionFaulted ||
                localTaskSaveInFlight || localTaskMutationInFlight || localTaskSourceReturnInFlight ||
                mutation != localTaskMutationAdmissionRevision || returning != Interlocked.Read(ref localTaskSourceReturnRevision) ||
                capture != Volatile.Read(ref localTaskSourceCaptureRevision) || localTaskEditorViewNeedsReview ||
                localTaskFeedbackNotificationDebt || taskListViewNeedsReview || taskListQueryNeedsRefresh ||
                localTaskEditorProjectionOwner != 0 || IsLocalTaskEditorDirty() ||
                localTaskEditorIntentRevision != borrowed.EditorIntent || localTaskEditorEpoch != borrowed.EditorEpoch ||
                localTaskSaveAdmissionRevision != borrowed.SaveAdmission || taskListQueryRevision != borrowed.QueryRevision ||
                Volatile.Read(ref taskListReadRevision) != borrowed.ReadRevision ||
                Interlocked.Read(ref localTaskListMutationRevision) != borrowed.ListMutation ||
                !ReferenceEquals(selectedLocalTask, borrowed.View) || !ReferenceEquals(borrowed.View.Item, borrowed.Expected) ||
                !LocalTasks.Contains(borrowed.View) || Interlocked.Read(ref calendarLoadGeneration) != range) return false;
            var nav = filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedNavigationItem];
            var pane = filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedCompanionItem];
            var originPane = ReferenceEquals(selectedCompanionItem, borrowed.Companion) &&
                (pane == borrowed.CompanionIntent || clearingPane && pane == nextCompanion);
            var clearedPane = clearingPane && selectedCompanionItem is null && pane == nextCompanion;
            if (!originPane && !clearedPane) return false;
            if (ReferenceEquals(selectedNavigationItem, borrowed.Navigation))
                return calendarWorkspaceRouteRevision == route &&
                    (nav == borrowed.NavigationIntent || markedNavigation && nav == nextNavigation);
            return markedNavigation && clearedPane && ReferenceEquals(selectedNavigationItem, target) &&
                nav == nextNavigation && (calendarWorkspaceRouteRevision == route || calendarWorkspaceRouteRevision == nextRoute);
        }
        var observed = await store.ObserveReferenceAsync(reference, CancellationToken.None);
        if (!Current()) return;
        // Incarnation alone does not prove that the captured due date is unchanged.
        if (!LocalTaskReferenceIdentity.Matches(reference, observed) || observed != borrowed.Expected)
        {
            if (localTaskFeedbackAssignmentRevision == feedback)
            {
                var ownFeedback = checked(feedback + 1);
                _ = SetLocalTaskFeedback(ShellLocalization["calendar.task-day.changed"].Text,
                    () => Current() && (localTaskFeedbackAssignmentRevision == feedback || localTaskFeedbackAssignmentRevision == ownFeedback));
            }
            return;
        }
        void MarkCompanion() { if (Current()) clearingPane = true; }
        void MarkNavigation() { if (Current() && selectedCompanionItem is null) markedNavigation = true; }
        OpenCalendarWorkspace(Current, MarkNavigation, MarkCompanion, loadCalendarRoute: false);
        if (!Current() || !IsCalendarWorkspaceVisible || selectedCompanionItem is not null ||
            filesSurfaceTransitionDepth != 0) return;
        // Admit the captured target once through the original selector. From
        // here it owns source/currentness/publication and its physical receipt.
        await LoadCalendarAsync(CancellationToken.None, CalendarViewMode.Day, workspaceTarget: targetDay);
    });

    public LocalTaskPriority? LocalTaskPriorityFilter
    {
        get => localTaskPriorityFilter;
        set
        {
            if (!CanSwitchLocalTaskView || value is { } priority && !LocalTaskPriorityPolicy.IsSupported(priority)) return;
            SetTaskListQueryField(ref localTaskPriorityFilter, value, nameof(LocalTaskPriorityFilter),
                () => localTaskPriorityFilter, OnLocalTaskPriorityFilterChanged);
        }
    }
    public IReadOnlyList<LocalTaskPriorityOptionViewModel> LocalTaskPriorityOptions
    { get { EnsureLocalTaskPriorityOptions(); return localTaskPriorityOptions!; } }
    public IReadOnlyList<LocalTaskPriorityOptionViewModel> LocalTaskPriorityFilterOptions
    { get { EnsureLocalTaskPriorityOptions(); return localTaskPriorityFilterOptions!; } }

    private void EnsureLocalTaskPriorityOptions()
    {
        var localization = ShellLocalization;
        if (ReferenceEquals(taskPriorityOptionLocalization, localization)) return;
        var options = Enum.GetValues<LocalTaskPriority>().Select(priority =>
            new LocalTaskPriorityOptionViewModel(priority,
                localization[TapalLocalizationResources.TaskPriorityLabelKey(priority)].Text)).ToArray();
        var filters = new LocalTaskPriorityOptionViewModel[options.Length + 1];
        filters[0] = new(null, localization["tasks.priority.all"].Text);
        options.CopyTo(filters, 1);
        localTaskPriorityOptions = Array.AsReadOnly(options);
        localTaskPriorityFilterOptions = Array.AsReadOnly(filters);
        var views = Array.AsReadOnly(new[]
        {
            new NavigationItem("inbox", localization["tasks.view.inbox"].Text),
            new NavigationItem("today", localization["tasks.view.today"].Text),
            new NavigationItem("upcoming", localization["tasks.view.upcoming"].Text),
            new NavigationItem("completed", localization["tasks.view.completed"].Text)
        });
        if (!ReferenceEquals(localization, ShellLocalization)) return;
        localTaskViewNavigation = views;
        taskPriorityOptionLocalization = localization;
    }

    private void OnLocalTaskPriorityFilterChanged(LocalTaskPriority? value)
    {
        var revision = taskListQueryRevision;
        bool Owns() => IsCurrentLocalTaskEditorActor && revision == taskListQueryRevision &&
            localTaskPriorityFilter == value;
        NotifyTasksCompanionChanged(Owns);
        if (Owns()) _ = SearchLocalTasksAsync();
    }

    private bool NotifyTaskPriorityLocalization(Func<bool> stillOwns)
    {
        foreach (var property in new[] { nameof(LocalTaskPriorityOptions), nameof(LocalTaskPriorityFilterOptions), nameof(LocalTaskViewNavigation), nameof(LocalTaskWorkspaceDetail), nameof(LocalTaskWorkspaceEmptyTitle), nameof(LocalTaskWorkspaceEmptyDetail), nameof(LocalTaskCalendarDayCaption), nameof(LocalTaskWorkspaceScopeTitle), nameof(LocalTaskWorkspaceSummary) })
        {
            if (!stillOwns()) return false;
            NotifyAppearanceFieldOrMarkDebt(property, LanguageNotificationDebt);
        }
        foreach (var row in LocalTasks.ToArray())
        {
            if (!stillOwns()) return false;
            try { row.RefreshPriorityLocalization(ShellLocalization, stillOwns); }
            catch (Exception error) when (error is not OutOfMemoryException)
            { MarkAppearanceNotificationDebt(LanguageNotificationDebt); throw; }
        }
        return NotifyLocalTaskListLocalization(stillOwns);
    }

    public IReadOnlyList<NavigationItem> LocalTaskViewNavigation
    {
        get
        {
            EnsureLocalTaskPriorityOptions();
            return localTaskViewNavigation ?? Array.Empty<NavigationItem>();
        }
    }

    public string SelectedLocalTaskView
    {
        get => selectedLocalTaskView;
        set
        {
            if (value is not ("inbox" or "today" or "upcoming" or "completed") ||
                !CanSwitchLocalTaskView) return;
            if (localTaskCalendarDay is not null &&
                string.Equals(selectedLocalTaskView, value, StringComparison.Ordinal))
            {
                ClearLocalTaskCalendarDay();
                return;
            }
            SetTaskListQueryField(ref selectedLocalTaskView, value,
                nameof(SelectedLocalTaskView), () => selectedLocalTaskView,
                OnLocalTaskViewChanged);
        }
    }

    public bool CanQuickAddLocalTask => CanAdmitTaskSourceCaptureActor &&
        IsTasksInspector && !localTaskSaveInFlight && !localTaskMutationInFlight &&
        !localTaskSourceReturnInFlight && !IsLocalTaskEditorDirty();
    public bool CanSwitchLocalTaskView => !HasJournalTaskWorkspace && CanQuickAddLocalTask &&
        !localTaskEditorViewNeedsReview && !localTaskFeedbackNotificationDebt;
    public bool IsLocalTaskInboxView => !HasJournalTaskWorkspace && SelectedLocalTaskView == "inbox";
    public bool HasVisibleTaskWorkspaceRows => HasVisibleLocalTasks &&
        !Volatile.Read(ref taskListQueryNeedsRefresh);
    public bool IsTaskWorkspaceEmpty => IsLocalTasksEmptyState &&
        !Volatile.Read(ref taskListQueryNeedsRefresh);
    public LocalTaskStatus CompleteLocalTaskStatus => LocalTaskStatus.Completed;
    public LocalTaskStatus ReopenLocalTaskStatus => LocalTaskStatus.Open;
    public bool CanCompleteLocalTask =>
        SelectedLocalTask?.Item.Status is LocalTaskStatus.Open or LocalTaskStatus.InProgress &&
        CaptureLocalTaskMutationWitness() is not null;
    public bool CanReopenLocalTask =>
        SelectedLocalTask?.Item.Status is LocalTaskStatus.Completed or LocalTaskStatus.Cancelled &&
        CaptureLocalTaskMutationWitness() is not null;

    public string LocalTaskWorkspaceDetail => HasJournalTaskWorkspace
        ? ShellLocalization["tasks.linked.scope-detail"].Text : localTaskCalendarDay is not null
        ? ShellLocalization["calendar.task-day.detail"].Text : ShellLocalization[SelectedLocalTaskView switch
        {
            "today" => "tasks.view.today.detail",
            "upcoming" => "tasks.view.upcoming.detail",
            "completed" => "tasks.view.completed.detail",
            _ => IncludeClosedLocalTasks ? "tasks.view.inbox.closed-detail" : "tasks.view.inbox.detail"
        }].Text;
    public string LocalTaskWorkspaceEmptyTitle => HasJournalTaskWorkspace
        ? ShellLocalization["tasks.linked.empty"].Text : localTaskCalendarDay is not null
        ? ShellLocalization["calendar.task-day.empty"].Text : ShellLocalization[
            LocalTaskPriorityFilter is not null || !string.IsNullOrWhiteSpace(LocalTaskSearchText)
                ? "tasks.view.empty.matching" : SelectedLocalTaskView switch
                {
                    "today" => "tasks.view.today.empty",
                    "upcoming" => "tasks.view.upcoming.empty",
                    "completed" => "tasks.view.completed.empty",
                    _ => "tasks.view.inbox.empty"
                }].Text;
    public string LocalTaskWorkspaceEmptyDetail => HasJournalTaskWorkspace
        ? ShellLocalization["tasks.linked.empty-help"].Text : localTaskCalendarDay is not null
        ? ShellLocalization["calendar.task-day.empty-help"].Text : LocalTaskPriorityFilter is not null
        ? ShellLocalization["tasks.priority.empty"].Text : ShellLocalization[
            !string.IsNullOrWhiteSpace(LocalTaskSearchText) ? "tasks.view.empty.search-help" : SelectedLocalTaskView switch
            {
                "today" or "upcoming" => "tasks.view.empty.due-help",
                "completed" => "tasks.view.completed.empty-help",
                _ => "tasks.view.inbox.empty-help"
            }].Text;

    [RelayCommand]
    private void SelectLocalTaskView(string? id)
    {
        if (id is not null) SelectedLocalTaskView = id;
    }

    [RelayCommand(CanExecute = nameof(CanQuickAddLocalTask))]
    private void QuickAddLocalTask()
    {
        // Keep an unsaved draft and reuse the original independent New editor.
        if (CanQuickAddLocalTask) NewLocalTask();
    }

    private void OnLocalTaskViewChanged(string value)
    {
        var revision = taskListQueryRevision;
        // The genuine stored view choice is also the explicit exit from a
        // Calendar day scope. Clear before notifying or starting its read.
        if (localTaskCalendarDay is not null)
        {
            localTaskCalendarDay = null;
            _ = NextTaskListQueryAssignment(nameof(LocalTaskCalendarDayCaption));
        }
        bool Owns() => IsCurrentLocalTaskEditorActor &&
            revision == taskListQueryRevision &&
            string.Equals(selectedLocalTaskView, value, StringComparison.Ordinal);
        NotifyTasksCompanionChanged(Owns);
        // Changing a view uses the existing list-read owner. It is not a
        // reminder reconciliation or a separate task collection/store.
        if (Owns())
            _ = SearchLocalTasksAsync();
    }

    private static LocalTaskQuery CaptureLocalTaskWorkspaceQuery(
        string search, bool includeClosed, string view, LocalTaskPriority? priority, LocalTaskListFilter? list, CancellationToken token,
        LocalTaskCalendarDayFilter? day = null)
    {
        var query = new LocalTaskQuery(search, includeClosed) { Priority = priority, List = list };
        if (day is not null)
        {
            token.ThrowIfCancellationRequested();
            if (day.StartsAt >= day.EndsAt) throw new InvalidOperationException("The captured Calendar day has no supported interval.");
            return query with
            {
                IncludeClosed = view == "completed" || view == "inbox" && includeClosed,
                Status = view == "completed" ? LocalTaskStatus.Completed : null,
                DueAtOrAfterUtc = day.StartsAt, DueBeforeUtc = day.EndsAt
            };
        }
        if (view == "completed")
            return query with { IncludeClosed = true, Status = LocalTaskStatus.Completed };
        if (view is not ("today" or "upcoming")) return query;

        // Resolve one explicit civil boundary through the existing temporal
        // policy. The verified page retains this query for Load more, even
        // when the clock or device zone changes between page requests.
        var zone = TimeZoneInfo.Local;
        var tomorrow = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, zone).Date.AddDays(1);
        var boundary = CalendarTemporalResolver.ResolveValue(
            new CalendarTemporalValue(CalendarTemporalKind.Date, tomorrow),
            Array.Empty<CalendarTimeZoneDefinition>(), zone, token);
        if (!boundary.IsResolved)
            throw new InvalidOperationException("The local task day boundary could not be resolved.");
        return view == "today"
            ? query with { IncludeClosed = false, DueBeforeUtc = boundary.Instant }
            : query with { IncludeClosed = false, DueAtOrAfterUtc = boundary.Instant };
    }

    private void NotifyTaskWorkspaceAvailability(Func<bool>? continuation = null)
    {
        foreach (var property in new[]
        {
            nameof(CanQuickAddLocalTask), nameof(CanSwitchLocalTaskView),
            nameof(HasJournalTaskWorkspace), nameof(CanReturnFromJournalTaskWorkspace),
            nameof(HasLocalTaskCalendarDay), nameof(LocalTaskCalendarDayCaption),
            nameof(CanClearLocalTaskCalendarDay), nameof(CanOpenLocalTaskDueDay),
            nameof(CanCompleteLocalTask), nameof(CanReopenLocalTask),
            nameof(CanChooseJournalTask), nameof(CanLinkJournalTask), nameof(CanFindTaskJournalNotes),
            nameof(CanManageLocalTaskLists), nameof(CanCreateLocalTaskList), nameof(CanRenameLocalTaskList),
            nameof(CanReviewRemoveLocalTaskList), nameof(CanConfirmRemoveLocalTaskList)
        })
        {
            if (continuation?.Invoke() == false) return;
            OnPropertyChanged(property);
        }
        if (continuation?.Invoke() != false) NotifyLocalTaskListCommands(continuation);
        if (continuation?.Invoke() != false) ReturnFromJournalTaskWorkspaceCommand.NotifyCanExecuteChanged();
        if (continuation?.Invoke() != false) QuickAddLocalTaskCommand.NotifyCanExecuteChanged();
        if (continuation?.Invoke() != false) NewLocalTaskForCalendarDayCommand.NotifyCanExecuteChanged();
        if (continuation?.Invoke() != false) ShowCalendarDayTasksCommand.NotifyCanExecuteChanged();
        if (continuation?.Invoke() != false) ClearLocalTaskCalendarDayCommand.NotifyCanExecuteChanged();
        if (continuation?.Invoke() != false) OpenLocalTaskDueDayCommand.NotifyCanExecuteChanged();
        if (continuation?.Invoke() != false) ChooseJournalTaskCommand.NotifyCanExecuteChanged();
        if (continuation?.Invoke() != false) LinkJournalTaskCommand.NotifyCanExecuteChanged();
        if (continuation?.Invoke() != false) FindTaskJournalNotesCommand.NotifyCanExecuteChanged();
        if (continuation?.Invoke() != false) NotifyTaskRecoveryAvailability(continuation);
    }
}
