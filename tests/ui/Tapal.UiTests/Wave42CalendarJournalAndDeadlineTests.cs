// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Innvt.Framework.Modules.Calendar;
using Microsoft.Data.Sqlite;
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

public sealed class Wave42CalendarJournalAndDeadlineTests
{
    [Fact]
    public async Task Calendar_next_occurrence_stays_bound_to_ready_range_and_isolates_selected_summary()
    {
        await using var fixture = await Wave42Cluster3Fixture.CreateAsync(seedSentMail: false);
        var viewModel = fixture.ViewModel;
        var mailStore = fixture.Services.GetRequiredService<ILocalMailStore>();
        var anchor = DateTimeOffset.UtcNow;

        await mailStore.UpsertCalendarEventsAsync(
            [
                new CalendarEvent("evt-past-w42", "uid-past-w42", "Past checkpoint",
                    anchor.AddHours(-3), anchor.AddHours(-2), "Room A", "lead@example.com", ["team@example.com"]),
                new CalendarEvent("evt-now-w42", "uid-now-w42", "Ongoing Architecture Sync",
                    anchor.AddMinutes(-15), anchor.AddMinutes(45), "Room B", "lead@example.com", ["team@example.com"]),
                new CalendarEvent("evt-next-w42", "uid-next-w42", "Upcoming Sprint Review",
                    anchor.AddHours(2), anchor.AddHours(3), "Room C", "lead@example.com", ["team@example.com"])
            ],
            CancellationToken.None);

        await fixture.OnActorAsync(async () =>
        {
            await fixture.OpenCalendarAgendaReadyAsync();

            var obs = viewModel.CalendarWorkspaceOccurrenceObservation;
            Assert.NotNull(obs);
            Assert.Contains("Ongoing Architecture Sync", obs!.OngoingText, StringComparison.Ordinal);
            Assert.Contains("Upcoming Sprint Review", obs.UpcomingText, StringComparison.Ordinal);
            Assert.DoesNotContain("Past checkpoint", obs.UpcomingText, StringComparison.Ordinal);

            // Selecting a past or future row leaves the captured Ready range observation unchanged.
            var pastRow = Assert.Single(viewModel.CalendarEvents, e => e.Id == "evt-past-w42");
            viewModel.SelectedCalendarEvent = pastRow;
            Assert.Equal(obs, viewModel.CalendarWorkspaceOccurrenceObservation);
            Assert.Contains("Upcoming Sprint Review", viewModel.CalendarWorkspaceOccurrenceObservation!.UpcomingText, StringComparison.Ordinal);

            // Stepping to a range with zero future items must not carry stale cross-range Next data.
            await viewModel.UseCalendarDayCommand.ExecuteAsync(null);
            if (viewModel.CalendarWorkspaceSnapshot?.Next is { } nextAction &&
                nextAction.Command.CanExecute(nextAction.Intent))
            {
                nextAction.Command.Execute(nextAction.Intent);
                await fixture.WaitUntilAsync(() => viewModel.CalendarWorkspaceSnapshot?.State == CalendarPresentationState.Ready);
                var nextObs = viewModel.CalendarWorkspaceOccurrenceObservation;
                Assert.True(nextObs is null || !nextObs.OngoingText.Contains("Ongoing Architecture Sync", StringComparison.Ordinal));
            }
        });
    }

