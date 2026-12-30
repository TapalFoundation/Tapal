// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Innvt.Framework.Abstractions.Presentation;
using Innvt.Framework.Abstractions.Services;
using Innvt.Framework.Chat.Matrix;
using Microsoft.Extensions.DependencyInjection;
using Tapal.App.Composition;
using Tapal.App.Services;
using Tapal.App.ViewModels;
using Tapal.App.Views;
using Tapal.Bootstrap;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Providers.ImapSmtp.Configuration;

namespace Tapal.UiInteractionTests;

public sealed class Wave24UiInteractionTests
{
    [AvaloniaFact]
    public async Task Live_MainWindow_HighContrast_preserves_polarity_geometry_and_DailyBrief_surface_decision()
    {
        await using var fixture = await Wave24InteractionFixture.CreateAsync();
        var vm = fixture.ViewModel;
        fixture.Layout();

        vm.IsHighContrastEnabled = true;
        fixture.Layout();

        var hc = vm.ResolvedHighContrastPolicy;
        Assert.Equal(vm.IsDarkTheme ? HighContrastBasePolarity.Dark : HighContrastBasePolarity.Light, hc.PreservedPolarity);
        Assert.True(hc.UseHighContrastClass);
        Assert.True(hc.UseSolidSurface);
        Assert.Equal(2.0, hc.StandardBorderThickness);
        Assert.Equal(4.0, hc.SelectedLeftBorderThickness);
        Assert.Equal(255, hc.RequiredSurfaceAlpha);
        Assert.True(hc.UsesSharedThemeWithoutMasterFork);
        Assert.True(vm.IsCanonicalSolidSurfaceRequired);
        Assert.Contains("TapalBrushHighContrastCanvas", vm.HighContrastDailyBriefMetricSurfaceDecision, StringComparison.Ordinal);

        vm.IsHighContrastEnabled = false;
        fixture.Layout();
        Assert.False(vm.ResolvedHighContrastPolicy.UseHighContrastClass);
        Assert.Equal(1.0, vm.ResolvedHighContrastPolicy.StandardBorderThickness);
    }

    [AvaloniaFact]
    public async Task Live_MainWindow_ContextRail_preserves_focus_zero_width_collapse_and_restore_layout()
    {
        await using var fixture = await Wave24InteractionFixture.CreateAsync();
        var vm = fixture.ViewModel;
        fixture.Layout();

        // Hide Contacts module while focused on it; focus resolver falls back to first visible core module.
        Assert.True(await vm.SetRightRailModuleHiddenAsync("contacts", hidden: true));
        fixture.Layout();

        var fallbackFocus = vm.ResolvePostMutationFocusModuleId("contacts");
        Assert.Equal("mail", fallbackFocus);
        Assert.Equal("mail", vm.LastResolvedRailFocusModuleId);
        Assert.True(vm.CanRestoreDefaultRailLayout);

        // Phone width triggers zero-width collapse with labelled command-bar restore and restrained primary budget.
        var phoneBudget = vm.ComputeAdaptiveShellBudget(390);
        Assert.Equal(TapalShellWidthTier.PhoneCompact, phoneBudget.WidthTier);
        Assert.True(phoneBudget.IsZeroWidthCollapsedRail);
        Assert.Equal(0.0, phoneBudget.EffectiveContextRailWidthDip);
        Assert.True(phoneBudget.UsesPhoneAppMenu);
        Assert.False(string.IsNullOrWhiteSpace(phoneBudget.RestoreCommandBarLabel));
        Assert.True(phoneBudget.OverflowDestinationCount > 0);

        var desktopBudget = vm.ComputeAdaptiveShellBudget(1440);
        Assert.Equal(TapalShellWidthTier.DesktopWide, desktopBudget.WidthTier);

        var paletteActions = vm.GetRailCommandPaletteActionIds();
        Assert.Contains("rail-open-mail", paletteActions);

        await vm.RestoreDefaultRailLayoutCommand.ExecuteAsync(null);
        fixture.Layout();
        Assert.False(vm.CanRestoreDefaultRailLayout);
        Assert.Contains(vm.RightRailDisplayItems, i => i.Id == "contacts" && i.IsVisible);
    }

