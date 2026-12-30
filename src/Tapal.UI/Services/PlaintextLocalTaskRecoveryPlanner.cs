// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Microsoft.Data.Sqlite;

namespace Tapal.App.Services;

public enum PlaintextLocalTaskRecoveryDisposition
{
    NoPlaintextDatabase = 0,
    ReadyForReviewedMigration = 1,
    HeldRollbackJournalPresent = 2,
    HeldUncheckpointedWalOrShm = 3,
    HeldSchemaOrReferenceViolation = 4,
    HeldNotPlaintextSqliteOrUnreadable = 5
}

public sealed record PlaintextLocalTaskRecoveryPlan(
    PlaintextLocalTaskRecoveryDisposition Disposition,
    bool MutatedDisk,
    int VerifiedTaskCount,
    int VerifiedListCount,
    int OrphanAccountReferenceCount,
    bool HasRollbackJournal,
    bool HasWalFile,
    bool HasShmFile,
    string? HoldCode);

/// <summary>
/// Non-mutating pre-encryption inspection and post-terminal rollback-journal guard
/// for existing plaintext local-task SQLite files (<c>L2677</c>). Opens candidate files
/// strictly read-only without creating WAL/SHM files or overwriting unverified data.
/// </summary>
public static class PlaintextLocalTaskRecoveryPlanner
{
    private static readonly byte[] PlaintextSqliteHeader = "SQLite format 3\0"u8.ToArray();

    private static readonly string[] RequiredTaskColumns =
    [
        "id",
        "title",
        "notes",
        "status",
        "created_at_utc",
        "updated_at_utc",
        "due_at_utc",
        "reminder_at_utc",
        "completed_at_utc",
        "source_message_id",
        "source_account_id",
        "source_message_subject",
        "source_sender",
        "writeback_review_state",
        "writeback_provider_account_id",
        "reminder_notified_at_utc",
        "native_scheduled_at_utc",
        "native_scheduled_for_utc"
    ];

    public static PlaintextLocalTaskRecoveryPlan EvaluatePostTerminalRollbackJournalGuard(string databasePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        var fullPath = Path.GetFullPath(databasePath);
        var hasJournal = File.Exists(fullPath + "-journal");
        var hasWal = File.Exists(fullPath + "-wal");
        var hasShm = File.Exists(fullPath + "-shm");
        return hasJournal
            ? new(
                PlaintextLocalTaskRecoveryDisposition.HeldRollbackJournalPresent,
                MutatedDisk: false,
                0, 0, 0,
                HasRollbackJournal: true,
                HasWalFile: hasWal,
                HasShmFile: hasShm,
                HoldCode: "post_terminal_rollback_journal_present")
            : new(
                PlaintextLocalTaskRecoveryDisposition.NoPlaintextDatabase,
                MutatedDisk: false,
                0, 0, 0,
                HasRollbackJournal: false,
                HasWalFile: hasWal,
                HasShmFile: hasShm,
                HoldCode: null);
    }

