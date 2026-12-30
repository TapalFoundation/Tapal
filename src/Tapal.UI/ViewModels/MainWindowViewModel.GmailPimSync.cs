using CommunityToolkit.Mvvm.Input;
using Tapal.App.Services;
using Tapal.Core.Domain;
using Tapal.Platform;
using Tapal.Providers.Gmail;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private bool isSelectedGmailPimSyncRunning;
    private string? gmailPimStatusAccountId;
    private GmailAccountSettings? gmailPimStatusSelection;
    private string gmailPimStatus = "Calendar and People have not been synced from this panel.";
    private string gmailPimRecovery =
        "Choose a connected Gmail account, then request a bounded read of its primary Calendar and Google People.";

    private StoredImapSmtpAccount? SelectedGmailPimConfiguredAccount
    {
        get
        {
            if (SelectedAccount is not { IsUnified: false, IsLocalArchive: false } selected ||
                !string.Equals(selected.Provider, "gmail", StringComparison.OrdinalIgnoreCase))
                return null;
            var matches = contactWritebackAccounts.Where(candidate =>
                string.Equals(candidate.AccountId, selected.Id, StringComparison.Ordinal))
                .Take(2).ToArray();
            return matches.Length == 1 && matches[0].ProviderProfileId == "gmail" &&
                matches[0].AuthenticationKind == MailAuthenticationKind.OAuth2Bearer &&
                string.Equals(matches[0].EmailAddress, selected.Address, StringComparison.Ordinal)
                ? matches[0] : null;
        }
    }

    public bool IsSelectedGmailPimAccount =>
        gmailSelectedPersonalInformationSyncService is not null &&
        SelectedGmailPimConfiguredAccount is not null;

    public bool CanSyncSelectedGmailPim
    {
        get
        {
            var configured = SelectedGmailPimConfiguredAccount;
            return AllowsAppEffect(TapalAppEffect.PersonalInformation) && !disposed && !isSelectedGmailPimSyncRunning &&
                gmailSelectedPersonalInformationSyncService is not null &&
                configured is not null &&
                !AccountConfigurationStore.IsConnectionVerificationHeld(configured) &&
                (configured.SyncPolicy?.IsEnabled ?? true) &&
                SelectedAccount?.IsSyncEnabled == true &&
                !string.IsNullOrWhiteSpace(configured.SecretName) &&
                configured.GooglePrincipal?.IsValid == true &&
                IsCanonicalGmailPimGeneration(configured.WriterGeneration) &&
                IsCanonicalGmailPimGeneration(configured.AccountIncarnationId);
        }
    }

    private static bool IsCanonicalGmailPimGeneration(string? value) =>
        value is not null && Guid.TryParseExact(value, "N", out var parsed) &&
        parsed != Guid.Empty && string.Equals(value, parsed.ToString("N"), StringComparison.Ordinal);

    public string SelectedGmailPimSyncStatus
    {
        get
        {
            if (!IsSelectedGmailPimAccount)
                return "Select a connected Gmail account to read its primary Calendar and Google People.";
            var configured = SelectedGmailPimConfiguredAccount!;
            if (AccountConfigurationStore.IsConnectionVerificationHeld(configured))
                return "This Gmail connection is held for verification or removal review. Calendar and People sync is unavailable.";
            if (SelectedAccount?.IsSyncEnabled != true || configured.SyncPolicy?.IsEnabled == false)
                return "This Gmail account is paused. Resume its sync policy before requesting Calendar and People.";
            if (!CanSyncSelectedGmailPim && !isSelectedGmailPimSyncRunning)
                return "This Gmail connection lacks a complete current credential, writer generation, or Google subject.";
            if (!string.Equals(gmailPimStatusAccountId, SelectedAccount.Id, StringComparison.Ordinal))
                return "Calendar and People have not been synced from this panel for the selected account.";
            return CurrentGmailPimStatusSelectionMatches() ? gmailPimStatus
                : "The Gmail connection changed since the previous Calendar and People status. Review the account before syncing.";
        }
    }

    public string SelectedGmailPimSyncRecoveryAction
    {
        get
        {
            if (!IsSelectedGmailPimAccount)
                return "Select a provider-backed Gmail account in the account rail.";
            var configured = SelectedGmailPimConfiguredAccount!;
            if (AccountConfigurationStore.IsConnectionVerificationHeld(configured))
                return "Complete the connection's explicit verification or removal review before requesting PIM sync.";
            if (SelectedAccount?.IsSyncEnabled != true || configured.SyncPolicy?.IsEnabled == false)
                return "Resume this account's sync policy, then request a fresh read.";
            if (!CanSyncSelectedGmailPim && !isSelectedGmailPimSyncRunning)
                return "Reconnect and refresh the account until its selected credential, generation, and Google subject are verified.";
            if (!string.Equals(gmailPimStatusAccountId, SelectedAccount.Id, StringComparison.Ordinal))
                return "This reads up to 2,500 primary-calendar events and 1,000 People cards. Existing or conflicting local history can hold the commit for review.";
            return CurrentGmailPimStatusSelectionMatches() ? gmailPimRecovery
                : "Refresh the account view and review its current sign-in before another request.";
        }
    }

    private bool CurrentGmailPimStatusSelectionMatches()
    {
        if (gmailPimStatusSelection is null) return true;
        var configured = SelectedGmailPimConfiguredAccount;
        return configured is not null &&
            configured.SecretName == gmailPimStatusSelection.CredentialSecretName &&
            configured.WriterGeneration == gmailPimStatusSelection.WriterGeneration &&
            configured.AccountIncarnationId == gmailPimStatusSelection.AccountIncarnationId &&
            configured.GooglePrincipal == gmailPimStatusSelection.GooglePrincipal &&
            configured.EmailAddress == gmailPimStatusSelection.EmailAddress;
    }

    private void OnSelectedGmailPimAccountChanged(SelectedAccountFlight? flight = null,
        Func<bool>? continuation = null)
    {
        bool Owns() => MayContinueSelectedAccountFlight(flight) && continuation?.Invoke() != false;
        if (!Owns()) return;
        gmailPimStatusAccountId = null;
        gmailPimStatusSelection = null;
        NotifySelectedGmailPimSyncChanged(flight, Owns);
    }

    private void NotifySelectedGmailPimSyncChanged(SelectedAccountFlight? flight = null, Func<bool>? continuation = null)
    {
        bool Owns() => MayContinueSelectedAccountFlight(flight) && continuation?.Invoke() != false;
        if (!Owns()) return;
        OnPropertyChanged(nameof(IsSelectedGmailPimAccount));
        if (!Owns()) return;
        OnPropertyChanged(nameof(CanSyncSelectedGmailPim));
        if (!Owns()) return;
        OnPropertyChanged(nameof(SelectedGmailPimSyncStatus));
        if (!Owns()) return;
        OnPropertyChanged(nameof(SelectedGmailPimSyncRecoveryAction));
        if (!Owns()) return;
        SyncSelectedGmailPimCommand.NotifyCanExecuteChanged();
    }

    private void PresentGmailPimSync(
        string accountId, string status, string recovery, string shellStatus,
        GmailAccountSettings? selection = null)
    {
        if (disposed || !string.Equals(SelectedAccount?.Id, accountId, StringComparison.Ordinal))
            return;
        gmailPimStatusAccountId = accountId;
        gmailPimStatusSelection = selection;
        gmailPimStatus = status;
        gmailPimRecovery = recovery;
        StatusText = shellStatus;
        NotifySelectedGmailPimSyncChanged();
    }

    [RelayCommand]
    private async Task SyncSelectedGmailPimAsync()
    {
        if (!CanSyncSelectedGmailPim ||
            gmailSelectedPersonalInformationSyncService is null ||
            SelectedAccount is not { } account)
            return;
        var accountId = account.Id;
        if (HostOAuthInteractiveCapability.IsMobileUnavailable)
        {
            if (startupLifetimeCancellation.IsCancellationRequested) return;
            PresentGmailPimSync(accountId,
                HostOAuthInteractiveCapability.MobileProviderAccessUnavailableMessage +
                " No Google provider read or local observation commit was attempted.",
                "Use Tapal on a supported desktop host until mobile provider access is available.",
                "Gmail Calendar and People unavailable on mobile");
            return;
        }
        isSelectedGmailPimSyncRunning = true;
        PresentGmailPimSync(accountId,
            "Verifying the selected Gmail connection and saved Calendar/People checkpoints...",
            "The provider will be read only after the account and checkpoint scope are admitted.",
            "Reviewing selected Gmail Calendar and People");
        try
        {
            void ReportPhase(GmailPimSyncPhase phase)
            {
                var (status, recovery) = phase switch
                {
                    GmailPimSyncPhase.SelectionVerified =>
                        ("Selected Gmail connection verified. Reading the primary Calendar...",
                         "Wait for both complete provider reads before any local Calendar or People change."),
                    GmailPimSyncPhase.CalendarReadComplete =>
                        ("Primary Calendar read complete. Reading Google People...",
                         "No local PIM observation is committed until both reads and ownership checks complete."),
                    GmailPimSyncPhase.PeopleReadComplete =>
                        ("Calendar and People reads complete. Checking local ownership before one commit...",
                         "Existing or conflicting local rows can still hold this observation for review."),
                    _ =>
                        ("Committing the complete Calendar and People observation locally...",
                         "If the result is interrupted, review saved local progress before requesting another sync.")
                };
                PresentGmailPimSync(accountId, status, recovery,
                    "Syncing selected Gmail Calendar and People");
            }

            var result = await gmailSelectedPersonalInformationSyncService.SyncSelectedAsync(
                accountId, ReportPhase, startupLifetimeCancellation.Token);
            if (disposed) return;
            // A successful service return proves its paired SQLite commit. Read
            // current encrypted selection separately so a rotated account does
            // not inherit this earlier generation's success presentation.
            StoredImapSmtpAccount? current;
            IReadOnlyList<StoredImapSmtpAccount> configured;
            try
            {
                configured = await accountConfigurationStore.ListAsync(CancellationToken.None);
                current = configured.SingleOrDefault(candidate => string.Equals(candidate.AccountId,
                    accountId, StringComparison.Ordinal));
            }
            catch (Exception exception)
            {
                PresentGmailPimSync(accountId,
                    "The Calendar and People observation committed locally, but the current account view could not be verified.",
                    "Refresh account settings and Calendar/Contacts. Do not repeat sync solely to reload a view.",
                    "Gmail PIM committed; account view needs review");
                AddAudit("TAPAL", "Gmail PIM account readback held", exception.GetType().Name);
                return;
            }
            var selected = result.SelectedSettings;
            if (current is null || current.SecretName != selected.CredentialSecretName ||
                current.WriterGeneration != selected.WriterGeneration ||
                current.AccountIncarnationId != selected.AccountIncarnationId ||
                current.GooglePrincipal != selected.GooglePrincipal ||
                current.EmailAddress != selected.EmailAddress)
            {
                PresentGmailPimSync(accountId,
                    "The earlier selected Gmail Calendar and People observation committed locally, but the account connection changed.",
                    "Review the current sign-in and refresh Calendar/Contacts before another request.",
                    "Gmail PIM committed for earlier connection");
                return;
            }
            // The Contacts account cache may have been captured before a
            // reconnect. Refresh it from the same successful readback before
            // presenting this generation-bound success.
            contactWritebackAccounts = configured;
            NotifySelectedGraphContactFolderSyncChanged();
            PresentGmailPimSync(accountId,
                $"Primary Calendar and Google People committed together locally: {result.Summary.CalendarEventsImported} calendar records and {result.Summary.ContactsImported} People records observed.",
                "Refresh Calendar or Contacts if the current view has not reloaded. Provider event/contact writeback was not sent.",
                "Selected Gmail Calendar and People synced", selected);
            AddAudit("User", "Selected Gmail PIM synced", "One local Calendar and People commit");
            if (!string.Equals(SelectedAccount?.Id, accountId, StringComparison.Ordinal))
                return;
            try
            {
                if (IsCalendarInspector && !(await LoadCalendarAsync(CancellationToken.None)).IsComplete)
                    throw new InvalidOperationException("Calendar view did not accept the completed reload.");
                if (IsContactsInspector && !await LoadContactsAsync(CancellationToken.None))
                    throw new InvalidOperationException("Contacts view did not accept the completed reload.");
                if (IsCalendarInspector && IsCalendarErrorState)
                    throw new InvalidOperationException("Calendar view did not accept the completed reload.");
            }
            catch (Exception exception)
            {
                if (disposed) return;
                PresentGmailPimSync(accountId,
                    "The selected Gmail Calendar and People observation committed locally, but this view did not reload completely.",
                    "Refresh Calendar or Contacts. Do not repeat provider sync solely to reload the view.",
                    "Gmail PIM committed; refresh view", selected);
                AddAudit("TAPAL", "Gmail PIM view reload held", exception.GetType().Name);
            }
        }
        catch (GmailPimSelectionHoldException)
        {
            PresentGmailPimSync(accountId,
                "The selected Gmail connection or saved PIM checkpoint scope needs review; no new local observation was committed.",
                "Refresh the account. Older window-scoped or asymmetric checkpoints need explicit reconciliation before this selected path can run.",
                "Gmail Calendar and People selection held");
        }
        catch (GmailPimExpiredSyncTokenException exception)
        {
            var resource = exception.Resource == GmailPimSyncResource.Calendar ? "Calendar" : "People";
            PresentGmailPimSync(accountId,
                $"Google {resource} rejected its saved sync token. The paired local observation was not committed.",
                "Keep existing Calendar, Contacts, and checkpoints. Reviewed full-read reconciliation is required before retrying.",
                $"Gmail {resource} cursor needs review");
        }
        catch (GmailPimPermissionRejectedException exception)
        {
            var resource = exception.Resource == GmailPimSyncResource.Calendar ? "Calendar" : "People";
            PresentGmailPimSync(accountId,
                $"Google {resource} rejected the selected read. The paired local observation was not committed.",
                "Reconnect Gmail to review consent and provider policy. This request did not publish a partial Calendar/People batch.",
                $"Gmail {resource} permission needs review");
        }
        catch (OperationCanceledException) when (startupLifetimeCancellation.IsCancellationRequested)
        {
            PresentGmailPimSync(accountId,
                "The selected Calendar and People operation stopped before its local outcome could be confirmed.",
                "Review local Calendar, Contacts, and saved progress before another explicit request.",
                "Gmail PIM outcome needs review");
        }
        catch (Exception exception)
        {
            PresentGmailPimSync(accountId,
                "The selected Calendar and People operation could not be completed or classified.",
                "Review the Gmail connection, local Calendar/Contacts, and saved progress before another request.",
                "Gmail PIM outcome needs review");
            AddAudit("TAPAL", "Gmail PIM sync held", exception.GetType().Name);
        }
        finally
        {
            isSelectedGmailPimSyncRunning = false;
            if (!disposed) NotifySelectedGmailPimSyncChanged();
        }
    }
}
