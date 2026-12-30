using Microsoft.Data.Sqlite;
using Tapal.Core.Domain;
using Tapal.Data.Store;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore : IProviderContactAcknowledgementStore
{
    public async Task<bool> TryAcknowledgeProviderContactAsync(
        Contact expected, Contact updated, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(updated);
        if (LegacySamplePimIdentity.IsContactCandidate(expected) ||
            LegacySamplePimIdentity.IsContactCandidate(updated))
            return false;
        if (expected.Id != updated.Id || updated.ProviderPrincipalWitness is not { } witness ||
            !witness.IsValidFor(updated))
            throw new InvalidOperationException("A provider contact acknowledgement requires the exact local card and a valid principal witness.");
        if (expected.ProviderPrincipalWitness is { } oldWitness && !oldWitness.IsValidFor(expected))
            throw new InvalidOperationException("The reviewed contact witness is invalid.");
        if (expected.ProviderPrincipalWitness is { } linkedWitness && linkedWitness != witness)
            throw new InvalidOperationException("A linked provider contact cannot change its principal witness during acknowledgement.");

        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical1 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical1.EnterLifecycleExecution();
        try
        {
            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical2 = RetainProfileSqlResource(connection);
            try
            {
                var transaction = await AcquireProfileSqlPhysicalResourceAsync(async () => await connection.BeginTransactionAsync(cancellationToken));
                await using var profilePhysical3 = RetainProfileSqlResource(transaction);
                try
                {
                    await RequireNoGraphContactClaimForGenericWriteAsync(connection,
                        (SqliteTransaction)transaction, expected.Id, cancellationToken);
        var command = CreateCommand(connection, """
            UPDATE contacts SET
                display_name = $nextDisplayName, email_json = $nextEmailJson,
                organization = $nextOrganization, notes = $nextNotes,
                is_favorite = $nextFavorite, external_uid = $nextExternalUid,
                photo_uri = $nextPhotoUri, source_account_id = $nextSourceAccountId,
                provider_witness_id = $nextWitnessId,
                provider_witness_account_id = $nextWitnessAccountId,
                provider_witness_incarnation_id = $nextWitnessIncarnationId,
                provider_witness_issuer = $nextWitnessIssuer,
                provider_witness_subject = $nextWitnessSubject,
                provider_witness_resource_id = $nextWitnessResourceId
            WHERE id = $id
              AND display_name IS $displayName AND email_json IS $emailJson
              AND organization IS $organization AND notes IS $notes
              AND is_favorite IS $favorite AND external_uid IS $externalUid
              AND photo_uri IS $photoUri AND source_account_id IS $sourceAccountId
              AND provider_witness_id IS $witnessId
              AND provider_witness_account_id IS $witnessAccountId
              AND provider_witness_incarnation_id IS $witnessIncarnationId
              AND provider_witness_issuer IS $witnessIssuer
              AND provider_witness_subject IS $witnessSubject
              AND provider_witness_resource_id IS $witnessResourceId;
            """, (SqliteTransaction)transaction);
                    await using var profilePhysical4 = RetainProfileSqlResource(command);
                    try
                    {
                        AddParameter(command, "$id", expected.Id);
                        AddContactSnapshotParameters(command, expected, prefix: string.Empty);
                        AddContactSnapshotParameters(command, updated, prefix: "next");
                        var changed = await command.ExecuteNonQueryAsync(cancellationToken);
                        if (changed is < 0 or > 1)
                            throw new InvalidOperationException("The conditional provider contact acknowledgement returned an invalid row count.");
                        await transaction.CommitAsync(cancellationToken);
                        return changed == 1;

                    }
                    catch (Exception profileBodyFailure)
                    {profilePhysical4.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

                }
                catch (Exception profileBodyFailure)
                {profilePhysical3.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

            }
            catch (Exception profileBodyFailure)
            {profilePhysical2.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical1.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    private static void AddContactSnapshotParameters(SqliteCommand command, Contact contact, string prefix)
    {
        var witness = contact.ProviderPrincipalWitness;
        string Name(string field) => "$" + (prefix.Length == 0
            ? char.ToLowerInvariant(field[0]) + field[1..]
            : prefix + field);
        AddParameter(command, Name("DisplayName"), contact.DisplayName);
        AddParameter(command, Name("EmailJson"), DataJsonSerializer.SerializeStrings(contact.EmailAddresses));
        AddParameter(command, Name("Organization"), contact.Organization);
        AddParameter(command, Name("Notes"), contact.Notes);
        AddParameter(command, Name("Favorite"), contact.IsFavorite ? 1 : 0);
        AddParameter(command, Name("ExternalUid"), contact.ExternalUid);
        AddParameter(command, Name("PhotoUri"), contact.PhotoUri);
        AddParameter(command, Name("SourceAccountId"), contact.SourceAccountId);
        AddParameter(command, Name("WitnessId"), witness?.ProviderId);
        AddParameter(command, Name("WitnessAccountId"), witness?.AccountId);
        AddParameter(command, Name("WitnessIncarnationId"), witness?.AccountIncarnationId);
        AddParameter(command, Name("WitnessIssuer"), witness?.Issuer);
        AddParameter(command, Name("WitnessSubject"), witness?.Subject);
        AddParameter(command, Name("WitnessResourceId"), witness?.ResourceId);
    }
}
