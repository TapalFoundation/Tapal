// SPDX-License-Identifier: Apache-2.0
// Copyright (c) 2026 Tapal Foundation contributors.

using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Data.Store.Sqlite;
using Tapal.Platform;

namespace Tapal.UnitTests;

public sealed class Wave68ZeroLossMigrationsAndContinuityTests
{
    static Wave68ZeroLossMigrationsAndContinuityTests()
    {
        SqliteRuntime.Initialize();
    }

    [Fact]
    public async Task TapalDb_ProtectedUpgrade_CreatesVerifiedSnapshot_AndPreservesAccountsAsync()
    {
        var root = Directory.CreateTempSubdirectory("tapal-w68-mail-upg-").FullName;
        var dataDir = Path.Combine(root, "data");
        Directory.CreateDirectory(dataDir);
        var dbPath = Path.Combine(dataDir, "tapal.db");
        var blobRoot = Path.Combine(dataDir, "blobs");
        var secrets = new InMemorySecretStore();
        var encryptionKey = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        await secrets.SaveAsync("tapal.local-store.key", encryptionKey, CancellationToken.None);

        try
        {
            await SeedEncryptedV122DatabaseAsync(dbPath, encryptionKey, "acc-w68-1", "Upgrade Owner", "owner@example.invalid");

            var store = new SqliteLocalMailStore(
                new TapalStoreOptions(dbPath, blobRoot, EncryptAtRest: true, EnableFullTextSearch: true),
                secrets);
            await store.InitializeAsync(CancellationToken.None);

            Assert.False(store.LastMigrationRestoredPreMigrationSnapshot);
            Assert.NotNull(store.LastMigrationSnapshotPath);
            Assert.True(File.Exists(store.LastMigrationSnapshotPath));
            Assert.False(string.IsNullOrWhiteSpace(store.LastMigrationSnapshotSha384));

            var snapshotDir = Path.Combine(dataDir, "migration-snapshots");
            var manifestFiles = Directory.GetFiles(snapshotDir, "tapal.db.pre-v123.*.sha384.json");
            Assert.Single(manifestFiles);

            var accounts = await store.ListAccountsAsync(CancellationToken.None);
            var account = Assert.Single(accounts);
            Assert.Equal("acc-w68-1", account.Id);
            Assert.Equal("Upgrade Owner", account.DisplayName);

            var applied = await store.GetAppliedMigrationsAsync(CancellationToken.None);
            Assert.Contains(SqliteSchema.StopRetentionAndVcardOriginMigrationId, applied);
            Assert.Equal(SqliteSchema.Migrations.Count, await ReadEncryptedUserVersionAsync(dbPath, encryptionKey));
        }
        finally
        {
            DeleteTempDirectory(root);
        }
    }

