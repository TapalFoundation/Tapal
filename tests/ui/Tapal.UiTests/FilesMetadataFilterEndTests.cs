// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.ComponentModel;
using System.Globalization;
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

public sealed class FilesMetadataFilterEndTests
{
    [Fact]
    public async Task Files_invalid_raw_filters_hold_without_store_io()
    {
        var searchCalls = 0;
        await FilesFilterFixture.RunAsync(
            onSearchWindow: (window, query, page, expectedWindow, ct) =>
            {
                Interlocked.Increment(ref searchCalls);
                return window.SearchAttachmentWindowAsync(query, page, expectedWindow, ct);
            },
            async fixture =>
            {
                var viewModel = fixture.ViewModel;
                await fixture.OpenFilesReadyAsync();
                Volatile.Write(ref searchCalls, 0);

                // Negative minimum KiB holds without calling SearchAttachmentWindowAsync.
                await fixture.OnActorAsync(() =>
                {
                    viewModel.AttachmentMemoryMinimumKiBText = "-1";
                    viewModel.AttachmentMemoryMaximumKiBText = string.Empty;
                });
                await fixture.ExecuteCommandOnActorAsync(() => viewModel.SearchAttachmentMemoryCommand.ExecuteAsync(null));
                await fixture.OnActorAsync(() =>
                {
                    Assert.Equal(0, Volatile.Read(ref searchCalls));
                    Assert.True(viewModel.IsFilesErrorState);
                });

                // Negative maximum KiB holds without store IO.
                await fixture.OnActorAsync(() =>
                {
                    viewModel.AttachmentMemoryMinimumKiBText = string.Empty;
                    viewModel.AttachmentMemoryMaximumKiBText = "-5";
                });
                await fixture.ExecuteCommandOnActorAsync(() => viewModel.SearchAttachmentMemoryCommand.ExecuteAsync(null));
                await fixture.OnActorAsync(() =>
                {
                    Assert.Equal(0, Volatile.Read(ref searchCalls));
                    Assert.True(viewModel.IsFilesErrorState);
                });

                // Overflow KiB (long.MaxValue / 1024 + 1 and >19 digits) holds without store IO.
                await fixture.OnActorAsync(() =>
                {
                    viewModel.AttachmentMemoryMinimumKiBText = (long.MaxValue / 1024 + 1).ToString(CultureInfo.InvariantCulture);
                    viewModel.AttachmentMemoryMaximumKiBText = string.Empty;
                });
                await fixture.ExecuteCommandOnActorAsync(() => viewModel.SearchAttachmentMemoryCommand.ExecuteAsync(null));
                await fixture.OnActorAsync(() =>
                {
                    Assert.Equal(0, Volatile.Read(ref searchCalls));
                    Assert.True(viewModel.IsFilesErrorState);
                });

                await fixture.OnActorAsync(() =>
                {
                    viewModel.AttachmentMemoryMinimumKiBText = "12345678901234567890";
                });
                await fixture.ExecuteCommandOnActorAsync(() => viewModel.SearchAttachmentMemoryCommand.ExecuteAsync(null));
                await fixture.OnActorAsync(() =>
                {
                    Assert.Equal(0, Volatile.Read(ref searchCalls));
                    Assert.True(viewModel.IsFilesErrorState);
                });

                // MinimumKiB > MaximumKiB holds without store IO.
                await fixture.OnActorAsync(() =>
                {
                    viewModel.AttachmentMemoryMinimumKiBText = "50";
                    viewModel.AttachmentMemoryMaximumKiBText = "10";
                });
                await fixture.ExecuteCommandOnActorAsync(() => viewModel.SearchAttachmentMemoryCommand.ExecuteAsync(null));
                await fixture.OnActorAsync(() =>
                {
                    Assert.Equal(0, Volatile.Read(ref searchCalls));
                    Assert.True(viewModel.IsFilesErrorState);
                });

                // Malformed ISO dates hold without store IO.
                foreach (var badDate in new[] { "2026-02-29", "2026/03/01", "not-an-iso-date", "2026-13-01" })
                {
                    await fixture.OnActorAsync(() =>
                    {
                        viewModel.AttachmentMemoryMinimumKiBText = string.Empty;
                        viewModel.AttachmentMemoryMaximumKiBText = string.Empty;
                        viewModel.AttachmentMemoryFromDateText = badDate;
                        viewModel.AttachmentMemoryThroughDateText = string.Empty;
                    });
                    await fixture.ExecuteCommandOnActorAsync(() => viewModel.SearchAttachmentMemoryCommand.ExecuteAsync(null));
                    await fixture.OnActorAsync(() =>
                    {
                        Assert.Equal(0, Volatile.Read(ref searchCalls));
                        Assert.True(viewModel.IsFilesErrorState);
                    });
                }

                // ThroughDate = "9999-12-31" (DateOnly.MaxValue exclusive next day) holds without store IO.
                await fixture.OnActorAsync(() =>
                {
                    viewModel.AttachmentMemoryFromDateText = string.Empty;
                    viewModel.AttachmentMemoryThroughDateText = "9999-12-31";
                });
                await fixture.ExecuteCommandOnActorAsync(() => viewModel.SearchAttachmentMemoryCommand.ExecuteAsync(null));
                await fixture.OnActorAsync(() =>
                {
                    Assert.Equal(0, Volatile.Read(ref searchCalls));
                    Assert.True(viewModel.IsFilesErrorState);
                });

                // FromDate > ThroughDate holds without store IO.
                await fixture.OnActorAsync(() =>
                {
                    viewModel.AttachmentMemoryFromDateText = "2026-06-15";
                    viewModel.AttachmentMemoryThroughDateText = "2026-06-10";
                });
                await fixture.ExecuteCommandOnActorAsync(() => viewModel.SearchAttachmentMemoryCommand.ExecuteAsync(null));
                await fixture.OnActorAsync(() =>
                {
                    Assert.Equal(0, Volatile.Read(ref searchCalls));
                    Assert.True(viewModel.IsFilesErrorState);
                });

                // Valid DST transition dates run cleanly once, and a local zone refresh (TimeZoneInfo.ClearCachedData)
                // invalidates captured DateContext on LoadMoreAttachmentMemoryCommand without store IO.
                await fixture.OnActorAsync(() =>
                {
                    viewModel.AttachmentMemoryFromDateText = "2026-03-08";
                    viewModel.AttachmentMemoryThroughDateText = "2026-11-01";
                });
                await fixture.ExecuteCommandOnActorAsync(() => viewModel.SearchAttachmentMemoryCommand.ExecuteAsync(null));
                Assert.Equal(1, Volatile.Read(ref searchCalls));

                Volatile.Write(ref searchCalls, 0);
                TimeZoneInfo.ClearCachedData();
                await fixture.ExecuteCommandOnActorAsync(() => viewModel.LoadMoreAttachmentMemoryCommand.ExecuteAsync(null));
                await fixture.OnActorAsync(() =>
                {
                    Assert.Equal(0, Volatile.Read(ref searchCalls));
                });
            });
    }

