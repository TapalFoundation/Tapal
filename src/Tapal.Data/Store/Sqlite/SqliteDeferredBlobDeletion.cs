using Microsoft.Data.Sqlite;
using Tapal.Core.Domain;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    // These bound input ownership and durable reference capture, not native SQL
    // execution time. A limit holds the whole current transaction, never a prefix.
    private const int MaximumDeletionInputIds = 100_000;
    private const int MaximumDeletionIdentityCharacters = 4096;
    private const long MaximumDeletionInputCharacters = 16L * 1024 * 1024;
    private const int MaximumDeletionSourceMessages = 100_000;
    private const int MaximumDeferredBlobReferences = 100_000;
    private const int MaximumDeferredBlobFieldBytes = 16 * 1024;
    private const long MaximumDeferredBlobTextBytes = 16L * 1024 * 1024;

    private static string[] CaptureDeletionMessageIds(IReadOnlyList<string> ids, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(ids);
        token.ThrowIfCancellationRequested();
        var count = ids.Count;
        if (count < 0 || count > MaximumDeletionInputIds)
            throw new ArgumentException("Too many message IDs for one deletion request.", nameof(ids));
        var captured = new List<string>(Math.Min(count, 2000));
        var seen = new HashSet<string>(StringComparer.Ordinal);
        long characters = 0;
        for (var index = 0; index < count; index++)
        {
            token.ThrowIfCancellationRequested();
            var id = ids[index];
            if (id is null) continue;
            if (id.Length > MaximumDeletionIdentityCharacters || id.Length > MaximumDeletionInputCharacters - characters)
                throw new ArgumentException("Deletion identities exceed the input text limit.", nameof(ids));
            characters += id.Length; // Charge duplicates and ignored whitespace too.
            if (string.IsNullOrWhiteSpace(id)) continue;
            ValidateDeletionIdentity(id, nameof(ids));
            if (seen.Add(id)) captured.Add(id);
        }
        if (ids.Count != count)
            throw new ArgumentException("The deletion identity list changed during capture.", nameof(ids));
        return captured.ToArray();
    }

    private static void ValidateDeletionIdentity(string? id, string parameterName)
    {
        if (id is null || id.Length == 0 || id.Length > MaximumDeletionIdentityCharacters || string.IsNullOrWhiteSpace(id))
            throw new ArgumentException("A bounded nonempty deletion identity is required.", parameterName);
        for (var index = 0; index < id.Length; index++)
        {
            var value = id[index];
            if (char.IsControl(value))
                throw new ArgumentException("Deletion identities cannot contain control characters.", parameterName);
            if (char.IsHighSurrogate(value))
            {
                if (++index >= id.Length || !char.IsLowSurrogate(id[index]))
                    throw new ArgumentException("Deletion identities must contain valid Unicode.", parameterName);
            }
            else if (char.IsLowSurrogate(value))
                throw new ArgumentException("Deletion identities must contain valid Unicode.", parameterName);
        }
    }

    private async Task<int> DeleteMessagesWithDeferredBlobsAsync(string[] ids, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (ids.Length == 0) return 0;
        if (ids.Length > MaximumDeletionInputIds)
            throw new InvalidOperationException("The direct message deletion request exceeds its admitted target limit.");
        // The whole-set JSON is used only for admission; selected effects stay
        // in smaller bounded statements inside one writer transaction.
        var allIdsJson = DataJsonSerializer.SerializeStrings(ids);
        var lease = await AcquireOperationLeaseAsync(token);
        await using var profilePhysical1 = RetainProfileSqlResource(lease);
        using var leaseExecution = profilePhysical1.EnterLifecycleExecution();
        try
        {
            await InitializeCoreAsync(token);
            var connection = await OpenConnectionAsync(token);
            await using var profilePhysical2 = RetainProfileSqlResource(connection);
            try
            {
                await RequireDeletionForeignKeysAsync(connection, token);
                var transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: false));
                using var profilePhysical3 = RetainProfileSqlResourceSynchronously(transaction);
                try
                {
                    // The reserved-owner observation and every batch share the same writer
                    // lock. A later target cannot appear after admission, and a failure in
                    // any batch rolls the entire transaction back before return.
        var reserved = await ScalarAsync<long>(connection, """
            SELECT EXISTS(SELECT 1 FROM messages
                WHERE id IN (SELECT value FROM json_each($scope))
                  AND account_id COLLATE BINARY = $legacySampleAccountId);
            """, token, transaction,
                        ("$scope", allIdsJson), ("$legacySampleAccountId", LegacySampleMailboxIdentity.AccountId));
                    if (reserved != 0)
                        throw new InvalidOperationException("Legacy sample-account messages require explicit recovery review before deletion.");

                    var deleted = 0;
                    const int batchSize = 2000;
                    for (var offset = 0; offset < ids.Length; offset += batchSize)
                    {
                        token.ThrowIfCancellationRequested();
                        var batch = ids.AsSpan(offset, Math.Min(batchSize, ids.Length - offset)).ToArray();
                        var json = DataJsonSerializer.SerializeStrings(batch);
                        await RequireBoundedDeletionMessagesAsync(connection, transaction, accountScope: false, json, token);
                        await CaptureDeferredBlobReferencesAsync(connection, transaction, accountScope: false, json, token);

                        // Calculate the exact remaining counts while selected folder IDs are
                        // still present. Count update and deletion are one atomic SQL unit.
            await ExecuteNonQueryAsync(connection, """
                UPDATE folders SET
                    total_count = (SELECT COUNT(*) FROM messages m WHERE m.folder_id = folders.id
                        AND m.id NOT IN (SELECT value FROM json_each($scope))),
                    unread_count = (SELECT COUNT(*) FROM messages m WHERE m.folder_id = folders.id AND m.is_read = 0
                        AND m.id NOT IN (SELECT value FROM json_each($scope)))
                WHERE id IN (SELECT folder_id FROM messages WHERE id IN (SELECT value FROM json_each($scope)));
                DELETE FROM messages_fts WHERE message_id IN
                    (SELECT id FROM messages WHERE id IN (SELECT value FROM json_each($scope)));
                DELETE FROM operation_queue WHERE message_id IN
                    (SELECT id FROM messages WHERE id IN (SELECT value FROM json_each($scope)));
                DELETE FROM provider_message_aliases WHERE message_id IN
                    (SELECT id FROM messages WHERE id IN (SELECT value FROM json_each($scope)));
                DELETE FROM provider_message_locations WHERE message_id IN
                    (SELECT id FROM messages WHERE id IN (SELECT value FROM json_each($scope)));
                DELETE FROM attachments WHERE message_id IN
                    (SELECT id FROM messages WHERE id IN (SELECT value FROM json_each($scope)));
                DELETE FROM mime_parts WHERE message_id IN
                    (SELECT id FROM messages WHERE id IN (SELECT value FROM json_each($scope)));
                DELETE FROM message_labels WHERE message_id IN
                    (SELECT id FROM messages WHERE id IN (SELECT value FROM json_each($scope)));
                DELETE FROM cleaning_search_candidates WHERE message_id IN
                    (SELECT id FROM messages WHERE id IN (SELECT value FROM json_each($scope)));
                DELETE FROM messages WHERE id IN (SELECT value FROM json_each($scope));
                """, token, transaction, ("$scope", json));
                        var batchDeleted = checked((int)await ScalarAsync<long>(connection, "SELECT changes();", token, transaction));
                        deleted = checked(deleted + batchDeleted);
                    }
                    // Missing parent IDs grant no ownership of pre-existing orphan child
                    // rows. Import receipts, manifests and cleanup evidence are retained.
                    await transaction.CommitAsync(token);
                    return deleted;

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

    private async Task<AccountLocalDataDeletionResult> DeleteAccountWithDeferredBlobsAsync(
        string accountId, CancellationToken token, AccountRemovalIntentMutation intentMutation)
    {
        ArgumentNullException.ThrowIfNull(intentMutation);
        if (LegacySampleMailboxIdentity.IsReservedAccountId(accountId))
            throw new InvalidOperationException("Legacy sample-account data requires explicit recovery review before deletion.");
        var lease = await AcquireOperationLeaseAsync(token);
        await using var profilePhysical4 = RetainProfileSqlResource(lease);
        using var leaseExecution = profilePhysical4.EnterLifecycleExecution();
        try
        {
            await InitializeCoreAsync(token);
            var connection = await OpenConnectionAsync(token);
            await using var profilePhysical5 = RetainProfileSqlResource(connection);
            try
            {
                await RequireDeletionForeignKeysAsync(connection, token);
                var transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: false));
                using var profilePhysical6 = RetainProfileSqlResourceSynchronously(transaction);
                try
                {
                    await RequireAccountRemovalMutationAsync(connection, transaction, accountId, intentMutation, token);
                    await RequireNoUnsettledMailCleaningForAccountRemovalAsync(connection, transaction, accountId, token).ConfigureAwait(false);
                    if(await ScalarAsync<long>(connection,"""
                        SELECT EXISTS(SELECT 1 FROM rule_future_arrivals work JOIN rule_future_activations a ON a.id=work.activation_id
                            WHERE a.owner_account_id=$account COLLATE BINARY AND a.phase<>4 AND work.state IN(3,5));
                        """,token,transaction,("$account",accountId)).ConfigureAwait(false)!=0)
                        throw new InvalidOperationException("Account deletion is held because an entered or unknown future action needs review.");
                    // A retained S21 intent contains mailbox paths and UID history without
                    // an account FK. Hold before any deletion when its privacy lifecycle is
                    // unresolved; schema 53 also rejects direct account-row deletion.
        if (await ScalarAsync<long>(connection, """
                SELECT EXISTS(SELECT 1 FROM imap_destination_scan_intents
                    WHERE account_id IS $account);
                """, token, transaction, ("$account", accountId)) != 0)
                        throw new InvalidOperationException(
                            "Account deletion is held because an IMAP destination scan intent needs review.");
                    await RequireNoLegacySamplePimCandidatesForAccountDeletionAsync(
                        connection, transaction, accountId, token);
                    await RequireNoLegacySampleCrossAccountHistoryForDeletionAsync(
                        connection, transaction, accountId, token);
                    await RequireSameOwnerHistoryForAccountDeletionAsync(
                        connection, transaction, accountId, token);
                    var stopFootprint = await InspectProviderContentStopRemovalFootprintInTransactionAsync(
                        connection, transaction, accountId, intentMutation.OperationId, intentMutation.ExpectedGeneration, token).ConfigureAwait(false);
                    await RequireBoundedDeletionMessagesAsync(connection, transaction, accountScope: true, accountId, token);
                    // Independent FKs do not prove composite account/folder/label ownership.
                    // Check both directions, including missing referenced endpoints: a
                    // cascade through any such association would exceed or obscure the
                    // selected account's scope.
        var foreignAssociation = await ScalarAsync<long>(connection, """
            SELECT (NOT EXISTS(SELECT 1 FROM accounts WHERE id = $account) AND
                    (EXISTS(SELECT 1 FROM messages WHERE account_id = $account)
                     OR EXISTS(SELECT 1 FROM folders WHERE account_id = $account)
                     OR EXISTS(SELECT 1 FROM labels WHERE account_id = $account)))
              OR EXISTS(SELECT 1 FROM messages m LEFT JOIN folders f ON f.id = m.folder_id
                WHERE (m.account_id = $account AND
                       (f.id IS NULL OR f.account_id IS NOT m.account_id))
                   OR (f.account_id = $account AND m.account_id IS NOT f.account_id))
              OR EXISTS(SELECT 1 FROM message_labels ml
                LEFT JOIN messages m ON m.id = ml.message_id
                LEFT JOIN labels l ON l.id = ml.label_id
                WHERE (m.account_id = $account AND
                       (l.id IS NULL OR l.account_id IS NOT m.account_id))
                   OR (l.account_id = $account AND
                       (m.id IS NULL OR m.account_id IS NOT l.account_id)));
            """, token, transaction, ("$account", accountId));
                    if (foreignAssociation != 0)
                        throw new InvalidOperationException("Account deletion is held because folder or label ownership needs review.");
                    var summary = await ReadDeletionAccountSummaryAsync(connection, transaction, accountId, token);
                    var deferred = await CaptureDeferredBlobReferencesAsync(connection, transaction, accountScope: true, accountId, token);
                    // The DELETE fence only admits this transient stage inside the
                    // selected transaction. Rollback restores MutationAdmitted.
                    var retiredAtUtc = DateTimeOffset.UtcNow;
        await ExecuteNonQueryAsync(connection, """
            UPDATE account_removal_intents SET stage = 'DeletingLocal', updated_at_utc = $now
            WHERE account_id = $account AND operation_id = $operation;
            """, token, transaction, ("$now", FormatInstant(retiredAtUtc)),
                        ("$account", accountId), ("$operation", intentMutation.OperationId));
                    if (stopFootprint.HasAnyStopHistory)
                        await RetireProviderContentStopForAccountDeletionInTransactionAsync(
                            connection, transaction, accountId, intentMutation.OperationId, intentMutation.ExpectedGeneration,
                            stopFootprint, retiredAtUtc, token).ConfigureAwait(false);
        await ExecuteNonQueryAsync(connection, """
            DELETE FROM messages_fts WHERE message_id IN (SELECT id FROM messages WHERE account_id = $account);
            DELETE FROM provider_message_aliases WHERE account_id = $account
                OR message_id IN (SELECT id FROM messages WHERE account_id = $account);
            DELETE FROM provider_message_locations WHERE account_id = $account
                OR message_id IN (SELECT id FROM messages WHERE account_id = $account);
            DELETE FROM operation_queue WHERE account_id = $account
                OR message_id IN (SELECT id FROM messages WHERE account_id = $account);
            DELETE FROM sync_checkpoints WHERE account_id = $account;
            DELETE FROM mail_subscription_entries WHERE account_id = $account;
            DELETE FROM rule_future_arrivals WHERE activation_id IN
                (SELECT id FROM rule_future_activations WHERE owner_account_id=$account COLLATE BINARY);
            DELETE FROM rule_future_activations WHERE owner_account_id=$account COLLATE BINARY;
            DELETE FROM mail_cleaning_cohort_batches WHERE cohort_id IN
                (SELECT id FROM mail_cleaning_cohorts WHERE owner_account_id=$account COLLATE BINARY);
            DELETE FROM mail_cleaning_cohort_members WHERE cohort_id IN
                (SELECT id FROM mail_cleaning_cohorts WHERE owner_account_id=$account COLLATE BINARY);
            DELETE FROM mail_cleaning_cohorts WHERE owner_account_id=$account COLLATE BINARY;
            DELETE FROM contacts WHERE source_account_id = $account;
            DELETE FROM calendar_events WHERE source_account_id = $account;
            -- Clear only this admitted account's links before deleting its
            -- messages. The ownership preflight above has already rejected
            -- foreign or missing endpoints in either direction.
            DELETE FROM message_labels WHERE message_id IN
                (SELECT id FROM messages WHERE account_id = $account);
            DELETE FROM messages WHERE account_id = $account;
            DELETE FROM identities WHERE account_id = $account;
            DELETE FROM labels WHERE account_id = $account;
            DELETE FROM threads WHERE account_id = $account;
            DELETE FROM folders WHERE account_id = $account;
            DELETE FROM accounts WHERE id = $account;
            """, token, transaction, ("$account", accountId));
                    await WriteAccountRemovalSqlStageAsync(connection, transaction, accountId,
                        intentMutation.OperationId, AccountRemovalSqlStage.LocalDeleted, token);
                    await RequireAccountRemovalPopLifecycleOutcomeAsync(connection, transaction,
                        accountId, intentMutation.OperationId, intentMutation.ExpectedGeneration,
                        intentMutation.Mode, terminalDeleted: true, cancellationToken: token);
                    await transaction.CommitAsync(token);
                    return new AccountLocalDataDeletionResult(summary.AccountExists, summary.FolderCount,
                        summary.MessageCount, summary.AttachmentCount, summary.AttachmentBytes,
                        summary.PendingOperationCount, summary.SyncCheckpointCount, DeletedBlobFileCount: 0,
                        summary.ContactCount, summary.CalendarEventCount) { DeferredBlobReferenceCount = deferred };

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

    private static async Task RequireDeletionForeignKeysAsync(SqliteConnection connection, CancellationToken token)
    {
        await ExecuteNonQueryAsync(connection, "PRAGMA foreign_keys = ON;", token);
        if (await ScalarAsync<long>(connection, "PRAGMA foreign_keys;", token) != 1)
            throw new InvalidOperationException("Deferred deletion requires foreign-key enforcement.");
    }

    private static async Task<AccountLocalDataSummary> ReadDeletionAccountSummaryAsync(
        SqliteConnection connection, SqliteTransaction transaction, string accountId, CancellationToken token)
    {
        async Task<long> Count(string sql) => await ScalarAsync<long>(connection, sql, token, transaction, ("$account", accountId));
        return new AccountLocalDataSummary(
            await Count("SELECT COUNT(*) FROM accounts WHERE id = $account;") != 0,
            await Count("SELECT COUNT(*) FROM folders WHERE account_id = $account;"),
            await Count("SELECT COUNT(*) FROM messages WHERE account_id = $account;"),
            await Count("SELECT COUNT(*) FROM attachments WHERE message_id IN (SELECT id FROM messages WHERE account_id = $account);"),
            await Count("SELECT COALESCE(SUM(size_bytes), 0) FROM attachments WHERE message_id IN (SELECT id FROM messages WHERE account_id = $account);"),
            await Count("SELECT COUNT(*) FROM operation_queue WHERE (account_id = $account OR message_id IN (SELECT id FROM messages WHERE account_id = $account)) AND status NOT IN ('completed','cancelled');"),
            await Count("SELECT COUNT(*) FROM sync_checkpoints WHERE account_id = $account;"),
            await Count("SELECT COUNT(*) FROM contacts WHERE source_account_id = $account;"),
            await Count("SELECT COUNT(*) FROM calendar_events WHERE source_account_id = $account;"));
    }

    private static async Task RequireBoundedDeletionMessagesAsync(SqliteConnection connection,
        SqliteTransaction transaction, bool accountScope, string scope, CancellationToken token)
    {
        var predicate = accountScope ? "account_id = $scope" : "id IN (SELECT value FROM json_each($scope))";
        // Gate the CTE's shared selected-ID materialization too, including messages
        // with no blobs. SQL lengths are inspected without fetching source text.
        var command = CreateCommand(connection, $$"""
            WITH bounded AS (SELECT id, account_id, folder_id FROM messages WHERE {{predicate}} LIMIT $scan)
            SELECT COUNT(*), COALESCE(SUM(length(CAST(id AS BLOB)) + length(CAST(account_id AS BLOB))
                    + length(CAST(folder_id AS BLOB))),0),
                COALESCE(SUM(CASE WHEN typeof(id) != 'text' OR typeof(account_id) != 'text'
                    OR typeof(folder_id) != 'text' OR length(CAST(id AS BLOB)) > $field
                    OR length(CAST(account_id AS BLOB)) > $field OR length(CAST(folder_id AS BLOB)) > $field
                    THEN 1 ELSE 0 END),0)
            FROM bounded;
            """, transaction);
        await using var profilePhysical7 = RetainProfileSqlResource(command);
        try
        {
            AddParameter(command, "$scope", scope);
            AddParameter(command, "$scan", MaximumDeletionSourceMessages + 1);
            AddParameter(command, "$field", MaximumDeferredBlobFieldBytes);
            var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(token));
            await using var profilePhysical8 = RetainProfileSqlResource(reader);
            try
            {
                if (!await reader.ReadAsync(token) || reader.GetInt64(0) > MaximumDeletionSourceMessages ||
                    reader.GetInt64(1) > MaximumDeferredBlobTextBytes || reader.GetInt64(2) != 0)
                    throw new InvalidOperationException("Deletion is held because the complete message scope exceeds its limits or needs review.");

            }
            catch (Exception profileBodyFailure)
            {profilePhysical8.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical7.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    private static string DeferredBlobReferenceCte(bool accountScope)
    {
        // Only fixed internal scope SQL is selected; caller values remain bound.
        var selectedIds = accountScope
            ? "SELECT id FROM messages WHERE account_id = $scope"
            : "SELECT id FROM messages WHERE id IN (SELECT value FROM json_each($scope))";
        return $$"""
            WITH selected_ids AS ({{selectedIds}}), reference_rows AS (
                SELECT 'RawMime' AS reference_kind, m.id AS reference_id, m.id AS message_id,
                    m.account_id, m.raw_mime_storage_key AS storage_key,
                    NULL AS plaintext_length, NULL AS content_hash, c.creation_token
                FROM messages m JOIN selected_ids s ON s.id = m.id
                LEFT JOIN local_import_message_creations c ON c.message_id = m.id
                WHERE m.raw_mime_storage_key IS NOT NULL
                UNION ALL
                SELECT 'Attachment', a.id, a.message_id, m.account_id, a.storage_key,
                    a.size_bytes, a.content_hash, c.creation_token
                FROM attachments a JOIN selected_ids s ON s.id = a.message_id
                LEFT JOIN messages m ON m.id = a.message_id
                LEFT JOIN local_import_message_creations c ON c.message_id = a.message_id
                UNION ALL
                SELECT 'MimePart', CAST(p.id AS TEXT), p.message_id, m.account_id, p.storage_key,
                    p.size_bytes, NULL, c.creation_token
                FROM mime_parts p JOIN selected_ids s ON s.id = p.message_id
                LEFT JOIN messages m ON m.id = p.message_id
                LEFT JOIN local_import_message_creations c ON c.message_id = p.message_id
            )
            """;
    }

    private static async Task<long> CaptureDeferredBlobReferencesAsync(SqliteConnection connection,
        SqliteTransaction transaction, bool accountScope, string scope, CancellationToken token)
    {
        var cte = DeferredBlobReferenceCte(accountScope);
        // The bounded prefix is ONLY an admission probe. If it overflows or is
        // malformed, no candidate or deletion is committed. Original SQLite TEXT
        // is copied in SQL, never decoded/re-encoded through permissive CLR text.
        var inspection = cte + "\n" + """
            , bounded AS (SELECT * FROM reference_rows LIMIT $scan)
            SELECT COUNT(*),
                COALESCE(SUM(COALESCE(length(CAST(reference_id AS BLOB)),0)
                    + COALESCE(length(CAST(message_id AS BLOB)),0)
                    + COALESCE(length(CAST(account_id AS BLOB)),0)
                    + COALESCE(length(CAST(storage_key AS BLOB)),0)
                    + COALESCE(length(CAST(content_hash AS BLOB)),0)
                    + COALESCE(length(CAST(creation_token AS BLOB)),0)),0),
                COALESCE(SUM(CASE WHEN
                    typeof(reference_id) != 'text' OR typeof(message_id) != 'text'
                    OR typeof(account_id) NOT IN ('null','text') OR typeof(storage_key) != 'text'
                    OR typeof(content_hash) NOT IN ('null','text') OR typeof(creation_token) NOT IN ('null','text')
                    OR typeof(plaintext_length) NOT IN ('null','integer') OR plaintext_length < 0
                    OR length(CAST(reference_id AS BLOB)) > $field
                    OR length(CAST(message_id AS BLOB)) > $field
                    OR length(CAST(account_id AS BLOB)) > $field
                    OR length(CAST(storage_key AS BLOB)) > $field
                    OR length(CAST(content_hash AS BLOB)) > $field
                    OR length(CAST(creation_token AS BLOB)) > $field
                    THEN 1 ELSE 0 END),0)
            FROM bounded;
            """;
        long count;
        {
            var command = CreateCommand(connection, inspection, transaction);
            await using var profilePhysical9 = RetainProfileSqlResource(command);
            try
            {
                AddParameter(command, "$scope", scope);
                AddParameter(command, "$scan", MaximumDeferredBlobReferences + 1);
                AddParameter(command, "$field", MaximumDeferredBlobFieldBytes);
                var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(token));
                await using var profilePhysical10 = RetainProfileSqlResource(reader);
                try
                {
                    if (!await reader.ReadAsync(token)) throw new InvalidOperationException("Blob reference inspection did not return its summary.");
                    count = reader.GetInt64(0);
                    if (count > MaximumDeferredBlobReferences || reader.GetInt64(1) > MaximumDeferredBlobTextBytes || reader.GetInt64(2) != 0)
                        throw new InvalidOperationException("Deletion is held because complete blob reference evidence exceeds its limits or needs review.");

                }
                catch (Exception profileBodyFailure)
                {profilePhysical10.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
            }
            catch (Exception profileBodyFailure)
            {profilePhysical9.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
        }
        if (count == 0) return 0;
        await ExecuteNonQueryAsync(connection, cte + "\n" + """
            INSERT INTO deferred_blob_deletion_candidates
                (operation_id, reason, reference_kind, reference_id, message_id, account_id,
                 storage_key, observed_plaintext_length, observed_content_hash,
                 observed_creation_token, captured_at_utc, state)
            SELECT $operation, $reason, reference_kind, reference_id, message_id, account_id,
                storage_key, plaintext_length, content_hash, creation_token, $captured, 'PendingVerification'
            FROM reference_rows;
            """, token, transaction, ("$scope", scope), ("$operation", Guid.NewGuid().ToString("N")),
            ("$reason", accountScope ? "AccountDelete" : "MessageDelete"), ("$captured", FormatInstant(DateTimeOffset.UtcNow)));
        if (await ScalarAsync<long>(connection, "SELECT changes();", token, transaction) != count)
            throw new InvalidOperationException("Blob reference capture changed before metadata deletion.");
        return count;
    }
}
