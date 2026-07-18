using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Platform;
using Tapal.Providers.Gmail;
using Tapal.Providers.Graph;
using Tapal.Providers.ImapSmtp.Configuration;
using Tapal.Providers.ImapSmtp.Sync;
using Tapal.Providers.OAuth;

namespace Tapal.App.Services;

public sealed record AccountSetupRequest(
    string DisplayName,
    string EmailAddress,
    string ProviderProfileId,
    MailServerEndpoint Imap,
    MailServerEndpoint Smtp,
    MailAuthenticationKind AuthenticationKind,
    string CredentialUserName,
    string Secret,
    int MaxMessagesPerFolder,
    bool DownloadBodies);

public sealed record AccountSetupResult(
    bool Succeeded,
    string AccountId,
    string Message,
    ProviderSyncSummary? SyncSummary);

public sealed record AccountSyncRunResult(
    int AccountsAttempted,
    int AccountsSynced,
    IReadOnlyList<string> Errors);

public sealed record AccountReconnectRequest(
    string AccountId,
    string CredentialUserName,
    string Secret);

public sealed record AccountReconnectResult(
    bool Succeeded,
    string Message,
    SyncHealth? Health);

public sealed record AccountRemovalPreviewResult(
    bool Succeeded,
    string Message,
    string AccountId,
    string DisplayName,
    string EmailAddress,
    bool UsesOAuth,
    bool IsLocalArchive,
    AccountLocalDataSummary? LocalData);

public sealed record AccountRemovalRequest(
    string AccountId,
    bool KeepLocalMail);

public sealed record AccountLifecycleResult(
    bool Succeeded,
    string Message,
    SyncHealth? Health,
    bool ConfigurationRemoved = false,
    bool CredentialRemoved = false,
    AccountLocalDataDeletionResult? LocalDataDeletion = null,
    AccountPersonalInformationDeletionResult? PersonalInformationDeletion = null);

public sealed class AccountSetupService : IAccountProvisioningService
{
    private static readonly TimeSpan AccountRemovalQuiesceTimeout = TimeSpan.FromSeconds(30);

    private readonly ISecretStore secretStore;
    private readonly AccountConfigurationStore configurationStore;
    private readonly ImapSmtpSyncService syncService;
    private readonly GmailSyncService gmailSyncService;
    private readonly GraphMailSyncService graphMailSyncService;
    private readonly IBackgroundSyncCoordinator syncCoordinator;
    private readonly IOAuthAuthorizationService? oauthAuthorizationService;
    private readonly ILocalMailStore? localMailStore;
    private readonly IOAuthCredentialRevocationService? oauthCredentialRevocationService;
    private readonly IContactProviderPhotoService? contactProviderPhotoService;
    private readonly ContactMergeResolutionStore? contactMergeResolutionStore;

    public AccountSetupService(
        IPlatformServices platformServices,
        AccountConfigurationStore configurationStore,
        ImapSmtpSyncService syncService,
        GmailSyncService gmailSyncService,
        GraphMailSyncService graphMailSyncService,
        IBackgroundSyncCoordinator syncCoordinator,
        IOAuthAuthorizationService? oauthAuthorizationService = null,
        ILocalMailStore? localMailStore = null,
        IOAuthCredentialRevocationService? oauthCredentialRevocationService = null,
        IContactProviderPhotoService? contactProviderPhotoService = null,
        ContactMergeResolutionStore? contactMergeResolutionStore = null)
    {
        secretStore = platformServices.SecretStore;
        this.configurationStore = configurationStore;
        this.syncService = syncService;
        this.gmailSyncService = gmailSyncService;
        this.graphMailSyncService = graphMailSyncService;
        this.syncCoordinator = syncCoordinator;
        this.oauthAuthorizationService = oauthAuthorizationService;
        this.localMailStore = localMailStore;
        this.oauthCredentialRevocationService = oauthCredentialRevocationService;
        this.contactProviderPhotoService = contactProviderPhotoService;
        this.contactMergeResolutionStore = contactMergeResolutionStore;
    }

