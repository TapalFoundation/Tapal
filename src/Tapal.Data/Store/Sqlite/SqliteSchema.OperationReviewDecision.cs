namespace Tapal.Data.Store.Sqlite;

public static partial class SqliteSchema
{
    public const string OperationReviewDecisionMigrationId = "0060_operation_review_decisions";

    public const string OperationReviewDecisionMigrationSql = """
        ALTER TABLE operation_queue ADD COLUMN review_generation INTEGER NOT NULL DEFAULT 0
            CHECK(typeof(review_generation)='integer' AND review_generation BETWEEN 0 AND 9223372036854775806);

        -- Existing held rows have one observed review cycle. All later entries
        -- get a new generation even if the operation ID and error text recur.
        UPDATE operation_queue SET review_generation = 1 WHERE status = 'review_required';

        CREATE TRIGGER operation_review_generation_insert AFTER INSERT ON operation_queue
        WHEN NEW.status = 'review_required'
        BEGIN
            UPDATE operation_queue SET review_generation = 1 WHERE id = NEW.id;
        END;

        CREATE TRIGGER operation_review_generation_enter AFTER UPDATE OF status ON operation_queue
        WHEN NEW.status = 'review_required' AND OLD.status IS NOT 'review_required'
        BEGIN
            UPDATE operation_queue SET review_generation = OLD.review_generation + 1 WHERE id = NEW.id;
        END;

        CREATE TRIGGER operation_review_generation_monotonic BEFORE UPDATE OF review_generation ON operation_queue
        WHEN NEW.review_generation < OLD.review_generation OR
             NEW.review_generation > OLD.review_generation + 1
        BEGIN SELECT RAISE(ABORT,'An operation review generation cannot be rebound.'); END;

        CREATE TABLE operation_review_decisions (
            operation_id TEXT NOT NULL REFERENCES operation_queue(id) ON DELETE CASCADE,
            review_generation INTEGER NOT NULL CHECK(typeof(review_generation)='integer' AND review_generation > 0),
            account_id TEXT NOT NULL CHECK(typeof(account_id)='text' AND length(account_id) BETWEEN 1 AND 4096),
            operation_kind TEXT NOT NULL CHECK(typeof(operation_kind)='text' AND length(operation_kind) BETWEEN 1 AND 64),
            decision TEXT NOT NULL CHECK(decision = 'UserRetry'),
            decided_at_utc TEXT NOT NULL CHECK(typeof(decided_at_utc)='text' AND length(decided_at_utc) BETWEEN 1 AND 64),
            observed_last_attempt_at_utc TEXT NULL CHECK(observed_last_attempt_at_utc IS NULL OR
                (typeof(observed_last_attempt_at_utc)='text' AND length(observed_last_attempt_at_utc) BETWEEN 1 AND 64)),
            PRIMARY KEY(operation_id, review_generation)
        ) WITHOUT ROWID;

        CREATE TRIGGER operation_review_decisions_no_replace BEFORE INSERT ON operation_review_decisions
        WHEN EXISTS(SELECT 1 FROM operation_review_decisions AS prior
                    WHERE prior.operation_id IS NEW.operation_id
                      AND prior.review_generation IS NEW.review_generation)
        BEGIN SELECT RAISE(ABORT,'An operation review decision cannot replace retained history.'); END;
        CREATE TRIGGER operation_review_decisions_no_update BEFORE UPDATE ON operation_review_decisions
        BEGIN SELECT RAISE(ABORT,'An operation review decision is immutable.'); END;
        -- Guard the state transition itself, not only the managed API. A future
        -- ID-only writer must not requeue or claim a held row without this
        -- cycle's committed user decision.
        CREATE TRIGGER operation_review_retry_admit BEFORE UPDATE OF status ON operation_queue
        WHEN OLD.status = 'review_required' AND
             (NEW.status NOT IN ('review_required', 'pending', 'completed', 'cancelled', 'conflict') OR
              (NEW.status = 'pending' AND
               (NEW.id IS NOT OLD.id OR NEW.account_id IS NOT OLD.account_id OR
                NEW.kind IS NOT OLD.kind OR NEW.message_id IS NOT OLD.message_id OR
                NEW.created_at_utc IS NOT OLD.created_at_utc OR NEW.payload IS NOT OLD.payload OR
                NEW.attempt_count IS NOT OLD.attempt_count OR
                NEW.last_attempt_at_utc IS NOT OLD.last_attempt_at_utc OR
                NEW.review_generation IS NOT OLD.review_generation OR
                NEW.last_error IS NOT NULL OR NEW.lease_owner IS NOT NULL OR
                NEW.lease_expires_at_utc IS NOT NULL OR NEW.undo_presentation_generation IS NOT NULL OR
                NOT EXISTS(SELECT 1 FROM operation_review_decisions AS receipt
                    WHERE receipt.operation_id IS OLD.id
                      AND receipt.review_generation IS OLD.review_generation
                      AND receipt.account_id IS OLD.account_id
                      AND receipt.operation_kind IS OLD.kind
                      AND receipt.decision = 'UserRetry'))))
        BEGIN SELECT RAISE(ABORT,'Reviewed work requires a same-cycle user decision before retry.'); END;
        -- Explicitly erase the receipt with its queue row even when an imported
        -- database has foreign-key enforcement disabled on a connection.
        CREATE TRIGGER operation_review_decisions_queue_delete AFTER DELETE ON operation_queue
        BEGIN
            DELETE FROM operation_review_decisions WHERE operation_id IS OLD.id;
        END;
        """;
}
