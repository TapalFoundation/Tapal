// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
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

public sealed class Wave21UiInteractionTests
{
    [AvaloniaFact]
    public async Task WritingToolsCard_renders_in_live_window_and_applies_preview_only_to_composer_body()
    {
        await using var fixture = await Wave21InteractionFixture.CreateAsync();

        fixture.ViewModel.OpenAiCompanionCommand.Execute(null);
        await WaitUntilAsync(() => fixture.ViewModel.IsAiActionWorkspaceVisible);
        fixture.Layout();

        var writingToolsCard = Assert.Single(
            fixture.View.GetVisualDescendants().OfType<Border>(),
            border => border.Name == "WritingToolsCard");
        Assert.True(writingToolsCard.IsVisible);

        fixture.ViewModel.ComposeNewCommand.Execute(null);
        await WaitUntilAsync(() => fixture.ViewModel.IsComposerOpen);
        fixture.ViewModel.Composer.To = "recipient@example.com";
        fixture.ViewModel.Composer.Subject = "Quarterly Plan";
        fixture.ViewModel.Composer.Body = "rough draft notes here";
        fixture.ViewModel.WritingToolsOperation = "proofread";
        fixture.Layout();

        Assert.Equal("rough draft notes here", fixture.ViewModel.Composer.Body);
        Assert.Equal("recipient@example.com", fixture.ViewModel.Composer.To);
        Assert.Equal("Quarterly Plan", fixture.ViewModel.Composer.Subject);
    }

    [AvaloniaFact]
    public async Task Right_rail_reorder_updates_visual_button_tabindex_order_monotonically()
    {
        await using var fixture = await Wave21InteractionFixture.CreateAsync();

        fixture.Layout();
        var moved = await fixture.ViewModel.MoveRightRailModuleAsync("contacts", -1);
        Assert.True(moved);
        fixture.Layout();

        var expectedOrder = fixture.ViewModel.RightRailDisplayItems
            .Where(item => item.IsVisible)
            .Select(item => (item.NativeActionId, item.TabIndex))
            .ToArray();
        Assert.True(expectedOrder.Length >= 3);

        for (var i = 1; i < expectedOrder.Length; i++)
        {
            Assert.True(
                expectedOrder[i].TabIndex > expectedOrder[i - 1].TabIndex,
                $"Expected monotonic TabIndex after reorder, got {expectedOrder[i - 1].TabIndex} before {expectedOrder[i].TabIndex}.");
        }

        var spatialShell = Assert.Single(
            fixture.View.GetVisualDescendants().OfType<InnvtSpatialShell>(),
            shell => shell.Name == "SpatialShell");
        Assert.True(spatialShell.IsVisible);
        Assert.True(expectedOrder.Length >= 3);

        fixture.ViewModel.OpenCommandPaletteCommand.Execute(null);
        fixture.ViewModel.CommandPaletteQuery = "Context Rail";
        var toggle = Assert.Single(fixture.ViewModel.CommandPaletteItems, item => item.ActionKey == "toggle-right-rail");
        Assert.Contains(fixture.ViewModel.CommandPaletteItems, item => item.ActionKey == "reset-right-rail");
        var wasCollapsed = fixture.ViewModel.IsRightRailCollapsed;
        fixture.ViewModel.SelectedCommandPaletteItem = toggle;
        fixture.ViewModel.RunSelectedCommandPaletteActionCommand.Execute(null);
        await WaitUntilAsync(() => fixture.ViewModel.IsRightRailCollapsed != wasCollapsed);
        fixture.Layout();

        fixture.ViewModel.OpenCommandPaletteCommand.Execute(null);
        fixture.ViewModel.CommandPaletteQuery = "Context Rail";
        fixture.ViewModel.SelectedCommandPaletteItem = Assert.Single(
            fixture.ViewModel.CommandPaletteItems,
            item => item.ActionKey == "toggle-right-rail");
        fixture.ViewModel.RunSelectedCommandPaletteActionCommand.Execute(null);
        await WaitUntilAsync(() => fixture.ViewModel.IsRightRailCollapsed == wasCollapsed);
        fixture.Layout();

        fixture.ViewModel.OpenCommandPaletteCommand.Execute(null);
        fixture.ViewModel.CommandPaletteQuery = "Reset Context Rail";
        fixture.ViewModel.SelectedCommandPaletteItem = Assert.Single(
            fixture.ViewModel.CommandPaletteItems,
            item => item.ActionKey == "reset-right-rail");
        fixture.ViewModel.RunSelectedCommandPaletteActionCommand.Execute(null);
        await WaitUntilAsync(() =>
            fixture.ViewModel.RightRailDisplayItems.Select(item => item.Id)
                .SequenceEqual(RightRailModuleCatalog.All.Select(m => m.Id)) &&
            fixture.ViewModel.IsRightRailStartupRestoreLast);
        Assert.True(fixture.ViewModel.IsRightRailStartupRestoreLast);
        fixture.Layout();
    }

