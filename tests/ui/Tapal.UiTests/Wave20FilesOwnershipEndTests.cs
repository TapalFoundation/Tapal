// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.ComponentModel;
using System.Security.Cryptography;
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
using Tapal.Platform;
using Tapal.Providers.ImapSmtp.Configuration;

namespace Tapal.UiTests;

public sealed class Wave20FilesOwnershipEndTests
{
    [Fact]
    public async Task L1075_monotonic_unsafe_block_survives_row_disposal_page_reset_requery_and_isolates_reader()
    {
        await using var fixture = await FilesOwnershipEndFixture.CreateAsync(seedExecAttachment: true);
        var vm = fixture.ViewModel;

        // Open clean message in reader first to prove selected-reader separation later.
        await fixture.OpenMailAndSelectMessageAsync("msg-clean");
        var readerAttachment = await fixture.OnActorAsync(() =>
        {
            var detail = vm.SelectedMessageDetail;
            Assert.NotNull(detail);
            return Assert.Single(detail!.Attachments);
        });
        Assert.False(readerAttachment.IsBlocked);

        // Open Files companion & load initial rows.
        await fixture.OpenFilesAndSearchAsync();
        var unsafeRow = await fixture.OnActorAsync(() =>
        {
            var r = Assert.Single(vm.AttachmentMemoryItems, x => x.Name == "payload.bin");
            Assert.True(r.AttachmentActions.CanPreview);
            Assert.True(r.AttachmentActions.CanSave);
            Assert.True(r.AttachmentActions.CanOpen);
            Assert.True(r.AttachmentActions.CanRecover);
            Assert.True(r.CanUseInComposer);
            return r;
        });

        // 1. Trigger Preview on MZ executable payload -> blocks row and all 5 actions immediately.
        await fixture.ExecuteOnActorAsync(() => unsafeRow.AttachmentActions.PreviewCommand.ExecuteAsync(null));
        await fixture.OnActorAsync(() =>
        {
            Assert.True(unsafeRow.AttachmentActions.IsBlocked);
            Assert.True(unsafeRow.AttachmentActions.IsContentBlocked);
            Assert.False(unsafeRow.AttachmentActions.CanPreview);
            Assert.False(unsafeRow.AttachmentActions.CanSave);
            Assert.False(unsafeRow.AttachmentActions.CanOpen);
            Assert.False(unsafeRow.AttachmentActions.CanRecover);
            Assert.False(unsafeRow.CanUseInComposer);
        });

        // Reader's clean attachment remains completely unblocked (reader separation preserved).
        await fixture.OnActorAsync(() =>
        {
            Assert.False(readerAttachment.IsBlocked);
            Assert.True(readerAttachment.CanSave);
            Assert.Empty(vm.Composer.Attachments);
        });

        // 2. Dispose / reset / requery Files page -> newly constructed row for exact hash+size is pre-blocked via VM ledger.
        var weakOldRow = new WeakReference(unsafeRow);
        await fixture.OnActorAsync(() => vm.AttachmentMemorySearchText = "clean-only-no-match");
        await fixture.ExecuteOnActorAsync(() => vm.SearchAttachmentMemoryCommand.ExecuteAsync(null));
        await fixture.OnActorAsync(() => Assert.DoesNotContain(vm.AttachmentMemoryItems, r => r.Name == "payload.bin"));

        await fixture.OnActorAsync(() => vm.AttachmentMemorySearchText = string.Empty);
        await fixture.ExecuteOnActorAsync(() => vm.SearchAttachmentMemoryCommand.ExecuteAsync(null));

        var requeriedRow = await fixture.OnActorAsync(() =>
            Assert.Single(vm.AttachmentMemoryItems, r => r.Name == "payload.bin"));
        Assert.NotSame(unsafeRow, requeriedRow);
        await fixture.OnActorAsync(() =>
        {
            Assert.True(requeriedRow.AttachmentActions.IsBlocked);
            Assert.True(requeriedRow.AttachmentActions.IsContentBlocked);
            Assert.False(requeriedRow.AttachmentActions.CanPreview);
            Assert.False(requeriedRow.AttachmentActions.CanSave);
            Assert.False(requeriedRow.AttachmentActions.CanOpen);
            Assert.False(requeriedRow.AttachmentActions.CanRecover);
            Assert.False(requeriedRow.CanUseInComposer);
        });

        // Calling all remaining action entrypoints produces zero export files or composer additions.
        await fixture.ExecuteOnActorAsync(() => requeriedRow.AttachmentActions.SaveCommand.ExecuteAsync(null));
        await fixture.ExecuteOnActorAsync(() => requeriedRow.AttachmentActions.OpenCommand.ExecuteAsync(null));
        await fixture.ExecuteOnActorAsync(() => requeriedRow.AttachmentActions.RecoverCommand.ExecuteAsync(null));
        await fixture.ExecuteOnActorAsync(() => requeriedRow.UseInComposerCommand.ExecuteAsync(null));
        Assert.Empty(fixture.ListExportedAttachmentFiles());
        await fixture.OnActorAsync(() => Assert.Empty(vm.Composer.Attachments));
    }

