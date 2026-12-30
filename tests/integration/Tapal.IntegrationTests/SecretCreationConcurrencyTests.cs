using System.Diagnostics;
using System.Reflection;
using Microsoft.Data.Sqlite;
using Tapal.App.Services;
using Tapal.Core.Domain;
using Tapal.Platform;

using Tapal.Tests.Shared;

namespace Tapal.IntegrationTests;

public sealed class SecretCreationConcurrencyTests
{
    private const string TaskKeyName = "tapal.local-tasks.sqlite.key.v1";
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(20);

    [Fact]
    public async Task Separate_processes_publish_one_file_secret_and_later_candidates_cannot_replace_it()
    {
        var root = Directory.CreateTempSubdirectory("tapal-secret-process-creation-").FullName;
        const string name = "synthetic-concurrency-test-key";
        const string candidateA = "synthetic-candidate-A-not-a-credential";
        const string candidateB = "synthetic-candidate-B-not-a-credential";
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        Process? childA = null;
        Process? childB = null;
        try
        {
            childA = Process.Start(CreateSecretHostStartInfo(root, name, candidateA));
            childB = Process.Start(CreateSecretHostStartInfo(root, name, candidateB));
            Assert.NotNull(childA);
            Assert.NotNull(childB);
            var errorsA = childA.StandardError.ReadToEndAsync(timeout.Token);
            var errorsB = childB.StandardError.ReadToEndAsync(timeout.Token);
            var ready = await Task.WhenAll(
                childA.StandardOutput.ReadLineAsync(timeout.Token).AsTask(),
                childB.StandardOutput.ReadLineAsync(timeout.Token).AsTask()).WaitAsync(Limit);
            Assert.All(ready, line => Assert.Equal("SECRET_CREATION_READY", line));

            // Both independent processes have reached the boundary before either
            // may create the secret. No delay is used as evidence of contention.
            await Task.WhenAll(
                childA.StandardInput.WriteLineAsync("RELEASE"),
                childB.StandardInput.WriteLineAsync("RELEASE"));
            await Task.WhenAll(childA.StandardInput.FlushAsync(), childB.StandardInput.FlushAsync());
            var results = await Task.WhenAll(
                childA.StandardOutput.ReadLineAsync(timeout.Token).AsTask(),
                childB.StandardOutput.ReadLineAsync(timeout.Token).AsTask()).WaitAsync(Limit);
            await Task.WhenAll(childA.WaitForExitAsync(timeout.Token), childB.WaitForExitAsync(timeout.Token))
                .WaitAsync(Limit);
            Assert.True(childA.ExitCode == 0, await errorsA);
            Assert.True(childB.ExitCode == 0, await errorsB);
            Assert.Equal(results[0], results[1]);
            Assert.Contains(results[0], new[]
            {
                $"SECRET_CREATION_RESULT {candidateA}",
                $"SECRET_CREATION_RESULT {candidateB}"
            });

            var winner = results[0]!["SECRET_CREATION_RESULT ".Length..];
            ISecretStore reopened = new FileDevelopmentSecretStore(root);
            Assert.Equal(winner, await reopened.ReadAsync(name, timeout.Token));
            Assert.Equal(winner, await reopened.GetOrCreateAsync(
                name, "synthetic-later-losing-candidate", timeout.Token));
            Assert.Equal(winner, await new FileDevelopmentSecretStore(root).ReadAsync(name, timeout.Token));
            Assert.Empty(Directory.EnumerateFiles(root, "*.tmp", SearchOption.AllDirectories));
        }
        finally
        {
            try
            {
                await StopChildAsync(childA);
            }
            finally
            {
                await StopChildAsync(childB);
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Encrypted_task_stores_preserve_one_key_across_profile_stale_reads_and_ordered_reopen(
        bool holdStaleRead)
    {
        var root = Directory.CreateTempSubdirectory("tapal-task-key-creation-").FullName;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var token = timeout.Token;
        var backend = new SharedSyntheticSecrets(holdStaleRead);
        Task<LocalTaskItem>? secondSave = null;
        try
        {
            var platformA = CreatePlatform(root, new SecretView(backend, "A"));
            // With lifecycle ownership, a same-path writer cannot overtake a
            // paused lookup. Keep the stale-key contract exercised across two
            // profiles sharing a secret namespace, outside that ownership scope.
            var platformB = CreatePlatform(holdStaleRead ? Path.Combine(root, "second-profile") : root,
                new SecretView(backend, "B"));
            var storeA = CreateTaskStore(platformA);
            var storeB = CreateTaskStore(platformB);
            var secondDraft = new LocalTaskDraft(
                null, "Synthetic contender task", "Synthetic contender notes", LocalTaskStatus.Open);
            if (holdStaleRead)
            {
                secondSave = storeB.SaveAsync(secondDraft, token);
                await backend.StaleMissingReadObserved.Task.WaitAsync(Limit, token);
            }

            var first = await storeA.SaveAsync(
                new LocalTaskDraft(null, "Synthetic first task", "Synthetic first notes", LocalTaskStatus.Open),
                token).WaitAsync(Limit, token);
            var winner = backend.Current;
            Assert.False(string.IsNullOrWhiteSpace(winner));
            Assert.Equal(1, backend.CreationCount + backend.ReplacingSaveCount);
            if (holdStaleRead)
            {
                Assert.False(secondSave!.IsCompleted);
                Assert.Equal(2, backend.MissingFirstReads);
                backend.ReleaseStaleRead.TrySetResult();
            }
            else
            {
                secondSave = storeB.SaveAsync(secondDraft, token);
            }

            var second = await secondSave!.WaitAsync(Limit, token);
            Assert.Equal(winner, backend.Current);
            Assert.Equal(1, backend.CreationCount);
            Assert.Equal(0, backend.ReplacingSaveCount);
            SqliteConnection.ClearAllPools();
            var reopened = CreateTaskStore(CreatePlatform(root, new SecretView(backend, "reopen")));
            var recovered = (await reopened.ListAsync(includeClosed: true, token).WaitAsync(Limit, token)).ToList();
            if (holdStaleRead)
            {
                var reopenedB = CreateTaskStore(CreatePlatform(Path.Combine(root, "second-profile"),
                    new SecretView(backend, "reopen-B")));
                recovered.AddRange(await reopenedB.ListAsync(includeClosed: true, token).WaitAsync(Limit, token));
            }
            Assert.Equal(2, recovered.Count);
            Assert.Contains(recovered, item => item.Id == first.Id && item.Title == first.Title && item.Notes == first.Notes);
            Assert.Contains(recovered, item => item.Id == second.Id && item.Title == second.Title && item.Notes == second.Notes);
            Assert.Equal(winner, backend.Current);
            Assert.Equal(1, backend.CreationCount);

            // The successful fresh-store read above is authenticated, not a
            // plaintext SQLite fallback or a surviving keyed pooled connection.
            await using var plaintext = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(platformA.Paths.DataDirectory, "local-tasks.db"),
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false
            }.ToString());
            await plaintext.OpenAsync(token);
            await using var command = plaintext.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM local_tasks;";
            await Assert.ThrowsAsync<SqliteException>(() => command.ExecuteScalarAsync(token));
        }
        finally
        {
            timeout.Cancel();
            backend.ReleaseStaleRead.TrySetResult();
            if (secondSave is not null)
            {
                try
                {
                    await secondSave.WaitAsync(Limit);
                }
                catch (Exception exception) when (exception is not TimeoutException)
                {
                    // Observe a faulted contender even when the primary assertion
                    // failed before its release; the assertion remains the failure.
                }
            }

            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    private static SqliteLocalTaskStore CreateTaskStore(IPlatformServices platform) =>
        new(platform, new LocalTaskStore(platform), encryptAtRest: true);

    private static IPlatformServices CreatePlatform(string root, ISecretStore secrets)
    {
        var platform = DispatchProxy.Create<IPlatformServices, TaskPlatformProxy>();
        var proxy = (TaskPlatformProxy)(object)platform;
        proxy.Paths = new AppDataPaths(
            Path.Combine(root, "config"), Path.Combine(root, "data"),
            Path.Combine(root, "cache"), Path.Combine(root, "logs"));
        proxy.Secrets = secrets;
        return platform;
    }

    public class TaskPlatformProxy : DispatchProxy
    {
        public AppDataPaths Paths { get; set; } = null!;
        public ISecretStore Secrets { get; set; } = null!;

        protected override object? Invoke(MethodInfo? method, object?[]? args) => method?.Name switch
        {
            "get_Paths" => Paths,
            "get_SecretStore" => Secrets,
            _ => throw new NotSupportedException($"Unexpected platform call: {method?.Name}")
        };
    }

    private sealed class SharedSyntheticSecrets(bool holdStaleRead)
    {
        private readonly object gate = new();
        private readonly HashSet<string> observed = [];
        private string? current;
        private int creations;
        private int replacements;
        private int missingFirstReads;
        public TaskCompletionSource StaleMissingReadObserved { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseStaleRead { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string? Current { get { lock (gate) return current; } }
        public int CreationCount { get { lock (gate) return creations; } }
        public int ReplacingSaveCount { get { lock (gate) return replacements; } }
        public int MissingFirstReads { get { lock (gate) return missingFirstReads; } }

        public async Task<string?> ReadAsync(string role, string name, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (name != TaskKeyName) return null;
            string? snapshot;
            bool wait;
            lock (gate)
            {
                snapshot = current;
                var firstRead = observed.Add(role);
                if (firstRead && snapshot is null) missingFirstReads++;
                wait = holdStaleRead && role == "B" && firstRead;
                if (wait)
                {
                    Assert.Null(snapshot);
                    StaleMissingReadObserved.TrySetResult();
                }
            }

            if (wait) await ReleaseStaleRead.Task.WaitAsync(Limit, token);
            return snapshot;
        }

        public Task<string> GetOrCreateAsync(string name, string candidate, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Assert.Equal(TaskKeyName, name);
            lock (gate)
            {
                if (current is null)
                {
                    current = candidate;
                    creations++;
                }

                return Task.FromResult(current);
            }
        }

        public Task SaveAsync(string name, string value, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Assert.Equal(TaskKeyName, name);
            lock (gate)
            {
                current = value;
                replacements++;
            }

            return Task.CompletedTask;
        }
    }

    private sealed class SecretView(SharedSyntheticSecrets backend, string role) : ISecretStore
    {
        public Task<string?> ReadAsync(string name, CancellationToken token) => backend.ReadAsync(role, name, token);
        public Task<string> GetOrCreateAsync(string name, string candidate, CancellationToken token) =>
            backend.GetOrCreateAsync(name, candidate, token);
        public Task SaveAsync(string name, string value, CancellationToken token) => backend.SaveAsync(name, value, token);
        public Task DeleteAsync(string name, CancellationToken token) => throw new NotSupportedException();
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
        finally
        {
            child.Dispose();
        }
    }

    private static ProcessStartInfo CreateSecretHostStartInfo(string root, string name, string candidate)
    {
        var host = TestHostArtifacts.Require(TestHostArtifact.ReplayCrashHost);
        var startInfo = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        startInfo.ArgumentList.Add(host);
        startInfo.ArgumentList.Add("--secret-create");
        startInfo.ArgumentList.Add(root);
        startInfo.ArgumentList.Add(name);
        startInfo.ArgumentList.Add(candidate);
        return startInfo;
    }
}
