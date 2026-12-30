// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Tapal.Core.Domain;

namespace Tapal.Data.Store.Sqlite;

public static partial class SqliteSchema
{
    public const string MailSubscriptionCurrentActionsMigrationId = MailSubscriptionCurrentActionsFormat.MigrationId;

    private const string SubscriptionReadShapeGuardSql = """
        (NEW.read_local_outcome='AlreadyRead' AND NEW.read_before_is_read IS NOT 1) OR
        (NEW.read_local_outcome='Committed' AND NEW.read_before_is_read IS NOT 0) OR
        (NEW.read_queue_operation_id IS NOT NULL AND NEW.read_operation_id IS NOT NEW.read_queue_operation_id) OR
        (NEW.read_provider_observation IN('Acknowledged','PresentRead') AND
           (NEW.read_queue_operation_id IS NULL OR NEW.read_provider_terminal_known!=1 OR
            NEW.read_provider_folder_path IS NULL OR NEW.read_provider_message_id IS NULL)) OR
        (NEW.read_provider_retirement_known=1 AND NEW.read_provider_terminal_known!=1)
        """;

    /// <summary>Evolve the actual121 roles in the original migration
    /// transaction. The original compatibility owner supplies the predecessor,
    /// dependency and four-ledger guards. No FK switch or managed receipt copy.</summary>
    public static IReadOnlyList<string> MailSubscriptionCurrentActions122RebuiltChildObjects { get; } = Array.AsReadOnly(new[]
    {
        "mail_cleaning_cohort_batches", "mail_cleaning_cohort_batches_phase",
        "mail_cleaning_cohort_batch_range_guard", "mail_cleaning_cohort_batch_identity_immutable"
    });

    public static string BuildMailSubscriptionCurrentActions122BatchesTableSchema()
    {
        var table = OriginalSubscriptionChildObject("CREATE TABLE mail_cleaning_cohort_batches (", ") WITHOUT ROWID;");
        table = ReplaceSubscriptionOnce(table, "destination_folder_id TEXT NOT NULL,", "destination_folder_id TEXT,");
        table = ReplaceSubscriptionOnce(table, "destination_provider_path TEXT NOT NULL,", "destination_provider_path TEXT,");
        table = ReplaceSubscriptionOnce(table, "    PRIMARY KEY(cohort_id,id),", """
                row_action_format INTEGER NOT NULL DEFAULT 1 CHECK(typeof(row_action_format)='integer' AND row_action_format IN(1,2)),
                PRIMARY KEY(cohort_id,id),
            """);
        return ReplaceSubscriptionOnce(table, "\n) WITHOUT ROWID;", """
            ,
                CHECK((row_action_format=1 AND destination_folder_id IS NOT NULL AND destination_provider_path IS NOT NULL) OR
                      (row_action_format=2 AND ((destination_folder_id IS NULL AND destination_provider_path IS NULL) OR
                                              (destination_folder_id IS NOT NULL AND destination_provider_path IS NOT NULL))))
            ) WITHOUT ROWID;
            """);
    }

    public static string BuildMailSubscriptionCurrentActions122BatchIdentityTriggerSql()
    {
        var original=OriginalSubscriptionChildObject("CREATE TRIGGER mail_cleaning_cohort_batch_identity_immutable", "END;");
        return ReplaceSubscriptionOnce(original,
            "(NEW.receipt_json IS NOT OLD.receipt_json OR NEW.receipt_sha256 IS NOT OLD.receipt_sha256)) OR",
            "(NEW.receipt_json IS NOT OLD.receipt_json OR NEW.receipt_sha256 IS NOT OLD.receipt_sha256) AND " +
            "(OLD.row_action_format=1 OR OLD.phase='ImportedInert' OR NEW.row_action_format!=2 OR NEW.revision!=OLD.revision+1)) OR");
    }

    private static string OriginalSubscriptionChildObject(string startText, string endText)
    {
        // Fixed trusted original compiled strings, exactly like the original
        // journal successor builder. This is not a SQL parser or caller input.
        var source = BuildMailCleaningCohorts121TableSchema();
        var start = source.IndexOf(startText, StringComparison.Ordinal);
        var end = start < 0 ? -1 : source.IndexOf(endText, start, StringComparison.Ordinal);
        if (start < 0 || end < start || source.IndexOf(startText, start + startText.Length, StringComparison.Ordinal) >= 0)
            throw new InvalidOperationException("The immutable121 child source changed.");
        return source[start..(end + endText.Length)];
    }

