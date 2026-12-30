using Avalonia;
using Avalonia.Automation;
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

namespace Tapal.UiInteractionTests;

public sealed class Wave18Batch2LiveInteractionTests
{
    [AvaloniaFact]
    public async Task Explicit_folder_move_and_destructive_delete_confirmation_work_in_live_window()
    {
        await using var fixture = await InteractionFixture.CreateAsync();

        var projectTarget = Assert.Single(fixture.ViewModel.MoveTargets, target => target.FolderId == "project");
        fixture.ViewModel.SelectedMoveTarget = projectTarget;
        fixture.Layout();

        await fixture.ViewModel.MoveToSelectedFolderCommand.ExecuteAsync(null);
        await WaitUntilAsync(() =>
            !fixture.ViewModel.IsBulkActionRunning &&
            fixture.ViewModel.BulkActionStatus.Contains("Local moves acknowledged: 1", StringComparison.Ordinal));

        var moved = await fixture.Store.ReadMessageAsync("message", CancellationToken.None);
        Assert.NotNull(moved);
        Assert.Equal("project", moved!.Summary.FolderId);

        await WaitUntilAsync(() =>
            !fixture.ViewModel.MailLoading.IsLoading &&
            fixture.ViewModel.Messages.Any(item => item.Id == "message-delete"));
        var deleteRow = Assert.Single(fixture.ViewModel.Messages, item => item.Id == "message-delete");
        fixture.ViewModel.SelectedMessage = deleteRow;
        await WaitUntilAsync(() =>
            fixture.ViewModel.HasSelectedMessage &&
            fixture.ViewModel.SelectedMessageDetail.MessageId == "message-delete" &&
            fixture.ViewModel.SelectedMessageDetail.HasUsableProjection);
        fixture.Layout();

        var focusTarget = fixture.View.GetVisualDescendants().OfType<Button>()
            .First(button => button.IsEffectivelyVisible && button.IsEffectivelyEnabled);
        Assert.True(focusTarget.Focus());
        fixture.Window.KeyPressQwerty(PhysicalKey.Delete, RawInputModifiers.None);
        fixture.Window.KeyReleaseQwerty(PhysicalKey.Delete, RawInputModifiers.None);
        await WaitUntilAsync(() => fixture.ViewModel.IsDestructiveConfirmationOpen);
        fixture.Layout();

        fixture.ViewModel.CancelDestructiveActionCommand.Execute(null);
        fixture.Layout();
        Assert.False(fixture.ViewModel.IsDestructiveConfirmationOpen);
        Assert.Equal("inbox", (await fixture.Store.ReadMessageAsync("message-delete", CancellationToken.None))!.Summary.FolderId);

        Assert.True(focusTarget.Focus());
        fixture.Window.KeyPressQwerty(PhysicalKey.Delete, RawInputModifiers.None);
        fixture.Window.KeyReleaseQwerty(PhysicalKey.Delete, RawInputModifiers.None);
        await WaitUntilAsync(() => fixture.ViewModel.IsDestructiveConfirmationOpen);
        fixture.Layout();

        var confirmDelete = Assert.Single(fixture.View.GetVisualDescendants().OfType<Button>(), button =>
            AutomationProperties.GetName(button) == "Confirm destructive action" && button.IsEffectivelyVisible);
        confirmDelete.BringIntoView();
        fixture.Layout();
        Assert.True(confirmDelete.IsEffectivelyEnabled);
        fixture.AssertInsideWindow(confirmDelete);
        fixture.Click(confirmDelete);

        await WaitUntilAsync(() =>
            !fixture.ViewModel.IsDestructiveConfirmationOpen &&
            !fixture.ViewModel.ConfirmDestructiveActionCommand.IsRunning &&
            fixture.ViewModel.BulkActionStatus.Contains("Local moves acknowledged: 1", StringComparison.Ordinal),
            () => $"open={fixture.ViewModel.IsDestructiveConfirmationOpen}, running={fixture.ViewModel.ConfirmDestructiveActionCommand.IsRunning}, canConfirm={fixture.ViewModel.DestructiveConfirmation.CanConfirm}, bulk='{fixture.ViewModel.BulkActionStatus}', status='{fixture.ViewModel.StatusText}', hasUndo={fixture.ViewModel.HasUndo}, loading={fixture.ViewModel.MailLoading.IsLoading}");
        Assert.Equal("trash", (await fixture.Store.ReadMessageAsync("message-delete", CancellationToken.None))!.Summary.FolderId);
    }

