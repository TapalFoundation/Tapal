using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Providers.Graph;

namespace Tapal.App.Services;

public sealed partial class AccountConfigurationStore : IGraphSelectedAccountAdmission
{
    public Task<ProviderAccountWriterLease> AcquireSelectedGraphAccountOwnerAsync(
        string accountId, CancellationToken cancellationToken) =>
        AcquireAccountSyncLeaseAsync(accountId, cancellationToken);

    public async Task<IDisposable> AdmitAndRetainSelectedGraphAccountAsync(
        GraphAccountSettings settings, ProviderAccountWriterLease owner,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(owner);
        var operation = owner.RetainOperation(Writer, settings.AccountId);
        try
        {
            await RequireSelectedGraphAccountAsync(settings, owner, cancellationToken);
            return operation;
        }
        catch
        {
            operation.Dispose();
            throw;
        }
    }

    public Task RequireExactSelectedGraphQueuePrincipalAsync(
        GraphAccountSettings settings, IQueueCreationIdentityAdmission admission,
        CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => RequireExactSelectedGraphQueuePrincipalAsyncProfileDocumentCore1(settings, admission, cancellationToken), cancellationToken);

    private async Task RequireExactSelectedGraphQueuePrincipalAsyncProfileDocumentCore1(
        GraphAccountSettings settings, IQueueCreationIdentityAdmission admission,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(admission);
        if (admission is not CurrentQueueAdmission current)
            throw new InvalidOperationException("The Microsoft queue admission is not issuer-owned.");
        using var operation = current.RetainOperation(this, Writer, settings.AccountId);
        if (current.Identity != GraphMailSyncService.CreateOfflineQueueCreationIdentity(settings))
            throw new InvalidOperationException("The Microsoft queue identity changed before its first write.");
        var configured = (await ListAsync(cancellationToken))
            .Where(account => string.Equals(account.AccountId, settings.AccountId, StringComparison.Ordinal))
            .Take(2).ToArray();
        if (configured.Length != 1 ||
            configured[0].ProviderProfileId != GraphProvider.Descriptor.Id ||
            configured[0].MicrosoftPrincipal != settings.MicrosoftPrincipal ||
            !string.Equals(configured[0].SecretName, settings.CredentialSecretName,
                StringComparison.Ordinal) ||
            !string.Equals(configured[0].WriterGeneration, settings.WriterGeneration,
                StringComparison.Ordinal))
            throw new InvalidOperationException("The Microsoft queue principal is no longer the selected account.");
    }

    private async Task RequireSelectedGraphAccountAsync(
        GraphAccountSettings settings, ProviderAccountWriterLease owner,
        CancellationToken cancellationToken)
    {
        owner.RequireRetainedOperation(Writer, settings.AccountId);
        var localStore = writerStore;
        if (LegacySampleMailboxIdentity.IsReservedAccountId(settings.AccountId) ||
            !QueueReferenceText(settings.AccountId) ||
            !QueueReferenceText(settings.CredentialSecretName) ||
            !CanonicalQueueGeneration(settings.WriterGeneration) ||
            localStore is not IRestoredAccountReservationStore reservations)
            throw new InvalidOperationException("The selected Microsoft account connection is unavailable.");

        var identity = GraphMailSyncService.CreateOfflineQueueCreationIdentity(settings);
        await RequireNoSqlRemovalIntentAsync(settings.AccountId, cancellationToken);
        if (await reservations.ObserveRestoredAccountReservationAsync(
                settings.AccountId, cancellationToken) is not null)
            throw new InvalidOperationException("A restored-account reservation holds Microsoft account work.");

        var configured = (await ListAsync(cancellationToken))
            .Where(account => string.Equals(account.AccountId, settings.AccountId, StringComparison.Ordinal))
            .Take(2).ToArray();
        if (configured.Length != 1 ||
            configured[0].ProviderProfileId != GraphProvider.Descriptor.Id ||
            configured[0].AuthenticationKind != MailAuthenticationKind.OAuth2Bearer ||
            IsConnectionVerificationHeld(configured[0]) ||
            configured[0].SyncPolicy?.IsEnabled == false ||
            configured[0].MicrosoftPrincipal != settings.MicrosoftPrincipal ||
            !string.Equals(configured[0].SecretName, settings.CredentialSecretName, StringComparison.Ordinal) ||
            !string.Equals(configured[0].WriterGeneration, settings.WriterGeneration, StringComparison.Ordinal) ||
            !string.Equals(configured[0].DisplayName, settings.DisplayName, StringComparison.Ordinal) ||
            settings.MaxMessagesPerFolder != Math.Clamp(
                (configured[0].SyncPolicy ?? ProductionDefaults.DefaultSyncPolicy).HeaderBatchSize, 25, 1000))
            throw new InvalidOperationException("The selected Microsoft account connection has changed or is held.");

        var current = configured[0];
        var currentIdentity = GraphMailSyncService.CreateOfflineQueueCreationIdentity(
            new GraphAccountSettings(current.AccountId, current.DisplayName,
                current.EmailAddress, current.SecretName)
            {
                AccountIncarnationId = current.AccountIncarnationId,
                MicrosoftPrincipal = current.MicrosoftPrincipal,
                WriterGeneration = current.WriterGeneration
            });
        if (currentIdentity != identity)
            throw new InvalidOperationException("The selected Microsoft account lifetime has changed.");

        var local = (await localStore.ListAccountsAsync(cancellationToken))
            .Where(account => string.Equals(account.Id, settings.AccountId, StringComparison.Ordinal))
            .Take(2).ToArray();
        if (local.Length == 0)
        {
            // Initial sync is the only supported case without a local row. The
            // fresh provisioning scope is tied to this exact retained writer.
            if (!provisioning.TryGetValue(owner, out var initial) ||
                !SameWriterConnection(initial, current) ||
                initial.AccountIncarnationId != current.AccountIncarnationId ||
                initial.WriterGeneration != current.WriterGeneration)
                throw new InvalidOperationException("Microsoft account work requires an existing local account or fresh provisioning scope.");
        }
        else if (local.Length != 1 || !local[0].IsEnabled ||
            local[0].ProviderKind != MailProviderKind.MicrosoftGraph ||
            !string.Equals(local[0].PrimaryAddress, identity.PrimaryAddress, StringComparison.Ordinal) ||
            !string.Equals(local[0].AccountIncarnationId, identity.AccountIncarnationId, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("The selected Microsoft account is not the enabled local lifetime.");
        }
    }
}
