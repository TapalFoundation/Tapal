using System.Runtime.ExceptionServices;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Platform;
using Tapal.Providers.Gmail;
using Tapal.Providers.Graph;
using Tapal.Providers.ImapSmtp.Configuration;
using Tapal.Providers.ImapSmtp.Sync;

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
    string Secret,
    StoredImapSmtpAccount? ExpectedAccount = null);

public sealed record AccountReconnectResult(
    bool Succeeded,
    string Message,
    SyncHealth? Health,
    bool CredentialUpdated = false);

public sealed record AccountTransportSecurityRequest(
    string AccountId,
    MailServerEndpoint ExpectedImap,
    MailServerEndpoint ExpectedSmtp,
    MailTransportSecurity ImapSecurity,
    MailTransportSecurity SmtpSecurity)
{
    public string? ExpectedAccountIncarnationId { get; init; }
    public string? ExpectedWriterGeneration { get; init; }
}

public sealed record AccountTransportSecurityResult(
    bool Succeeded,
    string Message,
    SyncHealth? Health,
    bool ConfigurationUpdated = false);

public sealed record AccountRemovalReviewToken(
    string AccountId,
    bool IsLocalArchive,
    string? AccountIncarnationId,
    string? ConfigurationWriterGeneration,
    string LocalAccountGeneration,
    MailProviderKind? ReviewedProviderKind = null,
    string? ReviewedPrimaryAddress = null);

public sealed record AccountRemovalPreviewResult(
    bool Succeeded,
    string Message,
    string AccountId,
    string DisplayName,
    string EmailAddress,
    bool UsesOAuth,
    bool IsLocalArchive,
    AccountLocalDataSummary? LocalData,
    AccountRemovalReviewToken? ReviewToken = null);

public sealed record AccountRemovalRequest(
    string AccountId,
    bool KeepLocalMail,
    AccountRemovalReviewToken? ReviewToken = null);

public sealed record AccountLifecycleResult(
    bool Succeeded,
    string Message,
    SyncHealth? Health,
    bool ConfigurationRemoved = false,
    bool CredentialRemoved = false,
    AccountLocalDataDeletionResult? LocalDataDeletion = null,
    AccountPersonalInformationDeletionResult? PersonalInformationDeletion = null);

/// <summary>Cancellation retains acknowledged lifecycle effects; it does not imply rollback.</summary>
public sealed class AccountLifecycleCanceledException : OperationCanceledException
{
    public AccountLifecycleResult Result { get; }

    public AccountLifecycleCanceledException(AccountLifecycleResult result, OperationCanceledException original)
        : base(result.Message, original, original.CancellationToken) => Result = result;
}