    [Fact]
    public async Task TapalDb_SimulatedMigrationFailure_RestoresPreUpdateSnapshot_WithZeroDataLossAsync()
    {
        var root = Directory.CreateTempSubdirectory("tapal-w68-mail-fail-").FullName;
        var dataDir = Path.Combine(root, "data");
        Directory.CreateDirectory(dataDir);
        var dbPath = Path.Combine(dataDir, "tapal.db");
        var blobRoot = Path.Combine(dataDir, "blobs");
        var secrets = new InMemorySecretStore();
        var encryptionKey = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        await secrets.SaveAsync("tapal.local-store.key", encryptionKey, CancellationToken.None);

        try
        {
            await SeedEncryptedV122DatabaseAsync(dbPath, encryptionKey, "acc-w68-fail", "Protected Owner", "safe@example.invalid");
            var options = new TapalStoreOptions(dbPath, blobRoot, EncryptAtRest: true, EnableFullTextSearch: true);

            var failingStore = new SqliteLocalMailStore(options, secrets)
            {
                BeforeApplyMigrationTestHook = id =>
                    id == SqliteSchema.StopRetentionAndVcardOriginMigrationId
                        ? new InvalidOperationException("Simulated v123 upgrade crash")
                        : null,
            };

            var failure = await Assert.ThrowsAsync<LocalStoreFailureException>(
                () => failingStore.InitializeAsync(CancellationToken.None));

            Assert.Equal(LocalStoreFailureKind.MigrationFailedRestored, failure.Kind);
            Assert.True(SqliteLocalMailStore.IsMigrationFailedRestoredException(failure));
            Assert.True(failingStore.LastMigrationRestoredPreMigrationSnapshot);
            Assert.NotNull(failingStore.LastMigrationSnapshotPath);
            Assert.True(File.Exists(failingStore.LastMigrationSnapshotPath));

            SqliteConnection.ClearAllPools();

            // Retry without the injected failure -> pre-update snapshot opens and upgrades cleanly.
            var recoveredStore = new SqliteLocalMailStore(options, secrets);
            await recoveredStore.InitializeAsync(CancellationToken.None);

            var accounts = await recoveredStore.ListAccountsAsync(CancellationToken.None);
            var account = Assert.Single(accounts);
            Assert.Equal("acc-w68-fail", account.Id);
            Assert.Equal("Protected Owner", account.DisplayName);
        }
        finally
        {
            DeleteTempDirectory(root);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TapalDb_DowngradeRefusal_RejectsFutureSchemaWithoutModifyingFilesAsync(bool bumpUserVersionOnly)
    {
        var root = Directory.CreateTempSubdirectory("tapal-w68-mail-downgrade-").FullName;
        var dataDir = Path.Combine(root, "data");
        Directory.CreateDirectory(dataDir);
        var dbPath = Path.Combine(dataDir, "tapal.db");
        var blobRoot = Path.Combine(dataDir, "blobs");
        var secrets = new InMemorySecretStore();
        var options = new TapalStoreOptions(dbPath, blobRoot, EncryptAtRest: false, EnableFullTextSearch: true);

        try
        {
            var seed = new SqliteLocalMailStore(options, secrets);
            await seed.InitializeAsync(CancellationToken.None);
            await seed.UpsertAccountAsync(
                new MailAccount("acc-future", "Future Account", "future@example.invalid", MailProviderKind.ImapSmtp, true),
                CancellationToken.None);
            SqliteConnection.ClearAllPools();

            await using (var raw = new SqliteConnection(new SqliteConnectionStringBuilder
                         {
                             DataSource = dbPath,
                             Pooling = false
                         }.ToString()))
            {
                await raw.OpenAsync();
                await using var cmd = raw.CreateCommand();
                cmd.CommandText = bumpUserVersionOnly
                    ? "PRAGMA user_version = 999;"
                    : "INSERT INTO schema_migrations(id, applied_at_utc) VALUES ('0999_future_wave', '2027-02-01T00:00:00Z');";
                await cmd.ExecuteNonQueryAsync();
            }

            SqliteConnection.ClearAllPools();
            var originalBytes = await File.ReadAllBytesAsync(dbPath);

            var olderApp = new SqliteLocalMailStore(options, secrets);
            var ex = await Assert.ThrowsAsync<LocalStoreFailureException>(
                () => olderApp.InitializeAsync(CancellationToken.None));

            Assert.True(SqliteLocalMailStore.IsDowngradeRequiredException(ex));
            Assert.Equal(LocalStoreFailureKind.Unavailable, ex.Kind);
            Assert.True(ex.IsDowngradeRequired);
            SqliteConnection.ClearAllPools();
            Assert.Equal(originalBytes, await File.ReadAllBytesAsync(dbPath));
        }
        finally
        {
            DeleteTempDirectory(root);
        }
    }

    [Fact]
    public async Task RestorePreMigrationSnapshot_VerifiesSha384_RejectsTamper_AndRestoresVerifiedSnapshotAsync()
    {
        var root = Directory.CreateTempSubdirectory("tapal-w68-restore-").FullName;
        var dataDir = Path.Combine(root, "data");
        Directory.CreateDirectory(dataDir);
        var dbPath = Path.Combine(dataDir, "tapal.db");
        var blobRoot = Path.Combine(dataDir, "blobs");
        var secrets = new InMemorySecretStore();
        var options = new TapalStoreOptions(dbPath, blobRoot, EncryptAtRest: false, EnableFullTextSearch: true);

        try
        {
            var seed = new SqliteLocalMailStore(options, secrets);
            await seed.InitializeAsync(CancellationToken.None);
            await seed.UpsertAccountAsync(
                new MailAccount("acc-snap", "Snapshot Owner", "snap@example.invalid", MailProviderKind.ImapSmtp, true),
                CancellationToken.None);
            SqliteConnection.ClearAllPools();

            var snapshotDir = Path.Combine(dataDir, "migration-snapshots");
            Directory.CreateDirectory(snapshotDir);
            var snapshotPath = Path.Combine(snapshotDir, "tapal.db.pre-v123.20270101-120000000Z.bak");
            var snapshotBytes = await File.ReadAllBytesAsync(dbPath);
            await File.WriteAllBytesAsync(snapshotPath, snapshotBytes);
            var sha384 = Convert.ToHexStringLower(SHA384.HashData(snapshotBytes));

            // Corrupt active DB.
            await File.WriteAllBytesAsync(dbPath, Encoding.UTF8.GetBytes("corrupted-sqlite-header"));
            var activeCorruptBytes = await File.ReadAllBytesAsync(dbPath);

            var restoreStore = new SqliteLocalMailStore(options, secrets);
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                restoreStore.RestorePreMigrationSnapshotAsync(snapshotPath, new string('0', 96), CancellationToken.None));
            Assert.Equal(activeCorruptBytes, await File.ReadAllBytesAsync(dbPath));

            var result = await restoreStore.RestorePreMigrationSnapshotAsync(snapshotPath, sha384, CancellationToken.None);
            Assert.StartsWith("pre-restore-", result.RecoveryId, StringComparison.Ordinal);
            Assert.True(File.Exists(Path.Combine(dataDir, "recovery", result.RecoveryId, "database", "tapal.db")));

            var restoredAccounts = await restoreStore.ListAccountsAsync(CancellationToken.None);
            var restored = Assert.Single(restoredAccounts);
            Assert.Equal("acc-snap", restored.Id);
            Assert.Equal("Snapshot Owner", restored.DisplayName);
        }
        finally
        {
            DeleteTempDirectory(root);
        }
    }

    [Fact]
    public async Task MacOSEnvelopeSecretVault_AdHoc0600ToDataProtectionKeychain_PromotesWithoutKeyLoss_AndPreservesOnDenyAsync()
    {
        // Case 1: Ad-hoc 0600 -> Signed Data Protection Keychain seamlessly promotes KEK & removes local KEK.
        var promoteRoot = Directory.CreateTempSubdirectory("tapal-w68-custody-promote-").FullName;
        var denyRoot = Directory.CreateTempSubdirectory("tapal-w68-custody-deny-").FullName;
        try
        {
            var adHocInspection = new MacOSCodeSigningInspection(
                IsMacOS: true,
                IsSigned: true,
                IsAdHocSigned: true,
                TeamIdentifier: null,
                HasKeychainAccessGroupsEntitlement: false,
                CustodyMode: MacOSSecretCustodyMode.AdHocLocalEnvelope);
            var dpInspection = new MacOSCodeSigningInspection(
                IsMacOS: true,
                IsSigned: true,
                IsAdHocSigned: false,
                TeamIdentifier: "TEAM123456",
                HasKeychainAccessGroupsEntitlement: true,
                CustodyMode: MacOSSecretCustodyMode.DataProtectionKeychainMasterKek);

            var keychain = new MockDataProtectionClient();
            using (var adHocVault = new MacOSEnvelopeSecretVault("com.tapal.app.test", promoteRoot, adHocInspection, keychain))
            {
                await adHocVault.SaveAsync("tapal.local-store.key", "super-secret-sqlcipher-key", CancellationToken.None);
                Assert.True(File.Exists(Path.Combine(promoteRoot, "tapal-master.kek.v1")));
                Assert.Equal(0, keychain.TotalCalls);
            }

            using (var signedVault = new MacOSEnvelopeSecretVault("com.tapal.app.test", promoteRoot, dpInspection, keychain))
            {
                var recoveredSecret = await signedVault.ReadAsync("tapal.local-store.key", CancellationToken.None);
                Assert.Equal("super-secret-sqlcipher-key", recoveredSecret);
                Assert.False(File.Exists(Path.Combine(promoteRoot, "tapal-master.kek.v1")));
                Assert.True(File.Exists(Path.Combine(promoteRoot, "custody-upgraded-v1.json")));
                Assert.Contains("tapal.master.kek.v1", keychain.StoredKeys);
                Assert.Equal(1, keychain.AddCalls);
            }

            // Second signed open reads directly from Keychain with zero extra adds or re-promotion.
            using (var secondSignedVault = new MacOSEnvelopeSecretVault("com.tapal.app.test", promoteRoot, dpInspection, keychain))
            {
                var again = await secondSignedVault.ReadAsync("tapal.local-store.key", CancellationToken.None);
                Assert.Equal("super-secret-sqlcipher-key", again);
                Assert.Equal(1, keychain.AddCalls);
            }

            // Case 2: If Keychain access is denied (-25293), local 0600 KEK is preserved untouched with zero loss.
            using (var adHocDenyVault = new MacOSEnvelopeSecretVault("com.tapal.app.deny", denyRoot, adHocInspection, new MockDataProtectionClient()))
            {
                await adHocDenyVault.SaveAsync("tapal.local-store.key", "deny-preserved-key", CancellationToken.None);
            }

            var denyingClient = new MockDataProtectionClient
            {
                OnRead = (_, _) => new MacOSKeychainDataResult(-25293, null),
            };
            using var deniedVault = new MacOSEnvelopeSecretVault("com.tapal.app.deny", denyRoot, dpInspection, denyingClient);
            await Assert.ThrowsAsync<MacOSKeychainAccessDeniedException>(() =>
                deniedVault.ReadAsync("tapal.local-store.key", CancellationToken.None));
            Assert.True(deniedVault.IsKeychainAccessDenied);
            Assert.True(File.Exists(Path.Combine(denyRoot, "tapal-master.kek.v1")));
            Assert.False(File.Exists(Path.Combine(denyRoot, "custody-upgraded-v1.json")));
        }
        finally
        {
            DeleteTempDirectory(promoteRoot);
            DeleteTempDirectory(denyRoot);
        }
    }

    private static async Task SeedEncryptedV122DatabaseAsync(
        string dbPath,
        string encryptionKey,
        string accountId,
        string displayName,
        string primaryAddress)
    {
        await using var conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Pooling = false,
            Mode = SqliteOpenMode.ReadWriteCreate,
        }.ToString());
        await conn.OpenAsync();
        await ExecuteSqlAsync(conn, $"PRAGMA key = '{encryptionKey}';");
        await ExecuteSqlAsync(conn, "PRAGMA foreign_keys = ON;");
        await ExecuteSqlAsync(conn, """
            CREATE TABLE IF NOT EXISTS schema_migrations (
                id TEXT PRIMARY KEY NOT NULL,
                applied_at_utc TEXT NOT NULL
            );
            """);