    private static string ReplaceSubscriptionOnce(string source, string before, string after)
    {
        var at = source.IndexOf(before, StringComparison.Ordinal);
        if (at < 0 || source.IndexOf(before, at + before.Length, StringComparison.Ordinal) >= 0)
            throw new InvalidOperationException("The immutable121 child schema operand changed.");
        return source[..at] + after + source[(at + before.Length)..];
    }

    private static string BuildSubscriptionReadOnlyChildRebuildSql()
    {
        // The initializer/selected-forward owner first verifies exact121 and
        // refuses unknown incoming FKs/indices/triggers/external trigger refs.
        // The one native snapshot is retained in this original FK-ON migration
        // transaction, never a managed full-intent/receipt graph.
        var columns = string.Join(",", MailCleaningCohortTransferFormat.BatchColumns.Select(column => column.Name));
        var sql = new System.Text.StringBuilder();
        sql.AppendLine("CREATE TABLE tapal_mail_cleaning_cohort_batches_snapshot122 AS SELECT * FROM mail_cleaning_cohort_batches;");
        sql.AppendLine("DROP TRIGGER mail_cleaning_cohort_batch_range_guard;");
        sql.AppendLine("DROP TRIGGER mail_cleaning_cohort_batch_identity_immutable;");
        sql.AppendLine("DROP INDEX mail_cleaning_cohort_batches_phase;");
        sql.AppendLine("DROP TABLE mail_cleaning_cohort_batches;");
        sql.AppendLine(BuildMailSubscriptionCurrentActions122BatchesTableSchema());
        sql.Append("INSERT INTO mail_cleaning_cohort_batches(").Append(columns).Append(") SELECT ")
            .Append(columns).AppendLine(" FROM tapal_mail_cleaning_cohort_batches_snapshot122;");
        sql.AppendLine("DROP TABLE tapal_mail_cleaning_cohort_batches_snapshot122;");
        // Original historical rows can have a terminal/held parent. Restore
        // every byte BEFORE rearming the original insert guard, exactly once.
        sql.AppendLine(OriginalSubscriptionChildObject("CREATE INDEX mail_cleaning_cohort_batches_phase ", ";"));
        sql.AppendLine(OriginalSubscriptionChildObject("CREATE TRIGGER mail_cleaning_cohort_batch_range_guard", "END;"));
        sql.AppendLine(BuildMailSubscriptionCurrentActions122BatchIdentityTriggerSql());
        return sql.ToString();
    }

    public static string BuildMailSubscriptionCurrentActions122MigrationSql() => BuildSubscriptionReadOnlyChildRebuildSql() +
        MailSubscriptionCurrentActions122EvolutionSql + SqliteSubscriptionCurrentActionCharges.RepriceMigrationSql;

