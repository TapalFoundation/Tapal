using Tapal.App.Services;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Data.Store.Sqlite;
using Tapal.Platform;
using Tapal.Providers.ImapSmtp.Configuration;
using System.Runtime.InteropServices;

namespace Tapal.UiTests;

public sealed class BackgroundSyncRuntimeTests
{
    [Fact]
    public void Mac_platform_registers_native_workspace_lifecycle_notifications()
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
        {
            return;
        }

        using var platform = new DesktopPlatformServices("Tapal.LifecycleRegistrationTest");

        Assert.True(platform.UsesNativeSystemLifecycleNotifications);
    }

    [Fact]
    public async Task Connectivity_restore_retries_an_offline_account_without_waiting_for_backoff()
    {
        using var fixture = await RuntimeFixture.CreateAsync();
        fixture.Platform.SetNetworkAvailableForTesting(false);
        await fixture.SaveAccountAsync(new SyncHealth(
            SyncHealthState.Offline,
            LastSuccessfulSync: null,
            LastAttemptAt: DateTimeOffset.UtcNow,
            UserAction: "Check the network.",
            LastError: "Offline",
            NextRetryAt: DateTimeOffset.UtcNow.AddHours(1)));
        var coordinator = new FakeBackgroundSyncCoordinator();
        using var runtime = fixture.CreateRuntime(coordinator);

        runtime.Start();
        await Task.Delay(75);
        Assert.Equal(0, coordinator.SyncAccountCalls);

        fixture.Platform.SetNetworkAvailableForTesting(true);
        await coordinator.SecondOrFirstCall.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(1, coordinator.SyncAccountCalls);
        await runtime.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task System_sleep_cancels_provider_work_and_wake_starts_a_fresh_cycle()
    {
        using var fixture = await RuntimeFixture.CreateAsync();
        await fixture.SaveAccountAsync(new SyncHealth(
            SyncHealthState.Ready,
            LastSuccessfulSync: null,
            LastAttemptAt: null,
            UserAction: null,
            LastError: null));
        var coordinator = new FakeBackgroundSyncCoordinator
        {
            BlockFirstCall = true,
            BlockSecondCall = true
        };
        using var runtime = fixture.CreateRuntime(coordinator);

        runtime.Start();
        await coordinator.FirstCallEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        fixture.Platform.SignalSystemSuspendingForTesting();

        await coordinator.FirstCallCancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(100);
        Assert.Equal(1, coordinator.SyncAccountCalls);

        fixture.Platform.SignalSystemResumedForTesting(TimeSpan.FromMinutes(30));
        await coordinator.SecondCallEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(2, coordinator.SyncAccountCalls);
        await runtime.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Network_loss_cancels_provider_work_and_restore_starts_a_fresh_cycle()
    {
        using var fixture = await RuntimeFixture.CreateAsync();
        await fixture.SaveAccountAsync(new SyncHealth(
            SyncHealthState.Ready,
            LastSuccessfulSync: null,
            LastAttemptAt: null,
            UserAction: null,
            LastError: null));
        var coordinator = new FakeBackgroundSyncCoordinator
        {
            BlockFirstCall = true,
            BlockSecondCall = true
        };
        using var runtime = fixture.CreateRuntime(coordinator);

        runtime.Start();
        await coordinator.FirstCallEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        fixture.Platform.SetNetworkAvailableForTesting(false);

        await coordinator.FirstCallCancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(100);
        Assert.Equal(1, coordinator.SyncAccountCalls);

        fixture.Platform.SetNetworkAvailableForTesting(true);
        await coordinator.SecondCallEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(2, coordinator.SyncAccountCalls);
        await runtime.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task System_resume_does_not_bypass_a_provider_rate_limit_window()
    {
        using var fixture = await RuntimeFixture.CreateAsync();
        await fixture.SaveAccountAsync(new SyncHealth(
            SyncHealthState.RateLimited,
            LastSuccessfulSync: null,
            LastAttemptAt: DateTimeOffset.UtcNow,
            UserAction: "Wait for the provider.",
            LastError: "Rate limited",
            NextRetryAt: DateTimeOffset.UtcNow.AddHours(1)));
        var coordinator = new FakeBackgroundSyncCoordinator();
        using var runtime = fixture.CreateRuntime(coordinator);

        runtime.Start();
        fixture.Platform.SignalSystemResumedForTesting(TimeSpan.FromMinutes(30));
        await Task.Delay(150);

        Assert.Equal(0, coordinator.SyncAccountCalls);
        await runtime.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Missing_account_configuration_key_keeps_worker_idle_until_secure_storage_recovers()
    {
        using var fixture = await RuntimeFixture.CreateAsync();
        await fixture.SaveAccountAsync(new SyncHealth(
            SyncHealthState.Ready,
            LastSuccessfulSync: null,
            LastAttemptAt: null,
            UserAction: null,
            LastError: null));
        const string keyName = "tapal.account-configuration.key.v1";
        var key = await fixture.Platform.SecretStore.ReadAsync(keyName, CancellationToken.None);
        Assert.False(string.IsNullOrWhiteSpace(key));
        await fixture.Platform.SecretStore.DeleteAsync(keyName, CancellationToken.None);
        var coordinator = new FakeBackgroundSyncCoordinator();
        using var runtime = fixture.CreateRuntime(coordinator);

        runtime.Start();
        await Task.Delay(150);

        Assert.Equal(0, coordinator.SyncAccountCalls);
        await fixture.Platform.SecretStore.SaveAsync(keyName, key, CancellationToken.None);
        await coordinator.SecondOrFirstCall.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(1, coordinator.SyncAccountCalls);
        await runtime.StopAsync(CancellationToken.None);
    }

    private sealed class RuntimeFixture : IDisposable
    {
        private RuntimeFixture(
            string root,
            LocalDevelopmentPlatformServices platform,
            SqliteLocalMailStore store,
            AccountConfigurationStore configuration)
        {
            Root = root;
            Platform = platform;
            Store = store;
            Configuration = configuration;
        }

        public string Root { get; }

        public LocalDevelopmentPlatformServices Platform { get; }

        public SqliteLocalMailStore Store { get; }

        public AccountConfigurationStore Configuration { get; }

        public static async Task<RuntimeFixture> CreateAsync()
        {
            var root = Directory.CreateTempSubdirectory("tapal-background-runtime-tests-").FullName;
            var platform = new LocalDevelopmentPlatformServices(root);
            var store = new SqliteLocalMailStore(
                new TapalStoreOptions(
                    Path.Combine(platform.Paths.DataDirectory, "tapal.db"),
                    Path.Combine(platform.Paths.DataDirectory, "blobs"),
                    EncryptAtRest: false,
                    EnableFullTextSearch: true),
                platform.SecretStore);
            await store.InitializeAsync(CancellationToken.None);
            return new RuntimeFixture(root, platform, store, new AccountConfigurationStore(platform, store));
        }

        public async Task SaveAccountAsync(SyncHealth health)
        {
            const string accountId = "acct-runtime";
            await using var owner = await Configuration.AcquireAccountSyncLeaseAsync(accountId, CancellationToken.None);
            await Configuration.SaveAsync(
                new StoredImapSmtpAccount(
                    AccountId: accountId,
                    DisplayName: "Runtime Mail",
                    EmailAddress: "runtime@example.com",
                    ProviderProfileId: "generic-imap",
                    ImapHost: "imap.example.com",
                    ImapPort: 993,
                    ImapSecurity: MailTransportSecurity.SslTls,
                    SmtpHost: "smtp.example.com",
                    SmtpPort: 465,
                    SmtpSecurity: MailTransportSecurity.SslTls,
                    AuthenticationKind: MailAuthenticationKind.BasicPassword,
                    CredentialUserName: "runtime@example.com",
                    SecretName: "mail.account.runtime",
                    MaxMessagesPerFolder: 25,
                    DownloadBodies: false,
                    SyncPolicy: ProductionDefaults.DefaultSyncPolicy,
                    Health: health),
                CancellationToken.None,
                owner);
        }

        public BackgroundSyncRuntime CreateRuntime(IBackgroundSyncCoordinator coordinator)
        {
            var runtime = new BackgroundSyncRuntime(
                Configuration,
                coordinator,
                Platform,
                new BackgroundSyncRuntimeOptions(
                    MinimumPollInterval: TimeSpan.FromMilliseconds(20),
                    MaximumIdleInterval: TimeSpan.FromMilliseconds(50)));
            runtime.BindCycleConsumer(this, _ => Task.CompletedTask);
            return runtime;
        }

        public void Dispose()
        {
            try
            {
                Directory.Delete(Root, recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    private sealed class FakeBackgroundSyncCoordinator : IBackgroundSyncCoordinator
    {
        private int syncAccountCalls;

        public bool BlockFirstCall { get; init; }

        public bool BlockSecondCall { get; init; }

        public int SyncAccountCalls => Volatile.Read(ref syncAccountCalls);

        public TaskCompletionSource FirstCallEntered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource FirstCallCancelled { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource SecondCallEntered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource SecondOrFirstCall { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IReadOnlyDictionary<string, SyncHealth> AccountHealth { get; } =
            new Dictionary<string, SyncHealth>();

        public async Task<SyncHealth> SyncAccountAsync(
            string accountId,
            CancellationToken cancellationToken)
        {
            var call = Interlocked.Increment(ref syncAccountCalls);
            if (call == 1 && BlockFirstCall)
            {
                FirstCallEntered.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    FirstCallCancelled.TrySetResult();
                    throw;
                }
            }

            if (call == 2 && BlockSecondCall)
            {
                SecondCallEntered.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }

            SecondOrFirstCall.TrySetResult();
            return new SyncHealth(
                SyncHealthState.Connected,
                DateTimeOffset.UtcNow,
                DateTimeOffset.UtcNow,
                UserAction: null,
                LastError: null);
        }

        public Task<IReadOnlyDictionary<string, SyncHealth>> SyncAllAsync(
            CancellationToken cancellationToken) =>
            Task.FromResult(AccountHealth);

        public Task QuiesceAccountAsync(string accountId, CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }
}
