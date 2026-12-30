namespace Tapal.Data.Store.Sqlite;

public static partial class SqliteSchema
{
    public const string ContactImportCustodyMigrationId = "0062_contact_import_custody";

    public const string ContactImportCustodyMigrationSql = """
        ALTER TABLE local_import_owned_items ADD COLUMN contact_creation_token TEXT NULL;

        CREATE TABLE local_import_contact_creations (
            contact_id TEXT PRIMARY KEY NOT NULL REFERENCES contacts(id) ON DELETE CASCADE,
            creation_token TEXT NOT NULL UNIQUE,
            run_fingerprint TEXT NOT NULL,
            content_fingerprint TEXT NOT NULL,
            is_pristine INTEGER NOT NULL DEFAULT 1 CHECK (is_pristine IN (0, 1))
        );

        CREATE TRIGGER local_import_contact_creation_dirty
        AFTER UPDATE ON contacts
        BEGIN
            UPDATE local_import_contact_creations SET is_pristine = 0
            WHERE contact_id = NEW.id;
        END;

        CREATE TRIGGER local_import_contact_creation_delete
        AFTER DELETE ON contacts
        BEGIN
            DELETE FROM local_import_contact_creations WHERE contact_id = OLD.id;
        END;
        """;
}
