// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Collections.Concurrent;
using System.Text;
using Innvt.Framework.Abstractions.Presentation;
using Innvt.Framework.Avalonia.Controls;
using Innvt.Framework.Avalonia.Controls.Onboarding;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Tapal.App.Composition;
using Tapal.App.Services;
using Tapal.App.ViewModels;
using Tapal.Data.Store;
using Tapal.Data.Store.Sqlite;
using Tapal.Platform;

namespace Tapal.UiTests;

[CollectionDefinition("TapalWave60_2Sequential", DisableParallelization = true)]
public sealed class TapalWave60_2CollectionDefinition;

[Collection("TapalWave60_2Sequential")]
public sealed class Wave60_2OnboardingCloseAndRecoveryUiTests
{
    [Fact]
    public async Task OnboardingStateStore_unversioned_save_succeeds_before_privacy_tracking_and_versioned_guard_stays_enforced()
    {
        var root = Directory.CreateTempSubdirectory("tapal-w602-state-store-").FullName;
        var platform = new LocalDevelopmentPlatformServices(root, prefersReducedMotion: false, prefersDarkTheme: false);
        try
        {
            var store = new OnboardingStateStore(platform);
            var (initial, recovered) = await store.ReadWithStatusAsync(CancellationToken.None);
            Assert.Null(initial);
            Assert.False(recovered);

            var completedState = new PersistedOnboardingState(
                OnboardingStateStore.CurrentSchemaVersion,
                "completed",
                ["welcome", "privacy", "finish"],
                ["account"],
                DateTimeOffset.UtcNow,
                PersistedPrivacyChoices.Defaults);

            // Versioned SaveAsync with revision 0 fails when privacy change tracking has not started.
            await Assert.ThrowsAsync<InvalidOperationException>(
                () => store.SaveAsync(completedState, 0, CancellationToken.None));

            // Unversioned SaveAsync succeeds before privacy change tracking starts.
            await store.SaveAsync(completedState, CancellationToken.None);

            var (persisted, afterRecovered) = await store.ReadWithStatusAsync(CancellationToken.None);
            Assert.NotNull(persisted);
            Assert.False(afterRecovered);
            Assert.Equal("completed", persisted!.State);

            // Once privacy tracking starts, stale or unversioned saves are rejected and current matching revision succeeds.
            var trackedState = completedState with
            {
                PrivacyChoices = new PersistedPrivacyChoices(
                    BlockRemoteContent: true,
                    RequireAttachmentConfirmation: true,
                    EnableLocalAiAnalysis: false,
                    EnableLocalEmbeddings: false,
                    AllowCloudAi: false)
            };
            var trackedRevision = store.BeginAiPrivacyChange(enableAnalysis: false, enableEmbeddings: false);
            await Assert.ThrowsAsync<InvalidOperationException>(
                () => store.SaveAsync(trackedState, CancellationToken.None));
            await Assert.ThrowsAsync<InvalidOperationException>(
                () => store.SaveAsync(trackedState, trackedRevision - 1, CancellationToken.None));
            await store.SaveAsync(trackedState, trackedRevision, CancellationToken.None);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Open_Tapal_on_step_4_transitions_to_workspace_on_fresh_profile_and_after_missing_key_startup_failure()
    {
        // Case A: Fresh profile navigates Steps 1 -> 2(Skip) -> 3(Skip) -> 4(Open Tapal) cleanly.
        var rootA = Directory.CreateTempSubdirectory("tapal-w602-fresh-open-").FullName;
        try
        {
            var innerPlatformA = new LocalDevelopmentPlatformServices(rootA, prefersReducedMotion: false, prefersDarkTheme: false);
            TestLiveUiDispatcher.EnsureInitialized();
            await using var servicesA = await TestLiveUiDispatcher.InvokeAsync(
                () => AppCompositionRoot.Build(platformServices: innerPlatformA, liveUiPresentationActor: true));
            await servicesA.GetRequiredService<ILocalMailStore>().InitializeAsync(CancellationToken.None);
            var vmA = await TestLiveUiDispatcher.InvokeAsync(() => servicesA.GetRequiredService<MainWindowViewModel>());
            try
            {
                await TestLiveUiDispatcher.InvokeAsync(vmA.InitializeAsync);
                await TestLiveUiDispatcher.InvokeAsync(async () =>
                {
                    Assert.True(vmA.IsOnboardingOpen);
                    await vmA.NextOnboardingCommand.ExecuteAsync(null);
                    await vmA.SkipOnboardingStepCommand.ExecuteAsync(null);
                    await vmA.SkipOnboardingStepCommand.ExecuteAsync(null);
                    Assert.True(vmA.IsFinishOnboardingStep);

                    await vmA.NextOnboardingCommand.ExecuteAsync(null);
                    Assert.False(vmA.IsOnboardingOpen);
                    Assert.Equal(OnboardingState.Completed, vmA.CurrentOnboardingState);
                    Assert.False(vmA.HasOnboardingSaveFeedback);
                });
            }
            finally
            {
                await TestLiveUiDispatcher.InvokeAsync(() => vmA.DisposeAsync().AsTask());
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(rootA))
                Directory.Delete(rootA, recursive: true);
        }

        // Case B: Missing-key legacy profile still completes Step 4 onboarding and recovers via Archive & Start Fresh.
        var rootB = Directory.CreateTempSubdirectory("tapal-w602-missing-open-").FullName;
        try
        {
            await SeedLegacyEncryptedCacheAsync(rootB, seedCompletedOnboarding: false);
            SqliteConnection.ClearAllPools();

            var emptySecrets = new InMemorySecretStore();
            var innerPlatform = new LocalDevelopmentPlatformServices(rootB, prefersReducedMotion: false, prefersDarkTheme: false);
            using var platform = new ConfigurableTestPlatformServices(innerPlatform, emptySecrets);
            TestLiveUiDispatcher.EnsureInitialized();
            await using var services = await TestLiveUiDispatcher.InvokeAsync(
                () => AppCompositionRoot.Build(platformServices: platform, liveUiPresentationActor: true));
            var vm = await TestLiveUiDispatcher.InvokeAsync(() => services.GetRequiredService<MainWindowViewModel>());
            try
            {
                await TestLiveUiDispatcher.InvokeAsync(vm.InitializeAsync);

                await TestLiveUiDispatcher.InvokeAsync(async () =>
                {
                    Assert.False(vm.IsStartupComplete);
                    Assert.True(vm.IsMissingEncryptionKeyStartupFailure);
                    Assert.True(vm.CanPreserveAndRebuildLocalMailbox);
                    Assert.True(vm.IsStartupRecoveryActive);
                    Assert.Equal(InnvtStartupStage.StartupRecovery, vm.ActiveStartupStage);
                    Assert.True(vm.HasOnboardingStartupStorageAttention);
                    Assert.True(vm.IsOnboardingOpen);
                    Assert.Equal("Archive & Start Fresh", vm.LocalStoreRecoveryActionLabel);

                    await vm.NextOnboardingCommand.ExecuteAsync(null);
                    await vm.SkipOnboardingStepCommand.ExecuteAsync(null);
                    await vm.SkipOnboardingStepCommand.ExecuteAsync(null);
                    Assert.True(vm.IsFinishOnboardingStep);
                    Assert.True(vm.HasOnboardingStartupStorageAttention);

                    vm.RequestLocalStoreRecoveryCommand.Execute(null);
                    Assert.True(vm.IsLocalStoreRecoveryConfirmationOpen);
                    await vm.ConfirmLocalStoreRecoveryCommand.ExecuteAsync(null);

                    Assert.True(vm.IsStartupComplete);
                    Assert.False(vm.IsStartupRecoveryActive);
                    Assert.False(vm.IsMissingEncryptionKeyStartupFailure);
                    Assert.False(vm.IsLocalStoreRecoveryConfirmationOpen);
                    Assert.False(vm.HasOnboardingStartupStorageAttention);
                    Assert.False(vm.CanPreserveAndRebuildLocalMailbox);
                    Assert.True(vm.IsOnboardingOpen);
                    Assert.Equal(OnboardingState.Active, vm.CurrentOnboardingState);
                    Assert.Equal(InnvtOnboardingStep.Welcome, vm.OnboardingFlowStep);
                    Assert.Equal(InnvtStartupStage.FirstTimeOnboarding, vm.ActiveStartupStage);

                    await vm.NextOnboardingCommand.ExecuteAsync(null);
                    await vm.SkipOnboardingStepCommand.ExecuteAsync(null);
                    await vm.SkipOnboardingStepCommand.ExecuteAsync(null);
                    await vm.NextOnboardingCommand.ExecuteAsync(null);
                    Assert.False(vm.IsOnboardingOpen);
                    Assert.Equal(OnboardingState.Completed, vm.CurrentOnboardingState);
                    Assert.False(vm.HasOnboardingSaveFeedback);
                    Assert.Equal(InnvtStartupStage.Workspace, vm.ActiveStartupStage);
                });

                var archives = Directory.GetDirectories(
                    Path.Combine(innerPlatform.Paths.DataDirectory, "recovery"),
                    "legacy-key-archive-*");
                var archiveDir = Assert.Single(archives);
                Assert.True(File.Exists(Path.Combine(archiveDir, "database", "tapal.db")));
                Assert.True(File.Exists(Path.Combine(archiveDir, "blobs", "legacy.eml")));
                Assert.True(File.Exists(Path.Combine(archiveDir, "tasks", "local-tasks.db")));
                Assert.True(File.Exists(Path.Combine(archiveDir, "recovery.json")));
            }
            finally
            {
                await TestLiveUiDispatcher.InvokeAsync(() => vm.DisposeAsync().AsTask());
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(rootB))
                Directory.Delete(rootB, recursive: true);
        }

        // Case C: Missing-key legacy profile with pre-Wave-33 completed onboarding does NOT bypass Wave 33 onboarding,
        // and recovers into persistent Wave 33 visual onboarding via Archive & Start Fresh.
        var rootC = Directory.CreateTempSubdirectory("tapal-w602-missing-completed-").FullName;
        try
        {
            await SeedLegacyEncryptedCacheAsync(rootC, seedCompletedOnboarding: true);
            SqliteConnection.ClearAllPools();

            var emptySecrets = new InMemorySecretStore();
            var innerPlatform = new LocalDevelopmentPlatformServices(rootC, prefersReducedMotion: false, prefersDarkTheme: false);
            using var platform = new ConfigurableTestPlatformServices(innerPlatform, emptySecrets);
            TestLiveUiDispatcher.EnsureInitialized();
            await using var services = await TestLiveUiDispatcher.InvokeAsync(
                () => AppCompositionRoot.Build(platformServices: platform, liveUiPresentationActor: true));
            var vm = await TestLiveUiDispatcher.InvokeAsync(() => services.GetRequiredService<MainWindowViewModel>());
            try
            {
                await TestLiveUiDispatcher.InvokeAsync(vm.InitializeAsync);

                await TestLiveUiDispatcher.InvokeAsync(() =>
                {
                    Assert.True(vm.IsOnboardingOpen);
                    Assert.Equal(OnboardingState.Active, vm.CurrentOnboardingState);
                    Assert.False(vm.IsStartupComplete);
                    Assert.True(vm.IsStartupRecoveryActive);
                    Assert.Equal(InnvtStartupStage.StartupRecovery, vm.ActiveStartupStage);
                    Assert.True(vm.IsMissingEncryptionKeyStartupFailure);
                    Assert.True(vm.CanPreserveAndRebuildLocalMailbox);
                    return true;
                });
            }
            finally
            {
                await TestLiveUiDispatcher.InvokeAsync(() => vm.DisposeAsync().AsTask());
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(rootC))
                Directory.Delete(rootC, recursive: true);
        }
    }

    [Fact]
    public async Task Pre_startup_ordinary_desktop_close_preflight_admits_clean_exit_during_onboarding_and_after_storage_failure()
    {
        // Case A: Fresh profile during initial onboarding before startup completes.
        var freshRoot = Directory.CreateTempSubdirectory("tapal-w602-close-fresh-").FullName;
        try
        {
            var freshPlatform = new LocalDevelopmentPlatformServices(freshRoot, prefersReducedMotion: false, prefersDarkTheme: false);
            TestLiveUiDispatcher.EnsureInitialized();
            await using var freshServices = await TestLiveUiDispatcher.InvokeAsync(
                () => AppCompositionRoot.Build(platformServices: freshPlatform, liveUiPresentationActor: true));
            await freshServices.GetRequiredService<ILocalMailStore>().InitializeAsync(CancellationToken.None);
            var freshVm = await TestLiveUiDispatcher.InvokeAsync(() => freshServices.GetRequiredService<MainWindowViewModel>());
            try
            {
                await TestLiveUiDispatcher.InvokeAsync(async () =>
                {
                    Assert.False(freshVm.IsStartupComplete);
                    Assert.True(await freshVm.PrepareCalendarOrdinaryDesktopCloseAsync());
                    Assert.True(freshVm.TryConsumeCalendarOrdinaryDesktopClose());
                    freshVm.ReleaseCalendarOrdinaryDesktopClose();

                    Assert.True(await freshVm.PreparePrivacyChoicesOrdinaryDesktopCloseAsync());
                    Assert.True(freshVm.TryConsumePrivacyChoicesOrdinaryDesktopClose());
                    freshVm.ReleasePrivacyChoicesOrdinaryDesktopClose();
                });
            }
            finally
            {
                await TestLiveUiDispatcher.InvokeAsync(() => freshVm.DisposeAsync().AsTask());
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(freshRoot))
                Directory.Delete(freshRoot, recursive: true);
        }

        // Case B: Startup blocked by missing encryption key, including toggling privacy while uninitialized.
        var root = Directory.CreateTempSubdirectory("tapal-w602-close-blocked-").FullName;
        try
        {
            await SeedLegacyEncryptedCacheAsync(root, seedCompletedOnboarding: false);
            SqliteConnection.ClearAllPools();

            var emptySecrets = new InMemorySecretStore();
            var innerPlatform = new LocalDevelopmentPlatformServices(root, prefersReducedMotion: false, prefersDarkTheme: false);
            using var platform = new ConfigurableTestPlatformServices(innerPlatform, emptySecrets);
            TestLiveUiDispatcher.EnsureInitialized();
            await using var services = await TestLiveUiDispatcher.InvokeAsync(
                () => AppCompositionRoot.Build(platformServices: platform, liveUiPresentationActor: true));
            var vm = await TestLiveUiDispatcher.InvokeAsync(() => services.GetRequiredService<MainWindowViewModel>());
            try
            {
                await TestLiveUiDispatcher.InvokeAsync(vm.InitializeAsync);
                await TestLiveUiDispatcher.InvokeAsync(async () =>
                {
                    Assert.False(vm.IsStartupComplete);
                    Assert.True(vm.IsMissingEncryptionKeyStartupFailure);

                    // Toggle privacy checkbox while startup is blocked (!initialized).
                    vm.BlockRemoteContent = !vm.BlockRemoteContent;

                    Assert.True(await vm.PrepareCalendarOrdinaryDesktopCloseAsync());
                    Assert.True(vm.TryConsumeCalendarOrdinaryDesktopClose());
                    vm.ReleaseCalendarOrdinaryDesktopClose();

                    Assert.True(await vm.PreparePrivacyChoicesOrdinaryDesktopCloseAsync());
                    Assert.True(vm.TryConsumePrivacyChoicesOrdinaryDesktopClose());
                    vm.ReleasePrivacyChoicesOrdinaryDesktopClose();
                });
            }
            finally
            {
                await TestLiveUiDispatcher.InvokeAsync(() => vm.DisposeAsync().AsTask());
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Steady_state_presentation_preference_poll_does_not_fire_redundant_ui_storms()
    {
        var root = Directory.CreateTempSubdirectory("tapal-w602-poll-storm-").FullName;
        try
        {
            var source = new TrackingPreferencesSource(
                new SystemPresentationPreferencesSnapshot(
                    ReducedMotion: false,
                    ReducedTransparency: false,
                    HighContrast: false));
            var innerPlatform = new LocalDevelopmentPlatformServices(root, prefersReducedMotion: false, prefersDarkTheme: false);
            using var platform = new ConfigurableTestPlatformServices(innerPlatform, innerPlatform.SecretStore, source);
            TestLiveUiDispatcher.EnsureInitialized();
            await using var services = await TestLiveUiDispatcher.InvokeAsync(
                () => AppCompositionRoot.Build(platformServices: platform, liveUiPresentationActor: true));
            var vm = await TestLiveUiDispatcher.InvokeAsync(() => services.GetRequiredService<MainWindowViewModel>());
            var stateChangedCount = 0;
            EventHandler onStateChanged = (_, _) => Interlocked.Increment(ref stateChangedCount);
            try
            {
                await TestLiveUiDispatcher.InvokeAsync(vm.InitializeAsync);
                await TestLiveUiDispatcher.InvokeAsync(() =>
                {
                    vm.SetSystemPresentationPreferencesHostState(attached: true, active: true);
                    return true;
                });

                for (var attempt = 0; attempt < 20; attempt++)
                {
                    var ready = await TestLiveUiDispatcher.InvokeAsync(
                        () => vm.IsCanonicalMotionAllowed && !vm.IsCanonicalSolidSurfaceRequired);
                    if (ready) break;
                    await Task.Delay(15);
                }

                await TestLiveUiDispatcher.InvokeAsync(() =>
                {
                    Assert.True(vm.IsCanonicalMotionAllowed);
                    Assert.False(vm.IsCanonicalSolidSurfaceRequired);
                    vm.SystemPresentationStateChanged += onStateChanged;
                    return true;
                });

                Interlocked.Exchange(ref stateChangedCount, 0);
                source.ResetRefreshCalls();

                // Simulate 10 background 5-second refresh polls with unchanged OS accessibility preferences.
                for (var tick = 0; tick < 10; tick++)
                {
                    await Task.Run(() => platform.RaiseRefreshRequested());
                    await TestLiveUiDispatcher.InvokeAsync(() => true);
                }

                Assert.Equal(10, source.RefreshCalls);
                Assert.Equal(0, Volatile.Read(ref stateChangedCount));

                // Now simulate a genuine OS preference change (Reduce Motion enabled).
                source.NextSnapshot = new SystemPresentationPreferencesSnapshot(
                    ReducedMotion: true,
                    ReducedTransparency: false,
                    HighContrast: false);
                await Task.Run(() => platform.RaiseRefreshRequested());
                await TestLiveUiDispatcher.InvokeAsync(() => true);

                Assert.Equal(11, source.RefreshCalls);
                Assert.True(Volatile.Read(ref stateChangedCount) >= 1);
                Assert.False(await TestLiveUiDispatcher.InvokeAsync(() => vm.IsCanonicalMotionAllowed));
            }
            finally
            {
                await TestLiveUiDispatcher.InvokeAsync(() =>
                {
                    vm.SystemPresentationStateChanged -= onStateChanged;
                    return vm.DisposeAsync().AsTask();
                });
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    private static async Task SeedLegacyEncryptedCacheAsync(string root, bool seedCompletedOnboarding)
    {
        SqliteRuntime.Initialize();
        var secrets = new InMemorySecretStore();
        var platform = new LocalDevelopmentPlatformServices(root, prefersReducedMotion: false, prefersDarkTheme: false);
        Directory.CreateDirectory(platform.Paths.DataDirectory);
        Directory.CreateDirectory(platform.Paths.ConfigDirectory);
        var options = new TapalStoreOptions(
            Path.Combine(platform.Paths.DataDirectory, "tapal.db"),
            Path.Combine(platform.Paths.DataDirectory, "blobs"),
            EncryptAtRest: true,
            EnableFullTextSearch: true);

        var store = new SqliteLocalMailStore(options, secrets);
        await store.InitializeAsync(CancellationToken.None);
        Directory.CreateDirectory(options.BlobRoot);
        await File.WriteAllTextAsync(Path.Combine(options.BlobRoot, "legacy.eml"), "legacy mail content");

        var taskDbPath = Path.Combine(platform.Paths.DataDirectory, "local-tasks.db");
        await File.WriteAllBytesAsync(taskDbPath, Encoding.UTF8.GetBytes("legacy-encrypted-tasks"));

        if (seedCompletedOnboarding)
        {
            await new OnboardingStateStore(platform).SaveAsync(
                new PersistedOnboardingState(
                    OnboardingStateStore.CurrentSchemaVersion,
                    "completed",
                    ["welcome", "privacy", "finish"],
                    ["account"],
                    DateTimeOffset.UtcNow,
                    PersistedPrivacyChoices.Defaults),
                CancellationToken.None);
        }
    }

    private sealed class InMemorySecretStore : ISecretStore
    {
        private readonly ConcurrentDictionary<string, string> values = new(StringComparer.Ordinal);

        public Task<string?> ReadAsync(string name, CancellationToken cancellationToken) =>
            Task.FromResult(values.TryGetValue(name, out var value) ? value : null);

        public Task SaveAsync(string name, string secret, CancellationToken cancellationToken)
        {
            values[name] = secret;
            return Task.CompletedTask;
        }

        public Task DeleteAsync(string name, CancellationToken cancellationToken)
        {
            values.TryRemove(name, out _);
            return Task.CompletedTask;
        }
    }

    private sealed class TrackingPreferencesSource(SystemPresentationPreferencesSnapshot initialSnapshot)
        : ISystemPresentationPreferencesSource
    {
        private readonly object gate = new();
        private SystemPresentationPreferencesSnapshot current = initialSnapshot;
        private SystemPresentationPreferencesSnapshot next = initialSnapshot;
        private int refreshCalls;

        public int RefreshCalls => Volatile.Read(ref refreshCalls);

        public void ResetRefreshCalls() => Interlocked.Exchange(ref refreshCalls, 0);

        public SystemPresentationPreferencesSnapshot NextSnapshot
        {
            get { lock (gate) return next; }
            set { lock (gate) next = value; }
        }

        public SystemPresentationPreferencesSnapshot Snapshot
        {
            get { lock (gate) return current; }
        }

        public event EventHandler? Changed;

        public void Refresh()
        {
            Interlocked.Increment(ref refreshCalls);
            EventHandler? handler;
            lock (gate)
            {
                if (next == current) return;
                current = next;
                handler = Changed;
            }
            handler?.Invoke(this, EventArgs.Empty);
        }

        public void Dispose()
        {
            lock (gate) Changed = null;
        }
    }

    private sealed class ConfigurableTestPlatformServices(
        LocalDevelopmentPlatformServices inner,
        ISecretStore secretStore,
        ISystemPresentationPreferencesSource? preferencesSource = null)
        : IPlatformServices, IPlatformPresentationPreferences, IDisposable
    {
        private readonly ISystemPresentationPreferencesSource? ownedSource = preferencesSource;

        public AppDataPaths Paths => inner.Paths;
        public ISecretStore SecretStore => secretStore;
        public bool PrefersReducedMotion => inner.PrefersReducedMotion;
        public bool PrefersDarkTheme => inner.PrefersDarkTheme;
        public bool IsNetworkAvailable => inner.IsNetworkAvailable;
        public ISystemPresentationPreferencesSource? PresentationPreferencesSource => ownedSource;

        public event EventHandler? PresentationPreferencesRefreshRequested;

        public void RaiseRefreshRequested() => PresentationPreferencesRefreshRequested?.Invoke(this, EventArgs.Empty);

        public event EventHandler<ReducedMotionPreferenceChangedEventArgs>? ReducedMotionPreferenceChanged
        {
            add => inner.ReducedMotionPreferenceChanged += value;
            remove => inner.ReducedMotionPreferenceChanged -= value;
        }

        public event EventHandler<DarkThemePreferenceChangedEventArgs>? DarkThemePreferenceChanged
        {
            add => inner.DarkThemePreferenceChanged += value;
            remove => inner.DarkThemePreferenceChanged -= value;
        }

        public event EventHandler<NetworkAvailabilityChangedEventArgs>? NetworkAvailabilityChanged
        {
            add => inner.NetworkAvailabilityChanged += value;
            remove => inner.NetworkAvailabilityChanged -= value;
        }

        public event EventHandler? SystemSuspending
        {
            add => inner.SystemSuspending += value;
            remove => inner.SystemSuspending -= value;
        }

        public event EventHandler<SystemResumedEventArgs>? SystemResumed
        {
            add => inner.SystemResumed += value;
            remove => inner.SystemResumed -= value;
        }

        public event EventHandler<NotificationActivatedEventArgs>? NotificationActivated
        {
            add => inner.NotificationActivated += value;
            remove => inner.NotificationActivated -= value;
        }

        public NotificationActivationTarget? TakePendingNotificationActivation() => inner.TakePendingNotificationActivation();
        public Task<NotificationAuthorizationStatus> GetNotificationAuthorizationStatusAsync(CancellationToken ct) => inner.GetNotificationAuthorizationStatusAsync(ct);
        public Task<NotificationAuthorizationStatus> RequestNotificationAuthorizationAsync(CancellationToken ct) => inner.RequestNotificationAuthorizationAsync(ct);
        public Task<NotificationDeliveryResult> ShowNotificationAsync(NotificationRequest req, CancellationToken ct) => inner.ShowNotificationAsync(req, ct);
        public Task<NotificationDeliveryResult> ScheduleNotificationAsync(ScheduledNotificationRequest req, CancellationToken ct) => inner.ScheduleNotificationAsync(req, ct);
        public Task<NotificationDeliveryResult> CancelScheduledNotificationsAsync(string prefix, CancellationToken ct) => inner.CancelScheduledNotificationsAsync(prefix, ct);
        public Task<NotificationDeliveryResult> SetBadgeCountAsync(int count, CancellationToken ct) => inner.SetBadgeCountAsync(count, ct);
        public Task<ExternalUriLaunchResult> OpenExternalUriAsync(Uri uri, CancellationToken ct) => inner.OpenExternalUriAsync(uri, ct);
        public Task<LocalFileLaunchResult> OpenLocalFileAsync(string path, CancellationToken ct) => inner.OpenLocalFileAsync(path, ct);

        public void Dispose() => ownedSource?.Dispose();
    }
}
