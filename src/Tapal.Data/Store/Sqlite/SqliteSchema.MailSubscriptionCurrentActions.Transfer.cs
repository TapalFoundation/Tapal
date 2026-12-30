// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

namespace Tapal.Data.Store.Sqlite;

public static partial class SqliteSchema
{
    // SQL122 keeps the original four v10 roles and kind12 identity map. Only
    // the selected source prefix is extended; earlier source cases stay literal.
    public static string BuildMailSubscriptionCurrentActions122RestoreSchema() => BuildMailCleaningCohorts121RestoreSchema()
        .Replace("source_catalog<=121", "source_catalog<=122", StringComparison.Ordinal)
        .Replace("source_catalog BETWEEN 94 AND 121", "source_catalog BETWEEN 94 AND 122", StringComparison.Ordinal)
        .Replace("source_catalog IN(118,119,120,121)", "source_catalog IN(118,119,120,121,122)", StringComparison.Ordinal)
        .Replace("source_catalog=121", "source_catalog IN(121,122)", StringComparison.Ordinal);

    public static string BuildMailSubscriptionCurrentActionsMigrationSql()
    {
        var sql = new System.Text.StringBuilder();
        AppendOriginalRestoreLedgerReplacementSql(sql, BuildMailSubscriptionCurrentActions122RestoreSchema(), "122");
        sql.AppendLine(BuildMailSubscriptionCurrentActions122MigrationSql());
        return sql.ToString();
    }

    // Exact expected final definitions for the original selected verifier.
    // These fixed trusted slices share the actual migration column source;
    // this emitter is never a migration executor or caller-SQL parser.
    public static string BuildMailSubscriptionCurrentActions122TableSchema()
    {
        var sql = BuildMailCleaningCohorts121TableSchema();
        foreach (var role in new[] { "mail_cleaning_cohorts", "mail_cleaning_cohort_members" })
        {
            var original = OriginalSubscriptionChildObject("CREATE TABLE " + role + " (", ") WITHOUT ROWID;");
            var marker = role == "mail_cleaning_cohorts" ? "\n    CHECK(eligible_count" : "\n    PRIMARY KEY(";
            var expectedColumns = role == "mail_cleaning_cohorts" ? 2 : 14;
            sql = ReplaceSubscriptionOnce(sql, original, SubscriptionCurrentActionExpectedTable(original, role, marker, expectedColumns));
        }
        var oldChild = OriginalSubscriptionChildObject("CREATE TABLE mail_cleaning_cohort_batches (", ") WITHOUT ROWID;");
        sql = ReplaceSubscriptionOnce(sql, oldChild, BuildMailSubscriptionCurrentActions122BatchesTableSchema());
        var oldGuard = OriginalSubscriptionChildObject("CREATE TRIGGER mail_cleaning_cohort_batch_identity_immutable", "END;");
        sql = ReplaceSubscriptionOnce(sql, oldGuard, BuildMailSubscriptionCurrentActions122BatchIdentityTriggerSql());
        const string firstGuard = "CREATE TRIGGER mail_subscription_current_actions_parent_guard";
        var evolution = MailSubscriptionCurrentActions122EvolutionSql;
        var start = evolution.IndexOf(firstGuard, StringComparison.Ordinal);
        if (start < 0 || evolution.IndexOf(firstGuard, start + firstGuard.Length, StringComparison.Ordinal) >= 0)
            throw new InvalidOperationException("The compiled subscription guard source changed.");
        return sql + "\n" + evolution[start..];
    }

    private static string SubscriptionCurrentActionExpectedTable(string original, string role, string marker, int expectedColumns)
    {
        // Closed compiled roles only. No incoming identifier or SQL reaches
        // these native-ADD-shaped source fragments.
        if (role is not ("mail_cleaning_cohorts" or "mail_cleaning_cohort_members"))
            throw new InvalidOperationException("The compiled subscription role changed.");
        var evolution = MailSubscriptionCurrentActions122EvolutionSql;
        var prefix = "ALTER TABLE " + role + " ADD COLUMN ";
        var columns = new System.Text.StringBuilder(); var cursor = 0; var count = 0;
        while (true)
        {
            var start = evolution.IndexOf(prefix, cursor, StringComparison.Ordinal);
            if (start < 0) break;
            start += prefix.Length;
            var end = evolution.IndexOf(';', start);
            if (end < start) throw new InvalidOperationException("The compiled subscription column source changed.");
            columns.Append('\n').Append(evolution, start, end - start).Append(',');
            cursor = end + 1; count++;
        }
        if (count != expectedColumns) throw new InvalidOperationException("The compiled subscription column count changed.");
        return ReplaceSubscriptionOnce(original, marker, columns.ToString() + marker);
    }

}
