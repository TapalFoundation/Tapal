// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.ComponentModel;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Tapal.Ai;
using Tapal.App.Composition;
using Tapal.App.Services;
using Tapal.App.ViewModels;
using Tapal.Bootstrap;
using Tapal.Core.Calendar;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Mcp;
using Tapal.Mime;
using Tapal.Platform;
using Tapal.Providers.ImapSmtp.Configuration;
using Xunit;

namespace Tapal.UiTests;

public sealed class Wave42TasksListAndSourceReturnTests
{
    [Fact]
    public async Task Conditional_delete_review_blocks_synchronous_confirm_rejects_concurrent_store_edit_and_cycles_writeback_review()
    {
        await using var fixture = await Wave42TasksFixture.CreateAsync(seedMailCount: 1);
        var viewModel = fixture.ViewModel;
        var taskStore = fixture.Services.GetRequiredService<ILocalTaskStore>();

        await fixture.OnActorAsync(async () =>
        {
            await fixture.WaitUntilAsync(() => viewModel.IsInboxMailLayoutVisible && viewModel.Messages.Count == 1);
            viewModel.SelectedMessage = Assert.Single(viewModel.Messages);
            await fixture.WaitUntilAsync(() => viewModel.SelectedMessageDetail.HasUsableProjection);

            await viewModel.NewLocalTaskFromSelectedMessageCommand.ExecuteAsync(null);
            viewModel.LocalTaskTitle = "Conditional Guarded Task";
            await fixture.WaitUntilAsync(() => viewModel.CanSaveLocalTask);
            await viewModel.SaveLocalTaskCommand.ExecuteAsync(null);
            await fixture.WaitUntilAsync(() => viewModel.LocalTasks.Any(t => t.Title == "Conditional Guarded Task"));

            viewModel.OpenTasksCompanionCommand.Execute(null);
            await fixture.WaitUntilAsync(() => viewModel.IsTasksWorkspaceVisible && !viewModel.IsTasksLoadingState);
            var row = Assert.Single(viewModel.LocalTasks, t => t.Title == "Conditional Guarded Task");
            viewModel.SelectedLocalTask = row;

            // Request writeback review and keep local through conditional store methods.
            await viewModel.RequestLocalTaskWritebackReviewCommand.ExecuteAsync(null);
            Assert.Equal(
                TaskWritebackReviewState.ReviewRequested,
                Assert.Single(viewModel.LocalTasks, t => t.Id == row.Id).Item.WritebackReviewState);

            await viewModel.KeepLocalTaskLocalCommand.ExecuteAsync(null);
            Assert.Equal(
                TaskWritebackReviewState.LocalOnly,
                Assert.Single(viewModel.LocalTasks, t => t.Id == row.Id).Item.WritebackReviewState);

            // Opening delete confirmation must refuse a synchronous Confirm inside PropertyChanged.
            var attemptedSyncConfirm = false;
            PropertyChangedEventHandler handler = (_, args) =>
            {
                if (!attemptedSyncConfirm && args.PropertyName == nameof(MainWindowViewModel.IsLocalTaskDeleteConfirmationOpen))
                {
                    attemptedSyncConfirm = true;
                    _ = viewModel.ConfirmDeleteLocalTaskCommand.ExecuteAsync(null);
                }
            };
            viewModel.PropertyChanged += handler;
            try
            {
                viewModel.ReviewDeleteLocalTaskCommand.Execute(null);
            }
            finally
            {
                viewModel.PropertyChanged -= handler;
            }

            Assert.True(attemptedSyncConfirm);
            Assert.True(viewModel.IsLocalTaskDeleteConfirmationOpen);
            Assert.Single(viewModel.LocalTasks, t => t.Id == row.Id);

            // Simulate concurrent store update while confirmation is open -> explicit Confirm must fail closed without deleting.
            var currentItem = Assert.Single(viewModel.LocalTasks, t => t.Id == row.Id).Item;
            await taskStore.SaveAsync(
                new LocalTaskDraft(
                    currentItem.Id,
                    currentItem.Title,
                    "Concurrent edit outside editor",
                    currentItem.Status,
                    DueAtUtc: currentItem.DueAtUtc,
                    ReminderAtUtc: currentItem.ReminderAtUtc,
                    SourceMessageId: currentItem.SourceMessageId,
                    SourceAccountId: currentItem.SourceAccountId,
                    SourceMessageSubject: currentItem.SourceMessageSubject,
                    SourceSender: currentItem.SourceSender),
                CancellationToken.None);

            await viewModel.ConfirmDeleteLocalTaskCommand.ExecuteAsync(null);
            Assert.NotNull(await taskStore.GetAsync(row.Id, CancellationToken.None));
            Assert.False(viewModel.IsLocalTaskDeleteConfirmationOpen);

            // Refresh tasks, re-open delete review, and explicitly confirm -> removes task atomically.
            await viewModel.SearchLocalTasksCommand.ExecuteAsync(null);
            await fixture.WaitUntilAsync(() => !viewModel.IsTasksLoadingState);
            viewModel.SelectedLocalTask = Assert.Single(viewModel.LocalTasks, t => t.Id == row.Id);

            viewModel.ReviewDeleteLocalTaskCommand.Execute(null);
            Assert.True(viewModel.IsLocalTaskDeleteConfirmationOpen);
            await viewModel.ConfirmDeleteLocalTaskCommand.ExecuteAsync(null);
            await fixture.WaitUntilAsync(() => !viewModel.IsTasksLoadingState);
            Assert.Empty(viewModel.LocalTasks);
            Assert.Null(await taskStore.GetAsync(row.Id, CancellationToken.None));
            // Original source email must remain intact.
            Assert.Single(fixture.ViewModel.Messages);
        });
    }

