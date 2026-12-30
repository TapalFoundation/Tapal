using System.Reflection;
using System.Text.Json;
using Tapal.App.Services;
using Tapal.Core.Domain;
using Tapal.Platform;

namespace Tapal.IntegrationTests;

public sealed class PrivateDocumentKeyCreationTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(15);

    [Theory]
    [InlineData("private-json", "tapal.synthetic-private-json.key.v1")]
    [InlineData("composer-recovery", "tapal.composer-recovery.key.v1")]
    [InlineData("legacy-tasks", "tapal.local-tasks.key.v1")]
    public async Task Separate_paths_sharing_secret_namespace_preserve_both_first_documents(
        string kind, string keyName)
    {
        var root = Directory.CreateTempSubdirectory("tapal-private-document-key-").FullName;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var token = timeout.Token;
        var backend = new SharedSecrets(keyName);
        Task? writeA = null;
        Task? writeB = null;
        try
        {
            // Distinct paths deliberately bypass each service's per-file lock.
            // OS secret namespaces can still be shared by separate data roots.
            var platformA = CreatePlatform(Path.Combine(root, "A"), backend, "A");
            var platformB = CreatePlatform(Path.Combine(root, "B"), backend, "B");
            var scenarioA = CreateScenario(kind, platformA, keyName, "A", token);
            var scenarioB = CreateScenario(kind, platformB, keyName, "B", token);
            writeA = scenarioA.Save();
            writeB = scenarioB.Save();
            await backend.BothMissingReads.Task.WaitAsync(Limit, token);
            Assert.False(writeA.IsCompleted);
            Assert.False(writeB.IsCompleted);
            Assert.Equal(0, backend.CreationCount);
            backend.ReleaseMissingReads.TrySetResult();
            await Task.WhenAll(writeA, writeB).WaitAsync(Limit, token);

            var winner = backend.Current;
            Assert.False(string.IsNullOrWhiteSpace(winner));
            Assert.Equal(2, backend.AtomicCallCount);
            Assert.Equal(1, backend.CreationCount);
            Assert.Equal(0, backend.ReplacingSaveCount);
            await scenarioA.VerifyFresh(CreatePlatform(Path.Combine(root, "A"), backend, "reopen-A"));
            await scenarioB.VerifyFresh(CreatePlatform(Path.Combine(root, "B"), backend, "reopen-B"));
            Assert.Equal(winner, backend.Current);
            Assert.Equal(1, backend.CreationCount);
            Assert.Equal(0, backend.ReplacingSaveCount);

            var documents = Directory.EnumerateFiles(root, "*.json", SearchOption.AllDirectories).ToArray();
            Assert.Equal(2, documents.Length);
            foreach (var path in documents)
            {
                var encoded = await File.ReadAllTextAsync(path, token);
                Assert.Contains("AES-256-GCM", encoded, StringComparison.Ordinal);
                Assert.DoesNotContain("Synthetic private payload", encoded, StringComparison.Ordinal);
            }

            Assert.Empty(Directory.EnumerateFiles(root, "*.tmp", SearchOption.AllDirectories));
        }
        finally
        {
            timeout.Cancel();
            backend.ReleaseMissingReads.TrySetResult();
            await ObserveDuringCleanupAsync(writeA);
            await ObserveDuringCleanupAsync(writeB);
            Directory.Delete(root, recursive: true);
        }
    }

    private static Scenario CreateScenario(
        string kind, IPlatformServices platform, string keyName, string suffix, CancellationToken token)
    {
        var payload = $"Synthetic private payload {suffix}";
        switch (kind)
        {
            case "private-json":
                {
                    var path = Path.Combine(platform.Paths.ConfigDirectory, "synthetic-private.json");
                    const string encryptionContext = "Tapal.SyntheticSharedKeyRegression.v1";
                    var value = new PrivateFixtureDocument(1, suffix == "A" ? 1 : 2, payload);
                    var context = new EncryptedPrivateJsonTestContext(new JsonSerializerOptions(JsonSerializerDefaults.Web));
                    var store = new EncryptedPrivateJsonFileStore(platform, path, keyName, encryptionContext);
                    return new Scenario(
                        () => store.SaveAsync(value, context.PrivateFixtureDocument, token),
                        async freshPlatform => Assert.Equal(value,
                            await new EncryptedPrivateJsonFileStore(freshPlatform, path, keyName, encryptionContext)
                                .LoadAsync(context.PrivateFixtureDocument, item => item.SchemaVersion == 1, token)));
                }
            case "composer-recovery":
                {
                    var snapshot = new ComposerRecoverySnapshot(
                        ComposerRecoveryService.CurrentSchemaVersion,
                        new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero),
                        "synthetic-sender@example.test", "synthetic-recipient@example.test", string.Empty, string.Empty,
                        $"Synthetic subject {suffix}", payload,
                        [new ComposerRecoveryAttachment($"synthetic-{suffix}.txt", "text/plain", [1, 2, 3, (byte)suffix[0]])])
                    {
                        RecipientDefaults = ComposerRecipientDefaultsState.Unproven(string.Empty, string.Empty)
                    };
                    var store = new ComposerRecoveryService(platform);
                    return new Scenario(
                        () => store.SaveAsync(snapshot, token),
                        async freshPlatform =>
                        {
                            var restored = await new ComposerRecoveryService(freshPlatform).LoadAsync(token);
                            Assert.NotNull(restored);
                            Assert.False(string.IsNullOrWhiteSpace(restored.RecoveryId));
                            Assert.Equal(1, restored.Revision);
                            Assert.Equal(
                                JsonSerializer.Serialize(snapshot),
                                JsonSerializer.Serialize(restored with { RecoveryId = null, Revision = 0 }));
                        });
                }
            case "legacy-tasks":
                {
                    var store = new LocalTaskStore(platform);
                    LocalTaskItem? saved = null;
                    return new Scenario(
                        async () =>
                        {
                            saved = await store.SaveAsync(
                                new LocalTaskDraft(null, $"Synthetic task {suffix}", payload, LocalTaskStatus.Open), token);
                        },
                        async freshPlatform =>
                        {
                            Assert.NotNull(saved);
                            var restored = await new LocalTaskStore(freshPlatform).ListAsync(includeClosed: true, token);
                            Assert.Equal(saved, Assert.Single(restored));
                        });
                }
            default:
                throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown document regression case.");
        }
    }

    private sealed record Scenario(Func<Task> Save, Func<IPlatformServices, Task> VerifyFresh);

    private static IPlatformServices CreatePlatform(string root, SharedSecrets backend, string role)
    {
        var platform = DispatchProxy.Create<IPlatformServices, DocumentPlatformProxy>();
        var proxy = (DocumentPlatformProxy)(object)platform;
        proxy.Paths = new AppDataPaths(Path.Combine(root, "config"), Path.Combine(root, "data"),
            Path.Combine(root, "cache"), Path.Combine(root, "logs"));
        proxy.Secrets = new SecretView(backend, role);
        return platform;
    }

    public class DocumentPlatformProxy : DispatchProxy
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

    private sealed class SharedSecrets(string keyName)
    {
        private readonly object gate = new();
        private readonly HashSet<string> seen = [];
        private string? current;
        private int atomicCalls;
        private int creations;
        private int replacingSaves;
        public TaskCompletionSource BothMissingReads { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseMissingReads { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string? Current { get { lock (gate) return current; } }
        public int AtomicCallCount { get { lock (gate) return atomicCalls; } }
        public int CreationCount { get { lock (gate) return creations; } }
        public int ReplacingSaveCount { get { lock (gate) return replacingSaves; } }

        public async Task<string?> ReadAsync(string role, string name, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Assert.Equal(keyName, name);
            string? snapshot;
            bool hold;
            lock (gate)
            {
                snapshot = current;
                hold = role is "A" or "B" && seen.Add(role);
                if (hold)
                {
                    Assert.Null(snapshot);
                    if (seen.Count == 2) BothMissingReads.TrySetResult();
                }
            }

            if (hold) await ReleaseMissingReads.Task.WaitAsync(Limit, token);
            return snapshot;
        }

        public Task<string> GetOrCreateAsync(string name, string candidate, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Assert.Equal(keyName, name);
            lock (gate)
            {
                atomicCalls++;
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
            Assert.Equal(keyName, name);
            lock (gate)
            {
                current = value;
                replacingSaves++;
            }

            return Task.CompletedTask;
        }
    }

    private sealed class SecretView(SharedSecrets backend, string role) : ISecretStore
    {
        public Task<string?> ReadAsync(string name, CancellationToken token) => backend.ReadAsync(role, name, token);
        public Task<string> GetOrCreateAsync(string name, string candidate, CancellationToken token) =>
            backend.GetOrCreateAsync(name, candidate, token);
        public Task SaveAsync(string name, string value, CancellationToken token) => backend.SaveAsync(name, value, token);
        public Task DeleteAsync(string name, CancellationToken token) => throw new NotSupportedException();
    }

    private static async Task ObserveDuringCleanupAsync(Task? task)
    {
        if (task is null) return;
        try
        {
            await task.WaitAsync(Limit);
        }
        catch (Exception exception) when (exception is not TimeoutException)
        {
            // Preserve the primary assertion while observing cancelled or failed writes.
        }
    }
}
