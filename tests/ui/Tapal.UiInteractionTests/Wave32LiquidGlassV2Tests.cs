// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Innvt.Framework.Abstractions.Presentation;
using Innvt.Framework.Avalonia.Controls;
using Innvt.Framework.Avalonia.Presentation;
using Microsoft.Extensions.DependencyInjection;
using Tapal.App.Composition;
using Tapal.App.Services;
using Tapal.App.ViewModels;
using Tapal.App.Views;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Platform;
using Tapal.Providers.ImapSmtp.Configuration;
using Xunit;

namespace Tapal.UiInteractionTests;

public sealed class Wave32LiquidGlassV2Tests
{
    [AvaloniaFact]
    public async Task SpatialShellV3_ExposesUnifiedChrome_ThemeToggle_WorkspacePopover_MobileOrnament_AndHighContrastFallback()
    {
        await using var fixture = await Wave32UiFixture.CreateAsync();
        var vm = fixture.ViewModel;

        vm.SelectedThemeMode = ThemeMode.Light;
        fixture.Layout();
        Assert.False(vm.IsDarkSurfaceTheme);
        Assert.False(vm.IsCanonicalSolidSurfaceRequired);

        var spatialShell = fixture.FindControl<InnvtSpatialShell>("SpatialShell");
        Assert.Equal("Tapal", spatialShell.AppName);
        Assert.Equal("mail", spatialShell.AppIconId);
        Assert.False(spatialShell.IsSolid);
        Assert.Equal(["inbox", "brief", "clean", "sent"], spatialShell.PrimaryNavItems.Select(item => item.Id).ToArray());
        Assert.Contains(spatialShell.CollectionItems, item => item.Label == "Personal Mail");
        Assert.Contains(WindowTransparencyLevel.AcrylicBlur, fixture.Window.TransparencyLevelHint);
        Assert.Equal(ThemeVariant.Light, fixture.Window.RequestedThemeVariant);

        var lightAccent = Assert.IsAssignableFrom<ISolidColorBrush>(fixture.View.Resources["InnvtAccentBrush"]);
        Assert.Equal(Color.Parse("#B54028"), lightAccent.Color);

        var topClean = fixture.FindControl<Button>("TopCleanButton");
        var themeToggleButton = fixture.FindControl<Button>("QuickThemeToggleButton");
        var topCompose = fixture.FindControl<Button>("TopComposeButton");
        Assert.Contains("subtle", topClean.Classes);
        Assert.Contains("icon-only", themeToggleButton.Classes);
        Assert.Contains("primary", topCompose.Classes);
        Assert.True(topClean.IsVisible);
        Assert.True(themeToggleButton.IsVisible);
        Assert.True(topCompose.IsVisible);

        var sidebarGlass = Assert.Single(spatialShell.GetVisualDescendants().OfType<GlassSurface>(),
            s => s.Classes.Contains("glass-sidebar"));
        Assert.Equal(GlassMaterialMode.FrostedDefault, sidebarGlass.EffectiveMaterialMode);

        themeToggleButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        fixture.Layout();
        Assert.True(vm.IsDarkSurfaceTheme);
        Assert.Equal(ThemeMode.Dark, vm.SelectedThemeMode);
        Assert.Equal(ThemeVariant.Dark, fixture.Window.RequestedThemeVariant);
        var darkAccent = Assert.IsAssignableFrom<ISolidColorBrush>(fixture.View.Resources["InnvtAccentBrush"]);
        Assert.Equal(Color.Parse("#E86043"), darkAccent.Color);
        var darkCanvas = Assert.IsAssignableFrom<ISolidColorBrush>(fixture.View.Resources["InnvtCanvasBrush"]);
        Assert.Equal(Color.Parse("#09090B"), darkCanvas.Color);
        Assert.IsAssignableFrom<ISolidColorBrush>(fixture.View.Resources["TapalBrushLiquidTextSecondary"]);
        Assert.IsAssignableFrom<ISolidColorBrush>(fixture.View.Resources["TapalBrushLiquidAccent"]);

        var retainedExpander = fixture.FindControl<Expander>("RetainedActionResultsExpander");
        Assert.False(retainedExpander.IsVisible);

        var originalStatus = vm.StatusText;
        vm.StatusText = "Context Rail collapsed";
        Assert.Equal("Context Rail collapsed", vm.StatusText);
        Assert.Equal(string.Empty, vm.CalmStatusBarText);
        Assert.False(vm.HasCalmStatusBarText);
        vm.StatusText = originalStatus;

        Assert.True(vm.IsFullInboxEscapeVisible);
        Assert.False(vm.IsShowInboxEscapeNeeded);

        themeToggleButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        fixture.Layout();
        Assert.False(vm.IsDarkSurfaceTheme);
        Assert.Equal(ThemeMode.Light, vm.SelectedThemeMode);
        var lightCanvas = Assert.IsAssignableFrom<ISolidColorBrush>(fixture.View.Resources["InnvtCanvasBrush"]);
        Assert.Equal(Color.Parse("#F5F6FA"), lightCanvas.Color);

        var popoverHost = fixture.FindControl<Border>("ProfileSwitcherPopoverHost");
        Assert.False(popoverHost.IsVisible);
        spatialShell.WorkspaceCommand!.Execute(null);
        fixture.Layout();
        Assert.True(popoverHost.IsVisible);
        var elevatedGlass = Assert.Single(popoverHost.GetVisualDescendants().OfType<GlassSurface>(),
            s => s.IsElevated && s.Classes.Contains("elevated"));
        Assert.True(elevatedGlass.IsElevated);

        spatialShell.WorkspaceCommand!.Execute(null);
        fixture.Layout();
        Assert.False(popoverHost.IsVisible);

        vm.ActivateSpatialNav("clean");
        fixture.Layout();
        Assert.True(vm.IsCleanSection);
        Assert.Equal("clean", spatialShell.ActiveNavId);
        vm.ActivateSpatialNav("inbox");
        fixture.Layout();
        Assert.True(vm.IsInboxSection);
        Assert.Equal("inbox", spatialShell.ActiveNavId);

        fixture.Window.Width = 390;
        fixture.Window.Height = 844;
        fixture.Layout();
        Assert.True(spatialShell.IsCompactLayout);
        var mailRoot = fixture.FindControl<Grid>("MailWorkspaceRoot");
        Assert.Contains("CompactViewport", mailRoot.Classes);
        Assert.False(topClean.IsVisible);
        Assert.False(themeToggleButton.IsVisible);
        var bottomBarGlass = Assert.Single(spatialShell.GetVisualDescendants().OfType<GlassSurface>(),
            s => s.Name == "PART_MobileOrnament" || s.Classes.Contains("spatial-ornament"));
        Assert.True(bottomBarGlass.IsEffectivelyVisible);
        Assert.Equal(GlassMaterialMode.FrostedDefault, bottomBarGlass.EffectiveMaterialMode);

        fixture.Window.Width = 1280;
        fixture.Window.Height = 800;
        vm.SelectedThemeMode = ThemeMode.Dark;
        vm.IsHighContrastEnabled = true;
        fixture.Layout();
        Assert.True(vm.IsCanonicalSolidSurfaceRequired);
        Assert.True(spatialShell.IsSolid);
        Assert.Equal(GlassMaterialMode.SolidReducedTransparency, sidebarGlass.EffectiveMaterialMode);

        vm.IsHighContrastEnabled = false;
        fixture.Layout();
        Assert.False(vm.IsCanonicalSolidSurfaceRequired);
        Assert.False(spatialShell.IsSolid);
        Assert.Equal(GlassMaterialMode.FrostedDefault, sidebarGlass.EffectiveMaterialMode);
    }

