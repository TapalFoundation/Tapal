using Microsoft.Data.Sqlite;
using Tapal.Core.Domain;
using Tapal.Data.Store;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore : IProviderContactImportStore
{
    public async Task<GmailContactImportResult> ImportMissingGmailContactsAsync(
        GmailContactImportScope scope,
        IReadOnlyList<Contact> contacts,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(contacts);
        if (contacts.Count > 10_000 || string.IsNullOrWhiteSpace(scope.AccountId) ||
            string.IsNullOrWhiteSpace(scope.EmailAddress) ||
            !Guid.TryParseExact(scope.AccountIncarnationId, "N", out var incarnation) ||
            incarnation == Guid.Empty || scope.AccountIncarnationId != incarnation.ToString("N") ||
            scope.Issuer != "https://accounts.google.com" ||
            string.IsNullOrWhiteSpace(scope.Subject) || scope.Subject.Length > 255)
            throw new InvalidOperationException("The Gmail contact import scope is incomplete or exceeds its limit.");

        // A custom IReadOnlyList can underreport Count while its enumerator
        // yields more items. Bound materialization itself, before store I/O.
        var captured = new List<Contact>();
        foreach (var contact in contacts)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (captured.Count == 10_000)
                throw new InvalidOperationException("The Gmail contact import exceeds its limit.");
            captured.Add(contact ?? throw new InvalidOperationException("A Google contact is missing."));
        }
        var snapshot = captured.ToArray();
        RequireNonLegacySamplePersonalInformationAccount(scope.AccountId);

        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        var seenResources = new HashSet<string>(StringComparer.Ordinal);
        foreach (var contact in snapshot)
        {
            var witness = contact.ProviderPrincipalWitness;
            if (string.IsNullOrWhiteSpace(contact.Id) || !seenIds.Add(contact.Id) ||
                witness is null || !witness.IsValidFor(contact) ||
                !seenResources.Add(witness.ResourceId) ||
                witness.AccountId != scope.AccountId ||
                witness.AccountIncarnationId != scope.AccountIncarnationId ||
                witness.Issuer != scope.Issuer || witness.Subject != scope.Subject)
                throw new InvalidOperationException("A Google contact is repeated or lacks this account's exact principal witness.");
        }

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
                var transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: false));
                using var profilePhysical3 = RetainProfileSqlResourceSynchronously(transaction);
                try
                {
                    {
            var account = CreateCommand(connection, """
            SELECT provider_kind, primary_address, account_incarnation_id, is_enabled,
                   EXISTS(SELECT 1 FROM account_removal_intents
                          WHERE account_id = accounts.id)
            FROM accounts WHERE id = $accountId LIMIT 1;
            """, transaction);
                        await using var profilePhysical4 = RetainProfileSqlResource(account);
                        try
                        {
                            AddParameter(account, "$accountId", scope.AccountId);
                            var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await account.ExecuteReaderAsync(cancellationToken));
                            await using var profilePhysical5 = RetainProfileSqlResource(reader);
                            try
                            {
                                if (!await reader.ReadAsync(cancellationToken) ||
                                    reader.GetString(0) != "Gmail" ||
                                    reader.GetString(1) != scope.EmailAddress ||
                                    reader.IsDBNull(2) || reader.GetString(2) != scope.AccountIncarnationId ||
                                    reader.GetInt64(3) != 1 || reader.GetInt64(4) != 0)
                                    throw new InvalidOperationException("The local Gmail account changed before contact import; no contacts were published.");

                            }
                            catch (Exception profileBodyFailure)
                            {profilePhysical5.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                        }
                        catch (Exception profileBodyFailure)
                        {profilePhysical4.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                    }

                    // Preflight the complete observation under the writer transaction.
                    // A late candidate/conflict must not allow an earlier contact insert.
                    var shouldInsert = new bool[snapshot.Length];
                    for (var index = 0; index < snapshot.Length; index++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var contact = snapshot[index];
                        if (LegacySamplePimIdentity.IsContactCandidate(contact))
                            throw new InvalidOperationException(LegacySamplePimWriteHold);
                        var witness = contact.ProviderPrincipalWitness!;
                        var found = false;
                        {
                var existing = CreateCommand(connection, """
                SELECT id, source_account_id, external_uid,
                       provider_witness_id, provider_witness_account_id,
                       provider_witness_incarnation_id, provider_witness_issuer,
                       provider_witness_subject, provider_witness_resource_id
                FROM contacts
                WHERE id = $id COLLATE BINARY OR
                      (source_account_id = $accountId COLLATE BINARY
                       AND external_uid = $resource COLLATE BINARY);
                """, transaction);
                            await using var profilePhysical6 = RetainProfileSqlResource(existing);
                            try
                            {
                                AddParameter(existing, "$id", contact.Id);
                                AddParameter(existing, "$accountId", scope.AccountId);
                                AddParameter(existing, "$resource", witness.ResourceId);
                                var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await existing.ExecuteReaderAsync(cancellationToken));
                                await using var profilePhysical7 = RetainProfileSqlResource(reader);
                                try
                                {
                                    while (await reader.ReadAsync(cancellationToken))
                                    {
                                        var existingId = reader.GetString(0);
                                        var existingSourceAccountId = reader.IsDBNull(1) ? null : reader.GetString(1);
                                        if (LegacySamplePimIdentity.IsContactIdCandidate(existingId) ||
                                            LegacySampleMailboxIdentity.IsReservedAccountId(existingSourceAccountId))
                                            throw new InvalidOperationException(LegacySamplePimWriteHold);
                                        if (existingId != contact.Id ||
                                            existingSourceAccountId != scope.AccountId ||
                                            reader.IsDBNull(2) || reader.GetString(2) != witness.ResourceId ||
                                            reader.IsDBNull(3) || reader.GetString(3) != witness.ProviderId ||
                                            reader.IsDBNull(4) || reader.GetString(4) != witness.AccountId ||
                                            reader.IsDBNull(5) || reader.GetString(5) != witness.AccountIncarnationId ||
                                            reader.IsDBNull(6) || reader.GetString(6) != witness.Issuer ||
                                            reader.IsDBNull(7) || reader.GetString(7) != witness.Subject ||
                                            reader.IsDBNull(8) || reader.GetString(8) != witness.ResourceId)
                                            throw new InvalidOperationException("A local contact ID or provider link conflicts with the verified Google contact; no contacts were published.");
                                        found = true;
                                    }

                                }
                                catch (Exception profileBodyFailure)
                                {profilePhysical7.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                            }
                            catch (Exception profileBodyFailure)
                            {profilePhysical6.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                        }
                        shouldInsert[index] = !found;
                    }

                    var inserted = 0;
                    var alreadyPresent = 0;
                    for (var index = 0; index < snapshot.Length; index++)
                    {
                        if (!shouldInsert[index])
                        {
                            alreadyPresent++;
                            continue;
                        }
                        var contact = snapshot[index];
                        var witness = contact.ProviderPrincipalWitness!;
            await ExecuteNonQueryAsync(connection, """
                INSERT INTO contacts (
                    id, display_name, email_json, organization, notes, is_favorite,
                    external_uid, photo_uri, source_account_id,
                    provider_witness_id, provider_witness_account_id, provider_witness_incarnation_id,
                    provider_witness_issuer, provider_witness_subject, provider_witness_resource_id)
                VALUES (
                    $id, $displayName, $emailJson, $organization, $notes, $isFavorite,
                    $externalUid, $photoUri, $sourceAccountId,
                    $witnessId, $witnessAccountId, $witnessIncarnationId,
                    $witnessIssuer, $witnessSubject, $witnessResourceId);
                """, cancellationToken, transaction,
                            ("$id", contact.Id), ("$displayName", contact.DisplayName),
                            ("$emailJson", DataJsonSerializer.SerializeStrings(contact.EmailAddresses)),
                            ("$organization", contact.Organization), ("$notes", contact.Notes),
                            ("$isFavorite", contact.IsFavorite ? 1 : 0), ("$externalUid", contact.ExternalUid),
                            ("$photoUri", contact.PhotoUri), ("$sourceAccountId", contact.SourceAccountId),
                            ("$witnessId", witness.ProviderId), ("$witnessAccountId", witness.AccountId),
                            ("$witnessIncarnationId", witness.AccountIncarnationId),
                            ("$witnessIssuer", witness.Issuer), ("$witnessSubject", witness.Subject),
                            ("$witnessResourceId", witness.ResourceId));
                        inserted++;
                    }

                    await transaction.CommitAsync(cancellationToken);
                    return new GmailContactImportResult(inserted, alreadyPresent);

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
}
