// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Reflection;
using System.Text;
using Avalonia.Platform.Storage;
using Innvt.Framework.Chat.Abstractions;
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
using Tapal.Data.Store.Sqlite;
using Tapal.Mcp;
using Tapal.Platform;
using Tapal.Providers.ImapSmtp.Configuration;
using Tapal.Tests.Shared;
using DomainWellKnownFolder = Tapal.Core.Domain.WellKnownFolder;

namespace Tapal.UiTests;

public sealed class Wave43ImportExportFilesAndBacklogTests
{
    [Fact]
    public async Task L1255_files_producers_search_load_more_and_close_before_disposal()
    {
        // 1. Direct FilesPageProducerCoordinator admission, cancellation, and CloseAsync refusal.
        var coordinator = new FilesPageProducerCoordinator();
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var canceled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var start1 = coordinator.TryStartLatest(async flight =>
        {
            entered.TrySetResult(true);
            try { await release.Task.WaitAsync(flight.Token); }
            catch (OperationCanceledException) { canceled.TrySetResult(true); }
        });
        Assert.Equal(FilesPageProducerAdmission.Accepted, start1.Admission);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var start2 = coordinator.TryStartLatest(async flight =>
        {
            await Task.Delay(5, flight.Token);
        });
        Assert.Equal(FilesPageProducerAdmission.Accepted, start2.Admission);
        await canceled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await start2.Producer!;

        await coordinator.CloseAsync();
        var afterClose = coordinator.TryStartLatest(_ => Task.CompletedTask);
        Assert.Equal(FilesPageProducerAdmission.Closed, afterClose.Admission);

        // 2. Live MainWindowViewModel: all 3 Files producers (initial companion load, Search, Load More) + close during active read.
        var stallEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stallRelease = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var shouldStall = false;
        var postDisposeObserved = false;

        await using var fixture = await Cluster4Fixture.CreateAsync(
            seedAttachmentCount: 45,
            onAttachmentSearch: async (inner, query, page, expectedWindow, ct) =>
            {
                if (Volatile.Read(ref shouldStall))
                {
                    Volatile.Write(ref shouldStall, false);
                    stallEntered.TrySetResult(true);
                    await stallRelease.Task.WaitAsync(TimeSpan.FromSeconds(5));
                }
                return await inner.SearchAttachmentWindowAsync(query, page, expectedWindow, ct);
            });

        var vm = fixture.ViewModel;
        await fixture.OnActorAsync(() => vm.OpenFilesCompanionCommand.Execute(null));
        await fixture.WaitForCompanionLoadAsync();
        await fixture.ExecuteOnActorAsync(() => vm.SearchAttachmentMemoryCommand.ExecuteAsync(null));

        await fixture.WaitUntilAsync(() => !vm.IsFilesLoadingState && vm.AttachmentMemoryItems.Count == 40);
        await fixture.OnActorAsync(() =>
        {
            Assert.Equal(40, vm.AttachmentMemoryItems.Count);
            Assert.True(vm.CanLoadMoreAttachmentMemory);
        });

        // Producer 3: Load More appends remaining 5 of 45 items.
        await fixture.ExecuteOnActorAsync(() => vm.LoadMoreAttachmentMemoryCommand.ExecuteAsync(null));
        await fixture.WaitUntilAsync(() => !vm.IsFilesLoadingState && vm.AttachmentMemoryItems.Count == 45);
        await fixture.OnActorAsync(() =>
        {
            Assert.Equal(45, vm.AttachmentMemoryItems.Count);
            Assert.False(vm.CanLoadMoreAttachmentMemory);
        });

        // Producer 2: Filtered Search narrows cleanly.
        await fixture.OnActorAsync(() => vm.AttachmentMemorySearchText = "w43-att-01");
        await fixture.ExecuteOnActorAsync(() => vm.SearchAttachmentMemoryCommand.ExecuteAsync(null));
        await fixture.WaitUntilAsync(() => !vm.IsFilesLoadingState);
        await fixture.OnActorAsync(() => Assert.True(vm.AttachmentMemoryItems.Count is > 0 and < 40));

        // Disposal closes Files admission before slow search finishes; late result cannot publish to disposed VM.
        var baselineCount = await fixture.OnActorAsync(() => vm.AttachmentMemoryItems.Count);
        Assert.True(baselineCount > 0);
        await fixture.OnActorAsync(() => vm.AttachmentMemorySearchText = string.Empty);
        Volatile.Write(ref shouldStall, true);
        var stalledSearch = await fixture.OnActorAsync(() => vm.SearchAttachmentMemoryCommand.ExecuteAsync(null));
        await stallEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var afterDisposeStart = false;
        await fixture.OnActorAsync(() =>
        {
            vm.AttachmentMemoryItems.CollectionChanged += (_, _) =>
            {
                if (Volatile.Read(ref afterDisposeStart)) postDisposeObserved = true;
            };
        });
        Volatile.Write(ref afterDisposeStart, true);
        var disposeTask = await fixture.OnActorAsync(() => vm.DisposeAsync().AsTask());
        fixture.MarkDisposed();
        stallRelease.TrySetResult(true);
        await disposeTask;
        await stalledSearch;
        Assert.False(postDisposeObserved);
    }

