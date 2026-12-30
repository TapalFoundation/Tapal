using System.Collections.Concurrent;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Data.Store.Sqlite;
using Tapal.Platform;

namespace Tapal.UnitTests;

public sealed class MailEncryptionKeyPreservationTests
{
    private const string KeyName = "tapal.local-store.key";
    private const string Body = "Committed mail must survive an unavailable key.";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Secret_lookup_io_failure_on_an_initialized_store_keeps_safe_storage_error_handling(bool accessDenied)
    {
        using var fixture = new Fixture();
        var store = fixture.CreateStore();
        await CommitAsync(store);
        var files = fixture.DatabaseFiles();
        fixture.Secrets.ReadFailure = accessDenied
            ? new UnauthorizedAccessException(fixture.DatabasePath)
            : new IOException(fixture.DatabasePath);

        var exception = await Assert.ThrowsAsync<LocalStoreFailureException>(() =>
            store.ReadMessageAsync("message", CancellationToken.None));

        Assert.Equal(accessDenied ? LocalStoreFailureKind.ReadOnly : LocalStoreFailureKind.Unavailable, exception.Kind);
        Assert.DoesNotContain(fixture.DatabasePath, exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(fixture.DatabasePath, exception.UserAction, StringComparison.Ordinal);
        fixture.AssertFilesUnchanged(files);
        fixture.Secrets.ReadFailure = null;
        Assert.Equal(Body, (await store.ReadMessageAsync("message", CancellationToken.None))?.PlainTextBody);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Missing_key_preserves_existing_files_and_does_not_publish_a_replacement(bool reuseInitializedStore)
    {
        using var fixture = new Fixture();
        var store = fixture.CreateStore();
        await CommitAsync(store);
        var originalKey = fixture.Secrets.Values[KeyName];
        var files = fixture.DatabaseFiles();
        var saves = fixture.Secrets.DatabaseKeySaves;
        fixture.Secrets.Values.TryRemove(KeyName, out _);

        var reader = reuseInitializedStore ? store : fixture.CreateStore();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            reader.ReadMessageAsync("message", CancellationToken.None));

        Assert.Equal(saves, fixture.Secrets.DatabaseKeySaves);
        Assert.False(fixture.Secrets.Values.ContainsKey(KeyName));
        fixture.AssertFilesUnchanged(files);

        fixture.Secrets.Values[KeyName] = originalKey;
        SqliteConnection.ClearAllPools();
        var retained = await fixture.CreateStore().ReadMessageAsync("message", CancellationToken.None);
        Assert.Equal(Body, retained?.PlainTextBody);
    }

    [Fact]
    public async Task Stale_missing_key_result_after_a_commit_does_not_replace_key_or_relocate_database()
    {
        using var fixture = new Fixture();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        // Capture a genuinely missing lookup before another wrapper publishes
        // the key. Deliver that stale result after its commit, without requiring
        // a second writer to enter an operation already protected by a lease.
        var staleMissing = await fixture.Secrets.ReadAsync(KeyName, deadline.Token);
        Assert.Null(staleMissing);
        await CommitAsync(fixture.CreateStore());
        var files = fixture.DatabaseFiles();
        var originalKey = fixture.Secrets.Values[KeyName];
        var staleSecrets = new StaleFirstRead(fixture.Secrets, staleMissing);
        var contender = fixture.CreateStore(staleSecrets);

        await contender.InitializeAsync(deadline.Token);

        Assert.Equal(1, staleSecrets.StaleResultsServed);
        Assert.True(staleSecrets.DatabaseReads >= 2);
        Assert.Equal(1, fixture.Secrets.DatabaseKeySaves);
        Assert.Equal(originalKey, fixture.Secrets.Values[KeyName]);
        Assert.Equal(files.Keys.Order(), fixture.DatabaseFiles().Keys.Order());
        Assert.Equal(Body, (await contender.ReadMessageAsync("message", deadline.Token))?.PlainTextBody);
        Assert.Equal(Body, (await fixture.CreateStore().ReadMessageAsync("message", deadline.Token))?.PlainTextBody);
    }

    private static async Task CommitAsync(SqliteLocalMailStore store)
    {
        await store.UpsertAccountAsync(
            new MailAccount("account", "Synthetic account", "local@example.invalid", MailProviderKind.ImapSmtp, true),
            CancellationToken.None);
        await store.UpsertFoldersAsync(
            [new MailFolder("inbox", "account", "Inbox", WellKnownFolder.Inbox, "INBOX", 0, 0)],
            CancellationToken.None);
        var summary = new MailMessageSummary(
            "message", "account", "inbox", "sender@example.invalid", ["local@example.invalid"], [],
            "Retained message", "Preview", DateTimeOffset.UtcNow, false, false, false, null);
        await store.UpsertMessageAsync(new MailMessage(summary, Body, null, [], [], false), "", CancellationToken.None);
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string root = Directory.CreateTempSubdirectory("tapal-key-preservation-").FullName;
        public string DatabasePath => Path.Combine(root, "mail.db");
        public Secrets Secrets { get; } = new();

        public SqliteLocalMailStore CreateStore(ISecretStore? secrets = null) => new(
            new TapalStoreOptions(DatabasePath, Path.Combine(root, "blobs"), true, true), secrets ?? Secrets);

        public Dictionary<string, byte[]> DatabaseFiles() => Directory.GetFiles(root, "mail.db*")
            .ToDictionary(path => Path.GetFileName(path), File.ReadAllBytes);

        public void AssertFilesUnchanged(Dictionary<string, byte[]> expected)
        {
            var actual = DatabaseFiles();
            Assert.Equal(expected.Keys.Order(), actual.Keys.Order());
            foreach (var (name, bytes) in expected)
            {
                Assert.Equal(bytes, actual[name]);
            }
        }

        public void Dispose()
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    private sealed class Secrets : ISecretStore
    {
        public ConcurrentDictionary<string, string> Values { get; } = new();
        public int DatabaseKeySaves;
        public Exception? ReadFailure { get; set; }

        public Secrets() => Values[KeyName + ".blobs.v1"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

        public Task<string?> ReadAsync(string name, CancellationToken cancellationToken) =>
            name == KeyName && ReadFailure is not null
                ? Task.FromException<string?>(ReadFailure)
                : Task.FromResult(Values.TryGetValue(name, out var value) ? value : null);

        public Task SaveAsync(string name, string secret, CancellationToken cancellationToken)
        {
            Values[name] = secret;
            if (name == KeyName)
            {
                Interlocked.Increment(ref DatabaseKeySaves);
            }

            return Task.CompletedTask;
        }

        public Task DeleteAsync(string name, CancellationToken cancellationToken)
        {
            Values.TryRemove(name, out _);
            return Task.CompletedTask;
        }
    }

    private sealed class StaleFirstRead(Secrets inner, string? capturedResult) : ISecretStore
    {
        public int DatabaseReads;
        public int StaleResultsServed;

        public Task<string?> ReadAsync(string name, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (name == KeyName && Interlocked.Increment(ref DatabaseReads) == 1)
            {
                Interlocked.Increment(ref StaleResultsServed);
                return Task.FromResult(capturedResult);
            }

            return inner.ReadAsync(name, cancellationToken);
        }

        public Task SaveAsync(string name, string secret, CancellationToken cancellationToken) =>
            inner.SaveAsync(name, secret, cancellationToken);

        public Task DeleteAsync(string name, CancellationToken cancellationToken) =>
            inner.DeleteAsync(name, cancellationToken);
    }
}
