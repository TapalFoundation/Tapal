using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Platform;
using Tapal.Providers.Gmail;
using Tapal.Providers.Graph;

namespace Tapal.App.Services;

public interface IContactProviderWritebackService
{
    Task<ContactProviderWritebackResult> UpsertContactAsync(
        Contact contact,
        StoredImapSmtpAccount account,
        CancellationToken cancellationToken);

    Task<ContactProviderImportResult> ImportMissingGmailContactsAsync(
        StoredImapSmtpAccount account,
        CancellationToken cancellationToken) =>
        Task.FromResult(new ContactProviderImportResult(false, 0, 0,
            "Gmail contact import unavailable", "This contact service has no complete, principal-bound import capability."));

    Task<ContactProviderImportResult> ImportMissingGmailContactsAsync(
        StoredImapSmtpAccount account,
        IProgress<GmailContactImportProgress>? progress,
        CancellationToken cancellationToken) =>
        ImportMissingGmailContactsAsync(account, cancellationToken);
}

public sealed record ContactProviderImportResult(
    bool Succeeded,
    int Inserted,
    int AlreadyPresent,
    string StatusText,
    string Detail);

public sealed record ContactProviderWritebackResult(
    bool Succeeded,
    string StatusText,
    string Detail,
    string RecoveryAction,
    bool CanRetry)
{
    public bool CreateOutcomeUncertain { get; init; }
}

public sealed class ContactProviderWritebackService : IContactProviderWritebackService
{
    private readonly GmailPersonalInformationSyncService gmailService;
    private readonly GraphPersonalInformationSyncService graphService;
    private readonly AccountConfigurationStore? configurationStore;
    private readonly ILocalMailStore? localStore;

    public ContactProviderWritebackService(
        GmailPersonalInformationSyncService gmailService,
        GraphPersonalInformationSyncService graphService,
        AccountConfigurationStore? configurationStore = null,
        ILocalMailStore? localStore = null)
    {
        this.gmailService = gmailService;
        this.graphService = graphService;
        this.configurationStore = configurationStore;
        this.localStore = localStore;
    }

    public Task<ContactProviderImportResult> ImportMissingGmailContactsAsync(
        StoredImapSmtpAccount account,
        CancellationToken cancellationToken) =>
        ImportMissingGmailContactsAsync(account, null, cancellationToken);

