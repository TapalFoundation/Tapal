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
    IReadOnlyList<LocalTaskItem> Tasks);

public sealed record EncryptedLocalTaskDocument(
    int SchemaVersion,
    string Algorithm,
    string Nonce,
    string Ciphertext,
    string Tag);

public sealed class LocalTaskStore : ILocalTaskStore
{
    public const int CurrentSchemaVersion = 2;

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
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string path;
    private readonly string backupPath;
    private readonly string lockPath;
    private readonly SemaphoreSlim mutationGate = new(1, 1);
    private readonly ISecretStore secretStore;

    public LocalTaskStore(IPlatformServices platformServices)
    {
        path = Path.Combine(platformServices.Paths.DataDirectory, "local-tasks.json");
        backupPath = $"{path}.backup";
        lockPath = $"{path}.lock";
        secretStore = platformServices.SecretStore;
    }

    public async Task<PageResult<LocalTaskItem>> SearchAsync(
        LocalTaskQuery query,
        PageRequest page,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            var tasks = ApplyQuery(await ReadAllAsync(cancellationToken), query).ToArray();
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

    public async Task<IReadOnlyList<LocalTaskItem>> ListAsync(
        bool includeClosed,
        CancellationToken cancellationToken)
    {
        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            var tasks = await ReadAllAsync(cancellationToken);
            return tasks
                .Where(task => includeClosed || task.Status is LocalTaskStatus.Open or LocalTaskStatus.InProgress)
                .OrderBy(task => task.Status is LocalTaskStatus.Completed or LocalTaskStatus.Cancelled)
                .ThenBy(task => task.DueAtUtc is null)
                .ThenBy(task => task.DueAtUtc)
                .ThenByDescending(task => task.UpdatedAtUtc)
                .ToArray();
        }
        finally
        {
            mutationGate.Release();
        }
    }

    public async Task<LocalTaskItem?> GetAsync(
        string taskId,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskId);
        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            var tasks = await ReadAllAsync(cancellationToken);
            return tasks.FirstOrDefault(task =>
                string.Equals(task.Id, taskId, StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            mutationGate.Release();
        }
    }

    public async Task<LocalTaskItem> SaveAsync(
        LocalTaskDraft draft,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(draft);
        ValidateDraft(draft);

        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            await using var processLock = await AcquireProcessLockAsync(cancellationToken);
            var tasks = (await ReadAllAsync(cancellationToken)).ToList();
            var now = DateTimeOffset.UtcNow;
            var existing = string.IsNullOrWhiteSpace(draft.Id)
                ? null
                : tasks.FirstOrDefault(task =>
                    string.Equals(task.Id, draft.Id, StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrWhiteSpace(draft.Id) && existing is null)
            {
                throw new KeyNotFoundException("The task no longer exists.");
            }

            var normalizedStatus = draft.Status;
            var normalizedReminderAtUtc = draft.ReminderAtUtc?.ToUniversalTime();
            var preserveReminderState = existing is not null &&
                IsActive(existing.Status) &&
                IsActive(normalizedStatus) &&
                existing.ReminderAtUtc == normalizedReminderAtUtc;
            var item = new LocalTaskItem(
                existing?.Id ?? $"task-{Guid.NewGuid():N}",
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
                preserveReminderState ? existing?.NativeReminderScheduledForUtc : null);

            if (existing is not null)
            {
                tasks.Remove(existing);
            }

            tasks.Add(item);
            await WriteAsync(tasks, cancellationToken);
            return item;
        }
        finally
        {
            mutationGate.Release();
        }
    }

