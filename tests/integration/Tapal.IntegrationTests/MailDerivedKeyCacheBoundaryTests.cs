using Microsoft.Data.Sqlite;
using Tapal.Data.Store;

namespace Tapal.IntegrationTests;

public sealed partial class MailDerivedKeyCacheTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Encoding_edge_cases_preserve_native_passphrase_behavior(bool embeddedNull)
    {
        var secret = embeddedNull ? "Synthetic prefix\0suffix" : "Synthetic lone surrogate \ud800 suffix";
        using var fixture = new Fixture(secret);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var token = deadline.Token;
        // Native PRAGMA execution is the baseline; do not guess whether the
        // installed wrapper rejects or substitutes malformed UTF16/NUL input.
        var baseline = await CaptureOutcomeAsync(() => fixture.SeedAsync(fixture.Database, "encoding", token));
        var store = fixture.Create();
        if (baseline.Succeeded)
        {
            Assert.Equal(Account("encoding"), Assert.Single(await store.ListAccountsAsync(token)));
            var reads = fixture.Secrets.Reads;
            Assert.Single(await store.ListAccountsAsync(token));
            Assert.Equal(reads + 1, fixture.Secrets.Reads);
            await store.UpsertAccountAsync(Account("encoding-write"), token);
            Assert.Equal(new[] { "encoding", "encoding-write" }, await fixture.ReadNativeIdsAsync(token));
        }
        else
        {
            // A key-parser failure leaves a missing/empty native fixture. Compare
            // public initialization with that native failure and retain its bytes.
            var before = fixture.Payloads();
            var actual = await CaptureOutcomeAsync(() => store.InitializeAsync(token));
            Assert.Equal(baseline, actual); // Only safe type/code metadata is recorded.
            fixture.AssertPayloads(before);
        }
        Assert.Equal(0, fixture.Secrets.DatabaseCreations);
        Assert.Equal(0, fixture.Secrets.DatabaseSaves);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Missing_or_empty_mailbox_uses_native_creation_then_reopens_with_original_passphrase(bool precreateEmpty)
    {
        using var fixture = new Fixture(Secret(0));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var token = deadline.Token;
        if (precreateEmpty) await File.WriteAllBytesAsync(fixture.Database, [], token);
        var store = fixture.Create();
        await store.InitializeAsync(token);
        Assert.Empty(await store.ListAccountsAsync(token));
        var salt = Header(fixture.Database);
        await store.UpsertAccountAsync(Account("created"), token);
        Assert.Equal(Account("created"), Assert.Single(await store.ListAccountsAsync(token)));
        Assert.Equal(new[] { "created" }, await fixture.ReadNativeIdsAsync(token));
        Assert.True(salt.SequenceEqual(Header(fixture.Database)), "Created mailbox salt changed unexpectedly.");
        // This fixture already has a synthetic secret; creation must adopt it.
        Assert.Equal(0, fixture.Secrets.DatabaseCreations);
        Assert.Equal(0, fixture.Secrets.DatabaseSaves);
    }

    [Theory]
    [InlineData(15)]
    [InlineData(4095)]
    [InlineData(4097)]
    public async Task Short_or_misaligned_existing_mailbox_matches_native_failure_without_rewriting_bytes(int length)
    {
        using var fixture = new Fixture(Secret(0));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var token = deadline.Token;
        // Structurally invalid synthetic data, never derived from a user mailbox.
        var malformed = Enumerable.Repeat((byte)0x5A, length).ToArray();
        await File.WriteAllBytesAsync(fixture.Database, malformed, token);
        var before = fixture.Payloads();
        Tapal.Data.Store.Sqlite.SqliteRuntime.Initialize();
        var baseline = await CaptureOutcomeAsync(() => fixture.ReadNativeIdsAsync(token));
        Assert.Equal(new NativeOutcome(false, nameof(SqliteException), 26), baseline);
        fixture.AssertPayloads(before);
        var actual = await Assert.ThrowsAsync<LocalStoreFailureException>(() => fixture.Create().InitializeAsync(token));
        Assert.Equal(LocalStoreFailureKind.Unavailable, actual.Kind);
        var listActual = await Assert.ThrowsAsync<LocalStoreFailureException>(() => fixture.Create().ListAccountsAsync(token));
        Assert.Equal(LocalStoreFailureKind.Unavailable, listActual.Kind);
        fixture.AssertPayloads(before);
        Assert.Equal(malformed, await File.ReadAllBytesAsync(fixture.Database, token));
        Assert.Equal(0, fixture.Secrets.DatabaseCreations);
        Assert.Equal(0, fixture.Secrets.DatabaseSaves);
    }

    [Fact]
    public async Task Canceled_waiter_never_reads_secret_or_releases_owner_and_retry_closes_its_handle()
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
        Task? pending = null;
        try
        {
            await using (await LocalDatabaseLease.AcquireAsync(fixture.Database, token))
            {
                pending = store.ListAccountsAsync(canceled.Token);
                Assert.False(pending.IsCompleted);
                Assert.Equal(reads, fixture.Secrets.Reads);
                canceled.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
                Assert.Equal(reads, fixture.Secrets.Reads);
                fixture.AssertPayloads(before);
                Assert.Throws<IOException>(() =>
                {
                    using var forbidden = new FileStream(fixture.Database + ".lifecycle.lock",
                        FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                });
            }
            Assert.Equal(Account("retained"), Assert.Single(await store.ListAccountsAsync(token)));
            Assert.Equal(reads + 1, fixture.Secrets.Reads);
            await using (await LocalDatabaseLease.AcquireAsync(fixture.Database, token))
            {
                // Windows also checks native handle closure here. POSIX allows
                // rename of open files, so there this proves move/reopen behavior
                // only; fresh-handle counting has separate adoption-probe evidence.
                var moved = fixture.Database + ".moved";
                File.Move(fixture.Database, moved);
                File.Move(moved, fixture.Database);
            }
            Assert.Equal(new[] { "retained" }, await fixture.ReadNativeIdsAsync(token));
        }
        finally
        {
            canceled.Cancel();
            if (pending is not null)
            {
                try { await pending.WaitAsync(TimeSpan.FromSeconds(10)); }
                catch (Exception) when (pending.IsCompleted) { }
                catch { fixture.Retain = true; throw; }
            }
        }
    }

    private sealed record NativeOutcome(bool Succeeded, string? FailureType, int? SqliteCode);

    private static async Task<NativeOutcome> CaptureOutcomeAsync(Func<Task> operation)
    {
        try { await operation(); return new(true, null, null); }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // Public initialization translates some native exceptions; compare
            // their underlying parser/cipher code, never exception text or SQL.
            if (exception is LocalStoreFailureException translated) exception = translated.InnerException!;
            return exception is SqliteException sqlite
                ? new(false, nameof(SqliteException), sqlite.SqliteErrorCode)
                : new(false, exception.GetType().FullName, null);
        }
    }
}
