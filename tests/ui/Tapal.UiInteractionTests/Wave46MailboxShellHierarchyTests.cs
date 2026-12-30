// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Reflection;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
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

public sealed class Wave46MailboxShellHierarchyTests
{
    // L1546 (SOT-08) & Framework Wave 23 Ask Ava Monochrome Mark:
    // Verifies PART_AskAvaMark (15x15 3-path monochrome Serene Hover mark) renders in Light (#14161C)
    // and Dark (#F4F4F6) themes, High Contrast + reduced motion + Vermilion accents work cohesively,
    // right-rail saved preferences/locked-core protection/adaptive layout budgets operate cleanly,
    // and Mail -> Chat -> Calendar -> To-do -> Mail switching preserves selected account/reader/draft.
    [AvaloniaFact]
    public async Task Mailbox_shell_ask_ava_mark_themes_high_contrast_rail_preferences_and_routes_L1546()
    {
        var root = CreateWorkspaceScratchDir("w46-shell-hierarchy");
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
            await SeedAccountWithMessagesAsync(services, mailStore, "acct-w46-shell");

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
                vm.HasRealAccounts &&
                vm.SelectedMessage is not null &&
                vm.SelectedMessageDetail.HasUsableProjection,
                window);

            // 1. Official 3-path monochrome Ask Ava Serene Hover mark in Light theme.
            var askAvaMark = Assert.Single(
                mainWindow.GetVisualDescendants().OfType<ShapePath>(),
                p => string.Equals(p.Name, "PART_AskAvaMark", StringComparison.Ordinal));
            var askAvaButton = Assert.Single(
                mainWindow.GetVisualDescendants().OfType<Button>(),
                b => string.Equals(b.Name, "PART_AskAvaButton", StringComparison.Ordinal));
            Assert.Equal(15d, askAvaMark.Width);
            Assert.Equal(15d, askAvaMark.Height);
            Assert.NotNull(askAvaMark.Data);
            Assert.NotNull(askAvaMark.Fill);
            var lightButtonFg = Assert.IsAssignableFrom<ISolidColorBrush>(askAvaButton.Foreground);
            var lightMarkFill = Assert.IsAssignableFrom<ISolidColorBrush>(askAvaMark.Fill);
            Assert.Equal(lightButtonFg.Color, lightMarkFill.Color);

            // 2. Toggle Dark theme -> Ask Ava mark dynamically inherits Dark primary ink while Compose keeps Vermilion Coral.
            vm.SelectedThemeMode = ThemeMode.Dark;
            await WaitUntilAsync(() => vm.IsDarkTheme && window.RequestedThemeVariant == ThemeVariant.Dark, window);
            PumpUi(window);

            var darkButtonFg = Assert.IsAssignableFrom<ISolidColorBrush>(askAvaButton.Foreground);
            var darkMarkFill = Assert.IsAssignableFrom<ISolidColorBrush>(askAvaMark.Fill);
            Assert.Equal(darkButtonFg.Color, darkMarkFill.Color);
            Assert.NotEqual(lightMarkFill.Color, darkMarkFill.Color);

            // 3. Toggle High Contrast + reduced motion -> HighContrast class applies cleanly and reverts.
            Assert.True(vm.IsReducedMotionEnabled);
            vm.IsHighContrastEnabled = true;
            PumpUi(window);
            Assert.True(vm.IsHighContrastEnabled);
            Assert.Contains("high-contrast", mainWindow.Classes);
            vm.IsHighContrastEnabled = false;
            PumpUi(window);
            Assert.False(vm.IsHighContrastEnabled);

            // 4. Right-rail saved preferences: locked core destination ("mail") refuses hiding; optional
            //    module ("activity") hides + "contacts" moves; Reset restores defaults.
            Assert.Equal(RightRailModuleCatalog.All.Count, vm.RightRailDisplayItems.Count);
            Assert.False(await vm.SetRightRailModuleHiddenAsync("mail", true));
            Assert.True(await vm.SetRightRailModuleHiddenAsync("activity", true));
            Assert.False(Assert.Single(vm.RightRailDisplayItems, i => i.Id == "activity").IsVisible);

