// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
namespace Tapal.Data.Store.Sqlite;

public static partial class SqliteSchema
{
    public const string FutureRuleExecutionMigrationId = "0119_future_rule_execution";
    public const string FutureRuleExecutionMigrationSql = """
        ALTER TABLE rule_original_executions ADD COLUMN roster_format INTEGER NOT NULL DEFAULT 1
            CHECK(typeof(roster_format)='integer' AND roster_format IN (1,4));
        ALTER TABLE operation_queue ADD COLUMN rules_origin_format INTEGER NOT NULL DEFAULT 0
            CHECK(typeof(rules_origin_format)='integer' AND rules_origin_format IN (0,4));
        CREATE TRIGGER rule_original_execution_format_immutable BEFORE UPDATE ON rule_original_executions
        WHEN NEW.roster_format<>OLD.roster_format
        BEGIN SELECT RAISE(ABORT,'An original execution cannot change its roster format.'); END;
        CREATE TRIGGER queue_future_rule_format_immutable BEFORE UPDATE ON operation_queue
        WHEN NEW.rules_origin_format<>OLD.rules_origin_format
        BEGIN SELECT RAISE(ABORT,'A future queued origin cannot become ordinary replay.'); END;
        CREATE TRIGGER queue_future_rule_no_replace BEFORE INSERT ON operation_queue
        WHEN EXISTS(SELECT 1 FROM operation_queue old WHERE old.id=NEW.id COLLATE BINARY AND old.rules_origin_format=4)
        BEGIN SELECT RAISE(ABORT,'A future queue row cannot be replaced or reset.'); END;
        CREATE TRIGGER queue_future_rule_origin_insert BEFORE INSERT ON operation_queue
        WHEN NEW.rules_origin_format=4 AND NOT EXISTS(
            SELECT 1 FROM rule_original_executions original
            JOIN rule_future_arrivals work ON work.execution_id=original.execution_id COLLATE BINARY
            JOIN rule_future_activations activation ON activation.id=work.activation_id COLLATE BINARY
            WHERE original.roster_format=4 AND original.state='pending' AND work.state=3 AND activation.phase=1
                AND work.content_witness IS NOT NULL AND work.raw_pointer_witness IS NOT NULL
                AND work.raw_mime_sha256 IS NOT NULL AND work.observed_list_id IS NOT NULL
                AND NEW.id='rules-'||original.execution_id||'-000-0000'
                AND NEW.account_id=activation.source_account_id COLLATE BINARY
                AND NEW.message_id=work.source_message_id COLLATE BINARY
                AND NEW.kind='Move')
        BEGIN SELECT RAISE(ABORT,'A future queue row requires its actual pending journal/work link.'); END;
        """;
    public static string BuildFutureRuleExecution119JournalSchema()
    {
        // Fixed trusted original source slices, not caller SQL or another parser.
        const string startText="CREATE TABLE rule_original_executions (";
        var start=RuleOriginalExecutionJournalMigrationSql.IndexOf(startText,StringComparison.Ordinal);
        var end=RuleOriginalExecutionJournalMigrationSql.IndexOf(") WITHOUT ROWID;",start,StringComparison.Ordinal);
        if(start<0 || end<start)throw new InvalidOperationException("The immutable original journal source changed.");
        var table=RuleOriginalExecutionJournalMigrationSql[start..(end+") WITHOUT ROWID;".Length)];
        var at=table.IndexOf("\n    CHECK(",StringComparison.Ordinal);
        if(at<0 || table.IndexOf("\n    CHECK(",at+1,StringComparison.Ordinal)>=0)
            throw new InvalidOperationException("The immutable original table constraint changed.");
        return table.Insert(at,"\n    roster_format INTEGER NOT NULL DEFAULT 1 CHECK(typeof(roster_format)='integer' AND roster_format IN (1,4)),");
    }

    public static string BuildFutureRuleExecution119RestoreSchema() =>
        MailFutureRoutingRestore118SchemaSql
            .Replace("source_catalog<=118","source_catalog<=119",StringComparison.Ordinal)
            .Replace("source_catalog BETWEEN 94 AND 118","source_catalog BETWEEN 94 AND 119",StringComparison.Ordinal)
            .Replace("source_catalog=118","source_catalog IN(118,119)",StringComparison.Ordinal);

    public static string BuildFutureRuleExecutionMigrationSql()
    {
        // Same original FK-ON transaction. Drop CHILDREN first and reconstruct
        // the SAME names; no rename/FK retargeting or in-transaction PRAGMA.
        string[] tables=["restore_import_items_v10","restore_import_quarantine_items_v10",
            "restore_import_item_observations_v10","restore_import_typed_identity_maps_v10"];
        var sql=new System.Text.StringBuilder();
        foreach(var table in tables)sql.Append("CREATE TABLE tapal_").Append(table).Append("_snapshot119 AS SELECT * FROM ").Append(table).AppendLine(";");
        foreach(var table in tables.Reverse())sql.Append("DROP TABLE ").Append(table).AppendLine(";");
        sql.AppendLine(BuildFutureRuleExecution119RestoreSchema());
        foreach(var table in tables)sql.Append("INSERT INTO ").Append(table).Append(" SELECT * FROM tapal_").Append(table).AppendLine("_snapshot119;");
        foreach(var table in tables.Reverse())sql.Append("DROP TABLE tapal_").Append(table).AppendLine("_snapshot119;");
        sql.AppendLine(FutureRuleExecutionMigrationSql);
        return sql.ToString();
    }

}