    [Fact]
    public async Task L1077_recovery_effect_start_serializes_with_unsafe_ledger_saturation_and_close()
    {
        // 1. Unit-level TOCTOU & capacity/close ledger guarantees with zero row retention.
        var ledger = new FilesUnsafeContentBlockLedger();
        var mzBytes = new byte[] { 0x4D, 0x5A, 0x90, 0x00, 0x03, 0x00 };
        var mzHash = Convert.ToHexStringLower(SHA256.HashData(mzBytes));
        var mzMeta = new AttachmentMetadata("att-mz", "bad.exe", "application/octet-stream", mzBytes.Length, mzHash, "attachments/bad/content.blob");

        var initialStart = ledger.TryAdmitRecoveryStart(mzMeta);
        Assert.True(initialStart.IsAdmitted);
        Assert.Equal(FilesUnsafeContentBlockLedger.Decision.NoKnownBlock, initialStart.State);

        // Concurrent/in-flight Preview blocks the exact key -> subsequent Recovery start admission MUST refuse!
        var inspectBlocked = ledger.InspectVerifiedBytes(mzMeta, mzBytes);
        Assert.Equal(FilesUnsafeContentBlockLedger.Decision.Blocked, inspectBlocked.State);

        var afterBlockStart = ledger.TryAdmitRecoveryStart(mzMeta);
        Assert.False(afterBlockStart.IsAdmitted);
        Assert.Equal(FilesUnsafeContentBlockLedger.Decision.Blocked, afterBlockStart.State);
        Assert.Contains("BlockExecutableContent", afterBlockStart.CurrentInspectionDetail, StringComparison.Ordinal);

        // Clean attachment starts cleanly while below 4096 keys.
        var cleanBytes = Encoding.UTF8.GetBytes("clean-attachment-body");
        var cleanMeta = new AttachmentMetadata(
            "att-clean",
            "clean.txt",
            "text/plain",
            cleanBytes.Length,
            Convert.ToHexStringLower(SHA256.HashData(cleanBytes)),
            "attachments/clean/content.blob");
        var cleanInspect = ledger.InspectVerifiedBytes(cleanMeta, cleanBytes);
        Assert.Equal(FilesUnsafeContentBlockLedger.Decision.VerifiedAllowed, cleanInspect.State);
        Assert.True(ledger.TryAdmitInspectedEffect(cleanMeta, cleanBytes, cleanInspect).IsAdmitted);

        // Saturate 4096 blocked keys -> 4097th triggers HeldSaturated fail-closed across both inspected and recovery starts.
        for (var i = 0; i < FilesUnsafeContentBlockLedger.MaximumBlockedContentKeys - 1; i++)
        {
            var buf = new byte[12];
            buf[0] = 0x4D;
            buf[1] = 0x5A;
            BitConverter.TryWriteBytes(buf.AsSpan(2), i + 1);
            var itemMeta = new AttachmentMetadata(
                $"sat-{i}",
                $"sat-{i}.exe",
                "application/octet-stream",
                buf.Length,
                Convert.ToHexStringLower(SHA256.HashData(buf)),
                $"attachments/sat-{i}/content.blob");
            Assert.Equal(FilesUnsafeContentBlockLedger.Decision.Blocked, ledger.InspectVerifiedBytes(itemMeta, buf).State);
        }

        var overflowBuf = new byte[] { 0x4D, 0x5A, 0xFF, 0xEE, 0xDD, 0xCC };
        var overflowMeta = new AttachmentMetadata(
            "sat-overflow",
            "overflow.exe",
            "application/octet-stream",
            overflowBuf.Length,
            Convert.ToHexStringLower(SHA256.HashData(overflowBuf)),
            "attachments/sat-over/content.blob");
        Assert.Equal(FilesUnsafeContentBlockLedger.Decision.HeldSaturated, ledger.InspectVerifiedBytes(overflowMeta, overflowBuf).State);
        var saturatedRecovery = ledger.TryAdmitRecoveryStart(cleanMeta);
        Assert.False(saturatedRecovery.IsAdmitted);
        Assert.Equal(FilesUnsafeContentBlockLedger.Decision.HeldSaturated, saturatedRecovery.State);
        Assert.False(ledger.TryAdmitInspectedEffect(cleanMeta, cleanBytes, cleanInspect).IsAdmitted);

        ledger.Close();
        Assert.Equal(FilesUnsafeContentBlockLedger.Decision.HeldClosed, ledger.TryAdmitRecoveryStart(cleanMeta).State);

        // 2. END ViewModel check: Missing-blob verified attachment reaches missing branch; if key becomes blocked
        // during second confirmation step, zero provider sync is started and blocked headline is published!
        await using var fixture = await FilesOwnershipEndFixture.CreateAsync(
            seedExecAttachment: true,
            deleteExecBlobAfterSeed: true,
            seedDuplicateIntactExecAttachment: true);
        var vm = fixture.ViewModel;
        await fixture.OpenFilesAndSearchAsync();
        var row = await fixture.OnActorAsync(() =>
            Assert.Single(vm.AttachmentMemoryItems, r => r.Name == "payload.bin"));
        var copyRow = await fixture.OnActorAsync(() =>
            Assert.Single(vm.AttachmentMemoryItems, r => r.Name == "payload-copy.bin"));

        // Click 1: Arm Recovery confirmation while payload.bin blob is missing on disk.
        await fixture.ExecuteOnActorAsync(() => row.AttachmentActions.RecoverCommand.ExecuteAsync(null));
        await fixture.OnActorAsync(() => Assert.True(row.AttachmentActions.IsRecoveryConfirmationArmed));

        // Preview on the intact duplicate payload-copy.bin inspects & blocks the MZ bytes in VM ledger before click 2 executes.
        await fixture.ExecuteOnActorAsync(() => copyRow.AttachmentActions.PreviewCommand.ExecuteAsync(null));
        await fixture.OnActorAsync(() => Assert.True(copyRow.AttachmentActions.IsContentBlocked));

        // Click 2 on payload.bin is blocked at the shared VM ledger / command lease boundary with zero original sync effects admitted!
        await fixture.OnActorAsync(() =>
        {
            Assert.False(row.AttachmentActions.CanRecover);
            Assert.False(row.AttachmentActions.RecoverCommand.CanExecute(null));
            Assert.False(row.AttachmentActions.CanPreview);
            Assert.False(row.AttachmentActions.CanSave);
            Assert.False(row.AttachmentActions.CanOpen);
            Assert.False(row.CanUseInComposer);
        });
        await fixture.ExecuteOnActorAsync(() => row.AttachmentActions.RecoverCommand.ExecuteAsync(null));
        Assert.Empty(vm.CaptureFilesOriginalSyncEffectReceipts());
    }