    [Fact]
    public async Task Task_source_return_verifies_four_part_incarnation_and_refuses_recreated_message_without_id_fallback()
    {
        await using var fixture = await Wave42TasksFixture.CreateAsync(seedMailCount: 1);
        var viewModel = fixture.ViewModel;
        var mailStore = fixture.Services.GetRequiredService<ILocalMailStore>();

        await fixture.OnActorAsync(async () =>
        {
            await fixture.WaitUntilAsync(() => viewModel.IsInboxMailLayoutVisible && viewModel.Messages.Count == 1);
            viewModel.SelectedMessage = Assert.Single(viewModel.Messages);
            await fixture.WaitUntilAsync(() => viewModel.SelectedMessageDetail.HasUsableProjection);

            await viewModel.NewLocalTaskFromSelectedMessageCommand.ExecuteAsync(null);
            viewModel.LocalTaskTitle = "Incarnation Checked Task";
            await fixture.WaitUntilAsync(() => viewModel.CanSaveLocalTask);
            await viewModel.SaveLocalTaskCommand.ExecuteAsync(null);
            await fixture.WaitUntilAsync(() => viewModel.LocalTasks.Any(t => t.Title == "Incarnation Checked Task"));

            viewModel.OpenTasksCompanionCommand.Execute(null);
            await fixture.WaitUntilAsync(() => viewModel.IsTasksWorkspaceVisible && !viewModel.IsTasksLoadingState);
            var taskRow = Assert.Single(viewModel.LocalTasks, t => t.Title == "Incarnation Checked Task");
            viewModel.SelectedLocalTask = taskRow;
            Assert.False(string.IsNullOrWhiteSpace(taskRow.Item.SourceAccountIncarnationId));
            Assert.False(string.IsNullOrWhiteSpace(taskRow.Item.SourceMessageLocalIncarnationToken));
            Assert.True(viewModel.CanReturnToLocalTaskSource);

            // Intact 4-part identity navigates directly back to Mail reader.
            await viewModel.ReturnToLocalTaskSourceCommand.ExecuteAsync(null);
            await fixture.WaitUntilAsync(() => viewModel.IsInboxMailLayoutVisible && viewModel.SelectedMessage?.Id == "msg-task-1");

            // Return to Tasks, delete & recreate the SAME message ID with a new local incarnation token.
            viewModel.OpenTasksCompanionCommand.Execute(null);
            await fixture.WaitUntilAsync(() => viewModel.IsTasksWorkspaceVisible && !viewModel.IsTasksLoadingState);

            await mailStore.DeleteMessagesAsync(["msg-task-1"], CancellationToken.None);
            var recreated = new MailMessage(
                Summary: new MailMessageSummary(
                    Id: "msg-task-1",
                    AccountId: "acct-tasks",
                    FolderId: "acct-tasks-inbox",
                    From: "sender@example.com",
                    To: ["tasks@example.com"],
                    Cc: [],
                    Subject: "Recreated same ID",
                    BodyPreview: "New incarnation body",
                    Date: DateTimeOffset.UtcNow,
                    IsRead: false,
                    IsFlagged: false,
                    HasAttachments: false,
                    ThreadId: "thread-recreated",
                    ProviderMessageId: "999"),
                PlainTextBody: "New incarnation body",
                HtmlBody: "<p>New incarnation body</p>",
                Parts: [new MimePart("text/plain", null, 20, "parts/msg-task-1.txt")],
                Attachments: [],
                IsBodyTruncated: false);
            await mailStore.UpsertMessageAsync(recreated, "raw/msg-task-1-recreated.eml", CancellationToken.None);

            viewModel.SelectedLocalTask = Assert.Single(viewModel.LocalTasks, t => t.Title == "Incarnation Checked Task");
            await viewModel.ReturnToLocalTaskSourceCommand.ExecuteAsync(null);

            // Must refuse ID-only fallback and keep user in Tasks workspace.
            Assert.True(viewModel.IsTasksWorkspaceVisible);
            Assert.False(viewModel.IsInboxMailLayoutVisible);
        });
    }

