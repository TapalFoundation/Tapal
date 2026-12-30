// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Innvt.Framework.Avalonia.Controls;
using Microsoft.Extensions.DependencyInjection;
using Tapal.App.Composition;
using Tapal.App.Controls;
using Tapal.App.Services;
using Tapal.App.ViewModels;
using Tapal.App.Views;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Providers.ImapSmtp.Configuration;

namespace Tapal.UiInteractionTests;

public sealed class Wave28UiInteractionTests
{
    [AvaloniaFact]
    public async Task Live_MainWindow_docks_AssistantBirdHost_non_focus_stealing_and_honors_states_motion_and_shutdown()
    {
        await using var fixture = await Wave28InteractionFixture.CreateAsync();
        var vm = fixture.ViewModel;
        fixture.Layout();
        vm.OpenAiCompanionCommand.Execute(null);
        fixture.Layout();

        var birdHost = fixture.Window.GetVisualDescendants()
            .OfType<TapalAssistantBirdHost>()
            .FirstOrDefault(h => string.Equals(h.Name, "AssistantBirdHost", StringComparison.Ordinal));
        Assert.NotNull(birdHost);
        Assert.False(birdHost!.Focusable);
        Assert.False(birdHost.IsTabStop);
        Assert.True(birdHost.IsDocked);
        Assert.True(birdHost.IsVisible);
        Assert.Equal(TapalAssistantBirdState.Idle, birdHost.BirdState);

        var epoch = vm.AdvanceAssistantBirdNavigationEpoch();
        Assert.True(vm.UpdateAssistantBirdState(TapalAssistantBirdState.Working, "Sorting", "Workspace", epoch));
        fixture.Layout();
        Assert.Equal(TapalAssistantBirdState.Working, birdHost.BirdState);
        Assert.Equal("Sorting", birdHost.StatusBadge.Text);
        Assert.Contains("Sorting", AutomationProperties.GetName(birdHost), StringComparison.Ordinal);

        Assert.True(vm.UpdateAssistantBirdState(TapalAssistantBirdState.NeedsDecision, "Needs decision", "secret@example.com", epoch));
        fixture.Layout();
        Assert.Equal(StatusTagTone.Warning, birdHost.StatusBadge.Tone);
        Assert.Equal("Selected item", vm.AssistantBirdAnchorLabel);

        vm.IsReducedMotionEnabled = true;
        fixture.Layout();
        Assert.True(birdHost.IsReducedMotion);
        Assert.Null(birdHost.BirdGraphic.RenderTransform);

        vm.IsHighContrastEnabled = true;
        fixture.Layout();
        Assert.True(birdHost.IsSolid);

        vm.ToggleAssistantBirdVisibilityCommand.Execute(null);
        fixture.Layout();
        Assert.False(birdHost.IsVisible);
        Assert.Equal(TapalAssistantBirdState.Rest, birdHost.BirdState);

        // Verify live-window state matrix & workflow typed states remain coherent & non-blocking.
        Assert.Equal(11, vm.GetWorkflowTypedStateOverview().Domains.Count);
        Assert.Equal(56, vm.CompleteAppStateMatrix.Count);
    }

    [AvaloniaFact]
    public async Task Live_MainWindow_DestructiveConfirmation_and_TrustBand_fail_closed_under_observer_faults()
    {
        await using var fixture = await Wave28InteractionFixture.CreateAsync();
        var vm = fixture.ViewModel;
        fixture.Layout();

        vm.DestructiveConfirmation.PropertyChanged += (_, _) => throw new InvalidOperationException("Live observer fault");
        vm.DeleteCommand.Execute(null);
        fixture.Layout();
        Assert.False(vm.IsDestructiveConfirmationOpen);

        var captured = new MessageTrustSignals("work", "inc-w", "m-1", "tok-1", "alice@example.org", 1,
            true, true, false, false, false, true);
        var band = vm.BuildMessageTrustBand(captured);
        Assert.True(band.IsExpandableBandVisible);
        Assert.True(band.AttachmentAndLinkProtectionRemainsActive);
        Assert.False(vm.EvaluateMessageTrustLinkAction(
            captured, captured with { SenderAddress = "spoof@example.org" },
            "https://example.org/review", TrustLinkActionKind.Copy).IsAdmitted);
    }

    private sealed class Wave28InteractionFixture : IAsyncDisposable
    {
        public string Root { get; }
        public ServiceProvider Services { get; }
        public MainWindowViewModel ViewModel { get; }
        public MainWindow View { get; }
        public Window Window { get; }

        private Wave28InteractionFixture(string root, ServiceProvider services, MainWindowViewModel vm)
        {
            Root = root;
            Services = services;
            ViewModel = vm;
            View = new MainWindow { DataContext = vm };
            Window = new Window { Width = 1440, Height = 900, Content = View };
            Window.Show();
            Window.UpdateLayout();
        }

        public static async Task<Wave28InteractionFixture> CreateAsync()
        {
            var root = Path.Combine("/private/tmp", $"tapal-w28-ui-{Guid.NewGuid():N}");
            Directory.CreateDirectory(root);
            var services = AppCompositionRoot.Build(root, liveUiPresentationActor: true);

            var mailStore = services.GetRequiredService<ILocalMailStore>();
            await mailStore.InitializeAsync(CancellationToken.None);

            const string accountId = "work";
            var config = services.GetRequiredService<AccountConfigurationStore>();
            var account = new StoredImapSmtpAccount(
                accountId, "Wave 28 Work", "self@example.com", "custom-imap-smtp",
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

            return new Wave28InteractionFixture(root, services, vm);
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
