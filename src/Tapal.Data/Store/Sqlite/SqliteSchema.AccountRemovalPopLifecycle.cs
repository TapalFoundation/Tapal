namespace Tapal.Data.Store.Sqlite;

public static partial class SqliteSchema
{
    // 0080 was reserved for a staged queue rebuild but is not installed. The
    // migration-history fence follows this declared list, not numeric order;
    // future installed migrations must append after this entry.
    public const string AccountRemovalPopLifecycleMigrationId = "0081_account_removal_pop_lifecycle";

    public const string AccountRemovalPopLifecycleMigrationSql = """
        CREATE TABLE account_removal_pop_preimages (
            account_id TEXT PRIMARY KEY NOT NULL,
            operation_id TEXT NOT NULL UNIQUE CHECK(typeof(operation_id)='text' AND length(operation_id)=32),
            local_generation TEXT NOT NULL CHECK(typeof(local_generation)='text' AND length(local_generation)=32),
            mode TEXT NOT NULL CHECK(mode IN ('DeleteLocalData','KeepLocalArchive')),
            provider_kind TEXT NOT NULL,
            primary_address TEXT NOT NULL,
            account_incarnation_id TEXT NULL,
            before_enabled INTEGER NOT NULL CHECK(typeof(before_enabled)='integer' AND before_enabled IN (0,1)),
            before_anchor_version INTEGER NOT NULL CHECK(typeof(before_anchor_version)='integer' AND before_anchor_version >= 1),
            before_anchor_live INTEGER NOT NULL CHECK(typeof(before_anchor_live)='integer' AND before_anchor_live=1),
            before_anchor_head TEXT NULL,
            recorded_at_utc TEXT NOT NULL CHECK(typeof(recorded_at_utc)='text' AND length(recorded_at_utc) BETWEEN 1 AND 64),
            FOREIGN KEY(account_id) REFERENCES account_removal_intents(account_id) ON DELETE RESTRICT
        ) WITHOUT ROWID;

        CREATE TABLE account_removal_pop_outcomes (
            account_id TEXT PRIMARY KEY NOT NULL,
            operation_id TEXT NOT NULL UNIQUE CHECK(typeof(operation_id)='text' AND length(operation_id)=32),
            local_generation TEXT NOT NULL CHECK(typeof(local_generation)='text' AND length(local_generation)=32),
            after_enabled INTEGER NOT NULL CHECK(typeof(after_enabled)='integer' AND after_enabled=0),
            after_anchor_version INTEGER NOT NULL CHECK(typeof(after_anchor_version)='integer' AND after_anchor_version >= 1),
            after_anchor_live INTEGER NOT NULL CHECK(typeof(after_anchor_live)='integer' AND after_anchor_live=1),
            after_anchor_head TEXT NULL,
            observed_at_utc TEXT NOT NULL CHECK(typeof(observed_at_utc)='text' AND length(observed_at_utc) BETWEEN 1 AND 64),
            FOREIGN KEY(account_id) REFERENCES account_removal_pop_preimages(account_id) ON DELETE RESTRICT
        ) WITHOUT ROWID;

        CREATE TRIGGER account_removal_pop_preimage_admit BEFORE INSERT ON account_removal_pop_preimages
        WHEN EXISTS(SELECT 1 FROM account_removal_pop_preimages WHERE account_id IS NEW.account_id
                OR operation_id IS NEW.operation_id)
          OR NOT EXISTS(SELECT 1 FROM account_removal_intents i
              JOIN accounts a ON a.id IS i.account_id
              JOIN account_removal_generations g ON g.account_id IS a.id
              JOIN pop3_account_scope_anchors anchor ON anchor.account_id IS a.id
              WHERE i.account_id IS NEW.account_id AND i.operation_id IS NEW.operation_id
                AND i.local_generation IS NEW.local_generation AND i.mode IS NEW.mode
                AND i.stage='Begun' AND i.is_sealed=0
                AND g.generation IS NEW.local_generation
                AND a.provider_kind IS NEW.provider_kind
                AND a.primary_address IS NEW.primary_address
                AND a.account_incarnation_id IS NEW.account_incarnation_id
                AND typeof(a.is_enabled)='integer' AND a.is_enabled IS NEW.before_enabled
                AND anchor.lifecycle_version IS NEW.before_anchor_version
                AND anchor.is_live IS NEW.before_anchor_live
                AND anchor.latest_scope_token IS NEW.before_anchor_head
                AND (NEW.before_enabled=0 OR NEW.before_anchor_version < 9223372036854775807)
                -- A terminal account DELETE needs one additional lifecycle step.
                AND (NEW.mode <> 'DeleteLocalData'
                    OR NEW.before_anchor_version < 9223372036854775807 - NEW.before_enabled)
                AND NOT EXISTS(SELECT 1 FROM pop3_maildrop_scopes active
                    WHERE active.state='Active' AND (active.account_id IS a.id
                        OR active.scope_token IS anchor.latest_scope_token))
                AND ((anchor.latest_scope_token IS NULL
                        AND NOT EXISTS(SELECT 1 FROM pop3_maildrop_scopes history WHERE history.account_id IS a.id))
                    OR EXISTS(SELECT 1 FROM pop3_maildrop_scopes head
                        WHERE head.scope_token IS anchor.latest_scope_token
                          AND head.account_id IS a.id AND head.state='Retired'
                          AND head.account_lifecycle_version <= anchor.lifecycle_version)))
        BEGIN SELECT RAISE(ABORT,'The account-removal POP preimage is unavailable or already retained.'); END;
        CREATE TRIGGER account_removal_pop_preimage_no_update BEFORE UPDATE ON account_removal_pop_preimages
        BEGIN SELECT RAISE(ABORT,'The account-removal POP preimage is immutable.'); END;
        CREATE TRIGGER account_removal_pop_preimage_no_delete BEFORE DELETE ON account_removal_pop_preimages
        BEGIN SELECT RAISE(ABORT,'The account-removal POP preimage must be retained.'); END;

        CREATE TRIGGER account_removal_pop_disable_guard BEFORE UPDATE OF is_enabled ON accounts
        WHEN NEW.is_enabled IS NOT OLD.is_enabled
          AND EXISTS(SELECT 1 FROM account_removal_intents i WHERE i.account_id IS OLD.id)
          AND NOT EXISTS(SELECT 1 FROM account_removal_pop_preimages p
              JOIN account_removal_intents i ON i.account_id IS p.account_id
              WHERE p.account_id IS OLD.id AND i.operation_id IS p.operation_id
                AND i.local_generation IS p.local_generation AND i.mode IS p.mode
                AND i.stage='Begun' AND i.is_sealed=0
                AND p.before_enabled IS OLD.is_enabled AND NEW.is_enabled IS 0
                AND NOT EXISTS(SELECT 1 FROM account_removal_pop_outcomes o WHERE o.account_id IS p.account_id))
        BEGIN SELECT RAISE(ABORT,'Account removal requires its POP lifecycle preimage before disable.'); END;

        CREATE TRIGGER account_removal_pop_outcome_admit BEFORE INSERT ON account_removal_pop_outcomes
        WHEN EXISTS(SELECT 1 FROM account_removal_pop_outcomes WHERE account_id IS NEW.account_id
                OR operation_id IS NEW.operation_id)
          OR NOT EXISTS(SELECT 1 FROM account_removal_pop_preimages p
              JOIN account_removal_intents i ON i.account_id IS p.account_id
              JOIN accounts a ON a.id IS p.account_id
              JOIN account_removal_generations g ON g.account_id IS a.id
              JOIN pop3_account_scope_anchors anchor ON anchor.account_id IS a.id
              WHERE p.account_id IS NEW.account_id AND p.operation_id IS NEW.operation_id
                AND p.local_generation IS NEW.local_generation
                AND i.operation_id IS p.operation_id AND i.local_generation IS p.local_generation
                AND i.mode IS p.mode AND i.stage='Begun' AND i.is_sealed=0
                AND g.generation IS p.local_generation
                AND a.provider_kind IS p.provider_kind
                AND a.primary_address IS p.primary_address
                AND a.account_incarnation_id IS p.account_incarnation_id
                AND typeof(a.is_enabled)='integer' AND a.is_enabled IS NEW.after_enabled
                AND anchor.lifecycle_version IS NEW.after_anchor_version
                AND anchor.is_live IS NEW.after_anchor_live
                AND anchor.latest_scope_token IS NEW.after_anchor_head
                AND NEW.after_anchor_version = p.before_anchor_version + p.before_enabled
                AND NEW.after_anchor_head IS p.before_anchor_head
                AND NOT EXISTS(SELECT 1 FROM pop3_maildrop_scopes active
                    WHERE active.state='Active' AND active.account_id IS a.id))
        BEGIN SELECT RAISE(ABORT,'The account-removal POP outcome does not match its exact transition.'); END;
        CREATE TRIGGER account_removal_pop_outcome_no_update BEFORE UPDATE ON account_removal_pop_outcomes
        BEGIN SELECT RAISE(ABORT,'The account-removal POP outcome is immutable.'); END;
        CREATE TRIGGER account_removal_pop_outcome_no_delete BEFORE DELETE ON account_removal_pop_outcomes
        BEGIN SELECT RAISE(ABORT,'The account-removal POP outcome must be retained.'); END;
        """;
}
