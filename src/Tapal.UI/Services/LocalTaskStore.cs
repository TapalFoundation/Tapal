using Tapal.Data.Store;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Platform;

namespace Tapal.App.Services;

public sealed record LocalTaskDocument(
    int SchemaVersion,
    IReadOnlyList<LocalTaskItem> Tasks)
{
    public string? StoreIncarnationId { get; init; }
    public long? LastTaskIncarnation { get; init; }
    public IReadOnlyList<LocalTaskList> Lists { get; init; } = Array.Empty<LocalTaskList>();
}

public sealed record EncryptedLocalTaskDocument(
    int SchemaVersion,
    string Algorithm,
    string Nonce,
    string Ciphertext,
    string Tag);

public sealed partial class LocalTaskStore : ILocalTaskListStore, ILocalTaskStore, ILocalTaskConditionalMutationStore, ILocalTaskReminderNotificationCommitStore, ILocalTaskReferenceStore
{
    public const int CurrentSchemaVersion = 6;

    private const int MaximumTitleLength = 500;
    private const int MaximumNotesLength = 8_000;
    private const int MaximumSourceLabelLength = 1_000;
    private const int EncryptionKeySize = 32;
    private const int NonceSize = 12;
    private const int AuthenticationTagSize = 16;
    private const string EncryptionAlgorithm = "AES-256-GCM";
    private const string EncryptionKeyName = "tapal.local-tasks.key.v1";

    private static readonly TimeSpan LockTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan LockRetryDelay = TimeSpan.FromMilliseconds(25);

