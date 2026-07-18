using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Data.Store.Sqlite;
using Tapal.Platform;

namespace Tapal.App.Services;

public sealed class SqliteLocalTaskStore : ILocalTaskStore
{
    private const int MaximumTitleLength = 500;
    private const int MaximumNotesLength = 8_000;
    private const int MaximumSourceLabelLength = 1_000;
    private const string EncryptionKeyName = "tapal.local-tasks.sqlite.key.v1";
    private const string LegacyMigrationKey = "legacy-encrypted-json-v2-imported";

    private readonly IPlatformServices platformServices;
    private readonly LocalTaskStore legacyStore;
    private readonly string databasePath;
    private readonly bool encryptAtRest;
    private readonly SemaphoreSlim initializationGate = new(1, 1);
    private bool initialized;

    public SqliteLocalTaskStore(
        IPlatformServices platformServices,
        LocalTaskStore legacyStore,
        bool encryptAtRest)
    {
        this.platformServices = platformServices;
        this.legacyStore = legacyStore;
        this.encryptAtRest = encryptAtRest;
        databasePath = Path.Combine(platformServices.Paths.DataDirectory, "local-tasks.db");
    }

    public async Task<PageResult<LocalTaskItem>> SearchAsync(
        LocalTaskQuery query,
        PageRequest page,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        try
        {
            await InitializeAsync(cancellationToken);
            await using var connection = await OpenConnectionAsync(cancellationToken);
            var (from, where, parameters) = BuildQuery(query);
            await using var countCommand = connection.CreateCommand();
            countCommand.CommandText = $"SELECT COUNT(*) {from} {where};";
            AddParameters(countCommand, parameters);
            var total = Convert.ToInt64(
                await countCommand.ExecuteScalarAsync(cancellationToken),
                CultureInfo.InvariantCulture);

            var offset = Math.Max(0, page.Offset);
            var limit = Math.Clamp(page.Limit, 1, 500);
            var order = query.PendingRemindersOnly
                ? "t.reminder_at_utc ASC, t.id ASC"
                : "CASE WHEN t.status IN ('Completed', 'Cancelled') THEN 1 ELSE 0 END, " +
                  "t.due_at_utc IS NULL, t.due_at_utc ASC, t.updated_at_utc DESC, t.id ASC";
            await using var command = connection.CreateCommand();
            command.CommandText = $"""
                SELECT {TaskColumns("t")}
                {from}
                {where}
                ORDER BY {order}
                LIMIT $limit OFFSET $offset;
                """;
            AddParameters(command, parameters);
            command.Parameters.AddWithValue("$limit", limit);
            command.Parameters.AddWithValue("$offset", offset);
            var items = await ReadTasksAsync(command, cancellationToken);
            return new PageResult<LocalTaskItem>(
                items,
                offset,
                limit,
                total,
                offset + items.Count < total);
        }
        catch (Exception exception) when (TryTranslate(exception, out var translated))
        {
            throw translated;
        }
    }

    public async Task<IReadOnlyList<LocalTaskItem>> ListAsync(
        bool includeClosed,
        CancellationToken cancellationToken)
    {
        var result = new List<LocalTaskItem>();
        const int pageSize = 500;
        while (true)
        {
            var page = await SearchAsync(
                new LocalTaskQuery(IncludeClosed: includeClosed),
                new PageRequest(result.Count, pageSize),
                cancellationToken);
            result.AddRange(page.Items);
            if (!page.HasMore)
            {
                return result;
            }
        }
    }

