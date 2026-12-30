using System.Diagnostics;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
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

namespace Tapal.UiInteractionTests;

public sealed partial class MessageUndoInteractionTests
{
    [AvaloniaTheory]
    [InlineData(false, false, 1440)]
    [InlineData(false, true, 1440)]
    [InlineData(true, false, 1440)]
    [InlineData(true, true, 1440)]
    [InlineData(false, false, 420)]
    [InlineData(true, true, 420)]
    public async Task Pointer_undo_after_archive_or_trash_restores_message(bool sample, bool trash, int width)
    {
        await using var fixture = await Fixture.CreateAsync(sample, width);
        await fixture.MoveThroughKeyboardAsync(trash);
        var undo = fixture.UndoButton();
        Assert.True(undo.IsEffectivelyVisible);
        Assert.True(undo.IsEffectivelyEnabled);
        Assert.False(string.IsNullOrWhiteSpace(AutomationProperties.GetName(undo)));
        fixture.AssertInsideWindow(undo);
        Assert.Equal(trash ? "trash" : "archive", (await fixture.Store.ReadMessageAsync("message", CancellationToken.None))!.Summary.FolderId);

        var pendingBeforeUndo = await fixture.Store.ListQueuedOperationsAsync(10, CancellationToken.None);
        Assert.Single(pendingBeforeUndo, operation => operation.MessageId == "message");

        fixture.Click(undo);
        await WaitUntilAsync(() => !fixture.ViewModel.HasUndo && !fixture.ViewModel.UndoCommand.IsRunning &&
            fixture.ViewModel.StatusText.Contains("Pending provider moves cancelled before replay: 1", StringComparison.Ordinal));

        var restored = (await fixture.Store.ReadMessageAsync("message", CancellationToken.None))!;
        Assert.Equal("inbox", restored.Summary.FolderId);
        Assert.Equal("Body", restored.PlainTextBody);
        Assert.Empty(await fixture.Store.ListQueuedOperationsAsync(10, CancellationToken.None));
        var terminal = await fixture.Store.ReadQueuedOperationSummariesAsync(
            pendingBeforeUndo.Select(operation => operation.Id).ToArray(), CancellationToken.None);
        Assert.Equal("cancelled", Assert.Single(terminal).QueueStatus);
        Assert.False(fixture.UndoButton().IsEffectivelyVisible);
    }

    [AvaloniaFact]
    public async Task Undo_is_hidden_without_history_and_disabled_during_bulk_work()
    {
        await using var fixture = await Fixture.CreateAsync(false, 1440);
        var undo = fixture.UndoButton();
        Assert.False(undo.IsEffectivelyVisible);
        await fixture.MoveThroughKeyboardAsync(false);
        Assert.True(undo.IsEffectivelyVisible);
        fixture.ViewModel.IsBulkActionRunning = true;
        fixture.Layout();
        Assert.False(undo.IsEffectivelyEnabled);

        fixture.Click(undo);

        Assert.True(fixture.ViewModel.HasUndo);
        Assert.Equal("archive", (await fixture.Store.ReadMessageAsync("message", CancellationToken.None))!.Summary.FolderId);
        fixture.ViewModel.IsBulkActionRunning = false;
        fixture.Layout();
        Assert.True(undo.IsEffectivelyEnabled);
    }

    [AvaloniaFact]
    public async Task Space_on_focused_undo_button_restores_sample_message()
    {
        await using var fixture = await Fixture.CreateAsync(true, 1440);
        await fixture.MoveThroughKeyboardAsync(false);
        var undo = fixture.UndoButton();
        Assert.True(undo.Focus());

        fixture.Window.KeyPressQwerty(PhysicalKey.Space, RawInputModifiers.None);
        fixture.Window.KeyReleaseQwerty(PhysicalKey.Space, RawInputModifiers.None);
        await WaitUntilAsync(() => !fixture.ViewModel.HasUndo && !fixture.ViewModel.UndoCommand.IsRunning &&
            fixture.ViewModel.StatusText.Contains("Pending provider moves cancelled before replay: 1", StringComparison.Ordinal));

        Assert.Equal("inbox", (await fixture.Store.ReadMessageAsync("message", CancellationToken.None))!.Summary.FolderId);
    }