    [Fact]
    public async Task L1090_companion_switch_selection_disposal_and_ABA_revoke_old_row_and_native_capabilities()
    {
        await using var fixture = await FilesOwnershipEndFixture.CreateAsync(
            seedExecAttachment: false,
            useLiveUiDispatcher: true);
        var vm = fixture.ViewModel;
        var hostObservation = new object();
        await fixture.OnActorAsync(() => vm.ObserveFilesHostPresentation(hostObservation, () => true));
        try
        {
            await fixture.OpenFilesAndSearchAsync();
            await fixture.WaitUntilOnActorAsync(() => vm.CaptureNativeFilesFirstSnapshot() is not null);

            var (originalRow, nativeSnapshot) = await fixture.OnActorAsync(() =>
            {
                var r = Assert.Single(vm.AttachmentMemoryItems, x => x.Name == "clean-report.txt");
                var snap = vm.CaptureNativeFilesFirstSnapshot();
                Assert.NotNull(snap);
                Assert.True(r.AttachmentActions.CanPreview);
                return (r, snap!);
            });

            // A -> B -> A companion cycle even with identical search query revokes old row lease and old native snapshot.
            await fixture.OnActorAsync(() => vm.OpenContactsCompanionCommand.Execute(null));
            await fixture.WaitForCompanionLoadAsync();

            await fixture.OnActorAsync(() =>
            {
                Assert.False(originalRow.AttachmentActions.CanPreview);
                Assert.False(originalRow.AttachmentActions.CanSave);
                Assert.False(originalRow.AttachmentActions.CanRecover);
                Assert.False(originalRow.CanUseInComposer);
                Assert.False(originalRow.CanOpenSource);
                Assert.False(vm.IsNativeFilesFirstSnapshotCurrent(nativeSnapshot!));
            });

            await fixture.OpenFilesAndSearchAsync();
            var secondRow = await fixture.OnActorAsync(() =>
                Assert.Single(vm.AttachmentMemoryItems, r => r.Name == "clean-report.txt"));
            Assert.NotSame(originalRow, secondRow);

            await fixture.OnActorAsync(() =>
            {
                // Old retained row & old native snapshot remain permanently revoked after A -> B -> A.
                Assert.False(originalRow.AttachmentActions.CanPreview);
                Assert.False(vm.IsNativeFilesFirstSnapshotCurrent(nativeSnapshot!));
                Assert.False(vm.TryRunCapturedNativeFilesFirstAction(
                    nativeSnapshot!,
                    MainWindowViewModel.NativeFilesFirstAction.Preview,
                    static () => true,
                    static () => true));
                Assert.True(secondRow.AttachmentActions.CanPreview);
            });
        }
        finally
        {
            await fixture.OnActorAsync(() => vm.RetireFilesHostPresentation(hostObservation));
        }
    }

