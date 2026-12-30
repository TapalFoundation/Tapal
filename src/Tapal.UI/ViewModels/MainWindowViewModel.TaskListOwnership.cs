using System.Globalization;
using System.Collections.ObjectModel;
using Tapal.App.Services;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private readonly object taskListReadGate = new();
    private CancellationTokenSource? taskListReadCancellation;
    private TaskCompletionSource<bool>? taskListReadSettlement;
    private readonly HashSet<Task> taskListActiveSettlements = [];
    private int taskListReadActiveCount;
    private long taskListReadRevision;
    // One most-recent actual publication only. This observation grants no
    // actor, route, row, writer or source permission to a later borrower.
    private TaskListPublicationReceipt? taskListLastPublication;
    private Func<bool>? companionTaskListReadAuthority;
    private sealed record TaskListPublicationReceipt(TaskListReadSnapshot Request,
        LocalTaskItemViewModel? Selection, LocalTaskItem? Item, object? Actor,
        long EditorIntent, long EditorEpoch, long ListMutation);

    private bool OwnsTaskListPublication(TaskListPublicationReceipt receipt) =>
        IsCurrentLocalTaskEditorActor && !localTaskSourceCaptureClosed &&
        ReferenceEquals(receipt.Actor,statusPresentationActor) &&
        receipt.Request.ReadRevision == Volatile.Read(ref taskListReadRevision) &&
        receipt.Request.QueryRevision == taskListQueryRevision &&
        ReferenceEquals(receipt.Request.LinkedWorkspace,journalTaskWorkspace) &&
        ReferenceEquals(taskListVerifiedQuery,receipt.Request.Query) &&
        !taskListViewNeedsReview && !taskListQueryNeedsRefresh &&
        receipt.ListMutation == Interlocked.Read(ref localTaskListMutationRevision) &&
        ReferenceEquals(receipt.Selection,selectedLocalTask) &&
        ReferenceEquals(receipt.Item,selectedLocalTask?.Item) &&
        receipt.EditorIntent == localTaskEditorIntentRevision && receipt.EditorEpoch == localTaskEditorEpoch;
    private long taskListQueryRevision;
    private long AdvanceTaskListQueryIntent() => checked(++taskListQueryRevision);
    private long taskListSearchAssignmentRevision;
    private long taskListClosedAssignmentRevision;
    private long taskListPriorityAssignmentRevision;
    private long taskListNamedAssignmentRevision;
    // Only actual same-field PropertyChanging intervals admit an equal newer intent.
    // Five original query fields share this marker; idle binding echoes stay inert.
    private readonly Dictionary<string, long> taskListQueryPrechangeAssignments =
        new(5, StringComparer.Ordinal);
    private bool taskListViewNeedsReview;
    private bool taskListQueryNeedsRefresh;
    private int taskListDatabaseOffset;

    // The public collection remains bindable, but a direct caller mutation
    // revokes the verified database page before it can be used as an offset.
    // An owned mutation grants exactly one collection method invocation;
    // reentrant mutations by subscribers are therefore classified separately.
    private sealed class TaskListTrackedCollection : ObservableCollection<LocalTaskItemViewModel>
    {
        private int ownedAdmission;
        private int ownedThread;
        internal Action? OnExternalMutation { get; set; }

        internal void MutateOwned(Action mutation)
        {
            if (Interlocked.CompareExchange(ref ownedAdmission, 1, 0) != 0)
                throw new InvalidOperationException("A task list mutation is already admitted.");
            Volatile.Write(ref ownedThread, Environment.CurrentManagedThreadId);
            try { mutation(); }
            finally { Interlocked.Exchange(ref ownedAdmission, 0); }
        }

        private void ObserveMutation()
        {
            if (Environment.CurrentManagedThreadId == Volatile.Read(ref ownedThread) &&
                Interlocked.CompareExchange(ref ownedAdmission, 0, 1) == 1) return;
            OnExternalMutation?.Invoke();
        }

        protected override void InsertItem(int index, LocalTaskItemViewModel item)
        { ObserveMutation(); base.InsertItem(index, item); }

        protected override void SetItem(int index, LocalTaskItemViewModel item)
        { ObserveMutation(); base.SetItem(index, item); }

        protected override void RemoveItem(int index)
        { ObserveMutation(); base.RemoveItem(index); }

        protected override void MoveItem(int oldIndex, int newIndex)
        { ObserveMutation(); base.MoveItem(oldIndex, newIndex); }

        protected override void ClearItems()
        { ObserveMutation(); base.ClearItems(); }
    }

    private void MarkExternalTaskListMutation()
    {
        if (disposed) return;
        Interlocked.Increment(ref localTaskListMutationRevision);
        Volatile.Write(ref taskListViewNeedsReview, true);
        Volatile.Write(ref taskListQueryNeedsRefresh, true);
        // CollectionChanged is raised by ObservableCollection after mutation;
        // the existing companion listener then publishes the held state.
    }
    // A fresh explicit New/verified From Mail editor is independent of a
    // partially refreshed list. A stale selected-row editor is never inferred
    // to be new merely because its row backing was cleared.
    private long taskListIndependentNewEditorEpoch = -1;

    private bool AdmitIndependentNewTaskEditor()
    {
        if (!IsCurrentLocalTaskEditorActor || selectedLocalTask is not null ||
            !isLocalTaskEditorOpen || localTaskEditorViewNeedsReview) return false;
        var epoch = localTaskEditorEpoch;
        var intent = localTaskEditorIntentRevision;
        taskListIndependentNewEditorEpoch = epoch;
        try { OnPropertyChanged(nameof(CanSaveLocalTask)); }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (epoch == localTaskEditorEpoch &&
                intent == localTaskEditorIntentRevision &&
                taskListIndependentNewEditorEpoch == epoch)
                localTaskEditorViewNeedsReview = true;
            return false;
        }
        return IsCurrentLocalTaskEditorActor &&
            epoch == localTaskEditorEpoch &&
            intent == localTaskEditorIntentRevision &&
            taskListIndependentNewEditorEpoch == epoch;
    }
    private readonly HashSet<string> taskListQueryNotificationDebt =
        new(StringComparer.Ordinal);

    public string LocalTaskSearchText
    {
        get => localTaskSearchText;
        set => SetTaskListQueryField(ref localTaskSearchText, value ?? string.Empty,
            nameof(LocalTaskSearchText), () => localTaskSearchText,
            OnLocalTaskSearchTextChanged);
    }

    public bool IncludeClosedLocalTasks
    {
        get => includeClosedLocalTasks;
        set => SetTaskListQueryField(ref includeClosedLocalTasks, value,
            nameof(IncludeClosedLocalTasks), () => includeClosedLocalTasks,
            OnIncludeClosedLocalTasksChanged);
    }

    private void SetTaskListQueryField<T>(ref T field, T value, string property,
        Func<T> readCurrent, Action<T> changed, Func<bool>? externalOwner = null)
    {
        if (HasJournalTaskWorkspace || !IsCurrentLocalTaskEditorActor || !OwnsTaskListExternalOwner(externalOwner)) return;
        var equal = EqualityComparer<T>.Default.Equals(field, value);
        if (equal && (!taskListQueryPrechangeAssignments.TryGetValue(property, out var changingAssignment) ||
            changingAssignment != GetTaskListQueryAssignment(property))) return;
        var fieldAssignment = NextTaskListQueryAssignment(property);
        bool OwnsFieldAssignment() => fieldAssignment == GetTaskListQueryAssignment(property);
        var intent = AdvanceTaskListQueryIntent();
        if (!equal)
        {
            try
            {
                var hadPrevious = taskListQueryPrechangeAssignments.TryGetValue(property, out var previousAssignment);
                taskListQueryPrechangeAssignments[property] = fieldAssignment;
                try { OnPropertyChanging(property); }
                finally
                {
                    if (taskListQueryPrechangeAssignments.TryGetValue(property, out var activeAssignment) &&
                        activeAssignment == fieldAssignment)
                    {
                        if (hadPrevious) taskListQueryPrechangeAssignments[property] = previousAssignment;
                        else taskListQueryPrechangeAssignments.Remove(property);
                    }
                }
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                bool OwnsHold() => IsCurrentLocalTaskEditorActor &&
                    intent == taskListQueryRevision && OwnsTaskListExternalOwner(externalOwner);
                if (!OwnsHold()) return;
                taskListViewNeedsReview = true;
                companionLoadedAtUtc.Remove(CompanionRailKind.Tasks);
                _ = TasksLoading.TrySetErrorOwned(
                    "Task query change was interrupted. Refresh Tasks before using list actions.",
                    OwnsHold);
                try { if (OwnsHold()) NotifyTasksCompanionChanged(); }
                catch (Exception notificationError) when (
                    notificationError is not OutOfMemoryException)
                { /* The private list-action gate stays held. */ }
                return;
            }
        }
        if (!IsCurrentLocalTaskEditorActor || intent != taskListQueryRevision || !OwnsFieldAssignment() ||
            !OwnsTaskListExternalOwner(externalOwner)) return;
        field = value;
        // A read can be started reentrantly by PropertyChanging while the
        // field still contains the old query. Revoke that read after storage.
        var storedIntent = AdvanceTaskListQueryIntent();
        taskListQueryNeedsRefresh = true;
        companionLoadedAtUtc.Remove(CompanionRailKind.Tasks);
        bool OwnsStored() => IsCurrentLocalTaskEditorActor &&
            storedIntent == taskListQueryRevision && OwnsTaskListExternalOwner(externalOwner) &&
            EqualityComparer<T>.Default.Equals(readCurrent(), value);
        _ = TasksLoading.TrySetReadyOwned(
            "Task query changed. Run Search or Refresh to verify the list.",
            OwnsStored);
        // A nested change to a different query field must not hide this
        // field's actual storage event. Only the current value controls its
        // raw binding notification; the aggregate query owner controls reads.
        if (!IsCurrentLocalTaskEditorActor ||
            !EqualityComparer<T>.Default.Equals(field, value)) return;
        try { changed(value); }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (OwnsFieldAssignment() &&
                EqualityComparer<T>.Default.Equals(field, value))
                taskListViewNeedsReview = true;
        }
        // The admitted equal choice revokes the older intent and refreshes through
        // the original owner, without emitting a fictitious raw storage notification.
        if (equal) return;
        if (!IsCurrentLocalTaskEditorActor ||
            !EqualityComparer<T>.Default.Equals(field, value)) return;
        try
        {
            OnPropertyChanged(property);
            if (property == nameof(IncludeClosedLocalTasks) &&
                EqualityComparer<T>.Default.Equals(field, value))
                NotifyTasksCompanionChanged();
            if (OwnsFieldAssignment() &&
                EqualityComparer<T>.Default.Equals(field, value))
                taskListQueryNotificationDebt.Remove(property);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            taskListQueryNotificationDebt.Add(property);
            if (OwnsFieldAssignment() &&
                EqualityComparer<T>.Default.Equals(field, value))
                taskListViewNeedsReview = true;
        }
    }

    private long NextTaskListQueryAssignment(string property) => property switch
    {
        nameof(LocalTaskSearchText) => checked(++taskListSearchAssignmentRevision),
        nameof(IncludeClosedLocalTasks) => checked(++taskListClosedAssignmentRevision),
        nameof(SelectedLocalTaskView) => checked(++taskListViewAssignmentRevision),
        nameof(LocalTaskPriorityFilter) => checked(++taskListPriorityAssignmentRevision),
        nameof(LocalTaskListFilter) => checked(++taskListNamedAssignmentRevision),
        nameof(LocalTaskCalendarDayCaption) => checked(++taskListCalendarDayAssignmentRevision),
        _ => throw new ArgumentException("Unknown task query field.", nameof(property))
    };

    private long GetTaskListQueryAssignment(string property) => property switch
    {
        nameof(LocalTaskSearchText) => taskListSearchAssignmentRevision,
        nameof(IncludeClosedLocalTasks) => taskListClosedAssignmentRevision,
        nameof(SelectedLocalTaskView) => taskListViewAssignmentRevision,
        nameof(LocalTaskPriorityFilter) => taskListPriorityAssignmentRevision,
        nameof(LocalTaskListFilter) => taskListNamedAssignmentRevision,
        nameof(LocalTaskCalendarDayCaption) => taskListCalendarDayAssignmentRevision,
        _ => throw new ArgumentException("Unknown task query field.", nameof(property))
    };

    private sealed record TaskListReadSnapshot(
        long ReadRevision,
        long QueryRevision,
        string SearchText,
        bool IncludeClosed,
        string WorkspaceView,
        LocalTaskPriority? Priority,
        LocalTaskQuery Query,
        int Offset,
        bool Reset,
        long ListMutationRevision,
        long EditorIntent,
        long EditorEpoch,
        LocalTaskItemViewModel? Selection,
        string? SelectedId,
        Func<bool>? ExternalOwner)
    {
        public LocalTaskListFilter? List { get; init; }
        public JournalTaskWorkspaceContext? LinkedWorkspace { get; init; }
        public LocalTaskReference? SelectionReference { get; init; }
        public Func<bool>? ExactRouteCurrent { get; init; }
    }

    private static bool OwnsTaskListExternalOwner(Func<bool>? owner)
    {
        try { return owner?.Invoke() != false; }
        catch (Exception error) when (error is not OutOfMemoryException)
        { return false; }
    }

    private async Task<bool> StartOwnedLocalTaskListReadAsync(
        bool reset, CancellationToken cancellationToken, Func<bool>? applyIf,
        LocalTaskReference? selectionReference = null, Func<bool>? beforeReadAdmission = null)
    {
        if (statusPresentationActor is { IsCurrentActor: false })
        {
            var handoff = localTaskSourceCaptureHandoff;
            if (handoff is null) return false;
            Task<bool>? started = null;
            StatusActorSubmission admission;
            try
            {
                admission = handoff.TrySubmit(() =>
                {
                    if (!disposed && !localTaskSourceCaptureClosed)
                        started = StartTaskListReadOnActor(reset, cancellationToken, applyIf, selectionReference, beforeReadAdmission);
                });
            }
            catch (Exception error) when (error is not OutOfMemoryException) { return false; }
            if (admission.Admission != StatusActorAdmission.Accepted || admission.Receipt is null)
                return false;
            try
            {
                if (await admission.Receipt.Settlement != StatusActorTurnOutcome.Completed)
                    return false;
            }
            catch (Exception error) when (error is not OutOfMemoryException) { return false; }
            return started is not null && await started;
        }
        if (!IsCurrentLocalTaskEditorActor) return false;
        return await StartTaskListReadOnActor(reset, cancellationToken, applyIf, selectionReference, beforeReadAdmission);
    }

    private Task<bool> StartTaskListReadOnActor(
        bool reset, CancellationToken cancellationToken, Func<bool>? applyIf,
        LocalTaskReference? selectionReference = null, Func<bool>? beforeReadAdmission = null,
        JournalTaskSaveRevalidation? linkedSave = null)
    {
        if (!CanAdmitTaskSourceCaptureActor || !EnsureLocalTaskActorHandoff() ||
            cancellationToken.IsCancellationRequested ||
            !OwnsTaskListExternalOwner(applyIf)) return Task.FromResult(false);
        if (!reset && (taskListQueryNeedsRefresh || taskListViewNeedsReview))
            return Task.FromResult(false);
        if (IsLocalTaskEditorDirty())
        {
            _ = SetLocalTaskFeedback(
                "Task edits retained; save or close the editor before refreshing the list.",
                () => IsCurrentLocalTaskEditorActor);
            return Task.FromResult(false);
        }

        // Consume the caller's original pre-read witness exactly here. The
        // original read snapshot below owns its later known postimages.
        if (!OwnsTaskListExternalOwner(beforeReadAdmission)) return Task.FromResult(false);
        var queryRevision = taskListQueryRevision;
        var searchText = LocalTaskSearchText.Trim();
        var includeClosed = IncludeClosedLocalTasks;
        var workspaceView = SelectedLocalTaskView;
        var priority = LocalTaskPriorityFilter;
        var list = LocalTaskListFilter;
        var day = localTaskCalendarDay;
        LocalTaskQuery query;
        try
        {
            if (journalTaskWorkspace is { } linked &&
                (!ReferenceEquals(linked.Store,localTaskStore) || !linked.PriorFiltersCurrent()))
                throw new InvalidOperationException("The linked task query context changed.");
            query = reset
                ? journalTaskWorkspace is { } context
                    ? new LocalTaskQuery(IncludeClosed: true)
                        { ExactReference = LocalTaskReferenceIdentity.Capture(context.Reference) }
                    : CaptureLocalTaskWorkspaceQuery(searchText, includeClosed,
                        workspaceView, priority, list, cancellationToken, day)
                : taskListVerifiedQuery ?? throw new InvalidOperationException(
                    "No verified task page is available.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        { return Task.FromResult(false); }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            bool OwnsHold() => IsCurrentLocalTaskEditorActor && !localTaskSourceCaptureClosed &&
                queryRevision == taskListQueryRevision;
            if (!OwnsHold()) return Task.FromResult(false);
            taskListViewNeedsReview = true;
            companionLoadedAtUtc.Remove(CompanionRailKind.Tasks);
            _ = TasksLoading.TrySetErrorOwned(
                HasJournalTaskWorkspace ? ShellLocalization["tasks.linked.pending"].Text :
                    "The task date view could not be resolved. Review the device date/time zone and refresh Tasks.",
                OwnsHold);
            if (OwnsHold()) NotifyTasksCompanionChanged(OwnsHold);
            return Task.FromResult(false);
        }
        var snapshot = new TaskListReadSnapshot(0, queryRevision,
            searchText, includeClosed, workspaceView, priority, query,
            reset ? 0 : taskListDatabaseOffset, reset,
            Interlocked.Read(ref localTaskListMutationRevision),
            localTaskEditorIntentRevision, localTaskEditorEpoch,
            SelectedLocalTask, SelectedLocalTask?.Id, applyIf)
        {
            List = list, LinkedWorkspace = journalTaskWorkspace,
            SelectionReference = selectionReference is null ? null : LocalTaskReferenceIdentity.Capture(selectionReference)
        };
        if (query.ExactReference is not null)
        {
            // The temporary filter may remain in this VM, like other raw
            // filters. This particular read still owns its exact route input.
            var actor = statusPresentationActor; var store = localTaskStore;
            var navigation = selectedNavigationItem; var companion = selectedCompanionItem;
            var navigationIntent = filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedNavigationItem];
            var companionIntent = filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedCompanionItem];
            snapshot = snapshot with { ExactRouteCurrent = () =>
                ReferenceEquals(statusPresentationActor,actor) && ReferenceEquals(localTaskStore,store) &&
                ReferenceEquals(selectedNavigationItem,navigation) && ReferenceEquals(selectedCompanionItem,companion) &&
                navigationIntent == filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedNavigationItem] &&
                companionIntent == filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedCompanionItem] };
        }

        CancellationTokenSource source = null!;
        CancellationTokenSource? previous = null;
        TaskCompletionSource<bool> settlement = null!;
        long revision = 0;
        var capacityHeld = false;
        lock (taskListReadGate)
        {
            if (localTaskSourceCaptureClosed || disposed) return Task.FromResult(false);
            if (taskListReadActiveCount >= 2)
            {
                capacityHeld = true;
                // The newest user attempt is real intent even though no third
                // storage producer may be admitted. Revoke the prior result.
                revision = checked(++taskListReadRevision);
                previous = taskListReadCancellation;
                taskListViewNeedsReview = true;
                companionLoadedAtUtc.Remove(CompanionRailKind.Tasks);
            }
            else
            {
                try
                {
                    source = CancellationTokenSource.CreateLinkedTokenSource(
                        cancellationToken, startupLifetimeCancellation.Token);
                }
                catch (Exception error) when (error is not OutOfMemoryException)
                { return Task.FromResult(false); }
                revision = checked(++taskListReadRevision);
                previous = taskListReadCancellation;
                taskListReadCancellation = source;
                settlement = new(TaskCreationOptions.RunContinuationsAsynchronously);
                taskListReadSettlement = settlement;
                taskListActiveSettlements.Add(settlement.Task);
                taskListReadActiveCount++;
            }
        }
        if (capacityHeld)
        {
            try { previous?.Cancel(); }
            catch (Exception error) when (error is not OutOfMemoryException)
            { /* Both older producers remain in the close join and stale gate. */ }
            bool OwnsCapacityHold() => IsCurrentLocalTaskEditorActor &&
                snapshot.QueryRevision == taskListQueryRevision &&
                revision == Volatile.Read(ref taskListReadRevision) &&
                !localTaskSourceCaptureClosed;
            if (!OwnsCapacityHold()) return Task.FromResult(false);
            _ = TasksLoading.TrySetErrorOwned(
                "Earlier task reads are still settling. Retry Search or Refresh shortly.",
                OwnsCapacityHold);
            try { if (OwnsCapacityHold()) NotifyTasksCompanionChanged(); }
            catch (Exception error) when (error is not OutOfMemoryException)
            { /* The private list-action gate stays held. */ }
            return Task.FromResult(false);
        }
        snapshot = snapshot with { ReadRevision = revision };
        taskListViewNeedsReview = true;
        companionLoadedAtUtc.Remove(CompanionRailKind.Tasks);
        // A cancellation callback may invoke a newer read. The newly admitted
        // read must recheck its exact revision before any observable status.
        try { previous?.Cancel(); }
        catch (Exception error) when (error is not OutOfMemoryException)
        { /* The old producer still belongs to the close join and stale gate. */ }
        bool Owns() => OwnsTaskListRead(snapshot) && !source.IsCancellationRequested;
        if (!Owns())
        {
            Retire();
            return Task.FromResult(false);
        }
        LoadingStateTransitionReceipt loading;
        try
        {
            loading = TasksLoading.TrySetLoadingOwned(
                snapshot.Reset ? "Loading local tasks..." : "Loading more local tasks...", Owns);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            taskListViewNeedsReview = true;
            Retire();
            return Task.FromResult(false);
        }
        if (!loading.ViewConfirmed || !Owns())
        {
            if (loading.StorageCommitted && Owns()) taskListViewNeedsReview = true;
            Retire();
            return Task.FromResult(false);
        }
        return ReadAsync();

        async Task<bool> ReadAsync()
        {
            TaskListPublicationReceipt? candidate = null;
            var publicationConfirmed = false;
            try
            {
                LocalTaskWorkspacePage? workspace = null;
                var page = localTaskStore is ILocalTaskListStore lists
                    ? (workspace = await lists.SearchTaskListsAsync(snapshot.Query,
                        new PageRequest(snapshot.Offset, LocalTaskPageSize), source.Token)).Tasks
                    : await localTaskStore.SearchAsync(snapshot.Query,
                        new PageRequest(snapshot.Offset, LocalTaskPageSize), source.Token);
                ValidateExactLocalTaskPage(snapshot.Query,page);
                var confirmed = false;
                var turn = await PublishTaskSourceCaptureAsync(() =>
                {
                    confirmed = ProjectTaskListRead(snapshot,page,workspace?.Lists,source.Token,linkedSave);
                    if (confirmed)
                    {
                        candidate = new(snapshot,selectedLocalTask,selectedLocalTask?.Item,statusPresentationActor,
                            localTaskEditorIntentRevision,localTaskEditorEpoch,Interlocked.Read(ref localTaskListMutationRevision));
                        if (linkedSave is not null)
                        {
                            // Provisional correspondence only: retirement has
                            // not returned and actions remain held for this caller.
                            linkedSave.Projection = candidate;
                            linkedSave.ProjectedOwner = CaptureLocalTaskUnfinishedOwner();
                        }
                    }
                });
                publicationConfirmed = turn && confirmed;
                return publicationConfirmed;
            }
            catch (OperationCanceledException) when (source.IsCancellationRequested)
            { return false; }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                var detail = DescribeLocalTaskStorageHold(error) ??
                    "Local tasks could not be loaded. Review local storage and refresh Tasks.";
                _ = await PublishTaskSourceCaptureAsync(() =>
                {
                    if (!Owns()) return;
                    var errorState = TasksLoading.TrySetErrorOwned(detail, Owns);
                    if (!errorState.ViewConfirmed && errorState.StorageCommitted)
                        taskListViewNeedsReview = true;
                    if (Owns()) _ = SetLocalTaskFeedback(detail, Owns);
                    if (Owns()) NotifyTasksCompanionChanged();
                });
                return false;
            }
            finally
            {
                Retire(); // A failed original physical finally never issues this observation.
                if (publicationConfirmed && candidate is not null && OwnsTaskListPublication(candidate))
                    taskListLastPublication = candidate;
            }
        }

        void Retire()
        {
            Exception? cleanupError = null;
            try
            {
                source.Dispose();
            }
            catch (Exception error)
            { cleanupError = error; }
            lock (taskListReadGate)
            {
                if (ReferenceEquals(taskListReadSettlement, settlement))
                {
                    taskListReadSettlement = null;
                    taskListReadCancellation = null;
                }
                taskListReadActiveCount--;
                if (cleanupError is null) settlement.TrySetResult(true);
                else settlement.TrySetException(cleanupError);
                taskListActiveSettlements.Remove(settlement.Task);
            }
            if (cleanupError is not null)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(cleanupError).Throw();
        }
    }

    private bool OwnsTaskListRead(TaskListReadSnapshot snapshot) =>
        IsCurrentLocalTaskEditorActor &&
        !localTaskSourceCaptureClosed &&
        snapshot.ReadRevision == Volatile.Read(ref taskListReadRevision) &&
        snapshot.QueryRevision == taskListQueryRevision &&
        ReferenceEquals(snapshot.LinkedWorkspace,journalTaskWorkspace) &&
        OwnsTaskListExternalOwner(snapshot.ExactRouteCurrent) &&
        string.Equals(snapshot.SearchText, LocalTaskSearchText.Trim(), StringComparison.Ordinal) &&
        snapshot.IncludeClosed == IncludeClosedLocalTasks &&
        snapshot.Priority == LocalTaskPriorityFilter && Equals(snapshot.List, LocalTaskListFilter) &&
        string.Equals(snapshot.WorkspaceView, SelectedLocalTaskView, StringComparison.Ordinal) &&
        (snapshot.Reset || ReferenceEquals(snapshot.Query, taskListVerifiedQuery)) &&
        snapshot.ListMutationRevision == Interlocked.Read(ref localTaskListMutationRevision) &&
        snapshot.EditorIntent == localTaskEditorIntentRevision &&
        snapshot.EditorEpoch == localTaskEditorEpoch &&
        ReferenceEquals(snapshot.Selection, SelectedLocalTask) &&
        !IsLocalTaskEditorDirty() &&
        OwnsTaskListExternalOwner(snapshot.ExternalOwner);

    private static void ValidateExactLocalTaskPage(LocalTaskQuery query, PageResult<LocalTaskItem> page)
    {
        if (query.ExactReference is not { } supplied) return;
        var exact = LocalTaskReferenceIdentity.Capture(supplied);
        if (page.Offset != 0 || page.Total is < 0 or > 1 || page.HasMore ||
            page.Items.Count != page.Total || page.Items.Any(item => !LocalTaskReferenceIdentity.Matches(exact,item)))
            throw new InvalidDataException("The exact linked task page could not be verified.");
    }

    private bool ProjectTaskListRead(TaskListReadSnapshot snapshot,
        PageResult<LocalTaskItem> page, IReadOnlyList<LocalTaskList>? lists, CancellationToken token,
        JournalTaskSaveRevalidation? linkedSave = null)
    {
        if (token.IsCancellationRequested || !OwnsTaskListRead(snapshot)) return false;
        ValidateExactLocalTaskPage(snapshot.Query,page);
        var listRevision = Interlocked.Increment(ref localTaskListMutationRevision);
        taskListViewNeedsReview = true;
        var projectedEditorIntent = snapshot.EditorIntent;
        var projectedEditorEpoch = snapshot.EditorEpoch;
        bool Incomplete()
        {
            if (snapshot.ReadRevision == Volatile.Read(ref taskListReadRevision))
            {
                taskListViewNeedsReview = true;
                bool OwnsHold() => IsCurrentLocalTaskEditorActor &&
                    !localTaskSourceCaptureClosed &&
                    snapshot.ReadRevision == Volatile.Read(ref taskListReadRevision);
                _ = TasksLoading.TrySetErrorOwned(
                    "Task list view was interrupted. Refresh Tasks before using list actions.",
                    OwnsHold);
                try { if (OwnsHold()) NotifyTasksCompanionChanged(); }
                catch (Exception error) when (error is not OutOfMemoryException)
                { /* The private list-action gate remains held. */ }
            }
            return false;
        }
        bool OwnsProjection() => IsCurrentLocalTaskEditorActor &&
            !token.IsCancellationRequested &&
            !localTaskSourceCaptureClosed &&
            snapshot.ReadRevision == Volatile.Read(ref taskListReadRevision) &&
            snapshot.QueryRevision == taskListQueryRevision &&
            ReferenceEquals(snapshot.LinkedWorkspace,journalTaskWorkspace) &&
            OwnsTaskListExternalOwner(snapshot.ExactRouteCurrent) &&
            string.Equals(snapshot.WorkspaceView, SelectedLocalTaskView, StringComparison.Ordinal) &&
            snapshot.Priority == LocalTaskPriorityFilter && Equals(snapshot.List, LocalTaskListFilter) &&
            projectedEditorIntent == localTaskEditorIntentRevision &&
            projectedEditorEpoch == localTaskEditorEpoch &&
            listRevision == Interlocked.Read(ref localTaskListMutationRevision) &&
            OwnsTaskListExternalOwner(snapshot.ExternalOwner);
        if (!TryProjectLocalTaskCatalogue(lists, OwnsProjection)) return Incomplete();
        var priorSuppression = suppressLocalTaskSelectionChanged;
        suppressLocalTaskSelectionChanged = true;
        try
        {
            if (snapshot.Reset)
                ((TaskListTrackedCollection)LocalTasks).MutateOwned(LocalTasks.Clear);
            if (!OwnsProjection()) return Incomplete();
            foreach (var item in page.Items)
            {
                var view = new LocalTaskItemViewModel(item, ShellLocalization);
                ((TaskListTrackedCollection)LocalTasks).MutateOwned(() => LocalTasks.Add(view));
                if (!OwnsProjection()) return Incomplete();
            }
            var required = snapshot.Query.ExactReference ?? snapshot.SelectionReference;
            var next = required is not null
                ? LocalTasks.FirstOrDefault(item => LocalTaskReferenceIdentity.Matches(required,item.Item))
                : LocalTasks.FirstOrDefault(item =>
                    string.Equals(item.Id, snapshot.SelectedId, StringComparison.OrdinalIgnoreCase));
            if (!ReferenceEquals(selectedLocalTask, next))
            {
                OnPropertyChanging(nameof(SelectedLocalTask));
                if (!OwnsProjection()) return Incomplete();
                selectedLocalTask = next;
            }
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        { return Incomplete(); }
        finally { suppressLocalTaskSelectionChanged = priorSuppression; }
        if (!OwnsProjection()) return Incomplete();
        try
        {
            if (!ReferenceEquals(snapshot.Selection, selectedLocalTask))
            {
                OnPropertyChanged(nameof(SelectedLocalTask));
                if (!OwnsProjection() || !OnSelectedLocalTaskChanged(selectedLocalTask))
                    return Incomplete();
                projectedEditorIntent = localTaskEditorIntentRevision;
                projectedEditorEpoch = localTaskEditorEpoch;
            }
            if (!OwnsProjection()) return Incomplete();
            localTaskTotal = page.Total;
            taskListDatabaseOffset = checked(snapshot.Offset + page.Items.Count);
            var detail = $"{LocalTasks.Count.ToString(CultureInfo.InvariantCulture)} of " +
                $"{localTaskTotal.ToString(CultureInfo.InvariantCulture)} task(s)";
            var loading = TasksLoading.TrySetReadyOwned(detail, OwnsProjection);
            if (!loading.ViewConfirmed || !OwnsProjection()) return Incomplete();
            foreach (var property in taskListQueryNotificationDebt.ToArray())
            {
                var fieldAssignment = GetTaskListQueryAssignment(property);
                OnPropertyChanged(property);
                if (fieldAssignment == GetTaskListQueryAssignment(property))
                    taskListQueryNotificationDebt.Remove(property);
                if (!OwnsProjection()) return Incomplete();
            }
            // This optional Save consumer needs the actual read's retirement
            // return before its provisional page may grant list actions.
            taskListViewNeedsReview = linkedSave is not null;
            taskListQueryNeedsRefresh = false;
            taskListVerifiedQuery = snapshot.Query;
            NotifyTasksCompanionChanged();
            if (!OwnsProjection())
                return false;
            companionLoadedAtUtc[CompanionRailKind.Tasks] = DateTimeOffset.UtcNow;
            return true;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            return Incomplete();
        }
    }
}