    private sealed class Wave32UiFixture : IAsyncDisposable
    {
        private readonly string root;
        private readonly FrostedTestPlatformServices platform;
        private readonly ServiceProvider services;
        public MainWindowViewModel ViewModel { get; }
        public MainWindow View { get; }
        public Window Window { get; }

        private Wave32UiFixture(string root, FrostedTestPlatformServices platform, ServiceProvider services, MainWindowViewModel vm)
        {
            this.root = root;
            this.platform = platform;
            this.services = services;
            ViewModel = vm;
            View = new MainWindow { DataContext = vm };
            Window = new Window { Width = 1280, Height = 800, Content = View };
            InnvtWindowChrome.SetEnableUnifiedChrome(Window, true);
            InnvtWindowChrome.ApplyForMaterial(Window, isSolid: vm.IsCanonicalSolidSurfaceRequired);
            Window.Show();
            Window.Activate();
            Layout();
        }

        public static async Task<Wave32UiFixture> CreateAsync()
        {
            var root = Directory.CreateTempSubdirectory("tapal-wave32-glass-v2-").FullName;
            var innerPlatform = new LocalDevelopmentPlatformServices(root, prefersReducedMotion: false, prefersDarkTheme: false);
            innerPlatform.SetNetworkAvailableForTesting(false);
            var platform = new FrostedTestPlatformServices(innerPlatform);
            var services = AppCompositionRoot.Build(platformServices: platform, liveUiPresentationActor: true);
            var store = services.GetRequiredService<ILocalMailStore>();
            await store.InitializeAsync(CancellationToken.None);

            const string accountId = "w32-work";
            var configuration = services.GetRequiredService<AccountConfigurationStore>();
            var account = new StoredImapSmtpAccount(
                accountId,
                "Personal Mail",
                "jp@tapal.example",
                "custom-imap-smtp",
                "imap.tapal.example",
                993,
                MailTransportSecurity.SslTls,
                "smtp.tapal.example",
                465,
                MailTransportSecurity.SslTls,
                MailAuthenticationKind.AppPassword,
                "jp@tapal.example",
                "secret-w32",
                100,
                true)
            {
                SpecialFolderBaseline = MailSpecialFolderViewPolicy.NewInstall
            };
            await using (var owner = await configuration.AcquireAccountSyncLeaseAsync(accountId, CancellationToken.None))
            using (var provisioning = await configuration.BeginImapProvisioningAsync(account, owner, CancellationToken.None))
            {
                var issued = provisioning.Account;
                await configuration.SaveAsync(issued, CancellationToken.None, owner);
                await store.UpsertAccountAsync(
                    new MailAccount(accountId, issued.DisplayName, issued.EmailAddress, MailProviderKind.ImapSmtp, true)
                    {
                        AccountIncarnationId = issued.AccountIncarnationId
                    },
                    CancellationToken.None);
            }

            await store.UpsertFoldersAsync(
                [
                    new MailFolder("w32-inbox", accountId, "Inbox", WellKnownFolder.Inbox, "INBOX", 3, 1),
                    new MailFolder("w32-sent", accountId, "Sent", WellKnownFolder.Sent, "Sent", 1, 0),
                    new MailFolder("w32-archive", accountId, "Archive", WellKnownFolder.Archive, "Archive", 0, 0)
                ],
                CancellationToken.None);

            var now = DateTimeOffset.UtcNow;
            var m1 = new MailMessageSummary("w32-msg-1", accountId, "w32-inbox", "claire@innvt.example",
                ["jp@tapal.example"], [], "Liquid Glass Gate 2 Review", "Summary ready for inspection.", now, false, false, false, null, "1");
            await store.UpsertMessageAsync(new MailMessage(m1, "Full body for Gate 2 review.", null, [], [], false), null, CancellationToken.None);

            var vm = services.GetRequiredService<MainWindowViewModel>();
            await vm.InitializeAsync();
            await vm.SkipOnboardingCommand.ExecuteAsync(null);
            var fixture = new Wave32UiFixture(root, platform, services, vm);
            await WaitUntilAsync(() => vm.VisibleMessages.Count >= 1 && !vm.IsCanonicalSolidSurfaceRequired);
            fixture.Layout();
            return fixture;
        }