    private sealed class FilesOwnershipEndFixture : IAsyncDisposable
    {
        private readonly string rootDirectory;
        private readonly ServiceProvider services;
        private readonly StatusPresentationHeadlessActor? actor;
        private readonly bool useLiveUiDispatcher;

        private FilesOwnershipEndFixture(
            string rootDirectory,
            ServiceProvider services,
            StatusPresentationHeadlessActor? actor,
            bool useLiveUiDispatcher,
            MainWindowViewModel viewModel,
            SqliteLocalMailStore store)
        {
            this.rootDirectory = rootDirectory;
            this.services = services;
            this.actor = actor;
            this.useLiveUiDispatcher = useLiveUiDispatcher;
            ViewModel = viewModel;
            Store = store;
        }

        public MainWindowViewModel ViewModel { get; }
        public SqliteLocalMailStore Store { get; }

        public static async Task<FilesOwnershipEndFixture> CreateAsync(
            bool seedExecAttachment,
            bool deleteExecBlobAfterSeed = false,
            bool seedDuplicateIntactExecAttachment = false,
            bool useLiveUiDispatcher = false)
        {
            var root = Path.Combine(Path.GetTempPath(), $"tapal-w20-files-end-{Guid.NewGuid():N}");
            Directory.CreateDirectory(root);
            var platform = new LocalDevelopmentPlatformServices(root, false, false);
            StatusPresentationHeadlessActor? actor = null;
            ServiceProvider services;
            if (useLiveUiDispatcher)
            {
                TestLiveUiDispatcher.EnsureInitialized();
                services = await TestLiveUiDispatcher.InvokeAsync(() =>
                    AppCompositionRoot.Build(
                        root,
                        prefersReducedMotion: false,
                        prefersDarkTheme: false,
                        platformServices: platform,
                        liveUiPresentationActor: true));
            }
            else
            {
                actor = new StatusPresentationHeadlessActor();
                services = await ExecuteOnActorAsync(actor, () =>
                    AppCompositionRoot.Build(
                        root,
                        prefersReducedMotion: false,
                        prefersDarkTheme: false,
                        platformServices: platform,
                        liveUiPresentationActor: false,
                        headlessPresentationActor: actor.Binding,
                        mcpPresentationHost: actor));
            }
            await services.GetRequiredService<OnboardingStateStore>().SaveAsync(
                new PersistedOnboardingState(
                    OnboardingStateStore.CurrentSchemaVersion,
                    "completed",
                    [],
                    [],
                    DateTimeOffset.UtcNow,
                    PersistedPrivacyChoices.Defaults),
                CancellationToken.None);
            var store = (SqliteLocalMailStore)services.GetRequiredService<ILocalMailStore>();
            await store.InitializeAsync(CancellationToken.None);

            var config = services.GetRequiredService<AccountConfigurationStore>();
            await using var owner = await config.AcquireAccountSyncLeaseAsync("acct-w20-files", CancellationToken.None);
            var draft = new StoredImapSmtpAccount(
                AccountId: "acct-w20-files",
                DisplayName: "Files Owner",
                EmailAddress: "files@example.com",
                ProviderProfileId: "custom-imap-smtp",
                ImapHost: "imap.example.com",
                ImapPort: 993,
                ImapSecurity: MailTransportSecurity.SslTls,
                SmtpHost: "smtp.example.com",
                SmtpPort: 587,
                SmtpSecurity: MailTransportSecurity.StartTls,
                AuthenticationKind: MailAuthenticationKind.AppPassword,
                CredentialUserName: "files@example.com",
                SecretName: "secret-w20-files",
                MaxMessagesPerFolder: 250,
                DownloadBodies: true)
            {
                SpecialFolderBaseline = MailSpecialFolderViewPolicy.NewInstall
            };
            using var provisioning = await config.BeginImapProvisioningAsync(draft, owner, CancellationToken.None);
            var issued = provisioning.Account;
            await config.SaveAsync(issued, CancellationToken.None, owner);

            var inboxId = "acct-w20-files-inbox";
            await store.UpsertAccountAsync(
                new MailAccount(issued.AccountId, issued.DisplayName, issued.EmailAddress, MailProviderKind.ImapSmtp, true)
                {
                    AccountIncarnationId = issued.AccountIncarnationId
                },
                CancellationToken.None);
            await store.UpsertFoldersAsync(
                [new MailFolder(inboxId, issued.AccountId, "Inbox", WellKnownFolder.Inbox, "INBOX", 2, 2)],
                CancellationToken.None);

            await SeedMessageWithAttachmentAsync(
                store,
                issued.AccountId,
                inboxId,
                "msg-clean",
                "clean-report.txt",
                "text/plain",
                Encoding.UTF8.GetBytes("Clean verified reader & files text report."));

            if (seedExecAttachment)
            {
                var mzBytes = new byte[] { 0x4D, 0x5A, 0x90, 0x00, 0x03, 0x00, 0x11, 0x22 };
                var saved = await SeedMessageWithAttachmentAsync(
                    store,
                    issued.AccountId,
                    inboxId,
                    "msg-exec",
                    "payload.bin",
                    "application/octet-stream",
                    mzBytes);
                if (deleteExecBlobAfterSeed)
                {
                    var blobPath = Path.Combine(platform.Paths.DataDirectory, "blobs", saved.StorageKey);
                    if (File.Exists(blobPath)) File.Delete(blobPath);
                }
                if (seedDuplicateIntactExecAttachment)
                {
                    await SeedMessageWithAttachmentAsync(
                        store,
                        issued.AccountId,
                        inboxId,
                        "msg-exec-copy",
                        "payload-copy.bin",
                        "application/octet-stream",
                        mzBytes);
                }
            }

            MainWindowViewModel CreateViewModel() => new(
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
                config,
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
                statusPresentationActor: useLiveUiDispatcher
                    ? services.GetRequiredService<StatusPresentationActorBinding>()
                    : actor!.Binding,
                mcpPresentationHost: actor);

            MainWindowViewModel vm;
            if (useLiveUiDispatcher)
            {
                vm = await TestLiveUiDispatcher.InvokeAsync(CreateViewModel);
                await TestLiveUiDispatcher.InvokeAsync(async () =>
                {
                    await vm.InitializeAsync();
                    if (vm.IsFirstRunOnboardingActive)
                    {
                        await vm.SkipOnboardingCommand.ExecuteAsync(null);
                    }
                });
            }
            else
            {
                vm = await ExecuteOnActorAsync(actor!, CreateViewModel);
                var initTask = await ExecuteOnActorAsync(actor!, () => vm.InitializeAsync());
                await initTask;
                if (await ExecuteOnActorAsync(actor!, () => vm.IsFirstRunOnboardingActive))
                {
                    var skipTask = await ExecuteOnActorAsync(actor!, () => vm.SkipOnboardingCommand.ExecuteAsync(null));
                    await skipTask;
                }
            }

            return new FilesOwnershipEndFixture(root, services, actor, useLiveUiDispatcher, vm, store);
        }

