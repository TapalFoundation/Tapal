namespace Tapal.Data.Store.Sqlite;

public static partial class SqliteSchema
{
    // 0089's journal and no-delete triggers remain installed byte-for-byte.
    // This migration only records an exact, reviewed deletion candidate. A
    // later migration must separately authorize and consume ticket/operation
    // deletion in one admitted account-removal transaction.
    public const string ProviderContentStopRetirementAdmissionMigrationId =
        "0090_provider_content_stop_retirement_admission";

    public const string ProviderContentStopRetirementAdmissionMigrationSql = """
        CREATE TABLE provider_content_stop_retirement_admissions (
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
            removal_operation_id TEXT NOT NULL CHECK(
                typeof(removal_operation_id)='text' AND length(removal_operation_id)=32 AND
                length(CAST(removal_operation_id AS BLOB))=32 AND
                removal_operation_id NOT GLOB '*[^0-9a-f]*' AND
                removal_operation_id <> '00000000000000000000000000000000'),
            removal_local_generation TEXT NOT NULL CHECK(
                typeof(removal_local_generation)='text' AND length(removal_local_generation)=32 AND
                length(CAST(removal_local_generation AS BLOB))=32 AND
                removal_local_generation NOT GLOB '*[^0-9a-f]*' AND
                removal_local_generation <> '00000000000000000000000000000000'),
            expected_ticket_count INTEGER NOT NULL CHECK(
                typeof(expected_ticket_count)='integer' AND expected_ticket_count BETWEEN 1 AND 512),
            FOREIGN KEY(operation_id) REFERENCES provider_content_stop_operations(operation_id) ON DELETE CASCADE
        ) WITHOUT ROWID;

        -- An admission never grants DELETE today. It captures one complete
        -- exact-incarnation roster only inside an already admitted DeleteLocalData
        -- transaction, with every ticket acknowledged and no review-required
        -- result. Partial and Unconfirmed rosters stay held.
        -- Future deletion guards must recheck this evidence at consumption time.
        CREATE TRIGGER provider_stop_retirement_admission_insert
        BEFORE INSERT ON provider_content_stop_retirement_admissions
        WHEN EXISTS(SELECT 1 FROM provider_content_stop_retirement_admissions prior
                WHERE prior.operation_id IS NEW.operation_id)
          OR NOT EXISTS(SELECT 1 FROM provider_content_stop_operations stop
                JOIN accounts a ON a.id IS stop.account_id AND
                    a.account_incarnation_id IS stop.account_incarnation_id
                JOIN account_removal_intents intent ON intent.account_id IS a.id
                JOIN account_removal_generations generation ON generation.account_id IS a.id
                JOIN account_removal_pop_preimages preimage ON preimage.account_id IS a.id
                JOIN account_removal_pop_outcomes outcome ON outcome.account_id IS a.id
                JOIN pop3_account_scope_anchors anchor ON anchor.account_id IS a.id
                WHERE stop.operation_id IS NEW.operation_id AND stop.state='Ready'
                    AND stop.account_id IS NEW.account_id
                    AND stop.account_incarnation_id IS NEW.account_incarnation_id
                    AND stop.total_tickets IS NEW.expected_ticket_count
                    AND intent.operation_id IS NEW.removal_operation_id
                    AND intent.local_generation IS NEW.removal_local_generation
                    AND intent.mode='DeleteLocalData' AND intent.stage='DeletingLocal'
                    AND intent.is_sealed=0 AND generation.generation IS intent.local_generation
                    AND preimage.operation_id IS intent.operation_id
                    AND preimage.local_generation IS intent.local_generation
                    AND preimage.mode IS intent.mode
                    AND preimage.account_incarnation_id IS stop.account_incarnation_id
                    AND outcome.operation_id IS intent.operation_id
                    AND outcome.local_generation IS intent.local_generation
                    AND preimage.before_anchor_live=1 AND outcome.after_anchor_live=1
                    AND preimage.before_enabled IN (0,1) AND outcome.after_enabled=0
                    AND outcome.after_anchor_version =
                        preimage.before_anchor_version + preimage.before_enabled
                    AND outcome.after_anchor_head IS preimage.before_anchor_head
                    AND anchor.is_live=1
                    AND anchor.lifecycle_version IS outcome.after_anchor_version
                    AND anchor.latest_scope_token IS outcome.after_anchor_head
                    AND a.is_enabled=0 AND a.provider_kind IS preimage.provider_kind
                    AND a.primary_address IS preimage.primary_address
                    AND NOT EXISTS(SELECT 1 FROM pop3_maildrop_scopes active
                        WHERE active.account_id IS a.id AND active.state='Active')
                    AND (SELECT COUNT(*) FROM provider_content_stop_tickets ticket
                        WHERE ticket.operation_id IS stop.operation_id) IS stop.total_tickets
                    AND NOT EXISTS(SELECT 1 FROM provider_content_stop_tickets ticket
                        WHERE ticket.operation_id IS stop.operation_id AND
                            (ticket.state IS NOT 'Acknowledged' OR
                             ticket.result_kind IN ('Unknown','TicketMismatch')))
                    AND NOT EXISTS(SELECT 1 FROM provider_content_stop_tickets ticket
                        LEFT JOIN provider_content_fetch_tickets fetch
                            ON fetch.token IS ticket.fetch_token AND
                               fetch.created_at_utc IS ticket.fetch_created_at_utc AND
                               fetch.account_id IS stop.account_id AND
                               fetch.account_incarnation_id IS stop.account_incarnation_id
                        WHERE ticket.operation_id IS stop.operation_id AND fetch.token IS NULL)
                    AND NOT EXISTS(SELECT 1 FROM provider_content_stop_operations other
                        WHERE other.account_id IS stop.account_id AND
                            other.account_incarnation_id IS NOT stop.account_incarnation_id))
        BEGIN SELECT RAISE(ABORT,'Provider Stop retirement needs exact reviewed local deletion.'); END;

        CREATE TRIGGER provider_stop_retirement_admission_no_update
        BEFORE UPDATE ON provider_content_stop_retirement_admissions
        BEGIN SELECT RAISE(ABORT,'A provider Stop retirement admission is immutable.'); END;

        -- Keep the existing 0089 no-delete guards. This row is only a future
        -- transaction-local admission candidate; removing it revokes permission.
        -- Stop admitting a new roster or effect claim after any removal intent
        -- has begun, including archive mode. Acknowledgement of a previously
        -- started effect must have committed before the removal intent wins the
        -- SQLite write transaction; otherwise its attempted mutation rolls back.
        CREATE TRIGGER provider_stop_removal_roster_fence
        BEFORE INSERT ON provider_content_stop_operations
        WHEN EXISTS(SELECT 1 FROM account_removal_intents intent
            WHERE intent.account_id IS NEW.account_id)
        BEGIN SELECT RAISE(ABORT,'Account removal holds new provider Stop rosters.'); END;

        CREATE TRIGGER provider_stop_removal_ticket_insert_fence
        BEFORE INSERT ON provider_content_stop_tickets
        WHEN EXISTS(SELECT 1 FROM provider_content_stop_operations stop
            JOIN account_removal_intents intent ON intent.account_id IS stop.account_id
            WHERE stop.operation_id IS NEW.operation_id)
        BEGIN SELECT RAISE(ABORT,'Account removal holds new provider Stop tickets.'); END;

        CREATE TRIGGER provider_stop_removal_ready_fence
        BEFORE UPDATE ON provider_content_stop_operations
        WHEN OLD.state='Preparing' AND NEW.state='Ready' AND
            EXISTS(SELECT 1 FROM account_removal_intents intent
                WHERE intent.account_id IS OLD.account_id)
        BEGIN SELECT RAISE(ABORT,'Account removal holds provider Stop roster completion.'); END;

        CREATE TRIGGER provider_stop_removal_claim_fence
        BEFORE UPDATE ON provider_content_stop_tickets
        WHEN OLD.state IS NOT NEW.state AND EXISTS(
            SELECT 1 FROM provider_content_stop_operations stop
            JOIN account_removal_intents intent ON intent.account_id IS stop.account_id
            WHERE stop.operation_id IS OLD.operation_id)
        BEGIN SELECT RAISE(ABORT,'Account removal holds provider Stop effects.'); END;
        """;
}
