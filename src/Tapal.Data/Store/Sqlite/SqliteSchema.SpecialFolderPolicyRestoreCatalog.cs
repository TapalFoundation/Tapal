// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Text;

namespace Tapal.Data.Store.Sqlite;

public static partial class SqliteSchema
{
    // Reuse the exact predecessor definitions; only the bounded source catalog
    // changes. Historical migration111/112 outputs remain immutable.
    public static string BuildSpecialFolderPolicyRestoreCatalog113Schema() =>
        BuildReplyWatchRestoreCatalog112Schema()
            .Replace("<=112", "<=113", StringComparison.Ordinal)
            .Replace("BETWEEN 94 AND 112", "BETWEEN 94 AND 113", StringComparison.Ordinal);

    // The four-table internal foreign-key cohort is rebuilt under the original
    // FK-on migration transaction. Temporary copies never enter the selected
    // profile roster, and every original receipt row is copied unchanged.
    public static string BuildSpecialFolderPolicyRestoreCatalog113Migration()
    {
        string[] tables =
        [
            "restore_import_items_v10",
            "restore_import_quarantine_items_v10",
            "restore_import_item_observations_v10",
            "restore_import_typed_identity_maps_v10"
        ];
        var sql = new StringBuilder();
        foreach (var table in tables)
            sql.Append("CREATE TEMP TABLE tapal_").Append(table).Append("_snapshot113 AS SELECT * FROM ").Append(table).AppendLine(";");
        foreach (var table in tables.Reverse())
            sql.Append("DROP TABLE ").Append(table).AppendLine(";");
        sql.AppendLine(BuildSpecialFolderPolicyRestoreCatalog113Schema());
        foreach (var table in tables)
            sql.Append("INSERT INTO ").Append(table).Append(" SELECT * FROM tapal_").Append(table).AppendLine("_snapshot113;");
        foreach (var table in tables.Reverse())
            sql.Append("DROP TABLE temp.tapal_").Append(table).AppendLine("_snapshot113;");
        return sql.ToString();
    }
}
