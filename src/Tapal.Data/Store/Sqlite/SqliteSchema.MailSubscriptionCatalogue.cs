// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
namespace Tapal.Data.Store.Sqlite;

public static partial class SqliteSchema
{
    public const string MailSubscriptionCatalogueMigrationId = "0116_mail_subscription_catalogue";

    // User tracking choices and historical source observations only. There is
    // deliberately no FK to live messages/folders: deleting source mail must
    // not forget a user's saved list. Account terminal removal has its own
    // explicit deletion in the original all-account-data transaction.
    public const string MailSubscriptionCatalogueMigrationSql = """
        CREATE TABLE mail_subscription_entries (
            id TEXT NOT NULL PRIMARY KEY
                CHECK(typeof(id) = 'text' AND length(id) = 32 AND id NOT GLOB '*[^0-9a-f]*'
                    AND id <> '00000000000000000000000000000000'),
            account_id TEXT NOT NULL
                CHECK(typeof(account_id) = 'text' AND length(CAST(account_id AS BLOB)) BETWEEN 1 AND 4000
                    AND instr(account_id, char(0)) = 0),
            account_incarnation_id TEXT NOT NULL
                CHECK(typeof(account_incarnation_id) = 'text' AND length(account_incarnation_id) = 32
                    AND account_incarnation_id NOT GLOB '*[^0-9a-f]*'
                    AND account_incarnation_id <> '00000000000000000000000000000000'),
            list_id TEXT NOT NULL
                CHECK(typeof(list_id) = 'text' AND length(list_id) BETWEEN 1 AND 253
                    AND length(CAST(list_id AS BLOB)) BETWEEN 1 AND 1012 AND instr(list_id, char(0)) = 0),
            source_database_epoch TEXT NOT NULL
                CHECK(typeof(source_database_epoch) = 'text' AND length(source_database_epoch) = 32
                    AND source_database_epoch NOT GLOB '*[^0-9a-f]*'),
            source_message_id TEXT NOT NULL
                CHECK(typeof(source_message_id) = 'text' AND length(CAST(source_message_id AS BLOB)) BETWEEN 1 AND 4000
                    AND instr(source_message_id, char(0)) = 0),
            source_message_incarnation TEXT NOT NULL
                CHECK(typeof(source_message_incarnation) = 'text' AND length(source_message_incarnation) = 32
                    AND source_message_incarnation NOT GLOB '*[^0-9a-f]*'),
            source_folder_id TEXT NOT NULL
                CHECK(typeof(source_folder_id) = 'text' AND length(CAST(source_folder_id AS BLOB)) BETWEEN 1 AND 16384
                    AND instr(source_folder_id, char(0)) = 0),
            saved_at_utc TEXT NOT NULL
                CHECK(typeof(saved_at_utc) = 'text' AND length(saved_at_utc) BETWEEN 1 AND 33),
            observed_at_utc TEXT NOT NULL
                CHECK(typeof(observed_at_utc) = 'text' AND length(observed_at_utc) BETWEEN 1 AND 33),
            revision INTEGER NOT NULL
                CHECK(typeof(revision) = 'integer' AND revision > 0 AND revision < 9223372036854775807),
            UNIQUE(account_id, account_incarnation_id, list_id)
        );
        CREATE INDEX ix_mail_subscription_entries_saved
            ON mail_subscription_entries(saved_at_utc DESC, id COLLATE BINARY);
        """;

    public static string BuildMailSubscriptionCatalogueMigrationSql() =>
        MailSubscriptionCatalogueMigrationSql + "\n" + BuildMailSubscriptionRestoreCapacity116Migration();
}