    [AvaloniaFact]
    public async Task Loaded_results_mbox_and_print_pdf_exports_create_owner_only_files_from_live_window()
    {
        await using var fixture = await InteractionFixture.CreateAsync();

        await fixture.ViewModel.ExportCurrentMailboxMboxCommand.ExecuteAsync(null);
        await fixture.ViewModel.PrintSelectedMessageCommand.ExecuteAsync(null);
        fixture.Layout();

        var mboxDir = Path.Combine(fixture.Root, "data", "exports", "mailboxes");
        var printDir = Path.Combine(fixture.Root, "data", "exports", "print");
        var mboxFile = Assert.Single(Directory.GetFiles(mboxDir, "*.mbox"));
        var printFile = Assert.Single(Directory.GetFiles(printDir, "*.pdf"));

        Assert.Contains("From ", await File.ReadAllTextAsync(mboxFile), StringComparison.Ordinal);
        Assert.Contains("Move this message", await File.ReadAllTextAsync(mboxFile), StringComparison.Ordinal);
        Assert.StartsWith("%PDF-1.4", await File.ReadAllTextAsync(printFile), StringComparison.Ordinal);
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(mboxFile));
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(printFile));
        }
    }

    [AvaloniaFact]
    public async Task Blocked_sender_cleanup_confirmation_and_confirm_work_in_live_window()
    {
        await using var fixture = await InteractionFixture.CreateAsync();

        fixture.ViewModel.ShowSettingsSectionCommand.Execute("safety");
        fixture.ViewModel.SenderPreferenceEmail = "sender@example.com";
        fixture.ViewModel.SelectedSenderPreferenceKind = SenderPreferenceKind.Blocked;
        await fixture.ViewModel.SaveSenderPreferenceCommand.ExecuteAsync(null);
        await WaitUntilAsync(() => fixture.ViewModel.SenderPreferences.Any(item =>
            item.EmailAddress == "sender@example.com" && item.Kind == nameof(SenderPreferenceKind.Blocked)));

        await fixture.ViewModel.ApplyBlockedSendersCommand.ExecuteAsync(null);
        await WaitUntilAsync(() => fixture.ViewModel.IsBlockedSenderApplyConfirmationOpen);
        fixture.Layout();

        fixture.ViewModel.CancelApplyBlockedSendersCommand.Execute(null);
        fixture.Layout();
        Assert.False(fixture.ViewModel.IsBlockedSenderApplyConfirmationOpen);
        Assert.Equal("inbox", (await fixture.Store.ReadMessageAsync("message", CancellationToken.None))!.Summary.FolderId);

        await fixture.ViewModel.ApplyBlockedSendersCommand.ExecuteAsync(null);
        await WaitUntilAsync(() => fixture.ViewModel.IsBlockedSenderApplyConfirmationOpen);
        fixture.Layout();

        var confirmCleanup = Assert.Single(fixture.View.GetVisualDescendants().OfType<Button>(), button =>
            AutomationProperties.GetName(button) == "Confirm blocked sender cleanup" && button.IsEffectivelyVisible);
        confirmCleanup.BringIntoView();
        fixture.Layout();
        fixture.AssertInsideWindow(confirmCleanup);
        fixture.Click(confirmCleanup);

        await WaitUntilAsync(() =>
            !fixture.ViewModel.IsBlockedSenderApplyConfirmationOpen &&
            !fixture.ViewModel.ConfirmApplyBlockedSendersCommand.IsRunning &&
            fixture.ViewModel.StatusText == "Blocked sender cleanup complete");

        Assert.Equal("Blocked sender cleanup complete", fixture.ViewModel.StatusText);
        Assert.Contains("Moved 1 loaded message(s)", fixture.ViewModel.SenderPreferenceStatus, StringComparison.Ordinal);
        Assert.Equal("junk", (await fixture.Store.ReadMessageAsync("message", CancellationToken.None))!.Summary.FolderId);
    }

    [AvaloniaFact]
    public void PrintablePdfComposer_enforces_subset_bounds_and_emits_valid_pdf_header()
    {
        Assert.True(PrintablePdfComposer.TryCreate("Hello Café — €100", out var pdf, out var failure));
        Assert.Equal(PrintablePdfComposer.Failure.None, failure);
        var text = System.Text.Encoding.ASCII.GetString(pdf, 0, Math.Min(pdf.Length, 16));
        Assert.StartsWith("%PDF-1.4", text, StringComparison.Ordinal);

        Assert.False(PrintablePdfComposer.TryCreate("Unsupported 😀 emoji", out _, out var unsupportedFailure));
        Assert.Equal(PrintablePdfComposer.Failure.UnsupportedText, unsupportedFailure);

        Assert.False(PrintablePdfComposer.TryCreate(
            new string('A', PrintablePdfComposer.MaximumInputCharacters + 1), out _, out var largeFailure));
        Assert.Equal(PrintablePdfComposer.Failure.TooLarge, largeFailure);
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
        Assert.True(condition(), $"The expected live UI state did not settle within ten seconds.{detail}");
    }

    private sealed class InteractionFixture : IAsyncDisposable
    {
        private readonly ServiceProvider services;
        public string Root { get; }
        public MainWindowViewModel ViewModel { get; }
        public ILocalMailStore Store { get; }
        public MainWindow View { get; }
        public Window Window { get; }

        private InteractionFixture(string root, ServiceProvider services, MainWindowViewModel vm, ILocalMailStore store)
        {
            Root = root;
            this.services = services;
            ViewModel = vm;
            Store = store;
            View = new MainWindow { DataContext = vm };
            Window = new Window { Width = 1440, Height = 900, Content = View };
            Window.Show();
            Layout();
        }

        public static async Task<InteractionFixture> CreateAsync()
        {
            var root = Directory.CreateTempSubdirectory("tapal-w18-interaction-").FullName;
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
                new("inbox", accountId, "Inbox", WellKnownFolder.Inbox, "INBOX", 2, 0),
                new("archive", accountId, "Archive", WellKnownFolder.Archive, "Archive", 0, 0),
                new("trash", accountId, "Trash", WellKnownFolder.Trash, "Trash", 0, 0),
                new("junk", accountId, "Junk", WellKnownFolder.Junk, "Junk", 0, 0),
                new("project", accountId, "Project", WellKnownFolder.Custom, "Project", 0, 0)
            ], CancellationToken.None);
            var summary = new MailMessageSummary("message", accountId, "inbox", "sender@example.com",
                ["self@example.com"], [], "Move this message", "Body", DateTimeOffset.UtcNow,
                true, false, false, null, "42");
            await store.UpsertMessageAsync(new(summary, "Body", null, [], [], false), "raw/message.eml", CancellationToken.None);
            using var rawStream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(
                "From: sender@example.com\r\nTo: self@example.com\r\nSubject: Move this message\r\n\r\nBody"));
            await store.SaveRawMimeAsync("message", rawStream, CancellationToken.None);
            var deleteSummary = new MailMessageSummary("message-delete", accountId, "inbox", "delete-sender@example.com",
                ["self@example.com"], [], "Delete this message", "Delete body", DateTimeOffset.UtcNow.AddMinutes(-1),
                true, false, false, null, "43");
            await store.UpsertMessageAsync(new(deleteSummary, "Delete body", null, [], [], false), "raw/message-delete.eml", CancellationToken.None);
            using var deleteRawStream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(
                "From: delete-sender@example.com\r\nTo: self@example.com\r\nSubject: Delete this message\r\n\r\nDelete body"));
            await store.SaveRawMimeAsync("message-delete", deleteRawStream, CancellationToken.None);
            var vm = services.GetRequiredService<MainWindowViewModel>();
            await vm.InitializeAsync();
            await vm.SkipOnboardingCommand.ExecuteAsync(null);
            await WaitUntilAsync(() => vm.Messages.Any(m => m.Id == "message"));
            vm.SelectedMessage = Assert.Single(vm.Messages, message => message.Id == "message");
            await WaitUntilAsync(() => vm.HasSelectedMessage && vm.SelectedMessageDetail.HasUsableProjection);
            return new InteractionFixture(root, services, vm, store);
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
            try { Directory.Delete(Root, true); }
            catch (IOException) { }
        }
    }
}
