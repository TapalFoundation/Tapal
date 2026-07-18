using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Tapal.App.Services;
using Tapal.Core.Domain;
using Tapal.Platform;

namespace Tapal.IntegrationTests;

public sealed class LocalTaskStoreTests
{
    [Fact]
    public async Task Task_survives_restart_with_source_dates_status_and_local_boundary()
    {
        var root = Directory.CreateTempSubdirectory("tapal-task-store-").FullName;
        try
        {
            var platform = new LocalDevelopmentPlatformServices(root);
            var store = new LocalTaskStore(platform);
            var dueAt = DateTimeOffset.Parse("2026-07-20T17:00:00+05:30");
            var reminderAt = DateTimeOffset.Parse("2026-07-20T09:00:00+05:30");

            var saved = await store.SaveAsync(
                new LocalTaskDraft(
                    null,
                    "Approve launch note",
                    "Review the final attachment before replying.",
                    LocalTaskStatus.InProgress,
                    dueAt,
                    reminderAt,
                    "message-42",
                    "account-work",
                    "Launch approval",
                    "maya@example.com"),
                CancellationToken.None);

            var reopened = new LocalTaskStore(new LocalDevelopmentPlatformServices(root));
            var tasks = await reopened.ListAsync(includeClosed: false, CancellationToken.None);

            var task = Assert.Single(tasks);
            Assert.Equal(saved.Id, task.Id);
            Assert.Equal("Approve launch note", task.Title);
            Assert.Equal(LocalTaskStatus.InProgress, task.Status);
            Assert.Equal(dueAt.ToUniversalTime(), task.DueAtUtc);
            Assert.Equal(reminderAt.ToUniversalTime(), task.ReminderAtUtc);
            Assert.Equal("message-42", task.SourceMessageId);
            Assert.Equal("account-work", task.SourceAccountId);
            Assert.Equal(TaskWritebackReviewState.LocalOnly, task.WritebackReviewState);

            var taskPath = Path.Combine(platform.Paths.DataDirectory, "local-tasks.json");
            var encryptedText = await File.ReadAllTextAsync(taskPath, CancellationToken.None);
            Assert.Contains("AES-256-GCM", encryptedText, StringComparison.Ordinal);
            Assert.DoesNotContain("Approve launch note", encryptedText, StringComparison.Ordinal);
            Assert.DoesNotContain("Review the final attachment", encryptedText, StringComparison.Ordinal);
            Assert.DoesNotContain("maya@example.com", encryptedText, StringComparison.Ordinal);
            Assert.DoesNotContain("message-42", encryptedText, StringComparison.Ordinal);
            if (!OperatingSystem.IsWindows())
            {
                Assert.Equal(
                    UnixFileMode.UserRead | UnixFileMode.UserWrite,
                    File.GetUnixFileMode(taskPath));
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Concurrent_mutations_are_serialized_and_closed_tasks_are_filtered()
    {
        var root = Directory.CreateTempSubdirectory("tapal-task-concurrency-").FullName;
        try
        {
            var platform = new LocalDevelopmentPlatformServices(root);
            var store = new LocalTaskStore(platform);
            var saves = Enumerable.Range(0, 32)
                .Select(index => new LocalTaskStore(platform).SaveAsync(
                    new LocalTaskDraft(
                        null,
                        $"Task {index:D2}",
                        string.Empty,
                        LocalTaskStatus.Open),
                    CancellationToken.None));
            var saved = await Task.WhenAll(saves);

            await store.SetStatusAsync(saved[0].Id, LocalTaskStatus.Completed, CancellationToken.None);
            var active = await store.ListAsync(includeClosed: false, CancellationToken.None);
            var all = await store.ListAsync(includeClosed: true, CancellationToken.None);

            Assert.Equal(31, active.Count);
            Assert.Equal(32, all.Count);
            Assert.Equal(32, all.Select(task => task.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count());
            Assert.Equal(LocalTaskStatus.Completed, all.Single(task => task.Id == saved[0].Id).Status);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Provider_review_is_persisted_without_claiming_external_writeback()
    {
        var root = Directory.CreateTempSubdirectory("tapal-task-review-").FullName;
        try
        {
            var store = new LocalTaskStore(new LocalDevelopmentPlatformServices(root));
            var saved = await store.SaveAsync(
                new LocalTaskDraft(null, "Prepare board pack", string.Empty, LocalTaskStatus.Open),
                CancellationToken.None);

            var review = await store.RequestWritebackReviewAsync(
                saved.Id,
                "account-work",
                CancellationToken.None);
            Assert.Equal(TaskWritebackReviewState.ReviewRequested, review.WritebackReviewState);
            Assert.Equal("account-work", review.WritebackProviderAccountId);

            var local = await store.KeepLocalAsync(saved.Id, CancellationToken.None);
            Assert.Equal(TaskWritebackReviewState.LocalOnly, local.WritebackReviewState);
            Assert.Null(local.WritebackProviderAccountId);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Corrupt_primary_uses_latest_recovery_copy_and_both_corrupt_fail_closed()
    {
        var root = Directory.CreateTempSubdirectory("tapal-task-recovery-").FullName;
        try
        {
            var platform = new LocalDevelopmentPlatformServices(root);
            var store = new LocalTaskStore(platform);
            var saved = await store.SaveAsync(
                new LocalTaskDraft(null, "Recoverable task", string.Empty, LocalTaskStatus.Open),
                CancellationToken.None);
            var path = Path.Combine(platform.Paths.DataDirectory, "local-tasks.json");
            var backupPath = $"{path}.backup";

            var encrypted = JsonSerializer.Deserialize<EncryptedLocalTaskDocument>(
                await File.ReadAllTextAsync(path, CancellationToken.None),
                new JsonSerializerOptions(JsonSerializerDefaults.Web));
            Assert.NotNull(encrypted);
            var tamperedCiphertext = Convert.FromBase64String(encrypted.Ciphertext);
            tamperedCiphertext[0] ^= 0x01;
            await File.WriteAllTextAsync(
                path,
                JsonSerializer.Serialize(encrypted with
                {
                    Ciphertext = Convert.ToBase64String(tamperedCiphertext)
                }),
                CancellationToken.None);
            var recovered = await new LocalTaskStore(platform).ListAsync(true, CancellationToken.None);
            Assert.Equal(saved.Id, Assert.Single(recovered).Id);

            File.Delete(path);
            var recoveredWithoutPrimary = await new LocalTaskStore(platform)
                .ListAsync(true, CancellationToken.None);
            Assert.Equal(saved.Id, Assert.Single(recoveredWithoutPrimary).Id);

            await File.WriteAllTextAsync(path, "{ still invalid", CancellationToken.None);
            await File.WriteAllTextAsync(backupPath, "{ also invalid", CancellationToken.None);
            var exception = await Assert.ThrowsAsync<InvalidDataException>(() =>
                new LocalTaskStore(platform).ListAsync(true, CancellationToken.None));
            Assert.Contains("left unchanged", exception.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Missing_encryption_key_fails_closed_without_rewriting_task_files()
    {
        var root = Directory.CreateTempSubdirectory("tapal-task-key-loss-").FullName;
        try
        {
            var platform = new LocalDevelopmentPlatformServices(root);
            var store = new LocalTaskStore(platform);
            await store.SaveAsync(
                new LocalTaskDraft(
                    null,
                    "Private acquisition follow-up",
                    "Do not expose this note in plaintext.",
                    LocalTaskStatus.Open),
                CancellationToken.None);
            var path = Path.Combine(platform.Paths.DataDirectory, "local-tasks.json");
            var before = await File.ReadAllBytesAsync(path, CancellationToken.None);

            await platform.SecretStore.DeleteAsync("tapal.local-tasks.key.v1", CancellationToken.None);

            var exception = await Assert.ThrowsAsync<InvalidDataException>(() =>
                new LocalTaskStore(platform).ListAsync(true, CancellationToken.None));
            Assert.Contains("left unchanged", exception.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(before, await File.ReadAllBytesAsync(path, CancellationToken.None));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Reminder_schedule_state_survives_restart_and_resets_only_when_reminder_semantics_change()
    {
        var root = Directory.CreateTempSubdirectory("tapal-task-reminder-state-").FullName;
        try
        {
            var platform = new LocalDevelopmentPlatformServices(root);
            var store = new LocalTaskStore(platform);
            var reminderAt = DateTimeOffset.UtcNow.AddHours(2);
            var saved = await store.SaveAsync(
                new LocalTaskDraft(
                    null,
                    "Review launch brief",
                    "Private task notes",
                    LocalTaskStatus.Open,
                    reminderAt.AddHours(1),
                    reminderAt),
                CancellationToken.None);

            await store.ReplaceNativeReminderScheduleStateAsync(
                new Dictionary<string, DateTimeOffset> { [saved.Id] = reminderAt },
                DateTimeOffset.UtcNow,
                retainedTaskIds: null,
                CancellationToken.None);
            var restarted = new LocalTaskStore(new LocalDevelopmentPlatformServices(root));
            var scheduled = Assert.Single(await restarted.ListAsync(false, CancellationToken.None));
            Assert.NotNull(scheduled.NativeReminderScheduledAtUtc);
            Assert.Equal(reminderAt.ToUniversalTime(), scheduled.NativeReminderScheduledForUtc);

            var titleOnlyEdit = await restarted.SaveAsync(
                new LocalTaskDraft(
                    scheduled.Id,
                    "Review final launch brief",
                    scheduled.Notes,
                    scheduled.Status,
                    scheduled.DueAtUtc,
                    scheduled.ReminderAtUtc),
                CancellationToken.None);
            Assert.NotNull(titleOnlyEdit.NativeReminderScheduledAtUtc);

            var movedReminder = reminderAt.AddMinutes(30);
            var rescheduledDraft = await restarted.SaveAsync(
                new LocalTaskDraft(
                    titleOnlyEdit.Id,
                    titleOnlyEdit.Title,
                    titleOnlyEdit.Notes,
                    titleOnlyEdit.Status,
                    titleOnlyEdit.DueAtUtc,
                    movedReminder),
                CancellationToken.None);
            Assert.Null(rescheduledDraft.NativeReminderScheduledAtUtc);

            await restarted.MarkRemindersNotifiedAsync(
                [rescheduledDraft.Id],
                DateTimeOffset.UtcNow,
                CancellationToken.None);
            var notified = await restarted.GetAsync(rescheduledDraft.Id, CancellationToken.None);
            Assert.NotNull(notified?.ReminderNotifiedAtUtc);

            await restarted.SetStatusAsync(rescheduledDraft.Id, LocalTaskStatus.Completed, CancellationToken.None);
            var reopened = await restarted.SetStatusAsync(
                rescheduledDraft.Id,
                LocalTaskStatus.Open,
                CancellationToken.None);
            Assert.Null(reopened.ReminderNotifiedAtUtc);
            Assert.Null(reopened.NativeReminderScheduledAtUtc);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Version_one_encrypted_tasks_are_read_and_upgraded_without_exposing_plaintext()
    {
        var root = Directory.CreateTempSubdirectory("tapal-task-v1-migration-").FullName;
        byte[] key = [];
        try
        {
            var platform = new LocalDevelopmentPlatformServices(root);
            key = RandomNumberGenerator.GetBytes(32);
            await platform.SecretStore.SaveAsync(
                "tapal.local-tasks.key.v1",
                Convert.ToBase64String(key),
                CancellationToken.None);
            var task = new LocalTaskItem(
                "legacy-task",
                "Private legacy task",
                "Private legacy notes",
                LocalTaskStatus.Open,
                DateTimeOffset.UtcNow,
                DateTimeOffset.UtcNow,
                ReminderAtUtc: DateTimeOffset.UtcNow.AddHours(1));
            var jsonOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web)
            {
                WriteIndented = true,
                Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
            };
            var plaintext = JsonSerializer.SerializeToUtf8Bytes(
                new LocalTaskDocument(1, [task]),
                jsonOptions);
            var nonce = RandomNumberGenerator.GetBytes(12);
            var ciphertext = new byte[plaintext.Length];
            var tag = new byte[16];
            using (var aes = new AesGcm(key, 16))
            {
                aes.Encrypt(
                    nonce,
                    plaintext,
                    ciphertext,
                    tag,
                    "Tapal.LocalTasks.v1"u8.ToArray());
            }

            var path = Path.Combine(platform.Paths.DataDirectory, "local-tasks.json");
            Directory.CreateDirectory(platform.Paths.DataDirectory);
            await File.WriteAllTextAsync(
                path,
                JsonSerializer.Serialize(
                    new EncryptedLocalTaskDocument(
                        1,
                        "AES-256-GCM",
                        Convert.ToBase64String(nonce),
                        Convert.ToBase64String(ciphertext),
                        Convert.ToBase64String(tag)),
                    jsonOptions),
                CancellationToken.None);

            var store = new LocalTaskStore(platform);
            var migrated = Assert.Single(await store.ListAsync(false, CancellationToken.None));
            Assert.Equal("legacy-task", migrated.Id);
            Assert.Null(migrated.ReminderNotifiedAtUtc);
            await store.SetStatusAsync(migrated.Id, LocalTaskStatus.InProgress, CancellationToken.None);

            var upgradedEnvelope = JsonSerializer.Deserialize<EncryptedLocalTaskDocument>(
                await File.ReadAllTextAsync(path, CancellationToken.None),
                jsonOptions);
            Assert.Equal(LocalTaskStore.CurrentSchemaVersion, upgradedEnvelope?.SchemaVersion);
            var encryptedText = await File.ReadAllTextAsync(path, CancellationToken.None);
            Assert.DoesNotContain("Private legacy task", encryptedText, StringComparison.Ordinal);
            Assert.DoesNotContain("Private legacy notes", encryptedText, StringComparison.Ordinal);
        }
        finally
        {
            if (key.Length > 0)
            {
                CryptographicOperations.ZeroMemory(key);
            }

            Directory.Delete(root, recursive: true);
        }
    }
}