    public async Task<AccountSetupResult> ConnectAsync(
        AccountSetupRequest request,
        CancellationToken cancellationToken)
    {
        var validationError = Validate(request);
        if (validationError is not null)
        {
            return new AccountSetupResult(false, string.Empty, validationError, null);
        }

        var accountId = $"account-{Guid.NewGuid():N}";
        var secretName = $"mail.account.{accountId}.credential";
        var displayName = string.IsNullOrWhiteSpace(request.DisplayName)
            ? request.EmailAddress.Trim()
            : request.DisplayName.Trim();
        var stored = new StoredImapSmtpAccount(
            AccountId: accountId,
            DisplayName: displayName,
            EmailAddress: request.EmailAddress.Trim(),
            ProviderProfileId: request.ProviderProfileId,
            ImapHost: request.Imap.Host.Trim(),
            ImapPort: request.Imap.Port,
            ImapSecurity: request.Imap.Security,
            SmtpHost: request.Smtp.Host.Trim(),
            SmtpPort: request.Smtp.Port,
            SmtpSecurity: request.Smtp.Security,
            AuthenticationKind: request.AuthenticationKind,
            CredentialUserName: string.IsNullOrWhiteSpace(request.CredentialUserName)
                ? request.EmailAddress.Trim()
                : request.CredentialUserName.Trim(),
            SecretName: secretName,
            MaxMessagesPerFolder: Math.Clamp(request.MaxMessagesPerFolder, 25, 1000),
            DownloadBodies: request.DownloadBodies,
            SyncPolicy: ProductionDefaults.DefaultSyncPolicy with
            {
                HeaderBatchSize = Math.Clamp(request.MaxMessagesPerFolder, 25, 1000),
                BodyDownloadLimitPerFolder = request.DownloadBodies ? 250 : 0,
                DownloadBodies = request.DownloadBodies
            },
            Health: ProductionDefaults.NotConfiguredHealth,
            Identities:
            [
                new MailIdentity(
                    Id: $"{accountId}:primary",
                    AccountId: accountId,
                    EmailAddress: request.EmailAddress.Trim(),
                    DisplayName: displayName,
                    SignatureHtml: null)
            ],
            Aliases: []);

        await secretStore.SaveAsync(secretName, request.Secret, cancellationToken);

        try
        {
            var summary = await syncService.SyncAsync(
                AccountConfigurationStore.ToSettings(stored),
                new ImapSmtpSyncOptions(
                    DownloadBodies: stored.DownloadBodies,
                    BodyDownloadLimitPerFolder: stored.DownloadBodies ? 25 : 0,
                    UseIdleWhenAvailable: true),
                cancellationToken);
            stored = stored with
            {
                Health = new SyncHealth(
                    SyncHealthState.Connected,
                    LastSuccessfulSync: summary.CompletedAt,
                    LastAttemptAt: summary.CompletedAt,
                    UserAction: null,
                    LastError: null)
            };
            await configurationStore.SaveAsync(stored, cancellationToken);

            return new AccountSetupResult(
                true,
                accountId,
                $"Connected {displayName}: {summary.FoldersDiscovered} folders, {summary.MessagesImported} messages.",
                summary);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            await secretStore.DeleteAsync(secretName, cancellationToken);
            return new AccountSetupResult(false, accountId, exception.Message, null);
        }
    }

    public async Task<AccountSyncRunResult> SyncConfiguredAccountsAsync(CancellationToken cancellationToken)
    {
        var accounts = await configurationStore.ListAsync(cancellationToken);
        var enabledAccounts = accounts
            .Where(account => account.SyncPolicy?.IsEnabled ?? true)
            .ToArray();
        var healthByAccount = await syncCoordinator.SyncAllAsync(cancellationToken);
        var synced = enabledAccounts.Count(account =>
            healthByAccount.TryGetValue(account.AccountId, out var health) &&
            health.State == SyncHealthState.Connected);

        var errors = new List<string>();
        foreach (var account in enabledAccounts)
        {
            if (!healthByAccount.TryGetValue(account.AccountId, out var health))
            {
                errors.Add($"{account.DisplayName}: Sync did not report a result.");
                continue;
            }

            if (health.State is SyncHealthState.Connected or SyncHealthState.Syncing)
            {
                continue;
            }

            errors.Add($"{account.DisplayName}: {health.LastError ?? health.UserAction ?? health.State.ToString()}");
        }

        return new AccountSyncRunResult(enabledAccounts.Length, synced, errors);
    }

    public async Task<AccountReconnectResult> ReconnectAsync(
        AccountReconnectRequest request,
        CancellationToken cancellationToken)
    {
        var account = (await configurationStore.ListAsync(cancellationToken))
            .FirstOrDefault(item => item.AccountId == request.AccountId);
        if (account is null)
        {
            return new AccountReconnectResult(
                false,
                "Select a configured account before reconnecting.",
                null);
        }

        if (string.IsNullOrWhiteSpace(request.Secret))
        {
            return new AccountReconnectResult(
                false,
                "Enter the updated password, app password, or OAuth token before reconnecting.",
                account.Health);
        }

        var now = DateTimeOffset.UtcNow;
        var health = new SyncHealth(
            SyncHealthState.Ready,
            account.Health?.LastSuccessfulSync,
            now,
            UserAction: "Run sync to verify the updated credential with the provider.",
            LastError: null,
            NextRetryAt: now,
            RetryStatus: "Ready to retry now.",
            ConsecutiveFailureCount: 0);
        var updated = account with
        {
            CredentialUserName = string.IsNullOrWhiteSpace(request.CredentialUserName)
                ? account.CredentialUserName
                : request.CredentialUserName.Trim()
        };

        await secretStore.SaveAsync(account.SecretName, request.Secret, cancellationToken);
        await configurationStore.SaveAsync(
            SyncHealthTimeline.WithHealthEvent(
                updated,
                health,
                "Account credential was updated for reconnect.",
                now),
            cancellationToken);

        return new AccountReconnectResult(
            true,
            $"Reconnected settings for {account.DisplayName}. Run sync to verify provider access.",
            health);
    }