    [AvaloniaFact]
    public async Task Composer_text_undo_does_not_consume_message_move_undo()
    {
        await using var fixture = await Fixture.CreateAsync(true, 1440);
        await fixture.MoveThroughKeyboardAsync(false);
        fixture.Window.KeyPressQwerty(PhysicalKey.N, RawInputModifiers.Control);
        fixture.Window.KeyReleaseQwerty(PhysicalKey.N, RawInputModifiers.Control);
        await WaitUntilAsync(() => fixture.ViewModel.IsComposerOpen);
        fixture.Layout();
        var body = Assert.Single(fixture.View.GetVisualDescendants().OfType<TextBox>(), box => box.Name == "ComposerBodyTextBox");
        Assert.True(body.Focus());
        body.SelectAll();
        fixture.Window.KeyTextInput("Text to undo");
        Assert.Equal("Text to undo", body.Text);

        fixture.Window.KeyPressQwerty(PhysicalKey.Z, RawInputModifiers.Control);
        fixture.Window.KeyReleaseQwerty(PhysicalKey.Z, RawInputModifiers.Control);
        fixture.Layout();

        Assert.NotEqual("Text to undo", body.Text);
        Assert.True(fixture.ViewModel.HasUndo);
        Assert.Equal("archive", (await fixture.Store.ReadMessageAsync("message", CancellationToken.None))!.Summary.FolderId);
        var queued = await fixture.Store.ListQueuedOperationsAsync(10, CancellationToken.None);
        Assert.DoesNotContain(queued, operation => operation.Kind == MessageOperationKind.Restore);
        Assert.Single(queued, operation => operation.Kind == MessageOperationKind.Archive && operation.MessageId == "message");
    }

