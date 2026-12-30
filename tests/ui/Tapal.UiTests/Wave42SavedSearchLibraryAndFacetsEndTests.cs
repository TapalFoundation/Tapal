// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.ComponentModel;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Tapal.Ai;
using Tapal.App.Composition;
using Tapal.App.Services;
using Tapal.App.ViewModels;
using Tapal.Application.Features.Mail.SavedSearches;
using Tapal.Application.Persistence;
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

public sealed class Wave42SavedSearchLibraryAndFacetsEndTests
{
    [Fact]
    public async Task Saved_search_apply_end_covers_null_selection_eighteen_fields_mid_callback_invalidation_and_malformed_dates()
    {
        await using var fixture = await Wave42SavedSearchFixture.CreateAsync(seedData: true);
        var viewModel = fixture.ViewModel;

        await fixture.OnActorAsync(async () =>
        {
            // SAVED-APPLY-END-02 (initial null selection): must prompt without running query.
            viewModel.SelectedSavedSearch = null;
            await viewModel.ApplySelectedSavedSearchCommand.ExecuteAsync(null);
            Assert.Equal("Select a saved search first", viewModel.StatusText);

            var workAccount = Assert.Single(viewModel.Accounts, account => account.Id == "acct-work");
            viewModel.SelectedAccount = workAccount;
            await fixture.WaitUntilAsync(() => viewModel.Folders.Any(folder => folder.Id == "acct-work-inbox"));
            var inboxFolder = Assert.Single(viewModel.Folders, folder => folder.Id == "acct-work-inbox");
            var label = Assert.Single(viewModel.AdvancedSearchLabels, item => item.Id == "lbl-work");
            var todayText = DateOnly.FromDateTime(DateTime.Today).ToString("d", CultureInfo.CurrentCulture);

            // Configure all 18 search criteria and save into the encrypted library.
            viewModel.SaveSearchForCurrentAccount = true;
            viewModel.SearchText = "Budget";
            viewModel.AdvancedSearchSubject = "Q4";
            viewModel.AdvancedSearchFrom = "finance@example.com";
            viewModel.AdvancedSearchTo = "work@example.com";
            viewModel.AdvancedSearchAfter = todayText;
            viewModel.AdvancedSearchBefore = todayText;
            viewModel.SelectedAdvancedSearchFolder = Assert.Single(
                viewModel.AdvancedSearchFolders,
                f => f.FolderId == inboxFolder.Id);
            viewModel.SelectedAdvancedSearchLabel = label;
            viewModel.AdvancedSearchReadState = MailSearchReadState.Unread;
            viewModel.AdvancedSearchFlaggedOnly = true;
            viewModel.AdvancedSearchImportance = MailSearchImportance.High;
            viewModel.AdvancedSearchVipContactsOnly = true;
            viewModel.AdvancedSearchDraftsOnly = false;
            viewModel.AdvancedSearchHasAttachments = true;
            viewModel.AdvancedSearchHasOpenReminder = true;
            viewModel.AdvancedSearchCleanupCandidate = false;
            viewModel.AdvancedSearchImportedOnly = false;
            viewModel.SavedSearchName = "Eighteen Facet View";

            await viewModel.SaveSearchCommand.ExecuteAsync(null);
            var savedEighteen = Assert.Single(viewModel.SavedSearches, s => s.Name == "Eighteen Facet View");
            Assert.True(savedEighteen.VipContactsOnly);
            Assert.Equal(MailSearchImportance.High, savedEighteen.Importance);
            Assert.Equal("Q4", savedEighteen.Subject);
            Assert.NotNull(savedEighteen.AccountScope);

            // Clear editor state, then explicitly Apply the saved definition.
            await viewModel.ClearAdvancedSearchCommand.ExecuteAsync(null);
            Assert.Equal(string.Empty, viewModel.SearchText);
            Assert.Equal(MailSearchImportance.Any, viewModel.AdvancedSearchImportance);
            Assert.False(viewModel.AdvancedSearchVipContactsOnly);

            viewModel.SelectedSavedSearch = savedEighteen;
            await viewModel.ApplySelectedSavedSearchCommand.ExecuteAsync(null);

            Assert.Equal("acct-work", viewModel.ActiveSavedSearchAccountScope?.AccountId);
            Assert.Equal("Budget", viewModel.SearchText);
            Assert.Equal("Q4", viewModel.AdvancedSearchSubject);
            Assert.Equal("finance@example.com", viewModel.AdvancedSearchFrom);
            Assert.Equal("work@example.com", viewModel.AdvancedSearchTo);
            Assert.Equal(todayText, viewModel.AdvancedSearchAfter);
            Assert.Equal(todayText, viewModel.AdvancedSearchBefore);
            Assert.Equal(inboxFolder.Id, viewModel.SelectedAdvancedSearchFolder?.FolderId);
            Assert.Equal(label.Id, viewModel.SelectedAdvancedSearchLabel?.Id);
            Assert.Equal(MailSearchReadState.Unread, viewModel.AdvancedSearchReadState);
            Assert.True(viewModel.AdvancedSearchFlaggedOnly);
            Assert.Equal(MailSearchImportance.High, viewModel.AdvancedSearchImportance);
            Assert.True(viewModel.AdvancedSearchVipContactsOnly);
            Assert.True(viewModel.AdvancedSearchHasAttachments);
            Assert.True(viewModel.AdvancedSearchHasOpenReminder);
            var match = Assert.Single(viewModel.VisibleMessages);
            Assert.Equal("msg-work-full", match.Id);
            Assert.Contains("Eighteen Facet View", viewModel.StatusText, StringComparison.Ordinal);

            // L2737 / L2732: verify chip removal preserves remaining criteria and no-results folder expansion widens scope.
            await viewModel.RemoveSearchChipCommand.ExecuteAsync("importance");
            Assert.Equal(MailSearchImportance.Any, viewModel.AdvancedSearchImportance);
            Assert.True(viewModel.AdvancedSearchVipContactsOnly);
            await viewModel.RemoveSearchChipCommand.ExecuteAsync("vip");
            Assert.False(viewModel.AdvancedSearchVipContactsOnly);
            await viewModel.RemoveSearchChipCommand.ExecuteAsync("account");
            Assert.Null(viewModel.ActiveSavedSearchAccountScope);

            var noMatchFolder = viewModel.AdvancedSearchFolders.FirstOrDefault(f => f.FolderId == "acct-work-archive");
            if (noMatchFolder is not null)
            {
                viewModel.SelectedAdvancedSearchFolder = noMatchFolder;
                await viewModel.SearchCommand.ExecuteAsync(null);
                Assert.Empty(viewModel.VisibleMessages);
                if (viewModel.SearchAllFoldersCommand.CanExecute(null))
                {
                    await viewModel.SearchAllFoldersCommand.ExecuteAsync(null);
                    Assert.Single(viewModel.VisibleMessages, m => m.Id == "msg-work-full");
                }
            }

            // SAVED-APPLY-END-02 / 05: mutating SearchText during PropertyChanged of Subject aborts remaining field stores & tails.
            await viewModel.ClearAdvancedSearchCommand.ExecuteAsync(null);
            viewModel.SelectedSavedSearch = savedEighteen;
            var intercepted = false;
            PropertyChangedEventHandler handler = (_, args) =>
            {
                if (!intercepted && args.PropertyName == nameof(MainWindowViewModel.AdvancedSearchSubject))
                {
                    intercepted = true;
                    viewModel.SearchText = "Hijack";
                }
            };
            viewModel.PropertyChanged += handler;
            try
            {
                await viewModel.ApplySelectedSavedSearchCommand.ExecuteAsync(null);
            }
            finally
            {
                viewModel.PropertyChanged -= handler;
            }

            Assert.True(intercepted);
            Assert.Equal("Hijack", viewModel.SearchText);
            Assert.False(viewModel.AdvancedSearchFlaggedOnly);
            Assert.NotEqual("Smart mailbox: Eighteen Facet View", viewModel.StatusText);

            // SAVED-APPLY-END-11: malformed saved dates keep raw editor input and refuse query success across restart.
        });
        await using var restarted = await Wave42SavedSearchFixture.CreateAsync(
            seedData: false,
            customRootDirectory: fixture.RootDirectory,
            beforeVmCreate: async sp =>
            {
                var store = sp.GetRequiredService<SavedSearchStore>();
                var invalidDateDef = new SavedSearchDefinition(
                    "saved-malformed-date",
                    "Broken Dates",
                    "Budget",
                    string.Empty,
                    string.Empty,
                    "not-a-date",
                    string.Empty,
                    null,
                    null,
                    null,
                    null,
                    false,
                    false,
                    false,
                    false,
                    false,
                    false)
                {
                    Importance = MailSearchImportance.Any,
                    VipContactsOnly = false
                };
                await store.SaveAsync([invalidDateDef], CancellationToken.None);
            });
        var restartedVm = restarted.ViewModel;
        await restarted.OnActorAsync(async () =>
        {
            var brokenSaved = Assert.Single(restartedVm.SavedSearches, s => s.Id == "saved-malformed-date");
            restartedVm.SelectedSavedSearch = brokenSaved;
            await restartedVm.ApplySelectedSavedSearchCommand.ExecuteAsync(null);
            Assert.Equal("not-a-date", restartedVm.AdvancedSearchAfter);
            Assert.DoesNotContain("Broken Dates", restartedVm.StatusText, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task Saved_search_library_delete_selected_source_resets_view_and_stale_menu_choice_cannot_mutate()
    {
        await using var fixture = await Wave42SavedSearchFixture.CreateAsync(seedData: true);
        var viewModel = fixture.ViewModel;

        await fixture.OnActorAsync(async () =>
        {
            viewModel.SearchText = "Budget";
            await viewModel.SearchCommand.ExecuteAsync(null);
            viewModel.SavedSearchName = "Delete Target";
            await viewModel.SaveSearchCommand.ExecuteAsync(null);

            var savedRow = Assert.Single(viewModel.SavedSearches, s => s.Name == "Delete Target");
            var oldChoice = Assert.Single(viewModel.SavedSearchLibraryChoices, c => c.Row.Id == savedRow.Id);
            Assert.True(oldChoice.SelectCommand.CanExecute(oldChoice.Row));

            var savedSource = Assert.Single(viewModel.MailboxSources, src => src.SavedSearchId == savedRow.Id);
            if (ReferenceEquals(viewModel.SelectedMailboxSource, savedSource))
            {
                var otherSource = viewModel.MailboxSources.First(src => !src.IsHeader && !ReferenceEquals(src, savedSource));
                viewModel.SelectedMailboxSource = otherSource;
                await fixture.WaitUntilAsync(() => viewModel.MailLoading.IsReady);
            }
            viewModel.SelectedMailboxSource = savedSource;
            await fixture.WaitUntilAsync(() => viewModel.MailLoading.IsReady);

            // Delete while this saved search IS the active SelectedMailboxSource -> triggers ContinueDeletedSavedSourceResetAsync.
            viewModel.SelectedSavedSearch = savedRow;
            await viewModel.DeleteSelectedSavedSearchCommand.ExecuteAsync(null);

            Assert.DoesNotContain(viewModel.SavedSearches, s => s.Id == savedRow.Id);
            Assert.DoesNotContain(viewModel.MailboxSources, src => src.SavedSearchId == savedRow.Id);
            Assert.NotEqual(savedRow.Id, viewModel.SelectedMailboxSource?.SavedSearchId);
            Assert.Equal(string.Empty, viewModel.SearchText);
            Assert.True(viewModel.MailLoading.IsReady);

            // Stale menu choice captured before deletion must refuse execution and CanExecute.
            Assert.False(oldChoice.SelectCommand.CanExecute(oldChoice.Row));
            oldChoice.SelectCommand.Execute(oldChoice.Row);
            Assert.Null(viewModel.SelectedSavedSearch);

            // Equal-name Save replaces first equal-name row with a fresh immutable record and updates active source.
            viewModel.SearchText = "Budget";
            viewModel.SavedSearchName = "Reusable";
            await viewModel.SaveSearchCommand.ExecuteAsync(null);
            var firstSaved = Assert.Single(viewModel.SavedSearches, s => s.Name == "Reusable");

            viewModel.SearchText = "Budget";
            viewModel.AdvancedSearchFlaggedOnly = true;
            viewModel.SavedSearchName = "Reusable";
            await viewModel.SaveSearchCommand.ExecuteAsync(null);
            var replacedSaved = Assert.Single(viewModel.SavedSearches, s => s.Name == "Reusable");
            Assert.NotEqual(firstSaved.Id, replacedSaved.Id);
            Assert.True(replacedSaved.FlaggedOnly);
            Assert.Equal(replacedSaved.Id, viewModel.SelectedMailboxSource?.SavedSearchId);
        });
    }

    [Fact]
    public async Task Saved_search_library_preserves_last_good_rows_when_write_uncertain_or_reload_corrupt()
    {
        var faultStore = new FaultingSavedSearchDocumentStore();
        await using var fixture = await Wave42SavedSearchFixture.CreateAsync(
            seedData: false,
            customDocumentStore: faultStore);
        var viewModel = fixture.ViewModel;

        await fixture.OnActorAsync(async () =>
        {
            viewModel.SearchText = "KeepMe";
            viewModel.SavedSearchName = "LastGood";
            await viewModel.SaveSearchCommand.ExecuteAsync(null);
            var lastGood = Assert.Single(viewModel.SavedSearches, s => s.Name == "LastGood");

            // Inject uncertain failure on next SaveAsync: library must keep LastGood and request review.
            faultStore.ThrowOnNextSave = true;
            viewModel.SearchText = "ShouldFail";
            viewModel.SavedSearchName = "Transient";
            await viewModel.SaveSearchCommand.ExecuteAsync(null);

            var retained = Assert.Single(viewModel.SavedSearches);
            Assert.Equal(lastGood.Id, retained.Id);
            Assert.Contains("review", viewModel.StatusText, StringComparison.OrdinalIgnoreCase);

            // While review debt is active, next Save refreshes stored library first instead of blind overwrite.
            faultStore.ThrowOnNextSave = false;
            viewModel.SavedSearchName = "RefreshedRetry";
            await viewModel.SaveSearchCommand.ExecuteAsync(null);
            Assert.Single(viewModel.SavedSearches, s => s.Name == "LastGood");
            Assert.Contains("refreshed", viewModel.StatusText, StringComparison.OrdinalIgnoreCase);

            // Now review debt is cleared: subsequent Save commits cleanly.
            viewModel.SearchText = "CommittedAfterRefresh";
            viewModel.SavedSearchName = "CommittedAfterRefresh";
            await viewModel.SaveSearchCommand.ExecuteAsync(null);
            Assert.Equal(2, viewModel.SavedSearches.Count);
            Assert.Contains(viewModel.SavedSearches, s => s.Name == "CommittedAfterRefresh");
        });
    }

    private sealed class FaultingSavedSearchDocumentStore : IPrivateJsonDocumentStore<SavedSearchDocument>
    {
        private SavedSearchDocument? stored;
        public bool ThrowOnNextSave { get; set; }

        public Task<SavedSearchDocument?> LoadAsync(
            Func<SavedSearchDocument, bool> validator,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (stored is null)
            {
                return Task.FromResult<SavedSearchDocument?>(null);
            }

            if (!validator(stored))
            {
                throw new InvalidDataException("Simulated corrupt saved search document.");
            }

            return Task.FromResult<SavedSearchDocument?>(stored);
        }

        public Task SaveAsync(SavedSearchDocument value, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (ThrowOnNextSave)
            {
                ThrowOnNextSave = false;
                throw new IOException("Simulated uncertain write failure.");
            }

            stored = value;
            return Task.CompletedTask;
        }
    }

    private sealed class Wave42SavedSearchFixture : IAsyncDisposable
    {
        private readonly string rootDirectory;
        private readonly bool ownsRoot;
        private readonly ServiceProvider services;
        private int disposed;

        private Wave42SavedSearchFixture(
            string rootDirectory,
            bool ownsRoot,
            ServiceProvider services,
            MainWindowViewModel viewModel)
        {
            this.rootDirectory = rootDirectory;
            this.ownsRoot = ownsRoot;
            this.services = services;
            ViewModel = viewModel;
        }

        public string RootDirectory => rootDirectory;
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
                $"Timed out waiting for saved search fixture state (InboxLayout={ViewModel.IsInboxMailLayoutVisible}, HasRealAccounts={ViewModel.HasRealAccounts}, Accounts={ViewModel.Accounts.Count}, Messages={ViewModel.Messages.Count}, MailLoading={ViewModel.MailLoading.State}:{ViewModel.MailLoading.Detail}, Status={ViewModel.StatusText}).");
        }

        public static async Task<Wave42SavedSearchFixture> CreateAsync(
            bool seedData,
            IPrivateJsonDocumentStore<SavedSearchDocument>? customDocumentStore = null,
            string? customRootDirectory = null,
            Func<IServiceProvider, Task>? beforeVmCreate = null)
        {
            TestLiveUiDispatcher.EnsureInitialized();
            var ownsRoot = customRootDirectory is null;
            var rootDirectory = customRootDirectory ?? Path.Combine(Path.GetTempPath(), $"tapal-w42-saved-{Guid.NewGuid():N}");
            Directory.CreateDirectory(rootDirectory);
            var platform = new LocalDevelopmentPlatformServices(rootDirectory, false, false);
            var services = await TestLiveUiDispatcher.InvokeAsync(() => AppCompositionRoot.Build(
                rootDirectory,
                prefersReducedMotion: false,
                prefersDarkTheme: false,
                platformServices: platform,
                liveUiPresentationActor: true));

            var configuration = services.GetRequiredService<AccountConfigurationStore>();
            var store = services.GetRequiredService<ILocalMailStore>();
            await store.InitializeAsync(CancellationToken.None);

            if (seedData)
            {
                var owner = await configuration.AcquireAccountSyncLeaseAsync("acct-work", CancellationToken.None);
                try
                {
                    var draft = new StoredImapSmtpAccount(
                        AccountId: "acct-work",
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
                        SecretName: "secret-acct-work",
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
                            new MailFolder("acct-work-inbox", issued.AccountId, "Inbox", WellKnownFolder.Inbox, "INBOX", 1, 1),
                            new MailFolder("acct-work-archive", issued.AccountId, "Archive", WellKnownFolder.Archive, "Archive", 0, 0)
                        ],
                        CancellationToken.None);
                }
                finally
                {
                    await owner.DisposeAsync();
                }

                await store.UpsertLabelsAsync(
                    [new MailLabel("lbl-work", "acct-work", "WorkProject", "#2563eb", "WorkProject")],
                    CancellationToken.None);

                await store.UpsertContactsAsync(
                    [
                        new Contact(
                            Id: "vip-finance",
                            DisplayName: "Finance VIP",
                            EmailAddresses: ["finance@example.com"],
                            IsFavorite: true,
                            SourceAccountId: "acct-work")
                    ],
                    CancellationToken.None);

                var rawMime =
                    "From: finance@example.com\r\n" +
                    "To: work@example.com\r\n" +
                    "Subject: Q4 Budget Plan\r\n" +
                    "Importance: high\r\n" +
                    "MIME-Version: 1.0\r\n" +
                    "Content-Type: multipart/mixed; boundary=\"w42b\"\r\n" +
                    "\r\n--w42b\r\n" +
                    "Content-Type: text/plain; charset=\"utf-8\"\r\n\r\n" +
                    "Budget Q4 plan attached\r\n" +
                    "--w42b\r\n" +
                    "Content-Type: application/pdf; name=\"q4-budget.pdf\"\r\n" +
                    "Content-Disposition: attachment; filename=\"q4-budget.pdf\"\r\n\r\n" +
                    "%PDF-1.4\r\n" +
                    "--w42b--\r\n";

                var fullMessage = new MailMessage(
                    Summary: new MailMessageSummary(
                        Id: "msg-work-full",
                        AccountId: "acct-work",
                        FolderId: "acct-work-inbox",
                        From: "finance@example.com",
                        To: ["work@example.com"],
                        Cc: [],
                        Subject: "Q4 Budget Plan",
                        BodyPreview: "Budget Q4 plan attached",
                        Date: new DateTimeOffset(DateTime.Today.AddHours(10)),
                        IsRead: false,
                        IsFlagged: true,
                        HasAttachments: true,
                        ThreadId: "thread-msg-work-full",
                        ProviderMessageId: "901"),
                    PlainTextBody: "Budget Q4 plan attached",
                    HtmlBody: "<p>Budget Q4 plan attached</p>",
                    Parts: [new MimePart("text/plain", null, 24, "parts/msg-work-full.txt")],
                    Attachments:
                    [
                        new AttachmentMetadata(
                            "msg-work-full-att-1",
                            "q4-budget.pdf",
                            "application/pdf",
                            128,
                            "hash-q4-budget",
                            "att/q4-budget.pdf")
                    ],
                    IsBodyTruncated: false);
                await store.UpsertMessageAsync(fullMessage, "raw/msg-work-full.eml", CancellationToken.None);
                var loc = new RemoteMessageLocation("INBOX", "901", 1);
                await ((IProviderMessageIdentityStore)store).UpsertProviderMessageAsync(
                    fullMessage, loc, null, CancellationToken.None);
                var admission = await ((IProviderContentFetchStore)store).BeginProviderContentFetchAsync(
                    new ProviderContentFetchRequest("acct-work", "msg-work-full", "acct-work-inbox",
                        ProviderContentFetchRoute.Imap, "901", loc),
                    CancellationToken.None);
                using var content = await OwnedProviderContent.ParseAsync(Encoding.UTF8.GetBytes(rawMime), CancellationToken.None);
                using var write = await OwnedProviderContentWrite.CreateAsync(content, CancellationToken.None);
                await ((IProviderContentPublicationStore)store).ReplaceProviderContentAsync(
                    "acct-work",
                    admission.Ticket!.Token,
                    write.Payload,
                    CancellationToken.None);
                await store.UpsertMessageLabelsAsync("msg-work-full", ["lbl-work"], CancellationToken.None);

                var reminders = services.GetRequiredService<MailReminderService>();
                await reminders.SaveAsync(
                    "msg-work-full",
                    "acct-work",
                    "Q4 Budget Plan",
                    "finance@example.com",
                    MailReminderKind.FollowUp,
                    DateTimeOffset.UtcNow.AddDays(1),
                    "Follow up",
                    CancellationToken.None);
            }

            if (beforeVmCreate is not null)
            {
                await beforeVmCreate(services);
            }

            var savedSearchStore = customDocumentStore is null
                ? services.GetRequiredService<SavedSearchStore>()
                : new SavedSearchStore(platform, (_, _) => customDocumentStore);

            MainWindowViewModel viewModel = null!;
            await TestLiveUiDispatcher.InvokeAsync(async () =>
            {
                if (customDocumentStore is null)
                {
                    viewModel = services.GetRequiredService<MainWindowViewModel>();
                }
                else
                {
                    var actorBinding = services.GetRequiredService<StatusPresentationActorBinding>();
                    viewModel = new MainWindowViewModel(
                        services.GetRequiredService<IShellNavigationService>(),
                        platform,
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
                        configuration,
                        services.GetRequiredService<LocalIdentityStore>(),
                        services.GetRequiredService<IContactProviderWritebackService>(),
                        services.GetRequiredService<IContactProviderPhotoService>(),
                        services.GetRequiredService<IContactProviderFolderService>(),
                        services.GetRequiredService<AccountSetupService>(),
                        services.GetRequiredService<AccountSettingsBackupService>(),
                        services.GetRequiredService<DiagnosticsBundleService>(),
                        services.GetRequiredService<MailRuleService>(),
                        savedSearchStore,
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
                        attachmentMemoryService: services.GetRequiredService<IAttachmentMemoryService>(),
                        remoteMessageContentService: services.GetRequiredService<IRemoteMessageContentService>(),
                        statusPresentationActor: actorBinding);
                }

                await viewModel.InitializeAsync();
                await viewModel.SkipOnboardingCommand.ExecuteAsync(null);
            });

            return new Wave42SavedSearchFixture(rootDirectory, ownsRoot, services, viewModel);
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
                    try
                    {
                        Directory.Delete(rootDirectory, recursive: true);
                    }
                    catch
                    {
                    }
                }
            }
        }
    }
}
