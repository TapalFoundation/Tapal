namespace Tapal.Data.Store.Sqlite;

public static partial class SqliteSchema
{
    public const string ImapMoveSeparationMigrationId = "0050_imap_move_separation_intents";

    // This is a retained issuance witness, not a cursor or a MOVE-completion
    // receipt. Account deletion does not erase the decision or make its token
    // reusable. A later scanner must define its own atomic page/cursor protocol.
    public const string ImapMoveSeparationMigrationSql = """
        CREATE TABLE imap_destination_scan_intents (
            account_id TEXT NOT NULL CHECK(typeof(account_id)='text' AND length(account_id) BETWEEN 1 AND 4096 AND instr(account_id,char(0))=0 AND length(CAST(account_id AS BLOB))<=16384),
            message_id TEXT NOT NULL CHECK(typeof(message_id)='text' AND length(message_id) BETWEEN 1 AND 4096 AND instr(message_id,char(0))=0 AND length(CAST(message_id AS BLOB))<=16384),
            pending_operation_id TEXT NOT NULL UNIQUE CHECK(typeof(pending_operation_id)='text' AND length(pending_operation_id) BETWEEN 1 AND 4096 AND instr(pending_operation_id,char(0))=0 AND length(CAST(pending_operation_id AS BLOB))<=16384),
            source_folder_path TEXT NOT NULL CHECK(typeof(source_folder_path)='text' AND length(source_folder_path) BETWEEN 1 AND 4096 AND instr(source_folder_path,char(0))=0 AND length(CAST(source_folder_path AS BLOB))<=16384),
            source_uid TEXT NOT NULL CHECK(typeof(source_uid)='text' AND length(source_uid) BETWEEN 1 AND 4096 AND instr(source_uid,char(0))=0 AND length(CAST(source_uid AS BLOB))<=16384),
            source_uid_validity INTEGER NULL CHECK(source_uid_validity IS NULL OR (typeof(source_uid_validity)='integer' AND source_uid_validity BETWEEN 0 AND 4294967295)),
            destination_folder_path TEXT NOT NULL CHECK(typeof(destination_folder_path)='text' AND length(destination_folder_path) BETWEEN 1 AND 4096 AND instr(destination_folder_path,char(0))=0 AND length(CAST(destination_folder_path AS BLOB))<=16384),
            writer_generation TEXT NOT NULL CHECK(typeof(writer_generation)='text' AND length(writer_generation)=32 AND length(CAST(writer_generation AS BLOB))=32 AND instr(writer_generation,char(0))=0 AND writer_generation NOT GLOB '*[^0-9a-f]*' AND writer_generation <> '00000000000000000000000000000000'),
            scan_token TEXT NOT NULL UNIQUE CHECK(typeof(scan_token)='text' AND length(scan_token)=32 AND length(CAST(scan_token AS BLOB))=32 AND instr(scan_token,char(0))=0 AND scan_token NOT GLOB '*[^0-9a-f]*' AND scan_token <> '00000000000000000000000000000000'),
            issued_at_utc TEXT NOT NULL CHECK(typeof(issued_at_utc)='text' AND length(issued_at_utc) BETWEEN 1 AND 64 AND instr(issued_at_utc,char(0))=0 AND length(CAST(issued_at_utc AS BLOB))<=256),
            PRIMARY KEY(account_id,message_id),
            CHECK(source_folder_path IS NOT destination_folder_path)
        ) WITHOUT ROWID;
        CREATE INDEX ix_imap_destination_scan_intents_folder
            ON imap_destination_scan_intents(account_id,destination_folder_path,scan_token);

        CREATE TRIGGER imap_destination_scan_intents_no_replace BEFORE INSERT ON imap_destination_scan_intents
        WHEN EXISTS(SELECT 1 FROM imap_destination_scan_intents prior WHERE
            (prior.account_id IS NEW.account_id AND prior.message_id IS NEW.message_id)
            OR prior.pending_operation_id IS NEW.pending_operation_id OR prior.scan_token IS NEW.scan_token)
        BEGIN SELECT RAISE(ABORT,'An IMAP destination scan intent cannot replace retained history.'); END;
        CREATE TRIGGER imap_destination_scan_intents_no_update BEFORE UPDATE ON imap_destination_scan_intents
        BEGIN SELECT RAISE(ABORT,'An IMAP destination scan intent is immutable.'); END;
        CREATE TRIGGER imap_destination_scan_intents_no_delete BEFORE DELETE ON imap_destination_scan_intents
        BEGIN SELECT RAISE(ABORT,'An IMAP destination scan intent must be retained.'); END;

        -- The command writes the sticky source hold and stops queue replay first,
        -- then issues this intent in the same transaction. A direct INSERT cannot
        -- fabricate a release or a destination scan without those current rows.
        CREATE TRIGGER imap_destination_scan_intents_admit BEFORE INSERT ON imap_destination_scan_intents
        WHEN NOT EXISTS(SELECT 1 FROM accounts account JOIN messages message ON message.account_id=account.id
            WHERE account.id IS NEW.account_id AND account.provider_kind='ImapSmtp'
              AND typeof(account.is_enabled)='integer' AND account.is_enabled=1
              AND message.id IS NEW.message_id)
          OR (SELECT COUNT(*) FROM folders WHERE account_id IS NEW.account_id AND provider_path IS NEW.destination_folder_path) IS NOT 1
          OR NOT EXISTS(SELECT 1 FROM provider_message_locations location WHERE location.account_id IS NEW.account_id
              AND location.message_id IS NEW.message_id AND location.folder_provider_path IS NEW.source_folder_path
              AND location.provider_message_id IS NEW.source_uid AND location.uid_validity IS NEW.source_uid_validity
              AND location.pending_operation_id IS NEW.pending_operation_id AND location.pending_destination_path IS NULL)
          OR NOT EXISTS(SELECT 1 FROM provider_message_aliases alias WHERE alias.account_id IS NEW.account_id
              AND alias.message_id IS NEW.message_id AND alias.folder_provider_path IS NEW.source_folder_path
              AND alias.provider_message_id IS NEW.source_uid AND alias.uid_validity IS COALESCE(NEW.source_uid_validity,0))
          OR EXISTS(SELECT 1 FROM provider_message_aliases alias WHERE alias.account_id IS NEW.account_id
              AND alias.message_id IS NEW.message_id AND alias.folder_provider_path IS NEW.destination_folder_path)
          OR NOT EXISTS(SELECT 1 FROM operation_queue operation WHERE operation.id IS NEW.pending_operation_id
              AND operation.account_id IS NEW.account_id AND operation.message_id IS NEW.message_id
              AND operation.status IN ('conflict','cancelled') AND operation.lease_owner IS NULL
              AND operation.lease_expires_at_utc IS NULL
              AND (operation.kind IN ('Move','Restore','Archive') OR (operation.kind='Delete'
                  AND CASE WHEN json_valid(operation.payload) THEN COALESCE(json_extract(operation.payload,'$.Permanent'),1)=0 ELSE 0 END)))
          OR (SELECT COUNT(*) FROM provider_message_locations WHERE pending_operation_id IS NEW.pending_operation_id) IS NOT 1
          OR EXISTS(SELECT 1 FROM operation_queue operation WHERE operation.account_id IS NEW.account_id
              AND operation.message_id IS NEW.message_id AND
                  (operation.status IN ('pending','paused','processing','review_required')
                   OR operation.lease_owner IS NOT NULL OR operation.lease_expires_at_utc IS NOT NULL))
        BEGIN SELECT RAISE(ABORT,'An IMAP destination scan requires an exact separated and stopped source.'); END;

        -- The source alias/location remain historical anti-rebind witnesses. A
        -- supported account deletion may remove live rows, leaving the immutable
        -- intent as history; insertion/replacement cannot revive an old target.
        CREATE TRIGGER imap_separated_location_insert BEFORE INSERT ON provider_message_locations
        WHEN EXISTS(SELECT 1 FROM imap_destination_scan_intents intent WHERE
            (intent.account_id IS NEW.account_id AND intent.message_id IS NEW.message_id)
            OR (intent.account_id IS NEW.account_id AND intent.source_folder_path IS NEW.folder_provider_path
                AND intent.source_uid IS NEW.provider_message_id
                AND intent.source_uid_validity IS NEW.uid_validity)
            OR intent.pending_operation_id IS NEW.pending_operation_id)
          OR EXISTS(SELECT 1 FROM provider_message_locations victim JOIN imap_destination_scan_intents intent
              ON intent.account_id=victim.account_id AND intent.message_id=victim.message_id
              WHERE victim.rowid IS NEW.rowid OR (victim.account_id IS NEW.account_id AND victim.message_id IS NEW.message_id))
        BEGIN SELECT RAISE(ABORT,'A separated IMAP source cannot be rebound.'); END;
        CREATE TRIGGER imap_separated_location_update BEFORE UPDATE ON provider_message_locations
        WHEN EXISTS(SELECT 1 FROM imap_destination_scan_intents intent WHERE
            (intent.account_id IS OLD.account_id AND intent.message_id IS OLD.message_id)
            OR (intent.account_id IS NEW.account_id AND intent.message_id IS NEW.message_id)
            OR (intent.account_id IS NEW.account_id AND intent.source_folder_path IS NEW.folder_provider_path
                AND intent.source_uid IS NEW.provider_message_id
                AND intent.source_uid_validity IS NEW.uid_validity)
            OR (intent.pending_operation_id IS NEW.pending_operation_id
                AND (OLD.pending_operation_id IS NOT NEW.pending_operation_id
                    OR OLD.account_id IS NOT intent.account_id OR OLD.message_id IS NOT intent.message_id)))
          OR EXISTS(SELECT 1 FROM provider_message_locations victim JOIN imap_destination_scan_intents intent
              ON intent.account_id=victim.account_id AND intent.message_id=victim.message_id
              WHERE victim.rowid IS NEW.rowid OR (victim.account_id IS NEW.account_id AND victim.message_id IS NEW.message_id))
        BEGIN SELECT RAISE(ABORT,'A separated IMAP source cannot be rebound.'); END;

        CREATE TRIGGER imap_separated_alias_insert BEFORE INSERT ON provider_message_aliases
        WHEN EXISTS(SELECT 1 FROM imap_destination_scan_intents intent WHERE
            (intent.account_id IS NEW.account_id AND intent.message_id IS NEW.message_id)
            OR (intent.account_id IS NEW.account_id AND intent.source_folder_path IS NEW.folder_provider_path
                AND intent.source_uid IS NEW.provider_message_id
                AND COALESCE(intent.source_uid_validity,0) IS NEW.uid_validity))
          OR EXISTS(SELECT 1 FROM provider_message_aliases victim JOIN imap_destination_scan_intents intent
              ON intent.account_id=victim.account_id AND intent.message_id=victim.message_id
              WHERE victim.rowid IS NEW.rowid OR (victim.account_id IS NEW.account_id
                  AND victim.folder_provider_path IS NEW.folder_provider_path
                  AND victim.provider_message_id IS NEW.provider_message_id
                  AND victim.uid_validity IS NEW.uid_validity))
        BEGIN SELECT RAISE(ABORT,'A separated IMAP source alias cannot be rebound.'); END;
        CREATE TRIGGER imap_separated_alias_update BEFORE UPDATE ON provider_message_aliases
        WHEN EXISTS(SELECT 1 FROM imap_destination_scan_intents intent WHERE
            (intent.account_id IS OLD.account_id AND intent.message_id IS OLD.message_id)
            OR (intent.account_id IS NEW.account_id AND intent.message_id IS NEW.message_id)
            OR (intent.account_id IS NEW.account_id AND intent.source_folder_path IS NEW.folder_provider_path
                AND intent.source_uid IS NEW.provider_message_id
                AND COALESCE(intent.source_uid_validity,0) IS NEW.uid_validity))
          OR EXISTS(SELECT 1 FROM provider_message_aliases victim JOIN imap_destination_scan_intents intent
              ON intent.account_id=victim.account_id AND intent.message_id=victim.message_id
              WHERE victim.rowid IS NEW.rowid OR (victim.account_id IS NEW.account_id
                  AND victim.folder_provider_path IS NEW.folder_provider_path
                  AND victim.provider_message_id IS NEW.provider_message_id
                  AND victim.uid_validity IS NEW.uid_validity))
        BEGIN SELECT RAISE(ABORT,'A separated IMAP source alias cannot be rebound.'); END;

        CREATE TRIGGER imap_separated_queue_insert BEFORE INSERT ON operation_queue
        WHEN EXISTS(SELECT 1 FROM imap_destination_scan_intents intent WHERE
            (intent.account_id IS NEW.account_id AND intent.message_id IS NEW.message_id)
            OR intent.pending_operation_id IS NEW.id)
          OR EXISTS(SELECT 1 FROM operation_queue victim JOIN imap_destination_scan_intents intent
              ON intent.account_id=victim.account_id AND intent.message_id=victim.message_id
              WHERE victim.id IS NEW.id OR victim.rowid IS NEW.rowid)
        BEGIN SELECT RAISE(ABORT,'No operation may replay a separated IMAP source.'); END;
        CREATE TRIGGER imap_separated_queue_update BEFORE UPDATE ON operation_queue
        WHEN (EXISTS(SELECT 1 FROM imap_destination_scan_intents intent WHERE
                (intent.account_id IS OLD.account_id AND intent.message_id IS OLD.message_id)
                OR (intent.account_id IS NEW.account_id AND intent.message_id IS NEW.message_id))
              AND (NEW.id IS NOT OLD.id OR NEW.account_id IS NOT OLD.account_id
                  OR NEW.message_id IS NOT OLD.message_id OR NEW.kind IS NOT OLD.kind
                  OR NEW.payload IS NOT OLD.payload OR NEW.status NOT IN ('conflict','cancelled')
                  OR NEW.available_at_utc IS NOT NULL OR NEW.lease_owner IS NOT NULL
                  OR NEW.lease_expires_at_utc IS NOT NULL))
          OR EXISTS(SELECT 1 FROM imap_destination_scan_intents intent WHERE
              intent.pending_operation_id IS NEW.id AND
              (OLD.id IS NOT NEW.id OR OLD.account_id IS NOT intent.account_id
                  OR OLD.message_id IS NOT intent.message_id))
          OR EXISTS(SELECT 1 FROM operation_queue victim JOIN imap_destination_scan_intents intent
              ON intent.account_id=victim.account_id AND intent.message_id=victim.message_id
              WHERE (victim.id IS NEW.id OR victim.rowid IS NEW.rowid) AND victim.id IS NOT OLD.id)
        BEGIN SELECT RAISE(ABORT,'No operation may replay a separated IMAP source.'); END;
        """;
}