    public async Task<AccountReconnectResult> ReconnectOAuthAsync(
        string accountId,
        CancellationToken cancellationToken)
    {
        var account = (await configurationStore.ListAsync(cancellationToken))
            .FirstOrDefault(item => item.AccountId == accountId);
        if (account is null)
        {
            return new AccountReconnectResult(false, "Select a configured account before reconnecting.", null);
        }

        var discovery = NativeOAuthDiscovery(account.ProviderProfileId);
        if (discovery is null)
        {
            return new AccountReconnectResult(
                false,
                "This account uses a password-based connection. Enter its updated sign-in detail before reconnecting.",
                account.Health);
        }

        if (oauthAuthorizationService is null)
        {
            return new AccountReconnectResult(
                false,
                "Secure provider sign-in is not available in this build.",
                account.Health);
        }

        var authorization = await oauthAuthorizationService.AuthorizeAsync(
            new OAuthAuthorizationRequest(
                discovery.Id,
                account.EmailAddress,
                discovery.OAuthScopes,
                account.SecretName),
            cancellationToken);
        if (!authorization.Succeeded)
        {
            return new AccountReconnectResult(
                false,
                authorization.ErrorMessage ?? "Secure sign-in did not complete.",
                account.Health);
        }

        var now = DateTimeOffset.UtcNow;
        try
        {
            var summary = await SyncNativeOAuthAsync(
                account,
                account.SyncPolicy ?? ProductionDefaults.DefaultSyncPolicy,
                cancellationToken);
            var connected = new SyncHealth(
                SyncHealthState.Connected,
                summary.CompletedAt,
                summary.CompletedAt,
                UserAction: null,
                LastError: null,
                NextRetryAt: null,
                RetryStatus: "Provider access verified.",
                ConsecutiveFailureCount: 0);
            await configurationStore.SaveAsync(
                SyncHealthTimeline.WithHealthEvent(
                    account,
                    connected,
                    "Secure provider sign-in was renewed and verified.",
                    summary.CompletedAt),
                cancellationToken);
            return new AccountReconnectResult(
                true,
                $"{account.DisplayName} is signed in and syncing again.",
                connected);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            var needsAttention = new SyncHealth(
                SyncHealthState.ManualActionRequired,
                account.Health?.LastSuccessfulSync,
                now,
                UserAction: "The provider sign-in succeeded. Check the connection, then retry sync.",
                LastError: SafeSyncFailure(exception),
                NextRetryAt: now,
                RetryStatus: "Ready to retry sync.",
                ConsecutiveFailureCount: account.Health?.ConsecutiveFailureCount + 1 ?? 1);
            await configurationStore.SaveAsync(
                SyncHealthTimeline.WithHealthEvent(
                    account,
                    needsAttention,
                    "Secure sign-in succeeded, but provider verification needs attention.",
                    now),
                cancellationToken);
            return new AccountReconnectResult(
                true,
                $"{account.DisplayName} is signed in. Initial verification needs another sync attempt.",
                needsAttention);
        }
    }

    public async Task<AccountRemovalPreviewResult> PreviewRemovalAsync(
        string accountId,
        CancellationToken cancellationToken)
    {
        var account = (await configurationStore.ListAsync(cancellationToken))
            .FirstOrDefault(item => item.AccountId == accountId);
        if (account is null)
        {
            if (localMailStore is not null)
            {
                var localAccount = (await localMailStore.ListAccountsAsync(cancellationToken))
                    .FirstOrDefault(item => item.Id == accountId);
                if (localAccount is not null)
                {
                    var localSummary = await localMailStore.GetAccountLocalDataSummaryAsync(accountId, cancellationToken);
                    return new AccountRemovalPreviewResult(
                        true,
                        "This is a disconnected local archive. Deleting it removes downloaded mail and any remaining items explicitly owned by this account from this Mac. Provider data is not changed.",
                        localAccount.Id,
                        localAccount.DisplayName,
                        localAccount.PrimaryAddress,
                        false,
                        true,
                        localSummary);
                }
            }

            return new AccountRemovalPreviewResult(
                false,
                "Select a connected account before reviewing removal.",
                accountId,
                string.Empty,
                string.Empty,
                false,
                false,
                null);
        }

        if (localMailStore is null)
        {
            return new AccountRemovalPreviewResult(
                false,
                "Tapal could not inspect this account's local mail safely in the current build.",
                account.AccountId,
                account.DisplayName,
                account.EmailAddress,
                account.AuthenticationKind == MailAuthenticationKind.OAuth2Bearer,
                false,
                null);
        }

        var localData = await localMailStore.GetAccountLocalDataSummaryAsync(account.AccountId, cancellationToken);
        return new AccountRemovalPreviewResult(
            true,
            "Provider mail remains on the server. Choose whether downloaded mail should remain as a local archive. Contacts and calendar events synced from this account will be removed from this Mac; local, imported, and other-account items stay.",
            account.AccountId,
            account.DisplayName,
            account.EmailAddress,
            account.AuthenticationKind == MailAuthenticationKind.OAuth2Bearer,
            false,
            localData);
    }