    [Fact]
    public async Task L1583_sync_backlog_paging_and_overlapping_refresh_selection_continuity()
    {
        var page1Entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var page1Release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var armOverlap = false;
        var overlapCalls = 0;

        await using var fixture = await Cluster4Fixture.CreateAsync(
            seedAttachmentCount: 0,
            seedPlainMessageCount: 30,
            onQueuedPageRead: async (inner, cursor, limit, ct) =>
            {
                if (Volatile.Read(ref armOverlap) && Interlocked.Increment(ref overlapCalls) == 1)
                {
                    page1Entered.TrySetResult(true);
                    await page1Release.Task.WaitAsync(TimeSpan.FromSeconds(5));
                }
                return await inner.ListQueuedOperationSummaryPageAsync(cursor, limit, ct);
            });

        var identity = await fixture.SeedQueuedOperationsAsync(30, prefix: "w43-op-");
        var vm = fixture.ViewModel;
        await fixture.OnActorAsync(() =>
        {
            vm.OpenSettingsCompanionCommand.Execute(null);
            vm.ShowSettingsSectionCommand.Execute("diagnostics");
        });

        await fixture.ExecuteOnActorAsync(() => vm.RefreshSyncBacklogCommand.ExecuteAsync(null));
        var chosenId = await fixture.OnActorAsync(() =>
        {
            Assert.Equal(25, vm.SyncBacklog.Count);
            Assert.True(vm.HasMoreSyncBacklogItems);
            Assert.True(vm.LoadMoreSyncBacklogItemsCommand.CanExecute(null));
            var surviving = vm.SyncBacklog[5];
            vm.SelectedSyncBacklogItem = surviving;
            return surviving.Id;
        });

        // Paging loads remaining 5 rows while keeping SelectedSyncBacklogItem intact.
        await fixture.ExecuteOnActorAsync(() => vm.LoadMoreSyncBacklogItemsCommand.ExecuteAsync(null));
        await fixture.OnActorAsync(() =>
        {
            Assert.Equal(30, vm.SyncBacklog.Count);
            Assert.False(vm.HasMoreSyncBacklogItems);
            Assert.Equal(chosenId, vm.SelectedSyncBacklogItem?.Id);
        });

        // Overlapping refreshes: newer refresh wins and still preserves surviving selection continuity.
        Volatile.Write(ref armOverlap, true);
        var firstRefresh = await fixture.OnActorAsync(() => vm.RefreshSyncBacklogCommand.ExecuteAsync(null));
        await page1Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var secondRefresh = await fixture.OnActorAsync(() => vm.RefreshSyncBacklogCommand.ExecuteAsync(null));
        page1Release.TrySetResult(true);
        await Task.WhenAll(firstRefresh, secondRefresh);

        await fixture.OnActorAsync(() =>
        {
            Assert.NotNull(vm.SelectedSyncBacklogItem);
            Assert.Equal(chosenId, vm.SelectedSyncBacklogItem!.Id);
        });

        // Remove selected item from backlog and refresh -> selection clears truthfully to null.
        await fixture.ExecuteOnActorAsync(() => vm.CancelSelectedQueuedOperationCommand.ExecuteAsync(null));
        await fixture.OnActorAsync(() =>
        {
            Assert.DoesNotContain(vm.SyncBacklog, item => item.Id == chosenId);
            Assert.Null(vm.SelectedSyncBacklogItem);
        });
        Assert.False(string.IsNullOrWhiteSpace(identity.AccountId));
    }

