// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Innvt.Framework.Avalonia.Controls;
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
using ShapePath = Avalonia.Controls.Shapes.Path;

namespace Tapal.UiInteractionTests;

public sealed class Wave55CompactMobileShellInteractionTests
{
    [AvaloniaTheory]
    [InlineData(ThemeMode.Dark)]
    [InlineData(ThemeMode.Light)]
    public async Task MainWindow_portrait_compact_header_exposes_44pt_AskAva_and_Settings_and_hands_back_to_sidebar_at_desktop_width(
        ThemeMode themeMode)
    {
        var root = Path.Combine(AppContext.BaseDirectory, ".w55-scratch", $"w55-compact-{themeMode}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var platform = new LocalDevelopmentPlatformServices(root, prefersReducedMotion: true, prefersDarkTheme: themeMode == ThemeMode.Dark);
        ServiceProvider? services = null;
        MainWindowViewModel? vm = null;
        Window? window = null;

        try
        {
            services = AppCompositionRoot.Build(
                root,
                prefersReducedMotion: true,
                prefersDarkTheme: themeMode == ThemeMode.Dark,
                platformServices: platform,
                liveUiPresentationActor: true);

            var mailStore = services.GetRequiredService<ILocalMailStore>();
            await mailStore.InitializeAsync(CancellationToken.None);
            await SeedAccountAsync(services, mailStore, $"acct-w55-{themeMode.ToString().ToLowerInvariant()}");

            vm = services.GetRequiredService<MainWindowViewModel>();
            await vm.InitializeAsync();
            await vm.SkipOnboardingCommand.ExecuteAsync(null);
            vm.OpenMailWorkspaceCommand.Execute(null);
            vm.SelectedThemeMode = themeMode;

            var mainWindow = new MainWindow { DataContext = vm };
            window = new Window
            {
                Width = 390,
                Height = 844,
                Content = mainWindow,
            };
            window.Show();
            window.Activate();
            PumpUi(window);

            await WaitUntilAsync(() =>
                vm.MailLoading.IsReady &&
                vm.SelectedThemeMode == themeMode &&
                mainWindow.GetVisualDescendants().OfType<InnvtSpatialShell>().Any(s => s.IsCompactLayout),
                window);

            var shell = Assert.Single(mainWindow.GetVisualDescendants().OfType<InnvtSpatialShell>());
            var topBar = Assert.Single(shell.GetVisualDescendants().OfType<Border>(), b => b.Name == "PART_TopBar");
            var sidebar = Assert.Single(shell.GetVisualDescendants().OfType<GlassSurface>(), s => s.Name == "PART_SidebarSurface");
            var compactPanel = Assert.Single(shell.GetVisualDescendants().OfType<StackPanel>(), p => p.Name == "PART_CompactActionsPanel");
            var compactAskAva = Assert.Single(shell.GetVisualDescendants().OfType<Button>(), b => b.Name == "PART_CompactAskAvaButton");
            var compactSettings = Assert.Single(shell.GetVisualDescendants().OfType<Button>(), b => b.Name == "PART_CompactSettingsButton");
            var compactAskAvaMark = Assert.Single(shell.GetVisualDescendants().OfType<ShapePath>(), p => p.Name == "PART_CompactAskAvaMark");
            var compactSettingsIcon = Assert.Single(shell.GetVisualDescendants().OfType<IconView>(), i => i.Name == "PART_CompactSettingsIcon");
            var zone3AskAva = Assert.Single(shell.GetVisualDescendants().OfType<Button>(), b => b.Name == "PART_AskAvaButton");
            var zone3Settings = Assert.Single(shell.GetVisualDescendants().OfType<Button>(), b => b.Name == "PART_SettingsButton");

            Assert.True(shell.IsCompactLayout);
            Assert.False(sidebar.IsVisible);
            Assert.True(compactPanel.IsVisible);
            Assert.True(compactAskAva.IsVisible);
            Assert.True(compactSettings.IsVisible);
            Assert.Equal("Ask Ava", AutomationProperties.GetName(compactAskAva));
            Assert.Equal("Settings", AutomationProperties.GetName(compactSettings));
            Assert.True(compactAskAva.Bounds.Width >= 44d);
            Assert.True(compactAskAva.Bounds.Height >= 44d);
            Assert.True(compactSettings.Bounds.Width >= 44d);
            Assert.True(compactSettings.Bounds.Height >= 44d);

            var askAvaPos = compactAskAva.TranslatePoint(default, topBar);
            var settingsPos = compactSettings.TranslatePoint(default, topBar);
            Assert.NotNull(askAvaPos);
            Assert.NotNull(settingsPos);
            Assert.True(askAvaPos!.Value.X >= 0d);
            Assert.True(askAvaPos.Value.X + compactAskAva.Bounds.Width <= settingsPos!.Value.X);
            Assert.True(settingsPos.Value.X + compactSettings.Bounds.Width <= topBar.Bounds.Width);

            var expectedThemeVariant = themeMode == ThemeMode.Dark ? ThemeVariant.Dark : ThemeVariant.Light;
            await WaitUntilAsync(() => window.RequestedThemeVariant == expectedThemeVariant, window);
            var askAvaFg = Assert.IsAssignableFrom<ISolidColorBrush>(compactAskAva.Foreground);
            var askAvaFill = Assert.IsAssignableFrom<ISolidColorBrush>(compactAskAvaMark.Fill);
            Assert.Equal(askAvaFg.Color, askAvaFill.Color);
            Assert.Equal("settings", compactSettingsIcon.IconId);
            Assert.True(compactSettingsIcon.IsResolved);

            // Invoking portrait triggers opens Ask Ava companion and Settings workspace cleanly
            // while highlighting only the active utility destination (Wave 25B).
            var mailboxWorkspace = Assert.Single(mainWindow.GetVisualDescendants().OfType<Grid>(), g => g.Name == "MailboxWorkspace");
            Assert.Equal(1d, mailboxWorkspace.Opacity);
            Assert.True(mailboxWorkspace.IsHitTestVisible);

            compactAskAva.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var companionInspector = Assert.Single(mainWindow.GetVisualDescendants().OfType<DeferredContentControl>(), c => c.Name == "CompanionInspectorPane");
            await WaitUntilAsync(() =>
                vm.IsAiInspector &&
                compactAskAva.Classes.Contains("active") &&
                companionInspector.IsVisible &&
                companionInspector.Bounds.Width >= 280d &&
                mailboxWorkspace.Opacity == 0d,
                window);
            Assert.True(vm.IsAiInspector);
            Assert.True(shell.IsAskAvaActive);
            Assert.Equal(0, Grid.GetColumn(companionInspector));
            Assert.True(companionInspector.Bounds.Width >= 280d);
            Assert.Equal(0d, mailboxWorkspace.Opacity);
            Assert.False(mailboxWorkspace.IsHitTestVisible);
            Assert.All(shell.PrimaryNavItems, item => Assert.False(item.IsActive));

            compactSettings.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitUntilAsync(() =>
                vm.IsSettingsSection &&
                compactSettings.Classes.Contains("active") &&
                mainWindow.GetVisualDescendants().OfType<Border>().Any(b => b.Name == "SettingsSectionPane" && b.IsVisible && b.Bounds.Width >= 280d),
                window);
            var settingsWorkspace = Assert.Single(mainWindow.GetVisualDescendants().OfType<Grid>(), g => g.Name == "SettingsWorkspace");
            var settingsNavPane = Assert.Single(mainWindow.GetVisualDescendants().OfType<Border>(), b => b.Name == "SettingsNavigationPane");
            var settingsSectionPane = Assert.Single(mainWindow.GetVisualDescendants().OfType<Border>(), b => b.Name == "SettingsSectionPane");
            Assert.True(vm.IsSettingsSection);
            Assert.True(shell.IsSettingsActive);
            Assert.False(shell.IsAskAvaActive);
            Assert.Contains("CompactViewport", settingsWorkspace.Classes);
            Assert.True(settingsNavPane.IsVisible);
            Assert.True(settingsSectionPane.IsVisible);
            Assert.True(settingsSectionPane.Bounds.Width >= 280d);
            Assert.All(shell.PrimaryNavItems, item => Assert.False(item.IsActive));
            Assert.DoesNotContain("active", compactAskAva.Classes);

            // Widening back to desktop >= 680pt restores Zone 3 sidebar ownership, keeps Settings highlighted,
            // restores CompanionInspectorPane desktop column placement, and hides compact triggers without duplication.
            window.Width = 1280;
            window.Height = 800;
            await WaitUntilAsync(() => !shell.IsCompactLayout && sidebar.IsVisible && Grid.GetColumn(companionInspector) == 1, window);
            PumpUi(window);

            Assert.False(shell.IsCompactLayout);
            Assert.Equal(1, Grid.GetColumn(companionInspector));
            Assert.True(sidebar.IsVisible);
            Assert.True(zone3AskAva.IsVisible);
            Assert.True(zone3Settings.IsVisible);
            Assert.Contains("active", zone3Settings.Classes);
            Assert.False(compactPanel.IsVisible);
            Assert.False(compactAskAva.IsVisible);
            Assert.False(compactSettings.IsVisible);

            // Returning to Mail restores MailboxWorkspace opacity and hit-testing cleanly.
            vm.OpenMailWorkspaceCommand.Execute(null);
            await WaitUntilAsync(() =>
                vm.IsInboxMailLayoutVisible &&
                mainWindow.GetVisualDescendants().OfType<Grid>().Any(g => g.Name == "MailboxWorkspace" && g.Opacity == 1d && g.IsHitTestVisible),
                window);
            var restoredMailbox = Assert.Single(mainWindow.GetVisualDescendants().OfType<Grid>(), g => g.Name == "MailboxWorkspace");
            Assert.Equal(1d, restoredMailbox.Opacity);
            Assert.True(restoredMailbox.IsHitTestVisible);
        }
        finally
        {
            window?.Close();
            if (vm is not null)
                await vm.DisposeAsync();
            if (services is not null)
                await services.DisposeAsync();
            if (Directory.Exists(root))
            {
                try { Directory.Delete(root, recursive: true); } catch { }
            }
        }
    }

    private static async Task SeedAccountAsync(ServiceProvider services, ILocalMailStore mailStore, string accountId)
    {
        var config = services.GetRequiredService<AccountConfigurationStore>();
        var email = $"{accountId}@example.com";
        await using var owner = await config.AcquireAccountSyncLeaseAsync(accountId, CancellationToken.None);
        var identity = new MailIdentity($"{accountId}:primary", accountId, email, accountId, null);
        var draft = new StoredImapSmtpAccount(
            accountId,
            accountId,
            email,
            "custom-imap-smtp",
            "imap.example.test",
            993,
            MailTransportSecurity.SslTls,
            "smtp.example.test",
            465,
            MailTransportSecurity.SslTls,
            MailAuthenticationKind.BasicPassword,
            email,
            $"secret-{accountId}",
            100,
            true)
        {
            Identities = [identity],
            SpecialFolderBaseline = MailSpecialFolderViewPolicy.NewInstall,
        };
        using var provisioning = await config.BeginImapProvisioningAsync(draft, owner, CancellationToken.None);
        var issued = provisioning.Account;
        await config.SaveAsync(issued, CancellationToken.None, owner);
        await mailStore.UpsertAccountAsync(
            new MailAccount(issued.AccountId, issued.DisplayName, issued.EmailAddress, MailProviderKind.ImapSmtp, true)
            {
                AccountIncarnationId = issued.AccountIncarnationId,
            },
            CancellationToken.None);
        await mailStore.UpsertFoldersAsync(
            [new MailFolder($"{accountId}-inbox", issued.AccountId, "Inbox", Tapal.Core.Domain.WellKnownFolder.Inbox, "INBOX", 0, 0)],
            CancellationToken.None);
    }

    private static void PumpUi(Window window)
    {
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
    }

    private static async Task WaitUntilAsync(Func<bool> condition, Window window)
    {
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(10);
        while (DateTimeOffset.UtcNow < deadline)
        {
            PumpUi(window);
            if (condition())
                return;
            await Task.Delay(20);
        }

        PumpUi(window);
        Assert.True(condition(), "Timed out waiting for Wave55 compact mobile shell condition.");
    }
}
