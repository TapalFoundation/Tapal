using System.Text;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Data.Store.Blob;
using Tapal.Platform;

namespace Tapal.IntegrationTests;

public sealed class AttachmentBlobKeyCreationTests
{
    private const string KeyName = "tapal.synthetic-blob-concurrency.key.v1";
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(15);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Separate_blob_stores_adopt_one_key_and_reopen_both_payloads(bool staleReadAfterCommit)
    {
        var root = Directory.CreateTempSubdirectory("tapal-blob-key-creation-").FullName;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var token = timeout.Token;
        var backend = new SharedSecrets(staleReadAfterCommit, contendAtCreation: !staleReadAfterCommit);
        var storeA = CreateStore(root, backend, "A");
        var storeB = CreateStore(root, backend, "B");
        var bytesA = Encoding.UTF8.GetBytes("Synthetic attachment A: exact content before contention.");
        var bytesB = Encoding.UTF8.GetBytes("Synthetic attachment B: exact content after contention.");
        Task<AttachmentMetadata>? writeA = null;
        Task<AttachmentMetadata>? writeB = null;
        try
        {
            AttachmentMetadata first;
            if (staleReadAfterCommit)
            {
                writeB = SaveAsync(storeB, "synthetic-message-B", bytesB, token);
                await backend.StaleReadObserved.Task.WaitAsync(Limit, token);
                writeA = SaveAsync(storeA, "synthetic-message-A", bytesA, token);
                first = await writeA.WaitAsync(Limit, token);
                Assert.False(writeB.IsCompleted);
                Assert.True(File.Exists(storeA.ResolveStorageKey(first.StorageKey)));
                Assert.Equal(1, backend.CreationCount);
                backend.ReleaseStaleRead.TrySetResult();
            }
            else
            {
                writeA = SaveAsync(storeA, "synthetic-message-A", bytesA, token);
                await backend.FirstCreatorObserved.Task.WaitAsync(Limit, token);
                writeB = SaveAsync(storeB, "synthetic-message-B", bytesB, token);
                await backend.BothCreatorsObserved.Task.WaitAsync(Limit, token);
                first = await writeA.WaitAsync(Limit, token);
            }

            var second = await writeB!.WaitAsync(Limit, token);
            Assert.Equal(2, backend.MissingFirstReads);
            Assert.Equal(1, backend.CreationCount);
            Assert.Equal(staleReadAfterCommit ? 1 : 2, backend.AtomicCallCount);
            Assert.Equal(0, backend.ReplacingSaveCount);
            var winner = backend.Current;
            Assert.False(string.IsNullOrWhiteSpace(winner));

            // A fresh wrapper and blob store must authenticate both ciphertexts
            // with the one persisted winner, without an in-memory key cache.
            var reopened = CreateStore(root, backend, "reopen");
            await reopened.InitializeEncryptionAsync(token).WaitAsync(Limit, token);
            Assert.Equal(bytesA, await reopened.ReadBytesAsync(first.StorageKey, token));
            Assert.Equal(bytesB, await reopened.ReadBytesAsync(second.StorageKey, token));
            Assert.Equal(winner, backend.Current);
            Assert.Equal(1, backend.CreationCount);
            foreach (var metadata in new[] { first, second })
            {
                var ciphertext = await File.ReadAllBytesAsync(reopened.ResolveStorageKey(metadata.StorageKey), token);
                Assert.Equal("TAPBLB02", Encoding.ASCII.GetString(ciphertext, 0, 8));
                Assert.DoesNotContain("Synthetic attachment", Encoding.UTF8.GetString(ciphertext), StringComparison.Ordinal);
            }

            Assert.Empty(Directory.EnumerateFiles(Path.Combine(root, ".staging")));
        }
        finally
        {
            timeout.Cancel();
            backend.ReleaseStaleRead.TrySetResult();
            backend.BothCreatorsObserved.TrySetResult();
            await ObserveDuringCleanupAsync(writeA);
            await ObserveDuringCleanupAsync(writeB);
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Genuinely_missing_blob_key_rejects_initialization_read_and_write_without_replacing_ciphertext()
    {
        var root = Directory.CreateTempSubdirectory("tapal-blob-missing-key-").FullName;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        var backend = new SharedSecrets(staleReadAfterCommit: false, contendAtCreation: false);
        try
        {
            var store = CreateStore(root, backend, "initial");
            var saved = await SaveAsync(store, "synthetic-existing-message",
                Encoding.UTF8.GetBytes("Synthetic attachment retained when its key is unavailable."), token);
            var before = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
                .ToDictionary(path => Path.GetRelativePath(root, path), File.ReadAllBytes, StringComparer.Ordinal);
            var originalKey = backend.Current;
            backend.RemoveKey();
            var reopened = CreateStore(root, backend, "missing");

            var initializeFailure = await Assert.ThrowsAsync<LocalStoreFailureException>(() =>
                reopened.InitializeEncryptionAsync(token));
            var readFailure = await Assert.ThrowsAsync<LocalStoreFailureException>(() =>
                reopened.ReadBytesAsync(saved.StorageKey, token));
            var writeFailure = await Assert.ThrowsAsync<LocalStoreFailureException>(() =>
                SaveAsync(reopened, "synthetic-rejected-message", Encoding.UTF8.GetBytes("Must not be saved"), token));
            Assert.All(new[] { initializeFailure, readFailure, writeFailure }, failure =>
                Assert.IsType<InvalidDataException>(failure.InnerException));
            Assert.Null(backend.Current);
            Assert.Equal(1, backend.CreationCount);
            Assert.Equal(1, backend.AtomicCallCount);
            Assert.Equal(0, backend.ReplacingSaveCount);
            var after = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
                .ToDictionary(path => Path.GetRelativePath(root, path), File.ReadAllBytes, StringComparer.Ordinal);
            Assert.Equal(before.Keys.Order(), after.Keys.Order());
            foreach (var entry in before) Assert.Equal(entry.Value, after[entry.Key]);

            // Recovering the original synthetic key proves the retained bytes
            // still authenticate; this does not mutate any production credential.
            backend.RestoreKey(originalKey!);
            Assert.Equal(Encoding.UTF8.GetBytes("Synthetic attachment retained when its key is unavailable."),
                await CreateStore(root, backend, "recovered").ReadBytesAsync(saved.StorageKey, token));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static AttachmentBlobStore CreateStore(string root, SharedSecrets backend, string role) =>
        new(root, new SecretView(backend, role), encryptAtRest: true, KeyName);

    private static async Task<AttachmentMetadata> SaveAsync(
        AttachmentBlobStore store, string messageId, byte[] bytes, CancellationToken token)
    {
        using var content = new MemoryStream(bytes, writable: false);
        return await store.SaveAttachmentAsync(messageId, "synthetic.txt", "text/plain", content, token);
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
            // Observe pending writes when an earlier assertion failed; do not
            // replace that primary failure with its cleanup cancellation.
        }
    }

    private sealed class SharedSecrets(bool staleReadAfterCommit, bool contendAtCreation)
    {
        private readonly object gate = new();
        private readonly HashSet<string> firstReaders = [];
        private string? current;
        private int creations;
        private int atomicCalls;
        private int replacingSaves;
        private int missingFirstReads;
        public TaskCompletionSource StaleReadObserved { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseStaleRead { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource FirstCreatorObserved { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource BothCreatorsObserved { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string? Current { get { lock (gate) return current; } }
        public int CreationCount { get { lock (gate) return creations; } }
        public int AtomicCallCount { get { lock (gate) return atomicCalls; } }
        public int ReplacingSaveCount { get { lock (gate) return replacingSaves; } }
        public int MissingFirstReads { get { lock (gate) return missingFirstReads; } }

        public async Task<string?> ReadAsync(string role, string name, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Assert.Equal(KeyName, name);
            string? snapshot;
            bool hold;
            lock (gate)
            {
                snapshot = current;
                var firstRead = firstReaders.Add(role);
                if (firstRead && snapshot is null) missingFirstReads++;
                hold = staleReadAfterCommit && role == "B" && firstRead;
                if (hold)
                {
                    Assert.Null(snapshot);
                    StaleReadObserved.TrySetResult();
                }
            }

            if (hold) await ReleaseStaleRead.Task.WaitAsync(Limit, token);
            return snapshot;
        }

        public async Task<string> GetOrCreateAsync(string name, string candidate, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Assert.Equal(KeyName, name);
            lock (gate)
            {
                atomicCalls++;
                FirstCreatorObserved.TrySetResult();
                if (atomicCalls == 2) BothCreatorsObserved.TrySetResult();
            }

            // Pause before the atomic operation, never within its critical
            // section. This forces both callers to reach creation before a win.
            if (contendAtCreation) await BothCreatorsObserved.Task.WaitAsync(Limit, token);
            token.ThrowIfCancellationRequested();
            lock (gate)
            {
                if (current is null)
                {
                    current = candidate;
                    creations++;
                }

                return current;
            }
        }

        public Task SaveAsync(string name, string value, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Assert.Equal(KeyName, name);
            lock (gate)
            {
                current = value;
                replacingSaves++;
            }

            return Task.CompletedTask;
        }

        public void RemoveKey() { lock (gate) current = null; }
        public void RestoreKey(string original) { lock (gate) current = original; }
    }

    private sealed class SecretView(SharedSecrets backend, string role) : ISecretStore
    {
        public Task<string?> ReadAsync(string name, CancellationToken token) => backend.ReadAsync(role, name, token);
        public Task<string> GetOrCreateAsync(string name, string candidate, CancellationToken token) =>
            backend.GetOrCreateAsync(name, candidate, token);
        public Task SaveAsync(string name, string value, CancellationToken token) => backend.SaveAsync(name, value, token);
        public Task DeleteAsync(string name, CancellationToken token) => throw new NotSupportedException();
    }
}
