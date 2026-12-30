// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Text;

namespace Tapal.Data.Store.Sqlite;

public static partial class SqliteSchema
{
    // Frozen SQL116 source value derived from the original envelope limit.
    // Future envelope changes require a new migration, never altered116 SQL.
    private const int MailSubscriptionRestore116MaximumManifestItems = 1_000_000;

    // SQL116 alone expands current restore coordinates. Historical schema
    // helpers remain literal; the envelope and retained input budget still
    // bound item counts before any target admission or writer factory.
    public static string BuildMailSubscriptionsRestoreCatalog116Schema() =>
        BuildImportanceRestoreCatalog115Schema()
            .Replace("<=115", "<=116", StringComparison.Ordinal)
            .Replace("BETWEEN 94 AND 115", "BETWEEN 94 AND 116", StringComparison.Ordinal)
            .Replace("source_table_ordinal<=127", "source_table_ordinal<=128", StringComparison.Ordinal)
            .Replace("source_table_ordinal BETWEEN 0 AND 127", "source_table_ordinal BETWEEN 0 AND 128", StringComparison.Ordinal)
            .Replace("known_table_id BETWEEN 0 AND 128", "known_table_id BETWEEN 0 AND 129", StringComparison.Ordinal)
            .Replace("manifest_ordinal<=128", "manifest_ordinal<=" + (MailSubscriptionRestore116MaximumManifestItems - 1).ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("manifest_ordinal BETWEEN 0 AND 128", "manifest_ordinal BETWEEN 0 AND " + (MailSubscriptionRestore116MaximumManifestItems - 1).ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);

    public static string BuildMailSubscriptionRestoreCapacity116Schema() =>
        SupportedRestoreAttemptsMigrationSql.Replace("manifest_items<=129",
            "manifest_items<=" + MailSubscriptionRestore116MaximumManifestItems.ToString(System.Globalization.CultureInfo.InvariantCulture),
            StringComparison.Ordinal) + "\n" +
        SupportedRestoreTypedJournalMigrationSql + "\n" +
        BuildSupportedRestoreCalendarSchema() + "\n" +
        BuildSupportedRestoreContactsSchema() + "\n" +
        BuildSupportedRestoreMailRootsSchema() + "\n" +
        BuildSupportedRestoreMailMessagesSchema() + "\n" +
        BuildSupportedRestoreLegacyMailSchema() + "\n" +
        BuildSupportedRestoreManifestIdentitySchema() + "\n" +
        BuildSupportedRestoreFilesCatalogSchema() + "\n" +
        BuildMailSubscriptionsRestoreCatalog116Schema();

    public static string BuildMailSubscriptionRestoreCapacity116Migration()
    {
        // Every FK into this parent belongs to this finite original ledger
        // family. Preserve complete rows before retiring children, then their
        // parent. Snapshots stay in the same encrypted main database; no
        // temporary-file plaintext or separate storage owner is introduced.
        // Recreate parent-before-child under the existing FK-enabled
        // migration transaction. No imported row resumes an attempt.
        string[] tables =
        [
            "restore_import_attempts",
            "restore_import_items",
            "restore_import_identity_maps",
            "restore_import_quarantine_items",
            "restore_import_item_observations_v2",
            "restore_import_typed_identity_maps",
            "restore_import_item_observations_v3",
            "restore_import_typed_identity_maps_v3",
            "restore_import_item_observations_v4",
            "restore_import_typed_identity_maps_v4",
            "restore_import_item_observations_v5",
            "restore_import_typed_identity_maps_v5",
            "restore_import_item_observations_v6",
            "restore_import_typed_identity_maps_v6",
            "restore_import_item_observations_v7",
            "restore_import_typed_identity_maps_v7",
            "restore_import_items_v8",
            "restore_import_quarantine_items_v8",
            "restore_import_item_observations_v8",
            "restore_import_typed_identity_maps_v8",
            "restore_import_items_v9",
            "restore_import_quarantine_items_v9",
            "restore_import_item_observations_v9",
            "restore_import_typed_identity_maps_v9",
            "restore_import_items_v10",
            "restore_import_quarantine_items_v10",
            "restore_import_item_observations_v10",
            "restore_import_typed_identity_maps_v10",
        ];
        var sql = new StringBuilder();
        foreach (var table in tables)
            sql.Append("CREATE TABLE tapal_").Append(table).Append("_snapshot116 AS SELECT * FROM ").Append(table).AppendLine(";");
        foreach (var table in tables.Reverse())
            sql.Append("DROP TABLE ").Append(table).AppendLine(";");
        sql.AppendLine(BuildMailSubscriptionRestoreCapacity116Schema());
        foreach (var table in tables)
            sql.Append("INSERT INTO ").Append(table).Append(" SELECT * FROM tapal_").Append(table).AppendLine("_snapshot116;");
        foreach (var table in tables.Reverse())
            sql.Append("DROP TABLE tapal_").Append(table).AppendLine("_snapshot116;");
        return sql.ToString();
    }
}
