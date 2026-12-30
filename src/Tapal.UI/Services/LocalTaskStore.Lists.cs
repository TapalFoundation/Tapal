using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.App.Services;

public sealed partial class LocalTaskStore
{
    public Task<IReadOnlyList<LocalTaskList>> ListTaskListsAsync(CancellationToken token) =>
        ProfileDocumentMutationOwnership.RunAsync(this, async () =>
            (await ReadTaskMigrationSnapshotCoreAsync(token)).Lists, token);
    internal Task<(IReadOnlyList<LocalTaskItem> Tasks, IReadOnlyList<LocalTaskList> Lists)> ReadTaskMigrationSnapshotAsync(CancellationToken token) =>
        ProfileDocumentMutationOwnership.RunAsync(this, () => ReadTaskMigrationSnapshotCoreAsync(token), token);
    private async Task<(IReadOnlyList<LocalTaskItem> Tasks, IReadOnlyList<LocalTaskList> Lists)> ReadTaskMigrationSnapshotCoreAsync(CancellationToken token)
    {
        await mutationGate.WaitAsync(token);
        try { var tasks = await ReadAllAsync(token); return (tasks, observedTaskLists.ToArray()); }
        finally { mutationGate.Release(); }
    }
    public Task<LocalTaskWorkspacePage> SearchTaskListsAsync(LocalTaskQuery query, PageRequest page, CancellationToken token) =>
        ProfileDocumentMutationOwnership.RunAsync(this, async () =>
        {
            IReadOnlyList<LocalTaskList>? lists = null;
            var tasks = await SearchAsyncProfileDocumentCore1(query, page, token, value => lists = value);
            return new LocalTaskWorkspacePage(tasks, lists ?? throw new InvalidDataException("The task catalogue read is unavailable."));
        }, token);
    private IReadOnlyList<LocalTaskList> CaptureStoredTaskLists() => observedTaskLists.Select(list => list with
        { StoreIncarnationId = observedTaskIdentity?.StoreIncarnationId }).ToArray();
    public Task<LocalTaskWorkspaceSave> SaveTaskWithListsAsync(LocalTaskItem? expected, LocalTaskDraft draft, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(draft);
        if (draft.Id is not null && expected is null) throw new LocalTaskListConflictException();
        LocalTaskListPolicy.RequireExpectedTask(expected, expected, draft);
        return ProfileDocumentMutationOwnership.RunAsync(this, async () =>
        {
            IReadOnlyList<LocalTaskList>? lists = null;
            var task = await SaveAsyncProfileDocumentCore4(draft, token, expected, value => lists = value);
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
        ProfileDocumentMutationOwnership.RunAsync(this, async () =>
        {
            await mutationGate.WaitAsync(token);
            try
            {
                await using var processLock = await AcquireProcessLockAsync(token);
                try
                {
                    // Keyed list creation never hides a committed primary behind older recovery data.
                    var tasks = (File.Exists(path) ? await ReadDocumentAsync(path, token) : await ReadAllAsync(token)).ToList();
                    var store = (observedTaskIdentity ??= LocalTaskIdentityState.Create()).StoreIncarnationId;
                    var change = mutation(observedTaskLists, store);
                    if (!change.Changed)
                    {
                        if (!File.Exists(path)) await WriteAsync(tasks, token);
                        else await CompletePublishedWriteAsync().ConfigureAwait(false);
                        var acknowledged = CaptureStoredTaskLists(); observedTaskLists = acknowledged;
                        return change with { Lists = acknowledged, List = change.List is { } previous ? acknowledged.Single(list => list.Id == previous.Id) : null };
                    }
                    if (change.RemovedListId is { } removed)
                        for (var i = 0; i < tasks.Count; i++)
                            if (tasks[i].ListId == removed) tasks[i] = tasks[i] with { ListId = null };
                    observedTaskLists = change.Lists;
                    await WriteAsync(tasks, token);
                    // Return the original write's assigned namespace, including declared older-copy recovery.
                    var stored = observedTaskLists.Select(list => list with
                        { StoreIncarnationId = observedTaskIdentity!.StoreIncarnationId }).ToArray();
                    observedTaskLists = stored;
                    return change with { Lists = stored, List = change.List is { } item ? stored.Single(list => list.Id == item.Id) : null };
                }
                catch (Exception body) { processLock.RecordBodyFailure(body); throw; }
            }
            finally { mutationGate.Release(); }
        }, token);
}
