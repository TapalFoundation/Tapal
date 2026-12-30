// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Collections.Concurrent;
using System.Reflection;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Innvt.Framework.Abstractions.Presentation;
using Innvt.Framework.Avalonia.Controls;
using Microsoft.Extensions.DependencyInjection;
using Tapal.App.Composition;
using Tapal.App.ViewModels;
using Tapal.App.Views;
using Tapal.Bootstrap;
using Tapal.Core.Contracts;
using Tapal.Platform;
using Xunit;

namespace Tapal.UiInteractionTests;

public sealed class ExplicitProfileStartupViewGlassTests
{
    [AvaloniaFact]
    public async Task ExplicitProfileStartupView_RendersFrostedGlassCard_AndAdaptsLightAndDarkThemeTokens()
    {
        var root = CreateTempDirectory("tapal-startup-glass-theme-");
        try
        {
            var platform = new LocalDevelopmentPlatformServices(root, prefersReducedMotion: false, prefersDarkTheme: false);
            platform.SetNetworkAvailableForTesting(false);
            var backingStore = new ConcurrentDictionary<RuleContinuityNativeItem, byte[]>();
            await using var session = new ExplicitProfileStartupSession(
                platform,
                platform.Paths.DataDirectory,
                issuer => new InMemoryRuleContinuityNativeBacking(backingStore, issuer));

            var view = new ExplicitProfileStartupView(session, static _ => { });
            var window = new Window
            {
                Width = 980,
                Height = 760,
                TransparencyLevelHint =
                [
                    WindowTransparencyLevel.AcrylicBlur,
                    WindowTransparencyLevel.Blur,
                    WindowTransparencyLevel.None
                ],
                Background = Brushes.Transparent,
                Content = view
            };

            window.Show();
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(GlassMaterialMode.FrostedDefault, view.CardSurface.EffectiveMaterialMode);
            Assert.Equal(24d, view.CardSurface.EffectiveBlurRadius);
            Assert.Contains("ProfileStartupCard", view.CardSurface.Classes);
            Assert.Contains("ProfileStartupBackdrop", view.RootBackdrop.Classes);
            Assert.Contains("ProfileStartupPrimaryButton", view.ExistingWorkspaceButton.Classes);
            Assert.Contains("ProfileStartupPrimaryButton", view.OpenPreparedButton.Classes);
            Assert.Contains("ProfileStartupSecondaryButton", view.CreateProfileButton.Classes);
            Assert.Contains("ProfileStartupSecondaryButton", view.SelectProfileButton.Classes);
            Assert.Contains("ProfileStartupComboBox", view.ProfileChoicesBox.Classes);
            Assert.Contains("ProfileStartupStatusPill", view.StatusPill.Classes);
            Assert.Equal("Previously created profiles", AutomationProperties.GetName(view.ProfileChoicesBox));
            Assert.Equal("Profile startup status", AutomationProperties.GetName(view.StatusTextBlock));
            Assert.False(view.OpenPreparedButton.IsEnabled);

            Assert.False(view.IsDarkThemeActive);
            Assert.Equal(ThemeVariant.Light, view.ThemeScope.RequestedThemeVariant);
            Assert.DoesNotContain("DarkTheme", view.RootBackdrop.Classes);
            var lightCardBg = Assert.IsAssignableFrom<ISolidColorBrush>(view.CardSurface.Background);
            var lightBackdropBg = Assert.IsAssignableFrom<ISolidColorBrush>(view.RootBackdrop.Background);

            platform.SetPrefersDarkThemeForTesting(true);
            Dispatcher.UIThread.RunJobs();

            Assert.True(view.IsDarkThemeActive);
            Assert.Equal(ThemeVariant.Dark, view.ThemeScope.RequestedThemeVariant);
            Assert.Contains("DarkTheme", view.RootBackdrop.Classes);
            var darkCardBg = Assert.IsAssignableFrom<ISolidColorBrush>(view.CardSurface.Background);
            var darkBackdropBg = Assert.IsAssignableFrom<ISolidColorBrush>(view.RootBackdrop.Background);
            Assert.NotEqual(lightCardBg.Color, darkCardBg.Color);
            Assert.NotEqual(lightBackdropBg.Color, darkBackdropBg.Color);

            platform.SetPrefersDarkThemeForTesting(false);
            Dispatcher.UIThread.RunJobs();
            Assert.False(view.IsDarkThemeActive);
            Assert.Equal(ThemeVariant.Light, view.ThemeScope.RequestedThemeVariant);

            view.PreventNewAdmissions();
            await view.JoinPresentationAsync();
            window.Close();
            Dispatcher.UIThread.RunJobs();

            platform.SetPrefersDarkThemeForTesting(true);
            Dispatcher.UIThread.RunJobs();
            Assert.False(view.IsDarkThemeActive);
        }
        finally
        {
            TryDeleteDirectory(root);
        }
    }