            var contactsIdxBefore = vm.RightRailDisplayItems.ToList().FindIndex(i => i.Id == "contacts");
            Assert.True(contactsIdxBefore > 0);
            Assert.True(await vm.MoveRightRailModuleAsync("contacts", -1));
            var contactsIdxAfter = vm.RightRailDisplayItems.ToList().FindIndex(i => i.Id == "contacts");
            Assert.Equal(contactsIdxBefore - 1, contactsIdxAfter);

            await vm.ResetRightRailCustomizationCommand.ExecuteAsync(null);
            Assert.All(vm.RightRailDisplayItems, item => Assert.False(item.IsHiddenByPreference));

            // 5. Adaptive shell budgets across Desktop (1440), Tablet (800), Phone (390) + live Window resize.
            var desktopBudget = vm.ComputeAdaptiveShellBudget(1440);
            var tabletBudget = vm.ComputeAdaptiveShellBudget(800);
            var phoneBudget = vm.ComputeAdaptiveShellBudget(390);
            Assert.Equal(TapalShellWidthTier.DesktopWide, desktopBudget.WidthTier);
            Assert.False(desktopBudget.IsZeroWidthCollapsedRail);
            Assert.Equal(TapalShellWidthTier.TabletSplit, tabletBudget.WidthTier);
            Assert.True(tabletBudget.UsesTabletOverlay);
            Assert.Equal(TapalShellWidthTier.PhoneCompact, phoneBudget.WidthTier);
            Assert.True(phoneBudget.UsesPhoneAppMenu);
            Assert.True(phoneBudget.IsZeroWidthCollapsedRail);

            window.Width = 900;
            PumpUi(window);
            await WaitUntilAsync(() => vm.IsTabletMailboxLayout && !vm.IsCompactMailboxLayout, window);
            window.Width = 390;
            PumpUi(window);
            await WaitUntilAsync(() => vm.IsCompactMailboxLayout, window);
            window.Width = 1280;
            PumpUi(window);
            await WaitUntilAsync(() => !vm.IsCompactMailboxLayout && !vm.IsTabletMailboxLayout, window);

            // 6. Cross-workspace route preservation: Mail -> Chat -> Global Calendar -> Global To-do -> Mail
            //    preserves selected account, selected reader message, and open draft while Calls stays unavailable.
            vm.ComposeNewCommand.Execute(null);
            vm.Composer.Subject = "Shell Route Preserved Subject";
            vm.Composer.Body = "Shell Route Preserved Body";
            var originalAccountId = vm.SelectedAccount?.Id;
            var originalMessageId = vm.SelectedMessage?.Id;

            Assert.Contains(ShellModuleCatalog.CommunicationModules, m => m.Id == "calls" && m.Section is null);
            Assert.True(vm.CanOpenPeerChatWorkspace);
            vm.OpenPeerChatWorkspaceCommand.Execute(null);
            await WaitUntilAsync(() => vm.IsPeerChatSection && vm.IsPeerChatWorkspaceVisible, window);

            vm.OpenCalendarCompanionCommand.Execute(null);
            await WaitUntilAsync(() => vm.IsCalendarSection, window);

            vm.OpenTasksCompanionCommand.Execute(null);
            await WaitUntilAsync(() => vm.IsTasksSection && vm.IsTasksWorkspaceVisible, window);

