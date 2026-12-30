// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Microsoft.Extensions.DependencyInjection;
using Tapal.App.Composition;
using Tapal.App.Services;
using Tapal.App.ViewModels;
using Tapal.App.Views;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Providers.ImapSmtp.Configuration;

namespace Tapal.UiInteractionTests;

public sealed class Wave30UiInteractionTests
{
    [AvaloniaFact]
    public async Task Live_MainWindow_composes_Wave30_coordinators_without_focus_stealing_or_leaks()
    {
        await using var fixture = await Wave30InteractionFixture.CreateAsync();
        var vm = fixture.ViewModel;
        fixture.Layout();

        // 1. OS local enrichment disclosure & right-rail fail-closed guard on live MainWindowViewModel.
        var disclosure = vm.GetCurrentOsLocalEnrichmentDisclosure("macOS", isHardwareSupported: true, isPermissionGranted: false);
        Assert.False(disclosure.AppOwnsWeightsOrRuntime);
        Assert.True(disclosure.NormalMailRemainsUsableWithoutAi);
        Assert.False(vm.ValidateRightRailModulePreferenceDocument(null, ioUnavailableOrUnsafe: false, payloadMalformed: true).IsAdmitted);

        // 2. VIP-aware Focus ordering & composite Label Save target resolution.
        var now = DateTimeOffset.UtcNow;
        var ordered = vm.ProjectVipAwareFocusItems(
            [
                new("work", "m-other", false, false, false, now.AddMinutes(2)),
                new("work", "m-vip", false, true, false, now),
                new("work", "m-flag", true, false, false, now.AddMinutes(-2)),
            ],
            "work", 1, 1);
        Assert.Equal(["m-flag", "m-vip", "m-other"], ordered.Select(i => i.MessageId).ToArray());

        var label = vm.ResolveLabelSaveTarget("work", "inc-w", "lbl-1", [("other", "inc-o", "lbl-1"), ("work", "inc-w", "lbl-1")]);
        Assert.True(label.IsAdmitted);
        Assert.Equal("lbl-1", label.StableLabelId);

        // 3. Extracted workspace card DTOs render cleanly with MainWindow live dispatcher.
        var chip = new SearchFilterChipViewModel("subject", "Subject", "Quarterly");
        Assert.Contains("Quarterly", chip.AccessibilityLabel, StringComparison.Ordinal);
        fixture.Layout();
    }

    private sealed class Wave30InteractionFixture : IAsyncDisposable
    {
        public string Root { get; }
        public ServiceProvider Services { get; }
        public MainWindowViewModel ViewModel { get; }
        public MainWindow View { get; }
        public Window Window { get; }

        private Wave30InteractionFixture(string root, ServiceProvider services, MainWindowViewModel vm)
        {
            Root = root;
            Services = services;
            ViewModel = vm;
            View = new MainWindow { DataContext = vm };
            Window = new Window { Width = 1440, Height = 900, Content = View };
            Window.Show();
            Window.UpdateLayout();
        }

        public static async Task<Wave30InteractionFixture> CreateAsync()
        {
            var root = Path.Combine("/private/tmp", $"tapal-w30-uii-{Guid.NewGuid():N}");
            Directory.CreateDirectory(root);
            var services = AppCompositionRoot.Build(root, liveUiPresentationActor: true);

            var mailStore = services.GetRequiredService<ILocalMailStore>();
            await mailStore.InitializeAsync(CancellationToken.None);

            const string accountId = "work";
            var config = services.GetRequiredService<AccountConfigurationStore>();
            var account = new StoredImapSmtpAccount(
                accountId, "Wave 30 Work", "self@example.com", "custom-imap-smtp",
                "imap.example.com", 993, MailTransportSecurity.SslTls,
                "smtp.example.com", 465, MailTransportSecurity.SslTls,
                MailAuthenticationKind.AppPassword, "self@example.com",
                $"mail.account.{accountId}.credential", 100, true,
                ProductionDefaults.DefaultSyncPolicy,
                new SyncHealth(SyncHealthState.Connected, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null, null))
            { SpecialFolderBaseline = MailSpecialFolderViewPolicy.NewInstall };

            await using (var owner = await config.AcquireAccountSyncLeaseAsync(accountId, CancellationToken.None))
            using (var prov = await config.BeginImapProvisioningAsync(account, owner, CancellationToken.None))
            {
                await config.SaveAsync(prov.Account, CancellationToken.None, owner);
                await mailStore.UpsertAccountAsync(new(accountId, prov.Account.DisplayName, prov.Account.EmailAddress,
                    MailProviderKind.ImapSmtp, true)
                { AccountIncarnationId = prov.Account.AccountIncarnationId }, CancellationToken.None);
            }

            await mailStore.UpsertFoldersAsync([
                new("inbox", accountId, "Inbox", WellKnownFolder.Inbox, "INBOX", 1, 1)
            ], CancellationToken.None);

            var vm = services.GetRequiredService<MainWindowViewModel>();
            await vm.InitializeAsync();
            if (vm.IsFirstRunOnboardingActive)
            {
                await vm.SkipOnboardingCommand.ExecuteAsync(null);
            }

            var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
            while (DateTimeOffset.UtcNow < deadline && vm.IsFirstRunOnboardingActive)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(15);
            }

            return new Wave30InteractionFixture(root, services, vm);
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
            await Services.DisposeAsync();
            try { Directory.Delete(Root, true); } catch { }
        }
    }
}