    [Fact]
    public async Task L961_and_L4093_in_memory_eml_import_isolates_source_and_retains_review_state()
    {
        await using var fixture = await Cluster4Fixture.CreateAsync(seedAttachmentCount: 0);
        var vm = fixture.ViewModel;

        var emlPayload = Encoding.UTF8.GetBytes(
            "From: sender-eml@example.com\r\n" +
            "To: work@example.com\r\n" +
            "Message-ID: <w43-stream-eml-1@example.com>\r\n" +
            "Subject: Wave43 In-Memory EML Import\r\n" +
            "Date: Wed, 23 Dec 2026 06:00:00 +0000\r\n" +
            "\r\n" +
            "Imported strictly from picker stream without local root-walk.\r\n");

        IStorageFile? grantedFile = null;
        vm.MailImportSourcePickerRequested += (_, args) =>
        {
            if (args.Kind == MailImportSourcePickerKind.File)
            {
                grantedFile = InMemoryStorageFileProxy.Create("wave43-sample.eml", emlPayload);
                vm.ApplyAcceptedImportFileSelection(grantedFile, args.PickerGeneration, args.SourceGeneration);
            }
        };

        await fixture.OnActorAsync(() => vm.ChooseMailImportFileCommand.Execute(null));
        Assert.NotNull(grantedFile);
        await fixture.OnActorAsync(() =>
        {
            Assert.Contains("Selected an EML file", vm.MailImportStatus, StringComparison.Ordinal);
        });

        await fixture.ExecuteOnActorAsync(() => vm.ImportEmlMessagesCommand.ExecuteAsync(null));
        await fixture.OnActorAsync(() =>
        {
            Assert.True(vm.HasEmlImportProgress);
            Assert.Contains("wave43-sample.eml", vm.EmlImportSourceCaption, StringComparison.Ordinal);
        });

        // Mutating draft path B after import A completes leaves captured EmlImportSourceCaption isolated on run A.
        await fixture.OnActorAsync(() => vm.MailImportPath = "unrelated-draft-B.eml");
        await fixture.OnActorAsync(() =>
        {
            Assert.Contains("wave43-sample.eml", vm.EmlImportSourceCaption, StringComparison.Ordinal);
            Assert.Equal("unrelated-draft-B.eml", vm.MailImportPath);
        });

        // LocalImportLifetime still caps frames cleanly (MailImportReviewItems & imported message present in store).
        var store = fixture.Services.GetRequiredService<ILocalMailStore>();
        var importedSearch = await store.SearchAsync(
            new MailSearchQuery("Wave43 In-Memory EML Import", [], null, null, null, null, false, false),
            new PageRequest(0, 10),
            CancellationToken.None);
        Assert.Single(importedSearch.Items);
    }

