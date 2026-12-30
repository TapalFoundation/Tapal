using Microsoft.Data.Sqlite;
using Tapal.Core.Domain;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    public async Task<bool> InsertOwnedImportContactAsync(string runFingerprint, Contact contact,
        string contentFingerprint, DateTimeOffset recordedAtUtc, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runFingerprint);
        ArgumentNullException.ThrowIfNull(contact);
        ArgumentException.ThrowIfNullOrWhiteSpace(contact.Id);
        if (!string.Equals(LocalImportFingerprint.ForContact(contact), contentFingerprint, StringComparison.Ordinal))
            throw new ArgumentException("The contact does not match its planned fingerprint.", nameof(contentFingerprint));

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
                await ExecuteNonQueryAsync(connection, "PRAGMA foreign_keys = ON;", cancellationToken);
                if (await ScalarAsync<long>(connection, "PRAGMA foreign_keys;", cancellationToken) != 1)
                    throw new InvalidOperationException("Contact import requires foreign-key enforcement.");
                var transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: false));
                using var profilePhysical3 = RetainProfileSqlResourceSynchronously(transaction);
                try
                {
        if (await ScalarAsync<long>(connection, """
                SELECT COUNT(*) FROM local_import_owned_items
                WHERE run_fingerprint = $run AND item_kind = 'Contact' AND local_id = $id
                  AND content_fingerprint = $fingerprint AND state = 'Planned'
                  AND contact_creation_token IS NULL;
                """, cancellationToken, transaction,
                            ("$run", runFingerprint), ("$id", contact.Id), ("$fingerprint", contentFingerprint)) != 1)
                        throw new InvalidOperationException("The planned contact receipt changed before insertion.");

                    var (inserted, _) = await InsertContactRowAsync(connection, transaction, contact,
                        cancellationToken).ConfigureAwait(false);
                    var terminal = inserted == 1 ? LocalImportOwnedItemState.Committed : LocalImportOwnedItemState.Preserved;
                    var token = inserted == 1 ? Guid.NewGuid().ToString("N") : null;
                    if (token is not null)
                    {
            await ExecuteNonQueryAsync(connection, """
                INSERT INTO local_import_contact_creations
                    (contact_id, creation_token, run_fingerprint, content_fingerprint, is_pristine)
                VALUES ($id, $token, $run, $fingerprint, 1);
                """, cancellationToken, transaction,
                            ("$id", contact.Id), ("$token", token), ("$run", runFingerprint),
                            ("$fingerprint", contentFingerprint));
                    }

        await ExecuteNonQueryAsync(connection, """
            UPDATE local_import_owned_items
            SET state = $terminal, updated_at_utc = $at, contact_creation_token = $token
            WHERE run_fingerprint = $run AND item_kind = 'Contact' AND local_id = $id
              AND content_fingerprint = $fingerprint AND state = 'Planned'
              AND contact_creation_token IS NULL;
            """, cancellationToken, transaction,
                        ("$terminal", terminal.ToString()), ("$at", FormatInstant(recordedAtUtc)),
                        ("$token", token), ("$run", runFingerprint), ("$id", contact.Id),
                        ("$fingerprint", contentFingerprint));
                    if (await ScalarAsync<long>(connection, "SELECT changes();", cancellationToken, transaction) != 1)
                        throw new InvalidOperationException("The planned contact receipt changed before commit.");
                    if (contact.SourceAccountId is null &&
                        await ScalarAsync<long>(connection,
                            "SELECT EXISTS(SELECT 1 FROM local_import_source_runs WHERE run_fingerprint IS $run);",
                            cancellationToken, transaction, ("$run", runFingerprint)) == 0)
                    {
                        await ExecuteNonQueryAsync(connection, """
                            INSERT INTO local_import_vcard_origin_witnesses (
                                run_fingerprint, item_kind, local_id, content_fingerprint,
                                contact_creation_token, recorded_at_utc)
                            VALUES ($run, 'Contact', $id, $fingerprint, $token, $at);
                            """, cancellationToken, transaction,
                            ("$run", runFingerprint), ("$id", contact.Id), ("$fingerprint", contentFingerprint),
                            ("$token", token), ("$at", FormatInstant(recordedAtUtc)));
                        if (await ScalarAsync<long>(connection, "SELECT changes();", cancellationToken, transaction) != 1)
                            throw new InvalidOperationException("The local vCard origin witness was not retained.");
                    }
                    await transaction.CommitAsync(cancellationToken);
                    return inserted == 1;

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

    public async Task<LocalImportContactRollbackDisposition> RollbackOwnedImportContactAsync(
        LocalImportOwnedItem expected, DateTimeOffset rolledBackAtUtc, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(expected);
        if (expected.Kind != LocalImportOwnedItemKind.Contact ||
            expected.State is not (LocalImportOwnedItemState.Planned or LocalImportOwnedItemState.Committed))
            throw new ArgumentException("An active contact receipt is required.", nameof(expected));
        var lease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical4 = RetainProfileSqlResource(lease);
        using var leaseExecution = profilePhysical4.EnterLifecycleExecution();
        try
        {
            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical5 = RetainProfileSqlResource(connection);
            try
            {
                await ExecuteNonQueryAsync(connection, "PRAGMA foreign_keys = ON;", cancellationToken);
                if (await ScalarAsync<long>(connection, "PRAGMA foreign_keys;", cancellationToken) != 1)
                    throw new InvalidOperationException("Contact rollback requires foreign-key enforcement.");
                var transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: false));
                using var profilePhysical6 = RetainProfileSqlResourceSynchronously(transaction);
                try
                {

                    string? receiptToken;
                    {
            var command = CreateCommand(connection, """
            SELECT contact_creation_token FROM local_import_owned_items
            WHERE run_fingerprint = $run AND item_kind = 'Contact' AND local_id = $id
              AND content_fingerprint = $fingerprint AND state = $state
              AND recorded_at_utc = $recorded AND updated_at_utc = $updated;
            """, transaction);
                        await using var profilePhysical7 = RetainProfileSqlResource(command);
                        try
                        {
                            AddParameter(command, "$run", expected.RunFingerprint);
                            AddParameter(command, "$id", expected.LocalId);
                            AddParameter(command, "$fingerprint", expected.ContentFingerprint);
                            AddParameter(command, "$state", expected.State.ToString());
                            AddParameter(command, "$recorded", FormatInstant(expected.RecordedAtUtc));
                            AddParameter(command, "$updated", FormatInstant(expected.UpdatedAtUtc));
                            var value = await command.ExecuteScalarAsync(cancellationToken);
                            if (value is null) return LocalImportContactRollbackDisposition.ReceiptChanged;
                            receiptToken = value is DBNull ? null : (string)value;
                        }
                        catch (Exception profileBodyFailure)
                        {profilePhysical7.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                    }
                    if (!string.Equals(receiptToken, expected.ContactCreationToken, StringComparison.Ordinal))
                        return LocalImportContactRollbackDisposition.ReceiptChanged;

                    LocalImportContactRollbackDisposition disposition;
                    if (expected.State != LocalImportOwnedItemState.Committed ||
                        !Guid.TryParseExact(receiptToken, "N", out var parsedToken) ||
                        parsedToken == Guid.Empty || receiptToken != parsedToken.ToString("N"))
                    {
                        disposition = LocalImportContactRollbackDisposition.PreservedUnverified;
                    }
                    else
                    {
                        Contact? contact;
                        {
                var command = CreateCommand(connection, """
                SELECT id, display_name, email_json, organization, notes, is_favorite,
                       external_uid, photo_uri, source_account_id
                FROM contacts WHERE id = $id;
                """, transaction);
                            await using var profilePhysical8 = RetainProfileSqlResource(command);
                            try
                            {
                                AddParameter(command, "$id", expected.LocalId);
                                contact = (await ReadContactsAsync(command, cancellationToken)).FirstOrDefault();
                            }
                            catch (Exception profileBodyFailure)
                            {profilePhysical8.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                        }

                        if (contact is null)
                            disposition = LocalImportContactRollbackDisposition.AlreadyMissing;
                        else if (!string.Equals(LocalImportFingerprint.ForContact(contact), expected.ContentFingerprint,
                                     StringComparison.Ordinal))
                            disposition = LocalImportContactRollbackDisposition.PreservedChanged;
            else if (await ScalarAsync<long>(connection, """
                         SELECT COUNT(*) FROM local_import_contact_creations
                         WHERE contact_id = $id AND creation_token = $token AND run_fingerprint = $run
                           AND content_fingerprint = $fingerprint AND is_pristine = 1;
                         """, cancellationToken, transaction,
                                     ("$id", expected.LocalId), ("$token", receiptToken),
                                     ("$run", expected.RunFingerprint), ("$fingerprint", expected.ContentFingerprint)) != 1)
                            disposition = LocalImportContactRollbackDisposition.PreservedUnverified;
            else if (await ScalarAsync<long>(connection, """
                         SELECT COUNT(*) FROM local_import_owned_items
                         WHERE item_kind = 'Contact' AND local_id = $id AND run_fingerprint != $run
                           AND state IN ('Planned', 'Committed');
                         """, cancellationToken, transaction,
                                     ("$id", expected.LocalId), ("$run", expected.RunFingerprint)) != 0)
                            disposition = LocalImportContactRollbackDisposition.PreservedChanged;
                        else
                        {
                await ExecuteNonQueryAsync(connection, """
                    DELETE FROM contacts WHERE id = $id AND EXISTS (
                        SELECT 1 FROM local_import_contact_creations AS creation
                        WHERE creation.contact_id = contacts.id AND creation.creation_token = $token
                          AND creation.run_fingerprint = $run
                          AND creation.content_fingerprint = $fingerprint AND creation.is_pristine = 1);
                    """, cancellationToken, transaction,
                                ("$id", expected.LocalId), ("$token", receiptToken),
                                ("$run", expected.RunFingerprint), ("$fingerprint", expected.ContentFingerprint));
                            if (await ScalarAsync<long>(connection, "SELECT changes();", cancellationToken, transaction) != 1)
                                throw new InvalidOperationException("Contact creation changed before guarded removal.");
                            disposition = LocalImportContactRollbackDisposition.Removed;
                        }
                    }

                    var terminal = disposition is LocalImportContactRollbackDisposition.Removed or
                        LocalImportContactRollbackDisposition.AlreadyMissing
                        ? LocalImportOwnedItemState.RolledBack : LocalImportOwnedItemState.Preserved;
        await ExecuteNonQueryAsync(connection, """
            UPDATE local_import_owned_items SET state = $terminal, updated_at_utc = $at
            WHERE run_fingerprint = $run AND item_kind = 'Contact' AND local_id = $id
              AND content_fingerprint = $fingerprint AND state = $state
              AND recorded_at_utc = $recorded AND updated_at_utc = $updated
              AND contact_creation_token IS $token;
            """, cancellationToken, transaction,
                        ("$terminal", terminal.ToString()), ("$at", FormatInstant(rolledBackAtUtc)),
                        ("$run", expected.RunFingerprint), ("$id", expected.LocalId),
                        ("$fingerprint", expected.ContentFingerprint), ("$state", expected.State.ToString()),
                        ("$recorded", FormatInstant(expected.RecordedAtUtc)),
                        ("$updated", FormatInstant(expected.UpdatedAtUtc)), ("$token", receiptToken));
                    if (await ScalarAsync<long>(connection, "SELECT changes();", cancellationToken, transaction) != 1)
                        throw new InvalidOperationException("The contact receipt changed before rollback commit.");
                    await transaction.CommitAsync(cancellationToken);
                    return disposition;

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
}
