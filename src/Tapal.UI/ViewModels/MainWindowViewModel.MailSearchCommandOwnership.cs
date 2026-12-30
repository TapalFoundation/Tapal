using Tapal.Core.Contracts;
using CommunityToolkit.Mvvm.Input;
using Tapal.App.Services;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private enum MailSearchMutationKind { ClearText, ClearAll, RemoveChip, NativeInput, SourceReset, ApplySavedSearch, SearchAllFolders }

    private sealed class MailSearchMutationState
    {
        public required long Attempt;
        public long ContentOwner;
        public required long SearchIntent;
        public required long SearchExecutionIntent;
        public required long FilterIntent;
        public required long ViewGeneration;
        public required long AccountIntent;
        public required long AccountSetter;
        public required long AccountStorage;
        public required AccountNodeViewModel? Account;
        public required long FolderIntent;
        public required long FolderStorage;
        public required FolderNodeViewModel? Folder;
        public required long SourceIntent;
        public required long SourceStorage;
        public required MailboxSourceItemViewModel? Source;
        public required AccountNodeViewModel? UnifiedAccount;
        public required FolderNodeViewModel? UnifiedFolder;
        public required MailboxSourceItemViewModel? UnifiedSource;
        public required bool SourceWasSavedOrLabel;
        public required MailSearchMutationKind Kind;
        public required string? Chip;
        public required string? NativeText;
        public SavedSearchViewModel? SavedSearch;
        public MailboxSourceItemViewModel? SavedSearchSource;
        public long PageContentOwner;
        public SavedSearchAccountScopeWitness? SavedAccountScope;
        public MailSearchFolderExpansionWitness? FolderExpansion;
    }

    private sealed record MailSearchFolderExpansionWitness(
        SearchFolderFilterViewModel AllFolders,
        SearchFolderFilterViewModel[] FolderOptions,
        long FolderGeneration,
        long AccountsRevision,
        SavedSearchAccountScopeWitness SavedAccountScope,
        SavedSearchViewModel? SavedSearch,
        LoadingStateViewModel.TransitionWitness Loading);

    public bool CanSearchAllFolders => CaptureMailSearchFolderExpansion() is not null;

    private MailSearchFolderExpansionWitness? CaptureMailSearchFolderExpansion()
    {
        if (disposed || Volatile.Read(ref startupShutdownRequested) ||
            mailContentActorHandoffUnavailable ||
            statusPresentationActor is { IsCurrentActor: false } ||
            folderProjectionDepth != 0 || suppressSelectionLoads ||
            suppressSourceSelection || suppressInboxSearchDispatch ||
            !IsSearchNoResultsState || !HasVerifiedMailContentPresentation ||
            !UsesMessageSearchQuery() || AdvancedSearchImportedOnly ||
            selectedAccount is null || !Accounts.Contains(selectedAccount) ||
            selectedFolder is null || !Folders.Contains(selectedFolder) ||
            selectedMailboxSource is { } source && !MailboxSources.Contains(source) ||
            mailContentListReceipt is not { } page)
            return null;

        var accountScope = CaptureSavedSearchAccountScope(activeSavedSearchAccountScope);
        if (!OwnsActiveSavedSearchAccountScope(accountScope)) return null;
        var query = BuildMailSearchQuery();
        // The actual current query must lose a folder restriction. An already
        // unbounded, imported or invalid search has nothing to expand here.
        if (query is null || string.IsNullOrWhiteSpace(query.FolderId) && query.FolderKind is null)
            return null;
        // A folder in an all-account query also supplies its account boundary.
        // Keep that implicit boundary instead of expanding to other accounts.
        if (!string.IsNullOrWhiteSpace(query.FolderId) && query.AccountIds.Count != 1)
            return null;
        var options = AdvancedSearchFolders.ToArray();
        var allFolders = options.Where(option => option.IsAllFolders).ToArray();
        if (allFolders.Length != 1 || allFolders[0].FolderId is not null ||
            allFolders[0].AccountId is not null) return null;
        var witness = new MailSearchFolderExpansionWitness(allFolders[0], options,
            folderLoadGeneration, historicalAccountNodes.Revision, accountScope,
            selectedSavedSearch, MailLoading.CaptureTransitionWitness());
        return ReferenceEquals(page, mailContentListReceipt) &&
            OwnsMailContentListReceipt(page) &&
            MailLoading.OwnsTransitionWitness(witness.Loading) &&
            OwnsMailSearchFolderExpansion(witness) ? witness : null;
    }

    private bool OwnsMailSearchFolderExpansion(MailSearchFolderExpansionWitness witness) =>
        folderProjectionDepth == 0 && witness.FolderGeneration == folderLoadGeneration &&
        witness.AccountsRevision == historicalAccountNodes.Revision &&
        OwnsActiveSavedSearchAccountScope(witness.SavedAccountScope) &&
        ReferenceEquals(witness.SavedSearch, selectedSavedSearch) &&
        (witness.SavedSearch is null || SavedSearches.Contains(witness.SavedSearch)) &&
        witness.FolderOptions.Length == AdvancedSearchFolders.Count &&
        witness.FolderOptions.Where((option, index) =>
            !ReferenceEquals(option, AdvancedSearchFolders[index])).Any() == false;

    private bool NotifySearchFolderExpansionChanged(Func<bool>? continuation = null)
    {
        if (continuation?.Invoke() == false) return false;
        OnPropertyChanged(nameof(CanSearchAllFolders));
        if (continuation?.Invoke() == false) return false;
        SearchAllFoldersCommand.NotifyCanExecuteChanged();
        return continuation?.Invoke() != false;
    }

    [RelayCommand(CanExecute = nameof(CanSearchAllFolders))]
    private Task SearchAllFoldersAsync() => RunMailSearchMutationAsync(MailSearchMutationKind.SearchAllFolders);

    // This is UI authority after the saved-search write settles. The durable
    // deletion has already happened independently and is never rolled back by
    // a newer selection. Library persistence/rebuild ownership is separate.
    private sealed class DeletedSavedSourceResetWitness
    {
        public required SavedSearchViewModel? ReplacementSearch;
        public required MailboxSourceItemViewModel Source;
        public required long CommandIntent;
        public required long SearchIntent;
        public required long SearchExecutionIntent;
        public required long FilterIntent;
        public required long SourceIntent;
        public required long SourceStorage;
        public required long AccountIntent;
        public required long FolderIntent;
        public required long ViewGeneration;
        public long ContentOwner;
        public bool SourceProjectionStarted;
    }

    private long mailSearchCommandIntentRevision;
    private long mailSearchExecutionIntentRevision;
    private long activeMailboxSourceFilterIntentRevision;

    private DeletedSavedSourceResetWitness? CaptureDeletedSavedSourceReset(
        bool wasSelectedMailboxSource)
    {
        if (!wasSelectedMailboxSource || selectedMailboxSource is not { } source)
            return null;
        return new DeletedSavedSourceResetWitness
        {
            ReplacementSearch = selectedSavedSearch,
            Source = source,
            CommandIntent = mailSearchCommandIntentRevision,
            SearchIntent = mailSearchFieldIntentRevision,
            SearchExecutionIntent = mailSearchExecutionIntentRevision,
            FilterIntent = activeMailboxSourceFilterIntentRevision,
            SourceIntent = selectedMailboxSourceSetterRevision,
            SourceStorage = selectedMailboxSourceStorageRevision,
            AccountIntent = selectedAccountSelectionIntentRevision,
            FolderIntent = selectedFolderSelectionIntentRevision,
            ViewGeneration = mailWorkspaceSession.ViewGeneration
        };
    }

    private bool OwnsDeletedSavedSourceReset(DeletedSavedSourceResetWitness witness)
    {
        if (disposed || Volatile.Read(ref startupShutdownRequested) ||
            mailContentActorHandoffUnavailable ||
            statusPresentationActor is { IsCurrentActor: false } ||
            witness.CommandIntent != mailSearchCommandIntentRevision ||
            witness.SearchIntent != mailSearchFieldIntentRevision ||
            witness.SearchExecutionIntent != mailSearchExecutionIntentRevision ||
            witness.FilterIntent != activeMailboxSourceFilterIntentRevision ||
            witness.AccountIntent != selectedAccountSelectionIntentRevision ||
            witness.FolderIntent != selectedFolderSelectionIntentRevision ||
            witness.ViewGeneration != mailWorkspaceSession.ViewGeneration ||
            !ReferenceEquals(witness.ReplacementSearch, selectedSavedSearch) ||
            witness.ContentOwner != 0 &&
                !mailContentPresentationLeaseGate.IsOwner(witness.ContentOwner))
            return false;
        if (!witness.SourceProjectionStarted)
            return witness.SourceIntent == selectedMailboxSourceSetterRevision &&
                witness.SourceStorage == selectedMailboxSourceStorageRevision &&
                ReferenceEquals(witness.Source, selectedMailboxSource);
        // Rebuild's own source setter is the only allowed transition. A
        // nested equal B intent makes the setter revision +2; a different B
        // selection reserves a newer content lease before its callbacks.
        return selectedMailboxSourceSetterRevision <= witness.SourceIntent + 1 &&
            selectedMailboxSourceStorageRevision <= witness.SourceStorage + 1 &&
            (selectedMailboxSourceSetterRevision != witness.SourceIntent ||
             ReferenceEquals(witness.Source, selectedMailboxSource));
    }

    private async Task<bool> ResetDeletedSavedSourceAfterWriteAsync(
        DeletedSavedSourceResetWitness witness)
    {
        if (!OwnsDeletedSavedSourceReset(witness)) return false;
        if (statusPresentationActor is not null)
            witness.ContentOwner = ReserveMailContentHoldBeforeContextNotification();
        if (!OwnsDeletedSavedSourceReset(witness))
        {
            ReportDeletedSavedSourceResetHeld(witness);
            return false;
        }
        RebuildMailboxSources(
            mayContinue: () => OwnsDeletedSavedSourceReset(witness),
            existingContentOwner: witness.ContentOwner,
            beforeSelectedSourceProjection: () => witness.SourceProjectionStarted = true);
        if (!OwnsDeletedSavedSourceReset(witness) ||
            selectedMailboxSourceSetterRevision != witness.SourceIntent + 1 ||
            selectedMailboxSourceStorageRevision != witness.SourceStorage + 1)
        {
            ReportDeletedSavedSourceResetHeld(witness);
            return false;
        }
        // The new source menu projection is complete and still belongs to
        // the original deletion. Admit a fresh search owner before clearing.
        var operation = AdmitMailSearchMutation(MailSearchMutationKind.ClearAll);
        if (operation is null)
        {
            ReportDeletedSavedSourceResetHeld(witness);
            return false;
        }
        return await RunMailSearchMutationAsync(operation);
    }

    private async Task<bool> ContinueDeletedSavedSourceResetAsync(
        DeletedSavedSourceResetWitness witness)
    {
        if (statusPresentationActor is null)
            return await ResetDeletedSavedSourceAfterWriteAsync(witness);
        Task<bool>? started = null;
        var admitted = await PublishMailContentRefreshProjectionAsync(() =>
        {
            if (!OwnsDeletedSavedSourceReset(witness)) return false;
            // The synchronous preparation through the first real page await
            // starts on the actor; its actual page producer is joined by the
            // existing mail-content coordinator and this command awaits it.
            started = ResetDeletedSavedSourceAfterWriteAsync(witness);
            return true;
        }, CancellationToken.None);
        return admitted && started is not null && await started;
    }

    private void ReportDeletedSavedSourceResetHeld(
        DeletedSavedSourceResetWitness witness)
    {
        if (witness.ContentOwner == 0 ||
            !mailContentPresentationLeaseGate.IsOwner(witness.ContentOwner) ||
            statusPresentationActor is { IsCurrentActor: false }) return;
        try
        {
            _ = MailLoading.TrySetErrorOwned(
                "The smart mailbox was deleted, but its replacement view changed. Choose a mailbox to refresh it.",
                () => !disposed &&
                    mailContentPresentationLeaseGate.IsOwner(witness.ContentOwner));
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine(
                $"Deleted smart mailbox view hold notification failed: {error.GetType().Name}");
        }
    }

    private static bool IsSupportedSearchChip(string? key) => key is
        "text" or "source" or "account" or "subject" or "from" or "to" or "after" or "before" or
        "folder" or "label" or "unread" or "read-state" or "importance" or "vip" or "flagged" or "drafts" or "attachments" or
        "reminders" or "cleanup" or "imported";

    private MailSearchMutationState? AdmitMailSearchMutation(
        MailSearchMutationKind kind, string? chip = null, string? nativeText = null,
        SavedSearchViewModel? savedSearch = null)
    {
        if (disposed || Volatile.Read(ref startupShutdownRequested) ||
            mailContentActorHandoffUnavailable) return null;
        if (statusPresentationActor is { IsCurrentActor: false })
            throw new StatusPresentationAffinityException();
        if (kind == MailSearchMutationKind.ApplySavedSearch &&
            (savedSearch is null || !ReferenceEquals(savedSearch, selectedSavedSearch) ||
             !SavedSearches.Contains(savedSearch))) return null;
        chip = chip?.Trim().ToLowerInvariant();
        if (kind == MailSearchMutationKind.RemoveChip && !IsSupportedSearchChip(chip))
            return null;
        var folderExpansion = kind == MailSearchMutationKind.SearchAllFolders
            ? CaptureMailSearchFolderExpansion() : null;
        if (kind == MailSearchMutationKind.SearchAllFolders && folderExpansion is null)
            return null;
        var operation = new MailSearchMutationState
        {
            Attempt = checked(++mailSearchCommandIntentRevision),
            SearchIntent = mailSearchFieldIntentRevision,
            // The command supersedes an admitted explicit SearchAsync before
            // a setter or cancellation callback can run.
            SearchExecutionIntent = checked(++mailSearchExecutionIntentRevision),
            FilterIntent = activeMailboxSourceFilterIntentRevision,
            ViewGeneration = mailWorkspaceSession.ViewGeneration,
            AccountIntent = selectedAccountSelectionIntentRevision,
            AccountSetter = selectedAccountSetterRevision,
            AccountStorage = selectedAccountStorageRevision,
            Account = selectedAccount,
            FolderIntent = selectedFolderSelectionIntentRevision,
            FolderStorage = selectedFolderStorageRevision,
            Folder = selectedFolder,
            SourceIntent = selectedMailboxSourceSetterRevision,
            SourceStorage = selectedMailboxSourceStorageRevision,
            Source = selectedMailboxSource,
            UnifiedAccount = Accounts.FirstOrDefault(account => account.IsUnified) ?? selectedAccount,
            UnifiedFolder = Folders.FirstOrDefault(folder => folder.IsUnified) ?? selectedFolder,
            UnifiedSource = MailboxSources.FirstOrDefault(source => source.FolderId == "unified-inbox"),
            SourceWasSavedOrLabel = !string.IsNullOrWhiteSpace(selectedMailboxSource?.SavedSearchId) ||
                !string.IsNullOrWhiteSpace(selectedMailboxSource?.LabelId),
            Kind = kind,
            Chip = chip,
            NativeText = nativeText,
            FolderExpansion = folderExpansion,
            SavedSearch = kind == MailSearchMutationKind.ApplySavedSearch ? savedSearch : null,
            SavedAccountScope = kind == MailSearchMutationKind.ApplySavedSearch
                ? CaptureSavedSearchAccountScope(savedSearch!.AccountScope) : null,
            SavedSearchSource = kind == MailSearchMutationKind.ApplySavedSearch
                ? MailboxSources.FirstOrDefault(source =>
                    string.Equals(source.SavedSearchId, savedSearch!.Id, StringComparison.Ordinal))
                : null
        };
        // Mask old rows before any search or source callback. The former page
        // cannot become visible under the new query while cancellation settles.
        if (statusPresentationActor is not null)
            operation.ContentOwner = ReserveMailContentHoldBeforeContextNotification();
        if (!OwnsMailSearchMutation(operation) ||
            folderExpansion is not null && !MailLoading.OwnsTransitionWitness(folderExpansion.Loading))
        {
            ReportHeldMailSearchMutation(operation);
            return null;
        }
        return operation;
    }

    private bool OwnsMailSearchMutation(
        MailSearchMutationState operation, bool requireContentOwner = true,
        bool checkSearch = true, bool checkAccount = true,
        bool checkFolder = true, bool checkSource = true,
        bool checkFilter = true, bool requireActor = true)
    {
        if (disposed || Volatile.Read(ref startupShutdownRequested) ||
            mailContentActorHandoffUnavailable ||
            requireActor && statusPresentationActor is { IsCurrentActor: false } ||
            operation.Attempt != mailSearchCommandIntentRevision ||
            operation.SearchExecutionIntent != mailSearchExecutionIntentRevision ||
            operation.ViewGeneration != mailWorkspaceSession.ViewGeneration ||
            requireContentOwner && statusPresentationActor is not null &&
                (operation.ContentOwner == 0 ||
                 !mailContentPresentationLeaseGate.IsOwner(operation.ContentOwner)))
            return false;
        if (operation.FolderExpansion is { } folderExpansion &&
            !OwnsMailSearchFolderExpansion(folderExpansion)) return false;
        if (operation.SavedAccountScope is { } accountScope && !OwnsSavedSearchAccountScope(accountScope))
            return false;
        if (operation.Kind == MailSearchMutationKind.ApplySavedSearch &&
            (operation.SavedSearch is not { } savedSearch ||
             !ReferenceEquals(selectedSavedSearch, savedSearch) ||
             !SavedSearches.Contains(savedSearch) ||
             operation.SavedSearchSource is { } savedSource &&
             (!MailboxSources.Contains(savedSource) ||
              !string.Equals(savedSource.SavedSearchId, savedSearch.Id, StringComparison.Ordinal))))
            return false;
        if (checkSearch && operation.SearchIntent != mailSearchFieldIntentRevision ||
            checkFilter && operation.FilterIntent != activeMailboxSourceFilterIntentRevision ||
            checkAccount && (operation.AccountIntent != selectedAccountSelectionIntentRevision ||
                operation.AccountSetter != selectedAccountSetterRevision ||
                operation.AccountStorage != selectedAccountStorageRevision ||
                !ReferenceEquals(operation.Account, selectedAccount)) ||
            checkFolder && (operation.FolderIntent != selectedFolderSelectionIntentRevision ||
                operation.FolderStorage != selectedFolderStorageRevision ||
                !ReferenceEquals(operation.Folder, selectedFolder)) ||
            checkSource && (operation.SourceIntent != selectedMailboxSourceSetterRevision ||
                operation.SourceStorage != selectedMailboxSourceStorageRevision ||
                !ReferenceEquals(operation.Source, selectedMailboxSource))) return false;
        return true;
    }

    private bool SetOwnedSearchField<T>(MailSearchMutationState operation,
        ref T field, T value, string propertyName, bool savedSearchState = false)
    {
        if (!OwnsMailSearchMutation(operation)) return false;
        var nextIntent = checked(operation.SearchIntent + 1);
        bool Continuation() => OwnsMailSearchMutation(operation, checkSearch: false) &&
            mailSearchFieldIntentRevision == nextIntent;
        if (!SetMailSearchField(ref field, value, propertyName,
                operation.ContentOwner, savedSearchState: savedSearchState,
                continuation: Continuation) || !Continuation()) return false;
        operation.SearchIntent = nextIntent;
        return OwnsMailSearchMutation(operation);
    }

    private bool SetOwnedSourceFilter(
        MailSearchMutationState operation, MailboxSourceFilterKind value)
    {
        if (!OwnsMailSearchMutation(operation)) return false;
        var nextIntent = checked(operation.FilterIntent + 1);
        bool Continuation() => OwnsMailSearchMutation(operation, checkFilter: false) &&
            activeMailboxSourceFilterIntentRevision == nextIntent;
        SetActiveMailboxSourceFilter(value, operation.ContentOwner, Continuation);
        if (!Continuation() || activeMailboxSourceFilter != value) return false;
        operation.FilterIntent = nextIntent;
        return OwnsMailSearchMutation(operation);
    }

    private bool SetOwnedAccount(
        MailSearchMutationState operation, AccountNodeViewModel? value)
    {
        if (!OwnsMailSearchMutation(operation)) return false;
        var nextIntent = checked(operation.AccountIntent + 1);
        bool Continuation() => OwnsMailSearchMutation(operation, checkAccount: false) &&
            selectedAccountSelectionIntentRevision == nextIntent;
        SetSelectedAccountFromSourceProjection(value, operation.ContentOwner, Continuation);
        if (!Continuation() || !ReferenceEquals(selectedAccount, value)) return false;
        operation.AccountIntent = nextIntent;
        operation.AccountSetter = selectedAccountSetterRevision;
        operation.AccountStorage = selectedAccountStorageRevision;
        operation.Account = value;
        return OwnsMailSearchMutation(operation);
    }

    private bool SetOwnedFolder(
        MailSearchMutationState operation, FolderNodeViewModel? value)
    {
        if (!OwnsMailSearchMutation(operation)) return false;
        var nextIntent = checked(operation.FolderIntent + 1);
        bool Continuation() => OwnsMailSearchMutation(operation, checkFolder: false) &&
            selectedFolderSelectionIntentRevision == nextIntent;
        SetSelectedFolderFromSourceProjection(value, operation.ContentOwner, Continuation);
        if (!Continuation() || !ReferenceEquals(selectedFolder, value)) return false;
        operation.FolderIntent = nextIntent;
        operation.FolderStorage = selectedFolderStorageRevision;
        operation.Folder = value;
        return OwnsMailSearchMutation(operation);
    }

    private bool SetOwnedSource(
        MailSearchMutationState operation, MailboxSourceItemViewModel? value)
    {
        if (!OwnsMailSearchMutation(operation)) return false;
        var nextIntent = checked(operation.SourceIntent + 1);
        bool Continuation() => OwnsMailSearchMutation(operation, checkSource: false) &&
            selectedMailboxSourceSetterRevision == nextIntent;
        SetSelectedMailboxSourceFromSourceProjection(
            value, operation.ContentOwner, Continuation);
        if (!Continuation() || !ReferenceEquals(selectedMailboxSource, value)) return false;
        operation.SourceIntent = nextIntent;
        operation.SourceStorage = selectedMailboxSourceStorageRevision;
        operation.Source = value;
        return OwnsMailSearchMutation(operation);
    }

    private bool ResetOwnedMailboxSource(MailSearchMutationState operation)
    {
        if (!OwnsMailSearchMutation(operation) ||
            operation.UnifiedSource is null && operation.Source is { FolderId: not "unified-inbox" } ||
            operation.UnifiedAccount is { } account && !Accounts.Contains(account) ||
            operation.UnifiedFolder is { } folder && !Folders.Contains(folder) ||
            operation.UnifiedSource is { } source && !MailboxSources.Contains(source))
            return false;
        return SetOwnedSourceFilter(operation, MailboxSourceFilterKind.None) &&
            SetOwnedAccount(operation, operation.UnifiedAccount) &&
            SetOwnedFolder(operation, operation.UnifiedFolder) &&
            SetOwnedSource(operation, operation.UnifiedSource);
    }

    private bool ClearOwnedMailSearchFields(MailSearchMutationState operation) =>
        SetOwnedSearchField(operation, ref activeSavedSearchAccountScope,
            (SavedSearchAccountScope?)null, nameof(ActiveSavedSearchAccountScope)) &&
        SetOwnedSearchField(operation, ref searchText, string.Empty, nameof(SearchText)) &&
        SetOwnedSearchField(operation, ref advancedSearchSubject, string.Empty, nameof(AdvancedSearchSubject)) &&
        SetOwnedSearchField(operation, ref advancedSearchFrom, string.Empty, nameof(AdvancedSearchFrom)) &&
        SetOwnedSearchField(operation, ref advancedSearchTo, string.Empty, nameof(AdvancedSearchTo)) &&
        SetOwnedSearchField(operation, ref advancedSearchAfter, string.Empty, nameof(AdvancedSearchAfter)) &&
        SetOwnedSearchField(operation, ref advancedSearchBefore, string.Empty, nameof(AdvancedSearchBefore)) &&
        SetOwnedSearchField(operation, ref selectedAdvancedSearchFolder,
            (SearchFolderFilterViewModel?)null, nameof(SelectedAdvancedSearchFolder)) &&
        SetOwnedSearchField(operation, ref selectedAdvancedSearchLabel,
            (SearchLabelFilterViewModel?)null, nameof(SelectedAdvancedSearchLabel)) &&
        SetOwnedSearchField(operation, ref selectedSavedSearch,
            (SavedSearchViewModel?)null, nameof(SelectedSavedSearch), savedSearchState: true) &&
        SetOwnedSearchField(operation, ref advancedSearchReadState, MailSearchReadState.Any, nameof(AdvancedSearchReadState)) &&
        SetOwnedSearchField(operation, ref advancedSearchFlaggedOnly, false, nameof(AdvancedSearchFlaggedOnly)) &&
        SetOwnedSearchField(operation, ref advancedSearchImportance, MailSearchImportance.Any, nameof(AdvancedSearchImportance)) &&
        SetOwnedSearchField(operation, ref advancedSearchVipContactsOnly, false, nameof(AdvancedSearchVipContactsOnly)) &&
        SetOwnedSearchField(operation, ref advancedSearchDraftsOnly, false, nameof(AdvancedSearchDraftsOnly)) &&
        SetOwnedSearchField(operation, ref advancedSearchHasAttachments, false, nameof(AdvancedSearchHasAttachments)) &&
        SetOwnedSearchField(operation, ref advancedSearchHasOpenReminder, false, nameof(AdvancedSearchHasOpenReminder)) &&
        SetOwnedSearchField(operation, ref advancedSearchCleanupCandidate, false, nameof(AdvancedSearchCleanupCandidate)) &&
        SetOwnedSearchField(operation, ref advancedSearchImportedOnly, false, nameof(AdvancedSearchImportedOnly));

    private bool ApplyOwnedMailSearchMutation(MailSearchMutationState operation)
    {
        switch (operation.Kind)
        {
            case MailSearchMutationKind.SearchAllFolders:
                return operation.FolderExpansion is { } folderExpansion &&
                    SetOwnedSearchField(operation, ref selectedAdvancedSearchFolder,
                        folderExpansion.AllFolders, nameof(SelectedAdvancedSearchFolder));
            case MailSearchMutationKind.ClearText:
                return SetOwnedSearchField(operation, ref searchText,
                    string.Empty, nameof(SearchText));
            case MailSearchMutationKind.ClearAll:
                return ClearOwnedMailSearchFields(operation) &&
                    ResetOwnedMailboxSource(operation);
            case MailSearchMutationKind.NativeInput:
                return SetOwnedSearchField(operation, ref searchText,
                           operation.NativeText ?? string.Empty, nameof(SearchText)) &&
                    SetOwnedSearchField(operation, ref selectedSavedSearch,
                        (SavedSearchViewModel?)null, nameof(SelectedSavedSearch),
                        savedSearchState: true) &&
                    (!operation.SourceWasSavedOrLabel || ResetOwnedMailboxSource(operation));
            case MailSearchMutationKind.SourceReset:
                return ResetOwnedMailboxSource(operation);
            case MailSearchMutationKind.ApplySavedSearch:
                if (operation.SavedSearch is not { } savedSearch ||
                    operation.UnifiedAccount is { } account && !Accounts.Contains(account) ||
                    operation.UnifiedFolder is { } folder && !Folders.Contains(folder)) return false;
                return (operation.SavedSearchSource is null ||
                        SetOwnedSource(operation, operation.SavedSearchSource)) &&
                    SetOwnedSourceFilter(operation, MailboxSourceFilterKind.None) &&
                    SetOwnedAccount(operation, operation.UnifiedAccount) &&
                    SetOwnedFolder(operation, operation.UnifiedFolder) &&
                    ApplySavedSearchFields(savedSearch, operation.ContentOwner,
                        () => OwnsMailSearchMutation(operation), operation);
            case MailSearchMutationKind.RemoveChip:
                if (!ApplyOwnedSearchChipRemoval(operation)) return false;
                return SetOwnedSearchField(operation, ref selectedSavedSearch,
                           (SavedSearchViewModel?)null, nameof(SelectedSavedSearch),
                           savedSearchState: true) &&
                    (operation.Chip == "source" || operation.SourceWasSavedOrLabel
                        ? ResetOwnedMailboxSource(operation) : true);
            default:
                return false;
        }
    }

    private bool ApplyOwnedSearchChipRemoval(MailSearchMutationState operation) =>
        operation.Chip switch
        {
            "account" => SetOwnedSearchField(operation, ref activeSavedSearchAccountScope,
                (SavedSearchAccountScope?)null, nameof(ActiveSavedSearchAccountScope)),
            "text" => SetOwnedSearchField(operation, ref searchText, string.Empty, nameof(SearchText)),
            "subject" => SetOwnedSearchField(operation, ref advancedSearchSubject, string.Empty, nameof(AdvancedSearchSubject)),
            "from" => SetOwnedSearchField(operation, ref advancedSearchFrom, string.Empty, nameof(AdvancedSearchFrom)),
            "to" => SetOwnedSearchField(operation, ref advancedSearchTo, string.Empty, nameof(AdvancedSearchTo)),
            "after" => SetOwnedSearchField(operation, ref advancedSearchAfter, string.Empty, nameof(AdvancedSearchAfter)),
            "before" => SetOwnedSearchField(operation, ref advancedSearchBefore, string.Empty, nameof(AdvancedSearchBefore)),
            "folder" => SetOwnedSearchField(operation, ref selectedAdvancedSearchFolder,
                (SearchFolderFilterViewModel?)null, nameof(SelectedAdvancedSearchFolder)),
            "label" => SetOwnedSearchField(operation, ref selectedAdvancedSearchLabel,
                (SearchLabelFilterViewModel?)null, nameof(SelectedAdvancedSearchLabel)),
            "unread" or "read-state" => SetOwnedSearchField(operation, ref advancedSearchReadState, MailSearchReadState.Any, nameof(AdvancedSearchReadState)),
            "flagged" => SetOwnedSearchField(operation, ref advancedSearchFlaggedOnly, false, nameof(AdvancedSearchFlaggedOnly)),
            "importance" => SetOwnedSearchField(operation, ref advancedSearchImportance, MailSearchImportance.Any, nameof(AdvancedSearchImportance)),
            "vip" => SetOwnedSearchField(operation, ref advancedSearchVipContactsOnly, false, nameof(AdvancedSearchVipContactsOnly)),
            "drafts" => SetOwnedSearchField(operation, ref advancedSearchDraftsOnly, false, nameof(AdvancedSearchDraftsOnly)),
            "attachments" => SetOwnedSearchField(operation, ref advancedSearchHasAttachments, false, nameof(AdvancedSearchHasAttachments)),
            "reminders" => SetOwnedSearchField(operation, ref advancedSearchHasOpenReminder, false, nameof(AdvancedSearchHasOpenReminder)),
            "cleanup" => SetOwnedSearchField(operation, ref advancedSearchCleanupCandidate, false, nameof(AdvancedSearchCleanupCandidate)),
            "imported" => SetOwnedSearchField(operation, ref advancedSearchImportedOnly, false, nameof(AdvancedSearchImportedOnly)),
            "source" => true,
            _ => false
        };

    private bool ReplayOwnedSearchFilterState(MailSearchMutationState operation)
    {
        // An earlier observer can have faulted after field storage. Re-emit a
        // bounded complete family even for equal-value retry, then release only
        // a new verified page; never certify an incomplete callback prefix.
        string[] fields =
        [
            nameof(ActiveSavedSearchAccountScope), nameof(SearchText), nameof(AdvancedSearchSubject), nameof(AdvancedSearchFrom), nameof(AdvancedSearchTo),
            nameof(AdvancedSearchAfter), nameof(AdvancedSearchBefore),
            nameof(SelectedAdvancedSearchFolder), nameof(SelectedAdvancedSearchLabel),
            nameof(SelectedSavedSearch), nameof(AdvancedSearchReadState), nameof(AdvancedSearchUnreadOnly),
            nameof(AdvancedSearchReadOnly), nameof(AdvancedSearchReadStateIndex),
            nameof(AdvancedSearchImportance), nameof(AdvancedSearchImportanceIndex),
            nameof(AdvancedSearchVipContactsOnly), nameof(AdvancedSearchFlaggedOnly), nameof(AdvancedSearchDraftsOnly), nameof(AdvancedSearchHasAttachments),
            nameof(AdvancedSearchHasOpenReminder), nameof(AdvancedSearchCleanupCandidate),
            nameof(AdvancedSearchImportedOnly), nameof(SelectedMailboxSource),
            nameof(SelectedAccount), nameof(SelectedFolder)
        ];
        foreach (var field in fields)
        {
            if (!OwnsMailSearchMutation(operation)) return false;
            OnPropertyChanged(field);
            if (!OwnsMailSearchMutation(operation)) return false;
        }
        NotifySearchFiltersChanged(() => OwnsMailSearchMutation(operation));
        if (!OwnsMailSearchMutation(operation)) return false;
        NotifySavedSearchStateChanged(() => OwnsMailSearchMutation(operation));
        return OwnsMailSearchMutation(operation);
    }

    private void ReportHeldMailSearchMutation(MailSearchMutationState operation)
    {
        if (statusPresentationActor is null || operation.ContentOwner == 0 ||
            !statusPresentationActor.IsCurrentActor ||
            !OwnsMailSearchHeldContent(operation) ||
            operation.SearchExecutionIntent != mailSearchExecutionIntentRevision ||
            disposed) return;
        try
        {
            _ = MailLoading.TrySetErrorOwned(
                operation.SavedAccountScope is { Scope: { } heldScope } witness && !OwnsSavedSearchAccountScope(witness)
                    ? SavedSearchLibraryNamedText("account.unavailable", heldScope.DisplayName)
                    : "Matching messages could not be confirmed. Run Search to refresh this view.",
                () => !disposed &&
                    operation.SearchExecutionIntent == mailSearchExecutionIntentRevision &&
                    OwnsMailSearchHeldContent(operation));
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine(
                $"Search mutation hold notification failed: {error.GetType().Name}");
        }
    }

    private bool OwnsMailSearchHeldContent(MailSearchMutationState operation)
    {
        var pageOwner = Volatile.Read(ref operation.PageContentOwner);
        return mailContentPresentationLeaseGate.IsOwner(operation.ContentOwner) ||
            pageOwner != 0 && mailContentPresentationLeaseGate.IsOwner(pageOwner);
    }

    private async Task ReportHeldMailSearchMutationAsync(
        MailSearchMutationState operation, MailPageFailureAuthority pageFailure,
        Exception failure)
    {
        void ReportHeldPage()
        {
            if (statusPresentationActor is null ||
                !statusPresentationActor.IsCurrentActor ||
                pageFailure.RecoveryAttempted ||
                pageFailure.StatusAdmission() is not { } originalStatus) return;
            LoadingStateViewModel.TransitionWitness? errorAdmission = null;
            bool OwnsFailure() =>
                OwnsMailSearchMutation(operation, requireContentOwner: false) &&
                OwnsMailSearchHeldContent(operation) &&
                pageFailure.SourceContinuity() &&
                (errorAdmission ?? pageFailure.StatusAdmission()) is { } status &&
                MailLoading.OwnsTransitionWitness(status);
            if (!OwnsFailure()) return;
            // This is the one uncovered page failure attempt. An inner status
            // recovery already attempted, even if refused or faulted, cannot
            // be replayed by the outer graceful Search catch.
            pageFailure.RecoveryAttempted = true;
            var detail = failure is InvalidDataException or InvalidOperationException
                ? $"Matching messages could not be confirmed. {failure.Message} Run Search to refresh this view."
                : "Matching messages could not be confirmed. Run Search to refresh this view.";
            bool OwnsError()
            {
                // Retain the original expected witness until this separate
                // out slot exposes the setter's genuine Error admission.
                if (errorAdmission is { } admitted)
                    pageFailure.AdvanceStatus?.Invoke(admitted);
                return OwnsFailure();
            }
            _ = MailLoading.TrySetErrorAfterFailureOwned(detail, OwnsError,
                originalStatus, out errorAdmission, retainFailure: null);
        }
        try
        {
            if (statusPresentationActor is null ||
                statusPresentationActor.IsCurrentActor)
                ReportHeldPage();
            else
                _ = await PublishMailContentRefreshProjectionAsync(() =>
                {
                    ReportHeldPage();
                    return true;
                }, CancellationToken.None);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // Recovery notifications cannot replace the original page fault
            // or change the existing nonfatal Search completion policy.
            try
            {
                System.Diagnostics.Debug.WriteLine(
                    $"Search page hold notification failed: {error.GetType().Name}");
            }
            catch (Exception diagnostic) when (diagnostic is not OutOfMemoryException) { }
        }
    }

    private async Task RunMailSearchMutationAsync(
        MailSearchMutationKind kind, string? chip = null, string? nativeText = null,
        SavedSearchViewModel? savedSearch = null)
    {
        var operation = AdmitMailSearchMutation(kind, chip, nativeText, savedSearch);
        if (operation is not null)
            await RunMailSearchMutationAsync(operation);
    }

    private async Task RunAdmittedMailSearchMutationAsync(
        MailSearchMutationState operation)
    {
        if (statusPresentationActor is null || statusPresentationActor.IsCurrentActor)
        {
            _ = await RunMailSearchMutationAsync(operation);
            return;
        }
        Task<bool>? started = null;
        var admitted = await PublishMailContentRefreshProjectionAsync(() =>
        {
            if (!OwnsMailSearchMutation(operation)) return false;
            started = RunMailSearchMutationAsync(operation);
            return true;
        }, CancellationToken.None);
        if (admitted && started is not null)
            _ = await started;
    }

    private async Task<bool> RunMailSearchMutationAsync(MailSearchMutationState operation)
    {
        if (!OwnsMailSearchMutation(operation))
        {
            ReportHeldMailSearchMutation(operation);
            return false;
        }
        var previousSelectionSuppression = suppressSelectionLoads;
        var previousSourceSuppression = suppressSourceSelection;
        var previousSearchSuppression = suppressInboxSearchDispatch;
        suppressSelectionLoads = true;
        suppressSourceSelection = true;
        suppressInboxSearchDispatch = true;
        var prepared = false;
        try
        {
            prepared = ApplyOwnedMailSearchMutation(operation) &&
                ReplayOwnedSearchFilterState(operation);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine(
                $"Search mutation presentation held: {error.GetType().Name}");
        }
        finally
        {
            suppressInboxSearchDispatch = previousSearchSuppression;
            suppressSourceSelection = previousSourceSuppression;
            suppressSelectionLoads = previousSelectionSuppression;
            try { ObserveMailContentSuppressionExit(); }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                prepared = false;
                System.Diagnostics.Debug.WriteLine(
                    $"Search suppression recovery held: {error.GetType().Name}");
            }
        }
        if (!prepared || !OwnsMailSearchMutation(operation))
        {
            ReportHeldMailSearchMutation(operation);
            return false;
        }
        var previousSearch = searchCts;
        searchCts = null;
        try
        {
            try { previousSearch?.Cancel(); }
            finally { previousSearch?.Dispose(); }
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine(
                $"Previous search cancellation held: {error.GetType().Name}");
            ReportHeldMailSearchMutation(operation);
            return false;
        }
        if (searchCts is not null ||
            !OwnsMailSearchMutation(operation))
        {
            ReportHeldMailSearchMutation(operation);
            return false;
        }
        // The page producer reserves its own content owner, superseding the
        // mutation's provisional hold. Every other exact ingress dimension
        // remains fixed through the real joined page/reader publication.
        // The page producer and the final receipt check may run off the
        // headless actor after an await. This predicate is read-only there;
        // every mutation and publication still enters the actor separately.
        bool OwnsLoad() => OwnsMailSearchMutation(operation,
            requireContentOwner: false, requireActor: false);
        CancellationToken token;
        try { token = BeginMailLoad(OwnsLoad); }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine(
                $"Search load admission held: {error.GetType().Name}");
            ReportHeldMailSearchMutation(operation);
            return false;
        }
        if (token.IsCancellationRequested || !OwnsLoad()) return false;
        var generation = mailWorkspaceSession.LoadGeneration;
        bool StillOwned() => OwnsLoad() &&
            mailWorkspaceSession.OwnsLoad(generation, token);
        MailContentListReceipt? receipt;
        LoadingStateViewModel.TransitionWitness? completedLoading = null;
        var pageFailure = new MailPageFailureAuthority(
            MailLoading.CaptureTransitionWitness(),
            CaptureMailProjectionContinuation(StillOwned,
                compareVerifiedReaderReceipt: false, requireActor: false));
        try
        {
            receipt = await LoadMessagesWithVerifiedReceiptAsync(token,
                StillOwned, onPageOwnerReserved: owner =>
                    Volatile.Write(ref operation.PageContentOwner, owner),
                onVerifiedLoading: operation.Kind == MailSearchMutationKind.ApplySavedSearch
                    ? witness => completedLoading = witness : null,
                pageFailureAuthority: pageFailure);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            try
            {
                System.Diagnostics.Debug.WriteLine(
                    $"Search page/reader verification held: {error.GetType().Name}");
            }
            catch (Exception diagnostic) when (diagnostic is not OutOfMemoryException) { }
            await ReportHeldMailSearchMutationAsync(operation, pageFailure, error);
            return false;
        }
        if (operation.Kind == MailSearchMutationKind.ApplySavedSearch)
        {
            if (receipt is null) return false;
            return await PublishMailContentRefreshProjectionAsync(() =>
            {
                bool OwnsCompletion() => StillOwned() &&
                    ReferenceEquals(mailContentListReceipt, receipt) &&
                    OwnsMailContentListReceipt(receipt) &&
                    !mailContentPresentationLeaseGate.IsHeld && MailLoading.IsReady &&
                    completedLoading is { } witness &&
                    MailLoading.OwnsTransitionWitness(witness);
                if (!OwnsCompletion()) return false;
                var statusAssignment = unchecked(
                    Interlocked.Read(ref forwardStatusAssignmentVersion) + 1);
                if (!SetStatusText($"Smart mailbox: {operation.SavedSearch!.Name}",
                        assignment => assignment == statusAssignment && OwnsCompletion()))
                    return false;
                bool OwnsHeadline() => OwnsCompletion() &&
                    Interlocked.Read(ref forwardStatusAssignmentVersion) == statusAssignment;
                return AddAuditOwned("User", "Applied smart mailbox", "One smart mailbox",
                    OwnsHeadline) && OwnsHeadline();
            }, CancellationToken.None);
        }
        if (operation.Kind == MailSearchMutationKind.NativeInput && receipt is not null)
            _ = await PublishMailContentRefreshProjectionAsync(() =>
            {
                if (!StillOwned() || !OwnsMailContentListReceipt(receipt) ||
                    mailContentPresentationLeaseGate.IsHeld || !MailLoading.IsReady)
                    return false;
                AddAudit("User", "Search", string.IsNullOrWhiteSpace(searchText)
                    ? "Current folder" : "Local mailbox search");
                return StillOwned() && OwnsMailContentListReceipt(receipt);
            }, CancellationToken.None);
        return receipt is not null && StillOwned();
    }
}