    [Fact]
    public async Task Task_linked_journal_retains_task_filter_across_search_date_trash_refresh_and_pagination_then_clears()
    {
        await using var fixture = await Wave42Cluster3Fixture.CreateAsync(seedSentMail: false);
        var viewModel = fixture.ViewModel;
        var taskStore = fixture.Services.GetRequiredService<ILocalTaskStore>();
        var journalStore = Assert.IsAssignableFrom<ILocalJournalStore>(
            fixture.Services.GetRequiredService<ILocalMailStore>());

        var targetTask = await taskStore.SaveAsync(
            new LocalTaskDraft(
                null,
                "Wave42 Journal Filter Task",
                "Linked across search, date, trash, refresh and paging",
                LocalTaskStatus.Open,
                CreationOperationId: Guid.NewGuid().ToString("N")),
            CancellationToken.None);
        var taskRef = new JournalTaskReference(LocalTaskReferenceIdentity.TryCapture(targetTask)!);
        var today = DateOnly.FromDateTime(DateTime.Today);
        var yesterday = today.AddDays(-1);

        // Seed 42 linked notes spanning 2 pages (JournalPageSize = 40), plus 1 soft-deleted linked note, plus 1 unrelated note.
        for (var i = 1; i <= 42; i++)
        {
            var entryDate = i <= 40 ? today : yesterday;
            var created = await journalStore.CreateJournalEntryAsync(
                Guid.NewGuid().ToString("N"),
                new JournalEntryDraft(entryDate, $"Linked Entry {i:D2} KeywordAlpha", $"Linked body {i}"),
                CancellationToken.None);
            Assert.Equal(JournalMutationDisposition.Acknowledged, created.Disposition);
            Assert.Equal(
                JournalMutationDisposition.Acknowledged,
                (await journalStore.LinkJournalTaskReferenceAsync(
                    created.Entry!.Version,
                    taskRef,
                    CancellationToken.None)).Disposition);
        }

        var deletedLinked = (await journalStore.CreateJournalEntryAsync(
            Guid.NewGuid().ToString("N"),
            new JournalEntryDraft(today, "Trashed Linked Note", "Deleted body"),
            CancellationToken.None)).Entry!;
        Assert.Equal(
            JournalMutationDisposition.Acknowledged,
            (await journalStore.LinkJournalTaskReferenceAsync(deletedLinked.Version, taskRef, CancellationToken.None)).Disposition);
        Assert.Equal(
            JournalMutationDisposition.Acknowledged,
            (await journalStore.SetJournalEntryDeletedAsync(
                (await journalStore.GetJournalEntryAsync(deletedLinked.Version.EntryId, CancellationToken.None))!.Version,
                true,
                CancellationToken.None)).Disposition);

        _ = await journalStore.CreateJournalEntryAsync(
            Guid.NewGuid().ToString("N"),
            new JournalEntryDraft(today, "Unrelated Entry KeywordAlpha", "Must stay excluded under task filter"),
            CancellationToken.None);

        await fixture.OnActorAsync(async () =>
        {
            viewModel.OpenTasksCompanionCommand.Execute(null);
            await viewModel.SearchLocalTasksCommand.ExecuteAsync(null);
            viewModel.SelectedLocalTask = Assert.Single(viewModel.LocalTasks, t => t.Id == targetTask.Id);
            await viewModel.FindTaskJournalNotesCommand.ExecuteAsync(null);

            Assert.True(viewModel.IsJournalWorkspaceVisible);
            Assert.True(viewModel.HasJournalLinkedSourceQuery);
            Assert.Equal(40, viewModel.Journal.Entries.Count);
            Assert.DoesNotContain(viewModel.Journal.Entries, e => e.Title.Contains("Unrelated Entry", StringComparison.Ordinal));

            // Next & Previous retain the linked-task filter across page turns.
            Assert.True(viewModel.NextJournalPageCommand.CanExecute(null));
            await viewModel.NextJournalPageCommand.ExecuteAsync(null);
            Assert.True(viewModel.HasJournalLinkedSourceQuery);
            Assert.Equal(2, viewModel.Journal.Entries.Count);

            await viewModel.PreviousJournalPageCommand.ExecuteAsync(null);
            Assert.True(viewModel.HasJournalLinkedSourceQuery);
            Assert.Equal(40, viewModel.Journal.Entries.Count);

            // Search + date filter retain the linked-task filter and exclude unrelated notes sharing the keyword.
            viewModel.JournalSearch = "KeywordAlpha";
            var dateStr = today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            viewModel.JournalFrom = dateStr;
            viewModel.JournalThrough = dateStr;
            await viewModel.SearchJournalCommand.ExecuteAsync(null);
            Assert.True(viewModel.HasJournalLinkedSourceQuery);
            Assert.Equal(40, viewModel.Journal.Entries.Count);
            Assert.DoesNotContain(viewModel.Journal.Entries, e => e.Title.Contains("Unrelated Entry", StringComparison.Ordinal));

            // Reset date/search filters, toggle Trash view, and Refresh while preserving linked-task filter.
            viewModel.JournalSearch = string.Empty;
            viewModel.JournalFrom = string.Empty;
            viewModel.JournalThrough = string.Empty;
            await viewModel.ShowDeletedJournalCommand.ExecuteAsync(null);
            Assert.True(viewModel.HasJournalLinkedSourceQuery);
            var trashed = Assert.Single(viewModel.Journal.Entries);
            Assert.Equal("Trashed Linked Note", trashed.Title);

            await viewModel.ShowDeletedJournalCommand.ExecuteAsync(null);
            await viewModel.RefreshJournalCommand.ExecuteAsync(null);
            Assert.True(viewModel.HasJournalLinkedSourceQuery);
            Assert.Equal(40, viewModel.Journal.Entries.Count);

            // Explicit Clear restores unfiltered Journal entries without deleting task links.
            await viewModel.ClearJournalLinkedSourceQueryCommand.ExecuteAsync(null);
            Assert.False(viewModel.HasJournalLinkedSourceQuery);
            Assert.Contains(viewModel.Journal.Entries, e => e.Title == "Unrelated Entry KeywordAlpha");
        });
    }

