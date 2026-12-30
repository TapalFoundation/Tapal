// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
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

public sealed class Wave56CompactPolishInteractionTests
{
    [AvaloniaTheory]
    [InlineData(ThemeMode.Dark)]
    [InlineData(ThemeMode.Light)]
    public async Task Compact_390px_renders_full_Tapal_wordmark_and_untruncated_Settings_search_with_return_action(
        ThemeMode themeMode)
    {
        var root = Path.Combine(AppContext.BaseDirectory, ".w56-scratch", $"w56-polish-{themeMode}-{Guid.NewGuid():N}");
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
            await SeedAccountAsync(services, mailStore, $"acct-w56-{themeMode.ToString().ToLowerInvariant()}");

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
            var appNameText = Assert.Single(
                topBar.GetVisualDescendants().OfType<TextBlock>(),
                t => string.Equals(t.Text, "Tapal", StringComparison.Ordinal));
            var composeButton = Assert.Single(shell.GetVisualDescendants().OfType<Button>(), b => b.Name == "TopComposeButton");
            var composeLabel = Assert.Single(shell.GetVisualDescendants().OfType<TextBlock>(), t => t.Name == "TopComposeButtonLabel");
            var compactAskAva = Assert.Single(shell.GetVisualDescendants().OfType<Button>(), b => b.Name == "PART_CompactAskAvaButton");
            var compactSettings = Assert.Single(shell.GetVisualDescendants().OfType<Button>(), b => b.Name == "PART_CompactSettingsButton");

            Assert.True(appNameText.IsVisible);
            Assert.True(appNameText.Bounds.Width >= 34d);
            Assert.DoesNotContain(appNameText.TextLayout.TextLines, static line => line.HasCollapsed);

            Assert.True(composeButton.IsVisible);
            Assert.False(composeLabel.IsVisible);
            Assert.InRange(composeButton.Bounds.Width, 36d, 56d);
            Assert.True(composeButton.Bounds.Height >= 32d);
            Assert.True(compactAskAva.Bounds.Width >= 44d);
            Assert.True(compactAskAva.Bounds.Height >= 44d);
            Assert.True(compactSettings.Bounds.Width >= 44d);
            Assert.True(compactSettings.Bounds.Height >= 44d);

            var composeOrigin = composeButton.TranslatePoint(default, topBar);
            var askAvaOrigin = compactAskAva.TranslatePoint(default, topBar);
            Assert.NotNull(composeOrigin);
            Assert.NotNull(askAvaOrigin);
            Assert.True(composeOrigin!.Value.X + composeButton.Bounds.Width <= askAvaOrigin!.Value.X);

            // Navigate through Ask Ava -> Settings so Return to Origin is visible alongside Clear.
            compactAskAva.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitUntilAsync(() => vm.IsAiInspector, window);
            compactSettings.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitUntilAsync(() =>
                vm.IsSettingsSection &&
                vm.CanReturnFromSettings &&
                mainWindow.GetVisualDescendants().OfType<TextBox>().Any(tb => tb.Name == "SettingsSearchTextBox" && tb.PlaceholderText == "Search settings…" && tb.Bounds.Width >= 240d) &&
                mainWindow.GetVisualDescendants().OfType<Button>().Any(b => b.Name == "SettingsSearchClearButton" && b.Bounds.Width > 0d) &&
                mainWindow.GetVisualDescendants().OfType<Button>().Any(b => b.Name == "SettingsSearchReturnButton" && b.IsVisible && b.Bounds.Width > 0d),
                window);

            var searchCard = Assert.Single(mainWindow.GetVisualDescendants().OfType<Border>(), b => b.Name == "SettingsSearchAndScopesCard");
            var searchBox = Assert.Single(mainWindow.GetVisualDescendants().OfType<TextBox>(), tb => tb.Name == "SettingsSearchTextBox");
            var actionsPanel = Assert.Single(mainWindow.GetVisualDescendants().OfType<WrapPanel>(), wp => wp.Name == "SettingsSearchActionsPanel");
            var clearButton = Assert.Single(mainWindow.GetVisualDescendants().OfType<Button>(), b => b.Name == "SettingsSearchClearButton");
            var returnButton = Assert.Single(mainWindow.GetVisualDescendants().OfType<Button>(), b => b.Name == "SettingsSearchReturnButton");

            Assert.Equal(0, Grid.GetRow(searchBox));
            Assert.Equal(1, Grid.GetRow(actionsPanel));
            Assert.Equal("Search settings…", searchBox.PlaceholderText);
            Assert.True(searchBox.Bounds.Width >= 240d);
            Assert.True(clearButton.IsVisible);
            Assert.True(returnButton.IsVisible);

            var cardOrigin = searchCard.TranslatePoint(default, searchCard);
            var searchOrigin = searchBox.TranslatePoint(default, searchCard);
            var clearOrigin = clearButton.TranslatePoint(default, searchCard);
            var returnOrigin = returnButton.TranslatePoint(default, searchCard);
            Assert.NotNull(cardOrigin);
            Assert.NotNull(searchOrigin);
            Assert.NotNull(clearOrigin);
            Assert.NotNull(returnOrigin);
            Assert.True(searchOrigin!.Value.X >= 0d);
            Assert.True(searchOrigin.Value.X + searchBox.Bounds.Width <= searchCard.Bounds.Width + 0.5d);
            Assert.True(clearOrigin!.Value.X >= 0d);
            Assert.True(clearOrigin.Value.X + clearButton.Bounds.Width <= searchCard.Bounds.Width + 0.5d);
            Assert.True(returnOrigin!.Value.X >= 0d);
            Assert.True(returnOrigin.Value.X + returnButton.Bounds.Width <= searchCard.Bounds.Width + 0.5d);
            Assert.True(clearOrigin.Value.Y >= searchOrigin.Value.Y + searchBox.Bounds.Height);
            Assert.True(returnOrigin.Value.Y >= searchOrigin.Value.Y + searchBox.Bounds.Height);
            var sameRowNonOverlapping = clearOrigin.Value.X + clearButton.Bounds.Width <= returnOrigin.Value.X + 0.5d;
            var wrappedNonOverlapping = clearOrigin.Value.Y + clearButton.Bounds.Height <= returnOrigin.Value.Y + 0.5d;
            Assert.True(sameRowNonOverlapping || wrappedNonOverlapping);

            // Widening back to desktop restores full Compose label and single-row Settings search layout.
            window.Width = 1280;
            window.Height = 800;
            await WaitUntilAsync(() =>
                !shell.IsCompactLayout &&
                composeLabel.IsVisible &&
                Grid.GetRow(actionsPanel) == 0 &&
                Grid.GetColumn(actionsPanel) == 1 &&
                searchBox.PlaceholderText == "Search settings by goal, scope, or keyword…",
                window);

            Assert.False(shell.IsCompactLayout);
            Assert.True(composeLabel.IsVisible);
            Assert.Equal(0, Grid.GetRow(actionsPanel));
            Assert.Equal(1, Grid.GetColumn(actionsPanel));
            Assert.Equal("Search settings by goal, scope, or keyword…", searchBox.PlaceholderText);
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
        Assert.True(condition(), "Timed out waiting for Wave56 compact polish UI condition.");
    }
}