    [Fact]
    public async Task L3265_and_L3271_selected_message_export_and_printable_pdf_composer_bounds()
    {
        TestLiveUiDispatcher.EnsureInitialized();

        // 1. PrintablePdfComposer bounds and valid Unicode/control rejection.
        Assert.True(PrintablePdfComposer.TryCreate("Tapal Wave 43 — café", out var validPdf, out var okFailure));
        Assert.Equal(PrintablePdfComposer.Failure.None, okFailure);
        Assert.StartsWith("%PDF-", Encoding.ASCII.GetString(validPdf, 0, 5), StringComparison.Ordinal);
        Assert.Contains("%%EOF", Encoding.ASCII.GetString(validPdf, Math.Max(0, validPdf.Length - 64), Math.Min(64, validPdf.Length)), StringComparison.Ordinal);

        Assert.False(PrintablePdfComposer.TryCreate("Bad control \u0007 bell", out _, out var badCharFailure));
        Assert.Equal(PrintablePdfComposer.Failure.UnsupportedText, badCharFailure);

        Assert.False(PrintablePdfComposer.TryCreate(new string('A', 128 * 1024 + 1), out _, out var tooLargeFailure));
        Assert.Equal(PrintablePdfComposer.Failure.TooLarge, tooLargeFailure);

        // 2. MainWindowViewModel SelectedMessageContentActions: EML original-byte export + Print PDF + Outcome review/ack.
        await using var fixture = await Cluster4Fixture.CreateAsync(seedAttachmentCount: 1);
        var vm = fixture.ViewModel;
        await fixture.OpenMailAndSelectAsync("fixture-msg-000");

        await fixture.ExecuteOnActorAsync(() => vm.ExportSelectedMessageEmlCommand.ExecuteAsync(null));
        await fixture.OnActorAsync(() =>
        {
            Assert.True(vm.HasUnacknowledgedSelectedMessageActionOutcomes);
            Assert.Contains("Original EML exported", vm.StatusText, StringComparison.Ordinal);
        });

        await fixture.OnActorAsync(() => vm.ReviewSelectedMessageActionOutcomesCommand.Execute(null));
        await fixture.OnActorAsync(() =>
        {
            Assert.True(vm.AcknowledgeSelectedMessageActionOutcomeCommand.CanExecute(null));
            vm.AcknowledgeSelectedMessageActionOutcomeCommand.Execute(null);
            Assert.False(vm.HasUnacknowledgedSelectedMessageActionOutcomes);
        });

        await fixture.ExecuteOnActorAsync(() => vm.PrintSelectedMessageCommand.ExecuteAsync(null));
        await fixture.OnActorAsync(() =>
        {
            Assert.True(vm.HasUnacknowledgedSelectedMessageActionOutcomes);
            Assert.Contains("Print-ready PDF prepared", vm.StatusText, StringComparison.Ordinal);
        });
    }

    public class InMemoryStorageFileProxy : DispatchProxy
    {
        private string fileName = null!;
        private byte[] bytes = null!;

        public static IStorageFile Create(string fileName, byte[] bytes)
        {
            var proxy = Create<IStorageFile, InMemoryStorageFileProxy>();
            var self = (InMemoryStorageFileProxy)(object)proxy;
            self.fileName = fileName;
            self.bytes = bytes;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            ArgumentNullException.ThrowIfNull(targetMethod);
            return targetMethod.Name switch
            {
                "get_Name" => fileName,
                "get_CanBookmark" => false,
                "get_Path" => new Uri($"file:///{fileName}"),
                nameof(IStorageFile.OpenReadAsync) => Task.FromResult<Stream>(new MemoryStream(bytes, writable: false)),
                nameof(IDisposable.Dispose) => null,
                _ => throw new NotSupportedException($"Unexpected IStorageFile call in Wave 43 test: {targetMethod.Name}")
            };
        }
    }

    private sealed class Cluster4Fixture : IAsyncDisposable
    {
        private readonly string root;
        private readonly StatusPresentationHeadlessActor actor;
        private bool disposed;

        private Cluster4Fixture(string root, ServiceProvider services, StatusPresentationHeadlessActor actor, MainWindowViewModel vm)
        {
            this.root = root;
            Services = services;
            this.actor = actor;
            ViewModel = vm;
        }

        public ServiceProvider Services { get; }
        public MainWindowViewModel ViewModel { get; }
        public void MarkDisposed() => disposed = true;

