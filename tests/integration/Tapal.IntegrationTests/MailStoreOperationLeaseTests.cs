using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Tapal.App.Services;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Data.Store.Sqlite;
using Tapal.Platform;
using Tapal.Providers.Gmail;

using Tapal.Tests.Shared;

namespace Tapal.IntegrationTests;

[Collection("TapalIntegrationHeavySequential")]
public sealed class MailStoreOperationLeaseTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    [Theory]
    [InlineData(false, "accounts")]
    [InlineData(true, "accounts")]
    [InlineData(true, "summary")]
    [InlineData(true, "queue")]
    [InlineData(true, "provider-location")]
    [InlineData(true, "provider-recovery")]
    public async Task Held_lease_excludes_public_operation_before_secret_access_and_cancellation_preserves_payloads(
        bool initialized, string operation)
    {
        using var fixture = new Fixture();
        using var deadline = new CancellationTokenSource(Limit);
        var platform = new LocalDevelopmentPlatformServices(fixture.Root);
        if (operation == "queue")
        {
            await IntegrationAccountAdmissionHelper.ProvisionGmailAccountAsync(
                platform,
                fixture.Create(),
                new GmailAccountSettings("baseline", "Synthetic account baseline", "baseline@example.invalid", "synthetic.gmail.baseline"),
                cancellationToken: deadline.Token);
        }
        else
        {
            await fixture.Create().UpsertAccountAsync(Account("baseline"), deadline.Token);
        }

        var observed = new ObservedSecrets(fixture.Secrets);
        var store = fixture.Create(observed);
        var queueConfigStore = operation == "queue" ? new AccountConfigurationStore(platform, store) : null;
        if (initialized) await store.InitializeAsync(deadline.Token);
        IQueueCreationIdentityAdmission? queueAdmission = null;
        if (operation == "queue")
        {
            var selection = await queueConfigStore!.CaptureCurrentSelectionAsync("baseline", deadline.Token);
            queueAdmission = await queueConfigStore.AcquireSameSelectedAdmissionAsync(selection, deadline.Token);
        }
        var before = fixture.Payloads();
        observed.Block = true;
        Task? pending = null;
        using var canceled = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        try
        {
            await using (var owner = await LocalDatabaseLease.AcquireAsync(fixture.Database, deadline.Token))
            {
                // Public methods execute synchronously until their first incomplete await.
                // With the old implementation, these valid calls reach the fake secret
                // boundary immediately; the owned implementation first waits for the lease.
                pending = operation switch
                {
                    "accounts" => store.ListAccountsAsync(canceled.Token),
                    "summary" => store.GetAccountLocalDataSummaryAsync("baseline", canceled.Token),
                    "queue" => store.QueueOperationAsync(
                        Operation("queued", "baseline") with { CreationIdentity = queueAdmission!.Identity },
                        queueAdmission!,
                        canceled.Token),
                    "provider-location" => store.FindProviderMessageLocalIdAsync("baseline", new("INBOX", "1", 1), canceled.Token),
                    "provider-recovery" => store.ListProviderIdentityRecoveryCasesAsync(null, 10, canceled.Token),
                    _ => throw new InvalidOperationException(operation)
                };
                Assert.False(observed.ReadEntered.Task.IsCompleted);
                Assert.False(pending.IsCompleted);
                fixture.AssertPayloads(before);
                canceled.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
                Assert.False(observed.ReadEntered.Task.IsCompleted);
                fixture.AssertPayloads(before);
            }

            if (queueAdmission is not null)
            {
                await queueAdmission.DisposeAsync();
                queueAdmission = null;
            }

            observed.Block = false;
            observed.Release.TrySetResult();
            Assert.Contains(await store.ListAccountsAsync(deadline.Token), item => item.Id == "baseline");
            Assert.Empty(await store.ListQueuedOperationsAsync(10, deadline.Token));
        }
        finally
        {
            canceled.Cancel();
            observed.Release.TrySetResult();
            await ObserveAsync(fixture, pending);
            if (queueAdmission is not null)
            {
                await queueAdmission.DisposeAsync();
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Raw_mime_stream_is_owned_before_connection_open_and_failure_releases_for_retry(bool failOwner)
    {
        using var fixture = new Fixture();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var store = fixture.Create();
        await SeedMessageAsync(store, deadline.Token);
        var observed = new ObservedSecrets(fixture.Secrets);
        var contender = fixture.Create(observed);
        await contender.InitializeAsync(deadline.Token);
        observed.Block = true;
        await using var stream = new HeldStream("Synthetic raw MIME payload", failOwner);
        var write = store.SaveRawMimeAsync("message", stream, deadline.Token);
        Task? competing = null;
        using var canceled = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        try
        {
            await stream.Entered.Task.WaitAsync(Limit, deadline.Token);
            // Stream barrier is inside blob publication, before the SQL connection.
            // Verify real exclusive lease ownership independently of task scheduling.
            Assert.True(File.Exists(fixture.Database + ".lifecycle.lock"));
            Assert.Throws<IOException>(() =>
            {
                using var forbidden = new FileStream(fixture.Database + ".lifecycle.lock", FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            });
            competing = contender.ListAccountsAsync(canceled.Token);
            Assert.False(observed.ReadEntered.Task.IsCompleted);
            Assert.False(competing.IsCompleted);
            canceled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => competing);
            stream.Release.TrySetResult();
            if (failOwner)
            {
                await Assert.ThrowsAnyAsync<IOException>(() => write);
                using var retry = new MemoryStream(Encoding.UTF8.GetBytes("Synthetic retry payload"));
                await store.SaveRawMimeAsync("message", retry, deadline.Token);
            }
            else await write;
            observed.Block = false;
            observed.Release.TrySetResult();
            Assert.Equal(failOwner ? "Synthetic retry payload" : "Synthetic raw MIME payload",
                await fixture.Create().ReadRawMimeAsync("message", deadline.Token));
            Assert.Contains(await contender.ListAccountsAsync(deadline.Token), item => item.Id == "account");
        }
        finally
        {
            deadline.Cancel();
            stream.Release.TrySetResult();
            observed.Release.TrySetResult();
            await ObserveAsync(fixture, write, competing);
        }
    }

    [Fact]
    public async Task Nested_summary_and_queue_alias_complete_without_reacquiring_the_lease()
    {
        using var fixture = new Fixture();
        using var deadline = new CancellationTokenSource(Limit);
        var store = fixture.Create();
        var platform = new LocalDevelopmentPlatformServices(fixture.Root);
        var (configStore, _) = await IntegrationAccountAdmissionHelper.ProvisionGmailAccountAsync(
            platform,
            store,
            new GmailAccountSettings("account", "Synthetic account account", "account@example.invalid", "synthetic.gmail.account"),
            cancellationToken: deadline.Token);
        await SeedFolderAndMessageAsync(store, deadline.Token);
        var selection = await configStore.CaptureCurrentSelectionAsync("account", deadline.Token);
        QueuedMailOperation expected;
        await using (var admission = await configStore.AcquireSameSelectedAdmissionAsync(selection, deadline.Token))
        {
            expected = Operation("queued", "account") with { CreationIdentity = admission.Identity };
            Assert.Equal(expected, await store.QueueOperationAsync(expected, admission, deadline.Token).WaitAsync(Limit, deadline.Token));
        }
        Assert.Single(await store.ListQueuedOperationsAsync(10, deadline.Token));
        var policy = (await store.ReadAccountSpecialFolderPolicyAsync("account", deadline.Token))!;
        var removalOperationId = Guid.NewGuid();
        await store.BeginAccountRemovalSqlIntentAsync(
            new AccountRemovalSqlIntentStart("account", removalOperationId, policy.LocalGeneration, AccountRemovalSqlMode.DeleteLocalData),
            deadline.Token);
        await store.AdvanceAccountRemovalSqlIntentAsync("account", removalOperationId, policy.LocalGeneration, deadline.Token);
        await store.DeleteAccountPersonalInformationForIntentAsync("account", removalOperationId, policy.LocalGeneration, deadline.Token);
        var result = await store.DeleteAccountLocalDataForIntentAsync("account", removalOperationId, policy.LocalGeneration, deadline.Token).WaitAsync(Limit, deadline.Token);
        Assert.True(result.AccountExisted);
        Assert.Equal(1, result.DeletedMessageCount);
        Assert.Empty(await fixture.Create().ListAccountsAsync(deadline.Token));
    }

    [Fact]
    public async Task Independent_encrypted_wrappers_commit_under_one_database_and_reopen_all_accounts()
    {
        using var fixture = new Fixture();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var arrived = 0;
        var tasks = Enumerable.Range(0, 4).Select(index => Task.Run(async () =>
        {
            var store = fixture.Create();
            if (Interlocked.Increment(ref arrived) == 4) ready.TrySetResult();
            await release.Task.WaitAsync(deadline.Token);
            await store.UpsertAccountAsync(Account($"parallel-{index}"), deadline.Token);
        })).ToArray();
        try
        {
            await ready.Task.WaitAsync(Limit, deadline.Token);
            release.TrySetResult();
            await Task.WhenAll(tasks).WaitAsync(Limit, deadline.Token);
            var reopened = await fixture.Create().ListAccountsAsync(deadline.Token);
            Assert.Equal(4, reopened.Count);
            for (var index = 0; index < 4; index++) Assert.Contains(reopened, item => item.Id == $"parallel-{index}");
            var migrations = await fixture.Create().GetAppliedMigrationsAsync(deadline.Token);
            Assert.Equal(SqliteSchema.Migrations.Count, migrations.Count);
            Assert.Equal(migrations.Count, migrations.Distinct(StringComparer.Ordinal).Count());
            Assert.NotEqual("SQLite format 3\0", Encoding.ASCII.GetString((await File.ReadAllBytesAsync(fixture.Database, deadline.Token)).AsSpan(0, 16)));
        }
        finally
        {
            deadline.Cancel();
            release.TrySetResult();
            await ObserveAsync(fixture, Task.WhenAll(tasks));
        }
    }

    [Fact]
    public async Task Recovery_retains_operation_ownership_while_replacement_initialization_is_waiting()
    {
        using var fixture = new Fixture();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await fixture.Create().InitializeAsync(deadline.Token);
        SqliteConnection.ClearAllPools();
        await File.WriteAllTextAsync(fixture.Database + "-wal", "Synthetic corrupt WAL header", deadline.Token);
        var recoverySecrets = new ObservedSecrets(fixture.Secrets);
        var recovering = fixture.Create(recoverySecrets);
        await Assert.ThrowsAsync<LocalStoreFailureException>(() => recovering.InitializeAsync(deadline.Token));
        recoverySecrets.ResetAndBlock();
        var recovery = recovering.PreserveAndRebuildAsync(deadline.Token);
        var contenderSecrets = new ObservedSecrets(fixture.Secrets) { Block = true };
        Task? contender = null;
        using var canceled = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        try
        {
            await recoverySecrets.ReadEntered.Task.WaitAsync(Limit, deadline.Token);
            Assert.True(File.Exists(fixture.Database + ".lifecycle.lock"));
            Assert.Throws<IOException>(() =>
            {
                using var forbidden = new FileStream(fixture.Database + ".lifecycle.lock", FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            });
            contender = fixture.Create(contenderSecrets).ListAccountsAsync(canceled.Token);
            Assert.False(contenderSecrets.ReadEntered.Task.IsCompleted);
            canceled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => contender);
            recoverySecrets.Block = false;
            recoverySecrets.Release.TrySetResult();
            var result = await recovery.WaitAsync(Limit, deadline.Token);
            Assert.True(File.Exists(Path.Combine(fixture.Root, "recovery", result.RecoveryId, "database", Path.GetFileName(fixture.Database))));
            Assert.True((await fixture.Create().CheckHealthAsync(deadline.Token)).DatabaseAvailable);
        }
        finally
        {
            deadline.Cancel();
            recoverySecrets.Release.TrySetResult();
            contenderSecrets.Release.TrySetResult();
            await ObserveAsync(fixture, recovery, contender);
        }
    }

    [Fact]
    public async Task Relative_paths_keep_original_location_after_child_changes_working_directory()
    {
        using var fixture = new Fixture();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        Process? child = null;
        Task<string>? stdout = null;
        Task<string>? stderr = null;
        try
        {
            child = Process.Start(RelativePathHost(fixture.Root));
            Assert.NotNull(child);
            stdout = child.StandardOutput.ReadToEndAsync();
            stderr = child.StandardError.ReadToEndAsync();
            await child.WaitForExitAsync(deadline.Token);
            var output = await stdout.WaitAsync(deadline.Token);
            var error = await stderr.WaitAsync(deadline.Token);
            Assert.True(child.ExitCode == 0, error + Environment.NewLine + output);
            var resultLine = Assert.Single(output.Split('\n', StringSplitOptions.RemoveEmptyEntries),
                line => line.StartsWith("MAIL_RELATIVE_PATH_RESULT ", StringComparison.Ordinal));
            using var result = JsonDocument.Parse(resultLine["MAIL_RELATIVE_PATH_RESULT ".Length..]);
            Assert.True(result.RootElement.GetProperty("LaterDirectoryEmpty").GetBoolean());
            Assert.True(result.RootElement.GetProperty("FreshReopenMatched").GetBoolean());
            var database = Path.Combine(fixture.Root, "initial-cwd", "mail", "mail.db");
            var blobs = Path.Combine(fixture.Root, "initial-cwd", "mail", "blobs");
            Assert.Equal(database, result.RootElement.GetProperty("DatabasePath").GetString());
            Assert.True(File.Exists(database));
            Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(fixture.Root, "later-cwd")));
            // Independently reopen from the parent with absolute paths; its own
            // working directory was never changed by this test.
            var reopened = new SqliteLocalMailStore(new TapalStoreOptions(database, blobs, false, true));
            var account = Assert.Single(await reopened.ListAccountsAsync(deadline.Token));
            Assert.Equal("relative-account", account.Id);
            Assert.Equal("Synthetic relative-path account", account.DisplayName);
            Assert.Equal("relative@example.invalid", account.PrimaryAddress);
            Assert.Equal("Subject: Synthetic relative-path message\r\n\r\nSynthetic relative-path MIME.",
                await reopened.ReadRawMimeAsync("relative-message", deadline.Token));
        }
        finally
        {
            try
            {
                await StopChildAsync(child);
            }
            catch
            {
                fixture.RetainForUnfinishedWork = true;
                throw;
            }
            finally
            {
                child?.Dispose();
                await ObserveAsync(fixture, stdout, stderr);
            }
        }
    }

    private static ProcessStartInfo RelativePathHost(string root)
    {
        var assembly = TestHostArtifacts.Require(TestHostArtifact.ReplayCrashHost);
        var info = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var argument in new[] { assembly, "--mail-relative-path-fixture", root }) info.ArgumentList.Add(argument);
        return info;
    }

    private static async Task StopChildAsync(Process? child)
    {
        if (child is null || child.HasExited) return;
        try { child.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) when (child.HasExited) { }
        await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(25));
    }

    private static MailAccount Account(string id) => new(id, "Synthetic account " + id, id + "@example.invalid", MailProviderKind.ImapSmtp, true);

    private static QueuedMailOperation Operation(string id, string accountId) => new(
        id, MessageOperationKind.Archive, accountId, "message", DateTimeOffset.UtcNow, "{}", 0);

    private static async Task SeedMessageAsync(SqliteLocalMailStore store, CancellationToken token)
    {
        await store.UpsertAccountAsync(Account("account"), token);
        await SeedFolderAndMessageAsync(store, token);
    }

    private static async Task SeedFolderAndMessageAsync(SqliteLocalMailStore store, CancellationToken token)
    {
        await store.UpsertFoldersAsync([new MailFolder("inbox", "account", "Inbox", WellKnownFolder.Inbox, "INBOX", 0, 0)], token);
        var summary = new MailMessageSummary("message", "account", "inbox", "sender@example.invalid", ["recipient@example.invalid"], [],
            "Synthetic message", "Synthetic preview", DateTimeOffset.UtcNow, false, false, false, null);
        await store.UpsertMessageAsync(new MailMessage(summary, "Synthetic body", null, [], [], false), "", token);
    }

    private static async Task ObserveAsync(Fixture fixture, params Task?[] tasks)
    {
        var completion = Task.WhenAll(tasks.OfType<Task>());
        try { await completion.WaitAsync(Limit); }
        catch (TimeoutException exception) when (!completion.IsCompleted)
        {
            // Never erase files while unfinished code may still be using them.
            fixture.RetainForUnfinishedWork = true;
            _ = completion.ContinueWith(completed => { _ = completed.Exception; },
                CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            throw new TimeoutException($"Mail lease test cleanup did not finish; synthetic evidence retained at {fixture.Root}.", exception);
        }
        catch (Exception)
        {
            // All tasks have completed and their failure is observed. The main
            // assertion owns the test result; cancellation is expected in cleanup.
        }
    }

    private sealed class Fixture : IDisposable
    {
        public string Root { get; } = Directory.CreateTempSubdirectory("tapal-mail-operation-lease-").FullName;
        public string Database => Path.Combine(Root, "mail.db");
        public bool RetainForUnfinishedWork { get; set; }
        public FileDevelopmentSecretStore Secrets { get; }
        public Fixture() => Secrets = new FileDevelopmentSecretStore(Path.Combine(Root, "synthetic-secrets"));
        public SqliteLocalMailStore Create(ISecretStore? secrets = null) => new(
            new TapalStoreOptions(Database, Path.Combine(Root, "blobs"), true, true, "synthetic.mail.key"), secrets ?? Secrets);
        public Dictionary<string, byte[]> Payloads() => Directory.GetFiles(Root, "mail.db*")
            .Where(path => !path.EndsWith(".lifecycle.lock", StringComparison.Ordinal))
            .ToDictionary(path => Path.GetFileName(path)!, File.ReadAllBytes);
        public void AssertPayloads(Dictionary<string, byte[]> before)
        {
            var after = Payloads();
            Assert.Equal(before.Keys.Order(), after.Keys.Order());
            foreach (var item in before) Assert.Equal(item.Value, after[item.Key]);
        }
        public void Dispose()
        {
            if (RetainForUnfinishedWork) return;
            SqliteConnection.ClearAllPools();
            Directory.Delete(Root, recursive: true);
        }
    }

    private sealed class ObservedSecrets(ISecretStore inner) : ISecretStore
    {
        public bool Block { get; set; }
        public TaskCompletionSource ReadEntered { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void ResetAndBlock()
        {
            ReadEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Block = true;
        }
        public async Task<string?> ReadAsync(string name, CancellationToken token)
        {
            if (Block)
            {
                ReadEntered.TrySetResult();
                await Release.Task.WaitAsync(token);
            }
            return await inner.ReadAsync(name, token);
        }
        public Task<string> GetOrCreateAsync(string name, string candidate, CancellationToken token) => inner.GetOrCreateAsync(name, candidate, token);
        public Task SaveAsync(string name, string value, CancellationToken token) => inner.SaveAsync(name, value, token);
        public Task DeleteAsync(string name, CancellationToken token) => inner.DeleteAsync(name, token);
    }

    private sealed class HeldStream(string content, bool fail) : MemoryStream(Encoding.UTF8.GetBytes(content))
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async Task CopyToAsync(Stream destination, int bufferSize, CancellationToken cancellationToken)
        {
            Entered.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
            if (fail) throw new IOException("Synthetic input read failure");
            await base.CopyToAsync(destination, bufferSize, cancellationToken);
        }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Entered.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
            if (fail) throw new IOException("Synthetic input read failure");
            return await base.ReadAsync(buffer, cancellationToken);
        }
    }
}
