// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Text;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using Tapal.App.Composition;
using Tapal.App.Services;
using Tapal.App.ViewModels;
using Tapal.App.Views;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Core.Intelligence;
using Tapal.Data.Store;
using Tapal.Platform;
using Tapal.Providers.ImapSmtp.Configuration;

namespace Tapal.UiInteractionTests;

public sealed class Wave22UiInteractionTests
{
    [AvaloniaFact]
    public async Task Privacy_section_renders_searchable_data_and_access_inventory_and_pre_export_disclosure_live()
    {
        await using var fixture = await Wave22InteractionFixture.CreateAsync();

        fixture.ViewModel.OpenPrivacySettingsCommand.Execute(null);
        await WaitUntilAsync(() =>
            fixture.ViewModel.IsSettingsPrivacySection &&
            fixture.ViewModel.FilteredPrivacyDataAccessInventory.Count == 9);
        fixture.Layout();

        var searchBox = Assert.Single(
            fixture.View.GetVisualDescendants().OfType<TextBox>(),
            tb => tb.Name == "PrivacyInventorySearchBox" && tb.IsEffectivelyVisible);
        Assert.Contains("Message bodies and subjects", fixture.ViewModel.DiagnosticsPreExportExcludedSummary, StringComparison.Ordinal);

        searchBox.Text = "Diagnostics Exports";
        await WaitUntilAsync(() => fixture.ViewModel.FilteredPrivacyDataAccessInventory.Count == 1);
        fixture.Layout();

        var filtered = Assert.Single(fixture.ViewModel.FilteredPrivacyDataAccessInventory);
        Assert.Equal("support-diagnostics-exports", filtered.Id);
        Assert.True(filtered.IsOptionalDiagnostic);
        Assert.False(filtered.IsEnabledByDefault);

        fixture.ViewModel.ClearPrivacyInventorySearchCommand.Execute(null);
        await WaitUntilAsync(() => fixture.ViewModel.FilteredPrivacyDataAccessInventory.Count == 9);
        fixture.Layout();

        await fixture.ViewModel.ExportDiagnosticsBundleCommand.ExecuteAsync(null);
        var bundlePath = fixture.Services.GetRequiredService<DiagnosticsBundleService>().DefaultBundlePath;
        Assert.True(File.Exists(bundlePath));
        var bundleJson = await File.ReadAllTextAsync(bundlePath);
        Assert.DoesNotContain("promo@newsletter.example.com", bundleJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Spring catalog", bundleJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(fixture.Root, bundleJson, StringComparison.OrdinalIgnoreCase);
    }

    [AvaloniaFact]
    public async Task CleaningAssistant_direct_safe_and_blocked_sender_feedback_verify_CA_CURRENT_12_in_live_window()
    {
        await using var fixture = await Wave22InteractionFixture.CreateAsync();
        var senderPrefs = fixture.Services.GetRequiredService<SenderPreferenceService>();
        var mailStore = fixture.Services.GetRequiredService<ILocalMailStore>();

        fixture.ViewModel.OpenCleaningWorkspaceCommand.Execute(null);
        await fixture.ViewModel.RefreshCleaningAssistantCommand.ExecuteAsync(null);
        await WaitUntilAsync(() => fixture.ViewModel.CleaningGroups.Any(g => g.Title == "List: offers.example.com"));
        fixture.Layout();

        var promoGroup = Assert.Single(fixture.ViewModel.CleaningGroups, g => g.Title == "List: offers.example.com");
        fixture.ViewModel.SelectedCleaningGroup = promoGroup;
        fixture.ViewModel.SelectedCleaningAction = Assert.Single(
            fixture.ViewModel.CleaningActionOptions,
            o => o.ActionKey == "safe-sender");
        await fixture.ViewModel.ApplyCleaningGroupActionCommand.ExecuteAsync(null);
        fixture.Layout();

        var afterSafe = (await senderPrefs.LoadAsync(CancellationToken.None)).Preferences;
        Assert.Contains(afterSafe, p => p.EmailAddress == "promo@newsletter.example.com" && p.Kind == SenderPreferenceKind.Safe);
        Assert.Contains("Marked 1 sender(s) safe", fixture.ViewModel.CleaningAssistantPreview, StringComparison.Ordinal);

        // Current mail stays in inbox for sender-preference-only feedback.
        var msgAfterSafe = await mailStore.ReadMessageAsync("msg-promo", CancellationToken.None);
        Assert.NotNull(msgAfterSafe);
        Assert.Equal("inbox", msgAfterSafe!.Summary.FolderId);

        // Switch safely to blocked sender for future cleanup.
        fixture.ViewModel.SelectedCleaningAction = Assert.Single(
            fixture.ViewModel.CleaningActionOptions,
            o => o.ActionKey == "block-sender");
        await fixture.ViewModel.ApplyCleaningGroupActionCommand.ExecuteAsync(null);
        fixture.Layout();

        var afterBlock = (await senderPrefs.LoadAsync(CancellationToken.None)).Preferences;
        Assert.Contains(afterBlock, p => p.EmailAddress == "promo@newsletter.example.com" && p.Kind == SenderPreferenceKind.Blocked);
        Assert.Contains("Blocked 1 sender(s)", fixture.ViewModel.CleaningAssistantPreview, StringComparison.Ordinal);

        var msgAfterBlock = await mailStore.ReadMessageAsync("msg-promo", CancellationToken.None);
        Assert.NotNull(msgAfterBlock);
        Assert.Equal("inbox", msgAfterBlock!.Summary.FolderId);
    }

    [AvaloniaFact]
    public async Task SavedView_End02_duplicate_renders_localized_long_rtl_name_and_preserves_live_filters_in_live_window()
    {
        await using var fixture = await Wave22InteractionFixture.CreateAsync();
        const string rtlName = "البحث المحفوظ — עבודה 2026 — Long RTL Saved View";

        fixture.ViewModel.SearchText = "Spring";
        fixture.ViewModel.AdvancedSearchFrom = "promo@newsletter.example.com";
        fixture.ViewModel.SavedSearchName = "Work promos";
        await fixture.ViewModel.SaveSearchCommand.ExecuteAsync(null);

        var workView = Assert.Single(fixture.ViewModel.SavedSearches, s => s.Name == "Work promos");
        fixture.ViewModel.SelectedSavedSearch = workView;

        // Place unrelated unsaved filters into the live editor before Duplicate.
        fixture.ViewModel.SearchText = "unsaved-live-draft-query";
        fixture.ViewModel.AdvancedSearchFrom = "unrelated@example.net";
        fixture.ViewModel.SavedSearchName = rtlName;

        await fixture.ViewModel.DuplicateSelectedSavedSearchCommand.ExecuteAsync(null);
        fixture.Layout();

        var duplicated = Assert.Single(fixture.ViewModel.SavedSearches, s => s.Name == rtlName);
        Assert.NotEqual(workView.Id, duplicated.Id);
        Assert.Equal("Spring", duplicated.SearchText);
        Assert.Equal("promo@newsletter.example.com", duplicated.From);
        Assert.Equal("unsaved-live-draft-query", fixture.ViewModel.SearchText);
        Assert.Equal("unrelated@example.net", fixture.ViewModel.AdvancedSearchFrom);

        await fixture.ViewModel.ApplySelectedSavedSearchCommand.ExecuteAsync(null);
        fixture.Layout();
        Assert.Equal("Spring", fixture.ViewModel.SearchText);
        Assert.Equal("promo@newsletter.example.com", fixture.ViewModel.AdvancedSearchFrom);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (var i = 0; i < 1000; i++)
        {
            Dispatcher.UIThread.RunJobs();
            if (condition()) return;
            await Task.Delay(10);
        }
        Dispatcher.UIThread.RunJobs();
        Assert.True(condition(), "Timed out waiting for Wave 22 live UI interaction condition.");
    }

    private sealed class Wave22InteractionFixture : IAsyncDisposable
    {
        public string Root { get; }
        public ServiceProvider Services { get; }
        public MainWindowViewModel ViewModel { get; }
        public MainWindow View { get; }
        public Window Window { get; }

        private Wave22InteractionFixture(string root, ServiceProvider services, MainWindowViewModel vm)
        {
            Root = root;
            Services = services;
            ViewModel = vm;
            View = new MainWindow { DataContext = vm };
            Window = new Window { Width = 1440, Height = 900, Content = View };
            Window.Show();
            Layout();
        }

        public static async Task<Wave22InteractionFixture> CreateAsync()
        {
            var root = Path.Combine("/private/tmp", $"tapal-w22-live-{Guid.NewGuid():N}");
            Directory.CreateDirectory(root);
            var services = AppCompositionRoot.Build(root, liveUiPresentationActor: true);
            var store = services.GetRequiredService<ILocalMailStore>();
            await store.InitializeAsync(CancellationToken.None);

            const string accountId = "work";
            var config = services.GetRequiredService<AccountConfigurationStore>();
            var draft = new StoredImapSmtpAccount(
                accountId, "Interaction Mail", "self@example.com", "custom-imap-smtp",
                "imap.example.com", 993, MailTransportSecurity.SslTls,
                "smtp.example.com", 465, MailTransportSecurity.SslTls,
                MailAuthenticationKind.AppPassword, "self@example.com",
                $"mail.account.{accountId}.credential", 100, true,
                ProductionDefaults.DefaultSyncPolicy,
                new SyncHealth(SyncHealthState.Connected, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null, null))
            { SpecialFolderBaseline = MailSpecialFolderViewPolicy.NewInstall };

            await using (var owner = await config.AcquireAccountSyncLeaseAsync(accountId, CancellationToken.None))
            using (var prov = await config.BeginImapProvisioningAsync(draft, owner, CancellationToken.None))
            {
                await config.SaveAsync(prov.Account, CancellationToken.None, owner);
                await store.UpsertAccountAsync(new(accountId, prov.Account.DisplayName, prov.Account.EmailAddress, MailProviderKind.ImapSmtp, true)
                { AccountIncarnationId = prov.Account.AccountIncarnationId }, CancellationToken.None);
            }

            await store.UpsertFoldersAsync([
                new("inbox", accountId, "Inbox", WellKnownFolder.Inbox, "INBOX", 1, 1),
                new("archive", accountId, "Archive", WellKnownFolder.Archive, "Archive", 0, 0),
                new("trash", accountId, "Trash", WellKnownFolder.Trash, "Trash", 0, 0),
                new("junk", accountId, "Junk", WellKnownFolder.Junk, "Junk", 0, 0)
            ], CancellationToken.None);

            await store.UpsertMessageAsync(
                new MailMessage(
                    new MailMessageSummary("msg-promo", accountId, "inbox", "promo@newsletter.example.com", ["self@example.com"], [],
                        "Spring catalog", "Seasonal promo body", DateTimeOffset.UtcNow, false, false, false, null, "m-promo"),
                    "Seasonal promo body", null, [], [], false),
                "raw/msg-promo.eml", CancellationToken.None);
            await store.SaveRawMimeAsync(
                "msg-promo",
                new MemoryStream(Encoding.UTF8.GetBytes("From: promo@newsletter.example.com\r\nList-Id: <offers.example.com>\r\nList-Unsubscribe: <mailto:unsub@offers.example.com>\r\nTo: self@example.com\r\nSubject: Spring catalog\r\n\r\nSeasonal promo body")),
                CancellationToken.None);

            var vm = services.GetRequiredService<MainWindowViewModel>();
            await vm.InitializeAsync();
            await vm.SkipOnboardingCommand.ExecuteAsync(null);
            await WaitUntilAsync(() => vm.Messages.Any(m => m.Id == "msg-promo"));
            return new Wave22InteractionFixture(root, services, vm);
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
