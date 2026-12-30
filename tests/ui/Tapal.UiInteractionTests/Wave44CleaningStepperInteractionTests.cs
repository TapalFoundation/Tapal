// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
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

namespace Tapal.UiInteractionTests;

public sealed class Wave44CleaningStepperInteractionTests
{
    [AvaloniaFact]
    public async Task Cleaning_workspace_stepper_renders_five_unbroken_single_line_cards_in_light_theme() =>
        await VerifyCleaningStepperAsync(prefersDarkTheme: false);

    [AvaloniaFact]
    public async Task Cleaning_workspace_stepper_renders_five_unbroken_single_line_cards_in_dark_theme() =>
        await VerifyCleaningStepperAsync(prefersDarkTheme: true);

    // Requirement L3295:
    // Live CMP-002 inbox mode switches, Show All Mail scope switch, and Return preserve
    // selection, search/filter state, MailLoading readiness, and viewport/focus behavior.
    [AvaloniaFact]
    public async Task Cmp002_inbox_mode_and_show_all_mail_return_preserve_selection_filters_and_viewport_focus_L3295()
    {
        var root = Path.Combine(Path.GetTempPath(), $"tapal-w44-cmp002-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var platform = new LocalDevelopmentPlatformServices(root, false, false);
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
            await SeedAccountWithMessagesAsync(services, mailStore, "acct-w44-cmp002");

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

            await WaitUntilAsync(
                () => vm.MailLoading.IsReady && vm.IsMailListInteractionEnabled && vm.VisibleMessages.Count >= 3 && vm.CanOpenAllMailScope,
                window);

            // Filter + select msg-2 before mode switch and All Mail escape.
            vm.VisibleSelectedMessage = Assert.Single(vm.VisibleMessages, m => m.Id == "msg-cmp-2");
            PumpUi(window);

            var messageList = Assert.Single(
                mainWindow.GetVisualDescendants().OfType<ListBox>(),
                box => box.Name == "ConversationMessageList" && box.IsEffectivelyVisible);
            messageList.ScrollIntoView(vm.VisibleSelectedMessage!);
            ListBoxItem? selectedRowContainer = null;
            await WaitUntilAsync(() =>
            {
                messageList.UpdateLayout();
                var idx = vm.VisibleMessages
                    .Select((item, index) => (item, index))
                    .FirstOrDefault(pair => ReferenceEquals(pair.item, vm.VisibleSelectedMessage)).index;
                selectedRowContainer = idx >= 0
                    ? (messageList.ContainerFromItem(vm.VisibleSelectedMessage!) ?? messageList.ContainerFromIndex(idx)) as ListBoxItem
                    : null;
                return selectedRowContainer is not null &&
                       selectedRowContainer.IsEffectivelyVisible &&
                       selectedRowContainer.IsEffectivelyEnabled;
            }, window);
            Assert.True(selectedRowContainer!.Focus(),
                $"Focus failed (Focusable={selectedRowContainer.Focusable}, Enabled={selectedRowContainer.IsEffectivelyEnabled}, Visible={selectedRowContainer.IsEffectivelyVisible}, ListEnabled={messageList.IsEffectivelyEnabled}, MailListEnabled={vm.IsMailListInteractionEnabled}, WindowVisible={window.IsVisible}, WindowActive={window.IsActive}, Attached={TopLevel.GetTopLevel(selectedRowContainer) is not null}).");
            PumpUi(window);

            await vm.SetInboxModeCommand.ExecuteAsync("Focus");
            await WaitUntilAsync(() => vm.IsFocusInboxMode && vm.MailLoading.IsReady, window);
            PumpUi(window);
            Assert.Equal("msg-cmp-2", vm.VisibleSelectedMessage?.Id);

            vm.SearchText = "Roadmap";
            await vm.RefreshCommand.ExecuteAsync(null);
            await WaitUntilAsync(() => vm.MailLoading.IsReady && vm.VisibleMessages.Count == 1, window);

            await vm.ShowAllMailCommand.ExecuteAsync(null);
            await WaitUntilAsync(
                () => vm.IsAllMailScopeSelected && vm.CanRestorePreviousMailView && vm.MailLoading.IsReady && vm.IsMailListInteractionEnabled,
                window);
            PumpUi(window);
            Assert.Equal(string.Empty, vm.SearchText);
            Assert.True(messageList.IsEffectivelyVisible);

            await vm.RestorePreviousMailViewCommand.ExecuteAsync(null);
            await WaitUntilAsync(
                () => !vm.IsAllMailScopeSelected && !vm.CanRestorePreviousMailView && vm.MailLoading.IsReady && vm.IsMailListInteractionEnabled,
                window);
            PumpUi(window);
            Assert.Equal("Roadmap", vm.SearchText);
            Assert.True(messageList.IsEffectivelyVisible);
        }
        finally
        {
            await DisposeWindowAsync(window, vm, services, root);
        }
    }