    public async Task<AccountLifecycleResult> SetSyncEnabledAsync(
        string accountId,
        bool isEnabled,
        CancellationToken cancellationToken)
    {
        var account = (await configurationStore.ListAsync(cancellationToken))
            .FirstOrDefault(item => item.AccountId == accountId);
        if (account is null)
        {
            return new AccountLifecycleResult(false, "Select a connected account before changing sync.", null);
        }

        if (localMailStore is null)
        {
            return new AccountLifecycleResult(false, "Tapal could not update the local account state safely.", account.Health);
        }

        var now = DateTimeOffset.UtcNow;
        var policy = (account.SyncPolicy ?? ProductionDefaults.DefaultSyncPolicy) with { IsEnabled = isEnabled };
        var health = isEnabled
            ? new SyncHealth(
                SyncHealthState.Ready,
                account.Health?.LastSuccessfulSync,
                now,
                UserAction: "Refresh this account when you want to check for new mail now.",
                LastError: null,
                NextRetryAt: now,
                RetryStatus: "Automatic sync is enabled.",
                ConsecutiveFailureCount: 0)
            : new SyncHealth(
                SyncHealthState.Paused,
                account.Health?.LastSuccessfulSync,
                now,
                UserAction: "Resume this account in Settings when you want Tapal to contact the provider again.",
                LastError: null,
                NextRetryAt: null,
                RetryStatus: "Automatic sync is paused. Downloaded mail stays available.",
                ConsecutiveFailureCount: 0);
        var updated = SyncHealthTimeline.WithHealthEvent(
            account with { SyncPolicy = policy },
            health,
            isEnabled ? "Account sync resumed." : "Account sync paused.",
            now);

        try
        {
            await configurationStore.SaveAsync(updated, cancellationToken);
            await localMailStore.SetAccountEnabledAsync(account.AccountId, isEnabled, cancellationToken);
            return new AccountLifecycleResult(
                true,
                isEnabled
                    ? $"{account.DisplayName} will sync again. Downloaded mail and provider settings were retained."
                    : $"{account.DisplayName} is paused. Tapal will not contact the provider; downloaded mail remains available.",
                health);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            await configurationStore.SaveAsync(account, CancellationToken.None);
            return new AccountLifecycleResult(
                false,
                "Tapal could not change this account's sync state safely. Nothing was intentionally removed.",
                account.Health);
        }
    }

