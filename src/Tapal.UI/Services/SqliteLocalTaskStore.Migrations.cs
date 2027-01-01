// SPDX-License-Identifier: Apache-2.0
// Copyright (c) 2026 Tapal Foundation contributors.

using System.Data;
using System.Data.Common;
using System.Globalization;
using Innvt.Framework.Abstractions.Lifecycle;
using Innvt.Framework.Core.Recovery;
using Microsoft.Data.Sqlite;
using Tapal.Core.Domain;
using Tapal.Data.Store;

namespace Tapal.App.Services;

public sealed partial class SqliteLocalTaskStore
{
    public const int CurrentTaskMigrationVersion = 6;

    internal Func<int, Exception?>? BeforeTaskMigrationTestHook { get; set; }

    public InnvtDatabaseMigrationReport? LastMigrationReport { get; private set; }

    private sealed record TaskSchemaMigration(
        int TargetVersion,
        string Name,
        string Description,
        string ChecksumSource,
        Func<SqliteConnection, SqliteTransaction, CancellationToken, ValueTask> ApplyDelegate)
        : IInnvtDatabaseMigration
    {
        public string ChecksumSha384 { get; } =
            InnvtSqlMigration.ComputeSha384Hex(TargetVersion, Name, ChecksumSource);

        public async ValueTask ApplyAsync(
            DbConnection connection,
            DbTransaction transaction,
            CancellationToken cancellationToken)
        {
            try
            {
                await ApplyDelegate((SqliteConnection)connection, (SqliteTransaction)transaction, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException(
                    $"Task schema migration v{TargetVersion} ({Name}) failed: {ex.Message}",
                    ex);
            }
        }
    }

    private IReadOnlyList<IInnvtDatabaseMigration> BuildOrderedTaskMigrations() =>
    [
        new TaskSchemaMigration(
            1,
            "0001_local_tasks_core",
            "Create initial local task tables, indexes, and FTS5 table.",
            "v1:" + InitialTaskSchemaStatement(),
            async (conn, tx, ct) =>
            {
                await ExecuteSqlInTransactionAsync(conn, tx, TaskTableCreateStatement("local_task_metadata", TaskMetadataColumns), 1, ct).ConfigureAwait(false);
                await ExecuteSqlInTransactionAsync(conn, tx, TaskTableCreateStatement("local_task_lists", TaskListColumns), 1, ct).ConfigureAwait(false);
                await ExecuteSqlInTransactionAsync(conn, tx, TaskListNameIndex.CreateStatement, 1, ct).ConfigureAwait(false);
                await ExecuteSqlInTransactionAsync(
                    conn,
                    tx,
                    TaskTableCreateStatement(
                        "local_tasks",
                        TaskStartupBaseColumns.Concat(new[] { ReminderVersionColumn, CreationOperationColumn, SourceAccountIncarnationColumn, SourceMessageIncarnationColumn })),
                    1,
                    ct).ConfigureAwait(false);
                await ExecuteSqlInTransactionAsync(conn, tx, TaskActiveDueIndex.CreateStatement, 1, ct).ConfigureAwait(false);
                await ExecuteSqlInTransactionAsync(conn, tx, TaskPendingReminderIndex.CreateStatement, 1, ct).ConfigureAwait(false);
                await ExecuteSqlInTransactionAsync(conn, tx, TaskNativeReminderIndex.CreateStatement, 1, ct).ConfigureAwait(false);
                await ExecuteSqlInTransactionAsync(conn, tx, TaskFtsCreateStatement, 1, ct).ConfigureAwait(false);
            }),

        new TaskSchemaMigration(
            2,
            "0002_local_tasks_reminder_and_creation",
            "Add reminder_version, creation_operation_id, and creation operation unique index.",
            "v2:reminder_version+creation_operation_id",
            async (conn, tx, ct) =>
            {
                ThrowIfTestHookRequested(2);
                var cols = await ReadLocalTaskColumnsInTxAsync(conn, tx, ct).ConfigureAwait(false);
                if (!cols.Contains("reminder_version"))
                {
                    await ExecuteSqlInTransactionAsync(conn, tx, ReminderVersionColumn.AddStatement, 2, ct).ConfigureAwait(false);
                }

                if (!cols.Contains("creation_operation_id"))
                {
                    await ExecuteSqlInTransactionAsync(conn, tx, CreationOperationColumn.AddStatement, 2, ct).ConfigureAwait(false);
                }

                await ExecuteSqlInTransactionAsync(conn, tx, TaskCreationOperationIndex.CreateStatement, 2, ct).ConfigureAwait(false);
            }),

        new TaskSchemaMigration(
            3,
            "0003_local_tasks_incarnation_identity",
            "Add task_incarnation column, initialize lifetime allocator metadata, and create unique incarnation index.",
            "v3:task_incarnation+lifetime_allocator",
            async (conn, tx, ct) =>
            {
                ThrowIfTestHookRequested(3);
                var cols = await ReadLocalTaskColumnsInTxAsync(conn, tx, ct).ConfigureAwait(false);
                if (!cols.Contains("task_incarnation"))
                {
                    await ExecuteSqlInTransactionAsync(conn, tx, TaskIncarnationColumn.AddStatement, 3, ct).ConfigureAwait(false);
                }

                await EnsureTaskIdentityMetadataInTxAsync(conn, tx, ct).ConfigureAwait(false);
                await ExecuteSqlInTransactionAsync(conn, tx, TaskIncarnationIndex.CreateStatement, 3, ct).ConfigureAwait(false);
            }),

        new TaskSchemaMigration(
            4,
            "0004_local_tasks_source_incarnations",
            "Add source account and message incarnation lineage columns.",
            "v4:source_account_incarnation_id+source_message_local_incarnation_token",
            async (conn, tx, ct) =>
            {
                ThrowIfTestHookRequested(4);
                var cols = await ReadLocalTaskColumnsInTxAsync(conn, tx, ct).ConfigureAwait(false);
                if (!cols.Contains("source_account_incarnation_id"))
                {
                    await ExecuteSqlInTransactionAsync(conn, tx, SourceAccountIncarnationColumn.AddStatement, 4, ct).ConfigureAwait(false);
                }

                if (!cols.Contains("source_message_local_incarnation_token"))
                {
                    await ExecuteSqlInTransactionAsync(conn, tx, SourceMessageIncarnationColumn.AddStatement, 4, ct).ConfigureAwait(false);
                }
            }),

        new TaskSchemaMigration(
            5,
            "0005_local_tasks_priority_and_lists",
            "Add priority and list_id columns to local_tasks.",
            "v5:priority+list_id",
            async (conn, tx, ct) =>
            {
                ThrowIfTestHookRequested(5);
                var cols = await ReadLocalTaskColumnsInTxAsync(conn, tx, ct).ConfigureAwait(false);
                if (!cols.Contains("priority"))
                {
                    await ExecuteSqlInTransactionAsync(conn, tx, PriorityColumn.AddStatement, 5, ct).ConfigureAwait(false);
                }

                if (!cols.Contains("list_id"))
                {
                    await ExecuteSqlInTransactionAsync(conn, tx, ListIdColumn.AddStatement, 5, ct).ConfigureAwait(false);
                }
            }),

        new TaskSchemaMigration(
            6,
            "0006_local_tasks_wave35_ledger_sync",
            "Ensure all local task indexes and Wave 35 migration ledger parity.",
            "v6:wave35_ledger_sync",
            async (conn, tx, ct) =>
            {
                ThrowIfTestHookRequested(6);
                await ExecuteSqlInTransactionAsync(conn, tx, TaskCreationOperationIndex.CreateStatement, 6, ct).ConfigureAwait(false);
                await ExecuteSqlInTransactionAsync(conn, tx, TaskIncarnationIndex.CreateStatement, 6, ct).ConfigureAwait(false);
                await ExecuteSqlInTransactionAsync(conn, tx, TaskActiveDueIndex.CreateStatement, 6, ct).ConfigureAwait(false);
                await ExecuteSqlInTransactionAsync(conn, tx, TaskPendingReminderIndex.CreateStatement, 6, ct).ConfigureAwait(false);
                await ExecuteSqlInTransactionAsync(conn, tx, TaskNativeReminderIndex.CreateStatement, 6, ct).ConfigureAwait(false);
            }),
    ];

    private void ThrowIfTestHookRequested(int targetVersion)
    {
        if (BeforeTaskMigrationTestHook?.Invoke(targetVersion) is { } injected)
        {
            throw injected;
        }
    }

    private async Task ApplyLegacyColumnAdditionsAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        var cols = await ReadLocalTaskColumnsAsync(connection, transaction: null, cancellationToken).ConfigureAwait(false);
        if (!cols.Contains("reminder_version"))
        {
            await ExecuteSimpleSqlAsync(connection, null, ReminderVersionColumn.AddStatement, cancellationToken).ConfigureAwait(false);
        }

        if (!cols.Contains("creation_operation_id"))
        {
            await ExecuteSimpleSqlAsync(connection, null, CreationOperationColumn.AddStatement, cancellationToken).ConfigureAwait(false);
        }

        await EnsureTaskIdentitySchemaAsync(connection, cols.Contains("task_incarnation"), cancellationToken).ConfigureAwait(false);

        if (!cols.Contains("source_account_incarnation_id"))
        {
            await ExecuteSimpleSqlAsync(connection, null, SourceAccountIncarnationColumn.AddStatement, cancellationToken).ConfigureAwait(false);
        }

        if (!cols.Contains("source_message_local_incarnation_token"))
        {
            await ExecuteSimpleSqlAsync(connection, null, SourceMessageIncarnationColumn.AddStatement, cancellationToken).ConfigureAwait(false);
        }

        if (!cols.Contains("priority"))
        {
            await ExecuteSimpleSqlAsync(connection, null, PriorityColumn.AddStatement, cancellationToken).ConfigureAwait(false);
        }

        if (!cols.Contains("list_id"))
        {
            await ExecuteSimpleSqlAsync(connection, null, ListIdColumn.AddStatement, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task RunWave35TaskMigrationsAsync(
        SqliteConnection connection,
        string? resolvedEncryptionKey,
        bool existingDatabase,
        CancellationToken cancellationToken)
    {
        void OnStateChange(object? _, StateChangeEventArgs args)
        {
            if (args.CurrentState != ConnectionState.Open)
            {
                return;
            }

            ReattachConnectionStateSynchronously(connection, resolvedEncryptionKey);
        }

        connection.StateChange += OnStateChange;
        try
        {
            var options = new InnvtDatabaseMigrationOptions
            {
                ApplicationId = "com.tapal.app",
                CurrentAppVersion = ProductionDefaults.CurrentProductVersion,
                DatabaseFilePath = databasePath,
                MaxRetainedSnapshots = 3,
                DeleteTemporarySnapshotAfterVerifiedSuccess = true,
                RequireIntegrityCheckBeforeAndAfter = existingDatabase,
                LegacyBaselineVersionProbeAsync = ProbeLegacyTaskBaselineVersionAsync,
                PrepareDatabaseFileReplacementAsync = _ =>
                {
                    SqliteConnection.ClearAllPools();
                    return ValueTask.CompletedTask;
                },
            };

            var runner = new InnvtDatabaseMigrationRunner();
            var report = await runner.MigrateAsync(
                connection,
                options,
                BuildOrderedTaskMigrations(),
                cancellationToken).ConfigureAwait(false);

            LastMigrationReport = report;

            switch (report.Outcome)
            {
                case InnvtMigrationOutcome.UpToDate:
                case InnvtMigrationOutcome.Migrated:
                    if (connection.State != ConnectionState.Open)
                    {
                        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
                    }

                    return;

                case InnvtMigrationOutcome.DowngradeDetected:
                    throw new LocalStoreFailureException(
                        LocalStoreFailureKind.DowngradeRequired,
                        "This local task database was saved by a newer version of Tapal.",
                        "Install the latest version of Tapal to open your tasks without losing any items.",
                        new InvalidOperationException(report.DiagnosticMessage ?? "Task database schema is newer than supported."))
                    {
                        IsDowngradeRequired = true,
                    };

                case InnvtMigrationOutcome.RestoredPreMigrationSnapshotAfterFailure:
                    throw new LocalStoreFailureException(
                        LocalStoreFailureKind.MigrationFailedRestored,
                        "A task database update could not finish cleanly, so Tapal automatically restored your pre-update snapshot with zero data loss.",
                        "Try opening Tapal again or review technical details.",
                        new InvalidOperationException(report.DiagnosticMessage ?? "Task database update failed and pre-update snapshot was restored."));

                case InnvtMigrationOutcome.IntegrityCheckFailedBeforeMigration:
                    throw LocalStoreFailures.Corrupt(new InvalidDataException(
                        report.DiagnosticMessage ?? "The local task database failed its pre-update integrity check."));

                default:
                    throw new InvalidDataException(report.DiagnosticMessage ?? "The local task database migration failed.");
            }
        }
        finally
        {
            connection.StateChange -= OnStateChange;
        }
    }

    private void ReattachConnectionStateSynchronously(SqliteConnection connection, string? encryptionKey)
    {
        connection.CreateCollation(
            "TAPAL_TASK_ID_NOCASE",
            static (left, right) => string.Compare(left, right, StringComparison.OrdinalIgnoreCase));
        connection.CreateCollation(
            "TAPAL_TASK_ORDINAL",
            static (left, right) => string.Compare(left, right, StringComparison.Ordinal));
        connection.CreateFunction<string?, string?, bool>(
            "tapal_task_contains_ordinal_nocase",
            static (haystack, needle) => haystack is not null && needle is not null &&
                                         haystack.Contains(needle, StringComparison.OrdinalIgnoreCase),
            isDeterministic: true);

        if (encryptAtRest)
        {
            using var keyCommand = connection.CreateCommand();
            keyCommand.CommandText = $"PRAGMA key = '{encryptionKey!.Replace("'", "''", StringComparison.Ordinal)}';";
            keyCommand.ExecuteNonQuery();

            using var verifyCommand = connection.CreateCommand();
            verifyCommand.CommandText = "PRAGMA cipher_version;";
            var cipherVersion = Convert.ToString(verifyCommand.ExecuteScalar(), CultureInfo.InvariantCulture);
            if (string.IsNullOrWhiteSpace(cipherVersion))
            {
                throw new InvalidOperationException(
                    "Encrypted local tasks require SQLCipher. Refusing to open an unencrypted production task store.");
            }
        }

        using var settings = connection.CreateCommand();
        settings.CommandText = "PRAGMA foreign_keys = ON; PRAGMA busy_timeout = 10000; PRAGMA journal_mode = WAL; PRAGMA synchronous = NORMAL;";
        settings.ExecuteNonQuery();
    }

    private static async ValueTask<int> ProbeLegacyTaskBaselineVersionAsync(DbConnection connection, CancellationToken cancellationToken)
    {
        var sqlite = (SqliteConnection)connection;
        await using (var verCmd = sqlite.CreateCommand())
        {
            verCmd.CommandText = "PRAGMA user_version;";
            var scalar = await verCmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            var userVersion = scalar is null or DBNull ? 0 : Convert.ToInt32(scalar, CultureInfo.InvariantCulture);
            if (userVersion > CurrentTaskMigrationVersion)
            {
                return userVersion;
            }
        }

        await using (var existsCmd = sqlite.CreateCommand())
        {
            existsCmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'local_tasks';";
            if (Convert.ToInt64(await existsCmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture) == 0)
            {
                return 0;
            }
        }

        var cols = await ReadLocalTaskColumnsInTxAsync(sqlite, null, cancellationToken).ConfigureAwait(false);
        var hasCreationIdx = await IndexExistsAsync(sqlite, TaskCreationOperationIndex.Name, cancellationToken).ConfigureAwait(false);
        if (!cols.Contains("reminder_version") || !cols.Contains("creation_operation_id") || !hasCreationIdx)
        {
            return 1;
        }

        var hasIncarnationIdx = await IndexExistsAsync(sqlite, TaskIncarnationIndex.Name, cancellationToken).ConfigureAwait(false);
        var allocatorCount = await CountAllocatorKeysAsync(sqlite, cancellationToken).ConfigureAwait(false);
        if (!cols.Contains("task_incarnation") || !hasIncarnationIdx || allocatorCount != 2)
        {
            return 2;
        }

        if (!cols.Contains("source_account_incarnation_id") || !cols.Contains("source_message_local_incarnation_token"))
        {
            return 3;
        }

        if (!cols.Contains("priority") || !cols.Contains("list_id"))
        {
            return 4;
        }

        return 5;
    }

    private async Task ExecuteSqlInTransactionAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string sql,
        int migrationVersion,
        CancellationToken cancellationToken)
    {
        ThrowIfTestHookRequested(migrationVersion);
        await ExecuteSimpleSqlAsync(connection, transaction, sql, cancellationToken).ConfigureAwait(false);
    }

    private static async Task ExecuteSimpleSqlAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        string sql,
        CancellationToken cancellationToken)
    {
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<HashSet<string>> ReadLocalTaskColumnsInTxAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        CancellationToken cancellationToken)
    {
        var cols = new HashSet<string>(StringComparer.Ordinal);
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = "PRAGMA table_info(local_tasks);";
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            cols.Add(reader.GetString(1));
        }

        return cols;
    }

