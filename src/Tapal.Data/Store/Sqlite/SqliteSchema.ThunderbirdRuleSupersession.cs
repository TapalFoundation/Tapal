namespace Tapal.Data.Store.Sqlite;

public static partial class SqliteSchema
{
    public const string ThunderbirdRuleSupersessionMigrationId = "0057_thunderbird_rule_supersession";

    // A nomination captures the old *active* generation before registration
    // replaces its mutable pointer with the new pending run. Confirmation is a
    // separate append-only fact written only after exact folder-set activation.
    // Neither table says that a replacement rule was published or authorizes
    // deleting a rule. Old/tokenless rows are never backfilled.
    public const string ThunderbirdRuleSupersessionMigrationSql = """
        CREATE TABLE local_import_thunderbird_predecessor_nominations (
            successor_run TEXT PRIMARY KEY NOT NULL REFERENCES local_import_source_runs(run_fingerprint)
                CHECK (typeof(successor_run)='text' AND length(successor_run)=24
                    AND length(CAST(successor_run AS BLOB))=24
                    AND successor_run NOT GLOB '*[^0-9a-f]*'),
            account_id TEXT NOT NULL CHECK (typeof(account_id)='text'
                AND length(account_id) BETWEEN 1 AND 512
                AND length(CAST(account_id AS BLOB))<=2048 AND instr(account_id,char(0))=0),
            predecessor_run TEXT NOT NULL REFERENCES local_import_source_runs(run_fingerprint)
                CHECK (typeof(predecessor_run)='text' AND length(predecessor_run)=24
                    AND length(CAST(predecessor_run AS BLOB))=24
                    AND predecessor_run NOT GLOB '*[^0-9a-f]*'),
            CHECK (successor_run <> predecessor_run),
            UNIQUE (successor_run, account_id, predecessor_run),
            UNIQUE (account_id, predecessor_run)
        ) WITHOUT ROWID;
        CREATE TABLE local_import_thunderbird_activated_supersessions (
            successor_run TEXT PRIMARY KEY NOT NULL,
            account_id TEXT NOT NULL,
            predecessor_run TEXT NOT NULL,
            CHECK (successor_run <> predecessor_run),
            FOREIGN KEY (successor_run, account_id, predecessor_run)
                REFERENCES local_import_thunderbird_predecessor_nominations
                    (successor_run, account_id, predecessor_run)
        ) WITHOUT ROWID;

        CREATE TRIGGER thunderbird_predecessor_nomination_admit
        BEFORE INSERT ON local_import_thunderbird_predecessor_nominations
        WHEN NOT EXISTS (
            SELECT 1 FROM local_import_active_thunderbird_runs AS active
            JOIN local_import_source_runs AS old
                ON old.run_fingerprint = active.run_fingerprint
            JOIN local_import_source_runs AS next
                ON next.run_fingerprint = NEW.successor_run
            JOIN accounts AS account ON account.id = NEW.account_id
            WHERE active.account_id IS NEW.account_id AND active.is_active = 1
              AND active.run_fingerprint IS NEW.predecessor_run
              AND old.kind = 2 AND old.target_account_id IS NEW.account_id
              AND next.kind = 2 AND next.target_account_id IS NEW.account_id
              AND account.provider_kind = 'ThunderbirdImport'
        )
        BEGIN SELECT RAISE(ABORT, 'Thunderbird predecessor is not an exact active same-account run.'); END;
        CREATE TRIGGER thunderbird_predecessor_nomination_no_replace
        BEFORE INSERT ON local_import_thunderbird_predecessor_nominations
        WHEN EXISTS (
            SELECT 1 FROM local_import_thunderbird_predecessor_nominations AS prior
            WHERE prior.successor_run IS NEW.successor_run
               OR (prior.account_id IS NEW.account_id
                   AND prior.predecessor_run IS NEW.predecessor_run)
        )
        BEGIN SELECT RAISE(ABORT, 'Thunderbird predecessor nomination cannot be replaced.'); END;
        CREATE TRIGGER thunderbird_predecessor_nomination_no_update
        BEFORE UPDATE ON local_import_thunderbird_predecessor_nominations
        BEGIN SELECT RAISE(ABORT, 'Thunderbird predecessor nomination is immutable.'); END;
        CREATE TRIGGER thunderbird_predecessor_nomination_no_delete
        BEFORE DELETE ON local_import_thunderbird_predecessor_nominations
        BEGIN SELECT RAISE(ABORT, 'Thunderbird predecessor nomination is immutable.'); END;

        CREATE TRIGGER thunderbird_activated_supersession_admit
        BEFORE INSERT ON local_import_thunderbird_activated_supersessions
        WHEN NOT EXISTS (
            SELECT 1 FROM local_import_thunderbird_predecessor_nominations AS nomination
            JOIN local_import_active_thunderbird_runs AS active
                ON active.account_id = nomination.account_id
            JOIN local_import_source_runs AS next
                ON next.run_fingerprint = nomination.successor_run
            JOIN local_import_source_runs AS old
                ON old.run_fingerprint = nomination.predecessor_run
            JOIN accounts AS account ON account.id = nomination.account_id
            WHERE nomination.successor_run IS NEW.successor_run
              AND nomination.account_id IS NEW.account_id
              AND nomination.predecessor_run IS NEW.predecessor_run
              AND active.run_fingerprint IS nomination.successor_run
              AND active.is_active = 1
              AND next.kind = 2 AND next.target_account_id IS nomination.account_id
              AND old.kind = 2 AND old.target_account_id IS nomination.account_id
              AND account.provider_kind = 'ThunderbirdImport'
        )
        BEGIN SELECT RAISE(ABORT, 'Thunderbird successor is not the exact active same-account run.'); END;
        CREATE TRIGGER thunderbird_activated_supersession_no_replace
        BEFORE INSERT ON local_import_thunderbird_activated_supersessions
        WHEN EXISTS (
            SELECT 1 FROM local_import_thunderbird_activated_supersessions
            WHERE successor_run IS NEW.successor_run
        )
        BEGIN SELECT RAISE(ABORT, 'Thunderbird activation witness cannot be replaced.'); END;
        CREATE TRIGGER thunderbird_activated_supersession_no_update
        BEFORE UPDATE ON local_import_thunderbird_activated_supersessions
        BEGIN SELECT RAISE(ABORT, 'Thunderbird activation witness is immutable.'); END;
        CREATE TRIGGER thunderbird_activated_supersession_no_delete
        BEFORE DELETE ON local_import_thunderbird_activated_supersessions
        BEGIN SELECT RAISE(ABORT, 'Thunderbird activation witness is immutable.'); END;
        """;
}