    [AvaloniaFact]
    public async Task Live_MainWindow_shortcuts_daily_brief_sovereign_mode_and_peerchat_guards_enforce_boundaries()
    {
        await using var fixture = await Wave24InteractionFixture.CreateAsync();
        var vm = fixture.ViewModel;
        fixture.Layout();

        // Shortcut profile switch & protected-command remap refusal.
        vm.SelectShortcutProfile(ShortcutProfileKind.GmailWeb);
        Assert.Equal(ShortcutProfileKind.GmailWeb, vm.ActiveShortcutProfile);
        var blockedSendRemap = vm.TryRemapNonDestructiveShortcut("mail.send", "G");
        Assert.False(blockedSendRemap.CanApply);
        var validArchiveRemap = vm.TryRemapNonDestructiveShortcut("mail.archive", "Shift+Y");
        Assert.True(validArchiveRemap.CanApply);

        // Connected Daily Brief ranks security/reply/calendar ahead of cleanup and suppresses cleanup when health is stale.
        var now = DateTimeOffset.UtcNow;
        var brief = vm.BuildConnectedDailyBriefHierarchy(
        [
            new("clean-1", DailyBriefDomainKind.CleanupSuggestion, "work", "Clean 120 promos", "Newsletter buildup", "Review", "cleaning", "rail.open.cleanup", now, 90),
            new("reply-1", DailyBriefDomainKind.DirectHumanReply, "work", "Reply to Partner", "Direct human email", "Reply", "mail/msg-1", "mail.reply", now, 70),
            new("sec-1", DailyBriefDomainKind.SecurityAlert, "work", "Suspicious link flagged", "SPF mismatch", "Inspect", "mail/sec", "mail.security", now, 50)
        ], hasStaleOrDegradedAccountHealth: true);

        Assert.NotNull(brief.DominantCard);
        Assert.Equal(DailyBriefDomainKind.SecurityAlert, brief.DominantCard!.DomainKind);
        var cleanupCard = Assert.Single(brief.SupportingCards, c => c.DomainKind == DailyBriefDomainKind.CleanupSuggestion);
        Assert.False(cleanupCard.IsActionEnabled);
        Assert.False(string.IsNullOrWhiteSpace(cleanupCard.DisabledReason));

        // Sovereign hosting switch without confirmation fails closed without mutating LocalOnly mode.
        var deniedSwitch = vm.TrySwitchSovereignHostingMode(
            SovereignHostingMode.PersonalServer,
            hasExplicitUserConfirmation: false,
            hasValidatedEndpointOrLocalReturn: true);
        Assert.False(deniedSwitch.ModeSwitchAllowed);
        Assert.Equal(SovereignHostingMode.LocalOnly, vm.ActiveSovereignHostingMode);

        // Matrix advisory guards block plaintext-replacing-encrypted and missing identity keys.
        var ghsaH97m = vm.ValidatePeerChatEncryptedReplacement(
            "!r:ex", "!r:ex", "@a:ex", "@a:ex", "$orig", "$orig", "$rep", originalWasEncrypted: true, replacementIsEncrypted: false);
        Assert.False(ghsaH97m.IsAllowed);
        Assert.Equal("GHSA-h97m-27fx-42rx", ghsaH97m.AdvisoryId);

        var ghsa45pr = vm.ValidatePeerChatIdentityKeyBundle(new MatrixIdentityKeyBundle("@a:ex", "DEV1", null, "c25519", "msk"));
        Assert.False(ghsa45pr.IsAllowed);
        Assert.Equal("GHSA-45pr-7vv7-f64m", ghsa45pr.AdvisoryId);
    }

    private sealed class Wave24InteractionFixture : IAsyncDisposable
    {
        public string Root { get; }
        public ServiceProvider Services { get; }
        public MainWindowViewModel ViewModel { get; }
        public MainWindow View { get; }
        public Window Window { get; }

        private Wave24InteractionFixture(
            string root,
            ServiceProvider services,
            MainWindowViewModel vm)
        {
            Root = root;
            Services = services;
            ViewModel = vm;
            View = new MainWindow { DataContext = vm };
            Window = new Window { Width = 1440, Height = 900, Content = View };
            Window.Show();
            Window.UpdateLayout();
        }

        public static async Task<Wave24InteractionFixture> CreateAsync()
        {
            var root = Path.Combine("/private/tmp", $"tapal-w24-ui-{Guid.NewGuid():N}");
            Directory.CreateDirectory(root);
            var services = AppCompositionRoot.Build(root, liveUiPresentationActor: true);

            var mailStore = services.GetRequiredService<ILocalMailStore>();
            await mailStore.InitializeAsync(CancellationToken.None);

            const string accountId = "work";
            var config = services.GetRequiredService<AccountConfigurationStore>();
            var account = new StoredImapSmtpAccount(
                accountId, "Wave 24 Work", "self@example.com", "custom-imap-smtp",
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

            return new Wave24InteractionFixture(root, services, vm);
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
