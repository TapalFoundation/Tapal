using Microsoft.Data.Sqlite;
using Tapal.Core.Domain;
using Tapal.Data.Store;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    public async Task<ContactPhotoPointerUpdateResult> TryReplaceContactPhotoAsync(
        Contact expectedContact,
        string newPhotoUri,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(expectedContact);
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedContact.Id);
        ArgumentException.ThrowIfNullOrWhiteSpace(newPhotoUri);
        if (LegacySamplePimIdentity.IsContactCandidate(expectedContact))
            return ContactPhotoPointerUpdateResult.SourceHeld;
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
        var command = CreateCommand(connection, """
            UPDATE contacts SET photo_uri = $newPhotoUri
            WHERE id = $id
              AND display_name IS $displayName
              AND email_json IS $emailJson
              AND organization IS $organization
              AND notes IS $notes
              AND is_favorite IS $isFavorite
              AND external_uid IS $externalUid
              AND photo_uri IS $oldPhotoUri
              AND source_account_id IS $sourceAccountId
              AND provider_witness_id IS $witnessProviderId COLLATE BINARY
              AND provider_witness_account_id IS $witnessAccountId COLLATE BINARY
              AND provider_witness_incarnation_id IS $witnessIncarnationId COLLATE BINARY
              AND provider_witness_issuer IS $witnessIssuer COLLATE BINARY
              AND provider_witness_subject IS $witnessSubject COLLATE BINARY
              AND provider_witness_resource_id IS $witnessResourceId COLLATE BINARY;
            """, (SqliteTransaction)transaction);
                    await using var profilePhysical4 = RetainProfileSqlResource(command);
                    try
                    {
                        AddParameter(command, "$newPhotoUri", newPhotoUri);
                        AddParameter(command, "$id", expectedContact.Id);
                        AddParameter(command, "$displayName", expectedContact.DisplayName);
                        AddParameter(command, "$emailJson", DataJsonSerializer.SerializeStrings(expectedContact.EmailAddresses));
                        AddParameter(command, "$organization", expectedContact.Organization);
                        AddParameter(command, "$notes", expectedContact.Notes);
                        AddParameter(command, "$isFavorite", expectedContact.IsFavorite ? 1 : 0);
                        AddParameter(command, "$externalUid", expectedContact.ExternalUid);
                        AddParameter(command, "$oldPhotoUri", expectedContact.PhotoUri);
                        AddParameter(command, "$sourceAccountId", expectedContact.SourceAccountId);
                        AddParameter(command, "$witnessProviderId", expectedContact.ProviderPrincipalWitness?.ProviderId);
                        AddParameter(command, "$witnessAccountId", expectedContact.ProviderPrincipalWitness?.AccountId);
                        AddParameter(command, "$witnessIncarnationId", expectedContact.ProviderPrincipalWitness?.AccountIncarnationId);
                        AddParameter(command, "$witnessIssuer", expectedContact.ProviderPrincipalWitness?.Issuer);
                        AddParameter(command, "$witnessSubject", expectedContact.ProviderPrincipalWitness?.Subject);
                        AddParameter(command, "$witnessResourceId", expectedContact.ProviderPrincipalWitness?.ResourceId);
                        var changed = await command.ExecuteNonQueryAsync(cancellationToken);
                        if (changed is < 0 or > 1)
                        {
                            throw new InvalidOperationException("The conditional contact-photo update returned an invalid row count.");
                        }

                        await transaction.CommitAsync(cancellationToken);
                        return changed == 1
                            ? ContactPhotoPointerUpdateResult.Updated
                            : ContactPhotoPointerUpdateResult.StaleOrMissing;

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

    public async Task<bool> IsContactPhotoReferencedAsync(
        string photoUri,
        CancellationToken cancellationToken)
    {
        if (!TryNormalizeLocalPhotoPath(photoUri, out var expectedPath))
        {
            throw new ArgumentException("A valid local photo path is required.", nameof(photoUri));
        }

        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical5 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical5.EnterLifecycleExecution();
        try
        {
            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical6 = RetainProfileSqlResource(connection);
            try
            {
                var command = CreateCommand(connection,
                    "SELECT photo_uri FROM contacts WHERE photo_uri IS NOT NULL AND photo_uri != ''; ");
                await using var profilePhysical7 = RetainProfileSqlResource(command);
                try
                {
                    var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(cancellationToken));
                    await using var profilePhysical8 = RetainProfileSqlResource(reader);
                    try
                    {
                        var comparison = OperatingSystem.IsWindows()
                            ? StringComparison.OrdinalIgnoreCase
                            : StringComparison.Ordinal;
                        while (await reader.ReadAsync(cancellationToken))
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            var current = reader.GetString(0);
                            if (TryNormalizeLocalPhotoPath(current, out var currentPath))
                            {
                                if (string.Equals(currentPath, expectedPath, comparison))
                                {
                                    return true;
                                }
                            }
                            else if (!IsKnownRemotePhotoUri(current))
                            {
                                // A legacy relative or unrecognized local URI may name the cache
                                // file from another working directory. Its absence is unprovable.
                                throw new InvalidDataException("A contact-photo reference could not be resolved safely.");
                            }
                        }

                        return false;

                    }
                    catch (Exception profileBodyFailure)
                    {profilePhysical8.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

                }
                catch (Exception profileBodyFailure)
                {profilePhysical7.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

            }
            catch (Exception profileBodyFailure)
            {profilePhysical6.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical5.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    private static bool TryNormalizeLocalPhotoPath(string? photoUri, out string path)
    {
        path = string.Empty;
        if (string.IsNullOrWhiteSpace(photoUri))
        {
            return false;
        }

        if (!Path.IsPathFullyQualified(photoUri))
        {
            if (!Uri.TryCreate(photoUri, UriKind.Absolute, out var uri) || !uri.IsFile)
            {
                return false;
            }

            photoUri = uri.LocalPath;
            if (!Path.IsPathFullyQualified(photoUri))
            {
                return false;
            }
        }

        try
        {
            path = Path.GetFullPath(photoUri);
            return true;
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private static bool IsKnownRemotePhotoUri(string photoUri) =>
        Uri.TryCreate(photoUri, UriKind.Absolute, out var uri) &&
        (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
}
