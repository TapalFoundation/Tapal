using System.ComponentModel;
using Microsoft.Extensions.DependencyInjection;
using Tapal.App.Composition;
using Tapal.App.Services;
using Tapal.App.ViewModels;
using Tapal.Data.Store;
using Tapal.Mcp;
using Tapal.Platform;

namespace Tapal.UiTests;

public sealed class HelperAccessViewModelTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(60);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Startup_observes_saved_allow_or_missing_default_pause_without_real_listener(bool savedAllow)
    {
        await using var fixture = await Fixture.CreateAsync(savedAllow: savedAllow);
        Assert.Equal(savedAllow ? 1 : 0, fixture.Listener.Starts);
        Assert.Equal(savedAllow, fixture.Listener.IsRunning);
        Assert.Equal(savedAllow ? "Started" : "Ready", fixture.ViewModel.McpStatus.State);
        Assert.Equal(savedAllow ? "Local helper service is available" : "Local helper service is paused",
            fixture.ViewModel.HelperServiceTitle);
        Assert.Equal(savedAllow ? HelperAccessPermission.Allowed : HelperAccessPermission.Paused,
            await fixture.Preferences.ReadAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Explicit_allow_and_pause_survive_fresh_view_models_and_coordinators()
    {
        var root = CreateCanonicalTempDirectory("tapal-helper-vm-reopen-").FullName;
        try
        {
            await using (var first = await Fixture.CreateAsync(root: root))
            {
                Assert.Equal(0, first.Listener.Starts);
                await first.ViewModel.StartMcpLoopbackCommand.ExecuteAsync(null).WaitAsync(Limit);
                Assert.True(first.Listener.IsRunning);
                Assert.Equal(HelperAccessPermission.Allowed, await first.Preferences.ReadAsync(CancellationToken.None));
            }
            await using (var restoredAllowed = await Fixture.CreateAsync(root: root))
            {
                Assert.Equal(1, restoredAllowed.Listener.Starts);
                Assert.Equal("Local helper service is available", restoredAllowed.ViewModel.HelperServiceTitle);
                await restoredAllowed.ViewModel.StopMcpLoopbackCommand.ExecuteAsync(null).WaitAsync(Limit);
                Assert.False(restoredAllowed.Listener.IsRunning);
                Assert.Equal(HelperAccessPermission.Paused, await restoredAllowed.Preferences.ReadAsync(CancellationToken.None));
            }
            await using var restoredPaused = await Fixture.CreateAsync(root: root);
            Assert.Equal(0, restoredPaused.Listener.Starts);
            Assert.Equal("Local helper service is paused", restoredPaused.ViewModel.HelperServiceTitle);
            Assert.Contains("Pause is remembered across restarts", restoredPaused.ViewModel.HelperServiceDetail, StringComparison.Ordinal);
        }
        finally { DeleteProfile(root); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Failed_pause_save_reports_observed_allowed_or_unknown_without_claiming_durable_pause(bool unknown)
    {
        await using var fixture = await Fixture.CreateAsync(savedAllow: true,
            preferenceWrapper: preferences => new FailedSavePreferences(preferences, unknown));
        Assert.True(fixture.Listener.IsRunning);
        await fixture.ViewModel.StopMcpLoopbackCommand.ExecuteAsync(null).WaitAsync(Limit);

        // The fake models the writer's reconciled outcome; no real storage failure
        // is induced here. Separate preference tests cover actual failed publication.
        Assert.Equal(HelperAccessPermission.Allowed, await fixture.Preferences.ReadAsync(CancellationToken.None));
        Assert.Equal("Needs attention", fixture.ViewModel.McpStatus.State);
        Assert.DoesNotContain("New helper requests are blocked", fixture.ViewModel.HelperServiceDetail, StringComparison.Ordinal);
        Assert.Contains(unknown ? "saved result is unknown" : "current saved permission is shown",
            fixture.ViewModel.HelperServiceDetail, StringComparison.Ordinal);
        Assert.Equal(unknown ? "Helper access permission could not be confirmed" : "Local helper service is available",
            fixture.ViewModel.HelperServiceTitle);
        Assert.Equal(!unknown, fixture.Listener.IsRunning);
        if (unknown)
            Assert.Contains("Other running helpers may still have access", fixture.ViewModel.HelperServiceDetail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Synchronous_status_notification_pause_queues_behind_allow_and_final_status_stays_paused()
    {
        await using var fixture = await Fixture.CreateAsync();
        Task? pause = null;
        Task? allow = null;
        var queuedDuringNotification = false;
        var callbackCount = 0;
        PropertyChangedEventHandler handler = (_, args) =>
        {
            if (args.PropertyName != nameof(McpStatusViewModel.State) ||
                fixture.ViewModel.McpStatus.State != "Started" || pause is not null) return;
            callbackCount++;
            pause = fixture.ViewModel.StopMcpLoopbackCommand.ExecuteAsync(null);
            queuedDuringNotification = !pause.IsCompleted;
        };
        fixture.ViewModel.McpStatus.PropertyChanged += handler;
        try
        {
            allow = fixture.ViewModel.StartMcpLoopbackCommand.ExecuteAsync(null);
            await allow.WaitAsync(Limit);
            Assert.NotNull(pause);
            await pause!.WaitAsync(Limit);
            Assert.Equal(1, callbackCount);
            Assert.True(queuedDuringNotification);
            Assert.False(fixture.Listener.IsRunning);
            Assert.Equal(HelperAccessPermission.Paused, await fixture.Preferences.ReadAsync(CancellationToken.None));
            Assert.Equal("Ready", fixture.ViewModel.McpStatus.State);
            Assert.Equal("Local helper service is paused", fixture.ViewModel.HelperServiceTitle);
            Assert.Equal(fixture.ViewModel.HelperServiceTitle, fixture.ViewModel.StatusText);
            Assert.Contains("New helper requests are blocked", fixture.ViewModel.HelperServiceDetail, StringComparison.Ordinal);
        }
        finally
        {
            fixture.ViewModel.McpStatus.PropertyChanged -= handler;
            if (allow is not null) await allow.WaitAsync(Limit);
            if (pause is not null) await pause.WaitAsync(Limit);
        }
    }

    [Fact]
    public async Task Paused_view_model_describes_retained_passes_without_claiming_active_access()
    {
        await using var fixture = await Fixture.CreateAsync(registerSyntheticClient: true);
        Assert.Equal(0, fixture.Listener.Starts);
        Assert.Single(fixture.ViewModel.McpClients);
        Assert.Contains("access pass retained", fixture.ViewModel.McpTrustSummary, StringComparison.Ordinal);
        Assert.Contains("New requests are paused", fixture.ViewModel.McpTrustSummary, StringComparison.Ordinal);
        Assert.DoesNotContain("may request", fixture.ViewModel.McpTrustSummary, StringComparison.Ordinal);
        Assert.Contains("have access passes", fixture.ViewModel.HelperServiceDetail, StringComparison.Ordinal);
        Assert.Contains("Work already accepted may finish", fixture.ViewModel.HelperServiceDetail, StringComparison.Ordinal);
        Assert.Equal(HelperAccessPermission.Paused, await fixture.Preferences.ReadAsync(CancellationToken.None));
    }

    private sealed class FailedSavePreferences(IHelperAccessPreferences stored, bool unknown) : IHelperAccessPreferences
    {
        public Task<HelperAccessPermission> ReadAsync(CancellationToken cancellationToken) => stored.ReadAsync(cancellationToken);
        public Task<HelperAccessSaveResult> SaveAsync(bool allowHelpers, CancellationToken cancellationToken) =>
            Task.FromResult(new HelperAccessSaveResult(
                unknown ? HelperAccessPermission.Unavailable : HelperAccessPermission.Allowed, false));
    }

    private sealed class RecordingListener : IMcpLoopbackServer
    {
        public int Starts { get; private set; }
        public bool IsRunning { get; private set; }
        public Uri? Endpoint => IsRunning ? new Uri("http://127.0.0.1:17873/mcp/") : null;
        public Task<McpLoopbackServerStatus> StartAsync(string host, int port, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Starts++;
            IsRunning = true;
            return Task.FromResult(new McpLoopbackServerStatus(true, Endpoint, "Synthetic recording listener"));
        }
        public Task StopAsync(CancellationToken cancellationToken)
        {
            IsRunning = false;
            return Task.CompletedTask;
        }
        public Task JoinStoppedAsync(CancellationToken cancellationToken) =>
            IsRunning ? Task.FromException(new InvalidOperationException("Synthetic listener is still running."))
                : Task.CompletedTask;
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly string root;
        private readonly bool ownsRoot;
        private readonly ServiceProvider services;
        private readonly HelperAccessCoordinator coordinator;
        public MainWindowViewModel ViewModel { get; }
        public RecordingListener Listener { get; }
        public HelperAccessPreferenceService Preferences { get; }
        private Fixture(string root, bool ownsRoot, ServiceProvider services, HelperAccessCoordinator coordinator,
            MainWindowViewModel viewModel, RecordingListener listener, HelperAccessPreferenceService preferences)
        {
            this.root = root; this.ownsRoot = ownsRoot; this.services = services; this.coordinator = coordinator;
            ViewModel = viewModel; Listener = listener; Preferences = preferences;
        }
        public static async Task<Fixture> CreateAsync(string? root = null, bool savedAllow = false,
            bool registerSyntheticClient = false,
            Func<IHelperAccessPreferences, IHelperAccessPreferences>? preferenceWrapper = null)
        {
            var ownsRoot = root is null;
            root ??= CreateCanonicalTempDirectory("tapal-helper-vm-").FullName;
            var services = AppCompositionRoot.Build(root, prefersReducedMotion: false, prefersDarkTheme: false);
            HelperAccessCoordinator? coordinator = null;
            MainWindowViewModel? viewModel = null;
            try
            {
                await services.GetRequiredService<ILocalMailStore>().InitializeAsync(CancellationToken.None).WaitAsync(Limit);
                var preferences = new HelperAccessPreferenceService(services.GetRequiredService<IPlatformServices>());
                if (savedAllow) Assert.True((await preferences.SaveAsync(true, CancellationToken.None)).Succeeded);
                if (registerSyntheticClient)
                    await services.GetRequiredService<IMcpClientRegistry>().RegisterAsync(
                        "Synthetic UI helper", McpClientPolicyPreset.ReadOnly, CancellationToken.None);
                var listener = new RecordingListener();
                coordinator = new HelperAccessCoordinator(preferenceWrapper?.Invoke(preferences) ?? preferences, listener);
                viewModel = ActivatorUtilities.CreateInstance<MainWindowViewModel>(services, coordinator);
                await viewModel.InitializeAsync().WaitAsync(Limit);
                return new Fixture(root, ownsRoot, services, coordinator, viewModel, listener, preferences);
            }
            catch
            {
                if (viewModel is not null) await viewModel.DisposeAsync();
                if (coordinator is not null) await coordinator.DisposeAsync();
                await services.DisposeAsync();
                if (ownsRoot) DeleteProfile(root);
                throw;
            }
        }
        public async ValueTask DisposeAsync()
        {
            await ViewModel.DisposeAsync();
            await coordinator.DisposeAsync();
            await services.DisposeAsync();
            if (ownsRoot) DeleteProfile(root);
        }
    }

    private static DirectoryInfo CreateCanonicalTempDirectory(string prefix)
    {
        var directory = Directory.CreateTempSubdirectory(prefix);
        if (!OperatingSystem.IsMacOS()) return directory;
        var fullPath = directory.FullName;
        if (fullPath.StartsWith("/var/", StringComparison.Ordinal) ||
            fullPath.StartsWith("/tmp/", StringComparison.Ordinal))
            return new DirectoryInfo("/private" + fullPath);
        return directory;
    }

    private static void DeleteProfile(string root)
    {
        try { Directory.Delete(root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
