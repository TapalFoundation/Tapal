namespace Tapal.Data.Store.Sqlite;

public static partial class SqliteSchema
{
    public const string ThunderbirdRuleGenerationMigrationId = "0052_thunderbird_rule_generation";

    // Historical runs have no selected active pointer. Their older imported
    // rules cannot acquire one retroactively from a reused folder ID.
    public const string ThunderbirdRuleGenerationMigrationSql = """
        CREATE TABLE local_import_active_thunderbird_runs (
            account_id TEXT PRIMARY KEY NOT NULL REFERENCES accounts(id) ON DELETE CASCADE,
            run_fingerprint TEXT NOT NULL REFERENCES local_import_source_runs(run_fingerprint),
            -- 0=pending, 1=active, 2=invalidated; an invalidated run cannot reactivate.
            is_active INTEGER NOT NULL CHECK (is_active IN (0, 1, 2))
        );
        CREATE TRIGGER active_thunderbird_run_folder_inserted AFTER INSERT ON folders
        BEGIN
            UPDATE local_import_active_thunderbird_runs
            SET is_active = CASE WHEN is_active = 1 THEN 2 ELSE is_active END
            WHERE account_id = NEW.account_id;
        END;
        CREATE TRIGGER active_thunderbird_run_folder_deleted AFTER DELETE ON folders
        BEGIN
            DELETE FROM local_import_active_thunderbird_runs WHERE account_id = OLD.account_id;
        END;
        CREATE TRIGGER active_thunderbird_run_folder_reassigned AFTER UPDATE OF id, account_id ON folders
        BEGIN
            DELETE FROM local_import_active_thunderbird_runs WHERE account_id = OLD.account_id;
            DELETE FROM local_import_active_thunderbird_runs WHERE account_id = NEW.account_id;
        END;
        CREATE TRIGGER active_thunderbird_run_folder_metadata_changed
        AFTER UPDATE OF name, kind, provider_path ON folders
        WHEN OLD.name IS NOT NEW.name OR OLD.kind IS NOT NEW.kind OR OLD.provider_path IS NOT NEW.provider_path
        BEGIN
            UPDATE local_import_active_thunderbird_runs
            SET is_active = CASE WHEN is_active = 1 THEN 2 ELSE is_active END
            WHERE account_id = NEW.account_id;
        END;
        CREATE TRIGGER active_thunderbird_run_account_reclassified AFTER UPDATE OF id, provider_kind ON accounts
        WHEN OLD.id IS NOT NEW.id OR OLD.provider_kind IS NOT NEW.provider_kind
        BEGIN
            DELETE FROM local_import_active_thunderbird_runs WHERE account_id = OLD.id;
            DELETE FROM local_import_active_thunderbird_runs WHERE account_id = NEW.id;
        END;
        """;
}
