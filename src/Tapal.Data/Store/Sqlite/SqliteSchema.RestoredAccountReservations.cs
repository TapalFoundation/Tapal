namespace Tapal.Data.Store.Sqlite;

public static partial class SqliteSchema
{
    public const string RestoredAccountReservationsMigrationId = "0049_restored_account_reservations";

    // Point-in-time SQL ownership/history admission, not provider or filesystem
    // identity. Unattributable retained ownership children deny all reservations;
    // neither a path/ID convention nor a deleted live parent proves another owner.
    // NULL source_account_id on ordinary contacts/calendar is local-only data and
    // does not identify an account. NULL retained blob/import ownership is ambiguous.
    internal const string RestoredAccountHasDataPredicateSql = """
        EXISTS(SELECT 1 FROM identities WHERE account_id IS $accountId)
        OR EXISTS(SELECT 1 FROM folders WHERE account_id IS $accountId)
        OR EXISTS(SELECT 1 FROM labels WHERE account_id IS $accountId)
        OR EXISTS(SELECT 1 FROM threads WHERE account_id IS $accountId)
        OR EXISTS(SELECT 1 FROM messages WHERE account_id IS $accountId)
        OR EXISTS(SELECT 1 FROM operation_queue WHERE account_id IS $accountId)
        OR EXISTS(SELECT 1 FROM sync_checkpoints WHERE account_id IS $accountId)
        OR EXISTS(SELECT 1 FROM contacts WHERE source_account_id IS $accountId)
        OR EXISTS(SELECT 1 FROM calendar_events WHERE source_account_id IS $accountId)
        OR EXISTS(SELECT 1 FROM provider_message_locations WHERE account_id IS $accountId)
        OR EXISTS(SELECT 1 FROM provider_message_aliases WHERE account_id IS $accountId)
        OR EXISTS(SELECT 1 FROM local_import_legacy_aliases WHERE account_id IS $accountId)
        OR EXISTS(SELECT 1 FROM local_import_message_creations WHERE account_id IS $accountId)
        OR EXISTS(SELECT 1 FROM local_import_source_runs WHERE target_account_id IS $accountId)
        OR EXISTS(SELECT 1 FROM local_import_emlx_source_observations WHERE target_account_id IS $accountId)
        OR EXISTS(SELECT 1 FROM provider_content_fetch_tickets WHERE account_id IS $accountId)
        OR EXISTS(SELECT 1 FROM provider_content_publications WHERE account_id IS $accountId)
        OR EXISTS(SELECT 1 FROM pop3_maildrop_scopes WHERE account_id IS $accountId)
        OR EXISTS(SELECT 1 FROM pop3_uidl_targets WHERE account_id IS $accountId)
        OR EXISTS(SELECT 1 FROM draft_publications WHERE account_id IS $accountId)
        OR EXISTS(SELECT 1 FROM draft_preparation_cancellations WHERE account_id IS $accountId)
        OR EXISTS(SELECT 1 FROM generic_blob_publications WHERE account_id IS $accountId)
        OR EXISTS(SELECT 1 FROM generic_blob_target_admissions WHERE account_id IS $accountId)
        OR EXISTS(SELECT 1 FROM generic_blob_capture_attempts WHERE account_id IS $accountId)
        OR EXISTS(SELECT 1 FROM local_import_owned_items WHERE account_id IS $accountId OR account_id IS NULL)
        OR EXISTS(SELECT 1 FROM deferred_blob_deletion_candidates WHERE account_id IS $accountId OR account_id IS NULL)
        OR EXISTS(SELECT 1 FROM generic_blob_retirement_observations WHERE account_id IS $accountId OR account_id IS NULL)
        OR EXISTS(SELECT 1 FROM provider_content_previous_messages WHERE account_id IS $accountId OR creation_account_id IS $accountId)
        OR EXISTS(SELECT 1 FROM provider_content_previous_labels WHERE label_account_id IS $accountId)
        OR EXISTS(SELECT 1 FROM pop3_account_scope_anchors WHERE account_id IS $accountId
            AND (lifecycle_version IS NOT 1 OR is_live IS NOT 1 OR latest_scope_token IS NOT NULL
                OR NOT EXISTS(SELECT 1 FROM accounts WHERE id IS $accountId)))
        OR EXISTS(SELECT 1 FROM attachments child WHERE NOT EXISTS(SELECT 1 FROM messages parent WHERE parent.id IS child.message_id))
        OR EXISTS(SELECT 1 FROM mime_parts child WHERE NOT EXISTS(SELECT 1 FROM messages parent WHERE parent.id IS child.message_id))
        OR EXISTS(SELECT 1 FROM message_labels child WHERE NOT EXISTS(SELECT 1 FROM messages parent WHERE parent.id IS child.message_id))
        OR EXISTS(SELECT 1 FROM message_labels child WHERE NOT EXISTS(SELECT 1 FROM labels parent WHERE parent.id IS child.label_id))
        OR EXISTS(SELECT 1 FROM cleaning_search_candidates child WHERE NOT EXISTS(SELECT 1 FROM messages parent WHERE parent.id IS child.message_id))
        OR EXISTS(SELECT 1 FROM local_import_blob_publications child WHERE NOT EXISTS(SELECT 1 FROM local_import_message_creations parent WHERE parent.creation_token IS child.creation_token))
        OR EXISTS(SELECT 1 FROM local_import_blob_cleanup_requests child WHERE NOT EXISTS(SELECT 1 FROM local_import_message_creations parent WHERE parent.creation_token IS child.creation_token))
        OR EXISTS(SELECT 1 FROM local_import_source_files child WHERE NOT EXISTS(SELECT 1 FROM local_import_source_runs parent WHERE parent.run_fingerprint IS child.run_fingerprint))
        OR EXISTS(SELECT 1 FROM local_import_source_observations child WHERE NOT EXISTS(SELECT 1 FROM local_import_source_runs parent WHERE parent.run_fingerprint IS child.run_fingerprint))
        OR EXISTS(SELECT 1 FROM provider_content_publication_blobs child WHERE NOT EXISTS(SELECT 1 FROM provider_content_publications parent WHERE parent.fetch_token IS child.fetch_token))
        OR EXISTS(SELECT 1 FROM provider_content_previous_messages child WHERE NOT EXISTS(SELECT 1 FROM provider_content_publications parent WHERE parent.fetch_token IS child.fetch_token))
        OR EXISTS(SELECT 1 FROM provider_content_previous_attachments child WHERE NOT EXISTS(SELECT 1 FROM provider_content_publications parent WHERE parent.fetch_token IS child.fetch_token))
        OR EXISTS(SELECT 1 FROM provider_content_previous_parts child WHERE NOT EXISTS(SELECT 1 FROM provider_content_publications parent WHERE parent.fetch_token IS child.fetch_token))
        OR EXISTS(SELECT 1 FROM provider_content_previous_labels child WHERE NOT EXISTS(SELECT 1 FROM provider_content_publications parent WHERE parent.fetch_token IS child.fetch_token))
        OR EXISTS(SELECT 1 FROM draft_publication_blobs child WHERE NOT EXISTS(SELECT 1 FROM draft_publications parent WHERE parent.operation_id IS child.operation_id))
        OR EXISTS(SELECT 1 FROM generic_blob_publication_plans child WHERE NOT EXISTS(SELECT 1 FROM generic_blob_publications parent WHERE parent.operation_id IS child.operation_id))
        OR EXISTS(SELECT 1 FROM generic_blob_publication_witnesses child WHERE NOT EXISTS(SELECT 1 FROM generic_blob_publications parent WHERE parent.operation_id IS child.operation_id))
        OR EXISTS(SELECT 1 FROM local_import_emlx_message_links child WHERE NOT EXISTS(
            SELECT 1 FROM local_import_emlx_source_observations parent
            WHERE parent.run_fingerprint IS child.run_fingerprint AND parent.source_id IS child.source_id))
        """;

