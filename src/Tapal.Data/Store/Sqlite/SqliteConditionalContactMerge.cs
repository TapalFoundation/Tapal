using System.Text;
using Microsoft.Data.Sqlite;
using Tapal.Core.Domain;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    private const int MaximumContactMergeRows = 64;
    private const int MaximumContactMergeBytes = 1024 * 1024;

    // This is deliberately not selected by the UI. Its existing two-call
    // upsert/delete path must be replaced only after a separate UI review.
    public async Task<ContactMergeAdmissionDisposition> ApplyContactMergeIfCurrentAsync(
        ContactMergeAdmissionRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        if (!TryCaptureContactMerge(request, out var expected, out var merged))
            return ContactMergeAdmissionDisposition.Held;
        if (expected.Any(LegacySamplePimIdentity.IsContactCandidate) ||
            LegacySamplePimIdentity.IsContactCandidate(merged))
            return ContactMergeAdmissionDisposition.Held;

        var survivor = expected.Single(contact => contact.Id == merged.Id);
        // Only local presentation fields may change. Provider provenance,
        // the source account, and the photo remain attached to the survivor.
        if (merged.DisplayName != survivor.DisplayName || merged.PhotoUri != survivor.PhotoUri ||
            merged.SourceAccountId != survivor.SourceAccountId ||
            merged.ExternalUid != survivor.ExternalUid ||
            merged.ProviderPrincipalWitness != survivor.ProviderPrincipalWitness)
            return ContactMergeAdmissionDisposition.Held;

        var expectedEmails = expected.SelectMany(contact => contact.EmailAddresses)
            .Select(email => email.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(email => email, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (!merged.EmailAddresses.SequenceEqual(expectedEmails, StringComparer.Ordinal) ||
            merged.IsFavorite != expected.Any(contact => contact.IsFavorite))
            return ContactMergeAdmissionDisposition.Held;

        if (expected.Any(contact => contact.SourceAccountId != survivor.SourceAccountId ||
                (contact.ExternalUid is not null && contact.ExternalUid != survivor.ExternalUid)))
            return ContactMergeAdmissionDisposition.Held;

        // A legacy/unverified link cannot authorize erasure of another card.
        // The only supported linked case has one exact witnessed principal and
        // resource; otherwise this source prerequisite stays held for review.
        var linked = expected.Where(contact => contact.ExternalUid is not null).ToArray();
        if (linked.Length != 0 &&
            (survivor.ProviderPrincipalWitness is null ||
             linked.Any(contact => contact.ProviderPrincipalWitness != survivor.ProviderPrincipalWitness)))
            return ContactMergeAdmissionDisposition.Held;
        if (survivor.SourceAccountId is not null && survivor.ProviderPrincipalWitness is null)
            return ContactMergeAdmissionDisposition.Held;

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
                await RequireDeletionForeignKeysAsync(connection, cancellationToken);
                var transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: false));
                using var profilePhysical3 = RetainProfileSqlResourceSynchronously(transaction);
                try
                {

                    foreach (var contact in expected)
                    {
                        if (!await ContactMergeRowStillMatchesAsync(connection, transaction, contact, cancellationToken))
                            return ContactMergeAdmissionDisposition.Stale;

                        // These rows have independent rollback or folder-scoped provider
                        // custody. The local merge cannot silently consume that custody.
            if (await ScalarAsync<long>(connection, """
                    SELECT EXISTS(SELECT 1 FROM local_import_contact_creations
                        WHERE contact_id=$id COLLATE BINARY)
                        OR EXISTS(SELECT 1 FROM graph_contact_link_claims
                        WHERE contact_id=$id COLLATE BINARY);
                    """, cancellationToken, transaction, ("$id", contact.Id)) != 0)
                            return ContactMergeAdmissionDisposition.Held;
                    }

                    var witness = survivor.ProviderPrincipalWitness;
                    if (witness is not null)
                    {
            if (await ScalarAsync<long>(connection, """
                    SELECT EXISTS(SELECT 1 FROM accounts
                        WHERE id=$account COLLATE BINARY
                          AND account_incarnation_id=$incarnation COLLATE BINARY
                          AND provider_kind='Gmail'
                          AND is_enabled=1
                          AND NOT EXISTS(SELECT 1 FROM account_removal_intents
                              WHERE account_id=accounts.id));
                    """, cancellationToken, transaction,
                                ("$account", witness.AccountId), ("$incarnation", witness.AccountIncarnationId)) != 1)
                            return ContactMergeAdmissionDisposition.Held;

                        // A legacy duplicate can share this provider resource without
                        // appearing in the email-based candidate. Do not erase only a
                        // subset of one provider claim.
                        var selectedIds = expected.Select(contact => contact.Id).ToHashSet(StringComparer.Ordinal);
            var claim = CreateCommand(connection, """
                SELECT id FROM contacts
                WHERE source_account_id=$account COLLATE BINARY
                  AND external_uid=$resource COLLATE BINARY;
                """, transaction);
                        await using var profilePhysical4 = RetainProfileSqlResource(claim);
                        try
                        {
                            AddParameter(claim, "$account", witness.AccountId);
                            AddParameter(claim, "$resource", witness.ResourceId);
                            var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await claim.ExecuteReaderAsync(cancellationToken));
                            await using var profilePhysical5 = RetainProfileSqlResource(reader);
                            try
                            {
                                while (await reader.ReadAsync(cancellationToken))
                                    if (!selectedIds.Contains(reader.GetString(0)))
                                        return ContactMergeAdmissionDisposition.Held;

                            }
                            catch (Exception profileBodyFailure)
                            {profilePhysical5.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

                        }
                        catch (Exception profileBodyFailure)
                        {profilePhysical4.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                    }

        await ExecuteNonQueryAsync(connection, """
            UPDATE contacts SET
                email_json=$emails, organization=$organization, notes=$notes,
                is_favorite=$favorite
            WHERE id=$id COLLATE BINARY;
            """, cancellationToken, transaction,
                        ("$id", merged.Id),
                        ("$emails", DataJsonSerializer.SerializeStrings(merged.EmailAddresses)),
                        ("$organization", merged.Organization), ("$notes", merged.Notes),
                        ("$favorite", merged.IsFavorite ? 1 : 0));
                    if (await ScalarAsync<long>(connection, "SELECT changes();", cancellationToken, transaction) != 1)
                        throw new InvalidOperationException("The guarded contact survivor update changed an unexpected number of rows.");

                    foreach (var contact in expected)
                    {
                        if (contact.Id == merged.Id) continue;
                        await ExecuteNonQueryAsync(connection,
                            "DELETE FROM contacts WHERE id=$id COLLATE BINARY;",
                            cancellationToken, transaction, ("$id", contact.Id));
                        if (await ScalarAsync<long>(connection, "SELECT changes();", cancellationToken, transaction) != 1)
                            throw new InvalidOperationException("The guarded contact duplicate deletion changed an unexpected number of rows.");
                    }

                    await transaction.CommitAsync(cancellationToken);
                    return ContactMergeAdmissionDisposition.Applied;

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

    private static bool TryCaptureContactMerge(ContactMergeAdmissionRequest request,
        out Contact[] expected, out Contact merged)
    {
        expected = [];
        merged = null!;
        var expectedCount = request.ExpectedContacts?.Count ?? 0;
        if (request.ExpectedContacts is null || request.MergedSurvivor is null ||
            expectedCount is < 2 or > MaximumContactMergeRows)
            return false;

        var captured = new Contact[expectedCount];
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var budget = 0;
        for (var index = 0; index < captured.Length; index++)
        {
            var contact = request.ExpectedContacts[index];
            if (!TryCaptureContact(contact, ref budget, out captured[index]) ||
                !ids.Add(captured[index].Id))
                return false;
        }
        if (!TryCaptureContact(request.MergedSurvivor, ref budget, out merged) ||
            !ids.Contains(merged.Id))
            return false;
        expected = captured;
        return true;
    }

    private static bool TryCaptureContact(Contact? source, ref int budget, out Contact captured)
    {
        captured = null!;
        var emailCount = source?.EmailAddresses?.Count ?? -1;
        if (source is null || source.Id is null ||
            source.Id.Length > MaximumContactMergeBytes - budget ||
            string.IsNullOrWhiteSpace(source.Id) ||
            source.DisplayName is null ||
            emailCount is < 0 or > 256)
            return false;
        var emails = new string[emailCount];
        for (var index = 0; index < emails.Length; index++)
        {
            var email = source.EmailAddresses[index];
            if (email is null || email.Length > MaximumContactMergeBytes - budget ||
                string.IsNullOrWhiteSpace(email)) return false;
            emails[index] = email;
        }
        var witness = source.ProviderPrincipalWitness;
        if (witness is not null && !witness.IsValidFor(source)) return false;
        var values = new[] { source.Id, source.DisplayName,
            source.Organization,
            source.Notes, source.ExternalUid, source.PhotoUri,
            source.SourceAccountId, witness?.ProviderId, witness?.AccountId,
            witness?.AccountIncarnationId, witness?.Issuer, witness?.Subject,
            witness?.ResourceId };
        foreach (var value in values)
        {
            if (value is null) continue;
            if (value.Length > MaximumContactMergeBytes - budget) return false;
            var bytes = Encoding.UTF8.GetByteCount(value);
            if (bytes > MaximumContactMergeBytes - budget) return false;
            budget += bytes;
        }

        // Preflight the entire email list before JSON serialization. Six
        // UTF-8 bytes per UTF-16 code unit bounds even a \uXXXX escape; the
        // framing covers brackets, quotes, and commas. This may hold a valid
        // oversized legacy card but never allocates its unbounded JSON first.
        var remaining = MaximumContactMergeBytes - budget;
        var framing = 2 + 2 * emails.Length + Math.Max(0, emails.Length - 1);
        if (framing > remaining) return false;
        var rawRemaining = remaining - framing;
        var escapedRemaining = rawRemaining;
        foreach (var email in emails)
        {
            if (email.Length > rawRemaining) return false;
            var rawBytes = Encoding.UTF8.GetByteCount(email);
            if (rawBytes > rawRemaining || email.Length > escapedRemaining / 6)
                return false;
            rawRemaining -= rawBytes;
            escapedRemaining -= email.Length * 6;
        }
        var emailJsonBytes = Encoding.UTF8.GetByteCount(DataJsonSerializer.SerializeStrings(emails));
        if (emailJsonBytes > MaximumContactMergeBytes - budget) return false;
        budget += emailJsonBytes;
        captured = source with { EmailAddresses = Array.AsReadOnly(emails) };
        return true;
    }

    private static async Task<bool> ContactMergeRowStillMatchesAsync(
        SqliteConnection connection, SqliteTransaction transaction,
        Contact contact, CancellationToken cancellationToken)
    {
        var witness = contact.ProviderPrincipalWitness;
        var command = CreateCommand(connection, """
            SELECT 1 FROM contacts WHERE
                id IS $id COLLATE BINARY
                AND display_name IS $name COLLATE BINARY
                AND email_json IS $emails COLLATE BINARY
                AND organization IS $organization COLLATE BINARY
                AND notes IS $notes COLLATE BINARY
                AND is_favorite IS $favorite
                AND external_uid IS $external COLLATE BINARY
                AND photo_uri IS $photo COLLATE BINARY
                AND source_account_id IS $account COLLATE BINARY
                AND provider_witness_id IS $witnessId COLLATE BINARY
                AND provider_witness_account_id IS $witnessAccount COLLATE BINARY
                AND provider_witness_incarnation_id IS $witnessIncarnation COLLATE BINARY
                AND provider_witness_issuer IS $witnessIssuer COLLATE BINARY
                AND provider_witness_subject IS $witnessSubject COLLATE BINARY
                AND provider_witness_resource_id IS $witnessResource COLLATE BINARY
            LIMIT 1;
            """, transaction);
        await using var profilePhysical6 = RetainProfileSqlResource(command);
        try
        {
            AddParameter(command, "$id", contact.Id);
            AddParameter(command, "$name", contact.DisplayName);
            AddParameter(command, "$emails", DataJsonSerializer.SerializeStrings(contact.EmailAddresses));
            AddParameter(command, "$organization", contact.Organization);
            AddParameter(command, "$notes", contact.Notes);
            AddParameter(command, "$favorite", contact.IsFavorite ? 1 : 0);
            AddParameter(command, "$external", contact.ExternalUid);
            AddParameter(command, "$photo", contact.PhotoUri);
            AddParameter(command, "$account", contact.SourceAccountId);
            AddParameter(command, "$witnessId", witness?.ProviderId);
            AddParameter(command, "$witnessAccount", witness?.AccountId);
            AddParameter(command, "$witnessIncarnation", witness?.AccountIncarnationId);
            AddParameter(command, "$witnessIssuer", witness?.Issuer);
            AddParameter(command, "$witnessSubject", witness?.Subject);
            AddParameter(command, "$witnessResource", witness?.ResourceId);
            return await command.ExecuteScalarAsync(cancellationToken) is not null;

        }
        catch (Exception profileBodyFailure)
        {profilePhysical6.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }
}