        public async Task OpenMailAndSelectMessageAsync(string messageId)
        {
            await OnActorAsync(() => ViewModel.OpenMailWorkspaceCommand.Execute(null));
            await WaitUntilOnActorAsync(() => ViewModel.Messages.Any(m => m.Id == messageId));
            await OnActorAsync(() =>
            {
                ViewModel.SelectedMessage = ViewModel.Messages.Single(m => m.Id == messageId);
            });
            await WaitUntilOnActorAsync(() => ViewModel.SelectedMessageDetail?.MessageId == messageId);
        }

        public async Task OpenFilesAndSearchAsync()
        {
            await OnActorAsync(() => ViewModel.OpenFilesCompanionCommand.Execute(null));
            await WaitForCompanionLoadAsync();
            await ExecuteOnActorAsync(() => ViewModel.SearchAttachmentMemoryCommand.ExecuteAsync(null));
            await WaitUntilOnActorAsync(() => !ViewModel.IsFilesLoadingState);
        }

        public async Task WaitForCompanionLoadAsync()
        {
            if (useLiveUiDispatcher)
            {
                Task? waitTask = null;
                await TestLiveUiDispatcher.InvokeAsync(() =>
                {
                    waitTask = ViewModel.WaitForCompanionLoadAsync();
                    return true;
                });
                await waitTask!;
            }
            else
            {
                await await OnActorAsync(() => ViewModel.WaitForCompanionLoadAsync());
            }
        }