    [AvaloniaFact]
    public async Task ExplicitProfileStartupView_PreservesAdmissionPreparationCallbacksAndDisposal()
    {
        var root = CreateTempDirectory("tapal-startup-glass-flow-");
        try
        {
            var platform = new LocalDevelopmentPlatformServices(root, prefersReducedMotion: false, prefersDarkTheme: true);
            platform.SetNetworkAvailableForTesting(false);
            var backingStore = new ConcurrentDictionary<RuleContinuityNativeItem, byte[]>();
            await using var session = new ExplicitProfileStartupSession(
                platform,
                platform.Paths.DataDirectory,
                issuer => new InMemoryRuleContinuityNativeBacking(backingStore, issuer));

            ServiceProvider? publishedProvider = null;
            var view = new ExplicitProfileStartupView(session, provider => publishedProvider = provider);
            var window = new Window { Width = 960, Height = 720, Content = view };
            window.Show();
            Dispatcher.UIThread.RunJobs();

            Assert.True(view.IsDarkThemeActive);
            Assert.Contains("DarkTheme", view.RootBackdrop.Classes);

            view.LoadExistingChoices();
            await WaitUntilAsync(() => !string.IsNullOrWhiteSpace(view.StatusTextBlock.Text) &&
                                      view.ExistingWorkspaceButton.IsEnabled &&
                                      view.CreateProfileButton.IsEnabled,
                "Expected LoadExistingChoices to finish.");

            view.CreateProfileButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitUntilAsync(() => view.OpenPreparedButton.IsEnabled,
                $"Expected CreateProfileButton click to enable OpenPreparedButton. Status: {view.StatusTextBlock.Text}");

            view.LoadExistingChoices();
            await WaitUntilAsync(
                () => view.ProfileChoicesBox.ItemsSource is IEnumerable<ExplicitProfileStartupChoice> list && list.Any(),
                "Expected created profile to appear in ProfileChoicesBox.");

            var firstChoice = Assert.IsAssignableFrom<IEnumerable<ExplicitProfileStartupChoice>>(view.ProfileChoicesBox.ItemsSource).First();
            view.ProfileChoicesBox.SelectedItem = firstChoice;
            Dispatcher.UIThread.RunJobs();
            Assert.False(view.OpenPreparedButton.IsEnabled);

            view.SelectProfileButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitUntilAsync(() => view.OpenPreparedButton.IsEnabled,
                $"Expected SelectProfileButton click to enable OpenPreparedButton. Status: {view.StatusTextBlock.Text}");

            view.OpenPreparedButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitUntilAsync(() => publishedProvider is not null,
                "Expected OpenPreparedButton click to publish ServiceProvider.");
            Assert.NotNull(publishedProvider);

            await publishedProvider!.DisposeAsync();
            view.PreventNewAdmissions();
            await view.JoinPresentationAsync();
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
        finally
        {
            TryDeleteDirectory(root);
        }
    }

    [AvaloniaFact]
    public async Task App_ShowProfileStartup_AppliesAcrylicTransparencyAndPersistsOnProviderHandoff()
    {
        var root = CreateTempDirectory("tapal-startup-app-glass-");
        var prevService = Tapal.App.App.ServiceProviderFactory;
        var prevStartup = Tapal.App.App.ProfileStartupFactory;
        var prevSelector = Tapal.App.App.ExplicitProfileSelectorRequested;
        var prevHome = Environment.GetEnvironmentVariable("TAPAL_HOME");

        var (scope, app) = ComposerOrdinaryCloseEndTests.EnterAvaloniaAppScope();
        ExplicitProfileStartupSession? session = null;
        try
        {
            Tapal.App.App.ExplicitProfileSelectorRequested = true;
            var innerPlatform = new LocalDevelopmentPlatformServices(root, prefersReducedMotion: false, prefersDarkTheme: false);
            innerPlatform.SetNetworkAvailableForTesting(false);
            using var platform = new FrostedStartupPlatformServices(innerPlatform);
            var backingStore = new ConcurrentDictionary<RuleContinuityNativeItem, byte[]>();
            session = new ExplicitProfileStartupSession(
                platform,
                platform.Paths.DataDirectory,
                issuer => new InMemoryRuleContinuityNativeBacking(backingStore, issuer));

            app.Initialize();
            var lifetime = DispatchProxy.Create<IClassicDesktopStyleApplicationLifetime, ComposerOrdinaryCloseEndTests.DesktopLifetimeProxy>();
            app.ApplicationLifetime = lifetime;
            Tapal.App.App.ProfileStartupFactory = _ => session;
            Tapal.App.App.ServiceProviderFactory = null;
            Environment.SetEnvironmentVariable("TAPAL_HOME", root);

            app.OnFrameworkInitializationCompleted();
            Dispatcher.UIThread.RunJobs();

            var mainWindow = lifetime.MainWindow;
            Assert.NotNull(mainWindow);
            var startupView = Assert.IsType<ExplicitProfileStartupView>(mainWindow!.Content);
            Assert.Equal(Brushes.Transparent, mainWindow.Background);
            Assert.Contains(WindowTransparencyLevel.AcrylicBlur, mainWindow.TransparencyLevelHint);

            await WaitUntilAsync(() => startupView.ExistingWorkspaceButton.IsEnabled,
                "Expected ExplicitProfileStartupView to settle LoadExistingChoices.");

            startupView.ExistingWorkspaceButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitUntilAsync(() => mainWindow.Content is MainWindow &&
                Equals(mainWindow.Background, Brushes.Transparent),
                "Expected ExistingWorkspaceButton to transition MainWindow.Content to MainWindow.");

            Assert.Equal(Brushes.Transparent, mainWindow.Background);
            Assert.Contains(WindowTransparencyLevel.AcrylicBlur, mainWindow.TransparencyLevelHint);

            startupView.PreventNewAdmissions();
            await startupView.JoinPresentationAsync();

            if (ReadField(app, "mainViewModel") is MainWindowViewModel vm)
            {
                await vm.DisposeAsync();
            }
            if (ReadField(app, "services") is ServiceProvider svc)
            {
                await svc.DisposeAsync();
            }
            mainWindow.Close();
            Dispatcher.UIThread.RunJobs();
        }
        finally
        {
            if (session is not null)
            {
                await session.DisposeAsync();
            }
            Tapal.App.App.ServiceProviderFactory = prevService;
            Tapal.App.App.ProfileStartupFactory = prevStartup;
            Tapal.App.App.ExplicitProfileSelectorRequested = prevSelector;
            Environment.SetEnvironmentVariable("TAPAL_HOME", prevHome);
            scope.Dispose();
            TryDeleteDirectory(root);
        }
    }

    [AvaloniaFact]
    public async Task App_SilentLaunch_AutoOpensDefaultWorkspaceWithoutProfileWall()
    {
        var root = CreateTempDirectory("tapal-silent-launch-glass-");
        var prevService = Tapal.App.App.ServiceProviderFactory;
        var prevStartup = Tapal.App.App.ProfileStartupFactory;
        var prevSelector = Tapal.App.App.ExplicitProfileSelectorRequested;
        var prevHome = Environment.GetEnvironmentVariable("TAPAL_HOME");

        var (scope, app) = ComposerOrdinaryCloseEndTests.EnterAvaloniaAppScope();
        ExplicitProfileStartupSession? session = null;
        try
        {
            Tapal.App.App.ExplicitProfileSelectorRequested = false;
            var innerPlatform = new LocalDevelopmentPlatformServices(root, prefersReducedMotion: false, prefersDarkTheme: true);
            innerPlatform.SetNetworkAvailableForTesting(false);
            using var platform = new FrostedStartupPlatformServices(innerPlatform);
            var backingStore = new ConcurrentDictionary<RuleContinuityNativeItem, byte[]>();
            session = new ExplicitProfileStartupSession(
                platform,
                platform.Paths.DataDirectory,
                issuer => new InMemoryRuleContinuityNativeBacking(backingStore, issuer));

            app.Initialize();
            var lifetime = DispatchProxy.Create<IClassicDesktopStyleApplicationLifetime, ComposerOrdinaryCloseEndTests.DesktopLifetimeProxy>();
            app.ApplicationLifetime = lifetime;
            Tapal.App.App.ProfileStartupFactory = _ => session;
            Tapal.App.App.ServiceProviderFactory = null;
            Environment.SetEnvironmentVariable("TAPAL_HOME", root);

            app.OnFrameworkInitializationCompleted();
            Dispatcher.UIThread.RunJobs();

            var mainWindow = lifetime.MainWindow;
            Assert.NotNull(mainWindow);
            Assert.IsNotType<ExplicitProfileStartupView>(mainWindow!.Content);
            if (mainWindow.Content is ThemeVariantScope backdropScope)
            {
                Assert.Equal(ThemeVariant.Dark, backdropScope.RequestedThemeVariant);
            }
            if (mainWindow.Content is MainWindow)
            {
                await WaitUntilAsync(() => Equals(mainWindow.Background, Brushes.Transparent),
                    "Expected MainWindow to apply frosted transparency once presentation preferences attach.");
            }
            Assert.Equal(Brushes.Transparent, mainWindow.Background);
            Assert.Contains(WindowTransparencyLevel.AcrylicBlur, mainWindow.TransparencyLevelHint);

            await WaitUntilAsync(() => mainWindow.Content is MainWindow &&
                Equals(mainWindow.Background, Brushes.Transparent),
                "Expected silent launch to auto-open MainWindow without stopping on the profile wall.");

            Assert.Equal(Brushes.Transparent, mainWindow.Background);
            Assert.Contains(WindowTransparencyLevel.AcrylicBlur, mainWindow.TransparencyLevelHint);

            if (ReadField(app, "mainViewModel") is MainWindowViewModel vm)
            {
                vm.SelectedThemeMode = ThemeMode.System;
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(ThemeVariant.Dark, mainWindow.RequestedThemeVariant);
                await vm.DisposeAsync();
            }
            if (ReadField(app, "services") is ServiceProvider svc)
            {
                await svc.DisposeAsync();
            }
            mainWindow.Close();
            Dispatcher.UIThread.RunJobs();
        }
        finally
        {
            if (session is not null)
            {
                await session.DisposeAsync();
            }
            Tapal.App.App.ServiceProviderFactory = prevService;
            Tapal.App.App.ProfileStartupFactory = prevStartup;
            Tapal.App.App.ExplicitProfileSelectorRequested = prevSelector;
            Environment.SetEnvironmentVariable("TAPAL_HOME", prevHome);
            scope.Dispose();
            TryDeleteDirectory(root);
        }
    }

    private static object? ReadField(object instance, string fieldName) =>
        instance.GetType().GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)?.GetValue(instance);