    [Fact]
    public async Task Reply_deadline_draft_recovery_preserves_custom_raw_input_across_keep_restart_resume_and_discard()
    {
        TestLiveUiDispatcher.EnsureInitialized();
        var rootDirectory = CreatePrivateTempDirectory("tapal-w42-deadline-rec-");
        var nativeStore = new ConcurrentDictionary<string, byte[]>(StringComparer.Ordinal);
        using var nativeGate = new SemaphoreSlim(1, 1);

        static async Task WaitUntilAsync(Func<bool> predicate, string context)
        {
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (DateTime.UtcNow < deadline)
            {
                if (predicate())
                {
                    return;
                }

                await Task.Delay(15);
            }

            Assert.True(predicate(), $"Timed out waiting for reply deadline recovery condition: {context}");
        }

        static async Task DisposeSelectedProfileServicesAsync(ServiceProvider services, MainWindowViewModel? vm)
        {
            if (vm is not null)
            {
                await TestLiveUiDispatcher.InvokeAsync(() => vm.DisposeAsync().AsTask());
            }

            try
            {
                if (services.GetService<IProfileMutationDomainLifetime>() is IComposerRecoveryAttachmentOutputLifetime attachLife)
                {
                    await attachLife.CloseComposerRecoveryAttachmentOutputsAsync();
                }
            }
            catch { }
            try { await services.GetRequiredService<IProfileDocumentMutationBindingLifetime>().CloseProfileDocumentBindingsAsync(); } catch { }
            try { await services.GetRequiredService<IProfileMutationDomainLifetime>().CloseProfileMutationDomainAsync(); } catch { }
            try { if (services.GetService<IRuleOriginalSourceStoreLifetime>() is { } srcLife) await srcLife.CloseSourceStoreLifetimeAsync(); } catch { }
            try { if (services.GetService<IClaimedProviderCompletionLifetime>() is { } compLife) await compLife.CloseClaimedProviderCompletionsAsync(); } catch { }
            await services.DisposeAsync();
        }

        try
        {
            var basePlatform = new LocalDevelopmentPlatformServices(rootDirectory, prefersReducedMotion: false, prefersDarkTheme: false);
            Directory.CreateDirectory(basePlatform.Paths.DataDirectory);

            var selected = await RuleDesktopProfileCatalog.CreateEnrolledDistinctOnConfiguredPlatformAsync(
                basePlatform.Paths.DataDirectory,
                basePlatform.SecretStore,
                issuer => new TestRuleContinuityNativeBacking(nativeStore, nativeGate, issuer),
                CancellationToken.None);

            await basePlatform.SecretStore.GetOrCreateAsync(
                ReplyDeadlineUnfinishedWorkContract.EncryptionKeyName,
                Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)),
                CancellationToken.None);

