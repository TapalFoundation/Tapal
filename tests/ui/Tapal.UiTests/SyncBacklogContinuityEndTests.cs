// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Reflection;
using System.Text;
using Innvt.Framework.Chat.Abstractions;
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
using Tapal.Platform;
using Tapal.Providers.ImapSmtp.Configuration;
using Xunit;

namespace Tapal.UiTests;

public sealed class SyncBacklogContinuityEndTests
{
    [Fact]
    public async Task Overlapping_sync_backlog_refreshes_keep_latest_result_and_surviving_selection_continuity()
    {
        var firstReadEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstRead = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var armingCompleted = false;
        var pageCallCount = 0;

        await BacklogFixture.RunAsync(
            onQueuedPageRead: (inner, offset, limit, token) =>
            {
                if (armingCompleted && Interlocked.Increment(ref pageCallCount) == 1)
                {
                    return AwaitFirstSlowPageAsync(inner, offset, limit, token, firstReadEntered, releaseFirstRead);
                }

                return inner.ListQueuedOperationSummaryPageAsync(offset, limit, token);
            },
            async fixture =>
            {
                var viewModel = fixture.ViewModel;
                var store = fixture.Services.GetRequiredService<ILocalMailStore>();
                var identity = await fixture.SeedQueuedArchiveAsync("op-survive-1", messageId: "fixture-001");
                await fixture.SeedQueuedArchiveAsync("op-survive-2", identity, messageId: "fixture-002");

                await fixture.ExecuteCommandOnActorAsync(() => viewModel.RefreshSyncBacklogCommand.ExecuteAsync(null));
                await fixture.OnActorAsync(() =>
                {
                    var originalSelected = Assert.Single(viewModel.SyncBacklog, item => item.Id == "op-survive-1");
                    viewModel.SelectedSyncBacklogItem = originalSelected;
                });
                var originalSelectedRef = await fixture.OnActorAsync(() =>
                    Assert.Single(viewModel.SyncBacklog, item => item.Id == "op-survive-1"));

                await fixture.SeedQueuedArchiveAsync("op-added-3", identity, messageId: "fixture-003");
                armingCompleted = true;

                var firstRefresh = await fixture.OnActorAsync(() => viewModel.RefreshSyncBacklogCommand.ExecuteAsync(null));

                await firstReadEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

                var secondRefresh = await fixture.OnActorAsync(() => viewModel.RefreshSyncBacklogCommand.ExecuteAsync(null));
                releaseFirstRead.TrySetResult(true);
                await Task.WhenAll(firstRefresh, secondRefresh);

                await fixture.OnActorAsync(() =>
                {
                    Assert.Equal(3, viewModel.SyncBacklog.Count);
                    var currentSelected = Assert.Single(viewModel.SyncBacklog, item => item.Id == "op-survive-1");
                    Assert.Same(originalSelectedRef, currentSelected);
                    Assert.Same(originalSelectedRef, viewModel.SelectedSyncBacklogItem);
                });

                var now = DateTimeOffset.UtcNow;
                Assert.Single(await store.ClaimPendingOperationsAsync(
                    identity.AccountId, 10, "complete-lease", now, now.AddMinutes(5), CancellationToken.None),
                    item => item.Id == "op-survive-1");
                Assert.True(await store.MarkClaimedOperationCompletedAsync(
                    "op-survive-1", "complete-lease", now.AddSeconds(1), CancellationToken.None));

                await fixture.ExecuteCommandOnActorAsync(() => viewModel.RefreshSyncBacklogCommand.ExecuteAsync(null));

                await fixture.OnActorAsync(() =>
                {
                    Assert.DoesNotContain(viewModel.SyncBacklog, item => item.Id == "op-survive-1");
                    Assert.Null(viewModel.SelectedSyncBacklogItem);
                });
            });
    }

