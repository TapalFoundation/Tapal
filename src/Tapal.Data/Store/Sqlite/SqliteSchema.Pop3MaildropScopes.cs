namespace Tapal.Data.Store.Sqlite;

public static partial class SqliteSchema
{
    public const string Pop3MaildropScopesMigrationId = "0039_pop3_maildrop_scopes";

    // Retained account incarnation and explicit source-generation prerequisites only.
    // No endpoint is inferred, no UIDL/message/ticket is created, and no POP path is enabled.
    public const string Pop3MaildropScopesMigrationSql = """
        CREATE TABLE pop3_account_scope_anchors (
            account_id TEXT PRIMARY KEY NOT NULL CHECK(typeof(account_id) = 'text' AND length(account_id) BETWEEN 1 AND 4096 AND length(CAST(account_id AS BLOB)) <= 16384),
            lifecycle_version INTEGER NOT NULL CHECK(typeof(lifecycle_version) = 'integer' AND lifecycle_version >= 1),
            is_live INTEGER NOT NULL CHECK(typeof(is_live) = 'integer' AND is_live IN (0, 1)),
            latest_scope_token TEXT NULL CHECK(latest_scope_token IS NULL OR (typeof(latest_scope_token) = 'text' AND length(latest_scope_token) = 32 AND latest_scope_token NOT GLOB '*[^0-9a-f]*'))
        );
        CREATE TABLE pop3_maildrop_scopes (
            scope_token TEXT PRIMARY KEY NOT NULL CHECK(typeof(scope_token) = 'text' AND length(scope_token) = 32 AND scope_token NOT GLOB '*[^0-9a-f]*'),
            account_id TEXT NOT NULL CHECK(typeof(account_id) = 'text' AND length(account_id) BETWEEN 1 AND 4096 AND length(CAST(account_id AS BLOB)) <= 16384),
            account_lifecycle_version INTEGER NOT NULL CHECK(typeof(account_lifecycle_version) = 'integer' AND account_lifecycle_version >= 1),
            predecessor_scope_token TEXT NULL CHECK(predecessor_scope_token IS NULL OR (typeof(predecessor_scope_token) = 'text' AND length(predecessor_scope_token) = 32 AND predecessor_scope_token NOT GLOB '*[^0-9a-f]*')),
            host TEXT NOT NULL CHECK(typeof(host) = 'text' AND length(host) BETWEEN 1 AND 4096 AND length(CAST(host AS BLOB)) <= 16384),
            port INTEGER NOT NULL CHECK(typeof(port) = 'integer' AND port BETWEEN 1 AND 65535),
            security INTEGER NOT NULL CHECK(typeof(security) = 'integer' AND security BETWEEN 0 AND 3),
            auth_kind INTEGER NOT NULL CHECK(typeof(auth_kind) = 'integer' AND auth_kind BETWEEN 0 AND 2),
            principal TEXT NOT NULL CHECK(typeof(principal) = 'text' AND length(principal) BETWEEN 1 AND 4096 AND length(CAST(principal AS BLOB)) <= 16384),
            enrolled_at_utc TEXT NOT NULL CHECK(typeof(enrolled_at_utc) = 'text' AND length(enrolled_at_utc) BETWEEN 1 AND 64),
            state TEXT NOT NULL CHECK(typeof(state) = 'text' AND state IN ('Active', 'Retired')),
            retired_at_utc TEXT NULL CHECK(retired_at_utc IS NULL OR (typeof(retired_at_utc) = 'text' AND length(retired_at_utc) BETWEEN 1 AND 64)),
            retirement_reason TEXT NULL CHECK(retirement_reason IS NULL OR (typeof(retirement_reason) = 'text' AND retirement_reason IN ('Explicit', 'AccountLifecycle'))),
            CHECK((state = 'Active' AND retired_at_utc IS NULL AND retirement_reason IS NULL)
                OR (state = 'Retired' AND retired_at_utc IS NOT NULL AND retirement_reason IS NOT NULL))
        );
        CREATE UNIQUE INDEX ix_pop3_scope_active_account ON pop3_maildrop_scopes(account_id) WHERE state = 'Active';
        CREATE INDEX ix_pop3_scope_account_token ON pop3_maildrop_scopes(account_id, scope_token);

        -- Bootstrap once; API calls may not repair missing lifecycle anchors.
        INSERT INTO pop3_account_scope_anchors(account_id, lifecycle_version, is_live, latest_scope_token)
        SELECT id, 1, 1, NULL FROM accounts;

        CREATE TRIGGER pop3_anchor_insert_admission BEFORE INSERT ON pop3_account_scope_anchors
        WHEN EXISTS(SELECT 1 FROM pop3_account_scope_anchors WHERE account_id = NEW.account_id)
            OR NEW.lifecycle_version IS NOT 1 OR NEW.is_live IS NOT 1 OR NEW.latest_scope_token IS NOT NULL
            OR NOT EXISTS(SELECT 1 FROM accounts WHERE id = NEW.account_id)
        BEGIN
            SELECT RAISE(ABORT, 'A POP account lifecycle anchor cannot be replaced or fabricated.');
        END;
        CREATE TRIGGER pop3_anchor_no_delete BEFORE DELETE ON pop3_account_scope_anchors
        BEGIN
            SELECT RAISE(ABORT, 'POP account lifecycle history is retained.');
        END;
        CREATE TRIGGER pop3_anchor_update_guard BEFORE UPDATE ON pop3_account_scope_anchors
        WHEN NEW.account_id IS NOT OLD.account_id OR NOT (
            (NEW.lifecycle_version IS OLD.lifecycle_version AND NEW.is_live IS OLD.is_live AND (
                NEW.latest_scope_token IS OLD.latest_scope_token
                OR (OLD.is_live = 1 AND NEW.latest_scope_token IS NOT NULL
                    AND EXISTS(SELECT 1 FROM pop3_maildrop_scopes s WHERE s.scope_token IS NEW.latest_scope_token
                        AND s.account_id IS OLD.account_id AND s.account_lifecycle_version IS OLD.lifecycle_version
                        AND s.predecessor_scope_token IS OLD.latest_scope_token AND s.state = 'Active'))))
            OR (OLD.lifecycle_version < 9223372036854775807 AND NEW.lifecycle_version = OLD.lifecycle_version + 1
                AND NEW.latest_scope_token IS OLD.latest_scope_token
                AND NOT EXISTS(SELECT 1 FROM pop3_maildrop_scopes WHERE account_id = OLD.account_id AND state = 'Active')))
        BEGIN
            SELECT RAISE(ABORT, 'POP account lifecycle or scope head cannot be reset or rebound.');
        END;

        CREATE TRIGGER pop3_scope_insert_collision BEFORE INSERT ON pop3_maildrop_scopes
        WHEN EXISTS(SELECT 1 FROM pop3_maildrop_scopes WHERE scope_token = NEW.scope_token)
            OR EXISTS(SELECT 1 FROM pop3_maildrop_scopes WHERE account_id = NEW.account_id AND state = 'Active')
        BEGIN
            SELECT RAISE(ABORT, 'A POP source generation cannot replace retained history.');
        END;
        CREATE TRIGGER pop3_scope_insert_admission BEFORE INSERT ON pop3_maildrop_scopes
        WHEN NEW.state IS NOT 'Active' OR NEW.retired_at_utc IS NOT NULL OR NEW.retirement_reason IS NOT NULL
            OR NOT EXISTS(SELECT 1 FROM pop3_account_scope_anchors a JOIN accounts live ON live.id = a.account_id
                WHERE a.account_id IS NEW.account_id AND a.is_live = 1
                    AND a.lifecycle_version IS NEW.account_lifecycle_version
                    AND typeof(live.is_enabled) = 'integer' AND live.is_enabled = 1 AND live.provider_kind = 'Pop3'
                    AND a.latest_scope_token IS NEW.predecessor_scope_token
                    AND ((NEW.predecessor_scope_token IS NULL AND NOT EXISTS(
                        SELECT 1 FROM pop3_maildrop_scopes WHERE account_id = NEW.account_id))
                        OR EXISTS(SELECT 1 FROM pop3_maildrop_scopes prior WHERE prior.scope_token IS NEW.predecessor_scope_token
                            AND prior.account_id IS NEW.account_id AND prior.state = 'Retired')))
        BEGIN
            SELECT RAISE(ABORT, 'POP enrollment requires the live exact lifecycle and retired scope head.');
        END;
        CREATE TRIGGER pop3_scope_advance_head AFTER INSERT ON pop3_maildrop_scopes
        BEGIN
            UPDATE pop3_account_scope_anchors SET latest_scope_token = NEW.scope_token
            WHERE account_id = NEW.account_id AND lifecycle_version = NEW.account_lifecycle_version
                AND is_live = 1 AND latest_scope_token IS NEW.predecessor_scope_token;
            SELECT CASE WHEN changes() != 1 THEN RAISE(ABORT, 'POP enrollment did not advance its exact scope head.') END;
        END;
        CREATE TRIGGER pop3_scope_no_delete BEFORE DELETE ON pop3_maildrop_scopes
        BEGIN
            SELECT RAISE(ABORT, 'POP source generation history is retained.');
        END;
        CREATE TRIGGER pop3_scope_update_guard BEFORE UPDATE ON pop3_maildrop_scopes
        WHEN NEW.scope_token IS NOT OLD.scope_token OR NEW.account_id IS NOT OLD.account_id
            OR NEW.account_lifecycle_version IS NOT OLD.account_lifecycle_version
            OR NEW.predecessor_scope_token IS NOT OLD.predecessor_scope_token OR NEW.host IS NOT OLD.host
            OR NEW.port IS NOT OLD.port OR NEW.security IS NOT OLD.security OR NEW.auth_kind IS NOT OLD.auth_kind
            OR NEW.principal IS NOT OLD.principal OR NEW.enrolled_at_utc IS NOT OLD.enrolled_at_utc
            OR NOT ((NEW.state IS OLD.state AND NEW.retired_at_utc IS OLD.retired_at_utc AND NEW.retirement_reason IS OLD.retirement_reason)
                OR (OLD.state = 'Active' AND NEW.state = 'Retired' AND NEW.retired_at_utc IS NOT NULL AND NEW.retirement_reason IS NOT NULL))
        BEGIN
            SELECT RAISE(ABORT, 'A POP source generation is immutable and can only retire once.');
        END;

        CREATE TRIGGER pop3_scope_retirement_invalidates_fetch AFTER UPDATE OF state ON pop3_maildrop_scopes
        WHEN OLD.state = 'Active' AND NEW.state = 'Retired'
        BEGIN
            UPDATE provider_content_fetch_tickets SET is_current = 0
            WHERE account_id = NEW.account_id AND route = 'Pop3' AND is_current = 1;
        END;

        -- Each handler orders retirement before rotation itself; no trigger-order assumption.
        -- AFTER INSERT covers REPLACE even when recursive DELETE triggers are disabled.
        CREATE TRIGGER pop3_account_insert_existing_anchor BEFORE INSERT ON accounts
        WHEN EXISTS(SELECT 1 FROM accounts WHERE id = NEW.id)
            AND NOT EXISTS(SELECT 1 FROM pop3_account_scope_anchors WHERE account_id = NEW.id AND is_live = 1)
        BEGIN
            SELECT RAISE(ABORT, 'An existing account requires its retained POP lifecycle anchor.');
        END;
        CREATE TRIGGER pop3_account_insert_lifecycle AFTER INSERT ON accounts
        BEGIN
            UPDATE pop3_maildrop_scopes SET state = 'Retired', retired_at_utc = strftime('%Y-%m-%dT%H:%M:%fZ', 'now'), retirement_reason = 'AccountLifecycle'
            WHERE account_id = NEW.id AND state = 'Active';
            UPDATE pop3_account_scope_anchors SET lifecycle_version = lifecycle_version + 1, is_live = 1
            WHERE account_id = NEW.id;
            INSERT INTO pop3_account_scope_anchors(account_id, lifecycle_version, is_live, latest_scope_token)
            SELECT NEW.id, 1, 1, NULL WHERE NOT EXISTS(SELECT 1 FROM pop3_account_scope_anchors WHERE account_id = NEW.id);
        END;
        CREATE TRIGGER pop3_account_delete_lifecycle BEFORE DELETE ON accounts
        BEGIN
            SELECT CASE WHEN NOT EXISTS(SELECT 1 FROM pop3_account_scope_anchors WHERE account_id = OLD.id AND is_live = 1)
                THEN RAISE(ABORT, 'A live account requires its retained POP lifecycle anchor.') END;
            UPDATE pop3_maildrop_scopes SET state = 'Retired', retired_at_utc = strftime('%Y-%m-%dT%H:%M:%fZ', 'now'), retirement_reason = 'AccountLifecycle'
            WHERE account_id = OLD.id AND state = 'Active';
            UPDATE pop3_account_scope_anchors SET lifecycle_version = lifecycle_version + 1, is_live = 0
            WHERE account_id = OLD.id;
        END;
        -- Invalidate a conflicting destination before UPDATE OR REPLACE erases it.
        -- UPDATE OR IGNORE may conservatively retire that destination before being ignored.
        CREATE TRIGGER pop3_account_id_replacement BEFORE UPDATE OF id ON accounts
        WHEN NEW.id IS NOT OLD.id AND EXISTS(SELECT 1 FROM accounts WHERE id = NEW.id)
        BEGIN
            SELECT CASE WHEN NOT EXISTS(SELECT 1 FROM pop3_account_scope_anchors WHERE account_id = NEW.id AND is_live = 1)
                THEN RAISE(ABORT, 'A replacement account requires its retained POP lifecycle anchor.') END;
            UPDATE pop3_maildrop_scopes SET state = 'Retired', retired_at_utc = strftime('%Y-%m-%dT%H:%M:%fZ', 'now'), retirement_reason = 'AccountLifecycle'
            WHERE account_id = NEW.id AND state = 'Active';
            UPDATE pop3_account_scope_anchors SET lifecycle_version = lifecycle_version + 1, is_live = 1
            WHERE account_id = NEW.id;
        END;
        CREATE TRIGGER pop3_account_update_lifecycle AFTER UPDATE OF id, provider_kind, is_enabled, primary_address ON accounts
        WHEN NEW.id IS NOT OLD.id OR NEW.provider_kind IS NOT OLD.provider_kind
            OR NEW.is_enabled IS NOT OLD.is_enabled OR NEW.primary_address IS NOT OLD.primary_address
        BEGIN
            SELECT CASE WHEN NOT EXISTS(SELECT 1 FROM pop3_account_scope_anchors WHERE account_id = OLD.id AND is_live = 1)
                THEN RAISE(ABORT, 'A live account requires its retained POP lifecycle anchor.') END;
            UPDATE pop3_maildrop_scopes SET state = 'Retired', retired_at_utc = strftime('%Y-%m-%dT%H:%M:%fZ', 'now'), retirement_reason = 'AccountLifecycle'
            WHERE account_id = OLD.id AND state = 'Active';
            UPDATE pop3_account_scope_anchors SET lifecycle_version = lifecycle_version + 1, is_live = CASE WHEN NEW.id IS OLD.id THEN 1 ELSE 0 END
            WHERE account_id = OLD.id;
            UPDATE pop3_maildrop_scopes SET state = 'Retired', retired_at_utc = strftime('%Y-%m-%dT%H:%M:%fZ', 'now'), retirement_reason = 'AccountLifecycle'
            WHERE account_id = NEW.id AND NEW.id IS NOT OLD.id AND state = 'Active';
            UPDATE pop3_account_scope_anchors SET lifecycle_version = lifecycle_version + 1, is_live = 1
            WHERE account_id = NEW.id AND NEW.id IS NOT OLD.id;
            INSERT INTO pop3_account_scope_anchors(account_id, lifecycle_version, is_live, latest_scope_token)
            SELECT NEW.id, 1, 1, NULL WHERE NOT EXISTS(SELECT 1 FROM pop3_account_scope_anchors WHERE account_id = NEW.id) AND NEW.id IS NOT OLD.id;
        END;
        """;
}
