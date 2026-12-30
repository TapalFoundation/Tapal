// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Collections.Concurrent;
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
using Tapal.Providers.Gmail;
using Tapal.Providers.Graph;
using Tapal.Providers.ImapSmtp.Configuration;
using Tapal.Providers.ImapSmtp.Protocol;
using Tapal.Providers.ImapSmtp.Sync;
using Xunit;

namespace Tapal.UiTests;

public sealed class ImapHistoricalHeadersEndTests
{
    [Fact]
    public async Task Imap_historical_headers_start_continue_review_and_exact_last_page_preserve_incarnation_binding()
    {
        var gateway = new FakeImapHistoricalGateway(highWaterExclusive: 301);
        await ImapHistoryFixture.RunAsync(gateway, async fixture =>
        {
            var viewModel = fixture.ViewModel;
            var historyStore = Assert.IsAssignableFrom<IImapHistoricalHeaderStore>(
                fixture.Services.GetRequiredService<ILocalMailStore>());

            await fixture.ExecuteCommandOnActorAsync(() =>
            {
                Assert.True(viewModel.IsImapHistoryAvailable);
                Assert.True(viewModel.StartImapHistoryCommand.CanExecute(null));
                Assert.False(viewModel.ContinueImapHistoryCommand.CanExecute(null));

                return viewModel.StartImapHistoryCommand.ExecuteAsync(null);
            });

            Assert.Equal(1, gateway.PageFetches);
            var sessionsAfterFirst = await historyStore.ListHistoricalHeaderSessionsAsync(
                fixture.AccountId,
                fixture.AccountIncarnationId,
                fixture.InboxId,
                "INBOX",
                new ImapHistoryTransactionObservation(),
                CancellationToken.None);
            var session1 = Assert.Single(sessionsAfterFirst);
            Assert.Equal(256u, session1.ScannedThroughUid);
            Assert.Equal(ImapHistoryPhase.Ready, session1.Phase);

            await fixture.ExecuteCommandOnActorAsync(() =>
            {
                Assert.True(viewModel.ContinueImapHistoryCommand.CanExecute(null));
                Assert.True(viewModel.ViewSavedMailCommand.CanExecute(null));
                Assert.True(viewModel.ViewLastSavedPageCommand.CanExecute(null));

                return viewModel.ViewSavedMailCommand.ExecuteAsync(null);
            });
            await fixture.OnActorAsync(() =>
            {
                Assert.True(viewModel.IsSavedHeadersOnlyMailView);
                Assert.Equal(2, viewModel.VisibleMessages.Count);
            });
            await fixture.ExecuteCommandOnActorAsync(() => viewModel.ViewLastSavedPageCommand.ExecuteAsync(null));
            await fixture.OnActorAsync(() =>
            {
                Assert.True(viewModel.IsExactHistoryPageView);
                Assert.Equal(2, viewModel.VisibleMessages.Count);
            });
            await fixture.ExecuteCommandOnActorAsync(() => viewModel.ContinueImapHistoryCommand.ExecuteAsync(null));

            Assert.Equal(2, gateway.PageFetches);
            var sessionsAfterSecond = await historyStore.ListHistoricalHeaderSessionsAsync(
                fixture.AccountId,
                fixture.AccountIncarnationId,
                fixture.InboxId,
                "INBOX",
                new ImapHistoryTransactionObservation(),
                CancellationToken.None);
            var session2 = Assert.Single(sessionsAfterSecond);
            Assert.Equal(300u, session2.ScannedThroughUid);
            Assert.Equal(ImapHistoryPhase.ExhaustedAsObserved, session2.Phase);

            await fixture.ExecuteCommandOnActorAsync(() =>
            {
                Assert.False(viewModel.ContinueImapHistoryCommand.CanExecute(null));
                return viewModel.ViewLastSavedPageCommand.ExecuteAsync(null);
            });
            await fixture.OnActorAsync(() =>
            {
                Assert.True(viewModel.IsExactHistoryPageView);
                Assert.Contains(viewModel.VisibleMessages, row => row.Subject == "History page 2 first");
                Assert.Contains(viewModel.VisibleMessages, row => row.Subject == "History page 2 second");

                var archiveFolder = Assert.Single(viewModel.Folders, f => f.Kind == WellKnownFolder.Archive);
                viewModel.SelectedFolder = archiveFolder;
                Assert.False(viewModel.ContinueImapHistoryCommand.CanExecute(null));
                Assert.False(viewModel.ViewLastSavedPageCommand.CanExecute(null));
            });
        });
    }