        public T FindControl<T>(string name) where T : Control =>
            Assert.Single(View.GetVisualDescendants().OfType<T>(), c => string.Equals(c.Name, name, StringComparison.Ordinal));

        public void Layout()
        {
            Dispatcher.UIThread.RunJobs();
            Window.UpdateLayout();
        }

        private static async Task WaitUntilAsync(Func<bool> predicate)
        {
            var sw = Stopwatch.StartNew();
            while (!predicate() && sw.Elapsed < TimeSpan.FromSeconds(10))
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(15);
            }
            Assert.True(predicate(), "Timed out waiting for Wave 32 fixture readiness.");
            Dispatcher.UIThread.RunJobs();
        }

        public async ValueTask DisposeAsync()
        {
            Window.Close();
            await ViewModel.DisposeAsync();
            await services.DisposeAsync();
            platform.Dispose();
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { }
        }
    }

    private sealed class FrostedPreferencesSource : ISystemPresentationPreferencesSource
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

    private sealed class FrostedTestPlatformServices(LocalDevelopmentPlatformServices inner)
        : IPlatformServices, IPlatformPresentationPreferences, IDisposable
    {
        private readonly FrostedPreferencesSource preferencesSource = new();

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

        public void Dispose()
        {
            preferencesSource.Dispose();
        }
    }
}