    [Fact]
    public async Task Task_save_keeps_database_offset_separate_from_synthetic_rows_when_paging_load_more()
    {
        await using var fixture = await Wave42TasksFixture.CreateAsync(seedMailCount: 0);
        var viewModel = fixture.ViewModel;
        var taskStore = fixture.Services.GetRequiredService<ILocalTaskStore>();

        for (var index = 1; index <= 42; index++)
        {
            await taskStore.SaveAsync(
                new LocalTaskDraft(
                    null,
                    $"Paged Task {index:D2}",
                    $"Notes {index}",
                    LocalTaskStatus.Open,
                    DueAtUtc: DateTimeOffset.UtcNow.AddDays(index)),
                CancellationToken.None);
        }

        await fixture.OnActorAsync(async () =>
        {
            viewModel.OpenTasksCompanionCommand.Execute(null);
            await fixture.WaitUntilAsync(() => viewModel.IsTasksWorkspaceVisible && !viewModel.IsTasksLoadingState);

            Assert.Equal(40, viewModel.LocalTasks.Count);
            Assert.True(viewModel.CanLoadMoreLocalTasks);

            // Inject a newly saved local task onto page 1 before loading the tail page.
            viewModel.NewLocalTaskCommand.Execute(null);
            viewModel.LocalTaskTitle = "Synthetic Save Before Tail";
            await fixture.WaitUntilAsync(() => viewModel.CanSaveLocalTask);
            await viewModel.SaveLocalTaskCommand.ExecuteAsync(null);
            await fixture.WaitUntilAsync(() => viewModel.LocalTasks.Any(t => t.Title == "Synthetic Save Before Tail"));

            // Synthetic local insert marks the page dirty so Load More is blocked until first-page refresh.
            Assert.False(viewModel.CanLoadMoreLocalTasks);
            await viewModel.SearchLocalTasksCommand.ExecuteAsync(null);
            Assert.True(viewModel.CanLoadMoreLocalTasks);
            await viewModel.LoadMoreLocalTasksCommand.ExecuteAsync(null);
            await fixture.WaitUntilAsync(() => !viewModel.IsTasksLoadingState);

            Assert.False(viewModel.CanLoadMoreLocalTasks);
            var stored = await taskStore.SearchAsync(new LocalTaskQuery(IncludeClosed: true), new PageRequest(0, 100), CancellationToken.None);
            Assert.Equal(43, stored.Total);
            Assert.Contains(viewModel.LocalTasks, t => t.Title == "Paged Task 42");
            Assert.Contains(viewModel.LocalTasks, t => t.Title == "Synthetic Save Before Tail");
        });
    }

    private sealed class Wave42TasksFixture : IAsyncDisposable
    {
        private readonly string rootDirectory;
        private readonly ServiceProvider services;
        private int disposed;

        private Wave42TasksFixture(string rootDirectory, ServiceProvider services, MainWindowViewModel viewModel)
        {
            this.rootDirectory = rootDirectory;
            this.services = services;
            ViewModel = viewModel;
        }

        public ServiceProvider Services => services;
        public MainWindowViewModel ViewModel { get; }

        public Task OnActorAsync(Func<Task> action) => TestLiveUiDispatcher.InvokeAsync(action);

        public async Task WaitUntilAsync(Func<bool> predicate, int timeoutSeconds = 5)
        {
            var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
            while (DateTime.UtcNow < deadline)
            {
                if (predicate())
                {
                    return;
                }

                await Task.Delay(15);
            }

            Assert.True(predicate(),
                $"Timed out waiting for tasks fixture condition (InboxLayout={ViewModel.IsInboxMailLayoutVisible}, HasRealAccounts={ViewModel.HasRealAccounts}, Accounts={ViewModel.Accounts.Count}, Messages={ViewModel.Messages.Count}, Tasks={ViewModel.LocalTasks.Count}, MailLoading={ViewModel.MailLoading.State}:{ViewModel.MailLoading.Detail}, Status={ViewModel.StatusText}).");
        }