    [Fact]
    public async Task Imap_historical_headers_stop_and_resume_preserve_session_without_losing_cursor()
    {
        var fetchEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFetch = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var gateway = new FakeImapHistoricalGateway(
            highWaterExclusive: 301,
            onFetchPage: (callIndex, token) =>
            {
                if (callIndex == 2)
                {
                    fetchEntered.TrySetResult(true);
                    return WaitForReleaseOrCancelAsync(releaseFetch, token);
                }

                return Task.CompletedTask;
            });

        await ImapHistoryFixture.RunAsync(gateway, async fixture =>
        {
            var viewModel = fixture.ViewModel;
            var historyStore = Assert.IsAssignableFrom<IImapHistoricalHeaderStore>(
                fixture.Services.GetRequiredService<ILocalMailStore>());

            await fixture.ExecuteCommandOnActorAsync(() => viewModel.StartImapHistoryCommand.ExecuteAsync(null));

            var continueTask = await fixture.OnActorAsync(() => viewModel.ContinueImapHistoryCommand.ExecuteAsync(null));

            await fetchEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            await fixture.ExecuteCommandOnActorAsync(() =>
            {
                Assert.True(viewModel.StopImapHistoryCommand.CanExecute(null));
                return viewModel.StopImapHistoryCommand.ExecuteAsync(null);
            });

            try
            {
                await continueTask;
            }
            catch (OperationCanceledException)
            {
            }

            var pausedSessions = await historyStore.ListHistoricalHeaderSessionsAsync(
                fixture.AccountId,
                fixture.AccountIncarnationId,
                fixture.InboxId,
                "INBOX",
                new ImapHistoryTransactionObservation(),
                CancellationToken.None);
            var paused = Assert.Single(pausedSessions);
            Assert.Equal(256u, paused.ScannedThroughUid);

            releaseFetch.TrySetResult(true);
            await fixture.ExecuteCommandOnActorAsync(() => viewModel.ReviewImapHistoryCommand.ExecuteAsync(null));
            await fixture.ExecuteCommandOnActorAsync(() =>
            {
                Assert.True(viewModel.ContinueImapHistoryCommand.CanExecute(null));
                return viewModel.ContinueImapHistoryCommand.ExecuteAsync(null);
            });

            var completedSessions = await historyStore.ListHistoricalHeaderSessionsAsync(
                fixture.AccountId,
                fixture.AccountIncarnationId,
                fixture.InboxId,
                "INBOX",
                new ImapHistoryTransactionObservation(),
                CancellationToken.None);
            var completed = Assert.Single(completedSessions);
            Assert.Equal(300u, completed.ScannedThroughUid);
            Assert.Equal(ImapHistoryPhase.ExhaustedAsObserved, completed.Phase);
        });
    }

    private static async Task WaitForReleaseOrCancelAsync(TaskCompletionSource<bool> release, CancellationToken token)
    {
        using var reg = token.Register(() => release.TrySetCanceled(token));
        await release.Task;
    }