    [AvaloniaFact]
    public async Task Narrow_palette_pointer_run_restores_message()
    {
        await using var fixture = await Fixture.CreateAsync(false, 420);
        await fixture.MoveThroughKeyboardAsync(false);
        var run = await fixture.OpenUndoPaletteAsync();
        Assert.True(run.IsEffectivelyEnabled);
        fixture.AssertInsideWindow(run);

        var pendingBeforeUndo = await fixture.Store.ListQueuedOperationsAsync(10, CancellationToken.None);
        Assert.Single(pendingBeforeUndo, operation => operation.MessageId == "message");

        fixture.Click(run);
        await WaitUntilAsync(() => !fixture.ViewModel.HasUndo && !fixture.ViewModel.IsCommandPaletteOpen &&
            !fixture.ViewModel.UndoCommand.IsRunning &&
            fixture.ViewModel.StatusText.Contains("Pending provider moves cancelled before replay: 1", StringComparison.Ordinal));

        Assert.Equal("inbox", (await fixture.Store.ReadMessageAsync("message", CancellationToken.None))!.Summary.FolderId);
        Assert.Empty(await fixture.Store.ListQueuedOperationsAsync(10, CancellationToken.None));
        var terminal = await fixture.Store.ReadQueuedOperationSummariesAsync(
            pendingBeforeUndo.Select(operation => operation.Id).ToArray(), CancellationToken.None);
        Assert.Equal("cancelled", Assert.Single(terminal).QueueStatus);
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Palette_run_is_disabled_without_history_or_during_bulk_work(bool busy)
    {
        await using var fixture = await Fixture.CreateAsync(true, 420);
        if (busy)
        {
            await fixture.MoveThroughKeyboardAsync(false);
            fixture.ViewModel.IsBulkActionRunning = true;
        }
        var run = await fixture.OpenUndoPaletteAsync();
        Assert.False(run.IsEffectivelyEnabled);

        fixture.Click(run);

        Assert.True(fixture.ViewModel.IsCommandPaletteOpen);
        Assert.Equal(busy, fixture.ViewModel.HasUndo);
        Assert.Equal(busy ? "archive" : "inbox",
            (await fixture.Store.ReadMessageAsync("message", CancellationToken.None))!.Summary.FolderId);
        fixture.ViewModel.IsBulkActionRunning = false;
    }

    [AvaloniaFact]
    public async Task Compact_reader_app_menu_commands_closes_menu_and_pointer_run_restores_message()
    {
        await using var fixture = await Fixture.CreateAsync(false, 420, includeSecondMessage: true);
        await fixture.MoveThroughKeyboardAsync(false);
        Assert.True(fixture.ViewModel.IsCompactMailboxLayout);
        var messages = Assert.Single(fixture.View.GetVisualDescendants().OfType<ListBox>(),
            list => list.Name == "ConversationMessageList" && list.IsEffectivelyVisible);
        var readerRow = Assert.Single(messages.GetVisualDescendants().OfType<ListBoxItem>(),
            item => item.IsEffectivelyVisible);
        fixture.Click(readerRow);
        await WaitUntilAsync(() => fixture.ViewModel.IsCompactMailboxReaderOpen);
        fixture.Layout();
        var menu = Assert.Single(fixture.View.GetVisualDescendants().OfType<Button>(), button =>
            AutomationProperties.GetName(button) == "Open App Menu" && button.IsEffectivelyVisible);
        fixture.Click(menu);
        await WaitUntilAsync(() => fixture.ViewModel.IsCompactContextRailOpen);
        var commands = Assert.Single(fixture.View.GetVisualDescendants().OfType<Button>(), button =>
            AutomationProperties.GetName(button) == "Open Commands" && button.IsEffectivelyVisible);
        commands.BringIntoView();
        fixture.Layout();
        Assert.True(commands.Focus());
        fixture.Window.KeyPressQwerty(PhysicalKey.Space, RawInputModifiers.None);
        fixture.Window.KeyReleaseQwerty(PhysicalKey.Space, RawInputModifiers.None);
        await WaitUntilAsync(() => fixture.ViewModel.IsCommandPaletteOpen);
        fixture.Layout();

        Assert.False(fixture.ViewModel.IsCompactContextRailOpen);
        var search = Assert.Single(fixture.View.GetVisualDescendants().OfType<TextBox>(), box =>
            AutomationProperties.GetName(box) == "Command search" && box.IsEffectivelyVisible);
        Assert.True(search.Focus());
        fixture.Window.KeyTextInput("undo");
        fixture.Layout();
        Assert.Equal("undo-message", fixture.ViewModel.SelectedCommandPaletteItem?.ActionKey);
        var run = Assert.Single(fixture.View.GetVisualDescendants().OfType<Button>(), button =>
            AutomationProperties.GetName(button) == "Run selected command" && button.IsEffectivelyVisible);
        fixture.AssertInsideWindow(run);
        var pendingBeforeUndo = await fixture.Store.ListQueuedOperationsAsync(10, CancellationToken.None);
        Assert.Single(pendingBeforeUndo, operation => operation.MessageId == "message");
        fixture.Click(run);
        await WaitUntilAsync(() => !fixture.ViewModel.HasUndo && !fixture.ViewModel.UndoCommand.IsRunning &&
            fixture.ViewModel.StatusText.Contains("Pending provider moves cancelled before replay: 1", StringComparison.Ordinal));

        Assert.False(fixture.ViewModel.IsCompactContextRailOpen);
        Assert.False(fixture.ViewModel.IsCommandPaletteOpen);
        Assert.Equal("inbox", (await fixture.Store.ReadMessageAsync("message", CancellationToken.None))!.Summary.FolderId);
        Assert.Empty(await fixture.Store.ListQueuedOperationsAsync(10, CancellationToken.None));
        var terminal = await fixture.Store.ReadQueuedOperationSummariesAsync(
            pendingBeforeUndo.Select(operation => operation.Id).ToArray(), CancellationToken.None);
        Assert.Equal("cancelled", Assert.Single(terminal).QueueStatus);
    }

    [AvaloniaTheory]
    [InlineData(420)]
    [InlineData(1440)]
    public async Task Settings_sections_accept_center_pointer_with_active_scrollbar_and_keyboard(int width)
    {
        await using var fixture = await Fixture.CreateAsync(true, width);
        async Task RenderLayoutAsync()
        {
            fixture.Layout();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick(2);
            // Hit testing uses the compositor scene; yield after scrolling before sampling it.
            await Task.Delay(30);
            fixture.Layout();
        }
        fixture.ViewModel.OpenSettingsCompanionCommand.Execute(null);
        await RenderLayoutAsync();
        var scroller = Assert.Single(fixture.View.GetVisualDescendants().OfType<ScrollViewer>(),
            control => control.Name == "SettingsSectionScroller");
        var sections = new (string Label, string Section)[]
        {
            ("Accounts", "accounts"), ("General", "general"), ("Viewing", "viewing"),
            ("Mail", "mail"), ("Writing", "composing"), ("Rules", "rules"), ("Safety", "safety"),
            ("Notifications", "notifications"), ("Cleanup", "cleanup"), ("Privacy", "privacy"),
            ("Helpers", "agents"), ("Support", "diagnostics"), ("About Tapal", "about")
        };
        foreach (var (label, section) in sections)
        {
            var button = Assert.Single(fixture.View.GetVisualDescendants().OfType<Button>(),
                control => control.Classes.Contains("SettingsNavButton") && Equals(control.Content, label));
            button.BringIntoView();
            await RenderLayoutAsync();
            if (width == 420)
            {
                var bar = Assert.Single(scroller.GetVisualDescendants().OfType<ScrollBar>(),
                    control => control.Name == "PART_HorizontalScrollBar");
                Assert.True(bar.IsEffectivelyVisible);
                var barCenter = bar.TranslatePoint(new Point(bar.Bounds.Width / 2, bar.Bounds.Height / 2), fixture.Window)!.Value;
                fixture.Window.MouseMove(barCenter);
                await RenderLayoutAsync();
                var buttonTop = button.TranslatePoint(default, fixture.Window)!.Value;
                var barTop = bar.TranslatePoint(default, fixture.Window)!.Value;
                Assert.True(buttonTop.Y + button.Bounds.Height <= barTop.Y + 0.5,
                    $"{label}: the active horizontal scrollbar must not overlap the tab's activation area.");
            }
            var center = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), fixture.Window)!.Value;
            var hit = fixture.Window.InputHitTest(center) as Visual;
            Assert.True(hit == button || hit?.GetVisualAncestors().Contains(button) == true,
                $"{label}: center {center}, bounds {button.Bounds}, scroller {scroller.Bounds}, offset {scroller.Offset}, section {fixture.ViewModel.SelectedSettingsSection}; hit {hit?.GetType().Name}; ancestors {string.Join(",", hit?.GetVisualAncestors().Select(v => v is Button b ? $"Button:{b.Content}" : v.GetType().Name) ?? [])}.");
            var clicks = 0;
            button.Click += (_, _) => clicks++;
            fixture.Click(button);
            await fixture.ViewModel.WaitForNativeAccessibilityActionAsync(CancellationToken.None);
            await RenderLayoutAsync();
            Assert.Equal(1, clicks);
            Assert.Equal(section, fixture.ViewModel.SelectedSettingsSection);
        }
        if (width == 420) Assert.True(scroller.Offset.X > 0, "The final section must remain reachable after horizontal scrolling.");