    private static async Task VerifyCleaningStepperAsync(bool prefersDarkTheme)
    {
        var root = Path.Combine(Path.GetTempPath(), $"tapal-w44-stepper-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var platform = new LocalDevelopmentPlatformServices(root, false, false);
        ServiceProvider? services = null;
        MainWindowViewModel? vm = null;
        Window? window = null;

        try
        {
            services = AppCompositionRoot.Build(
                root,
                prefersReducedMotion: true,
                prefersDarkTheme: prefersDarkTheme,
                platformServices: platform,
                liveUiPresentationActor: true);

            var mailStore = services.GetRequiredService<ILocalMailStore>();
            await mailStore.InitializeAsync(CancellationToken.None);
            await SeedAccountWithMessagesAsync(services, mailStore, "acct-w44-clean");

            vm = services.GetRequiredService<MainWindowViewModel>();
            await vm.InitializeAsync();
            await vm.SkipOnboardingCommand.ExecuteAsync(null);
            vm.OpenCleaningWorkspaceCommand.Execute(null);
            await vm.ToggleCleaningOverviewDetailsCommand.ExecuteAsync(null);

            var mainWindow = new MainWindow { DataContext = vm };
            window = new Window
            {
                Width = 1280,
                Height = 800,
                RequestedThemeVariant = prefersDarkTheme ? ThemeVariant.Dark : ThemeVariant.Light,
                Content = mainWindow
            };
            window.Show();
            PumpUi(window);

            Grid? cleaningWorkspace = null;
            await WaitUntilAsync(() =>
            {
                cleaningWorkspace = mainWindow.GetVisualDescendants()
                    .OfType<Grid>()
                    .FirstOrDefault(g => g.Name == "CleaningWorkspace" && g.IsEffectivelyVisible);
                return cleaningWorkspace is not null &&
                       mainWindow.GetVisualDescendants()
                           .OfType<Border>()
                           .Count(b => b.Classes.Contains("CleaningCockpitStage") && b.IsEffectivelyVisible) == 5;
            }, window);

            Assert.NotNull(cleaningWorkspace);
            var cards = cleaningWorkspace!.GetVisualDescendants()
                .OfType<Border>()
                .Where(b => b.Classes.Contains("CleaningCockpitStage") && b.IsEffectivelyVisible)
                .ToArray();
            Assert.Equal(5, cards.Length);

            string[] expectedTitles = ["Scan", "Review", "Approve", "Apply", "Recover"];
            for (var index = 0; index < cards.Length; index++)
            {
                var card = cards[index];
                Assert.True(card.Bounds.Width >= 250,
                    $"Cleaning card {index} width {card.Bounds.Width} is too narrow to prevent awkward wrapping.");

                var titleBlock = Assert.Single(
                    card.GetVisualDescendants().OfType<TextBlock>(),
                    tb => tb.Classes.Contains("CleaningCockpitStageTitle") && tb.IsEffectivelyVisible);
                Assert.Equal(expectedTitles[index], titleBlock.Text);
                Assert.True(titleBlock.Bounds.Height <= 24,
                    $"Cleaning card {index} title '{titleBlock.Text}' wrapped unexpectedly to height {titleBlock.Bounds.Height}.");

                var stateBlock = card.GetVisualDescendants()
                    .OfType<TextBlock>()
                    .FirstOrDefault(tb => tb.Classes.Contains("CleaningCockpitStageState") && tb.IsEffectivelyVisible);
                if (stateBlock is not null)
                {
                    var titleRight = titleBlock.TranslatePoint(new Point(titleBlock.Bounds.Width, 0), card)!.Value.X;
                    var stateLeft = stateBlock.TranslatePoint(new Point(0, 0), card)!.Value.X;
                    Assert.True(titleRight <= stateLeft + 0.5,
                        $"Title '{titleBlock.Text}' overlapped state label '{stateBlock.Text}'.");
                }
            }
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
        await using var owner = await config.AcquireAccountSyncLeaseAsync(accountId, CancellationToken.None);
        try
        {
            var draft = new StoredImapSmtpAccount(
                AccountId: accountId,
                DisplayName: "Wave 44 Account",
                EmailAddress: $"{accountId}@example.com",
                ProviderProfileId: "custom-imap-smtp",
                ImapHost: "imap.example.com",
                ImapPort: 993,
                ImapSecurity: MailTransportSecurity.SslTls,
                SmtpHost: "smtp.example.com",
                SmtpPort: 587,
                SmtpSecurity: MailTransportSecurity.StartTls,
                AuthenticationKind: MailAuthenticationKind.AppPassword,
                CredentialUserName: $"{accountId}@example.com",
                SecretName: $"secret-{accountId}",
                MaxMessagesPerFolder: 250,
                DownloadBodies: true)
            {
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
                    new MailFolder($"{accountId}-inbox", issued.AccountId, "Inbox", WellKnownFolder.Inbox, "INBOX", 3, 2),
                    new MailFolder($"{accountId}-archive", issued.AccountId, "Archive", WellKnownFolder.Archive, "Archive", 0, 0),
                    new MailFolder($"{accountId}-all", issued.AccountId, "All Mail", WellKnownFolder.AllMail, "[Gmail]/All Mail", 3, 2)
                ],
                CancellationToken.None);
        }
        finally
        {
            await owner.DisposeAsync();
        }

        string[] subjects = ["Weekly Digest Unsubscribe", "Roadmap Q4 Planning", "Finance Invoice #404"];
        string[] senders = ["newsletter@digest.example", "alice@example.com", "billing@bank.example"];
        string[] ids = ["msg-cmp-1", "msg-cmp-2", "msg-cmp-3"];
        for (var i = 0; i < ids.Length; i++)
        {
            var msg = new MailMessage(
                Summary: new MailMessageSummary(
                    Id: ids[i],
                    AccountId: accountId,
                    FolderId: $"{accountId}-inbox",
                    From: senders[i],
                    To: [$"{accountId}@example.com"],
                    Cc: [],
                    Subject: subjects[i],
                    BodyPreview: $"Body preview for {subjects[i]}",
                    Date: DateTimeOffset.UtcNow.AddMinutes(-i - 1),
                    IsRead: i == 1,
                    IsFlagged: i == 1,
                    HasAttachments: false,
                    ThreadId: $"thread-{ids[i]}",
                    ProviderMessageId: (900 + i).ToString()),
                PlainTextBody: $"Body for {subjects[i]}",
                HtmlBody: $"<p>Body for {subjects[i]}</p>",
                Parts: [],
                Attachments: [],
                IsBodyTruncated: false);
            await mailStore.UpsertMessageAsync(msg, null, CancellationToken.None);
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
        Assert.True(condition(), "Timed out waiting for Wave44 UI condition.");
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
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }
}
