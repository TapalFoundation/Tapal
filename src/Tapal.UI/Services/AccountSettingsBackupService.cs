using System.Text.Json;
using System.Text.Json.Serialization;
using Tapal.Core.Domain;
using Tapal.Platform;
using Tapal.Providers.ImapSmtp.Configuration;

namespace Tapal.App.Services;

public sealed record AccountSettingsBackupResult(
    int AccountCount,
    string Path,
    string Message);

public sealed record AccountSettingsBackupDocument(
    int SchemaVersion,
    DateTimeOffset ExportedAtUtc,
    IReadOnlyList<AccountSettingsBackupAccount> Accounts);

public sealed record AccountSettingsBackupAccount(
    string AccountId,
    string DisplayName,
    string EmailAddress,
    string ProviderProfileId,
    string ImapHost,
    int ImapPort,
    MailTransportSecurity ImapSecurity,
    string SmtpHost,
    int SmtpPort,
    MailTransportSecurity SmtpSecurity,
    MailAuthenticationKind AuthenticationKind,
    string CredentialUserName,
    int MaxMessagesPerFolder,
    bool DownloadBodies,
    SyncPolicy? SyncPolicy,
    IReadOnlyList<MailIdentity>? Identities,
    IReadOnlyList<string>? Aliases,
    string? NotificationMode = null,
    string? FocusNotificationMode = null);

public sealed class AccountSettingsBackupService
{
    public const int CurrentSchemaVersion = 3;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly AccountConfigurationStore configurationStore;

    public AccountSettingsBackupService(
        IPlatformServices platformServices,
        AccountConfigurationStore configurationStore)
    {
        this.configurationStore = configurationStore;
        DefaultBackupPath = Path.Combine(
            platformServices.Paths.ConfigDirectory,
            "tapal-account-settings-backup.json");
    }

    public string DefaultBackupPath { get; }

    public Task<AccountSettingsBackupResult> ExportAsync(CancellationToken cancellationToken) =>
        ExportAsync(DefaultBackupPath, cancellationToken);

    public async Task<AccountSettingsBackupResult> ExportAsync(
        string path,
        CancellationToken cancellationToken)
    {
        var accounts = await configurationStore.ListAsync(cancellationToken);
        var document = new AccountSettingsBackupDocument(
            CurrentSchemaVersion,
            DateTimeOffset.UtcNow,
            accounts.Select(ToBackupAccount).ToArray());
        await OwnerOnlyFileWriter.WriteAllTextAtomicAsync(
            path,
            AppJsonSerializer.Serialize(document, JsonOptions) + Environment.NewLine,
            cancellationToken);

        return new AccountSettingsBackupResult(
            document.Accounts.Count,
            path,
            $"Exported {document.Accounts.Count} account setting(s) without credentials.");
    }

    public Task<AccountSettingsBackupResult> ImportAsync(CancellationToken cancellationToken) =>
        ImportAsync(DefaultBackupPath, cancellationToken);

    public async Task<AccountSettingsBackupResult> ImportAsync(
        string path,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(path))
        {
            throw new FileNotFoundException("Account settings backup file was not found.", path);
        }

        var text = await File.ReadAllTextAsync(path, cancellationToken);
        var document = AppJsonSerializer.Deserialize<AccountSettingsBackupDocument>(text, JsonOptions) ??
            throw new InvalidOperationException("Account settings backup file could not be read.");
        if (document.SchemaVersion is not (1 or 2 or CurrentSchemaVersion))
        {
            throw new InvalidOperationException(
                $"Account settings backup schema {document.SchemaVersion} is not supported.");
        }

        foreach (var account in document.Accounts)
        {
            await configurationStore.SaveAsync(ToStoredAccount(account), cancellationToken);
        }

        return new AccountSettingsBackupResult(
            document.Accounts.Count,
            path,
            $"Imported {document.Accounts.Count} account setting(s). Reconnect credentials before syncing.");
    }

    private static AccountSettingsBackupAccount ToBackupAccount(StoredImapSmtpAccount account) =>
        new(
            AccountId: account.AccountId,
            DisplayName: account.DisplayName,
            EmailAddress: account.EmailAddress,
            ProviderProfileId: account.ProviderProfileId,
            ImapHost: account.ImapHost,
            ImapPort: account.ImapPort,
            ImapSecurity: account.ImapSecurity,
            SmtpHost: account.SmtpHost,
            SmtpPort: account.SmtpPort,
            SmtpSecurity: account.SmtpSecurity,
            AuthenticationKind: account.AuthenticationKind,
            CredentialUserName: account.CredentialUserName,
            MaxMessagesPerFolder: account.MaxMessagesPerFolder,
            DownloadBodies: account.DownloadBodies,
            SyncPolicy: account.SyncPolicy,
            Identities: account.Identities,
            Aliases: account.Aliases,
            NotificationMode: NotificationAccountPolicy.Normalize(account.NotificationMode),
            FocusNotificationMode: NotificationAccountPolicy.Normalize(account.FocusNotificationMode));

    private static StoredImapSmtpAccount ToStoredAccount(AccountSettingsBackupAccount account)
    {
        var accountId = string.IsNullOrWhiteSpace(account.AccountId)
            ? $"account-{Guid.NewGuid():N}"
            : account.AccountId.Trim();
        var emailAddress = account.EmailAddress.Trim();
        var displayName = string.IsNullOrWhiteSpace(account.DisplayName)
            ? emailAddress
            : account.DisplayName.Trim();
        var credentialUserName = string.IsNullOrWhiteSpace(account.CredentialUserName)
            ? emailAddress
            : account.CredentialUserName.Trim();

        var importedAt = DateTimeOffset.UtcNow;
        var health = new SyncHealth(
            SyncHealthState.ManualActionRequired,
            LastSuccessfulSync: null,
            LastAttemptAt: importedAt,
            UserAction: "Reconnect this restored account to restore credentials before syncing.",
            LastError: null,
            RetryStatus: "Reconnect before retrying sync.");
        var stored = new StoredImapSmtpAccount(
            AccountId: accountId,
            DisplayName: displayName,
            EmailAddress: emailAddress,
            ProviderProfileId: account.ProviderProfileId.Trim(),
            ImapHost: account.ImapHost.Trim(),
            ImapPort: account.ImapPort,
            ImapSecurity: account.ImapSecurity,
            SmtpHost: account.SmtpHost.Trim(),
            SmtpPort: account.SmtpPort,
            SmtpSecurity: account.SmtpSecurity,
            AuthenticationKind: account.AuthenticationKind,
            CredentialUserName: credentialUserName,
            SecretName: RestoredSecretName(accountId, account.AuthenticationKind),
            MaxMessagesPerFolder: Math.Clamp(account.MaxMessagesPerFolder, 25, 1000),
            DownloadBodies: account.DownloadBodies,
            SyncPolicy: account.SyncPolicy,
            Health: health,
            Identities: account.Identities,
            Aliases: account.Aliases ?? [],
            NotificationMode: NotificationAccountPolicy.Normalize(account.NotificationMode),
            FocusNotificationMode: NotificationAccountPolicy.Normalize(account.FocusNotificationMode));

        return SyncHealthTimeline.WithHealthEvent(
            stored,
            health,
            "Account settings were imported without credentials.",
            importedAt);
    }

    private static string RestoredSecretName(
        string accountId,
        MailAuthenticationKind authenticationKind)
    {
        var kind = authenticationKind == MailAuthenticationKind.OAuth2Bearer ? "oauth" : "credential";
        return $"mail.account.{accountId}.{kind}.reconnect";
    }
}