    private static readonly byte[] EncryptionContext =
        "Tapal.LocalTasks.v1"u8.ToArray();

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new LocalTaskPriorityJsonConverter(), new JsonStringEnumConverter() }
    };

    private readonly string path;
    private readonly string backupPath;
    private readonly string lockPath;
    private readonly SemaphoreSlim mutationGate = new(1, 1);
    private readonly ISecretStore secretStore;
    // Only the latest fully validated read under mutationGate. Persisted even
    // when the task list becomes empty; never inferred from row IDs.
    private LocalTaskIdentityState? observedTaskIdentity;
    // Captured only by the same complete read under mutationGate; retained by every task write.
    private IReadOnlyList<LocalTaskList> observedTaskLists = Array.Empty<LocalTaskList>();

    public LocalTaskStore(IPlatformServices platformServices)
    {
        path = Path.Combine(platformServices.Paths.DataDirectory, "local-tasks.json");
        backupPath = $"{path}.backup";
        lockPath = $"{path}.lock";
        secretStore = platformServices.SecretStore;
    }

    public Task<PageResult<LocalTaskItem>> SearchAsync(
        LocalTaskQuery query,
        PageRequest page,
        CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => SearchAsyncProfileDocumentCore1(query, page, cancellationToken), cancellationToken);

    private async Task<PageResult<LocalTaskItem>> SearchAsyncProfileDocumentCore1(
        LocalTaskQuery query,
        PageRequest page,
        CancellationToken cancellationToken,
        Action<IReadOnlyList<LocalTaskList>>? captureLists = null)
    {
        ArgumentNullException.ThrowIfNull(query);
        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            var policy = LocalTaskQueryPolicy.Capture(query);
            var tasks = policy.Apply(await ReadAllAsync(cancellationToken)).ToArray();
            captureLists?.Invoke(observedTaskLists.ToArray());
            var offset = Math.Max(0, page.Offset);
            var limit = Math.Clamp(page.Limit, 1, 500);
            return new PageResult<LocalTaskItem>(
                tasks.Skip(offset).Take(limit).ToArray(),
                offset,
                limit,
                tasks.Length,
                offset + limit < tasks.Length);
        }
        finally
        {
            mutationGate.Release();
        }
    }

    public Task<IReadOnlyList<LocalTaskItem>> ListAsync(
        bool includeClosed,
        CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => ListAsyncProfileDocumentCore2(includeClosed, cancellationToken), cancellationToken);

    private async Task<IReadOnlyList<LocalTaskItem>> ListAsyncProfileDocumentCore2(
        bool includeClosed,
        CancellationToken cancellationToken)
    {
        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            var tasks = await ReadAllAsync(cancellationToken);
            return LocalTaskQueryPolicy.Capture(new LocalTaskQuery(IncludeClosed: includeClosed))
                .Apply(tasks).ToArray();
        }
        finally
        {
            mutationGate.Release();
        }
    }

    public Task<LocalTaskItem?> GetAsync(
        string taskId,
        CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => GetAsyncProfileDocumentCore3(taskId, cancellationToken), cancellationToken);

    private async Task<LocalTaskItem?> GetAsyncProfileDocumentCore3(
        string taskId,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskId);
        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            var tasks = await ReadAllAsync(cancellationToken);
            var index = FindUniqueTaskIndex(tasks, taskId);
            return index < 0 ? null : tasks[index];
        }
        finally
        {
            mutationGate.Release();
        }
    }

    public Task<LocalTaskItem> SaveAsync(
        LocalTaskDraft draft,
        CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => SaveAsyncProfileDocumentCore4(draft, cancellationToken), cancellationToken);

    private async Task<LocalTaskItem> SaveAsyncProfileDocumentCore4(
        LocalTaskDraft draft,
        CancellationToken cancellationToken,
        LocalTaskItem? expected = null, Action<IReadOnlyList<LocalTaskList>>? captureLists = null)
    {
        ArgumentNullException.ThrowIfNull(draft);
        ValidateDraft(draft);
        var creationOperationId = LocalTaskCreationIdentity.Normalize(draft);

        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            await using var processLock = await AcquireProcessLockAsync(cancellationToken);
            try
            {
                // A keyed create must never replace a damaged primary from an older
                // backup: that could hide a committed first attempt or other edits.
                var tasks = (creationOperationId is not null && File.Exists(path)
                    ? await ReadDocumentAsync(path, cancellationToken)
                    : await ReadAllAsync(cancellationToken)).ToList();
                if (creationOperationId is not null)
                {
                    var committedIndex = FindUniqueTaskIndex(
                        tasks, LocalTaskCreationIdentity.TaskId(creationOperationId));
                    var committedTask = committedIndex < 0 ? null : tasks[committedIndex];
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
                            if (!File.Exists(path))
                            {
                                await WriteAsync(tasks, CancellationToken.None);
                            }
                            else
                            {
                                await CompletePublishedWriteAsync().ConfigureAwait(false);
                            }
                        }
                        catch (Exception exception)
                        {
                            throw new LocalTaskCreateOutcomeException(
                                committedTask.Id, creationOperationId, committed: true, exception);
                        }

                        captureLists?.Invoke(CaptureStoredTaskLists());
                        return committedTask;
                    }
                }

                var now = DateTimeOffset.UtcNow;
                var existingIndex = string.IsNullOrWhiteSpace(draft.Id)
                    ? -1
                    : FindUniqueTaskIndex(tasks, draft.Id!);
                var existing = existingIndex < 0 ? null : tasks[existingIndex];
                if (!string.IsNullOrWhiteSpace(draft.Id) && existing is null)
                {
                    throw new KeyNotFoundException("The task no longer exists.");
                }

                LocalTaskListPolicy.RequireExpectedTask(expected, existing, draft);
                var listId = LocalTaskListPolicy.Resolve(draft.ListAssignment, existing, observedTaskLists);
                var normalizedStatus = draft.Status;
                var normalizedReminderAtUtc = draft.ReminderAtUtc?.ToUniversalTime();
                var preserveReminderState = existing is not null &&
                    IsActive(existing.Status) &&
                    IsActive(normalizedStatus) &&
                    existing.ReminderAtUtc == normalizedReminderAtUtc;
                var sourceIdentity = LocalTaskSourceIdentity.ResolveForSave(draft, existing);
                var item = new LocalTaskItem(
                    existing?.Id ?? (creationOperationId is null
                        ? $"task-{Guid.NewGuid():N}"
                        : LocalTaskCreationIdentity.TaskId(creationOperationId)),
                    NormalizeRequired(draft.Title, MaximumTitleLength),
                    NormalizeOptional(draft.Notes, MaximumNotesLength) ?? string.Empty,
                    normalizedStatus,
                    existing?.CreatedAtUtc ?? now,
                    now,
                    draft.DueAtUtc?.ToUniversalTime(),
                    normalizedReminderAtUtc,
                    normalizedStatus == LocalTaskStatus.Completed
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
                    IsActive(normalizedStatus) && normalizedReminderAtUtc is not null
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
                    ? AllocateDocumentTaskIdentity().Assign(item)
                    : item with
                    {
                        TaskStoreIncarnationId = existing.TaskStoreIncarnationId,
                        TaskIncarnation = existing.TaskIncarnation
                    };

                if (existing is not null)
                {
                    tasks.Remove(existing);
                }

                tasks.Add(item);
                observedTaskLists = LocalTaskListPolicy.ChangeMembership(observedTaskLists, existing?.ListId, item.ListId, now);
                try
                {
                    await WriteAsync(tasks, cancellationToken);
                }
                catch (Exception exception) when (creationOperationId is not null)
                {
                    LocalTaskItem? committedTask = null;
                    try
                    {
                        if (File.Exists(path))
                        {
                            committedTask = (await ReadDocumentAsync(path, CancellationToken.None))
                                .FirstOrDefault(task => LocalTaskCreationIdentity.Matches(task, creationOperationId));
                        }
                    }
                    catch (Exception) { /* The durable outcome is uncertain; retain the creation ID. */ }

                    if (committedTask is not null)
                    {
                        try
                        {
                            await CompletePublishedWriteAsync().ConfigureAwait(false);
                            captureLists?.Invoke(CaptureStoredTaskLists());
                            return committedTask;
                        }
                        catch (Exception completionException)
                        {
                            throw new LocalTaskCreateOutcomeException(
                                item.Id, creationOperationId, committed: true, completionException);
                        }
                    }

                    throw new LocalTaskCreateOutcomeException(
                        item.Id, creationOperationId, committed: false, exception);
                }
                captureLists?.Invoke(CaptureStoredTaskLists());
                return item;
            }
            catch (Exception documentBodyFailure)
            {
                processLock.RecordBodyFailure(documentBodyFailure);
                throw;
            }
        }
        finally
        {
            mutationGate.Release();
        }
    }

    public Task<LocalTaskItem> SetStatusAsync(
        string taskId,
        LocalTaskStatus status,
        CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => SetStatusAsyncProfileDocumentCore5(taskId, status, cancellationToken), cancellationToken);

    private Task<LocalTaskItem> SetStatusAsyncProfileDocumentCore5(
        string taskId,
        LocalTaskStatus status,
        CancellationToken cancellationToken) =>
        MutateAsync(
            taskId,
            task =>
            {
                var reactivated = !IsActive(task.Status) && IsActive(status);
                return task with
                {
                    Status = status,
                    UpdatedAtUtc = DateTimeOffset.UtcNow,
                    CompletedAtUtc = status == LocalTaskStatus.Completed
                        ? task.CompletedAtUtc ?? DateTimeOffset.UtcNow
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

    public Task<LocalTaskItem> RequestWritebackReviewAsync(
        string taskId,
        string? providerAccountId,
        CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => RequestWritebackReviewAsyncProfileDocumentCore6(taskId, providerAccountId, cancellationToken), cancellationToken);

    private Task<LocalTaskItem> RequestWritebackReviewAsyncProfileDocumentCore6(
        string taskId,
        string? providerAccountId,
        CancellationToken cancellationToken) =>
        MutateAsync(
            taskId,
            task => task with
            {
                WritebackReviewState = TaskWritebackReviewState.ReviewRequested,
                WritebackProviderAccountId = NormalizeOptional(providerAccountId, MaximumSourceLabelLength),
                UpdatedAtUtc = DateTimeOffset.UtcNow
            },
            cancellationToken);

    public Task<LocalTaskItem> KeepLocalAsync(
        string taskId,
        CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => KeepLocalAsyncProfileDocumentCore7(taskId, cancellationToken), cancellationToken);

    private Task<LocalTaskItem> KeepLocalAsyncProfileDocumentCore7(
        string taskId,
        CancellationToken cancellationToken) =>
        MutateAsync(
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
        CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => TrySetStatusIfCurrentAsyncProfileDocumentCore8(expected, status, cancellationToken), cancellationToken);

    private Task<LocalTaskItem?> TrySetStatusIfCurrentAsyncProfileDocumentCore8(
        LocalTaskItem expected, LocalTaskStatus status,
        CancellationToken cancellationToken) =>
        TryMutateIfCurrentAsync(expected, task =>
        {
            var reactivated = !IsActive(task.Status) && IsActive(status);
            return task with
            {
                Status = status,
                UpdatedAtUtc = DateTimeOffset.UtcNow,
                CompletedAtUtc = status == LocalTaskStatus.Completed
                    ? task.CompletedAtUtc ?? DateTimeOffset.UtcNow : null,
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
        CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => TryRequestWritebackReviewIfCurrentAsyncProfileDocumentCore9(expected, providerAccountId, cancellationToken), cancellationToken);

    private Task<LocalTaskItem?> TryRequestWritebackReviewIfCurrentAsyncProfileDocumentCore9(
        LocalTaskItem expected, string? providerAccountId,
        CancellationToken cancellationToken) =>
        TryMutateIfCurrentAsync(expected, task => task with
        {
            WritebackReviewState = TaskWritebackReviewState.ReviewRequested,
            WritebackProviderAccountId = NormalizeOptional(providerAccountId, MaximumSourceLabelLength),
            UpdatedAtUtc = DateTimeOffset.UtcNow
        }, cancellationToken);

    public Task<LocalTaskItem?> TryKeepLocalIfCurrentAsync(
        LocalTaskItem expected, CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => TryKeepLocalIfCurrentAsyncProfileDocumentCore10(expected, cancellationToken), cancellationToken);

    private Task<LocalTaskItem?> TryKeepLocalIfCurrentAsyncProfileDocumentCore10(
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
        CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => MarkRemindersNotifiedAsyncProfileDocumentCore11(taskIds, notifiedAtUtc, cancellationToken), cancellationToken);

    private async Task MarkRemindersNotifiedAsyncProfileDocumentCore11(
        IReadOnlyCollection<string> taskIds,
        DateTimeOffset notifiedAtUtc,
        CancellationToken cancellationToken)
    {
        var ids = taskIds
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (ids.Count == 0)
        {
            return;
        }

        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            await using var processLock = await AcquireProcessLockAsync(cancellationToken);
            try
            {
                var storedTasks = await ReadAllAsync(cancellationToken);
                EnsureUnambiguousTaskIds(storedTasks, ids);
                var tasks = storedTasks
                    .Select(task => ids.Contains(task.Id) && IsActive(task.Status)
                        ? task with
                        {
                            ReminderNotifiedAtUtc = notifiedAtUtc.ToUniversalTime(),
                            NativeReminderScheduledAtUtc = null,
                            NativeReminderScheduledForUtc = null,
                            UpdatedAtUtc = DateTimeOffset.UtcNow
                        }
                        : task)
                    .ToArray();
                await WriteAsync(tasks, cancellationToken);
            }
            catch (Exception documentBodyFailure)
            {
                processLock.RecordBodyFailure(documentBodyFailure);
                throw;
            }
        }
        finally
        {
            mutationGate.Release();
        }
    }

    public Task MarkReminderSnapshotsNotifiedAsync(
        IReadOnlyCollection<LocalTaskReminderSnapshot> reminders,
        DateTimeOffset notifiedAtUtc,
        CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => MarkReminderSnapshotsNotifiedAsyncProfileDocumentCore12(reminders, notifiedAtUtc, cancellationToken), cancellationToken);

    private async Task MarkReminderSnapshotsNotifiedAsyncProfileDocumentCore12(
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
        CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => MarkReminderSnapshotsNotifiedWithReceiptAsyncProfileDocumentCore13(reminders, notifiedAtUtc, cancellationToken), cancellationToken);

    private async Task<LocalTaskReminderNotificationCommitReceipt> MarkReminderSnapshotsNotifiedWithReceiptAsyncProfileDocumentCore13(
        IReadOnlyCollection<LocalTaskReminderSnapshot> reminders,
        DateTimeOffset notifiedAtUtc,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(reminders);
        // Freeze the caller batch before the first storage await.
        var originalSnapshots = reminders.ToArray();
        var expected = originalSnapshots.Where(reminder => !string.IsNullOrWhiteSpace(reminder.TaskId))
            .ToLookup(reminder => reminder.TaskId, StringComparer.OrdinalIgnoreCase);
        if (expected.Count == 0) return new(originalSnapshots.Length, 0);

        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            await using var processLock = await AcquireProcessLockAsync(cancellationToken);
            try
            {
                var storedTasks = await ReadAllAsync(cancellationToken);
                EnsureUnambiguousTaskIds(storedTasks, expected.Select(group => group.Key));
                var changed = false;
                var acknowledgedCount = 0;
                var tasks = storedTasks
                    .Select(task =>
                    {
                        if (!IsActive(task.Status) || task.ReminderNotifiedAtUtc is not null ||
                            !expected[task.Id].Any(reminder => MatchesReminder(task, reminder)))
                            return task;
                        changed = true;
                        if (expected[task.Id].Any(reminder =>
                                Guid.TryParseExact(reminder.ReminderVersion, "N", out _) &&
                                MatchesReminder(task, reminder)))
                            acknowledgedCount++;
                        return task with
                        {
                            ReminderNotifiedAtUtc = notifiedAtUtc.ToUniversalTime(),
                            NativeReminderScheduledAtUtc = null,
                            NativeReminderScheduledForUtc = null,
                            UpdatedAtUtc = DateTimeOffset.UtcNow
                        };
                    })
                    .ToArray();
                if (changed) await WriteAsync(tasks, cancellationToken);
                return new(originalSnapshots.Length, acknowledgedCount);
            }
            catch (Exception documentBodyFailure)
            {
                processLock.RecordBodyFailure(documentBodyFailure);
                throw;
            }
        }
        finally
        {
            mutationGate.Release();
        }
    }

    public Task ReplaceNativeReminderScheduleStateAsync(
        IReadOnlyDictionary<string, DateTimeOffset> scheduledForByTaskId,
        DateTimeOffset acceptedAtUtc,
        IReadOnlySet<string>? retainedTaskIds,
        CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => ReplaceNativeReminderScheduleStateAsyncProfileDocumentCore14(scheduledForByTaskId, acceptedAtUtc, retainedTaskIds, cancellationToken), cancellationToken);

    private async Task ReplaceNativeReminderScheduleStateAsyncProfileDocumentCore14(
        IReadOnlyDictionary<string, DateTimeOffset> scheduledForByTaskId,
        DateTimeOffset acceptedAtUtc,
        IReadOnlySet<string>? retainedTaskIds,
        CancellationToken cancellationToken)
    {
        var retainedIds = retainedTaskIds is null
            ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            : retainedTaskIds.Where(id => !string.IsNullOrWhiteSpace(id))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var normalized = scheduledForByTaskId
            .Where(entry => !string.IsNullOrWhiteSpace(entry.Key))
            .ToDictionary(
                entry => entry.Key,
                entry => entry.Value.ToUniversalTime(),
                StringComparer.OrdinalIgnoreCase);

        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            await using var processLock = await AcquireProcessLockAsync(cancellationToken);
            try
            {
                var storedTasks = await ReadAllAsync(cancellationToken);
                EnsureUnambiguousTaskIds(storedTasks, normalized.Keys.Concat(retainedIds));
                var tasks = storedTasks
                    .Select(task =>
                    {
                        if (!IsActive(task.Status) ||
                            task.ReminderAtUtc is null ||
                            task.ReminderNotifiedAtUtc is not null)
                        {
                            return task with
                            {
                                NativeReminderScheduledAtUtc = null,
                                NativeReminderScheduledForUtc = null
                            };
                        }

                        if (normalized.TryGetValue(task.Id, out var scheduledForUtc))
                        {
                            return task with
                            {
                                NativeReminderScheduledAtUtc = acceptedAtUtc.ToUniversalTime(),
                                NativeReminderScheduledForUtc = scheduledForUtc
                            };
                        }

                        return retainedIds.Contains(task.Id)
                            ? task
                            : task with
                            {
                                NativeReminderScheduledAtUtc = null,
                                NativeReminderScheduledForUtc = null
                            };
                    })
                    .ToArray();
                await WriteAsync(tasks, cancellationToken);
            }
            catch (Exception documentBodyFailure)
            {
                processLock.RecordBodyFailure(documentBodyFailure);
                throw;
            }
        }
        finally
        {
            mutationGate.Release();
        }
    }

    public Task ReplaceNativeReminderSnapshotScheduleStateAsync(
        IReadOnlyDictionary<LocalTaskReminderSnapshot, DateTimeOffset> scheduledForByReminder,
        DateTimeOffset acceptedAtUtc,
        IReadOnlyCollection<LocalTaskReminderSnapshot> observedScheduledReminders,
        IReadOnlyCollection<LocalTaskReminderSnapshot>? retainedReminders,
        CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => ReplaceNativeReminderSnapshotScheduleStateAsyncProfileDocumentCore15(scheduledForByReminder, acceptedAtUtc, observedScheduledReminders, retainedReminders, cancellationToken), cancellationToken);

    private async Task ReplaceNativeReminderSnapshotScheduleStateAsyncProfileDocumentCore15(
        IReadOnlyDictionary<LocalTaskReminderSnapshot, DateTimeOffset> scheduledForByReminder,
        DateTimeOffset acceptedAtUtc,
        IReadOnlyCollection<LocalTaskReminderSnapshot> observedScheduledReminders,
        IReadOnlyCollection<LocalTaskReminderSnapshot>? retainedReminders,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scheduledForByReminder);
        ArgumentNullException.ThrowIfNull(observedScheduledReminders);
        var scheduled = scheduledForByReminder
            .Where(entry => !string.IsNullOrWhiteSpace(entry.Key.TaskId))
            .ToLookup(entry => entry.Key.TaskId, StringComparer.OrdinalIgnoreCase);
        var retained = (retainedReminders ?? [])
            .Where(reminder => !string.IsNullOrWhiteSpace(reminder.TaskId))
            .ToLookup(reminder => reminder.TaskId, StringComparer.OrdinalIgnoreCase);
        var observed = observedScheduledReminders
            .Where(reminder => !string.IsNullOrWhiteSpace(reminder.TaskId))
            .ToLookup(reminder => reminder.TaskId, StringComparer.OrdinalIgnoreCase);

        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            await using var processLock = await AcquireProcessLockAsync(cancellationToken);
            try
            {
                var storedTasks = await ReadAllAsync(cancellationToken);
                EnsureUnambiguousTaskIds(storedTasks,
                    scheduled.Select(group => group.Key)
                        .Concat(retained.Select(group => group.Key))
                        .Concat(observed.Select(group => group.Key)));
                var tasks = storedTasks
                    .Select(task =>
                    {
                        if (!IsActive(task.Status) || task.ReminderAtUtc is null ||
                            task.ReminderNotifiedAtUtc is not null)
                            return task with { NativeReminderScheduledAtUtc = null, NativeReminderScheduledForUtc = null };
                        var accepted = scheduled[task.Id]
                            .FirstOrDefault(entry => MatchesReminder(task, entry.Key));
                        if (accepted.Key is not null)
                        {
                            var scheduledFor = accepted.Value.ToUniversalTime();
                            return task with
                            {
                                NativeReminderScheduledAtUtc = task.NativeReminderScheduledAtUtc is { } existingAt &&
                                    task.NativeReminderScheduledForUtc == scheduledFor
                                    ? existingAt
                                    : acceptedAtUtc.ToUniversalTime(),
                                NativeReminderScheduledForUtc = scheduledFor
                            };
                        }
                        return retained[task.Id].Any(reminder => MatchesReminder(task, reminder))
                            ? task
                            : observed[task.Id].Any(reminder => MatchesReminder(task, reminder))
                                ? task with { NativeReminderScheduledAtUtc = null, NativeReminderScheduledForUtc = null }
                                : task;
                    })
                    .ToArray();
                await WriteAsync(tasks, cancellationToken);
            }
            catch (Exception documentBodyFailure)
            {
                processLock.RecordBodyFailure(documentBodyFailure);
                throw;
            }
        }
        finally
        {
            mutationGate.Release();
        }
    }

    private static bool MatchesReminder(LocalTaskItem task, LocalTaskReminderSnapshot reminder) =>
        string.Equals(task.Id, reminder.TaskId, StringComparison.OrdinalIgnoreCase) &&
        task.ReminderAtUtc == reminder.ReminderAtUtc.ToUniversalTime() &&
        string.Equals(task.ReminderVersion, reminder.ReminderVersion, StringComparison.Ordinal);

    private static string NewReminderVersion() => Guid.NewGuid().ToString("N");

    private static void EnsureUnambiguousTaskIds(
        IReadOnlyList<LocalTaskItem> tasks,
        IEnumerable<string> taskIds)
    {
        var requested = taskIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (requested.Count == 0)
        {
            return;
        }

        var matched = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var task in tasks)
        {
            if (requested.Contains(task.Id) && !matched.Add(task.Id))
            {
                throw new InvalidDataException("Multiple local tasks share the same case-insensitive ID.");
            }
        }
    }

    private static int FindUniqueTaskIndex(IReadOnlyList<LocalTaskItem> tasks, string taskId)
    {
        var match = -1;
        for (var index = 0; index < tasks.Count; index++)
        {
            if (!string.Equals(tasks[index].Id, taskId, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (match >= 0)
            {
                throw new InvalidDataException("Multiple local tasks share the same case-insensitive ID.");
            }

            match = index;
        }

        return match;
    }

    public Task DeleteAsync(string taskId, CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => DeleteAsyncProfileDocumentCore16(taskId, cancellationToken), cancellationToken);

    private async Task DeleteAsyncProfileDocumentCore16(string taskId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskId);
        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            await using var processLock = await AcquireProcessLockAsync(cancellationToken);
            try
            {
                var tasks = (await ReadAllAsync(cancellationToken)).ToList();
                var index = FindUniqueTaskIndex(tasks, taskId);
                if (index < 0)
                {
                    throw new KeyNotFoundException("The task no longer exists.");
                }

                observedTaskLists = LocalTaskListPolicy.ChangeMembership(observedTaskLists, tasks[index].ListId, null, DateTimeOffset.UtcNow);
                tasks.RemoveAt(index);
                await WriteAsync(tasks, cancellationToken);
            }
            catch (Exception documentBodyFailure)
            {
                processLock.RecordBodyFailure(documentBodyFailure);
                throw;
            }
        }
        finally
        {
            mutationGate.Release();
        }
    }

    public Task<bool> TryDeleteIfCurrentAsync(
        LocalTaskItem expected, CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => TryDeleteIfCurrentAsyncProfileDocumentCore17(expected, cancellationToken), cancellationToken);

    private async Task<bool> TryDeleteIfCurrentAsyncProfileDocumentCore17(
        LocalTaskItem expected, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentException.ThrowIfNullOrWhiteSpace(expected.Id);
        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            await using var processLock = await AcquireProcessLockAsync(cancellationToken);
            try
            {
                var tasks = (await ReadAllAsync(cancellationToken)).ToList();
                var index = FindUniqueTaskIndex(tasks, expected.Id);
                if (index < 0 || !Equals(tasks[index], expected)) return false;
                observedTaskLists = LocalTaskListPolicy.ChangeMembership(observedTaskLists, tasks[index].ListId, null, DateTimeOffset.UtcNow);
                tasks.RemoveAt(index);
                await WriteAsync(tasks, cancellationToken);
                return true;
            }
            catch (Exception documentBodyFailure)
            {
                processLock.RecordBodyFailure(documentBodyFailure);
                throw;
            }
        }
        finally
        {
            mutationGate.Release();
        }
    }

    private async Task<LocalTaskItem?> TryMutateIfCurrentAsync(
        LocalTaskItem expected,
        Func<LocalTaskItem, LocalTaskItem> mutation,
        CancellationToken cancellationToken,
        bool adoptIncarnation = false)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentException.ThrowIfNullOrWhiteSpace(expected.Id);
        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            await using var processLock = await AcquireProcessLockAsync(cancellationToken);
            try
            {
                var tasks = (await ReadAllAsync(cancellationToken)).ToList();
                var index = FindUniqueTaskIndex(tasks, expected.Id);
                if (index < 0 || !Equals(tasks[index], expected)) return null;
                var item = mutation(tasks[index]);
                if (adoptIncarnation)
                {
                    if (LocalTaskReferenceIdentity.TryCapture(item) is not null) return item;
                    item = AllocateDocumentTaskIdentity().Assign(item);
                }
                tasks[index] = item;
                await WriteAsync(tasks, cancellationToken);
                return item;
            }
            catch (Exception documentBodyFailure)
            {
                processLock.RecordBodyFailure(documentBodyFailure);
                throw;
            }
        }
        finally
        {
            mutationGate.Release();
        }
    }

    private async Task<LocalTaskItem> MutateAsync(
        string taskId,
        Func<LocalTaskItem, LocalTaskItem> mutation,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskId);
        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            await using var processLock = await AcquireProcessLockAsync(cancellationToken);
            try
            {
                var tasks = (await ReadAllAsync(cancellationToken)).ToList();
                var index = FindUniqueTaskIndex(tasks, taskId);
                if (index < 0)
                {
                    throw new KeyNotFoundException("The task no longer exists.");
                }

                var item = mutation(tasks[index]);
                tasks[index] = item;
                await WriteAsync(tasks, cancellationToken);
                return item;
            }
            catch (Exception documentBodyFailure)
            {
                processLock.RecordBodyFailure(documentBodyFailure);
                throw;
            }
        }
        finally
        {
            mutationGate.Release();
        }
    }

    private async Task<IReadOnlyList<LocalTaskItem>> ReadAllAsync(CancellationToken cancellationToken)
    {
        observedTaskIdentity = null;
        observedTaskLists = Array.Empty<LocalTaskList>();
        if (!File.Exists(path))
        {
            return File.Exists(backupPath)
                ? await ReadBackupAsync(
                    new FileNotFoundException("The primary local task file is missing.", path),
                    cancellationToken)
                : [];
        }

        try
        {
            return await ReadDocumentAsync(path, cancellationToken);
        }
        catch (Exception exception) when (
            IsRecoverableReadException(exception))
        {
            if (!File.Exists(backupPath))
            {
                throw new InvalidDataException(
                    "Local tasks could not be read. The task file was left unchanged for recovery.",
                    exception);
            }

            return await ReadBackupAsync(exception, cancellationToken);
        }
    }

    private async Task<IReadOnlyList<LocalTaskItem>> ReadBackupAsync(
        Exception primaryException,
        CancellationToken cancellationToken)
    {
        try
        {
            var recovered = await ReadDocumentAsync(backupPath, cancellationToken);
            // This declared older-copy recovery can roll the allocator back.
            // Do not issue live claims from it; the next original write creates
            // a fresh namespace, and an explicit current-row adoption is needed.
            observedTaskIdentity = null;
            observedTaskLists = observedTaskLists.Select(list => list with { StoreIncarnationId = null }).ToArray();
            return recovered.Select(task => task with
            {
                TaskStoreIncarnationId = null, TaskIncarnation = null
            }).ToArray();
        }
        catch (Exception backupException) when (
            IsRecoverableReadException(backupException))
        {
            throw new InvalidDataException(
                "Local tasks and their recovery copy could not be read. Both files were left unchanged.",
                new AggregateException(primaryException, backupException));
        }
    }

    private async Task<IReadOnlyList<LocalTaskItem>> ReadDocumentAsync(
        string documentPath,
        CancellationToken cancellationToken)
    {
        using var buffers = ProfileDocumentBufferScope.ReserveOptional();
        if (buffers is not null)
        {
            try
            {
                return await ReadDocumentAsyncWithOwnedBuffers(documentPath, cancellationToken, buffers);
            }
            catch (Exception body) { buffers.RecordBodyFailure(body); throw; }
        }

        var text = await ProfileDocumentPhysicalFile.ReadAllTextAsync(documentPath, cancellationToken);
        var encrypted = AppJsonSerializer.Deserialize<EncryptedLocalTaskDocument>(text, JsonOptions);
        if (encrypted is null ||
            !IsSupportedSchema(encrypted.SchemaVersion) ||
            !string.Equals(encrypted.Algorithm, EncryptionAlgorithm, StringComparison.Ordinal))
        {
            throw new InvalidDataException("The encrypted local task document has an unsupported schema.");
        }

        var key = await ReadEncryptionKeyAsync(createIfMissing: false, cancellationToken);
        byte[]? plaintext = null;
        try
        {
            var nonce = DecodeExact(encrypted.Nonce, NonceSize, "nonce");
            var ciphertext = Convert.FromBase64String(encrypted.Ciphertext);
            var tag = DecodeExact(encrypted.Tag, AuthenticationTagSize, "authentication tag");
            plaintext = new byte[ciphertext.Length];
            using var aesOwner = ProfileDocumentPhysicalScope<AesGcm>.Acquire(() => new AesGcm(key, AuthenticationTagSize));
            var aes = aesOwner.Actual;
            try
            {
                aes.Decrypt(nonce, ciphertext, tag, plaintext, EncryptionContext);

                var document = AppJsonSerializer.Deserialize<LocalTaskDocument>(plaintext, JsonOptions);
                if (document is null ||
                    !IsSupportedSchema(document.SchemaVersion) ||
                    document.SchemaVersion != encrypted.SchemaVersion ||
                    document.Tasks is null)
                {
                    throw new InvalidDataException("The local task document has an unsupported schema.");
                }

                return ObserveDocumentTaskIdentities(document);
            }
            catch (Exception documentBodyFailure)
            {
                aesOwner.RecordBodyFailure(documentBodyFailure);
                throw;
            }
        }
        catch (FormatException exception)
        {
            throw new InvalidDataException("The encrypted local task document is malformed.", exception);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            if (plaintext is not null)
            {
                CryptographicOperations.ZeroMemory(plaintext);
            }
        }
    }

    private async Task WriteAsync(
        IReadOnlyList<LocalTaskItem> tasks,
        CancellationToken cancellationToken)
    {
        using var buffers = ProfileDocumentBufferScope.ReserveOptional();
        if (buffers is not null)
        {
            try
            {
                await WriteAsyncWithOwnedBuffers(tasks, cancellationToken, buffers);
                return;
            }
            catch (Exception body) { buffers.RecordBodyFailure(body); throw; }
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporaryPath = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            var document = CreateTaskDocument(tasks);
            var plaintext = AppJsonSerializer.SerializeToUtf8Bytes(document, JsonOptions);
            byte[]? key = null;
            EncryptedLocalTaskDocument encrypted;
            try
            {
                key = await ReadEncryptionKeyAsync(createIfMissing: true, cancellationToken);
                var nonce = RandomNumberGenerator.GetBytes(NonceSize);
                var ciphertext = new byte[plaintext.Length];
                var tag = new byte[AuthenticationTagSize];
                using var aesOwner = ProfileDocumentPhysicalScope<AesGcm>.Acquire(() => new AesGcm(key, AuthenticationTagSize));
                var aes = aesOwner.Actual;
                try
                {
                    aes.Encrypt(nonce, plaintext, ciphertext, tag, EncryptionContext);
                    encrypted = new EncryptedLocalTaskDocument(
                        CurrentSchemaVersion,
                        EncryptionAlgorithm,
                        Convert.ToBase64String(nonce),
                        Convert.ToBase64String(ciphertext),
                        Convert.ToBase64String(tag));
                }
                catch (Exception documentBodyFailure)
                {
                    aesOwner.RecordBodyFailure(documentBodyFailure);
                    throw;
                }
            }
            finally
            {
                if (key is not null)
                {
                    CryptographicOperations.ZeroMemory(key);
                }
                CryptographicOperations.ZeroMemory(plaintext);
            }

            await ProfileDocumentPhysicalFile.WriteAllTextAsync(
                temporaryPath,
                AppJsonSerializer.Serialize(encrypted, JsonOptions) + Environment.NewLine,
                cancellationToken);
            RestrictFilePermissions(temporaryPath);
            File.Move(temporaryPath, path, overwrite: true);
            await CompletePublishedWriteAsync().ConfigureAwait(false);
        }
        finally
        {
            try
            {
                File.Delete(temporaryPath);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    private async Task CompletePublishedWriteAsync()
    {
        if (Tapal.Data.Store.ProfileMutationDomain.CurrentPhysicalResources is null)
        {
            CompletePublishedWrite();
            return;
        }
        // The historical backup copy could not be canceled after publication.
        // Carry that same admitted producer through real read/write retirement.
        await using var source = ProfileDocumentPhysicalScope<FileStream>.Acquire(() =>
            new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan));
        try
        {
            await OwnerOnlyFileWriter.WriteAtomicAsync(backupPath,
                (target, token) => source.Actual.CopyToAsync(target, token), CancellationToken.None).ConfigureAwait(false);
            RestrictFilePermissions(path);
            RestrictFilePermissions(backupPath);
        }
        catch (Exception body) { source.RecordBodyFailure(body); throw; }
    }

    private void CompletePublishedWrite()
    {
        File.Copy(path, backupPath, overwrite: true);
        RestrictFilePermissions(path);
        RestrictFilePermissions(backupPath);
    }

    private async Task<byte[]> ReadEncryptionKeyAsync(
        bool createIfMissing,
        CancellationToken cancellationToken, ProfileDocumentBufferScope? returnedBufferOwner = null)
    {
        if (returnedBufferOwner is not null)
        {
            using var temporary = ProfileDocumentBufferScope.ReserveOptional() ??
                throw new InvalidOperationException("The actual selected key producer has no private physical custody.");
            try { return await ReadEncryptionKeyAsyncWithOwnedBuffers(createIfMissing, cancellationToken, temporary, returnedBufferOwner); }
            catch (Exception body) { temporary.RecordBodyFailure(body); returnedBufferOwner.RecordBodyFailure(body); throw; }
        }

        var encoded = await secretStore.ReadAsync(EncryptionKeyName, cancellationToken);
        if (string.IsNullOrWhiteSpace(encoded) && createIfMissing)
        {
            var generated = RandomNumberGenerator.GetBytes(EncryptionKeySize);
            try
            {
                encoded = await secretStore.GetOrCreateAsync(
                    EncryptionKeyName, Convert.ToBase64String(generated), cancellationToken);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(generated);
            }
        }

        if (string.IsNullOrWhiteSpace(encoded))
        {
            throw new InvalidDataException(
                "The local task encryption key is unavailable. Task files were left unchanged.");
        }

        try
        {
            return DecodeExact(encoded, EncryptionKeySize, "encryption key");
        }
        catch (InvalidDataException)
        {
            throw;
        }
        catch (FormatException exception)
        {
            throw new InvalidDataException(
                "The local task encryption key is invalid. Task files were left unchanged.",
                exception);
        }
    }

    private async Task<ProfileDocumentPhysicalScope<FileStream>> AcquireProcessLockAsync(CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(lockPath)!);
        var stopwatch = Stopwatch.StartNew();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var streamOwner = ProfileDocumentPhysicalScope<FileStream>.Acquire(() => new FileStream(
                    lockPath,
                    FileMode.OpenOrCreate,
                    FileAccess.ReadWrite,
                    FileShare.None,
                    bufferSize: 1,
                    FileOptions.Asynchronous | FileOptions.WriteThrough),
                    beforePhysicalRetirement: ProfileMutationDomain.CaptureCurrentLowerPhysicalRetirementGuard());
                var stream = streamOwner.Actual;
                try
                {
                    RestrictFilePermissions(lockPath);
                    return streamOwner;
                }
                catch (Exception body)
                {
                    await streamOwner.CloseFailedAcquisitionAsync(body);
                    throw;
                }
            }
            catch (IOException) when (stopwatch.Elapsed < LockTimeout)
            {
                await Task.Delay(LockRetryDelay, cancellationToken);
            }
            catch (IOException exception)
            {
                throw new TimeoutException(
                    "Tapal could not safely lock local tasks. Close other Tapal instances and retry.",
                    exception);
            }
        }
    }

    private static byte[] DecodeExact(string encoded, int expectedLength, string label, ProfileDocumentBufferScope? returnedBufferOwner = null)
    {
        if (returnedBufferOwner is not null)
        {
            try
            {
                var decoded = returnedBufferOwner.Produce(() => Convert.FromBase64String(encoded));
                if (decoded.Length == expectedLength) return decoded;
                var invalid = new InvalidDataException($"The local task {label} has an invalid length.");
                returnedBufferOwner.RecordBodyFailure(invalid);
                returnedBufferOwner.Clear(decoded);
                throw invalid;
            }
            catch (Exception body) { returnedBufferOwner.RecordBodyFailure(body); throw; }
        }

        var value = Convert.FromBase64String(encoded);
        if (value.Length == expectedLength)
        {
            return value;
        }

        CryptographicOperations.ZeroMemory(value);
        throw new InvalidDataException($"The local task {label} has an invalid length.");
    }

    private static bool IsRecoverableReadException(Exception exception) =>
        exception is JsonException or InvalidDataException or IOException or CryptographicException;

    public Task<LocalTaskItem?> ObserveReferenceAsync(LocalTaskReference reference, CancellationToken cancellationToken) =>
        LocalTaskReferenceObservation.ObserveAsync(this, reference, cancellationToken);

    public Task<LocalTaskItem?> TryAdoptReferenceIfCurrentAsync(LocalTaskItem expected, CancellationToken cancellationToken) =>
        ProfileDocumentMutationOwnership.RunAsync(this,
            () => TryMutateIfCurrentAsync(expected, static task => task, cancellationToken, adoptIncarnation: true), cancellationToken);

    private LocalTaskIdentityState AllocateDocumentTaskIdentity()
    {
        observedTaskIdentity = (observedTaskIdentity ?? LocalTaskIdentityState.Create()).Allocate();
        return observedTaskIdentity;
    }

    private LocalTaskDocument CreateTaskDocument(IReadOnlyList<LocalTaskItem> tasks)
    {
        var identity = observedTaskIdentity ??= LocalTaskIdentityState.Create();
        return new(CurrentSchemaVersion, tasks)
        {
            StoreIncarnationId = identity.StoreIncarnationId, LastTaskIncarnation = identity.LastIncarnation,
            Lists = observedTaskLists.Select(list => list with { StoreIncarnationId = identity.StoreIncarnationId }).ToArray()
        };
    }

    private IReadOnlyList<LocalTaskItem> ObserveDocumentTaskIdentities(LocalTaskDocument document)
    {
        if (document.SchemaVersion < 6 &&
            (document.Lists is null || document.Lists.Count != 0 || document.Tasks.Any(task => task.ListId is not null)))
            throw new InvalidDataException("The declared task schema cannot contain named lists or membership.");
        var lists = document.Lists ?? throw new InvalidDataException("The task list catalogue is missing.");
        LocalTaskListPolicy.ValidateCatalogue(lists, document.StoreIncarnationId);
        foreach (var task in document.Tasks) LocalTaskListPolicy.ValidateMembership(task.ListId, lists);
        if (document.Tasks.Any(task => !LocalTaskPriorityPolicy.IsSupported(task.Priority)))
            throw new InvalidDataException("The saved task priority is unsupported.");
        if (document.SchemaVersion < 5)
            document = document with { Tasks = document.Tasks.Select(task => task with
                { Priority = LocalTaskPriority.None }).ToArray() };
        if (document.SchemaVersion < 4)
        {
            observedTaskIdentity = null;
            observedTaskLists = lists;
            return document.Tasks.Select(task => task with
            {
                TaskStoreIncarnationId = null, TaskIncarnation = null,
                SourceAccountIncarnationId = document.SchemaVersion < 3 ? null : task.SourceAccountIncarnationId,
                SourceMessageLocalIncarnationToken = document.SchemaVersion < 3 ? null : task.SourceMessageLocalIncarnationToken
            }).ToArray();
        }
        var identity = LocalTaskIdentityState.Parse(document.StoreIncarnationId,
            document.LastTaskIncarnation?.ToString(System.Globalization.CultureInfo.InvariantCulture));
        var seen = new HashSet<long>();
        var rows = document.Tasks.Select(task =>
        {
            if (task.TaskIncarnation is { } incarnation &&
                (task.TaskStoreIncarnationId != identity.StoreIncarnationId || !seen.Add(incarnation)))
                throw new InvalidDataException("The task document has an ambiguous lifetime claim.");
            return identity.Attach(task);
        }).ToArray();
        observedTaskLists = lists;
        observedTaskIdentity = identity; // after complete validation, including every row
        return rows;
    }

    private static bool IsSupportedSchema(int schemaVersion) =>
        schemaVersion is 1 or 2 or 3 or 4 or 5 or CurrentSchemaVersion;

    private static bool IsActive(LocalTaskStatus status) =>
        status is LocalTaskStatus.Open or LocalTaskStatus.InProgress;

    private static void RestrictFilePermissions(string filePath)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        File.SetUnixFileMode(
            filePath,
            UnixFileMode.UserRead | UnixFileMode.UserWrite);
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

    private static string NormalizeRequired(string value, int maximumLength) =>
        value.Trim()[..Math.Min(value.Trim().Length, maximumLength)];

    private static string? NormalizeOptional(string? value, int maximumLength)
    {
        var normalized = value?.Trim();
        if (string.IsNullOrWhiteSpace(normalized))
        {
            return null;
        }

        return normalized[..Math.Min(normalized.Length, maximumLength)];
    }
    private async Task<IReadOnlyList<LocalTaskItem>> ReadDocumentAsyncWithOwnedBuffers(
        string documentPath, CancellationToken cancellationToken, ProfileDocumentBufferScope buffers)
    {
        var text = await ProfileDocumentPhysicalFile.ReadAllTextAsync(documentPath, cancellationToken);
        var encrypted = AppJsonSerializer.Deserialize<EncryptedLocalTaskDocument>(text, JsonOptions);
        if (encrypted is null ||
            !IsSupportedSchema(encrypted.SchemaVersion) ||
            !string.Equals(encrypted.Algorithm, EncryptionAlgorithm, StringComparison.Ordinal))
        {
            throw new InvalidDataException("The encrypted local task document has an unsupported schema.");
        }

        var key = await ReadEncryptionKeyAsync(createIfMissing: false, cancellationToken, buffers);
        byte[]? plaintext = null;
        try
        {
            var nonce = DecodeExact(encrypted.Nonce, NonceSize, "nonce", buffers);
            var ciphertext = buffers.Produce(() => Convert.FromBase64String(encrypted.Ciphertext));
            var tag = DecodeExact(encrypted.Tag, AuthenticationTagSize, "authentication tag", buffers);
            plaintext = buffers.Produce(() => new byte[ciphertext.Length]);
            using var aesOwner = ProfileDocumentPhysicalScope<AesGcm>.Acquire(() => new AesGcm(key, AuthenticationTagSize));
            var aes = aesOwner.Actual;
            try
            {
                aes.Decrypt(nonce, ciphertext, tag, plaintext, EncryptionContext);

                var document = AppJsonSerializer.Deserialize<LocalTaskDocument>(plaintext, JsonOptions);
                if (document is null ||
                    !IsSupportedSchema(document.SchemaVersion) ||
                    document.SchemaVersion != encrypted.SchemaVersion ||
                    document.Tasks is null)
                {
                    throw new InvalidDataException("The local task document has an unsupported schema.");
                }

                return ObserveDocumentTaskIdentities(document);
            }
            catch (Exception documentBodyFailure)
            {
                aesOwner.RecordBodyFailure(documentBodyFailure);
                throw;
            }
        }
        catch (FormatException exception)
        {
            var classified = new InvalidDataException("The encrypted local task document is malformed.", exception);
            buffers.RecordBodyFailure(classified); throw classified;
        }
        catch (Exception body) { buffers.RecordBodyFailure(body); throw; }
        finally
        {
            buffers.Clear(key);
            if (plaintext is not null)
            {
                buffers.Clear(plaintext);
            }
        }
    }

    private async Task WriteAsyncWithOwnedBuffers(
        IReadOnlyList<LocalTaskItem> tasks, CancellationToken cancellationToken, ProfileDocumentBufferScope buffers)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporaryPath = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            var document = CreateTaskDocument(tasks);
            var plaintext = buffers.Produce(() => AppJsonSerializer.SerializeToUtf8Bytes(document, JsonOptions));
            byte[]? key = null;
            EncryptedLocalTaskDocument encrypted;
            try
            {
                key = await ReadEncryptionKeyAsync(createIfMissing: true, cancellationToken, buffers);
                var nonce = buffers.Produce(() => RandomNumberGenerator.GetBytes(NonceSize));
                var ciphertext = buffers.Produce(() => new byte[plaintext.Length]);
                var tag = buffers.Produce(() => new byte[AuthenticationTagSize]);
                using var aesOwner = ProfileDocumentPhysicalScope<AesGcm>.Acquire(() => new AesGcm(key, AuthenticationTagSize));
                var aes = aesOwner.Actual;
                try
                {
                    aes.Encrypt(nonce, plaintext, ciphertext, tag, EncryptionContext);
                    encrypted = new EncryptedLocalTaskDocument(
                        CurrentSchemaVersion,
                        EncryptionAlgorithm,
                        Convert.ToBase64String(nonce),
                        Convert.ToBase64String(ciphertext),
                        Convert.ToBase64String(tag));
                }
                catch (Exception documentBodyFailure)
                {
                    aesOwner.RecordBodyFailure(documentBodyFailure);
                    throw;
                }
            }
            catch (Exception body) { buffers.RecordBodyFailure(body); throw; }
            finally
            {
                if (key is not null)
                {
                    buffers.Clear(key);
                }
                buffers.Clear(plaintext);
            }

            await ProfileDocumentPhysicalFile.WriteAllTextAsync(
                temporaryPath,
                AppJsonSerializer.Serialize(encrypted, JsonOptions) + Environment.NewLine,
                cancellationToken);
            RestrictFilePermissions(temporaryPath);
            File.Move(temporaryPath, path, overwrite: true);
            await CompletePublishedWriteAsync().ConfigureAwait(false);
        }
        finally
        {
            try
            {
                File.Delete(temporaryPath);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    private async Task<byte[]> ReadEncryptionKeyAsyncWithOwnedBuffers(
        bool createIfMissing, CancellationToken cancellationToken, ProfileDocumentBufferScope temporary,
        ProfileDocumentBufferScope returnedBufferOwner)
    {
        var encoded = await secretStore.ReadAsync(EncryptionKeyName, cancellationToken);
        if (string.IsNullOrWhiteSpace(encoded) && createIfMissing)
        {
            var generated = temporary.Produce(() => RandomNumberGenerator.GetBytes(EncryptionKeySize));
            try
            {
                encoded = await secretStore.GetOrCreateAsync(
                    EncryptionKeyName, Convert.ToBase64String(generated), cancellationToken);
            }
            catch (Exception body) { temporary.RecordBodyFailure(body); throw; }
            finally
            {
                temporary.Clear(generated);
            }
        }

        if (string.IsNullOrWhiteSpace(encoded))
        {
            throw new InvalidDataException(
                "The local task encryption key is unavailable. Task files were left unchanged.");
        }

        try
        {
            return DecodeExact(encoded, EncryptionKeySize, "encryption key", returnedBufferOwner);
        }
        catch (InvalidDataException)
        {
            throw;
        }
        catch (FormatException exception)
        {
            throw new InvalidDataException(
                "The local task encryption key is invalid. Task files were left unchanged.",
                exception);
        }
    }

}
