using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Tapal.Core.Domain;
using Tapal.Data.Store.Blob;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    public async Task<LocalImportMessageRollbackDisposition> RollbackOwnedImportMessageAsync(
        LocalImportOwnedItem expected, LocalImportMessageRollbackLimits limits,
        DateTimeOffset rolledBackAtUtc, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(limits);
        ArgumentException.ThrowIfNullOrWhiteSpace(expected.RunFingerprint);
        ArgumentException.ThrowIfNullOrWhiteSpace(expected.LocalId);
        if (expected.Kind != LocalImportOwnedItemKind.Message ||
            expected.State is not (LocalImportOwnedItemState.Planned or LocalImportOwnedItemState.Committed))
            throw new ArgumentException("An active message receipt is required.", nameof(expected));
        if (limits.MaximumBlobBytes <= 0 || limits.MaximumBlobBytes > Array.MaxLength ||
            limits.MaximumAggregateBytes <= 0 || limits.MaximumAttachments < 0 ||
            limits.MaximumAttachments > int.MaxValue - 2)
            throw new ArgumentOutOfRangeException(nameof(limits));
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
                await ExecuteNonQueryAsync(connection, "PRAGMA foreign_keys = ON;", cancellationToken);
                if (await ScalarAsync<long>(connection, "PRAGMA foreign_keys;", cancellationToken) != 1)
                    throw new InvalidOperationException("Rollback requires foreign-key enforcement.");
                var transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: false));
                using var profilePhysical3 = RetainProfileSqlResourceSynchronously(transaction);
                try
                {
                    var receipt = await ReadRollbackReceiptAsync(connection, transaction, expected, cancellationToken);
                    // A receipt is not permission to remove or change a retained sample row.
                    // Check both its recorded account and the actual current message owner.
                    if (LegacySampleMailboxIdentity.IsReservedAccountId(receipt?.Account) ||
            await ScalarAsync<long>(connection, """
                SELECT EXISTS(SELECT 1 FROM messages
                    WHERE id = $id COLLATE BINARY
                      AND account_id = $reserved COLLATE BINARY);
                """, cancellationToken, transaction,
                            ("$id", expected.LocalId),
                            ("$reserved", LegacySampleMailboxIdentity.AccountId)) != 0)
                        throw new InvalidOperationException("Legacy sample-account import rollback needs recovery review.");
                    if (receipt is null || receipt.Creation != expected.MessageCreation)
                        return LocalImportMessageRollbackDisposition.ReceiptChanged;

                    var creation = receipt.Creation;
                    LocalImportMessageRollbackDisposition disposition;
                    if (creation is null || expected.State != LocalImportOwnedItemState.Committed ||
                        LocalImportFingerprint.ClassifyMessage(expected.ContentFingerprint) != LocalImportMessageFingerprintKind.RawMimeBytesV2)
                    {
                        disposition = LocalImportMessageRollbackDisposition.PreservedUnverified;
                    }
                    else if (await ScalarAsync<long>(connection, "SELECT COUNT(*) FROM messages WHERE id = $id;",
                                 cancellationToken, transaction, ("$id", expected.LocalId)) == 0)
                    {
                        // No blob deletion or orphan-row removal is inferred from absence.
                        disposition = LocalImportMessageRollbackDisposition.AlreadyMissing;
                    }
                    else
                    {
                        disposition = await InspectOwnedImportRollbackAsync(connection, transaction, expected,
                            creation, limits, cancellationToken);
                        if (disposition == LocalImportMessageRollbackDisposition.Removed)
                        {
                            // Message FTS has no creation-dirty trigger. Do not delete child rows
                            // before the guarded parent DELETE: their triggers dirty it.
                await ExecuteNonQueryAsync(connection, """
                    DELETE FROM messages_fts WHERE message_id = $id;
                    """, cancellationToken, transaction, ("$id", expected.LocalId));
                await ExecuteNonQueryAsync(connection, """
                    DELETE FROM messages WHERE id = $id AND account_id = $account AND folder_id = $folder
                      AND EXISTS (SELECT 1 FROM local_import_message_creations AS creation
                          WHERE creation.message_id = messages.id AND creation.creation_token = $token
                            AND creation.account_id = $account AND creation.folder_id = $folder
                            AND creation.content_fingerprint = $fingerprint AND creation.is_pristine = 1
                            AND creation.raw_storage_key = messages.raw_mime_storage_key);
                    """, cancellationToken, transaction,
                                ("$id", expected.LocalId), ("$account", creation.AccountId), ("$folder", creation.FolderId),
                                ("$token", creation.CreationToken), ("$fingerprint", expected.ContentFingerprint));
                            if (await ScalarAsync<long>(connection, "SELECT changes();", cancellationToken, transaction) != 1)
                                throw new InvalidOperationException("Import creation changed before guarded removal.");
                            // FK cascades normally remove these. Explicit cleanup documents
                            // the permitted child set; provider/queue/alias rows were rejected.
                await ExecuteNonQueryAsync(connection, """
                    DELETE FROM mime_parts WHERE message_id = $id;
                    DELETE FROM attachments WHERE message_id = $id;
                    DELETE FROM message_labels WHERE message_id = $id;
                    DELETE FROM cleaning_search_candidates WHERE message_id = $id;
                    DELETE FROM local_import_message_creations WHERE message_id = $id;
                    INSERT INTO local_import_blob_cleanup_requests
                        (creation_token, message_id, requested_at_utc, reason, state)
                    VALUES ($token, $id, $at, 'Rollback', 'Pending');
                    """, cancellationToken, transaction, ("$id", expected.LocalId),
                                ("$token", creation.CreationToken), ("$at", FormatInstant(rolledBackAtUtc)));
                            await RecalculateFolderCountsAsync(connection, creation.AccountId, cancellationToken, transaction);
                        }
                    }

                    var terminal = disposition is LocalImportMessageRollbackDisposition.Removed or LocalImportMessageRollbackDisposition.AlreadyMissing
                        ? LocalImportOwnedItemState.RolledBack : LocalImportOwnedItemState.Preserved;
        await ExecuteNonQueryAsync(connection, """
            UPDATE local_import_owned_items SET state = $terminal, updated_at_utc = $at
            WHERE run_fingerprint = $run AND item_kind = 'Message' AND local_id = $id
              AND content_fingerprint = $fingerprint AND state = $state
              AND recorded_at_utc = $recorded AND updated_at_utc = $updated
              AND creation_token IS $token AND account_id IS $account AND folder_id IS $folder;
            """, cancellationToken, transaction,
                        ("$terminal", terminal.ToString()), ("$at", FormatInstant(rolledBackAtUtc)),
                        ("$run", expected.RunFingerprint), ("$id", expected.LocalId),
                        ("$fingerprint", expected.ContentFingerprint), ("$state", expected.State.ToString()),
                        ("$recorded", FormatInstant(expected.RecordedAtUtc)), ("$updated", FormatInstant(expected.UpdatedAtUtc)),
                        ("$token", receipt.Token), ("$account", receipt.Account), ("$folder", receipt.Folder));
                    if (await ScalarAsync<long>(connection, "SELECT changes();", cancellationToken, transaction) != 1)
                        throw new InvalidOperationException("The import receipt changed before rollback commit.");
                    await transaction.CommitAsync(cancellationToken);
                    return disposition;
                    // Publication manifests and files survive every outcome. A Pending
                    // cleanup request is durable intent, not permission for blind deletion.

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

    private static async Task<RollbackReceipt?> ReadRollbackReceiptAsync(SqliteConnection connection,
        SqliteTransaction transaction, LocalImportOwnedItem expected, CancellationToken cancellationToken)
    {
        var command = CreateCommand(connection, """
            SELECT creation_token, account_id, folder_id FROM local_import_owned_items
            WHERE run_fingerprint = $run AND item_kind = 'Message' AND local_id = $id
              AND content_fingerprint = $fingerprint AND state = $state
              AND recorded_at_utc = $recorded AND updated_at_utc = $updated;
            """, transaction);
        await using var profilePhysical4 = RetainProfileSqlResource(command);
        try
        {
            AddParameter(command, "$run", expected.RunFingerprint);
            AddParameter(command, "$id", expected.LocalId);
            AddParameter(command, "$fingerprint", expected.ContentFingerprint);
            AddParameter(command, "$state", expected.State.ToString());
            AddParameter(command, "$recorded", FormatInstant(expected.RecordedAtUtc));
            AddParameter(command, "$updated", FormatInstant(expected.UpdatedAtUtc));
            var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(cancellationToken));
            await using var profilePhysical5 = RetainProfileSqlResource(reader);
            try
            {
                if (!await reader.ReadAsync(cancellationToken)) return null;
                var token = reader.IsDBNull(0) ? null : reader.GetString(0);
                var account = reader.IsDBNull(1) ? null : reader.GetString(1);
                var folder = reader.IsDBNull(2) ? null : reader.GetString(2);
                LocalImportMessageCreationIdentity? creation = null;
                if (token is not null && Guid.TryParseExact(token, "N", out var parsed) &&
                    token == parsed.ToString("N") && !string.IsNullOrWhiteSpace(account) && !string.IsNullOrWhiteSpace(folder))
                    creation = new(token, account, folder);
                return new(token, account, folder, creation);

            }
            catch (Exception profileBodyFailure)
            {profilePhysical5.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical4.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    private async Task<LocalImportMessageRollbackDisposition> InspectOwnedImportRollbackAsync(
        SqliteConnection connection, SqliteTransaction transaction, LocalImportOwnedItem expected,
        LocalImportMessageCreationIdentity creation, LocalImportMessageRollbackLimits limits,
        CancellationToken cancellationToken)
    {
        var id = expected.LocalId;
        if (await ScalarAsync<long>(connection, """
            SELECT COUNT(*) FROM messages AS m
            JOIN local_import_message_creations AS c ON c.message_id = m.id
            JOIN accounts AS a ON a.id = m.account_id
            JOIN folders AS f ON f.id = m.folder_id AND f.account_id = m.account_id
            WHERE m.id = $id AND m.account_id = $account AND m.folder_id = $folder
              AND c.creation_token = $token AND c.account_id = $account AND c.folder_id = $folder
              AND c.content_fingerprint = $fingerprint AND c.raw_storage_key = m.raw_mime_storage_key
              AND c.is_pristine = 1 AND a.provider_kind IN ('AppleMailImport','ThunderbirdImport','Maildir');
            """, cancellationToken, transaction, ("$id", id), ("$account", creation.AccountId),
            ("$folder", creation.FolderId), ("$token", creation.CreationToken),
            ("$fingerprint", expected.ContentFingerprint)) != 1)
            return LocalImportMessageRollbackDisposition.PreservedChanged;
        if (await ScalarAsync<long>(connection, """
            SELECT EXISTS(SELECT 1 FROM operation_queue WHERE message_id = $id)
              OR EXISTS(SELECT 1 FROM message_labels WHERE message_id = $id)
              OR EXISTS(SELECT 1 FROM provider_message_locations WHERE message_id = $id)
              OR EXISTS(SELECT 1 FROM provider_message_aliases WHERE message_id = $id)
              OR EXISTS(SELECT 1 FROM local_import_legacy_aliases WHERE item_kind = 'Message'
                  AND (canonical_id = $id OR legacy_id = $id))
              OR EXISTS(SELECT 1 FROM local_import_owned_items WHERE item_kind = 'Message' AND local_id = $id
                  AND run_fingerprint != $run AND state IN ('Planned','Committed'))
              OR EXISTS(SELECT 1 FROM local_import_blob_cleanup_requests WHERE creation_token = $token);
            """, cancellationToken, transaction, ("$id", id), ("$run", expected.RunFingerprint),
            ("$token", creation.CreationToken)) != 0)
            return LocalImportMessageRollbackDisposition.PreservedChanged;

        var plans = new List<RollbackBlob>();
        long total = 0;
        {
            var command = CreateCommand(connection, """
            SELECT ordinal, storage_key, plaintext_length, content_hash, state, message_id
            FROM local_import_blob_publications WHERE creation_token = $token
            ORDER BY ordinal LIMIT $limit;
            """, transaction);
            await using var profilePhysical6 = RetainProfileSqlResource(command);
            try
            {
                AddParameter(command, "$token", creation.CreationToken);
                AddParameter(command, "$limit", limits.MaximumAttachments + 2);
                var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(cancellationToken));
                await using var profilePhysical7 = RetainProfileSqlResource(reader);
                try
                {
                    while (await reader.ReadAsync(cancellationToken))
                    {
                        var length = reader.GetInt64(2);
                        var hash = reader.GetString(3);
                        if (plans.Count > limits.MaximumAttachments || reader.GetInt64(0) != plans.Count - 1 ||
                            string.IsNullOrWhiteSpace(reader.GetString(1)) ||
                            length < 0 || length > limits.MaximumBlobBytes || length > limits.MaximumAggregateBytes - total ||
                            hash.Length != 64 || hash.Any(character => !(character is >= '0' and <= '9' or >= 'a' and <= 'f')) ||
                            reader.GetString(4) != "Committed" || reader.GetString(5) != id)
                            return LocalImportMessageRollbackDisposition.PreservedUnverified;
                        plans.Add(new(reader.GetString(1), (int)length, hash));
                        total += length;
                    }

                }
                catch (Exception profileBodyFailure)
                {profilePhysical7.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
            }
            catch (Exception profileBodyFailure)
            {profilePhysical6.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
        }
        if (plans.Count == 0 || plans[0].Length == 0 ||
            !MatchesImportStorageKey(plans[0].Key, $"raw/import-raw-{creation.CreationToken}.eml"))
            return LocalImportMessageRollbackDisposition.PreservedUnverified;
        if (await ScalarAsync<long>(connection, """
            SELECT COUNT(*) FROM messages WHERE id = $id AND raw_mime_storage_key = $key;
            """, cancellationToken, transaction, ("$id", id), ("$key", plans[0].Key)) != 1 ||
            await ScalarAsync<long>(connection, "SELECT COUNT(*) FROM mime_parts WHERE message_id = $id;",
                cancellationToken, transaction, ("$id", id)) != 1 ||
            await ScalarAsync<long>(connection, """
                SELECT COUNT(*) FROM mime_parts WHERE message_id = $id AND content_type = 'message/rfc822'
                  AND file_name IS NULL AND size_bytes = $length AND storage_key = $key;
                """, cancellationToken, transaction, ("$id", id), ("$length", plans[0].Length), ("$key", plans[0].Key)) != 1 ||
            await ScalarAsync<long>(connection, "SELECT COUNT(*) FROM attachments WHERE message_id = $id;",
                cancellationToken, transaction, ("$id", id)) != plans.Count - 1)
            return LocalImportMessageRollbackDisposition.PreservedChanged;

        for (var index = 0; index < plans.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var plan = plans[index];
            if (await ScalarAsync<long>(connection, """
                SELECT EXISTS(SELECT 1 FROM messages WHERE id != $id AND raw_mime_storage_key = $key)
                  OR EXISTS(SELECT 1 FROM attachments WHERE message_id != $id AND storage_key = $key)
                  OR EXISTS(SELECT 1 FROM mime_parts WHERE message_id != $id AND storage_key = $key);
                """, cancellationToken, transaction, ("$id", id), ("$key", plan.Key)) != 0)
                return LocalImportMessageRollbackDisposition.PreservedChanged;
            byte[]? bytes = null;
            try
            {
                bytes = await blobStore.ReadBytesWithoutMigrationAsync(plan.Key, plan.Length, cancellationToken);
                if (bytes is null) return LocalImportMessageRollbackDisposition.PreservedUnverified;
                if (bytes.Length != plan.Length || Convert.ToHexStringLower(SHA256.HashData(bytes)) != plan.Hash)
                    return LocalImportMessageRollbackDisposition.PreservedChanged;
                if (index == 0)
                {
                    if (LocalImportFingerprint.ForMessageRawBytes(bytes) != expected.ContentFingerprint)
                        return LocalImportMessageRollbackDisposition.PreservedChanged;
                    continue;
                }
                var command = CreateCommand(connection, """
                    SELECT id, file_name, content_type, size_bytes, content_hash,
                        mime_metadata_known, content_id, disposition
                    FROM attachments WHERE message_id = $id AND storage_key = $key;
                    """, transaction);
                await using var profilePhysical8 = RetainProfileSqlResource(command);
                try
                {
                    AddParameter(command, "$id", id);
                    AddParameter(command, "$key", plan.Key);
                    var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(cancellationToken));
                    await using var profilePhysical9 = RetainProfileSqlResource(reader);
                    try
                    {
                        if (!await reader.ReadAsync(cancellationToken) || reader.GetInt64(5) != 1)
                            return LocalImportMessageRollbackDisposition.PreservedUnverified;
                        var metadata = new AttachmentMimeMetadata(reader.IsDBNull(6) ? null : reader.GetString(6),
                            reader.IsDBNull(7) ? null : reader.GetString(7));
                        if (!IsValidImportAttachmentMimeMetadata(metadata) || string.IsNullOrEmpty(reader.GetString(1)) ||
                            string.IsNullOrWhiteSpace(reader.GetString(2)))
                            return LocalImportMessageRollbackDisposition.PreservedUnverified;
                        var rebuilt = AttachmentBlobStore.PlanImportAttachment(creation.CreationToken, index - 1,
                            reader.GetString(1), reader.GetString(2), bytes);
                        if (reader.GetString(0) != rebuilt.Attachment!.Id ||
                            !MatchesImportAttachmentStorageKey(plan.Key, rebuilt.StorageKey,
                                creation.CreationToken, index - 1, reader.GetString(1), rebuilt.Sha256) ||
                            reader.GetInt64(3) != plan.Length || reader.GetString(4) != plan.Hash ||
                            await reader.ReadAsync(cancellationToken))
                            return LocalImportMessageRollbackDisposition.PreservedChanged;

                    }
                    catch (Exception profileBodyFailure)
                    {profilePhysical9.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

                }
                catch (Exception profileBodyFailure)
                {profilePhysical8.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return LocalImportMessageRollbackDisposition.PreservedUnverified;
            }
            finally
            {
                if (bytes is not null) CryptographicOperations.ZeroMemory(bytes);
            }
        }
        return LocalImportMessageRollbackDisposition.Removed;
    }

    private sealed record RollbackReceipt(string? Token, string? Account, string? Folder,
        LocalImportMessageCreationIdentity? Creation);
    private sealed record RollbackBlob(string Key, int Length, string Hash);

    private static bool MatchesImportStorageKey(string recorded, string invariant)
    {
        // Import writers before invariant keys used Path.Combine. Admit only its
        // exact Windows spelling, without normalizing arbitrary stored paths.
        return string.Equals(recorded, invariant, StringComparison.Ordinal) ||
               string.Equals(recorded, invariant.Replace('/', '\\'), StringComparison.Ordinal);
    }

    private static bool MatchesImportAttachmentStorageKey(string recorded, string invariant,
        string creationToken, int ordinal, string originalFileName, string hash)
    {
        if (MatchesImportStorageKey(recorded, invariant)) return true;
        var prefix = $"attachments/import-attachment-{creationToken}-{ordinal.ToString(System.Globalization.CultureInfo.InvariantCulture)}/";
        var hashPrefix = hash[..16] + "-";
        // Prior Windows and POSIX writers both put the sanitized filename in
        // the physical key, but Path.GetFileName interpreted backslashes only
        // on Windows. Accept exactly those two old spellings for this receipt.
        var oldWindows = prefix + hashPrefix + AttachmentBlobStore.SafeFileName(originalFileName);
        if (MatchesImportStorageKey(recorded, oldWindows)) return true;
        var oldPosix = prefix + hashPrefix + AttachmentBlobStore.LegacyPosixSafeFileName(originalFileName);
        return string.Equals(recorded, oldPosix, StringComparison.Ordinal);
    }
}
