namespace Tapal.Data.Store.Sqlite;

public static partial class SqliteSchema
{
    public const string ProviderContentStopJournalMigrationId = "0089_provider_content_stop_journal";

    // Dormant D2a storage only. No Stop command writes these tables until the
    // separate preclaim, effect-atomic receipt, recovery and deletion protocols
    // have been independently reviewed. A retained fetch token is an immutable
    // issuer observation, not a live worker/deletion capability.
    public const string ProviderContentStopJournalMigrationSql = """
        CREATE TABLE provider_content_stop_operations (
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
            state TEXT NOT NULL CHECK(state IN ('Preparing','Ready')),
            created_at_utc TEXT NOT NULL CHECK(
                typeof(created_at_utc)='text' AND length(created_at_utc) BETWEEN 1 AND 64),
            ready_at_utc TEXT NULL CHECK(ready_at_utc IS NULL OR
                (typeof(ready_at_utc)='text' AND length(ready_at_utc) BETWEEN 1 AND 64)),
            CHECK((state='Preparing' AND ready_at_utc IS NULL) OR
                  (state='Ready' AND ready_at_utc IS NOT NULL))
        ) WITHOUT ROWID;

        CREATE INDEX ix_provider_stop_operations_account
            ON provider_content_stop_operations(account_id,account_incarnation_id,created_at_utc,operation_id);

        CREATE TABLE provider_content_stop_tickets (
            operation_id TEXT NOT NULL CHECK(typeof(operation_id)='text' AND length(operation_id)=32),
            ordinal INTEGER NOT NULL CHECK(typeof(ordinal)='integer' AND ordinal BETWEEN 0 AND 511),
            fetch_token TEXT NOT NULL CHECK(
                typeof(fetch_token)='text' AND length(fetch_token)=32 AND
                length(CAST(fetch_token AS BLOB))=32 AND
                fetch_token NOT GLOB '*[^0-9a-f]*'),
            fetch_created_at_utc TEXT NOT NULL CHECK(
                typeof(fetch_created_at_utc)='text' AND length(fetch_created_at_utc) BETWEEN 1 AND 64),
            state TEXT NOT NULL CHECK(state IN ('NotAttempted','Unconfirmed','Acknowledged')),
            result_kind TEXT NULL CHECK(result_kind IS NULL OR result_kind IN
                ('Unknown','TicketMismatch','AlreadyCommitted','AlreadyHeld',
                 'PublicationCancelled','FetchCancelled','AlreadyInactive')),
            fetch_kind TEXT NULL CHECK(fetch_kind IS NULL OR fetch_kind IN ('Unknown','Current','Stale','Cancelled')),
            publication_kind TEXT NULL CHECK(publication_kind IS NULL OR
                publication_kind IN ('Unknown','Planned','Committed','Held')),
            publication_hold_code TEXT NULL CHECK(publication_hold_code IS NULL OR publication_hold_code IN
                ('TicketStale','Cancelled','ScopeMismatch','TargetMissing','LocationUncertain',
                 'PendingLocalOperation','PlanMismatch','PublicationUnavailable','ArchiveInvalid',
                 'ArchiveLimit','InvalidContent','ResourceLimit')),
            ticket_cancellation_changed INTEGER NULL CHECK(ticket_cancellation_changed IS NULL OR
                (typeof(ticket_cancellation_changed)='integer' AND ticket_cancellation_changed IN (0,1))),
            acknowledged_at_utc TEXT NULL CHECK(acknowledged_at_utc IS NULL OR
                (typeof(acknowledged_at_utc)='text' AND length(acknowledged_at_utc) BETWEEN 1 AND 64)),
            PRIMARY KEY(operation_id,ordinal),
            UNIQUE(operation_id,fetch_token),
            FOREIGN KEY(operation_id) REFERENCES provider_content_stop_operations(operation_id) ON DELETE RESTRICT,
            CHECK((state IN ('NotAttempted','Unconfirmed') AND result_kind IS NULL AND
                   fetch_kind IS NULL AND publication_kind IS NULL AND publication_hold_code IS NULL AND
                   ticket_cancellation_changed IS NULL AND acknowledged_at_utc IS NULL) OR
                  (state='Acknowledged' AND result_kind IS NOT NULL AND fetch_kind IS NOT NULL AND
                   publication_kind IS NOT NULL AND ticket_cancellation_changed IS NOT NULL AND
                   acknowledged_at_utc IS NOT NULL)),
            CHECK((publication_kind='Held' AND publication_hold_code IS NOT NULL) OR
                  (publication_kind IS NOT 'Held' AND publication_hold_code IS NULL)),
            CHECK(state IS NOT 'Acknowledged' OR
                (result_kind='Unknown' AND fetch_kind='Unknown' AND publication_kind='Unknown'
                    AND ticket_cancellation_changed=0) OR
                (result_kind='TicketMismatch' AND fetch_kind IS NOT 'Unknown'
                    AND ticket_cancellation_changed=0) OR
                (result_kind='AlreadyCommitted' AND publication_kind='Committed'
                    AND ticket_cancellation_changed=0) OR
                (result_kind='AlreadyHeld' AND publication_kind='Held' AND fetch_kind IS NOT 'Current') OR
                (result_kind='PublicationCancelled' AND publication_kind='Held'
                    AND publication_hold_code='Cancelled' AND fetch_kind='Cancelled') OR
                (result_kind='FetchCancelled' AND publication_kind='Unknown'
                    AND fetch_kind='Cancelled' AND ticket_cancellation_changed=1) OR
                (result_kind='AlreadyInactive' AND publication_kind='Unknown'
                    AND fetch_kind IN ('Stale','Cancelled') AND ticket_cancellation_changed=0))
        ) WITHOUT ROWID;

        CREATE UNIQUE INDEX ux_provider_stop_unconfirmed_token
            ON provider_content_stop_tickets(fetch_token) WHERE state='Unconfirmed';

        -- Admit a complete roster only for one currently live, proven account
        -- incarnation. Reserve all slots before a future effect preclaim. A
        -- full journal holds new Stop admission; no claim may be evicted.
        CREATE TRIGGER provider_stop_operation_insert BEFORE INSERT ON provider_content_stop_operations
        WHEN EXISTS(SELECT 1 FROM provider_content_stop_operations
                WHERE operation_id IS NEW.operation_id)
          OR NOT EXISTS(SELECT 1 FROM accounts a
                WHERE a.id IS NEW.account_id AND a.account_incarnation_id IS NEW.account_incarnation_id)
          OR COALESCE((SELECT SUM(total_tickets) FROM provider_content_stop_operations
                WHERE account_id IS NEW.account_id AND account_incarnation_id IS NEW.account_incarnation_id),0)
                + NEW.total_tickets > 4096
          OR COALESCE((SELECT SUM(total_tickets) FROM provider_content_stop_operations),0)
                + NEW.total_tickets > 65536
          OR NEW.state IS NOT 'Preparing'
        BEGIN SELECT RAISE(ABORT,'A provider Stop roster cannot be admitted.'); END;

        CREATE TRIGGER provider_stop_ticket_insert BEFORE INSERT ON provider_content_stop_tickets
        WHEN NEW.state IS NOT 'NotAttempted'
          OR EXISTS(SELECT 1 FROM provider_content_stop_tickets prior
                WHERE (prior.operation_id IS NEW.operation_id AND prior.ordinal IS NEW.ordinal)
                   OR (prior.operation_id IS NEW.operation_id AND prior.fetch_token IS NEW.fetch_token))
          OR NOT EXISTS(SELECT 1 FROM provider_content_stop_operations o
                JOIN accounts a ON a.id IS o.account_id AND
                    a.account_incarnation_id IS o.account_incarnation_id
                JOIN provider_content_fetch_tickets t ON t.token IS NEW.fetch_token AND
                    t.account_id IS o.account_id AND
                    t.account_incarnation_id IS o.account_incarnation_id AND
                    t.created_at_utc IS NEW.fetch_created_at_utc
                WHERE o.operation_id IS NEW.operation_id AND o.state='Preparing'
                    AND NEW.ordinal < o.total_tickets)
        BEGIN SELECT RAISE(ABORT,'A provider Stop ticket must match its exact proven issuer.'); END;

        -- Ready is a single completed immutable roster. Ordinals are unique,
        -- nonnegative and below total; count equality proves no missing slot.
        CREATE TRIGGER provider_stop_operation_update BEFORE UPDATE ON provider_content_stop_operations
        WHEN OLD.state IS NOT 'Preparing' OR NEW.state IS NOT 'Ready'
          OR NEW.operation_id IS NOT OLD.operation_id
          OR NEW.account_id IS NOT OLD.account_id
          OR NEW.account_incarnation_id IS NOT OLD.account_incarnation_id
          OR NEW.total_tickets IS NOT OLD.total_tickets
          OR NEW.created_at_utc IS NOT OLD.created_at_utc
          OR (SELECT COUNT(*) FROM provider_content_stop_tickets
                WHERE operation_id IS OLD.operation_id) IS NOT OLD.total_tickets
        BEGIN SELECT RAISE(ABORT,'A provider Stop roster can only become complete once.'); END;

        -- The future effect route must commit Unconfirmed before calling the
        -- effect, then change it to Acknowledged in the ticket/publication
        -- mutation transaction. A committed acknowledgement is immutable.
        CREATE TRIGGER provider_stop_ticket_update BEFORE UPDATE ON provider_content_stop_tickets
        WHEN NEW.operation_id IS NOT OLD.operation_id OR NEW.ordinal IS NOT OLD.ordinal
          OR NEW.fetch_token IS NOT OLD.fetch_token
          OR NEW.fetch_created_at_utc IS NOT OLD.fetch_created_at_utc
          OR NOT EXISTS(SELECT 1 FROM provider_content_stop_operations o
                WHERE o.operation_id IS OLD.operation_id AND o.state='Ready')
          OR NOT ((OLD.state='NotAttempted' AND NEW.state='Unconfirmed') OR
                  (OLD.state='Unconfirmed' AND NEW.state='Acknowledged'))
          OR (NEW.state='Unconfirmed' AND EXISTS(
                SELECT 1 FROM provider_content_stop_tickets other
                WHERE other.fetch_token IS NEW.fetch_token AND other.state='Unconfirmed'
                    AND (other.operation_id IS NOT OLD.operation_id OR other.ordinal IS NOT OLD.ordinal)))
        BEGIN SELECT RAISE(ABORT,'A provider Stop claim may only advance once.'); END;

        -- The account row cannot disappear while any Stop receipt is retained.
        -- A later reviewed removal/retention protocol must retire terminal
        -- receipts in the same admitted deletion transaction. No ordinary
        -- deletion is available in this dormant prerequisite.
        CREATE TRIGGER provider_stop_account_delete BEFORE DELETE ON accounts
        WHEN EXISTS(SELECT 1 FROM provider_content_stop_operations o
            WHERE o.account_id IS OLD.id)
        BEGIN SELECT RAISE(ABORT,'Provider Stop receipts require reviewed account removal.'); END;

        CREATE TRIGGER provider_stop_ticket_no_delete BEFORE DELETE ON provider_content_stop_tickets
        BEGIN SELECT RAISE(ABORT,'Provider Stop ticket receipts are retained.'); END;
        CREATE TRIGGER provider_stop_operation_no_delete BEFORE DELETE ON provider_content_stop_operations
        BEGIN SELECT RAISE(ABORT,'Provider Stop operation receipts are retained.'); END;
        """;
}
