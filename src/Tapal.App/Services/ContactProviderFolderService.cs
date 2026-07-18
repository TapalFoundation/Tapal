using System.Globalization;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Platform;
using Tapal.Providers.Gmail;
using Tapal.Providers.Graph;

namespace Tapal.App.Services;

public interface IContactProviderFolderService
{
    Task<ContactProviderFolderOptionsResult> ListFolderOptionsAsync(
        StoredImapSmtpAccount account,
        CancellationToken cancellationToken);
}

public sealed record ContactProviderFolderOptionsResult(
    bool Succeeded,
    string StatusText,
    string Detail,
    string RecoveryAction,
    IReadOnlyList<ContactProviderFolderOption> Options);

public sealed record ContactProviderFolderOption(
    string Mode,
    string Label,
    string Detail,
    string? FolderId,
    string? DisplayName)
{
    public ProviderContactFolderSelection ToSelection() =>
        string.Equals(Mode, ProviderContactFolderSelection.SpecificFolderMode, StringComparison.Ordinal)
            ? new ProviderContactFolderSelection(Mode, FolderId, DisplayName ?? Label)
            : ProviderContactFolderSelection.All;
}

public sealed class ContactProviderFolderService : IContactProviderFolderService
{
    private readonly IGraphContactFolderClient graphClient;
    private readonly ISecretStore secretStore;
    private readonly IOAuthAccessTokenProvider? oauthAccessTokenProvider;

    public ContactProviderFolderService(
        IGraphContactFolderClient graphClient,
        ISecretStore secretStore,
        IOAuthAccessTokenProvider? oauthAccessTokenProvider = null)
    {
        this.graphClient = graphClient;
        this.secretStore = secretStore;
        this.oauthAccessTokenProvider = oauthAccessTokenProvider;
    }

    public async Task<ContactProviderFolderOptionsResult> ListFolderOptionsAsync(
        StoredImapSmtpAccount account,
        CancellationToken cancellationToken)
    {
        if (account.ProviderProfileId == GmailProvider.Descriptor.Id)
        {
            return new ContactProviderFolderOptionsResult(
                true,
                "Gmail contacts use Google Contacts",
                "Gmail does not expose selectable contact folders through Tapal's native contacts route.",
                "Use the default Google Contacts address book for Gmail contact sync.",
                [GmailDefaultOption()]);
        }

        if (account.ProviderProfileId != GraphProvider.Descriptor.Id)
        {
            return new ContactProviderFolderOptionsResult(
                false,
                "Contact folders unavailable",
                $"{account.DisplayName} is not a native Microsoft Graph account.",
                "Choose a native Microsoft account before selecting provider contact folders.",
                []);
        }

        if (account.AuthenticationKind != MailAuthenticationKind.OAuth2Bearer)
        {
            return new ContactProviderFolderOptionsResult(
                false,
                "Contact folders need native OAuth",
                $"{account.DisplayName} is not connected through native OAuth.",
                "Reconnect this account with native OAuth in Settings > Accounts, then refresh contact folders.",
                []);
        }

        string? token;
        try
        {
            token = oauthAccessTokenProvider is null
                ? await secretStore.ReadAsync(account.SecretName, cancellationToken)
                : await oauthAccessTokenProvider.GetAccessTokenAsync(
                    account.ProviderProfileId,
                    account.SecretName,
                    cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return new ContactProviderFolderOptionsResult(
                false,
                "Contact folders need reconnect",
                "The saved provider session could not be refreshed.",
                "Reconnect this account in Settings > Accounts, then refresh contact folders.",
                []);
        }

        if (string.IsNullOrWhiteSpace(token))
        {
            return new ContactProviderFolderOptionsResult(
                false,
                "Contact folders need reconnect",
                $"Missing OAuth token for {account.DisplayName}.",
                "Reconnect this account in Settings > Accounts, then refresh contact folders.",
                []);
        }

        try
        {
            var folders = await graphClient.ListContactFoldersAsync(
                ToGraphSettings(account),
                token,
                cancellationToken);
            var options = new List<ContactProviderFolderOption> { GraphAllFoldersOption() };
            options.AddRange(folders
                .OrderBy(folder => folder.DisplayName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(folder => folder.Id, StringComparer.Ordinal)
                .Select(folder => new ContactProviderFolderOption(
                    ProviderContactFolderSelection.SpecificFolderMode,
                    folder.DisplayName,
                    $"Sync contacts and create new Microsoft Graph contacts in {folder.DisplayName}.",
                    folder.Id,
                    folder.DisplayName)));

            return new ContactProviderFolderOptionsResult(
                true,
                "Contact folders refreshed",
                $"{options.Count.ToString(CultureInfo.InvariantCulture)} contact folder option(s) are available for {account.DisplayName}.",
                "Choose All folders for complete readback, or choose one folder when this account should stay scoped.",
                options);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            var recovery = ClassifyRecovery(exception.Message);
            return new ContactProviderFolderOptionsResult(
                false,
                recovery.StatusText,
                SanitizeProviderError(exception.Message),
                recovery.RecoveryAction,
                []);
        }
    }

    public static ContactProviderFolderOption GraphAllFoldersOption() =>
        new(
            ProviderContactFolderSelection.AllFoldersMode,
            "All Graph contact folders",
            "Sync provider contacts across all Microsoft Graph contact folders. New contacts use the default Contacts folder.",
            null,
            "All contact folders");

    public static ContactProviderFolderOption GmailDefaultOption() =>
        new(
            ProviderContactFolderSelection.AllFoldersMode,
            "Google Contacts",
            "Use Gmail's default Google Contacts address book.",
            null,
            "Google Contacts");

    private static GraphAccountSettings ToGraphSettings(StoredImapSmtpAccount account) =>
        new(
            AccountId: account.AccountId,
            DisplayName: account.DisplayName,
            EmailAddress: account.EmailAddress,
            CredentialSecretName: account.SecretName,
            MaxMessagesPerFolder: Math.Clamp(account.MaxMessagesPerFolder, 25, 1000),
            ContactFolderId: account.ContactFolderSelection?.IsSpecificFolder == true
                ? account.ContactFolderSelection.FolderId
                : null);

    private static ContactProviderFolderRecovery ClassifyRecovery(string message)
    {
        var lower = message.ToLowerInvariant();
        if (lower.Contains("401", StringComparison.Ordinal) ||
            lower.Contains("403", StringComparison.Ordinal) ||
            lower.Contains("unauthorized", StringComparison.Ordinal) ||
            lower.Contains("consent", StringComparison.Ordinal))
        {
            return new ContactProviderFolderRecovery(
                "Contact folders need reconnect",
                "Provider rejected the saved credential or Contacts permission. Reconnect the account, then refresh contact folders.");
        }

        if (lower.Contains("429", StringComparison.Ordinal) ||
            lower.Contains("rate limit", StringComparison.Ordinal) ||
            lower.Contains("quota", StringComparison.Ordinal) ||
            lower.Contains("throttle", StringComparison.Ordinal))
        {
            return new ContactProviderFolderRecovery(
                "Contact folders paused by provider",
                "Provider throttled contact-folder discovery. Wait for the provider retry window, then refresh again.");
        }

        return new ContactProviderFolderRecovery(
            "Contact folder refresh failed",
            "Tapal kept the current contact-folder selection. Try refreshing again after provider connectivity recovers.");
    }

    private static string SanitizeProviderError(string message)
    {
        var trimmed = message.Trim();
        return trimmed.Length <= 240 ? trimmed : trimmed[..240] + "...";
    }
}

public sealed record ContactProviderFolderRecovery(
    string StatusText,
    string RecoveryAction);