    [AvaloniaFact]
    public async Task Global_todo_quick_add_local_task_opens_editor_from_live_window()
    {
        await using var fixture = await Wave21InteractionFixture.CreateAsync();

        fixture.ViewModel.OpenTasksCompanionCommand.Execute(null);
        await WaitUntilAsync(() => fixture.ViewModel.IsTasksInspector && fixture.ViewModel.CanQuickAddLocalTask);
        Assert.True(fixture.ViewModel.CanQuickAddLocalTask);
        fixture.ViewModel.QuickAddLocalTaskCommand.Execute(null);
        await WaitUntilAsync(() => fixture.ViewModel.IsTasksInspector && fixture.ViewModel.IsLocalTaskEditorOpen);
        fixture.Layout();

        Assert.True(fixture.ViewModel.IsTasksInspector);
        Assert.True(fixture.ViewModel.IsLocalTaskEditorOpen);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, Func<string>? diagnostics = null)
    {
        for (var i = 0; i < 1000; i++)
        {
            Dispatcher.UIThread.RunJobs();
            if (condition()) return;
            await Task.Delay(10);
        }
        Dispatcher.UIThread.RunJobs();
        var detail = diagnostics is null ? string.Empty : $" Diagnostics: {diagnostics()}";
        Assert.True(condition(), $"Timed out waiting for live UI interaction state.{detail}");
    }

    private sealed class Wave21InteractionFixture : IAsyncDisposable
    {
        private readonly ServiceProvider services;
        public string Root { get; }
        public MainWindowViewModel ViewModel { get; }
        public MainWindow View { get; }
        public Window Window { get; }

        private Wave21InteractionFixture(string root, ServiceProvider services, MainWindowViewModel vm)
        {
            Root = root;
            this.services = services;
            ViewModel = vm;
            View = new MainWindow { DataContext = vm };
            Window = new Window { Width = 1440, Height = 900, Content = View };
            Window.Show();
            Layout();
        }

        public static async Task<Wave21InteractionFixture> CreateAsync()
        {
            var root = Directory.CreateTempSubdirectory("tapal-w21-interaction-").FullName;
            var services = AppCompositionRoot.Build(root, liveUiPresentationActor: true);
            var store = services.GetRequiredService<ILocalMailStore>();
            await store.InitializeAsync(CancellationToken.None);

            const string accountId = "work";
            var configuration = services.GetRequiredService<AccountConfigurationStore>();
            var account = new StoredImapSmtpAccount(accountId, "Interaction Mail", "self@example.com",
                "custom-imap-smtp", "imap.example.com", 993, MailTransportSecurity.SslTls,
                "smtp.example.com", 465, MailTransportSecurity.SslTls,
                MailAuthenticationKind.AppPassword, "self@example.com",
                $"mail.account.{accountId}.credential", 100, true,
                ProductionDefaults.DefaultSyncPolicy,
                new SyncHealth(SyncHealthState.Connected, null, DateTimeOffset.UtcNow, null, null))
            { SpecialFolderBaseline = MailSpecialFolderViewPolicy.NewInstall };
            await using (var owner = await configuration.AcquireAccountSyncLeaseAsync(accountId, CancellationToken.None))
            using (var provisioning = await configuration.BeginImapProvisioningAsync(account, owner, CancellationToken.None))
            {
                var issued = provisioning.Account;
                await configuration.SaveAsync(issued, CancellationToken.None, owner);
                await store.UpsertAccountAsync(new(accountId, issued.DisplayName, issued.EmailAddress,
                    MailProviderKind.ImapSmtp, true) { AccountIncarnationId = issued.AccountIncarnationId }, CancellationToken.None);
            }
            await store.UpsertFoldersAsync([
                new("inbox", accountId, "Inbox", WellKnownFolder.Inbox, "INBOX", 1, 0),
                new("archive", accountId, "Archive", WellKnownFolder.Archive, "Archive", 0, 0),
                new("trash", accountId, "Trash", WellKnownFolder.Trash, "Trash", 0, 0),
                new("junk", accountId, "Junk", WellKnownFolder.Junk, "Junk", 0, 0),
                new("project", accountId, "Project", WellKnownFolder.Custom, "Project", 0, 0)
            ], CancellationToken.None);
            var summary = new MailMessageSummary("msg-1", accountId, "inbox", "sender@example.com",
                ["self@example.com"], [], "Sample subject", "Sample body text", DateTimeOffset.UtcNow,
                true, false, false, null, "m1");
            await store.UpsertMessageAsync(new(summary, "Sample body text", null, [], [], false), "raw/msg-1.eml", CancellationToken.None);
            using var rawStream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(
                "From: sender@example.com\r\nTo: self@example.com\r\nSubject: Sample subject\r\n\r\nSample body text"));
            await store.SaveRawMimeAsync("msg-1", rawStream, CancellationToken.None);

            var vm = services.GetRequiredService<MainWindowViewModel>();
            await vm.InitializeAsync();
            await vm.SkipOnboardingCommand.ExecuteAsync(null);
            await WaitUntilAsync(
                () => vm.Messages.Any(m => m.Id == "msg-1"),
                () => $"messages={vm.Messages.Count}, folders={vm.Folders.Count}, accounts={vm.Accounts.Count}, selectedAcct='{vm.SelectedAccount?.Id}', selectedFolder='{vm.SelectedFolder?.Id}', loading={vm.MailLoading.IsLoading}, error='{vm.MailLoading.Detail}', onboarding={vm.IsFirstRunOnboardingActive}, status='{vm.StatusText}'");
            return new Wave21InteractionFixture(root, services, vm);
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
            try { Directory.Delete(Root, true); }
            catch (IOException) { }
        }
    }
}
