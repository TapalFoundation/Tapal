using CommunityToolkit.Mvvm.Input;
using System.Windows.Input;
using Innvt.Framework.Core.Lifetime;
using Innvt.Framework.Core.Localization;
using Tapal.App.Services;
using Tapal.App.Localization;
using Tapal.Core.Contracts;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private enum SavedSearchLibraryAction { Reload, Save, Delete, Rename, Duplicate, UpdateFilters }

    [RelayCommand]
    private Task RenameSelectedSavedSearchAsync() =>
        StartSavedSearchLibraryOperationAsync(SavedSearchLibraryAction.Rename, CancellationToken.None);

    [RelayCommand]
    private Task DuplicateSelectedSavedSearchAsync() =>
        StartSavedSearchLibraryOperationAsync(SavedSearchLibraryAction.Duplicate, CancellationToken.None);

    [RelayCommand]
    private Task UpdateSelectedSavedSearchFiltersAsync() =>
        StartSavedSearchLibraryOperationAsync(SavedSearchLibraryAction.UpdateFilters, CancellationToken.None);

    private string SavedSearchLibraryText(string key, TapalShellLocalizationState? captions = null) =>
        (captions ?? ShellLocalization)["mail.search."+key].Text;
    private LocalizedText SavedSearchLibraryNamedCaption(string key, string name, TapalShellLocalizationState? captions = null) =>
        (captions ?? ShellLocalization).Format("mail.search."+key,[LanguageTags.IsolateDisplaySegment(name)]);
    private string SavedSearchLibraryNamedText(string key, string name, TapalShellLocalizationState? captions = null) =>
        SavedSearchLibraryNamedCaption(key, name, captions).Text;

    // Display only: describe the immutable saved inputs, never parse them into
    // a second query or borrow the current editor's values.
    private string FormatSavedSearchDescription(SavedSearchViewModel row, TapalShellLocalizationState captions)
    {
        var parts = new List<string>();
        string NamedValue(string key, string value)
        {
            var result = SavedSearchLibraryNamedCaption("description."+key, value, captions);
            // Shared InvalidTemplate also covers a failed selected template
            // with an original fallback; it is not proof of a length cause.
            // Retain the criterion without leaking a literal {0} or changing
            // its saved value, admission, parser or query.
            return result.IsAvailable && (result.Fallback & LocalizationFallback.InvalidTemplate) == LocalizationFallback.None
                ? result.Text : SavedSearchLibraryText("description."+key+"-not-shown", captions);
        }
        void AddNamed(string key, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value)) parts.Add(NamedValue(key, value));
        }
        AddNamed("text", row.SearchText);
        AddNamed("subject", row.Subject);
        AddNamed("from", row.From);
        AddNamed("to", row.To);
        // Dates remain the saved raw input. Presentation does not reinterpret
        // them under a later regional setting or certify query acceptance.
        AddNamed("after", row.After);
        AddNamed("before", row.Before);
        if (!string.IsNullOrWhiteSpace(row.FolderId))
            parts.Add(string.IsNullOrWhiteSpace(row.FolderName)
                ? SavedSearchLibraryText("description.folder-unavailable", captions)
                : NamedValue("folder", row.FolderName));
        if (!string.IsNullOrWhiteSpace(row.LabelId))
            parts.Add(string.IsNullOrWhiteSpace(row.LabelName)
                ? SavedSearchLibraryText("description.label-unavailable", captions)
                : NamedValue("label", row.LabelName));
        if (row.UnreadOnly) parts.Add(SavedSearchLibraryText("read-state.unread", captions));
        if (row.ReadOnly) parts.Add(SavedSearchLibraryText("read-state.read", captions));
        if (row.FlaggedOnly) parts.Add(SavedSearchLibraryText("flagged.label", captions));
        if (row.DraftsOnly) parts.Add(SavedSearchLibraryText("description.drafts", captions));
        if (row.VipContactsOnly) parts.Add(SavedSearchLibraryText("vip.label", captions));
        if (row.Importance != MailSearchImportance.Any)
            parts.Add(NamedValue("importance", SearchImportanceLabel(row.Importance, captions)));
        if (row.HasAttachments) parts.Add(SavedSearchLibraryText("attachments.label", captions));
        if (row.HasOpenReminder) parts.Add(SavedSearchLibraryText("reminder.label", captions));
        if (row.IsCleanupCandidate) parts.Add(SavedSearchLibraryText("cleanup.label", captions));
        if (row.ImportedOnly) parts.Add(SavedSearchLibraryText("imported.label", captions));
        return parts.Count == 0 ? SavedSearchLibraryText("description.empty", captions)
            : string.Join(SavedSearchLibraryText("description.separator", captions), parts);
    }

    // Replace caption wrappers only. Original immutable rows, command objects
    // and their original library/currentness closures are never recreated here.
    private IReadOnlyList<SavedSearchLibraryChoiceViewModel> ReformatSavedSearchLibraryChoices(
        IReadOnlyList<SavedSearchLibraryChoiceViewModel> choices, TapalShellLocalizationState captions) =>
        choices.All(choice => ReferenceEquals(choice.DescriptionLocalization, captions)) ? choices :
        Array.AsReadOnly(choices.Select(choice => new SavedSearchLibraryChoiceViewModel(
            choice.Row, choice.SelectCommand, FormatSavedSearchDescription(choice.Row, captions), captions)).ToArray());

    private bool NotifySavedSearchDescriptionLocalization(Func<bool> stillOwns)
    {
        if (!stillOwns()) return false;
        var captions = ShellLocalization;
        var language = LocalizationCaptionRevision;
        var original = savedSearchLibraryChoices;
        bool Owns(IReadOnlyList<SavedSearchLibraryChoiceViewModel> choices) => stillOwns() &&
            ReferenceEquals(ShellLocalization, captions) && LocalizationCaptionRevision == language &&
            ReferenceEquals(savedSearchLibraryChoices, choices);
        bool Held() { MarkAppearanceNotificationDebt(LanguageNotificationDebt); return false; }
        try
        {
            var next = ReformatSavedSearchLibraryChoices(original, captions);
            if (!Owns(original)) return Held();
            if (!ReferenceEquals(original, next))
            {
                OnPropertyChanging(nameof(SavedSearchLibraryChoices));
                if (!Owns(original)) return Held();
                savedSearchLibraryChoices = next;
            }
            // A previous Changed subscriber may have failed after the vector
            // was stored. Same-locale wrappers are not a delivery receipt;
            // replay the owed original notice under this exact current owner.
            if (!Owns(next)) return Held();
            NotifyAppearanceFieldOrMarkDebt(nameof(SavedSearchLibraryChoices), LanguageNotificationDebt);
            return Owns(next) || Held();
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            MarkAppearanceNotificationDebt(LanguageNotificationDebt);
            throw;
        }
    }

    // Save and Update capture the same raw editor fields before any callback.
    // The existing schema owner alone normalizes these fields for storage.
    private SavedSearchDefinition CaptureCurrentSavedSearchFilters(
        string id, string name, SavedSearchAccountScope? accountScope) =>
        new(id, name, searchText, advancedSearchFrom, advancedSearchTo,
            advancedSearchAfter, advancedSearchBefore, selectedAdvancedSearchFolder?.FolderId,
            selectedAdvancedSearchFolder?.DisplayName, selectedAdvancedSearchLabel?.Id,
            selectedAdvancedSearchLabel?.Name, AdvancedSearchUnreadOnly,
            advancedSearchFlaggedOnly, advancedSearchHasAttachments,
            advancedSearchHasOpenReminder, advancedSearchCleanupCandidate, advancedSearchImportedOnly)
        { Subject = advancedSearchSubject, AccountScope = accountScope, ReadOnly = AdvancedSearchReadOnly, DraftsOnly = advancedSearchDraftsOnly, Importance = advancedSearchImportance, VipContactsOnly = advancedSearchVipContactsOnly };

    private sealed class SavedSearchLibraryOperation
    {
        internal required SavedSearchLibraryAction Action;
        internal required SavedSearchStore Store;
        internal required MailRefreshProjectionCollection<SavedSearchViewModel> Collection;
        internal required long RowsRevision;
        internal required SavedSearchViewModel[] Rows;
        internal required IReadOnlyList<SavedSearchDefinition> Definitions;
        internal SavedSearchDefinition? Saved;
        internal SavedSearchViewModel? Deleted;
        internal required SavedSearchViewModel? Selection;
        internal required long NameIntent;
        internal required long SearchIntent;
        internal required long CommandIntent;
        internal required long ExecutionIntent;
        internal required long FilterIntent;
        internal required long AccountIntent;
        internal required long FolderIntent;
        internal required long ViewGeneration;
        internal required long SourceIntent;
        internal required long SourceStorage;
        internal required MailboxSourceItemViewModel? Source;
        internal required long StatusIntent;
        internal bool RefreshBeforeRetry;
        internal bool Selecting;
        internal SavedSearchViewModel? NextSelection;
        internal bool ProjectingSource;
        internal bool WriteReturned;
        internal SavedSearchAccountScopeWitness? SaveAccountScope;
    }

    private readonly OperationAdmission savedSearchLibraryAdmission = new(1);
    private readonly object savedSearchLibraryCloseGate = new();
    private bool savedSearchLibraryNeedsReview = true;
    private SavedSearchViewModel[] trustedSavedSearchLibraryRows = [];
    private MailRefreshProjectionCollection<SavedSearchViewModel>? trustedSavedSearchLibraryCollection;
    private long trustedSavedSearchLibraryRowsRevision;
    private IReadOnlyList<SavedSearchLibraryChoiceViewModel> savedSearchLibraryChoices = [];
    public IReadOnlyList<SavedSearchLibraryChoiceViewModel> SavedSearchLibraryChoices => savedSearchLibraryChoices;
    private bool savedSearchLibraryClosed;
    private long savedSearchNameRevision;
    private bool saveSearchForCurrentAccount;
    public bool SaveSearchForCurrentAccount
    {
        get => saveSearchForCurrentAccount;
        set
        {
            if (statusPresentationActor is { IsCurrentActor: false })
                throw new StatusPresentationAffinityException();
            _ = TrySetMailRefreshField(ref saveSearchForCurrentAccount, value,
                nameof(SaveSearchForCurrentAccount), ref savedSearchNameRevision,
                () => savedSearchNameRevision, static () => true,
                changed: NotifySavedSearchStateChanged);
        }
    }

    public string SavedSearchSaveAccountScopeDetail => saveSearchForCurrentAccount
        ? CaptureCurrentSavedSearchAccountScope() is { } scope
            ? SavedSearchAccountScopeDetail(scope) : SavedSearchLibraryText("account.select")
        : SavedSearchLibraryText("account.workspace");

    private SavedSearchAccountScope? CaptureCurrentSavedSearchAccountScope()
    {
        if (selectedAccount is not { IsUnified: false, IsLocalArchive: false, IsLegacySampleCandidate: false } account ||
            !Accounts.Any(value => ReferenceEquals(value, account)) || account.AccountIncarnationId is not { } incarnation)
            return null;
        var scope = new SavedSearchAccountScope(account.Id, incarnation, account.Name);
        return scope.IsValid() ? scope : null;
    }
    private Task? savedSearchLibraryClose;
    private Exception? savedSearchLibraryUnexpectedFailure;

    private bool SavedSearchLibraryRequiresReview => savedSearchLibraryNeedsReview ||
        !ReferenceEquals(trustedSavedSearchLibraryCollection, SavedSearches) ||
        ((MailRefreshProjectionCollection<SavedSearchViewModel>)SavedSearches).MutationRevision != trustedSavedSearchLibraryRowsRevision;

    private IReadOnlyList<SavedSearchLibraryChoiceViewModel> CreateSavedSearchLibraryChoices(
        MailRefreshProjectionCollection<SavedSearchViewModel> collection, SavedSearchViewModel[] rows, long revision)
    {
        var store = savedSearchStore;
        var captions = ShellLocalization;
        // The actual native menu carries immutable original row parameters
        // and this library's command. It never resolves a later host or row.
        bool Owns(SavedSearchViewModel? row) => row is not null &&
            !disposed && !Volatile.Read(ref startupShutdownRequested) &&
            !Volatile.Read(ref savedSearchLibraryClosed) && !mailContentActorHandoffUnavailable &&
            (statusPresentationActor is null || statusPresentationActor.IsCurrentActor) &&
            statusPresentationActor?.IsHeadless != true && ReferenceEquals(store, savedSearchStore) &&
            ReferenceEquals(collection, SavedSearches) && revision == collection.MutationRevision &&
            rows.Any(value => ReferenceEquals(value, row)) &&
            collection.Any(value => ReferenceEquals(value, row));
        var command = new RelayCommand<SavedSearchViewModel?>(row =>
        {
            if (!Owns(row)) return;
            // One genuine user-intent setter, including an equal choice.
            // Rendering has no SelectedItem write-back channel to this setter.
            _ = SetMailSearchField(ref selectedSavedSearch, row, nameof(SelectedSavedSearch),
                savedSearchState: true, continuation: () => Owns(row));
        }, Owns);
        return Array.AsReadOnly(rows.Select(row =>
            new SavedSearchLibraryChoiceViewModel(row, command, FormatSavedSearchDescription(row, captions), captions)).ToArray());
    }

    public string SavedSearchName
    {
        get => savedSearchName;
        set
        {
            if (statusPresentationActor is { IsCurrentActor: false })
                throw new StatusPresentationAffinityException();
            _ = TrySetMailRefreshField(ref savedSearchName, value, nameof(SavedSearchName),
                ref savedSearchNameRevision, () => savedSearchNameRevision, static () => true);
        }
    }

    private Task StartSavedSearchLibraryOperationAsync(
        SavedSearchLibraryAction action, CancellationToken token)
    {
        if (disposed || Volatile.Read(ref startupShutdownRequested) || Volatile.Read(ref savedSearchLibraryClosed) ||
            mailContentActorHandoffUnavailable || statusPresentationActor is { IsCurrentActor: false } ||
            statusPresentationActor?.IsHeadless == true)
            return Task.CompletedTask;
        token.ThrowIfCancellationRequested();
        // The producer never closes over a mutable public collection or query.
        // All original rows, definitions and UI choices precede any callback.
        var collection = (MailRefreshProjectionCollection<SavedSearchViewModel>)SavedSearches;
        var rowsRevision = collection.MutationRevision;
        var rows = collection.ToArray();
        var definitions = Array.AsReadOnly(rows.Select(ToSavedSearchDefinition).ToArray());
        var name = string.IsNullOrWhiteSpace(savedSearchName)
            ? action is SavedSearchLibraryAction.Rename or SavedSearchLibraryAction.Duplicate
                ? string.Empty : SearchFilterSummary
            : savedSearchName.Trim();
        var saveAccountScope = saveSearchForCurrentAccount ? CaptureCurrentSavedSearchAccountScope() : null;
        var operation = new SavedSearchLibraryOperation
        {
            Action = action,
            Store = savedSearchStore,
            Collection = collection,
            RowsRevision = rowsRevision,
            Rows = rows,
            Definitions = definitions,
            Selection = selectedSavedSearch,
            SaveAccountScope = action == SavedSearchLibraryAction.Save ? CaptureSavedSearchAccountScope(saveAccountScope) : null,
            NameIntent = savedSearchNameRevision,
            SearchIntent = mailSearchFieldIntentRevision,
            CommandIntent = mailSearchCommandIntentRevision,
            ExecutionIntent = mailSearchExecutionIntentRevision,
            FilterIntent = activeMailboxSourceFilterIntentRevision,
            AccountIntent = selectedAccountSelectionIntentRevision,
            FolderIntent = selectedFolderSelectionIntentRevision,
            ViewGeneration = mailWorkspaceSession.ViewGeneration,
            SourceIntent = selectedMailboxSourceSetterRevision,
            SourceStorage = selectedMailboxSourceStorageRevision,
            Source = selectedMailboxSource,
            StatusIntent = Interlocked.Read(ref forwardStatusAssignmentVersion),
            RefreshBeforeRetry = action != SavedSearchLibraryAction.Reload &&
                (SavedSearchLibraryRequiresReview || rows.Length != trustedSavedSearchLibraryRows.Length ||
                 rows.Where((value, index) => !ReferenceEquals(value, trustedSavedSearchLibraryRows[index])).Any())
        };
        if (action is (SavedSearchLibraryAction.Save or SavedSearchLibraryAction.UpdateFilters) &&
            !Enum.IsDefined(advancedSearchReadState))
        {
            _ = PublishSavedSearchLibraryHeadline(operation, SavedSearchLibraryText("read-state.invalid"));
            return Task.CompletedTask;
        }
        if (!operation.RefreshBeforeRetry && action == SavedSearchLibraryAction.Save)
        {
            if (string.IsNullOrWhiteSpace(name) || name == "No search filters")
            {
                _ = PublishSavedSearchLibraryHeadline(operation, "Add search filters before saving a search");
                return Task.CompletedTask;
            }
            if (saveSearchForCurrentAccount && (saveAccountScope is null || advancedSearchImportedOnly))
            {
                _ = PublishSavedSearchLibraryHeadline(operation, SavedSearchLibraryText("account.select"));
                return Task.CompletedTask;
            }
            var saved = CaptureCurrentSavedSearchFilters(
                $"saved-search-{Guid.NewGuid():N}", name, saveAccountScope);
            operation.Saved = saved;
            var existing = definitions.FirstOrDefault(value =>
                string.Equals(value.Name, name, StringComparison.OrdinalIgnoreCase));
            operation.Definitions = Array.AsReadOnly(SavedSearchStore.Normalize(
                new[] { saved }.Concat(definitions.Where(value => !ReferenceEquals(value, existing)))).ToArray());
        }
        else if (!operation.RefreshBeforeRetry && action == SavedSearchLibraryAction.UpdateFilters)
        {
            if (operation.Selection is not { } selected || !rows.Any(value => ReferenceEquals(value, selected)))
            {
                _ = PublishSavedSearchLibraryHeadline(operation, SavedSearchLibraryText("update-select-first"));
                return Task.CompletedTask;
            }
            // Identity, name, account binding and library position belong to the
            // originally selected stored view, not the Save name/scope controls.
            var original = ToSavedSearchDefinition(selected);
            var accountScope = CaptureSavedSearchAccountScope(original.AccountScope);
            if (!OwnsSavedSearchAccountScope(accountScope))
            {
                _ = PublishSavedSearchLibraryHeadline(operation,
                    SavedSearchLibraryNamedText("account.unavailable", original.AccountScope!.DisplayName));
                return Task.CompletedTask;
            }
            operation.SaveAccountScope = accountScope;
            var saved = CaptureCurrentSavedSearchFilters(original.Id, original.Name, original.AccountScope);
            if (saved.AccountScope is not null && saved.ImportedOnly)
            {
                _ = PublishSavedSearchLibraryHeadline(operation, SavedSearchLibraryText("update-import-conflict"));
                return Task.CompletedTask;
            }
            IReadOnlyList<SavedSearchDefinition> updated;
            try
            {
                updated = Array.AsReadOnly(SavedSearchStore.Normalize(definitions.Select(value =>
                    string.Equals(value.Id, original.Id, StringComparison.Ordinal) ? saved : value)).ToArray());
            }
            catch (ArgumentException)
            {
                _ = PublishSavedSearchLibraryHeadline(operation, SavedSearchLibraryText("update-invalid"));
                return Task.CompletedTask;
            }
            saved = updated.First(value => string.Equals(value.Id, original.Id, StringComparison.Ordinal));
            if (saved == original)
            {
                _ = PublishSavedSearchLibraryHeadline(operation, SavedSearchLibraryText("update-unchanged"));
                return Task.CompletedTask;
            }
            operation.Saved = saved;
            operation.Definitions = updated;
        }
        else if (!operation.RefreshBeforeRetry && action == SavedSearchLibraryAction.Delete)
        {
            if (selectedSavedSearch is not { } deleted || !rows.Any(value => ReferenceEquals(value, deleted)))
            {
                _ = PublishSavedSearchLibraryHeadline(operation, "Select a saved smart mailbox first");
                return Task.CompletedTask;
            }
            operation.Deleted = deleted;
            operation.Definitions = Array.AsReadOnly(definitions.Where(value =>
                !string.Equals(value.Id, deleted.Id, StringComparison.Ordinal)).ToArray());
        }
        else if (!operation.RefreshBeforeRetry &&
            action is SavedSearchLibraryAction.Rename or SavedSearchLibraryAction.Duplicate)
        {
            // Capture the selected STORED definition, never the unrelated live form.
            if (operation.Selection is not { } selected || !rows.Any(value => ReferenceEquals(value, selected)))
            {
                _ = PublishSavedSearchLibraryHeadline(operation, SavedSearchLibraryText("manage-select-first"));
                return Task.CompletedTask;
            }
            if (string.IsNullOrWhiteSpace(name))
            {
                _ = PublishSavedSearchLibraryHeadline(operation, SavedSearchLibraryText("manage-name-required"));
                return Task.CompletedTask;
            }
            var original = ToSavedSearchDefinition(selected);
            if (definitions.Any(value =>
                (action == SavedSearchLibraryAction.Duplicate || value.Id != original.Id) &&
                string.Equals(value.Name,name,StringComparison.OrdinalIgnoreCase)))
            {
                _ = PublishSavedSearchLibraryHeadline(operation, SavedSearchLibraryText("manage-name-conflict"));
                return Task.CompletedTask;
            }
            if (action == SavedSearchLibraryAction.Rename && string.Equals(original.Name,name,StringComparison.Ordinal))
            {
                _ = PublishSavedSearchLibraryHeadline(operation, SavedSearchLibraryText("manage-name-unchanged"));
                return Task.CompletedTask;
            }
            var saved = original with
            {
                Id = action == SavedSearchLibraryAction.Duplicate ? $"saved-search-{Guid.NewGuid():N}" : original.Id,
                Name = name
            };
            operation.Saved = saved;
            operation.Definitions = Array.AsReadOnly(SavedSearchStore.Normalize(
                action == SavedSearchLibraryAction.Duplicate ? definitions.Append(saved) :
                    definitions.Select(value => value.Id == original.Id ? saved : value)).ToArray());
        }
        if (!savedSearchLibraryAdmission.TryReserve(out var reservation))
            return Task.CompletedTask; // A refused overlapping command has no effect or new owner.
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var actual = RunSavedSearchLibraryOperationAsync(start.Task, operation, token);
        reservation.Bind(actual); // Bind the genuine task before invoking storage or UI producers.
        start.TrySetResult();
        return actual;
    }

    private async Task RunSavedSearchLibraryOperationAsync(
        Task start, SavedSearchLibraryOperation operation, CancellationToken token)
    {
        await start;
        try
        {
            // Reuse the original live dispatcher/task bridge and its exact active
            // invocation marker. Reentrant shutdown refuses before closing admission.
            await InvokeBackgroundOwnedUiTaskAsync(() => RunSavedSearchLibraryBodyAsync(operation, token));
        }
        catch (Exception error)
        {
            savedSearchLibraryNeedsReview = true;
            Interlocked.CompareExchange(ref savedSearchLibraryUnexpectedFailure, error, null);
            throw;
        }
    }

    private bool OwnsSavedSearchLibraryRows(SavedSearchLibraryOperation operation) =>
        !disposed && !Volatile.Read(ref savedSearchLibraryClosed) && !Volatile.Read(ref startupShutdownRequested) &&
        ReferenceEquals(operation.Store, savedSearchStore) &&
        ReferenceEquals(operation.Collection, SavedSearches) &&
        operation.RowsRevision == operation.Collection.MutationRevision &&
        operation.Rows.Length == SavedSearches.Count &&
        operation.Rows.Where((value, index) => !ReferenceEquals(value, SavedSearches[index])).Any() == false &&
        (statusPresentationActor is null || statusPresentationActor.IsCurrentActor);

    private bool OwnsSavedSearchLibraryChoice(
        SavedSearchLibraryOperation operation, bool assigningName = false) =>
        (operation.SaveAccountScope is null || OwnsSavedSearchAccountScope(operation.SaveAccountScope)) &&
        OwnsSavedSearchLibraryRows(operation) &&
        (operation.NameIntent == savedSearchNameRevision ||
         assigningName && operation.NameIntent + 1 == savedSearchNameRevision) &&
        operation.SearchIntent == mailSearchFieldIntentRevision &&
        operation.CommandIntent == mailSearchCommandIntentRevision &&
        operation.ExecutionIntent == mailSearchExecutionIntentRevision &&
        operation.FilterIntent == activeMailboxSourceFilterIntentRevision &&
        operation.AccountIntent == selectedAccountSelectionIntentRevision &&
        operation.FolderIntent == selectedFolderSelectionIntentRevision &&
        operation.ViewGeneration == mailWorkspaceSession.ViewGeneration &&
        (ReferenceEquals(operation.Selection, selectedSavedSearch) ||
         operation.Selecting && ReferenceEquals(operation.NextSelection, selectedSavedSearch)) &&
        (operation.ProjectingSource
            ? selectedMailboxSourceSetterRevision <= operation.SourceIntent + 1 &&
              selectedMailboxSourceStorageRevision <= operation.SourceStorage + 1 &&
              (selectedMailboxSourceSetterRevision != operation.SourceIntent ||
               ReferenceEquals(operation.Source, selectedMailboxSource))
            : operation.SourceIntent == selectedMailboxSourceSetterRevision &&
              operation.SourceStorage == selectedMailboxSourceStorageRevision &&
              ReferenceEquals(operation.Source, selectedMailboxSource));

    private bool PublishSavedSearchLibraryHeadline(SavedSearchLibraryOperation operation, string copy)
    {
        if (!OwnsSavedSearchLibraryChoice(operation) ||
            operation.StatusIntent != Interlocked.Read(ref forwardStatusAssignmentVersion)) return false;
        var assignment = unchecked(operation.StatusIntent + 1);
        if (!SetStatusText(copy, actual => actual == assignment && OwnsSavedSearchLibraryChoice(operation)))
            return false;
        operation.StatusIntent = assignment;
        return OwnsSavedSearchLibraryChoice(operation) &&
            assignment == Interlocked.Read(ref forwardStatusAssignmentVersion);
    }

    private async Task RunSavedSearchLibraryBodyAsync(
        SavedSearchLibraryOperation operation, CancellationToken token)
    {
        if (!OwnsSavedSearchLibraryRows(operation)) return;
        var reload = operation.Action == SavedSearchLibraryAction.Reload || operation.RefreshBeforeRetry;
        IReadOnlyList<SavedSearchDefinition> definitions;
        try
        {
            if (!reload)
            {
                if (!OwnsSavedSearchLibraryChoice(operation) || SavedSearchLibraryRequiresReview) return;
                // The complete immutable desired document goes to the exact original
                // profile service. Visible rows remain unchanged until authentication.
                await operation.Store.SaveAsync(operation.Definitions, token);
                operation.WriteReturned = true;
            }
            definitions = Array.AsReadOnly((await operation.Store.LoadAsync(token)).ToArray());
            if (!reload && !definitions.SequenceEqual(operation.Definitions))
                throw new InvalidOperationException("The saved smart mailbox document changed before its authenticated read.");
        }
        catch (Exception error)
        {
            // A write exception cannot prove that encrypted replacement did not
            // commit. Preserve the last-good library; the next edit refreshes only.
            savedSearchLibraryNeedsReview = true;
            if (!disposed && statusPresentationActor is not { IsCurrentActor: false })
            {
                AddAuditOwned("TAPAL", "Saved smart mailbox outcome needs review", error.GetType().Name,
                    () => OwnsSavedSearchLibraryRows(operation));
                if (OwnsSavedSearchLibraryRows(operation)) NotifySavedSearchStateChanged(
                    () => OwnsSavedSearchLibraryRows(operation));
                _ = PublishSavedSearchLibraryHeadline(operation,
                    "Saved smart mailboxes need review. Try the action again to refresh the private library first.");
            }
            if (error is OperationCanceledException && token.IsCancellationRequested) throw;
            return;
        }
        // Storage confirmation has its own truthful result, even if a later user
        // choice no longer authorizes selection, mailbox projection or a headline.
        if (!reload && operation.WriteReturned && !disposed && statusPresentationActor is not { IsCurrentActor: false })
            AddAuditOwned("User", operation.Action switch
            {
                SavedSearchLibraryAction.Save => "Saved smart mailbox",
                SavedSearchLibraryAction.Rename => SavedSearchLibraryText("rename.audit"),
                SavedSearchLibraryAction.Duplicate => SavedSearchLibraryText("duplicate.audit"),
                SavedSearchLibraryAction.UpdateFilters => SavedSearchLibraryText("update.audit"),
                _ => "Deleted smart mailbox"
            }, "One smart mailbox", () => OwnsSavedSearchLibraryRows(operation));
        if (!OwnsSavedSearchLibraryRows(operation))
        {
            savedSearchLibraryNeedsReview = true;
            return;
        }
        var nextRows = definitions.Select(definition => operation.Rows.FirstOrDefault(row =>
            ToSavedSearchDefinition(row) == definition) ?? new SavedSearchViewModel(definition)).ToArray();
        // Reuse the existing pre-callback collection owner. Each exact private
        // insertion advances once before any subscriber exists; do not sample
        // a revision after exposing this collection through notifications.
        var replacement = new MailRefreshProjectionCollection<SavedSearchViewModel>();
        foreach (var row in nextRows) replacement.Add(row);
        var replacementRevision = (long)nextRows.Length;
        var choices = CreateSavedSearchLibraryChoices(replacement, nextRows, replacementRevision);
        // Authenticated storage alone does not certify the selection/source
        // projection. Retain review debt until its actual owned completion.
        savedSearchLibraryNeedsReview = true;
        OnPropertyChanging(nameof(SavedSearches));
        if (!OwnsSavedSearchLibraryRows(operation)) { savedSearchLibraryNeedsReview = true; return; }
        OnPropertyChanging(nameof(SavedSearchLibraryChoices));
        if (!OwnsSavedSearchLibraryRows(operation)) { savedSearchLibraryNeedsReview = true; return; }
        // A locale callback in either Changing notice may have superseded the
        // privately formatted text. Re-caption without replacing rows/commands
        // immediately before the original callback-free field stores.
        choices = ReformatSavedSearchLibraryChoices(choices, ShellLocalization);
        SavedSearches = replacement;
        savedSearchLibraryChoices = choices;
        operation.Collection = replacement;
        operation.RowsRevision = replacementRevision; // Known exact private population, before observers.
        operation.Rows = nextRows;
        trustedSavedSearchLibraryRows = nextRows;
        trustedSavedSearchLibraryCollection = replacement;
        trustedSavedSearchLibraryRowsRevision = replacementRevision;
        OnPropertyChanged(nameof(SavedSearches));
        if (!OwnsSavedSearchLibraryRows(operation)) { savedSearchLibraryNeedsReview = true; return; }
        OnPropertyChanged(nameof(SavedSearchLibraryChoices));
        if (!OwnsSavedSearchLibraryRows(operation)) { savedSearchLibraryNeedsReview = true; return; }
        NotifySavedSearchStateChanged(() => OwnsSavedSearchLibraryRows(operation));
        if (!OwnsSavedSearchLibraryChoice(operation)) return;
        var nextSelection = !reload &&
            operation.Action is SavedSearchLibraryAction.Save or SavedSearchLibraryAction.Duplicate
            ? nextRows.FirstOrDefault(row => string.Equals(row.Id, operation.Saved!.Id, StringComparison.Ordinal))
            : nextRows.FirstOrDefault(row => string.Equals(row.Id, operation.Selection?.Id, StringComparison.Ordinal)) ??
              nextRows.FirstOrDefault();
        if (!ProjectSavedSearchLibrarySelection(operation, nextSelection)) return;
        if (!reload && operation.Action == SavedSearchLibraryAction.Delete &&
            string.Equals(operation.Source?.SavedSearchId, operation.Deleted!.Id, StringComparison.Ordinal))
        {
            var reset = CaptureDeletedSavedSourceReset(wasSelectedMailboxSource: true);
            if (reset is not null && await ContinueDeletedSavedSourceResetAsync(reset))
                _ = CompleteSavedSearchLibraryPublication(operation, requireChoice: false);
            return; // The actual reset/page/reader owns its own completion.
        }
        if (!ProjectSavedSearchLibrarySources(operation)) return;
        if (!reload && operation.Action == SavedSearchLibraryAction.Save)
        {
            if (!ProjectSavedSearchLibrarySource(operation, nextSelection!)) return;
        }
        if (!reload && operation.Action is SavedSearchLibraryAction.Save or
            SavedSearchLibraryAction.Rename or SavedSearchLibraryAction.Duplicate)
        {
            // Renaming/duplicating rebuilds labels only; original explicit Apply owns queries.
            if (!OwnsSavedSearchLibraryChoice(operation)) return;
            if (!TrySetMailRefreshField(ref savedSearchName, string.Empty, nameof(SavedSearchName),
                    ref savedSearchNameRevision, () => savedSearchNameRevision,
                    () => OwnsSavedSearchLibraryChoice(operation, assigningName: true))) return;
            operation.NameIntent = savedSearchNameRevision;
        }
        if (!CompleteSavedSearchLibraryPublication(operation)) return;
        _ = PublishSavedSearchLibraryHeadline(operation, operation.RefreshBeforeRetry
            ? "Saved smart mailboxes refreshed. Review the choices and try your change again."
            : reload ? "Saved smart mailboxes refreshed"
            : operation.Action == SavedSearchLibraryAction.Rename
                ? SavedSearchLibraryNamedText("renamed",operation.Saved!.Name)
            : operation.Action == SavedSearchLibraryAction.Duplicate
                ? SavedSearchLibraryNamedText("duplicated",operation.Saved!.Name)
            : operation.Action == SavedSearchLibraryAction.UpdateFilters
                ? SavedSearchLibraryNamedText("updated",operation.Saved!.Name)
            : operation.Action == SavedSearchLibraryAction.Save
                ? $"Saved smart mailbox: {operation.Saved!.Name}"
                : $"Deleted smart mailbox: {operation.Deleted!.Name}");
    }

    private bool CompleteSavedSearchLibraryPublication(
        SavedSearchLibraryOperation operation, bool requireChoice = true)
    {
        bool Owns() => requireChoice ? OwnsSavedSearchLibraryChoice(operation) : OwnsSavedSearchLibraryRows(operation);
        if (!Owns()) return false;
        savedSearchLibraryNeedsReview = false;
        NotifySavedSearchStateChanged(Owns);
        if (Owns()) return true;
        savedSearchLibraryNeedsReview = true;
        return false;
    }

    private bool ProjectSavedSearchLibrarySelection(
        SavedSearchLibraryOperation operation, SavedSearchViewModel? value)
    {
        if (!OwnsSavedSearchLibraryChoice(operation)) return false;
        operation.SearchIntent = checked(operation.SearchIntent + 1);
        operation.Selecting = true;
        operation.NextSelection = value;
        if (!SetMailSearchField(ref selectedSavedSearch, value, nameof(SelectedSavedSearch),
                savedSearchState: true, continuation: () => OwnsSavedSearchLibraryChoice(operation))) return false;
        operation.Selection = value;
        operation.Selecting = false;
        return OwnsSavedSearchLibraryChoice(operation);
    }

    private bool ProjectSavedSearchLibrarySources(SavedSearchLibraryOperation operation)
    {
        if (!OwnsSavedSearchLibraryChoice(operation)) return false;
        RebuildMailboxSources(mayContinue: () => OwnsSavedSearchLibraryChoice(operation),
            beforeSelectedSourceProjection: () => operation.ProjectingSource = true);
        return CompleteSavedSearchLibrarySourceProjection(operation);
    }

    private bool ProjectSavedSearchLibrarySource(
        SavedSearchLibraryOperation operation, SavedSearchViewModel saved)
    {
        if (!OwnsSavedSearchLibraryChoice(operation)) return false;
        var source = MailboxSources.FirstOrDefault(item =>
            string.Equals(item.SavedSearchId, saved.Id, StringComparison.Ordinal));
        if (source is null) return false;
        var previous = suppressSourceSelection;
        suppressSourceSelection = true;
        try
        {
            operation.ProjectingSource = true;
            SetSelectedMailboxSourceFromProjection(source,
                () => OwnsSavedSearchLibraryChoice(operation), existingContentOwner: 0);
        }
        finally { suppressSourceSelection = previous; }
        if (!CompleteSavedSearchLibrarySourceProjection(operation)) return false;
        NotifyMailboxScopeChanged(continuation: () => OwnsSavedSearchLibraryChoice(operation));
        return OwnsSavedSearchLibraryChoice(operation);
    }

    private bool CompleteSavedSearchLibrarySourceProjection(SavedSearchLibraryOperation operation)
    {
        if (!OwnsSavedSearchLibraryChoice(operation) ||
            selectedMailboxSourceSetterRevision != operation.SourceIntent + 1 ||
            !(selectedMailboxSourceStorageRevision == operation.SourceStorage + 1 ||
              selectedMailboxSourceStorageRevision == operation.SourceStorage &&
              ReferenceEquals(operation.Source, selectedMailboxSource))) return false;
        operation.SourceIntent = selectedMailboxSourceSetterRevision;
        operation.SourceStorage = selectedMailboxSourceStorageRevision;
        operation.Source = selectedMailboxSource;
        operation.ProjectingSource = false;
        return OwnsSavedSearchLibraryChoice(operation);
    }

    private Task CloseSavedSearchLibraryOwnership()
    {
        RequireIndependentBackgroundOwnedWorkClose();
        lock (savedSearchLibraryCloseGate)
        {
            if (savedSearchLibraryClose is not null) return savedSearchLibraryClose;
            Volatile.Write(ref savedSearchLibraryClosed, true);
            var drain = savedSearchLibraryAdmission.CloseAdmission();
            return savedSearchLibraryClose = JoinAsync();
            async Task JoinAsync()
            {
                await drain;
                if (savedSearchLibraryUnexpectedFailure is { } error)
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
            }
        }
    }

    private static SavedSearchDefinition ToSavedSearchDefinition(SavedSearchViewModel search) =>
        new(search.Id, search.Name, search.SearchText, search.From, search.To, search.After, search.Before,
            search.FolderId, search.FolderName, search.LabelId, search.LabelName, search.UnreadOnly,
            search.FlaggedOnly, search.HasAttachments, search.HasOpenReminder, search.IsCleanupCandidate,
            search.ImportedOnly) { Subject = search.Subject, AccountScope = search.AccountScope, ReadOnly = search.ReadOnly, DraftsOnly = search.DraftsOnly, Importance = search.Importance, VipContactsOnly = search.VipContactsOnly };
}

// Immutable app-specific native menu data. Its command retains the originating
// library owner; popup rendering has no two-way selection property.
public sealed class SavedSearchLibraryChoiceViewModel
{
    internal SavedSearchLibraryChoiceViewModel(SavedSearchViewModel row, ICommand selectCommand,
        string detail, TapalShellLocalizationState descriptionLocalization)
    {
        Row = row;
        SelectCommand = selectCommand;
        Detail = detail;
        DescriptionLocalization = descriptionLocalization;
    }
    public SavedSearchViewModel Row { get; }
    public ICommand SelectCommand { get; }
    public string Name => Row.Name;
    public string Detail { get; }
    internal TapalShellLocalizationState DescriptionLocalization { get; }
}