        public static async Task<Cluster4Fixture> CreateAsync(
            int seedAttachmentCount,
            Func<IAttachmentMemoryWindowService, AttachmentMemoryQuery, PageRequest, AttachmentMemoryWindowReceipt?, CancellationToken, Task<AttachmentMemoryWindowPage>>? onAttachmentSearch = null,
            Func<ILocalMailStore, long, int, CancellationToken, Task<QueuedOperationSummaryPage>>? onQueuedPageRead = null,
            int seedPlainMessageCount = 1)
        {
            var actor = new StatusPresentationHeadlessActor();
            var root = Path.Combine(Path.GetTempPath(), $"tapal-w43-c4-{Guid.NewGuid():N}");
            Directory.CreateDirectory(root);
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

            var innerStore = services.GetRequiredService<ILocalMailStore>();
            var configuration = services.GetRequiredService<AccountConfigurationStore>();
            var issued = await SeedAccountAsync(configuration, innerStore);

            for (var i = 0; i < seedAttachmentCount; i++)
            {
                await SeedMessageAsync(innerStore, issued.AccountId, $"fixture-msg-{i:D3}", $"w43-att-{i:D3}.pdf", (100 + i).ToString());
            }
            if (seedAttachmentCount == 0)
            {
                for (var i = 0; i < seedPlainMessageCount; i++)
                {
                    await SeedMessageAsync(innerStore, issued.AccountId, $"fixture-msg-{i:D3}", attachmentName: null, providerMessageId: (100 + i).ToString());
                }
            }

            var exposedStore = onQueuedPageRead is null
                ? innerStore
                : BacklogStoreProxy.Wrap(innerStore, onQueuedPageRead);
            var queryService = onQueuedPageRead is null
                ? services.GetRequiredService<IMailQueryService>()
                : (IMailQueryService)exposedStore;
            var attachmentMemory = onAttachmentSearch is null
                ? (IAttachmentMemoryService)innerStore
                : new InterceptingAttachmentMemoryService(innerStore, onAttachmentSearch);

            var vm = await ExecuteOnActorAsync(actor, () => CreateViewModel(services, exposedStore, queryService, attachmentMemory, actor));
            var initTask = await ExecuteOnActorAsync(actor, () => vm.InitializeAsync());
            await initTask;
            if (await ExecuteOnActorAsync(actor, () => vm.IsFirstRunOnboardingActive))
            {
                var skipTask = await ExecuteOnActorAsync(actor, () => vm.SkipOnboardingCommand.ExecuteAsync(null));
                await skipTask;
            }

            return new Cluster4Fixture(root, services, actor, vm);
        }

        public Task OnActorAsync(Action action) => ExecuteOnActorAsync(actor, () => { action(); return true; });
        public Task<T> OnActorAsync<T>(Func<T> action) => ExecuteOnActorAsync(actor, action);

        public async Task ExecuteOnActorAsync(Func<Task> action)
        {
            var running = await ExecuteOnActorAsync(actor, action);
            await running;
        }

        public async Task WaitForCompanionLoadAsync() =>
            await await OnActorAsync(() => ViewModel.WaitForCompanionLoadAsync());

        public async Task OpenMailAndSelectAsync(string messageId)
        {
            await OnActorAsync(() => ViewModel.OpenMailWorkspaceCommand.Execute(null));
            await ExecuteOnActorAsync(() => ViewModel.RefreshCommand.ExecuteAsync(null));
            await WaitUntilAsync(() => ViewModel.Messages.Any(m => m.Id == messageId));
            await OnActorAsync(() =>
            {
                ViewModel.SelectedMessage = ViewModel.Messages.Single(m => m.Id == messageId);
            });
            await WaitUntilAsync(() => ViewModel.SelectedMessageDetail?.MessageId == messageId);
        }

        public async Task WaitUntilAsync(Func<bool> predicate)
        {
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (DateTime.UtcNow < deadline)
            {
                if (await OnActorAsync(predicate)) return;
                await Task.Delay(20);
            }
            Assert.True(await OnActorAsync(predicate), "Timed out waiting for Cluster 4 UI condition.");
        }

