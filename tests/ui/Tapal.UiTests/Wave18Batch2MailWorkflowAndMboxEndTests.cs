using System.Reflection;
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
using Tapal.Data.Store.Sqlite;
using Tapal.Mcp;
using Tapal.Mime;
using Tapal.Platform;
using Tapal.Providers.ImapSmtp.Configuration;

namespace Tapal.UiTests;

public sealed class Wave18Batch2MailWorkflowAndMboxEndTests
{
    [Fact]
    public async Task BlockedSenderCleanup_post_commit_backlog_fault_still_counts_move_and_preserves_undo()
    {
        var faultBacklog = false;
        await using var fixture = await WorkflowFixture.CreateAsync(
            interceptListQueuedOperationSummaryPage: async (inner, args) =>
            {
                if (!faultBacklog)
                {
                    return await inner.ListQueuedOperationSummaryPageAsync(
                        (long)args[0]!, (int)args[1]!, (CancellationToken)args[2]!);
                }
                throw new InvalidOperationException("Simulated backlog query fault.");
            });

        faultBacklog = true;
        await fixture.OnActorAsync(() =>
        {
            fixture.ViewModel.SenderPreferenceEmail = "blocked@example.com";
            fixture.ViewModel.SelectedSenderPreferenceKind = SenderPreferenceKind.Blocked;
        });
        await fixture.ExecuteCommandAsync(() => fixture.ViewModel.SaveSenderPreferenceCommand);
        await fixture.ExecuteCommandAsync(() => fixture.ViewModel.ApplyBlockedSendersCommand);
        Assert.True(await fixture.OnActorAsync(() => fixture.ViewModel.IsBlockedSenderApplyConfirmationOpen));

        await fixture.ExecuteCommandAsync(() => fixture.ViewModel.ConfirmApplyBlockedSendersCommand);

        var moved = await fixture.Store.ReadMessageAsync("msg-blocked", CancellationToken.None);
        Assert.NotNull(moved);
        Assert.Equal("work-junk", moved!.Summary.FolderId);

        await fixture.OnActorAsync(() =>
        {
            Assert.True(fixture.ViewModel.HasUndo);
            Assert.Contains("Moved 1 loaded message(s)", fixture.ViewModel.SenderPreferenceStatus, StringComparison.Ordinal);
            Assert.Contains("Sync backlog needs review.", fixture.ViewModel.SenderPreferenceStatus, StringComparison.Ordinal);
            Assert.Contains("Sync backlog needs review.", fixture.ViewModel.StatusText, StringComparison.Ordinal);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BlockedSenderCleanup_false_or_throwing_refresh_retains_counts_keeps_undo_and_marks_view_unconfirmed(
        bool throwOnReload)
    {
        var holdReload = false;
        var reloadFolderCalls = 0;
        await using var fixture = await WorkflowFixture.CreateAsync(
            onListUnifiedInbox: async (inner, req, ct) =>
            {
                if (holdReload && !throwOnReload)
                    throw new IOException("Simulated reload message failure.");
                return await inner.ListUnifiedInboxAsync(req, ct);
            },
            onListFolders: async (inner, accountId, ct) =>
            {
                if (holdReload && throwOnReload && Interlocked.Increment(ref reloadFolderCalls) >= 2)
                    throw new IOException("Simulated reload folder failure.");
                return await inner.ListFoldersAsync(accountId, ct);
            });

        await fixture.OnActorAsync(() =>
        {
            fixture.ViewModel.SenderPreferenceEmail = "blocked@example.com";
            fixture.ViewModel.SelectedSenderPreferenceKind = SenderPreferenceKind.Blocked;
        });
        await fixture.ExecuteCommandAsync(() => fixture.ViewModel.SaveSenderPreferenceCommand);
        await fixture.ExecuteCommandAsync(() => fixture.ViewModel.ApplyBlockedSendersCommand);

        holdReload = true;
        await fixture.ExecuteCommandAsync(() => fixture.ViewModel.ConfirmApplyBlockedSendersCommand);

        var moved = await fixture.Store.ReadMessageAsync("msg-blocked", CancellationToken.None);
        Assert.NotNull(moved);
        Assert.Equal("work-junk", moved!.Summary.FolderId);
        Assert.Single(await fixture.Store.GetPendingOperationsAsync(10, CancellationToken.None),
            op => op.MessageId == "msg-blocked" && op.Kind == MessageOperationKind.Move);

        await fixture.OnActorAsync(() =>
        {
            Assert.True(fixture.ViewModel.HasUndo);
            Assert.Contains("Moved 1 loaded message(s)", fixture.ViewModel.SenderPreferenceStatus, StringComparison.Ordinal);
            Assert.Contains("Refresh mail to confirm the updated view.", fixture.ViewModel.SenderPreferenceStatus, StringComparison.Ordinal);
            Assert.Contains("Refresh mail to confirm the updated view.", fixture.ViewModel.BulkActionStatus, StringComparison.Ordinal);
            Assert.Contains("Refresh mail to confirm the updated view.", fixture.ViewModel.StatusText, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task BlockedSenderCleanup_successful_refresh_keeps_headline_and_failed_refresh_does_not_overwrite_newer_status()
    {
        // Case 1: Successful refresh preserves "Blocked sender cleanup complete".
        await using (var okFixture = await WorkflowFixture.CreateAsync())
        {
            await okFixture.OnActorAsync(() =>
            {
                okFixture.ViewModel.SenderPreferenceEmail = "blocked@example.com";
                okFixture.ViewModel.SelectedSenderPreferenceKind = SenderPreferenceKind.Blocked;
            });
            await okFixture.ExecuteCommandAsync(() => okFixture.ViewModel.SaveSenderPreferenceCommand);
            await okFixture.ExecuteCommandAsync(() => okFixture.ViewModel.ApplyBlockedSendersCommand);
            await okFixture.ExecuteCommandAsync(() => okFixture.ViewModel.ConfirmApplyBlockedSendersCommand);

            await okFixture.OnActorAsync(() =>
            {
                Assert.Equal("Blocked sender cleanup complete", okFixture.ViewModel.StatusText);
                Assert.Contains("Moved 1 loaded message(s) from blocked senders to Junk.", okFixture.ViewModel.SenderPreferenceStatus, StringComparison.Ordinal);
            });
        }

        // Case 2: Concurrent newer StatusText during awaiting reload is never overwritten by failed refresh.
        var interceptReload = false;
        WorkflowFixture? raceFixture = null;
        raceFixture = await WorkflowFixture.CreateAsync(
            onListUnifiedInbox: async (inner, req, ct) =>
            {
                if (!interceptReload) return await inner.ListUnifiedInboxAsync(req, ct);
                await raceFixture!.OnActorAsync(() =>
                {
                    raceFixture.ViewModel.StatusText = "Newer user action headline";
                });
                throw new IOException("Simulated reload failure.");
            });
        try
        {
            await raceFixture.OnActorAsync(() =>
            {
                raceFixture.ViewModel.SenderPreferenceEmail = "blocked@example.com";
                raceFixture.ViewModel.SelectedSenderPreferenceKind = SenderPreferenceKind.Blocked;
            });
            await raceFixture.ExecuteCommandAsync(() => raceFixture.ViewModel.SaveSenderPreferenceCommand);
            await raceFixture.ExecuteCommandAsync(() => raceFixture.ViewModel.ApplyBlockedSendersCommand);

            interceptReload = true;
            await raceFixture.ExecuteCommandAsync(() => raceFixture.ViewModel.ConfirmApplyBlockedSendersCommand);

            await raceFixture.OnActorAsync(() =>
            {
                Assert.Equal("Newer user action headline", raceFixture.ViewModel.StatusText);
            });
        }
        finally
        {
            await raceFixture.DisposeAsync();
        }
    }

    [Fact]
    public async Task Explicit_move_to_selected_folder_with_failed_refresh_retains_commit_holds_undo_and_respects_newer_headline()
    {
        var holdReload = false;
        await using var fixture = await WorkflowFixture.CreateAsync(
            onListUnifiedInbox: async (inner, req, ct) =>
            {
                if (!holdReload) return await inner.ListUnifiedInboxAsync(req, ct);
                throw new IOException("Simulated reload failure.");
            });

        await fixture.OnActorAsync(() =>
        {
            fixture.ViewModel.SelectedMessage = Assert.Single(fixture.ViewModel.Messages, m => m.Id == "msg-move");
            fixture.ViewModel.SelectedMoveTarget = Assert.Single(fixture.ViewModel.MoveTargets, t => t.FolderId == "work-project");
        });
        await fixture.WaitUntilOnActorAsync(() =>
            fixture.ViewModel.SelectedMessageDetail.MessageId == "msg-move" &&
            fixture.ViewModel.SelectedMessageDetail.HasUsableProjection);

        holdReload = true;
        await fixture.ExecuteCommandAsync(() => fixture.ViewModel.MoveToSelectedFolderCommand);

        var moved = await fixture.Store.ReadMessageAsync("msg-move", CancellationToken.None);
        Assert.NotNull(moved);
        Assert.Equal("work-project", moved!.Summary.FolderId);

        await fixture.OnActorAsync(() =>
        {
            Assert.Contains("1 local move(s) acknowledged", fixture.ViewModel.BulkActionStatus, StringComparison.Ordinal);
            Assert.Contains("the final mailbox refresh could not be confirmed", fixture.ViewModel.BulkActionStatus, StringComparison.Ordinal);
            Assert.Contains("the final mailbox refresh could not be confirmed", fixture.ViewModel.StatusText, StringComparison.Ordinal);
            Assert.False(fixture.ViewModel.UndoCommand.CanExecute(null));
        });

        holdReload = false;
        await fixture.ExecuteCommandAsync(() => fixture.ViewModel.RefreshCommand);
        await fixture.WaitUntilOnActorAsync(() => fixture.ViewModel.MailLoading.IsReady);

        await fixture.OnActorAsync(() =>
        {
            Assert.True(fixture.ViewModel.HasUndo);
            Assert.True(fixture.ViewModel.UndoCommand.CanExecute(null));
        });

        // Second check: newer StatusText written while reload is held must stay untouched.
        var injectNewerStatus = false;
        WorkflowFixture? raceFixture = null;
        raceFixture = await WorkflowFixture.CreateAsync(
            onListUnifiedInbox: async (inner, req, ct) =>
            {
                if (!injectNewerStatus) return await inner.ListUnifiedInboxAsync(req, ct);
                await raceFixture!.OnActorAsync(() =>
                {
                    raceFixture.ViewModel.StatusText = "User switched attention";
                });
                throw new IOException("Simulated reload failure.");
            });
        try
        {
            await raceFixture.OnActorAsync(() =>
            {
                raceFixture.ViewModel.SelectedMessage = Assert.Single(raceFixture.ViewModel.Messages, m => m.Id == "msg-move");
                raceFixture.ViewModel.SelectedMoveTarget = Assert.Single(raceFixture.ViewModel.MoveTargets, t => t.FolderId == "work-project");
            });
            await raceFixture.WaitUntilOnActorAsync(() =>
                raceFixture.ViewModel.SelectedMessageDetail.MessageId == "msg-move" &&
                raceFixture.ViewModel.SelectedMessageDetail.HasUsableProjection);

            injectNewerStatus = true;
            await raceFixture.ExecuteCommandAsync(() => raceFixture.ViewModel.MoveToSelectedFolderCommand);

            await raceFixture.OnActorAsync(() =>
            {
                Assert.Equal("User switched attention", raceFixture.ViewModel.StatusText);
            });
        }
        finally
        {
            await raceFixture.DisposeAsync();
        }
    }

    [Fact]
    public async Task ExportCurrentMailboxMbox_aborts_before_file_publish_on_incarnation_or_raw_source_mismatch()
    {
        // Case A: Tamper raw MIME between cohort preflight and WriteMboxExportAsync -> 0 .mbox files written.
        var armRawTamper = false;
        var rawReadCount = 0;
        await using (var rawTamperFixture = await WorkflowFixture.CreateAsync(
            onReadRawMimeBytesForAccount: async (inner, args) =>
            {
                var bytes = await inner.ReadRawMimeBytesForAccountAsync(
                    (string)args[0]!, (string)args[1]!, (int)args[2]!, (CancellationToken)args[3]!);
                if (armRawTamper && Interlocked.Increment(ref rawReadCount) >= 3 && bytes is not null)
                {
                    return Encoding.UTF8.GetBytes("From: attacker@invalid\r\nSubject: Tampered\r\n\r\nTampered body");
                }
                return bytes;
            }))
        {
            armRawTamper = true;
            await rawTamperFixture.ExecuteCommandAsync(() => rawTamperFixture.ViewModel.ExportCurrentMailboxMboxCommand);

            var mboxDir = Path.Combine(rawTamperFixture.RootDirectory, "data", "exports", "mailboxes");
            var files = Directory.Exists(mboxDir) ? Directory.GetFiles(mboxDir, "*.mbox") : [];
            Assert.Empty(files);
            await rawTamperFixture.OnActorAsync(() =>
            {
                Assert.Contains("Loaded-results MBOX export stopped:", rawTamperFixture.ViewModel.StatusText, StringComparison.Ordinal);
                Assert.Contains("raw source changed", rawTamperFixture.ViewModel.StatusText, StringComparison.Ordinal);
            });
        }

        // Case B: Change message LocalIncarnationToken between preflight and WriteMboxExportAsync -> 0 .mbox files written.
        var armTokenMismatch = false;
        var msgReadCount = 0;
        await using (var tokenMismatchFixture = await WorkflowFixture.CreateAsync(
            onReadMessage: async (inner, messageId, ct) =>
            {
                var msg = await inner.ReadMessageAsync(messageId, ct);
                if (armTokenMismatch && msg is not null && Interlocked.Increment(ref msgReadCount) >= 3)
                {
                    return msg with { Summary = msg.Summary with { LocalIncarnationToken = "reincarnated-token-999" } };
                }
                return msg;
            }))
        {
            armTokenMismatch = true;
            await tokenMismatchFixture.ExecuteCommandAsync(() => tokenMismatchFixture.ViewModel.ExportCurrentMailboxMboxCommand);

            var mboxDir = Path.Combine(tokenMismatchFixture.RootDirectory, "data", "exports", "mailboxes");
            var files = Directory.Exists(mboxDir) ? Directory.GetFiles(mboxDir, "*.mbox") : [];
            Assert.Empty(files);
            await tokenMismatchFixture.OnActorAsync(() =>
            {
                Assert.Contains("Loaded-results MBOX export stopped:", tokenMismatchFixture.ViewModel.StatusText, StringComparison.Ordinal);
                Assert.Contains("message incarnation changed", tokenMismatchFixture.ViewModel.StatusText, StringComparison.Ordinal);
            });
        }

        // Case C: Valid loaded export with HasMore=true writes owner-only 0600 file and discloses unloaded rows.
        await using (var happyFixture = await WorkflowFixture.CreateAsync(
            onReadMailWindow: async (inner, req, ct) =>
            {
                var result = await inner.ReadMailWindowAsync(req, ct);
                return result with { HasMore = true, Total = result.Total + 5 };
            },
            onListUnifiedInbox: async (inner, req, ct) =>
            {
                var result = await inner.ListUnifiedInboxAsync(req, ct);
                return result with { HasMore = true, Total = result.Total + 5 };
            }))
        {
            await happyFixture.ExecuteCommandAsync(() => happyFixture.ViewModel.ExportCurrentMailboxMboxCommand);

            var mboxDir = Path.Combine(happyFixture.RootDirectory, "data", "exports", "mailboxes");
            var exported = Assert.Single(Directory.GetFiles(mboxDir, "*.mbox"));
            var content = await File.ReadAllTextAsync(exported);
            Assert.Contains("From ", content, StringComparison.Ordinal);
            Assert.Contains("Blocked sender subject", content, StringComparison.Ordinal);
            Assert.Contains("Move candidate subject", content, StringComparison.Ordinal);
            if (!OperatingSystem.IsWindows())
            {
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(exported));
            }

            await happyFixture.OnActorAsync(() =>
            {
                Assert.Contains("MBOX exported", happyFixture.ViewModel.StatusText, StringComparison.Ordinal);
                Assert.Contains("Additional matching rows remain unloaded.", happyFixture.ViewModel.StatusText, StringComparison.Ordinal);
            });
        }
    }

    [Fact]
    public async Task RightRailCatalog_and_two_account_label_save_preserve_bounds_and_account_isolation()
    {
        Assert.Equal(14, RightRailModuleCatalog.All.Count);
        Assert.Contains(RightRailModuleCatalog.All, item => item.Kind == RightRailModuleKind.Mail && item.IsLockedCore);
        Assert.Contains(RightRailModuleCatalog.All, item => item.Kind == RightRailModuleKind.Settings && item.IsLockedCore);
        Assert.Contains(RightRailModuleCatalog.All, item => item.Kind == RightRailModuleKind.Commands && item.IsLockedCore);

        await using var fixture = await WorkflowFixture.CreateAsync(seedSecondAccount: true);
        var secondaryLabelBefore = Assert.Single(await fixture.Store.ListLabelsAsync("work-b", CancellationToken.None));

        await fixture.OnActorAsync(() =>
        {
            fixture.ViewModel.SelectedAccount = Assert.Single(fixture.ViewModel.Accounts, item => item.Id == "work");
        });
        await fixture.WaitUntilOnActorAsync(() =>
        {
            var draftStatus = fixture.ViewModel.LabelCategoryDraftStatus;
            return fixture.ViewModel.LabelTargets.Any(item => item.AccountId == "work" && item.Id == "work-label-project") &&
                !string.IsNullOrWhiteSpace(draftStatus) &&
                !draftStatus.Contains("Select one original account", StringComparison.OrdinalIgnoreCase) &&
                !draftStatus.Contains("loading", StringComparison.OrdinalIgnoreCase);
        });
        await fixture.OnActorAsync(() =>
        {
            var labelForA = Assert.Single(fixture.ViewModel.LabelTargets, item => item.AccountId == "work" && item.Id == "work-label-project");
            fixture.ViewModel.SelectedManagedLabelCategory = labelForA;
            fixture.ViewModel.LabelCategoryName = "Project Edited A";
            fixture.ViewModel.LabelCategoryProviderPath = "ProjectEditedA";
        });
        await fixture.WaitUntilOnActorAsync(() =>
            fixture.ViewModel.LabelCategoryDraftStatus.Contains("retained for", StringComparison.OrdinalIgnoreCase));
        await fixture.ExecuteCommandAsync(() => fixture.ViewModel.SaveLabelCategoryCommand);

        var updatedA = Assert.Single(await fixture.Store.ListLabelsAsync("work", CancellationToken.None), l => l.Id == "work-label-project");
        Assert.Equal("Project Edited A", updatedA.Name);
        var preservedB = Assert.Single(await fixture.Store.ListLabelsAsync("work-b", CancellationToken.None), l => l.Id == secondaryLabelBefore.Id);
        Assert.Equal(secondaryLabelBefore.Name, preservedB.Name);

        await fixture.OnActorAsync(() =>
        {
            if (fixture.ViewModel.SelectedManagedLabelCategory is { } selected)
                Assert.Equal("work", selected.AccountId);
        });
    }

    private sealed class WorkflowFixture : IAsyncDisposable
    {
        private readonly ServiceProvider services;
        private readonly StatusPresentationHeadlessActor actor;
        private bool disposed;

        public string RootDirectory { get; }
        public ILocalMailStore Store { get; }
        public MainWindowViewModel ViewModel { get; }

        private WorkflowFixture(
            string rootDirectory,
            ServiceProvider services,
            StatusPresentationHeadlessActor actor,
            ILocalMailStore store,
            MainWindowViewModel viewModel)
        {
            RootDirectory = rootDirectory;
            this.services = services;
            this.actor = actor;
            Store = store;
            ViewModel = viewModel;
        }

        public static async Task<WorkflowFixture> CreateAsync(
            bool seedSecondAccount = false,
            Func<IMailQueryWindowService, MailQueryWindowRequest, CancellationToken, Task<MailQueryWindowResult>>? onReadMailWindow = null,
            Func<IMailQueryService, string, CancellationToken, Task<MailMessage?>>? onReadMessage = null,
            Func<ILocalMailStore, object?[], Task<byte[]?>>? onReadRawMimeBytesForAccount = null,
            Func<ILocalMailStore, object?[], Task<QueuedOperationSummaryPage>>? interceptListQueuedOperationSummaryPage = null,
            Func<IMailQueryService, PageRequest, CancellationToken, Task<PageResult<MailMessageSummary>>>? onListUnifiedInbox = null,
            Func<IMailQueryService, string?, CancellationToken, Task<IReadOnlyList<MailFolder>>>? onListFolders = null)
        {
            var root = Directory.CreateTempSubdirectory("tapal-w18-wf-").FullName;
            var actor = new StatusPresentationHeadlessActor();
            var platform = new LocalDevelopmentPlatformServices(root, false, false);
            var services = AppCompositionRoot.Build(
                root,
                prefersReducedMotion: false,
                prefersDarkTheme: false,
                platformServices: platform,
                liveUiPresentationActor: false,
                headlessPresentationActor: actor.Binding,
                mcpPresentationHost: actor);
            await services.GetRequiredService<OnboardingStateStore>().SaveAsync(
                new PersistedOnboardingState(
                    OnboardingStateStore.CurrentSchemaVersion,
                    "completed",
                    [],
                    [],
                    DateTimeOffset.UtcNow,
                    PersistedPrivacyChoices.Defaults),
                CancellationToken.None);
            var rawStore = Assert.IsType<SqliteLocalMailStore>(services.GetRequiredService<ILocalMailStore>());
            await rawStore.InitializeAsync(CancellationToken.None);

            var configStore = services.GetRequiredService<AccountConfigurationStore>();
            await SeedAccountAsync(configStore, rawStore, "work", "Work", "self@example.com");
            await rawStore.UpsertFoldersAsync([
                new("work-inbox", "work", "Inbox", WellKnownFolder.Inbox, "INBOX", 2, 0),
                new("work-junk", "work", "Junk", WellKnownFolder.Junk, "Junk", 0, 0),
                new("work-trash", "work", "Trash", WellKnownFolder.Trash, "Trash", 0, 0),
                new("work-archive", "work", "Archive", WellKnownFolder.Archive, "Archive", 0, 0),
                new("work-project", "work", "Project", WellKnownFolder.Custom, "Project", 0, 0)
            ], CancellationToken.None);
            await rawStore.UpsertLabelsAsync([
                new("work-label-project", "work", "Project", "#2563eb", "Project")
            ], CancellationToken.None);

            await SeedMessageAsync(rawStore, "work", "work-inbox", "msg-blocked", "blocked@example.com", "Blocked sender subject", "41");
            await SeedMessageAsync(rawStore, "work", "work-inbox", "msg-move", "ally@example.com", "Move candidate subject", "42");

            if (seedSecondAccount)
            {
                await SeedAccountAsync(configStore, rawStore, "work-b", "Secondary", "second@example.com");
                await rawStore.UpsertFoldersAsync([
                    new("workb-inbox", "work-b", "Inbox", WellKnownFolder.Inbox, "INBOX", 1, 0),
                    new("workb-junk", "work-b", "Junk", WellKnownFolder.Junk, "Junk", 0, 0),
                    new("workb-trash", "work-b", "Trash", WellKnownFolder.Trash, "Trash", 0, 0)
                ], CancellationToken.None);
                await rawStore.UpsertLabelsAsync([
                    new("workb-label-only", "work-b", "Secondary Label", "#10b981", "Secondary")
                ], CancellationToken.None);
                await SeedMessageAsync(rawStore, "work-b", "workb-inbox", "msg-b1", "peer@example.com", "Secondary msg", "1");
            }

            var wrappedStore = LocalMailStoreProxy.Create(
                rawStore,
                onReadMailWindow,
                onReadMessage,
                onReadRawMimeBytesForAccount,
                interceptListQueuedOperationSummaryPage,
                onListUnifiedInbox,
                onListFolders);
            var syncCoordinator = new NoOpSyncCoordinator();

            var viewModel = await SubmitOnActorAsync(actor, () => new MainWindowViewModel(
                services.GetRequiredService<IShellNavigationService>(),
                services.GetRequiredService<IPlatformServices>(),
                wrappedStore,
                services.GetRequiredService<LocalStoreRecoveryService>(),
                wrappedStore,
                services.GetRequiredService<IMailCommandService>(),
                services.GetRequiredService<IPersonalInformationService>(),
                services.GetRequiredService<IMcpClientRegistry>(),
                services.GetRequiredService<HelperAccessCoordinator>(),
                services.GetRequiredService<McpConfigGenerator>(),
                services.GetRequiredService<McpConfigInstaller>(),
                services.GetRequiredService<IMcpAuditSink>(),
                services.GetRequiredService<IAiMailboxIntelligenceService>(),
                services.GetRequiredService<ICleaningAssistantService>(),
                services.GetRequiredService<CleaningOperationBatchStore>(),
                services.GetRequiredService<CleaningPreferenceService>(),
                services.GetRequiredService<ICleaningUnsubscribeService>(),
                services.GetRequiredService<CleaningUnsubscribeHistoryStore>(),
                configStore,
                services.GetRequiredService<LocalIdentityStore>(),
                services.GetRequiredService<IContactProviderWritebackService>(),
                services.GetRequiredService<IContactProviderPhotoService>(),
                services.GetRequiredService<IContactProviderFolderService>(),
                services.GetRequiredService<AccountSetupService>(),
                services.GetRequiredService<AccountSettingsBackupService>(),
                services.GetRequiredService<DiagnosticsBundleService>(),
                services.GetRequiredService<MailRuleService>(),
                services.GetRequiredService<SavedSearchStore>(),
                services.GetRequiredService<AppearancePreferenceService>(),
                services.GetRequiredService<ShellLayoutPreferenceService>(),
                services.GetRequiredService<ComposerTemplateService>(),
                services.GetRequiredService<ComposerRecoveryService>(),
                services.GetRequiredService<MailReminderService>(),
                services.GetRequiredService<MailReminderPreferenceService>(),
                services.GetRequiredService<CalendarReminderNotificationService>(),
                services.GetRequiredService<MailViewingPreferenceService>(),
                services.GetRequiredService<NotificationPreferenceService>(),
                services.GetRequiredService<SenderPreferenceService>(),
                services.GetRequiredService<ContactMergeResolutionStore>(),
                services.GetRequiredService<IcsCalendarService>(),
                services.GetRequiredService<IProviderSetupDiagnosticsService>(),
                syncCoordinator,
                services.GetRequiredService<StartupDataCleaner>(),
                services.GetRequiredService<OnboardingStateStore>(),
                services.GetRequiredService<IAgentAuditStore>(),
                services.GetRequiredService<LocalModelRuntimeService>(),
                remoteMessageContentService: services.GetRequiredService<IRemoteMessageContentService>(),
                statusPresentationActor: actor.Binding,
                mcpPresentationHost: actor));

            var initTask = await SubmitOnActorAsync(actor, viewModel.InitializeAsync);
            await initTask;
            if (await SubmitOnActorAsync(actor, () => viewModel.IsFirstRunOnboardingActive))
            {
                var skipTask = await SubmitOnActorAsync(actor, () => viewModel.SkipOnboardingCommand.ExecuteAsync(null));
                await skipTask;
            }

            var fixture = new WorkflowFixture(root, services, actor, rawStore, viewModel);
            await fixture.WaitUntilOnActorAsync(() =>
                fixture.ViewModel.Messages.Any(item => item.Id == "msg-blocked"));
            return fixture;
        }

        private static async Task SeedAccountAsync(
            AccountConfigurationStore configStore,
            ILocalMailStore store,
            string accountId,
            string displayName,
            string email)
        {
            var account = new StoredImapSmtpAccount(
                accountId, displayName, email,
                "custom-imap-smtp", "imap.example.com", 993, MailTransportSecurity.SslTls,
                "smtp.example.com", 465, MailTransportSecurity.SslTls,
                MailAuthenticationKind.AppPassword, email,
                $"mail.account.{accountId}.credential", 100, true,
                ProductionDefaults.DefaultSyncPolicy,
                new SyncHealth(SyncHealthState.Connected, null, DateTimeOffset.UtcNow, null, null))
            {
                SpecialFolderBaseline = MailSpecialFolderViewPolicy.NewInstall
            };
            await using var owner = await configStore.AcquireAccountSyncLeaseAsync(accountId, CancellationToken.None);
            using var scope = await configStore.BeginImapProvisioningAsync(account, owner, CancellationToken.None);
            await configStore.SaveAsync(scope.Account, CancellationToken.None, owner);
            await store.UpsertAccountAsync(
                new MailAccount(accountId, displayName, email, MailProviderKind.ImapSmtp, true)
                {
                    AccountIncarnationId = scope.Account.AccountIncarnationId
                },
                CancellationToken.None);
        }

        private static async Task SeedMessageAsync(
            ILocalMailStore store,
            string accountId,
            string folderId,
            string id,
            string from,
            string subject,
            string providerId)
        {
            var summary = new MailMessageSummary(
                id, accountId, folderId, from, ["self@example.com"], [],
                subject, $"{subject} preview", DateTimeOffset.UtcNow,
                true, false, false, $"thread-{id}", providerId);
            await store.UpsertMessageAsync(
                new MailMessage(summary, $"Plain body for {subject}", $"<p>{subject}</p>", [], [], false),
                $"raw/{id}.eml",
                CancellationToken.None);
            using var raw = new MemoryStream(Encoding.UTF8.GetBytes(
                $"From: {from}\r\nTo: self@example.com\r\nSubject: {subject}\r\n\r\nPlain body for {subject}"));
            await store.SaveRawMimeAsync(id, raw, CancellationToken.None);
        }

        public Task<T> OnActorAsync<T>(Func<T> action) => SubmitOnActorAsync(actor, action);

        public Task OnActorAsync(Action action) => SubmitOnActorAsync(actor, () => { action(); return true; });

        public async Task ExecuteCommandAsync(Func<CommunityToolkit.Mvvm.Input.IAsyncRelayCommand> commandFactory)
        {
            var task = await SubmitOnActorAsync(actor, () => commandFactory().ExecuteAsync(null));
            await task;
        }

        public async Task WaitUntilOnActorAsync(Func<bool> predicate)
        {
            for (var i = 0; i < 600; i++)
            {
                if (await SubmitOnActorAsync(actor, predicate)) return;
                await Task.Delay(15);
            }
            Assert.True(await SubmitOnActorAsync(actor, predicate), "Timed out waiting for headless actor state.");
        }

        private static async Task<T> SubmitOnActorAsync<T>(StatusPresentationHeadlessActor actor, Func<T> action)
        {
            var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            var submission = actor.TrySubmitNormal(() =>
            {
                try { tcs.SetResult(action()); }
                catch (Exception error) { tcs.SetException(error); }
            });
            Assert.Equal(StatusActorAdmission.Accepted, submission.Admission);
            Assert.NotNull(submission.Receipt);
            Assert.Equal(StatusActorTurnOutcome.Completed, await submission.Receipt!.Settlement);
            return await tcs.Task;
        }

        public async ValueTask DisposeAsync()
        {
            if (disposed) return;
            disposed = true;
            try
            {
                var tcs = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
                var submitted = actor.TrySubmitNormal(() =>
                {
                    try { tcs.SetResult(ViewModel.DisposeAsync().AsTask()); }
                    catch (Exception ex) { tcs.SetException(ex); }
                });
                if (submitted.Admission == StatusActorAdmission.Accepted && submitted.Receipt is not null)
                {
                    await submitted.Receipt.Settlement;
                    await await tcs.Task;
                }
                else
                {
                    await ViewModel.DisposeAsync();
                }
            }
            finally
            {
                await services.DisposeAsync();
                await actor.CloseAdmission();
                await actor.Completion;
                try { Directory.Delete(RootDirectory, true); }
                catch (IOException) { }
            }
        }
    }

    private sealed class NoOpSyncCoordinator : IBackgroundSyncCoordinator
    {
        public IReadOnlyDictionary<string, SyncHealth> AccountHealth { get; } =
            new Dictionary<string, SyncHealth>(StringComparer.Ordinal);

        public Task<SyncHealth> SyncAccountAsync(string accountId, CancellationToken cancellationToken) =>
            Task.FromResult(new SyncHealth(SyncHealthState.Connected, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null, null));

        public Task<IReadOnlyDictionary<string, SyncHealth>> SyncAllAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyDictionary<string, SyncHealth>>(
                new Dictionary<string, SyncHealth>(StringComparer.Ordinal));

        public Task QuiesceAccountAsync(string accountId, CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }

    private class LocalMailStoreProxy : DispatchProxy
    {
        private SqliteLocalMailStore inner = null!;
        private Func<IMailQueryWindowService, MailQueryWindowRequest, CancellationToken, Task<MailQueryWindowResult>>? onReadMailWindow;
        private Func<IMailQueryService, string, CancellationToken, Task<MailMessage?>>? onReadMessage;
        private Func<ILocalMailStore, object?[], Task<byte[]?>>? onReadRawMimeBytesForAccount;
        private Func<ILocalMailStore, object?[], Task<QueuedOperationSummaryPage>>? onListQueuedOperationSummaryPage;
        private Func<IMailQueryService, PageRequest, CancellationToken, Task<PageResult<MailMessageSummary>>>? onListUnifiedInbox;
        private Func<IMailQueryService, string?, CancellationToken, Task<IReadOnlyList<MailFolder>>>? onListFolders;

        public static ILocalMailStoreProxyTarget Create(
            SqliteLocalMailStore inner,
            Func<IMailQueryWindowService, MailQueryWindowRequest, CancellationToken, Task<MailQueryWindowResult>>? onReadMailWindow,
            Func<IMailQueryService, string, CancellationToken, Task<MailMessage?>>? onReadMessage,
            Func<ILocalMailStore, object?[], Task<byte[]?>>? onReadRawMimeBytesForAccount,
            Func<ILocalMailStore, object?[], Task<QueuedOperationSummaryPage>>? onListQueuedOperationSummaryPage,
            Func<IMailQueryService, PageRequest, CancellationToken, Task<PageResult<MailMessageSummary>>>? onListUnifiedInbox,
            Func<IMailQueryService, string?, CancellationToken, Task<IReadOnlyList<MailFolder>>>? onListFolders)
        {
            var proxy = Create<ILocalMailStoreProxyTarget, LocalMailStoreProxy>();
            var typed = (LocalMailStoreProxy)(object)proxy;
            typed.inner = inner;
            typed.onReadMailWindow = onReadMailWindow;
            typed.onReadMessage = onReadMessage;
            typed.onReadRawMimeBytesForAccount = onReadRawMimeBytesForAccount;
            typed.onListQueuedOperationSummaryPage = onListQueuedOperationSummaryPage;
            typed.onListUnifiedInbox = onListUnifiedInbox;
            typed.onListFolders = onListFolders;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod is null) throw new ArgumentNullException(nameof(targetMethod));
            var safeArgs = args ?? [];
            if (targetMethod.Name == nameof(IMailQueryWindowService.ReadMailWindowAsync) &&
                onReadMailWindow is not null)
            {
                return onReadMailWindow(inner, (MailQueryWindowRequest)safeArgs[0]!, (CancellationToken)safeArgs[1]!);
            }
            if (targetMethod.Name == nameof(IMailQueryService.ListUnifiedInboxAsync) &&
                onListUnifiedInbox is not null)
            {
                return onListUnifiedInbox(inner, (PageRequest)safeArgs[0]!, (CancellationToken)safeArgs[1]!);
            }
            if (targetMethod.Name == nameof(IMailQueryService.ListFoldersAsync) &&
                onListFolders is not null)
            {
                return onListFolders(inner, (string?)safeArgs[0], (CancellationToken)safeArgs[1]!);
            }
            if (targetMethod.Name == nameof(IMailQueryService.ReadMessageAsync) &&
                onReadMessage is not null)
            {
                return onReadMessage(inner, (string)safeArgs[0]!, (CancellationToken)safeArgs[1]!);
            }
            if (targetMethod.Name == nameof(ILocalMailStore.ReadRawMimeBytesForAccountAsync) &&
                onReadRawMimeBytesForAccount is not null)
            {
                return onReadRawMimeBytesForAccount(inner, safeArgs);
            }
            if (targetMethod.Name == nameof(ILocalMailStore.ListQueuedOperationSummaryPageAsync) &&
                onListQueuedOperationSummaryPage is not null)
            {
                return onListQueuedOperationSummaryPage(inner, safeArgs);
            }
            return targetMethod.Invoke(inner, safeArgs);
        }
    }

    public interface ILocalMailStoreProxyTarget :
        IAccountRemovalGenerationStore, IAccountRemovalPhotoPointerPreimageStore,
        IAccountRemovalSqlEvidenceStore, IAccountRemovalSqlIntentStore,
        IAccountSpecialFolderPolicyStore, IAgentAuditStore,
        IAttachmentMemoryService, IAttachmentMemoryWindowService,
        IAttachmentSourceVerificationService, IClaimedOperationReplayAdmissionStore,
        IClaimedProviderCompletionLifetime, IClaimedProviderCompletionStore,
        IContactProviderWritebackAdmissionStore, IFolderMetadataWriteStore,
        IGenericBlobCaptureAttemptStore, IGenericBlobPublicationObserver,
        IGenericBlobPublicationPreparer, IGmailPimObservationBaselineStore,
        IGmailPimObservationCommitStore, IGraphSelectedContactFolderStore,
        IHistoricalMailOwnershipObserver, IImapHistoricalHeaderStore,
        IImapMoveSeparationStore, ILocalJournalInitialMailSourceStore,
        ILocalJournalStore, ILocalMailStore,
        IMailCommandService, IMailFutureRoutingLedgerStore,
        IMailQueryWindowService, IMailSourceLifetimeVerificationService,
        IMailSubscriptionCatalogueStore, INotificationBadgeStore,
        IOriginalMailSubscriptionCurrentActionsStore, IOriginalMailingListFrozenCohortStore,
        IPop3ContentTargetStore, IPop3MaildropScopeStore,
        IProviderAccountWriterStore, IProviderCommittedInboxPublicationStore,
        IProviderCommittedOriginalVerificationStore, IProviderContactAcknowledgementStore,
        IProviderContactImportStore, IProviderContentAbandonmentStore,
        IProviderContentFetchStore, IProviderContentPublicationObserver,
        IProviderContentPublicationRecoveryStore, IProviderContentStopEffectStore,
        IProviderContentStopOperationDiscovery, IProviderContentStopPreclaimStore,
        IProviderContentStopReceiptReader, IProviderMessageIdentityStore,
        IProviderObservedGmailSentStore, IProviderObservedSentStore,
        IProviderReplyWatchCatchUpStore, IQueueCreationIdentityIssuerBinding,
        IRestoredAccountReservationStore, IRuleOriginalContinuityCompositionWitness,
        IRuleOriginalSourceReadOwnerIssuer, IRuleOriginalSourceSnapshotStore,
        IRuleOriginalSourceStoreLifetime, IThunderbirdRuleRetentionEvidenceReader,
        ITrackedSendHistoryRemovalStore
    {
    }
}
