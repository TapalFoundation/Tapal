namespace Tapal.Data.Store.Sqlite;

public static partial class SqliteSchema
{
    public const string ProviderContentStopOrdinaryRetirementMigrationId =
        "0091_provider_content_stop_ordinary_retirement";

    // Dormant schema admission. Data must first prove one canonical UTC cutoff,
    // all three operation/ticket times, the strict terminal policy and exact
    // account incarnation in its immediate writer transaction. Inserting one
    // admission is the entire SQL retirement; it cannot be split into row deletes.
    public const string ProviderContentStopOrdinaryRetirementMigrationSql = """
        CREATE TABLE provider_content_stop_retired_operations (
            operation_id TEXT PRIMARY KEY NOT NULL CHECK(
                typeof(operation_id)='text' AND length(operation_id)=32 AND
                length(CAST(operation_id AS BLOB))=32 AND
                operation_id NOT GLOB '*[^0-9a-f]*' AND
                operation_id <> '00000000000000000000000000000000'),
            account_id TEXT NOT NULL CHECK(
                typeof(account_id)='text' AND length(account_id) BETWEEN 1 AND 4096 AND
                length(CAST(account_id AS BLOB))<=16384 AND instr(account_id,char(0))=0),
            account_incarnation_id TEXT NOT NULL CHECK(
                typeof(account_incarnation_id)='text' AND length(account_incarnation_id)=32 AND
                length(CAST(account_incarnation_id AS BLOB))=32 AND
                account_incarnation_id NOT GLOB '*[^0-9a-f]*' AND
                account_incarnation_id <> '00000000000000000000000000000000'),
            total_tickets INTEGER NOT NULL CHECK(typeof(total_tickets)='integer' AND total_tickets BETWEEN 1 AND 512),
            retired_at_utc TEXT NOT NULL CHECK(
                typeof(retired_at_utc)='text' AND length(retired_at_utc) BETWEEN 1 AND 64)
        ) WITHOUT ROWID;

        CREATE INDEX ix_provider_stop_retired_operations_account
            ON provider_content_stop_retired_operations(account_id,account_incarnation_id,operation_id);

        -- A raw token remains private encrypted database material. Its globally
        -- unique primary key preserves the old journal's global replay fence;
        -- the exact issuer tuple and operation owner survive receipt pruning.
        CREATE TABLE provider_content_stop_retired_tokens (
            fetch_token TEXT PRIMARY KEY NOT NULL CHECK(
                typeof(fetch_token)='text' AND length(fetch_token)=32 AND
                length(CAST(fetch_token AS BLOB))=32 AND
                fetch_token NOT GLOB '*[^0-9a-f]*'),
            operation_id TEXT NOT NULL,
            fetch_created_at_utc TEXT NOT NULL CHECK(
                typeof(fetch_created_at_utc)='text' AND length(fetch_created_at_utc) BETWEEN 1 AND 64),
            FOREIGN KEY(operation_id) REFERENCES provider_content_stop_retired_operations(operation_id)
                ON DELETE RESTRICT
        ) WITHOUT ROWID;

        CREATE INDEX ix_provider_stop_retired_tokens_operation
            ON provider_content_stop_retired_tokens(operation_id);

        CREATE TABLE provider_content_stop_ordinary_retirement_admissions (
            operation_id TEXT PRIMARY KEY NOT NULL CHECK(
                typeof(operation_id)='text' AND length(operation_id)=32 AND
                length(CAST(operation_id AS BLOB))=32 AND
                operation_id NOT GLOB '*[^0-9a-f]*' AND
                operation_id <> '00000000000000000000000000000000'),
            account_id TEXT NOT NULL CHECK(
                typeof(account_id)='text' AND length(account_id) BETWEEN 1 AND 4096 AND
                length(CAST(account_id AS BLOB))<=16384 AND instr(account_id,char(0))=0),
            account_incarnation_id TEXT NOT NULL CHECK(
                typeof(account_incarnation_id)='text' AND length(account_incarnation_id)=32 AND
                length(CAST(account_incarnation_id AS BLOB))=32 AND
                account_incarnation_id NOT GLOB '*[^0-9a-f]*' AND
                account_incarnation_id <> '00000000000000000000000000000000'),
            expected_ticket_count INTEGER NOT NULL CHECK(
                typeof(expected_ticket_count)='integer' AND expected_ticket_count BETWEEN 1 AND 512),
            expected_created_at_utc TEXT NOT NULL CHECK(
                typeof(expected_created_at_utc)='text' AND length(expected_created_at_utc) BETWEEN 1 AND 64),
            expected_ready_at_utc TEXT NOT NULL CHECK(
                typeof(expected_ready_at_utc)='text' AND length(expected_ready_at_utc) BETWEEN 1 AND 64),
            retired_at_utc TEXT NOT NULL CHECK(
                typeof(retired_at_utc)='text' AND length(retired_at_utc) BETWEEN 1 AND 64)
        ) WITHOUT ROWID;

        CREATE INDEX ix_provider_stop_ticket_token_all
            ON provider_content_stop_tickets(fetch_token);

        -- A direct SQL caller cannot reuse a retired operation ID or token,
        -- including through INSERT OR REPLACE with recursive triggers disabled.
        CREATE TRIGGER provider_stop_retired_operation_id_insert
        BEFORE INSERT ON provider_content_stop_operations
        WHEN EXISTS(SELECT 1 FROM provider_content_stop_retired_operations retired
            WHERE retired.operation_id IS NEW.operation_id)
        BEGIN SELECT RAISE(ABORT,'A retired provider Stop operation ID is reserved.'); END;

        CREATE TRIGGER provider_stop_retired_ticket_token_insert
        BEFORE INSERT ON provider_content_stop_tickets
        WHEN EXISTS(SELECT 1 FROM provider_content_stop_retired_tokens retired
            WHERE retired.fetch_token IS NEW.fetch_token)
        BEGIN SELECT RAISE(ABORT,'A retired provider Stop fetch token is reserved.'); END;

        CREATE TRIGGER provider_stop_retired_operation_insert
        BEFORE INSERT ON provider_content_stop_retired_operations
        WHEN EXISTS(SELECT 1 FROM provider_content_stop_retired_operations prior
                WHERE prior.operation_id IS NEW.operation_id)
          OR NOT EXISTS(SELECT 1 FROM provider_content_stop_ordinary_retirement_admissions admission
                JOIN provider_content_stop_operations stop ON stop.operation_id IS admission.operation_id
                WHERE admission.operation_id IS NEW.operation_id
                    AND admission.account_id IS NEW.account_id
                    AND admission.account_incarnation_id IS NEW.account_incarnation_id
                    AND admission.expected_ticket_count IS NEW.total_tickets
                    AND admission.retired_at_utc IS NEW.retired_at_utc
                    AND stop.account_id IS NEW.account_id
                    AND stop.account_incarnation_id IS NEW.account_incarnation_id)
        BEGIN SELECT RAISE(ABORT,'A retired provider Stop operation needs ordinary admission.'); END;

        CREATE TRIGGER provider_stop_retired_token_insert
        BEFORE INSERT ON provider_content_stop_retired_tokens
        WHEN EXISTS(SELECT 1 FROM provider_content_stop_retired_tokens prior
                WHERE prior.fetch_token IS NEW.fetch_token)
          OR NOT EXISTS(SELECT 1 FROM provider_content_stop_ordinary_retirement_admissions admission
                JOIN provider_content_stop_retired_operations retired
                    ON retired.operation_id IS admission.operation_id
                JOIN provider_content_stop_tickets ticket
                    ON ticket.operation_id IS admission.operation_id
                WHERE ticket.fetch_token IS NEW.fetch_token
                    AND ticket.fetch_created_at_utc IS NEW.fetch_created_at_utc
                    AND admission.operation_id IS NEW.operation_id
                    AND retired.account_id IS admission.account_id
                    AND retired.account_incarnation_id IS admission.account_incarnation_id)
        BEGIN SELECT RAISE(ABORT,'A retired provider Stop token needs its exact issuer.'); END;

        CREATE TRIGGER provider_stop_retired_operation_no_update
        BEFORE UPDATE ON provider_content_stop_retired_operations
        BEGIN SELECT RAISE(ABORT,'A retired provider Stop operation is immutable.'); END;
        CREATE TRIGGER provider_stop_retired_operation_no_delete
        BEFORE DELETE ON provider_content_stop_retired_operations
        BEGIN SELECT RAISE(ABORT,'A retired provider Stop operation is retained.'); END;
        CREATE TRIGGER provider_stop_retired_token_no_update
        BEFORE UPDATE ON provider_content_stop_retired_tokens
        BEGIN SELECT RAISE(ABORT,'A retired provider Stop token is immutable.'); END;
        CREATE TRIGGER provider_stop_retired_token_no_delete
        BEFORE DELETE ON provider_content_stop_retired_tokens
        BEGIN SELECT RAISE(ABORT,'A retired provider Stop token is retained.'); END;

        -- 0090's account-removal admission and four removal fences remain
        -- untouched. Ordinary age retirement never runs once any removal intent
        -- exists, even if the account-removal admission already matches.
        CREATE TRIGGER provider_stop_ordinary_retirement_admission_insert
        BEFORE INSERT ON provider_content_stop_ordinary_retirement_admissions
        WHEN EXISTS(SELECT 1 FROM provider_content_stop_ordinary_retirement_admissions prior
                WHERE prior.operation_id IS NEW.operation_id)
          OR EXISTS(SELECT 1 FROM provider_content_stop_retired_operations retired
                WHERE retired.operation_id IS NEW.operation_id)
          OR NOT EXISTS(SELECT 1 FROM provider_content_stop_operations stop
                JOIN accounts a ON a.id IS stop.account_id AND
                    a.account_incarnation_id IS stop.account_incarnation_id
                WHERE stop.operation_id IS NEW.operation_id AND stop.state='Ready'
                    AND stop.account_id IS NEW.account_id
                    AND stop.account_incarnation_id IS NEW.account_incarnation_id
                    AND stop.total_tickets IS NEW.expected_ticket_count
                    AND stop.created_at_utc IS NEW.expected_created_at_utc
                    AND stop.ready_at_utc IS NEW.expected_ready_at_utc
                    AND NOT EXISTS(SELECT 1 FROM account_removal_intents intent
                        WHERE intent.account_id IS stop.account_id)
                    AND (SELECT COUNT(*) FROM provider_content_stop_tickets ticket
                        WHERE ticket.operation_id IS stop.operation_id) IS stop.total_tickets
                    AND NOT EXISTS(SELECT 1 FROM provider_content_stop_tickets ticket
                        LEFT JOIN provider_content_fetch_tickets fetch
                            ON fetch.token IS ticket.fetch_token AND
                               fetch.created_at_utc IS ticket.fetch_created_at_utc AND
                               fetch.account_id IS stop.account_id AND
                               fetch.account_incarnation_id IS stop.account_incarnation_id
                        WHERE ticket.operation_id IS stop.operation_id AND
                            (ticket.state IS NOT 'Acknowledged' OR
                             ticket.acknowledged_at_utc IS NULL OR
                             (CASE WHEN
                                 (ticket.result_kind='AlreadyCommitted' AND
                                  ticket.publication_kind='Committed' AND
                                  ticket.ticket_cancellation_changed=0) OR
                                 (ticket.result_kind='PublicationCancelled' AND
                                  ticket.publication_kind='Held' AND
                                  ticket.publication_hold_code='Cancelled' AND
                                  ticket.fetch_kind='Cancelled') OR
                                 (ticket.result_kind='FetchCancelled' AND
                                  ticket.publication_kind='Unknown' AND
                                  ticket.fetch_kind='Cancelled' AND
                                  ticket.ticket_cancellation_changed=1)
                                THEN 1 ELSE 0 END) IS NOT 1 OR
                             fetch.token IS NULL OR
                             EXISTS(SELECT 1 FROM provider_content_stop_tickets other
                                WHERE other.fetch_token IS ticket.fetch_token AND
                                    other.operation_id IS NOT stop.operation_id))))
        BEGIN SELECT RAISE(ABORT,'Provider Stop ordinary retirement needs an exact terminal roster.'); END;

        -- Each check is inside the single outer INSERT statement. Any failed
        -- insert/delete/count aborts and rolls back its tombstone, every token
        -- reservation and every child/header deletion together.
        CREATE TRIGGER provider_stop_ordinary_retirement_consume
        AFTER INSERT ON provider_content_stop_ordinary_retirement_admissions
        BEGIN
            INSERT INTO provider_content_stop_retired_operations
                (operation_id,account_id,account_incarnation_id,total_tickets,retired_at_utc)
            VALUES(NEW.operation_id,NEW.account_id,NEW.account_incarnation_id,
                NEW.expected_ticket_count,NEW.retired_at_utc);
            SELECT CASE WHEN changes() IS NOT 1
                THEN RAISE(ABORT,'Provider Stop retirement tombstone count changed.') END;
            INSERT INTO provider_content_stop_retired_tokens
                (fetch_token,operation_id,fetch_created_at_utc)
            SELECT ticket.fetch_token,NEW.operation_id,ticket.fetch_created_at_utc
            FROM provider_content_stop_tickets ticket
            WHERE ticket.operation_id IS NEW.operation_id;
            SELECT CASE WHEN changes() IS NOT NEW.expected_ticket_count
                THEN RAISE(ABORT,'Provider Stop retirement token count changed.') END;
            DELETE FROM provider_content_stop_tickets WHERE operation_id IS NEW.operation_id;
            SELECT CASE WHEN changes() IS NOT NEW.expected_ticket_count
                THEN RAISE(ABORT,'Provider Stop retirement ticket count changed.') END;
            DELETE FROM provider_content_stop_operations WHERE operation_id IS NEW.operation_id;
            SELECT CASE WHEN changes() IS NOT 1
                THEN RAISE(ABORT,'Provider Stop retirement header count changed.') END;
            DELETE FROM provider_content_stop_ordinary_retirement_admissions
                WHERE operation_id IS NEW.operation_id;
            SELECT CASE WHEN changes() IS NOT 1
                THEN RAISE(ABORT,'Provider Stop retirement admission count changed.') END;
        END;

        -- The admission row exists only during its own INSERT trigger. It is
        -- removed before that statement returns, so a later direct DELETE has
        -- no gate. The older 0090 admission alone never grants this gate.
        CREATE TRIGGER provider_stop_ticket_retirement_delete
        BEFORE DELETE ON provider_content_stop_tickets
        WHEN NOT EXISTS(SELECT 1 FROM provider_content_stop_ordinary_retirement_admissions admission
                JOIN provider_content_stop_operations stop
                    ON stop.operation_id IS admission.operation_id
                JOIN provider_content_stop_retired_operations retired
                    ON retired.operation_id IS admission.operation_id
                JOIN provider_content_stop_retired_tokens token
                    ON token.fetch_token IS OLD.fetch_token
                WHERE admission.operation_id IS OLD.operation_id
                    AND stop.account_id IS admission.account_id
                    AND stop.account_incarnation_id IS admission.account_incarnation_id
                    AND retired.account_id IS stop.account_id
                    AND retired.account_incarnation_id IS stop.account_incarnation_id
                    AND token.operation_id IS OLD.operation_id
                    AND token.fetch_created_at_utc IS OLD.fetch_created_at_utc)
        BEGIN SELECT RAISE(ABORT,'Provider Stop ticket retirement needs atomic admission.'); END;

        CREATE TRIGGER provider_stop_operation_retirement_delete
        BEFORE DELETE ON provider_content_stop_operations
        WHEN NOT EXISTS(SELECT 1 FROM provider_content_stop_ordinary_retirement_admissions admission
                JOIN provider_content_stop_retired_operations retired
                    ON retired.operation_id IS admission.operation_id
                WHERE admission.operation_id IS OLD.operation_id
                    AND admission.account_id IS OLD.account_id
                    AND admission.account_incarnation_id IS OLD.account_incarnation_id
                    AND admission.expected_ticket_count IS OLD.total_tickets
                    AND retired.account_id IS OLD.account_id
                    AND retired.account_incarnation_id IS OLD.account_incarnation_id
                    AND retired.total_tickets IS OLD.total_tickets
                    AND (SELECT COUNT(*) FROM provider_content_stop_retired_tokens token
                        WHERE token.operation_id IS OLD.operation_id) IS OLD.total_tickets
                    AND NOT EXISTS(SELECT 1 FROM provider_content_stop_tickets ticket
                        WHERE ticket.operation_id IS OLD.operation_id))
        BEGIN SELECT RAISE(ABORT,'Provider Stop operation retirement needs atomic admission.'); END;

        -- Until D4c extends the exact removal protocol, compact evidence also
        -- holds account deletion; ordinary age never grants account DELETE.
        CREATE TRIGGER provider_stop_retired_account_delete
        BEFORE DELETE ON accounts
        WHEN EXISTS(SELECT 1 FROM provider_content_stop_retired_operations retired
                WHERE retired.account_id IS OLD.id)
        BEGIN SELECT RAISE(ABORT,'Retired provider Stop evidence needs reviewed account removal.'); END;

        DROP TRIGGER provider_stop_ticket_no_delete;
        DROP TRIGGER provider_stop_operation_no_delete;
        """;
}
