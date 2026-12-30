using System.Text;
using System.Windows.Input;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using Tapal.App.Composition;
using Tapal.App.Services;
using Tapal.App.ViewModels;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Providers.ImapSmtp.Configuration;

namespace Tapal.UiTests;

public sealed class ReplyForwardTests
{
    [Fact]
    public async Task Reply_all_includes_original_to_and_cc_once_and_excludes_own_accounts_and_aliases()
    {
        await using var fixture = await Fixture.CreateAsync();
        var vm = fixture.ViewModel;
        vm.ComposerIdentities.Add(new ComposerIdentityViewModel("alias", "work", "Alias", "alias@example.com", "Alias", ""));

        await ((IAsyncRelayCommand)vm.ReplyAllCommand).ExecuteAsync(null);

        Assert.Equal("sender@example.com, teammate@example.com", vm.Composer.To);
        Assert.Equal("reviewer@example.com", vm.Composer.Cc);
        Assert.Empty(vm.Composer.Bcc);
        Assert.Equal("self@example.com", vm.Composer.From);
        Assert.Empty(vm.Composer.Attachments);
    }

    [Fact]
    public async Task Reply_all_uses_selected_summary_even_when_reader_detail_has_not_loaded()
    {
        await using var fixture = await Fixture.CreateAsync();
        var vm = fixture.ViewModel;
        vm.SelectedMessage = new MessageRowViewModel(fixture.Message.Summary with
        {
            Id = "outgoing",
            From = "Self <SELF@example.com>",
            To = ["Recipient <recipient@example.com>", "self@example.com"],
            Cc = ["Recipient again <RECIPIENT@example.com>", "second@example.com"]
        });

        await ((IAsyncRelayCommand)vm.ReplyAllCommand).ExecuteAsync(null);

        Assert.False(vm.IsComposerOpen);
        Assert.Empty(vm.Composer.To);
        Assert.Empty(vm.Composer.Cc);
        Assert.Contains("Refresh and verify the original message", vm.StatusText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Forward_preserves_all_attachment_bytes_and_metadata_in_local_draft_payload()
    {
        await using var fixture = await Fixture.CreateAsync();
        var first = Encoding.UTF8.GetBytes("Forwarded report: résumé.");
        var second = Encoding.UTF8.GetBytes("column,value\nhello,world");
        await fixture.Store.SaveAttachmentAsync("message", "report.txt", "text/plain", new MemoryStream(first), CancellationToken.None);
        await fixture.Store.SaveAttachmentAsync("message", "data.csv", "text/csv", new MemoryStream(second), CancellationToken.None);
        await fixture.ReloadSelectedMessageAsync(expectedAttachmentCount: 2);

        await ExecuteForwardAsync(fixture.ViewModel);

        var vm = fixture.ViewModel;
        Assert.True(vm.IsComposerOpen);
        Assert.Equal("Fwd: Discussion", vm.Composer.Subject);
        Assert.Contains("Original complete body", vm.Composer.Body, StringComparison.Ordinal);
        Assert.Empty(vm.Composer.To);
        Assert.Equal(2, vm.Composer.Attachments.Count);
        Assert.Equal(first, Assert.Single(vm.Composer.Attachments, item => item.FileName == "report.txt").Content);
        Assert.Equal(second, Assert.Single(vm.Composer.Attachments, item => item.FileName == "data.csv").Content);
        await vm.SaveDraftCommand.ExecuteAsync(null);
        var queued = Assert.Single(await fixture.Store.ListQueuedOperationsAsync(20, CancellationToken.None), item => item.Kind == MessageOperationKind.SaveDraft);
        var request = ProviderNeutralMailOperationPayloads.Deserialize<SaveDraftOperation>(queued).Draft;
        Assert.Equal(2, request.Attachments.Count);
        Assert.Contains(request.Attachments, item => item.FileName == "report.txt" && item.ContentType == "text/plain" && item.Content.SequenceEqual(first));
        Assert.Contains(request.Attachments, item => item.FileName == "data.csv" && item.ContentType == "text/csv" && item.Content.SequenceEqual(second));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("unsafe-name")]
    [InlineData("unsafe-bytes")]
    public async Task Forward_missing_or_unsafe_attachment_preserves_existing_composer_and_explains_failure(string failure)
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.Store.SaveAttachmentAsync("message", "safe.txt", "text/plain", new MemoryStream(Encoding.UTF8.GetBytes("safe")), CancellationToken.None);
        var unavailableName = failure == "unsafe-name" ? "blocked.exe" : failure == "unsafe-bytes" ? "blocked.txt" : "missing.txt";
        if (failure != "missing")
        {
            await fixture.Store.SaveAttachmentAsync("message", unavailableName, "application/octet-stream", new MemoryStream([77, 90, 0, 0]), CancellationToken.None);
        }
        else
        {
            var source = await fixture.Query.ReadMessageAsync("message", CancellationToken.None);
            await fixture.Store.UpsertMessageAsync(source! with
            {
                Attachments = [.. source!.Attachments, new AttachmentMetadata("missing", "missing.txt", "text/plain", 12, "00", "missing-blob")]
            }, null, CancellationToken.None);
        }
        var vm = fixture.ViewModel;
        await fixture.ReloadSelectedMessageAsync(expectedAttachmentCount: 2);
        vm.ComposeNewCommand.Execute(null);
        vm.Composer.To = "existing@example.com";
        vm.Composer.Subject = "Keep this draft";
        vm.Composer.Body = "Keep this text";
        var previous = new ComposerAttachmentViewModel("existing.txt", "text/plain", [65]);
        vm.Composer.Attachments.Add(previous);

        await ExecuteForwardAsync(vm);

        Assert.Equal("existing@example.com", vm.Composer.To);
        Assert.Equal("Keep this draft", vm.Composer.Subject);
        Assert.Equal("Keep this text", vm.Composer.Body);
        Assert.Same(previous, Assert.Single(vm.Composer.Attachments));
        Assert.Contains("Forward held because", vm.StatusText, StringComparison.Ordinal);
        Assert.Contains(unavailableName, vm.StatusText, StringComparison.Ordinal);
        if (failure == "missing")
        {
            Assert.Contains("unavailable locally", vm.StatusText, StringComparison.Ordinal);
        }
        Assert.Empty(await fixture.Store.ListQueuedOperationsAsync(20, CancellationToken.None));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Delayed_forward_cannot_replace_a_newer_composer_or_changed_source(bool changeSource)
    {
        await using var fixture = await Fixture.CreateAsync();
        var vm = fixture.ViewModel;
        vm.ComposeNewCommand.Execute(null);
        vm.Composer.Subject = "Existing draft";
        vm.Composer.Body = "Do not overwrite";
        fixture.Query.PauseNextRead = true;
        var forwarding = ExecuteForwardAsync(vm);
        await fixture.Query.ReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (changeSource)
        {
            vm.SelectedMessage = new MessageRowViewModel(fixture.Message.Summary with { Id = "other" });
        }
        else
        {
            vm.ComposeNewCommand.Execute(null);
            vm.Composer.Subject = "Newer draft";
            vm.Composer.Body = "Do not overwrite";
        }
        fixture.Query.ReadCompletion.TrySetResult(fixture.Message);
        await forwarding;

        Assert.Equal(changeSource ? "Existing draft" : "Newer draft", vm.Composer.Subject);
        Assert.Equal("Do not overwrite", vm.Composer.Body);
        Assert.Empty(vm.Composer.Attachments);
    }

    [Fact]
    public async Task Cancelled_forward_leaves_existing_composer_unchanged_even_when_query_returns_late()
    {
        await using var fixture = await Fixture.CreateAsync();
        var vm = fixture.ViewModel;
        vm.ComposeNewCommand.Execute(null);
        vm.Composer.Subject = "Keep cancelled draft";
        fixture.Query.PauseNextRead = true;
        var forwarding = ExecuteForwardAsync(vm);
        await fixture.Query.ReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        ((IAsyncRelayCommand)vm.ForwardCommand).Cancel();
        fixture.Query.ReadCompletion.TrySetResult(fixture.Message);
        await forwarding;

        Assert.Equal("Keep cancelled draft", vm.Composer.Subject);
        Assert.Empty(vm.Composer.Attachments);
    }

    private static Task ExecuteForwardAsync(MainWindowViewModel vm)
    {
        ICommand command = vm.ForwardCommand;
        if (command is IAsyncRelayCommand asyncCommand)
        {
            return asyncCommand.ExecuteAsync(null);
        }
        command.Execute(null);
        return Task.CompletedTask;
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly ServiceProvider services;
        private readonly string root;

        private Fixture(ServiceProvider services, string root, MainWindowViewModel viewModel, PausingQuery query, MailMessage message)
        {
            this.services = services;
            this.root = root;
            ViewModel = viewModel;
            Query = query;
            Message = message;
            Store = services.GetRequiredService<ILocalMailStore>();
        }

        public MainWindowViewModel ViewModel { get; }
        public ILocalMailStore Store { get; }
        public PausingQuery Query { get; }
        public MailMessage Message { get; }

        public static async Task<Fixture> CreateAsync()
        {
            var root = Directory.CreateTempSubdirectory("tapal-reply-forward-").FullName;
            var services = AppCompositionRoot.Build(root);
            var store = services.GetRequiredService<ILocalMailStore>();
            await store.InitializeAsync(CancellationToken.None);
            var configuration = services.GetRequiredService<AccountConfigurationStore>();
            var workAccount = new StoredImapSmtpAccount(
                "work", "Work", "self@example.com", "custom-imap-smtp",
                "imap.example.com", 993, MailTransportSecurity.SslTls,
                "smtp.example.com", 465, MailTransportSecurity.SslTls,
                MailAuthenticationKind.AppPassword, "self@example.com",
                "mail.account.work.credential", 100, true,
                ProductionDefaults.DefaultSyncPolicy,
                new SyncHealth(SyncHealthState.Connected, null, DateTimeOffset.UtcNow, null, null))
            {
                SpecialFolderBaseline = MailSpecialFolderViewPolicy.NewInstall
            };
            await using (var owner = await configuration.AcquireAccountSyncLeaseAsync("work", CancellationToken.None))
            using (var provisioning = await configuration.BeginImapProvisioningAsync(workAccount, owner, CancellationToken.None))
            {
                var issued = provisioning.Account;
                await configuration.SaveAsync(issued, CancellationToken.None, owner);
                await store.UpsertAccountAsync(
                    new MailAccount("work", issued.DisplayName, issued.EmailAddress, MailProviderKind.ImapSmtp, true)
                    {
                        AccountIncarnationId = issued.AccountIncarnationId
                    },
                    CancellationToken.None);
            }
            await store.UpsertAccountAsync(
                new MailAccount("personal", "Personal", "other-self@example.com", MailProviderKind.ImapSmtp, true)
                {
                    AccountIncarnationId = Guid.NewGuid().ToString("N")
                },
                CancellationToken.None);
            await store.UpsertFoldersAsync([
                new MailFolder("inbox", "work", "Inbox", WellKnownFolder.Inbox, "INBOX", 1, 0),
                new MailFolder("drafts", "work", "Drafts", WellKnownFolder.Drafts, "Drafts", 0, 0)
            ], CancellationToken.None);
            var summary = new MailMessageSummary("message", "work", "inbox", "\"Sender, Person\" <Sender@example.com>",
                ["self@example.com", "Teammate <teammate@example.com>", "SENDER@example.com", "alias@example.com", "other-self@example.com"],
                ["Review <reviewer@example.com>", "TEAMMATE@example.com", "ALIAS@example.com", "self@example.com"],
                "Discussion", "Short preview", DateTimeOffset.UtcNow, true, false, false, null);
            var message = new MailMessage(summary, "Original complete body", "<p>Original complete body</p>", [], [], false);
            await store.UpsertMessageAsync(message, null, CancellationToken.None);
            var query = new PausingQuery(services.GetRequiredService<IMailQueryService>());
            var vm = ActivatorUtilities.CreateInstance<MainWindowViewModel>(services, query);
            await vm.InitializeAsync();
            await vm.SkipOnboardingCommand.ExecuteAsync(null);
            vm.SelectedMessage = vm.Messages.Single(item => item.Id == "message");
            await WaitUntilAsync(() => vm.SelectedMessageDetail.MessageId == "message" && vm.SelectedMessageDetail.HasUsableProjection);
            return new Fixture(services, root, vm, query, message);
        }

        public async Task ReloadSelectedMessageAsync(int expectedAttachmentCount = 0)
        {
            ViewModel.SelectedMessage = null;
            await ((IAsyncRelayCommand)ViewModel.RefreshCommand).ExecuteAsync(null);
            await WaitUntilAsync(() => ViewModel.Messages.Any(item => item.Id == "message"));
            ViewModel.SelectedMessage = ViewModel.Messages.Single(item => item.Id == "message");
            await WaitUntilAsync(() =>
                ViewModel.SelectedMessageDetail.MessageId == "message" &&
                ViewModel.SelectedMessageDetail.HasUsableProjection &&
                ViewModel.SelectedMessageDetail.Attachments.Count == expectedAttachmentCount);
        }

        private static async Task WaitUntilAsync(Func<bool> condition, int timeoutSeconds = 10)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
            while (!condition())
            {
                timeout.Token.ThrowIfCancellationRequested();
                await Task.Delay(25, timeout.Token);
            }
        }

        public async ValueTask DisposeAsync()
        {
            Query.ReadCompletion.TrySetResult(Message);
            await ViewModel.DisposeAsync();
            await services.DisposeAsync();
            try
            {
                Directory.Delete(root, true);
            }
            catch (IOException)
            {
            }
        }
    }

    private sealed class PausingQuery(IMailQueryService inner) : IMailQueryService
    {
        public bool PauseNextRead { get; set; }
        public TaskCompletionSource ReadStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<MailMessage?> ReadCompletion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<MailMessage?> ReadMessageAsync(string id, CancellationToken token)
        {
            if (!PauseNextRead)
            {
                return inner.ReadMessageAsync(id, token);
            }

            PauseNextRead = false;
            ReadStarted.TrySetResult();
            return ReadCompletion.Task;
        }
        public Task<MailReaderSnapshot?> ReadSelectedMessageSnapshotAsync(
            string accountId,
            string messageId,
            string localIncarnationToken,
            int maximumRawMimeBytes,
            CancellationToken cancellationToken) =>
            inner.ReadSelectedMessageSnapshotAsync(accountId, messageId, localIncarnationToken, maximumRawMimeBytes, cancellationToken);
        public Task<SelectedOriginalRawMimeStreamResult> StreamSelectedOriginalRawMimeAsync(
            string accountId,
            string messageId,
            string localIncarnationToken,
            string rawPointerWitness,
            Stream unpublishedDestination,
            CancellationToken cancellationToken) =>
            inner.StreamSelectedOriginalRawMimeAsync(accountId, messageId, localIncarnationToken, rawPointerWitness, unpublishedDestination, cancellationToken);
        public Task<IReadOnlyList<MailAccount>> ListAccountsAsync(CancellationToken token) => inner.ListAccountsAsync(token);
        public Task<IReadOnlyList<MailFolder>> ListFoldersAsync(string? id, CancellationToken token) => inner.ListFoldersAsync(id, token);
        public Task<IReadOnlyList<MailLabel>> ListLabelsAsync(string? id, CancellationToken token) => inner.ListLabelsAsync(id, token);
        public Task<IReadOnlyList<MailLabel>> ListMessageLabelsAsync(string id, CancellationToken token) => inner.ListMessageLabelsAsync(id, token);
        public Task<PageResult<MailMessageSummary>> ListUnifiedInboxAsync(PageRequest page, CancellationToken token) => inner.ListUnifiedInboxAsync(page, token);
        public Task<PageResult<MailMessageSummary>> ListMessagesAsync(string account, string folder, PageRequest page, CancellationToken token) => inner.ListMessagesAsync(account, folder, page, token);
        public Task<PageResult<MailMessageSummary>> SearchAsync(MailSearchQuery query, PageRequest page, CancellationToken token) => inner.SearchAsync(query, page, token);
    }
}