        foreach (var (id, sql) in SqliteSchema.Migrations.Take(122))
        {
            var legacyAlterTable = id == SqliteSchema.GenericBlobWriterBindingsMigrationId;
            if (legacyAlterTable)
            {
                await ExecuteSqlAsync(conn, "PRAGMA legacy_alter_table = ON;");
            }

            await ExecuteSqlAsync(conn, sql);
            if (legacyAlterTable)
            {
                await ExecuteSqlAsync(conn, "PRAGMA legacy_alter_table = OFF;");
            }

            await using var insert = conn.CreateCommand();
            insert.CommandText = "INSERT INTO schema_migrations (id, applied_at_utc) VALUES ($id, $at);";
            insert.Parameters.AddWithValue("$id", id);
            insert.Parameters.AddWithValue("$at", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
            await insert.ExecuteNonQueryAsync();
        }

        await using var acc = conn.CreateCommand();
        acc.CommandText = """
            INSERT INTO accounts(id, display_name, primary_address, provider_kind, is_enabled, account_incarnation_id,
                special_show_sent, special_show_drafts, special_include_junk, special_include_trash,
                special_policy_new_install_baseline)
            VALUES ($id, $name, $addr, 'ImapSmtp', 1, NULL, 1, 1, 0, 0, 1);
            """;
        acc.Parameters.AddWithValue("$id", accountId);
        acc.Parameters.AddWithValue("$name", displayName);
        acc.Parameters.AddWithValue("$addr", primaryAddress);
        await acc.ExecuteNonQueryAsync();
        SqliteConnection.ClearAllPools();
    }

