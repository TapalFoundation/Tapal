using System.Runtime.ExceptionServices;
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

/// <summary>
/// A plaintext SQLite header at the local task storage path is held without
/// treating the file as verified Tapal task data.
/// </summary>
public sealed class PlaintextLocalTaskDatabaseHeldException : IOException
{
    public const string RecoveryMessage =
    "An existing file at the local task storage path has a plaintext SQLite header. Its contents and ownership are unverified, so Tapal left it unchanged and held local task storage pending reviewed recovery. Do not reinstall or clear app data.";

    public PlaintextLocalTaskDatabaseHeldException() : base(RecoveryMessage) { }
}

public sealed class LocalTaskRollbackJournalHeldException : IOException
{
    public const string RecoveryMessage =
    "A rollback-journal-named entry is present in the local task storage directory. Its contents and ownership are unverified, so Tapal held local task storage for reviewed recovery. Do not reinstall or clear app data.";

    public LocalTaskRollbackJournalHeldException() : base(RecoveryMessage) { }
}

public sealed partial class SqliteLocalTaskStore : ILocalTaskListStore, ILocalTaskStore, ILocalTaskConditionalMutationStore, ILocalTaskReminderNotificationCommitStore, ILocalTaskReferenceStore
{
    private const int MaximumTaskStorageSiblingEntries = 4096;
    private const int MaximumTitleLength = 500;
    private const int MaximumNotesLength = 8_000;
    private const int MaximumSourceLabelLength = 1_000;
    private const string EncryptionKeyName = "tapal.local-tasks.sqlite.key.v1";
    private const string LegacyMigrationKey = "legacy-encrypted-json-v2-imported";
    private static readonly byte[] PlaintextSqliteHeader = "SQLite format 3\0"u8.ToArray();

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
        databasePath = Path.GetFullPath(Path.Combine(platformServices.Paths.DataDirectory, "local-tasks.db"));
    }

    public Task<PageResult<LocalTaskItem>> SearchAsync(
        LocalTaskQuery query,
        PageRequest page,
        CancellationToken cancellationToken) =>
        RunTaskProfileWriterAsync(() => SearchProfileCoreAsync(query, page, cancellationToken), cancellationToken);

    private async Task<PageResult<LocalTaskItem>> SearchProfileCoreAsync(
        LocalTaskQuery query,
        PageRequest page,
        CancellationToken cancellationToken,
        Action<IReadOnlyList<LocalTaskList>>? captureLists = null)
    {
        ArgumentNullException.ThrowIfNull(query);
        try
        {
            var ownership = await AcquireTaskDatabaseLeaseAsync(cancellationToken);
            await using var taskPhysical1 = RetainTaskPhysical(ownership);
            try
            {
                using var taskExecution1 = ownership.EnterExecution();
                return await SearchCoreAsync(query, page, cancellationToken, captureLists);

            }
            catch (Exception taskBodyFailure)
            { taskPhysical1.RecordBodyFailure(taskBodyFailure); RecordTaskMutationBodyFailure(taskBodyFailure); throw; }
        }
        catch (Exception exception) when (TryTranslate(exception, out var translated))
        {
            throw translated;
        }
    }

    private async Task<PageResult<LocalTaskItem>> SearchCoreAsync(
        LocalTaskQuery query,
        PageRequest page,
        CancellationToken cancellationToken,
        Action<IReadOnlyList<LocalTaskList>>? captureLists = null)
    {
        ArgumentNullException.ThrowIfNull(query);
        try
        {
            await InitializeAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var taskPhysical2 = RetainTaskPhysical(connection);
            try
            {
                var policy = LocalTaskQueryPolicy.Capture(query);
                var (from, where, parameters) = policy.Sql;
                var countCommand = CreateTaskPhysical(() => connection.CreateCommand());
                await using var taskPhysical3 = RetainTaskPhysical(countCommand);
                try
                {
                    countCommand.CommandText = $"SELECT COUNT(*) {from} {where};";
                    AddParameters(countCommand, parameters);
                    var total = Convert.ToInt64(
                        await countCommand.ExecuteScalarAsync(cancellationToken),
                        CultureInfo.InvariantCulture);

                    var offset = Math.Max(0, page.Offset);
                    var limit = Math.Clamp(page.Limit, 1, 500);
                    var order = policy.SqlOrder;
                    var command = CreateTaskPhysical(() => connection.CreateCommand());
                    await using var taskPhysical4 = RetainTaskPhysical(command);
                    try
                    {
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
                        var lists = await ReadTaskListsAsync(connection, null, cancellationToken);
                        foreach (var item in items) LocalTaskListPolicy.ValidateMembership(item.ListId, lists);
                        captureLists?.Invoke(lists);
                        return new PageResult<LocalTaskItem>(
                            items,
                            offset,
                            limit,
                            total,
                            offset + items.Count < total);

                    }
                    catch (Exception taskBodyFailure)
                    { taskPhysical4.RecordBodyFailure(taskBodyFailure); RecordTaskMutationBodyFailure(taskBodyFailure); throw; }

                }
                catch (Exception taskBodyFailure)
                { taskPhysical3.RecordBodyFailure(taskBodyFailure); RecordTaskMutationBodyFailure(taskBodyFailure); throw; }

            }
            catch (Exception taskBodyFailure)
            { taskPhysical2.RecordBodyFailure(taskBodyFailure); RecordTaskMutationBodyFailure(taskBodyFailure); throw; }
        }
        catch (Exception exception) when (TryTranslate(exception, out var translated))
        {
            throw translated;
        }
    }

    public Task<IReadOnlyList<LocalTaskItem>> ListAsync(
        bool includeClosed,
        CancellationToken cancellationToken) =>
        RunTaskProfileWriterAsync(() => ListProfileCoreAsync(includeClosed, cancellationToken), cancellationToken);

    private async Task<IReadOnlyList<LocalTaskItem>> ListProfileCoreAsync(
        bool includeClosed,
        CancellationToken cancellationToken)
    {
        try
        {
            // Keep the page sequence stable against cooperating writers without
            // recursively acquiring ownership through the public Search method.
            var ownership = await AcquireTaskDatabaseLeaseAsync(cancellationToken);
            await using var taskPhysical5 = RetainTaskPhysical(ownership);
            try
            {
                using var taskExecution5 = ownership.EnterExecution();
                var result = new List<LocalTaskItem>();
                const int pageSize = 500;
                while (true)
                {
                    var page = await SearchCoreAsync(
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
            catch (Exception taskBodyFailure)
            { taskPhysical5.RecordBodyFailure(taskBodyFailure); RecordTaskMutationBodyFailure(taskBodyFailure); throw; }
        }
        catch (Exception exception) when (TryTranslate(exception, out var translated))
        {
            throw translated;
        }
    }

    public Task<LocalTaskItem?> GetAsync(
        string taskId,
        CancellationToken cancellationToken) =>
        RunTaskProfileWriterAsync(() => GetProfileCoreAsync(taskId, cancellationToken), cancellationToken);

    private async Task<LocalTaskItem?> GetProfileCoreAsync(
        string taskId,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskId);
        try
        {
            var ownership = await AcquireTaskDatabaseLeaseAsync(cancellationToken);
            await using var taskPhysical6 = RetainTaskPhysical(ownership);
            try
            {
                using var taskExecution6 = ownership.EnterExecution();
                await InitializeAsync(cancellationToken);
                var connection = await OpenConnectionAsync(cancellationToken);
                await using var taskPhysical7 = RetainTaskPhysical(connection);
                try
                {
                    return await ReadTaskAsync(connection, taskId, cancellationToken);

                }
                catch (Exception taskBodyFailure)
                { taskPhysical7.RecordBodyFailure(taskBodyFailure); RecordTaskMutationBodyFailure(taskBodyFailure); throw; }

            }
            catch (Exception taskBodyFailure)
            { taskPhysical6.RecordBodyFailure(taskBodyFailure); RecordTaskMutationBodyFailure(taskBodyFailure); throw; }
        }
        catch (Exception exception) when (TryTranslate(exception, out var translated))
        {
            throw translated;
        }
    }

    public Task<LocalTaskItem> SaveAsync(
        LocalTaskDraft draft,
        CancellationToken cancellationToken) =>
        RunTaskProfileWriterAsync(() => SaveProfileCoreAsync(draft, cancellationToken), cancellationToken);

    private async Task<LocalTaskItem> SaveProfileCoreAsync(
        LocalTaskDraft draft,
        CancellationToken cancellationToken,
        LocalTaskItem? expected = null, Action<IReadOnlyList<LocalTaskList>>? captureLists = null)
    {
        ArgumentNullException.ThrowIfNull(draft);
        ValidateDraft(draft);
        var creationOperationId = LocalTaskCreationIdentity.Normalize(draft);
        LocalTaskItem? attemptedCreate = null;
        try
        {
            var ownership = await AcquireTaskDatabaseLeaseAsync(cancellationToken);
            await using var taskPhysical8 = RetainTaskPhysical(ownership);
            try
            {
                using var taskExecution8 = ownership.EnterExecution();
                await InitializeAsync(cancellationToken);
                var connection = await OpenConnectionAsync(cancellationToken);
                await using var taskPhysical9 = RetainTaskPhysical(connection);
                try
                {
                    var transaction = await CreateTaskPhysicalAsync(async () => (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false));
                    await using var taskPhysical10 = RetainTaskPhysical(transaction);
                    try
                    {
                        if (creationOperationId is not null)
                        {
                            var committedTask = await ReadTaskAsync(
                                connection,
                                LocalTaskCreationIdentity.TaskId(creationOperationId),
                                cancellationToken,
                                transaction);
                            if (committedTask is not null)
                            {
                                if (!LocalTaskCreationIdentity.Matches(committedTask, creationOperationId))
                                {
                                    throw new InvalidDataException(
                                    "The task creation ID is already occupied by a different task.");
                                }

                                if (!LocalTaskCreationIdentity.MatchesDraft(committedTask, draft))
                                {
                                    throw new LocalTaskCreateReplayConflictException(
                                        committedTask.Id, creationOperationId);
                                }

                                try
                                {
                                    RestrictDatabasePermissions();
                                }
                                catch (Exception exception)
                                {
                                    throw new LocalTaskCreateOutcomeException(
                                        committedTask.Id, creationOperationId, committed: true, exception);
                                }
                                if (captureLists is not null)
                                {
                                    var catalogue = await ReadTaskListsAsync(connection, transaction, cancellationToken);
                                    LocalTaskListPolicy.ValidateMembership(committedTask.ListId, catalogue); captureLists(catalogue);
                                }
                                return committedTask;
                            }
                        }

                        var existing = string.IsNullOrWhiteSpace(draft.Id)
                        ? null
                        : await ReadTaskAsync(connection, draft.Id, cancellationToken, transaction);
                        if (!string.IsNullOrWhiteSpace(draft.Id) && existing is null)
                        {
                            throw new KeyNotFoundException("The task no longer exists.");
                        }

                        LocalTaskListPolicy.RequireExpectedTask(expected, existing, draft);
                        var lists = await ReadTaskListsAsync(connection, transaction, cancellationToken);
                        var listId = LocalTaskListPolicy.Resolve(draft.ListAssignment, existing, lists);
                        var now = DateTimeOffset.UtcNow;
                        var reminderAtUtc = draft.ReminderAtUtc?.ToUniversalTime();
                        var preserveReminderState = existing is not null &&
                        IsActive(existing.Status) &&
                        IsActive(draft.Status) &&
                        existing.ReminderAtUtc == reminderAtUtc;
                        var sourceIdentity = LocalTaskSourceIdentity.ResolveForSave(draft, existing);
                        var item = new LocalTaskItem(
                            existing?.Id ?? (creationOperationId is null
                            ? $"task-{Guid.NewGuid():N}"
                            : LocalTaskCreationIdentity.TaskId(creationOperationId)),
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
                            preserveReminderState ? existing?.NativeReminderScheduledForUtc : null,
                            IsActive(draft.Status) && reminderAtUtc is not null
                            ? preserveReminderState
                            ? existing?.ReminderVersion
                            : NewReminderVersion()
                            : null,
                            existing?.CreationOperationId ?? creationOperationId)
                        {
                            Priority = LocalTaskPriorityPolicy.Resolve(draft.Priority, existing),
                            ListId = listId,
                            SourceAccountIncarnationId = sourceIdentity.AccountIncarnationId,
                            SourceMessageLocalIncarnationToken = sourceIdentity.MessageLocalIncarnationToken
                        };
                        item = existing is null
                            ? (await AllocateTaskIdentityAsync(connection, transaction, cancellationToken)).Assign(item)
                            : item with
                            {
                                TaskStoreIncarnationId = existing.TaskStoreIncarnationId,
                                TaskIncarnation = existing.TaskIncarnation
                            };
                        if (creationOperationId is not null)
                        {
                            attemptedCreate = item;
                        }
                        await ChangeTaskListMembershipAsync(connection, transaction, existing?.ListId, item.ListId, now, cancellationToken, lists);
                        await UpsertAsync(connection, transaction, item, cancellationToken);
                        var catalogueAtCommit = captureLists is null ? null : await ReadTaskListsAsync(connection, transaction, cancellationToken);
                        await transaction.CommitAsync(cancellationToken);
                        RestrictDatabasePermissions();
                        if (catalogueAtCommit is not null) captureLists!(catalogueAtCommit);
                        return item;

                    }
                    catch (Exception taskBodyFailure)
                    { taskPhysical10.RecordBodyFailure(taskBodyFailure); RecordTaskMutationBodyFailure(taskBodyFailure); throw; }

                }
                catch (Exception taskBodyFailure)
                { taskPhysical9.RecordBodyFailure(taskBodyFailure); RecordTaskMutationBodyFailure(taskBodyFailure); throw; }

            }
            catch (Exception taskBodyFailure)
            { taskPhysical8.RecordBodyFailure(taskBodyFailure); RecordTaskMutationBodyFailure(taskBodyFailure); throw; }
        }
        catch (Exception exception) when (creationOperationId is not null &&
            attemptedCreate is not null &&
            exception is not LocalTaskCreateOutcomeException)
        {
            var operationId = creationOperationId!;
            var candidate = attemptedCreate!;
            // CommitAsync or permission tightening may fail after the write is
            // durable. Resolve only by the exact creation identity, never by
            // matching task text, and keep that identity for another retry.
            LocalTaskItem? committedTask = null;
            try
            {
                var ownership = await AcquireTaskDatabaseLeaseAsync(CancellationToken.None);
                await using var taskPhysical11 = RetainTaskPhysical(ownership);
                try
                {
                    using var taskExecution11 = ownership.EnterExecution();
                    var connection = await OpenConnectionAsync(CancellationToken.None);
                    await using var taskPhysical12 = RetainTaskPhysical(connection);
                    try
                    {
                        committedTask = await ReadTaskAsync(connection, candidate.Id, CancellationToken.None);

                    }
                    catch (Exception taskBodyFailure)
                    { taskPhysical12.RecordBodyFailure(taskBodyFailure); RecordTaskMutationBodyFailure(taskBodyFailure); throw; }

                }
                catch (Exception taskBodyFailure)
                { taskPhysical11.RecordBodyFailure(taskBodyFailure); RecordTaskMutationBodyFailure(taskBodyFailure); throw; }
            }
            catch (Exception) { /* A failed read cannot prove an uncommitted outcome. */ }

            if (committedTask is not null &&
                LocalTaskCreationIdentity.Matches(committedTask, operationId))
            {
                try
                {
                    RestrictDatabasePermissions();
                    return committedTask;
                }
                catch (Exception completionException)
                {
                    throw new LocalTaskCreateOutcomeException(
                        candidate.Id, operationId, committed: true, completionException);
                }
            }

            throw new LocalTaskCreateOutcomeException(
                candidate.Id, operationId, committed: false, exception);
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
                : null,
                ReminderVersion = IsActive(status) && task.ReminderAtUtc is not null
                ? reactivated ? NewReminderVersion() : task.ReminderVersion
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

    public Task<LocalTaskItem?> TrySetStatusIfCurrentAsync(
        LocalTaskItem expected, LocalTaskStatus status,
        CancellationToken cancellationToken) =>
    TryMutateIfCurrentAsync(expected, task =>
        {
            var now = DateTimeOffset.UtcNow;
            var reactivated = !IsActive(task.Status) && IsActive(status);
            return task with
            {
                Status = status,
                UpdatedAtUtc = now,
                CompletedAtUtc = status == LocalTaskStatus.Completed
                ? task.CompletedAtUtc ?? now : null,
                ReminderNotifiedAtUtc = reactivated ? null : task.ReminderNotifiedAtUtc,
                NativeReminderScheduledAtUtc = IsActive(status) && !reactivated
                ? task.NativeReminderScheduledAtUtc : null,
                NativeReminderScheduledForUtc = IsActive(status) && !reactivated
                ? task.NativeReminderScheduledForUtc : null,
                ReminderVersion = IsActive(status) && task.ReminderAtUtc is not null
                ? reactivated ? NewReminderVersion() : task.ReminderVersion : null
        };
    }, cancellationToken);

    public Task<LocalTaskItem?> TryRequestWritebackReviewIfCurrentAsync(
        LocalTaskItem expected, string? providerAccountId,
        CancellationToken cancellationToken) =>
    TryMutateIfCurrentAsync(expected, task => task with
        {
            WritebackReviewState = TaskWritebackReviewState.ReviewRequested,
            WritebackProviderAccountId = NormalizeOptional(providerAccountId, MaximumSourceLabelLength),
            UpdatedAtUtc = DateTimeOffset.UtcNow
    }, cancellationToken);

    public Task<LocalTaskItem?> TryKeepLocalIfCurrentAsync(
        LocalTaskItem expected, CancellationToken cancellationToken) =>
    TryMutateIfCurrentAsync(expected, task => task with
        {
            WritebackReviewState = TaskWritebackReviewState.LocalOnly,
            WritebackProviderAccountId = null,
            UpdatedAtUtc = DateTimeOffset.UtcNow
    }, cancellationToken);

    public Task MarkRemindersNotifiedAsync(
        IReadOnlyCollection<string> taskIds,
        DateTimeOffset notifiedAtUtc,
        CancellationToken cancellationToken) =>
        RunTaskProfileWriterAsync(() => MarkRemindersNotifiedProfileCoreAsync(taskIds, notifiedAtUtc, cancellationToken), cancellationToken);

    private async Task MarkRemindersNotifiedProfileCoreAsync(
        IReadOnlyCollection<string> taskIds,
        DateTimeOffset notifiedAtUtc,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(taskIds);
        if (!taskIds.Any(id => !string.IsNullOrWhiteSpace(id))) return;
        try
        {
            var ownership = await AcquireTaskDatabaseLeaseAsync(cancellationToken);
            await using var taskPhysical13 = RetainTaskPhysical(ownership);
            try
            {
                using var taskExecution13 = ownership.EnterExecution();
                await InitializeAsync(cancellationToken);
                var connection = await OpenConnectionAsync(cancellationToken);
                await using var taskPhysical14 = RetainTaskPhysical(connection);
                try
                {
                    var transaction = await CreateTaskPhysicalAsync(async () => (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false));
                    await using var taskPhysical15 = RetainTaskPhysical(transaction);
                    try
                    {
                        await EnsureUnambiguousTaskIdsAsync(
                            connection, transaction, taskIds, cancellationToken);
                        var notifiedAt = FormatInstant(notifiedAtUtc);
                        var updatedAt = FormatInstant(DateTimeOffset.UtcNow);
                        foreach (var ids in taskIds
                            .Where(id => !string.IsNullOrWhiteSpace(id))
                            .Chunk(500))
                        {
                            var command = CreateTaskPhysical(() => connection.CreateCommand());
                            await using var taskPhysical16 = RetainTaskPhysical(command);
                            try
                            {
                                command.Transaction = transaction;
                                var names = AddIdParameters(command, ids, "notified");
                                command.CommandText = $"""
                    UPDATE local_tasks
                    SET reminder_notified_at_utc = $notifiedAt,
                        native_scheduled_at_utc = NULL,
                        native_scheduled_for_utc = NULL,
                        updated_at_utc = $updatedAt
                    WHERE id COLLATE TAPAL_TASK_ID_NOCASE IN ({string.Join(", ", names)})
                      AND status IN ('Open', 'InProgress');
                    """;
                                command.Parameters.AddWithValue("$notifiedAt", notifiedAt);
                                command.Parameters.AddWithValue("$updatedAt", updatedAt);
                                await command.ExecuteNonQueryAsync(cancellationToken);

                            }
                            catch (Exception taskBodyFailure)
                            { taskPhysical16.RecordBodyFailure(taskBodyFailure); RecordTaskMutationBodyFailure(taskBodyFailure); throw; }
                        }
                        await transaction.CommitAsync(cancellationToken);
                        RestrictDatabasePermissions();

                    }
                    catch (Exception taskBodyFailure)
                    { taskPhysical15.RecordBodyFailure(taskBodyFailure); RecordTaskMutationBodyFailure(taskBodyFailure); throw; }

                }
                catch (Exception taskBodyFailure)
                { taskPhysical14.RecordBodyFailure(taskBodyFailure); RecordTaskMutationBodyFailure(taskBodyFailure); throw; }

            }
            catch (Exception taskBodyFailure)
            { taskPhysical13.RecordBodyFailure(taskBodyFailure); RecordTaskMutationBodyFailure(taskBodyFailure); throw; }
        }
        catch (Exception exception) when (TryTranslate(exception, out var translated))
        {
            throw translated;
        }
    }

    public async Task MarkReminderSnapshotsNotifiedAsync(
        IReadOnlyCollection<LocalTaskReminderSnapshot> reminders,
        DateTimeOffset notifiedAtUtc,
        CancellationToken cancellationToken)
    {
        _ = await MarkReminderSnapshotsNotifiedWithReceiptAsync(
            reminders, notifiedAtUtc, cancellationToken);
    }

    public Task<LocalTaskReminderNotificationCommitReceipt> MarkReminderSnapshotsNotifiedWithReceiptAsync(
        IReadOnlyCollection<LocalTaskReminderSnapshot> reminders,
        DateTimeOffset notifiedAtUtc,
        CancellationToken cancellationToken) =>
        RunTaskProfileWriterAsync(() => MarkReminderSnapshotsNotifiedWithReceiptProfileCoreAsync(reminders, notifiedAtUtc, cancellationToken), cancellationToken);

    private async Task<LocalTaskReminderNotificationCommitReceipt> MarkReminderSnapshotsNotifiedWithReceiptProfileCoreAsync(
        IReadOnlyCollection<LocalTaskReminderSnapshot> reminders,
        DateTimeOffset notifiedAtUtc,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(reminders);
        // Freeze the caller batch before the first storage await.
        var originalSnapshots = reminders.ToArray();
        if (!originalSnapshots.Any(reminder => !string.IsNullOrWhiteSpace(reminder.TaskId)))
        return new(originalSnapshots.Length, 0);
        try
        {
            var ownership = await AcquireTaskDatabaseLeaseAsync(cancellationToken);
            await using var taskPhysical17 = RetainTaskPhysical(ownership);
            try
            {
                using var taskExecution17 = ownership.EnterExecution();
                await InitializeAsync(cancellationToken);
                var connection = await OpenConnectionAsync(cancellationToken);
                await using var taskPhysical18 = RetainTaskPhysical(connection);
                try
                {
                    var transaction = await CreateTaskPhysicalAsync(async () => (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false));
                    await using var taskPhysical19 = RetainTaskPhysical(transaction);
                    try
                    {
                        await EnsureUnambiguousTaskIdsAsync(
                            connection, transaction, originalSnapshots.Select(reminder => reminder.TaskId), cancellationToken);
                        var updatedAt = FormatInstant(DateTimeOffset.UtcNow);
                        var acknowledgedCount = 0;
                        foreach (var reminder in originalSnapshots.Where(reminder => !string.IsNullOrWhiteSpace(reminder.TaskId)))
                        {
                            var command = CreateTaskPhysical(() => connection.CreateCommand());
                            await using var taskPhysical20 = RetainTaskPhysical(command);
                            try
                            {
                                command.Transaction = transaction;
                                command.CommandText = """
                    UPDATE local_tasks
                    SET reminder_notified_at_utc = $notifiedAt,
                        native_scheduled_at_utc = NULL,
                        native_scheduled_for_utc = NULL,
                        updated_at_utc = $updatedAt
                    WHERE id COLLATE TAPAL_TASK_ID_NOCASE = $id
                      AND status IN ('Open', 'InProgress')
                      AND reminder_notified_at_utc IS NULL
                      AND reminder_at_utc = $reminderAt
                      AND reminder_version IS $reminderVersion;
                    """;
                                command.Parameters.AddWithValue("$notifiedAt", FormatInstant(notifiedAtUtc));
                                command.Parameters.AddWithValue("$updatedAt", updatedAt);
                                command.Parameters.AddWithValue("$id", reminder.TaskId);
                                command.Parameters.AddWithValue("$reminderAt", FormatInstant(reminder.ReminderAtUtc));
                                command.Parameters.AddWithValue("$reminderVersion", (object?)reminder.ReminderVersion ?? DBNull.Value);
                                var matchedRows = await command.ExecuteNonQueryAsync(cancellationToken);
                                if (matchedRows == 1 &&
                                    Guid.TryParseExact(reminder.ReminderVersion, "N", out _))
                                acknowledgedCount++;

                            }
                            catch (Exception taskBodyFailure)
                            { taskPhysical20.RecordBodyFailure(taskBodyFailure); RecordTaskMutationBodyFailure(taskBodyFailure); throw; }
                        }
                        await transaction.CommitAsync(cancellationToken);
                        RestrictDatabasePermissions();
                        return new(originalSnapshots.Length, acknowledgedCount);

                    }
                    catch (Exception taskBodyFailure)
                    { taskPhysical19.RecordBodyFailure(taskBodyFailure); RecordTaskMutationBodyFailure(taskBodyFailure); throw; }

                }
                catch (Exception taskBodyFailure)
                { taskPhysical18.RecordBodyFailure(taskBodyFailure); RecordTaskMutationBodyFailure(taskBodyFailure); throw; }

            }
            catch (Exception taskBodyFailure)
            { taskPhysical17.RecordBodyFailure(taskBodyFailure); RecordTaskMutationBodyFailure(taskBodyFailure); throw; }
        }
        catch (Exception exception) when (TryTranslate(exception, out var translated))
        {
            throw translated;
        }
    }

    public Task ReplaceNativeReminderScheduleStateAsync(
        IReadOnlyDictionary<string, DateTimeOffset> scheduledForByTaskId,
        DateTimeOffset acceptedAtUtc,
        IReadOnlySet<string>? retainedTaskIds,
        CancellationToken cancellationToken) =>
        RunTaskProfileWriterAsync(() => ReplaceNativeReminderScheduleStateProfileCoreAsync(scheduledForByTaskId, acceptedAtUtc, retainedTaskIds, cancellationToken), cancellationToken);

    private async Task ReplaceNativeReminderScheduleStateProfileCoreAsync(
        IReadOnlyDictionary<string, DateTimeOffset> scheduledForByTaskId,
        DateTimeOffset acceptedAtUtc,
        IReadOnlySet<string>? retainedTaskIds,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scheduledForByTaskId);
        try
        {
            var ownership = await AcquireTaskDatabaseLeaseAsync(cancellationToken);
            await using var taskPhysical21 = RetainTaskPhysical(ownership);
            try
            {
                using var taskExecution21 = ownership.EnterExecution();
                await InitializeAsync(cancellationToken);
                var connection = await OpenConnectionAsync(cancellationToken);
                await using var taskPhysical22 = RetainTaskPhysical(connection);
                try
                {
                    var transaction = await CreateTaskPhysicalAsync(async () => (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false));
                    await using var taskPhysical23 = RetainTaskPhysical(transaction);
                    try
                    {
                        await EnsureUnambiguousTaskIdsAsync(connection, transaction,
                            scheduledForByTaskId.Keys.Concat((IEnumerable<string>?)retainedTaskIds ?? []),
                            cancellationToken);
                        {
                            var invalidCommand = CreateTaskPhysical(() => connection.CreateCommand());
                            await using var taskPhysical24 = RetainTaskPhysical(invalidCommand);
                            try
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
                            catch (Exception taskBodyFailure)
                            { taskPhysical24.RecordBodyFailure(taskBodyFailure); RecordTaskMutationBodyFailure(taskBodyFailure); throw; }
                        }

                        // A connection-local table represents the full caller set without
                        // an unbounded IN parameter list. It disappears with the leased
                        // connection, and the surrounding transaction owns all changes.
                        {
                            var createInputs = CreateTaskPhysical(() => connection.CreateCommand());
                            await using var taskPhysical25 = RetainTaskPhysical(createInputs);
                            try
                            {
                                createInputs.Transaction = transaction;
                                createInputs.CommandText = """
                    CREATE TEMP TABLE task_reminder_schedule_inputs (
                        id TEXT PRIMARY KEY COLLATE TAPAL_TASK_ID_NOCASE,
                        scheduled_for_utc TEXT NULL);
                    """;
                                await createInputs.ExecuteNonQueryAsync(cancellationToken);
                            }
                            catch (Exception taskBodyFailure)
                            { taskPhysical25.RecordBodyFailure(taskBodyFailure); RecordTaskMutationBodyFailure(taskBodyFailure); throw; }
                        }
                        {
                            var insertInput = CreateTaskPhysical(() => connection.CreateCommand());
                            await using var taskPhysical26 = RetainTaskPhysical(insertInput);
                            try
                            {
                                insertInput.Transaction = transaction;
                                insertInput.CommandText = """
                    INSERT OR IGNORE INTO temp.task_reminder_schedule_inputs (id, scheduled_for_utc)
                    VALUES ($id, $scheduledFor);
                    """;
                                var idParameter = insertInput.Parameters.Add("$id", SqliteType.Text);
                                var scheduledForParameter = insertInput.Parameters.Add("$scheduledFor", SqliteType.Text);
                                foreach (var entry in scheduledForByTaskId)
                                {
                                    if (string.IsNullOrWhiteSpace(entry.Key)) continue;
                                    idParameter.Value = entry.Key;
                                    scheduledForParameter.Value = FormatInstant(entry.Value);
                                    if (await insertInput.ExecuteNonQueryAsync(cancellationToken) == 0)
                                    {
                                        // JSON's OrdinalIgnoreCase ToDictionary rejects this
                                        // otherwise ambiguous schedule input as well.
                                        throw new ArgumentException(
                                            "Scheduled task IDs must be unique without regard to case.",
                                            nameof(scheduledForByTaskId));
                                    }
                                }

                                scheduledForParameter.Value = DBNull.Value;
                                foreach (var id in (IEnumerable<string>?)retainedTaskIds ?? Enumerable.Empty<string>())
                                {
                                    if (string.IsNullOrWhiteSpace(id)) continue;
                                    idParameter.Value = id;
                                    await insertInput.ExecuteNonQueryAsync(cancellationToken);
                                }
                            }
                            catch (Exception taskBodyFailure)
                            { taskPhysical26.RecordBodyFailure(taskBodyFailure); RecordTaskMutationBodyFailure(taskBodyFailure); throw; }
                        }
                        {
                            var clearCommand = CreateTaskPhysical(() => connection.CreateCommand());
                            await using var taskPhysical27 = RetainTaskPhysical(clearCommand);
                            try
                            {
                                clearCommand.Transaction = transaction;
                                clearCommand.CommandText = """
                    UPDATE local_tasks
                    SET native_scheduled_at_utc = NULL,
                        native_scheduled_for_utc = NULL
                    WHERE status IN ('Open', 'InProgress')
                      AND reminder_at_utc IS NOT NULL
                      AND reminder_notified_at_utc IS NULL
                      AND id COLLATE TAPAL_TASK_ID_NOCASE NOT IN (
                          SELECT id FROM temp.task_reminder_schedule_inputs);
                    """;
                                await clearCommand.ExecuteNonQueryAsync(cancellationToken);
                            }
                            catch (Exception taskBodyFailure)
                            { taskPhysical27.RecordBodyFailure(taskBodyFailure); RecordTaskMutationBodyFailure(taskBodyFailure); throw; }
                        }

                        {
                            var scheduleCommand = CreateTaskPhysical(() => connection.CreateCommand());
                            await using var taskPhysical28 = RetainTaskPhysical(scheduleCommand);
                            try
                            {
                                scheduleCommand.Transaction = transaction;
                                scheduleCommand.CommandText = """
                    UPDATE local_tasks
                    SET native_scheduled_at_utc = $acceptedAt,
                        native_scheduled_for_utc = (
                            SELECT input.scheduled_for_utc
                            FROM temp.task_reminder_schedule_inputs AS input
                            WHERE input.id = local_tasks.id COLLATE TAPAL_TASK_ID_NOCASE)
                    WHERE status IN ('Open', 'InProgress')
                      AND reminder_at_utc IS NOT NULL
                      AND reminder_notified_at_utc IS NULL
                      AND EXISTS (
                          SELECT 1 FROM temp.task_reminder_schedule_inputs AS input
                          WHERE input.id = local_tasks.id COLLATE TAPAL_TASK_ID_NOCASE
                            AND input.scheduled_for_utc IS NOT NULL);
                    """;
                                scheduleCommand.Parameters.AddWithValue("$acceptedAt", FormatInstant(acceptedAtUtc));
                                await scheduleCommand.ExecuteNonQueryAsync(cancellationToken);
                            }
                            catch (Exception taskBodyFailure)
                            { taskPhysical28.RecordBodyFailure(taskBodyFailure); RecordTaskMutationBodyFailure(taskBodyFailure); throw; }
                        }

                        await transaction.CommitAsync(cancellationToken);
                        RestrictDatabasePermissions();

                    }
                    catch (Exception taskBodyFailure)
                    { taskPhysical23.RecordBodyFailure(taskBodyFailure); RecordTaskMutationBodyFailure(taskBodyFailure); throw; }

                }
                catch (Exception taskBodyFailure)
                { taskPhysical22.RecordBodyFailure(taskBodyFailure); RecordTaskMutationBodyFailure(taskBodyFailure); throw; }

            }
            catch (Exception taskBodyFailure)
            { taskPhysical21.RecordBodyFailure(taskBodyFailure); RecordTaskMutationBodyFailure(taskBodyFailure); throw; }
        }
        catch (Exception exception) when (TryTranslate(exception, out var translated))
        {
            throw translated;
        }
    }

    public Task ReplaceNativeReminderSnapshotScheduleStateAsync(
        IReadOnlyDictionary<LocalTaskReminderSnapshot, DateTimeOffset> scheduledForByReminder,
        DateTimeOffset acceptedAtUtc,
        IReadOnlyCollection<LocalTaskReminderSnapshot> observedScheduledReminders,
        IReadOnlyCollection<LocalTaskReminderSnapshot>? retainedReminders,
        CancellationToken cancellationToken) =>
        RunTaskProfileWriterAsync(() => ReplaceNativeReminderSnapshotScheduleStateProfileCoreAsync(scheduledForByReminder, acceptedAtUtc, observedScheduledReminders, retainedReminders, cancellationToken), cancellationToken);

    private async Task ReplaceNativeReminderSnapshotScheduleStateProfileCoreAsync(
        IReadOnlyDictionary<LocalTaskReminderSnapshot, DateTimeOffset> scheduledForByReminder,
        DateTimeOffset acceptedAtUtc,
        IReadOnlyCollection<LocalTaskReminderSnapshot> observedScheduledReminders,
        IReadOnlyCollection<LocalTaskReminderSnapshot>? retainedReminders,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scheduledForByReminder);
        ArgumentNullException.ThrowIfNull(observedScheduledReminders);
        try
        {
            var ownership = await AcquireTaskDatabaseLeaseAsync(cancellationToken);
            await using var taskPhysical29 = RetainTaskPhysical(ownership);
            try
            {
                using var taskExecution29 = ownership.EnterExecution();
                await InitializeAsync(cancellationToken);
                var connection = await OpenConnectionAsync(cancellationToken);
                await using var taskPhysical30 = RetainTaskPhysical(connection);
                try
                {
                    var transaction = await CreateTaskPhysicalAsync(async () => (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false));
                    await using var taskPhysical31 = RetainTaskPhysical(transaction);
                    try
                    {
                        await EnsureUnambiguousTaskIdsAsync(connection, transaction,
                            scheduledForByReminder.Keys.Select(reminder => reminder.TaskId)
                            .Concat((retainedReminders ?? []).Select(reminder => reminder.TaskId))
                            .Concat(observedScheduledReminders.Select(reminder => reminder.TaskId)),
                            cancellationToken);
                        {
                            var invalidCommand = CreateTaskPhysical(() => connection.CreateCommand());
                            await using var taskPhysical32 = RetainTaskPhysical(invalidCommand);
                            try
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
                            catch (Exception taskBodyFailure)
                            { taskPhysical32.RecordBodyFailure(taskBodyFailure); RecordTaskMutationBodyFailure(taskBodyFailure); throw; }
                        }

                        // The scheduler can observe more than one page of native-owned
                        // reminders. Stream every supplied snapshot into a connection-
                        // local indexed table; do not truncate at 500 or build a second
                        // unbounded managed collection. Kind 1 is scheduled, 2 retained,
                        // and 3 observed. Sequence preserves JSON's first accepted match.
                        {
                            var createInputs = CreateTaskPhysical(() => connection.CreateCommand());
                            await using var taskPhysical33 = RetainTaskPhysical(createInputs);
                            try
                            {
                                createInputs.Transaction = transaction;
                                createInputs.CommandText = """
                    CREATE TEMP TABLE task_reminder_snapshot_inputs (
                        kind INTEGER NOT NULL,
                        sequence INTEGER NOT NULL,
                        task_id TEXT NOT NULL COLLATE TAPAL_TASK_ID_NOCASE,
                        reminder_at_utc TEXT NOT NULL,
                        reminder_version TEXT NULL,
                        scheduled_for_utc TEXT NULL,
                        PRIMARY KEY (kind, task_id, reminder_at_utc, reminder_version, sequence));
                    """;
                                await createInputs.ExecuteNonQueryAsync(cancellationToken);
                            }
                            catch (Exception taskBodyFailure)
                            { taskPhysical33.RecordBodyFailure(taskBodyFailure); RecordTaskMutationBodyFailure(taskBodyFailure); throw; }
                        }
                        {
                            var insertInput = CreateTaskPhysical(() => connection.CreateCommand());
                            await using var taskPhysical34 = RetainTaskPhysical(insertInput);
                            try
                            {
                                insertInput.Transaction = transaction;
                                insertInput.CommandText = """
                    INSERT INTO temp.task_reminder_snapshot_inputs (
                        kind, sequence, task_id, reminder_at_utc,
                        reminder_version, scheduled_for_utc)
                    VALUES ($kind, $sequence, $id, $reminderAt, $reminderVersion, $scheduledFor);
                    """;
                                var kindParameter = insertInput.Parameters.Add("$kind", SqliteType.Integer);
                                var sequenceParameter = insertInput.Parameters.Add("$sequence", SqliteType.Integer);
                                var idParameter = insertInput.Parameters.Add("$id", SqliteType.Text);
                                var reminderAtParameter = insertInput.Parameters.Add("$reminderAt", SqliteType.Text);
                                var versionParameter = insertInput.Parameters.Add("$reminderVersion", SqliteType.Text);
                                var scheduledForParameter = insertInput.Parameters.Add("$scheduledFor", SqliteType.Text);
                                long sequence = 0;

                                foreach (var entry in scheduledForByReminder)
                                {
                                    if (string.IsNullOrWhiteSpace(entry.Key.TaskId)) continue;
                                    kindParameter.Value = 1;
                                    sequenceParameter.Value = sequence++;
                                    idParameter.Value = entry.Key.TaskId;
                                    reminderAtParameter.Value = FormatInstant(entry.Key.ReminderAtUtc);
                                    versionParameter.Value = (object?)entry.Key.ReminderVersion ?? DBNull.Value;
                                    scheduledForParameter.Value = FormatInstant(entry.Value);
                                    await insertInput.ExecuteNonQueryAsync(cancellationToken);
                                }

                                scheduledForParameter.Value = DBNull.Value;
                                foreach (var reminder in retainedReminders ?? [])
                                {
                                    if (string.IsNullOrWhiteSpace(reminder.TaskId)) continue;
                                    kindParameter.Value = 2;
                                    sequenceParameter.Value = sequence++;
                                    idParameter.Value = reminder.TaskId;
                                    reminderAtParameter.Value = FormatInstant(reminder.ReminderAtUtc);
                                    versionParameter.Value = (object?)reminder.ReminderVersion ?? DBNull.Value;
                                    await insertInput.ExecuteNonQueryAsync(cancellationToken);
                                }

                                foreach (var reminder in observedScheduledReminders)
                                {
                                    if (string.IsNullOrWhiteSpace(reminder.TaskId)) continue;
                                    kindParameter.Value = 3;
                                    sequenceParameter.Value = sequence++;
                                    idParameter.Value = reminder.TaskId;
                                    reminderAtParameter.Value = FormatInstant(reminder.ReminderAtUtc);
                                    versionParameter.Value = (object?)reminder.ReminderVersion ?? DBNull.Value;
                                    await insertInput.ExecuteNonQueryAsync(cancellationToken);
                                }
                            }
                            catch (Exception taskBodyFailure)
                            { taskPhysical34.RecordBodyFailure(taskBodyFailure); RecordTaskMutationBodyFailure(taskBodyFailure); throw; }
                        }

                        {
                            var clearObserved = CreateTaskPhysical(() => connection.CreateCommand());
                            await using var taskPhysical35 = RetainTaskPhysical(clearObserved);
                            try
                            {
                                clearObserved.Transaction = transaction;
                                clearObserved.CommandText = """
                    UPDATE local_tasks
                    SET native_scheduled_at_utc = NULL,
                        native_scheduled_for_utc = NULL
                    WHERE status IN ('Open', 'InProgress')
                      AND reminder_notified_at_utc IS NULL
                      AND reminder_at_utc IS NOT NULL
                      AND EXISTS (
                          SELECT 1 FROM temp.task_reminder_snapshot_inputs AS observed
                          WHERE observed.kind = 3
                            AND observed.task_id = local_tasks.id COLLATE TAPAL_TASK_ID_NOCASE
                            AND observed.reminder_at_utc = local_tasks.reminder_at_utc
                            AND observed.reminder_version IS local_tasks.reminder_version)
                      AND NOT EXISTS (
                          SELECT 1 FROM temp.task_reminder_snapshot_inputs AS accepted
                          WHERE accepted.kind IN (1, 2)
                            AND accepted.task_id = local_tasks.id COLLATE TAPAL_TASK_ID_NOCASE
                            AND accepted.reminder_at_utc = local_tasks.reminder_at_utc
                            AND accepted.reminder_version IS local_tasks.reminder_version);
                    """;
                                await clearObserved.ExecuteNonQueryAsync(cancellationToken);
                            }
                            catch (Exception taskBodyFailure)
                            { taskPhysical35.RecordBodyFailure(taskBodyFailure); RecordTaskMutationBodyFailure(taskBodyFailure); throw; }
                        }

                        {
                            var scheduleCommand = CreateTaskPhysical(() => connection.CreateCommand());
                            await using var taskPhysical36 = RetainTaskPhysical(scheduleCommand);
                            try
                            {
                                scheduleCommand.Transaction = transaction;
                                scheduleCommand.CommandText = """
                    UPDATE local_tasks
                    SET native_scheduled_at_utc = CASE
                            WHEN native_scheduled_at_utc IS NOT NULL
                             AND native_scheduled_for_utc = (
                                SELECT accepted.scheduled_for_utc
                                FROM temp.task_reminder_snapshot_inputs AS accepted
                                WHERE accepted.kind = 1
                                  AND accepted.task_id = local_tasks.id COLLATE TAPAL_TASK_ID_NOCASE
                                  AND accepted.reminder_at_utc = local_tasks.reminder_at_utc
                                  AND accepted.reminder_version IS local_tasks.reminder_version
                                ORDER BY accepted.sequence LIMIT 1)
                            THEN native_scheduled_at_utc
                            ELSE $acceptedAt
                        END,
                        native_scheduled_for_utc = (
                            SELECT accepted.scheduled_for_utc
                            FROM temp.task_reminder_snapshot_inputs AS accepted
                            WHERE accepted.kind = 1
                              AND accepted.task_id = local_tasks.id COLLATE TAPAL_TASK_ID_NOCASE
                              AND accepted.reminder_at_utc = local_tasks.reminder_at_utc
                              AND accepted.reminder_version IS local_tasks.reminder_version
                            ORDER BY accepted.sequence LIMIT 1)
                    WHERE status IN ('Open', 'InProgress')
                      AND reminder_notified_at_utc IS NULL
                      AND reminder_at_utc IS NOT NULL
                      AND EXISTS (
                          SELECT 1 FROM temp.task_reminder_snapshot_inputs AS accepted
                          WHERE accepted.kind = 1
                            AND accepted.task_id = local_tasks.id COLLATE TAPAL_TASK_ID_NOCASE
                            AND accepted.reminder_at_utc = local_tasks.reminder_at_utc
                            AND accepted.reminder_version IS local_tasks.reminder_version);
                    """;
                                scheduleCommand.Parameters.AddWithValue("$acceptedAt", FormatInstant(acceptedAtUtc));
                                await scheduleCommand.ExecuteNonQueryAsync(cancellationToken);
                            }
                            catch (Exception taskBodyFailure)
                            { taskPhysical36.RecordBodyFailure(taskBodyFailure); RecordTaskMutationBodyFailure(taskBodyFailure); throw; }
                        }

                        await transaction.CommitAsync(cancellationToken);
                        RestrictDatabasePermissions();

                    }
                    catch (Exception taskBodyFailure)
                    { taskPhysical31.RecordBodyFailure(taskBodyFailure); RecordTaskMutationBodyFailure(taskBodyFailure); throw; }

                }
                catch (Exception taskBodyFailure)
                { taskPhysical30.RecordBodyFailure(taskBodyFailure); RecordTaskMutationBodyFailure(taskBodyFailure); throw; }

            }
            catch (Exception taskBodyFailure)
            { taskPhysical29.RecordBodyFailure(taskBodyFailure); RecordTaskMutationBodyFailure(taskBodyFailure); throw; }
        }
        catch (Exception exception) when (TryTranslate(exception, out var translated))
        {
            throw translated;
        }
    }

    public Task DeleteAsync(string taskId, CancellationToken cancellationToken) =>
        RunTaskProfileWriterAsync(() => DeleteProfileCoreAsync(taskId, cancellationToken), cancellationToken);

    private async Task DeleteProfileCoreAsync(string taskId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskId);
        try
        {
            var ownership = await AcquireTaskDatabaseLeaseAsync(cancellationToken);
            await using var taskPhysical37 = RetainTaskPhysical(ownership);
            try
            {
                using var taskExecution37 = ownership.EnterExecution();
                await InitializeAsync(cancellationToken);
                var connection = await OpenConnectionAsync(cancellationToken);
                await using var taskPhysical38 = RetainTaskPhysical(connection);
                try
                {
                    var transaction = await CreateTaskPhysicalAsync(async () => (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false));
                    await using var taskPhysical39 = RetainTaskPhysical(transaction);
                    try
                    {
                        var task = await ReadTaskAsync(connection, taskId, cancellationToken, transaction) ??
                        throw new KeyNotFoundException("The task no longer exists.");
                        await ChangeTaskListMembershipAsync(connection, transaction, task.ListId, null, DateTimeOffset.UtcNow, cancellationToken);
                        {
                            var ftsCommand = CreateTaskPhysical(() => connection.CreateCommand());
                            await using var taskPhysical40 = RetainTaskPhysical(ftsCommand);
                            try
                            {
                                ftsCommand.Transaction = transaction;
                                ftsCommand.CommandText = "DELETE FROM local_tasks_fts WHERE task_id = $id;";
                                ftsCommand.Parameters.AddWithValue("$id", task.Id);
                                await ftsCommand.ExecuteNonQueryAsync(cancellationToken);
                            }
                            catch (Exception taskBodyFailure)
                            { taskPhysical40.RecordBodyFailure(taskBodyFailure); RecordTaskMutationBodyFailure(taskBodyFailure); throw; }
                        }

                        var command = CreateTaskPhysical(() => connection.CreateCommand());
                        await using var taskPhysical41 = RetainTaskPhysical(command);
                        try
                        {
                            command.Transaction = transaction;
                            command.CommandText = "DELETE FROM local_tasks WHERE id = $id;";
                            command.Parameters.AddWithValue("$id", task.Id);
                            if (await command.ExecuteNonQueryAsync(cancellationToken) == 0)
                            {
                                throw new KeyNotFoundException("The task no longer exists.");
                            }

                            await transaction.CommitAsync(cancellationToken);
                            RestrictDatabasePermissions();

                        }
                        catch (Exception taskBodyFailure)
                        { taskPhysical41.RecordBodyFailure(taskBodyFailure); RecordTaskMutationBodyFailure(taskBodyFailure); throw; }

                    }
                    catch (Exception taskBodyFailure)
                    { taskPhysical39.RecordBodyFailure(taskBodyFailure); RecordTaskMutationBodyFailure(taskBodyFailure); throw; }

                }
                catch (Exception taskBodyFailure)
                { taskPhysical38.RecordBodyFailure(taskBodyFailure); RecordTaskMutationBodyFailure(taskBodyFailure); throw; }

            }
            catch (Exception taskBodyFailure)
            { taskPhysical37.RecordBodyFailure(taskBodyFailure); RecordTaskMutationBodyFailure(taskBodyFailure); throw; }
        }
        catch (Exception exception) when (TryTranslate(exception, out var translated))
        {
            throw translated;
        }
    }

    public Task<bool> TryDeleteIfCurrentAsync(
        LocalTaskItem expected, CancellationToken cancellationToken) =>
        RunTaskProfileWriterAsync(() => TryDeleteIfCurrentProfileCoreAsync(expected, cancellationToken), cancellationToken);

    private async Task<bool> TryDeleteIfCurrentProfileCoreAsync(
        LocalTaskItem expected, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentException.ThrowIfNullOrWhiteSpace(expected.Id);
        try
        {
            var ownership = await AcquireTaskDatabaseLeaseAsync(cancellationToken);
            await using var taskPhysical42 = RetainTaskPhysical(ownership);
            try
            {
                using var taskExecution42 = ownership.EnterExecution();
                await InitializeAsync(cancellationToken);
                var connection = await OpenConnectionAsync(cancellationToken);
                await using var taskPhysical43 = RetainTaskPhysical(connection);
                try
                {
                    var transaction = await CreateTaskPhysicalAsync(async () => (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false));
                    await using var taskPhysical44 = RetainTaskPhysical(transaction);
                    try
                    {
                        var current = await ReadTaskAsync(connection, expected.Id, cancellationToken, transaction);
                        if (current is null || !Equals(current, expected)) return false;
                        await ChangeTaskListMembershipAsync(connection, transaction, current.ListId, null, DateTimeOffset.UtcNow, cancellationToken);
                        {
                            var ftsCommand = CreateTaskPhysical(() => connection.CreateCommand());
                            await using var taskPhysical45 = RetainTaskPhysical(ftsCommand);
                            try
                            {
                                ftsCommand.Transaction = transaction;
                                ftsCommand.CommandText = "DELETE FROM local_tasks_fts WHERE task_id = $id;";
                                ftsCommand.Parameters.AddWithValue("$id", current.Id);
                                await ftsCommand.ExecuteNonQueryAsync(cancellationToken);
                            }
                            catch (Exception taskBodyFailure)
                            { taskPhysical45.RecordBodyFailure(taskBodyFailure); RecordTaskMutationBodyFailure(taskBodyFailure); throw; }
                        }

                        var command = CreateTaskPhysical(() => connection.CreateCommand());
                        await using var taskPhysical46 = RetainTaskPhysical(command);
                        try
                        {
                            command.Transaction = transaction;
                            command.CommandText = "DELETE FROM local_tasks WHERE id = $id;";
                            command.Parameters.AddWithValue("$id", current.Id);
                            if (await command.ExecuteNonQueryAsync(cancellationToken) == 0)
                            throw new InvalidOperationException("The task delete outcome is uncertain.");
                            await transaction.CommitAsync(cancellationToken);
                            RestrictDatabasePermissions();
                            return true;

                        }
                        catch (Exception taskBodyFailure)
                        { taskPhysical46.RecordBodyFailure(taskBodyFailure); RecordTaskMutationBodyFailure(taskBodyFailure); throw; }

                    }
                    catch (Exception taskBodyFailure)
                    { taskPhysical44.RecordBodyFailure(taskBodyFailure); RecordTaskMutationBodyFailure(taskBodyFailure); throw; }

                }
                catch (Exception taskBodyFailure)
                { taskPhysical43.RecordBodyFailure(taskBodyFailure); RecordTaskMutationBodyFailure(taskBodyFailure); throw; }

            }
            catch (Exception taskBodyFailure)
            { taskPhysical42.RecordBodyFailure(taskBodyFailure); RecordTaskMutationBodyFailure(taskBodyFailure); throw; }
        }
        catch (Exception exception) when (TryTranslate(exception, out var translated))
        {
            throw translated;
        }
    }

    private async Task InitializeAsync(CancellationToken cancellationToken)
    {
        if (encryptAtRest) HoldObservedRollbackJournal(cancellationToken);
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
            if (encryptAtRest) HoldObservedRollbackJournal(cancellationToken);
            var existingDatabase = File.Exists(databasePath) && new FileInfo(databasePath).Length > 0;
            if (encryptAtRest && await HasPlaintextSqliteHeaderAsync(cancellationToken))
            {
                throw new PlaintextLocalTaskDatabaseHeldException();
            }

            EnsureStorageWritable(existingDatabase);
            await ValidateWalHeaderAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var taskPhysical47 = RetainTaskPhysical(connection);
            try
            {
                if (existingDatabase)
                {
                    await VerifyDatabaseIntegrityAsync(connection, cancellationToken);
                }
                await RequireTaskStartupCompatibilityAsync(connection, cancellationToken);

                var command = CreateTaskPhysical(() => connection.CreateCommand());
                await using var taskPhysical48 = RetainTaskPhysical(command);
                try
                {
                    command.CommandText = InitialTaskSchemaStatement();
                    await command.ExecuteNonQueryAsync(cancellationToken);
                    {
                        var columns = CreateTaskPhysical(() => connection.CreateCommand());
                        await using var taskPhysical49 = RetainTaskPhysical(columns);
                        try
                        {
                            columns.CommandText = "PRAGMA table_info(local_tasks);";
                            var hasReminderVersion = false;
                            var hasCreationOperationId = false;
                            var hasTaskIncarnation = false;
                            var hasPriority = false;
                            var hasListId = false;
                            var hasSourceAccountIncarnation = false;
                            var hasSourceMessageIncarnation = false;
                            {
                                var reader = await CreateTaskPhysicalAsync(() => columns.ExecuteReaderAsync(cancellationToken));
                                await using var taskPhysical50 = RetainTaskPhysical(reader);
                                try
                                {
                                    while (await reader.ReadAsync(cancellationToken))
                                    {
                                        hasReminderVersion |= string.Equals(reader.GetString(1), "reminder_version", StringComparison.Ordinal);
                                        hasCreationOperationId |= string.Equals(reader.GetString(1), "creation_operation_id", StringComparison.Ordinal);
                                        hasTaskIncarnation |= string.Equals(reader.GetString(1), "task_incarnation", StringComparison.Ordinal);
                                        hasPriority |= string.Equals(reader.GetString(1), "priority", StringComparison.Ordinal);
                                        hasListId |= string.Equals(reader.GetString(1), "list_id", StringComparison.Ordinal);
                                        hasSourceAccountIncarnation |= string.Equals(reader.GetString(1), "source_account_incarnation_id", StringComparison.Ordinal);
                                        hasSourceMessageIncarnation |= string.Equals(reader.GetString(1), "source_message_local_incarnation_token", StringComparison.Ordinal);
                                    }
                                }
                                catch (Exception taskBodyFailure)
                                { taskPhysical50.RecordBodyFailure(taskBodyFailure); RecordTaskMutationBodyFailure(taskBodyFailure); throw; }
                            }
                            if (!hasReminderVersion)
                            {
                                var migration = CreateTaskPhysical(() => connection.CreateCommand());
                                await using var taskPhysical51 = RetainTaskPhysical(migration);
                                try
                                {
                                    migration.CommandText = ReminderVersionColumn.AddStatement;
                                    await migration.ExecuteNonQueryAsync(cancellationToken);

                                }
                                catch (Exception taskBodyFailure)
                                { taskPhysical51.RecordBodyFailure(taskBodyFailure); RecordTaskMutationBodyFailure(taskBodyFailure); throw; }
                            }
                            if (!hasCreationOperationId)
                            {
                                var migration = CreateTaskPhysical(() => connection.CreateCommand());
                                await using var taskPhysical52 = RetainTaskPhysical(migration);
                                try
                                {
                                    migration.CommandText = CreationOperationColumn.AddStatement;
                                    await migration.ExecuteNonQueryAsync(cancellationToken);

                                }
                                catch (Exception taskBodyFailure)
                                { taskPhysical52.RecordBodyFailure(taskBodyFailure); RecordTaskMutationBodyFailure(taskBodyFailure); throw; }
                            }
                            await EnsureTaskIdentitySchemaAsync(connection, hasTaskIncarnation, cancellationToken);
                            // Additive and restartable: old tasks remain unknown (NULL),
                            // and interrupted initialization adds only missing columns.
                            if (!hasSourceAccountIncarnation)
                            {
                                var migration = CreateTaskPhysical(() => connection.CreateCommand());
                                await using var taskPhysical53 = RetainTaskPhysical(migration);
                                try
                                {
                                    migration.CommandText = SourceAccountIncarnationColumn.AddStatement;
                                    await migration.ExecuteNonQueryAsync(cancellationToken);

                                }
                                catch (Exception taskBodyFailure)
                                { taskPhysical53.RecordBodyFailure(taskBodyFailure); RecordTaskMutationBodyFailure(taskBodyFailure); throw; }
                            }
                            if (!hasSourceMessageIncarnation)
                            {
                                var migration = CreateTaskPhysical(() => connection.CreateCommand());
                                await using var taskPhysical54 = RetainTaskPhysical(migration);
                                try
                                {
                                    migration.CommandText = SourceMessageIncarnationColumn.AddStatement;
                                    await migration.ExecuteNonQueryAsync(cancellationToken);

                                }
                                catch (Exception taskBodyFailure)
                                { taskPhysical54.RecordBodyFailure(taskBodyFailure); RecordTaskMutationBodyFailure(taskBodyFailure); throw; }
                            }
                            // Append after all original columns, for new and old stores.
                            // Restarting adds only a missing column; every old row receives None.
                            if (!hasPriority)
                            {
                                var migration = CreateTaskPhysical(() => connection.CreateCommand());
                                await using var priorityMigration = RetainTaskPhysical(migration);
                                try
                                {
                                    migration.CommandText = PriorityColumn.AddStatement;
                                    await migration.ExecuteNonQueryAsync(cancellationToken);
                                }
                                catch (Exception taskBodyFailure)
                                { priorityMigration.RecordBodyFailure(taskBodyFailure); RecordTaskMutationBodyFailure(taskBodyFailure); throw; }
                            }
                            if (!hasListId)
                            {
                                var migration = CreateTaskPhysical(() => connection.CreateCommand());
                                await using var listMigration = RetainTaskPhysical(migration);
                                try
                                {
                                    migration.CommandText = ListIdColumn.AddStatement;
                                    await migration.ExecuteNonQueryAsync(cancellationToken);
                                }
                                catch (Exception body)
                                { listMigration.RecordBodyFailure(body); RecordTaskMutationBodyFailure(body); throw; }
                            }
                        }
                        catch (Exception taskBodyFailure)
                        { taskPhysical49.RecordBodyFailure(taskBodyFailure); RecordTaskMutationBodyFailure(taskBodyFailure); throw; }
                    }
                    {
                        var creationIndex = CreateTaskPhysical(() => connection.CreateCommand());
                        await using var taskPhysical55 = RetainTaskPhysical(creationIndex);
                        try
                        {
                            creationIndex.CommandText = TaskCreationOperationIndex.CreateStatement;
                            await creationIndex.ExecuteNonQueryAsync(cancellationToken);
                        }
                        catch (Exception taskBodyFailure)
                        { taskPhysical55.RecordBodyFailure(taskBodyFailure); RecordTaskMutationBodyFailure(taskBodyFailure); throw; }
                    }
                    await ImportLegacyTasksAsync(connection, cancellationToken);
                    RestrictDatabasePermissions();
                    initialized = true;

                }
                catch (Exception taskBodyFailure)
                { taskPhysical48.RecordBodyFailure(taskBodyFailure); RecordTaskMutationBodyFailure(taskBodyFailure); throw; }

            }
            catch (Exception taskBodyFailure)
            { taskPhysical47.RecordBodyFailure(taskBodyFailure); RecordTaskMutationBodyFailure(taskBodyFailure); throw; }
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
        {
            var markerCommand = CreateTaskPhysical(() => connection.CreateCommand());
            await using var taskPhysical56 = RetainTaskPhysical(markerCommand);
            try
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
            catch (Exception taskBodyFailure)
            { taskPhysical56.RecordBodyFailure(taskBodyFailure); RecordTaskMutationBodyFailure(taskBodyFailure); throw; }
        }

        var transaction = await CreateTaskPhysicalAsync(async () => (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false));
        await using var taskPhysical57 = RetainTaskPhysical(transaction);
        try
        {
            var countCommand = CreateTaskPhysical(() => connection.CreateCommand());
            await using var taskPhysical58 = RetainTaskPhysical(countCommand);
            try
            {
                countCommand.Transaction = transaction;
                countCommand.CommandText = "SELECT COUNT(*) FROM local_tasks;";
                var existingCount = Convert.ToInt64(
                    await countCommand.ExecuteScalarAsync(cancellationToken),
                    CultureInfo.InvariantCulture);
                if (existingCount == 0)
                {
                    // This exact private target already proved all legacy
                    // files absent under its genuine lifecycle. Its ordinary
                    // initialization uses the original empty migration branch.
                    var legacy = TaskMutationCurrent.Value is null &&
                        RestoreTaskCurrent.Value is { } restore && restore.Target.OwnsStore(this)
                        ? (Tasks: (IReadOnlyList<LocalTaskItem>)Array.Empty<LocalTaskItem>(), Lists: (IReadOnlyList<LocalTaskList>)Array.Empty<LocalTaskList>())
                        : await legacyStore.ReadTaskMigrationSnapshotAsync(cancellationToken);
                    var identity = await ReadTaskIdentityAsync(connection, transaction, cancellationToken);
                    // The original migration marker guards this whole aggregate once.
                    // Never resurrect a stale JSON catalogue into an existing SQL catalogue.
                    if ((await ReadTaskListsAsync(connection, transaction, cancellationToken)).Count != 0)
                        throw new InvalidDataException("The unmarked task migration target is not empty.");
                    foreach (var list in legacy.Lists)
                        await UpsertTaskListAsync(connection, transaction,
                            list with { StoreIncarnationId = identity.StoreIncarnationId }, cancellationToken);
                    foreach (var task in legacy.Tasks)
                    {
                        await UpsertAsync(connection, transaction, task with
                        { TaskStoreIncarnationId = null, TaskIncarnation = null }, cancellationToken);
                    }
                }

                var marker = CreateTaskPhysical(() => connection.CreateCommand());
                await using var taskPhysical59 = RetainTaskPhysical(marker);
                try
                {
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
                catch (Exception taskBodyFailure)
                { taskPhysical59.RecordBodyFailure(taskBodyFailure); RecordTaskMutationBodyFailure(taskBodyFailure); throw; }

            }
            catch (Exception taskBodyFailure)
            { taskPhysical58.RecordBodyFailure(taskBodyFailure); RecordTaskMutationBodyFailure(taskBodyFailure); throw; }

        }
        catch (Exception taskBodyFailure)
        { taskPhysical57.RecordBodyFailure(taskBodyFailure); RecordTaskMutationBodyFailure(taskBodyFailure); throw; }
    }

    private Task<LocalTaskItem> MutateAsync(
        string taskId,
        Func<LocalTaskItem, LocalTaskItem> mutation,
        CancellationToken cancellationToken) =>
        RunTaskProfileWriterAsync(() => MutateProfileCoreAsync(taskId, mutation, cancellationToken), cancellationToken);

    private async Task<LocalTaskItem> MutateProfileCoreAsync(
        string taskId,
        Func<LocalTaskItem, LocalTaskItem> mutation,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskId);
        try
        {
            var ownership = await AcquireTaskDatabaseLeaseAsync(cancellationToken);
            await using var taskPhysical60 = RetainTaskPhysical(ownership);
            try
            {
                using var taskExecution60 = ownership.EnterExecution();
                await InitializeAsync(cancellationToken);
                var connection = await OpenConnectionAsync(cancellationToken);
                await using var taskPhysical61 = RetainTaskPhysical(connection);
                try
                {
                    var transaction = await CreateTaskPhysicalAsync(async () => (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false));
                    await using var taskPhysical62 = RetainTaskPhysical(transaction);
                    try
                    {
                        var task = await ReadTaskAsync(connection, taskId, cancellationToken, transaction) ??
                        throw new KeyNotFoundException("The task no longer exists.");
                        var updated = mutation(task);
                        await UpsertAsync(connection, transaction, updated, cancellationToken);
                        await transaction.CommitAsync(cancellationToken);
                        RestrictDatabasePermissions();
                        return updated;

                    }
                    catch (Exception taskBodyFailure)
                    { taskPhysical62.RecordBodyFailure(taskBodyFailure); RecordTaskMutationBodyFailure(taskBodyFailure); throw; }

                }
                catch (Exception taskBodyFailure)
                { taskPhysical61.RecordBodyFailure(taskBodyFailure); RecordTaskMutationBodyFailure(taskBodyFailure); throw; }

            }
            catch (Exception taskBodyFailure)
            { taskPhysical60.RecordBodyFailure(taskBodyFailure); RecordTaskMutationBodyFailure(taskBodyFailure); throw; }
        }
        catch (Exception exception) when (TryTranslate(exception, out var translated))
        {
            throw translated;
        }
    }

    private Task<LocalTaskItem?> TryMutateIfCurrentAsync(
        LocalTaskItem expected,
        Func<LocalTaskItem, LocalTaskItem> mutation,
        CancellationToken cancellationToken,
        bool adoptIncarnation = false) =>
        RunTaskProfileWriterAsync(() => TryMutateIfCurrentProfileCoreAsync(expected, mutation, cancellationToken, adoptIncarnation), cancellationToken);

    private async Task<LocalTaskItem?> TryMutateIfCurrentProfileCoreAsync(
        LocalTaskItem expected,
        Func<LocalTaskItem, LocalTaskItem> mutation,
        CancellationToken cancellationToken,
        bool adoptIncarnation)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentException.ThrowIfNullOrWhiteSpace(expected.Id);
        try
        {
            var ownership = await AcquireTaskDatabaseLeaseAsync(cancellationToken);
            await using var taskPhysical63 = RetainTaskPhysical(ownership);
            try
            {
                using var taskExecution63 = ownership.EnterExecution();
                await InitializeAsync(cancellationToken);
                var connection = await OpenConnectionAsync(cancellationToken);
                await using var taskPhysical64 = RetainTaskPhysical(connection);
                try
                {
                    var transaction = await CreateTaskPhysicalAsync(async () => (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false));
                    await using var taskPhysical65 = RetainTaskPhysical(transaction);
                    try
                    {
                        var current = await ReadTaskAsync(connection, expected.Id, cancellationToken, transaction);
                        if (current is null || !Equals(current, expected)) return null;
                        var updated = mutation(current);
                        if (adoptIncarnation)
                        {
                            if (LocalTaskReferenceIdentity.TryCapture(updated) is not null) return updated;
                            updated = (await AllocateTaskIdentityAsync(connection, transaction, cancellationToken)).Assign(updated);
                        }
                        await UpsertAsync(connection, transaction, updated, cancellationToken);
                        await transaction.CommitAsync(cancellationToken);
                        RestrictDatabasePermissions();
                        return updated;

                    }
                    catch (Exception taskBodyFailure)
                    { taskPhysical65.RecordBodyFailure(taskBodyFailure); RecordTaskMutationBodyFailure(taskBodyFailure); throw; }

                }
                catch (Exception taskBodyFailure)
                { taskPhysical64.RecordBodyFailure(taskBodyFailure); RecordTaskMutationBodyFailure(taskBodyFailure); throw; }

            }
            catch (Exception taskBodyFailure)
            { taskPhysical63.RecordBodyFailure(taskBodyFailure); RecordTaskMutationBodyFailure(taskBodyFailure); throw; }
        }
        catch (Exception exception) when (TryTranslate(exception, out var translated))
        {
            throw translated;
        }
    }

    private async Task<TaskDatabaseLease> AcquireTaskDatabaseLeaseAsync(CancellationToken cancellationToken)
    {
        if (TaskMutationCurrent.Value is null && RestoreTaskCurrent.Value is { } restore && !restore.Target.OwnsStore(this))
            throw new TaskSqlOwnershipException();
        if (TaskActualPhysical?.FirstRetirementFailure is { } knownRetirement)
            ExceptionDispatchInfo.Capture(knownRetirement).Throw();
        // A known journal holds before the adjacent lifecycle lock can be
        // created. The second observation catches cooperating changes while
        // waiting for that lock; it is not a raw-writer exclusion proof.
        if (encryptAtRest) HoldObservedRollbackJournal(cancellationToken);
        ProfilePhysicalResourceLoan? innerPhysical = null;
        if (TaskMutationCurrent.Value is { } encompassing)
        {
            innerPhysical = new(encompassing.Writer.RecordRetirementFailure);
            encompassing.Writer.RetainPhysicalOwner(innerPhysical);
        }
        var lease = new TaskDatabaseLease(innerPhysical);
        RegisterTaskPhysical(lease); // exact parent custody before child acquisition starts
        var actual = await ProfileOwnedDatabaseLease.AcquireOptionalAsync(
            databasePath, taskProfileParticipant, this, cancellationToken, innerPhysicalResources: innerPhysical);
        lease.AdoptActual(actual); // immediate actual composite custody; no fallible callbacks

        try
        {
            if (encryptAtRest) HoldObservedRollbackJournal(cancellationToken);
            return lease;
        }
        catch (Exception taskBodyFailure)
        {
            lease.RecordBodyFailure(taskBodyFailure);
            RecordTaskMutationBodyFailure(taskBodyFailure);
            try { await lease.DisposeAsync(); }
            catch (Exception taskRetirementFailure)
            { lease.RecordRetirementFailure(taskRetirementFailure); RecordTaskMutationRetirementFailure(taskRetirementFailure); if (TaskMutationCurrent.Value is null) throw; }
            throw;
        }
    }

    private void HoldObservedRollbackJournal(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var directory = Path.GetDirectoryName(databasePath)!;
        if (!Directory.Exists(directory)) return;

        var journalName = Path.GetFileName(databasePath) + "-journal";
        var inspected = 0;
        foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (++inspected > MaximumTaskStorageSiblingEntries)
            throw new InvalidDataException(
            "The local task storage directory has too many entries to inspect safely. Task storage was held.");
            if (string.Equals(Path.GetFileName(entry), journalName, StringComparison.OrdinalIgnoreCase))
            throw new LocalTaskRollbackJournalHeldException();
        }
    }

    private async Task<bool> HasPlaintextSqliteHeaderAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!File.Exists(databasePath))
        {
            return false;
        }

        var stream = CreateTaskPhysical(() => new FileStream(
            databasePath, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: PlaintextSqliteHeader.Length,
            FileOptions.Asynchronous | FileOptions.SequentialScan));
        await using var taskPhysical66 = RetainTaskPhysical(stream);
        try
        {
            var header = new byte[PlaintextSqliteHeader.Length];
            var read = await stream.ReadAtLeastAsync(
                header, header.Length, throwOnEndOfStream: false, cancellationToken);
            return read == header.Length && header.AsSpan().SequenceEqual(PlaintextSqliteHeader);

        }
        catch (Exception taskBodyFailure)
        { taskPhysical66.RecordBodyFailure(taskBodyFailure); RecordTaskMutationBodyFailure(taskBodyFailure); throw; }
    }

    private async Task<SqliteConnection> OpenConnectionAsync(CancellationToken cancellationToken)
    {
        if (encryptAtRest) HoldObservedRollbackJournal(cancellationToken);
        // All callers retain LocalDatabaseLease. Classify the old plaintext
        // header before reading or creating a production key or opening SQLite.
        if (encryptAtRest && await HasPlaintextSqliteHeaderAsync(cancellationToken))
        {
            throw new PlaintextLocalTaskDatabaseHeldException();
        }

        SqliteRuntime.Initialize();
        var key = encryptAtRest
        ? await platformServices.SecretStore.ReadAsync(EncryptionKeyName, cancellationToken)
        : null;
        if (encryptAtRest && string.IsNullOrWhiteSpace(key))
        {
            // Inspect after the awaited read: another initializer may have
            // published the key and committed data while our missing result waited.
            if (new[] { databasePath, databasePath + "-wal", databasePath + "-shm" }
                .Any(path => OrdinaryKeyFileObservation.HasNonemptyOrdinaryFile(path, TaskActualPhysical,
                    "A local task database path is not an ordinary file; no encryption key was created.",
                    maximumParentEntries: MaximumTaskStorageSiblingEntries)))
            {
                key = await platformServices.SecretStore.ReadAsync(EncryptionKeyName, cancellationToken);
                if (string.IsNullOrWhiteSpace(key))
                {
                    throw new InvalidDataException(
                    "The scalable local task encryption key is unavailable. Task data was left unchanged.");
                }
            }

            if (string.IsNullOrWhiteSpace(key))
            {
                var generated = RandomNumberGenerator.GetBytes(32);
                try
                {
                    key = await platformServices.SecretStore.GetOrCreateAsync(
                        EncryptionKeyName, Convert.ToBase64String(generated), cancellationToken);
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(generated);
                }
            }

            if (string.IsNullOrWhiteSpace(key))
            {
                throw new InvalidDataException("The secure store returned an invalid empty task encryption key.");
            }
        }

        var connection = CreateTaskPhysical(() => new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = databasePath,
                Mode = SqliteOpenMode.ReadWriteCreate,
                // Release every native handle before relinquishing database ownership,
                // including development profiles. A pooled handle outlives its lease.
                Pooling = false
        }.ToString()));
        RegisterTaskPhysical(connection);
        try
        {
            await connection.OpenAsync(cancellationToken);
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
                var keyCommand = CreateTaskPhysical(() => connection.CreateCommand());
                await using var taskPhysical67 = RetainTaskPhysical(keyCommand);
                try
                {
                    keyCommand.CommandText = $"PRAGMA key = '{key!.Replace("'", "''", StringComparison.Ordinal)}';";
                    await keyCommand.ExecuteNonQueryAsync(cancellationToken);
                    var verifyCommand = CreateTaskPhysical(() => connection.CreateCommand());
                    await using var taskPhysical68 = RetainTaskPhysical(verifyCommand);
                    try
                    {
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
                    catch (Exception taskBodyFailure)
                    { taskPhysical68.RecordBodyFailure(taskBodyFailure); RecordTaskMutationBodyFailure(taskBodyFailure); throw; }

                }
                catch (Exception taskBodyFailure)
                { taskPhysical67.RecordBodyFailure(taskBodyFailure); RecordTaskMutationBodyFailure(taskBodyFailure); throw; }
            }

            var settings = CreateTaskPhysical(() => connection.CreateCommand());
            await using var taskPhysical69 = RetainTaskPhysical(settings);
            try
            {
                settings.CommandText = "PRAGMA foreign_keys = ON; PRAGMA busy_timeout = 10000;";
                await settings.ExecuteNonQueryAsync(cancellationToken);
                return connection;

            }
            catch (Exception taskBodyFailure)
            { taskPhysical69.RecordBodyFailure(taskBodyFailure); RecordTaskMutationBodyFailure(taskBodyFailure); throw; }
        }
        catch (Exception taskBodyFailure)
        {
            RecordTaskMutationBodyFailure(taskBodyFailure);
            try { await RetireTaskMutationPhysicalAsync(connection); }
            catch (Exception taskRetirementFailure) { RecordTaskMutationRetirementFailure(taskRetirementFailure); if (TaskMutationCurrent.Value is null) throw; }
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
            var stream = CreateTaskPhysical(() => new FileStream(
                walPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: walHeaderLength,
                FileOptions.Asynchronous | FileOptions.SequentialScan));
            await using var taskPhysical70 = RetainTaskPhysical(stream);
            try
            {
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
            catch (Exception taskBodyFailure)
            { taskPhysical70.RecordBodyFailure(taskBodyFailure); RecordTaskMutationBodyFailure(taskBodyFailure); throw; }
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
            var command = CreateTaskPhysical(() => connection.CreateCommand());
            await using var taskPhysical71 = RetainTaskPhysical(command);
            try
            {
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
            catch (Exception taskBodyFailure)
            { taskPhysical71.RecordBodyFailure(taskBodyFailure); RecordTaskMutationBodyFailure(taskBodyFailure); throw; }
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
        var command = CreateTaskPhysical(() => connection.CreateCommand());
        await using var taskPhysical72 = RetainTaskPhysical(command);
        try
        {
            command.Transaction = transaction;
            command.CommandText = """
            INSERT INTO local_tasks (
                id, title, notes, status, created_at_utc, updated_at_utc,
                due_at_utc, reminder_at_utc, completed_at_utc,
                source_message_id, source_account_id, source_message_subject, source_sender,
                writeback_review_state, writeback_provider_account_id,
                reminder_notified_at_utc, native_scheduled_at_utc, native_scheduled_for_utc,
                reminder_version, creation_operation_id,
                source_account_incarnation_id, source_message_local_incarnation_token, task_incarnation, priority, list_id)
            VALUES (
                $id, $title, $notes, $status, $createdAt, $updatedAt,
                $dueAt, $reminderAt, $completedAt,
                $sourceMessageId, $sourceAccountId, $sourceSubject, $sourceSender,
                $writebackState, $writebackAccountId,
                $reminderNotifiedAt, $nativeScheduledAt, $nativeScheduledFor,
                $reminderVersion, $creationOperationId,
                $sourceAccountIncarnation, $sourceMessageIncarnation, $taskIncarnation, $priority, $listId)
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
                native_scheduled_for_utc = excluded.native_scheduled_for_utc,
                reminder_version = excluded.reminder_version,
                creation_operation_id = excluded.creation_operation_id,
                source_account_incarnation_id = excluded.source_account_incarnation_id,
                source_message_local_incarnation_token = excluded.source_message_local_incarnation_token,
                task_incarnation = excluded.task_incarnation,
                priority = excluded.priority,
                list_id = excluded.list_id;
            """;
            BindTask(command, task);
            await command.ExecuteNonQueryAsync(cancellationToken);

            var ftsCommand = CreateTaskPhysical(() => connection.CreateCommand());
            await using var taskPhysical73 = RetainTaskPhysical(ftsCommand);
            try
            {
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
            catch (Exception taskBodyFailure)
            { taskPhysical73.RecordBodyFailure(taskBodyFailure); RecordTaskMutationBodyFailure(taskBodyFailure); throw; }

        }
        catch (Exception taskBodyFailure)
        { taskPhysical72.RecordBodyFailure(taskBodyFailure); RecordTaskMutationBodyFailure(taskBodyFailure); throw; }
    }

    private static async Task<LocalTaskItem?> ReadTaskAsync(
        SqliteConnection connection,
        string taskId,
        CancellationToken cancellationToken,
        SqliteTransaction? transaction = null)
    {
        var command = CreateTaskPhysical(() => connection.CreateCommand());
        await using var taskPhysical74 = RetainTaskPhysical(command);
        try
        {
            command.Transaction = transaction;
            command.CommandText = $"SELECT {TaskColumns()} FROM local_tasks WHERE id COLLATE TAPAL_TASK_ID_NOCASE = $id LIMIT 2;";
            command.Parameters.AddWithValue("$id", taskId);
            var tasks = await ReadTasksAsync(command, cancellationToken);
            if (tasks.Count > 1)
            {
                // Historical JSON data can contain IDs differing only by case.
                // Preserve both rows on import, but never choose one arbitrarily
                // for a single-task mutation or keyed creation replay.
                throw new InvalidDataException("Multiple local tasks share the same case-insensitive ID.");
            }
            var task = tasks.Count == 0 ? null : tasks[0];
            if (task?.ListId is { } listId)
                LocalTaskListPolicy.ValidateMembership(listId,
                    await ReadTaskListsAsync(connection, transaction, cancellationToken));
            return task;

        }
        catch (Exception taskBodyFailure)
        { taskPhysical74.RecordBodyFailure(taskBodyFailure); RecordTaskMutationBodyFailure(taskBodyFailure); throw; }
    }

    private static async Task EnsureUnambiguousTaskIdsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        IEnumerable<string> taskIds,
        CancellationToken cancellationToken)
    {
        var requested = taskIds.Where(id => !string.IsNullOrWhiteSpace(id))
        .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (requested.Count == 0)
        {
            return;
        }

        var command = CreateTaskPhysical(() => connection.CreateCommand());
        await using var taskPhysical75 = RetainTaskPhysical(command);
        try
        {
            command.Transaction = transaction;
            command.CommandText = "SELECT id FROM local_tasks;";
            var reader = await CreateTaskPhysicalAsync(() => command.ExecuteReaderAsync(cancellationToken));
            await using var taskPhysical76 = RetainTaskPhysical(reader);
            try
            {
                var matched = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                while (await reader.ReadAsync(cancellationToken))
                {
                    var id = reader.GetString(0);
                    if (requested.Contains(id) && !matched.Add(id))
                    {
                        throw new InvalidDataException("Multiple local tasks share the same case-insensitive ID.");
                    }
                }

            }
            catch (Exception taskBodyFailure)
            { taskPhysical76.RecordBodyFailure(taskBodyFailure); RecordTaskMutationBodyFailure(taskBodyFailure); throw; }

        }
        catch (Exception taskBodyFailure)
        { taskPhysical75.RecordBodyFailure(taskBodyFailure); RecordTaskMutationBodyFailure(taskBodyFailure); throw; }
    }

    private static async Task<IReadOnlyList<LocalTaskItem>> ReadTasksAsync(
        SqliteCommand command,
        CancellationToken cancellationToken)
    {
        var tasks = new List<LocalTaskItem>();
        var reader = await CreateTaskPhysicalAsync(() => command.ExecuteReaderAsync(cancellationToken));
        await using var taskPhysical77 = RetainTaskPhysical(reader);
        try
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                var identity = LocalTaskIdentityState.Parse(ReadString(reader, 25), ReadString(reader, 26));
                var rawIncarnation = ReadString(reader, 22);
                long? incarnation = rawIncarnation is null ? null :
                    LocalTaskIdentityState.ParseIncarnation(rawIncarnation);
                tasks.Add(identity.Attach(new LocalTaskItem(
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
                    ReadInstant(reader, 17),
                    ReadString(reader, 18),
                    ReadString(reader, 19))
                    {
                        SourceAccountIncarnationId = ReadString(reader, 20),
                        SourceMessageLocalIncarnationToken = ReadString(reader, 21),
                        TaskIncarnation = incarnation,
                        Priority = LocalTaskPriorityPolicy.ParseStorage(reader.GetString(23)),
                        ListId = ReadTaskListId(reader, 24)
                }));
            }

            return tasks;

        }
        catch (Exception taskBodyFailure)
        { taskPhysical77.RecordBodyFailure(taskBodyFailure); RecordTaskMutationBodyFailure(taskBodyFailure); throw; }
    }

    private static void BindTask(SqliteCommand command, LocalTaskItem task)
    {
        command.Parameters.AddWithValue("$id", task.Id);
        command.Parameters.AddWithValue("$title", task.Title);
        command.Parameters.AddWithValue("$notes", task.Notes);
        command.Parameters.AddWithValue("$status", task.Status.ToString());
        command.Parameters.AddWithValue("$priority", LocalTaskPriorityPolicy.Resolve(task.Priority).ToString());
        AddNullable(command, "$listId", task.ListId);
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
        AddNullable(command, "$reminderVersion", task.ReminderVersion);
        AddNullable(command, "$creationOperationId", task.CreationOperationId);
        AddNullable(command, "$sourceAccountIncarnation", task.SourceAccountIncarnationId);
        AddNullable(command, "$sourceMessageIncarnation", task.SourceMessageLocalIncarnationToken);
        AddNullable(command, "$taskIncarnation", task.TaskIncarnation?.ToString(CultureInfo.InvariantCulture));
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
                "reminder_notified_at_utc", "native_scheduled_at_utc", "native_scheduled_for_utc",
                "reminder_version", "creation_operation_id",
                "source_account_incarnation_id", "source_message_local_incarnation_token", "task_incarnation", "priority", "list_id"
        }.Select(column => prefix + column)) +
            ", (SELECT value FROM local_task_metadata WHERE key = '" + LocalTaskIdentityState.StoreMetadataKey + "'), " +
            "(SELECT value FROM local_task_metadata WHERE key = '" + LocalTaskIdentityState.CounterMetadataKey + "')";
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

    private static string NewReminderVersion() => Guid.NewGuid().ToString("N");

    private static string NormalizeRequired(string value, int maximumLength) =>
    value.Trim()[..Math.Min(value.Trim().Length, maximumLength)];

    public PlaintextLocalTaskRecoveryPlan InspectPlaintextRecoveryPlan(IReadOnlySet<string>? knownAccountIds = null) =>
        PlaintextLocalTaskRecoveryPlanner.InspectNonMutating(databasePath, knownAccountIds);

    public PlaintextLocalTaskRecoveryPlan EvaluatePostTerminalRollbackJournalGuard() =>
        PlaintextLocalTaskRecoveryPlanner.EvaluatePostTerminalRollbackJournalGuard(databasePath);

    private static string? NormalizeOptional(string? value, int maximumLength)
    {
        var normalized = value?.Trim();
        return string.IsNullOrWhiteSpace(normalized)
        ? null
        : normalized[..Math.Min(normalized.Length, maximumLength)];
    }

    private static void ValidateDraft(LocalTaskDraft draft)
    {
        LocalTaskSourceIdentity.ValidateDraft(draft);
        _ = LocalTaskPriorityPolicy.Resolve(draft.Priority);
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
        if (exception is LocalTaskCreateOutcomeException or LocalTaskCreateReplayConflictException or
            PlaintextLocalTaskDatabaseHeldException or LocalTaskRollbackJournalHeldException or
            ArgumentException or KeyNotFoundException or InvalidDataException or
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