        public async Task<QueueCreationIdentity> SeedQueuedOperationsAsync(int count, string prefix)
        {
            var store = Services.GetRequiredService<ILocalMailStore>();
            var configuration = Services.GetRequiredService<AccountConfigurationStore>();
            var selection = await configuration.CaptureCurrentSelectionAsync("fixture-work", CancellationToken.None);
            await using var admission = await configuration.AcquireSameSelectedAdmissionAsync(selection, CancellationToken.None);
            var identity = admission.Identity;

            for (var i = 0; i < count; i++)
            {
                var msgId = $"fixture-msg-{i:D3}";
                var msg = Assert.IsType<MailMessage>(await store.ReadMessageAsync(msgId, CancellationToken.None));
                var payload = new ArchiveMailOperation(new RemoteMessageLocation("INBOX", msg.Summary.ProviderMessageId!), "Archive");
                var json = ProviderNeutralMailOperationPayloads.Serialize(MessageOperationKind.Archive, payload);
                var op = new QueuedMailOperation(
                    $"{prefix}{i:D3}",
                    MessageOperationKind.Archive,
                    identity.AccountId,
                    msgId,
                    DateTimeOffset.UtcNow.AddMinutes(-count + i),
                    json,
                    0)
                {
                    CreationIdentity = identity
                };
                await store.EnqueueOperationAsync(op, admission, CancellationToken.None);
            }

            return identity;
        }

