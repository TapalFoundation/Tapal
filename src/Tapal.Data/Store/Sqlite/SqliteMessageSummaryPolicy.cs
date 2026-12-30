using Microsoft.Data.Sqlite;
using Tapal.Core.Domain;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    // Summary-only synchronization never substitutes snippets for a retained
    // provider MIME projection, including RawRetained and invalidated lineage.
    // Full-content/draft UpsertMessageCore deliberately uses the older explicit
    // content-mutation helper instead; it must not inherit this preservation.
    private const string ProviderCompatibleSummaryInsertSql = """
        INSERT INTO messages (
            id, account_id, folder_id, thread_id, from_address, to_json, cc_json,
            subject, body_preview, date_utc, has_known_date, is_read, is_flagged, has_attachments,
            provider_message_id, raw_mime_storage_key, plain_text_body, html_body, is_body_truncated)
        VALUES ($id,$accountId,$folderId,$threadId,$fromAddress,$toJson,$ccJson,
            $subject,$bodyPreview,$dateUtc,$hasKnownDate,$isRead,$isFlagged,$hasAttachments,
            $providerMessageId,NULL,NULL,NULL,0);
        """;
    private static readonly string ProviderCompatibleSummaryUpdateSql = BuildProviderCompatibleSummaryUpdateSql();

    private static string BuildProviderCompatibleSummaryUpdateSql()
    {
        var folderPending = SummaryStateOwnedByQueue("'Move','Restore','Archive','Delete'");
        var readPending = SummaryStateOwnedByQueue("'MarkRead','MarkUnread'");
        var flagPending = SummaryStateOwnedByQueue("'Flag','Unflag'");
        return $$"""
            UPDATE messages SET
                folder_id = CASE WHEN {{folderPending}} THEN messages.folder_id ELSE $folderId END,
                thread_id = $threadId,
                from_address = CASE WHEN messages.content_publication_token IS NOT NULL THEN messages.from_address ELSE $fromAddress END,
                to_json = CASE WHEN messages.content_publication_token IS NOT NULL THEN messages.to_json ELSE $toJson END,
                cc_json = CASE WHEN messages.content_publication_token IS NOT NULL THEN messages.cc_json ELSE $ccJson END,
                subject = CASE WHEN messages.content_publication_token IS NOT NULL THEN messages.subject ELSE $subject END,
                body_preview = CASE WHEN messages.content_publication_token IS NOT NULL THEN messages.body_preview ELSE $bodyPreview END,
                has_attachments = CASE WHEN messages.content_publication_token IS NOT NULL THEN messages.has_attachments ELSE $hasAttachments END,
                date_utc = $dateUtc, has_known_date = $hasKnownDate,
                is_read = CASE WHEN {{readPending}} THEN messages.is_read ELSE $isRead END,
                is_flagged = CASE WHEN {{flagPending}} THEN messages.is_flagged ELSE $isFlagged END,
                provider_message_id = $providerMessageId
            WHERE id = $id AND account_id = $accountId;
            """;
    }

    private static string SummaryStateOwnedByQueue(string affectedKinds) => $$"""
        EXISTS(SELECT 1 FROM operation_queue q
            WHERE (q.message_id = messages.id OR (q.account_id = messages.account_id
                AND (q.message_id IS NULL OR typeof(q.message_id) != 'text' OR length(trim(q.message_id)) = 0
                     OR length(CAST(q.message_id AS BLOB)) > 16384)))
              AND q.status IS NOT 'completed' AND q.status IS NOT 'cancelled'
              AND (q.kind IN ({{affectedKinds}}) OR q.kind IN ('Send','SaveDraft')
                   OR q.account_id IS NOT messages.account_id OR q.message_id IS NOT messages.id
                   OR typeof(q.status) != 'text' OR q.status NOT IN ('pending','paused','processing','review_required','conflict')
                   OR typeof(q.kind) != 'text' OR q.kind NOT IN
                       ('Send','SaveDraft','Move','Delete','Restore','Flag','Unflag','MarkRead','MarkUnread','Archive','ApplyLabel','RemoveLabel')))
        """;

    private static async Task<bool> ShouldSkipAbsentSummaryAsync(SqliteConnection connection,
        SqliteTransaction transaction, string accountId, string messageId, CancellationToken ct) =>
        await ScalarAsync<long>(connection, """
            SELECT NOT EXISTS(SELECT 1 FROM messages WHERE id = $message)
                AND EXISTS(SELECT 1 FROM operation_queue q
                    WHERE (q.message_id = $message OR (q.account_id = $account
                        AND (q.message_id IS NULL OR typeof(q.message_id) != 'text' OR length(trim(q.message_id)) = 0
                             OR length(CAST(q.message_id AS BLOB)) > 16384)))
                      AND q.status IS NOT 'completed' AND q.status IS NOT 'cancelled');
            """, ct, transaction, ("$account", accountId), ("$message", messageId)) != 0;

    // Only the exact SQLite key represented as TEXT can take the UPDATE branch.
    // A matching malformed storage class is held rather than interpreted as an
    // absent message. The caller owns an immediate transaction throughout.
    private static async Task<bool> MessageRowExistsForBranchAsync(
        SqliteConnection connection, SqliteTransaction transaction, string messageId, CancellationToken ct)
    {
        var state = await ScalarAsync<long>(connection, """
            SELECT CASE
                WHEN EXISTS(SELECT 1 FROM messages WHERE id = $id AND typeof(id) = 'text') THEN 1
                WHEN EXISTS(SELECT 1 FROM messages WHERE id = $id) THEN -1
                ELSE 0 END;
            """, ct, transaction, ("$id", messageId));
        if (state < 0)
            throw new InvalidOperationException("A message ID has malformed retained storage and needs review.");
        if (state == 1 && await ScalarAsync<long>(connection, """
                SELECT EXISTS(SELECT 1 FROM draft_preparation_cancellations c
                    WHERE c.message_id IS $id);
                """, ct, transaction, ("$id", messageId)) != 0)
        {
            // The old INSERT ... ON CONFLICT UPDATE statement ran the v44
            // BEFORE INSERT cancellation fence even for an existing row.
            // Preserve that hold for retained overlapping history on this
            // explicit UPDATE branch under the caller's immediate transaction.
            throw new InvalidOperationException("Draft message identity was cancelled.");
        }
        return state == 1;
    }

    private static async Task<bool> AdmitSummarySynchronizationAsync(SqliteConnection connection,
        SqliteTransaction transaction, MailMessageSummary message, bool providerIdentityResolved, CancellationToken ct)
    {
        // All checks and the eventual write share the caller's immediate transaction.
        // No permissive CLR decoding can turn a malformed stored identity into a match.
        var invalid = await ScalarAsync<long>(connection, """
            SELECT NOT EXISTS(SELECT 1 FROM accounts a JOIN folders f ON f.account_id = a.id
                WHERE a.id = $account AND f.id = $folder)
              OR EXISTS(SELECT 1 FROM messages m WHERE m.id = $message AND (
                  m.account_id IS NOT $account OR
                  NOT EXISTS(SELECT 1 FROM folders f WHERE f.id = m.folder_id AND f.account_id = $account) OR
                  typeof(m.provider_message_id) NOT IN ('null','text') OR
                  ($resolved = 0 AND m.provider_message_id IS NOT $provider AND
                      (m.provider_message_id IS NOT NULL OR m.content_publication_token IS NOT NULL))));
            """, ct, transaction, ("$account", message.AccountId), ("$folder", message.FolderId),
            ("$message", message.Id), ("$provider", message.ProviderMessageId), ("$resolved", providerIdentityResolved ? 1 : 0));
        if (invalid != 0)
            throw new InvalidOperationException("Message summary synchronization requires an unchanged account and verified provider identity.");
        // Pending deletions (and other unresolved intents) must not resurrect a
        // missing row. Skip it so a sync-before-replay cycle can still progress.
        return !await ShouldSkipAbsentSummaryAsync(connection, transaction, message.AccountId, message.Id, ct);
    }

    private async Task<bool> UpsertSynchronizedSummaryAsync(SqliteConnection connection,
        SqliteTransaction transaction, MailMessageSummary message, bool providerIdentityResolved, CancellationToken ct)
    {
        if (!await AdmitSummarySynchronizationAsync(connection, transaction, message, providerIdentityResolved, ct)) return false;
        var exists = await MessageRowExistsForBranchAsync(connection, transaction, message.Id, ct);
        var command = CreateCommand(connection,
            exists ? ProviderCompatibleSummaryUpdateSql : ProviderCompatibleSummaryInsertSql, transaction);
        await using var profilePhysical1 = RetainProfileSqlResource(command);
        try
        {
            var parameters = CreateMessageParameters(command);
            BindMessageParameters(parameters, message);
            if (await command.ExecuteNonQueryAsync(ct) != 1)
                throw new InvalidOperationException("The admitted message summary could not be stored.");
            return true;

        }
        catch (Exception profileBodyFailure)
        {profilePhysical1.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    private async Task RefreshSynchronizedSummaryFtsAsync(SqliteConnection connection,
        SqliteTransaction transaction, bool bulk, string? messageId, CancellationToken ct)
    {
        if (!options.EnableFullTextSearch) return;
        var selection = bulk ? "SELECT id FROM tapal_bulk_message_ids" : "SELECT $messageId";
        // Held generations still have useful envelope headers. Their body and
        // attachment-name projections must not be recreated by a summary refresh.
        await ExecuteNonQueryAsync(connection, $$"""
            DELETE FROM messages_fts WHERE message_id IN ({{selection}});
            INSERT INTO messages_fts(message_id,subject,sender,recipients,body_preview,attachment_names)
            SELECT m.id,m.subject,m.from_address,m.to_json || ' ' || m.cc_json,
                CASE WHEN m.content_projection_status = 1 OR (m.content_projection_status = 0 AND m.content_publication_token IS NULL)
                    THEN m.body_preview ELSE '' END,
                CASE WHEN m.content_projection_status = 1 OR (m.content_projection_status = 0 AND m.content_publication_token IS NULL)
                    THEN COALESCE((SELECT group_concat(a.file_name,' ') FROM attachments a WHERE a.message_id=m.id),'') ELSE '' END
            FROM messages m WHERE m.id IN ({{selection}});
            """, ct, transaction, ("$messageId", messageId));
    }
}
