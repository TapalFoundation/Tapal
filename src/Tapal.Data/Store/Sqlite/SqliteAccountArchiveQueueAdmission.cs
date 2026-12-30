using Microsoft.Data.Sqlite;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    private static async Task RequireSameOwnerQueueFootprintForAccountArchiveAsync(
        SqliteConnection connection, SqliteTransaction transaction, string accountId,
        CancellationToken cancellationToken)
    {
        // The archive DELETE selects queue rows by their own account, not by
        // message owner. A queue row pointing at another account's message
        // must not erase that account's review or invalidate its witnesses.
        var queueHeld = await ScalarAsync<long>(connection, """
            SELECT EXISTS(SELECT 1 FROM operation_queue q
                LEFT JOIN messages m ON m.id = q.message_id COLLATE BINARY
                WHERE q.account_id = $account COLLATE BINARY
                  AND (typeof(q.account_id) <> 'text'
                       OR q.account_id COLLATE BINARY IS NOT $account
                       OR (q.message_id IS NOT NULL
                           AND (typeof(q.message_id) <> 'text'
                                OR length(q.message_id) = 0
                                OR typeof(m.id) <> 'text'
                                OR typeof(m.account_id) <> 'text'
                                OR m.account_id COLLATE BINARY IS NOT $account))));
            """, cancellationToken, transaction, ("$account", accountId));
        if (queueHeld != 0)
            throw new InvalidOperationException(
                "Local archive includes missing or cross-account queue message history. No queue rows were deleted.");

        // Queue DELETE cascades to review decisions, with an explicit trigger
        // also deleting them when an imported connection lacks FK enforcement.
        // A decision claiming this account but missing its queue endpoint is
        // held as well; completing the archive must not strand that receipt.
        var reviewHeld = await ScalarAsync<long>(connection, """
            SELECT EXISTS(SELECT 1 FROM operation_review_decisions d
                LEFT JOIN operation_queue q ON q.id = d.operation_id COLLATE BINARY
                WHERE (d.account_id = $account COLLATE BINARY
                       OR q.account_id = $account COLLATE BINARY)
                  AND (typeof(d.operation_id) <> 'text'
                       OR length(d.operation_id) = 0
                       OR typeof(d.account_id) <> 'text'
                       OR length(d.account_id) = 0
                       OR typeof(q.id) <> 'text'
                       OR q.account_id COLLATE BINARY IS NOT $account
                       OR d.account_id COLLATE BINARY IS NOT $account
                       OR d.account_id COLLATE BINARY IS NOT q.account_id
                       OR d.operation_kind COLLATE BINARY IS NOT q.kind));
            """, cancellationToken, transaction, ("$account", accountId));
        if (reviewHeld != 0)
            throw new InvalidOperationException(
                "Local archive includes missing or cross-account review-decision history. No queue rows were deleted.");

        // Queue DELETE dirties an import creation receipt by message ID. Its
        // own account claim and the actual message owner must agree before
        // that provenance is changed.
        var importHeld = await ScalarAsync<long>(connection, """
            SELECT EXISTS(SELECT 1 FROM local_import_message_creations c
                LEFT JOIN messages m ON m.id = c.message_id COLLATE BINARY
                LEFT JOIN folders f ON f.id = c.folder_id COLLATE BINARY
                WHERE c.is_pristine = 1
                  AND EXISTS(SELECT 1 FROM operation_queue q
                      WHERE q.account_id = $account COLLATE BINARY
                        AND q.message_id = c.message_id COLLATE BINARY)
                  AND (typeof(c.account_id) <> 'text'
                       OR length(c.account_id) = 0
                       OR c.account_id COLLATE BINARY IS NOT $account
                       OR typeof(m.id) <> 'text'
                       OR typeof(m.account_id) <> 'text'
                       OR m.account_id COLLATE BINARY IS NOT $account
                       OR typeof(c.folder_id) <> 'text'
                       OR length(c.folder_id) = 0
                       OR typeof(f.id) <> 'text'
                       OR f.account_id COLLATE BINARY IS NOT $account
                       OR m.folder_id COLLATE BINARY IS NOT c.folder_id
                       OR EXISTS(SELECT 1 FROM local_import_owned_items r
                           LEFT JOIN local_import_source_runs run
                             ON run.run_fingerprint = r.run_fingerprint COLLATE BINARY
                           WHERE (r.creation_token IS c.creation_token
                                  OR (r.item_kind = 'Message'
                                      AND r.local_id = c.message_id COLLATE BINARY))
                             AND (r.item_kind IS NOT 'Message'
                                  OR r.local_id COLLATE BINARY IS NOT c.message_id
                                  OR r.creation_token COLLATE BINARY IS NOT c.creation_token
                                  OR r.account_id COLLATE BINARY IS NOT $account
                                  OR r.folder_id COLLATE BINARY IS NOT c.folder_id
                                  OR r.content_fingerprint COLLATE BINARY IS NOT c.content_fingerprint
                                  OR (run.run_fingerprint IS NOT NULL
                                      AND run.target_account_id COLLATE BINARY IS NOT $account)))));
            """, cancellationToken, transaction, ("$account", accountId));
        if (importHeld != 0)
            throw new InvalidOperationException(
                "Local archive would change missing or cross-account import provenance. No queue rows were deleted.");

        // Checkpoints may use synthetic PIM keys with no folders row. But a
        // selected checkpoint whose folder ID resolves to a real B-owned folder
        // must not be erased by this account's archive.
        var checkpointHeld = await ScalarAsync<long>(connection, """
            SELECT EXISTS(SELECT 1 FROM sync_checkpoints s
                JOIN folders f ON f.id = s.folder_id COLLATE BINARY
                WHERE s.account_id = $account COLLATE BINARY
                  AND (typeof(f.account_id) <> 'text'
                       OR f.account_id COLLATE BINARY IS NOT $account));
            """, cancellationToken, transaction, ("$account", accountId));
        if (checkpointHeld != 0)
            throw new InvalidOperationException(
                "Local archive would erase a checkpoint for another account's folder. No queue rows were deleted.");

        // Both queue DELETE and account disable retire current fetch tickets.
        // Until fetch cancellation has an operation-bound settlement protocol,
        // hold every ticket either statement would invalidate. This also
        // prevents the ticket UPDATE from retiring a generic/draft witness.
        var fetchHeld = await ScalarAsync<long>(connection, """
            SELECT EXISTS(SELECT 1 FROM provider_content_fetch_tickets t
                WHERE t.is_current = 1
                  AND (t.account_id = $account COLLATE BINARY
                       OR EXISTS(SELECT 1 FROM operation_queue q
                           WHERE q.account_id = $account COLLATE BINARY
                             AND q.message_id = t.message_id COLLATE BINARY)));
            """, cancellationToken, transaction, ("$account", accountId));
        if (fetchHeld != 0)
            throw new InvalidOperationException(
                "Local archive would retire a current provider fetch ticket. Settle the fetch before deleting queue rows.");

        // Queue DELETE and the later account/POP lifecycle updates can retire
        // current generic target admissions. Keep the capability intact until
        // it has a durable terminal settlement.
        var genericHeld = await ScalarAsync<long>(connection, """
            SELECT EXISTS(SELECT 1 FROM generic_blob_target_admissions g
                WHERE g.is_current = 1
                  AND (g.account_id IS $account
                       OR EXISTS(SELECT 1 FROM operation_queue q
                           WHERE q.account_id = $account COLLATE BINARY
                             AND (g.operation_id IS q.id
                                  OR g.message_id IS q.message_id))));
            """, cancellationToken, transaction, ("$account", accountId));
        if (genericHeld != 0)
            throw new InvalidOperationException(
                "Local archive would retire a current generic blob target admission. No queue rows were deleted.");

        // Direct queue/account triggers invalidate planned drafts. Queue
        // deletion can also dirty an import receipt; that receipt's UPDATE
        // invalidates drafts by either message ID or raw storage key.
        var draftHeld = await ScalarAsync<long>(connection, """
            SELECT EXISTS(SELECT 1 FROM draft_publications d
                WHERE d.state = 'Planned' AND d.is_current = 1
                  AND (d.account_id IS $account
                       OR EXISTS(SELECT 1 FROM operation_queue q
                           WHERE q.account_id = $account COLLATE BINARY
                             AND (d.operation_id IS q.id
                                  OR d.message_id IS q.message_id))
                       OR EXISTS(SELECT 1 FROM local_import_message_creations c
                           JOIN operation_queue q ON q.message_id = c.message_id COLLATE BINARY
                           JOIN draft_publication_blobs b ON b.operation_id IS d.operation_id
                           WHERE q.account_id = $account COLLATE BINARY
                             AND c.is_pristine = 1
                             AND c.raw_storage_key IS NOT NULL
                             AND b.storage_key IS c.raw_storage_key)));
            """, cancellationToken, transaction, ("$account", accountId));
        if (draftHeld != 0)
            throw new InvalidOperationException(
                "Local archive would retire a planned draft publication witness. No queue rows were deleted.");

        // Disabling an enabled account retires its Active POP scope. The
        // account lifecycle anchor also rotates without an Active scope; that
        // wider operation-bound transition remains a separate release gate.
        var activePopHeld = await ScalarAsync<long>(connection, """
            SELECT EXISTS(SELECT 1 FROM pop3_maildrop_scopes s
                WHERE s.state = 'Active'
                  AND (s.account_id = $account COLLATE BINARY
                       OR EXISTS(SELECT 1 FROM pop3_account_scope_anchors a
                           WHERE a.account_id = $account COLLATE BINARY
                             AND a.latest_scope_token IS s.scope_token)));
            """, cancellationToken, transaction, ("$account", accountId));
        if (activePopHeld != 0)
            throw new InvalidOperationException(
                "Local archive would retire an Active POP scope without an operation-bound settlement.");
    }
}
