// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Text;
using Microsoft.Data.Sqlite;
using Tapal.Data.Store;
using Tapal.Data.Store.Sqlite;

namespace Tapal.UnitTests;

public sealed class LocalMailboxRecoveryCompatibilityTests
{
    [Theory]
    [InlineData("unknown-receipt", true)]
    [InlineData("incompatible-columns", true)]
    [InlineData("unversioned-content", true)]
    [InlineData("compatible-empty-history", false)]
    public async Task Malformed_wal_does_not_bypass_original_mailbox_history(
        string source, bool unsupported)
    {
        SqliteRuntime.Initialize();
        var root = Directory.CreateTempSubdirectory("tapal-history-recovery-").FullName;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        var database = Path.Combine(root, "mail.db");
        var blobs = Path.Combine(root, "blobs");
        var blob = Path.Combine(blobs, "original.eml");
        var configuration = Path.Combine(root, "mail-accounts.json");
        try
        {
            // The real provider owns the seed and closes before original bytes
            // are observed. No live original is opened by the test after WAL creation.
            await using (var seed = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = database, Pooling = false, Mode = SqliteOpenMode.ReadWriteCreate
            }.ToString()))
            {
                await seed.OpenAsync(token);
                await using var command = seed.CreateCommand();
                command.CommandText = source switch
                {
                    "unknown-receipt" => """
                        CREATE TABLE schema_migrations(id TEXT PRIMARY KEY NOT NULL, applied_at_utc TEXT NOT NULL);
                        INSERT INTO schema_migrations VALUES('9999_future_tapal', '2026-10-18T00:00:00Z');
                        """,
                    "incompatible-columns" => "CREATE TABLE schema_migrations(unrecognized TEXT);",
                    "unversioned-content" => "CREATE TABLE retained_user_data(value TEXT); INSERT INTO retained_user_data VALUES('keep');",
                    "compatible-empty-history" => "CREATE TABLE schema_migrations(id TEXT PRIMARY KEY NOT NULL, applied_at_utc TEXT NOT NULL);",
                    _ => throw new ArgumentOutOfRangeException(nameof(source))
                };
                await command.ExecuteNonQueryAsync(token);
            }
            Directory.CreateDirectory(blobs);
            var blobBytes = Encoding.UTF8.GetBytes("Original user message");
            var configurationBytes = Encoding.UTF8.GetBytes("{\"retained\":\"original account settings\"}");
            var malformedWal = Encoding.ASCII.GetBytes("incomplete-wal");
            await File.WriteAllBytesAsync(blob, blobBytes, token);
            await File.WriteAllBytesAsync(configuration, configurationBytes, token);
            var databaseBytes = await File.ReadAllBytesAsync(database, token);
            await File.WriteAllBytesAsync(database + "-wal", malformedWal, token);
            var store = new SqliteLocalMailStore(new TapalStoreOptions(
                database, blobs, EncryptAtRest: false, EnableFullTextSearch: true));

            var initialization = await Assert.ThrowsAsync<LocalStoreFailureException>(
                () => store.InitializeAsync(token));
            Assert.Equal(unsupported ? LocalStoreFailureKind.Unavailable : LocalStoreFailureKind.Corrupt,
                initialization.Kind);
            if (unsupported)
            {
                var rebuild = await Assert.ThrowsAsync<LocalStoreFailureException>(
                    () => store.PreserveAndRebuildAsync(token));
                Assert.Equal(LocalStoreFailureKind.Unavailable, rebuild.Kind);
            }
            Assert.Equal(databaseBytes, await File.ReadAllBytesAsync(database, token));
            Assert.Equal(malformedWal, await File.ReadAllBytesAsync(database + "-wal", token));
            Assert.Equal(blobBytes, await File.ReadAllBytesAsync(blob, token));
            Assert.Equal(configurationBytes, await File.ReadAllBytesAsync(configuration, token));
            Assert.False(Directory.Exists(Path.Combine(root, "recovery")));
        }
        finally
        {
            // This is the isolated test-owned directory, never a selected profile.
            Directory.Delete(root, recursive: true);
        }
    }
}
