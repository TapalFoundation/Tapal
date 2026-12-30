// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Runtime.ExceptionServices;
using Microsoft.Data.Sqlite;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    // Both original migration owners call this after exact121 qualification,
    // in the same FK-ON transaction and before any snapshot or destructive DDL.
    // An unknown external definition mentioning this role is held conservatively,
    // including a literal/comment mention. No unknown SQL is copied into a CLR
    // list, string or lexer, and a no-op ReserveOwned is never used as credit.
    private static async Task RequireSubscriptionCurrentActions122MigrationDependenciesAsync(
        SqliteConnection connection, SqliteTransaction transaction, CancellationToken token)
    {
        await RequireFuture119MigrationDependenciesAsync(connection, transaction, token).ConfigureAwait(false);
        await RequireSubscriptionQueue121DefinitionAsync(connection, transaction, token).ConfigureAwait(false);
        if (await ScalarAsync<long>(connection, """
            SELECT EXISTS(SELECT 1 FROM sqlite_schema child,pragma_foreign_key_list(child.name,'main') fk
                WHERE child.type='table' AND fk."table" COLLATE NOCASE='mail_cleaning_cohort_batches') OR
                EXISTS(SELECT 1 FROM sqlite_schema
                    WHERE tbl_name COLLATE NOCASE='mail_cleaning_cohort_batches' AND sql IS NOT NULL AND
                        NOT ((type='table' AND name COLLATE BINARY='mail_cleaning_cohort_batches') OR
                             (type='index' AND name COLLATE BINARY='mail_cleaning_cohort_batches_phase') OR
                             (type='trigger' AND name COLLATE BINARY IN('mail_cleaning_cohort_batch_range_guard',
                                 'mail_cleaning_cohort_batch_identity_immutable')))) OR
                EXISTS(SELECT 1 FROM sqlite_schema WHERE name COLLATE NOCASE IN(
                    'tapal_restore_import_items_v10_snapshot122',
                    'tapal_restore_import_quarantine_items_v10_snapshot122',
                    'tapal_restore_import_item_observations_v10_snapshot122',
                    'tapal_restore_import_typed_identity_maps_v10_snapshot122',
                    'tapal_mail_cleaning_cohort_batches_snapshot122')) OR
                EXISTS(SELECT 1 FROM sqlite_temp_schema WHERE name COLLATE NOCASE IN(
                    'schema_migrations','operation_queue','mail_cleaning_cohorts',
                    'mail_cleaning_cohort_members','mail_cleaning_cohort_batches',
                    'restore_import_items_v10','restore_import_quarantine_items_v10',
                    'restore_import_item_observations_v10','restore_import_typed_identity_maps_v10',
                    'tapal_restore_import_items_v10_snapshot122',
                    'tapal_restore_import_quarantine_items_v10_snapshot122',
                    'tapal_restore_import_item_observations_v10_snapshot122',
                    'tapal_restore_import_typed_identity_maps_v10_snapshot122',
                    'tapal_mail_cleaning_cohort_batches_snapshot122')) OR
                EXISTS(SELECT 1 FROM sqlite_schema
                    WHERE type IN('trigger','view') AND tbl_name COLLATE NOCASE!='mail_cleaning_cohort_batches' AND
                        CASE WHEN typeof(sql)!='text' OR length(CAST(sql AS BLOB)) NOT BETWEEN 1 AND 131072
                            THEN 1 ELSE instr(lower(sql),'mail_cleaning_cohort_batches') END!=0);
            """, token, transaction).ConfigureAwait(false) != 0) throw SelectedMigrationHeld();
        // The same original transaction qualifies real old counters/values and
        // target defaults before snapshots or DROP. This scalar is a refusal
        // prerequisite, not a native heap/disk reservation or repair permission.
        if (await ScalarAsync<long>(connection, SqliteSubscriptionCurrentActionCharges.MigrationCapacityPredicateSql,
            token, transaction).ConfigureAwait(false) != 1) throw SelectedMigrationHeld();
    }

    private static async Task RequireSubscriptionQueue121DefinitionAsync(SqliteConnection connection,
        SqliteTransaction transaction, CancellationToken token)
    {
        // A real finite logical admission for this one SQL/token/hash overlap.
        // It neither borrows a nonexistent source frame nor reserves native
        // heap/disk or funds the inherited selected-schema verifier.
        const int maximumCharacters = SelectedSchemaObjectSqlLimit;
        const int maximumEncodedBytes = 2 * maximumCharacters;
        var working = new MailCleaningCohortStorageAdmission(MailCleaningCohortStorageFormat.SelectedBudget);
        if (!working.Charge(workingBytes: checked(65536L + 64L * maximumCharacters + 4L * maximumEncodedBytes)))
            throw SelectedMigrationHeld();
        var encoding = (await ReadProviderFetchEncodingAsync(connection, transaction, token).ConfigureAwait(false)).CodePage switch
        {
            65001 => ProfileLogicalSqlTextEncoding.Utf8,
            1200 => ProfileLogicalSqlTextEncoding.Utf16LittleEndian,
            1201 => ProfileLogicalSqlTextEncoding.Utf16BigEndian,
            _ => throw SelectedMigrationHeld()
        };
        var source = new MicrosoftProfileSqlQuery(connection, transaction);
        ProfileSqlQueryCommand? command = null; ProfileSqlQueryReader? rows = null; Exception? first = null;
        try
        {
            command = source.CreateCommand("""
                SELECT CAST(sql AS BLOB), length(CAST(sql AS BLOB)),
                    CASE WHEN name COLLATE BINARY='operation_queue' AND type='table' AND
                        tbl_name COLLATE BINARY='operation_queue' AND typeof(sql)='text' THEN 1 ELSE 0 END
                FROM main.sqlite_schema WHERE name COLLATE NOCASE='operation_queue' LIMIT 2;
                """);
            rows = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
            if (!await rows.ReadAsync(token).ConfigureAwait(false) || rows.IsDBNull(1) || rows.GetInt64(2) != 1)
                throw SelectedMigrationHeld();
            var length = rows.GetInt64(1);
            if (length < 1 || length > maximumEncodedBytes) throw SelectedMigrationHeld();
            var sql = ReadProfileSqlBoundedText(source, rows, 0, length, maximumEncodedBytes, encoding, source.RecordBody);
            if (sql.Length > maximumCharacters ||
                ProfileSqlTokenSha(sql, source: source) != FutureRuleExecutionStorageFormat.QueueFingerprint ||
                await rows.ReadAsync(token).ConfigureAwait(false)) throw SelectedMigrationHeld();
        }
        catch (Exception error) { first = error; source.RecordBody(error); }
        finally
        {
            if (rows is not null) try { await rows.DisposeAsync().ConfigureAwait(false); } catch (Exception error) { first ??= error; }
            if (command is not null) try { await command.DisposeAsync().ConfigureAwait(false); } catch (Exception error) { first ??= error; }
        }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
    }

}
