// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Text;

namespace Tapal.Data.Store.Sqlite;

public static partial class SqliteSchema
{
    public const string MailSubscriptionUserMarksMigrationId = "0117_mail_subscription_user_marks";
    private const string MailSubscriptionUserMarkColumnsSql = """
            user_mark_state INTEGER,
            user_marked_at_utc TEXT,
            user_mark_account_id TEXT,
            user_mark_database_epoch TEXT,
            CHECK (
                (user_mark_state IS NULL AND user_marked_at_utc IS NULL
                    AND user_mark_account_id IS NULL AND user_mark_database_epoch IS NULL)
                OR
                (typeof(user_mark_state)='integer' AND user_mark_state BETWEEN 0 AND 4
                    AND typeof(user_marked_at_utc)='text' AND length(user_marked_at_utc) BETWEEN 1 AND 33
                    AND typeof(user_mark_account_id)='text'
                    AND length(CAST(user_mark_account_id AS BLOB)) BETWEEN 1 AND 4000
                    AND instr(user_mark_account_id,char(0))=0
                    AND typeof(user_mark_database_epoch)='text' AND length(user_mark_database_epoch)=32
                    AND user_mark_database_epoch NOT GLOB '*[^0-9a-f]*')
            ),
        """;

    public const string MailSubscriptionUserMarkIndexSql = """
        CREATE INDEX ix_mail_subscription_entries_user_mark_saved
            ON mail_subscription_entries(COALESCE(user_mark_state,0), saved_at_utc DESC, id COLLATE BINARY);
        """;

    public static string BuildMailSubscriptionUserMark117Schema() =>
        MailSubscriptionCatalogueMigrationSql.Replace("\n    UNIQUE(account_id, account_incarnation_id, list_id)",
            "\n" + MailSubscriptionUserMarkColumnsSql + "\n    UNIQUE(account_id, account_incarnation_id, list_id)",
            StringComparison.Ordinal) + "\n" + MailSubscriptionUserMarkIndexSql;

    public static string BuildMailSubscriptionUserMarkRestore117Schema() =>
        BuildMailSubscriptionsRestoreCatalog116Schema()
            .Replace("<=116", "<=117", StringComparison.Ordinal)
            .Replace("BETWEEN 94 AND 116", "BETWEEN 94 AND 117", StringComparison.Ordinal);

    public static string BuildMailSubscriptionUserMarkCapacity117Schema() =>
        BuildMailSubscriptionRestoreCapacity116Schema().Replace(BuildMailSubscriptionsRestoreCatalog116Schema(),
            BuildMailSubscriptionUserMarkRestore117Schema(), StringComparison.Ordinal);

    public static string BuildMailSubscriptionUserMarksMigrationSql()
    {
        // Only the one catalogue and FK-closed current v10 ledgers change.
        // The original transaction owns all snapshots in the same main DB;
        // imported history never supplies a writer or resumes an old attempt.
        var sql = new StringBuilder();
        sql.AppendLine("CREATE TABLE tapal_mail_subscription_entries_snapshot117 AS SELECT * FROM mail_subscription_entries;");
        sql.AppendLine("DROP TABLE mail_subscription_entries;");
        sql.AppendLine(BuildMailSubscriptionUserMark117Schema());
        sql.AppendLine("INSERT INTO mail_subscription_entries(id,account_id,account_incarnation_id,list_id,source_database_epoch,source_message_id,source_message_incarnation,source_folder_id,saved_at_utc,observed_at_utc,revision) SELECT id,account_id,account_incarnation_id,list_id,source_database_epoch,source_message_id,source_message_incarnation,source_folder_id,saved_at_utc,observed_at_utc,revision FROM tapal_mail_subscription_entries_snapshot117;");
        sql.AppendLine("DROP TABLE tapal_mail_subscription_entries_snapshot117;");
        string[] tables =
        [
            "restore_import_items_v10",
            "restore_import_quarantine_items_v10",
            "restore_import_item_observations_v10",
            "restore_import_typed_identity_maps_v10",
        ];
        foreach (var table in tables)
            sql.Append("CREATE TABLE tapal_").Append(table).Append("_snapshot117 AS SELECT * FROM ").Append(table).AppendLine(";");
        foreach (var table in tables.Reverse()) sql.Append("DROP TABLE ").Append(table).AppendLine(";");
        sql.AppendLine(BuildMailSubscriptionUserMarkRestore117Schema());
        foreach (var table in tables)
            sql.Append("INSERT INTO ").Append(table).Append(" SELECT * FROM tapal_").Append(table).AppendLine("_snapshot117;");
        foreach (var table in tables.Reverse()) sql.Append("DROP TABLE tapal_").Append(table).AppendLine("_snapshot117;");
        return sql.ToString();
    }
}
