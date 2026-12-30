namespace Tapal.Data.Store.Sqlite;

public static partial class SqliteSchema
{
    // This is only a lossless SQL pointer preimage. It is not a canonical
    // cache-path disposition, a no-rebind fence, or permission to delete bytes.
    public const string AccountRemovalPhotoPointerPreimageMigrationId =
        "0082_account_removal_photo_pointer_preimage";

    public const string AccountRemovalPhotoPointerPreimageMigrationSql = """
        CREATE TABLE account_removal_photo_pointer_preimages (
            account_id TEXT PRIMARY KEY NOT NULL,
            operation_id TEXT NOT NULL UNIQUE CHECK(typeof(operation_id)='text' AND length(operation_id)=32),
            local_generation TEXT NOT NULL CHECK(typeof(local_generation)='text' AND length(local_generation)=32),
            mode TEXT NOT NULL CHECK(mode IN ('DeleteLocalData','KeepLocalArchive')),
            account_incarnation_id TEXT NULL,
            contact_count INTEGER NOT NULL CHECK(typeof(contact_count)='integer' AND contact_count BETWEEN 0 AND 1000000),
            pointer_count INTEGER NOT NULL CHECK(typeof(pointer_count)='integer' AND pointer_count>=0 AND pointer_count<=contact_count),
            pointer_bytes INTEGER NOT NULL CHECK(typeof(pointer_bytes)='integer' AND pointer_bytes BETWEEN 0 AND 67108864),
            recorded_at_utc TEXT NOT NULL CHECK(typeof(recorded_at_utc)='text' AND length(recorded_at_utc) BETWEEN 1 AND 64),
            FOREIGN KEY(account_id) REFERENCES account_removal_intents(account_id) ON DELETE RESTRICT
        ) WITHOUT ROWID;

        CREATE TABLE account_removal_photo_pointer_entries (
            account_id TEXT NOT NULL,
            contact_id TEXT NOT NULL CHECK(typeof(contact_id)='text'
                AND length(CAST(contact_id AS BLOB)) BETWEEN 1 AND 512),
            raw_photo_uri TEXT NOT NULL COLLATE BINARY
                CHECK(typeof(raw_photo_uri)='text' AND length(CAST(raw_photo_uri AS BLOB))<=4096
                    AND instr(raw_photo_uri,char(0))=0),
            PRIMARY KEY(account_id,contact_id),
            FOREIGN KEY(account_id) REFERENCES account_removal_photo_pointer_preimages(account_id) ON DELETE RESTRICT
        ) WITHOUT ROWID;

        CREATE TRIGGER account_removal_photo_pointer_preimage_admit
        BEFORE INSERT ON account_removal_photo_pointer_preimages
        WHEN NOT EXISTS(SELECT 1 FROM account_removal_intents i
            JOIN accounts a ON a.id IS i.account_id
            JOIN account_removal_generations g ON g.account_id IS a.id
            JOIN account_removal_pop_preimages pop ON pop.account_id IS i.account_id
            WHERE i.account_id IS NEW.account_id AND i.operation_id IS NEW.operation_id
              AND i.local_generation IS NEW.local_generation AND i.mode IS NEW.mode
              AND i.stage='MutationAdmitted' AND i.is_sealed=0
              AND i.personal_info_deleted_at_utc IS NULL
              AND g.generation IS NEW.local_generation
              AND a.account_incarnation_id IS NEW.account_incarnation_id
              AND pop.operation_id IS NEW.operation_id
              AND pop.local_generation IS NEW.local_generation
              AND pop.mode IS NEW.mode
              AND pop.account_incarnation_id IS NEW.account_incarnation_id
              AND NEW.contact_count IS (SELECT COUNT(*) FROM contacts c
                  WHERE c.source_account_id IS NEW.account_id)
              AND NEW.pointer_count IS (SELECT COUNT(*) FROM contacts c
                  WHERE c.source_account_id IS NEW.account_id AND c.photo_uri IS NOT NULL)
              AND NEW.pointer_bytes IS (SELECT COALESCE(SUM(length(CAST(c.photo_uri AS BLOB))),0)
                  FROM contacts c WHERE c.source_account_id IS NEW.account_id AND c.photo_uri IS NOT NULL)
              AND NOT EXISTS(SELECT 1 FROM contacts c
                  WHERE c.source_account_id IS NEW.account_id
                    AND (typeof(c.id)<>'text'
                      OR length(CAST(c.id AS BLOB)) NOT BETWEEN 1 AND 512))
              AND NOT EXISTS(SELECT 1 FROM contacts c
                  WHERE c.source_account_id IS NEW.account_id AND c.photo_uri IS NOT NULL
                    AND (typeof(c.photo_uri)<>'text'
                      OR length(CAST(c.photo_uri AS BLOB))>4096
                      OR instr(c.photo_uri,char(0))<>0)))
        BEGIN SELECT RAISE(ABORT,'The account-removal photo pointer preimage is unavailable.'); END;

        CREATE TRIGGER account_removal_photo_pointer_preimage_no_update
        BEFORE UPDATE ON account_removal_photo_pointer_preimages
        BEGIN SELECT RAISE(ABORT,'The account-removal photo pointer preimage is immutable.'); END;
        CREATE TRIGGER account_removal_photo_pointer_preimage_no_delete
        BEFORE DELETE ON account_removal_photo_pointer_preimages
        BEGIN SELECT RAISE(ABORT,'The account-removal photo pointer preimage must be retained.'); END;

        CREATE TRIGGER account_removal_photo_pointer_entry_admit
        BEFORE INSERT ON account_removal_photo_pointer_entries
        WHEN NOT EXISTS(SELECT 1 FROM account_removal_photo_pointer_preimages p
            JOIN account_removal_intents i ON i.account_id IS p.account_id
            JOIN contacts c ON c.id IS NEW.contact_id
            WHERE p.account_id IS NEW.account_id
              AND i.operation_id IS p.operation_id
              AND i.local_generation IS p.local_generation
              AND i.mode IS p.mode AND i.stage='MutationAdmitted'
              AND i.is_sealed=0 AND i.personal_info_deleted_at_utc IS NULL
              AND c.source_account_id IS p.account_id
              AND typeof(c.photo_uri)='text'
              AND c.photo_uri IS NEW.raw_photo_uri COLLATE BINARY)
        BEGIN SELECT RAISE(ABORT,'The account-removal photo pointer does not match its source contact.'); END;

        CREATE TRIGGER account_removal_photo_pointer_entry_no_update
        BEFORE UPDATE ON account_removal_photo_pointer_entries
        BEGIN SELECT RAISE(ABORT,'The account-removal photo pointer is immutable.'); END;
        CREATE TRIGGER account_removal_photo_pointer_entry_no_delete
        BEFORE DELETE ON account_removal_photo_pointer_entries
        BEGIN SELECT RAISE(ABORT,'The account-removal photo pointer must be retained.'); END;

        -- A selected contact cannot lose a pointer before the same transaction
        -- has retained its raw URI. This does not block a later alias/rebind.
        CREATE TRIGGER account_removal_photo_pointer_contact_delete_guard
        BEFORE DELETE ON contacts
        WHEN EXISTS(SELECT 1 FROM account_removal_intents i
            WHERE i.account_id IS OLD.source_account_id
              AND i.stage='MutationAdmitted' AND i.personal_info_deleted_at_utc IS NULL)
          AND NOT EXISTS(SELECT 1 FROM account_removal_photo_pointer_preimages p
            JOIN account_removal_intents i ON i.account_id IS p.account_id
            WHERE p.account_id IS OLD.source_account_id
              AND p.operation_id IS i.operation_id
              AND p.local_generation IS i.local_generation AND p.mode IS i.mode
              AND (OLD.photo_uri IS NULL OR EXISTS(
                  SELECT 1 FROM account_removal_photo_pointer_entries e
                  WHERE e.account_id IS p.account_id AND e.contact_id IS OLD.id
                    AND e.raw_photo_uri IS OLD.photo_uri COLLATE BINARY)))
        BEGIN SELECT RAISE(ABORT,'The account-removal contact photo pointer has no preimage.'); END;

        CREATE TRIGGER account_removal_photo_pointer_receipt_guard
        BEFORE UPDATE OF personal_info_deleted_at_utc,deleted_contact_count,deleted_calendar_event_count
        ON account_removal_intents
        WHEN OLD.personal_info_deleted_at_utc IS NULL
          AND NEW.personal_info_deleted_at_utc IS NOT NULL
          AND NOT EXISTS(SELECT 1 FROM account_removal_photo_pointer_preimages p
              WHERE p.account_id IS NEW.account_id AND p.operation_id IS NEW.operation_id
                AND p.local_generation IS NEW.local_generation AND p.mode IS NEW.mode
                AND p.contact_count IS NEW.deleted_contact_count
                AND p.pointer_count IS (SELECT COUNT(*) FROM account_removal_photo_pointer_entries e
                    WHERE e.account_id IS p.account_id)
                AND p.pointer_bytes IS (SELECT COALESCE(SUM(length(CAST(e.raw_photo_uri AS BLOB))),0)
                    FROM account_removal_photo_pointer_entries e WHERE e.account_id IS p.account_id))
        BEGIN SELECT RAISE(ABORT,'Account personal-information cleanup lacks its photo pointer preimage.'); END;
        """;
}