    private static async Task WaitUntilAsync(Func<bool> predicate, string failureMessage)
    {
        for (var i = 0; i < 160; i++)
        {
            Dispatcher.UIThread.RunJobs();
            if (predicate())
            {
                return;
            }
            await Task.Delay(25);
        }
        Dispatcher.UIThread.RunJobs();
        Assert.True(predicate(), failureMessage);
    }

    private static string CreateTempDirectory(string prefix)
    {
        var baseDir = Path.GetTempPath();
        if (OperatingSystem.IsMacOS())
        {
            if (baseDir.StartsWith("/var/", StringComparison.Ordinal)) baseDir = "/private" + baseDir;
            else if (baseDir.StartsWith("/tmp/", StringComparison.Ordinal)) baseDir = "/private" + baseDir;
        }
        var path = Path.Combine(baseDir, $"{prefix}{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
        }
    }

    private sealed class InMemoryRuleContinuityNativeBacking(
        ConcurrentDictionary<RuleContinuityNativeItem, byte[]> store,
        IRuleFreshProfileCreationIssuer? trustedFreshIssuer) : IRuleContinuityNativeBacking
    {
        public Task<RuleContinuityNativeLease> AcquireAsync(
            RuleContinuityProfileBinding expectedBinding,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult<RuleContinuityNativeLease>(new InMemoryRuleContinuityNativeLease(
                expectedBinding,
                store,
                trustedFreshIssuer));
        }
    }

