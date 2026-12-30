using Microsoft.Data.Sqlite;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    private static async Task RequireSameOwnerHistoryForAccountDeletionAsync(
        SqliteConnection connection, SqliteTransaction transaction, string accountId,
        CancellationToken cancellationToken)
    {
        // Account deletion selects these rows by their own account OR by the
        // selected message. Admit the complete resulting footprint before any
        // stage update or DELETE. Queue rows may intentionally lack a message;
        // provider routes may not. A non-null missing or foreign message is held.
        var held = await ScalarAsync<long>(connection, """
            WITH selected_history AS (
                SELECT q.account_id, q.message_id, 1 AS permits_null_message
                FROM operation_queue q
                WHERE q.account_id = $account COLLATE BINARY
                   OR q.message_id IN (SELECT id FROM messages
                       WHERE account_id = $account COLLATE BINARY)
                UNION ALL
                SELECT a.account_id, a.message_id, 0
                FROM provider_message_aliases a
                WHERE a.account_id = $account COLLATE BINARY
                   OR a.message_id IN (SELECT id FROM messages
                       WHERE account_id = $account COLLATE BINARY)
                UNION ALL
                SELECT l.account_id, l.message_id, 0
                FROM provider_message_locations l
                WHERE l.account_id = $account COLLATE BINARY
                   OR l.message_id IN (SELECT id FROM messages
                       WHERE account_id = $account COLLATE BINARY)
            )
            SELECT EXISTS(SELECT 1 FROM selected_history h
                LEFT JOIN messages m ON m.id = h.message_id COLLATE BINARY
                WHERE typeof(h.account_id) <> 'text'
                   OR length(h.account_id) = 0
                   OR h.account_id COLLATE BINARY IS NOT $account
                   OR NOT EXISTS(SELECT 1 FROM accounts owner
                       WHERE owner.id = h.account_id COLLATE BINARY)
                   OR ((h.message_id IS NOT NULL OR h.permits_null_message = 0)
                       AND (typeof(h.message_id) <> 'text'
                            OR length(h.message_id) = 0
                            OR typeof(m.id) <> 'text'
                            OR typeof(m.account_id) <> 'text'
                            OR m.account_id COLLATE BINARY IS NOT h.account_id)));
            """, cancellationToken, transaction, ("$account", accountId));
        if (held != 0)
            throw new InvalidOperationException(
                "Account deletion includes missing, malformed, or cross-account queue or provider history. No account rows were deleted.");

        // Deleting a queue row also erases its immutable review decisions by
        // FK and trigger. Their independent account_id must be admitted too;
        // otherwise an A queue row could silently erase a B user decision.
        // A decision claiming this account but lacking its queue endpoint also
        // holds rather than being abandoned by a completed account deletion.
        var reviewHeld = await ScalarAsync<long>(connection, """
            SELECT EXISTS(SELECT 1 FROM operation_review_decisions d
                LEFT JOIN operation_queue q ON q.id = d.operation_id COLLATE BINARY
                WHERE (d.account_id = $account COLLATE BINARY
                       OR q.account_id = $account COLLATE BINARY
                       OR q.message_id IN (SELECT id FROM messages
                           WHERE account_id = $account COLLATE BINARY))
                  AND (typeof(d.operation_id) <> 'text'
                       OR length(d.operation_id) = 0
                       OR typeof(d.account_id) <> 'text'
                       OR length(d.account_id) = 0
                       OR typeof(q.id) <> 'text'
                       OR q.account_id COLLATE BINARY IS NOT $account
                       OR d.account_id COLLATE BINARY IS NOT $account
                       OR d.account_id COLLATE BINARY IS NOT q.account_id));
            """, cancellationToken, transaction, ("$account", accountId));
        if (reviewHeld != 0)
            throw new InvalidOperationException(
                "Account deletion includes missing or cross-account operation review decisions. No account rows were deleted.");

        // Selected message deletion cascades to its import-creation receipt;
        // queue and provider DELETE triggers can also mark it non-pristine.
        // The receipt's own account claim must match the message owner.
        var importHeld = await ScalarAsync<long>(connection, """
            SELECT EXISTS(SELECT 1 FROM local_import_message_creations c
                LEFT JOIN messages m ON m.id = c.message_id COLLATE BINARY
                WHERE (c.account_id = $account COLLATE BINARY
                       OR m.account_id = $account COLLATE BINARY)
                  AND (typeof(c.account_id) <> 'text'
                       OR length(c.account_id) = 0
                       OR c.account_id COLLATE BINARY IS NOT $account
                       OR typeof(c.message_id) <> 'text'
                       OR length(c.message_id) = 0
                       OR typeof(m.id) <> 'text'
                       OR typeof(m.account_id) <> 'text'
                       OR m.account_id COLLATE BINARY IS NOT c.account_id));
            """, cancellationToken, transaction, ("$account", accountId));
        if (importHeld != 0)
            throw new InvalidOperationException(
                "Account deletion includes missing or cross-account import-creation history. No account rows were deleted.");

        // Queue, provider, message, account and folder DELETE triggers retire
        // current fetch tickets by these keys. A retained ticket for another
        // account must not be invalidated as collateral damage.
        var ticketHeld = await ScalarAsync<long>(connection, """
            SELECT EXISTS(SELECT 1 FROM provider_content_fetch_tickets t
                LEFT JOIN messages m ON m.id = t.message_id COLLATE BINARY
                LEFT JOIN folders f ON f.id = t.folder_id COLLATE BINARY
                WHERE t.is_current = 1
                  AND (t.account_id = $account COLLATE BINARY
                       OR m.account_id = $account COLLATE BINARY
                       OR f.account_id = $account COLLATE BINARY)
                  AND (typeof(t.account_id) <> 'text'
                       OR length(t.account_id) = 0
                       OR t.account_id COLLATE BINARY IS NOT $account
                       OR typeof(t.message_id) <> 'text'
                       OR length(t.message_id) = 0
                       OR typeof(m.id) <> 'text'
                       OR typeof(m.account_id) <> 'text'
                       OR m.account_id COLLATE BINARY IS NOT t.account_id
                       OR typeof(t.folder_id) <> 'text'
                       OR length(t.folder_id) = 0
                       OR typeof(f.id) <> 'text'
                       OR typeof(f.account_id) <> 'text'
                       OR f.account_id COLLATE BINARY IS NOT t.account_id));
            """, cancellationToken, transaction, ("$account", accountId));
        if (ticketHeld != 0)
            throw new InvalidOperationException(
                "Account deletion includes missing or cross-account current provider fetch tickets. No account rows were deleted.");

        // A selected message DELETE also retires its current POP UIDL target
        // by message ID. The target has its own account claim, so a B target
        // linked to an A message must be held before either target or ticket
        // state changes.
        var popTargetHeld = await ScalarAsync<long>(connection, """
            SELECT EXISTS(SELECT 1 FROM pop3_uidl_targets p
                LEFT JOIN messages m ON m.id = p.message_id COLLATE BINARY
                WHERE p.is_message_current = 1
                  AND (p.account_id = $account COLLATE BINARY
                       OR m.account_id = $account COLLATE BINARY)
                  AND (typeof(p.account_id) <> 'text'
                       OR length(p.account_id) = 0
                       OR p.account_id COLLATE BINARY IS NOT $account
                       OR typeof(p.message_id) <> 'text'
                       OR length(p.message_id) = 0
                       OR typeof(m.id) <> 'text'
                       OR typeof(m.account_id) <> 'text'
                       OR m.account_id COLLATE BINARY IS NOT p.account_id));
            """, cancellationToken, transaction, ("$account", accountId));
        if (popTargetHeld != 0)
            throw new InvalidOperationException(
                "Account deletion includes missing or cross-account current POP targets. No account rows were deleted.");

        // The live generic target admission is a publication capability, not
        // cleanup history. DELETE triggers can retire it by selected account,
        // folder, message, queue ID, or an invalidated fetch-ticket token.
        // Hold any such candidate until the complete terminal protocol settles it.
        var genericHeld = await ScalarAsync<long>(connection, """
            SELECT EXISTS(SELECT 1 FROM generic_blob_target_admissions g
                WHERE g.is_current = 1
                  AND (g.account_id IS $account
                       OR g.message_id IN (SELECT id FROM messages
                           WHERE account_id = $account COLLATE BINARY)
                       OR g.folder_id IN (SELECT id FROM folders
                           WHERE account_id = $account COLLATE BINARY)
                       OR EXISTS(SELECT 1 FROM operation_queue q
                           WHERE (q.account_id = $account COLLATE BINARY
                                  OR q.message_id IN (SELECT id FROM messages
                                      WHERE account_id = $account COLLATE BINARY))
                             AND g.operation_id IS q.id)
                       OR EXISTS(SELECT 1 FROM provider_content_fetch_tickets t
                           WHERE t.is_current = 1
                             AND (t.account_id = $account COLLATE BINARY
                                  OR t.message_id IN (SELECT id FROM messages
                                      WHERE account_id = $account COLLATE BINARY)
                                  OR t.folder_id IN (SELECT id FROM folders
                                      WHERE account_id = $account COLLATE BINARY))
                             AND g.operation_id IS t.token)));
            """, cancellationToken, transaction, ("$account", accountId));
        if (genericHeld != 0)
            throw new InvalidOperationException(
                "Account deletion could retire a current generic blob target admission. No account rows were deleted.");

        // Planned draft witnesses can be invalidated by the selected IDs and
        // by attachment/raw storage-key collisions, including another account's
        // draft. No planned witness is silently consumed by account deletion.
        var draftHeld = await ScalarAsync<long>(connection, """
            SELECT EXISTS(SELECT 1 FROM draft_publications d
                WHERE d.state = 'Planned' AND d.is_current = 1
                  AND (d.account_id IS $account
                       OR d.folder_id IN (SELECT id FROM folders
                           WHERE account_id = $account COLLATE BINARY)
                       OR d.message_id IN (SELECT id FROM messages
                           WHERE account_id = $account COLLATE BINARY)
                       OR EXISTS(SELECT 1 FROM operation_queue q
                           WHERE (q.account_id = $account COLLATE BINARY
                                  OR q.message_id IN (SELECT id FROM messages
                                      WHERE account_id = $account COLLATE BINARY))
                             AND d.operation_id IS q.id)
                       OR EXISTS(SELECT 1 FROM provider_message_locations l
                           WHERE (l.account_id = $account COLLATE BINARY
                                  OR l.message_id IN (SELECT id FROM messages
                                      WHERE account_id = $account COLLATE BINARY))
                             AND d.operation_id IS l.pending_operation_id)
                       OR EXISTS(SELECT 1 FROM draft_publication_blobs b
                           WHERE b.operation_id IS d.operation_id
                             AND (EXISTS(SELECT 1 FROM messages m
                                   WHERE m.account_id = $account COLLATE BINARY
                                     AND m.raw_mime_storage_key IS NOT NULL
                                     AND b.storage_key IS m.raw_mime_storage_key)
                                  OR EXISTS(SELECT 1 FROM attachments a
                                      JOIN messages m ON m.id = a.message_id
                                   WHERE m.account_id = $account COLLATE BINARY
                                     AND (b.attachment_id IS a.id
                                          OR (a.storage_key IS NOT NULL
                                              AND b.storage_key IS a.storage_key)))
                                  OR EXISTS(SELECT 1 FROM mime_parts p
                                      JOIN messages m ON m.id = p.message_id
                                   WHERE m.account_id = $account COLLATE BINARY
                                     AND p.storage_key IS NOT NULL
                                     AND b.storage_key IS p.storage_key)
                                  OR EXISTS(SELECT 1 FROM local_import_message_creations c
                                      JOIN messages m ON m.id = c.message_id
                                   WHERE m.account_id = $account COLLATE BINARY
                                     AND c.raw_storage_key IS NOT NULL
                                     AND b.storage_key IS c.raw_storage_key)))));
            """, cancellationToken, transaction, ("$account", accountId));
        if (draftHeld != 0)
            throw new InvalidOperationException(
                "Account deletion could retire a current draft publication witness. No account rows were deleted.");
    }
}