        private static async Task<StoredImapSmtpAccount> SeedAccountAsync(AccountConfigurationStore configuration, ILocalMailStore store)
        {
            const string accountId = "fixture-work";
            await using var owner = await configuration.AcquireAccountSyncLeaseAsync(accountId, CancellationToken.None);
            var draft = new StoredImapSmtpAccount(
                accountId, "Work", "work@example.com", "custom-imap-smtp",
                "imap.example.com", 993, MailTransportSecurity.SslTls,
                "smtp.example.com", 587, MailTransportSecurity.StartTls,
                MailAuthenticationKind.AppPassword, "work@example.com", "secret-fixture-work", 250, true)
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
                    new MailFolder("fixture-inbox", issued.AccountId, "Inbox", DomainWellKnownFolder.Inbox, "INBOX", 1, 1),
                    new MailFolder("fixture-archive", issued.AccountId, "Archive", DomainWellKnownFolder.Archive, "Archive", 0, 0)
                ],
                CancellationToken.None);
            return issued;
        }

        private static async Task SeedMessageAsync(ILocalMailStore store, string accountId, string messageId, string? attachmentName, string? providerMessageId = null)
        {
            var hasAtt = attachmentName is not null;
            var msg = new MailMessage(
                new MailMessageSummary(
                    messageId, accountId, "fixture-inbox", "maya@example.com", ["work@example.com"], [],
                    $"Subject {messageId}", "Body preview", DateTimeOffset.UtcNow.AddMinutes(-5),
                    IsRead: true, IsFlagged: false, HasAttachments: hasAtt, ThreadId: $"thread-{messageId}", ProviderMessageId: providerMessageId ?? $"pid-{messageId}"),
                $"Body {messageId}", $"<p>Body {messageId}</p>",
                [new MimePart("text/plain", null, 12, $"parts/{messageId}.txt")], [], false);
            await store.UpsertMessageAsync(msg, $"raw/{messageId}.eml", CancellationToken.None);
            await store.SaveRawMimeAsync(
                messageId,
                new MemoryStream(Encoding.UTF8.GetBytes($"From: maya@example.com\r\nTo: work@example.com\r\nSubject: Subject {messageId}\r\n\r\nBody {messageId}\r\n")),
                CancellationToken.None);
            if (attachmentName is not null)
            {
                await store.SaveAttachmentAsync(
                    messageId,
                    attachmentName,
                    "application/pdf",
                    new MemoryStream(Encoding.ASCII.GetBytes("%PDF-1.4\n%Wave43\n%%EOF\n")),
                    CancellationToken.None);
            }
        }

        private static MainWindowViewModel CreateViewModel(
            ServiceProvider services,
            ILocalMailStore store,
            IMailQueryService queryService,
            IAttachmentMemoryService attachmentMemoryService,
            StatusPresentationHeadlessActor actor) =>
            new(
                services.GetRequiredService<IShellNavigationService>(),
                services.GetRequiredService<IPlatformServices>(),
                store,
                services.GetRequiredService<LocalStoreRecoveryService>(),
                queryService,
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
                attachmentMemoryService: attachmentMemoryService,
                remoteMessageContentService: services.GetRequiredService<IRemoteMessageContentService>(),
                statusPresentationActor: actor.Binding,
                mcpPresentationHost: actor);

        private static async Task<T> ExecuteOnActorAsync<T>(StatusPresentationHeadlessActor host, Func<T> action)
        {
            var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            var sub = host.TrySubmitNormal(() =>
            {
                try { tcs.SetResult(action()); }
                catch (Exception ex) { tcs.SetException(ex); }
            });
            if (sub.Admission != StatusActorAdmission.Accepted || sub.Receipt is null)
                throw new InvalidOperationException($"Actor refused turn: {sub.Admission}");
            Assert.Equal(StatusActorTurnOutcome.Completed, await sub.Receipt.Settlement);
            return await tcs.Task;
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                if (!disposed)
                {
                    disposed = true;
                    var disposeTask = await ExecuteOnActorAsync(actor, () => ViewModel.DisposeAsync().AsTask());
                    await disposeTask;
                }
            }
            catch (InvalidOperationException)
            {
            }
            finally
            {
                await Services.DisposeAsync();
                await actor.CloseAdmission();
                SqliteConnection.ClearAllPools();
                try
                {
                    if (Directory.Exists(root))
                        Directory.Delete(root, recursive: true);
                }
                catch (IOException)
                {
                }
                catch (UnauthorizedAccessException)
                {
                }
            }
        }
    }

    private sealed class InterceptingAttachmentMemoryService(
        ILocalMailStore inner,
        Func<IAttachmentMemoryWindowService, AttachmentMemoryQuery, PageRequest, AttachmentMemoryWindowReceipt?, CancellationToken, Task<AttachmentMemoryWindowPage>> onSearch)
        : IAttachmentMemoryService, IAttachmentMemoryWindowService, IAttachmentSourceVerificationService
    {
        public Task<PageResult<AttachmentMemoryItem>> SearchAttachmentsAsync(
            AttachmentMemoryQuery query,
            PageRequest page,
            CancellationToken cancellationToken) =>
            ((IAttachmentMemoryService)inner).SearchAttachmentsAsync(query, page, cancellationToken);

        public Task<AttachmentMemoryWindowPage> SearchAttachmentWindowAsync(
            AttachmentMemoryQuery query,
            PageRequest page,
            AttachmentMemoryWindowReceipt? expectedWindow,
            CancellationToken cancellationToken) =>
            onSearch((IAttachmentMemoryWindowService)inner, query, page, expectedWindow, cancellationToken);

        public Task<AttachmentSourceVerificationReceipt> VerifyAttachmentSourceAsync(
            AttachmentMemoryItem captured,
            CancellationToken cancellationToken) =>
            ((IAttachmentSourceVerificationService)inner).VerifyAttachmentSourceAsync(captured, cancellationToken);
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

    public class BacklogStoreProxy : DispatchProxy
    {
        private ILocalMailStore inner = null!;
        private Func<ILocalMailStore, long, int, CancellationToken, Task<QueuedOperationSummaryPage>> onPageRead = null!;

        public static ILocalMailStore Wrap(
            ILocalMailStore inner,
            Func<ILocalMailStore, long, int, CancellationToken, Task<QueuedOperationSummaryPage>> onPageRead)
        {
            var proxy = Create<ICompositeTestMailStore, BacklogStoreProxy>();
            var self = (BacklogStoreProxy)(object)proxy;
            self.inner = inner;
            self.onPageRead = onPageRead;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            ArgumentNullException.ThrowIfNull(targetMethod);
            if (targetMethod.Name == nameof(ILocalMailStore.ListQueuedOperationSummaryPageAsync) &&
                args is { Length: 3 } &&
                args[0] is long cursor &&
                args[1] is int limit &&
                args[2] is CancellationToken ct)
            {
                return onPageRead(inner, cursor, limit, ct);
            }

            try { return targetMethod.Invoke(inner, args); }
            catch (TargetInvocationException ex) when (ex.InnerException is not null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
                throw;
            }
        }
    }
}
