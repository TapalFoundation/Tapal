using System.Diagnostics;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Tapal.App.Services;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Platform;

using Tapal.Tests.Shared;

namespace Tapal.IntegrationTests;

public sealed class TaskStoreLifecycleTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(15);

    [Fact]
    public async Task Separate_wrappers_start_together_and_reopen_all_encrypted_commits()
    {
        var root = Directory.CreateTempSubdirectory("tapal-task-lifecycle-wrappers-").FullName;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var arrived = 0;
        var writes = Enumerable.Range(0, 4).Select(index => Task.Run(async () =>
        {
            var store = CreateStore(root);
            if (Interlocked.Increment(ref arrived) == 4) ready.TrySetResult();
            await start.Task.WaitAsync(timeout.Token);
            return await store.SaveAsync(new LocalTaskDraft(
                null, $"Synthetic parallel task {index}", $"Synthetic parallel notes {index}", LocalTaskStatus.Open), timeout.Token);
        })).ToArray();
        try
        {
            await ready.Task.WaitAsync(Limit, timeout.Token);
            start.TrySetResult();
            var committed = await Task.WhenAll(writes).WaitAsync(Limit, timeout.Token);
            var reopened = await CreateStore(root).ListAsync(includeClosed: true, timeout.Token);
            Assert.Equal(4, reopened.Count);
            foreach (var item in committed) Assert.Contains(item, reopened);
            AssertEncrypted(root);
        }
        finally
        {
            timeout.Cancel();
            start.TrySetResult();
            await ObserveDuringCleanupAsync(Task.WhenAll(writes));
            DeleteRoot(root);
        }
    }

    [Fact]
    public async Task Separate_processes_initialize_one_database_import_legacy_once_and_preserve_both_writes()
    {
        var root = Directory.CreateTempSubdirectory("tapal-task-lifecycle-processes-").FullName;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(50));
        var token = timeout.Token;
        Process? childA = null;
        Process? childB = null;
        try
        {
            var platform = new LocalDevelopmentPlatformServices(root);
            var legacy = new LocalTaskStore(platform);
            var imported = await legacy.SaveAsync(new LocalTaskDraft(
                null, "Synthetic legacy import", "Synthetic preserved migration notes", LocalTaskStatus.Open), token);
            var legacyPath = Path.Combine(platform.Paths.DataDirectory, "local-tasks.json");
            var originalLegacy = await File.ReadAllBytesAsync(legacyPath, token);
            childA = Process.Start(Host("--task-lifecycle-save", root, "A"));
            childB = Process.Start(Host("--task-lifecycle-save", root, "B"));
            Assert.NotNull(childA);
            Assert.NotNull(childB);
            var stderrA = childA.StandardError.ReadToEndAsync(token);
            var stderrB = childB.StandardError.ReadToEndAsync(token);
            var ready = await Task.WhenAll(ReadLineAsync(childA, token), ReadLineAsync(childB, token));
            Assert.All(ready, line => Assert.Equal("TASK_SAVE_READY", line));
            await Task.WhenAll(SendAsync(childA, "RELEASE"), SendAsync(childB, "RELEASE"));
            var results = await Task.WhenAll(ReadLineAsync(childA, token), ReadLineAsync(childB, token));
            await Task.WhenAll(childA.WaitForExitAsync(token), childB.WaitForExitAsync(token)).WaitAsync(Limit, token);
            Assert.True(childA.ExitCode == 0, await stderrA);
            Assert.True(childB.ExitCode == 0, await stderrB);
            var children = results.Select(line =>
            {
                Assert.StartsWith("TASK_SAVED ", line, StringComparison.Ordinal);
                return JsonSerializer.Deserialize<LocalTaskItem>(line!["TASK_SAVED ".Length..])!;
            }).ToArray();
            var store = CreateStore(root);
            var reopened = await store.ListAsync(includeClosed: true, token);
            Assert.Equal(3, reopened.Count);
            Assert.Contains(imported with { TaskStoreIncarnationId = null, TaskIncarnation = null }, reopened);
            foreach (var item in children) Assert.Contains(item, reopened);
            Assert.Equal(originalLegacy, await File.ReadAllBytesAsync(legacyPath, token));

            // Retire all SQLite rows, then change the preserved legacy source.
            // A fresh initializer must honor the committed import marker even
            // when an empty table would otherwise qualify for another import.
            foreach (var item in reopened) await store.DeleteAsync(item.Id, token);
            await legacy.SaveAsync(new LocalTaskDraft(
                null, "Synthetic post-migration legacy task", "Must not be reimported", LocalTaskStatus.Open), token);
            Assert.Empty(await CreateStore(root).ListAsync(includeClosed: true, token));
            var after = await CreateStore(root).SaveAsync(new LocalTaskDraft(
                null, "Synthetic task after migration", "Fresh store remains writable", LocalTaskStatus.Open), token);
            Assert.Equal(after, Assert.Single(await CreateStore(root).ListAsync(includeClosed: true, token)));
            AssertEncrypted(root);
        }
        finally
        {
            try { await StopChildAsync(childA); }
            finally
            {
                await StopChildAsync(childB);
                DeleteRoot(root);
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Waiting_public_operations_cancel_without_mutation_and_retry_after_owner_process_is_killed(
        bool reuseInitializedWrapper)
    {
        var root = Directory.CreateTempSubdirectory("tapal-task-lifecycle-owner-kill-").FullName;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var token = timeout.Token;
        Process? owner = null;
        try
        {
            var initialized = CreateStore(root);
            var reminder = new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
            var original = await initialized.SaveAsync(new LocalTaskDraft(
                null, "Synthetic task before interrupted owner", "Keep every field unchanged", LocalTaskStatus.Open,
                ReminderAtUtc: reminder), token);
            var database = DatabasePath(root);
            var before = await File.ReadAllBytesAsync(database, token);
            var store = reuseInitializedWrapper ? initialized : CreateStore(root);
            owner = Process.Start(Host("--task-lifecycle-owner", root, "hold"));
            Assert.NotNull(owner);
            Assert.Equal("TASK_OWNER_INSIDE_READ", await ReadLineAsync(owner, token));
            AssertOwnershipHeld(database);

            Func<CancellationToken, Task>[] operations =
            [
                ct => store.ListAsync(includeClosed: true, ct),
                ct => store.SearchAsync(new LocalTaskQuery(), new PageRequest(0, 10), ct),
                ct => store.GetAsync(original.Id, ct),
                ct => store.SaveAsync(new LocalTaskDraft(null, "Synthetic cancelled write", "Must not commit", LocalTaskStatus.Open), ct),
                ct => store.DeleteAsync(original.Id, ct),
                ct => store.SetStatusAsync(original.Id, LocalTaskStatus.Completed, ct),
                ct => store.MarkRemindersNotifiedAsync([original.Id], reminder, ct),
                ct => store.ReplaceNativeReminderScheduleStateAsync(
                    new Dictionary<string, DateTimeOffset> { [original.Id] = reminder }, reminder, null, ct)
            ];
            foreach (var operation in operations)
            {
                using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(token);
                var pending = operation(cancelled.Token);
                Assert.False(pending.IsCompleted);
                cancelled.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(Limit, token));
                AssertOwnershipHeld(database);
            }

            Assert.Equal(before, await File.ReadAllBytesAsync(database, token));
            owner.Kill(entireProcessTree: true);
            await owner.WaitForExitAsync(token).WaitAsync(Limit, token);
            Assert.NotEqual(0, owner.ExitCode);
            Assert.True(File.Exists(database + ".lifecycle.lock"));
            Assert.Equal(original, await store.GetAsync(original.Id, token));
            var saved = await store.SaveAsync(new LocalTaskDraft(
                null, "Synthetic retry after owner death", "Kernel ownership released", LocalTaskStatus.Open), token);
            var recovered = await CreateStore(root).ListAsync(includeClosed: true, token);
            Assert.Equal(2, recovered.Count);
            Assert.Contains(original, recovered);
            Assert.Contains(saved, recovered);
        }
        finally
        {
            await StopChildAsync(owner);
            DeleteRoot(root);
        }
    }

    [Fact]
    public async Task Owner_secret_failure_releases_database_for_waiting_public_writer()
    {
        var root = Directory.CreateTempSubdirectory("tapal-task-lifecycle-owner-failure-").FullName;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var token = timeout.Token;
        Process? owner = null;
        Task<LocalTaskItem>? waiting = null;
        try
        {
            owner = Process.Start(Host("--task-lifecycle-owner", root, "fail"));
            Assert.NotNull(owner);
            Assert.Equal("TASK_OWNER_INSIDE_READ", await ReadLineAsync(owner, token));
            AssertOwnershipHeld(DatabasePath(root));
            waiting = CreateStore(root).SaveAsync(new LocalTaskDraft(
                null, "Synthetic waiting writer", "Survives previous owner failure", LocalTaskStatus.Open), token);
            Assert.False(waiting.IsCompleted);
            await SendAsync(owner, "FAIL");
            Assert.Equal("TASK_OWNER_FAILED", await ReadLineAsync(owner, token));
            await owner.WaitForExitAsync(token).WaitAsync(Limit, token);
            Assert.Equal(0, owner.ExitCode);
            var saved = await waiting.WaitAsync(Limit, token);
            Assert.Equal(saved, Assert.Single(await CreateStore(root).ListAsync(includeClosed: true, token)));
            AssertEncrypted(root);
        }
        finally
        {
            timeout.Cancel();
            await StopChildAsync(owner);
            await ObserveDuringCleanupAsync(waiting);
            DeleteRoot(root);
        }
    }

    private static SqliteLocalTaskStore CreateStore(string root)
    {
        var platform = new LocalDevelopmentPlatformServices(root);
        return new SqliteLocalTaskStore(platform, new LocalTaskStore(platform), encryptAtRest: true);
    }

    private static string DatabasePath(string root) => Path.Combine(root, "data", "local-tasks.db");

    private static void AssertEncrypted(string root)
    {
        var bytes = File.ReadAllBytes(DatabasePath(root));
        Assert.False(bytes.AsSpan().StartsWith("SQLite format 3"u8));
    }

    private static void AssertOwnershipHeld(string database)
    {
        Assert.True(File.Exists(database + ".lifecycle.lock"));
        Assert.Throws<IOException>(() =>
        {
            using var attempt = new FileStream(database + ".lifecycle.lock", FileMode.Open,
                FileAccess.ReadWrite, FileShare.None);
        });
    }

    private static Task<string?> ReadLineAsync(Process child, CancellationToken token) =>
        child.StandardOutput.ReadLineAsync(token).AsTask().WaitAsync(Limit, token);

    private static async Task SendAsync(Process child, string text)
    {
        await child.StandardInput.WriteLineAsync(text);
        await child.StandardInput.FlushAsync();
    }

    private static async Task StopChildAsync(Process? child)
    {
        if (child is null) return;
        try
        {
            if (!child.HasExited)
            {
                child.Kill(entireProcessTree: true);
                await child.WaitForExitAsync().WaitAsync(Limit);
            }
        }
        finally { child.Dispose(); }
    }

    private static async Task ObserveDuringCleanupAsync(Task? task)
    {
        if (task is null) return;
        try { await task.WaitAsync(Limit); }
        catch (Exception exception) when (exception is not TimeoutException) { }
    }

    private static void DeleteRoot(string root)
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(root, recursive: true);
    }

    private static ProcessStartInfo Host(string mode, string root, string argument)
    {
        var assembly = TestHostArtifacts.Require(TestHostArtifact.ReplayCrashHost);
        var info = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var item in new[] { assembly, mode, root, argument }) info.ArgumentList.Add(item);
        return info;
    }
}