    [Fact]
    public async Task Sync_backlog_paging_and_conflict_review_transitions_preserve_selection_continuity()
    {
        await BacklogFixture.RunAsync(null, async fixture =>
        {
            var viewModel = fixture.ViewModel;
            var store = fixture.Services.GetRequiredService<ILocalMailStore>();
            QueueCreationIdentity? identity = null;
            for (var index = 1; index <= 30; index++)
            {
                identity = await fixture.SeedQueuedArchiveAsync($"op-page-{index:D2}", identity, $"fixture-{index:D3}");
            }

            await fixture.ExecuteCommandOnActorAsync(() => viewModel.RefreshSyncBacklogCommand.ExecuteAsync(null));
            var picked = await fixture.OnActorAsync(() =>
            {
                Assert.Equal(25, viewModel.SyncBacklog.Count);
                Assert.True(viewModel.HasMoreSyncBacklogItems);

                var item = viewModel.SyncBacklog[0];
                viewModel.SelectedSyncBacklogItem = item;
                return item;
            });

            await fixture.ExecuteCommandOnActorAsync(() => viewModel.LoadMoreSyncBacklogItemsCommand.ExecuteAsync(null));
            var targetId = await fixture.OnActorAsync(() =>
            {
                Assert.Equal(30, viewModel.SyncBacklog.Count);
                Assert.False(viewModel.HasMoreSyncBacklogItems);
                Assert.Same(picked, viewModel.SelectedSyncBacklogItem);
                return viewModel.SyncBacklog[0].Id;
            });

            var now = DateTimeOffset.UtcNow;
            Assert.Contains(
                await store.ClaimPendingOperationsAsync(identity!.AccountId, 50, "review-lease", now, now.AddMinutes(5), CancellationToken.None),
                item => item.Id == targetId);
            Assert.True(await store.MarkClaimedOperationConflictAsync(
                targetId,
                "review-lease",
                "Message already missing on remote server.",
                now.AddSeconds(1),
                CancellationToken.None));

            await fixture.OnActorAsync(() =>
            {
                var beforeRefresh = Assert.Single(viewModel.SyncBacklog, item => item.Id == targetId);
                viewModel.SelectedSyncBacklogItem = beforeRefresh;
            });

            await fixture.ExecuteCommandOnActorAsync(() => viewModel.RefreshSyncBacklogCommand.ExecuteAsync(null));

            await fixture.OnActorAsync(() =>
            {
                Assert.NotNull(viewModel.SelectedSyncBacklogItem);
                Assert.Equal(targetId, viewModel.SelectedSyncBacklogItem!.Id);
                Assert.True(viewModel.IsSyncBacklogWorkConflict);
            });

            await fixture.ExecuteCommandOnActorAsync(() => viewModel.CancelSelectedQueuedOperationCommand.ExecuteAsync(null));

            await fixture.OnActorAsync(() =>
            {
                Assert.DoesNotContain(viewModel.SyncBacklog, item => item.Id == targetId);
                Assert.Null(viewModel.SelectedSyncBacklogItem);
            });
        });
    }

