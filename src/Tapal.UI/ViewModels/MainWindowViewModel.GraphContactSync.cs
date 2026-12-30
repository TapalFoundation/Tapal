using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Tapal.Core.Contracts;
using Tapal.App.Services;
using Tapal.Platform;
using Tapal.Core.Domain;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private const int GraphContactSyncStatusHistoryLimit = 32;
    private const string GraphContactSyncIdleStatus =
        "The selected Microsoft contact folder has not been synced from this panel.";
    private readonly Dictionary<string, GraphContactSyncPresentation> graphContactSyncByAccountId =
        new(StringComparer.Ordinal);
    private readonly LinkedList<string> graphContactSyncStatusOrder = new();
    private GraphContactSyncPresentation? graphContactDurableHealth;
    private GraphContactSyncPresentation? graphContactDurableRequestedSelection;
    private long graphContactDurableHealthVersion;
    private bool isGraphContactSyncRunning;
    private string? activeGraphContactSyncAccountId;
    private long graphContactFolderChoiceVersion;
    private bool graphContactFolderRefreshRunning;
    private ContactProviderFolderListingReceipt? graphContactFolderListingReceipt;

    public ObservableCollection<ContactProviderFolderOptionViewModel> SelectedGraphContactFolderOptions { get; } = [];

    private ContactProviderFolderOptionViewModel? selectedGraphContactFolderOption;
    private long selectedGraphContactFolderOptionRefreshRevision;
    public ContactProviderFolderOptionViewModel? SelectedGraphContactFolderOption
    {
        get => selectedGraphContactFolderOption;
        set => _ = TrySetSelectedGraphContactFolderOptionOwned(value, static () => true);
    }
    private bool TrySetSelectedGraphContactFolderOptionOwned(ContactProviderFolderOptionViewModel? value, Func<bool> owns) =>
        TrySetMailRefreshField(ref selectedGraphContactFolderOption, value, nameof(SelectedGraphContactFolderOption),
            ref selectedGraphContactFolderOptionRefreshRevision, () => Volatile.Read(ref selectedGraphContactFolderOptionRefreshRevision), owns, current => { if (current()) OnPropertyChanged(nameof(CanApplySelectedGraphContactFolder)); });

    private string selectedGraphContactFolderChoiceStatus =
        "Refresh named Microsoft folders for the selected account before choosing one.";
    private long selectedGraphContactFolderChoiceStatusRefreshRevision;
    public string SelectedGraphContactFolderChoiceStatus
    {
        get => selectedGraphContactFolderChoiceStatus;
        set => _ = TrySetSelectedGraphContactFolderChoiceStatusOwned(value, static () => true);
    }
    private bool TrySetSelectedGraphContactFolderChoiceStatusOwned(string value, Func<bool> owns) =>
        TrySetMailRefreshField(ref selectedGraphContactFolderChoiceStatus, value, nameof(SelectedGraphContactFolderChoiceStatus),
            ref selectedGraphContactFolderChoiceStatusRefreshRevision, () => Volatile.Read(ref selectedGraphContactFolderChoiceStatusRefreshRevision), owns);

    private string selectedGraphContactFolderChoiceRecoveryAction =
        "A folder choice is saved only after a complete current-account inventory.";
    private long selectedGraphContactFolderChoiceRecoveryActionRefreshRevision;
    public string SelectedGraphContactFolderChoiceRecoveryAction
    {
        get => selectedGraphContactFolderChoiceRecoveryAction;
        set => _ = TrySetSelectedGraphContactFolderChoiceRecoveryActionOwned(value, static () => true);
    }
    private bool TrySetSelectedGraphContactFolderChoiceRecoveryActionOwned(string value, Func<bool> owns) =>
        TrySetMailRefreshField(ref selectedGraphContactFolderChoiceRecoveryAction, value, nameof(SelectedGraphContactFolderChoiceRecoveryAction),
            ref selectedGraphContactFolderChoiceRecoveryActionRefreshRevision, () => Volatile.Read(ref selectedGraphContactFolderChoiceRecoveryActionRefreshRevision), owns);

    private sealed record GraphContactSyncPresentation(
        string? WriterGeneration,
        string? AccountIncarnationId,
        ProviderContactFolderSelection? FolderSelection,
        string SecretName,
        string EmailAddress,
        MicrosoftOAuthPrincipal? Principal,
        string Status,
        string RecoveryAction)
    {
        public bool Matches(StoredImapSmtpAccount account) =>
            string.Equals(WriterGeneration, account.WriterGeneration, StringComparison.Ordinal) &&
            string.Equals(AccountIncarnationId, account.AccountIncarnationId, StringComparison.Ordinal) &&
            Equals(FolderSelection, account.ContactFolderSelection) &&
            string.Equals(SecretName, account.SecretName, StringComparison.Ordinal) &&
            string.Equals(EmailAddress, account.EmailAddress, StringComparison.Ordinal) &&
            Principal == account.MicrosoftPrincipal;
    }

    private StoredImapSmtpAccount? SelectedGraphContactAccount =>
        SelectedAccount is { IsUnified: false, IsLocalArchive: false } selected
            ? contactWritebackAccounts.FirstOrDefault(account =>
                string.Equals(account.AccountId, selected.Id, StringComparison.Ordinal) &&
                string.Equals(account.ProviderProfileId, "microsoft-graph", StringComparison.Ordinal))
            : null;

    public bool IsSelectedGraphContactFolderAccount =>
        graphSelectedContactFolderSyncService is not null && SelectedGraphContactAccount is not null;

    public bool CanSyncSelectedGraphContactFolder =>
        AllowsAppEffect(TapalAppEffect.PersonalInformation) && !disposed && graphSelectedContactFolderSyncService is not null &&
        !isGraphContactSyncRunning && !graphContactFolderRefreshRunning &&
        SelectedGraphContactAccount is { } account &&
        account.ContactFolderSelection is
            { Mode: ProviderContactFolderSelection.SpecificFolderMode, IsSpecificFolder: true } &&
        !AccountConfigurationStore.IsConnectionVerificationHeld(account) &&
        (account.SyncPolicy?.IsEnabled ?? true);

    public string SelectedGraphContactFolderSyncStatus
    {
        get
        {
            var account = SelectedGraphContactAccount;
            if (account is null) return "Select a connected Microsoft account to sync one named contact folder.";
            if (AccountConfigurationStore.IsConnectionVerificationHeld(account))
                return "This Microsoft connection is held for account recovery.";
            if (!(account.SyncPolicy?.IsEnabled ?? true))
                return "Contact sync is paused with this account's sync policy.";
            if (account.ContactFolderSelection is not
                { Mode: ProviderContactFolderSelection.SpecificFolderMode, IsSpecificFolder: true })
                return "Choose and apply one named Microsoft contact folder before syncing.";
            if (graphContactSyncByAccountId.TryGetValue(account.AccountId, out var recent) &&
                recent.Matches(account))
                return recent.Status;
            if (graphContactDurableHealth is { } durable && durable.Matches(account))
                return durable.Status;
            return GraphContactSyncIdleStatus;
        }
    }

    public string SelectedGraphContactFolderSyncRecoveryAction
    {
        get
        {
            var account = SelectedGraphContactAccount;
            if (account is null) return "Select a Microsoft account and refresh Contacts.";
            if (AccountConfigurationStore.IsConnectionVerificationHeld(account))
                return "Complete the connection's explicit verification and local recovery before syncing contacts.";
            if (!(account.SyncPolicy?.IsEnabled ?? true))
                return "Resume this account's sync policy, then review the selected folder again.";
            if (account.ContactFolderSelection is not
                { Mode: ProviderContactFolderSelection.SpecificFolderMode, IsSpecificFolder: true })
                return "Use the verified folder listing to choose a named top-level folder for this account.";
            if (graphContactSyncByAccountId.TryGetValue(account.AccountId, out var recent) &&
                recent.Matches(account))
                return recent.RecoveryAction;
            if (graphContactDurableHealth is { } durable && durable.Matches(account))
                return durable.RecoveryAction;
            return "Only this selected named folder will be read. Older or conflicting local sync history stays on hold for review.";
        }
    }

    private void NotifySelectedGraphContactFolderSyncChanged(SelectedAccountFlight? flight = null,
        Func<bool>? continuation = null, Action<Task>? join = null)
    {
        bool Owns() => MayContinueSelectedAccountFlight(flight) && continuation?.Invoke() != false;
        if (!Owns()) return;
        // The account list can finish loading after SelectedAccount changes.
        // Start exactly one local custody read for that selected tuple.
        if (!disposed && graphSelectedContactFolderSyncService is not null &&
            SelectedGraphContactAccount is { } healthAccount &&
            healthAccount.ContactFolderSelection is
                { Mode: ProviderContactFolderSelection.SpecificFolderMode, IsSpecificFolder: true } &&
            (graphContactDurableRequestedSelection is not { } requested ||
             !requested.Matches(healthAccount)))
        {
            RequestSelectedGraphContactDurableHealth(flight, continuation, join);
            return;
        }
        // Account refresh can replace the selected generation while a prior
        // listing remains visible. Drop its receipt and choices immediately.
        if (graphContactFolderListingReceipt is { } receipt &&
            (SelectedGraphContactAccount is not { } current ||
             !receipt.MatchesCurrentAccount(current)))
        {
            graphContactFolderListingReceipt = null;
            if (!Owns()) return;
            SelectedGraphContactFolderOptions.Clear();
            if (!Owns()) return;
            if (!TrySetSelectedGraphContactFolderOptionOwned(null, Owns)) return;
            if (!Owns()) return;
            if (!TrySetSelectedGraphContactFolderChoiceStatusOwned(
                "The Microsoft account changed; the earlier folder listing is no longer current.", Owns)) return;
            if (!Owns()) return;
            if (!TrySetSelectedGraphContactFolderChoiceRecoveryActionOwned(
                "Refresh named folders for the current account before applying a scope.", Owns)) return;
            if (!Owns()) return;
        }
        OnPropertyChanged(nameof(IsSelectedGraphContactFolderAccount));
        if (!Owns()) return;
        OnPropertyChanged(nameof(CanSyncSelectedGraphContactFolder));
        if (!Owns()) return;
        OnPropertyChanged(nameof(SelectedGraphContactFolderSyncStatus));
        if (!Owns()) return;
        OnPropertyChanged(nameof(SelectedGraphContactFolderSyncRecoveryAction));
        if (!Owns()) return;
        OnPropertyChanged(nameof(CanRefreshSelectedGraphContactFolders));
        if (!Owns()) return;
        OnPropertyChanged(nameof(CanApplySelectedGraphContactFolder));
        if (!Owns()) return;
        OnPropertyChanged(nameof(HasSelectedGraphContactFolderOptions));
    }


    private void OnSelectedGraphContactAccountChanged(SelectedAccountFlight? flight = null,
        Func<bool>? continuation = null, Action<Task>? join = null)
    {
        bool Owns() => MayContinueSelectedAccountFlight(flight) && continuation?.Invoke() != false;
        if (!Owns()) return;
        RequestSelectedGraphContactDurableHealth(flight, Owns, join);
        if (!Owns()) return;
        ClearSelectedGraphContactFolderChoices(flight, Owns, join);
        if (!Owns()) return;
        if (!TrySetSelectedGraphContactFolderChoiceStatusOwned(
                "Refresh named Microsoft folders for the selected account before choosing one.", Owns)) return;
        if (!TrySetSelectedGraphContactFolderChoiceRecoveryActionOwned(
                "A folder choice is saved only after a complete current-account inventory.", Owns)) return;
        if (!Owns()) return;
        NotifySelectedGraphContactFolderSyncChanged(flight, Owns, join);
    }

    private readonly JoinedLocalReadWork mailRefreshGraphHealthReads = new();

    private async Task CompleteRegisteredGraphHealthReadAsync(
        StoredImapSmtpAccount account, long version, SelectedAccountFlight? flight,
        Func<bool>? continuation, JoinedLocalReadWork.Registration registration,
        TaskCompletionSource<bool> settlement)
    {
        Exception? firstFailure = null;
        try
        {
            // Create and join the actual task inside the lease owner's scope.
            // The caller has already retained settlement before this can start.
            await RefreshSelectedGraphContactDurableHealthAsync(account, version, flight, continuation);
        }
        catch (Exception error) { firstFailure = error; }
        finally
        {
            try { registration.Dispose(); }
            catch (Exception error) { firstFailure ??= error; }
            if (firstFailure is null) settlement.TrySetResult(true);
            else settlement.TrySetException(firstFailure);
        }
    }

    private void RequestSelectedGraphContactDurableHealth(SelectedAccountFlight? flight = null,
        Func<bool>? continuation = null, Action<Task>? join = null)
    {
        bool Owns() => MayContinueSelectedAccountFlight(flight) && continuation?.Invoke() != false;
        if (!Owns()) return;
        var unstarted = continuation is null ? null :
            mailRefreshGraphHealthReads.TryRegister(out _);
        if (continuation is not null && unstarted is null) return;
        TaskCompletionSource<bool>? settlement = null;
        Exception? firstFailure = null;
        try
        {
            // Successful registration is protected before any selected-account
            // getter, tuple DTO, join-list growth or actual read can throw.
            var version = ++graphContactDurableHealthVersion;
            graphContactDurableHealth = null;
            graphContactDurableRequestedSelection = null;
            if (!disposed && graphSelectedContactFolderSyncService is not null &&
                SelectedGraphContactAccount is { } account &&
                account.ContactFolderSelection is
                    { Mode: ProviderContactFolderSelection.SpecificFolderMode, IsSpecificFolder: true })
            {
                graphContactDurableRequestedSelection = new GraphContactSyncPresentation(
                    account.WriterGeneration, account.AccountIncarnationId,
                    account.ContactFolderSelection, account.SecretName,
                    account.EmailAddress, account.MicrosoftPrincipal, string.Empty, string.Empty);
                if (!Owns()) return;
                if (unstarted is not null)
                {
                    settlement = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    if (join is not null) join(settlement.Task);
                    else _ = settlement.Task.ContinueWith(static completed => _ = completed.Exception,
                        CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                        TaskScheduler.Default);
                    // A failed join insertion occurs before any read starts.
                    // After launch only this async owner retires the lease;
                    // settlement completes after its actual task has settled.
                    _ = CompleteRegisteredGraphHealthReadAsync(account, version, flight, continuation,
                        unstarted, settlement);
                    unstarted = null;
                }
                else _ = RefreshSelectedGraphContactDurableHealthAsync(account, version, flight, continuation);
            }
            if (!Owns()) return;
            NotifySelectedGraphContactFolderSyncChanged(flight, continuation, join);
        }
        catch (Exception error)
        {
            firstFailure = error;
        }
        finally
        {
            if (unstarted is not null)
            {
                try { unstarted.Dispose(); }
                catch (Exception error) { firstFailure ??= error; }
                // No actual read started on this branch. A retained join item
                // represents settled retirement; the synchronous caller keeps
                // the original admission/publication failure separately.
                try { settlement?.TrySetResult(false); }
                catch (Exception error) { firstFailure ??= error; }
            }
            if (firstFailure is not null)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(firstFailure).Throw();
        }
    }

    private async Task RefreshSelectedGraphContactDurableHealthAsync(
        StoredImapSmtpAccount account, long version, SelectedAccountFlight? flight = null,
        Func<bool>? continuation = null)
    {
        bool Owns() => MayContinueSelectedAccountFlight(flight) && continuation?.Invoke() != false;
        if (!Owns()) return;
        string status;
        string recovery;
        try
        {
            var health = await graphSelectedContactFolderSyncService!.ObserveSelectedFolderHealthAsync(
                account.AccountId, startupLifetimeCancellation.Token);
            (status, recovery) = health.Kind switch
            {
                GraphSelectedContactFolderHealthKind.NoCursor => (
                    "Local custody has no admitted cursor for this named folder. This status made no provider request.",
                    "Use Sync selected Microsoft contact folder to request a complete first read."),
                GraphSelectedContactFolderHealthKind.SavedCursor
                    when health.CursorGeneration is > 0 => (
                    $"Local custody records cursor generation {health.CursorGeneration} for this named folder; current provider freshness is unknown.",
                    "Use an explicit selected-folder sync to check Microsoft Graph for later changes."),
                GraphSelectedContactFolderHealthKind.CustodyHeld => (
                    "This named folder has older, conflicting, or incomplete local custody; no provider read was made for this status.",
                    "Review the saved contact history before attempting another selected-folder sync."),
                _ => (
                    "The selected Microsoft account or named folder changed while local custody was read.",
                    "Refresh the account and verify its named folder before syncing.")
            };
        }
        catch (OperationCanceledException) when (startupLifetimeCancellation.IsCancellationRequested)
        {
            return;
        }
        catch (Exception)
        {
            status = "Local contact-folder custody could not be read; provider freshness is unknown.";
            recovery = "Review local storage and the selected Microsoft account before syncing this folder.";
        }

        void Publish()
        {
            if (!Owns()) return;
            var current = SelectedGraphContactAccount;
            if (disposed || version != graphContactDurableHealthVersion || current is null ||
                !HasSameContactFolderConnection(account, current) ||
                !Equals(account.ContactFolderSelection, current.ContactFolderSelection) ||
                !string.Equals(account.DisplayName, current.DisplayName, StringComparison.Ordinal) ||
                (account.SyncPolicy?.IsEnabled ?? true) != (current.SyncPolicy?.IsEnabled ?? true))
                return;
            graphContactDurableHealth = new GraphContactSyncPresentation(
                account.WriterGeneration, account.AccountIncarnationId,
                account.ContactFolderSelection, account.SecretName,
                account.EmailAddress, account.MicrosoftPrincipal, status, recovery);
            if (!Owns()) return;
            NotifySelectedGraphContactFolderSyncChanged(flight, continuation);
        }
        if (continuation is null) Publish();
        else _ = await PublishMailContentRefreshProjectionAsync(() =>
        {
            if (!Owns()) return false;
            Publish();
            return Owns();
        }, CancellationToken.None);
    }

    private long ClearSelectedGraphContactFolderChoices(SelectedAccountFlight? flight = null,
        Func<bool>? continuation = null, Action<Task>? join = null)
    {
        bool Owns() => MayContinueSelectedAccountFlight(flight) && continuation?.Invoke() != false;
        if (!Owns()) return graphContactFolderChoiceVersion;
        var version = ++graphContactFolderChoiceVersion;
        graphContactFolderListingReceipt = null;
        SelectedGraphContactFolderOptions.Clear();
        if (!Owns()) return version;
        if (!TrySetSelectedGraphContactFolderOptionOwned(null, Owns)) return version;
        if (!Owns()) return version;
        NotifySelectedGraphContactFolderSyncChanged(flight, continuation, join);
        return version;
    }

    public bool HasSelectedGraphContactFolderOptions =>
        SelectedGraphContactFolderOptions.Count > 0;

    public bool CanRefreshSelectedGraphContactFolders =>
        AllowsAppEffect(TapalAppEffect.PersonalInformation) && !disposed && !isGraphContactSyncRunning && !graphContactFolderRefreshRunning &&
        SelectedGraphContactAccount is { } account &&
        !AccountConfigurationStore.IsConnectionVerificationHeld(account) &&
        (account.SyncPolicy?.IsEnabled ?? true);

    public bool CanApplySelectedGraphContactFolder
    {
        get
        {
            var account = SelectedGraphContactAccount;
            var option = SelectedGraphContactFolderOption;
            var receipt = graphContactFolderListingReceipt;
            return AllowsAppEffect(TapalAppEffect.PersonalInformation) &&
                !disposed && !isGraphContactSyncRunning && !graphContactFolderRefreshRunning &&
                account is not null && option is not null && receipt is not null &&
                !AccountConfigurationStore.IsConnectionVerificationHeld(account) &&
                (account.SyncPolicy?.IsEnabled ?? true) &&
                receipt.MatchesCurrentAccount(account) &&
                ReferenceEquals(option.Option.ListingReceipt, receipt) &&
                SelectedGraphContactFolderOptions.Any(candidate => ReferenceEquals(candidate, option)) &&
                option.Option.Mode == ProviderContactFolderSelection.SpecificFolderMode &&
                option.Option.ToSelection().IsSpecificFolder &&
                !Equals(account.ContactFolderSelection, option.Option.ToSelection());
        }
    }

    private void HoldSelectedGraphContactFolderChoices(string status, string recovery)
    {
        ClearSelectedGraphContactFolderChoices();
        SelectedGraphContactFolderChoiceStatus = status;
        SelectedGraphContactFolderChoiceRecoveryAction = recovery;
        StatusText = "Microsoft contact folder choice needs review";
        AddAudit("TAPAL", "Graph contact folder choice held", "No selection saved");
    }

    [RelayCommand]
    private async Task RefreshSelectedGraphContactFoldersAsync()
    {
        var account = SelectedGraphContactAccount;
        if (!CanRefreshSelectedGraphContactFolders || account is null)
            return;
        var version = ClearSelectedGraphContactFolderChoices();
        graphContactFolderRefreshRunning = true;
        SelectedGraphContactFolderChoiceStatus =
            "Verifying the connected Microsoft account and reading its complete top-level contact-folder list...";
        SelectedGraphContactFolderChoiceRecoveryAction =
            "Wait for the complete listing before choosing a named folder.";
        NotifySelectedGraphContactFolderSyncChanged();
        try
        {
            var result = await contactProviderFolderService.ListFolderOptionsAsync(
                account, startupLifetimeCancellation.Token);
            var configured = await accountConfigurationStore.ListAsync(startupLifetimeCancellation.Token);
            if (disposed || version != graphContactFolderChoiceVersion) return;
            var current = configured.SingleOrDefault(candidate =>
                string.Equals(candidate.AccountId, account.AccountId, StringComparison.Ordinal));
            if (current is null ||
                !string.Equals(SelectedAccount?.Id, account.AccountId, StringComparison.Ordinal) ||
                !HasSameContactFolderConnection(account, current) ||
                !Equals(account.ContactFolderSelection, current.ContactFolderSelection))
            {
                HoldSelectedGraphContactFolderChoices(
                    "The selected Microsoft account changed while its folders were listed.",
                    "Refresh the account and request a new folder listing before choosing a scope.");
                return;
            }
            if (!result.Succeeded || result.ListingReceipt is not { } receipt ||
                !receipt.MatchesCurrentAccount(current) ||
                result.Options.Count == 0 ||
                result.Options.Any(option => !ReferenceEquals(option.ListingReceipt, receipt)))
            {
                HoldSelectedGraphContactFolderChoices(
                    "A complete current-account folder inventory could not be verified.",
                    result.RecoveryAction);
                return;
            }
            var named = result.Options.Where(option =>
                option.Mode == ProviderContactFolderSelection.SpecificFolderMode &&
                option.ToSelection().IsSpecificFolder).ToArray();
            if (named.Length == 0)
            {
                HoldSelectedGraphContactFolderChoices(
                    "This account has no named top-level contact folder available for selected-folder sync.",
                    "Create or restore a named top-level folder in Microsoft Contacts, then refresh this listing.");
                return;
            }
            graphContactFolderListingReceipt = receipt;
            foreach (var option in named)
                SelectedGraphContactFolderOptions.Add(new ContactProviderFolderOptionViewModel(option));
            SelectedGraphContactFolderOption = SelectedGraphContactFolderOptions.FirstOrDefault(option =>
                option.Matches(current.ContactFolderSelection));
            SelectedGraphContactFolderChoiceStatus =
                $"Verified {named.Length} named top-level Microsoft contact folder(s) for this account.";
            SelectedGraphContactFolderChoiceRecoveryAction =
                "Choose one folder, then Apply folder. Saving a different choice requires a separate explicit sync request.";
            StatusText = "Microsoft contact folders verified";
            AddAudit("User", "Graph named contact folders refreshed", "Verified inventory");
            NotifySelectedGraphContactFolderSyncChanged();
        }
        catch (OperationCanceledException) when (startupLifetimeCancellation.IsCancellationRequested)
        {
            if (!disposed && version == graphContactFolderChoiceVersion)
                HoldSelectedGraphContactFolderChoices(
                    "The Microsoft folder listing stopped before completion.",
                    "Request a fresh complete listing after the app is ready.");
        }
        catch (Exception exception)
        {
            if (!disposed && version == graphContactFolderChoiceVersion)
            {
                HoldSelectedGraphContactFolderChoices(
                    "Microsoft contact folders could not be verified.",
                    "Check the connection and request a fresh complete folder listing.");
                AddAudit("TAPAL", "Graph contact folder listing held", exception.GetType().Name);
            }
        }
        finally
        {
            graphContactFolderRefreshRunning = false;
            if (!disposed) NotifySelectedGraphContactFolderSyncChanged();
        }
    }

    [RelayCommand]
    private async Task ApplySelectedGraphContactFolderAsync()
    {
        var account = SelectedGraphContactAccount;
        var option = SelectedGraphContactFolderOption;
        var receipt = graphContactFolderListingReceipt;
        if (!CanApplySelectedGraphContactFolder || account is null || option is null || receipt is null)
            return;
        var version = graphContactFolderChoiceVersion;
        var selection = option.Option.ToSelection();
        var admissionFailed = false;
        StoredImapSmtpAccount? updated;
        try
        {
            var owner = accountConfigurationStore.TryAcquireAccountSyncLease(account.AccountId);
            if (owner is null)
            {
                HoldSelectedGraphContactFolderChoices(
                    "The selected Microsoft account is busy; no folder change was saved.",
                    "Wait for the current account operation, then refresh folders before choosing again.");
                return;
            }
            await using var retainedOwner = owner;
            updated = await accountConfigurationStore.UpdateAsync(account.AccountId, current =>
            {
                if (version != graphContactFolderChoiceVersion ||
                    !string.Equals(SelectedAccount?.Id, account.AccountId, StringComparison.Ordinal) ||
                    !HasSameContactFolderConnection(account, current) ||
                    !Equals(account.ContactFolderSelection, current.ContactFolderSelection) ||
                    !receipt.MatchesCurrentAccount(current) ||
                    !ReferenceEquals(option.Option.ListingReceipt, receipt))
                {
                    admissionFailed = true;
                    return current;
                }
                return current with { ContactFolderSelection = selection };
            }, CancellationToken.None, retainedOwner);
        }
        catch (Exception exception)
        {
            if (version == graphContactFolderChoiceVersion && !disposed)
            {
                HoldSelectedGraphContactFolderChoices(
                    "The named-folder selection write could not be confirmed.",
                    "Refresh the account and folders before any further selection or sync request.");
                AddAudit("TAPAL", "Graph contact folder save uncertain", exception.GetType().Name);
            }
            return;
        }
        if (disposed || version != graphContactFolderChoiceVersion) return;
        if (updated is null || admissionFailed ||
            !Equals(updated.ContactFolderSelection, selection))
        {
            HoldSelectedGraphContactFolderChoices(
                "The account or folder listing changed; no new selection was confirmed.",
                "Refresh this account and request a new verified folder listing.");
            return;
        }
        try
        {
            var accounts = await accountConfigurationStore.ListAsync(CancellationToken.None);
            if (disposed || version != graphContactFolderChoiceVersion) return;
            var readback = accounts.SingleOrDefault(candidate =>
                string.Equals(candidate.AccountId, account.AccountId, StringComparison.Ordinal));
            if (readback is null || !HasSameContactFolderConnection(updated, readback) ||
                !Equals(readback.ContactFolderSelection, selection))
            {
                HoldSelectedGraphContactFolderChoices(
                    "The saved folder selection could not be paired with its current account generation.",
                    "Refresh accounts and folders before making another selection or sync request.");
                return;
            }
            contactWritebackAccounts = accounts;
            RefreshContactProviderWritebackAccountOptions();
            ClearSelectedGraphContactFolderChoices();
            SelectedGraphContactFolderChoiceStatus =
                "One named Microsoft contact folder was saved for this account.";
            SelectedGraphContactFolderChoiceRecoveryAction =
                "Use Sync selected Microsoft contact folder to request a fresh read. Existing local contacts were not deleted by this selection change.";
            StatusText = "Microsoft contact folder selected";
            AddAudit("User", "Graph named contact folder selected", "Account scope updated");
            NotifySelectedGraphContactFolderSyncChanged();
        }
        catch (Exception exception)
        {
            if (disposed || version != graphContactFolderChoiceVersion) return;
            HoldSelectedGraphContactFolderChoices(
                "The folder selection may be saved, but its current account view could not be confirmed.",
                "Refresh accounts and folders before making another selection or sync request.");
            AddAudit("TAPAL", "Graph contact folder readback held", exception.GetType().Name);
        }
    }

    private void PresentGraphContactSync(
        StoredImapSmtpAccount account, string status, string recoveryAction, string shellStatus)
    {
        var accountId = account.AccountId;
        graphContactSyncStatusOrder.Remove(accountId);
        graphContactSyncStatusOrder.AddLast(accountId);
        graphContactSyncByAccountId[accountId] = new GraphContactSyncPresentation(
            account.WriterGeneration, account.AccountIncarnationId,
            account.ContactFolderSelection, account.SecretName,
            account.EmailAddress, account.MicrosoftPrincipal, status, recoveryAction);
        while (graphContactSyncStatusOrder.Count > GraphContactSyncStatusHistoryLimit)
        {
            var oldest = graphContactSyncStatusOrder.First!.Value;
            graphContactSyncStatusOrder.RemoveFirst();
            graphContactSyncByAccountId.Remove(oldest);
        }
        var selected = SelectedGraphContactAccount;
        if (selected is not null &&
            string.Equals(selected.AccountId, accountId, StringComparison.Ordinal) &&
            graphContactSyncByAccountId[accountId].Matches(selected))
            StatusText = shellStatus;
        NotifySelectedGraphContactFolderSyncChanged();
    }

    [RelayCommand]
    private async Task SyncSelectedGraphContactFolderAsync()
    {
        if (!CanSyncSelectedGraphContactFolder ||
            graphSelectedContactFolderSyncService is null ||
            SelectedGraphContactAccount is not { } account)
            return;

        var accountId = account.AccountId;
        if (HostOAuthInteractiveCapability.IsMobileUnavailable)
        {
            if (startupLifetimeCancellation.IsCancellationRequested) return;
            PresentGraphContactSync(account,
                HostOAuthInteractiveCapability.MobileProviderAccessUnavailableMessage +
                " No Microsoft provider read or local contact commit was attempted.",
                "Use Tapal on a supported desktop host until mobile provider access is available.",
                "Microsoft contact-folder sync unavailable on mobile");
            return;
        }
        isGraphContactSyncRunning = true;
        activeGraphContactSyncAccountId = accountId;
        PresentGraphContactSync(account,
            "Verifying the selected Microsoft account, named folder, and saved cursor before reading its contacts...",
            "Wait for the complete provider read and local commit result. No provider contacts or mail are changed.",
            "Syncing selected Microsoft contact folder");
        try
        {
            var outcome = await graphSelectedContactFolderSyncService.SyncSelectedFolderAsync(
                accountId, startupLifetimeCancellation.Token);
            if (disposed) return;
            switch (outcome)
            {
                case GraphSelectedContactFolderOutcome.Committed:
                    PresentGraphContactSync(account,
                        "The selected Microsoft folder's completed change set was committed to local Contacts.",
                        "Refresh Contacts if the current list does not show the committed changes.",
                        "Selected Microsoft contact folder synced");
                    AddAudit("User", "Selected Microsoft contact folder synced", "Local Contacts updated");
                    if (string.Equals(SelectedAccount?.Id, accountId, StringComparison.Ordinal))
                    {
                        try
                        {
                            if (!await LoadContactsAsync(CancellationToken.None))
                            {
                                PresentGraphContactSync(account,
                                    "The selected Microsoft folder committed locally, but the Contacts view did not reload.",
                                    "Refresh Contacts to view the committed result. No second provider read is needed.",
                                    "Microsoft contacts committed; refresh view");
                            }
                        }
                        catch (Exception exception)
                        {
                            if (disposed) return;
                            PresentGraphContactSync(account,
                                "The selected Microsoft folder committed locally, but the Contacts view could not reload.",
                                "Refresh Contacts to view the committed result. Do not repeat sync solely to reload the view.",
                                "Microsoft contacts committed; refresh view");
                            AddAudit("TAPAL", "Graph contact view reload held", exception.GetType().Name);
                        }
                    }
                    break;
                case GraphSelectedContactFolderOutcome.SelectionHeld:
                    PresentGraphContactSync(account,
                        "The selected account, connection, or folder changed or is not eligible; no new contact batch was committed.",
                        "Refresh the account and choose one verified named top-level folder before a new request.",
                        "Microsoft contact selection needs review");
                    AddAudit("TAPAL", "Graph contact selection held", "No batch committed");
                    break;
                case GraphSelectedContactFolderOutcome.CustodyHeld:
                    PresentGraphContactSync(account,
                        "This folder's local contact or saved sync history needs review; sync did not begin a new provider read.",
                        "Keep existing local contacts and saved progress. Older, conflicting, or incomplete sync history needs review before another request.",
                        "Microsoft contact custody needs review");
                    AddAudit("TAPAL", "Graph contact custody held", "Provider read not started");
                    break;
                case GraphSelectedContactFolderOutcome.NotCommitted:
                    PresentGraphContactSync(account,
                        "A complete provider read was issued, but its local commit was confirmed absent.",
                        "Review the account and local storage before making a new explicit sync request.",
                        "Microsoft contact changes not committed");
                    AddAudit("TAPAL", "Graph contact commit absent", "No batch committed");
                    break;
                default:
                    PresentGraphContactSync(account,
                        "The local commit result could not be confirmed.",
                        "Refresh Contacts and review this account's selected folder and saved progress before another sync request.",
                        "Microsoft contact sync outcome needs review");
                    AddAudit("TAPAL", "Graph contact outcome unknown", "Commit needs review");
                    break;
            }
        }
        catch (OperationCanceledException) when (startupLifetimeCancellation.IsCancellationRequested)
        {
            if (!disposed)
                PresentGraphContactSync(account,
                    "The selected-folder operation stopped before its result was confirmed.",
                    "Review local Contacts and saved progress before trying again.",
                    "Microsoft contact sync stopped; outcome needs review");
        }
        catch (Exception exception)
        {
            if (disposed) return;
            PresentGraphContactSync(account,
                "The selected-folder operation could not be completed or classified.",
                "Review the connection, local Contacts, and saved progress before another explicit request.",
                "Microsoft contact sync needs review");
            AddAudit("TAPAL", "Graph contact sync held", exception.GetType().Name);
        }
        finally
        {
            if (string.Equals(activeGraphContactSyncAccountId, accountId, StringComparison.Ordinal))
            {
                activeGraphContactSyncAccountId = null;
                isGraphContactSyncRunning = false;
                if (!disposed) NotifySelectedGraphContactFolderSyncChanged();
            }
        }
    }
}
