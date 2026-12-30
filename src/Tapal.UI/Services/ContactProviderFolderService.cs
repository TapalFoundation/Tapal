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
    IReadOnlyList<ContactProviderFolderOption> Options)
{
    /// <summary>Present only after a complete inventory under an observed Graph principal.</summary>
    public ContactProviderFolderListingReceipt? ListingReceipt { get; init; }
}

/// <summary>One local Graph folder inventory, bound to the admitted account generation.</summary>
public sealed record ContactProviderFolderListingReceipt(
    Guid ListingId,
    string AccountId,
    string WriterGeneration,
    string AccountIncarnationId,
    MicrosoftOAuthPrincipal MicrosoftPrincipal,
    string EmailAddress,
    string SecretName)
{
    public bool MatchesCurrentAccount(StoredImapSmtpAccount account) =>
        ListingId != Guid.Empty &&
        !string.IsNullOrWhiteSpace(WriterGeneration) &&
        !string.IsNullOrWhiteSpace(AccountIncarnationId) &&
        MicrosoftPrincipal is not null &&
        account.ProviderProfileId == GraphProvider.Descriptor.Id &&
        account.AuthenticationKind == MailAuthenticationKind.OAuth2Bearer &&
        !account.RequiresConnectionVerification &&
        string.Equals(account.AccountId, AccountId, StringComparison.Ordinal) &&
        string.Equals(account.WriterGeneration, WriterGeneration, StringComparison.Ordinal) &&
        string.Equals(account.AccountIncarnationId, AccountIncarnationId, StringComparison.Ordinal) &&
        account.MicrosoftPrincipal == MicrosoftPrincipal &&
        string.Equals(account.EmailAddress, EmailAddress, StringComparison.Ordinal) &&
        string.Equals(account.SecretName, SecretName, StringComparison.Ordinal);
}