    private sealed class InMemoryRuleContinuityNativeLease(
        RuleContinuityProfileBinding binding,
        ConcurrentDictionary<RuleContinuityNativeItem, byte[]> store,
        IRuleFreshProfileCreationIssuer? trustedFreshIssuer) : RuleContinuityNativeLeaseOwner(binding, trustedFreshIssuer)
    {
        private int exclusionHeld = 1;

        protected override bool ExclusionIsHeld => Volatile.Read(ref exclusionHeld) != 0;

        protected override void ValidateExclusion()
        {
            if (!ExclusionIsHeld)
                throw new InvalidOperationException("Native exclusion is released.");
        }

        protected override byte[]? ReadCore(RuleContinuityNativeItem item, RuleContinuityNativeCallFacts facts) =>
            store.TryGetValue(item, out var existing) ? (byte[])existing.Clone() : null;

        protected override bool AddCore(RuleContinuityNativeItem item, byte[] candidate, RuleContinuityNativeCallFacts facts)
        {
            var added = store.TryAdd(item, (byte[])candidate.Clone());
            facts.WriteState = added ? RuleContinuityNativeWriteState.Accepted : RuleContinuityNativeWriteState.Refused;
            return added;
        }

        protected override void ReplaceCore(RuleContinuityNativeItem item, byte[] candidate, RuleContinuityNativeCallFacts facts)
        {
            store[item] = (byte[])candidate.Clone();
            facts.WriteState = RuleContinuityNativeWriteState.Accepted;
        }

        protected override ValueTask ReleaseExclusionAsync(RuleContinuityNativeCallFacts facts)
        {
            Interlocked.Exchange(ref exclusionHeld, 0);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class FrostedStartupPreferencesSource : ISystemPresentationPreferencesSource
    {
        public SystemPresentationPreferencesSnapshot Snapshot =>
            new(ReducedMotion: false, ReducedTransparency: false, HighContrast: false);

        public event EventHandler? Changed
        {
            add { }
            remove { }
        }

        public void Refresh() { }
        public void Dispose() { }
    }

    private sealed class FrostedStartupPlatformServices(LocalDevelopmentPlatformServices inner)
        : IPlatformServices, IPlatformPresentationPreferences, IDisposable
    {
        private readonly FrostedStartupPreferencesSource preferencesSource = new();

        public AppDataPaths Paths => inner.Paths;
        public ISecretStore SecretStore => inner.SecretStore;
        public bool PrefersReducedMotion => inner.PrefersReducedMotion;
        public bool PrefersDarkTheme => inner.PrefersDarkTheme;
        public bool IsNetworkAvailable => inner.IsNetworkAvailable;
        public ISystemPresentationPreferencesSource? PresentationPreferencesSource => preferencesSource;

        public event EventHandler? PresentationPreferencesRefreshRequested
        {
            add { }
            remove { }
        }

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

        public void Dispose() => preferencesSource.Dispose();
    }
}
