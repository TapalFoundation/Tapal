using Tapal.Core.Domain;
using Tapal.Providers.Gmail;
using Tapal.Providers.Graph;

namespace Tapal.App.Services;

public interface IContactProviderWritebackService
{
    Task<ContactProviderWritebackResult> UpsertContactAsync(
        Contact contact,
        StoredImapSmtpAccount account,
        CancellationToken cancellationToken);
}

public sealed record ContactProviderWritebackResult(
    bool Succeeded,
    string StatusText,
    string Detail,
    string RecoveryAction,
    bool CanRetry);

public sealed class ContactProviderWritebackService : IContactProviderWritebackService
{
    private readonly GmailPersonalInformationSyncService gmailService;
    private readonly GraphPersonalInformationSyncService graphService;

    public ContactProviderWritebackService(
        GmailPersonalInformationSyncService gmailService,
        GraphPersonalInformationSyncService graphService)
    {
        this.gmailService = gmailService;
        this.graphService = graphService;
    }

    public async Task<ContactProviderWritebackResult> UpsertContactAsync(
        Contact contact,
        StoredImapSmtpAccount account,
        CancellationToken cancellationToken)
    {
        if (account.AuthenticationKind != MailAuthenticationKind.OAuth2Bearer)
        {
            return new ContactProviderWritebackResult(
                false,
                "Contact provider sync blocked",
                $"{account.DisplayName} is not connected through native OAuth.",
                "Reconnect this account with native OAuth in Settings > Accounts, then review contact sync again.",
                false);
        }

        try
        {
            if (account.ProviderProfileId == GmailProvider.Descriptor.Id)
            {
                await gmailService.UpsertContactAsync(ToGmailSettings(account), contact, cancellationToken);
                return new ContactProviderWritebackResult(
                    true,
                    "Contact provider sync complete",
                    $"Synced {contact.DisplayName} to Gmail account {account.EmailAddress}.",
                    "Provider accepted the contact update. Tapal will keep the local card linked by provider id.",
                    false);
            }

            if (account.ProviderProfileId == GraphProvider.Descriptor.Id)
            {
                await graphService.UpsertContactAsync(ToGraphSettings(account), contact, cancellationToken);
                return new ContactProviderWritebackResult(
                    true,
                    "Contact provider sync complete",
                    $"Synced {contact.DisplayName} to Microsoft Graph account {account.EmailAddress}.",
                    "Provider accepted the contact update. Tapal will keep the local card linked by provider id.",
                    false);
            }

            return new ContactProviderWritebackResult(
                false,
                "Contact provider sync blocked",
                $"{account.DisplayName} is not a native Gmail or Microsoft Graph account.",
                "Choose a native Gmail or Microsoft Graph account route before syncing provider contacts.",
                false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            var recovery = ClassifyRecovery(exception.Message);
            return new ContactProviderWritebackResult(
                false,
                recovery.StatusText,
                SanitizeProviderError(exception.Message),
                recovery.RecoveryAction,
                recovery.CanRetry);
        }
    }

    private static ContactProviderWritebackRecovery ClassifyRecovery(string message)
    {
        var lower = message.ToLowerInvariant();
        if (lower.Contains("401", StringComparison.Ordinal) ||
            lower.Contains("403", StringComparison.Ordinal) ||
            lower.Contains("unauthorized", StringComparison.Ordinal) ||
            lower.Contains("invalid_grant", StringComparison.Ordinal) ||
            lower.Contains("consent", StringComparison.Ordinal))
        {
            return new ContactProviderWritebackRecovery(
                "Contact provider sync needs reconnect",
                "Provider rejected the saved credential or contact permission. Reconnect the account in Settings > Accounts, then review contact sync again.",
                false);
        }

        if (lower.Contains("429", StringComparison.Ordinal) ||
            lower.Contains("rate limit", StringComparison.Ordinal) ||
            lower.Contains("rate-limit", StringComparison.Ordinal) ||
            lower.Contains("quota", StringComparison.Ordinal) ||
            lower.Contains("throttle", StringComparison.Ordinal) ||
            lower.Contains("too many requests", StringComparison.Ordinal))
        {
            return new ContactProviderWritebackRecovery(
                "Contact provider sync paused by provider",
                "Provider throttled contact writes. Wait for the provider retry window, then use Confirm Sync again.",
                true);
        }

        if (lower.Contains("409", StringComparison.Ordinal) ||
            lower.Contains("412", StringComparison.Ordinal) ||
            lower.Contains("conflict", StringComparison.Ordinal) ||
            lower.Contains("etag", StringComparison.Ordinal) ||
            lower.Contains("precondition", StringComparison.Ordinal) ||
            lower.Contains("already exists", StringComparison.Ordinal))
        {
            return new ContactProviderWritebackRecovery(
                "Contact provider sync conflict",
                "Provider reports this contact changed or conflicts with another address-book card. Refresh contacts, review duplicates/conflicts, then confirm sync again after choosing the correct survivor.",
                false);
        }

        if (lower.Contains("timeout", StringComparison.Ordinal) ||
            lower.Contains("timed out", StringComparison.Ordinal) ||
            lower.Contains("network", StringComparison.Ordinal) ||
            lower.Contains("temporarily", StringComparison.Ordinal) ||
            lower.Contains("503", StringComparison.Ordinal) ||
            lower.Contains("502", StringComparison.Ordinal) ||
            lower.Contains("504", StringComparison.Ordinal))
        {
            return new ContactProviderWritebackRecovery(
                "Contact provider sync can retry",
                "Tapal kept the local contact unchanged. Check connectivity, then use Confirm Sync again.",
                true);
        }

        return new ContactProviderWritebackRecovery(
            "Contact provider sync failed",
            "Review the provider message. If it looks transient, use Confirm Sync again; otherwise reconnect the account before retrying.",
            true);
    }

    private static string SanitizeProviderError(string message)
    {
        var trimmed = message.Trim();
        if (trimmed.Length <= 240)
        {
            return trimmed;
        }

        return trimmed[..240] + "...";
    }

    private static GmailAccountSettings ToGmailSettings(StoredImapSmtpAccount account) =>
        new(
            AccountId: account.AccountId,
            DisplayName: account.DisplayName,
            EmailAddress: account.EmailAddress,
            CredentialSecretName: account.SecretName,
            MaxMessagesPerLabel: Math.Clamp(account.MaxMessagesPerFolder, 25, 1000));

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
}

public sealed record ContactProviderWritebackRecovery(
    string StatusText,
    string RecoveryAction,
    bool CanRetry);
