using Tapal.Data.Store;
using Tapal.Providers.Gmail;

namespace Tapal.App.Services;

public sealed partial class AccountConfigurationStore : IGmailSelectedPimSyncIssuer
{
    public Task<GmailSelectedPimSyncAdmission> IssueSelectedGmailPimSyncAdmissionAsync(
        string accountId,
        ProviderAccountWriterLease owner,
        CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => IssueSelectedGmailPimSyncAdmissionAsyncProfileDocumentCore1(accountId, owner, cancellationToken), cancellationToken);

    private async Task<GmailSelectedPimSyncAdmission> IssueSelectedGmailPimSyncAdmissionAsyncProfileDocumentCore1(
        string accountId,
        ProviderAccountWriterLease owner,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        ArgumentNullException.ThrowIfNull(owner);
        try
        {
            var writer = Writer;
            owner.RequireOwner(writer, accountId);
            var matches = (await ListAsync(cancellationToken))
                .Where(account => string.Equals(account.AccountId, accountId, StringComparison.Ordinal))
                .Take(2).ToArray();
            if (matches.Length != 1)
                throw new GmailPimSelectionHoldException();
            var reviewed = ToSelectedGmailContactSettings(matches[0]);
            await RequireSameSelectedGmailContactConnectionAsync(reviewed, owner, cancellationToken);
            async Task RequireCurrentAsync(CancellationToken checkCancellationToken)
            {
                await RequireSameSelectedGmailContactConnectionAsync(
                    reviewed, owner, checkCancellationToken);
            }
            return new GmailSelectedPimSyncAdmission(
                this, reviewed, owner, writer, RequireCurrentAsync);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            throw new GmailPimSelectionHoldException();
        }
    }
}