    // One maintained compiled evolution body, also consumed by the selected
    // compatibility partial's closed expected-schema derivation.
    private static string MailSubscriptionCurrentActions122EvolutionSql => """
        ALTER TABLE mail_cleaning_cohorts ADD COLUMN row_action_format INTEGER NOT NULL DEFAULT 1
            CHECK(typeof(row_action_format)='integer' AND row_action_format IN(1,2));
        ALTER TABLE mail_cleaning_cohorts ADD COLUMN requested_actions INTEGER NOT NULL DEFAULT 2
            CHECK(typeof(requested_actions)='integer' AND requested_actions IN(1,2,3));

        ALTER TABLE mail_cleaning_cohort_members ADD COLUMN read_operation_id TEXT
            CHECK(read_operation_id IS NULL OR (typeof(read_operation_id)='text' AND length(read_operation_id)=41));
        ALTER TABLE mail_cleaning_cohort_members ADD COLUMN read_local_outcome TEXT NOT NULL DEFAULT 'NotRequested'
            CHECK(read_local_outcome IN('NotRequested','Unentered','Excluded','AlreadyRead','Committed','NoEffect','Unconfirmed'));
        ALTER TABLE mail_cleaning_cohort_members ADD COLUMN read_before_is_read INTEGER
            CHECK(read_before_is_read IS NULL OR (typeof(read_before_is_read)='integer' AND read_before_is_read IN(0,1)));
        ALTER TABLE mail_cleaning_cohort_members ADD COLUMN read_source_placement_generation TEXT
            CHECK(read_source_placement_generation IS NULL OR (typeof(read_source_placement_generation)='text' AND length(read_source_placement_generation)=32));
        ALTER TABLE mail_cleaning_cohort_members ADD COLUMN read_queue_operation_id TEXT
            CHECK(read_queue_operation_id IS NULL OR (typeof(read_queue_operation_id)='text' AND length(read_queue_operation_id)=41));
        ALTER TABLE mail_cleaning_cohort_members ADD COLUMN read_physical_settlement_known INTEGER NOT NULL DEFAULT 0
            CHECK(typeof(read_physical_settlement_known)='integer' AND read_physical_settlement_known IN(0,1));
        ALTER TABLE mail_cleaning_cohort_members ADD COLUMN read_cleanup_held INTEGER NOT NULL DEFAULT 0
            CHECK(typeof(read_cleanup_held)='integer' AND read_cleanup_held IN(0,1));
        ALTER TABLE mail_cleaning_cohort_members ADD COLUMN read_provider_observation TEXT NOT NULL DEFAULT 'NotQueued'
            CHECK(read_provider_observation IN('NotQueued','Pending','Acknowledged','PresentRead','Held','Unconfirmed'));
        ALTER TABLE mail_cleaning_cohort_members ADD COLUMN read_provider_terminal_known INTEGER NOT NULL DEFAULT 0
            CHECK(typeof(read_provider_terminal_known)='integer' AND read_provider_terminal_known IN(0,1));
        ALTER TABLE mail_cleaning_cohort_members ADD COLUMN read_provider_retirement_known INTEGER NOT NULL DEFAULT 0
            CHECK(typeof(read_provider_retirement_known)='integer' AND read_provider_retirement_known IN(0,1));
        ALTER TABLE mail_cleaning_cohort_members ADD COLUMN read_provider_cleanup_held INTEGER NOT NULL DEFAULT 0
            CHECK(typeof(read_provider_cleanup_held)='integer' AND read_provider_cleanup_held IN(0,1));
        ALTER TABLE mail_cleaning_cohort_members ADD COLUMN read_provider_folder_path TEXT
            CHECK(read_provider_folder_path IS NULL OR (typeof(read_provider_folder_path)='text' AND length(CAST(read_provider_folder_path AS BLOB))<=16384));
        ALTER TABLE mail_cleaning_cohort_members ADD COLUMN read_provider_message_id TEXT
            CHECK(read_provider_message_id IS NULL OR (typeof(read_provider_message_id)='text' AND length(CAST(read_provider_message_id AS BLOB))<=16384));
        ALTER TABLE mail_cleaning_cohort_members ADD COLUMN read_provider_uid_validity INTEGER
            CHECK(read_provider_uid_validity IS NULL OR (typeof(read_provider_uid_validity)='integer' AND read_provider_uid_validity BETWEEN 1 AND 4294967295));

        ALTER TABLE operation_queue ADD COLUMN subscription_action_format INTEGER
            CHECK(subscription_action_format IS NULL OR (typeof(subscription_action_format)='integer' AND subscription_action_format=2));
        ALTER TABLE operation_queue ADD COLUMN subscription_cohort_id TEXT REFERENCES mail_cleaning_cohorts(id) ON DELETE RESTRICT;
        ALTER TABLE operation_queue ADD COLUMN subscription_batch_id TEXT;
        ALTER TABLE operation_queue ADD COLUMN subscription_member_ordinal INTEGER
            CHECK(subscription_member_ordinal IS NULL OR (typeof(subscription_member_ordinal)='integer' AND subscription_member_ordinal>=0));
        ALTER TABLE operation_queue ADD COLUMN subscription_requested_actions INTEGER
            CHECK(subscription_requested_actions IS NULL OR (typeof(subscription_requested_actions)='integer' AND subscription_requested_actions IN(1,2,3)));
        ALTER TABLE operation_queue ADD COLUMN subscription_action_leg TEXT
            CHECK(subscription_action_leg IS NULL OR subscription_action_leg IN('Read','Move'));
        ALTER TABLE operation_queue ADD COLUMN subscription_read_operation_id TEXT;
        ALTER TABLE operation_queue ADD COLUMN subscription_move_operation_id TEXT;
        ALTER TABLE operation_queue ADD COLUMN subscription_required_read_operation_id TEXT;

        CREATE TRIGGER mail_subscription_current_actions_parent_guard
        BEFORE INSERT ON mail_cleaning_cohorts
        WHEN NOT ((NEW.row_action_format=1 AND NEW.requested_actions=2) OR
            (NEW.row_action_format=2 AND NEW.requested_actions IN(1,2,3)))
        BEGIN SELECT RAISE(ABORT,'The subscription action shape is unavailable.'); END;
        CREATE TRIGGER mail_subscription_current_actions_parent_immutable
        BEFORE UPDATE ON mail_cleaning_cohorts
        WHEN NEW.row_action_format IS NOT OLD.row_action_format OR NEW.requested_actions IS NOT OLD.requested_actions
        BEGIN SELECT RAISE(ABORT,'The frozen subscription choices cannot be rebound.'); END;
        CREATE TRIGGER mail_subscription_current_actions_child_guard
        BEFORE INSERT ON mail_cleaning_cohort_batches
        WHEN NOT EXISTS(SELECT 1 FROM mail_cleaning_cohorts p WHERE p.id=NEW.cohort_id AND p.row_action_format=NEW.row_action_format AND
            (NEW.row_action_format=1 OR
             (p.requested_actions=1 AND NEW.destination_folder_id IS NULL AND NEW.destination_provider_path IS NULL) OR
             (p.requested_actions IN(2,3) AND NEW.destination_folder_id IS NOT NULL AND NEW.destination_provider_path IS NOT NULL)))
        BEGIN SELECT RAISE(ABORT,'The original subscription child shape changed.'); END;
        CREATE TRIGGER mail_subscription_current_actions_child_immutable
        BEFORE UPDATE ON mail_cleaning_cohort_batches
        WHEN NEW.row_action_format IS NOT OLD.row_action_format
        BEGIN SELECT RAISE(ABORT,'The subscription child shape cannot be rebound.'); END;
        CREATE TRIGGER mail_subscription_current_actions_read_identity
        BEFORE UPDATE ON mail_cleaning_cohort_members
        WHEN (OLD.read_operation_id IS NOT NULL AND NEW.read_operation_id IS NOT OLD.read_operation_id) OR
             (OLD.read_queue_operation_id IS NOT NULL AND NEW.read_queue_operation_id IS NOT OLD.read_queue_operation_id) OR
             (OLD.read_source_placement_generation IS NOT NULL AND NEW.read_source_placement_generation IS NOT OLD.read_source_placement_generation) OR
             (OLD.read_before_is_read IS NOT NULL AND NEW.read_before_is_read IS NOT OLD.read_before_is_read) OR
             (OLD.read_local_outcome IN('AlreadyRead','Committed') AND NEW.read_local_outcome IS NOT OLD.read_local_outcome) OR
             (OLD.read_physical_settlement_known=1 AND NEW.read_physical_settlement_known!=1) OR
             (OLD.read_provider_terminal_known=1 AND NEW.read_provider_terminal_known!=1) OR
             (OLD.read_provider_retirement_known=1 AND NEW.read_provider_retirement_known!=1) OR
             (OLD.read_provider_observation IN('Acknowledged','PresentRead') AND NEW.read_provider_observation NOT IN('Acknowledged','PresentRead'))
        BEGIN SELECT RAISE(ABORT,'A known original Read result cannot be erased.'); END;
        CREATE TRIGGER mail_subscription_current_actions_read_shape
        BEFORE UPDATE ON mail_cleaning_cohort_members
        WHEN $READ_SHAPE$
        BEGIN SELECT RAISE(ABORT,'The original Read facts are incomplete.'); END;
        CREATE TRIGGER mail_subscription_current_actions_read_shape_insert
        BEFORE INSERT ON mail_cleaning_cohort_members
        WHEN $READ_SHAPE$
        BEGIN SELECT RAISE(ABORT,'The original Read facts are incomplete.'); END;

        CREATE TRIGGER mail_subscription_current_actions_queue_origin_insert
        BEFORE INSERT ON operation_queue
        WHEN (
            (NEW.subscription_action_format IS NULL AND NEW.subscription_cohort_id IS NULL AND
             NEW.subscription_batch_id IS NULL AND NEW.subscription_member_ordinal IS NULL AND
             NEW.subscription_requested_actions IS NULL AND NEW.subscription_action_leg IS NULL AND
             NEW.subscription_read_operation_id IS NULL AND NEW.subscription_move_operation_id IS NULL AND
             NEW.subscription_required_read_operation_id IS NULL) OR
            (NEW.subscription_action_format=2 AND NEW.rules_origin_format=0 AND
             NEW.subscription_cohort_id IS NOT NULL AND NEW.subscription_batch_id IS NOT NULL AND
             NEW.subscription_member_ordinal IS NOT NULL AND NEW.subscription_requested_actions IS NOT NULL AND
             NEW.subscription_action_leg IS NOT NULL AND
             EXISTS(SELECT 1 FROM mail_cleaning_cohorts p
                JOIN mail_cleaning_cohort_members m ON m.cohort_id=p.id AND m.ordinal=NEW.subscription_member_ordinal
                JOIN mail_cleaning_cohort_batches b ON b.cohort_id=p.id AND b.id=NEW.subscription_batch_id
                WHERE p.id=NEW.subscription_cohort_id AND p.row_action_format=2 AND b.row_action_format=2 AND
                    p.phase='Approved' AND b.phase='Entered' AND p.requested_actions=NEW.subscription_requested_actions AND
                    p.source_account_id=NEW.account_id COLLATE BINARY AND m.message_id=NEW.message_id COLLATE BINARY AND
                    m.batch_id=b.id AND
                    ((NEW.subscription_requested_actions IN(1,3) AND NEW.subscription_read_operation_id=m.read_operation_id) OR
                     (NEW.subscription_requested_actions=2 AND NEW.subscription_read_operation_id IS NULL)) AND
                    ((NEW.subscription_requested_actions IN(2,3) AND NEW.subscription_move_operation_id=m.operation_id) OR
                     (NEW.subscription_requested_actions=1 AND NEW.subscription_move_operation_id IS NULL)) AND
                    ((NEW.subscription_action_leg='Read' AND NEW.kind='MarkRead' AND
                       NEW.id=NEW.subscription_read_operation_id AND NEW.subscription_required_read_operation_id IS NULL) OR
                     (NEW.subscription_action_leg='Move' AND NEW.kind IN('Move','Archive','Delete') AND
                       NEW.id=NEW.subscription_move_operation_id AND
                       ((NEW.subscription_requested_actions=3 AND NEW.subscription_required_read_operation_id=NEW.subscription_read_operation_id) OR
                        (NEW.subscription_requested_actions=2 AND NEW.subscription_required_read_operation_id IS NULL))))))
        ) IS NOT 1
        BEGIN SELECT RAISE(ABORT,'The original subscription queue origin is incomplete.'); END;
        CREATE TRIGGER mail_subscription_current_actions_queue_origin_immutable
        BEFORE UPDATE ON operation_queue
        WHEN NEW.subscription_action_format IS NOT OLD.subscription_action_format OR
             NEW.subscription_cohort_id IS NOT OLD.subscription_cohort_id OR
             NEW.subscription_batch_id IS NOT OLD.subscription_batch_id OR
             NEW.subscription_member_ordinal IS NOT OLD.subscription_member_ordinal OR
             NEW.subscription_requested_actions IS NOT OLD.subscription_requested_actions OR
             NEW.subscription_action_leg IS NOT OLD.subscription_action_leg OR
             NEW.subscription_read_operation_id IS NOT OLD.subscription_read_operation_id OR
             NEW.subscription_move_operation_id IS NOT OLD.subscription_move_operation_id OR
             NEW.subscription_required_read_operation_id IS NOT OLD.subscription_required_read_operation_id OR
             (OLD.subscription_action_format=2 AND
              (NEW.id IS NOT OLD.id OR NEW.kind IS NOT OLD.kind OR NEW.account_id IS NOT OLD.account_id OR
               NEW.message_id IS NOT OLD.message_id OR NEW.created_at_utc IS NOT OLD.created_at_utc OR
               NEW.payload IS NOT OLD.payload OR NEW.rules_origin_format IS NOT OLD.rules_origin_format))
        BEGIN SELECT RAISE(ABORT,'The original subscription queue origin and payload cannot be rebound.'); END;
        """.Replace("$READ_SHAPE$", SubscriptionReadShapeGuardSql, StringComparison.Ordinal);
}