    [Fact]
    public async Task User_reselection_during_awaited_refresh_and_unbound_continuations_preserve_current_selection_only()
    {
        var firstReadEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstRead = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var armingCompleted = false;
        var pageCallCount = 0;

        await BacklogFixture.RunAsync(
            onQueuedPageRead: (inner, offset, limit, token) =>
            {
                if (armingCompleted && Interlocked.Increment(ref pageCallCount) == 1)
                    return AwaitFirstSlowPageAsync(inner, offset, limit, token, firstReadEntered, releaseFirstRead);
                return inner.ListQueuedOperationSummaryPageAsync(offset, limit, token);
            },
            async fixture =>
            {
                var vm = fixture.ViewModel;
                var identity = await fixture.SeedQueuedArchiveAsync("op-reselect-a", messageId: "fixture-001");
                var rowBIdentity = await fixture.SeedQueuedArchiveAsync("op-reselect-b", identity, messageId: "fixture-002");

                await fixture.ExecuteCommandOnActorAsync(() => vm.RefreshSyncBacklogCommand.ExecuteAsync(null));
                await fixture.OnActorAsync(() =>
                {
                    vm.SelectedSyncBacklogItem = Assert.Single(vm.SyncBacklog, i => i.Id == "op-reselect-a");
                });

                armingCompleted = true;
                var slowRefresh = await fixture.OnActorAsync(() => vm.RefreshSyncBacklogCommand.ExecuteAsync(null));
                await firstReadEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

                // User deliberately switches selection to B while query A is in flight; old query must NOT restore A.
                var chosenB = await fixture.OnActorAsync(() =>
                {
                    var b = Assert.Single(vm.SyncBacklog, i => i.Id == "op-reselect-b");
                    vm.SelectedSyncBacklogItem = b;
                    return b;
                });

                releaseFirstRead.TrySetResult(true);
                await slowRefresh;

                await fixture.OnActorAsync(() =>
                {
                    Assert.Same(chosenB, vm.SelectedSyncBacklogItem);
                });

                // Equal/same-value/null/ABA re-selection + retained row reads across subsequent refreshes keep selection intact.
                await fixture.OnActorAsync(() =>
                {
                    vm.SelectedSyncBacklogItem = chosenB;
                    Assert.Same(chosenB, vm.SelectedSyncBacklogItem);
                    vm.SelectedSyncBacklogItem = null;
                    Assert.Null(vm.SelectedSyncBacklogItem);
                    vm.SelectedSyncBacklogItem = chosenB;
                    Assert.Same(chosenB, vm.SelectedSyncBacklogItem);
                });

                await fixture.ExecuteCommandOnActorAsync(() => vm.RefreshSyncBacklogCommand.ExecuteAsync(null));
                await fixture.OnActorAsync(() =>
                {
                    Assert.Same(chosenB, vm.SelectedSyncBacklogItem);
                    Assert.Equal(rowBIdentity.AccountId, chosenB.AccountId);
                });
            });
    }

    [Fact]
    public async Task Explicit_null_to_current_row_choice_and_lost_row_cleanup_preserve_truthful_backlog_selection()
    {
        await BacklogFixture.RunAsync(
            onQueuedPageRead: null,
            async fixture =>
            {
                var vm = fixture.ViewModel;
                var identity = await fixture.SeedQueuedArchiveAsync("op-null-check-1", messageId: "fixture-001");
                await fixture.SeedQueuedArchiveAsync("op-null-check-2", identity, messageId: "fixture-002");

                await fixture.ExecuteCommandOnActorAsync(() => vm.RefreshSyncBacklogCommand.ExecuteAsync(null));

                // Explicit null starts with no implicit auto-selection; explicit user click selects current row.
                await fixture.OnActorAsync(() =>
                {
                    vm.SelectedSyncBacklogItem = null;
                    Assert.Null(vm.SelectedSyncBacklogItem);
                });

                await fixture.ExecuteCommandOnActorAsync(() => vm.RefreshSyncBacklogCommand.ExecuteAsync(null));
                await fixture.OnActorAsync(() =>
                {
                    Assert.Null(vm.SelectedSyncBacklogItem);
                    vm.SelectedSyncBacklogItem = Assert.Single(vm.SyncBacklog, i => i.Id == "op-null-check-2");
                });

                // Cancelling the selected item clears stale selection truthfully after refresh.
                await fixture.ExecuteCommandOnActorAsync(() => vm.CancelSelectedQueuedOperationCommand.ExecuteAsync(null));
                await fixture.OnActorAsync(() =>
                {
                    Assert.Null(vm.SelectedSyncBacklogItem);
                    Assert.DoesNotContain(vm.SyncBacklog, i => i.Id == "op-null-check-2");
                });
            });
    }

    private static async Task<QueuedOperationSummaryPage> AwaitFirstSlowPageAsync(
        ILocalMailStore inner,
        long offset,
        int limit,
        CancellationToken token,
        TaskCompletionSource<bool> firstEntered,
        TaskCompletionSource<bool> release)
    {
        var result = await inner.ListQueuedOperationSummaryPageAsync(offset, limit, token);
        firstEntered.TrySetResult(true);
        await release.Task.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
        return result;
    }