    public Task<LocalTaskItem> SetStatusAsync(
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
                        : null
                };
            },
            cancellationToken);

    public Task<LocalTaskItem> RequestWritebackReviewAsync(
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

    public async Task MarkRemindersNotifiedAsync(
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
            var tasks = (await ReadAllAsync(cancellationToken))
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
        finally
        {
            mutationGate.Release();
        }
    }

    public async Task ReplaceNativeReminderScheduleStateAsync(
        IReadOnlyDictionary<string, DateTimeOffset> scheduledForByTaskId,
        DateTimeOffset acceptedAtUtc,
        IReadOnlySet<string>? retainedTaskIds,
        CancellationToken cancellationToken)
    {
        retainedTaskIds ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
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
            var tasks = (await ReadAllAsync(cancellationToken))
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

                    return retainedTaskIds.Contains(task.Id)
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
        finally
        {
            mutationGate.Release();
        }
    }

    public async Task DeleteAsync(string taskId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskId);
        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            await using var processLock = await AcquireProcessLockAsync(cancellationToken);
            var tasks = (await ReadAllAsync(cancellationToken)).ToList();
            var removed = tasks.RemoveAll(task =>
                string.Equals(task.Id, taskId, StringComparison.OrdinalIgnoreCase));
            if (removed == 0)
            {
                throw new KeyNotFoundException("The task no longer exists.");
            }

            await WriteAsync(tasks, cancellationToken);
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
            var tasks = (await ReadAllAsync(cancellationToken)).ToList();
            var index = tasks.FindIndex(task =>
                string.Equals(task.Id, taskId, StringComparison.OrdinalIgnoreCase));
            if (index < 0)
            {
                throw new KeyNotFoundException("The task no longer exists.");
            }

            var item = mutation(tasks[index]);
            tasks[index] = item;
            await WriteAsync(tasks, cancellationToken);
            return item;
        }
        finally
        {
            mutationGate.Release();
        }
    }

    private async Task<IReadOnlyList<LocalTaskItem>> ReadAllAsync(CancellationToken cancellationToken)
    {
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
            return await ReadDocumentAsync(backupPath, cancellationToken);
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
        var text = await File.ReadAllTextAsync(documentPath, cancellationToken);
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
            using var aes = new AesGcm(key, AuthenticationTagSize);
            aes.Decrypt(nonce, ciphertext, tag, plaintext, EncryptionContext);

            var document = AppJsonSerializer.Deserialize<LocalTaskDocument>(plaintext, JsonOptions);
            if (document is null ||
                !IsSupportedSchema(document.SchemaVersion) ||
                document.SchemaVersion != encrypted.SchemaVersion ||
                document.Tasks is null)
            {
                throw new InvalidDataException("The local task document has an unsupported schema.");
            }

            return document.Tasks;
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
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporaryPath = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            var document = new LocalTaskDocument(CurrentSchemaVersion, tasks);
            var plaintext = AppJsonSerializer.SerializeToUtf8Bytes(document, JsonOptions);
            var key = await ReadEncryptionKeyAsync(createIfMissing: true, cancellationToken);
            var nonce = RandomNumberGenerator.GetBytes(NonceSize);
            var ciphertext = new byte[plaintext.Length];
            var tag = new byte[AuthenticationTagSize];
            try
            {
                using var aes = new AesGcm(key, AuthenticationTagSize);
                aes.Encrypt(nonce, plaintext, ciphertext, tag, EncryptionContext);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(key);
                CryptographicOperations.ZeroMemory(plaintext);
            }

            var encrypted = new EncryptedLocalTaskDocument(
                CurrentSchemaVersion,
                EncryptionAlgorithm,
                Convert.ToBase64String(nonce),
                Convert.ToBase64String(ciphertext),
                Convert.ToBase64String(tag));
            await File.WriteAllTextAsync(
                temporaryPath,
                AppJsonSerializer.Serialize(encrypted, JsonOptions) + Environment.NewLine,
                cancellationToken);
            RestrictFilePermissions(temporaryPath);
            File.Move(temporaryPath, path, overwrite: true);
            File.Copy(path, backupPath, overwrite: true);
            RestrictFilePermissions(path);
            RestrictFilePermissions(backupPath);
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

    private async Task<byte[]> ReadEncryptionKeyAsync(
        bool createIfMissing,
        CancellationToken cancellationToken)
    {
        var encoded = await secretStore.ReadAsync(EncryptionKeyName, cancellationToken);
        if (string.IsNullOrWhiteSpace(encoded) && createIfMissing)
        {
            var generated = RandomNumberGenerator.GetBytes(EncryptionKeySize);
            try
            {
                encoded = Convert.ToBase64String(generated);
                await secretStore.SaveAsync(EncryptionKeyName, encoded, cancellationToken);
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

    private async Task<FileStream> AcquireProcessLockAsync(CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(lockPath)!);
        var stopwatch = Stopwatch.StartNew();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var stream = new FileStream(
                    lockPath,
                    FileMode.OpenOrCreate,
                    FileAccess.ReadWrite,
                    FileShare.None,
                    bufferSize: 1,
                    FileOptions.Asynchronous | FileOptions.WriteThrough);
                try
                {
                    RestrictFilePermissions(lockPath);
                    return stream;
                }
                catch
                {
                    await stream.DisposeAsync();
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

    private static byte[] DecodeExact(string encoded, int expectedLength, string label)
    {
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

    private static IEnumerable<LocalTaskItem> ApplyQuery(
        IEnumerable<LocalTaskItem> tasks,
        LocalTaskQuery query)
    {
        var filtered = tasks;
        if (!query.IncludeClosed)
        {
            filtered = filtered.Where(task => IsActive(task.Status));
        }

        if (!string.IsNullOrWhiteSpace(query.SearchText))
        {
            var search = query.SearchText.Trim();
            filtered = filtered.Where(task =>
                task.Title.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                task.Notes.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                (task.SourceMessageSubject?.Contains(search, StringComparison.OrdinalIgnoreCase) ?? false) ||
                (task.SourceSender?.Contains(search, StringComparison.OrdinalIgnoreCase) ?? false));
        }

        if (query.PendingRemindersOnly)
        {
            filtered = filtered.Where(task =>
                IsActive(task.Status) &&
                task.ReminderAtUtc is not null &&
                task.ReminderNotifiedAtUtc is null);
        }

        if (query.ReminderAtOrBeforeUtc is not null)
        {
            var boundary = query.ReminderAtOrBeforeUtc.Value.ToUniversalTime();
            filtered = filtered.Where(task => task.ReminderAtUtc <= boundary);
        }

        if (query.ReminderAfterUtc is not null)
        {
            var boundary = query.ReminderAfterUtc.Value.ToUniversalTime();
            filtered = filtered.Where(task => task.ReminderAtUtc > boundary);
        }

        filtered = query.NativeSchedule switch
        {
            LocalTaskNativeScheduleFilter.Scheduled =>
                filtered.Where(task => task.NativeReminderScheduledAtUtc is not null),
            LocalTaskNativeScheduleFilter.Unscheduled =>
                filtered.Where(task => task.NativeReminderScheduledAtUtc is null),
            _ => filtered
        };

        return query.PendingRemindersOnly
            ? filtered
                .OrderBy(task => task.ReminderAtUtc)
                .ThenBy(task => task.Id, StringComparer.Ordinal)
            : filtered
                .OrderBy(task => task.Status is LocalTaskStatus.Completed or LocalTaskStatus.Cancelled)
                .ThenBy(task => task.DueAtUtc is null)
                .ThenBy(task => task.DueAtUtc)
                .ThenByDescending(task => task.UpdatedAtUtc)
                .ThenBy(task => task.Id, StringComparer.Ordinal);
    }

    private static bool IsSupportedSchema(int schemaVersion) =>
        schemaVersion is 1 or CurrentSchemaVersion;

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
}