    public static PlaintextLocalTaskRecoveryPlan InspectNonMutating(
        string databasePath,
        IReadOnlySet<string>? knownAccountIds = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        var fullPath = Path.GetFullPath(databasePath);
        var journalPath = fullPath + "-journal";
        var walPath = fullPath + "-wal";
        var shmPath = fullPath + "-shm";

        var hasJournal = File.Exists(journalPath);
        var hasWal = File.Exists(walPath);
        var hasShm = File.Exists(shmPath);

        if (hasJournal)
        {
            return new(
                PlaintextLocalTaskRecoveryDisposition.HeldRollbackJournalPresent,
                MutatedDisk: false,
                0, 0, 0,
                HasRollbackJournal: true,
                HasWalFile: hasWal,
                HasShmFile: hasShm,
                HoldCode: "rollback_journal_present");
        }

        if (!File.Exists(fullPath))
        {
            return new(
                PlaintextLocalTaskRecoveryDisposition.NoPlaintextDatabase,
                MutatedDisk: false,
                0, 0, 0,
                HasRollbackJournal: false,
                HasWalFile: hasWal,
                HasShmFile: hasShm,
                HoldCode: null);
        }

        try
        {
            Span<byte> header = stackalloc byte[PlaintextSqliteHeader.Length];
            using (var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                if (stream.Length < PlaintextSqliteHeader.Length)
                {
                    return new(
                        PlaintextLocalTaskRecoveryDisposition.HeldNotPlaintextSqliteOrUnreadable,
                        false, 0, 0, 0, false, hasWal, hasShm, "header_too_short");
                }
                var read = stream.Read(header);
                if (read != PlaintextSqliteHeader.Length || !header.SequenceEqual(PlaintextSqliteHeader))
                {
                    return new(
                        PlaintextLocalTaskRecoveryDisposition.HeldNotPlaintextSqliteOrUnreadable,
                        false, 0, 0, 0, false, hasWal, hasShm, "not_plaintext_sqlite_header");
                }
            }

            if ((hasWal && new FileInfo(walPath).Length > 0) ||
                (hasShm && new FileInfo(shmPath).Length > 0))
            {
                return new(
                    PlaintextLocalTaskRecoveryDisposition.HeldUncheckpointedWalOrShm,
                    MutatedDisk: false,
                    0, 0, 0,
                    HasRollbackJournal: false,
                    HasWalFile: hasWal,
                    HasShmFile: hasShm,
                    HoldCode: "uncheckpointed_wal_or_shm_present");
            }

            var connectionString = new SqliteConnectionStringBuilder
            {
                DataSource = fullPath,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false
            }.ToString();

            using var connection = new SqliteConnection(connectionString);
            connection.Open();

            using (var quick = connection.CreateCommand())
            {
                quick.CommandText = "PRAGMA quick_check;";
                if (!string.Equals(quick.ExecuteScalar() as string, "ok", StringComparison.OrdinalIgnoreCase))
                {
                    return new(
                        PlaintextLocalTaskRecoveryDisposition.HeldSchemaOrReferenceViolation,
                        false, 0, 0, 0, false, hasWal, hasShm, "sqlite_quick_check_failed");
                }
            }

            var observedColumns = new HashSet<string>(StringComparer.Ordinal);
            using (var cols = connection.CreateCommand())
            {
                cols.CommandText = "PRAGMA table_info('local_tasks');";
                using var reader = cols.ExecuteReader();
                while (reader.Read())
                {
                    observedColumns.Add(reader.GetString(1));
                }
            }

            foreach (var required in RequiredTaskColumns)
            {
                if (!observedColumns.Contains(required))
                {
                    return new(
                        PlaintextLocalTaskRecoveryDisposition.HeldSchemaOrReferenceViolation,
                        false, 0, 0, 0, false, hasWal, hasShm, "missing_required_local_tasks_column");
                }
            }

            int taskCount;
            using (var countCmd = connection.CreateCommand())
            {
                countCmd.CommandText = "SELECT COUNT(*) FROM local_tasks;";
                taskCount = checked((int)(long)(countCmd.ExecuteScalar() ?? 0L));
            }

            var listCount = 0;
            using (var listTableExists = connection.CreateCommand())
            {
                listTableExists.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'local_task_lists';";
                if ((long)(listTableExists.ExecuteScalar() ?? 0L) == 1)
                {
                    using var countLists = connection.CreateCommand();
                    countLists.CommandText = "SELECT COUNT(*) FROM local_task_lists;";
                    listCount = checked((int)(long)(countLists.ExecuteScalar() ?? 0L));
                }
            }

            var orphanCount = 0;
            if (knownAccountIds is not null)
            {
                using var acctCmd = connection.CreateCommand();
                acctCmd.CommandText = """
                    SELECT source_account_id, writeback_provider_account_id
                    FROM local_tasks
                    WHERE source_account_id IS NOT NULL OR writeback_provider_account_id IS NOT NULL;
                    """;
                using var acctReader = acctCmd.ExecuteReader();
                while (acctReader.Read())
                {
                    if (!acctReader.IsDBNull(0) && !knownAccountIds.Contains(acctReader.GetString(0)))
                    {
                        orphanCount++;
                    }
                    else if (!acctReader.IsDBNull(1) && !knownAccountIds.Contains(acctReader.GetString(1)))
                    {
                        orphanCount++;
                    }
                }
            }

            if (orphanCount > 0)
            {
                return new(
                    PlaintextLocalTaskRecoveryDisposition.HeldSchemaOrReferenceViolation,
                    MutatedDisk: false,
                    taskCount,
                    listCount,
                    orphanCount,
                    HasRollbackJournal: false,
                    HasWalFile: hasWal,
                    HasShmFile: hasShm,
                    HoldCode: "unknown_task_account_reference");
            }

            return new(
                PlaintextLocalTaskRecoveryDisposition.ReadyForReviewedMigration,
                MutatedDisk: false,
                taskCount,
                listCount,
                0,
                HasRollbackJournal: false,
                HasWalFile: hasWal,
                HasShmFile: hasShm,
                HoldCode: null);
        }
        catch (Exception error) when (error is SqliteException or IOException or UnauthorizedAccessException)
        {
            return new(
                PlaintextLocalTaskRecoveryDisposition.HeldNotPlaintextSqliteOrUnreadable,
                MutatedDisk: false,
                0, 0, 0,
                HasRollbackJournal: false,
                HasWalFile: hasWal,
                HasShmFile: hasShm,
                HoldCode: "unreadable_or_corrupt_task_database");
        }
    }
}