    public interface ICompositeTestMailStore :
        ILocalMailStore,
        INotificationBadgeStore,
        IAttachmentMemoryService,
        IAttachmentMemoryWindowService,
        IClaimedProviderCompletionStore,
        IMailSourceLifetimeVerificationService,
        IFolderMetadataWriteStore,
        IAgentAuditStore,
        IProviderMessageIdentityStore,
        IHistoricalMailOwnershipObserver,
        ILocalJournalStore,
        IPeerChatHistoryStore
    {
    }

    public class StoreInterceptProxy : DispatchProxy
    {
        private ILocalMailStore inner = null!;
        private Func<ILocalMailStore, long, int, CancellationToken, Task<QueuedOperationSummaryPage>>? handler;

        public static ILocalMailStore Wrap(
            ILocalMailStore inner,
            Func<ILocalMailStore, long, int, CancellationToken, Task<QueuedOperationSummaryPage>> handler)
        {
            var wrapped = Create<ICompositeTestMailStore, StoreInterceptProxy>();
            var proxy = (StoreInterceptProxy)(object)wrapped;
            proxy.inner = inner;
            proxy.handler = handler;
            return wrapped;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            ArgumentNullException.ThrowIfNull(targetMethod);
            if (targetMethod.Name == nameof(ILocalMailStore.ListQueuedOperationSummaryPageAsync) &&
                handler is not null &&
                args is [long offset, int limit, CancellationToken token])
            {
                return handler(inner, offset, limit, token);
            }

            try
            {
                return targetMethod.Invoke(inner, args);
            }
            catch (TargetInvocationException ex) when (ex.InnerException is not null)
            {
                throw ex.InnerException;
            }
        }
    }

    private sealed class BacklogFixture : IAsyncDisposable
    {
        private readonly string rootDirectory;
        private readonly ServiceProvider services;
        private readonly StatusPresentationHeadlessActor actor;

        private BacklogFixture(
            string rootDirectory,
            ServiceProvider services,
            StatusPresentationHeadlessActor actor,
            MainWindowViewModel viewModel)
        {
            this.rootDirectory = rootDirectory;
            this.services = services;
            this.actor = actor;
            ViewModel = viewModel;
        }

        public ServiceProvider Services => services;
        public MainWindowViewModel ViewModel { get; }

        public Task OnActorAsync(Action action) => ExecuteOnActorAsync(actor, () => { action(); return true; });

        public Task<T> OnActorAsync<T>(Func<T> action) => ExecuteOnActorAsync(actor, action);

        public async Task ExecuteCommandOnActorAsync(Func<Task> commandFactory)
        {
            var execution = await ExecuteOnActorAsync(actor, commandFactory);
            await execution;
        }

        public async Task<QueueCreationIdentity> SeedQueuedArchiveAsync(string operationId, QueueCreationIdentity? existing = null, string messageId = "fixture-001")
        {
            var store = services.GetRequiredService<ILocalMailStore>();
            var configuration = services.GetRequiredService<AccountConfigurationStore>();
            var selection = await configuration.CaptureCurrentSelectionAsync("fixture-work", CancellationToken.None);
            await using var admission = await configuration.AcquireSameSelectedAdmissionAsync(selection, CancellationToken.None);
            var identity = existing ?? admission.Identity;

            var message = Assert.IsType<MailMessage>(await store.ReadMessageAsync(messageId, CancellationToken.None));
            var folders = await store.ListFoldersAsync(identity.AccountId, CancellationToken.None);
            var source = Assert.Single(folders, folder => folder.Id == message.Summary.FolderId);
            var archive = Assert.Single(folders, folder => folder.Kind == WellKnownFolder.Archive);
            var payload = new ArchiveMailOperation(
                new RemoteMessageLocation(source.ProviderPath!, message.Summary.ProviderMessageId!),
                archive.ProviderPath!);
            var operation = new QueuedMailOperation(
                Id: operationId,
                Kind: MessageOperationKind.Archive,
                AccountId: identity.AccountId,
                MessageId: message.Summary.Id,
                CreatedAt: DateTimeOffset.UtcNow,
                SerializedPayload: ProviderNeutralMailOperationPayloads.Serialize(MessageOperationKind.Archive, payload),
                AttemptCount: 0)
            {
                CreationIdentity = identity
            };
            await store.EnqueueOperationAsync(operation, admission, CancellationToken.None);
            return identity;
        }