public sealed partial class AccountSetupService : IAccountProvisioningService
{
    private readonly ISecretStore secretStore;
    private readonly AccountConfigurationStore configurationStore;
    private readonly ImapSmtpSyncService syncService;
    private readonly GmailSyncService gmailSyncService;
    private readonly GraphMailSyncService graphMailSyncService;
    private readonly IBackgroundSyncCoordinator syncCoordinator;
    private readonly IOAuthAuthorizationService? oauthAuthorizationService;
    private readonly IOAuthAccessTokenProvider? oauthAccessTokenProvider;
    private readonly IGmailVacationReplyClient? gmailVacationReplyClient;
    private readonly IGraphAutomaticReplyClient? graphAutomaticReplyClient;
    private readonly IOAuthMailboxPrincipalAdmission? oauthPrincipalAdmission;
    private readonly IOAuthInteractiveCapability oauthInteractiveCapability;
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
        ContactMergeResolutionStore? contactMergeResolutionStore = null,
        IOAuthAccessTokenProvider? oauthAccessTokenProvider = null,
        IOAuthMailboxPrincipalAdmission? oauthPrincipalAdmission = null,
        IOAuthInteractiveCapability? oauthInteractiveCapability = null,
        IGmailVacationReplyClient? gmailVacationReplyClient = null,
        IGraphAutomaticReplyClient? graphAutomaticReplyClient = null)
    {
        secretStore = platformServices.SecretStore;
        this.configurationStore = configurationStore;
        this.syncService = syncService;
        this.gmailSyncService = gmailSyncService;
        this.graphMailSyncService = graphMailSyncService;
        this.syncCoordinator = syncCoordinator;
        this.oauthAuthorizationService = oauthAuthorizationService;
        this.oauthAccessTokenProvider = oauthAccessTokenProvider;
        this.gmailVacationReplyClient = gmailVacationReplyClient;
        this.graphAutomaticReplyClient = graphAutomaticReplyClient;
        this.oauthPrincipalAdmission = oauthPrincipalAdmission;
        this.oauthInteractiveCapability = oauthInteractiveCapability ?? HostOAuthInteractiveCapability.Instance;
        this.localMailStore = localMailStore;
        this.oauthCredentialRevocationService = oauthCredentialRevocationService;
        this.contactProviderPhotoService = contactProviderPhotoService;
        this.contactMergeResolutionStore = contactMergeResolutionStore;
    }

    // Explicit synthetic preview only. The same original lifecycle owner joins
    // each admitted write and lock retirement; no provider is contacted here.
    internal Task<StoredImapSmtpAccount> PrepareHeldSyntheticPreviewAccountAsync(
        ILocalMailStore exactStore, LocalDevelopmentPlatformServices actualPlatform,
        TapalApplicationExtent extent, CancellationToken cancellationToken)
    {
        if (!extent.IsMailReceivePreview || !ReferenceEquals(actualPlatform.SecretStore, secretStore) ||
            !ReferenceEquals(exactStore, localMailStore) || !configurationStore.Writer.IsBoundTo(exactStore))
            throw new InvalidOperationException("The synthetic account requires its actual isolated receive-preview store.");
        var fresh = SmokeMailboxSeeder.CreateSyntheticPreviewAccount();
        return WithAccountLifecycleLeaseAsync(fresh.AccountId, async owner =>
        {
            // These inspect all configured/local account rows, not whole-SQL
            // emptiness. The launcher creates a fresh private synthetic home.
            if ((await configurationStore.ListAsync(cancellationToken)).Count != 0 ||
                (await exactStore.ListAccountsAsync(cancellationToken)).Count != 0)
                throw new InvalidOperationException("The synthetic preview requires no configured or local accounts. Existing data was retained.");
            using var provisioning = await configurationStore.BeginImapProvisioningAsync(fresh, owner, cancellationToken);
            var held = provisioning.Account with { RequiresConnectionVerification = true };
            held = held with { Health = AccountConfigurationStore.ConnectionVerificationHoldHealth(held) };
            // requireAbsent rechecks SQL absence, so configuration precedes the
            // first SQL account. Keep partial writes on every failure; no reseed.
            await configurationStore.SaveAsync(held, cancellationToken, owner, requireAbsent: true);
            await exactStore.UpsertAccountAsync(new MailAccount(held.AccountId, held.DisplayName,
                held.EmailAddress, MailProviderKind.ImapSmtp, true)
            {
                AccountIncarnationId = held.AccountIncarnationId,
                InitialSpecialFolderPolicy = held.SpecialFolderBaseline,
                InitialSpecialFolderBaselineNewInstall = true
            }, cancellationToken);
            return held;
        }, cancellationToken);
    }

    public Task<AccountSetupResult> ConnectAsync(AccountSetupRequest request, CancellationToken cancellationToken) =>
        ConnectObservedAsync(request, cancellationToken, null);

    internal async Task<AccountSetupResult> ConnectObservedAsync(
        AccountSetupRequest request, CancellationToken cancellationToken, AccountSetupActionSettlement? original)
    {
        var validationError = Validate(request);
        if (validationError is not null)
        {
            if (original is not null) original.RefusedBeforeLease = true;
            return new AccountSetupResult(false, string.Empty, validationError, null);
        }

        var accountId = $"account-{Guid.NewGuid():N}";
        return await WithAccountLifecycleLeaseAsync(accountId,
            owner => ConnectCoreAsync(owner, request, accountId, cancellationToken), cancellationToken, original);
    }

    private async Task<AccountSetupResult> ConnectCoreAsync(ProviderAccountWriterLease owner, AccountSetupRequest request, string accountId,
        CancellationToken cancellationToken)
    {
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
            Aliases: [])
        {
            SpecialFolderBaseline = MailSpecialFolderViewPolicy.NewInstall
        };

        using var provisioning = await configurationStore.BeginImapProvisioningAsync(stored, owner, cancellationToken);
        stored = provisioning.Account;
        var secretToSave = NormalizeSetupSecret(request.ProviderProfileId, request.AuthenticationKind, request.Secret);
        try
        {
            await secretStore.SaveAsync(secretName, secretToSave, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // Secure storage may have published the key before reporting an
            // error. Retain it; this lease cannot prove global retirement.
            return new AccountSetupResult(false, accountId,
                "The credential could not be confirmed in secure storage. A local credential may remain; review credential cleanup before retrying.", null);
        }

        ProviderSyncSummary? providerProgress = null;
        try
        {
            var summary = await syncService.SyncWithWriterAsync(
                AccountConfigurationStore.ToSettings(stored),
                new ImapSmtpSyncOptions(
                    DownloadBodies: stored.DownloadBodies,
                    BodyDownloadLimitPerFolder: stored.DownloadBodies ? 25 : 0,
                    UseIdleWhenAvailable: false),
                owner, cancellationToken);
            providerProgress = ProviderSyncPresentation.ForAccount(summary, accountId);
            stored = stored with
            {
                Health = ProviderSyncPresentation.WithProgress(new SyncHealth(
                    SyncHealthState.Connected,
                    LastSuccessfulSync: ProviderSyncPresentation.SuccessfulCompletion(providerProgress) ?? stored.Health?.LastSuccessfulSync,
                    LastAttemptAt: summary.CompletedAt,
                    UserAction: null,
                    LastError: null), providerProgress)
            };
            await configurationStore.SaveAsync(stored, cancellationToken, owner);

            return new AccountSetupResult(
                true,
                accountId,
                (ProviderSyncPresentation.RequiresRecovery(providerProgress)
                    ? $"Account {displayName} is configured; initial sync stopped for content recovery review. "
                    : providerProgress?.HasRetainedImapDestinationScanIntent == true
                        ? $"Account {displayName} is configured; a retained IMAP destination recovery case needs review. "
                    : ProviderSyncPresentation.RequiresSummaryReview(providerProgress)
                        ? $"Account {displayName} is configured; initial IMAP summary application needs review. "
                        : $"Connected {displayName}. ") + ProviderSyncPresentation.Describe(summary),
                summary);
        }
        catch (OperationCanceledException exception)
        {
            var progress = ProviderSyncPresentation.SafeProgress(exception, providerProgress, accountId);
            await PersistStoppedSyncProgressAsync(owner, stored, progress, ProviderSyncPresentation.SuccessfulCompletion(providerProgress));
            if (exception is not ProviderSyncCanceledException && progress is not null)
                throw new ProviderSyncCanceledException(progress, exception);
            throw;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            var progress = ProviderSyncPresentation.SafeProgress(exception, providerProgress, accountId);
            // The initial sync or configuration write may have published the
            // account before reporting failure. A configuration read would not
            // reserve this secret against another account selecting it later.
            // Retain the credential until shared retirement custody exists.
            return new AccountSetupResult(false, accountId,
                SafeSyncFailure(exception) + " " + ProviderSyncPresentation.Describe(progress) +
                " A local credential may remain; review the saved account and credential cleanup before retrying.", progress);
        }
    }

    public async Task<AccountSyncRunResult> SyncConfiguredAccountsAsync(CancellationToken cancellationToken)
    {
        var accounts = await configurationStore.ListAsync(cancellationToken);
        var enabledAccounts = accounts
            .Where(account => !AccountConfigurationStore.IsConnectionVerificationHeld(account) &&
                (account.SyncPolicy?.IsEnabled ?? true))
            .ToArray();
        var healthByAccount = await syncCoordinator.SyncAllAsync(cancellationToken);
        var synced = enabledAccounts.Count(account =>
            healthByAccount.TryGetValue(account.AccountId, out var health) &&
            health.State == SyncHealthState.Connected && health.ProviderSyncProgress?.ContentOutcomes?.RequiresAttention != true);

        var errors = accounts.Where(AccountConfigurationStore.IsConnectionVerificationHeld)
            .Select(account => $"{account.DisplayName}: Skipped without contacting the provider; this restored connection is held for explicit verification and local recovery.")
            .ToList();
        foreach (var account in enabledAccounts)
        {
            if (!healthByAccount.TryGetValue(account.AccountId, out var health))
            {
                errors.Add($"{account.DisplayName}: Sync did not report a result.");
                continue;
            }

            if ((health.State is SyncHealthState.Connected or SyncHealthState.Syncing) &&
                health.ProviderSyncProgress?.ContentOutcomes?.RequiresAttention != true)
            {
                continue;
            }

            errors.Add($"{account.DisplayName}: {health.LastError ?? health.UserAction ?? health.State.ToString()} " +
                ProviderSyncPresentation.Describe(health.ProviderSyncProgress));
        }

        return new AccountSyncRunResult(enabledAccounts.Length, synced, errors);
    }

    public Task<AccountReconnectResult> ReconnectAsync(
        AccountReconnectRequest request,
        CancellationToken cancellationToken) =>
        WithAccountLifecycleLeaseAsync(request.AccountId, owner => ReconnectCoreAsync(owner, request, cancellationToken), cancellationToken);

    public Task<AccountTransportSecurityResult> UpdateTransportSecurityAsync(
        AccountTransportSecurityRequest request,
        CancellationToken cancellationToken) =>
        WithAccountLifecycleLeaseAsync(request.AccountId,
            owner => UpdateTransportSecurityCoreAsync(owner, request, cancellationToken), cancellationToken);

    internal Task<AccountReconnectResult> ReconnectObservedAsync(AccountReconnectRequest request,
        CancellationToken cancellationToken, AccountSetupActionSettlement original) =>
        WithAccountLifecycleLeaseAsync(request.AccountId, owner => ReconnectCoreAsync(owner, request, cancellationToken), cancellationToken, original);

    internal Task<AccountTransportSecurityResult> UpdateTransportSecurityObservedAsync(AccountTransportSecurityRequest request,
        CancellationToken cancellationToken, AccountSetupActionSettlement original) =>
        WithAccountLifecycleLeaseAsync(request.AccountId, owner => UpdateTransportSecurityCoreAsync(owner, request, cancellationToken), cancellationToken, original);

    private async Task<AccountTransportSecurityResult> UpdateTransportSecurityCoreAsync(
        ProviderAccountWriterLease owner, AccountTransportSecurityRequest request, CancellationToken cancellationToken)
    {
        var account = (await configurationStore.ListAsync(cancellationToken))
            .FirstOrDefault(item => item.AccountId == request.AccountId);
        if (account is null)
            return new AccountTransportSecurityResult(false, "Select a configured account before changing mail transport.", null);
        if (account.ProviderProfileId is "gmail" or "microsoft-graph")
            return new AccountTransportSecurityResult(false,
                "This account uses provider sign-in; its mail transport cannot be edited here.", account.Health);
        if (request.ExpectedAccountIncarnationId is not null &&
            (account.AccountIncarnationId != request.ExpectedAccountIncarnationId || account.WriterGeneration != request.ExpectedWriterGeneration))
            return new(false, "The reviewed account identity changed. Review its saved transport again; no configuration was changed.", account.Health);
        if (new MailServerEndpoint(account.ImapHost, account.ImapPort, account.ImapSecurity) != request.ExpectedImap ||
            new MailServerEndpoint(account.SmtpHost, account.SmtpPort, account.SmtpSecurity) != request.ExpectedSmtp)
            return new AccountTransportSecurityResult(false,
                "This account's saved endpoints changed after review. Open the transport choices again before saving.", account.Health);
        if (!MailKitSecurityMapper.IsCredentialTransportSecure(request.ImapSecurity) ||
            !MailKitSecurityMapper.IsCredentialTransportSecure(request.SmtpSecurity))
            return new AccountTransportSecurityResult(false,
                "Choose explicit STARTTLS or SSL/TLS for both incoming and outgoing mail.", account.Health);
        if (account.ImapSecurity == request.ImapSecurity && account.SmtpSecurity == request.SmtpSecurity)
            return new AccountTransportSecurityResult(true,
                "These explicit secure transport choices are already saved. Run sync to verify provider access.", account.Health);

        var now = DateTimeOffset.UtcNow;
        try
        {
            var saved = await UpdateExistingAccountAsync(owner, account, current =>
            {
                var health = HealthForCurrentPolicy(current, new SyncHealth(
                    SyncHealthState.ManualActionRequired,
                    current.Health?.LastSuccessfulSync,
                    current.Health?.LastAttemptAt,
                    UserAction: "Run sync to verify the selected secure IMAP and SMTP transport with the provider.",
                    LastError: null,
                    NextRetryAt: null,
                    RetryStatus: "Transport saved; provider connection not yet verified.",
                    ConsecutiveFailureCount: 0));
                return SyncHealthTimeline.WithHealthEvent(current with
                {
                    ImapSecurity = request.ImapSecurity,
                    SmtpSecurity = request.SmtpSecurity
                }, health, "Explicit secure mail transport was saved; provider access is unverified.", now);
            }, cancellationToken);
            return new AccountTransportSecurityResult(true,
                AccountConfigurationStore.IsConnectionVerificationHeld(saved)
                    ? "Secure transport was saved for this account, but its restored connection remains held for explicit provider verification and local recovery. The stored credential was unchanged."
                    : "Secure transport was saved for this account. Run sync to verify provider access. The stored credential was unchanged.",
                saved.Health, ConfigurationUpdated: true);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // A file operation can fail after publication. Read the current record
            // before describing the result; this operation never writes a secret.
            try
            {
                var current = (await configurationStore.ListAsync(CancellationToken.None))
                    .FirstOrDefault(item => item.AccountId == request.AccountId);
                if (current is not null && current.ImapSecurity == request.ImapSecurity &&
                    current.SmtpSecurity == request.SmtpSecurity)
                    return new AccountTransportSecurityResult(true,
                        "The secure transport choices are saved, although completing the write reported an error. Review the account before retrying. The stored credential was unchanged.",
                        current.Health, ConfigurationUpdated: true);
                return new AccountTransportSecurityResult(false,
                    "Secure transport could not be confirmed. Review the saved account settings before retrying. The stored credential was unchanged.",
                    current?.Health);
            }
            catch (Exception readError) when (readError is not OperationCanceledException)
            {
                return new AccountTransportSecurityResult(false,
                    "The account settings could not be read after a transport write error. Review them before retrying. The stored credential was unchanged.",
                    account.Health);
            }
        }
    }

    private async Task<AccountReconnectResult> ReconnectCoreAsync(ProviderAccountWriterLease owner,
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

        if (request.ExpectedAccount is { } expected &&
            (string.IsNullOrWhiteSpace(expected.AccountIncarnationId) || !HasSameAccountConnection(expected, account)))
            return new AccountReconnectResult(false,
                "The reviewed account connection changed before reconnect. Refresh accounts before trying again. The replacement credential was not saved.", account.Health);

        if (account.ProviderProfileId is "gmail" or "microsoft-graph")
            return new AccountReconnectResult(false,
                "This account uses provider sign-in. Reconnect through its provider sign-in flow.", account.Health);

        if (!MailKitSecurityMapper.IsCredentialTransportSecure(account.ImapSecurity) ||
            !MailKitSecurityMapper.IsCredentialTransportSecure(account.SmtpSecurity))
        {
            return new AccountReconnectResult(false,
                "This account uses insecure or automatic mail transport. Review its saved IMAP and SMTP endpoints, choose explicit STARTTLS or SSL/TLS for both, and save transport before reconnecting. The replacement credential was not saved.",
                account.Health);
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
            SyncHealthState.ManualActionRequired,
            account.Health?.LastSuccessfulSync,
            account.Health?.LastAttemptAt,
            UserAction: "Run sync to verify the updated credential with the provider.",
            LastError: null,
            NextRetryAt: null,
            RetryStatus: "Credential saved; provider connection not yet verified.",
            ConsecutiveFailureCount: 0);
        var requestedPrincipal = string.IsNullOrWhiteSpace(request.CredentialUserName)
            ? account.CredentialUserName : request.CredentialUserName.Trim();
        if (!string.Equals(requestedPrincipal.Trim(), account.CredentialUserName.Trim(), StringComparison.Ordinal))
            return new AccountReconnectResult(false,
                "Reconnect renews credentials for the same account. Connect a separate account to use a different sign-in identity.", account.Health);
        health = HealthForCurrentPolicy(account, health);

        // Publish a replacement under a new key first. The old credential remains
        // referenced until the account configuration atomically switches keys.
        var replacementSecretName = $"mail.account.{account.AccountId}.credential.{Guid.NewGuid():N}";
        var replacementSecret = NormalizeSetupSecret(account.ProviderProfileId, account.AuthenticationKind, request.Secret);
        try
        {
            await secretStore.SaveAsync(replacementSecretName, replacementSecret, cancellationToken);
            var stagedSecret = await secretStore.ReadAsync(replacementSecretName, cancellationToken);
            if (!string.Equals(stagedSecret, replacementSecret, StringComparison.Ordinal))
            {
                var cleanupWarning = RetainedReplacementSecretWarning;
                return new AccountReconnectResult(false,
                    "The replacement credential could not be read back from secure storage. Review saved account settings and secure storage before retrying." + cleanupWarning,
                    account.Health);
            }
        }
        catch (Exception)
        {
            var cleanupWarning = RetainedReplacementSecretWarning;
            return new AccountReconnectResult(false,
                "The replacement credential could not be confirmed. Review saved account settings and secure storage before retrying." + cleanupWarning,
                account.Health);
        }

        StoredImapSmtpAccount saved;
        var writeWarning = string.Empty;
        try
        {
            saved = await UpdateExistingAccountAsync(owner, account, current => SyncHealthTimeline.WithHealthEvent(
                current with { SecretName = replacementSecretName }, HealthForCurrentPolicy(current, health),
                "Account credential was updated for reconnect; provider access is unverified.", now), cancellationToken);
        }
        catch (Exception)
        {
            // A failed file operation can follow an atomic move. Never delete
            // either credential until the published reference is known.
            StoredImapSmtpAccount? observed;
            try
            {
                observed = (await configurationStore.ListAsync(CancellationToken.None))
                    .FirstOrDefault(item => item.AccountId == account.AccountId);
            }
            catch (Exception)
            {
                return new AccountReconnectResult(false,
                    "The account settings could not be read after the credential change. Both credentials were retained; review the saved account before retrying.",
                    account.Health);
            }

            if (observed?.SecretName == replacementSecretName)
            {
                saved = observed;
                writeWarning = " The account settings were confirmed after a write error; review them before retrying.";
            }
            else
            {
                // Even when readback shows the previous name, another account
                // may select this candidate after the read. Retain both keys.
                return new AccountReconnectResult(false,
                    observed?.SecretName == account.SecretName
                        ? "At readback, the saved account still selected its previous credential. A replacement local credential may remain; review settings and credential cleanup before retrying."
                        : "The saved credential reference changed unexpectedly. Both credentials were retained; review the account before retrying.",
                    observed?.Health);
            }
        }

        // The previous name can be selected by another configured account.
        // The account writer lease covers only this account, not global secret
        // retirement, so successful reconnect retains the previous credential.
        writeWarning += " The previous local credential was retained for cleanup review.";

        if (AccountConfigurationStore.IsConnectionVerificationHeld(saved))
            return new AccountReconnectResult(false,
                "The credential was updated, but this restored connection remains held. Explicit provider verification and local recovery are still required before syncing." + writeWarning, saved.Health,
                CredentialUpdated: true);

        return new AccountReconnectResult(
            true,
            (account.SyncPolicy ?? ProductionDefaults.DefaultSyncPolicy).IsEnabled
                ? $"Reconnected settings for {account.DisplayName}. Run sync to verify provider access." + writeWarning
                : $"Reconnected settings for {account.DisplayName}. The account remains paused; resume sync to verify provider access." + writeWarning,
            saved.Health, CredentialUpdated: true);
    }

    // Neither an account-scoped writer lease nor a configuration snapshot
    // proves that no other account currently selects (or can select) a staged
    // candidate. Keep the possibly staged key for explicit cleanup review.
    private const string RetainedReplacementSecretWarning =
        " A replacement local credential may remain; review credential cleanup before retrying.";

    // The host mobile hold wins over an injected capability, including direct
    // construction outside Bootstrap, before any configuration read or lease.
    private OAuthInteractiveCapability GetInteractiveOAuthCapability() =>
        HostOAuthInteractiveCapability.IsMobileUnavailable
            ? HostOAuthInteractiveCapability.Instance.GetAvailability()
            : oauthInteractiveCapability.GetAvailability();

    public Task<AccountReconnectResult> ReconnectOAuthAsync(
        string accountId,
        CancellationToken cancellationToken,
        StoredImapSmtpAccount? expectedAccount = null) =>
        GetInteractiveOAuthCapability() is { IsAvailable: false } capability
            ? ReconnectInteractiveOAuthUnavailableAsync(cancellationToken, capability.UnavailableMessage)
            : WithAccountLifecycleLeaseAsync(accountId,
                owner => ReconnectOAuthCoreAsync(owner, accountId, expectedAccount, cancellationToken), cancellationToken);

    internal Task<AccountReconnectResult> ReconnectOAuthObservedAsync(string accountId,
        CancellationToken cancellationToken, StoredImapSmtpAccount expectedAccount, AccountSetupActionSettlement original)
    {
        var capability = GetInteractiveOAuthCapability();
        if (!capability.IsAvailable)
        {
            original.RefusedBeforeLease = true;
            return ReconnectInteractiveOAuthUnavailableAsync(cancellationToken, capability.UnavailableMessage);
        }
        return WithAccountLifecycleLeaseAsync(accountId,
            owner => ReconnectOAuthCoreAsync(owner, accountId, expectedAccount, cancellationToken), cancellationToken, original);
    }

    private static Task<AccountReconnectResult> ReconnectInteractiveOAuthUnavailableAsync(
        CancellationToken cancellationToken,
        string unavailableMessage) =>
        cancellationToken.IsCancellationRequested
            ? Task.FromCanceled<AccountReconnectResult>(cancellationToken)
            : Task.FromResult(new AccountReconnectResult(false, unavailableMessage, null));

    private async Task<AccountReconnectResult> ReconnectOAuthCoreAsync(ProviderAccountWriterLease owner,
        string accountId, StoredImapSmtpAccount? expectedAccount,
        CancellationToken cancellationToken, NativeVacationPermissionPurpose? vacationPurpose = null, Func<bool>? optionalPurposeCurrent = null)
    {
        var account = (await configurationStore.ListAsync(cancellationToken))
            .FirstOrDefault(item => item.AccountId == accountId);
        if (account is null)
        {
            return new AccountReconnectResult(false, "Select a configured account before reconnecting.", null);
        }

        var requestGmailVacationPermission = vacationPurpose == NativeVacationPermissionPurpose.GmailConfigure;
        if (vacationPurpose is not null && optionalPurposeCurrent?.Invoke() != true)
            return new AccountReconnectResult(false, "The optional settings permission review changed. No provider sign-in was started.", account.Health);
        if (expectedAccount is { } expected &&
            (string.IsNullOrWhiteSpace(expected.AccountIncarnationId) || !HasSameAccountConnection(expected, account)))
            return new AccountReconnectResult(false,
                "The reviewed account connection changed before sign-in. Refresh accounts before trying again. Provider sign-in was not started.", account.Health);

        var discovery = NativeOAuthDiscovery(account.ProviderProfileId);
        if (discovery is null)
        {
            return new AccountReconnectResult(
                false,
                "This account uses a password-based connection. Enter its updated sign-in detail before reconnecting.",
                account.Health);
        }

        var capability = GetInteractiveOAuthCapability();
        if (!capability.IsAvailable)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return new AccountReconnectResult(false, capability.UnavailableMessage, account.Health);
        }

        if (oauthAuthorizationService is null)
        {
            return new AccountReconnectResult(
                false,
                "Secure provider sign-in is not available in this build.",
                account.Health);
        }

        if (vacationPurpose is not null &&
            (requestGmailVacationPermission ? account.ProviderProfileId != "gmail" :
                vacationPurpose is not (NativeVacationPermissionPurpose.GraphRead or NativeVacationPermissionPurpose.GraphConfigure) ||
                account.ProviderProfileId != "microsoft-graph"))
            return new AccountReconnectResult(false, "This optional permission does not match the reviewed provider account.", account.Health);
        if (account.ProviderProfileId == "microsoft-graph")
            return await ReconnectGraphOAuthCoreAsync(owner, account, discovery, cancellationToken, vacationPurpose, optionalPurposeCurrent);
        if (account.ProviderProfileId == "gmail")
            return await ReconnectGmailOAuthCoreAsync(owner, account, discovery, cancellationToken, requestGmailVacationPermission, optionalPurposeCurrent);

        account = await configurationStore.RotateWriterGenerationAsync(account.AccountId, owner, cancellationToken)
            ?? throw new InvalidOperationException("The account was removed before reconnect.");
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
        if (AccountConfigurationStore.IsConnectionVerificationHeld(account))
        {
            var held = await UpdateExistingAccountAsync(owner, account, current => SyncHealthTimeline.WithHealthEvent(
                current, AccountConfigurationStore.ConnectionVerificationHoldHealth(current),
                "Secure sign-in renewed; restored connection remains held for explicit recovery.", now), cancellationToken);
            return new AccountReconnectResult(false,
                "Secure sign-in was renewed, but this restored connection remains held. Explicit provider verification and local recovery are still required before syncing.", held.Health,
                CredentialUpdated: true);
        }
        if (!(account.SyncPolicy ?? ProductionDefaults.DefaultSyncPolicy).IsEnabled)
        {
            var paused = HealthForCurrentPolicy(account, new SyncHealth(SyncHealthState.Ready,
                account.Health?.LastSuccessfulSync, now, "Resume sync to verify provider access.", null));
            var saved = await UpdateExistingAccountAsync(owner, account, current => SyncHealthTimeline.WithHealthEvent(
                current, HealthForCurrentPolicy(current, paused), "Secure sign-in renewed; account remains paused.", now), cancellationToken);
            return new AccountReconnectResult(true,
                $"{account.DisplayName} is signed in and remains paused. Resume sync to verify mail access.", saved.Health);
        }
        ProviderSyncSummary? providerProgress = null;
        try
        {
            var summary = await SyncNativeOAuthAsync(
                account,
                account.SyncPolicy ?? ProductionDefaults.DefaultSyncPolicy,
                owner, cancellationToken);
            providerProgress = ProviderSyncPresentation.ForAccount(summary, account.AccountId);
            var connected = ProviderSyncPresentation.WithProgress(new SyncHealth(
                SyncHealthState.Connected,
                ProviderSyncPresentation.SuccessfulCompletion(providerProgress) ?? account.Health?.LastSuccessfulSync,
                summary.CompletedAt,
                UserAction: null,
                LastError: null,
                NextRetryAt: null,
                RetryStatus: ProviderSyncPresentation.RequiresRecovery(providerProgress)
                    ? "Sign-in renewed; provider verification stopped for content recovery review."
                    : ProviderSyncPresentation.RequiresSummaryReview(providerProgress)
                        ? "Sign-in renewed; provider sync data needs review."
                    : "Provider access verified.",
                ConsecutiveFailureCount: 0), providerProgress);
            await UpdateExistingAccountAsync(owner, account, current =>
                SyncHealthTimeline.WithHealthEvent(
                    current,
                    HealthForCurrentPolicy(current, connected),
                    (ProviderSyncPresentation.RequiresRecovery(providerProgress)
                        ? "Secure sign-in was renewed; provider verification stopped for content recovery review. "
                        : ProviderSyncPresentation.RequiresSummaryReview(providerProgress)
                            ? "Secure sign-in was renewed; provider sync data needs review. "
                            : "Secure provider sign-in was renewed. ") + ProviderSyncPresentation.Describe(summary),
                    summary.CompletedAt),
                cancellationToken);
            return new AccountReconnectResult(
                true,
                (ProviderSyncPresentation.RequiresRecovery(providerProgress)
                    ? $"{account.DisplayName} is signed in; provider verification stopped for content recovery review. "
                    : ProviderSyncPresentation.RequiresSummaryReview(providerProgress)
                        ? $"{account.DisplayName} is signed in; provider sync data needs review. "
                        : $"{account.DisplayName} is signed in. ") + ProviderSyncPresentation.Describe(summary),
                connected);
        }
        catch (OperationCanceledException exception)
        {
            var progress = ProviderSyncPresentation.SafeProgress(exception, providerProgress, account.AccountId);
            await PersistStoppedSyncProgressAsync(owner, account, progress, ProviderSyncPresentation.SuccessfulCompletion(providerProgress));
            if (exception is not ProviderSyncCanceledException && progress is not null)
                throw new ProviderSyncCanceledException(progress, exception);
            throw;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            var progress = ProviderSyncPresentation.SafeProgress(exception, providerProgress, account.AccountId);
            var needsAttention = ProviderSyncPresentation.WithProgress(new SyncHealth(
                SyncHealthState.ManualActionRequired,
                ProviderSyncPresentation.SuccessfulCompletion(providerProgress) ?? account.Health?.LastSuccessfulSync,
                now,
                UserAction: "The provider sign-in succeeded. Check the connection, then retry sync.",
                LastError: SafeSyncFailure(exception),
                NextRetryAt: now,
                RetryStatus: "Ready to retry sync.",
                ConsecutiveFailureCount: account.Health?.ConsecutiveFailureCount + 1 ?? 1), progress);
            await PersistSyncFailureHealthAsync(owner, account, needsAttention,
                "Secure sign-in succeeded, but provider verification needs attention. " + ProviderSyncPresentation.Describe(progress));
            return new AccountReconnectResult(
                true,
                $"{account.DisplayName} is signed in. Initial verification needs review. " + ProviderSyncPresentation.Describe(progress),
                needsAttention);
        }
    }

    private async Task<AccountReconnectResult> ReconnectGraphOAuthCoreAsync(
        ProviderAccountWriterLease owner, StoredImapSmtpAccount account,
        ProviderDiscoveryResult discovery, CancellationToken cancellationToken,
        NativeVacationPermissionPurpose? vacationPurpose = null, Func<bool>? optionalPurposeCurrent = null)
    {
        if (vacationPurpose is not null && (vacationPurpose is not (NativeVacationPermissionPurpose.GraphRead or NativeVacationPermissionPurpose.GraphConfigure) ||
            optionalPurposeCurrent?.Invoke() != true))
            return new AccountReconnectResult(false, "The Microsoft permission review changed. No sign-in was started.", account.Health);
        if (AccountConfigurationStore.IsConnectionVerificationHeld(account) ||
            account.AccountIncarnationId is null || account.MicrosoftPrincipal is null ||
            oauthAccessTokenProvider is null || oauthPrincipalAdmission is null ||
            oauthCredentialRevocationService is null || localMailStore is null)
            return new AccountReconnectResult(false,
                "This Microsoft account has no verified tenant-qualified principal or remains under restore hold. Its existing credential was retained for explicit recovery.",
                account.Health);
        var local = (await localMailStore.ListAccountsAsync(cancellationToken))
            .FirstOrDefault(item => item.Id == account.AccountId);
        if (local?.ProviderKind != MailProviderKind.MicrosoftGraph ||
            local.AccountIncarnationId != account.AccountIncarnationId ||
            local.PrimaryAddress != account.EmailAddress)
            return new AccountReconnectResult(false,
                "The local Microsoft account identity does not match this connection. No credential was changed.",
                account.Health);

        if (account.MicrosoftPrincipal.TenantId == MicrosoftOAuthPrincipal.ConsumerTenantId &&
            !account.MicrosoftPrincipal.HasValidPairwiseSubject())
            return new AccountReconnectResult(false,
                "This older personal Microsoft connection has no saved pairwise sign-in subject. Reconnect cannot safely add it to this account. Use Add Account for a fresh Microsoft sign-in, then review the older connection in Accounts settings for archive or removal. No credential was changed.",
                account.Health);

        account = await configurationStore.RotateWriterGenerationAsync(account.AccountId, owner, cancellationToken)
            ?? throw new InvalidOperationException("The Microsoft account was removed before reconnect.");
        var candidateName = $"mail.account.{account.AccountId}.oauth.candidate.{Guid.NewGuid():N}";
        var scopes = discovery.OAuthScopes.Concat(["openid", "profile"]).Distinct(StringComparer.Ordinal).ToArray();
        if (vacationPurpose is not null)
        {
            if (optionalPurposeCurrent?.Invoke() != true)
                return new AccountReconnectResult(false, "The Microsoft permission review changed. No sign-in was started.", account.Health);
            scopes = scopes.Concat([vacationPurpose == NativeVacationPermissionPurpose.GraphRead
                ? GraphAutomaticReplyPolicy.ReadScope : GraphAutomaticReplyPolicy.WriteScope]).Distinct(StringComparer.Ordinal).ToArray();
        }
        OAuthAuthorizationResult authorization;
        try
        {
            authorization = await oauthAuthorizationService!.AuthorizeAsync(
                new OAuthAuthorizationRequest("microsoft-graph", account.EmailAddress, scopes, candidateName),
                cancellationToken);
        }
        catch (OperationCanceledException)
        {
            if (!await TryDeleteLocalGraphCredentialAsync(candidateName))
                return GraphCandidateCleanupHold(account);
            throw;
        }
        catch (Exception)
        {
            var candidateRemoved = await TryDeleteLocalGraphCredentialAsync(candidateName);
            return new AccountReconnectResult(false,
                "Microsoft sign-in could not complete. The previous credential remains selected." +
                GraphCandidateCleanupWarning(candidateRemoved), account.Health);
        }
        if (!authorization.Succeeded)
        {
            if (authorization.NoLocalCredentialWritten)
            {
                return new AccountReconnectResult(false,
                    authorization.ErrorMessage ?? "Secure Microsoft sign-in did not complete. The previous credential remains selected.",
                    account.Health);
            }

            var candidateRemoved = await TryDeleteLocalGraphCredentialAsync(candidateName);
            return new AccountReconnectResult(false,
                (authorization.ErrorMessage ?? "Secure Microsoft sign-in did not complete. The previous credential remains selected.") +
                GraphCandidateCleanupWarning(candidateRemoved),
                account.Health);
        }
        try
        {
            if (vacationPurpose is not null && optionalPurposeCurrent?.Invoke() != true)
                return new AccountReconnectResult(false, "Microsoft sign-in returned after the review changed. The previous credential remains selected; the candidate was retained for cleanup review.", account.Health);
            var token = await oauthAccessTokenProvider.GetAccessTokenAsync(
                "microsoft-graph", candidateName, cancellationToken);
            var observed = await oauthPrincipalAdmission.ObserveAsync(
                "microsoft-graph", account.EmailAddress, token, cancellationToken);
            var principal = account.MicrosoftPrincipal ?? throw new InvalidOperationException(
                "The newly selected Microsoft principal differs from this account.");
            // Older work/school records predate the pairwise subject. Their
            // tenant/oid/issuer tuple may renew in place; keep the saved legacy
            // principal unchanged. Consumer records need fresh provisioning so
            // a missing subject cannot silently acquire queued authority.
            var samePrincipal = authorization.MicrosoftPrincipal == principal ||
                (principal.PairwiseSubject is null &&
                 principal.TenantId != MicrosoftOAuthPrincipal.ConsumerTenantId &&
                 authorization.MicrosoftPrincipal is { } renewed &&
                 renewed.TenantId == principal.TenantId &&
                 renewed.UserObjectId == principal.UserObjectId &&
                 renewed.Issuer == principal.Issuer);
            if (!samePrincipal ||
                observed.Outcome != OAuthMailboxPrincipalAdmissionOutcome.Observed ||
                observed.Issue != OAuthMailboxPrincipalAdmissionIssue.None ||
                !string.Equals(observed.ProviderUserId, principal.UserObjectId,
                    StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(observed.ObservedMailboxAddress, account.EmailAddress, StringComparison.Ordinal))
                throw new InvalidOperationException("The newly selected Microsoft principal differs from this account.");
            if (vacationPurpose is not null)
            {
                var reported = oauthAccessTokenProvider is IOAuthAccessTokenScopeObserver observer
                    ? await observer.ObserveAccessTokenScopesAsync("microsoft-graph", candidateName, token, cancellationToken)
                    : OAuthAccessTokenScopeObservation.Unknown;
                var write = reported.IsProviderReportedForExactToken && reported.ReportedScopes.Contains(GraphAutomaticReplyPolicy.WriteScope, StringComparer.Ordinal);
                var enough = write || vacationPurpose == NativeVacationPermissionPurpose.GraphRead &&
                    reported.IsProviderReportedForExactToken && reported.ReportedScopes.Contains(GraphAutomaticReplyPolicy.ReadScope, StringComparer.Ordinal);
                if (!enough || optionalPurposeCurrent?.Invoke() != true)
                    return new AccountReconnectResult(false, "The reviewed Microsoft settings permission was not confirmed for this exact sign-in. The previous credential remains selected; the candidate was retained for cleanup review.", account.Health);
            }
        }
        catch (OperationCanceledException)
        {
            if (!await TryDeleteLocalGraphCredentialAsync(candidateName))
                return GraphCandidateCleanupHold(account);
            throw;
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            var candidateRemoved = await TryDeleteLocalGraphCredentialAsync(candidateName);
            return new AccountReconnectResult(false,
                "Microsoft sign-in selected a different or unverified principal. The previous credential remains selected." +
                GraphCandidateCleanupWarning(candidateRemoved),
                account.Health);
        }

        StoredImapSmtpAccount saved;
        try
        {
            if (vacationPurpose is not null && optionalPurposeCurrent?.Invoke() != true)
                return new AccountReconnectResult(false, "The Microsoft permission review changed before selection. Both credentials were retained for review.", account.Health);
            saved = await UpdateExistingAccountAsync(owner, account,
                current => SyncHealthTimeline.WithHealthEvent(
                    current with { SecretName = candidateName },
                    HealthForCurrentPolicy(current, new SyncHealth(SyncHealthState.Ready,
                        current.Health?.LastSuccessfulSync, DateTimeOffset.UtcNow,
                        "Run sync to verify the renewed Microsoft connection.", null)),
                    "Tenant-qualified Microsoft sign-in renewed.", DateTimeOffset.UtcNow),
                cancellationToken);
        }
        catch
        {
            // The encrypted write may have published before reporting failure.
            return await ResolveAmbiguousGraphReconnectAsync(account, candidateName);
        }
        // Another configured account may still select the previous secret.
        // Retain it until shared retirement can exclude cross-process rebinding.
        return new AccountReconnectResult(true,
            "Microsoft sign-in was renewed for the same tenant-qualified principal. Run sync to verify provider access. The previous local credential was retained for cleanup review.",
            saved.Health, CredentialUpdated: true);
    }

    public async Task<AccountRemovalPreviewResult> PreviewRemovalAsync(
        string accountId,
        CancellationToken cancellationToken)
    {
        // Ordinary removal cannot proceed yet. Its status may be observed from
        // current authenticated configuration without promoting a legacy array
        // or opening SQL. In particular, no local-removal generation is issued.
        var preflight = await configurationStore.ObserveOrdinaryRemovalPreflightAsync(
            accountId, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        var account = preflight.Account;
        return new AccountRemovalPreviewResult(false,
            OrdinaryRemovalHoldMessage(preflight.State),
            accountId, account?.DisplayName ?? string.Empty,
            account?.EmailAddress ?? string.Empty,
            account?.AuthenticationKind == MailAuthenticationKind.OAuth2Bearer,
            account is null, null);
    }

    private static string OrdinaryRemovalHoldMessage(OrdinaryRemovalPreflightState state) =>
        state switch
        {
            OrdinaryRemovalPreflightState.PendingOperation =>
                "This account has a durable removal operation pending recovery. Ordinary removal is held until that exact operation is reconciled. No private cleanup, credential changes, or local deletion began.",
            OrdinaryRemovalPreflightState.HeldForReview =>
                "Tapal could not classify the saved removal state without changing it. Ordinary removal is held for recovery review; no account data was intentionally changed.",
            _ =>
                "Account removal is held until its remaining cleanup and recovery steps are safe. This check did not inspect local SQL; a retained removal operation may still need recovery. No account data was intentionally changed."
        };

    public Task<AccountLifecycleResult> SetSyncEnabledAsync(
        string accountId,
        bool isEnabled,
        CancellationToken cancellationToken) =>
        WithAccountLifecycleLeaseAsync(accountId, owner => SetSyncEnabledCoreAsync(owner, accountId, isEnabled, cancellationToken), cancellationToken);

    private async Task<AccountLifecycleResult> SetSyncEnabledCoreAsync(ProviderAccountWriterLease owner,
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

        account = await configurationStore.RotateWriterGenerationAsync(account.AccountId, owner, cancellationToken)
            ?? throw new InvalidOperationException("The account was removed before its lifecycle change.");
        var now = DateTimeOffset.UtcNow;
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
        try
        {
            var saved = await UpdateExistingAccountAsync(owner, account, current => SyncHealthTimeline.WithHealthEvent(
                current with { SyncPolicy = (current.SyncPolicy ?? ProductionDefaults.DefaultSyncPolicy) with { IsEnabled = isEnabled } },
                AccountConfigurationStore.IsConnectionVerificationHeld(current) ? AccountConfigurationStore.ConnectionVerificationHoldHealth(current) : health,
                AccountConfigurationStore.IsConnectionVerificationHeld(current) ? "Sync preference saved; restored connection remains held." :
                    isEnabled ? "Account sync resumed." : "Account sync paused.", now), cancellationToken);
            await localMailStore.SetAccountEnabledAsync(account.AccountId, isEnabled, cancellationToken);
            return new AccountLifecycleResult(
                true,
                AccountConfigurationStore.IsConnectionVerificationHeld(saved)
                    ? $"The sync preference for {account.DisplayName} was saved. The restored connection remains held pending explicit provider verification and local recovery."
                    : isEnabled
                    ? $"{account.DisplayName} will sync again. Downloaded mail and provider settings were retained."
                    : $"{account.DisplayName} is paused. Current participating mail sync has finished; automatic mail sync will not restart while paused.",
                saved.Health);
        }
        catch (Exception exception)
        {
            var failedHealth = await PreserveLifecycleFailureAsync(owner, account,
                "The sync-state change did not finish. Review this account before resuming sync.");
            if (exception is OperationCanceledException) throw;
            return new AccountLifecycleResult(false,
                failedHealth is null
                    ? "Tapal could not confirm this account's sync state. Review it in Settings; no mail was intentionally removed."
                    : "Tapal paused this account because the sync-state change did not finish. Review it in Settings; no mail was intentionally removed.",
                failedHealth);
        }
    }

    public Task<AccountLifecycleResult> RemoveAccountAsync(
        AccountRemovalRequest request,
        CancellationToken cancellationToken) =>
        WithAccountLifecycleLeaseAsync(request.AccountId, owner => RemoveAccountCoreAsync(owner, request, cancellationToken), cancellationToken);

    private static bool MatchesRemovalReview(
        AccountRemovalRequest request,
        StoredImapSmtpAccount? configuredAccount,
        AccountRemovalLocalObservation? localObservation)
    {
        var review = request.ReviewToken;
        var localAccount = localObservation?.Account;
        var reviewedProviderKind = review?.ReviewedProviderKind;
        if (review is null || localAccount is null ||
            !string.Equals(review.AccountId, request.AccountId, StringComparison.Ordinal) ||
            !string.Equals(localAccount.Id, request.AccountId, StringComparison.Ordinal) ||
            !localObservation!.LocalData.AccountExists ||
            string.IsNullOrWhiteSpace(review.LocalAccountGeneration) ||
            !string.Equals(review.LocalAccountGeneration, localObservation.LocalGeneration, StringComparison.Ordinal) ||
            reviewedProviderKind is null ||
            localAccount.ProviderKind != reviewedProviderKind.Value ||
            !string.Equals(localAccount.PrimaryAddress, review.ReviewedPrimaryAddress,
                StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (configuredAccount is null)
        {
            return review.IsLocalArchive &&
                !request.KeepLocalMail &&
                review.ConfigurationWriterGeneration is null &&
                string.Equals(review.AccountIncarnationId, localAccount.AccountIncarnationId, StringComparison.Ordinal);
        }

        return !review.IsLocalArchive &&
            !string.IsNullOrWhiteSpace(configuredAccount.WriterGeneration) &&
            string.Equals(review.ConfigurationWriterGeneration, configuredAccount.WriterGeneration, StringComparison.Ordinal) &&
            string.Equals(review.AccountIncarnationId, configuredAccount.AccountIncarnationId, StringComparison.Ordinal) &&
            AccountConfigurationStore.ToAccountProfile(configuredAccount).ProviderKind == reviewedProviderKind.Value &&
            string.Equals(localAccount.AccountIncarnationId, configuredAccount.AccountIncarnationId, StringComparison.Ordinal) &&
            string.Equals(localAccount.PrimaryAddress, configuredAccount.EmailAddress, StringComparison.OrdinalIgnoreCase);
    }

    private async Task<AccountLifecycleResult> RemoveAccountCoreAsync(ProviderAccountWriterLease _,
        AccountRemovalRequest request,
        CancellationToken cancellationToken)
    {
        // The public entry point already owns this account's worker lease. Do
        // not call ListAsync or initialize SQL merely to return a held result.
        // An authenticated current configuration can still report a retained
        // pending operation distinctly; absence is deliberately unproven.
        try
        {
            var preflight = await configurationStore.ObserveOrdinaryRemovalPreflightAsync(
                request.AccountId, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            return new AccountLifecycleResult(false,
                OrdinaryRemovalHoldMessage(preflight.State), preflight.Account?.Health);
        }
        catch (OperationCanceledException cancelled)
        {
            throw new AccountLifecycleCanceledException(new AccountLifecycleResult(false,
                "Account removal stopped before any private cleanup, local deletion, or credential revocation began.",
                null), cancelled);
        }
    }

    public Task<AccountProvisioningResult> ProvisionAsync(AccountProvisioningRequest request, CancellationToken cancellationToken) =>
        ProvisionObservedAsync(request, cancellationToken, null);

    internal async Task<AccountProvisioningResult> ProvisionObservedAsync(
        AccountProvisioningRequest request, CancellationToken cancellationToken, AccountSetupActionSettlement? original)
    {
        if (request.Discovery.Incoming is null || request.Discovery.Outgoing is null)
        {
            return await ProvisionNativeOAuthAsync(request, cancellationToken, original);
        }

        var setupResult = await ConnectObservedAsync(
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
            cancellationToken, original);

        var stored = (await configurationStore.ListAsync(cancellationToken))
            .FirstOrDefault(account => account.AccountId == setupResult.AccountId);

        return new AccountProvisioningResult(
            setupResult.Succeeded,
            stored is null ? null : AccountConfigurationStore.ToAccountProfile(stored),
            setupResult.SyncSummary,
            setupResult.Message);
    }

    private async Task<AccountProvisioningResult> ProvisionNativeOAuthAsync(
        AccountProvisioningRequest request, CancellationToken cancellationToken, AccountSetupActionSettlement? original)
    {
        if (request.Discovery.SetupFlow != AccountSetupFlow.OAuth ||
            request.Discovery.Source != ProviderDiscoverySource.NativeOAuthProvider)
        {
            if (original is not null) original.RefusedBeforeLease = true;
            return new AccountProvisioningResult(
                false,
                null,
                null,
                $"{request.Discovery.DisplayName} does not include provider settings for local setup.");
        }

        if (request.Discovery.Id is not "gmail" and not "microsoft-graph")
        {
            if (original is not null) original.RefusedBeforeLease = true;
            return new AccountProvisioningResult(
                false,
                null,
                null,
                $"{request.Discovery.DisplayName} native OAuth provisioning is not wired yet.");
        }

        var capability = GetInteractiveOAuthCapability();
        if (!capability.IsAvailable)
        {
            if (original is not null) original.RefusedBeforeLease = true;
            cancellationToken.ThrowIfCancellationRequested();
            return new AccountProvisioningResult(false, null, null, capability.UnavailableMessage);
        }

        var accountId = $"account-{Guid.NewGuid():N}";
        return await WithAccountLifecycleLeaseAsync(accountId,
            owner => ProvisionNativeOAuthCoreAsync(owner, request, accountId, cancellationToken), cancellationToken, original);
    }

    private async Task<AccountProvisioningResult> ProvisionNativeOAuthCoreAsync(ProviderAccountWriterLease owner,
        AccountProvisioningRequest request, string accountId, CancellationToken cancellationToken)
    {
        var isGraph = request.Discovery.Id == "microsoft-graph";
        var isGmail = request.Discovery.Id == "gmail";
        var secretName = isGraph || isGmail
            ? $"mail.account.{accountId}.oauth.candidate.{Guid.NewGuid():N}"
            : $"mail.account.{accountId}.oauth";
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
            Aliases: [])
        {
            SpecialFolderBaseline = MailSpecialFolderViewPolicy.NewInstall
        };

        var usesInteractiveAuthorization = string.IsNullOrWhiteSpace(request.Secret);
        if ((isGraph || isGmail) && (!usesInteractiveAuthorization || oauthAccessTokenProvider is null ||
                        oauthPrincipalAdmission is null || oauthCredentialRevocationService is null))
            return new AccountProvisioningResult(false, null, null,
                "Native provider account setup requires interactive, principal-checked sign-in in this build.");
        AccountConfigurationStore.ImapProvisioningScope? retainedProvisioning = null;
        try
        {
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

            var scopes = isGraph
                ? request.Discovery.OAuthScopes.Concat(["openid", "profile"]).Distinct(StringComparer.Ordinal).ToArray()
                : request.Discovery.OAuthScopes.Concat(["openid", "email", "https://www.googleapis.com/auth/contacts", "https://www.googleapis.com/auth/calendar.events.readonly"])
                    .Distinct(StringComparer.Ordinal).ToArray();
            OAuthAuthorizationResult authorization;
            try
            {
                authorization = await oauthAuthorizationService.AuthorizeAsync(
                    new OAuthAuthorizationRequest(
                        request.Discovery.Id,
                        request.EmailAddress,
                        scopes,
                        secretName),
                    cancellationToken);
            }
            catch (OperationCanceledException) when (isGmail || isGraph)
            {
                var candidateRemoved = isGraph
                    ? await TryDeleteLocalGraphCredentialAsync(secretName)
                    : await TryDeleteLocalGmailCredentialAsync(secretName);
                if (!candidateRemoved)
                    return new AccountProvisioningResult(false, null, null,
                        isGraph
                            ? "Microsoft sign-in stopped. A candidate local credential may remain and needs cleanup review."
                            : "Gmail sign-in stopped. A candidate local credential may remain and needs cleanup review.");
                throw;
            }
            catch (Exception) when (isGmail || isGraph)
            {
                var candidateRemoved = isGraph
                    ? await TryDeleteLocalGraphCredentialAsync(secretName)
                    : await TryDeleteLocalGmailCredentialAsync(secretName);
                return new AccountProvisioningResult(false, null, null,
                    (isGraph ? "Microsoft sign-in could not complete; no account was connected."
                        : "Gmail sign-in could not complete; no account was connected.") +
                    (candidateRemoved ? string.Empty : " A candidate local credential may remain and needs cleanup review."));
            }
            if (!authorization.Succeeded)
            {
                if (authorization.NoLocalCredentialWritten)
                {
                    return new AccountProvisioningResult(
                        false,
                        null,
                        null,
                        authorization.ErrorMessage ?? "Secure sign-in did not complete.");
                }

                var candidateRemoved = isGraph
                    ? await TryDeleteLocalGraphCredentialAsync(secretName)
                    : !isGmail || await TryDeleteLocalGmailCredentialAsync(secretName);
                return new AccountProvisioningResult(
                    false,
                    null,
                    null,
                    (authorization.ErrorMessage ?? "Secure sign-in did not complete.") +
                    (candidateRemoved ? string.Empty : isGraph
                        ? " A candidate local Microsoft credential may remain and needs cleanup review."
                        : " A candidate local Gmail credential may remain and needs cleanup review."));
            }

            if (isGraph || isGmail)
            {
                try
                {
                    var token = await oauthAccessTokenProvider!.GetAccessTokenAsync(
                        request.Discovery.Id, secretName, cancellationToken);
                    var observed = await oauthPrincipalAdmission!.ObserveAsync(
                        request.Discovery.Id, stored.EmailAddress, token, cancellationToken);
                    if (observed.Outcome != OAuthMailboxPrincipalAdmissionOutcome.Observed ||
                        observed.Issue != OAuthMailboxPrincipalAdmissionIssue.None ||
                        !string.Equals(observed.ObservedMailboxAddress, stored.EmailAddress, StringComparison.Ordinal))
                        throw new InvalidOperationException("The provider sign-in did not match the requested mailbox.");
                    if (isGraph)
                    {
                        if (authorization.MicrosoftPrincipal is null ||
                            !string.Equals(observed.ProviderUserId,
                                authorization.MicrosoftPrincipal.UserObjectId, StringComparison.OrdinalIgnoreCase))
                            throw new InvalidOperationException("The Microsoft principal was not verified.");
                        stored = stored with { MicrosoftPrincipal = authorization.MicrosoftPrincipal };
                    }
                    else
                    {
                        var principal = new GoogleOAuthPrincipal(
                            GoogleOAuthPrincipal.CanonicalIssuer, observed.ProviderUserId ?? string.Empty);
                        if (!principal.IsValid)
                            throw new InvalidOperationException("The Google subject was not verified.");
                        stored = stored with { GooglePrincipal = principal };
                    }
                }
                catch (OperationCanceledException) when (isGmail || isGraph)
                {
                    var candidateRemoved = isGraph
                        ? await TryDeleteLocalGraphCredentialAsync(secretName)
                        : await TryDeleteLocalGmailCredentialAsync(secretName);
                    if (!candidateRemoved)
                        return new AccountProvisioningResult(false, null, null,
                            isGraph
                                ? "Microsoft identity verification stopped. A candidate local credential may remain and needs cleanup review."
                                : "Gmail identity verification stopped. A candidate local credential may remain and needs cleanup review.");
                    throw;
                }
                catch (Exception error) when (error is not OperationCanceledException)
                {
                    var candidateRemoved = isGraph
                        ? await TryDeleteLocalGraphCredentialAsync(secretName)
                        : await TryDeleteLocalGmailCredentialAsync(secretName);
                    return new AccountProvisioningResult(false, null, null,
                        "Provider sign-in identity could not be confirmed; no account was connected." +
                        (!candidateRemoved
                            ? isGraph
                                ? " A candidate local Microsoft credential may remain and needs cleanup review."
                                : " A candidate local Gmail credential may remain and needs cleanup review."
                            : string.Empty));
                }
                AccountConfigurationStore.ImapProvisioningScope nativeProvisioning;
                try
                {
                    nativeProvisioning = isGraph
                        ? await configurationStore.BeginGraphProvisioningAsync(stored, owner, cancellationToken)
                        : await configurationStore.BeginGmailProvisioningAsync(stored, owner, cancellationToken);
                }
                catch (OperationCanceledException) when (isGmail || isGraph)
                {
                    var candidateRemoved = isGraph
                        ? await TryDeleteLocalGraphCredentialAsync(secretName)
                        : await TryDeleteLocalGmailCredentialAsync(secretName);
                    if (!candidateRemoved)
                        return new AccountProvisioningResult(false, null, null,
                            isGraph
                                ? "Microsoft provisioning stopped before account publication. A candidate local credential may remain and needs cleanup review."
                                : "Gmail provisioning stopped before account publication. A candidate local credential may remain and needs cleanup review.");
                    throw;
                }
                catch (Exception) when (isGmail || isGraph)
                {
                    var candidateRemoved = isGraph
                        ? await TryDeleteLocalGraphCredentialAsync(secretName)
                        : await TryDeleteLocalGmailCredentialAsync(secretName);
                    return new AccountProvisioningResult(false, null, null,
                        (isGraph ? "Microsoft provisioning could not admit a fresh account; no account was connected."
                            : "Gmail provisioning could not admit a fresh account; no account was connected.") +
                        (candidateRemoved ? string.Empty : " A candidate local credential may remain and needs cleanup review."));
                }
                retainedProvisioning = nativeProvisioning;
                stored = nativeProvisioning.Account;
                var graphAuthorizedAt = DateTimeOffset.UtcNow;
                stored = SyncHealthTimeline.WithHealthEvent(stored,
                    new SyncHealth(SyncHealthState.Ready, null, graphAuthorizedAt,
                        "Tapal is verifying provider access and starting the first sync.", null,
                        NextRetryAt: graphAuthorizedAt, RetryStatus: "Secure sign-in completed.",
                        ConsecutiveFailureCount: 0),
                    isGraph ? "Tenant-qualified Microsoft account sign-in completed." :
                        "Google subject-bound account sign-in completed.", graphAuthorizedAt);
                try
                {
                    await configurationStore.SaveAsync(stored, cancellationToken, owner);
                }
                catch (OperationCanceledException) when (isGraph)
                {
                    var resolution = await ResolveAmbiguousGraphProvisioningAsync(stored, secretName);
                    if (resolution.CandidateUnselectedAndRemoved)
                        throw;
                    return resolution.Result;
                }
                catch (Exception) when (isGmail || isGraph)
                {
                    if (isGraph)
                        return (await ResolveAmbiguousGraphProvisioningAsync(stored, secretName)).Result;
                    // A failed encrypted write can have published the new configuration.
                    // The credential must be retained until readback resolves selection.
                    return new AccountProvisioningResult(false, null, null,
                        "Gmail sign-in was verified, but account publication needs review. The local credential was retained because the encrypted configuration write may have completed.");
                }
            }
            else
            {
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
                await configurationStore.SaveAsync(stored, cancellationToken, owner);
            }
        }
        else
        {
            await secretStore.SaveAsync(secretName, request.Secret, cancellationToken);
        }

        ProviderSyncSummary? providerProgress = null;
        try
        {
            var summary = await SyncNativeOAuthAsync(stored, syncPolicy, owner, cancellationToken);
            retainedProvisioning?.Dispose();
            retainedProvisioning = null;
            providerProgress = ProviderSyncPresentation.ForAccount(summary, stored.AccountId);
            stored = stored with
            {
                Health = ProviderSyncPresentation.WithProgress(new SyncHealth(
                    SyncHealthState.Connected,
                    LastSuccessfulSync: ProviderSyncPresentation.SuccessfulCompletion(providerProgress) ?? stored.Health?.LastSuccessfulSync,
                    LastAttemptAt: summary.CompletedAt,
                    UserAction: null,
                    LastError: null), providerProgress)
            };
            if (usesInteractiveAuthorization)
            {
                stored = await UpdateExistingAccountAsync(owner, stored,
                    current => current with { Health = HealthForCurrentPolicy(current, stored.Health!) }, cancellationToken);
            }
            else
            {
                await configurationStore.SaveAsync(stored, cancellationToken, owner);
            }

            return new AccountProvisioningResult(
                true,
                AccountConfigurationStore.ToAccountProfile(stored),
                summary,
                (ProviderSyncPresentation.RequiresRecovery(providerProgress)
                    ? $"Account {displayName} is configured; initial sync stopped for content recovery review. "
                    : ProviderSyncPresentation.RequiresSummaryReview(providerProgress)
                        ? $"Account {displayName} is configured; initial provider sync data needs review. "
                        : $"Connected {displayName}. ") + ProviderSyncPresentation.Describe(summary));
        }
        catch (OperationCanceledException exception)
        {
            var progress = ProviderSyncPresentation.SafeProgress(exception, providerProgress, stored.AccountId);
            await PersistStoppedSyncProgressAsync(owner, stored, progress, ProviderSyncPresentation.SuccessfulCompletion(providerProgress));
            if (exception is not ProviderSyncCanceledException && progress is not null)
                throw new ProviderSyncCanceledException(progress, exception);
            throw;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            var progress = ProviderSyncPresentation.SafeProgress(exception, providerProgress, stored.AccountId);
            if (!usesInteractiveAuthorization)
            {
                // Retain any staged credential: a failed configuration write
                // can have published a reference, and this account lease does
                // not provide global secret-retirement custody.
                return new AccountProvisioningResult(false, null, progress,
                    SafeSyncFailure(exception) + " " + ProviderSyncPresentation.Describe(progress) +
                    " A local credential may remain; review saved account settings and credential cleanup before retrying.");
            }

            var now = DateTimeOffset.UtcNow;
            var needsAttention = ProviderSyncPresentation.WithProgress(new SyncHealth(
                SyncHealthState.ManualActionRequired,
                LastSuccessfulSync: ProviderSyncPresentation.SuccessfulCompletion(providerProgress) ?? stored.Health?.LastSuccessfulSync,
                LastAttemptAt: now,
                UserAction: "Secure sign-in succeeded. Check the connection, then retry sync.",
                LastError: SafeSyncFailure(exception),
                NextRetryAt: now,
                RetryStatus: "Ready to retry sync.",
                ConsecutiveFailureCount: 1), progress);
            stored = SyncHealthTimeline.WithHealthEvent(
                stored,
                needsAttention,
                "Secure sign-in succeeded, but the first provider sync needs attention. " + ProviderSyncPresentation.Describe(progress),
                now);
            await PersistSyncFailureHealthAsync(owner, stored, needsAttention,
                "Secure sign-in succeeded, but the first provider sync needs attention. " + ProviderSyncPresentation.Describe(progress));
            return new AccountProvisioningResult(
                true,
                AccountConfigurationStore.ToAccountProfile(stored),
                progress,
                $"Signed in to {displayName}. The first sync needs review. " + ProviderSyncPresentation.Describe(progress));
        }
        }
        finally
        {
            retainedProvisioning?.Dispose();
        }
    }

    // The same private file lease used by mail sync is retained through the entire
    // lifecycle operation. Never call coordinator Sync/Quiesce while holding it.
    private async Task<T> WithAccountLifecycleLeaseAsync<T>(string accountId, Func<ProviderAccountWriterLease, Task<T>> operation,
        CancellationToken cancellationToken, AccountSetupActionSettlement? original = null)
    {
        // Direct receiver fields have no observer callback. Actual lease disposal
        // stays in this one existing helper, regardless of later presentation.
        ProviderAccountWriterLease lease;
        try
        {
            if (original is not null) original.AcquireEntered = true;
            var acquire = configurationStore.AcquireAccountSyncLeaseAsync(accountId, cancellationToken);
            if (original is not null) original.AcquireTask = acquire;
            lease = await acquire;
            if (original is not null) { original.ActualLease = lease; original.AcquireReturned = true; }
        }
        catch (Exception failure) { if (original is not null) original.AcquireFailure ??= failure; throw; }
        T result = default!;
        Exception? primary = null;
        Exception? cleanupFailure = null;
        try
        {
            var actualBody = operation(lease);
            if (original is not null) original.BodyTask = actualBody;
            result = await actualBody;
            if (original is not null) { original.ActualBodyResult = result; original.BodyReturned = true; }
        }
        catch (Exception error) { primary = error; if (original is not null) original.BodyFailure ??= error; }
        try
        {
            if (original is null) await lease.DisposeAsync();
            else
            {
                var actualDispose = lease.DisposeAsync().AsTask(); // Consume the original ValueTask once.
                original.DisposeTask = actualDispose;
                await actualDispose;
                original.DisposeReturned = true;
            }
        }
        catch (Exception cleanup) { cleanupFailure = cleanup; if (original is not null) original.DisposeFailure ??= cleanup; }
        if (primary is not null)
        {
            if (cleanupFailure is not null)
            {
                try { primary.Data["AccountLeaseCleanupFailureType"] = cleanupFailure.GetType().FullName; }
                catch { }
            }
            ExceptionDispatchInfo.Capture(primary).Throw();
        }
        if (cleanupFailure is null) return result;

        // The operation has returned: keep every acknowledged sync/deletion result.
        // A cleanup warning is not a claim that its effects were rolled back.
        const string warning = " Account work returned, but releasing its local worker lock needs review. Acknowledged changes remain applied; avoid retrying until the account state is checked.";
        return result switch
        {
            AccountSetupResult setup => (T)(object)(setup with { Message = setup.Message + warning }),
            AccountProvisioningResult provision => (T)(object)(provision with { Message = provision.Message + warning }),
            AccountReconnectResult reconnect => (T)(object)(reconnect with { Message = reconnect.Message + warning }),
            AccountTransportSecurityResult transport => (T)(object)(transport with { Message = transport.Message + warning }),
            AccountLifecycleResult lifecycle => (T)(object)(lifecycle with { Message = lifecycle.Message + warning }),
            NativeVacationAccountResult vacation => (T)(object)(vacation with
                { Message = vacation.Message + warning, CleanupNeedsAttention = true }),
            _ => throw new InvalidOperationException("Account worker lock cleanup failed.", cleanupFailure)
        };
    }

    private async Task<StoredImapSmtpAccount> UpdateExistingAccountAsync(ProviderAccountWriterLease owner, StoredImapSmtpAccount expected,
        Func<StoredImapSmtpAccount, StoredImapSmtpAccount> update, CancellationToken cancellationToken)
    {
        return await configurationStore.UpdateAsync(expected.AccountId, current =>
        {
            RequireSameAccountConnection(expected, current);
            return update(current);
        }, cancellationToken, owner) ?? throw new InvalidOperationException("The account profile was removed during this operation.");
    }

    private static bool HasSameAccountConnection(StoredImapSmtpAccount expected, StoredImapSmtpAccount current) =>
        current.AccountId == expected.AccountId && current.ProviderProfileId == expected.ProviderProfileId &&
        current.EmailAddress == expected.EmailAddress && current.AuthenticationKind == expected.AuthenticationKind &&
        current.CredentialUserName == expected.CredentialUserName && current.SecretName == expected.SecretName &&
        current.WriterGeneration == expected.WriterGeneration &&
        current.AccountIncarnationId == expected.AccountIncarnationId &&
        current.MicrosoftPrincipal == expected.MicrosoftPrincipal && current.GooglePrincipal == expected.GooglePrincipal &&
        current.ImapHost == expected.ImapHost && current.ImapPort == expected.ImapPort && current.ImapSecurity == expected.ImapSecurity &&
        current.SmtpHost == expected.SmtpHost && current.SmtpPort == expected.SmtpPort && current.SmtpSecurity == expected.SmtpSecurity;

    private static void RequireSameAccountConnection(StoredImapSmtpAccount expected, StoredImapSmtpAccount current)
    {
        if (!HasSameAccountConnection(expected, current))
            throw new InvalidOperationException("The account connection changed during this operation.");
    }

    private static SyncHealth HealthForCurrentPolicy(StoredImapSmtpAccount account, SyncHealth health) =>
        AccountConfigurationStore.IsConnectionVerificationHeld(account) ? AccountConfigurationStore.ConnectionVerificationHoldHealth(account) :
        (account.SyncPolicy ?? ProductionDefaults.DefaultSyncPolicy).IsEnabled ? health : health with
        {
            State = SyncHealthState.Paused,
            NextRetryAt = null,
            UserAction = "Resume this account in Settings before verifying or syncing provider mail.",
            RetryStatus = "Account remains paused."
        };

    // Cross-store changes are not an atomic transaction. On uncertainty, preserve
    // the current row and disable further scheduled work; never revive a snapshot.
    private async Task<SyncHealth?> PreserveLifecycleFailureAsync(ProviderAccountWriterLease owner, StoredImapSmtpAccount expected, string detail)
    {
        SyncHealth? persisted = null;
        try
        {
            var saved = await UpdateExistingAccountAsync(owner, expected, current =>
            {
                var now = DateTimeOffset.UtcNow;
                var health = new SyncHealth(SyncHealthState.ManualActionRequired,
                    current.Health?.LastSuccessfulSync, now, detail,
                    "The account change needs review.", NextRetryAt: null,
                    RetryStatus: "Automatic mail sync remains disabled.");
                return SyncHealthTimeline.WithHealthEvent(current with
                {
                    SyncPolicy = (current.SyncPolicy ?? ProductionDefaults.DefaultSyncPolicy) with { IsEnabled = false }
                }, health, detail, now);
            }, CancellationToken.None);
            persisted = saved.Health;
        }
        catch { return null; /* No profile is recreated or changed identity acted upon. */ }
        try
        {
            if (localMailStore is not null)
                await localMailStore.SetAccountEnabledAsync(expected.AccountId, false, CancellationToken.None);
        }
        catch { return null; }
        return persisted;
    }

    private static ProviderDiscoveryResult? NativeOAuthDiscovery(string providerProfileId) =>
        ProviderProfileResolver.SupportedProviders.FirstOrDefault(provider =>
            provider.Source == ProviderDiscoverySource.NativeOAuthProvider &&
            string.Equals(provider.Id, providerProfileId, StringComparison.OrdinalIgnoreCase));

    private static string SafeSyncFailure(Exception exception) =>
        ProviderSyncPresentation.Cause(exception) is IOAuthFailure { Kind: OAuthFailureKind.ReconnectRequired }
            ? "The provider asked Tapal to renew sign-in before syncing."
            : "Tapal could not verify provider access during this sync attempt.";

    private async Task PersistStoppedSyncProgressAsync(ProviderAccountWriterLease owner, StoredImapSmtpAccount expected, ProviderSyncSummary? progress,
        DateTimeOffset? completedProviderAt)
    {
        try
        {
            var now = DateTimeOffset.UtcNow;
            await UpdateExistingAccountAsync(owner, expected, current =>
            {
                var health = ProviderSyncPresentation.WithProgress(new SyncHealth(SyncHealthState.Ready,
                    completedProviderAt ?? current.Health?.LastSuccessfulSync, now,
                    "Review the account before retrying sync.", null,
                    RetryStatus: "Sync stopped; acknowledged changes remain saved.",
                    ConsecutiveFailureCount: current.Health?.ConsecutiveFailureCount ?? 0), progress);
                return SyncHealthTimeline.WithHealthEvent(current, HealthForCurrentPolicy(current, health),
                    "Sync stopped before completion. " + ProviderSyncPresentation.Describe(progress), now);
            }, CancellationToken.None);
        }
        catch (Exception persistenceError)
        {
            System.Diagnostics.Debug.WriteLine($"Sync cancellation health persistence failed: {persistenceError.GetType().Name}");
        }
    }

    private async Task PersistSyncFailureHealthAsync(ProviderAccountWriterLease owner, StoredImapSmtpAccount expected, SyncHealth health, string detail)
    {
        try
        {
            await UpdateExistingAccountAsync(owner, expected,
                current => SyncHealthTimeline.WithHealthEvent(current, HealthForCurrentPolicy(current, health), detail, DateTimeOffset.UtcNow),
                CancellationToken.None);
        }
        catch (Exception persistenceError)
        {
            System.Diagnostics.Debug.WriteLine($"Sync failure health persistence failed: {persistenceError.GetType().Name}");
        }
    }

    private static string FormatCount(long count, string singular) =>
        $"{count:N0} {(count == 1 ? singular : singular + "s")}";

    private Task<ProviderSyncSummary> SyncNativeOAuthAsync(
        StoredImapSmtpAccount account,
        SyncPolicy policy,
        ProviderAccountWriterLease owner,
        CancellationToken cancellationToken) =>
        account.ProviderProfileId switch
        {
            "gmail" => gmailSyncService.SyncWithWriterAsync(
                new GmailAccountSettings(
                    AccountId: account.AccountId,
                    DisplayName: account.DisplayName,
                    EmailAddress: account.EmailAddress,
                    CredentialSecretName: account.SecretName,
                    MaxMessagesPerLabel: Math.Clamp(policy.HeaderBatchSize, 25, 500))
                {
                    AccountIncarnationId = account.AccountIncarnationId,
                    GooglePrincipal = account.GooglePrincipal,
                    WriterGeneration = account.WriterGeneration,
                    InitialSpecialFolderPolicy = account.InitialSpecialFolderChoice ??
                        account.SpecialFolderBaseline ?? MailSpecialFolderViewPolicy.ExistingInstall,
                    InitialSpecialFolderBaselineNewInstall =
                        account.SpecialFolderBaseline == MailSpecialFolderViewPolicy.NewInstall
                },
                new GmailSyncOptions(
                    DownloadBodies: policy.DownloadBodies,
                    BodyDownloadLimitPerLabel: policy.BodyDownloadLimitPerFolder),
                owner, cancellationToken),
            "microsoft-graph" => graphMailSyncService.SyncWithWriterAsync(
                new GraphAccountSettings(
                    AccountId: account.AccountId,
                    DisplayName: account.DisplayName,
                    EmailAddress: account.EmailAddress,
                    CredentialSecretName: account.SecretName,
                    MaxMessagesPerFolder: Math.Clamp(policy.HeaderBatchSize, 25, 1000))
                {
                    AccountIncarnationId = account.AccountIncarnationId,
                    MicrosoftPrincipal = account.MicrosoftPrincipal,
                    WriterGeneration = account.WriterGeneration,
                    InitialSpecialFolderPolicy = account.InitialSpecialFolderChoice ??
                        account.SpecialFolderBaseline ?? MailSpecialFolderViewPolicy.ExistingInstall,
                    InitialSpecialFolderBaselineNewInstall =
                        account.SpecialFolderBaseline == MailSpecialFolderViewPolicy.NewInstall
                },
                new GraphSyncOptions(
                    DownloadBodies: policy.DownloadBodies,
                    BodyDownloadLimitPerFolder: policy.BodyDownloadLimitPerFolder),
                owner, cancellationToken),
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

        if (!MailKitSecurityMapper.IsCredentialTransportSecure(request.Imap.Security) ||
            !MailKitSecurityMapper.IsCredentialTransportSecure(request.Smtp.Security))
        {
            return "Choose explicit STARTTLS or SSL/TLS for both incoming and outgoing mail before connecting.";
        }

        if (string.IsNullOrWhiteSpace(request.Secret))
        {
            return request.AuthenticationKind == MailAuthenticationKind.OAuth2Bearer
                ? "Enter an OAuth bearer token."
                : "Enter an app password or account password.";
        }

        return null;
    }

    internal static string NormalizeSetupSecret(
        string? providerProfileId,
        MailAuthenticationKind authenticationKind,
        string secret) =>
        string.Equals(providerProfileId, "gmail-imap", StringComparison.OrdinalIgnoreCase) &&
        authenticationKind == MailAuthenticationKind.AppPassword
            ? string.Concat(secret.Where(static character => character != ' '))
            : secret;
}