public sealed record ContactProviderFolderOption(
    string Mode,
    string Label,
    string Detail,
    string? FolderId,
    string? DisplayName)
{
    /// <summary>Null for a static or saved-preference option that was not freshly listed.</summary>
    public ContactProviderFolderListingReceipt? ListingReceipt { get; init; }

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

        var principal = account.MicrosoftPrincipal;
        var identityObserver = graphClient as IGraphMailboxIdentityObservationClient;
        var tenantObserver = graphClient as IGraphTenantUserObservationClient;
        if (account.RequiresConnectionVerification ||
            !Guid.TryParseExact(account.WriterGeneration, "N", out var writerGeneration) ||
            writerGeneration == Guid.Empty ||
            !Guid.TryParseExact(account.AccountIncarnationId, "N", out var accountIncarnation) ||
            accountIncarnation == Guid.Empty ||
            principal is null ||
            !Guid.TryParseExact(principal.TenantId, "D", out var savedTenant) ||
            savedTenant == Guid.Empty ||
            !string.Equals(principal.TenantId, savedTenant.ToString("D"), StringComparison.Ordinal) ||
            !Guid.TryParseExact(principal.UserObjectId, "D", out var savedUser) ||
            savedUser == Guid.Empty ||
            !string.Equals(principal.UserObjectId, savedUser.ToString("D"), StringComparison.Ordinal) ||
            !string.Equals(principal.Issuer,
                $"https://login.microsoftonline.com/{savedTenant:D}/v2.0",
                StringComparison.Ordinal) ||
            identityObserver is null || tenantObserver is null)
        {
            return new ContactProviderFolderOptionsResult(
                false,
                "Contact folder identity needs review",
                "Tapal cannot verify this Microsoft account's current principal and connection generation for folder discovery.",
                "Reconnect or verify this account in Settings > Accounts, then refresh contact folders.",
                []);
        }

        string? token;
        try
        {
            HostOAuthInteractiveCapability.RequireProviderAccess(cancellationToken);
            token = oauthAccessTokenProvider is null
                ? await secretStore.ReadAsync(account.SecretName, cancellationToken)
                : await oauthAccessTokenProvider.GetAccessTokenAsync(
                    account.ProviderProfileId,
                    account.SecretName,
                    cancellationToken);
        }
        catch (MobileOAuthProviderUnavailableException) when (HostOAuthInteractiveCapability.IsMobileUnavailable)
        {
            return new ContactProviderFolderOptionsResult(
                false,
                "Contact folders unavailable on this mobile build",
                HostOAuthInteractiveCapability.MobileProviderAccessUnavailableMessage,
                "Use Tapal on a supported desktop host until mobile provider access is available.",
                []);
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
            // One access token is used for mailbox, tenant/user, and folder
            // observations. A configured principal alone is not proof that a
            // refreshed credential still belongs to it.
            var identity = await identityObserver.ObserveCurrentMailboxIdentityAsync(token, cancellationToken);
            if (identity.Outcome != GraphMailboxIdentityObservationOutcome.Observed ||
                identity.Issue != GraphMailboxIdentityObservationIssue.None ||
                !string.Equals(identity.ProviderUserId, principal.UserObjectId,
                    StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(identity.Mail, account.EmailAddress, StringComparison.Ordinal))
            {
                return new ContactProviderFolderOptionsResult(
                    false,
                    "Contact folder identity changed",
                    "The current Microsoft credential could not be paired with this account's saved principal.",
                    "Reconnect or verify this account, then refresh contact folders before choosing one.",
                    []);
            }

            // A mailbox /me result alone does not attest the tenant of this
            // token. Use the same immutable token for the bounded tenant/user
            // observation before listing folders or minting a receipt.
            var tenantUser = await tenantObserver.ObserveTenantUserAsync(token, cancellationToken);
            if (!tenantUser.IsObserved ||
                !string.Equals(tenantUser.TenantId, savedTenant.ToString("D"), StringComparison.Ordinal) ||
                !string.Equals(tenantUser.UserObjectId, savedUser.ToString("D"), StringComparison.Ordinal))
            {
                return new ContactProviderFolderOptionsResult(
                    false,
                    "Contact folder tenant needs review",
                    "The current Microsoft credential could not be paired with this account's saved tenant and user.",
                    "Reconnect or verify this account, then refresh named contact folders before choosing one.",
                    []);
            }

            var folders = await graphClient.ListContactFoldersAsync(
                ToGraphSettings(account),
                token,
                cancellationToken);
            var receipt = new ContactProviderFolderListingReceipt(
                Guid.NewGuid(), account.AccountId, account.WriterGeneration!,
                account.AccountIncarnationId!, principal,
                account.EmailAddress, account.SecretName);
            var options = new List<ContactProviderFolderOption> { GraphAllFoldersOption(receipt) };
            options.AddRange(folders
                .OrderBy(folder => folder.DisplayName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(folder => folder.Id, StringComparer.Ordinal)
                .Select(folder => new ContactProviderFolderOption(
                    ProviderContactFolderSelection.SpecificFolderMode,
                    folder.DisplayName,
                    $"Named top-level Microsoft folder: {folder.DisplayName}. Only an explicit selected-folder request reads it; provider contact writes remain held.",
                    folder.Id,
                    folder.DisplayName)
                {
                    ListingReceipt = receipt
                }));

            return new ContactProviderFolderOptionsResult(
                true,
                "Contact folders refreshed",
                $"{options.Count.ToString(CultureInfo.InvariantCulture)} contact folder option(s) are available for {account.DisplayName}.",
                "Choose one named top-level folder to prepare an explicit selected-folder read. All folders does not authorize that route.",
                options)
            {
                ListingReceipt = receipt
            };
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            var recovery = ClassifyRecovery(exception.Message);
            return new ContactProviderFolderOptionsResult(
                false,
                recovery.StatusText,
                "Tapal could not confirm the current provider contact folders.",
                recovery.RecoveryAction,
                []);
        }
    }

    public static ContactProviderFolderOption GraphAllFoldersOption(
        ContactProviderFolderListingReceipt? listingReceipt = null) =>
        new(
            ProviderContactFolderSelection.AllFoldersMode,
            "All Graph contact folders",
            "All Microsoft Graph contact folders. This choice does not authorize the selected named-folder read path or provider contact creation.",
            null,
            "All contact folders")
        {
            ListingReceipt = listingReceipt
        };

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
                : null)
        {
            AccountIncarnationId = account.AccountIncarnationId,
            MicrosoftPrincipal = account.MicrosoftPrincipal,
            WriterGeneration = account.WriterGeneration
        };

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

}

public sealed record ContactProviderFolderRecovery(
    string StatusText,
    string RecoveryAction);