            var selectedPaths = new AppDataPaths(
                Path.Combine(selected.ProfileDirectory, "config"),
                Path.GetDirectoryName(selected.Options.DatabasePath)!,
                Path.Combine(selected.ProfileDirectory, "cache"),
                Path.Combine(selected.ProfileDirectory, "logs"));

            // Session 1: seed Sent message, open Awaiting Replies, choose custom deadline, enter raw input, and Keep.
            using (var selectedPlatform1 = new SelectedProfileTestPlatformServices(basePlatform, selectedPaths))
            {
                var services1 = await TestLiveUiDispatcher.InvokeAsync(() =>
                    AppCompositionRoot.BuildForSelectedProfileAsync(
                        selected,
                        selectedPlatform1,
                        issuer => new TestRuleContinuityNativeBacking(nativeStore, nativeGate, issuer),
                        CancellationToken.None,
                        liveUiPresentationActor: true));
                MainWindowViewModel? vm1 = null;
                try
                {
                    var configuration = services1.GetRequiredService<AccountConfigurationStore>();
                    var mailStore = services1.GetRequiredService<ILocalMailStore>();
                    await mailStore.InitializeAsync(CancellationToken.None);

                    var owner = await configuration.AcquireAccountSyncLeaseAsync("acct-w42c3", CancellationToken.None);
                    try
                    {
                        var draft = new StoredImapSmtpAccount(
                            AccountId: "acct-w42c3",
                            DisplayName: "Cluster3 Account",
                            EmailAddress: "sender@example.com",
                            ProviderProfileId: "custom-imap-smtp",
                            ImapHost: "imap.example.com",
                            ImapPort: 993,
                            ImapSecurity: MailTransportSecurity.SslTls,
                            SmtpHost: "smtp.example.com",
                            SmtpPort: 587,
                            SmtpSecurity: MailTransportSecurity.StartTls,
                            AuthenticationKind: MailAuthenticationKind.AppPassword,
                            CredentialUserName: "sender@example.com",
                            SecretName: "secret-acct-w42c3",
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
                                new MailFolder("acct-w42c3-inbox", issued.AccountId, "Inbox", WellKnownFolder.Inbox, "INBOX", 0, 0),
                                new MailFolder("acct-w42c3-sent", issued.AccountId, "Sent", WellKnownFolder.Sent, "Sent", 1, 0)
                            ],
                            CancellationToken.None);
                    }
                    finally
                    {
                        await owner.DisposeAsync();
                    }

                    var sentRaw =
                        "From: sender@example.com\r\n" +
                        "To: recipient@example.com\r\n" +
                        "Subject: Follow-up Sent Contract\r\n" +
                        "Message-ID: <sent-c3@example.com>\r\n" +
                        "\r\nPlease confirm.\r\n";

                    var sentMessage = new MailMessage(
                        Summary: new MailMessageSummary(
                            Id: "msg-sent-c3",
                            AccountId: "acct-w42c3",
                            FolderId: "acct-w42c3-sent",
                            From: "sender@example.com",
                            To: ["recipient@example.com"],
                            Cc: [],
                            Subject: "Follow-up Sent Contract",
                            BodyPreview: "Please confirm.",
                            Date: DateTimeOffset.UtcNow.AddMinutes(-5),
                            IsRead: true,
                            IsFlagged: false,
                            HasAttachments: false,
                            ThreadId: "thread-msg-sent-c3",
                            ProviderMessageId: "701"),
                        PlainTextBody: "Please confirm.",
                        HtmlBody: "<p>Please confirm.</p>",
                        Parts: [new MimePart("text/plain", null, 15, "parts/msg-sent-c3.txt")],
                        Attachments: [],
                        IsBodyTruncated: false);
                    await mailStore.UpsertMessageAsync(sentMessage, "raw/msg-sent-c3.eml", CancellationToken.None);
                    await mailStore.SaveRawMimeAsync("msg-sent-c3", new MemoryStream(Encoding.UTF8.GetBytes(sentRaw)), CancellationToken.None);

                    await TestLiveUiDispatcher.InvokeAsync(async () =>
                    {
                        vm1 = services1.GetRequiredService<MainWindowViewModel>();
                        await vm1.InitializeAsync();
                        await vm1.SkipOnboardingCommand.ExecuteAsync(null);
                    });

                    await TestLiveUiDispatcher.InvokeAsync(async () =>
                    {
                        await WaitUntilAsync(() => vm1!.IsInboxMailLayoutVisible && vm1.MailLoading.IsReady, "session 1 ready");
                        vm1!.SelectedAccount = Assert.Single(vm1.Accounts, a => a.Id == "acct-w42c3");
                        await WaitUntilAsync(() => vm1.Folders.Any(f => f.Id == "acct-w42c3-sent"), "session 1 sent folder");
                        var sentFolder = Assert.Single(vm1.Folders, f => f.Id == "acct-w42c3-sent");
                        vm1.SelectedFolder = sentFolder;
                        await WaitUntilAsync(() => vm1.MailLoading.IsReady && vm1.Messages.Any(m => m.Id == "msg-sent-c3"), "session 1 sent msg");

                        vm1.SelectedMessage = Assert.Single(vm1.Messages, m => m.Id == "msg-sent-c3");
                        await WaitUntilAsync(() => vm1.SelectedMessageDetail.HasUsableProjection, "session 1 reader projection");

                        await vm1.WatchSelectedSentCommand.ExecuteAsync(null);
                        await vm1.OpenAwaitingRepliesCommand.ExecuteAsync(null);
                        Assert.True(vm1.IsAwaitingRepliesVisible);

                        var watch = Assert.Single(vm1.ReplyWatches);
                        vm1.SelectedReplyWatch = watch;
                        await vm1.SetReplyWatchDeadlineCommand.ExecuteAsync("3");
                        watch = Assert.Single(vm1.ReplyWatches);
                        Assert.Equal(MailReplyWatchMode.NoReplyDeadline, watch.Mode);
                        vm1.SelectedReplyWatch = watch;
                        await vm1.ChooseReplyWatchDeadlineCommand.ExecuteAsync(null);
                        Assert.True(vm1.IsReplyDeadlineEditorOpen);
                        Assert.True(vm1.IsReplyDeadlineRecoveryConfigured);

                        // Enter invalid custom date raw text -> Keep preserves exact raw input into protected unfinished store.
                        vm1.ReplyDeadlineDateText = "31/02/2026-invalid";
                        Assert.False(vm1.SaveReplyWatchDeadlineCommand.CanExecute(null));
                        Assert.True(vm1.KeepReplyDeadlineRecoveryCommand.CanExecute(null));
                        await vm1.KeepReplyDeadlineRecoveryCommand.ExecuteAsync(null);
                    });
                }
                finally
                {
                    await DisposeSelectedProfileServicesAsync(services1, vm1);
                    SqliteConnection.ClearAllPools();
                }
            }

            // Session 2: restart into fresh ViewModel on the exact same enrolled profile, Check + Resume + Discard.
            var restartedSelection = await RuleDesktopProfileCatalog.SelectExistingOnConfiguredPlatformAsync(
                basePlatform.Paths.DataDirectory,
                selected.Binding.ProfileFingerprint,
                CancellationToken.None);

            using (var selectedPlatform2 = new SelectedProfileTestPlatformServices(basePlatform, selectedPaths))
            {
                var services2 = await TestLiveUiDispatcher.InvokeAsync(() =>
                    AppCompositionRoot.BuildForSelectedProfileAsync(
                        restartedSelection,
                        selectedPlatform2,
                        issuer => new TestRuleContinuityNativeBacking(nativeStore, nativeGate, issuer),
                        CancellationToken.None,
                        liveUiPresentationActor: true));
                MainWindowViewModel? vm2 = null;
                try
                {
                    await TestLiveUiDispatcher.InvokeAsync(async () =>
                    {
                        vm2 = services2.GetRequiredService<MainWindowViewModel>();
                        await vm2.InitializeAsync();
                        await vm2.SkipOnboardingCommand.ExecuteAsync(null);
                    });

                    await TestLiveUiDispatcher.InvokeAsync(async () =>
                    {
                        await WaitUntilAsync(() => vm2!.IsInboxMailLayoutVisible && vm2.MailLoading.IsReady, "session 2 ready");
                        await vm2!.OpenAwaitingRepliesCommand.ExecuteAsync(null);
                        Assert.True(vm2.IsAwaitingRepliesVisible);
                        Assert.True(vm2.IsReplyDeadlineRecoveryConfigured);

                        await vm2.CheckReplyDeadlineRecoveryCommand.ExecuteAsync(null);
                        await vm2.ResumeReplyDeadlineRecoveryCommand.ExecuteAsync(null);
                        Assert.Equal("31/02/2026-invalid", vm2.ReplyDeadlineRecoveredText);
                        // Restored checkpoint stays inert without auto-enabling Save or scheduling native reminders.
                        Assert.False(vm2.SaveReplyWatchDeadlineCommand.CanExecute(null));

                        await vm2.DiscardReplyDeadlineRecoveryCommand.ExecuteAsync(null);
                        Assert.Equal(string.Empty, vm2.ReplyDeadlineRecoveredText);
                    });
                }
                finally
                {
                    await DisposeSelectedProfileServicesAsync(services2, vm2);
                    SqliteConnection.ClearAllPools();
                }
            }
        }
        finally
        {
            if (Directory.Exists(rootDirectory))
            {
                try { Directory.Delete(rootDirectory, recursive: true); } catch { }
            }
        }
    }

    private sealed class DummyCalendarTemplate : IDataTemplate
    {
        public Control? Build(object? param) => null;
        public bool Match(object? data) => true;
    }

    private sealed class Wave42Cluster3Fixture : IAsyncDisposable
    {
        private readonly string rootDirectory;
        private readonly bool ownsRoot;
        private readonly ServiceProvider services;
        private int disposed;

        private Wave42Cluster3Fixture(string rootDirectory, bool ownsRoot, ServiceProvider services, MainWindowViewModel viewModel)
        {
            this.rootDirectory = rootDirectory;
            this.ownsRoot = ownsRoot;
            this.services = services;
            ViewModel = viewModel;
        }

        public ServiceProvider Services => services;
        public MainWindowViewModel ViewModel { get; }

        public Task OnActorAsync(Func<Task> action) => TestLiveUiDispatcher.InvokeAsync(action);

        public async Task OpenCalendarAgendaReadyAsync()
        {
            var template = new DummyCalendarTemplate();
            ViewModel.OpenCalendarCompanionCommand.Execute(null);
            ViewModel.SetCalendarWorkspaceTemplates(new CalendarPresentationTemplates(template, template, template, template));
            await ViewModel.UseCalendarAgendaCommand.ExecuteAsync(null);
            Assert.Equal(CalendarPresentationState.Ready, ViewModel.CalendarWorkspaceSnapshot?.State);
        }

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
                $"Timed out waiting for cluster 3 fixture condition (InboxLayout={ViewModel.IsInboxMailLayoutVisible}, HasRealAccounts={ViewModel.HasRealAccounts}, Accounts={ViewModel.Accounts.Count}, Messages={ViewModel.Messages.Count}, Tasks={ViewModel.LocalTasks.Count}, MailLoading={ViewModel.MailLoading.State}:{ViewModel.MailLoading.Detail}, Status={ViewModel.StatusText}).");
        }

        public static async Task<Wave42Cluster3Fixture> CreateAsync(bool seedSentMail, string? customRootDirectory = null)
        {
            TestLiveUiDispatcher.EnsureInitialized();
            var ownsRoot = customRootDirectory is null;
            var rootDirectory = customRootDirectory ?? Path.Combine(Path.GetTempPath(), $"tapal-w42-c3-{Guid.NewGuid():N}");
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

            if (seedSentMail)
            {
                var owner = await configuration.AcquireAccountSyncLeaseAsync("acct-w42c3", CancellationToken.None);
                try
                {
                    var draft = new StoredImapSmtpAccount(
                        AccountId: "acct-w42c3",
                        DisplayName: "Cluster3 Account",
                        EmailAddress: "sender@example.com",
                        ProviderProfileId: "custom-imap-smtp",
                        ImapHost: "imap.example.com",
                        ImapPort: 993,
                        ImapSecurity: MailTransportSecurity.SslTls,
                        SmtpHost: "smtp.example.com",
                        SmtpPort: 587,
                        SmtpSecurity: MailTransportSecurity.StartTls,
                        AuthenticationKind: MailAuthenticationKind.AppPassword,
                        CredentialUserName: "sender@example.com",
                        SecretName: "secret-acct-w42c3",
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
                            new MailFolder("acct-w42c3-inbox", issued.AccountId, "Inbox", WellKnownFolder.Inbox, "INBOX", 0, 0),
                            new MailFolder("acct-w42c3-sent", issued.AccountId, "Sent", WellKnownFolder.Sent, "Sent", 1, 0)
                        ],
                        CancellationToken.None);
                }
                finally
                {
                    await owner.DisposeAsync();
                }

                var sentRaw =
                    "From: sender@example.com\r\n" +
                    "To: recipient@example.com\r\n" +
                    "Subject: Follow-up Sent Contract\r\n" +
                    "Message-ID: <sent-c3@example.com>\r\n" +
                    "\r\nPlease confirm.\r\n";

                var sentMessage = new MailMessage(
                    Summary: new MailMessageSummary(
                        Id: "msg-sent-c3",
                        AccountId: "acct-w42c3",
                        FolderId: "acct-w42c3-sent",
                        From: "sender@example.com",
                        To: ["recipient@example.com"],
                        Cc: [],
                        Subject: "Follow-up Sent Contract",
                        BodyPreview: "Please confirm.",
                        Date: DateTimeOffset.UtcNow.AddMinutes(-5),
                        IsRead: true,
                        IsFlagged: false,
                        HasAttachments: false,
                        ThreadId: "thread-msg-sent-c3",
                        ProviderMessageId: "701"),
                    PlainTextBody: "Please confirm.",
                    HtmlBody: "<p>Please confirm.</p>",
                    Parts: [new MimePart("text/plain", null, 15, "parts/msg-sent-c3.txt")],
                    Attachments: [],
                    IsBodyTruncated: false);
                await mailStore.UpsertMessageAsync(sentMessage, "raw/msg-sent-c3.eml", CancellationToken.None);
                await mailStore.SaveRawMimeAsync("msg-sent-c3", new MemoryStream(Encoding.UTF8.GetBytes(sentRaw)), CancellationToken.None);
            }

            MainWindowViewModel viewModel = null!;
            await TestLiveUiDispatcher.InvokeAsync(async () =>
            {
                viewModel = services.GetRequiredService<MainWindowViewModel>();
                await viewModel.InitializeAsync();
                await viewModel.SkipOnboardingCommand.ExecuteAsync(null);
            });

            return new Wave42Cluster3Fixture(rootDirectory, ownsRoot, services, viewModel);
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
                if (ownsRoot && Directory.Exists(rootDirectory))
                {
                    try { Directory.Delete(rootDirectory, recursive: true); } catch { }
                }
            }
        }
    }

    private static string CreatePrivateTempDirectory(string prefix)
    {
        var raw = Path.Combine(Path.GetTempPath(), $"{prefix}{Guid.NewGuid():N}");
        Directory.CreateDirectory(raw);
        if (OperatingSystem.IsMacOS())
        {
            File.SetUnixFileMode(raw, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        return ResolveDirectoryRealPath(raw);
    }

    private static string ResolveDirectoryRealPath(string directoryPath)
    {
        var full = Path.GetFullPath(directoryPath).TrimEnd(Path.DirectorySeparatorChar);
        if (string.IsNullOrEmpty(full) || !full.StartsWith('/'))
        {
            return Path.GetFullPath(directoryPath);
        }

        var current = "/";
        foreach (var segment in full[1..].Split('/'))
        {
            if (string.IsNullOrEmpty(segment))
            {
                continue;
            }

            var candidate = Path.Combine(current, segment);
            var target = new DirectoryInfo(candidate).ResolveLinkTarget(returnFinalTarget: true);
            current = target is not null
                ? (Path.IsPathFullyQualified(target.FullName)
                    ? Path.GetFullPath(target.FullName)
                    : Path.GetFullPath(Path.Combine(current, target.FullName)))
                : candidate;
        }

        return current;
    }
}
