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
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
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
using Tapal.Providers.ImapSmtp.Configuration;
using Xunit;

namespace Tapal.UiInteractionTests;

public sealed class HighContrastFocusRowTests
{
    [AvaloniaFact]
    public async Task High_contrast_message_row_focus_uses_thickness_4_while_selected_and_unread_use_thickness_2()
    {
        await using var fixture = await HighContrastFixture.CreateAsync();

        var viewModel = fixture.ViewModel;
        viewModel.IsHighContrastEnabled = true;
        fixture.Layout();

        var appRoot = Assert.Single(
            fixture.View.GetVisualDescendants().OfType<Grid>(),
            grid => grid.Classes.Contains("AppRoot"));
        Assert.Contains("HighContrast", appRoot.Classes);

        var listBox = Assert.Single(
            fixture.View.GetVisualDescendants().OfType<ListBox>(),
            box => box.Name == "ConversationMessageList" && box.IsEffectivelyVisible);

        var row0Container = Assert.IsType<ListBoxItem>(listBox.ContainerFromIndex(0));
        var row1Container = Assert.IsType<ListBoxItem>(listBox.ContainerFromIndex(1));
        var row0Border = FindRowBorder(row0Container);
        var row1Border = FindRowBorder(row1Container);

        // Select row 0 (unread) and keep focus on an external button so neither row has :focus.
        viewModel.VisibleSelectedMessage = viewModel.VisibleMessages[0];
        var outsideButton = fixture.View.GetVisualDescendants().OfType<Button>()
            .First(button => button.IsEffectivelyVisible && button.IsEffectivelyEnabled);
        Assert.True(outsideButton.Focus());
        fixture.Layout();

        Assert.True(row0Container.IsSelected);
        Assert.False(row0Container.IsFocused);
        Assert.Contains("UnreadEmphasis", row0Border.Classes);
        Assert.Equal(new Thickness(2), row0Border.BorderThickness);
        Assert.Equal(new Thickness(2), row1Border.BorderThickness);

        // Focus row 0: HighContrast :focus border thickness must be 4.
        Assert.True(row0Container.Focus());
        fixture.Layout();
        Assert.True(row0Container.IsFocused);
        Assert.Equal(new Thickness(4), row0Border.BorderThickness);
        Assert.Equal(new Thickness(2), row1Border.BorderThickness);

        // Move focus down to row 1 (selected/unfocused row 0 returns to thickness 2, focused row 1 becomes 4).
        Assert.True(row1Container.Focus());
        fixture.Layout();
        Assert.False(row0Container.IsFocused);
        Assert.True(row1Container.IsFocused);
        Assert.Equal(new Thickness(2), row0Border.BorderThickness);
        Assert.Equal(new Thickness(4), row1Border.BorderThickness);

        // Keyboard Ctrl+ArrowDown moves selection and updates focus cleanly without losing distinction.
        fixture.Window.KeyPressQwerty(PhysicalKey.ArrowDown, RawInputModifiers.Control);
        fixture.Window.KeyReleaseQwerty(PhysicalKey.ArrowDown, RawInputModifiers.Control);
        fixture.Layout();
        Assert.Contains("HighContrast", appRoot.Classes);

        viewModel.IsHighContrastEnabled = false;
        fixture.Layout();
        Assert.DoesNotContain("HighContrast", appRoot.Classes);
    }

    private static Border FindRowBorder(ListBoxItem container) =>
        Assert.Single(
            container.GetVisualDescendants().OfType<Border>(),
            border => border.Classes.Contains("SpatialMailRow") || border.Classes.Contains("AppleMessageRow"));

    private sealed class HighContrastFixture : IAsyncDisposable
    {
        private readonly string root;
        private readonly ServiceProvider services;
        public MainWindowViewModel ViewModel { get; }
        public MainWindow View { get; }
        public Window Window { get; }

        private HighContrastFixture(string root, ServiceProvider services, MainWindowViewModel vm)
        {
            this.root = root;
            this.services = services;
            ViewModel = vm;
            View = new MainWindow { DataContext = vm };
            Window = new Window { Width = 1440, Height = 900, Content = View };
            Window.Show();
            Layout();
        }

        public static async Task<HighContrastFixture> CreateAsync()
        {
            var root = Directory.CreateTempSubdirectory("tapal-hc-focus-row-").FullName;
            var services = AppCompositionRoot.Build(root, liveUiPresentationActor: true);
            var store = services.GetRequiredService<ILocalMailStore>();
            await store.InitializeAsync(CancellationToken.None);

            const string accountId = "hc-work";
            var configuration = services.GetRequiredService<AccountConfigurationStore>();
            var account = new StoredImapSmtpAccount(
                accountId,
                "High Contrast Mail",
                "hc@example.com",
                "custom-imap-smtp",
                "imap.example.com",
                993,
                MailTransportSecurity.SslTls,
                "smtp.example.com",
                465,
                MailTransportSecurity.SslTls,
                MailAuthenticationKind.AppPassword,
                "hc@example.com",
                "secret-hc-work",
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
                    new MailFolder("hc-inbox", accountId, "Inbox", WellKnownFolder.Inbox, "INBOX", 3, 1),
                    new MailFolder("hc-archive", accountId, "Archive", WellKnownFolder.Archive, "Archive", 0, 0)
                ],
                CancellationToken.None);

            var baseTime = DateTimeOffset.UtcNow;
            var msg1 = new MailMessageSummary("hc-msg-1", accountId, "hc-inbox", "alice@example.com",
                ["hc@example.com"], [], "First unread focus row", "Body 1", baseTime, false, false, false, null, "1");
            var msg2 = new MailMessageSummary("hc-msg-2", accountId, "hc-inbox", "bob@example.com",
                ["hc@example.com"], [], "Second read focus row", "Body 2", baseTime.AddMinutes(-5), true, false, false, null, "2");
            var msg3 = new MailMessageSummary("hc-msg-3", accountId, "hc-inbox", "carol@example.com",
                ["hc@example.com"], [], "Third read focus row", "Body 3", baseTime.AddMinutes(-10), true, false, false, null, "3");

            await store.UpsertMessageAsync(new MailMessage(msg1, "Body 1", null, [], [], false), null, CancellationToken.None);
            await store.UpsertMessageAsync(new MailMessage(msg2, "Body 2", null, [], [], false), null, CancellationToken.None);
            await store.UpsertMessageAsync(new MailMessage(msg3, "Body 3", null, [], [], false), null, CancellationToken.None);

            var vm = services.GetRequiredService<MainWindowViewModel>();
            await vm.InitializeAsync();
            await vm.SkipOnboardingCommand.ExecuteAsync(null);
            var fixture = new HighContrastFixture(root, services, vm);
            await WaitUntilAsync(() => vm.VisibleMessages.Count == 3);
            fixture.Layout();
            return fixture;
        }

        private static async Task WaitUntilAsync(Func<bool> condition)
        {
            var timer = Stopwatch.StartNew();
            while (!condition() && timer.Elapsed < TimeSpan.FromSeconds(10))
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(10);
            }

            Assert.True(condition(), "The expected high-contrast row state did not settle within ten seconds.");
            Dispatcher.UIThread.RunJobs();
        }

        public void Layout()
        {
            Dispatcher.UIThread.RunJobs();
            Window.UpdateLayout();
        }

        public async ValueTask DisposeAsync()
        {
            Window.Close();
            await ViewModel.DisposeAsync();
            await services.DisposeAsync();
            try { Directory.Delete(root, true); }
            catch (IOException) { }
        }
    }
}