        public static async Task RunAsync(
            Func<ILocalMailStore, long, int, CancellationToken, Task<QueuedOperationSummaryPage>>? onQueuedPageRead,
            Func<BacklogFixture, Task> body)
        {
            await using var fixture = await CreateAsync(onQueuedPageRead);
            await body(fixture);
        }

        private static async Task<BacklogFixture> CreateAsync(
            Func<ILocalMailStore, long, int, CancellationToken, Task<QueuedOperationSummaryPage>>? onQueuedPageRead)
        {
            var actor = new StatusPresentationHeadlessActor();
            var rootDirectory = Path.Combine(Path.GetTempPath(), $"tapal-sync-backlog-end-{Guid.NewGuid():N}");
            Directory.CreateDirectory(rootDirectory);
            var platform = new LocalDevelopmentPlatformServices(rootDirectory, false, false);
            var services = AppCompositionRoot.Build(
                rootDirectory,
                prefersReducedMotion: false,
                prefersDarkTheme: false,
                platformServices: platform,
                liveUiPresentationActor: false,
                headlessPresentationActor: actor.Binding,
                mcpPresentationHost: actor);

            var innerStore = services.GetRequiredService<ILocalMailStore>();
            await SeedAccountAsync(services.GetRequiredService<AccountConfigurationStore>(), innerStore);
            var exposedStore = onQueuedPageRead is null
                ? innerStore
                : StoreInterceptProxy.Wrap(innerStore, onQueuedPageRead);

            var viewModel = await ExecuteOnActorAsync(actor, () => CreateViewModel(services, exposedStore, actor));
            var initTask = await ExecuteOnActorAsync(actor, () => viewModel.InitializeAsync());
            await initTask;
            if (await ExecuteOnActorAsync(actor, () => viewModel.IsFirstRunOnboardingActive))
            {
                var skipTask = await ExecuteOnActorAsync(actor, () => viewModel.SkipOnboardingCommand.ExecuteAsync(null));
                await skipTask;
            }
            await ExecuteOnActorAsync(actor, () =>
            {
                viewModel.OpenSettingsCompanionCommand.Execute(null);
                viewModel.ShowSettingsSectionCommand.Execute("diagnostics");
                return true;
            });

            return new BacklogFixture(rootDirectory, services, actor, viewModel);
        }