    public async Task<LocalTaskItem?> GetAsync(
        string taskId,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskId);
        try
        {
            await InitializeAsync(cancellationToken);
            await using var connection = await OpenConnectionAsync(cancellationToken);
            return await ReadTaskAsync(connection, taskId, cancellationToken);
        }
        catch (Exception exception) when (TryTranslate(exception, out var translated))
        {
            throw translated;
        }
    }

    public async Task<LocalTaskItem> SaveAsync(
        LocalTaskDraft draft,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(draft);
        ValidateDraft(draft);
        try
        {
            await InitializeAsync(cancellationToken);
            await using var connection = await OpenConnectionAsync(cancellationToken);
            await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
            var existing = string.IsNullOrWhiteSpace(draft.Id)
                ? null
                : await ReadTaskAsync(connection, draft.Id, cancellationToken, transaction);
            if (!string.IsNullOrWhiteSpace(draft.Id) && existing is null)
            {
                throw new KeyNotFoundException("The task no longer exists.");
            }

            var now = DateTimeOffset.UtcNow;
            var reminderAtUtc = draft.ReminderAtUtc?.ToUniversalTime();
            var preserveReminderState = existing is not null &&
                IsActive(existing.Status) &&
                IsActive(draft.Status) &&
                existing.ReminderAtUtc == reminderAtUtc;
            var item = new LocalTaskItem(
                existing?.Id ?? $"task-{Guid.NewGuid():N}",
                NormalizeRequired(draft.Title, MaximumTitleLength),
                NormalizeOptional(draft.Notes, MaximumNotesLength) ?? string.Empty,
                draft.Status,
                existing?.CreatedAtUtc ?? now,
                now,
                draft.DueAtUtc?.ToUniversalTime(),
                reminderAtUtc,
                draft.Status == LocalTaskStatus.Completed
                    ? existing?.CompletedAtUtc ?? now
                    : null,
                NormalizeOptional(draft.SourceMessageId, MaximumSourceLabelLength),
                NormalizeOptional(draft.SourceAccountId, MaximumSourceLabelLength),
                NormalizeOptional(draft.SourceMessageSubject, MaximumSourceLabelLength),
                NormalizeOptional(draft.SourceSender, MaximumSourceLabelLength),
                existing?.WritebackReviewState ?? TaskWritebackReviewState.LocalOnly,
                existing?.WritebackProviderAccountId,
                preserveReminderState ? existing?.ReminderNotifiedAtUtc : null,
                preserveReminderState ? existing?.NativeReminderScheduledAtUtc : null,
                preserveReminderState ? existing?.NativeReminderScheduledForUtc : null);
            await UpsertAsync(connection, transaction, item, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            RestrictDatabasePermissions();
            return item;
        }
        catch (Exception exception) when (TryTranslate(exception, out var translated))
        {
            throw translated;
        }
    }

    public async Task<LocalTaskItem> SetStatusAsync(
        string taskId,
        LocalTaskStatus status,
        CancellationToken cancellationToken) =>
        await MutateAsync(
            taskId,
            task =>
            {
                var now = DateTimeOffset.UtcNow;
                var reactivated = !IsActive(task.Status) && IsActive(status);
                return task with
                {
                    Status = status,
                    UpdatedAtUtc = now,
                    CompletedAtUtc = status == LocalTaskStatus.Completed
                        ? task.CompletedAtUtc ?? now
                        : null,
                    ReminderNotifiedAtUtc = reactivated ? null : task.ReminderNotifiedAtUtc,
                    NativeReminderScheduledAtUtc = IsActive(status) && !reactivated
                        ? task.NativeReminderScheduledAtUtc
                        : null,
                    NativeReminderScheduledForUtc = IsActive(status) && !reactivated
                        ? task.NativeReminderScheduledForUtc
                        : null
                };
            },
            cancellationToken);

    public async Task<LocalTaskItem> RequestWritebackReviewAsync(
        string taskId,
        string? providerAccountId,
        CancellationToken cancellationToken) =>
        await MutateAsync(
            taskId,
            task => task with
            {
                WritebackReviewState = TaskWritebackReviewState.ReviewRequested,
                WritebackProviderAccountId = NormalizeOptional(providerAccountId, MaximumSourceLabelLength),
                UpdatedAtUtc = DateTimeOffset.UtcNow
            },
            cancellationToken);

    public async Task<LocalTaskItem> KeepLocalAsync(
        string taskId,
        CancellationToken cancellationToken) =>
        await MutateAsync(
            taskId,
            task => task with
            {
                WritebackReviewState = TaskWritebackReviewState.LocalOnly,
                WritebackProviderAccountId = null,
                UpdatedAtUtc = DateTimeOffset.UtcNow
            },
            cancellationToken);

    public async Task MarkRemindersNotifiedAsync(
        IReadOnlyCollection<string> taskIds,
        DateTimeOffset notifiedAtUtc,
        CancellationToken cancellationToken)
    {
        var ids = taskIds
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(500)
            .ToArray();
        if (ids.Length == 0)
        {
            return;
        }

        try
        {
            await InitializeAsync(cancellationToken);
            await using var connection = await OpenConnectionAsync(cancellationToken);
            await using var command = connection.CreateCommand();
            var names = AddIdParameters(command, ids, "notified");
            command.CommandText = $"""
                UPDATE local_tasks
                SET reminder_notified_at_utc = $notifiedAt,
                    native_scheduled_at_utc = NULL,
                    native_scheduled_for_utc = NULL,
                    updated_at_utc = $updatedAt
                WHERE id IN ({string.Join(", ", names)})
                  AND status IN ('Open', 'InProgress');
                """;
            command.Parameters.AddWithValue("$notifiedAt", FormatInstant(notifiedAtUtc));
            command.Parameters.AddWithValue("$updatedAt", FormatInstant(DateTimeOffset.UtcNow));
            await command.ExecuteNonQueryAsync(cancellationToken);
            RestrictDatabasePermissions();
        }
        catch (Exception exception) when (TryTranslate(exception, out var translated))
        {
            throw translated;
        }
    }

    public async Task ReplaceNativeReminderScheduleStateAsync(
        IReadOnlyDictionary<string, DateTimeOffset> scheduledForByTaskId,
        DateTimeOffset acceptedAtUtc,
        IReadOnlySet<string>? retainedTaskIds,
        CancellationToken cancellationToken)
    {
        var scheduled = scheduledForByTaskId
            .Where(entry => !string.IsNullOrWhiteSpace(entry.Key))
            .Take(500)
            .ToArray();
        var retained = (retainedTaskIds ?? new HashSet<string>())
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Take(500)
            .ToArray();
        try
        {
            await InitializeAsync(cancellationToken);
            await using var connection = await OpenConnectionAsync(cancellationToken);
            await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
            await using (var invalidCommand = connection.CreateCommand())
            {
                invalidCommand.Transaction = transaction;
                invalidCommand.CommandText = """
                    UPDATE local_tasks
                    SET native_scheduled_at_utc = NULL,
                        native_scheduled_for_utc = NULL
                    WHERE status NOT IN ('Open', 'InProgress')
                       OR reminder_at_utc IS NULL
                       OR reminder_notified_at_utc IS NOT NULL;
                    """;
                await invalidCommand.ExecuteNonQueryAsync(cancellationToken);
            }

            var preservedIds = scheduled.Select(entry => entry.Key)
                .Concat(retained)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            await using (var clearCommand = connection.CreateCommand())
            {
                clearCommand.Transaction = transaction;
                var exclusion = preservedIds.Length == 0
                    ? string.Empty
                    : $" AND id NOT IN ({string.Join(", ", AddIdParameters(clearCommand, preservedIds, "preserve"))})";
                clearCommand.CommandText = $"""
                    UPDATE local_tasks
                    SET native_scheduled_at_utc = NULL,
                        native_scheduled_for_utc = NULL
                    WHERE status IN ('Open', 'InProgress')
                      AND reminder_at_utc IS NOT NULL
                      AND reminder_notified_at_utc IS NULL
                      {exclusion};
                    """;
                await clearCommand.ExecuteNonQueryAsync(cancellationToken);
            }

            foreach (var entry in scheduled)
            {
                await using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = """
                    UPDATE local_tasks
                    SET native_scheduled_at_utc = $acceptedAt,
                        native_scheduled_for_utc = $scheduledFor
                    WHERE id = $id
                      AND status IN ('Open', 'InProgress')
                      AND reminder_at_utc IS NOT NULL
                      AND reminder_notified_at_utc IS NULL;
                    """;
                command.Parameters.AddWithValue("$acceptedAt", FormatInstant(acceptedAtUtc));
                command.Parameters.AddWithValue("$scheduledFor", FormatInstant(entry.Value));
                command.Parameters.AddWithValue("$id", entry.Key);
                await command.ExecuteNonQueryAsync(cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
            RestrictDatabasePermissions();
        }
        catch (Exception exception) when (TryTranslate(exception, out var translated))
        {
            throw translated;
        }
    }

    public async Task DeleteAsync(string taskId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskId);
        try
        {
            await InitializeAsync(cancellationToken);
            await using var connection = await OpenConnectionAsync(cancellationToken);
            await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
            await using (var ftsCommand = connection.CreateCommand())
            {
                ftsCommand.Transaction = transaction;
                ftsCommand.CommandText = "DELETE FROM local_tasks_fts WHERE task_id = $id;";
                ftsCommand.Parameters.AddWithValue("$id", taskId);
                await ftsCommand.ExecuteNonQueryAsync(cancellationToken);
            }

            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "DELETE FROM local_tasks WHERE id = $id;";
            command.Parameters.AddWithValue("$id", taskId);
            if (await command.ExecuteNonQueryAsync(cancellationToken) == 0)
            {
                throw new KeyNotFoundException("The task no longer exists.");
            }

            await transaction.CommitAsync(cancellationToken);
            RestrictDatabasePermissions();
        }
        catch (Exception exception) when (TryTranslate(exception, out var translated))
        {
            throw translated;
        }
    }

    private async Task InitializeAsync(CancellationToken cancellationToken)
    {
        if (initialized)
        {
            return;
        }

        await initializationGate.WaitAsync(cancellationToken);
        try
        {
            if (initialized)
            {
                return;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(databasePath)!);
            var existingDatabase = File.Exists(databasePath) && new FileInfo(databasePath).Length > 0;
            EnsureStorageWritable(existingDatabase);
            await ValidateWalHeaderAsync(cancellationToken);
            await using var connection = await OpenConnectionAsync(cancellationToken);
            if (existingDatabase)
            {
                await VerifyDatabaseIntegrityAsync(connection, cancellationToken);
            }

            await using var command = connection.CreateCommand();
            command.CommandText = """
                PRAGMA foreign_keys = ON;
                PRAGMA busy_timeout = 10000;
                PRAGMA journal_mode = WAL;
                PRAGMA synchronous = NORMAL;

                CREATE TABLE IF NOT EXISTS local_task_metadata (
                    key TEXT PRIMARY KEY NOT NULL,
                    value TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS local_tasks (
                    id TEXT PRIMARY KEY NOT NULL,
                    title TEXT NOT NULL,
                    notes TEXT NOT NULL,
                    status TEXT NOT NULL,
                    created_at_utc TEXT NOT NULL,
                    updated_at_utc TEXT NOT NULL,
                    due_at_utc TEXT NULL,
                    reminder_at_utc TEXT NULL,
                    completed_at_utc TEXT NULL,
                    source_message_id TEXT NULL,
                    source_account_id TEXT NULL,
                    source_message_subject TEXT NULL,
                    source_sender TEXT NULL,
                    writeback_review_state TEXT NOT NULL,
                    writeback_provider_account_id TEXT NULL,
                    reminder_notified_at_utc TEXT NULL,
                    native_scheduled_at_utc TEXT NULL,
                    native_scheduled_for_utc TEXT NULL
                );

                CREATE INDEX IF NOT EXISTS ix_local_tasks_active_due
                    ON local_tasks(status, due_at_utc, updated_at_utc DESC);
                CREATE INDEX IF NOT EXISTS ix_local_tasks_pending_reminder
                    ON local_tasks(status, reminder_notified_at_utc, reminder_at_utc);
                CREATE INDEX IF NOT EXISTS ix_local_tasks_native_reminder
                    ON local_tasks(native_scheduled_at_utc, native_scheduled_for_utc);

                CREATE VIRTUAL TABLE IF NOT EXISTS local_tasks_fts USING fts5(
                    task_id UNINDEXED,
                    title,
                    notes,
                    source_subject,
                    source_sender
                );
                """;
            await command.ExecuteNonQueryAsync(cancellationToken);
            await ImportLegacyTasksAsync(connection, cancellationToken);
            RestrictDatabasePermissions();
            initialized = true;
        }
        catch (Exception exception) when (TryTranslate(exception, out var translated))
        {
            throw translated;
        }
        finally
        {
            initializationGate.Release();
        }
    }

    private async Task ImportLegacyTasksAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        await using (var markerCommand = connection.CreateCommand())
        {
            markerCommand.CommandText = "SELECT COUNT(*) FROM local_task_metadata WHERE key = $key;";
            markerCommand.Parameters.AddWithValue("$key", LegacyMigrationKey);
            if (Convert.ToInt64(
                    await markerCommand.ExecuteScalarAsync(cancellationToken),
                    CultureInfo.InvariantCulture) > 0)
            {
                return;
            }
        }

        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        await using var countCommand = connection.CreateCommand();
        countCommand.Transaction = transaction;
        countCommand.CommandText = "SELECT COUNT(*) FROM local_tasks;";
        var existingCount = Convert.ToInt64(
            await countCommand.ExecuteScalarAsync(cancellationToken),
            CultureInfo.InvariantCulture);
        if (existingCount == 0)
        {
            var legacyTasks = await legacyStore.ListAsync(includeClosed: true, cancellationToken);
            foreach (var task in legacyTasks)
            {
                await UpsertAsync(connection, transaction, task, cancellationToken);
            }
        }

        await using var marker = connection.CreateCommand();
        marker.Transaction = transaction;
        marker.CommandText = """
            INSERT INTO local_task_metadata (key, value)
            VALUES ($key, $value)
            ON CONFLICT(key) DO UPDATE SET value = excluded.value;
            """;
        marker.Parameters.AddWithValue("$key", LegacyMigrationKey);
        marker.Parameters.AddWithValue("$value", FormatInstant(DateTimeOffset.UtcNow));
        await marker.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    private async Task<LocalTaskItem> MutateAsync(
        string taskId,
        Func<LocalTaskItem, LocalTaskItem> mutation,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskId);
        try
        {
            await InitializeAsync(cancellationToken);
            await using var connection = await OpenConnectionAsync(cancellationToken);
            await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
            var task = await ReadTaskAsync(connection, taskId, cancellationToken, transaction) ??
                throw new KeyNotFoundException("The task no longer exists.");
            var updated = mutation(task);
            await UpsertAsync(connection, transaction, updated, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            RestrictDatabasePermissions();
            return updated;
        }
        catch (Exception exception) when (TryTranslate(exception, out var translated))
        {
            throw translated;
        }
    }

    private async Task<SqliteConnection> OpenConnectionAsync(CancellationToken cancellationToken)
    {
        SqliteRuntime.Initialize();
        var existingDatabase = File.Exists(databasePath) && new FileInfo(databasePath).Length > 0;
        var key = encryptAtRest
            ? await platformServices.SecretStore.ReadAsync(EncryptionKeyName, cancellationToken)
            : null;
        if (encryptAtRest && existingDatabase && string.IsNullOrWhiteSpace(key))
        {
            throw new InvalidDataException(
                "The scalable local task encryption key is unavailable. Task data was left unchanged.");
        }

        if (encryptAtRest && string.IsNullOrWhiteSpace(key))
        {
            key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
            await platformServices.SecretStore.SaveAsync(EncryptionKeyName, key, cancellationToken);
        }

        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            // Do not retain keyed SQLCipher handles after an operation. Closing
            // the final handle also settles WAL work before the call returns.
            Pooling = !encryptAtRest
        }.ToString());
        try
        {
            await connection.OpenAsync(cancellationToken);
            if (encryptAtRest)
            {
                await using var keyCommand = connection.CreateCommand();
                keyCommand.CommandText = $"PRAGMA key = '{key!.Replace("'", "''", StringComparison.Ordinal)}';";
                await keyCommand.ExecuteNonQueryAsync(cancellationToken);
                await using var verifyCommand = connection.CreateCommand();
                verifyCommand.CommandText = "PRAGMA cipher_version;";
                var cipherVersion = Convert.ToString(
                    await verifyCommand.ExecuteScalarAsync(cancellationToken),
                    CultureInfo.InvariantCulture);
                if (string.IsNullOrWhiteSpace(cipherVersion))
                {
                    throw new InvalidOperationException(
                        "Encrypted local tasks require SQLCipher. Refusing to open an unencrypted production task store.");
                }
            }

            await using var settings = connection.CreateCommand();
            settings.CommandText = "PRAGMA foreign_keys = ON; PRAGMA busy_timeout = 10000;";
            await settings.ExecuteNonQueryAsync(cancellationToken);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    private void EnsureStorageWritable(bool existingDatabase)
    {
        var databaseDirectory = Path.GetDirectoryName(databasePath)!;
        if (File.Exists(databasePath) &&
            File.GetAttributes(databasePath).HasFlag(FileAttributes.ReadOnly))
        {
            throw new UnauthorizedAccessException("The local task database is read-only.");
        }

        if (OperatingSystem.IsWindows())
        {
            return;
        }

        if (existingDatabase &&
            !File.GetUnixFileMode(databasePath).HasFlag(UnixFileMode.UserWrite))
        {
            throw new UnauthorizedAccessException("The local task database is read-only.");
        }

        if (!File.GetUnixFileMode(databaseDirectory).HasFlag(UnixFileMode.UserWrite))
        {
            throw new UnauthorizedAccessException("The local task database directory is read-only.");
        }
    }

    private async Task ValidateWalHeaderAsync(CancellationToken cancellationToken)
    {
        const int walHeaderLength = 32;
        const uint walMagicBigEndianChecksum = 0x377F0682;
        const uint walMagicLittleEndianChecksum = 0x377F0683;
        var walPath = databasePath + "-wal";
        if (!File.Exists(walPath) || new FileInfo(walPath).Length == 0)
        {
            return;
        }

        var header = new byte[walHeaderLength];
        try
        {
            await using var stream = new FileStream(
                walPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: walHeaderLength,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            var read = await stream.ReadAtLeastAsync(
                header,
                walHeaderLength,
                throwOnEndOfStream: false,
                cancellationToken);
            if (read < walHeaderLength)
            {
                throw LocalStoreFailures.Corrupt(
                    new InvalidDataException("The local task write-ahead log header is incomplete."));
            }

            var magic = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(0, 4));
            var encodedPageSize = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(8, 4));
            var pageSize = encodedPageSize == 1 ? 65536u : encodedPageSize;
            var validPageSize = pageSize is >= 512 and <= 65536 && (pageSize & (pageSize - 1)) == 0;
            if (magic is not (walMagicBigEndianChecksum or walMagicLittleEndianChecksum) || !validPageSize)
            {
                throw LocalStoreFailures.Corrupt(
                    new InvalidDataException("The local task write-ahead log header is invalid."));
            }
        }
        catch (LocalStoreFailureException)
        {
            throw;
        }
        catch (Exception exception) when (LocalStoreFailures.TryTranslate(exception, out var translated))
        {
            throw translated;
        }
    }

    private static async Task VerifyDatabaseIntegrityAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA quick_check(1);";
            var result = Convert.ToString(
                await command.ExecuteScalarAsync(cancellationToken),
                CultureInfo.InvariantCulture);
            if (!string.Equals(result, "ok", StringComparison.OrdinalIgnoreCase))
            {
                throw LocalStoreFailures.Corrupt(
                    new InvalidDataException("The local task database failed its integrity check."));
            }
        }
        catch (LocalStoreFailureException)
        {
            throw;
        }
        catch (SqliteException exception)
        {
            throw LocalStoreFailures.Corrupt(exception);
        }
    }

    private static async Task UpsertAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        LocalTaskItem task,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO local_tasks (
                id, title, notes, status, created_at_utc, updated_at_utc,
                due_at_utc, reminder_at_utc, completed_at_utc,
                source_message_id, source_account_id, source_message_subject, source_sender,
                writeback_review_state, writeback_provider_account_id,
                reminder_notified_at_utc, native_scheduled_at_utc, native_scheduled_for_utc)
            VALUES (
                $id, $title, $notes, $status, $createdAt, $updatedAt,
                $dueAt, $reminderAt, $completedAt,
                $sourceMessageId, $sourceAccountId, $sourceSubject, $sourceSender,
                $writebackState, $writebackAccountId,
                $reminderNotifiedAt, $nativeScheduledAt, $nativeScheduledFor)
            ON CONFLICT(id) DO UPDATE SET
                title = excluded.title,
                notes = excluded.notes,
                status = excluded.status,
                created_at_utc = excluded.created_at_utc,
                updated_at_utc = excluded.updated_at_utc,
                due_at_utc = excluded.due_at_utc,
                reminder_at_utc = excluded.reminder_at_utc,
                completed_at_utc = excluded.completed_at_utc,
                source_message_id = excluded.source_message_id,
                source_account_id = excluded.source_account_id,
                source_message_subject = excluded.source_message_subject,
                source_sender = excluded.source_sender,
                writeback_review_state = excluded.writeback_review_state,
                writeback_provider_account_id = excluded.writeback_provider_account_id,
                reminder_notified_at_utc = excluded.reminder_notified_at_utc,
                native_scheduled_at_utc = excluded.native_scheduled_at_utc,
                native_scheduled_for_utc = excluded.native_scheduled_for_utc;
            """;
        BindTask(command, task);
        await command.ExecuteNonQueryAsync(cancellationToken);

        await using var ftsCommand = connection.CreateCommand();
        ftsCommand.Transaction = transaction;
        ftsCommand.CommandText = """
            DELETE FROM local_tasks_fts WHERE task_id = $id;
            INSERT INTO local_tasks_fts (
                task_id, title, notes, source_subject, source_sender)
            VALUES ($id, $title, $notes, $sourceSubject, $sourceSender);
            """;
        ftsCommand.Parameters.AddWithValue("$id", task.Id);
        ftsCommand.Parameters.AddWithValue("$title", task.Title);
        ftsCommand.Parameters.AddWithValue("$notes", task.Notes);
        ftsCommand.Parameters.AddWithValue("$sourceSubject", (object?)task.SourceMessageSubject ?? DBNull.Value);
        ftsCommand.Parameters.AddWithValue("$sourceSender", (object?)task.SourceSender ?? DBNull.Value);
        await ftsCommand.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<LocalTaskItem?> ReadTaskAsync(
        SqliteConnection connection,
        string taskId,
        CancellationToken cancellationToken,
        SqliteTransaction? transaction = null)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"SELECT {TaskColumns()} FROM local_tasks WHERE id = $id;";
        command.Parameters.AddWithValue("$id", taskId);
        var tasks = await ReadTasksAsync(command, cancellationToken);
        return tasks.Count == 0 ? null : tasks[0];
    }

    private static async Task<IReadOnlyList<LocalTaskItem>> ReadTasksAsync(
        SqliteCommand command,
        CancellationToken cancellationToken)
    {
        var tasks = new List<LocalTaskItem>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            tasks.Add(new LocalTaskItem(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                ParseEnum(reader.GetString(3), LocalTaskStatus.Open),
                ParseInstant(reader.GetString(4)),
                ParseInstant(reader.GetString(5)),
                ReadInstant(reader, 6),
                ReadInstant(reader, 7),
                ReadInstant(reader, 8),
                ReadString(reader, 9),
                ReadString(reader, 10),
                ReadString(reader, 11),
                ReadString(reader, 12),
                ParseEnum(reader.GetString(13), TaskWritebackReviewState.LocalOnly),
                ReadString(reader, 14),
                ReadInstant(reader, 15),
                ReadInstant(reader, 16),
                ReadInstant(reader, 17)));
        }

        return tasks;
    }

    private static (string From, string Where, IReadOnlyList<(string Name, object Value)> Parameters)
        BuildQuery(LocalTaskQuery query)
    {
        var from = "FROM local_tasks t";
        var predicates = new List<string>();
        var parameters = new List<(string Name, object Value)>();
        if (!string.IsNullOrWhiteSpace(query.SearchText))
        {
            from += " JOIN local_tasks_fts ON local_tasks_fts.task_id = t.id";
            predicates.Add("local_tasks_fts MATCH $search");
            parameters.Add(("$search", BuildFtsMatch(query.SearchText)));
        }

        if (!query.IncludeClosed)
        {
            predicates.Add("t.status IN ('Open', 'InProgress')");
        }

        if (query.PendingRemindersOnly)
        {
            predicates.Add("t.status IN ('Open', 'InProgress')");
            predicates.Add("t.reminder_at_utc IS NOT NULL");
            predicates.Add("t.reminder_notified_at_utc IS NULL");
        }

        if (query.ReminderAtOrBeforeUtc is not null)
        {
            predicates.Add("t.reminder_at_utc <= $reminderBefore");
            parameters.Add(("$reminderBefore", FormatInstant(query.ReminderAtOrBeforeUtc.Value)));
        }

        if (query.ReminderAfterUtc is not null)
        {
            predicates.Add("t.reminder_at_utc > $reminderAfter");
            parameters.Add(("$reminderAfter", FormatInstant(query.ReminderAfterUtc.Value)));
        }

        if (query.NativeSchedule == LocalTaskNativeScheduleFilter.Scheduled)
        {
            predicates.Add("t.native_scheduled_at_utc IS NOT NULL");
        }
        else if (query.NativeSchedule == LocalTaskNativeScheduleFilter.Unscheduled)
        {
            predicates.Add("t.native_scheduled_at_utc IS NULL");
        }

        var where = predicates.Count == 0 ? string.Empty : "WHERE " + string.Join(" AND ", predicates);
        return (from, where, parameters);
    }

    private static void BindTask(SqliteCommand command, LocalTaskItem task)
    {
        command.Parameters.AddWithValue("$id", task.Id);
        command.Parameters.AddWithValue("$title", task.Title);
        command.Parameters.AddWithValue("$notes", task.Notes);
        command.Parameters.AddWithValue("$status", task.Status.ToString());
        command.Parameters.AddWithValue("$createdAt", FormatInstant(task.CreatedAtUtc));
        command.Parameters.AddWithValue("$updatedAt", FormatInstant(task.UpdatedAtUtc));
        AddNullable(command, "$dueAt", task.DueAtUtc);
        AddNullable(command, "$reminderAt", task.ReminderAtUtc);
        AddNullable(command, "$completedAt", task.CompletedAtUtc);
        AddNullable(command, "$sourceMessageId", task.SourceMessageId);
        AddNullable(command, "$sourceAccountId", task.SourceAccountId);
        AddNullable(command, "$sourceSubject", task.SourceMessageSubject);
        AddNullable(command, "$sourceSender", task.SourceSender);
        command.Parameters.AddWithValue("$writebackState", task.WritebackReviewState.ToString());
        AddNullable(command, "$writebackAccountId", task.WritebackProviderAccountId);
        AddNullable(command, "$reminderNotifiedAt", task.ReminderNotifiedAtUtc);
        AddNullable(command, "$nativeScheduledAt", task.NativeReminderScheduledAtUtc);
        AddNullable(command, "$nativeScheduledFor", task.NativeReminderScheduledForUtc);
    }

    private static void AddNullable(SqliteCommand command, string name, DateTimeOffset? value) =>
        command.Parameters.AddWithValue(name, value is null ? DBNull.Value : FormatInstant(value.Value));

    private static void AddNullable(SqliteCommand command, string name, string? value) =>
        command.Parameters.AddWithValue(name, (object?)value ?? DBNull.Value);

    private static void AddParameters(
        SqliteCommand command,
        IEnumerable<(string Name, object Value)> parameters)
    {
        foreach (var parameter in parameters)
        {
            command.Parameters.AddWithValue(parameter.Name, parameter.Value);
        }
    }

    private static IReadOnlyList<string> AddIdParameters(
        SqliteCommand command,
        IReadOnlyList<string> ids,
        string prefix)
    {
        var names = new string[ids.Count];
        for (var index = 0; index < ids.Count; index++)
        {
            names[index] = $"${prefix}{index}";
            command.Parameters.AddWithValue(names[index], ids[index]);
        }

        return names;
    }

    private static string TaskColumns(string? alias = null)
    {
        var prefix = string.IsNullOrWhiteSpace(alias) ? string.Empty : alias + ".";
        return string.Join(", ", new[]
        {
            "id", "title", "notes", "status", "created_at_utc", "updated_at_utc",
            "due_at_utc", "reminder_at_utc", "completed_at_utc", "source_message_id",
            "source_account_id", "source_message_subject", "source_sender",
            "writeback_review_state", "writeback_provider_account_id",
            "reminder_notified_at_utc", "native_scheduled_at_utc", "native_scheduled_for_utc"
        }.Select(column => prefix + column));
    }

    private static string BuildFtsMatch(string query)
    {
        var tokens = query
            .Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(token => token.Replace("\"", "\"\"", StringComparison.Ordinal))
            .Where(token => token.Length > 0)
            .Select(token => $"\"{token}\"*")
            .ToArray();
        return tokens.Length == 0 ? "\"\"" : string.Join(" AND ", tokens);
    }

    private static string? ReadString(SqliteDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    private static DateTimeOffset? ReadInstant(SqliteDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : ParseInstant(reader.GetString(ordinal));

    private static DateTimeOffset ParseInstant(string value) =>
        DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind).ToUniversalTime();

    private static string FormatInstant(DateTimeOffset value) =>
        value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    private static T ParseEnum<T>(string value, T fallback)
        where T : struct, Enum =>
        Enum.TryParse<T>(value, ignoreCase: true, out var parsed) ? parsed : fallback;

    private static bool IsActive(LocalTaskStatus status) =>
        status is LocalTaskStatus.Open or LocalTaskStatus.InProgress;

    private static string NormalizeRequired(string value, int maximumLength) =>
        value.Trim()[..Math.Min(value.Trim().Length, maximumLength)];

    private static string? NormalizeOptional(string? value, int maximumLength)
    {
        var normalized = value?.Trim();
        return string.IsNullOrWhiteSpace(normalized)
            ? null
            : normalized[..Math.Min(normalized.Length, maximumLength)];
    }

    private static void ValidateDraft(LocalTaskDraft draft)
    {
        if (string.IsNullOrWhiteSpace(draft.Title))
        {
            throw new ArgumentException("Task title is required.", nameof(draft));
        }

        if (draft.Title.Trim().Length > MaximumTitleLength)
        {
            throw new ArgumentException($"Task title cannot exceed {MaximumTitleLength} characters.", nameof(draft));
        }

        if ((draft.Notes ?? string.Empty).Trim().Length > MaximumNotesLength)
        {
            throw new ArgumentException($"Task notes cannot exceed {MaximumNotesLength} characters.", nameof(draft));
        }

        if (draft.DueAtUtc is not null &&
            draft.ReminderAtUtc is not null &&
            draft.ReminderAtUtc > draft.DueAtUtc)
        {
            throw new ArgumentException("Task reminder cannot be later than the due date.", nameof(draft));
        }
    }

    private static bool TryTranslate(Exception exception, out Exception translated)
    {
        if (exception is ArgumentException or KeyNotFoundException or InvalidDataException or
            InvalidOperationException or OperationCanceledException)
        {
            translated = exception;
            return false;
        }

        if (LocalStoreFailures.TryTranslate(exception, out var localStoreFailure))
        {
            translated = localStoreFailure;
            return true;
        }

        translated = null!;
        return false;
    }

    private void RestrictDatabasePermissions()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        foreach (var path in new[] { databasePath, databasePath + "-wal", databasePath + "-shm" })
        {
            if (File.Exists(path))
            {
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
        }
    }
}
