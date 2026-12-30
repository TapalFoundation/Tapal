// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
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

public sealed class Wave54VisualParityTests
{
    /// <summary>
    /// Verifies Tapal v0.5.0 Light &amp; Dark desktop theme switching, message projection,
    /// non-zero shell layout geometry, and Ask Ava 50/50 monochrome mark foreground fidelity.
    /// </summary>
    [AvaloniaFact]
    public async Task Tapal_v050_desktop_light_and_dark_theme_ask_ava_mark_and_layout_parity()
    {
        var root = CreateWorkspaceScratchDir("w54-visual-parity");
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
            await SeedAccountWithMessagesAsync(services, mailStore, "acct-w54-vis");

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

            await WaitUntilAsync(() =>
                vm.MailLoading.IsReady &&
                vm.SelectedMessage is not null &&
                vm.SelectedMessageDetail.HasUsableProjection,
                window);

            var askAvaMark = Assert.Single(
                mainWindow.GetVisualDescendants().OfType<ShapePath>(),
                p => string.Equals(p.Name, "PART_AskAvaMark", StringComparison.Ordinal));
            var askAvaButton = Assert.Single(
                mainWindow.GetVisualDescendants().OfType<Button>(),
                b => string.Equals(b.Name, "PART_AskAvaButton", StringComparison.Ordinal));
            Assert.Equal(15d, askAvaMark.Width);
            Assert.Equal(15d, askAvaMark.Height);
            Assert.NotNull(askAvaMark.Data);

            vm.SelectedThemeMode = ThemeMode.Light;
            await WaitUntilAsync(() => !vm.IsDarkTheme && window.RequestedThemeVariant == ThemeVariant.Light, window);
            PumpUi(window);
            var lightBtnFg = Assert.IsAssignableFrom<ISolidColorBrush>(askAvaButton.Foreground);
            var lightMarkFill = Assert.IsAssignableFrom<ISolidColorBrush>(askAvaMark.Fill);
            Assert.Equal(lightBtnFg.Color, lightMarkFill.Color);
            Assert.Equal(1280d, mainWindow.Bounds.Width);
            Assert.Equal(800d, mainWindow.Bounds.Height);

            vm.SelectedThemeMode = ThemeMode.Dark;
            await WaitUntilAsync(() => vm.IsDarkTheme && window.RequestedThemeVariant == ThemeVariant.Dark, window);
            PumpUi(window);
            var darkBtnFg = Assert.IsAssignableFrom<ISolidColorBrush>(askAvaButton.Foreground);
            var darkMarkFill = Assert.IsAssignableFrom<ISolidColorBrush>(askAvaMark.Fill);
            Assert.Equal(darkBtnFg.Color, darkMarkFill.Color);
            Assert.NotEqual(lightMarkFill.Color, darkMarkFill.Color);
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
                new MailFolder($"{accountId}-inbox", issued.AccountId, "Inbox", Tapal.Core.Domain.WellKnownFolder.Inbox, "INBOX", 2, 1),
                new MailFolder($"{accountId}-all", issued.AccountId, "All Mail", Tapal.Core.Domain.WellKnownFolder.AllMail, "[Gmail]/All Mail", 2, 1)
            ],
            CancellationToken.None);

        for (var i = 1; i <= 2; i++)
        {
            var id = $"msg-w54-{i}";
            await mailStore.UpsertMessageAsync(
                new MailMessage(
                    new MailMessageSummary(
                        id,
                        accountId,
                        $"{accountId}-inbox",
                        i == 1 ? "news@digest.example" : "alice@example.com",
                        [email],
                        [],
                        $"Tapal v0.5.0 Frosted Shell & Ask Ava Parity {i}",
                        $"Body preview {i}",
                        DateTimeOffset.UtcNow.AddMinutes(-i),
                        IsRead: i == 2,
                        IsFlagged: false,
                        HasAttachments: false,
                        ThreadId: $"thread-{id}",
                        ProviderMessageId: (950 + i).ToString()),
                    $"Plain body {i}\n\nVerified offline local-first Tapal v0.5.0 shell & Ask Ava mark parity.",
                    $"<p>Plain body {i}</p><p>Verified offline local-first Tapal v0.5.0 shell &amp; Ask Ava mark parity.</p>",
                    [],
                    [],
                    false),
                null,
                CancellationToken.None);
        }
    }

    private static string CreateWorkspaceScratchDir(string prefix)
    {
        var path = Path.Combine(AppContext.BaseDirectory, ".w54-scratch", $"{prefix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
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
        Assert.True(condition(), "Timed out waiting for Wave54 shell UI condition.");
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
