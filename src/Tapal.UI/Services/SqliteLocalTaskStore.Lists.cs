using System.Globalization;
using Microsoft.Data.Sqlite;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.App.Services;

public sealed partial class SqliteLocalTaskStore
{
    public Task<LocalTaskWorkspacePage> SearchTaskListsAsync(LocalTaskQuery query, PageRequest page, CancellationToken token) =>
        RunTaskProfileWriterAsync(async () =>
        {
            IReadOnlyList<LocalTaskList>? lists = null;
            var tasks = await SearchProfileCoreAsync(query, page, token, value => lists = value);
            return new LocalTaskWorkspacePage(tasks, lists ?? throw new InvalidDataException("The task catalogue read is unavailable."));
        }, token);
    public async Task<IReadOnlyList<LocalTaskList>> ListTaskListsAsync(CancellationToken token) =>
        (await SearchTaskListsAsync(new LocalTaskQuery(IncludeClosed: true), new PageRequest(0, 1), token)).Lists;
    public Task<LocalTaskWorkspaceSave> SaveTaskWithListsAsync(LocalTaskItem? expected, LocalTaskDraft draft, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(draft);
        if (draft.Id is not null && expected is null) throw new LocalTaskListConflictException();
        LocalTaskListPolicy.RequireExpectedTask(expected, expected, draft);
        return RunTaskProfileWriterAsync(async () =>
        {
            IReadOnlyList<LocalTaskList>? lists = null;
            var task = await SaveProfileCoreAsync(draft, token, expected, value => lists = value);
            // A genuine old create readback may know the task while its catalogue stays unconfirmed.
            return new LocalTaskWorkspaceSave(task, lists);
        }, token);
    }
    public async Task<LocalTaskList> CreateTaskListAsync(LocalTaskListDraft draft, CancellationToken token) =>
        (await MutateTaskListsAsync((lists, store) => LocalTaskListPolicy.Create(lists, draft, store, DateTimeOffset.UtcNow), token)).List!;
    public async Task<LocalTaskList> RenameTaskListAsync(LocalTaskList expected, string name, CancellationToken token) =>
        (await MutateTaskListsAsync((lists, _) => LocalTaskListPolicy.Rename(lists, expected, name, DateTimeOffset.UtcNow), token)).List!;
    public async Task<bool> RemoveTaskListIfCurrentAsync(LocalTaskList expected, CancellationToken token)
    {
        try { return (await MutateTaskListsAsync((lists, _) => LocalTaskListPolicy.Remove(lists, expected), token)).Changed; }
        catch (LocalTaskListConflictException) { return false; }
    }
    private Task<LocalTaskListChange> MutateTaskListsAsync(
        Func<IReadOnlyList<LocalTaskList>, string, LocalTaskListChange> mutation, CancellationToken token) =>
        RunTaskProfileWriterAsync(async () =>
        {
            try
            {
                var lease = await AcquireTaskDatabaseLeaseAsync(token);
                await using var leaseOwner = RetainTaskPhysical(lease);
                try
                {
                    using var execution = lease.EnterExecution();
                    await InitializeAsync(token);
                    var connection = await OpenConnectionAsync(token);
                    await using var connectionOwner = RetainTaskPhysical(connection);
                    try
                    {
                        var transaction = await CreateTaskPhysicalAsync(async () => (SqliteTransaction)await connection.BeginTransactionAsync(token));
                        await using var transactionOwner = RetainTaskPhysical(transaction);
                        try
                        {
                            var lists = await ReadTaskListsAsync(connection, transaction, token);
                            var identity = await ReadTaskIdentityAsync(connection, transaction, token);
                            var change = mutation(lists, identity.StoreIncarnationId);
                            if (!change.Changed) return change;
                            if (change.RemovedListId is { } removed)
                            {
                                var command = CreateTaskPhysical(() => connection.CreateCommand());
                                await using var commandOwner = RetainTaskPhysical(command);
                                try
                                {
                                    command.Transaction = transaction;
                                    command.CommandText = "UPDATE local_tasks SET list_id = NULL WHERE list_id = $id; DELETE FROM local_task_lists WHERE id = $id;";
                                    command.Parameters.AddWithValue("$id", removed);
                                    await command.ExecuteNonQueryAsync(token);
                                }
                                catch (Exception body) { commandOwner.RecordBodyFailure(body); RecordTaskMutationBodyFailure(body); throw; }
                            }
                            else await UpsertTaskListAsync(connection, transaction, change.List!, token);
                            await transaction.CommitAsync(token);
                            RestrictDatabasePermissions();
                            return change;
                        }
                        catch (Exception body) { transactionOwner.RecordBodyFailure(body); RecordTaskMutationBodyFailure(body); throw; }
                    }
                    catch (Exception body) { connectionOwner.RecordBodyFailure(body); RecordTaskMutationBodyFailure(body); throw; }
                }
                catch (Exception body) { leaseOwner.RecordBodyFailure(body); RecordTaskMutationBodyFailure(body); throw; }
            }
            catch (Exception exception) when (TryTranslate(exception, out var translated))
            { throw translated; }
        }, token);
    private static async Task<IReadOnlyList<LocalTaskList>> ReadTaskListsAsync(
        SqliteConnection connection, SqliteTransaction? transaction, CancellationToken token)
    {
        var identity = await ReadTaskIdentityAsync(connection, transaction, token);
        var command = CreateTaskPhysical(() => connection.CreateCommand());
        await using var commandOwner = RetainTaskPhysical(command);
        try
        {
            command.Transaction = transaction;
            command.CommandText = "SELECT id, name, created_at_utc, updated_at_utc, revision FROM local_task_lists ORDER BY name COLLATE TAPAL_TASK_ID_NOCASE, id;";
            var reader = await CreateTaskPhysicalAsync(() => command.ExecuteReaderAsync(token));
            await using var readerOwner = RetainTaskPhysical(reader);
            try
            {
                var lists = new List<LocalTaskList>();
                while (await reader.ReadAsync(token))
                    lists.Add(new(reader.GetString(0), reader.GetString(1), ParseInstant(reader.GetString(2)),
                        ParseInstant(reader.GetString(3)), reader.GetInt64(4)) { StoreIncarnationId = identity.StoreIncarnationId });
                LocalTaskListPolicy.ValidateCatalogue(lists, identity.StoreIncarnationId);
                return lists.AsReadOnly();
            }
            catch (Exception body) { readerOwner.RecordBodyFailure(body); RecordTaskMutationBodyFailure(body); throw; }
        }
        catch (Exception body) { commandOwner.RecordBodyFailure(body); RecordTaskMutationBodyFailure(body); throw; }
    }
    private static async Task UpsertTaskListAsync(SqliteConnection connection,
        SqliteTransaction transaction, LocalTaskList list, CancellationToken token)
    {
        var command = CreateTaskPhysical(() => connection.CreateCommand());
        await using var commandOwner = RetainTaskPhysical(command);
        try
        {
            command.Transaction = transaction;
            command.CommandText = "INSERT INTO local_task_lists (id, name, created_at_utc, updated_at_utc, revision) VALUES ($id, $name, $created, $updated, $revision) ON CONFLICT(id) DO UPDATE SET name = excluded.name, updated_at_utc = excluded.updated_at_utc, revision = excluded.revision;";
            command.Parameters.AddWithValue("$id", list.Id); command.Parameters.AddWithValue("$name", list.Name);
            command.Parameters.AddWithValue("$created", FormatInstant(list.CreatedAtUtc)); command.Parameters.AddWithValue("$updated", FormatInstant(list.UpdatedAtUtc));
            command.Parameters.AddWithValue("$revision", list.Revision);
            await command.ExecuteNonQueryAsync(token);
        }
        catch (Exception body) { commandOwner.RecordBodyFailure(body); RecordTaskMutationBodyFailure(body); throw; }
    }
    private static async Task ChangeTaskListMembershipAsync(SqliteConnection connection,
        SqliteTransaction transaction, string? previous, string? next, DateTimeOffset now,
        CancellationToken token, IReadOnlyList<LocalTaskList>? captured = null)
    {
        if (previous == next) return;
        var lists = captured ?? await ReadTaskListsAsync(connection, transaction, token);
        var updated = LocalTaskListPolicy.ChangeMembership(lists, previous, next, now);
        foreach (var list in updated)
            if (list.Id == previous || list.Id == next) await UpsertTaskListAsync(connection, transaction, list, token);
    }
    private static string? ReadTaskListId(SqliteDataReader reader, int ordinal)
    {
        var id = ReadString(reader, ordinal);
        if (id is not null && !LocalTaskListPolicy.IsId(id)) throw new InvalidDataException("The saved task list membership is unsupported.");
        return id;
    }
}