    public async Task<AccountLifecycleResult> RemoveAccountAsync(
        AccountRemovalRequest request,
        CancellationToken cancellationToken)
    {
        var account = (await configurationStore.ListAsync(cancellationToken))
            .FirstOrDefault(item => item.AccountId == request.AccountId);
        if (account is null)
        {
            if (localMailStore is null)
            {
                return new AccountLifecycleResult(false, "Tapal could not inspect local mail safely.", null);
            }

            var localAccount = (await localMailStore.ListAccountsAsync(cancellationToken))
                .FirstOrDefault(item => item.Id == request.AccountId);
            if (localAccount is null)
            {
                return new AccountLifecycleResult(false, "Select a connected account or local archive before removing it.", null);
            }

            if (request.KeepLocalMail)
            {
                return new AccountLifecycleResult(
                    false,
                    "This account is already a local archive. Clear the keep-local option to delete its downloaded mail.",
                    null);
            }

            var localDeletion = await localMailStore.DeleteAccountLocalDataAsync(request.AccountId, cancellationToken);
            return new AccountLifecycleResult(
                true,
                $"Deleted {FormatCount(localDeletion.DeletedMessageCount, "locally cached message")}, {FormatCount(localDeletion.DeletedContactCount, "account-owned contact")}, and {FormatCount(localDeletion.DeletedCalendarEventCount, "account-owned calendar event")} from {localAccount.DisplayName}. Provider data was not changed.",
                null,
                ConfigurationRemoved: false,
                CredentialRemoved: false,
                LocalDataDeletion: localDeletion,
                PersonalInformationDeletion: new AccountPersonalInformationDeletionResult(
                    localDeletion.DeletedContactCount,
                    localDeletion.DeletedCalendarEventCount));
        }

        if (localMailStore is null)
        {
            return new AccountLifecycleResult(false, "Tapal could not inspect or update local mail safely.", account.Health);
        }

        if (contactMergeResolutionStore is not null)
        {
            try
            {
                await contactMergeResolutionStore.ListAsync(cancellationToken);
            }
            catch (Exception exception) when (
                exception is InvalidDataException or IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                return new AccountLifecycleResult(
                    false,
                    "Tapal could not authenticate private duplicate-contact decisions, so account removal did not begin. Restore secure storage and retry; nothing was intentionally removed.",
                    account.Health);
            }
        }

        var now = DateTimeOffset.UtcNow;
        var pausedHealth = new SyncHealth(
            SyncHealthState.Paused,
            account.Health?.LastSuccessfulSync,
            now,
            UserAction: "Account removal is in progress. Tapal will not contact the provider.",
            LastError: null,
            NextRetryAt: null,
            RetryStatus: "Provider sync is paused during removal.",
            ConsecutiveFailureCount: 0);
        var staged = SyncHealthTimeline.WithHealthEvent(
            account with
            {
                SyncPolicy = (account.SyncPolicy ?? ProductionDefaults.DefaultSyncPolicy) with { IsEnabled = false }
            },
            pausedHealth,
            "Account removal started.",
            now);

        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            await configurationStore.SaveAsync(staged, CancellationToken.None);
            await localMailStore.SetAccountEnabledAsync(account.AccountId, false, CancellationToken.None);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            await RestoreAfterRemovalFailureAsync(account, CancellationToken.None);
            return new AccountLifecycleResult(
                false,
                "Tapal could not pause this account safely, so removal did not begin. Nothing was intentionally removed.",
                account.Health);
        }