    private sealed class FakeImapHistoricalGateway(
        uint highWaterExclusive,
        Func<int, CancellationToken, Task>? onFetchPage = null)
        : IImapGateway, IImapUidPageGateway
    {
        private int fetchCount;
        public int PageFetches => Volatile.Read(ref fetchCount);

        public Task<IReadOnlyList<RemoteMailFolder>> ListFoldersAsync(
            ImapSmtpAccountSettings settings, string secret, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<RemoteMailFolder>>(
                [new RemoteMailFolder("INBOX", "Inbox", "INBOX", WellKnownFolder.Inbox, 4, 0, false)]);

        public async Task<ImapUidPage> FetchUidPageAsync(
            ImapSmtpAccountSettings settings,
            string secret,
            RemoteMailFolder folder,
            ImapUidPageCursor? cursor,
            int maximumUidSpan,
            CancellationToken cancellationToken)
        {
            var call = Interlocked.Increment(ref fetchCount);
            if (onFetchPage is not null)
            {
                await onFetchPage(call, cancellationToken);
            }
            cancellationToken.ThrowIfCancellationRequested();

            var requestedAfter = cursor?.ScannedThroughUid ?? 0u;
            var through = (uint)Math.Min((ulong)highWaterExclusive - 1, (ulong)requestedAfter + (uint)maximumUidSpan);
            const uint uidValidity = 777;
            var nextCursor = new ImapUidPageCursor(
                settings.AccountId,
                folder.ProviderPath,
                uidValidity,
                highWaterExclusive,
                through);

            IReadOnlyList<RemoteMessageSummary> summaries = requestedAfter == 0
                ? [
                    Summary("1", "History page 1 first", uidValidity),
                    Summary("2", "History page 1 second", uidValidity)
                ]
                : [
                    Summary("260", "History page 2 first", uidValidity),
                    Summary("280", "History page 2 second", uidValidity)
                ];

            return new ImapUidPage(nextCursor, requestedAfter, maximumUidSpan, summaries);
        }

        private static RemoteMessageSummary Summary(string uid, string subject, uint uidValidity) =>
            new(
                ProviderMessageId: uid,
                ThreadId: $"thread-{uid}",
                From: "archive@example.com",
                To: ["work@example.com"],
                Cc: [],
                Subject: subject,
                BodyPreview: string.Empty,
                Date: DateTimeOffset.UtcNow.AddDays(-10),
                IsRead: true,
                IsFlagged: false,
                HasAttachments: false,
                UidValidity: uidValidity);

        public Task<IReadOnlyList<RemoteMessageSummary>> FetchMessageSummariesAsync(
            ImapSmtpAccountSettings settings, string secret, RemoteMailFolder folder, int limit, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<RemoteMessageSummary>>([]);

        public Task<IReadOnlyList<RemoteMessageSummary>> SearchMessageSummariesAsync(
            ImapSmtpAccountSettings settings, string secret, RemoteMailFolder folder, int limit, RemoteMessageSearchQuery query, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<RemoteMessageSummary>>([]);

        public Task<RemoteMessage?> FetchMessageAsync(
            ImapSmtpAccountSettings settings, string secret, RemoteMailFolder folder, string providerMessageId, CancellationToken cancellationToken) =>
            Task.FromResult<RemoteMessage?>(null);

        public Task SaveDraftAsync(
            ImapSmtpAccountSettings settings, string secret, SendMailRequest draft, string draftsFolderProviderPath, CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public Task<RemoteMessageMoveResult> MoveMessageAsync(
            ImapSmtpAccountSettings settings, string secret, RemoteMessageLocation message, string destinationFolderProviderPath, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task DeleteMessageAsync(
            ImapSmtpAccountSettings settings, string secret, RemoteMessageLocation message, bool permanent, CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public Task SetMessageFlagsAsync(
            ImapSmtpAccountSettings settings, string secret, RemoteMessageLocation message, bool? isRead, bool? isFlagged, CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }

    private sealed class ImapHistoryFixture : IAsyncDisposable
    {
        private readonly string rootDirectory;
        private readonly ServiceProvider services;

        private ImapHistoryFixture(
            string rootDirectory,
            ServiceProvider services,
            MainWindowViewModel viewModel,
            string accountId,
            string accountIncarnationId,
            string inboxId)
        {
            this.rootDirectory = rootDirectory;
            this.services = services;
            ViewModel = viewModel;
            AccountId = accountId;
            AccountIncarnationId = accountIncarnationId;
            InboxId = inboxId;
        }

        public ServiceProvider Services => services;
        public MainWindowViewModel ViewModel { get; }
        public string AccountId { get; }
        public string AccountIncarnationId { get; }
        public string InboxId { get; }

        public Task OnActorAsync(Action action) => TestLiveUiDispatcher.InvokeAsync(() => { action(); return true; });

        public Task<T> OnActorAsync<T>(Func<T> action) => TestLiveUiDispatcher.InvokeAsync(action);

        public Task ExecuteCommandOnActorAsync(Func<Task> commandFactory) =>
            TestLiveUiDispatcher.InvokeAsync(commandFactory);

        public static async Task RunAsync(FakeImapHistoricalGateway gateway, Func<ImapHistoryFixture, Task> body)
        {
            await using var fixture = await CreateAsync(gateway);
            await body(fixture);
        }

        private static async Task<ImapHistoryFixture> CreateAsync(FakeImapHistoricalGateway gateway)
        {
            TestLiveUiDispatcher.EnsureInitialized();
            var rootDirectory = Path.Combine(Path.GetTempPath(), $"tapal-imap-history-end-{Guid.NewGuid():N}");
            Directory.CreateDirectory(rootDirectory);
            var platform = new LocalDevelopmentPlatformServices(rootDirectory, false, false);
            var services = await TestLiveUiDispatcher.InvokeAsync(() => AppCompositionRoot.Build(
                rootDirectory,
                prefersReducedMotion: false,
                prefersDarkTheme: false,
                platformServices: platform,
                liveUiPresentationActor: true));

            await services.GetRequiredService<OnboardingStateStore>().SaveAsync(
                new PersistedOnboardingState(
                    OnboardingStateStore.CurrentSchemaVersion,
                    "completed",
                    [],
                    [],
                    DateTimeOffset.UtcNow,
                    PersistedPrivacyChoices.Defaults),
                CancellationToken.None);

            var configuration = services.GetRequiredService<AccountConfigurationStore>();
            var store = services.GetRequiredService<ILocalMailStore>();
            var secretStore = platform.SecretStore;

            const string accountId = "imap-history-acct";
            var inboxId = StableId(accountId, "folder", "INBOX");
            var archiveId = StableId(accountId, "folder", "Archive");
            string incarnationId;

            await using (var owner = await configuration.AcquireAccountSyncLeaseAsync(accountId, CancellationToken.None))
            {
                var draft = new StoredImapSmtpAccount(
                    AccountId: accountId,
                    DisplayName: "Work IMAP",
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
                    SecretName: "secret-imap-history",
                    MaxMessagesPerFolder: 250,
                    DownloadBodies: true)
                {
                    SpecialFolderBaseline = MailSpecialFolderViewPolicy.NewInstall
                };
                using var provisioning = await configuration.BeginImapProvisioningAsync(draft, owner, CancellationToken.None);
                var issued = provisioning.Account;
                incarnationId = issued.AccountIncarnationId!;
                await secretStore.SaveAsync(issued.SecretName, "app-secret-history", CancellationToken.None);
                await configuration.SaveAsync(issued, CancellationToken.None, owner);
                await store.UpsertAccountAsync(
                    new MailAccount(issued.AccountId, issued.DisplayName, issued.EmailAddress, MailProviderKind.ImapSmtp, true)
                    {
                        AccountIncarnationId = incarnationId
                    },
                    CancellationToken.None);
                await store.UpsertFoldersAsync(
                    [
                        new MailFolder(inboxId, issued.AccountId, "Inbox", WellKnownFolder.Inbox, "INBOX", 0, 0),
                        new MailFolder(archiveId, issued.AccountId, "Archive", WellKnownFolder.Archive, "Archive", 0, 0)
                    ],
                    CancellationToken.None);
            }

            var imapSync = new ImapSmtpSyncService(
                gateway,
                services.GetRequiredService<ISmtpGateway>(),
                services.GetRequiredService<IPop3Gateway>(),
                store,
                secretStore,
                accountWriterAdmission: services.GetRequiredService<IImapAccountWriterAdmission>());
            var syncCoordinator = new BackgroundSyncCoordinator(
                configuration,
                imapSync,
                services.GetRequiredService<GmailSyncService>(),
                services.GetRequiredService<GraphMailSyncService>(),
                services.GetRequiredService<TapalApplicationExtent>(),
                () => services.GetRequiredService<MailRuleService>());

            var viewModel = await TestLiveUiDispatcher.InvokeAsync(() => CreateViewModel(services, syncCoordinator));
            await TestLiveUiDispatcher.InvokeAsync(() => viewModel.InitializeAsync());
            if (await TestLiveUiDispatcher.InvokeAsync(() => viewModel.IsFirstRunOnboardingActive))
            {
                await TestLiveUiDispatcher.InvokeAsync(() => viewModel.SkipOnboardingCommand.ExecuteAsync(null));
            }
            await TestLiveUiDispatcher.InvokeAsync(() =>
            {
                var acct = Assert.Single(viewModel.Accounts, a => a.Id == accountId);
                viewModel.SelectedAccount = acct;
                return true;
            });

            var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
            while (DateTimeOffset.UtcNow < deadline)
            {
                var folderReady = await TestLiveUiDispatcher.InvokeAsync(() =>
                {
                    var inbox = viewModel.Folders.FirstOrDefault(f => f.Id == inboxId);
                    if (inbox is not null && viewModel.SelectedFolder?.Id != inboxId)
                    {
                        viewModel.SelectedFolder = inbox;
                    }
                    return viewModel.SelectedFolder?.Id == inboxId;
                });
                if (folderReady) break;
                await Task.Delay(25);
            }

            await TestLiveUiDispatcher.InvokeAsync(() => viewModel.ReviewSelectedAccountTransportCommand.ExecuteAsync(null));

            await TestLiveUiDispatcher.InvokeAsync(() =>
            {
                Assert.Contains(viewModel.Folders, f => f.Id == inboxId);
                Assert.True(viewModel.IsImapHistoryAvailable,
                    $"IsImapHistoryAvailable false; Account={viewModel.SelectedAccount?.Id}/{viewModel.SelectedAccount?.AccountIncarnationId}, Folder={viewModel.SelectedFolder?.Id}, Toolbar={viewModel.IsMailToolbarVisible}, Status={viewModel.StatusText}");
                return true;
            });

            return new ImapHistoryFixture(rootDirectory, services, viewModel, accountId, incarnationId, inboxId);
        }

        private static MainWindowViewModel CreateViewModel(
            ServiceProvider services,
            IBackgroundSyncCoordinator syncCoordinator) =>
            new(
                services.GetRequiredService<IShellNavigationService>(),
                services.GetRequiredService<IPlatformServices>(),
                services.GetRequiredService<ILocalMailStore>(),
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
                syncCoordinator,
                services.GetRequiredService<StartupDataCleaner>(),
                services.GetRequiredService<OnboardingStateStore>(),
                services.GetRequiredService<IAgentAuditStore>(),
                services.GetRequiredService<LocalModelRuntimeService>(),
                remoteMessageContentService: services.GetRequiredService<IRemoteMessageContentService>(),
                statusPresentationActor: services.GetRequiredService<StatusPresentationActorBinding>());

        public async ValueTask DisposeAsync()
        {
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

        private static string StableId(params string[] parts)
        {
            var joined = string.Join('\u001f', parts);
            var bytes = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(joined));
            return Convert.ToHexString(bytes).ToLowerInvariant();
        }
    }
}
