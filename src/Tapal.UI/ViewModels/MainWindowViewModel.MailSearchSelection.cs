using Tapal.Core.Contracts;
using Tapal.App.Services;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private long mailSearchFieldIntentRevision;
    private SavedSearchAccountScope? activeSavedSearchAccountScope;
    public SavedSearchAccountScope? ActiveSavedSearchAccountScope => activeSavedSearchAccountScope;

    private sealed record SavedSearchAccountScopeWitness(
        SavedSearchAccountScope? Scope, AccountNodeViewModel? Account, long AccountsRevision);

    private SavedSearchAccountScopeWitness CaptureSavedSearchAccountScope(SavedSearchAccountScope? scope)
    {
        var revision = historicalAccountNodes.Revision;
        return new(scope, FindSavedSearchAccountScopeAccount(Accounts, scope), revision);
    }

    private static AccountNodeViewModel? FindSavedSearchAccountScopeAccount(
        IEnumerable<AccountNodeViewModel> accounts, SavedSearchAccountScope? scope) =>
        scope is null ? null : accounts.FirstOrDefault(account =>
            !account.IsUnified && !account.IsLocalArchive && !account.IsLegacySampleCandidate &&
            string.Equals(account.Id, scope.AccountId, StringComparison.Ordinal) &&
            string.Equals(account.AccountIncarnationId, scope.AccountIncarnationId, StringComparison.Ordinal));

    private bool OwnsSavedSearchAccountScope(SavedSearchAccountScopeWitness witness) =>
        witness.Scope is null || witness.Scope.IsValid() && witness.Account is { } account &&
        witness.AccountsRevision == historicalAccountNodes.Revision &&
        string.Equals(account.Id, witness.Scope.AccountId, StringComparison.Ordinal) &&
        string.Equals(account.AccountIncarnationId, witness.Scope.AccountIncarnationId, StringComparison.Ordinal);

    private bool OwnsActiveSavedSearchAccountScope(SavedSearchAccountScopeWitness witness) =>
        Equals(activeSavedSearchAccountScope, witness.Scope) && OwnsSavedSearchAccountScope(witness);

    private string SavedSearchAccountScopeDetail(SavedSearchAccountScope? scope) => scope is null
        ? SavedSearchLibraryText("account.workspace")
        : SavedSearchLibraryNamedText(OwnsSavedSearchAccountScope(CaptureSavedSearchAccountScope(scope))
            ? "account.local" : "account.unavailable", scope.DisplayName);

    // A public query edit reserves the content hold before PropertyChanging.
    // An internal snapshot restore passes its exact outer owner explicitly.
    // The shared intent revision prevents an older setter from writing after
    // any nested search-field choice, including a different field.
    private bool SetMailSearchField<T>(
        ref T field, T value, string propertyName,
        long existingContentOwner = 0, bool runSearchAfterChanged = false,
        bool savedSearchState = false, Func<bool>? continuation = null,
        string? changingPropertyName = null)
    {
        try
        {
            if (statusPresentationActor is { IsCurrentActor: false })
                throw new StatusPresentationAffinityException();
            var intent = checked(++mailSearchFieldIntentRevision);
            if (EqualityComparer<T>.Default.Equals(field, value)) return true;
            var owner = existingContentOwner != 0
                ? existingContentOwner
                : statusPresentationActor is null
                    ? 0 : ReserveMailContentHoldBeforeContextNotification();
            bool Owns() => intent == mailSearchFieldIntentRevision &&
                (owner == 0 || mailContentPresentationLeaseGate.IsOwner(owner)) &&
                continuation?.Invoke() != false;
            if (!Owns()) return false;
            Interlocked.Increment(ref selectedOriginalEmlScopeGeneration);
            RunMailListNotification(() => OnPropertyChanging(changingPropertyName ?? propertyName));
            if (!Owns()) return false;
            field = value;
            if (!Owns()) return false;
            RunMailListNotification(() =>
            {
                if (savedSearchState) NotifySavedSearchStateChanged(Owns);
                else NotifySearchFiltersChanged(Owns);
            });
            if (!Owns()) return false;
            RunMailListNotification(() => OnPropertyChanged(propertyName));
            if (!Owns()) return false;
            if (existingContentOwner == 0 && !runSearchAfterChanged &&
                !suppressInboxSearchDispatch && initialized && owner != 0)
            {
                var loading = MailLoading.TrySetErrorOwned(
                    "Search filters changed. Run Search to verify the matching messages.", Owns);
                if (loading.NotificationFailure is { } failure)
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
                if (!loading.IsConfirmed || !Owns()) return false;
            }
            if (runSearchAfterChanged && initialized && HasRealAccounts &&
                !suppressInboxSearchDispatch)
                _ = SearchAsync();
            return Owns();
        }
        finally { RunMailListNotification(NotifyMailRefreshUndoSourceChangedSafely); }
    }

    public string SearchText
    {
        get => searchText;
        set => _ = SetMailSearchField(ref searchText, value, nameof(SearchText), runSearchAfterChanged: true);
    }

    public string AdvancedSearchSubject
    {
        get => advancedSearchSubject;
        set => _ = SetMailSearchField(ref advancedSearchSubject, value, nameof(AdvancedSearchSubject));
    }

    public string AdvancedSearchFrom
    {
        get => advancedSearchFrom;
        set => _ = SetMailSearchField(ref advancedSearchFrom, value, nameof(AdvancedSearchFrom));
    }

    public string AdvancedSearchTo
    {
        get => advancedSearchTo;
        set => _ = SetMailSearchField(ref advancedSearchTo, value, nameof(AdvancedSearchTo));
    }

    public string AdvancedSearchAfter
    {
        get => advancedSearchAfter;
        set => _ = SetMailSearchField(ref advancedSearchAfter, value, nameof(AdvancedSearchAfter));
    }

    public string AdvancedSearchBefore
    {
        get => advancedSearchBefore;
        set => _ = SetMailSearchField(ref advancedSearchBefore, value, nameof(AdvancedSearchBefore));
    }

    public SearchFolderFilterViewModel? SelectedAdvancedSearchFolder
    {
        get => selectedAdvancedSearchFolder;
        set
        {
            if (value is null && clearingFolderProjectionSearchChoices) return;
            _ = SetMailSearchField(ref selectedAdvancedSearchFolder, value, nameof(SelectedAdvancedSearchFolder));
        }
    }

    public SearchLabelFilterViewModel? SelectedAdvancedSearchLabel
    {
        get => selectedAdvancedSearchLabel;
        set
        {
            if (value is null && clearingFolderProjectionSearchChoices) return;
            _ = SetMailSearchField(ref selectedAdvancedSearchLabel, value, nameof(SelectedAdvancedSearchLabel));
        }
    }

    // One field owns every UI choice; the historical bool remains a compatible input.
    public MailSearchReadState AdvancedSearchReadState
    {
        get => advancedSearchReadState;
        set => _ = SetMailSearchField(ref advancedSearchReadState, value, nameof(AdvancedSearchReadState));
    }

    public bool AdvancedSearchUnreadOnly
    {
        get => advancedSearchReadState == MailSearchReadState.Unread;
        set => _ = SetMailSearchField(ref advancedSearchReadState,
            value ? MailSearchReadState.Unread : MailSearchReadState.Any,
            nameof(AdvancedSearchReadState), changingPropertyName: nameof(AdvancedSearchUnreadOnly));
    }

    public bool AdvancedSearchReadOnly => advancedSearchReadState == MailSearchReadState.Read;

    public int AdvancedSearchReadStateIndex
    {
        get => Enum.IsDefined(advancedSearchReadState) ? (int)advancedSearchReadState : -1;
        set => AdvancedSearchReadState = (MailSearchReadState)value;
    }

    private string SearchReadStateLabel => advancedSearchReadState switch
    {
        MailSearchReadState.Any => SavedSearchLibraryText("read-state.any"),
        MailSearchReadState.Unread => SavedSearchLibraryText("read-state.unread"),
        MailSearchReadState.Read => SavedSearchLibraryText("read-state.read"),
        _ => SavedSearchLibraryText("read-state.invalid")
    };

    public bool AdvancedSearchFlaggedOnly
    {
        get => advancedSearchFlaggedOnly;
        set => _ = SetMailSearchField(ref advancedSearchFlaggedOnly, value, nameof(AdvancedSearchFlaggedOnly));
    }

    public MailSearchImportance AdvancedSearchImportance
    {
        get => advancedSearchImportance;
        set => _ = SetMailSearchField(ref advancedSearchImportance, value, nameof(AdvancedSearchImportance));
    }

    public bool HasImportanceSearchFilter => advancedSearchImportance != MailSearchImportance.Any;

    public int AdvancedSearchImportanceIndex
    {
        get => Enum.IsDefined(advancedSearchImportance) ? (int)advancedSearchImportance : -1;
        set => AdvancedSearchImportance = (MailSearchImportance)value;
    }

    private string SearchImportanceLabel(MailSearchImportance value, Tapal.App.Localization.TapalShellLocalizationState? captions = null) =>
        SavedSearchLibraryText(value switch
        {
            MailSearchImportance.Any => "importance.any",
            MailSearchImportance.High => "importance.high",
            MailSearchImportance.Normal => "importance.normal",
            MailSearchImportance.Low => "importance.low",
            _ => "importance.invalid"
        }, captions);

    public bool AdvancedSearchVipContactsOnly
    {
        get => advancedSearchVipContactsOnly;
        set => _ = SetMailSearchField(ref advancedSearchVipContactsOnly, value, nameof(AdvancedSearchVipContactsOnly));
    }

    public bool AdvancedSearchDraftsOnly
    {
        get => advancedSearchDraftsOnly;
        set => _ = SetMailSearchField(ref advancedSearchDraftsOnly, value, nameof(AdvancedSearchDraftsOnly));
    }

    public bool AdvancedSearchHasAttachments
    {
        get => advancedSearchHasAttachments;
        set => _ = SetMailSearchField(ref advancedSearchHasAttachments, value, nameof(AdvancedSearchHasAttachments));
    }

    public bool AdvancedSearchHasOpenReminder
    {
        get => advancedSearchHasOpenReminder;
        set => _ = SetMailSearchField(ref advancedSearchHasOpenReminder, value, nameof(AdvancedSearchHasOpenReminder));
    }

    public bool AdvancedSearchCleanupCandidate
    {
        get => advancedSearchCleanupCandidate;
        set => _ = SetMailSearchField(ref advancedSearchCleanupCandidate, value, nameof(AdvancedSearchCleanupCandidate));
    }

    public bool AdvancedSearchImportedOnly
    {
        get => advancedSearchImportedOnly;
        set => _ = SetMailSearchField(ref advancedSearchImportedOnly, value, nameof(AdvancedSearchImportedOnly));
    }

    public SavedSearchViewModel? SelectedSavedSearch
    {
        get => selectedSavedSearch;
        set => _ = SetMailSearchField(ref selectedSavedSearch, value, nameof(SelectedSavedSearch), savedSearchState: true);
    }


    private bool ApplySavedSearchFields(
        SavedSearchViewModel search, long owner, Func<bool> owns,
        MailSearchMutationState? operation = null)
    {
        bool SetField<T>(ref T field, T value, string name) => operation is null
            ? SetMailSearchField(ref field, value, name, existingContentOwner: owner, continuation: owns)
            : SetOwnedSearchField(operation, ref field, value, name);
        if (!owns()) return false;
        if (!SetField(ref activeSavedSearchAccountScope, search.AccountScope,
                nameof(ActiveSavedSearchAccountScope)) || !owns()) return false;
        if (!SetField(ref searchText, search.SearchText, nameof(SearchText)) || !owns()) return false;
        if (!SetField(ref advancedSearchSubject, search.Subject, nameof(AdvancedSearchSubject)) || !owns()) return false;
        if (!SetField(ref advancedSearchFrom, search.From, nameof(AdvancedSearchFrom)) || !owns()) return false;
        if (!SetField(ref advancedSearchTo, search.To, nameof(AdvancedSearchTo)) || !owns()) return false;
        if (!SetField(ref advancedSearchAfter, search.After, nameof(AdvancedSearchAfter)) || !owns()) return false;
        if (!SetField(ref advancedSearchBefore, search.Before, nameof(AdvancedSearchBefore)) || !owns()) return false;
        if (!SetField(ref selectedAdvancedSearchFolder, FindSearchFolder(search.FolderId), nameof(SelectedAdvancedSearchFolder)) || !owns()) return false;
        if (!SetField(ref selectedAdvancedSearchLabel, FindSearchLabel(search.LabelId), nameof(SelectedAdvancedSearchLabel)) || !owns()) return false;
        if (!SetField(ref advancedSearchReadState, MailSearchQuery.ResolveReadState(search.UnreadOnly, search.ReadOnly), nameof(AdvancedSearchReadState)) || !owns()) return false;
        if (!SetField(ref advancedSearchFlaggedOnly, search.FlaggedOnly, nameof(AdvancedSearchFlaggedOnly)) || !owns()) return false;
        if (!SetField(ref advancedSearchImportance, search.Importance, nameof(AdvancedSearchImportance)) || !owns()) return false;
        if (!SetField(ref advancedSearchVipContactsOnly, search.VipContactsOnly, nameof(AdvancedSearchVipContactsOnly)) || !owns()) return false;
        if (!SetField(ref advancedSearchDraftsOnly, search.DraftsOnly, nameof(AdvancedSearchDraftsOnly)) || !owns()) return false;
        if (!SetField(ref advancedSearchHasAttachments, search.HasAttachments, nameof(AdvancedSearchHasAttachments)) || !owns()) return false;
        if (!SetField(ref advancedSearchHasOpenReminder, search.HasOpenReminder, nameof(AdvancedSearchHasOpenReminder)) || !owns()) return false;
        if (!SetField(ref advancedSearchCleanupCandidate, search.IsCleanupCandidate, nameof(AdvancedSearchCleanupCandidate)) || !owns()) return false;
        if (!SetField(ref advancedSearchImportedOnly, search.ImportedOnly, nameof(AdvancedSearchImportedOnly)) || !owns()) return false;
        return owns();
    }

    private bool ClearMailSearchFieldsForContentOwner(
        long owner, Func<bool> owns, Action? reserveOwnedFieldIntent = null)
    {
        bool Clear<T>(ref T field, T value, string name, bool savedSearchState = false)
        {
            if (!owns()) return false;
            reserveOwnedFieldIntent?.Invoke();
            return SetMailSearchField(ref field, value, name, owner,
                savedSearchState: savedSearchState, continuation: owns) && owns();
        }
        if (!owns()) return false;
        return Clear(ref activeSavedSearchAccountScope, null,
                nameof(ActiveSavedSearchAccountScope)) && owns() &&
            Clear(ref searchText, string.Empty, nameof(SearchText)) && owns() &&
            Clear(ref advancedSearchSubject, string.Empty, nameof(AdvancedSearchSubject)) && owns() &&
            Clear(ref advancedSearchFrom, string.Empty, nameof(AdvancedSearchFrom)) && owns() &&
            Clear(ref advancedSearchTo, string.Empty, nameof(AdvancedSearchTo)) && owns() &&
            Clear(ref advancedSearchAfter, string.Empty, nameof(AdvancedSearchAfter)) && owns() &&
            Clear(ref advancedSearchBefore, string.Empty, nameof(AdvancedSearchBefore)) && owns() &&
            Clear(ref selectedAdvancedSearchFolder, null, nameof(SelectedAdvancedSearchFolder)) && owns() &&
            Clear(ref selectedAdvancedSearchLabel, null, nameof(SelectedAdvancedSearchLabel)) && owns() &&
            Clear(ref selectedSavedSearch, null, nameof(SelectedSavedSearch), savedSearchState: true) && owns() &&
            Clear(ref advancedSearchReadState, MailSearchReadState.Any, nameof(AdvancedSearchReadState)) && owns() &&
            Clear(ref advancedSearchFlaggedOnly, false, nameof(AdvancedSearchFlaggedOnly)) && owns() &&
            Clear(ref advancedSearchImportance, MailSearchImportance.Any, nameof(AdvancedSearchImportance)) && owns() &&
            Clear(ref advancedSearchVipContactsOnly, false, nameof(AdvancedSearchVipContactsOnly)) && owns() &&
            Clear(ref advancedSearchDraftsOnly, false, nameof(AdvancedSearchDraftsOnly)) && owns() &&
            Clear(ref advancedSearchHasAttachments, false, nameof(AdvancedSearchHasAttachments)) && owns() &&
            Clear(ref advancedSearchHasOpenReminder, false, nameof(AdvancedSearchHasOpenReminder)) && owns() &&
            Clear(ref advancedSearchCleanupCandidate, false, nameof(AdvancedSearchCleanupCandidate)) && owns() &&
            Clear(ref advancedSearchImportedOnly, false, nameof(AdvancedSearchImportedOnly)) && owns();
    }
}
