using System.Collections.Concurrent;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Data.Store.Sqlite;
using Tapal.Platform;

namespace Tapal.IntegrationTests;

// Public correctness tests, not timing/route-selection assertions. The separate
// exact-helper/native-bridge probe proves optimization eligibility. These tests
// deliberately also pass when a supported provider correctly takes native fallback.
[Collection("TapalIntegrationHeavySequential")]
public sealed partial class MailDerivedKeyCacheTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task Native_passphrase_mailbox_accepts_public_writes_and_reopens_with_original_passphrase(int secretCase)
    {
        using var fixture = new Fixture(Secret(secretCase));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var token = deadline.Token;
        await fixture.SeedAsync(fixture.Database, "original", token);
        var salt = Header(fixture.Database);
        var store = fixture.Create();
        Assert.Equal(Account("original"), Assert.Single(await store.ListAccountsAsync(token)));
        var reads = fixture.Secrets.Reads;
        Assert.Single(await store.ListAccountsAsync(token));
        Assert.Equal(reads + 1, fixture.Secrets.Reads);
        await store.UpsertAccountAsync(Account("written"), token);
        Assert.Equal(new[] { "original", "written" },
            (await store.ListAccountsAsync(token)).Select(item => item.Id).Order(StringComparer.Ordinal));
        Assert.Equal(new[] { "original", "written" }, await fixture.ReadNativeIdsAsync(token));
        Assert.True(Header(fixture.Database).SequenceEqual(salt), "Database salt changed unexpectedly.");
        Assert.Equal(0, fixture.Secrets.DatabaseCreations);
        Assert.Equal(0, fixture.Secrets.DatabaseSaves);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("locked")]
    [InlineData("wrong")]
    [InlineData("cancel")]
    public async Task Warm_wrapper_cannot_bypass_current_secret_failure_and_preserves_bytes(string failure)
    {
        using var fixture = new Fixture(Secret(0));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        using var canceled = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        var token = deadline.Token;
        await fixture.SeedAsync(fixture.Database, "retained", token);
        var store = fixture.Create();
        Assert.Single(await store.ListAccountsAsync(token));
        Assert.Single(await store.ListAccountsAsync(token));
        var before = fixture.Payloads();
        var reads = fixture.Secrets.Reads;
        fixture.Secrets.Mode = failure;
        Task<IReadOnlyList<MailAccount>>? pending = null;
        try
        {
            pending = store.ListAccountsAsync(failure == "cancel" ? canceled.Token : token);
            if (failure == "cancel")
            {
                await fixture.Secrets.ReadEntered.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
                Assert.False(pending.IsCompleted);
                canceled.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
            }
            else
            {
                var exception = await Record.ExceptionAsync(() => pending!);
                Assert.NotNull(exception);
                Assert.False(exception is OperationCanceledException);
                if (failure == "locked") Assert.Same(fixture.Secrets.LockedFailure, exception);
                if (failure == "missing") Assert.IsType<InvalidOperationException>(exception);
                if (failure == "wrong")
                    AssertCorrupt(exception);
            }
            Assert.Equal(reads + (failure == "missing" ? 2 : 1), fixture.Secrets.Reads);
            fixture.AssertPayloads(before);
            Assert.Equal(0, fixture.Secrets.DatabaseCreations);
            Assert.Equal(0, fixture.Secrets.DatabaseSaves);
            fixture.Secrets.Mode = "normal";
            Assert.Equal(Account("retained"), Assert.Single(await store.ListAccountsAsync(token)));
            Assert.Equal(new[] { "retained" }, await fixture.ReadNativeIdsAsync(token));
        }
        finally
        {
            canceled.Cancel();
            fixture.Secrets.Release.TrySetResult();
            if (pending is not null)
            {
                try { await pending.WaitAsync(TimeSpan.FromSeconds(10)); }
                catch (Exception) when (pending.IsCompleted) { }
                catch { fixture.Retain = true; throw; }
            }
        }
    }

    [Fact]
    public async Task Warm_wrapper_reads_replacement_at_same_path_and_size_with_new_salt()
    {
        using var fixture = new Fixture(Secret(0));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var token = deadline.Token;
        await fixture.SeedAsync(fixture.Database, "old", token);
        var store = fixture.Create();
        Assert.Equal("old", Assert.Single(await store.ListAccountsAsync(token)).Id);
        Assert.Single(await store.ListAccountsAsync(token));
        var oldSalt = Header(fixture.Database);
        var replacement = Path.Combine(fixture.Root, "replacement.db");
        await fixture.SeedAsync(replacement, "new", token);
        var newSalt = Header(replacement);
        Assert.False(oldSalt.SequenceEqual(newSalt), "Independent synthetic salts unexpectedly matched.");
        Assert.Equal(new FileInfo(fixture.Database).Length, new FileInfo(replacement).Length);
        await using (await LocalDatabaseLease.AcquireAsync(fixture.Database, token))
        {
            foreach (var suffix in new[] { "", "-wal", "-shm" })
            {
                var oldPath = fixture.Database + suffix;
                if (File.Exists(oldPath)) File.Move(oldPath, oldPath + ".preserved");
                if (File.Exists(replacement + suffix)) File.Move(replacement + suffix, oldPath);
            }
        }
        var reads = fixture.Secrets.Reads;
        Assert.Equal(Account("new"), Assert.Single(await store.ListAccountsAsync(token)));
        Assert.Equal(reads + 1, fixture.Secrets.Reads);
        await store.UpsertAccountAsync(Account("added"), token);
        Assert.Equal(new[] { "added", "new" }, await fixture.ReadNativeIdsAsync(token));
        Assert.True(newSalt.SequenceEqual(Header(fixture.Database)), "Replacement salt changed unexpectedly.");
    }

    [Fact]
    public async Task Warm_wrapper_rejects_authenticated_corruption_with_unchanged_salt_and_can_retry_restored_bytes()
    {
        using var fixture = new Fixture(Secret(0));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var token = deadline.Token;
        await fixture.SeedAsync(fixture.Database, "retained", token);
        var store = fixture.Create();
        Assert.Single(await store.ListAccountsAsync(token));
        Assert.Single(await store.ListAccountsAsync(token));
        var original = await File.ReadAllBytesAsync(fixture.Database, token);
        var damaged = original.ToArray();
        damaged[64] ^= 0x80; // Authenticated page1 ciphertext, outside the16-byte salt.
        await using (await LocalDatabaseLease.AcquireAsync(fixture.Database, token))
            await File.WriteAllBytesAsync(fixture.Database, damaged, token);
        var before = fixture.Payloads();
        var reads = fixture.Secrets.Reads;
        var exception = await Record.ExceptionAsync(() => store.ListAccountsAsync(token));
        Assert.NotNull(exception);
        AssertCorrupt(exception);
        Assert.Equal(reads + 1, fixture.Secrets.Reads);
        fixture.AssertPayloads(before);
        Assert.True(original.AsSpan(0, 16).SequenceEqual(Header(fixture.Database)), "Corruption fixture changed salt.");
        await using (await LocalDatabaseLease.AcquireAsync(fixture.Database, token))
            await File.WriteAllBytesAsync(fixture.Database, original, token);
        Assert.Equal(Account("retained"), Assert.Single(await store.ListAccountsAsync(token)));
        Assert.Equal(new[] { "retained" }, await fixture.ReadNativeIdsAsync(token));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Legacy_raw_key_specification_uses_compatible_native_fallback(bool explicitSalt)
    {
        // Synthetic values only; never include a key in assertion output/data labels.
        var bytes = RandomNumberGenerator.GetBytes(explicitSalt ? 48 : 32);
        string secret;
        try { secret = "x'" + Convert.ToHexString(bytes) + "'"; }
        finally { CryptographicOperations.ZeroMemory(bytes); }
        using var fixture = new Fixture(secret);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var token = deadline.Token;
        await fixture.SeedAsync(fixture.Database, "raw-original", token);
        var store = fixture.Create();
        Assert.Equal(Account("raw-original"), Assert.Single(await store.ListAccountsAsync(token)));
        var reads = fixture.Secrets.Reads;
        Assert.Single(await store.ListAccountsAsync(token));
        Assert.Equal(reads + 1, fixture.Secrets.Reads);
        await store.UpsertAccountAsync(Account("raw-written"), token);
        Assert.Equal(new[] { "raw-original", "raw-written" }, await fixture.ReadNativeIdsAsync(token));
        Assert.Equal(0, fixture.Secrets.DatabaseCreations);
        Assert.Equal(0, fixture.Secrets.DatabaseSaves);
    }

    private static void AssertCorrupt(Exception exception)
    {
        // Optimized authentication fails inside translated OpenConnectionAsync;
        // native fallback may fail later at the existing public query boundary.
        if (exception is LocalStoreFailureException translated)
            Assert.Equal(LocalStoreFailureKind.Corrupt, translated.Kind);
        else
            Assert.Contains(Assert.IsType<SqliteException>(exception).SqliteErrorCode, new[] { 11, 26 });
    }

    private static string Secret(int variant)
    {
        if (variant == 1) return "Synthetic 'quoted' passphrase";
        if (variant == 2) return "Synthetic മലയാളം 🔐 passphrase";
        var bytes = RandomNumberGenerator.GetBytes(32);
        try { return Convert.ToBase64String(bytes); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private static byte[] Header(string path)
    {
        using var stream = File.OpenRead(path);
        var result = new byte[16]; stream.ReadExactly(result); return result;
    }

    private static MailAccount Account(string id) =>
        new(id, "Synthetic " + id, id + "@example.invalid", MailProviderKind.ImapSmtp, true);

    private sealed class Fixture : IDisposable
    {
        private readonly string originalSecret;
        public string Root { get; } = Directory.CreateTempSubdirectory("tapal-mail-derived-key-").FullName;
        public string Database => Path.Combine(Root, "mail.db");
        public ObservedSecrets Secrets { get; }
        public bool Retain { get; set; }
        public Fixture(string secret) { originalSecret = secret; Secrets = new(secret); }
        public SqliteLocalMailStore Create() => new(new TapalStoreOptions(Database,
            Path.Combine(Root, "blobs"), true, true, ObservedSecrets.DatabaseKey), Secrets);

        public async Task SeedAsync(string path, string accountId, CancellationToken token)
        {
            SqliteRuntime.Initialize();
            await using var connection = await NativeOpenAsync(path, create: true, token);
            await RunAsync(connection, "PRAGMA journal_mode=WAL;", token);
            await using (var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(token))
            {
                foreach (var (id, sql) in SqliteSchema.Migrations)
                {
                    await using var migration = connection.CreateCommand();
                    migration.Transaction = transaction;
                    migration.CommandText = sql;
                    await migration.ExecuteNonQueryAsync(token);
                    migration.CommandText = "INSERT INTO schema_migrations(id,applied_at_utc) VALUES($id,$at);";
                    migration.Parameters.AddWithValue("$id", id);
                    migration.Parameters.AddWithValue("$at", "2026-09-22T00:00:00.0000000+00:00");
                    await migration.ExecuteNonQueryAsync(token);
                }
                var account = Account(accountId);
                await using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = "INSERT INTO accounts(id,display_name,primary_address,provider_kind,is_enabled) VALUES($id,$name,$address,'ImapSmtp',1);";
                command.Parameters.AddWithValue("$id", account.Id);
                command.Parameters.AddWithValue("$name", account.DisplayName);
                command.Parameters.AddWithValue("$address", account.PrimaryAddress);
                await command.ExecuteNonQueryAsync(token);
                await transaction.CommitAsync(token);
            }
            await RunAsync(connection, "PRAGMA wal_checkpoint(TRUNCATE);", token);
        }

        public async Task<string[]> ReadNativeIdsAsync(CancellationToken token)
        {
            await using var connection = await NativeOpenAsync(Database, create: false, token);
            var result = new List<string>();
            await using (var command = connection.CreateCommand())
            {
                command.CommandText = "SELECT id FROM accounts ORDER BY id;";
                await using var reader = await command.ExecuteReaderAsync(token);
                while (await reader.ReadAsync(token)) result.Add(reader.GetString(0));
            }
            await using var integrity = connection.CreateCommand();
            integrity.CommandText = "PRAGMA cipher_integrity_check;";
            await using var errors = await integrity.ExecuteReaderAsync(token);
            Assert.False(await errors.ReadAsync(token), "Synthetic encrypted mailbox failed native integrity check.");
            return result.ToArray();
        }

        private async Task<SqliteConnection> NativeOpenAsync(string path, bool create, CancellationToken token)
        {
            var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = path, Pooling = false, Mode = create ? SqliteOpenMode.ReadWriteCreate : SqliteOpenMode.ReadOnly }.ToString());
            try
            {
                await connection.OpenAsync(token);
                // Baseline native passphrase path, intentionally independent of the cache.
                await RunAsync(connection, "PRAGMA key='" + originalSecret.Replace("'", "''", StringComparison.Ordinal) + "';", token);
                return connection;
            }
            catch { await connection.DisposeAsync(); throw; }
        }

        public Dictionary<string, byte[]> Payloads() => Directory.EnumerateFiles(Root, "*", SearchOption.AllDirectories)
            .Where(path => !path.EndsWith(".lifecycle.lock", StringComparison.Ordinal))
            .ToDictionary(path => Path.GetRelativePath(Root, path), File.ReadAllBytes, StringComparer.Ordinal);
        public void AssertPayloads(Dictionary<string, byte[]> before)
        {
            var after = Payloads();
            Assert.Equal(before.Keys.Order(StringComparer.Ordinal), after.Keys.Order(StringComparer.Ordinal));
            foreach (var item in before)
                Assert.True(item.Value.SequenceEqual(after[item.Key]), "Synthetic payload changed: " + item.Key);
        }
        public void Dispose() { if (!Retain) Directory.Delete(Root, recursive: true); }
    }

    private static async Task RunAsync(SqliteConnection connection, string sql, CancellationToken token)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(token);
    }

    private sealed class ObservedSecrets : ISecretStore
    {
        public const string DatabaseKey = "synthetic.mail.derived-key";
        private readonly ConcurrentDictionary<string, string> values = new(StringComparer.Ordinal);
        private int reads;
        public int Reads => Volatile.Read(ref reads);
        public int DatabaseCreations { get; private set; }
        public int DatabaseSaves { get; private set; }
        public string Mode { get; set; } = "normal";
        public InvalidOperationException LockedFailure { get; } = new("Synthetic secure storage locked.");
        public TaskCompletionSource ReadEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ObservedSecrets(string secret) => values[DatabaseKey] = secret;
        public async Task<string?> ReadAsync(string name, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (name == DatabaseKey)
            {
                Interlocked.Increment(ref reads);
                if (Mode == "missing") return null;
                if (Mode == "locked") throw LockedFailure;
                if (Mode == "wrong") return "Different synthetic secret";
                if (Mode == "cancel")
                {
                    ReadEntered.TrySetResult();
                    await Release.Task.WaitAsync(token);
                }
            }
            return values.TryGetValue(name, out var result) ? result : null;
        }
        public Task<string> GetOrCreateAsync(string name, string candidate, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (name == DatabaseKey) DatabaseCreations++;
            return Task.FromResult(values.GetOrAdd(name, candidate));
        }
        public Task SaveAsync(string name, string secret, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (name == DatabaseKey) DatabaseSaves++;
            values[name] = secret;
            return Task.CompletedTask;
        }
        public Task DeleteAsync(string name, CancellationToken token)
        {
            token.ThrowIfCancellationRequested(); values.TryRemove(name, out _); return Task.CompletedTask;
        }
    }
}