    public async Task<ContactProviderImportResult> ImportMissingGmailContactsAsync(
        StoredImapSmtpAccount account,
        IProgress<GmailContactImportProgress>? progress,
        CancellationToken cancellationToken)
    {
        if (LegacySampleMailboxIdentity.IsReservedAccountId(account.AccountId))
            return GmailImportHold("This account ID needs legacy sample review before contact import.");
        if (configurationStore is null || localStore is null ||
            account.ProviderProfileId != GmailProvider.Descriptor.Id ||
            account.AuthenticationKind != MailAuthenticationKind.OAuth2Bearer ||
            account.GooglePrincipal?.IsValid != true || account.AccountIncarnationId is null ||
            AccountConfigurationStore.IsConnectionVerificationHeld(account))
            return GmailImportHold("The selected account has no verified Gmail subject and local account incarnation.");
        if (account.SyncPolicy?.IsEnabled == false)
            return GmailImportHold("This Gmail account is paused. Resume it before importing contacts.");
        if (HostOAuthInteractiveCapability.IsMobileUnavailable)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return new ContactProviderImportResult(false, 0, 0,
                "Gmail contact import unavailable on this mobile build",
                HostOAuthInteractiveCapability.MobileProviderAccessUnavailableMessage +
                " No Google contact request was sent and no local card was imported.");
        }
        var owner = configurationStore.TryAcquireAccountSyncLease(account.AccountId);
        if (owner is null)
            return GmailImportHold("Another account operation is in progress. Try again after it settles.");
        await using (owner)
        {
            try
            {
                progress?.Report(new GmailContactImportProgress(GmailContactImportPhase.Verifying));
                var current = (await configurationStore.ListAsync(cancellationToken))
                    .SingleOrDefault(item => item.AccountId == account.AccountId);
                if (current is null || !SameGmailConnection(account, current) ||
                    AccountConfigurationStore.IsConnectionVerificationHeld(current))
                    return GmailImportHold("The Gmail connection changed before the contact read.");
                if (current.SyncPolicy?.IsEnabled == false)
                    return GmailImportHold("This Gmail account is paused. Resume it before importing contacts.");
                var localAccount = (await localStore.ListAccountsAsync(cancellationToken))
                    .SingleOrDefault(item => item.Id == account.AccountId);
                if (localAccount?.ProviderKind != MailProviderKind.Gmail || !localAccount.IsEnabled ||
                    localAccount.AccountIncarnationId != current.AccountIncarnationId ||
                    localAccount.PrimaryAddress != current.EmailAddress)
                    return GmailImportHold("The local Gmail account does not match the reviewed connection.");
                var imported = await gmailService.ImportMissingContactsAsync(
                    ToGmailSettings(current), owner, configurationStore.Writer, progress, cancellationToken);
                return new ContactProviderImportResult(true, imported.Inserted, imported.AlreadyPresent,
                    "Missing Gmail contacts imported",
                    $"Added {imported.Inserted} missing card(s); kept {imported.AlreadyPresent} existing card(s) and local edits unchanged. Google deletions and calendar data were not applied.");
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                return GmailImportHold(
                    "The complete Google read or local commit could not be confirmed. Reload local Contacts and review any conflicting cards before trying again.");
            }
        }
    }

    private static ContactProviderImportResult GmailImportHold(string detail) =>
        new(false, 0, 0, "Gmail contact import held", detail);

    public async Task<ContactProviderWritebackResult> UpsertContactAsync(
        Contact contact,
        StoredImapSmtpAccount account,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(contact);
        ArgumentNullException.ThrowIfNull(account);
        if (LegacySamplePimIdentity.IsContactCandidate(contact) ||
            LegacySampleMailboxIdentity.IsReservedAccountId(account.AccountId))
            return LegacySampleContactHold();
        if (account.AuthenticationKind != MailAuthenticationKind.OAuth2Bearer)
        {
            return new ContactProviderWritebackResult(
                false,
                "Contact provider sync blocked",
                $"{account.DisplayName} is not connected through native OAuth.",
                "Reconnect this account with native OAuth in Settings > Accounts, then review contact sync again.",
                false);
        }

        if (string.IsNullOrWhiteSpace(account.AccountId) ||
            contact.SourceAccountId is { } sourceAccountId &&
            !string.Equals(sourceAccountId, account.AccountId, StringComparison.Ordinal))
        {
            return new ContactProviderWritebackResult(
                false,
                "Contact provider sync blocked",
                "This provider-linked contact is not bound to the selected account.",
                "Refresh the contact and choose its source account before confirming provider sync.",
                false);
        }

        try
        {
            if (account.ProviderProfileId == GmailProvider.Descriptor.Id)
            {
                if (configurationStore is null || localStore is null ||
                    account.GooglePrincipal?.IsValid != true || account.AccountIncarnationId is null ||
                    AccountConfigurationStore.IsConnectionVerificationHeld(account))
                    return GmailPrincipalHold();
                if (HostOAuthInteractiveCapability.IsMobileUnavailable)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    return new ContactProviderWritebackResult(false,
                        "Gmail contact sync unavailable on this mobile build",
                        HostOAuthInteractiveCapability.MobileProviderAccessUnavailableMessage +
                        " No Google contact write was sent and the local card was unchanged.",
                        "Use Tapal on a supported desktop host until mobile provider access is available.",
                        false);
                }
                var owner = configurationStore.TryAcquireAccountSyncLease(account.AccountId);
                if (owner is null)
                    return new ContactProviderWritebackResult(false, "Gmail contact sync is busy",
                        "Another account operation is in progress. No provider contact request was sent.",
                        "Wait for the account operation to settle, then refresh and confirm again.", true);
                await using (owner)
                {
                    var currentAccount = (await configurationStore.ListAsync(cancellationToken))
                        .SingleOrDefault(item => item.AccountId == account.AccountId);
                    if (currentAccount is null || !SameGmailConnection(account, currentAccount) ||
                        AccountConfigurationStore.IsConnectionVerificationHeld(currentAccount))
                        return GmailPrincipalHold();
                    if (currentAccount.SyncPolicy?.IsEnabled == false)
                        return GmailPausedHold();
                    var localAccount = (await localStore.ListAccountsAsync(cancellationToken))
                        .SingleOrDefault(item => item.Id == account.AccountId);
                    if (localAccount?.ProviderKind != MailProviderKind.Gmail ||
                        localAccount.AccountIncarnationId != currentAccount.AccountIncarnationId ||
                        localAccount.PrimaryAddress != currentAccount.EmailAddress)
                        return GmailPrincipalHold();
                    if (!localAccount.IsEnabled)
                        return GmailPausedHold();
                    var currentContact = await localStore.ReadContactAsync(contact.Id, cancellationToken);
                    if (currentContact is null || LegacySamplePimIdentity.IsContactCandidate(currentContact) ||
                        currentContact.ExternalUid != contact.ExternalUid ||
                        currentContact.SourceAccountId != contact.SourceAccountId ||
                        currentContact.ProviderPrincipalWitness != contact.ProviderPrincipalWitness)
                        return GmailPrincipalHold();
                    if (!string.IsNullOrWhiteSpace(contact.ExternalUid) &&
                        !GmailWitnessMatches(contact, currentAccount))
                        return GmailPrincipalHold();
                    var selection = await configurationStore.IssueSelectedGmailContactWriteAdmissionAsync(
                        ToGmailSettings(currentAccount), owner, cancellationToken);
                    await gmailService.UpsertContactAsync(selection, contact, cancellationToken);
                }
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
        catch (LegacySamplePimContactHoldException)
        {
            return LegacySampleContactHold();
        }
        catch (GmailContactPreDispatchHoldException)
        {
            return new ContactProviderWritebackResult(false, "Gmail contact sync held",
                "The selected local contact has conflicting or unverified provider custody. No Google contact write was sent.",
                "Refresh the contact and its source account before reviewing provider sync again.", false);
        }
        catch (GmailContactAcknowledgementHoldException)
        {
            return new ContactProviderWritebackResult(false, "Gmail contact outcome needs review",
                "Google may have accepted the contact write, but its resource response or the reviewed local row could not be acknowledged.",
                "Check this card in Google Contacts and reconcile it with the local card before trying another write.", false)
            { CreateOutcomeUncertain = string.IsNullOrWhiteSpace(contact.ExternalUid) };
        }
        catch (GraphContactMutationHeldException)
        {
            return new ContactProviderWritebackResult(false, "Microsoft Graph contact changes held",
                "This Graph contact has no admitted tenant/user and provider-resource write witness. No Graph contact mutation was sent.",
                "Keep this contact local until principal-bound Graph contact writeback is available.", false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // A provider timeout can arrive after either create or update was accepted.
            // Caller-requested cancellation still propagates; it needs a durable dispatch protocol.
            if (string.IsNullOrWhiteSpace(contact.ExternalUid)) return UncertainCreateResult();
            if (account.ProviderProfileId == GmailProvider.Descriptor.Id)
                return UncertainGmailLinkedUpdateResult();
            throw;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            if (string.IsNullOrWhiteSpace(contact.ExternalUid))
            {
                return UncertainCreateResult();
            }

            if (account.ProviderProfileId == GmailProvider.Descriptor.Id)
                return UncertainGmailLinkedUpdateResult();

            var recovery = ClassifyRecovery(exception.Message);
            return new ContactProviderWritebackResult(
                false,
                recovery.StatusText,
                "Tapal could not verify the provider contact outcome.",
                recovery.RecoveryAction,
                recovery.CanRetry);
        }
    }

    private static ContactProviderWritebackResult UncertainCreateResult() =>
        new(
            false,
            "Contact provider create needs review",
            "Tapal could not verify the provider contact outcome.",
            "Refresh provider contacts and reconcile this card before confirming another create request. The prior request may have succeeded.",
            false)
        {
            CreateOutcomeUncertain = true
        };

    private static ContactProviderWritebackResult UncertainGmailLinkedUpdateResult() =>
        new(false, "Gmail contact outcome needs review",
            "The linked-contact update was not acknowledged; provider dispatch may or may not have occurred.",
            "Check this card in Google Contacts and reconcile it with the local card before confirming another write.",
            false);

    private static ContactProviderWritebackResult LegacySampleContactHold() =>
        new(false, "Contact needs legacy sample review",
            "This contact or account identity is reserved for review. No provider contact request was sent.",
            "Review the stored card and account ownership before confirming provider sync.", false);

    private static ContactProviderWritebackResult GmailPrincipalHold() =>
        new(false, "Gmail linked contact needs review",
            "The current Gmail account, local card, and stable Google subject could not be matched before provider dispatch.",
            "Refresh the account and contact from the verified Google sign-in before confirming provider sync.", false);

    private static ContactProviderWritebackResult GmailPausedHold() =>
        new(false, "Gmail contact sync paused",
            "This Gmail account is paused. No provider contact request was sent.",
            "Resume the account, then review this contact and confirm again.", false);

    private static bool SameGmailConnection(StoredImapSmtpAccount reviewed, StoredImapSmtpAccount current) =>
        current.ProviderProfileId == GmailProvider.Descriptor.Id &&
        current.AuthenticationKind == MailAuthenticationKind.OAuth2Bearer &&
        current.AccountId == reviewed.AccountId && current.EmailAddress == reviewed.EmailAddress &&
        current.SecretName == reviewed.SecretName &&
        current.WriterGeneration == reviewed.WriterGeneration &&
        current.AccountIncarnationId == reviewed.AccountIncarnationId &&
        current.GooglePrincipal?.IsValid == true && current.GooglePrincipal == reviewed.GooglePrincipal;

    private static bool GmailWitnessMatches(Contact contact, StoredImapSmtpAccount account) =>
        contact.ProviderPrincipalWitness is { } witness && witness.IsValidFor(contact) &&
        witness.AccountId == account.AccountId &&
        witness.AccountIncarnationId == account.AccountIncarnationId &&
        witness.Issuer == account.GooglePrincipal?.Issuer &&
        witness.Subject == account.GooglePrincipal.Subject;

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
            "Review the sync status. If the failure looks transient, use Confirm Sync again; otherwise reconnect the account before retrying.",
            true);
    }

    private static GmailAccountSettings ToGmailSettings(StoredImapSmtpAccount account) =>
        new(
            AccountId: account.AccountId,
            DisplayName: account.DisplayName,
            EmailAddress: account.EmailAddress,
            CredentialSecretName: account.SecretName,
            MaxMessagesPerLabel: Math.Clamp(account.MaxMessagesPerFolder, 25, 500))
        {
            AccountIncarnationId = account.AccountIncarnationId,
            GooglePrincipal = account.GooglePrincipal,
            WriterGeneration = account.WriterGeneration
        };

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
}

public sealed record ContactProviderWritebackRecovery(
    string StatusText,
    string RecoveryAction,
    bool CanRetry);