        private static async Task SeedAccountAsync(AccountConfigurationStore configuration, ILocalMailStore store)
        {
            const string accountId = "fixture-work";
            await using var owner = await configuration.AcquireAccountSyncLeaseAsync(accountId, CancellationToken.None);
            var draft = new StoredImapSmtpAccount(
                AccountId: accountId,
                DisplayName: "Work",
                EmailAddress: "work@example.com",
                ProviderProfileId: "custom-imap-smtp",
                ImapHost: "imap.example.com",
                ImapPort: 993,
                ImapSecurity: MailTransportSecurity.SslTls,
                SmtpHost: "smtp.example.com",
                SmtpPort: 587,
                SmtpSecurity: MailTransportSecurity.StartTls,
                AuthenticationKind: MailAuthenticationKind.AppPassword,
                CredentialUserName: "work@example.com",
                SecretName: "secret-fixture-work",
                MaxMessagesPerFolder: 250,
                DownloadBodies: true)
            {
                SpecialFolderBaseline = MailSpecialFolderViewPolicy.NewInstall
            };
            using var provisioning = await configuration.BeginImapProvisioningAsync(draft, owner, CancellationToken.None);
            var issued = provisioning.Account;
            await configuration.SaveAsync(issued, CancellationToken.None, owner);

            await store.UpsertAccountAsync(
                new MailAccount(issued.AccountId, issued.DisplayName, issued.EmailAddress, MailProviderKind.ImapSmtp, true)
                {
                    AccountIncarnationId = issued.AccountIncarnationId
                },
                CancellationToken.None);
            await store.UpsertFoldersAsync(
                [
                    new MailFolder("fixture-inbox", issued.AccountId, "Inbox", WellKnownFolder.Inbox, "INBOX", 1, 1),
                    new MailFolder("fixture-archive", issued.AccountId, "Archive", WellKnownFolder.Archive, "Archive", 0, 0)
                ],
                CancellationToken.None);
            for (var index = 1; index <= 30; index++)
            {
                var id = $"fixture-{index:D3}";
                var msg = new MailMessage(
                    Summary: new MailMessageSummary(
                        Id: id,
                        AccountId: issued.AccountId,
                        FolderId: "fixture-inbox",
                        From: "maya@example.com",
                        To: ["work@example.com"],
                        Cc: [],
                        Subject: $"Backlog source mail {index}",
                        BodyPreview: "Queue test source message",
                        Date: DateTimeOffset.UtcNow.AddHours(-1).AddMinutes(-index),
                        IsRead: false,
                        IsFlagged: false,
                        HasAttachments: false,
                        ThreadId: $"thread-{id}",
                        ProviderMessageId: (100 + index).ToString()),
                    PlainTextBody: "Queue test source message",
                    HtmlBody: "<p>Queue test source message</p>",
                    Parts: [new MimePart("text/plain", null, 25, $"parts/{id}.txt")],
                    Attachments: [],
                    IsBodyTruncated: false);
                await store.UpsertMessageAsync(msg, $"raw/{id}.eml", CancellationToken.None);
                await store.SaveRawMimeAsync(
                    id,
                    new MemoryStream(Encoding.UTF8.GetBytes($"From: maya@example.com\r\nTo: work@example.com\r\nSubject: Backlog source mail {index}\r\n\r\nQueue test source message")),
                    CancellationToken.None);
            }
        }

        private static MainWindowViewModel CreateViewModel(
            ServiceProvider services,
            ILocalMailStore store,
            StatusPresentationHeadlessActor actor) =>
            new(
                services.GetRequiredService<IShellNavigationService>(),
                services.GetRequiredService<IPlatformServices>(),
                store,
                services.GetRequiredService<LocalStoreRecoveryService>(),
                services.GetRequiredService<IMailQueryService>(),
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
                services.GetRequiredService<AccountConfigurationStore>(),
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
                services.GetRequiredService<IBackgroundSyncCoordinator>(),
                services.GetRequiredService<StartupDataCleaner>(),
                services.GetRequiredService<OnboardingStateStore>(),
                services.GetRequiredService<IAgentAuditStore>(),
                services.GetRequiredService<LocalModelRuntimeService>(),
                remoteMessageContentService: services.GetRequiredService<IRemoteMessageContentService>(),
                statusPresentationActor: actor.Binding,
                mcpPresentationHost: actor);

        private static async Task<T> ExecuteOnActorAsync<T>(StatusPresentationHeadlessActor host, Func<T> action)
        {
            var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            var submission = host.TrySubmitNormal(() =>
            {
                try { tcs.SetResult(action()); }
                catch (Exception ex) { tcs.SetException(ex); }
            });
            if (submission.Admission != StatusActorAdmission.Accepted || submission.Receipt is null)
            {
                throw new InvalidOperationException($"Headless presentation actor refused turn: {submission.Admission}.");
            }
            var outcome = await submission.Receipt.Settlement;
            Assert.Equal(StatusActorTurnOutcome.Completed, outcome);
            return await tcs.Task;
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                var disposeTask = await ExecuteOnActorAsync(actor, () => ViewModel.DisposeAsync().AsTask());
                await disposeTask;
            }
            finally
            {
                await services.DisposeAsync();
                await actor.CloseAdmission();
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
