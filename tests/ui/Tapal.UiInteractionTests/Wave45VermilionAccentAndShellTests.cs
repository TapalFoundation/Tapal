// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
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

namespace Tapal.UiInteractionTests;

public sealed class Wave45VermilionAccentAndShellTests
{
    [AvaloniaFact]
    public async Task Dark_and_light_themes_render_vermilion_accent_on_compose_button_and_spatial_shell()
    {
        var root = Path.Combine(Path.GetTempPath(), $"tapal-w45-vermilion-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var platform = new LocalDevelopmentPlatformServices(root, prefersReducedMotion: true, prefersDarkTheme: false);
        ServiceProvider? services = null;
        MainWindowViewModel? vm = null;
        Window? window = null;

        try
        {
            services = AppCompositionRoot.Build(
                root,
                prefersReducedMotion: true,
                prefersDarkTheme: false,
                platformServices: platform,
                liveUiPresentationActor: true);

            var mailStore = services.GetRequiredService<ILocalMailStore>();
            await mailStore.InitializeAsync(CancellationToken.None);
            await SeedAccountWithMessagesAsync(services, mailStore, "acct-w45-vermilion");

            vm = services.GetRequiredService<MainWindowViewModel>();
            await vm.InitializeAsync();
            await vm.SkipOnboardingCommand.ExecuteAsync(null);
            vm.OpenMailWorkspaceCommand.Execute(null);

            var mainWindow = new MainWindow { DataContext = vm };
            window = new Window
            {
                Width = 1280,
                Height = 800,
                Content = mainWindow
            };
            window.Show();
            window.Activate();
            PumpUi(window);

            await WaitUntilAsync(() => vm.MailLoading.IsReady && vm.HasRealAccounts, window);

            var composeButton = mainWindow.GetVisualDescendants()
                .OfType<Button>()
                .First(b => b.Name == "TopComposeButton");
            var spatialShell = mainWindow.GetVisualDescendants()
                .OfType<InnvtSpatialShell>()
                .First();
            var composeText = composeButton.GetVisualDescendants()
                .OfType<TextBlock>()
                .First(t => string.Equals(t.Text, "Compose", StringComparison.Ordinal));

            // 1. Light theme must resolve #B54028 (Vermilion Rust) and #FFFFFF OnAccent.
            Assert.False(vm.IsDarkTheme);
            Assert.Equal(ThemeVariant.Light, window.RequestedThemeVariant);
            var lightBg = Assert.IsAssignableFrom<ISolidColorBrush>(composeButton.Background);
            Assert.Equal(Color.Parse("#B54028"), lightBg.Color);
            var lightFg = Assert.IsAssignableFrom<ISolidColorBrush>(composeText.Foreground);
            Assert.Equal(Color.Parse("#FFFFFF"), lightFg.Color);
            var lightResolvedAccent = Assert.IsAssignableFrom<ISolidColorBrush>(
                spatialShell.Resources["InnvtSpatialResolvedAccentBrush"]);
            Assert.Equal(Color.Parse("#B54028"), lightResolvedAccent.Color);

            // 2. Toggle directly to Dark theme: Vermilion Coral #E86043 + #FFFFFF must flow into both
            // TopComposeButton and InnvtSpatialShell without falling back to neutral slate/white.
            vm.SelectedThemeMode = ThemeMode.Dark;
            PumpUi(window);
            await WaitUntilAsync(() => vm.IsDarkTheme && window.RequestedThemeVariant == ThemeVariant.Dark, window);
            PumpUi(window);

            var darkBg = Assert.IsAssignableFrom<ISolidColorBrush>(composeButton.Background);
            Assert.Equal(Color.Parse("#E86043"), darkBg.Color);
            var darkFg = Assert.IsAssignableFrom<ISolidColorBrush>(composeText.Foreground);
            Assert.Equal(Color.Parse("#FFFFFF"), darkFg.Color);
            var darkResolvedAccent = Assert.IsAssignableFrom<ISolidColorBrush>(
                spatialShell.Resources["InnvtSpatialResolvedAccentBrush"]);
            Assert.Equal(Color.Parse("#E86043"), darkResolvedAccent.Color);
            var darkResolvedOnAccent = Assert.IsAssignableFrom<ISolidColorBrush>(
                spatialShell.Resources["InnvtSpatialResolvedOnAccentBrush"]);
            Assert.Equal(Color.Parse("#FFFFFF"), darkResolvedOnAccent.Color);

            // 3. Switch to System mode with platform PrefersDarkTheme=false -> restores Light #B54028 cleanly.
            platform.SetPrefersDarkThemeForTesting(false);
            vm.SelectedThemeMode = ThemeMode.System;
            PumpUi(window);
            await WaitUntilAsync(() => !vm.IsDarkTheme && window.RequestedThemeVariant == ThemeVariant.Light, window);
            PumpUi(window);

            var restoredLightBg = Assert.IsAssignableFrom<ISolidColorBrush>(composeButton.Background);
            Assert.Equal(Color.Parse("#B54028"), restoredLightBg.Color);
        }
        finally
        {
            await DisposeWindowAsync(window, vm, services, root);
        }
    }

    // Requirements L1549 (TAPAL-APP-HOST-CATALOG-END-08), L1553 (SOT-12), and L2921 (TAPAL-APP-RAIL-GLOBAL-TODO-END-16).
    [AvaloniaFact]
    public async Task Responsive_viewports_global_todo_and_companion_panels_preserve_routes_and_accessibility()
    {
        var root = Path.Combine(Path.GetTempPath(), $"tapal-w45-shell-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var platform = new LocalDevelopmentPlatformServices(root, prefersReducedMotion: true, prefersDarkTheme: true);
        ServiceProvider? services = null;
        MainWindowViewModel? vm = null;
        Window? window = null;

        try
        {
            services = AppCompositionRoot.Build(
                root,
                prefersReducedMotion: true,
                prefersDarkTheme: true,
                platformServices: platform,
                liveUiPresentationActor: true);

            var mailStore = services.GetRequiredService<ILocalMailStore>();
            await mailStore.InitializeAsync(CancellationToken.None);
            await SeedAccountWithMessagesAsync(services, mailStore, "acct-w45-shell");

            vm = services.GetRequiredService<MainWindowViewModel>();
            await vm.InitializeAsync();
            await vm.SkipOnboardingCommand.ExecuteAsync(null);
            vm.SelectedThemeMode = ThemeMode.Dark;
            vm.OpenMailWorkspaceCommand.Execute(null);

            var mainWindow = new MainWindow { DataContext = vm };
            window = new Window
            {
                Width = 1280,
                Height = 800,
                Content = mainWindow
            };
            window.Show();
            window.Activate();
            PumpUi(window);

            await WaitUntilAsync(() => vm.MailLoading.IsReady && vm.IsDarkTheme, window);

            // Desktop Dark startup also renders Vermilion Coral #E86043 directly.
            var composeButton = mainWindow.GetVisualDescendants()
                .OfType<Button>()
                .First(b => b.Name == "TopComposeButton");
            Assert.Equal(
                Color.Parse("#E86043"),
                Assert.IsAssignableFrom<ISolidColorBrush>(composeButton.Background).Color);

            // Desktop -> Global To-Do workspace (L2921): no automatic quick-add focus, accessible workspace preserved.
            Assert.True(vm.CanOpenTasksWorkspace);
            vm.OpenTasksCompanionCommand.Execute(null);
            await WaitUntilAsync(() => vm.IsTasksSection && vm.IsTasksWorkspaceVisible, window);
            PumpUi(window);
            Assert.False(vm.IsLocalTaskEditorOpen);

            // Companion panels across Desktop, Tablet (900px), and Phone (390px) viewports (L1549 & L1553).
            vm.OpenCalendarCompanionCommand.Execute(null);
            await WaitUntilAsync(() => vm.IsCalendarSection, window);
            vm.OpenCleaningWorkspaceCommand.Execute(null);
            await WaitUntilAsync(() => vm.IsCleanSection, window);
            vm.OpenProvidersWorkspaceCommand.Execute(null);
            await WaitUntilAsync(() => vm.IsProvidersSection, window);
            vm.OpenAuditWorkspaceCommand.Execute(null);
            await WaitUntilAsync(() => vm.IsAuditSection, window);
            vm.OpenSettingsWorkspaceCommand.Execute(null);
            await WaitUntilAsync(() => vm.IsSettingsSection, window);

            // Return to Mail and verify Desktop -> Tablet -> Phone layout policy flags.
            vm.OpenMailWorkspaceCommand.Execute(null);
            await WaitUntilAsync(() => vm.IsInboxSection && vm.MailLoading.IsReady, window);

            Assert.False(vm.IsTabletMailboxLayout);
            Assert.False(vm.IsCompactMailboxLayout);

            window.Width = 900;
            PumpUi(window);
            await WaitUntilAsync(() => vm.IsTabletMailboxLayout && !vm.IsCompactMailboxLayout, window);

            window.Width = 390;
            PumpUi(window);
            await WaitUntilAsync(() => vm.IsCompactMailboxLayout, window);

            // Global To-Do on compact phone layout preserves scrollable container and non-auto-focused editor.
            vm.OpenTasksCompanionCommand.Execute(null);
            await WaitUntilAsync(() => vm.IsTasksSection, window);
            PumpUi(window);
            Assert.False(vm.IsLocalTaskEditorOpen);

            // Return to Desktop width cleanly and return to Mail.
            window.Width = 1280;
            vm.OpenMailWorkspaceCommand.Execute(null);
            await WaitUntilAsync(() => vm.IsInboxSection && !vm.IsCompactMailboxLayout && !vm.IsTabletMailboxLayout, window);
        }
        finally
        {
            await DisposeWindowAsync(window, vm, services, root);
        }
    }

    private static async Task SeedAccountWithMessagesAsync(
        ServiceProvider services,
        ILocalMailStore mailStore,
        string accountId)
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
            SpecialFolderBaseline = MailSpecialFolderViewPolicy.NewInstall
        };
        using var provisioning = await config.BeginImapProvisioningAsync(draft, owner, CancellationToken.None);
        var issued = provisioning.Account;
        await config.SaveAsync(issued, CancellationToken.None, owner);
        await mailStore.UpsertAccountAsync(
            new MailAccount(issued.AccountId, issued.DisplayName, issued.EmailAddress, MailProviderKind.ImapSmtp, true)
            {
                AccountIncarnationId = issued.AccountIncarnationId
            },
            CancellationToken.None);
        await mailStore.UpsertFoldersAsync(
            [
                new MailFolder($"{accountId}-inbox", issued.AccountId, "Inbox", WellKnownFolder.Inbox, "INBOX", 2, 1),
                new MailFolder($"{accountId}-all", issued.AccountId, "All Mail", WellKnownFolder.AllMail, "[Gmail]/All Mail", 2, 1)
            ],
            CancellationToken.None);

        for (var i = 1; i <= 2; i++)
        {
            var id = $"msg-w45-{i}";
            await mailStore.UpsertMessageAsync(
                new MailMessage(
                    new MailMessageSummary(
                        id,
                        accountId,
                        $"{accountId}-inbox",
                        i == 1 ? "news@digest.example" : "alice@example.com",
                        [email],
                        [],
                        $"Wave 45 Subject {i}",
                        $"Body preview {i}",
                        DateTimeOffset.UtcNow.AddMinutes(-i),
                        IsRead: i == 2,
                        IsFlagged: false,
                        HasAttachments: false,
                        ThreadId: $"thread-{id}",
                        ProviderMessageId: (800 + i).ToString()),
                    $"Plain body {i}",
                    $"<p>Plain body {i}</p>",
                    [],
                    [],
                    false),
                null,
                CancellationToken.None);
        }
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
            {
                return;
            }

            await Task.Delay(20);
        }

        PumpUi(window);
        Assert.True(condition(), "Timed out waiting for Wave45 shell UI condition.");
    }

    private static async Task DisposeWindowAsync(
        Window? window,
        MainWindowViewModel? vm,
        ServiceProvider? services,
        string root)
    {
        window?.Close();
        if (vm is not null)
        {
            await vm.DisposeAsync();
        }

        if (services is not null)
        {
            await services.DisposeAsync();
        }

        if (Directory.Exists(root))
        {
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch
            {
            }
        }
    }
}