    [Fact]
    public async Task Files_filter_edits_stale_chip_callbacks_and_close_join_revoke_old_results()
    {
        TaskCompletionSource<bool>? gateStarted = null;
        TaskCompletionSource<AttachmentMemoryWindowPage?>? gateRelease = null;
        var searchCalls = 0;

        await using var fixture = await FilesFilterFixture.CreateAsync(
            onSearchWindow: async (window, query, page, expectedWindow, ct) =>
            {
                Interlocked.Increment(ref searchCalls);
                var realPage = await window.SearchAttachmentWindowAsync(query, page, expectedWindow, ct);
                if (gateStarted is { } started && gateRelease is { } release)
                {
                    started.TrySetResult(true);
                    var custom = await WaitReleaseOrCancelAsync(release, ct);
                    return custom ?? realPage;
                }
                return realPage;
            },
            seedMultipleAttachments: true);

        var viewModel = fixture.ViewModel;
        await fixture.OpenFilesReadyAsync();

        // 1. Stale chip key (prior generation prefix) does NOT clear newer sender text or invoke store IO.
        await fixture.OnActorAsync(() =>
        {
            viewModel.AttachmentMemorySenderText = "old-sender@example.com";
        });
        var staleChipKey = await fixture.OnActorAsync(() =>
            Assert.Single(viewModel.ActiveAttachmentMemoryFilterChips, chip => chip.Key.EndsWith(":sender", StringComparison.Ordinal)).Key);

        await fixture.OnActorAsync(() =>
        {
            viewModel.AttachmentMemorySenderText = "newer-sender@example.com";
        });
        var callsBeforeStaleChip = Volatile.Read(ref searchCalls);
        await fixture.ExecuteCommandOnActorAsync(() => viewModel.RemoveAttachmentMemoryFilterCommand.ExecuteAsync(staleChipKey));
        await fixture.OnActorAsync(() =>
        {
            Assert.Equal("newer-sender@example.com", viewModel.AttachmentMemorySenderText);
            Assert.Equal(callsBeforeStaleChip, Volatile.Read(ref searchCalls));
        });

        // Clear sender for subsequent slow-flight revocation tests.
        await fixture.OnActorAsync(() =>
        {
            viewModel.AttachmentMemorySenderText = string.Empty;
        });

        // 2. SelectedAccount switch during slow SearchAttachmentWindowAsync revokes old flight cleanly.
        gateStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        gateRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var slowAccountSearch = await fixture.OnActorAsync(() => viewModel.SearchAttachmentMemoryCommand.ExecuteAsync(null));
        await gateStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var secondAccount = await fixture.OnActorAsync(() =>
            Assert.Single(viewModel.Accounts, account => account.Id == "acct-files-two"));
        await fixture.OnActorAsync(() => viewModel.SelectedAccount = secondAccount);
        gateRelease.TrySetResult(null);
        await slowAccountSearch;
        gateStarted = null;
        gateRelease = null;

        await fixture.OnActorAsync(() =>
        {
            Assert.Equal("acct-files-two", viewModel.SelectedAccount?.Id);
            Assert.False(viewModel.HasVisibleAttachmentMemoryItems);
            Assert.True(viewModel.IsFilesErrorState);
        });

        // Re-settle Files cleanly on All Accounts.
        await fixture.OnActorAsync(() =>
        {
            viewModel.SelectedAccount = Assert.Single(viewModel.Accounts, account => account.IsUnified);
        });
        await fixture.ExecuteCommandOnActorAsync(() => viewModel.SearchAttachmentMemoryCommand.ExecuteAsync(null));
        await fixture.OnActorAsync(() => Assert.Equal(2, viewModel.AttachmentMemoryItems.Count));

        // 3. Companion/navigation switch during slow SearchAttachmentWindowAsync revokes old flight.
        gateStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        gateRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var slowNavSearch = await fixture.OnActorAsync(() => viewModel.SearchAttachmentMemoryCommand.ExecuteAsync(null));
        await gateStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await fixture.OnActorAsync(() => viewModel.OpenTasksCompanionCommand.Execute(null));
        gateRelease.TrySetResult(null);
        await slowNavSearch;
        gateStarted = null;
        gateRelease = null;

        await fixture.OnActorAsync(() =>
        {
            Assert.False(viewModel.IsFilesInspector);
            Assert.True(viewModel.IsTasksInspector);
            Assert.False(viewModel.HasVisibleAttachmentMemoryItems);
        });

        // Return to Files inspector and re-settle.
        await fixture.OnActorAsync(() => viewModel.OpenFilesCompanionCommand.Execute(null));
        var companionLoad = await fixture.OnActorAsync(() => viewModel.WaitForCompanionLoadAsync());
        await companionLoad;
        await fixture.ExecuteCommandOnActorAsync(() => viewModel.SearchAttachmentMemoryCommand.ExecuteAsync(null));
        await fixture.OnActorAsync(() => Assert.True(viewModel.IsFilesInspector));

        // 4. Reentrant PropertyChanging callback during slow search revokes old flight without overwriting newer state.
        gateStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        gateRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var slowCallbackSearch = await fixture.OnActorAsync(() => viewModel.SearchAttachmentMemoryCommand.ExecuteAsync(null));
        await gateStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var changingMutated = false;
        PropertyChangingEventHandler onChanging = (_, args) =>
        {
            if (args.PropertyName == nameof(viewModel.AttachmentMemorySearchText) && !changingMutated)
            {
                changingMutated = true;
                viewModel.AttachmentMemorySenderText = "callback-priority@example.com";
            }
        };
        await fixture.OnActorAsync(() =>
        {
            viewModel.PropertyChanging += onChanging;
            try
            {
                viewModel.AttachmentMemorySearchText = "outer-search";
            }
            finally
            {
                viewModel.PropertyChanging -= onChanging;
            }
        });
        gateRelease.TrySetResult(null);
        await slowCallbackSearch;
        gateStarted = null;
        gateRelease = null;

        await fixture.OnActorAsync(() =>
        {
            Assert.True(changingMutated);
            Assert.Equal("callback-priority@example.com", viewModel.AttachmentMemorySenderText);
            Assert.False(viewModel.HasVisibleAttachmentMemoryItems);
            Assert.True(viewModel.IsFilesErrorState);
        });

        // 5. DisposeAsync during active pending SearchAttachmentWindowAsync joins CompleteFilesPageCloseAsync cleanly.
        await fixture.OnActorAsync(() =>
        {
            viewModel.AttachmentMemorySearchText = string.Empty;
            viewModel.AttachmentMemorySenderText = string.Empty;
        });
        gateStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        gateRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var pendingCloseSearch = await fixture.OnActorAsync(() => viewModel.SearchAttachmentMemoryCommand.ExecuteAsync(null));
        await gateStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await fixture.DisposeAsync();
        try
        {
            await pendingCloseSearch;
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static async Task<AttachmentMemoryWindowPage?> WaitReleaseOrCancelAsync(
        TaskCompletionSource<AttachmentMemoryWindowPage?> release,
        CancellationToken cancellationToken)
    {
        using var reg = cancellationToken.Register(() => release.TrySetCanceled(cancellationToken));
        return await release.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
    }

    public interface IFilesCompositeStore :
        ILocalMailStore,
        IMailQueryService,
        IMailQueryWindowService,
        IAccountSpecialFolderPolicyStore,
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
        IPeerChatHistoryStore,
        IImapHistoricalHeaderStore,
        IAttachmentSourceVerificationService,
        IMailSubscriptionCatalogueStore,
        IOriginalMailingListFrozenCohortStore,
        IOriginalMailSubscriptionCurrentActionsStore,
        IMailFutureRoutingLedgerStore,
        ITrackedSendHistoryRemovalStore,
        IRestoredAccountReservationStore,
        IAccountRemovalSqlIntentStore,
        IAccountRemovalSqlEvidenceStore,
        IProviderContentFetchStore,
        IProviderContentPublicationRecoveryStore,
        IProviderContentAbandonmentStore,
        IProviderCommittedOriginalVerificationStore,
        ILocalJournalInitialMailSourceStore,
        IAccountRemovalGenerationStore,
        IProviderAccountWriterStore
    {
    }

    public class FilesStoreProxy : DispatchProxy
    {
        private ILocalMailStore inner = null!;
        private IAttachmentMemoryWindowService? innerWindow;
        private Func<IAttachmentMemoryWindowService, AttachmentMemoryQuery, PageRequest, AttachmentMemoryWindowReceipt?, CancellationToken, Task<AttachmentMemoryWindowPage>>? onSearchWindow;

        public static IFilesCompositeStore Wrap(
            ILocalMailStore inner,
            Func<IAttachmentMemoryWindowService, AttachmentMemoryQuery, PageRequest, AttachmentMemoryWindowReceipt?, CancellationToken, Task<AttachmentMemoryWindowPage>>? onSearchWindow)
        {
            var wrapped = Create<IFilesCompositeStore, FilesStoreProxy>();
            var proxy = (FilesStoreProxy)(object)wrapped;
            proxy.inner = inner;
            proxy.innerWindow = inner as IAttachmentMemoryWindowService;
            proxy.onSearchWindow = onSearchWindow;
            return wrapped;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            ArgumentNullException.ThrowIfNull(targetMethod);
            if (targetMethod.Name == nameof(IAttachmentMemoryWindowService.SearchAttachmentWindowAsync) &&
                onSearchWindow is not null &&
                innerWindow is not null &&
                args is [AttachmentMemoryQuery query, PageRequest page, var expectedWindowObj, CancellationToken token])
            {
                return onSearchWindow(innerWindow, query, page, expectedWindowObj as AttachmentMemoryWindowReceipt, token);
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

    private sealed class FilesFilterFixture : IAsyncDisposable
    {
        private readonly string rootDirectory;
        private readonly ServiceProvider services;
        private readonly StatusPresentationHeadlessActor actor;
        private int disposed;

        private FilesFilterFixture(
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

        public MainWindowViewModel ViewModel { get; }

        public Task<T> OnActorAsync<T>(Func<T> action) => ExecuteOnActorAsync(actor, action);
        public Task OnActorAsync(Action action) => ExecuteOnActorAsync(actor, () => { action(); return true; });

        public async Task ExecuteCommandOnActorAsync(Func<Task> commandFactory)
        {
            var execution = await ExecuteOnActorAsync(actor, commandFactory);
            await execution;
        }

        public async Task OpenFilesReadyAsync()
        {
            await OnActorAsync(() => ViewModel.OpenFilesCompanionCommand.Execute(null));
            var companion = await OnActorAsync(() => ViewModel.WaitForCompanionLoadAsync());
            await companion;
            await ExecuteCommandOnActorAsync(() => ViewModel.SearchAttachmentMemoryCommand.ExecuteAsync(null));
            await OnActorAsync(() => Assert.True(ViewModel.IsFilesInspector));
        }

        public static async Task RunAsync(
            Func<IAttachmentMemoryWindowService, AttachmentMemoryQuery, PageRequest, AttachmentMemoryWindowReceipt?, CancellationToken, Task<AttachmentMemoryWindowPage>>? onSearchWindow,
            Func<FilesFilterFixture, Task> body,
            bool seedMultipleAttachments = false)
        {
            await using var fixture = await CreateAsync(onSearchWindow, seedMultipleAttachments);
            await body(fixture);
        }

        public static async Task<FilesFilterFixture> CreateAsync(
            Func<IAttachmentMemoryWindowService, AttachmentMemoryQuery, PageRequest, AttachmentMemoryWindowReceipt?, CancellationToken, Task<AttachmentMemoryWindowPage>>? onSearchWindow,
            bool seedMultipleAttachments = false)
        {
            var actor = new StatusPresentationHeadlessActor();
            var rootDirectory = Path.Combine(Path.GetTempPath(), $"tapal-files-filter-end-{Guid.NewGuid():N}");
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

            await services.GetRequiredService<OnboardingStateStore>().SaveAsync(
                new PersistedOnboardingState(
                    OnboardingStateStore.CurrentSchemaVersion,
                    "completed",
                    [],
                    [],
                    DateTimeOffset.UtcNow,
                    PersistedPrivacyChoices.Defaults),
                CancellationToken.None);

            var innerStore = services.GetRequiredService<ILocalMailStore>();
            var configuration = services.GetRequiredService<AccountConfigurationStore>();
            await SeedAccountWithAttachmentAsync(configuration, innerStore, "acct-files-one", "Files One", "one@example.com", "msg-files-1", "report.pdf", "application/pdf", "alpha@example.com");
            if (seedMultipleAttachments)
            {
                await SeedAccountWithAttachmentAsync(configuration, innerStore, "acct-files-two", "Files Two", "two@example.com", "msg-files-2", "photo.png", "image/png", "beta@example.com");
            }

            var wrapped = FilesStoreProxy.Wrap(innerStore, onSearchWindow);
            var viewModel = await ExecuteOnActorAsync(actor, () => CreateViewModel(services, wrapped, actor));
            var initTask = await ExecuteOnActorAsync(actor, () => viewModel.InitializeAsync());
            await initTask;
            if (await ExecuteOnActorAsync(actor, () => viewModel.IsFirstRunOnboardingActive))
            {
                var skipTask = await ExecuteOnActorAsync(actor, () => viewModel.SkipOnboardingCommand.ExecuteAsync(null));
                await skipTask;
            }

            return new FilesFilterFixture(rootDirectory, services, actor, viewModel);
        }

        private static async Task SeedAccountWithAttachmentAsync(
            AccountConfigurationStore configuration,
            ILocalMailStore store,
            string accountId,
            string displayName,
            string email,
            string messageId,
            string fileName,
            string contentType,
            string from)
        {
            await using var owner = await configuration.AcquireAccountSyncLeaseAsync(accountId, CancellationToken.None);
            var draft = new StoredImapSmtpAccount(
                AccountId: accountId,
                DisplayName: displayName,
                EmailAddress: email,
                ProviderProfileId: "custom-imap-smtp",
                ImapHost: "imap.example.com",
                ImapPort: 993,
                ImapSecurity: MailTransportSecurity.SslTls,
                SmtpHost: "smtp.example.com",
                SmtpPort: 587,
                SmtpSecurity: MailTransportSecurity.StartTls,
                AuthenticationKind: MailAuthenticationKind.AppPassword,
                CredentialUserName: email,
                SecretName: $"secret-{accountId}",
                MaxMessagesPerFolder: 250,
                DownloadBodies: true)
            {
                SpecialFolderBaseline = MailSpecialFolderViewPolicy.NewInstall
            };
            using var provisioning = await configuration.BeginImapProvisioningAsync(draft, owner, CancellationToken.None);
            var issued = provisioning.Account;
            await configuration.SaveAsync(issued, CancellationToken.None, owner);

            var inboxId = $"{accountId}-inbox";
            await store.UpsertAccountAsync(
                new MailAccount(issued.AccountId, issued.DisplayName, issued.EmailAddress, MailProviderKind.ImapSmtp, true)
                {
                    AccountIncarnationId = issued.AccountIncarnationId
                },
                CancellationToken.None);
            await store.UpsertFoldersAsync(
                [new MailFolder(inboxId, issued.AccountId, "Inbox", WellKnownFolder.Inbox, "INBOX", 1, 1)],
                CancellationToken.None);

            var payload = Encoding.UTF8.GetBytes($"Content of {fileName}");
            var message = new MailMessage(
                Summary: new MailMessageSummary(
                    Id: messageId,
                    AccountId: issued.AccountId,
                    FolderId: inboxId,
                    From: from,
                    To: [email],
                    Cc: [],
                    Subject: $"Attachment {fileName}",
                    BodyPreview: $"Preview {fileName}",
                    Date: DateTimeOffset.UtcNow.AddMinutes(-10),
                    IsRead: false,
                    IsFlagged: false,
                    HasAttachments: true,
                    ThreadId: $"thread-{messageId}",
                    ProviderMessageId: "1"),
                PlainTextBody: $"Preview {fileName}",
                HtmlBody: $"<p>Preview {fileName}</p>",
                Parts: [new MimePart("text/plain", null, 12, $"parts/{messageId}.txt")],
                Attachments: [],
                IsBodyTruncated: false);
            await store.UpsertMessageAsync(message, $"raw/{messageId}.eml", CancellationToken.None);
            await store.SaveAttachmentAsync(messageId, fileName, contentType, new MemoryStream(payload), CancellationToken.None);
        }

        private static MainWindowViewModel CreateViewModel(
            ServiceProvider services,
            IFilesCompositeStore store,
            StatusPresentationHeadlessActor actor) =>
            new(
                services.GetRequiredService<IShellNavigationService>(),
                services.GetRequiredService<IPlatformServices>(),
                store,
                services.GetRequiredService<LocalStoreRecoveryService>(),
                store,
                services.GetRequiredService<IMailCommandService>(),
                store,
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
                attachmentMemoryService: store,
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
            if (Interlocked.Exchange(ref disposed, 1) != 0)
            {
                return;
            }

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