        public static async Task<Wave42TasksFixture> CreateAsync(int seedMailCount)
        {
            TestLiveUiDispatcher.EnsureInitialized();
            var rootDirectory = Path.Combine(Path.GetTempPath(), $"tapal-w42-tasks-{Guid.NewGuid():N}");
            Directory.CreateDirectory(rootDirectory);
            var platform = new LocalDevelopmentPlatformServices(rootDirectory, false, false);
            var services = await TestLiveUiDispatcher.InvokeAsync(() => AppCompositionRoot.Build(
                rootDirectory,
                prefersReducedMotion: false,
                prefersDarkTheme: false,
                platformServices: platform,
                liveUiPresentationActor: true));

            var configuration = services.GetRequiredService<AccountConfigurationStore>();
            var mailStore = services.GetRequiredService<ILocalMailStore>();
            await mailStore.InitializeAsync(CancellationToken.None);
            var owner = await configuration.AcquireAccountSyncLeaseAsync("acct-tasks", CancellationToken.None);
            try
            {
                var draft = new StoredImapSmtpAccount(
                    AccountId: "acct-tasks",
                    DisplayName: "Tasks Account",
                    EmailAddress: "tasks@example.com",
                    ProviderProfileId: "custom-imap-smtp",
                    ImapHost: "imap.example.com",
                    ImapPort: 993,
                    ImapSecurity: MailTransportSecurity.SslTls,
                    SmtpHost: "smtp.example.com",
                    SmtpPort: 587,
                    SmtpSecurity: MailTransportSecurity.StartTls,
                    AuthenticationKind: MailAuthenticationKind.AppPassword,
                    CredentialUserName: "tasks@example.com",
                    SecretName: "secret-acct-tasks",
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
                        new MailFolder("acct-tasks-inbox", issued.AccountId, "Inbox", WellKnownFolder.Inbox, "INBOX", seedMailCount, seedMailCount),
                        new MailFolder("acct-tasks-archive", issued.AccountId, "Archive", WellKnownFolder.Archive, "Archive", 0, 0)
                    ],
                    CancellationToken.None);
            }
            finally
            {
                await owner.DisposeAsync();
            }

            for (var index = 1; index <= seedMailCount; index++)
            {
                var msgId = $"msg-task-{index}";
                var message = new MailMessage(
                    Summary: new MailMessageSummary(
                        Id: msgId,
                        AccountId: "acct-tasks",
                        FolderId: "acct-tasks-inbox",
                        From: "sender@example.com",
                        To: ["tasks@example.com"],
                        Cc: [],
                        Subject: $"Task source email {index}",
                        BodyPreview: $"Source body {index}",
                        Date: DateTimeOffset.UtcNow.AddMinutes(-index),
                        IsRead: false,
                        IsFlagged: false,
                        HasAttachments: false,
                        ThreadId: $"thread-{msgId}",
                        ProviderMessageId: (500 + index).ToString()),
                    PlainTextBody: $"Source body {index}",
                    HtmlBody: $"<p>Source body {index}</p>",
                    Parts: [new MimePart("text/plain", null, 14, $"parts/{msgId}.txt")],
                    Attachments: [],
                    IsBodyTruncated: false);
                await mailStore.UpsertMessageAsync(message, $"raw/{msgId}.eml", CancellationToken.None);
                await mailStore.SaveRawMimeAsync(
                    msgId,
                    new MemoryStream(Encoding.UTF8.GetBytes($"From: sender@example.com\r\nTo: tasks@example.com\r\nSubject: Task source email {index}\r\n\r\nSource body {index}")),
                    CancellationToken.None);
            }

            MainWindowViewModel viewModel = null!;
            await TestLiveUiDispatcher.InvokeAsync(async () =>
            {
                viewModel = services.GetRequiredService<MainWindowViewModel>();
                await viewModel.InitializeAsync();
                await viewModel.SkipOnboardingCommand.ExecuteAsync(null);
            });

            return new Wave42TasksFixture(rootDirectory, services, viewModel);
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0)
            {
                return;
            }

            try
            {
                await TestLiveUiDispatcher.InvokeAsync(() => ViewModel.DisposeAsync().AsTask());
            }
            finally
            {
                await services.DisposeAsync();
                try
                {
                    if (Directory.Exists(rootDirectory))
                    {
                        Directory.Delete(rootDirectory, recursive: true);
                    }
                }
                catch
                {
                }
            }
        }
    }
}
