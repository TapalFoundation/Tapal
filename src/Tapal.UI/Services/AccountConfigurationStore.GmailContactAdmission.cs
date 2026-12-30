using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Providers.Gmail;

namespace Tapal.App.Services;

public sealed partial class AccountConfigurationStore : IGmailSelectedContactWriteIssuer
{
    public Task<GmailSelectedContactWriteAdmission> IssueSelectedGmailContactWriteAdmissionAsync(
        GmailAccountSettings reviewed,
        ProviderAccountWriterLease owner,
        CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => IssueSelectedGmailContactWriteAdmissionAsyncProfileDocumentCore1(reviewed, owner, cancellationToken), cancellationToken);

    private async Task<GmailSelectedContactWriteAdmission> IssueSelectedGmailContactWriteAdmissionAsyncProfileDocumentCore1(
        GmailAccountSettings reviewed,
        ProviderAccountWriterLease owner,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(reviewed);
        ArgumentNullException.ThrowIfNull(owner);
        try
        {
            var writer = Writer;
            owner.RequireOwner(writer, reviewed.AccountId);
            var current = await RequireSameSelectedGmailContactConnectionAsync(
                reviewed, owner, cancellationToken);
            var selectedSettings = ToSelectedGmailContactSettings(current);
            // Capture the exact selected secret and writer generation, not a caller's
            // account ID alone. The callback runs again under the retained writer
            // immediately before each mutating Google People request.
            async Task RequireSameCurrentAsync(CancellationToken checkCancellationToken)
            {
                await RequireSameSelectedGmailContactConnectionAsync(
                    selectedSettings, owner, checkCancellationToken);
            }
            return new GmailSelectedContactWriteAdmission(
                this, selectedSettings, owner, writer, RequireSameCurrentAsync);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            throw new GmailContactPreDispatchHoldException();
        }
    }

    private async Task<StoredImapSmtpAccount> RequireSameSelectedGmailContactConnectionAsync(
        GmailAccountSettings selected,
        ProviderAccountWriterLease owner,
        CancellationToken cancellationToken)
    {
        owner.RequireOwner(Writer, selected.AccountId);
        if (LegacySampleMailboxIdentity.IsReservedAccountId(selected.AccountId) ||
            string.IsNullOrWhiteSpace(selected.CredentialSecretName) ||
            selected.GooglePrincipal?.IsValid != true ||
            !Guid.TryParseExact(selected.WriterGeneration, "N", out var generation) ||
            generation == Guid.Empty || selected.WriterGeneration != generation.ToString("N") ||
            !Guid.TryParseExact(selected.AccountIncarnationId, "N", out var incarnation) ||
            incarnation == Guid.Empty || selected.AccountIncarnationId != incarnation.ToString("N"))
            throw new GmailContactPreDispatchHoldException();
        var identity = await CaptureCurrentUnderOwnerAsync(
            selected.AccountId, owner, cancellationToken,
            selected.CredentialSecretName, selected.WriterGeneration);
        if (identity.ProviderKind != MailProviderKind.Gmail ||
            identity.AccountId != selected.AccountId ||
            identity.AccountIncarnationId != selected.AccountIncarnationId ||
            identity.PrimaryAddress != selected.EmailAddress ||
            identity.PrincipalIssuer != selected.GooglePrincipal.Issuer ||
            identity.PrincipalSubject != selected.GooglePrincipal.Subject)
            throw new GmailContactPreDispatchHoldException();
        var configured = (await ListAsync(cancellationToken))
            .Where(account => string.Equals(account.AccountId, selected.AccountId, StringComparison.Ordinal))
            .Take(2).ToArray();
        if (configured.Length != 1 ||
            configured[0].ProviderProfileId != GmailProvider.Descriptor.Id ||
            configured[0].AuthenticationKind != MailAuthenticationKind.OAuth2Bearer ||
            IsConnectionVerificationHeld(configured[0]) ||
            configured[0].SyncPolicy?.IsEnabled == false ||
            configured[0].PendingRemoval is not null ||
            configured[0].SecretName != selected.CredentialSecretName ||
            configured[0].WriterGeneration != selected.WriterGeneration ||
            configured[0].AccountIncarnationId != selected.AccountIncarnationId ||
            configured[0].GooglePrincipal != selected.GooglePrincipal ||
            configured[0].EmailAddress != selected.EmailAddress)
            throw new GmailContactPreDispatchHoldException();
        return configured[0];
    }

    private static GmailAccountSettings ToSelectedGmailContactSettings(StoredImapSmtpAccount current) =>
        new(current.AccountId, current.DisplayName, current.EmailAddress,
            current.SecretName, Math.Clamp(current.MaxMessagesPerFolder, 25, 500))
        {
            AccountIncarnationId = current.AccountIncarnationId,
            GooglePrincipal = current.GooglePrincipal,
            WriterGeneration = current.WriterGeneration
        };
}