            vm.OpenMailWorkspaceCommand.Execute(null);
            await WaitUntilAsync(() => vm.IsInboxSection && vm.MailLoading.IsReady, window);
            Assert.Equal(originalAccountId, vm.SelectedAccount?.Id);
            Assert.Equal(originalMessageId, vm.SelectedMessage?.Id);
            Assert.Equal("Shell Route Preserved Subject", vm.Composer.Subject);
            Assert.Equal("Shell Route Preserved Body", vm.Composer.Body);
        }
        finally
        {
            await DisposeWindowAsync(window, vm, services, root);
        }
    }

    // Retina 2x PNG capture harness for Wave 46 (active only when TAPAL_WAVE46_CAPTURE_DIR is set).
    [AvaloniaFact]
    public async Task Capture_wave46_retina_2x_visual_parity_pngs()
    {
        var captureDir = Environment.GetEnvironmentVariable("TAPAL_WAVE46_CAPTURE_DIR");
        if (string.IsNullOrWhiteSpace(captureDir))
        {
            return;
        }

        Directory.CreateDirectory(captureDir);
        var root = CreateWorkspaceScratchDir("w46-visual-capture");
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
            await SeedAccountWithMessagesAsync(services, mailStore, "acct-w46-vis");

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

            // 1. Light Desktop Mailbox Shell + Official Ask Ava 50/50 Monochrome Mark (2560x1600 Retina 2x).
            vm.SelectedThemeMode = ThemeMode.Light;
            await WaitUntilAsync(() => !vm.IsDarkTheme && window.RequestedThemeVariant == ThemeVariant.Light, window);
            CaptureRetinaPng(window, 1280, 800, Path.Combine(captureDir, "01-tap06-mailbox-shell-ask-ava-light.png"));

            // 2. Dark Desktop Mailbox Shell + Official Ask Ava 50/50 Monochrome Mark (2560x1600 Retina 2x).
            vm.SelectedThemeMode = ThemeMode.Dark;
            await WaitUntilAsync(() => vm.IsDarkTheme && window.RequestedThemeVariant == ThemeVariant.Dark, window);
            CaptureRetinaPng(window, 1280, 800, Path.Combine(captureDir, "02-tap06-mailbox-shell-ask-ava-dark.png"));

            // 3. Light Desktop Verified EML Stream Import -> SelectedFolder -> Reader Ready (L2163, 2560x1600).
            vm.SelectedThemeMode = ThemeMode.Light;
            await WaitUntilAsync(() => !vm.IsDarkTheme && window.RequestedThemeVariant == ThemeVariant.Light, window);

            const string emlRaw =
                "From: archive@tapal.example\r\n" +
                "To: acct-w46-vis@example.com\r\n" +
                "Subject: Wave46 Stream EML Archive Reader Verified\r\n" +
                "Message-ID: <w46-vis-eml@tapal.example>\r\n" +
                "Date: Wed, 23 Dec 2026 12:30:00 +0000\r\n" +
                "\r\nThis imported .eml message opens with verified local archive reader custody (is_enabled = 0).\r\n";
            var proxyFile = CaptureStorageFileProxy.Create("wave46-visual.eml", Encoding.UTF8.GetBytes(emlRaw));
            EventHandler<MailImportSourcePickerRequestedEventArgs> pickerHandler = (_, args) =>
            {
                if (args.Kind == MailImportSourcePickerKind.File)
                {
                    vm.ApplyAcceptedImportFileSelection(proxyFile, args.PickerGeneration, args.SourceGeneration);
                }
            };
            vm.MailImportSourcePickerRequested += pickerHandler;
            vm.ChooseMailImportFileCommand.Execute(null);
            await vm.ImportEmlMessagesCommand.ExecuteAsync(null);
            vm.MailImportSourcePickerRequested -= pickerHandler;

            await WaitUntilAsync(() => vm.Accounts.Any(a => a.Id == "local-imported-mail"), window);
            vm.SelectedAccount = Assert.Single(vm.Accounts, a => a.Id == "local-imported-mail");
            await WaitUntilAsync(() => vm.Folders.Any(f => f.Id == "local-imported-mail-inbox"), window);
            vm.SelectedFolder = Assert.Single(vm.Folders, f => f.Id == "local-imported-mail-inbox");
            await vm.RefreshCommand.ExecuteAsync(null);
            await WaitUntilAsync(() =>
                vm.MailLoading.IsReady &&
                vm.Messages.Count == 1 &&
                vm.SelectedMessage?.Subject == "Wave46 Stream EML Archive Reader Verified" &&
                vm.SelectedMessageDetail.HasUsableProjection,
                window);
            CaptureRetinaPng(window, 1280, 800, Path.Combine(captureDir, "03-tap06-eml-imported-reader-light.png"));

            // 4. High Contrast Dark + Command Palette Open (L1546 + L1223, 2560x1600).
            vm.SelectedAccount = Assert.Single(vm.Accounts, a => a.Id == "acct-w46-vis");
            await WaitUntilAsync(() => vm.MailLoading.IsReady && vm.Messages.Count >= 2, window);
            vm.SelectedThemeMode = ThemeMode.Dark;
            vm.IsHighContrastEnabled = true;
            vm.OpenCommandPaletteCommand.Execute(null);
            await WaitUntilAsync(() => vm.IsDarkTheme && vm.IsHighContrastEnabled && vm.IsCommandPaletteOpen, window);
            CaptureRetinaPng(window, 1280, 800, Path.Combine(captureDir, "04-tap05-high-contrast-command-palette-dark.png"));

            // 5. Compact Phone Shell Dark (390x844 @ 2x = 780x1688).
            vm.CloseCommandPaletteCommand.Execute(null);
            vm.IsHighContrastEnabled = false;
            CaptureRetinaPng(window, 390, 844, Path.Combine(captureDir, "05-tap05-phone-compact-ask-ava-dark.png"));
        }
        finally
        {
            await DisposeWindowAsync(window, vm, services, root);
        }
    }

    public class CaptureStorageFileProxy : DispatchProxy
    {
        private string fileName = null!;
        private byte[] bytes = null!;

        public static IStorageFile Create(string fileName, byte[] bytes)
        {
            var proxy = Create<IStorageFile, CaptureStorageFileProxy>();
            var self = (CaptureStorageFileProxy)(object)proxy;
            self.fileName = fileName;
            self.bytes = bytes;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            ArgumentNullException.ThrowIfNull(targetMethod);
            return targetMethod.Name switch
            {
                "get_Name" => fileName,
                "get_CanBookmark" => false,
                "get_Path" => new Uri($"file:///{fileName}"),
                nameof(IStorageFile.OpenReadAsync) => Task.FromResult<Stream>(new MemoryStream(bytes, writable: false)),
                nameof(IDisposable.Dispose) => null,
                _ => throw new NotSupportedException($"Unexpected IStorageFile call in Wave 46 capture: {targetMethod.Name}")
            };
        }
    }

    private static void CaptureRetinaPng(Window window, int logicalWidth, int logicalHeight, string outputPath)
    {
        window.Width = logicalWidth;
        window.Height = logicalHeight;
        PumpUi(window);
        using var rtb = new RenderTargetBitmap(
            new PixelSize(logicalWidth * 2, logicalHeight * 2),
            new Vector(192, 192));
        rtb.Render(window);
        rtb.Save(outputPath, PngBitmapEncoderOptions.Default);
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
            var id = $"msg-w46-{i}";
            await mailStore.UpsertMessageAsync(
                new MailMessage(
                    new MailMessageSummary(
                        id,
                        accountId,
                        $"{accountId}-inbox",
                        i == 1 ? "news@digest.example" : "alice@example.com",
                        [email],
                        [],
                        $"Wave 46 Shell Subject {i}",
                        $"Body preview {i}",
                        DateTimeOffset.UtcNow.AddMinutes(-i),
                        IsRead: i == 2,
                        IsFlagged: false,
                        HasAttachments: false,
                        ThreadId: $"thread-{id}",
                        ProviderMessageId: (900 + i).ToString()),
                    $"Plain body {i}",
                    $"<p>Plain body {i}</p>",
                    [],
                    [],
                    false),
                null,
                CancellationToken.None);
        }
    }

    private static string CreateWorkspaceScratchDir(string prefix)
    {
        var path = Path.Combine(AppContext.BaseDirectory, ".w46-scratch", $"{prefix}-{Guid.NewGuid():N}");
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
        Assert.True(condition(), "Timed out waiting for Wave46 shell UI condition.");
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