        public string[] ListExportedAttachmentFiles()
        {
            var exportDir = Path.Combine(
                services.GetRequiredService<IPlatformServices>().Paths.DataDirectory,
                "exports",
                "attachments");
            return Directory.Exists(exportDir)
                ? Directory.GetFiles(exportDir, "*", SearchOption.AllDirectories)
                : [];
        }

        public Task<T> OnActorAsync<T>(Func<T> action) =>
            useLiveUiDispatcher ? TestLiveUiDispatcher.InvokeAsync(action) : ExecuteOnActorAsync(actor!, action);
        public Task OnActorAsync(Action action) =>
            useLiveUiDispatcher
                ? TestLiveUiDispatcher.InvokeAsync(() => { action(); return true; })
                : ExecuteOnActorAsync(actor!, () => { action(); return true; });
        public async Task ExecuteOnActorAsync(Func<Task> action)
        {
            if (useLiveUiDispatcher)
            {
                Task? running = null;
                await TestLiveUiDispatcher.InvokeAsync(() =>
                {
                    running = action();
                    return true;
                });
                await running!;
            }
            else
            {
                var task = await ExecuteOnActorAsync(actor!, action);
                await task;
            }
        }

        public async Task WaitUntilOnActorAsync(Func<bool> predicate, TimeSpan? timeout = null)
        {
            var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(10));
            while (DateTime.UtcNow < deadline)
            {
                if (await OnActorAsync(predicate)) return;
                await Task.Delay(20);
            }
            Assert.True(await OnActorAsync(predicate), "Timed out waiting for Files UI condition.");
        }