        foreach (var (label, section) in sections.Reverse())
        {
            var button = Assert.Single(fixture.View.GetVisualDescendants().OfType<Button>(),
                control => control.Classes.Contains("SettingsNavButton") && Equals(control.Content, label));
            Assert.True(button.Focus());
            fixture.Window.KeyPressQwerty(PhysicalKey.Space, RawInputModifiers.None);
            fixture.Window.KeyReleaseQwerty(PhysicalKey.Space, RawInputModifiers.None);
            await fixture.ViewModel.WaitForNativeAccessibilityActionAsync(CancellationToken.None);
            await RenderLayoutAsync();
            Assert.Equal(section, fixture.ViewModel.SelectedSettingsSection);
        }
        // Exercise both responsive transitions on the same live view.
        foreach (var nextWidth in new[] { width == 420 ? 1440 : 420, width })
        {
            fixture.Window.Width = nextWidth;
            await RenderLayoutAsync();
            var support = Assert.Single(fixture.View.GetVisualDescendants().OfType<Button>(),
                control => control.Classes.Contains("SettingsNavButton") && Equals(control.Content, "Support"));
            support.BringIntoView();
            await RenderLayoutAsync();
            var horizontal = Assert.Single(scroller.GetVisualDescendants().OfType<ScrollBar>(),
                control => control.Name == "PART_HorizontalScrollBar");
            Assert.Equal(nextWidth == 420, horizontal.IsEffectivelyVisible);
            if (nextWidth == 420)
            {
                var barCenter = horizontal.TranslatePoint(new Point(horizontal.Bounds.Width / 2, horizontal.Bounds.Height / 2), fixture.Window)!.Value;
                fixture.Window.MouseMove(barCenter);
                await RenderLayoutAsync();
                Assert.True(support.TranslatePoint(default, fixture.Window)!.Value.Y + support.Bounds.Height <=
                    horizontal.TranslatePoint(default, fixture.Window)!.Value.Y + 0.5);
            }
            fixture.Click(support);
            await fixture.ViewModel.WaitForNativeAccessibilityActionAsync(CancellationToken.None);
            await RenderLayoutAsync();
            Assert.Equal("diagnostics", fixture.ViewModel.SelectedSettingsSection);
            fixture.ViewModel.ShowSettingsSectionCommand.Execute("accounts");
            await RenderLayoutAsync();
        }
        var back = Assert.Single(fixture.View.GetVisualDescendants().OfType<Button>(),
            control => Equals(control.Content, "Back to Mail") && control.IsEffectivelyVisible);
        fixture.Click(back);
        Assert.False(fixture.ViewModel.IsSettingsSection);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var timer = Stopwatch.StartNew();
        while (!condition() && timer.Elapsed < TimeSpan.FromSeconds(10))
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(10);
        }
        Assert.True(condition(), "The expected UI state did not settle within ten seconds.");
        Dispatcher.UIThread.RunJobs();
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly string root;
        private readonly ServiceProvider services;
        public MainWindowViewModel ViewModel { get; }
        public ILocalMailStore Store { get; }
        public MainWindow View { get; }
        public Window Window { get; }

        private Fixture(string root, ServiceProvider services, MainWindowViewModel vm, ILocalMailStore store, int width)
        {
            this.root = root;
            this.services = services;
            ViewModel = vm;
            Store = store;
            View = new MainWindow { DataContext = vm };
            Window = new Window { Width = width, Height = 900, Content = View };
            Window.Show();
            Layout();
        }

        public static async Task<Fixture> CreateAsync(bool sample, int width, bool includeSecondMessage = false)
        {
            var root = Directory.CreateTempSubdirectory("tapal-undo-interaction-").FullName;
            var services = AppCompositionRoot.Build(root, liveUiPresentationActor: true);
            var store = services.GetRequiredService<ILocalMailStore>();
            await store.InitializeAsync(CancellationToken.None);
            var accountId = sample ? "local-work" : "work";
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
                new("trash", accountId, "Trash", WellKnownFolder.Trash, "Trash", 0, 0)
            ], CancellationToken.None);
            var summary = new MailMessageSummary("message", accountId, "inbox", "sender@example.com",
                ["self@example.com"], [], "Move this message", "Body", DateTimeOffset.UtcNow,
                true, false, false, null, "42");
            await store.UpsertMessageAsync(new(summary, "Body", null, [], [], false), null, CancellationToken.None);
            if (includeSecondMessage)
            {
                var second = summary with { Id = "second-message", Subject = "Reader remains available", ProviderMessageId = "43" };
                await store.UpsertMessageAsync(new(second, "Other body", null, [], [], false),
                    null, CancellationToken.None);
            }
            var vm = services.GetRequiredService<MainWindowViewModel>();
            await vm.InitializeAsync();
            await vm.SkipOnboardingCommand.ExecuteAsync(null);
            vm.SelectedMessage = Assert.Single(vm.Messages, message => message.Id == "message");
            var fixture = new Fixture(root, services, vm, store, width);
            await Task.Yield();
            fixture.Layout();
            return fixture;
        }

        public Button UndoButton() => Assert.Single(View.GetVisualDescendants().OfType<Button>(),
            button => button.Name == "UndoMessageButton");

        public async Task MoveThroughKeyboardAsync(bool trash)
        {
            // Route actual input through MainWindow's existing shortcuts, not command.Execute.
            var focusTarget = View.GetVisualDescendants().OfType<Button>().First(button => button.IsEffectivelyVisible && button.IsEffectivelyEnabled);
            Assert.True(focusTarget.Focus());
            var key = trash ? PhysicalKey.Delete : PhysicalKey.A;
            var modifiers = trash ? RawInputModifiers.None : RawInputModifiers.Control | RawInputModifiers.Shift;
            Window.KeyPressQwerty(key, modifiers);
            Window.KeyReleaseQwerty(key, modifiers);
            if (trash)
            {
                await WaitUntilAsync(() => ViewModel.IsDestructiveConfirmationOpen);
                Layout();
                var confirm = Assert.Single(View.GetVisualDescendants().OfType<Button>(), button =>
                    AutomationProperties.GetName(button) == "Confirm destructive action" && button.IsEffectivelyVisible);
                Click(confirm);
            }
            await WaitUntilAsync(() => ViewModel.HasUndo && ViewModel.CanUndoMessage &&
                !ViewModel.IsBulkActionRunning && !ViewModel.ArchiveCommand.IsRunning &&
                !ViewModel.ConfirmDestructiveActionCommand.IsRunning && !ViewModel.MailLoading.IsLoading);
            Layout();
        }

        public async Task<Button> OpenUndoPaletteAsync()
        {
            var focusTarget = View.GetVisualDescendants().OfType<Button>().First(button =>
                button.IsEffectivelyVisible && button.IsEffectivelyEnabled);
            Assert.True(focusTarget.Focus());
            Window.KeyPressQwerty(PhysicalKey.K, RawInputModifiers.Control);
            Window.KeyReleaseQwerty(PhysicalKey.K, RawInputModifiers.Control);
            await WaitUntilAsync(() => ViewModel.IsCommandPaletteOpen);
            Layout();
            var search = Assert.Single(View.GetVisualDescendants().OfType<TextBox>(), box =>
                AutomationProperties.GetName(box) == "Command search" && box.IsEffectivelyVisible);
            Assert.True(search.Focus());
            Window.KeyTextInput("undo");
            Layout();
            Assert.Equal("undo-message", ViewModel.SelectedCommandPaletteItem?.ActionKey);
            return Assert.Single(View.GetVisualDescendants().OfType<Button>(), button =>
                AutomationProperties.GetName(button) == "Run selected command" && button.IsEffectivelyVisible);
        }

        public void Layout()
        {
            Dispatcher.UIThread.RunJobs();
            Window.UpdateLayout();
        }

        public void AssertInsideWindow(Control control)
        {
            var point = control.TranslatePoint(default, Window);
            Assert.NotNull(point);
            Assert.True(control.Bounds.Width > 0 && control.Bounds.Height > 0);
            Assert.InRange(point.Value.X, 0, Window.ClientSize.Width - control.Bounds.Width + 0.5);
            Assert.InRange(point.Value.Y, 0, Window.ClientSize.Height - control.Bounds.Height + 0.5);
        }

        public void Click(Control control)
        {
            Layout();
            var center = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), Window);
            Assert.NotNull(center);
            Window.MouseDown(center.Value, MouseButton.Left);
            Window.MouseUp(center.Value, MouseButton.Left);
            Layout();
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
