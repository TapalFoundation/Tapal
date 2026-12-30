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

public sealed class ImapMoveUndoTests
{
    [Fact]
    public async Task Undo_connected_imap_archive_queues_inverse_for_same_local_message_without_recursive_undo()
    {
        await using var fixture = await Fixture.CreateAsync(MailProviderKind.ImapSmtp);
        var attachment = await fixture.Store.SaveAttachmentAsync(
            "message", "notes.txt", "text/plain", new MemoryStream([65, 66, 67]), CancellationToken.None);

        await fixture.ExecuteOnActorAsync(() => fixture.ViewModel.ArchiveCommand);
        Assert.Equal("archive", (await fixture.Store.ReadMessageAsync("message", CancellationToken.None))!.Summary.FolderId);
        var original = Assert.Single(await fixture.Store.ListQueuedOperationsAsync(10, CancellationToken.None));
        Assert.Equal(MessageOperationKind.Archive, original.Kind);

        await fixture.ExecuteOnActorAsync(() => fixture.ViewModel.UndoCommand);

        Assert.Empty(await fixture.Store.ListQueuedOperationsAsync(10, CancellationToken.None));
        var cancelled = Assert.Single(
            await fixture.Store.ReadQueuedOperationSummariesAsync([original.Id], CancellationToken.None));
        Assert.Equal("cancelled", cancelled.QueueStatus);
        Assert.Equal(original.Id, cancelled.Id);
        Assert.Equal(MessageOperationKind.Archive, cancelled.Kind);
        Assert.Equal("message", cancelled.MessageId);
        Assert.Equal("work", cancelled.AccountId);
        var restored = (await fixture.Store.ReadMessageAsync("message", CancellationToken.None))!;
        Assert.Equal("inbox", restored.Summary.FolderId);
        Assert.Equal(attachment.Id, Assert.Single(restored.Attachments).Id);
        Assert.False(fixture.ViewModel.HasUndo);

        await fixture.ExecuteOnActorAsync(() => fixture.ViewModel.UndoCommand);

        Assert.Empty(await fixture.Store.ListQueuedOperationsAsync(10, CancellationToken.None));
    }

    [Theory]
    [InlineData(MailProviderKind.AppleMailImport)]
    [InlineData(MailProviderKind.ThunderbirdImport)]
    [InlineData(MailProviderKind.Maildir)]
    public async Task Undo_unconfigured_import_preserves_read_only_archive_guard(MailProviderKind provider)
    {
        await using var fixture = await Fixture.CreateAsync(provider);
        Assert.True(fixture.ViewModel.Accounts.Single(account => account.Id == "work").IsLocalArchive);

        await fixture.ExecuteOnActorAsync(() => fixture.ViewModel.ArchiveCommand);

        Assert.False(fixture.ViewModel.HasUndo);
        await fixture.ExecuteOnActorAsync(() => fixture.ViewModel.UndoCommand);

        Assert.Equal("inbox", (await fixture.Store.ReadMessageAsync("message", CancellationToken.None))!.Summary.FolderId);
        Assert.Empty(await fixture.Store.ListQueuedOperationsAsync(10, CancellationToken.None));
        Assert.False(fixture.ViewModel.HasUndo);
    }

    [Fact]
    public async Task Undo_sample_move_restores_folder_without_provider_queue()
    {
        await using var fixture = await Fixture.CreateAsync(MailProviderKind.Maildir, "local-archive");
        var holdError = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.Store.UpsertAccountAsync(
                new MailAccount(SampleMailboxSeeder.AccountId, "Sample", "you@sample.tapal", MailProviderKind.Maildir, true),
                CancellationToken.None));
        Assert.Contains("held for recovery review", holdError.Message, StringComparison.OrdinalIgnoreCase);