        private static async Task<T> ExecuteOnActorAsync<T>(StatusPresentationHeadlessActor host, Func<T> action)
        {
            var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            var sub = host.TrySubmitNormal(() =>
            {
                try { tcs.SetResult(action()); }
                catch (Exception ex) { tcs.SetException(ex); }
            });
            Assert.Equal(StatusActorAdmission.Accepted, sub.Admission);
            await sub.Receipt!.Settlement;
            return await tcs.Task;
        }

        private static async Task<AttachmentMetadata> SeedMessageWithAttachmentAsync(
            SqliteLocalMailStore store,
            string accountId,
            string folderId,
            string messageId,
            string fileName,
            string contentType,
            byte[] payload)
        {
            await store.UpsertMessageAsync(
                new MailMessage(
                    new MailMessageSummary(
                        messageId,
                        accountId,
                        folderId,
                        "sender@example.com",
                        ["files@example.com"],
                        [],
                        $"Subject {messageId}",
                        $"Preview {messageId}",
                        DateTimeOffset.UtcNow.AddMinutes(-5),
                        IsRead: true,
                        IsFlagged: false,
                        HasAttachments: true,
                        ThreadId: $"thread-{messageId}",
                        ProviderMessageId: $"pid-{messageId}"),
                    $"Body {messageId}",
                    $"<p>Body {messageId}</p>",
                    [new MimePart("text/plain", null, 12, $"parts/{messageId}.txt")],
                    [],
                    false),
                $"raw/{messageId}.eml",
                CancellationToken.None);
            await store.SaveRawMimeAsync(
                messageId,
                new MemoryStream(Encoding.UTF8.GetBytes($"From: sender@example.com\r\nTo: files@example.com\r\nSubject: Subject {messageId}\r\n\r\nBody {messageId}\r\n")),
                CancellationToken.None);
            return await store.SaveAttachmentAsync(
                messageId,
                fileName,
                contentType,
                new MemoryStream(payload),
                CancellationToken.None);
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                if (useLiveUiDispatcher)
                {
                    await TestLiveUiDispatcher.InvokeAsync(() => ViewModel.DisposeAsync().AsTask());
                }
                else
                {
                    var t = await ExecuteOnActorAsync(actor!, () => ViewModel.DisposeAsync().AsTask());
                    await t;
                }
            }
            finally
            {
                await services.DisposeAsync();
                if (actor is not null)
                {
                    await actor.CloseAdmission();
                }
                try { if (Directory.Exists(rootDirectory)) Directory.Delete(rootDirectory, recursive: true); }
                catch { }
            }
        }
    }
}
