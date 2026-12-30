namespace Tapal.Data.Store.Sqlite;

public static partial class SqliteSchema
{
    public const string ThunderbirdRuleCustodyMigrationId = "0055_thunderbird_rule_custody";

    // Old receipts remain tokenless. No migration grants historical rule custody.
    public const string ThunderbirdRuleCustodyMigrationSql = """
        ALTER TABLE local_import_owned_items ADD COLUMN rule_creation_token TEXT NULL;
        ALTER TABLE local_import_owned_items ADD COLUMN rule_account_id TEXT NULL;
        CREATE UNIQUE INDEX ix_local_import_rule_creation_token
            ON local_import_owned_items(rule_creation_token)
            WHERE rule_creation_token IS NOT NULL;
        CREATE TRIGGER local_import_rule_creation_insert BEFORE INSERT ON local_import_owned_items
        WHEN NEW.rule_creation_token IS NOT NULL OR NEW.rule_account_id IS NOT NULL
        BEGIN
            SELECT CASE WHEN NEW.item_kind != 'Rule'
                OR NEW.rule_creation_token IS NULL OR NEW.rule_account_id IS NULL
                OR NEW.local_id NOT GLOB 'thunderbird-rule-*'
                OR NEW.state != 'Planned'
                OR NOT EXISTS (
                    SELECT 1 FROM local_import_source_runs AS source
                    WHERE source.run_fingerprint = NEW.run_fingerprint
                      AND source.kind = 2
                      AND source.target_account_id = NEW.rule_account_id)
                THEN RAISE(ABORT, 'Invalid Thunderbird rule creation receipt.') END;
        END;
        -- A conflicting INSERT OR REPLACE may delete a prior row without invoking
        -- its DELETE trigger. Guard both the primary key and token index before it.
        CREATE TRIGGER local_import_rule_creation_no_replace BEFORE INSERT ON local_import_owned_items
        WHEN EXISTS (
            SELECT 1 FROM local_import_owned_items AS prior
            WHERE ((prior.run_fingerprint IS NEW.run_fingerprint
                    AND prior.item_kind IS NEW.item_kind
                    AND prior.local_id IS NEW.local_id)
                   AND (prior.rule_creation_token IS NOT NULL
                        OR NEW.rule_creation_token IS NOT NULL))
               OR (NEW.rule_creation_token IS NOT NULL
                   AND prior.rule_creation_token IS NEW.rule_creation_token))
        BEGIN
            SELECT RAISE(ABORT, 'A Thunderbird rule creation receipt cannot be replaced.');
        END;
        CREATE TRIGGER local_import_rule_creation_immutable BEFORE UPDATE ON local_import_owned_items
        WHEN NEW.rule_creation_token IS NOT OLD.rule_creation_token
          OR NEW.rule_account_id IS NOT OLD.rule_account_id
        BEGIN
            SELECT RAISE(ABORT, 'A Thunderbird rule creation receipt cannot be rebound.');
        END;
        """;
}
