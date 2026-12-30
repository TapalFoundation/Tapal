using CommunityToolkit.Mvvm.Input;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.App.Services;

namespace Tapal.App.ViewModels;

public sealed record LocalTaskListOptionViewModel(string? Id, LocalTaskListFilter? Filter, string Label);

public sealed partial class MainWindowViewModel
{
    private IReadOnlyList<LocalTaskList> localTaskLists = Array.Empty<LocalTaskList>();
    private bool localTaskListCatalogueConfirmed;
    private long localTaskCatalogueRevision;
    private LocalTaskListFilter? localTaskListFilter;
    private string? selectedLocalTaskListId;
    private string localTaskListName = string.Empty;
    private string? localTaskListCreationOperationId;
    private long localTaskListActionRevision;
    private int localTaskListRemoveReviewDepth;
    private LocalTaskListRemoveRequest? localTaskListRemoveRequest;
    private LocalTaskListEffectReceipt? localTaskListEffectReceipt;
    private IReadOnlyList<LocalTaskListOptionViewModel>? localTaskListChoices, localTaskListFilterChoices;

    public LocalTaskListFilter? LocalTaskListFilter
    {
        get => localTaskListFilter;
        set
        {
            if (!CanSwitchLocalTaskView || localTaskStore is not ILocalTaskListStore ||
                value?.ListId is { } id && !LocalTaskListPolicy.IsId(id)) return;
            SetTaskListQueryField(ref localTaskListFilter, value, nameof(LocalTaskListFilter),
                () => localTaskListFilter, OnLocalTaskListFilterChanged);
        }
    }
    public string? SelectedLocalTaskListId
    {
        get => selectedLocalTaskListId;
        set
        {
            if (value is { } id && (!localTaskListCatalogueConfirmed || !LocalTaskListPolicy.IsId(id) ||
                !localTaskLists.Any(list => list.Id == id))) return;
            SetLocalTaskEditorField(ref selectedLocalTaskListId, value, nameof(SelectedLocalTaskListId));
        }
    }
    public int MaximumLocalTaskListNameLength => LocalTaskListPolicy.MaximumNameLength;

    public string LocalTaskListName
    {
        get => localTaskListName;
        set => SetLocalTaskEditorField(ref localTaskListName, value ?? string.Empty, nameof(LocalTaskListName),
            _ => localTaskListCreationOperationId = null);
    }
    public IReadOnlyList<LocalTaskListOptionViewModel> LocalTaskListChoices
    { get { EnsureLocalTaskListChoices(); return localTaskListChoices!; } }
    public IReadOnlyList<LocalTaskListOptionViewModel> LocalTaskListFilterChoices
    { get { EnsureLocalTaskListChoices(); return localTaskListFilterChoices!; } }
    public bool CanManageLocalTaskLists => localTaskStore is ILocalTaskListStore && CanSwitchLocalTaskView &&
        localTaskListCatalogueConfirmed && !taskListViewNeedsReview && !taskListQueryNeedsRefresh &&
        filesSurfaceTransitionDepth == 0 && !filesSurfaceAdmissionFaulted &&
        IsLocalTaskEditorActionAvailable();
    private bool HasValidLocalTaskListName => LocalTaskListPolicy.IsName(localTaskListName.Trim());
    private LocalTaskList? SelectedNamedTaskList => localTaskListFilter?.ListId is { } id
        ? localTaskLists.SingleOrDefault(list => list.Id == id) : null;
    public bool CanCreateLocalTaskList => CanManageLocalTaskLists && HasValidLocalTaskListName;
    public bool CanRenameLocalTaskList => CanCreateLocalTaskList && SelectedNamedTaskList is not null;
    public bool CanReviewRemoveLocalTaskList => CanManageLocalTaskLists && SelectedNamedTaskList is not null &&
        localTaskListRemoveReviewDepth == 0;
    public bool IsLocalTaskListRemoveReviewOpen => localTaskListRemoveRequest is not null;
    public bool CanConfirmRemoveLocalTaskList => CanManageLocalTaskLists && localTaskListRemoveReviewDepth == 0 &&
        localTaskListRemoveRequest is { } request && OwnsLocalTaskListContext(request.Context, null) &&
        Equals(SelectedNamedTaskList, request.Expected);