    // A getter avoids static initialization order dependence across partial files.
    // The replacement is a fixed SQL identifier, never caller-provided text.
    public static string RestoredAccountReservationsMigrationSql => """
        CREATE TABLE restored_account_reservations (
            account_id TEXT PRIMARY KEY NOT NULL CHECK(typeof(account_id)='text' AND length(account_id) BETWEEN 1 AND 4096 AND instr(account_id,char(0))=0 AND length(CAST(account_id AS BLOB))<=16384),
            operation_id TEXT NOT NULL UNIQUE CHECK(typeof(operation_id)='text' AND length(operation_id) BETWEEN 1 AND 4096 AND instr(operation_id,char(0))=0 AND length(CAST(operation_id AS BLOB))<=16384),
            request_version INTEGER NOT NULL CHECK(typeof(request_version)='integer' AND request_version=1),
            writer_generation TEXT NOT NULL CHECK(typeof(writer_generation)='text' AND length(writer_generation)=32 AND length(CAST(writer_generation AS BLOB))=32 AND instr(writer_generation,char(0))=0 AND writer_generation NOT GLOB '*[^0-9a-f]*' AND writer_generation <> '00000000000000000000000000000000'),
            display_name TEXT NOT NULL CHECK(typeof(display_name)='text' AND length(display_name) BETWEEN 1 AND 4096 AND instr(display_name,char(0))=0 AND length(CAST(display_name AS BLOB))<=16384),
            primary_address TEXT NOT NULL CHECK(typeof(primary_address)='text' AND length(primary_address) BETWEEN 1 AND 4096 AND instr(primary_address,char(0))=0 AND length(CAST(primary_address AS BLOB))<=16384),
            provider_kind TEXT NOT NULL CHECK(typeof(provider_kind)='text' AND provider_kind IN ('ImapSmtp','Gmail','MicrosoftGraph','Pop3')),
            reservation_token TEXT NOT NULL UNIQUE CHECK(typeof(reservation_token)='text' AND length(reservation_token)=32 AND length(CAST(reservation_token AS BLOB))=32 AND instr(reservation_token,char(0))=0 AND reservation_token NOT GLOB '*[^0-9a-f]*' AND reservation_token <> '00000000000000000000000000000000'),
            reserved_at_utc TEXT NOT NULL CHECK(typeof(reserved_at_utc)='text' AND length(reserved_at_utc) BETWEEN 1 AND 64 AND instr(reserved_at_utc,char(0))=0 AND length(CAST(reserved_at_utc AS BLOB))<=256)
        ) WITHOUT ROWID;

        CREATE TRIGGER restored_account_reservation_no_update BEFORE UPDATE ON restored_account_reservations
        BEGIN SELECT RAISE(ABORT,'A restored account reservation is immutable.'); END;
        CREATE TRIGGER restored_account_reservation_no_delete BEFORE DELETE ON restored_account_reservations
        BEGIN SELECT RAISE(ABORT,'A restored account reservation cannot be released by ordinary mutation.'); END;
        CREATE TRIGGER restored_account_reservation_no_replace BEFORE INSERT ON restored_account_reservations
        WHEN EXISTS(SELECT 1 FROM restored_account_reservations WHERE account_id IS NEW.account_id
            OR operation_id IS NEW.operation_id OR reservation_token IS NEW.reservation_token)
        BEGIN SELECT RAISE(ABORT,'A restored account reservation cannot replace retained history.'); END;

        -- Block identity replacement including hidden rowid victims: ordinary
        -- tables can use INSERT/UPDATE OR REPLACE with recursive triggers disabled.
        CREATE TRIGGER restored_account_account_insert BEFORE INSERT ON accounts
        WHEN EXISTS(SELECT 1 FROM restored_account_reservations r WHERE r.account_id IS NEW.id)
            OR EXISTS(SELECT 1 FROM accounts victim JOIN restored_account_reservations r ON r.account_id=victim.id
                WHERE victim.id IS NEW.id OR victim.rowid IS NEW.rowid)
        BEGIN SELECT RAISE(ABORT,'The restored account is reserved and remains disabled.'); END;
        CREATE TRIGGER restored_account_account_update BEFORE UPDATE ON accounts
        WHEN EXISTS(SELECT 1 FROM restored_account_reservations r WHERE r.account_id IS OLD.id OR r.account_id IS NEW.id)
            OR EXISTS(SELECT 1 FROM accounts victim JOIN restored_account_reservations r ON r.account_id=victim.id
                WHERE victim.id IS NEW.id OR victim.rowid IS NEW.rowid)
        BEGIN SELECT RAISE(ABORT,'The restored account is reserved and remains disabled.'); END;
        CREATE TRIGGER restored_account_account_delete BEFORE DELETE ON accounts
        WHEN EXISTS(SELECT 1 FROM restored_account_reservations WHERE account_id IS OLD.id)
        BEGIN SELECT RAISE(ABORT,'The restored account reservation must be retained.'); END;

        -- No status exception: held, scheduled, paused, terminal, retries and
        -- lease recovery cannot sneak an operation into this reserved identity.
        CREATE TRIGGER restored_account_queue_insert BEFORE INSERT ON operation_queue
        WHEN EXISTS(SELECT 1 FROM restored_account_reservations WHERE account_id IS NEW.account_id)
            OR EXISTS(SELECT 1 FROM operation_queue victim JOIN restored_account_reservations r ON r.account_id=victim.account_id
                WHERE victim.id IS NEW.id OR victim.rowid IS NEW.rowid)
        BEGIN SELECT RAISE(ABORT,'The restored account queue is reserved.'); END;
        CREATE TRIGGER restored_account_queue_update BEFORE UPDATE ON operation_queue
        WHEN EXISTS(SELECT 1 FROM restored_account_reservations WHERE account_id IS OLD.account_id OR account_id IS NEW.account_id)
            OR EXISTS(SELECT 1 FROM operation_queue victim JOIN restored_account_reservations r ON r.account_id=victim.account_id
                WHERE victim.id IS NEW.id OR victim.rowid IS NEW.rowid)
        BEGIN SELECT RAISE(ABORT,'The restored account queue is reserved.'); END;
        CREATE TRIGGER restored_account_queue_delete BEFORE DELETE ON operation_queue
        WHEN EXISTS(SELECT 1 FROM restored_account_reservations WHERE account_id IS OLD.account_id)
        BEGIN SELECT RAISE(ABORT,'The restored account queue is reserved.'); END;
        """ + $"""

        CREATE TRIGGER restored_account_reservation_admit BEFORE INSERT ON restored_account_reservations
        WHEN NOT EXISTS(SELECT 1 FROM accounts WHERE id IS NEW.account_id AND display_name IS NEW.display_name
            AND primary_address IS NEW.primary_address AND provider_kind IS NEW.provider_kind
            AND typeof(is_enabled)='integer' AND is_enabled=0)
            OR NOT EXISTS(SELECT 1 FROM pop3_account_scope_anchors WHERE account_id IS NEW.account_id
                AND lifecycle_version=1 AND is_live=1 AND latest_scope_token IS NULL)
            OR ({RestoredAccountHasDataPredicateSql.Replace("$accountId", "NEW.account_id", StringComparison.Ordinal)})
        BEGIN SELECT RAISE(ABORT,'A restored account reservation requires an exact disabled empty target.'); END;
        """;
}