        var credentialRemoved = false;
        AccountPersonalInformationDeletionResult? personalInformationDeletion = null;
        try
        {
            using (var quiesceCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                quiesceCancellation.CancelAfter(AccountRemovalQuiesceTimeout);
                try
                {
                    await syncCoordinator.QuiesceAccountAsync(account.AccountId, quiesceCancellation.Token);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    return new AccountLifecycleResult(
                        false,
                        "Tapal paused this account, but provider work is still finishing. Retry removal after it completes; provider mail was not deleted.",
                        pausedHealth);
                }
            }

            if (account.AuthenticationKind == MailAuthenticationKind.OAuth2Bearer &&
                NativeOAuthDiscovery(account.ProviderProfileId) is not null)
            {
                if (oauthCredentialRevocationService is null)
                {
                    await RestoreAfterRemovalFailureAsync(account, cancellationToken);
                    return new AccountLifecycleResult(
                        false,
                        "Secure provider access could not be revoked in this build, so Tapal kept the account connected.",
                        account.Health);
                }

                var revocation = await oauthCredentialRevocationService.RevokeAsync(
                    account.ProviderProfileId,
                    account.SecretName,
                    cancellationToken);
                if (!revocation.Succeeded)
                {
                    await RestoreAfterRemovalFailureAsync(account, cancellationToken);
                    return new AccountLifecycleResult(false, revocation.Message, account.Health);
                }

                credentialRemoved = true;
            }
            else
            {
                await secretStore.DeleteAsync(account.SecretName, cancellationToken);
                credentialRemoved = true;
            }

            personalInformationDeletion = await localMailStore.DeleteAccountPersonalInformationAsync(
                account.AccountId,
                cancellationToken);
            if (contactProviderPhotoService is not null)
            {
                var photoDeletion = await contactProviderPhotoService.PruneAccountCachedPhotosAsync(
                    account.AccountId,
                    cancellationToken);
                personalInformationDeletion = personalInformationDeletion with
                {
                    DeletedPhotoCount = photoDeletion.RemovedPhotos,
                    DeletedPhotoMetadataCount = photoDeletion.RemovedMetadataFiles
                };
            }

            if (contactMergeResolutionStore is not null)
            {
                personalInformationDeletion = personalInformationDeletion with
                {
                    DeletedMergeResolutionCount = await contactMergeResolutionStore.RemoveSourceAccountAsync(
                        account.AccountId,
                        cancellationToken)
                };
            }

            AccountLocalDataDeletionResult? deletion = null;
            if (request.KeepLocalMail)
            {
                await localMailStore.PrepareAccountLocalArchiveAsync(account.AccountId, cancellationToken);
            }
            else
            {
                deletion = await localMailStore.DeleteAccountLocalDataAsync(account.AccountId, cancellationToken);
                deletion = deletion with
                {
                    DeletedContactCount = personalInformationDeletion.DeletedContactCount,
                    DeletedCalendarEventCount = personalInformationDeletion.DeletedCalendarEventCount
                };
            }

            var configurationRemoved = await configurationStore.RemoveAsync(account.AccountId, cancellationToken);
            if (!configurationRemoved)
            {
                return new AccountLifecycleResult(
                    false,
                    "Provider access was removed, but Tapal could not finish removing the local account profile. Retry removal from Settings.",
                    pausedHealth,
                    CredentialRemoved: credentialRemoved,
                    LocalDataDeletion: deletion);
            }

            var localEffect = request.KeepLocalMail
                ? "Downloaded mail remains on this Mac as a read-only local archive."
                : $"Tapal deleted {(deletion?.DeletedMessageCount ?? 0):N0} locally cached messages for this account.";
            var personalInformationEffect = personalInformationDeletion is
            { DeletedContactCount: 0, DeletedCalendarEventCount: 0 }
                ? "No contacts or calendar events were attributed to this account."
                : $"Tapal removed {FormatCount(personalInformationDeletion.DeletedContactCount, "contact")} and {FormatCount(personalInformationDeletion.DeletedCalendarEventCount, "calendar event")} synced from this account. Local, imported, and other-account items were retained.";
            var relatedMetadataEffect = personalInformationDeletion.DeletedPhotoCount > 0 ||
                                        personalInformationDeletion.DeletedPhotoMetadataCount > 0 ||
                                        personalInformationDeletion.DeletedMergeResolutionCount > 0
                ? "Related cached contact photos and source-owned duplicate decisions were cleared."
                : string.Empty;
            var personalInformationEffects = string.IsNullOrEmpty(relatedMetadataEffect)
                ? personalInformationEffect
                : $"{personalInformationEffect} {relatedMetadataEffect}";
            return new AccountLifecycleResult(
                true,
                $"Removed {account.DisplayName} from Tapal. {localEffect} {personalInformationEffects} Provider mail was not deleted.",
                null,
                ConfigurationRemoved: true,
                CredentialRemoved: credentialRemoved,
                LocalDataDeletion: deletion,
                PersonalInformationDeletion: personalInformationDeletion);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            var failedHealth = pausedHealth with
            {
                State = SyncHealthState.ManualActionRequired,
                UserAction = "Retry account removal. Tapal will not sync this account until removal finishes.",
                LastError = "Account removal did not finish safely.",
                RetryStatus = "Removal can be retried from Settings."
            };
            await configurationStore.SaveAsync(
                SyncHealthTimeline.WithHealthEvent(
                    staged,
                    failedHealth,
                    "Account removal needs attention.",
                    DateTimeOffset.UtcNow),
                CancellationToken.None);
            return new AccountLifecycleResult(
                false,
                "Tapal paused this account but could not finish removing it. Retry from Settings; provider mail was not deleted.",
                failedHealth,
                CredentialRemoved: credentialRemoved,
                PersonalInformationDeletion: personalInformationDeletion);
        }
    }

    private async Task RestoreAfterRemovalFailureAsync(
        StoredImapSmtpAccount account,
        CancellationToken cancellationToken)
    {
        await configurationStore.SaveAsync(account, cancellationToken);
        if (localMailStore is not null)
        {
            await localMailStore.SetAccountEnabledAsync(
                account.AccountId,
                account.SyncPolicy?.IsEnabled ?? true,
                cancellationToken);
        }
    }

    public async Task<AccountProvisioningResult> ProvisionAsync(
        AccountProvisioningRequest request,
        CancellationToken cancellationToken)
    {
        if (request.Discovery.Incoming is null || request.Discovery.Outgoing is null)
        {
            return await ProvisionNativeOAuthAsync(request, cancellationToken);
        }

        var setupResult = await ConnectAsync(
            new AccountSetupRequest(
                DisplayName: request.DisplayName,
                EmailAddress: request.EmailAddress,
                ProviderProfileId: request.Discovery.Id,
                Imap: new MailServerEndpoint(
                    request.Discovery.Incoming.Host,
                    request.Discovery.Incoming.Port,
                    Enum.Parse<MailTransportSecurity>(request.Discovery.Incoming.Security)),
                Smtp: new MailServerEndpoint(
                    request.Discovery.Outgoing.Host,
                    request.Discovery.Outgoing.Port,
                    Enum.Parse<MailTransportSecurity>(request.Discovery.Outgoing.Security)),
                AuthenticationKind: request.Discovery.SupportedAuthentication.FirstOrDefault(),
                CredentialUserName: request.CredentialUserName,
                Secret: request.Secret,
                MaxMessagesPerFolder: request.SyncPolicy.HeaderBatchSize,
                DownloadBodies: request.SyncPolicy.DownloadBodies),
            cancellationToken);

        var stored = (await configurationStore.ListAsync(cancellationToken))
            .FirstOrDefault(account => account.AccountId == setupResult.AccountId);

        return new AccountProvisioningResult(
            setupResult.Succeeded,
            stored is null ? null : AccountConfigurationStore.ToAccountProfile(stored),
            setupResult.SyncSummary,
            setupResult.Message);
    }

    private async Task<AccountProvisioningResult> ProvisionNativeOAuthAsync(
        AccountProvisioningRequest request,
        CancellationToken cancellationToken)
    {
        if (request.Discovery.SetupFlow != AccountSetupFlow.OAuth ||
            request.Discovery.Source != ProviderDiscoverySource.NativeOAuthProvider)
        {
            return new AccountProvisioningResult(
                false,
                null,
                null,
                $"{request.Discovery.DisplayName} does not include provider settings for local setup.");
        }

        if (request.Discovery.Id is not "gmail" and not "microsoft-graph")
        {
            return new AccountProvisioningResult(
                false,
                null,
                null,
                $"{request.Discovery.DisplayName} native OAuth provisioning is not wired yet.");
        }

        var accountId = $"account-{Guid.NewGuid():N}";
        var secretName = $"mail.account.{accountId}.oauth";
        var displayName = string.IsNullOrWhiteSpace(request.DisplayName)
            ? request.EmailAddress.Trim()
            : request.DisplayName.Trim();
        var syncPolicy = request.SyncPolicy with
        {
            HeaderBatchSize = Math.Clamp(request.SyncPolicy.HeaderBatchSize, 25, 1000),
            BodyDownloadLimitPerFolder = request.SyncPolicy.DownloadBodies
                ? Math.Clamp(request.SyncPolicy.BodyDownloadLimitPerFolder, 0, 1000)
                : 0
        };
        var stored = new StoredImapSmtpAccount(
            AccountId: accountId,
            DisplayName: displayName,
            EmailAddress: request.EmailAddress.Trim(),
            ProviderProfileId: request.Discovery.Id,
            ImapHost: string.Empty,
            ImapPort: 0,
            ImapSecurity: MailTransportSecurity.SslTls,
            SmtpHost: string.Empty,
            SmtpPort: 0,
            SmtpSecurity: MailTransportSecurity.SslTls,
            AuthenticationKind: MailAuthenticationKind.OAuth2Bearer,
            CredentialUserName: string.IsNullOrWhiteSpace(request.CredentialUserName)
                ? request.EmailAddress.Trim()
                : request.CredentialUserName.Trim(),
            SecretName: secretName,
            MaxMessagesPerFolder: syncPolicy.HeaderBatchSize,
            DownloadBodies: syncPolicy.DownloadBodies,
            SyncPolicy: syncPolicy,
            Health: ProductionDefaults.NotConfiguredHealth,
            Identities:
            [
                new MailIdentity(
                    Id: $"{accountId}:primary",
                    AccountId: accountId,
                    EmailAddress: request.EmailAddress.Trim(),
                    DisplayName: displayName,
                    SignatureHtml: null)
            ],
            Aliases: []);

        var usesInteractiveAuthorization = string.IsNullOrWhiteSpace(request.Secret);
        if (usesInteractiveAuthorization)
        {
            if (oauthAuthorizationService is null)
            {
                return new AccountProvisioningResult(
                    false,
                    null,
                    null,
                    "Secure provider sign-in is not available in this build.");
            }

            var authorization = await oauthAuthorizationService.AuthorizeAsync(
                new OAuthAuthorizationRequest(
                    request.Discovery.Id,
                    request.EmailAddress,
                    request.Discovery.OAuthScopes,
                    secretName),
                cancellationToken);
            if (!authorization.Succeeded)
            {
                return new AccountProvisioningResult(
                    false,
                    null,
                    null,
                    authorization.ErrorMessage ?? "Secure sign-in did not complete.");
            }

            var authorizedAt = DateTimeOffset.UtcNow;
            var ready = new SyncHealth(
                SyncHealthState.Ready,
                LastSuccessfulSync: null,
                LastAttemptAt: authorizedAt,
                UserAction: "Tapal is verifying provider access and starting the first sync.",
                LastError: null,
                NextRetryAt: authorizedAt,
                RetryStatus: "Secure sign-in completed.",
                ConsecutiveFailureCount: 0);
            stored = SyncHealthTimeline.WithHealthEvent(
                stored,
                ready,
                "Secure provider sign-in completed.",
                authorizedAt);
            await configurationStore.SaveAsync(stored, cancellationToken);
        }
        else
        {
            await secretStore.SaveAsync(secretName, request.Secret, cancellationToken);
        }

        try
        {
            var summary = await SyncNativeOAuthAsync(stored, syncPolicy, cancellationToken);
            stored = stored with
            {
                Health = new SyncHealth(
                    SyncHealthState.Connected,
                    LastSuccessfulSync: summary.CompletedAt,
                    LastAttemptAt: summary.CompletedAt,
                    UserAction: null,
                    LastError: null)
            };
            await configurationStore.SaveAsync(stored, cancellationToken);

            return new AccountProvisioningResult(
                true,
                AccountConfigurationStore.ToAccountProfile(stored),
                summary,
                $"Connected {displayName}: {summary.FoldersDiscovered} folders, {summary.MessagesImported} messages.");
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            if (!usesInteractiveAuthorization)
            {
                await secretStore.DeleteAsync(secretName, cancellationToken);
                return new AccountProvisioningResult(false, null, null, exception.Message);
            }

            var now = DateTimeOffset.UtcNow;
            var needsAttention = new SyncHealth(
                SyncHealthState.ManualActionRequired,
                LastSuccessfulSync: null,
                LastAttemptAt: now,
                UserAction: "Secure sign-in succeeded. Check the connection, then retry sync.",
                LastError: SafeSyncFailure(exception),
                NextRetryAt: now,
                RetryStatus: "Ready to retry sync.",
                ConsecutiveFailureCount: 1);
            stored = SyncHealthTimeline.WithHealthEvent(
                stored,
                needsAttention,
                "Secure sign-in succeeded, but the first provider sync needs attention.",
                now);
            await configurationStore.SaveAsync(stored, cancellationToken);
            return new AccountProvisioningResult(
                true,
                AccountConfigurationStore.ToAccountProfile(stored),
                null,
                $"Signed in to {displayName}. The first sync needs another attempt.");
        }
    }

    private static ProviderDiscoveryResult? NativeOAuthDiscovery(string providerProfileId) =>
        ProviderProfileResolver.SupportedProviders.FirstOrDefault(provider =>
            provider.Source == ProviderDiscoverySource.NativeOAuthProvider &&
            string.Equals(provider.Id, providerProfileId, StringComparison.OrdinalIgnoreCase));

    private static string SafeSyncFailure(Exception exception) =>
        exception is OAuthReconnectRequiredException
            ? "The provider asked Tapal to renew sign-in before syncing."
            : "Tapal could not verify provider access during this sync attempt.";

    private static string FormatCount(long count, string singular) =>
        $"{count:N0} {(count == 1 ? singular : singular + "s")}";

    private Task<ProviderSyncSummary> SyncNativeOAuthAsync(
        StoredImapSmtpAccount account,
        SyncPolicy policy,
        CancellationToken cancellationToken) =>
        account.ProviderProfileId switch
        {
            "gmail" => gmailSyncService.SyncAsync(
                new GmailAccountSettings(
                    AccountId: account.AccountId,
                    DisplayName: account.DisplayName,
                    EmailAddress: account.EmailAddress,
                    CredentialSecretName: account.SecretName,
                    MaxMessagesPerLabel: Math.Clamp(policy.HeaderBatchSize, 25, 1000)),
                new GmailSyncOptions(
                    DownloadBodies: policy.DownloadBodies,
                    BodyDownloadLimitPerLabel: policy.BodyDownloadLimitPerFolder),
                cancellationToken),
            "microsoft-graph" => graphMailSyncService.SyncAsync(
                new GraphAccountSettings(
                    AccountId: account.AccountId,
                    DisplayName: account.DisplayName,
                    EmailAddress: account.EmailAddress,
                    CredentialSecretName: account.SecretName,
                    MaxMessagesPerFolder: Math.Clamp(policy.HeaderBatchSize, 25, 1000)),
                new GraphSyncOptions(
                    DownloadBodies: policy.DownloadBodies,
                    BodyDownloadLimitPerFolder: policy.BodyDownloadLimitPerFolder),
                cancellationToken),
            _ => throw new InvalidOperationException($"Native provider '{account.ProviderProfileId}' is not supported.")
        };

    private static string? Validate(AccountSetupRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.EmailAddress) || !request.EmailAddress.Contains('@', StringComparison.Ordinal))
        {
            return "Enter a valid email address.";
        }

        if (string.IsNullOrWhiteSpace(request.Imap.Host) || request.Imap.Port <= 0)
        {
            return "Enter valid incoming IMAP settings.";
        }

        if (string.IsNullOrWhiteSpace(request.Smtp.Host) || request.Smtp.Port <= 0)
        {
            return "Enter valid outgoing SMTP settings.";
        }

        if (string.IsNullOrWhiteSpace(request.Secret))
        {
            return request.AuthenticationKind == MailAuthenticationKind.OAuth2Bearer
                ? "Enter an OAuth bearer token."
                : "Enter an app password or account password.";
        }

        return null;
    }
}
