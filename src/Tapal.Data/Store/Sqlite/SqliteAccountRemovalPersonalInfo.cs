using Microsoft.Data.Sqlite;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    public async Task<AccountRemovalSqlPersonalInformationReceipt> DeleteAccountPersonalInformationForIntentAsync(
        string accountId, Guid operationId, string expectedLocalGeneration,
        CancellationToken cancellationToken)
    {
        var operation = ValidateRemovalIntentIdentity(accountId, operationId, expectedLocalGeneration);
        RequireNonLegacySamplePersonalInformationAccount(accountId);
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
                    var intent = await RequireAccountRemovalSqlIntentAsync(connection, transaction,
                        accountId, operation, expectedLocalGeneration, cancellationToken);
                    await RequireAccountRemovalPopLifecycleOutcomeAsync(connection, transaction,
                        accountId, operation, expectedLocalGeneration, intent.Mode,
                        terminalDeleted: intent.Stage == AccountRemovalSqlStage.LocalDeleted,
                        cancellationToken: cancellationToken);

                    // An uncertain commit is resolved from the durable receipt. It must not
                    // delete newly added account-owned contacts or events a second time.
                    if (intent.PersonalInformationReceipt is { } existing)
                    {
                        await RequireAccountRemovalPhotoPointerPreimageAsync(connection, transaction,
                            intent, cancellationToken);
                        await RequireNoPostCheckpointAccountContactsOrEventsAsync(connection, transaction,
                            accountId, cancellationToken);
                        await transaction.CommitAsync(cancellationToken);
                        return existing;
                    }

                    if (intent.IsSealed || intent.Stage != AccountRemovalSqlStage.MutationAdmitted)
                        throw new InvalidOperationException("The SQL removal intent does not admit personal-information cleanup.");
                    await RequireRemovalGenerationAsync(connection, transaction, accountId,
                        expectedLocalGeneration, cancellationToken);
                    await RequireNoLegacySamplePimCandidatesForAccountDeletionAsync(
                        connection, transaction, accountId, cancellationToken);
                    await RequireSameOwnerPersonalInformationCustodyForAccountDeletionAsync(
                        connection, transaction, accountId, cancellationToken);
                    // Full account deletion retires queue/provider history after PIM cleanup.
                    // Hold its exact history footprint before this earlier checkpoint too.
                    // Archive mode keeps mail history, so do not apply deletion-only holds.
                    if (intent.Mode == AccountRemovalSqlMode.DeleteLocalData)
                    {
                        await RequireSameOwnerHistoryForAccountDeletionAsync(
                            connection, transaction, accountId, cancellationToken);
                        await RequireNoLegacySampleCrossAccountHistoryForDeletionAsync(
                            connection, transaction, accountId, cancellationToken);
                    }
                    var contacts = await ScalarAsync<long>(connection,
                        "SELECT COUNT(*) FROM contacts WHERE source_account_id = $account;",
                        cancellationToken, transaction, ("$account", accountId));
                    var calendarEvents = await ScalarAsync<long>(connection,
                        "SELECT COUNT(*) FROM calendar_events WHERE source_account_id = $account;",
                        cancellationToken, transaction, ("$account", accountId));
                    // Retain the exact SQL text before contact deletion. NULL photo URIs
                    // count as contacts but have no pointer entry. This transaction does
                    // not authorize canonical-path settlement or cached-byte deletion.
                    await RecordAccountRemovalPhotoPointerPreimageAsync(connection, transaction,
                        intent, contacts, cancellationToken);
                    await ExecuteNonQueryAsync(connection,
                        "DELETE FROM contacts WHERE source_account_id = $account;",
                        cancellationToken, transaction, ("$account", accountId));
                    await ExecuteNonQueryAsync(connection,
                        "DELETE FROM calendar_events WHERE source_account_id = $account;",
                        cancellationToken, transaction, ("$account", accountId));
                    await RequireNoPostCheckpointAccountContactsOrEventsAsync(connection, transaction,
                        accountId, cancellationToken);
        await ExecuteNonQueryAsync(connection, """
            UPDATE account_removal_intents SET
                personal_info_deleted_at_utc = $now,
                deleted_contact_count = $contacts,
                deleted_calendar_event_count = $events,
                updated_at_utc = $now
            WHERE account_id = $account AND operation_id = $operation
                AND local_generation = $generation AND personal_info_deleted_at_utc IS NULL;
            """, cancellationToken, transaction,
                        ("$now", FormatInstant(DateTimeOffset.UtcNow)), ("$contacts", contacts),
                        ("$events", calendarEvents), ("$account", accountId),
                        ("$operation", operation), ("$generation", expectedLocalGeneration));
                    var recorded = await RequireAccountRemovalSqlIntentAsync(connection, transaction,
                        accountId, operation, expectedLocalGeneration, cancellationToken);
                    var receipt = recorded.PersonalInformationReceipt;
                    if (receipt is null || receipt.DeletedContactCount != contacts ||
                        receipt.DeletedCalendarEventCount != calendarEvents)
                        throw new InvalidOperationException("The SQL personal-information receipt was not recorded with its cleanup.");
                    await RequireAccountRemovalPhotoPointerPreimageAsync(connection, transaction,
                        recorded, cancellationToken);
                    await transaction.CommitAsync(cancellationToken);
                    return receipt;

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

    private static async Task RequireSameOwnerPersonalInformationCustodyForAccountDeletionAsync(
        SqliteConnection connection, SqliteTransaction transaction, string accountId,
        CancellationToken cancellationToken)
    {
        // Each selected contact is deleted in this transaction. Its independent
        // Graph claim FK could otherwise cascade a different account's claim
        // before the later terminal account-deletion admission is reached.
        var foreignGraphClaim = await ScalarAsync<long>(connection, """
            SELECT EXISTS(SELECT 1 FROM graph_contact_link_claims claim
                LEFT JOIN accounts owner ON owner.id = claim.account_id COLLATE BINARY
                LEFT JOIN contacts contact ON contact.id = claim.contact_id COLLATE BINARY
                WHERE (claim.account_id COLLATE BINARY IS $account
                    OR contact.source_account_id COLLATE BINARY IS $account)
                  AND (owner.id IS NULL OR contact.id IS NULL
                    OR claim.account_id COLLATE BINARY IS NOT $account
                    OR contact.source_account_id COLLATE BINARY IS NOT $account
                    OR owner.provider_kind IS NOT 'MicrosoftGraph'
                    OR owner.account_incarnation_id COLLATE BINARY IS NOT claim.account_incarnation_id
                    OR contact.external_uid IS NOT NULL));
            """, cancellationToken, transaction, ("$account", accountId));
        if (foreignGraphClaim != 0)
            throw new InvalidOperationException(
                "Account personal-information deletion is held because Graph contact custody needs review.");

        // A creation row is removed through the contact FK and its DELETE
        // trigger. Its matching receipt must claim this same selected owner;
        // conversely, a selected contact's non-null receipt token must name
        // the exact creation row rather than a missing or foreign endpoint.
        var foreignImportReceipt = await ScalarAsync<long>(connection, """
            SELECT EXISTS(SELECT 1 FROM local_import_contact_creations creation
                JOIN contacts contact ON contact.id = creation.contact_id COLLATE BINARY
                LEFT JOIN local_import_owned_items receipt
                    ON receipt.run_fingerprint = creation.run_fingerprint COLLATE BINARY
                   AND receipt.item_kind = 'Contact'
                   AND receipt.local_id = creation.contact_id COLLATE BINARY
                WHERE contact.source_account_id COLLATE BINARY IS $account
                  AND (receipt.run_fingerprint IS NULL
                    OR receipt.account_id COLLATE BINARY IS NOT $account
                    OR receipt.contact_creation_token COLLATE BINARY IS NOT creation.creation_token
                    OR receipt.content_fingerprint COLLATE BINARY IS NOT creation.content_fingerprint))
              OR EXISTS(SELECT 1 FROM local_import_owned_items receipt
                JOIN contacts contact ON contact.id = receipt.local_id COLLATE BINARY
                LEFT JOIN local_import_contact_creations creation
                    ON creation.contact_id = receipt.local_id COLLATE BINARY
                WHERE receipt.item_kind = 'Contact'
                  AND contact.source_account_id COLLATE BINARY IS $account
                  AND (receipt.account_id COLLATE BINARY IS NOT $account
                    OR (receipt.contact_creation_token IS NOT NULL AND
                        (creation.contact_id IS NULL
                         OR creation.creation_token COLLATE BINARY IS NOT receipt.contact_creation_token
                         OR creation.run_fingerprint COLLATE BINARY IS NOT receipt.run_fingerprint
                         OR creation.content_fingerprint COLLATE BINARY IS NOT receipt.content_fingerprint))));
            """, cancellationToken, transaction, ("$account", accountId));
        if (foreignImportReceipt != 0)
            throw new InvalidOperationException(
                "Account personal-information deletion is held because contact import custody needs review.");

        // Gmail's principal witness lives on the contact itself. Do not erase
        // a selected card whose witness points at another incarnation. The
        // Character bounds below match the domain after GLOB admits ASCII;
        // explicit NUL checks prevent SQLite text length from accepting a
        // valid-looking prefix before hidden data.
        var foreignPrincipalWitness = await ScalarAsync<long>(connection, """
            SELECT EXISTS(SELECT 1 FROM contacts contact
                LEFT JOIN accounts owner ON owner.id = contact.source_account_id COLLATE BINARY
                WHERE contact.source_account_id COLLATE BINARY IS $account
                  AND (contact.provider_witness_id IS NOT NULL
                    OR contact.provider_witness_account_id IS NOT NULL
                    OR contact.provider_witness_incarnation_id IS NOT NULL
                    OR contact.provider_witness_issuer IS NOT NULL
                    OR contact.provider_witness_subject IS NOT NULL
                    OR contact.provider_witness_resource_id IS NOT NULL)
                  AND (owner.id IS NULL OR owner.provider_kind IS NOT 'Gmail'
                    OR owner.account_incarnation_id IS NULL
                    OR $witnessAccountIdTooLong = 1
                    OR contact.provider_witness_id COLLATE BINARY IS NOT 'gmail'
                    OR contact.provider_witness_account_id COLLATE BINARY IS NOT $account
                    OR contact.provider_witness_incarnation_id COLLATE BINARY IS NOT owner.account_incarnation_id
                    OR contact.provider_witness_issuer COLLATE BINARY IS NOT 'https://accounts.google.com'
                    OR typeof(contact.provider_witness_subject) IS NOT 'text'
                    OR length(contact.provider_witness_subject) NOT BETWEEN 1 AND 255
                    OR instr(contact.provider_witness_subject, char(0)) <> 0
                    OR contact.provider_witness_subject GLOB '*[^!-~]*'
                    OR typeof(contact.provider_witness_resource_id) IS NOT 'text'
                    OR length(contact.provider_witness_resource_id) NOT BETWEEN 8 AND 2048
                    OR instr(contact.provider_witness_resource_id, char(0)) <> 0
                    OR substr(contact.provider_witness_resource_id, 1, 7) COLLATE BINARY IS NOT 'people/'
                    OR substr(contact.provider_witness_resource_id, 8) GLOB '*[^0-9A-Z_a-z-]*'
                    OR contact.provider_witness_resource_id COLLATE BINARY IS NOT contact.external_uid));
            """, cancellationToken, transaction,
            ("$account", accountId), ("$witnessAccountIdTooLong", accountId.Length > 512 ? 1 : 0));
        if (foreignPrincipalWitness != 0)
            throw new InvalidOperationException(
                "Account personal-information deletion is held because contact principal custody needs review.");
    }

    private static async Task RequireNoPostCheckpointAccountContactsOrEventsAsync(
        SqliteConnection connection, SqliteTransaction transaction, string accountId,
        CancellationToken cancellationToken)
    {
        var remaining = await ScalarAsync<long>(connection, """
            SELECT EXISTS(SELECT 1 FROM contacts WHERE source_account_id = $account)
                OR EXISTS(SELECT 1 FROM calendar_events WHERE source_account_id = $account);
            """, cancellationToken, transaction, ("$account", accountId));
        if (remaining != 0)
            throw new InvalidOperationException(
                "Account-owned personal information appeared after the recorded cleanup; review before retrying.");
    }
}
