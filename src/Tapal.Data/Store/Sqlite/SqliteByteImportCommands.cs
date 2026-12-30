using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Tapal.Core.Domain;
using Tapal.Data.Store.Blob;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    // SQLite may contain historical rows written before today's import limits.
    // Bound those columns in SQL before a managed GetString/JSON projection.
    private const int MaximumImportProjectionCharacters = LocalImportByteResourcePolicy.MaximumProjectedTextCharacters;
    private const int MaximumHistoricalBodyBytes = 4 * MaximumImportProjectionCharacters;
    // JSON can escape one UTF-16 unit as six ASCII characters and adds array/string syntax.
    private const int MaximumHistoricalBccJsonBytes = 10 * MaximumImportProjectionCharacters + 2;
    private const int MaximumHistoricalAttachmentMetadataBytes = 4 * MaximumImportProjectionCharacters;
    private const int MaximumImportIdentityCharacters = 4096;
    // The selected legacy-ID generator can add angle brackets around one
    // projected MIME Message-ID after the parser has charged its text length.
    private const int MaximumLegacyCandidateCharacters = MaximumImportProjectionCharacters + 2;

    public Task<LocalImportMessageWriteResult> ImportMessageBytesAsync(
        LocalImportMessageWrite import, CancellationToken cancellationToken)
    {
        // The public call completes the snapshot before returning its task.
        // Callers may then release their parser document and borrowed payloads.
        var snapshot = ImportSnapshot.Capture(import, cancellationToken);
        return ImportMessageBytesCoreAsync(snapshot, cancellationToken);
    }

    private async Task<LocalImportMessageWriteResult> ImportMessageBytesCoreAsync(
        ImportSnapshot snapshot, CancellationToken cancellationToken)
    {
        using (snapshot)
        {
            // No retained sample-account row or import receipt may be created
            // through direct byte import, even if an old account is Maildir.
            if (LegacySampleMailboxIdentity.IsReservedAccountId(snapshot.Message.Summary.AccountId))
                return ImportConflict(snapshot.Message.Summary.Id);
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
                    await ExecuteNonQueryAsync(connection, "PRAGMA foreign_keys = ON;", cancellationToken);
                    var summary = snapshot.Message.Summary;
                    var fingerprint = LocalImportFingerprint.ForMessageRawBytes(snapshot.Raw);
                    var creation = Guid.NewGuid().ToString("N");
                    var plans = new List<ImportBlobPublication>();
                    var preservedLegacyCount = 0;

                    // The plan survives a later rollback or interrupted publication. It
                    // grants no message ownership and is never treated as committed mail.
                    {
                        var planning = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: false));
                        using var profilePhysical3 = RetainProfileSqlResourceSynchronously(planning);
                        try
                        {
                            if (!await IsMatchingEmlxObservationAsync(connection, planning, snapshot,
                                    fingerprint, cancellationToken))
                                throw new InvalidOperationException("The EMLX source observation does not match the import bytes or destination.");
                            if (!await IsImportDestinationAsync(connection, planning, summary, cancellationToken))
                                return ImportConflict(summary.Id);
                            var resolution = await ResolveByteImportCoreAsync(connection, planning, summary.Id,
                                snapshot.Candidates, summary.AccountId, summary.FolderId, snapshot.Raw,
                                fingerprint, snapshot.ImportedAtUtc, cancellationToken);
                            if (resolution.Kind != ByteImportResolutionKind.NewCanonical)
                            {
                                if (resolution.Kind == ByteImportResolutionKind.ExactExisting)
                                {
                                    var duplicateProblem = await InspectImportDuplicateAsync(connection, planning,
                                        resolution.MessageId!, snapshot, cancellationToken);
                                    if (duplicateProblem is not null) return new(duplicateProblem.Value, resolution.MessageId)
                                    {
                                        PreservedLegacyCandidateCount = resolution.PreservedLegacyCandidateCount
                                    };
                                    await LinkEmlxMessageAsync(connection, planning, snapshot,
                                        resolution.MessageId!, fingerprint, "Duplicate", null, cancellationToken);
                                    await planning.CommitAsync(cancellationToken);
                                }
                                return ImportResult(resolution);
                            }
                            if (!await IsNewImportSlotAsync(connection, planning, snapshot, cancellationToken))
                                return ImportConflict(summary.Id);
                            plans.Add(AttachmentBlobStore.PlanImportRaw(creation, snapshot.Raw));
                            for (var ordinal = 0; ordinal < snapshot.Attachments.Count; ordinal++)
                            {
                                cancellationToken.ThrowIfCancellationRequested();
                                var item = snapshot.Attachments[ordinal];
                                plans.Add(AttachmentBlobStore.PlanImportAttachment(creation, ordinal,
                                    item.FileName, item.ContentType, item.Content.Span));
                            }
                            for (var index = 0; index < plans.Count; index++)
                            {
                                var plan = plans[index];
                    await ExecuteNonQueryAsync(connection, """
                        INSERT INTO local_import_blob_publications (
                            creation_token, ordinal, message_id, storage_key, plaintext_length,
                            content_hash, state, created_at_utc)
                        VALUES ($creation, $ordinal, $messageId, $key, $length, $hash, 'Pending', $created);
                        """, cancellationToken, planning,
                                    ("$creation", creation), ("$ordinal", index - 1), ("$messageId", summary.Id),
                                    ("$key", plan.StorageKey), ("$length", plan.Length), ("$hash", plan.Sha256),
                                    ("$created", FormatInstant(snapshot.ImportedAtUtc)));
                            }
                            await planning.CommitAsync(cancellationToken);
                        }
                        catch (Exception profileBodyFailure)
                        {profilePhysical3.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                    }

                    for (var index = 0; index < plans.Count; index++)
                    {
                        var bytes = index == 0 ? snapshot.Raw.AsMemory() : snapshot.Attachments[index - 1].Content;
                        await blobStore.PublishImportBlobAsync(plans[index], bytes, cancellationToken);
                        await VerifyImportBlobAsync(plans[index], bytes, cancellationToken);
                    }

                    // Revalidate after publication even though cooperating store callers
                    // share the lifecycle lease. SQLite's immediate transaction excludes
                    // other database writers throughout the final resolve/insert decision.
                    {
                        var transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: false));
                        using var profilePhysical4 = RetainProfileSqlResourceSynchronously(transaction);
                        try
                        {
                            if (!await IsMatchingEmlxObservationAsync(connection, transaction, snapshot,
                                    fingerprint, cancellationToken))
                                throw new InvalidOperationException("The EMLX source observation changed before import commit.");
                            if (!await IsImportDestinationAsync(connection, transaction, summary, cancellationToken))
                                return ImportConflict(summary.Id);
                            var resolution = await ResolveByteImportCoreAsync(connection, transaction, summary.Id,
                                snapshot.Candidates, summary.AccountId, summary.FolderId, snapshot.Raw,
                                fingerprint, snapshot.ImportedAtUtc, cancellationToken);
                            if (resolution.Kind != ByteImportResolutionKind.NewCanonical)
                            {
                                if (resolution.Kind == ByteImportResolutionKind.ExactExisting)
                                {
                                    var duplicateProblem = await InspectImportDuplicateAsync(connection, transaction,
                                        resolution.MessageId!, snapshot, cancellationToken);
                                    if (duplicateProblem is not null) return new(duplicateProblem.Value, resolution.MessageId)
                                    {
                                        PreservedLegacyCandidateCount = resolution.PreservedLegacyCandidateCount
                                    };
                                    await LinkEmlxMessageAsync(connection, transaction, snapshot,
                                        resolution.MessageId!, fingerprint, "Duplicate", null, cancellationToken);
                                    await transaction.CommitAsync(cancellationToken);
                                }
                                return ImportResult(resolution);
                            }
                            if (!await IsNewImportSlotAsync(connection, transaction, snapshot, cancellationToken))
                                return ImportConflict(summary.Id);
                            preservedLegacyCount = resolution.PreservedLegacyCandidateCount;
                            await InsertByteImportMessageAsync(connection, transaction, snapshot, plans, cancellationToken);
                            await RecalculateFolderCountsAsync(connection, summary.AccountId, cancellationToken, transaction);

                            // Insert the immutable creation binding LAST, after initial child
                            // writes; every subsequent aggregate mutation invalidates pristine.
                await ExecuteNonQueryAsync(connection, """
                    INSERT INTO local_import_message_creations (
                        message_id, creation_token, account_id, folder_id,
                        content_fingerprint, raw_storage_key, is_pristine)
                    VALUES ($messageId, $creation, $accountId, $folderId, $fingerprint, $rawKey, 1);
                    """, cancellationToken, transaction,
                                ("$messageId", summary.Id), ("$creation", creation), ("$accountId", summary.AccountId),
                                ("$folderId", summary.FolderId), ("$fingerprint", fingerprint), ("$rawKey", plans[0].StorageKey));
                            if (snapshot.VerifiedListId is { } observedListId)
                            {
                    await ExecuteNonQueryAsync(connection, """
                        INSERT INTO message_mime_list_evidence (
                            message_id, observed_list_id, source,
                            local_import_creation_token, local_import_raw_sha256,
                            cleaning_list_id, cleaning_list_unsubscribe, cleaning_raw_sha256)
                        SELECT m.id, $listId, $source, c.creation_token, $rawSha256,
                            $cleaningId, $cleaningUnsubscribe, $cleaningRaw
                        FROM messages m JOIN local_import_message_creations c ON c.message_id = m.id
                        WHERE m.id = $messageId AND m.account_id = c.account_id
                            AND m.raw_mime_storage_key = c.raw_storage_key
                            AND c.creation_token = $creation
                            AND c.content_fingerprint = $fingerprint;
                        """, cancellationToken, transaction,
                                    ("$messageId", summary.Id), ("$listId", observedListId),
                                    ("$source", (int)InboxClassificationSource.VerifiedMimeListId),
                                    ("$rawSha256", fingerprint[^64..]), ("$creation", creation),
                                    ("$fingerprint", fingerprint),
                                    ("$cleaningId", snapshot.CleaningHeaders?.ListId),
                                    ("$cleaningUnsubscribe", snapshot.CleaningHeaders?.ListUnsubscribe),
                                    ("$cleaningRaw", snapshot.CleaningHeaders?.RawSha256));
                                if (await ScalarAsync<long>(connection, "SELECT changes();", cancellationToken, transaction) != 1)
                                    throw new InvalidOperationException("The verified import List-ID lost its creation binding.");
                            }
                            if (snapshot.RunFingerprint is not null)
                            {
                    await ExecuteNonQueryAsync(connection, """
                        INSERT INTO local_import_owned_items (
                            run_fingerprint, item_kind, local_id, content_fingerprint, state,
                            recorded_at_utc, updated_at_utc, creation_token, account_id, folder_id)
                        VALUES ($run, 'Message', $messageId, $fingerprint, 'Committed',
                            $created, $created, $creation, $accountId, $folderId);
                        """, cancellationToken, transaction,
                                    ("$run", snapshot.RunFingerprint), ("$messageId", summary.Id),
                                    ("$fingerprint", fingerprint), ("$created", FormatInstant(snapshot.ImportedAtUtc)),
                                    ("$creation", creation), ("$accountId", summary.AccountId), ("$folderId", summary.FolderId));
                            }
                            await LinkEmlxMessageAsync(connection, transaction, snapshot,
                                summary.Id, fingerprint, "Created", creation, cancellationToken);
                await ExecuteNonQueryAsync(connection, """
                    UPDATE local_import_blob_publications SET state = 'Committed'
                    WHERE creation_token = $creation AND state = 'Pending';
                    """, cancellationToken, transaction, ("$creation", creation));
                            if (await ScalarAsync<long>(connection, "SELECT changes();", cancellationToken, transaction) != plans.Count)
                                throw new InvalidOperationException("The import publication plan changed before commit.");
                            await transaction.CommitAsync(cancellationToken);
                        }
                        catch (Exception profileBodyFailure)
                        {profilePhysical4.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                    }
                    return new(LocalImportMessageWriteDisposition.Created, summary.Id)
                    {
                        PreservedLegacyCandidateCount = preservedLegacyCount
                    };
                    // Never delete prepared blobs on an exception or uncertain commit.
                    // Pending plans retain their exact keys for ownership-aware recovery.

                }
                catch (Exception profileBodyFailure)
                {profilePhysical2.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

            }
            catch (Exception profileBodyFailure)
            {profilePhysical1.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
        }
    }

    private static async Task<bool> IsMatchingEmlxObservationAsync(SqliteConnection connection,
        SqliteTransaction transaction, ImportSnapshot snapshot, string mimeFingerprint,
        CancellationToken cancellationToken)
    {
        if (snapshot.EmlxSourceId is null) return true;
        var summary = snapshot.Message.Summary;
        return await ScalarAsync<long>(connection, """
                SELECT COUNT(*) FROM local_import_emlx_source_observations AS s
                JOIN accounts AS a ON a.id = s.target_account_id
                    AND a.provider_kind = 'AppleMailImport'
                JOIN folders AS f ON f.id = s.destination_folder_id
                    AND f.account_id = a.id
                WHERE s.run_fingerprint = $run AND s.source_id = $source
                    AND s.target_account_id = $account AND s.destination_folder_id = $folder
                    AND s.mime_length = $length AND s.mime_fingerprint = $fingerprint;
                """, cancellationToken, transaction,
                ("$run", snapshot.RunFingerprint), ("$source", snapshot.EmlxSourceId),
                ("$account", summary.AccountId), ("$folder", summary.FolderId),
                ("$length", snapshot.Raw.Length), ("$fingerprint", mimeFingerprint)) == 1;
    }

    private static async Task LinkEmlxMessageAsync(SqliteConnection connection,
        SqliteTransaction transaction, ImportSnapshot snapshot, string messageId,
        string mimeFingerprint, string disposition, string? creationToken,
        CancellationToken cancellationToken)
    {
        if (snapshot.EmlxSourceId is null) return;
        if (!await IsMatchingEmlxObservationAsync(connection, transaction, snapshot,
                mimeFingerprint, cancellationToken))
            throw new InvalidOperationException("The EMLX source observation does not match the committed import.");
        var summary = snapshot.Message.Summary;
        if (disposition == "Duplicate")
        {
            // This token identifies the exact row generation when one exists.
            // Historical rows without a creation receipt remain time-of-check
            // duplicate observations, never ownership grants.
            var creationRead = CreateCommand(connection, """
                SELECT creation_token FROM local_import_message_creations
                WHERE message_id = $id AND account_id = $account
                    AND folder_id = $folder AND content_fingerprint = $fingerprint;
                """, transaction);
            await using var profilePhysical5 = RetainProfileSqlResource(creationRead);
            try
            {
                AddParameter(creationRead, "$id", messageId);
                AddParameter(creationRead, "$account", summary.AccountId);
                AddParameter(creationRead, "$folder", summary.FolderId);
                AddParameter(creationRead, "$fingerprint", mimeFingerprint);
                creationToken = await creationRead.ExecuteScalarAsync(cancellationToken) as string;

            }
            catch (Exception profileBodyFailure)
            {profilePhysical5.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
        }
        {
            var existing = CreateCommand(connection, """
            SELECT message_id, disposition, mime_fingerprint, creation_token
            FROM local_import_emlx_message_links
            WHERE run_fingerprint = $run AND source_id = $source;
            """, transaction);
            await using var profilePhysical6 = RetainProfileSqlResource(existing);
            try
            {
                AddParameter(existing, "$run", snapshot.RunFingerprint);
                AddParameter(existing, "$source", snapshot.EmlxSourceId);
                var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await existing.ExecuteReaderAsync(cancellationToken));
                await using var profilePhysical7 = RetainProfileSqlResource(reader);
                try
                {
                    if (await reader.ReadAsync(cancellationToken))
                    {
                        var priorMessage = reader.GetString(0);
                        var priorDisposition = reader.GetString(1);
                        var priorFingerprint = reader.GetString(2);
                        var priorToken = reader.IsDBNull(3) ? null : reader.GetString(3);
                        var sameGeneration = string.Equals(priorToken, creationToken, StringComparison.Ordinal);
                        if (string.Equals(priorMessage, messageId, StringComparison.Ordinal) &&
                            string.Equals(priorFingerprint, mimeFingerprint, StringComparison.Ordinal) &&
                            sameGeneration &&
                            (string.Equals(priorDisposition, disposition, StringComparison.Ordinal) ||
                             (priorDisposition == "Created" && disposition == "Duplicate" && priorToken is not null)))
                            return; // Idempotent retry; never downgrade a Created link.
                        throw new InvalidOperationException("An EMLX source is already linked to another message or generation.");
                    }

                }
                catch (Exception profileBodyFailure)
                {profilePhysical7.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
            }
            catch (Exception profileBodyFailure)
            {profilePhysical6.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
        }
        await ExecuteNonQueryAsync(connection, """
            INSERT INTO local_import_emlx_message_links (
                run_fingerprint, source_id, message_id, disposition, mime_fingerprint,
                creation_token, linked_at_utc)
            SELECT $run, $source, $message, $disposition, $fingerprint, $creation,
                $linked
            FROM local_import_emlx_source_observations AS s
            JOIN accounts AS a ON a.id = s.target_account_id
                AND a.provider_kind = 'AppleMailImport'
            JOIN folders AS f ON f.id = s.destination_folder_id
                AND f.account_id = a.id
            WHERE s.run_fingerprint = $run AND s.source_id = $source
                AND s.target_account_id = $account AND s.destination_folder_id = $folder
                AND s.mime_length = $length AND s.mime_fingerprint = $fingerprint;
            """, cancellationToken, transaction,
            ("$run", snapshot.RunFingerprint), ("$source", snapshot.EmlxSourceId),
            ("$message", messageId), ("$disposition", disposition),
            ("$fingerprint", mimeFingerprint), ("$creation", creationToken),
            ("$linked", FormatInstant(snapshot.ImportedAtUtc)),
            ("$account", summary.AccountId), ("$folder", summary.FolderId),
            ("$length", snapshot.Raw.Length));
        if (await ScalarAsync<long>(connection, """
                SELECT COUNT(*) FROM local_import_emlx_message_links
                WHERE run_fingerprint = $run AND source_id = $source AND message_id = $message
                    AND disposition = $disposition AND mime_fingerprint = $fingerprint
                    AND creation_token IS $creation;
                """, cancellationToken, transaction,
                ("$run", snapshot.RunFingerprint), ("$source", snapshot.EmlxSourceId),
                ("$message", messageId), ("$disposition", disposition),
                ("$fingerprint", mimeFingerprint), ("$creation", creationToken)) != 1)
            throw new InvalidOperationException("The EMLX source link was not committed with the import outcome.");
    }

    private async Task VerifyImportBlobAsync(ImportBlobPublication plan, ReadOnlyMemory<byte> expected,
        CancellationToken cancellationToken)
    {
        var actual = await blobStore.ReadBytesWithoutMigrationAsync(plan.StorageKey, plan.Length, cancellationToken);
        try
        {
            if (actual is null || !actual.AsSpan().SequenceEqual(expected.Span))
                throw new IOException("Published import content did not match its prepared bytes.");
        }
        finally
        {
            if (actual is not null) CryptographicOperations.ZeroMemory(actual);
        }
    }

    private static async Task<bool> IsImportDestinationAsync(SqliteConnection connection,
        SqliteTransaction transaction, MailMessageSummary summary, CancellationToken cancellationToken) =>
        await ScalarAsync<long>(connection, """
            SELECT COUNT(*) FROM folders AS f JOIN accounts AS a ON a.id = f.account_id
            WHERE f.id = $folderId AND f.account_id = $accountId
                AND a.id <> $reserved COLLATE BINARY
                AND a.provider_kind IN ('AppleMailImport', 'ThunderbirdImport', 'Maildir');
            """, cancellationToken, transaction,
            ("$folderId", summary.FolderId), ("$accountId", summary.AccountId),
            ("$reserved", LegacySampleMailboxIdentity.AccountId)) == 1;

    private async Task<LocalImportMessageWriteDisposition?> InspectImportDuplicateAsync(
        SqliteConnection connection, SqliteTransaction transaction, string messageId,
        ImportSnapshot snapshot, CancellationToken cancellationToken)
    {
        {
            var command = CreateCommand(connection, """
            SELECT plain_text_body, html_body, bcc_json, is_body_truncated, has_known_date, date_utc
            FROM messages WHERE id = $id
                AND (plain_text_body IS NULL OR (typeof(plain_text_body) = 'text'
                    AND length(CAST(plain_text_body AS BLOB)) <= $bodyBytes))
                AND (html_body IS NULL OR (typeof(html_body) = 'text'
                    AND length(CAST(html_body AS BLOB)) <= $bodyBytes))
                AND typeof(bcc_json) = 'text' AND length(CAST(bcc_json AS BLOB)) <= $bccBytes
                AND typeof(date_utc) = 'text' AND length(CAST(date_utc AS BLOB)) <= 128
                AND typeof(is_body_truncated) = 'integer' AND typeof(has_known_date) = 'integer';
            """, transaction);
            await using var profilePhysical8 = RetainProfileSqlResource(command);
            try
            {
                AddParameter(command, "$id", messageId);
                AddParameter(command, "$bodyBytes", MaximumHistoricalBodyBytes);
                AddParameter(command, "$bccBytes", MaximumHistoricalBccJsonBytes);
                var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(cancellationToken));
                await using var profilePhysical9 = RetainProfileSqlResource(reader);
                try
                {
                    if (!await reader.ReadAsync(cancellationToken) || reader.GetInt32(3) != 0 ||
                        (reader.IsDBNull(0) && reader.IsDBNull(1)) || reader.IsDBNull(2))
                        return LocalImportMessageWriteDisposition.ContentUnavailable;
                    var hasKnownDate = reader.GetInt64(4) == 1;
                    if (hasKnownDate != snapshot.Message.Summary.HasKnownDate ||
                        (hasKnownDate && ParseInstant(reader.GetString(5)) != snapshot.Message.Summary.Date))
                        return LocalImportMessageWriteDisposition.Conflict;
                    var plain = reader.IsDBNull(0) ? null : reader.GetString(0);
                    var html = reader.IsDBNull(1) ? null : reader.GetString(1);
                    if (plain?.Length > MaximumImportProjectionCharacters ||
                        html?.Length > MaximumImportProjectionCharacters)
                        return LocalImportMessageWriteDisposition.ContentUnavailable;
                    if (!string.Equals(plain, snapshot.Message.PlainTextBody, StringComparison.Ordinal) ||
                        !string.Equals(html, snapshot.Message.HtmlBody, StringComparison.Ordinal))
                        return LocalImportMessageWriteDisposition.Conflict;
                    var bccEqual = CompareHistoricalBccJson(reader.GetString(2), snapshot.Message.Bcc!, cancellationToken);
                    if (bccEqual is null) return LocalImportMessageWriteDisposition.ContentUnavailable;
                    if (bccEqual is false) return LocalImportMessageWriteDisposition.Conflict;

                }
                catch (Exception profileBodyFailure)
                {profilePhysical9.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
            }
            catch (Exception profileBodyFailure)
            {profilePhysical8.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
        }
        // Historical rows have no evidence of absent CID/disposition. Do not
        // promote them to an exact complete duplicate from raw equality alone.
        if (await ScalarAsync<long>(connection, """
            SELECT EXISTS(SELECT 1 FROM attachments WHERE message_id = $id
                AND (mime_metadata_known IS NULL OR mime_metadata_known != 1));
            """, cancellationToken, transaction, ("$id", messageId)) != 0)
            return LocalImportMessageWriteDisposition.ContentUnavailable;
        var expected = new Dictionary<
            (string Name, string Type, long Length, string Hash, string? ContentId, string? Disposition), Queue<int>>();
        for (var ordinal = 0; ordinal < snapshot.Attachments.Count; ordinal++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var item = snapshot.Attachments[ordinal];
            var metadata = item.MimeMetadata!;
            var key = (item.FileName, item.ContentType.ToLowerInvariant(), (long)item.Content.Length,
                Convert.ToHexStringLower(SHA256.HashData(item.Content.Span)), metadata.ContentId,
                metadata.Disposition?.ToLowerInvariant());
            if (!expected.TryGetValue(key, out var matches)) expected[key] = matches = new Queue<int>();
            matches.Enqueue(ordinal);
        }
        var actual = new List<(string Key, int ExpectedOrdinal)>();
        {
            var command = CreateCommand(connection, """
            SELECT
                CASE WHEN typeof(file_name) = 'text' AND length(CAST(file_name AS BLOB)) <= $metadataBytes THEN file_name END,
                CASE WHEN typeof(content_type) = 'text' AND length(CAST(content_type AS BLOB)) <= $metadataBytes THEN content_type END,
                CASE WHEN typeof(size_bytes) = 'integer' THEN size_bytes END,
                CASE WHEN typeof(content_hash) = 'text' AND length(CAST(content_hash AS BLOB)) <= 128 THEN content_hash END,
                CASE WHEN typeof(storage_key) = 'text' AND length(CAST(storage_key AS BLOB)) <= 4096 THEN storage_key END,
                CASE WHEN typeof(mime_metadata_known) = 'integer' THEN mime_metadata_known END,
                CASE WHEN content_id IS NULL OR (typeof(content_id) = 'text' AND length(CAST(content_id AS BLOB)) <= $metadataBytes)
                    THEN content_id END,
                CASE WHEN disposition IS NULL OR (typeof(disposition) = 'text' AND length(CAST(disposition AS BLOB)) <= $metadataBytes)
                    THEN disposition END,
                CASE WHEN content_id IS NULL OR (typeof(content_id) = 'text' AND length(CAST(content_id AS BLOB)) <= $metadataBytes)
                    THEN 1 ELSE 0 END,
                CASE WHEN disposition IS NULL OR (typeof(disposition) = 'text' AND length(CAST(disposition AS BLOB)) <= $metadataBytes)
                    THEN 1 ELSE 0 END
            FROM attachments WHERE message_id = $id LIMIT $rowLimit;
            """, transaction);
            await using var profilePhysical10 = RetainProfileSqlResource(command);
            try
            {
                AddParameter(command, "$id", messageId);
                AddParameter(command, "$metadataBytes", MaximumHistoricalAttachmentMetadataBytes);
                AddParameter(command, "$rowLimit", snapshot.Attachments.Count + 1);
                var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(cancellationToken));
                await using var profilePhysical11 = RetainProfileSqlResource(reader);
                try
                {
                    var retainedMetadataCharacters = 0;
                    while (await reader.ReadAsync(cancellationToken))
                    {
                        if (actual.Count == snapshot.Attachments.Count || reader.IsDBNull(0) || reader.IsDBNull(1) ||
                            reader.IsDBNull(2) || reader.IsDBNull(3) || reader.IsDBNull(4) ||
                            reader.IsDBNull(5) || reader.GetInt64(5) != 1 ||
                            reader.GetInt64(8) != 1 || reader.GetInt64(9) != 1)
                            return LocalImportMessageWriteDisposition.ContentUnavailable;
                        var metadata = new AttachmentMimeMetadata(
                            reader.IsDBNull(6) ? null : reader.GetString(6),
                            reader.IsDBNull(7) ? null : reader.GetString(7));
                        if (!IsValidImportAttachmentMimeMetadata(metadata))
                            return LocalImportMessageWriteDisposition.ContentUnavailable;
                        var name = reader.GetString(0);
                        var type = reader.GetString(1);
                        var hash = reader.GetString(3);
                        var storageKey = reader.GetString(4);
                        var rowCharacters = (long)name.Length + type.Length +
                            (metadata.ContentId?.Length ?? 0) + (metadata.Disposition?.Length ?? 0);
                        if (rowCharacters > MaximumImportProjectionCharacters - retainedMetadataCharacters)
                            return LocalImportMessageWriteDisposition.ContentUnavailable;
                        retainedMetadataCharacters += (int)rowCharacters;
                        var key = (name, type.ToLowerInvariant(), reader.GetInt64(2),
                            hash.ToLowerInvariant(), metadata.ContentId,
                            metadata.Disposition?.ToLowerInvariant());
                        if (!expected.TryGetValue(key, out var matches) || matches.Count == 0)
                            return LocalImportMessageWriteDisposition.Conflict;
                        actual.Add((storageKey, matches.Dequeue()));
                    }

                }
                catch (Exception profileBodyFailure)
                {profilePhysical11.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
            }
            catch (Exception profileBodyFailure)
            {profilePhysical10.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
        }
        if (actual.Count != snapshot.Attachments.Count)
            return LocalImportMessageWriteDisposition.ContentUnavailable;
        foreach (var item in actual)
        {
            if (string.IsNullOrWhiteSpace(item.Key)) return LocalImportMessageWriteDisposition.ContentUnavailable;
            var bytes = snapshot.Attachments[item.ExpectedOrdinal].Content;
            byte[]? observed = null;
            try
            {
                observed = await blobStore.ReadBytesWithoutMigrationAsync(item.Key, bytes.Length, cancellationToken);
                if (observed is null) return LocalImportMessageWriteDisposition.ContentUnavailable;
                if (!observed.AsSpan().SequenceEqual(bytes.Span)) return LocalImportMessageWriteDisposition.Conflict;
            }
            catch (IOException)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return LocalImportMessageWriteDisposition.ContentUnavailable;
            }
            catch (UnauthorizedAccessException)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return LocalImportMessageWriteDisposition.ContentUnavailable;
            }
            finally
            {
                if (observed is not null) CryptographicOperations.ZeroMemory(observed);
            }
        }
        return null;
    }

    private static bool? CompareHistoricalBccJson(string json, IReadOnlyList<string> expected,
        CancellationToken cancellationToken)
    {
        // The SQL byte gate bounds this conversion. Parse one value at a time:
        // deserializing a historical array could expand a small JSON cell into
        // millions of managed strings before discovering a nonduplicate.
        byte[]? utf8 = null;
        try
        {
            var encoding = new UTF8Encoding(false, true);
            var bytes = encoding.GetByteCount(json);
            if (bytes > MaximumHistoricalBccJsonBytes) return null;
            utf8 = encoding.GetBytes(json);
            var reader = new Utf8JsonReader(utf8, new JsonReaderOptions { MaxDepth = 2 });
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartArray) return null;
            var index = 0;
            var equal = true;
            while (reader.Read())
            {
                if ((index & 4095) == 0) cancellationToken.ThrowIfCancellationRequested();
                if (reader.TokenType == JsonTokenType.EndArray)
                    return reader.Read() ? null : equal && index == expected.Count;
                if (reader.TokenType != JsonTokenType.String) return null;
                if (index >= expected.Count) equal = false;
                else if (equal)
                {
                    var value = expected[index];
                    if (value is null || reader.ValueSpan.Length > 6L * value.Length ||
                        !string.Equals(reader.GetString(), value, StringComparison.Ordinal)) equal = false;
                }
                index++;
            }
            return null;
        }
        catch (JsonException) { return null; }
        catch (EncoderFallbackException) { return null; }
        finally { if (utf8 is not null) CryptographicOperations.ZeroMemory(utf8); }
    }

    private static async Task<bool> IsNewImportSlotAsync(SqliteConnection connection,
        SqliteTransaction transaction, ImportSnapshot snapshot, CancellationToken cancellationToken) =>
        await ScalarAsync<long>(connection, """
            SELECT EXISTS(SELECT 1 FROM messages WHERE id = $id)
                OR EXISTS(SELECT 1 FROM local_import_message_creations WHERE message_id = $id)
                OR EXISTS(SELECT 1 FROM attachments WHERE message_id = $id)
                OR EXISTS(SELECT 1 FROM mime_parts WHERE message_id = $id)
                OR EXISTS(SELECT 1 FROM message_labels WHERE message_id = $id)
                OR EXISTS(SELECT 1 FROM operation_queue WHERE message_id = $id)
                OR EXISTS(SELECT 1 FROM provider_message_locations WHERE message_id = $id)
                OR EXISTS(SELECT 1 FROM provider_message_aliases WHERE message_id = $id)
                OR EXISTS(SELECT 1 FROM local_import_legacy_aliases
                    WHERE item_kind = 'Message' AND (canonical_id = $id OR legacy_id = $id))
                OR EXISTS(SELECT 1 FROM local_import_owned_items
                    WHERE run_fingerprint = $run AND item_kind = 'Message' AND local_id = $id);
            """, cancellationToken, transaction,
            ("$id", snapshot.Message.Summary.Id), ("$run", snapshot.RunFingerprint)) == 0;

    private async Task InsertByteImportMessageAsync(SqliteConnection connection, SqliteTransaction transaction,
        ImportSnapshot snapshot, IReadOnlyList<ImportBlobPublication> plans, CancellationToken cancellationToken)
    {
        var message = snapshot.Message;
        var summary = message.Summary;
        // Strict INSERTs: even a surprising identity collision must fail without
        // changing someone else's message or attachment metadata.
        await ExecuteNonQueryAsync(connection, """
            INSERT INTO messages (id, account_id, folder_id, thread_id, from_address, to_json, cc_json,
                subject, body_preview, date_utc, has_known_date, is_read, is_flagged, has_attachments,
                raw_mime_storage_key, plain_text_body, html_body, is_body_truncated, provider_message_id, bcc_json,
                mime_importance, mime_importance_raw_sha256)
            VALUES ($id, $account, $folder, $thread, $from, $to, $cc, $subject, $preview, $date, $hasKnownDate,
                $read, $flagged, $hasAttachments, $raw, $plain, $html, 0, $provider, $bcc, $importance, $importanceRaw);
            """, cancellationToken, transaction,
            ("$id", summary.Id), ("$account", summary.AccountId), ("$folder", summary.FolderId),
            ("$thread", summary.ThreadId), ("$from", summary.From), ("$to", DataJsonSerializer.SerializeStrings(summary.To)),
            ("$cc", DataJsonSerializer.SerializeStrings(summary.Cc)), ("$subject", summary.Subject),
            ("$preview", summary.BodyPreview), ("$date", FormatInstant(summary.Date)),
            ("$hasKnownDate", summary.HasKnownDate ? 1 : 0), ("$read", summary.IsRead ? 1 : 0),
            ("$flagged", summary.IsFlagged ? 1 : 0), ("$hasAttachments", snapshot.Attachments.Count > 0 ? 1 : 0),
            ("$raw", plans[0].StorageKey), ("$plain", message.PlainTextBody), ("$html", message.HtmlBody),
            ("$provider", summary.ProviderMessageId), ("$bcc", DataJsonSerializer.SerializeStrings(message.Bcc!)),
            ("$importance", MailImportancePolicy.IsKnown(snapshot.Importance) ? (int)snapshot.Importance : (int?)null),
            ("$importanceRaw", MailImportancePolicy.IsKnown(snapshot.Importance) ?
                snapshot.RawSha256 : null));
        await ExecuteNonQueryAsync(connection, """
            INSERT INTO mime_parts (message_id, content_type, file_name, size_bytes, storage_key)
            VALUES ($id, 'message/rfc822', NULL, $length, $key);
            """, cancellationToken, transaction,
            ("$id", summary.Id), ("$length", snapshot.Raw.Length), ("$key", plans[0].StorageKey));
        for (var ordinal = 0; ordinal < snapshot.Attachments.Count; ordinal++)
        {
            var plan = plans[ordinal + 1];
            var attachment = plan.Attachment ?? throw new InvalidOperationException("An attachment publication has no metadata.");
            var metadata = snapshot.Attachments[ordinal].MimeMetadata ??
                throw new InvalidOperationException("An import attachment requires explicit MIME metadata.");
            await ExecuteNonQueryAsync(connection, """
                INSERT INTO attachments (id, message_id, file_name, content_type, size_bytes, content_hash, storage_key,
                    mime_metadata_known, content_id, disposition)
                VALUES ($id, $messageId, $name, $type, $length, $hash, $key, 1, $contentId, $disposition);
                """, cancellationToken, transaction,
                ("$id", attachment.Id), ("$messageId", summary.Id), ("$name", attachment.FileName),
                ("$type", attachment.ContentType), ("$length", attachment.SizeBytes),
                ("$hash", attachment.ContentHash), ("$key", attachment.StorageKey),
                ("$contentId", metadata.ContentId), ("$disposition", metadata.Disposition));
        }
        await RefreshFtsAsync(connection, transaction, summary,
            snapshot.Attachments.Select(attachment => attachment.FileName).ToArray(), cancellationToken);
    }

    private static bool IsValidImportAttachmentMimeMetadata(AttachmentMimeMetadata? metadata) =>
        metadata is not null &&
        (metadata.ContentId is null ||
            (!string.IsNullOrWhiteSpace(metadata.ContentId) && !metadata.ContentId.Any(char.IsControl))) &&
        (metadata.Disposition is null ||
            (metadata.Disposition.Length > 0 && metadata.Disposition.All(character =>
                character > ' ' && character < '\u007f' && "()<>@,;:\\\"/[]?=".IndexOf(character) < 0)));

    private static LocalImportMessageWriteResult ImportConflict(string id) => new(LocalImportMessageWriteDisposition.Conflict, id);
    private static LocalImportMessageWriteResult ImportResult(ByteImportResolution resolution) => new(
        resolution.Kind switch
        {
            ByteImportResolutionKind.ExactExisting => LocalImportMessageWriteDisposition.Duplicate,
            ByteImportResolutionKind.Conflict => LocalImportMessageWriteDisposition.Conflict,
            ByteImportResolutionKind.ContentUnavailable => LocalImportMessageWriteDisposition.ContentUnavailable,
            ByteImportResolutionKind.Ambiguous => LocalImportMessageWriteDisposition.Ambiguous,
            _ => throw new InvalidOperationException("An unresolved import cannot produce a completed result.")
        }, resolution.MessageId)
        {
            PreservedLegacyCandidateCount = resolution.PreservedLegacyCandidateCount
        };

    private sealed class ImportSnapshot : IDisposable
    {
        // A direct store caller must meet the same finite byte envelope as the
        // selected local MIME importer before this synchronous snapshot copies it.
        private const int MaximumRawBytes = LocalImportByteResourcePolicy.MaximumRawBytes;
        private const int MaximumAttachments = LocalImportByteResourcePolicy.MaximumAttachmentCount;
        private const int MaximumAttachmentBytes = LocalImportByteResourcePolicy.MaximumAttachmentBytes;
        private const long MaximumAggregateAttachmentBytes = LocalImportByteResourcePolicy.MaximumAggregateAttachmentBytes;

        public required MailMessage Message { get; init; }
        public required byte[] Raw { get; init; }
        public required string RawSha256 { get; init; }
        public required List<LocalImportAttachmentPayload> Attachments { get; init; }
        public required string[] Candidates { get; init; }
        public string? RunFingerprint { get; init; }
        public string? EmlxSourceId { get; init; }
        public string? VerifiedListId { get; init; }
        public Tapal.Core.Contracts.OriginalCleaningProtectionHeaderObservation? CleaningHeaders { get; init; }
        public MailImportance Importance { get; init; }
        public DateTimeOffset ImportedAtUtc { get; init; }
        private readonly List<byte[]> ownedAttachments = [];

        public static ImportSnapshot Capture(LocalImportMessageWrite import, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(import);
            ArgumentNullException.ThrowIfNull(import.Message);
            ArgumentNullException.ThrowIfNull(import.Attachments);
            ArgumentNullException.ThrowIfNull(import.LegacyCandidateIds);
            cancellationToken.ThrowIfCancellationRequested();
            var attachmentCount = import.Attachments.Count;
            var candidateCount = import.LegacyCandidateIds.Count;
            if (import.RawMime.Length > MaximumRawBytes ||
                attachmentCount is < 0 or > MaximumAttachments ||
                candidateCount < 0 ||
                candidateCount > LocalImportLegacyMessageIds.MaximumCandidateCount)
                throw new ArgumentException("The byte import exceeds its resource limits.", nameof(import));
            var candidateInputs = new string[candidateCount];
            for (var index = 0; index < candidateCount; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var candidate = import.LegacyCandidateIds[index];
                if (candidate is null || candidate.Length > MaximumLegacyCandidateCharacters ||
                    string.IsNullOrWhiteSpace(candidate))
                    throw new ArgumentException("The byte import has an invalid legacy candidate.", nameof(import));
                candidateInputs[index] = candidate;
            }
            if (import.LegacyCandidateIds.Count != candidateCount)
                throw new ArgumentException("The legacy candidate collection changed during capture.", nameof(import));
            var message = import.Message;
            var summary = message.Summary;
            ArgumentNullException.ThrowIfNull(summary);
            if (summary.Id is { Length: > MaximumImportIdentityCharacters } ||
                summary.AccountId is { Length: > MaximumImportIdentityCharacters } ||
                summary.FolderId is { Length: > MaximumImportIdentityCharacters })
                throw new ArgumentException("The byte import identity exceeds its resource limit.", nameof(import));
            ArgumentException.ThrowIfNullOrWhiteSpace(summary.Id);
            ArgumentException.ThrowIfNullOrWhiteSpace(summary.AccountId);
            ArgumentException.ThrowIfNullOrWhiteSpace(summary.FolderId);
            if (summary.From is null || summary.Subject is null || summary.BodyPreview is null ||
                message.PlainTextBody is null || summary.To is null || summary.Cc is null || message.Bcc is null ||
                message.Parts is null || message.Attachments is null || message.IsBodyTruncated || import.RawMime.IsEmpty ||
                message.Parts.Count != 0 || message.Attachments.Count != 0 ||
                summary.HasAttachments != (attachmentCount > 0) ||
                (import.RunFingerprint is not null &&
                    (import.RunFingerprint.Length != 24 ||
                     import.RunFingerprint.Any(c => c is not (>= '0' and <= '9' or >= 'a' and <= 'f')))) ||
                (import.EmlxSourceId is not null &&
                    (import.RunFingerprint is null || import.RunFingerprint.Length != 24 ||
                     import.RunFingerprint.Any(c => c is not (>= '0' and <= '9' or >= 'a' and <= 'f')) ||
                     import.EmlxSourceId.Length != 32 ||
                     import.EmlxSourceId.Any(c => c is not (>= '0' and <= '9' or >= 'a' and <= 'f')))) ||
                import.Attachments.Count != attachmentCount)
                throw new ArgumentException("The byte import requires a complete projection without preassigned storage keys.", nameof(import));
            var candidates = candidateInputs.Distinct(StringComparer.Ordinal).ToArray();
            if (candidates.Length > LocalImportLegacyMessageIds.MaximumCandidateCount)
                throw new ArgumentException("Too many legacy import candidates.", nameof(import));
            // Match the selected MIME parser's projected-text ceiling before
            // allocating recipient copies or serializing JSON into SQLite.
            var projectedCharacters = 0;
            var recipientCount = 0;
            void AdmitText(string? value)
            {
                if (value is null || value.Length > MaximumImportProjectionCharacters - projectedCharacters)
                    throw new ArgumentException("The byte import text projection exceeds its resource limit.", nameof(import));
                projectedCharacters += value.Length;
            }
            string[] CaptureRecipients(IReadOnlyList<string> source)
            {
                var count = source.Count;
                if (count < 0 || count > MaximumImportProjectionCharacters - recipientCount)
                    throw new ArgumentException("The byte import recipient count exceeds its resource limit.", nameof(import));
                recipientCount += count;
                var captured = new string[count];
                for (var index = 0; index < count; index++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var address = source[index];
                    AdmitText(address);
                    captured[index] = address;
                }
                if (source.Count != count)
                    throw new ArgumentException("The byte import recipient collection changed during capture.", nameof(import));
                return captured;
            }
            AdmitText(summary.From);
            AdmitText(summary.Subject);
            AdmitText(message.PlainTextBody);
            if (message.HtmlBody is not null) AdmitText(message.HtmlBody);
            // Both IDs may refer to the same MIME Message-ID, which the parser
            // charges once; do not double-charge that selected projection.
            if (summary.ThreadId?.Length > MaximumImportProjectionCharacters ||
                summary.ProviderMessageId?.Length > MaximumImportProjectionCharacters)
                throw new ArgumentException("The byte import message reference exceeds its resource limit.", nameof(import));
            if (summary.BodyPreview.Length > MaximumImportProjectionCharacters)
                throw new ArgumentException("The byte import body preview exceeds its resource limit.", nameof(import));
            var to = CaptureRecipients(summary.To);
            var cc = CaptureRecipients(summary.Cc);
            var bcc = CaptureRecipients(message.Bcc);
            var admittedAttachments = new LocalImportAttachmentPayload[attachmentCount];
            long admittedAttachmentBytes = 0;
            for (var index = 0; index < attachmentCount; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var attachment = import.Attachments[index];
                if (attachment is null || string.IsNullOrEmpty(attachment.FileName) ||
                    string.IsNullOrWhiteSpace(attachment.ContentType) || attachment.MimeMetadata is null ||
                    attachment.Content.Length > MaximumAttachmentBytes ||
                    attachment.Content.Length > MaximumAggregateAttachmentBytes - admittedAttachmentBytes)
                    throw new ArgumentException("The byte import attachment exceeds its resource limits.", nameof(import));
                admittedAttachmentBytes += attachment.Content.Length;
                AdmitText(attachment.FileName);
                AdmitText(attachment.ContentType);
                if (attachment.MimeMetadata.ContentId is not null) AdmitText(attachment.MimeMetadata.ContentId);
                if (attachment.MimeMetadata.Disposition is not null) AdmitText(attachment.MimeMetadata.Disposition);
                if (!IsValidImportAttachmentMimeMetadata(attachment.MimeMetadata))
                    throw new ArgumentException("The byte import attachment has invalid MIME metadata.", nameof(import));
                admittedAttachments[index] = attachment;
            }
            if (import.Attachments.Count != attachmentCount)
                throw new ArgumentException("The attachment collection changed during capture.", nameof(import));
            var projection = message with
            {
                Summary = summary with { To = Array.AsReadOnly(to), Cc = Array.AsReadOnly(cc) },
                Bcc = Array.AsReadOnly(bcc), Parts = [], Attachments = []
            };
            ImportSnapshot? snapshot = null;
            byte[]? raw = null;
            try
            {
                raw = import.RawMime.ToArray();
                var rawSha256 = Convert.ToHexStringLower(SHA256.HashData(raw));
                var importance = import.ObservedImportance;
                if (importance != MailImportance.Unknown &&
                    (!MailImportancePolicy.IsKnown(importance) || !import.HasImportanceProofForRaw(rawSha256)))
                    throw new ArgumentException("MIME Importance proof belongs to different raw content.", nameof(import));
                var listEvidence = import.MailingListEvidence;
                var verifiedListId = listEvidence.Source == InboxClassificationSource.VerifiedMimeListId &&
                    import.HasListIdProofForRaw(rawSha256)
                    ? listEvidence.ObservedListId : null;
                var cleaning = import.CleaningProtectionHeaders;
                if (cleaning is not null && (!cleaning.MatchesBoundedRaw(rawSha256) || verifiedListId is null))
                    throw new ArgumentException("Cleaning header evidence is not bound to the copied import raw content.", nameof(import));
                snapshot = new ImportSnapshot
                {
                    Message = projection, Raw = raw, RawSha256 = rawSha256, Attachments = [], Candidates = candidates,
                    RunFingerprint = import.RunFingerprint, EmlxSourceId = import.EmlxSourceId,
                    VerifiedListId = verifiedListId, CleaningHeaders = cleaning, Importance = importance, ImportedAtUtc = import.ImportedAtUtc
                };
                long attachmentBytes = 0;
                for (var index = 0; index < attachmentCount; index++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var attachment = admittedAttachments[index];
                    if (attachment is null || string.IsNullOrEmpty(attachment.FileName) ||
                        string.IsNullOrWhiteSpace(attachment.ContentType) ||
                        !IsValidImportAttachmentMimeMetadata(attachment.MimeMetadata))
                        throw new ArgumentException("An import attachment requires explicit valid MIME metadata.", nameof(import));
                    if (attachment.Content.Length > MaximumAttachmentBytes ||
                        attachment.Content.Length > MaximumAggregateAttachmentBytes - attachmentBytes)
                        throw new ArgumentException("The byte import attachment limit is exceeded.", nameof(import));
                    attachmentBytes += attachment.Content.Length;
                    var incomingMetadata = attachment.MimeMetadata!;
                    var metadata = new AttachmentMimeMetadata(incomingMetadata.ContentId, incomingMetadata.Disposition);
                    var bytes = attachment.Content.ToArray();
                    try { snapshot.ownedAttachments.Add(bytes); }
                    catch { CryptographicOperations.ZeroMemory(bytes); throw; }
                    snapshot.Attachments.Add(attachment with { Content = bytes, MimeMetadata = metadata });
                }
                if (import.Attachments.Count != attachmentCount)
                    throw new ArgumentException("The attachment collection changed during capture.", nameof(import));
                return snapshot;
            }
            catch
            {
                if (snapshot is not null) snapshot.Dispose();
                else if (raw is not null) CryptographicOperations.ZeroMemory(raw);
                throw;
            }
        }

        public void Dispose()
        {
            CryptographicOperations.ZeroMemory(Raw);
            foreach (var bytes in ownedAttachments) CryptographicOperations.ZeroMemory(bytes);
        }
    }
}
