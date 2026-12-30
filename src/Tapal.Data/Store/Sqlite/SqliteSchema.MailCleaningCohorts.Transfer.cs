// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

namespace Tapal.Data.Store.Sqlite;

public static partial class SqliteSchema
{
    public static string BuildMailCleaningCohorts121RestoreSchema() => BuildMimeCleaning120RestoreSchema()
        .Replace("source_catalog<=120", "source_catalog<=121", StringComparison.Ordinal)
        .Replace("source_catalog BETWEEN 94 AND 120", "source_catalog BETWEEN 94 AND 121", StringComparison.Ordinal)
        .Replace("source_table_ordinal<=130", "source_table_ordinal<=133", StringComparison.Ordinal)
        .Replace("source_table_ordinal BETWEEN 0 AND 130", "source_table_ordinal BETWEEN 0 AND 133", StringComparison.Ordinal)
        .Replace("known_table_id BETWEEN 0 AND 131", "known_table_id BETWEEN 0 AND 134", StringComparison.Ordinal)
        .Replace("CHECK(source_table_ordinal IS NULL OR source_table_ordinal<=128 OR (source_catalog IS NOT NULL AND source_catalog IN(118,119,120)))", "CHECK(source_table_ordinal IS NULL OR source_table_ordinal<=128 OR (source_catalog IN(118,119,120) AND source_table_ordinal<=130) OR source_catalog=121)", StringComparison.Ordinal)
        .Replace("CHECK((source_catalog<=117 AND source_table_ordinal<=128 AND known_table_id<=129) OR (source_catalog IN(118,119,120) AND ((known_table_id<=129 AND source_table_ordinal<=128) OR (known_table_id=130 AND source_table_ordinal=129) OR (known_table_id=131 AND source_table_ordinal=130))))", "CHECK((source_catalog<=117 AND source_table_ordinal<=128 AND known_table_id<=129) OR (source_catalog IN(118,119,120,121) AND ((known_table_id<=129 AND source_table_ordinal<=128) OR (known_table_id=130 AND source_table_ordinal=129) OR (known_table_id=131 AND source_table_ordinal=130))) OR (source_catalog=121 AND known_table_id BETWEEN 132 AND 134 AND source_table_ordinal=known_table_id-1))", StringComparison.Ordinal)
        .Replace("kind BETWEEN 1 AND 11", "kind BETWEEN 1 AND 12", StringComparison.Ordinal)
        .Replace("kind IN (8,9,10,11)", "kind IN (8,9,10,11,12)", StringComparison.Ordinal)
        .Replace("kind IN (9,10,11)", "kind IN (9,10,11,12)", StringComparison.Ordinal)
        .Replace("CHECK((source_catalog<=117 AND source_table_ordinal<=128 AND known_table_id<=129 AND kind<=10) OR (source_catalog IN(118,119,120) AND ((kind<=10 AND known_table_id<=129 AND source_table_ordinal<=128) OR (kind=11 AND known_table_id=130 AND source_table_ordinal=129))))", "CHECK((source_catalog<=117 AND source_table_ordinal<=128 AND known_table_id<=129 AND kind<=10) OR (source_catalog IN(118,119,120,121) AND ((kind<=10 AND known_table_id<=129 AND source_table_ordinal<=128) OR (kind=11 AND known_table_id=130 AND source_table_ordinal=129))) OR (kind=12 AND source_catalog=121 AND known_table_id=132 AND source_table_ordinal=131))", StringComparison.Ordinal)
        .Replace("kind=11 AND source_catalog IN(118,119,120) AND known_table_id=130 AND source_table_ordinal=129", "((kind=11 AND source_catalog IN(118,119,120,121) AND known_table_id=130 AND source_table_ordinal=129) OR (kind=12 AND source_catalog=121 AND known_table_id=132 AND source_table_ordinal=131))", StringComparison.Ordinal)
        .Replace("kind=11 AND length(original_id)=32", "kind IN (11,12) AND length(original_id)=32", StringComparison.Ordinal)
        .Replace("kind=11 AND target_lifetime_state='Unavailable'", "kind IN (11,12) AND target_lifetime_state='Unavailable'", StringComparison.Ordinal)
        .Replace("kind NOT IN (9,10,11)", "kind NOT IN (9,10,11,12)", StringComparison.Ordinal);

    public static string BuildMailCleaningCohortsMigrationSql()
    {
        // Same original FK-ON transaction. Retain rows, retire children first,
        // recreate exact names, then restore all prior rows before new roles.
        var sql = new System.Text.StringBuilder();
        AppendOriginalRestoreLedgerReplacementSql(sql, BuildMailCleaningCohorts121RestoreSchema(), "121");
        sql.AppendLine(BuildMailCleaningCohorts121TableSchema());
        return sql.ToString();
    }

    // The same original FK-ON four-ledger replacement is shared by closed
    // catalog successors. The literal suffix preserves each prior SQL receipt.
    private static void AppendOriginalRestoreLedgerReplacementSql(
        System.Text.StringBuilder sql, string restoreSchema, string snapshotSuffix)
    {
        string[] tables = ["restore_import_items_v10", "restore_import_quarantine_items_v10",
            "restore_import_item_observations_v10", "restore_import_typed_identity_maps_v10"];
        foreach (var table in tables) sql.Append("CREATE TABLE tapal_").Append(table).Append("_snapshot").Append(snapshotSuffix).Append(" AS SELECT * FROM ").Append(table).AppendLine(";");
        foreach (var table in tables.Reverse()) sql.Append("DROP TABLE ").Append(table).AppendLine(";");
        sql.AppendLine(restoreSchema);
        foreach (var table in tables) sql.Append("INSERT INTO ").Append(table).Append(" SELECT * FROM tapal_").Append(table).Append("_snapshot").Append(snapshotSuffix).AppendLine(";");
        foreach (var table in tables.Reverse()) sql.Append("DROP TABLE tapal_").Append(table).Append("_snapshot").Append(snapshotSuffix).AppendLine(";");
    }
}
