using Microsoft.Data.Sqlite;
using Tapal.Core.Domain;
using Tapal.Data.Store;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore : IContactProviderWritebackAdmissionStore
{
    private const string GraphGenericContactWriteHold =
        "This Graph contact has folder-scoped provider custody. Use a reviewed contact action; no contact was changed.";

    private static async Task RequireNoGraphContactClaimForGenericWriteAsync(
        SqliteConnection connection, SqliteTransaction transaction, string contactId,
        CancellationToken cancellationToken)
    {
        if (await ScalarAsync<long>(connection, """
                SELECT EXISTS(SELECT 1 FROM graph_contact_link_claims
                    WHERE contact_id=$contactId COLLATE BINARY);
                """, cancellationToken, transaction, ("$contactId", contactId)) != 0)
            throw new InvalidOperationException(GraphGenericContactWriteHold);
    }

    public async Task<bool> HasGraphContactClaimAsync(
        string contactId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(contactId);
        cancellationToken.ThrowIfCancellationRequested();
        var lease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical1 = RetainProfileSqlResource(lease);
        using var leaseExecution = profilePhysical1.EnterLifecycleExecution();
        try
        {
            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical2 = RetainProfileSqlResource(connection);
            try
            {
        return await ScalarAsync<long>(connection, """
            SELECT EXISTS(SELECT 1 FROM graph_contact_link_claims
                WHERE contact_id=$contactId COLLATE BINARY);
            """, cancellationToken, null, ("$contactId", contactId)) != 0;

            }
            catch (Exception profileBodyFailure)
            {profilePhysical2.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical1.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    public async Task<ContactFavoriteUpdateDisposition> SetContactFavoriteIfCurrentAsync(
        Contact expectedContact, bool isFavorite, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(expectedContact);
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(expectedContact.Id) ||
            expectedContact.Id.Length > 2048 ||
            expectedContact.IsFavorite == isFavorite ||
            (expectedContact.GraphClaimInstance is { } graph && !graph.Matches(expectedContact)) ||
            (expectedContact.ProviderPrincipalWitness is { } invalidWitness &&
             !invalidWitness.IsValidFor(expectedContact)))
            return ContactFavoriteUpdateDisposition.Held;

        // Capture the immutable identity fields before the first await. This
        // command changes no provider projection, link or source owner field.
        var id = expectedContact.Id;
        var sourceAccountId = expectedContact.SourceAccountId;
        var externalUid = expectedContact.ExternalUid;
        var witness = expectedContact.ProviderPrincipalWitness;
        var graphInstance = expectedContact.GraphClaimInstance?.InstanceId;
        var priorFavorite = expectedContact.IsFavorite ? 1 : 0;
        var nextFavorite = isFavorite ? 1 : 0;

        var lease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical3 = RetainProfileSqlResource(lease);
        using var leaseExecution = profilePhysical3.EnterLifecycleExecution();
        try
        {
            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical4 = RetainProfileSqlResource(connection);
            try
            {
                var transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: false));
                using var profilePhysical5 = RetainProfileSqlResourceSynchronously(transaction);
                try
                {
                    await RequireWritableLegacySampleContactTargetAsync(connection, transaction,
                        id, sourceAccountId, cancellationToken);

        var update = CreateCommand(connection, """
            UPDATE contacts SET is_favorite=$nextFavorite
            WHERE id=$id COLLATE BINARY
              AND typeof(is_favorite)='integer' AND is_favorite=$priorFavorite
              AND source_account_id IS $sourceAccountId COLLATE BINARY
              AND external_uid IS $externalUid COLLATE BINARY
              AND provider_witness_id IS $witnessId COLLATE BINARY
              AND provider_witness_account_id IS $witnessAccountId COLLATE BINARY
              AND provider_witness_incarnation_id IS $witnessIncarnationId COLLATE BINARY
              AND provider_witness_issuer IS $witnessIssuer COLLATE BINARY
              AND provider_witness_subject IS $witnessSubject COLLATE BINARY
              AND provider_witness_resource_id IS $witnessResourceId COLLATE BINARY
              AND (($graphInstance IS NULL AND NOT EXISTS(
                    SELECT 1 FROM graph_contact_link_claims claim
                    WHERE claim.contact_id=contacts.id COLLATE BINARY))
                OR ($graphInstance IS NOT NULL AND EXISTS(
                    SELECT 1 FROM graph_contact_link_claims claim
                    WHERE claim.contact_id=contacts.id COLLATE BINARY
                      AND claim.account_id IS $sourceAccountId COLLATE BINARY
                      AND claim.claim_instance_id=$graphInstance COLLATE BINARY)));
            """, transaction);
                    await using var profilePhysical6 = RetainProfileSqlResource(update);
                    try
                    {
                        AddParameter(update, "$id", id);
                        AddParameter(update, "$priorFavorite", priorFavorite);
                        AddParameter(update, "$nextFavorite", nextFavorite);
                        AddParameter(update, "$sourceAccountId", sourceAccountId);
                        AddParameter(update, "$externalUid", externalUid);
                        AddParameter(update, "$witnessId", witness?.ProviderId);
                        AddParameter(update, "$witnessAccountId", witness?.AccountId);
                        AddParameter(update, "$witnessIncarnationId", witness?.AccountIncarnationId);
                        AddParameter(update, "$witnessIssuer", witness?.Issuer);
                        AddParameter(update, "$witnessSubject", witness?.Subject);
                        AddParameter(update, "$witnessResourceId", witness?.ResourceId);
                        AddParameter(update, "$graphInstance", graphInstance);
                        if (await update.ExecuteNonQueryAsync(cancellationToken) != 1)
                            return ContactFavoriteUpdateDisposition.Stale;
                        await transaction.CommitAsync(cancellationToken);
                        return ContactFavoriteUpdateDisposition.Applied;

                    }
                    catch (Exception profileBodyFailure)
                    {profilePhysical6.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

                }
                catch (Exception profileBodyFailure)
                {profilePhysical5.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

            }
            catch (Exception profileBodyFailure)
            {profilePhysical4.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical3.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }
}