    private static Task<HashSet<string>> ReadLocalTaskColumnsAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        CancellationToken cancellationToken) =>
        ReadLocalTaskColumnsInTxAsync(connection, transaction, cancellationToken);

    private static async Task EnsureTaskIdentityMetadataInTxAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken cancellationToken)
    {
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.Parameters.AddWithValue("$storeKey", LocalTaskIdentityState.StoreMetadataKey);
        cmd.Parameters.AddWithValue("$counterKey", LocalTaskIdentityState.CounterMetadataKey);
        cmd.CommandText = "SELECT COUNT(*) FROM local_task_metadata WHERE key IN ($storeKey, $counterKey);";
        var present = Convert.ToInt64(await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture);
        if (present == 0)
        {
            cmd.CommandText = "SELECT (SELECT COUNT(*) FROM local_tasks WHERE task_incarnation IS NOT NULL) + (SELECT COUNT(*) FROM local_task_lists);";
            if (Convert.ToInt64(await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture) != 0)
            {
                throw new InvalidDataException("The task lifetime allocator was lost; existing claims cannot be rebased.");
            }

            cmd.CommandText = "INSERT INTO local_task_metadata(key, value) VALUES ($storeKey, $store), ($counterKey, '0');";
            cmd.Parameters.AddWithValue("$store", LocalTaskIdentityState.Create().StoreIncarnationId);
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        else if (present != 2)
        {
            throw new InvalidDataException("The task lifetime allocator is incomplete and was left unchanged.");
        }
    }

    private static async Task<bool> IndexExistsAsync(
        SqliteConnection connection,
        string indexName,
        CancellationToken cancellationToken)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'index' AND name = $name;";
        cmd.Parameters.AddWithValue("$name", indexName);
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture) > 0;
    }

    private static async Task<long> CountAllocatorKeysAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        await using var cmd = connection.CreateCommand();
        cmd.Parameters.AddWithValue("$storeKey", LocalTaskIdentityState.StoreMetadataKey);
        cmd.Parameters.AddWithValue("$counterKey", LocalTaskIdentityState.CounterMetadataKey);
        cmd.CommandText = "SELECT COUNT(*) FROM local_task_metadata WHERE key IN ($storeKey, $counterKey);";
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture);
    }
}
