// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Collections.Concurrent;
using System.Text;
using Microsoft.Data.Sqlite;
using Tapal.Data.Store;
using Tapal.Data.Store.Sqlite;
using Tapal.Platform;

namespace Tapal.UnitTests;

public sealed class Wave60_2OnboardingRecoveryAndCloseUnitTests
{
    [Fact]
    public async Task Missing_key_detection_and_archive_start_fresh_preserves_legacy_tapal_and_task_dbs_and_initializes_fresh_store()
    {
        SqliteRuntime.Initialize();
        Assert.False(SqliteLocalMailStore.IsMissingMailboxEncryptionKeyException(
            new InvalidOperationException("Unrelated invalid operation.")));

        var root = Directory.CreateTempSubdirectory("tapal-w602-missing-key-").FullName;
        var dataDir = Path.Combine(root, "data");
        Directory.CreateDirectory(dataDir);
        var dbPath = Path.Combine(dataDir, "tapal.db");
        var blobRoot = Path.Combine(dataDir, "blobs");
        var options = new TapalStoreOptions(
            dbPath,
            blobRoot,
            EncryptAtRest: true,
            EnableFullTextSearch: true);
        var taskDbPath = Path.Combine(dataDir, "local-tasks.db");
        var legacyTaskBytes = Encoding.UTF8.GetBytes("legacy-encrypted-tasks-payload");
        var legacyTaskWalBytes = Encoding.UTF8.GetBytes("legacy-encrypted-tasks-wal");

        try
        {
            var secretsA = new InMemorySecretStore();
            var seedStore = new SqliteLocalMailStore(options, secretsA);
            await seedStore.InitializeAsync(CancellationToken.None);
            Directory.CreateDirectory(blobRoot);
            await File.WriteAllTextAsync(Path.Combine(blobRoot, "legacy.eml"), "legacy mail");
            await File.WriteAllBytesAsync(taskDbPath, legacyTaskBytes);
            await File.WriteAllBytesAsync(taskDbPath + "-wal", legacyTaskWalBytes);

            SqliteConnection.ClearAllPools();

            var secretsB = new InMemorySecretStore();
            var reopened = new SqliteLocalMailStore(options, secretsB);
            var initFailure = await Assert.ThrowsAsync<InvalidOperationException>(
                () => reopened.InitializeAsync(CancellationToken.None));

            Assert.True(SqliteLocalMailStore.IsMissingMailboxEncryptionKeyException(initFailure));

            var result = await reopened.ArchiveMissingKeyCacheAndStartFreshAsync(CancellationToken.None);

            Assert.StartsWith("legacy-key-archive-", result.RecoveryId, StringComparison.Ordinal);
            Assert.True(result.PreservedItemCount >= 4);

            var health = await reopened.CheckHealthAsync(CancellationToken.None);
            Assert.True(health.DatabaseAvailable);
            Assert.True(health.EncryptionAvailable);

            var recoveryDir = Path.Combine(dataDir, "recovery", result.RecoveryId);
            Assert.True(File.Exists(Path.Combine(recoveryDir, "database", "tapal.db")));
            Assert.Equal("legacy mail", await File.ReadAllTextAsync(Path.Combine(recoveryDir, "blobs", "legacy.eml")));
            Assert.Equal(legacyTaskBytes, await File.ReadAllBytesAsync(Path.Combine(recoveryDir, "tasks", "local-tasks.db")));
            Assert.Equal(legacyTaskWalBytes, await File.ReadAllBytesAsync(Path.Combine(recoveryDir, "tasks", "local-tasks.db-wal")));
            Assert.False(File.Exists(taskDbPath));
            Assert.False(File.Exists(taskDbPath + "-wal"));
            Assert.True(File.Exists(Path.Combine(recoveryDir, "recovery.json")));
            Assert.False(string.IsNullOrWhiteSpace(
                await secretsB.ReadAsync(options.EncryptionKeyName, CancellationToken.None)));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Archive_missing_key_refuses_when_active_key_still_exists()
    {
        SqliteRuntime.Initialize();
        var root = Directory.CreateTempSubdirectory("tapal-w602-active-key-").FullName;
        var dataDir = Path.Combine(root, "data");
        Directory.CreateDirectory(dataDir);
        var dbPath = Path.Combine(dataDir, "tapal.db");
        var blobRoot = Path.Combine(dataDir, "blobs");
        var options = new TapalStoreOptions(
            dbPath,
            blobRoot,
            EncryptAtRest: true,
            EnableFullTextSearch: true);

        try
        {
            var secrets = new InMemorySecretStore();
            var seedStore = new SqliteLocalMailStore(options, secrets);
            await seedStore.InitializeAsync(CancellationToken.None);

            SqliteConnection.ClearAllPools();

            var reopened = new SqliteLocalMailStore(options, secrets);
            await Assert.ThrowsAsync<InvalidOperationException>(
                () => reopened.ArchiveMissingKeyCacheAndStartFreshAsync(CancellationToken.None));

            Assert.True(File.Exists(dbPath));
            Assert.False(Directory.Exists(Path.Combine(dataDir, "recovery")));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    private sealed class InMemorySecretStore : ISecretStore
    {
        public ConcurrentDictionary<string, string> Values { get; } = new(StringComparer.Ordinal);

        public Task<string?> ReadAsync(string name, CancellationToken cancellationToken) =>
            Task.FromResult(Values.TryGetValue(name, out var value) ? value : null);

        public Task SaveAsync(string name, string secret, CancellationToken cancellationToken)
        {
            Values[name] = secret;
            return Task.CompletedTask;
        }

        public Task DeleteAsync(string name, CancellationToken cancellationToken)
        {
            Values.TryRemove(name, out _);
            return Task.CompletedTask;
        }
    }
}