        await fixture.ExecuteOnActorAsync(() => fixture.ViewModel.OpenSampleMailboxCommand);
        Assert.True(fixture.ViewModel.IsSampleWalkthroughVisible);
        Assert.Equal("Sample walkthrough ready", fixture.ViewModel.StatusText);
        Assert.DoesNotContain(
            await fixture.Store.ListAccountsAsync(CancellationToken.None),
            account => account.Id == SampleMailboxSeeder.AccountId);
        Assert.Empty(await fixture.Store.ListQueuedOperationsAsync(10, CancellationToken.None));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Undo_missing_or_foreign_destination_preserves_local_state_queue_and_undo(bool foreignAccount)
    {
        await using var fixture = await Fixture.CreateAsync(MailProviderKind.ImapSmtp);
        await fixture.ExecuteOnActorAsync(() => fixture.ViewModel.ArchiveCommand);
        var original = Assert.Single(await fixture.Store.ListQueuedOperationsAsync(10, CancellationToken.None));
        fixture.Query.HideOriginalFolder = !foreignAccount;
        fixture.Query.OriginalFolderBelongsToAnotherAccount = foreignAccount;

        await fixture.ExecuteOnActorAsync(() => fixture.ViewModel.UndoCommand);

        Assert.Equal("archive", (await fixture.Store.ReadMessageAsync("message", CancellationToken.None))!.Summary.FolderId);
        Assert.Equal(original.Id, Assert.Single(await fixture.Store.ListQueuedOperationsAsync(10, CancellationToken.None)).Id);
        Assert.True(fixture.ViewModel.HasUndo);
        Assert.Contains("Undo needs review", fixture.ViewModel.StatusText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("folder", fixture.ViewModel.StatusText, StringComparison.OrdinalIgnoreCase);

        fixture.Query.HideOriginalFolder = false;
        fixture.Query.OriginalFolderBelongsToAnotherAccount = false;
        await fixture.ExecuteOnActorAsync(() => fixture.ViewModel.UndoCommand);
        Assert.Equal("inbox", (await fixture.Store.ReadMessageAsync("message", CancellationToken.None))!.Summary.FolderId);
        Assert.Empty(await fixture.Store.ListQueuedOperationsAsync(10, CancellationToken.None));
        var cancelled = Assert.Single(
            await fixture.Store.ReadQueuedOperationSummariesAsync([original.Id], CancellationToken.None));
        Assert.Equal("cancelled", cancelled.QueueStatus);
        Assert.False(fixture.ViewModel.HasUndo);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Undo_rechecks_busy_state_after_folder_lookup_without_consuming_history(bool accountLifecycle)
    {
        await using var fixture = await Fixture.CreateAsync(MailProviderKind.ImapSmtp);
        await fixture.ExecuteOnActorAsync(() => fixture.ViewModel.ArchiveCommand);
        var original = Assert.Single(await fixture.Store.ListQueuedOperationsAsync(10, CancellationToken.None));
        var gate = fixture.Query.PauseNextFolderLookup();
        var undo = fixture.ExecuteOnActorAsync(() => fixture.ViewModel.UndoCommand);
        try
        {
            await gate.Entered.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(fixture.ViewModel.CanUndoMessage);
            await fixture.OnActorAsync(() =>
            {
                if (accountLifecycle)
                {
                    fixture.ViewModel.IsAccountLifecycleBusy = true;
                }
                else
                {
                    fixture.ViewModel.IsBulkActionRunning = true;
                }
            });
        }
        finally
        {
            gate.Release();
        }

        await undo.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("archive", (await fixture.Store.ReadMessageAsync("message", CancellationToken.None))!.Summary.FolderId);
        Assert.Equal(original.Id, Assert.Single(await fixture.Store.ListQueuedOperationsAsync(10, CancellationToken.None)).Id);
        Assert.True(fixture.ViewModel.HasUndo);
        Assert.False(await fixture.OnActorAsync(() => fixture.ViewModel.UndoCommand.CanExecute(null)));

        await fixture.OnActorAsync(() =>
        {
            fixture.ViewModel.IsAccountLifecycleBusy = false;
            fixture.ViewModel.IsBulkActionRunning = false;
        });
        Assert.True(fixture.ViewModel.CanUndoMessage);
        Assert.True(await fixture.OnActorAsync(() => fixture.ViewModel.UndoCommand.CanExecute(null)));
        await fixture.ExecuteOnActorAsync(() => fixture.ViewModel.UndoCommand);
        Assert.Equal("inbox", (await fixture.Store.ReadMessageAsync("message", CancellationToken.None))!.Summary.FolderId);
        Assert.Empty(await fixture.Store.ListQueuedOperationsAsync(10, CancellationToken.None));
        var cancelled = Assert.Single(
            await fixture.Store.ReadQueuedOperationSummariesAsync([original.Id], CancellationToken.None));
        Assert.Equal("cancelled", cancelled.QueueStatus);
        Assert.False(fixture.ViewModel.HasUndo);
    }

    [Fact]
    public async Task Concurrent_second_undo_cannot_consume_history_while_first_folder_lookup_is_pending()
    {
        await using var fixture = await Fixture.CreateAsync(MailProviderKind.ImapSmtp, includeSecondMessage: true);
        await fixture.OnActorAsync(() => fixture.ViewModel.SelectAllVisibleCommand.Execute(null));
        await fixture.ExecuteOnActorAsync(() => fixture.ViewModel.ArchiveCommand);
        var original = await fixture.Store.ListQueuedOperationsAsync(10, CancellationToken.None);
        Assert.Equal(2, original.Count);
        Assert.All(original, operation => Assert.Equal(MessageOperationKind.Archive, operation.Kind));
        var gate = fixture.Query.PauseNextFolderLookup();
        var firstUndo = fixture.ExecuteOnActorAsync(() => fixture.ViewModel.UndoCommand);
        try
        {
            await gate.Entered.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(await fixture.OnActorAsync(() => fixture.ViewModel.UndoCommand.CanExecute(null)));
            // Invoke directly as another dispatcher could: the method guard must also protect history.
            await fixture.ExecuteOnActorAsync(() => fixture.ViewModel.UndoCommand).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(2, (await fixture.Store.ListQueuedOperationsAsync(10, CancellationToken.None)).Count);
            Assert.Equal("archive", (await fixture.Store.ReadMessageAsync("message", CancellationToken.None))!.Summary.FolderId);
            Assert.Equal("archive", (await fixture.Store.ReadMessageAsync("message-2", CancellationToken.None))!.Summary.FolderId);
            Assert.True(fixture.ViewModel.HasUndo);
        }
        finally
        {
            gate.Release();
        }

        await firstUndo.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Empty(await fixture.Store.ListQueuedOperationsAsync(10, CancellationToken.None));
        var cancelled = await fixture.Store.ReadQueuedOperationSummariesAsync(
            original.Select(operation => operation.Id).ToArray(), CancellationToken.None);
        Assert.Equal(2, cancelled.Count);
        Assert.All(cancelled, row => Assert.Equal("cancelled", row.QueueStatus));
        Assert.Equal("inbox", (await fixture.Store.ReadMessageAsync("message", CancellationToken.None))!.Summary.FolderId);
        Assert.Equal("inbox", (await fixture.Store.ReadMessageAsync("message-2", CancellationToken.None))!.Summary.FolderId);
        Assert.False(fixture.ViewModel.HasUndo);
        Assert.False(await fixture.OnActorAsync(() => fixture.ViewModel.UndoCommand.CanExecute(null)));

        await fixture.ExecuteOnActorAsync(() => fixture.ViewModel.UndoCommand);
        Assert.Empty(await fixture.Store.ListQueuedOperationsAsync(10, CancellationToken.None));
    }

    [Fact]
    public async Task Undo_query_failure_is_reported_without_losing_history_and_can_be_retried()
    {
        await using var fixture = await Fixture.CreateAsync(MailProviderKind.ImapSmtp);
        await fixture.ExecuteOnActorAsync(() => fixture.ViewModel.ArchiveCommand);
        var original = Assert.Single(await fixture.Store.ListQueuedOperationsAsync(10, CancellationToken.None));
        fixture.Query.FailNextFolderLookup = true;

        var exception = await Record.ExceptionAsync(() => fixture.ExecuteOnActorAsync(() => fixture.ViewModel.UndoCommand));

        Assert.Null(exception);
        Assert.False(fixture.Query.FailNextFolderLookup);
        Assert.Equal("archive", (await fixture.Store.ReadMessageAsync("message", CancellationToken.None))!.Summary.FolderId);
        Assert.Equal(original.Id, Assert.Single(await fixture.Store.ListQueuedOperationsAsync(10, CancellationToken.None)).Id);
        Assert.True(fixture.ViewModel.HasUndo);
        Assert.True(await fixture.OnActorAsync(() => fixture.ViewModel.UndoCommand.CanExecute(null)));
        Assert.Contains("Undo needs review", fixture.ViewModel.StatusText, StringComparison.Ordinal);
        Assert.Contains("No restore was started", fixture.ViewModel.StatusText, StringComparison.Ordinal);

        await fixture.ExecuteOnActorAsync(() => fixture.ViewModel.UndoCommand);

        Assert.Equal("inbox", (await fixture.Store.ReadMessageAsync("message", CancellationToken.None))!.Summary.FolderId);
        Assert.Empty(await fixture.Store.ListQueuedOperationsAsync(10, CancellationToken.None));
        var cancelled = Assert.Single(
            await fixture.Store.ReadQueuedOperationSummariesAsync([original.Id], CancellationToken.None));
        Assert.Equal("cancelled", cancelled.QueueStatus);
        Assert.False(fixture.ViewModel.HasUndo);
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly ServiceProvider services;
        private readonly string root;
        private readonly StatusPresentationHeadlessActor presentationHost;

        private Fixture(ServiceProvider services, string root, MainWindowViewModel viewModel, FolderQuery query, StatusPresentationHeadlessActor presentationHost)
        {
            this.services = services;
            this.root = root;
            ViewModel = viewModel;
            Query = query;
            this.presentationHost = presentationHost;
            Store = services.GetRequiredService<ILocalMailStore>();
        }

        public MainWindowViewModel ViewModel { get; }
        public ILocalMailStore Store { get; }
        public FolderQuery Query { get; }

        public static async Task<Fixture> CreateAsync(MailProviderKind provider, string accountId = "work", bool includeSecondMessage = false)
        {
            var root = Directory.CreateTempSubdirectory("tapal-imap-undo-").FullName;
            var host = new StatusPresentationHeadlessActor();
            var services = AppCompositionRoot.Build(root, headlessPresentationActor: host.Binding, mcpPresentationHost: host);
            var store = services.GetRequiredService<ILocalMailStore>();
            await store.InitializeAsync(CancellationToken.None);
            if (provider == MailProviderKind.ImapSmtp)
            {
                var configuration = services.GetRequiredService<AccountConfigurationStore>();
                var configured = new StoredImapSmtpAccount(
                    accountId, "Work", "self@example.com", "custom-imap-smtp",
                    "imap.example.com", 993, MailTransportSecurity.SslTls,
                    "smtp.example.com", 465, MailTransportSecurity.SslTls,
                    MailAuthenticationKind.AppPassword, "self@example.com",
                    $"mail.account.{accountId}.credential", 100, true,
                    ProductionDefaults.DefaultSyncPolicy,
                    new SyncHealth(SyncHealthState.Connected, null, DateTimeOffset.UtcNow, null, null))
                {
                    SpecialFolderBaseline = MailSpecialFolderViewPolicy.NewInstall
                };
                await using var owner = await configuration.AcquireAccountSyncLeaseAsync(accountId, CancellationToken.None);
                using var provisioning = await configuration.BeginImapProvisioningAsync(configured, owner, CancellationToken.None);
                var issued = provisioning.Account;
                await configuration.SaveAsync(issued, CancellationToken.None, owner);
                await store.UpsertAccountAsync(
                    new MailAccount(accountId, issued.DisplayName, issued.EmailAddress, provider, true)
                    {
                        AccountIncarnationId = issued.AccountIncarnationId
                    },
                    CancellationToken.None);
            }
            else
            {
                var isArchive = !LegacySampleMailboxIdentity.IsReservedAccountId(accountId);
                await store.UpsertAccountAsync(new MailAccount(accountId, "Work", "self@example.com", provider, !isArchive), CancellationToken.None);
            }
            await store.UpsertFoldersAsync(
                [
                    new MailFolder("inbox", accountId, "Inbox", WellKnownFolder.Inbox, "INBOX", 1, 0),
                    new MailFolder("archive", accountId, "Archive", WellKnownFolder.Archive, "Archive", 0, 0)
                ], CancellationToken.None);
            var summary = new MailMessageSummary(
                "message", accountId, "inbox", "sender@example.com", ["self@example.com"], [],
                "Move this message", "Body", DateTimeOffset.UtcNow, true, false, false, null, ProviderMessageId: "42");
            await store.UpsertMessageAsync(new MailMessage(summary, "Body", null, [], [], false), null, CancellationToken.None);
            if (includeSecondMessage)
            {
                var second = summary with { Id = "message-2", Subject = "Move another message", ProviderMessageId = "43" };
                await store.UpsertMessageAsync(new MailMessage(second, "Body", null, [], [], false), null, CancellationToken.None);
            }
            var query = new FolderQuery(services.GetRequiredService<IMailQueryService>());
            var vm = await OnActorAsync(host, () => ActivatorUtilities.CreateInstance<MainWindowViewModel>(services, query));
            await await OnActorAsync(host, vm.InitializeAsync);
            await ExecuteOnActorAsync(host, () => vm.SkipOnboardingCommand);
            await OnActorAsync(host, () => vm.SelectedMessage = vm.Messages.Single(message => message.Id == "message"));
            await WaitUntilAsync(() => vm.SelectedMessageDetail.MessageId == "message" && vm.SelectedMessageDetail.HasUsableProjection);
            return new Fixture(services, root, vm, query, host);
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

        private static async Task<T> OnActorAsync<T>(StatusPresentationHeadlessActor host, Func<T> action)
        {
            var result = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            var submission = host.TrySubmitNormal(() =>
            {
                try { result.SetResult(action()); }
                catch (Exception error) { result.SetException(error); }
            });
            if (submission.Admission != StatusActorAdmission.Accepted || submission.Receipt is null)
                throw new InvalidOperationException("The fixture actor refused its turn.");
            var outcome = await submission.Receipt.Settlement;
            if (outcome != StatusActorTurnOutcome.Completed)
                throw new InvalidOperationException("The fixture actor turn did not settle.");
            return await result.Task;
        }

        public Task<T> OnActorAsync<T>(Func<T> action) => OnActorAsync(presentationHost, action);

        public Task OnActorAsync(Action action) => OnActorAsync(() => { action(); return true; });

        public Task ExecuteOnActorAsync(Func<IAsyncRelayCommand> commandFactory) =>
            ExecuteOnActorAsync(presentationHost, commandFactory);

        private static async Task ExecuteOnActorAsync(StatusPresentationHeadlessActor host, Func<IAsyncRelayCommand> commandFactory)
        {
            Task? actual = null;
            await OnActorAsync(host, () =>
            {
                var command = commandFactory();
                var previous = command.ExecutionTask;
                actual = command.ExecuteAsync(null);
                if (actual is null && !ReferenceEquals(previous, command.ExecutionTask))
                    actual = command.ExecutionTask;
                return true;
            });
            if (actual is null)
                throw new InvalidOperationException("The fixture command returned no actual task.");
            await actual;
        }

        public async ValueTask DisposeAsync()
        {
            await ViewModel.DisposeAsync();
            await services.DisposeAsync();
            await presentationHost.CloseAdmission();
            try
            {
                Directory.Delete(root, true);
            }
            catch (IOException)
            {
            }
        }
    }

    private sealed class FolderQuery(IMailQueryService inner) : IMailQueryService
    {
        private FolderLookupGate? nextFolderLookup;

        public FolderLookupGate PauseNextFolderLookup()
        {
            var gate = new FolderLookupGate();
            if (Interlocked.CompareExchange(ref nextFolderLookup, gate, null) is not null)
            {
                throw new InvalidOperationException("A folder lookup is already gated.");
            }

            return gate;
        }

        public sealed class FolderLookupGate
        {
            private readonly TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly TaskCompletionSource released = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public Task Entered => entered.Task;
            public void Release() => released.TrySetResult();

            public async Task WaitAsync(CancellationToken token)
            {
                entered.TrySetResult();
                await released.Task.WaitAsync(token);
            }
        }

        public bool FailNextFolderLookup { get; set; }
        public bool HideOriginalFolder { get; set; }
        public bool OriginalFolderBelongsToAnotherAccount { get; set; }

        public async Task<IReadOnlyList<MailFolder>> ListFoldersAsync(string? accountId, CancellationToken token)
        {
            if (FailNextFolderLookup)
            {
                FailNextFolderLookup = false;
                throw new IOException("Injected folder lookup failure before Undo mutation.");
            }

            var folders = await inner.ListFoldersAsync(accountId, token);
            if (Interlocked.Exchange(ref nextFolderLookup, null) is { } gate)
            {
                await gate.WaitAsync(token);
            }

            return folders
                .Where(folder => !HideOriginalFolder || folder.Id != "inbox")
                .Select(folder => OriginalFolderBelongsToAnotherAccount && folder.Id == "inbox"
                    ? folder with { AccountId = "another-account" }
                    : folder)
                .ToArray();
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
        public Task<MailMessage?> ReadMessageAsync(string id, CancellationToken token) => inner.ReadMessageAsync(id, token);
        public Task<IReadOnlyList<MailAccount>> ListAccountsAsync(CancellationToken token) => inner.ListAccountsAsync(token);
        public Task<IReadOnlyList<MailLabel>> ListLabelsAsync(string? id, CancellationToken token) => inner.ListLabelsAsync(id, token);
        public Task<IReadOnlyList<MailLabel>> ListMessageLabelsAsync(string id, CancellationToken token) => inner.ListMessageLabelsAsync(id, token);
        public Task<PageResult<MailMessageSummary>> ListUnifiedInboxAsync(PageRequest page, CancellationToken token) => inner.ListUnifiedInboxAsync(page, token);
        public Task<PageResult<MailMessageSummary>> ListMessagesAsync(string account, string folder, PageRequest page, CancellationToken token) => inner.ListMessagesAsync(account, folder, page, token);
        public Task<PageResult<MailMessageSummary>> SearchAsync(MailSearchQuery query, PageRequest page, CancellationToken token) => inner.SearchAsync(query, page, token);
    }
}