    private static async Task<int> ReadEncryptedUserVersionAsync(string dbPath, string encryptionKey)
    {
        await using var conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Pooling = false,
            Mode = SqliteOpenMode.ReadOnly,
        }.ToString());
        await conn.OpenAsync();
        await ExecuteSqlAsync(conn, $"PRAGMA key = '{encryptionKey}';");
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA user_version;";
        var result = await cmd.ExecuteScalarAsync();
        SqliteConnection.ClearAllPools();
        return result is null or DBNull ? 0 : Convert.ToInt32(result, CultureInfo.InvariantCulture);
    }

    private static async Task ExecuteSqlAsync(SqliteConnection conn, string sql)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }

    private static void DeleteTempDirectory(string root)
    {
        SqliteConnection.ClearAllPools();
        try
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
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

    private sealed class MockDataProtectionClient : IMacOSDataProtectionKeychainClient
    {
        private readonly ConcurrentDictionary<string, byte[]> store = new(StringComparer.Ordinal);
        internal Func<string, string, MacOSKeychainDataResult>? OnRead { get; init; }
        internal int ReadCalls;
        internal int AddCalls;
        internal int UpdateCalls;
        internal int DeleteCalls;
        internal int TotalCalls => ReadCalls + AddCalls + UpdateCalls + DeleteCalls;
        internal string[] StoredKeys => store.Keys.OrderBy(k => k, StringComparer.Ordinal).ToArray();

        public MacOSKeychainDataResult ReadGenericItem(string serviceName, string accountName)
        {
            Interlocked.Increment(ref ReadCalls);
            if (OnRead is not null)
            {
                return OnRead(serviceName, accountName);
            }

            return store.TryGetValue(accountName, out var bytes)
                ? new MacOSKeychainDataResult(0, bytes.ToArray())
                : new MacOSKeychainDataResult(-25300, null);
        }

        public int AddGenericItem(string serviceName, string accountName, byte[] data)
        {
            Interlocked.Increment(ref AddCalls);
            return store.TryAdd(accountName, data.ToArray()) ? 0 : -25299;
        }

        public int UpdateGenericItem(string serviceName, string accountName, byte[] data)
        {
            Interlocked.Increment(ref UpdateCalls);
            if (!store.ContainsKey(accountName)) return -25300;
            store[accountName] = data.ToArray();
            return 0;
        }

        public int DeleteGenericItem(string serviceName, string accountName)
        {
            Interlocked.Increment(ref DeleteCalls);
            return store.TryRemove(accountName, out _) ? 0 : -25300;
        }
    }
}