    private void EnsureLocalTaskListChoices()
    {
        if (localTaskListChoices is not null) return;
        var choices = new List<LocalTaskListOptionViewModel>
            { new(null, new(null), ShellLocalization["tasks.lists.none"].Text) };
        choices.AddRange(localTaskLists.OrderBy(list => list.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(list => list.Id, StringComparer.Ordinal).Select(list => new LocalTaskListOptionViewModel(list.Id, new(list.Id), list.Name)));
        localTaskListChoices = choices.AsReadOnly();
        var filters = new List<LocalTaskListOptionViewModel> { new(null, null, ShellLocalization["tasks.lists.all"].Text) };
        filters.AddRange(choices);
        if (localTaskListFilter?.ListId is { } missing && !localTaskLists.Any(list => list.Id == missing))
            filters.Add(new(missing, localTaskListFilter, ShellLocalization["tasks.lists.unavailable"].Text));
        localTaskListFilterChoices = filters.AsReadOnly();
    }
    private bool TryProjectLocalTaskCatalogue(IReadOnlyList<LocalTaskList>? lists, Func<bool> stillOwns)
    {
        if (!stillOwns()) return false;
        if (lists is null) { localTaskListCatalogueConfirmed = false; return stillOwns(); }
        if (localTaskLists.SequenceEqual(lists) && localTaskListCatalogueConfirmed) return stillOwns();
        OnPropertyChanging(nameof(LocalTaskListChoices)); if (!stillOwns()) return false;
        OnPropertyChanging(nameof(LocalTaskListFilterChoices)); if (!stillOwns()) return false;
        localTaskLists = lists; localTaskCatalogueRevision = checked(localTaskCatalogueRevision + 1);
        localTaskListCatalogueConfirmed = false; localTaskListChoices = null; localTaskListFilterChoices = null;
        OnPropertyChanged(nameof(LocalTaskListChoices)); if (!stillOwns()) return false;
        OnPropertyChanged(nameof(LocalTaskListFilterChoices)); if (!stillOwns()) return false;
        localTaskListCatalogueConfirmed = true;
        return stillOwns();
    }
    private bool NotifyLocalTaskListLocalization(Func<bool> stillOwns)
    {
        if (!stillOwns()) return false;
        localTaskListChoices = null; localTaskListFilterChoices = null;
        foreach (var property in new[] { nameof(LocalTaskListChoices), nameof(LocalTaskListFilterChoices) })
        { if (!stillOwns()) return false; NotifyAppearanceFieldOrMarkDebt(property, LanguageNotificationDebt); }
        return stillOwns();
    }
    private void OnLocalTaskListFilterChanged(LocalTaskListFilter? value)
    {
        var revision = taskListQueryRevision;
        bool Owns() => IsCurrentLocalTaskEditorActor && revision == taskListQueryRevision && Equals(localTaskListFilter, value);
        localTaskListChoices = null; localTaskListFilterChoices = null;
        if (!Owns()) return;
        OnPropertyChanged(nameof(LocalTaskListFilterChoices)); if (!Owns()) return;
        NotifyTasksCompanionChanged(Owns); if (Owns()) _ = SearchLocalTasksAsync();
    }
    private void NotifyLocalTaskListCommands(Func<bool>? continuation)
    {
        foreach (var command in new IRelayCommand[] { CreateLocalTaskListCommand, RenameLocalTaskListCommand,
            ReviewRemoveLocalTaskListCommand, ConfirmRemoveLocalTaskListCommand })
        { if (continuation?.Invoke() == false) return; command.NotifyCanExecuteChanged(); }
    }
    private sealed record LocalTaskListContext(long Action, long EditorIntent, long EditorEpoch, long Query,
        long Read, long Rows, long Catalogue, ShellNavigationItem Navigation, CompanionRailItemViewModel Companion,
        long NavigationIntent, long CompanionIntent);
    private sealed record LocalTaskListRemoveRequest(LocalTaskListContext Context, LocalTaskList Expected);
    private enum LocalTaskListAction { Create, Rename, Remove }
    private sealed record LocalTaskListEffectReceipt(LocalTaskListAction Kind, string ListId, long SaveAdmission);
    private LocalTaskListContext? CaptureLocalTaskListContext()
    {
        if (!CanManageLocalTaskLists || selectedNavigationItem is not { } navigation || selectedCompanionItem is not { } companion)
            return null;
        return new(checked(++localTaskListActionRevision), localTaskEditorIntentRevision, localTaskEditorEpoch, taskListQueryRevision,
            Volatile.Read(ref taskListReadRevision), Interlocked.Read(ref localTaskListMutationRevision), localTaskCatalogueRevision,
            navigation, companion, filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedNavigationItem],
            filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedCompanionItem]);
    }
    private bool OwnsLocalTaskListContext(LocalTaskListContext context, long? saveAdmission, long? read = null) =>
        CanAdmitTaskSourceCaptureActor && !localTaskSourceCaptureClosed && IsTasksInspector &&
        filesSurfaceTransitionDepth == 0 && !filesSurfaceAdmissionFaulted && context.Action == localTaskListActionRevision &&
        context.EditorIntent == localTaskEditorIntentRevision && context.EditorEpoch == localTaskEditorEpoch &&
        context.Query == taskListQueryRevision && (read ?? context.Read) == Volatile.Read(ref taskListReadRevision) &&
        context.Rows == Interlocked.Read(ref localTaskListMutationRevision) && context.Catalogue == localTaskCatalogueRevision &&
        !IsLocalTaskEditorDirty() && !localTaskEditorViewNeedsReview && !localTaskFeedbackNotificationDebt &&
        ReferenceEquals(context.Navigation, selectedNavigationItem) && ReferenceEquals(context.Companion, selectedCompanionItem) &&
        context.NavigationIntent == filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedNavigationItem] &&
        context.CompanionIntent == filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedCompanionItem] &&
        (!saveAdmission.HasValue || saveAdmission == Volatile.Read(ref localTaskSaveAdmissionRevision));

    [RelayCommand(CanExecute = nameof(CanCreateLocalTaskList))]
    private Task CreateLocalTaskListAsync() => RunLocalTaskListChangeAsync(LocalTaskListAction.Create, null);
    [RelayCommand(CanExecute = nameof(CanRenameLocalTaskList))]
    private Task RenameLocalTaskListAsync() => RunLocalTaskListChangeAsync(LocalTaskListAction.Rename, SelectedNamedTaskList);
    [RelayCommand(CanExecute = nameof(CanReviewRemoveLocalTaskList))]
    private void ReviewRemoveLocalTaskList()
    {
        if (localTaskListRemoveReviewDepth != 0 || SelectedNamedTaskList is not { } expected || CaptureLocalTaskListContext() is not { } context) return;
        localTaskListRemoveReviewDepth++;
        try
        {
            OnPropertyChanging(nameof(IsLocalTaskListRemoveReviewOpen)); if (!OwnsLocalTaskListContext(context, null)) return;
            localTaskListRemoveRequest = new(context, expected);
            OnPropertyChanged(nameof(IsLocalTaskListRemoveReviewOpen));
            if (OwnsLocalTaskListContext(context, null)) _ = SetLocalTaskFeedback(ShellLocalization["tasks.lists.remove-review"].Text,
                () => OwnsLocalTaskListContext(context, null));
        }
        finally { localTaskListRemoveReviewDepth--; NotifyTaskWorkspaceAvailability(); }
    }
    [RelayCommand]
    private void CancelRemoveLocalTaskList()
    {
        if (!IsCurrentLocalTaskEditorActor || localTaskListRemoveReviewDepth != 0) return;
        localTaskListActionRevision = checked(localTaskListActionRevision + 1);
        localTaskListRemoveRequest = null; OnPropertyChanged(nameof(IsLocalTaskListRemoveReviewOpen)); NotifyTaskWorkspaceAvailability();
    }
    [RelayCommand(CanExecute = nameof(CanConfirmRemoveLocalTaskList))]
    private Task ConfirmRemoveLocalTaskListAsync()
    {
        if (!CanConfirmRemoveLocalTaskList || localTaskListRemoveRequest is not { } request) return Task.CompletedTask;
        return RunLocalTaskListChangeAsync(LocalTaskListAction.Remove, request.Expected, request.Context);
    }
    private async Task RunLocalTaskListChangeAsync(LocalTaskListAction kind, LocalTaskList? expected, LocalTaskListContext? reviewed = null)
    {
        var context = reviewed ?? CaptureLocalTaskListContext();
        if (context is null || !OwnsLocalTaskListContext(context, null) || localTaskStore is not ILocalTaskListStore store ||
            kind != LocalTaskListAction.Create && expected is null) return;
        var name = localTaskListName;
        var creation = kind == LocalTaskListAction.Create ? localTaskListCreationOperationId ??= Guid.NewGuid().ToString("N") : null;
        long saveAdmission = 0, heldRead = -1; LocalTaskListEffectReceipt? effect = null;
        await StartLocalTaskEditorOperation(async revision =>
        {
            saveAdmission = revision; if (!OwnsLocalTaskListContext(context, revision)) return;
            try
            {
                string id;
                if (kind == LocalTaskListAction.Create) id = (await store.CreateTaskListAsync(new(name, creation!), CancellationToken.None)).Id;
                else if (kind == LocalTaskListAction.Rename) id = (await store.RenameTaskListAsync(expected!, name, CancellationToken.None)).Id;
                else
                {
                    if (!await store.RemoveTaskListIfCurrentAsync(expected!, CancellationToken.None)) throw new LocalTaskListConflictException();
                    id = expected!.Id;
                }
                effect = new(kind, id, revision); Volatile.Write(ref localTaskListEffectReceipt, effect);
                _ = await PublishTaskSourceCaptureAsync(() =>
                {
                    if (!OwnsLocalTaskListContext(context, revision)) return;
                    heldRead = HoldTaskListForMutationReview();
                    if (!OwnsLocalTaskListContext(context, revision, heldRead)) return;
                    localTaskListCatalogueConfirmed = false; localTaskListRemoveRequest = null;
                    if (kind == LocalTaskListAction.Create && localTaskListCreationOperationId == creation) localTaskListCreationOperationId = null;
                    OnPropertyChanged(nameof(IsLocalTaskListRemoveReviewOpen));
                    _ = SetLocalTaskFeedback(ShellLocalization[kind == LocalTaskListAction.Remove ? "tasks.lists.removed" : "tasks.lists.saved"].Text,
                        () => OwnsLocalTaskListContext(context, revision, heldRead));
                });
            }
            catch (Exception error) when (IsExpectedLocalTaskException(error))
            {
                _ = await PublishTaskSourceCaptureAsync(() =>
                {
                    if (!OwnsLocalTaskListContext(context, revision)) return;
                    heldRead = HoldTaskListForMutationReview();
                    if (!OwnsLocalTaskListContext(context, revision, heldRead)) return;
                    localTaskListCatalogueConfirmed = false;
                    _ = SetLocalTaskFeedback(ShellLocalization[error is ArgumentException ? "tasks.lists.invalid-name" : "tasks.lists.held"].Text,
                        () => OwnsLocalTaskListContext(context, revision, heldRead));
                });
            }
        });
        // A confirmed effect may refresh its unchanged original route. A failed or
        // superseded operation never replays the write or adopts a newer editor.
        if (effect is not null && ReferenceEquals(effect, localTaskListEffectReceipt) && heldRead >= 0 &&
            OwnsLocalTaskListContext(context, saveAdmission, heldRead))
            _ = await LoadLocalTasksAsync(true, CancellationToken.None);
    }
}
