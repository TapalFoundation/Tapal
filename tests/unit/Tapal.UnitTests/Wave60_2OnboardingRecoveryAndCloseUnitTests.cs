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
    public async Task Missing_key_detection_preserves_existing_files_without_creating_recovery_archives_and_recovers_on_key_restoration()
    {
        SqliteRuntime.Initialize();
        Assert.False(SqliteLocalMailStore.IsMissingMailboxEncryptionKeyException(
            new InvalidOperationException("Unrelated invalid operation.")));
        Assert.Null(typeof(SqliteLocalMailStore).GetMethod("ArchiveMissingKeyCacheAndStartFreshAsync"));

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

        try
        {
            var secretsA = new InMemorySecretStore();
            var seedStore = new SqliteLocalMailStore(options, secretsA);
            await seedStore.InitializeAsync(CancellationToken.None);
            Directory.CreateDirectory(blobRoot);
            await File.WriteAllTextAsync(Path.Combine(blobRoot, "legacy.eml"), "legacy mail");
            await File.WriteAllBytesAsync(taskDbPath, legacyTaskBytes);
            var savedKey = await secretsA.ReadAsync(options.EncryptionKeyName, CancellationToken.None);
            Assert.False(string.IsNullOrWhiteSpace(savedKey));

            SqliteConnection.ClearAllPools();

            var secretsB = new InMemorySecretStore();
            var reopened = new SqliteLocalMailStore(options, secretsB);
            var initFailure = await Assert.ThrowsAsync<InvalidOperationException>(
                () => reopened.InitializeAsync(CancellationToken.None));

            Assert.True(SqliteLocalMailStore.IsMissingMailboxEncryptionKeyException(initFailure));
            Assert.True(File.Exists(dbPath));
            Assert.Equal("legacy mail", await File.ReadAllTextAsync(Path.Combine(blobRoot, "legacy.eml")));
            Assert.Equal(legacyTaskBytes, await File.ReadAllBytesAsync(taskDbPath));
            Assert.False(Directory.Exists(Path.Combine(dataDir, "recovery")));

            // Restoring the custody key reopens in place with zero garbage directories.
            await secretsB.SaveAsync(options.EncryptionKeyName, savedKey!, CancellationToken.None);
            await reopened.InitializeAsync(CancellationToken.None);
            var health = await reopened.CheckHealthAsync(CancellationToken.None);
            Assert.True(health.DatabaseAvailable);
            Assert.True(health.EncryptionAvailable);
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
