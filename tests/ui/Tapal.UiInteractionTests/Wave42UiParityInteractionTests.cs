// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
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
using Tapal.Mime;
using Tapal.Platform;
using Tapal.Providers.ImapSmtp.Configuration;

namespace Tapal.UiInteractionTests;

public sealed class Wave42UiParityInteractionTests
{
    [AvaloniaFact]
    public async Task HighContrast_daily_brief_metric_focus_row_and_destructive_bar_render_truthfully()
    {
        var root = Path.Combine(Path.GetTempPath(), $"tapal-w42-ui-int-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var platform = new LocalDevelopmentPlatformServices(root, false, false);
        ServiceProvider? services = null;
        MainWindowViewModel? vm = null;
        Window? window = null;

        try
        {
            services = AppCompositionRoot.Build(
                root,
                prefersReducedMotion: false,
                prefersDarkTheme: false,
                platformServices: platform,
                liveUiPresentationActor: true);

            var configuration = services.GetRequiredService<AccountConfigurationStore>();
            var mailStore = services.GetRequiredService<ILocalMailStore>();
            await mailStore.InitializeAsync(CancellationToken.None);
            var owner = await configuration.AcquireAccountSyncLeaseAsync("acct-w42-hc", CancellationToken.None);
            try
            {
                var draft = new StoredImapSmtpAccount(
                    AccountId: "acct-w42-hc",
                    DisplayName: "HC Account",
                    EmailAddress: "hc@example.com",
                    ProviderProfileId: "custom-imap-smtp",
                    ImapHost: "imap.example.com",
                    ImapPort: 993,
                    ImapSecurity: MailTransportSecurity.SslTls,
                    SmtpHost: "smtp.example.com",
                    SmtpPort: 587,
                    SmtpSecurity: MailTransportSecurity.StartTls,
                    AuthenticationKind: MailAuthenticationKind.AppPassword,
                    CredentialUserName: "hc@example.com",
                    SecretName: "secret-acct-w42-hc",
                    MaxMessagesPerFolder: 250,
                    DownloadBodies: true)
                {
                    SpecialFolderBaseline = MailSpecialFolderViewPolicy.NewInstall
                };
                using var provisioning = await configuration.BeginImapProvisioningAsync(draft, owner, CancellationToken.None);
                var issued = provisioning.Account;
                await configuration.SaveAsync(issued, CancellationToken.None, owner);
                await mailStore.UpsertAccountAsync(
                    new MailAccount(issued.AccountId, issued.DisplayName, issued.EmailAddress, MailProviderKind.ImapSmtp, true)
                    {
                        AccountIncarnationId = issued.AccountIncarnationId
                    },
                    CancellationToken.None);
                await mailStore.UpsertFoldersAsync(
                    [
                        new MailFolder("acct-w42-hc-inbox", issued.AccountId, "Inbox", WellKnownFolder.Inbox, "INBOX", 2, 1),
                        new MailFolder("acct-w42-hc-archive", issued.AccountId, "Archive", WellKnownFolder.Archive, "Archive", 0, 0)
                    ],
                    CancellationToken.None);
            }
            finally
            {
                await owner.DisposeAsync();
            }

            for (var index = 1; index <= 2; index++)
            {
                var msgId = $"msg-hc-{index}";
                var msg = new MailMessage(
                    Summary: new MailMessageSummary(
                        Id: msgId,
                        AccountId: "acct-w42-hc",
                        FolderId: "acct-w42-hc-inbox",
                        From: "sender@example.com",
                        To: ["hc@example.com"],
                        Cc: [],
                        Subject: $"HighContrast Message {index}",
                        BodyPreview: $"Preview {index}",
                        Date: DateTimeOffset.UtcNow.AddMinutes(-index),
                        IsRead: index == 2,
                        IsFlagged: index == 1,
                        HasAttachments: false,
                        ThreadId: $"thread-{msgId}",
                        ProviderMessageId: (800 + index).ToString()),
                    PlainTextBody: $"Preview {index}",
                    HtmlBody: $"<p>Preview {index}</p>",
                    Parts: [],
                    Attachments: [],
                    IsBodyTruncated: false);
                await mailStore.UpsertMessageAsync(msg, null, CancellationToken.None);
            }

            vm = services.GetRequiredService<MainWindowViewModel>();
            await vm.InitializeAsync();
            await vm.SkipOnboardingCommand.ExecuteAsync(null);

            vm.IsHighContrastEnabled = true;

            var mainWindow = new MainWindow { DataContext = vm };
            window = new Window
            {
                Width = 1440,
                Height = 900,
                Content = mainWindow
            };
            window.Show();
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(10);
            while (DateTimeOffset.UtcNow < deadline
                && (vm.VisibleMessages.Count != 2 || !vm.MailLoading.IsReady || !vm.IsConnectedDailyBriefVisible))
            {
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                if (vm.VisibleMessages.Count == 2 && vm.MailLoading.IsReady && vm.IsConnectedDailyBriefVisible)
                {
                    break;
                }

                await Task.Delay(15);
            }

            Assert.True(vm.VisibleMessages.Count == 2,
                $"Expected 2 visible messages, got {vm.VisibleMessages.Count} (Messages={vm.Messages.Count}, Accounts={vm.Accounts.Count}, SelectedAcct={vm.SelectedAccount?.Id}, SelectedFolder={vm.SelectedFolder?.Id}, InboxLayout={vm.IsInboxMailLayoutVisible}, ExecHome={vm.IsExecutiveHomeVisible}, HasRealAccounts={vm.HasRealAccounts}, MailLoading={vm.MailLoading.State}:{vm.MailLoading.Detail}, Status={vm.StatusText}, Onboarding={vm.IsFirstRunOnboardingActive}).");
            Assert.True(vm.MailLoading.IsReady, $"Expected MailLoading.IsReady, got {vm.MailLoading.State}: {vm.MailLoading.Detail}");
            Assert.True(vm.IsConnectedDailyBriefVisible,
                $"Expected IsConnectedDailyBriefVisible=true (InboxLayout={vm.IsInboxMailLayoutVisible}, HasRealAccounts={vm.HasRealAccounts}, ExecHome={vm.IsExecutiveHomeVisible}).");

            vm.IsSpatialBriefPanelVisible = true;
            vm.IsDailyBriefExpanded = true;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            Assert.True(vm.IsSpatialBriefPanelVisible && vm.IsDailyBriefExpanded,
                $"Expected brief visible & expanded (SpatialBrief={vm.IsSpatialBriefPanelVisible}, Expanded={vm.IsDailyBriefExpanded}).");
            Assert.True(vm.IsExpandedAdaptiveDailyBriefSecondaryVisible,
                $"Expected expanded secondary visible (Compact={vm.IsCompactMailboxLayout}, Tablet={vm.IsTabletMailboxLayout}).");

            // 1) Verify ConnectedDailyBriefMetric passive HighContrast canvas fill + 2px border (L1975).
            var briefCard = mainWindow.GetVisualDescendants()
                .OfType<Border>()
                .FirstOrDefault(b => b.Classes.Contains("ConnectedDailyBrief") && b.IsEffectivelyVisible);
            Assert.True(briefCard is not null,
                $"ConnectedDailyBrief border not visible (total={mainWindow.GetVisualDescendants().OfType<Border>().Count(b => b.Classes.Contains("ConnectedDailyBrief"))}).");
            Assert.Equal(new Thickness(2), briefCard!.BorderThickness);
            var briefBg = Assert.IsAssignableFrom<ISolidColorBrush>(briefCard.Background);

            var metricCard = mainWindow.GetVisualDescendants()
                .OfType<Border>()
                .FirstOrDefault(b => b.Classes.Contains("ConnectedDailyBriefMetric") && b.IsEffectivelyVisible);
            Assert.True(metricCard is not null,
                $"ConnectedDailyBriefMetric border not visible (total={mainWindow.GetVisualDescendants().OfType<Border>().Count(b => b.Classes.Contains("ConnectedDailyBriefMetric"))}).");
            Assert.Equal(new Thickness(2), metricCard!.BorderThickness);
            var metricBg = Assert.IsAssignableFrom<ISolidColorBrush>(metricCard.Background);
            Assert.NotEqual(briefBg.Color, metricBg.Color);

            // 2) Verify HighContrast focus row is 4px vs 2px selected/unread (L1978).
            var list = Assert.Single(
                mainWindow.GetVisualDescendants().OfType<ListBox>(),
                box => box.Name == "ConversationMessageList" && box.IsEffectivelyVisible);
            list.UpdateLayout();
            var row0Container = Assert.IsType<ListBoxItem>(list.ContainerFromIndex(0));
            var row1Container = Assert.IsType<ListBoxItem>(list.ContainerFromIndex(1));
            var firstRowBorder = Assert.Single(
                row0Container.GetVisualDescendants().OfType<Border>(),
                b => b.Classes.Contains("SpatialMailRow") || b.Classes.Contains("AppleMessageRow"));
            var secondRowBorder = Assert.Single(
                row1Container.GetVisualDescendants().OfType<Border>(),
                b => b.Classes.Contains("SpatialMailRow") || b.Classes.Contains("AppleMessageRow"));

            vm.VisibleSelectedMessage = vm.VisibleMessages[0];
            var outsideButton = mainWindow.GetVisualDescendants().OfType<Button>()
                .First(button => button.IsEffectivelyVisible && button.IsEffectivelyEnabled);
            Assert.True(outsideButton.Focus());
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            Assert.True(row0Container.IsSelected);
            Assert.False(row0Container.IsFocused);
            Assert.Equal(new Thickness(2), firstRowBorder.BorderThickness);
            Assert.Equal(new Thickness(2), secondRowBorder.BorderThickness);

            Assert.True(row0Container.Focus(NavigationMethod.Tab));
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Assert.True(row0Container.IsFocused);
            Assert.Equal(new Thickness(4), firstRowBorder.BorderThickness);
            Assert.Equal(new Thickness(2), secondRowBorder.BorderThickness);

            // 3) Verify destructive confirmation observer fault fails closed visually without deleting (L2712).
            vm.VisibleSelectedMessage = vm.VisibleMessages[0];
            PropertyChangedEventHandler faultObserver = (_, args) =>
            {
                if (args.PropertyName is nameof(MainWindowViewModel.IsDestructiveConfirmationOpen))
                {
                    throw new InvalidOperationException("Simulated bar observer fault");
                }
            };
            vm.PropertyChanged += faultObserver;
            try
            {
                vm.DeleteCommand.Execute(null);
            }
            catch (InvalidOperationException)
            {
            }
            finally
            {
                vm.PropertyChanged -= faultObserver;
            }

            window.UpdateLayout();
            Assert.False(vm.IsDestructiveConfirmationOpen);
            Assert.Equal(2, vm.Messages.Count);
        }
        finally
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
}
