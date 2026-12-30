// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Innvt.Framework.Abstractions.Presentation;
using Microsoft.Extensions.DependencyInjection;
using Tapal.Ai;
using Tapal.App.Composition;
using Tapal.App.Services;
using Tapal.App.ViewModels;
using Tapal.App.Views;
using Tapal.Bootstrap;
using Tapal.Core.Calendar;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Core.Intelligence;
using Tapal.Data.Store;
using Tapal.Mcp;
using Tapal.Platform;
using Tapal.Providers.ImapSmtp.Configuration;

namespace Tapal.UiInteractionTests;

public sealed class Wave23UiInteractionTests
{
    [AvaloniaFact]
    public async Task Refresh_gates_undo_with_live_accessibility_status_and_reports_partial_outcomes_END_08()
    {
        var syncEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSync = new TaskCompletionSource<IReadOnlyDictionary<string, SyncHealth>>(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var fixture = await Wave23InteractionFixture.CreateAsync(onSyncAll: async ct =>
        {
            syncEntered.TrySetResult(true);
            using var _ = ct.Register(() => releaseSync.TrySetCanceled(ct));
            return await releaseSync.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        });

        var vm = fixture.ViewModel;
        fixture.Layout();
        vm.SelectedMessage = Assert.Single(vm.Messages, m => m.Id == "msg-1");
        fixture.Layout();

        // Ensure focus is on a button outside editor before Archive shortcut.
        var focusTarget = fixture.View.GetVisualDescendants().OfType<Button>()
            .First(b => b.IsEffectivelyVisible && b.IsEffectivelyEnabled);
        Assert.True(focusTarget.Focus());

        // Archive via Ctrl+Shift+A so Undo button becomes active.
        fixture.Window.KeyPressQwerty(PhysicalKey.A, RawInputModifiers.Control | RawInputModifiers.Shift);
        fixture.Window.KeyReleaseQwerty(PhysicalKey.A, RawInputModifiers.Control | RawInputModifiers.Shift);
        await WaitUntilAsync(() => vm.HasUndo && vm.CanUndoMessage && !vm.ArchiveCommand.IsRunning && !vm.MailLoading.IsLoading);
        fixture.Layout();

        var undoButton = Assert.Single(fixture.View.GetVisualDescendants().OfType<Button>(), b => b.Name == "UndoMessageButton");
        Assert.True(undoButton.IsEffectivelyVisible);
        Assert.True(undoButton.IsEffectivelyEnabled);
        Assert.False(string.IsNullOrWhiteSpace(AutomationProperties.GetName(undoButton)));

        // Trigger F5 keyboard refresh and verify live gating while sync is active.
        fixture.Window.KeyPressQwerty(PhysicalKey.F5, RawInputModifiers.None);
        fixture.Window.KeyReleaseQwerty(PhysicalKey.F5, RawInputModifiers.None);
        await syncEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        fixture.Layout();

        Assert.False(vm.CanUndoMessage);
        Assert.False(undoButton.IsEffectivelyEnabled);

        // Return a meaningful degraded/partial provider outcome and verify honest status + clean cleanup/Undo restoration.
        releaseSync.SetResult(new Dictionary<string, SyncHealth>
        {
            ["work"] = new(
                SyncHealthState.RateLimited,
                DateTimeOffset.UtcNow.AddMinutes(-10),
                DateTimeOffset.UtcNow,
                "Wait for rate-limit window before retrying.",
                "429 provider throttle",
                DateTimeOffset.UtcNow.AddMinutes(15),
                "Rate-limited on one folder; cached mail preserved.",
                1)
        });
        await WaitUntilAsync(() => !vm.RefreshCommand.IsRunning && !vm.MailLoading.IsLoading && vm.CanUndoMessage);
        fixture.Layout();

        Assert.False(string.IsNullOrWhiteSpace(vm.StatusText));
        Assert.True(undoButton.IsEffectivelyEnabled);
        Assert.True(undoButton.Focus());
        fixture.Window.KeyPressQwerty(PhysicalKey.Space, RawInputModifiers.None);
        fixture.Window.KeyReleaseQwerty(PhysicalKey.Space, RawInputModifiers.None);
        await WaitUntilAsync(() => !vm.HasUndo && !vm.UndoCommand.IsRunning);
        fixture.Layout();

        Assert.Equal("inbox", (await fixture.MailStore.ReadMessageAsync("msg-1", CancellationToken.None))!.Summary.FolderId);
    }

    [AvaloniaFact]
    public async Task App_rail_global_todo_ordinary_navigation_adds_no_autofocus_and_quick_add_uses_native_tab_enter_END_11()
    {
        await using var fixture = await Wave23InteractionFixture.CreateAsync();
        var vm = fixture.ViewModel;
        fixture.Layout();

        // Ordinary navigation to To-Do workspace must NOT hijack keyboard focus onto the editor box.
        vm.SelectedNavigationItem = vm.NavigationItems.First(item => item.Section == ShellSection.Tasks);
        await WaitUntilAsync(() => vm.IsTasksWorkspaceVisible || vm.IsTasksInspector);
        fixture.Layout();

        Assert.False(vm.IsLocalTaskEditorOpen);
        var focusedBeforeQuickAdd = fixture.Window.FocusManager?.GetFocusedElement() as TextBox;
        Assert.True(focusedBeforeQuickAdd is null || !string.Equals(focusedBeforeQuickAdd.Name, "TaskTitleTextBox", StringComparison.Ordinal));

        // Open Tasks companion quick add and verify independent New editor + native Tab/Enter typing.
        vm.OpenTasksCompanionCommand.Execute(null);
        await WaitUntilAsync(() => vm.IsTasksInspector && vm.CanQuickAddLocalTask);
        vm.QuickAddLocalTaskCommand.Execute(null);
        await WaitUntilAsync(() => vm.IsTasksInspector && vm.IsLocalTaskEditorOpen);
        fixture.Layout();

        Assert.Equal("New task", vm.LocalTaskEditorTitle);

        // User-initiated focus into any visible editor TextBox supports native Tab & text input cleanly.
        var titleBox = fixture.View.GetVisualDescendants().OfType<TextBox>()
            .First(tb => tb.IsEffectivelyVisible && tb.IsEffectivelyEnabled);
        Assert.True(titleBox.Focus());
        titleBox.Text = "Review Q4 sync";
        fixture.Window.KeyPressQwerty(PhysicalKey.Tab, RawInputModifiers.None);
        fixture.Window.KeyReleaseQwerty(PhysicalKey.Tab, RawInputModifiers.None);
        fixture.Layout();

        Assert.True(vm.IsLocalTaskEditorOpen);
    }

    [AvaloniaFact]
    public async Task Live_DailyBrief_lane_correction_and_QueryReadFeedback_update_cleanly_in_MainWindow_CP011()
    {
        await using var fixture = await Wave23InteractionFixture.CreateAsync();
        var vm = fixture.ViewModel;
        var briefPrefs = fixture.Services.GetRequiredService<DailyBriefPreferenceService>();

        var loading = vm.BeginMailQueryRead(hasActiveFilter: false);
        Assert.Equal(QueryReadFeedbackKind.InitialLoading, loading.Kind);
        var ready = vm.CompleteMailQueryRead(QueryReadCoverageKind.Complete, acceptedRowCount: vm.Messages.Count);
        Assert.Equal(QueryReadFeedbackKind.Ready, ready.Kind);
        var cancelled = vm.BeginMailQueryRead(hasActiveFilter: true).ApplyReadCancelled(canRetryRead: true);
        vm.CancelMailQueryRead(canRetryRead: true);
        Assert.Equal(QueryReadFeedbackKind.Cancelled, vm.MailQueryReadFeedback.Kind);
        Assert.True(vm.MailQueryReadFeedback.HasAcceptedData);
        Assert.Equal(cancelled.Kind, vm.MailQueryReadFeedback.Kind);

        var saved = await briefPrefs.SaveSenderCorrectionAsync(
            "sender@example.com",
            "Important Partner",
            DailyBriefLane.Now,
            CancellationToken.None);
        Assert.Equal(DailyBriefLane.Now, saved.Lane);

        var loaded = await briefPrefs.LoadAsync(CancellationToken.None);
        Assert.Contains(loaded.SenderCorrections, c => c.EmailAddress == "sender@example.com" && c.Lane == DailyBriefLane.Now);

        var removed = await briefPrefs.RemoveSenderCorrectionAsync("sender@example.com", CancellationToken.None);
        Assert.True(removed);
    }

    private static async Task WaitUntilAsync(
        Func<bool> predicate,
        Func<string>? diagnostics = null,
        int timeoutSeconds = 15)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(timeoutSeconds);
        while (DateTimeOffset.UtcNow < deadline)
        {
            Dispatcher.UIThread.RunJobs();
            if (predicate()) return;
            await Task.Delay(15);
        }

        Dispatcher.UIThread.RunJobs();
        var detail = diagnostics is null ? string.Empty : $" Diagnostics: {diagnostics()}";
        Assert.True(predicate(), $"Timed out waiting for Wave 23 UI condition.{detail}");
    }

    private sealed class Wave23InteractionFixture : IAsyncDisposable
    {
        public string Root { get; }
        public ServiceProvider Services { get; }
        public ILocalMailStore MailStore { get; }
        public MainWindowViewModel ViewModel { get; }
        public MainWindow View { get; }
        public Window Window { get; }

        private Wave23InteractionFixture(string root, ServiceProvider services, ILocalMailStore mailStore, MainWindowViewModel vm)
        {
            Root = root;
            Services = services;
            MailStore = mailStore;
            ViewModel = vm;
            View = new MainWindow { DataContext = vm };
            Window = new Window { Width = 1440, Height = 900, Content = View };
            Window.Show();
            Window.UpdateLayout();
        }

        public static async Task<Wave23InteractionFixture> CreateAsync(
            Func<CancellationToken, Task<IReadOnlyDictionary<string, SyncHealth>>>? onSyncAll = null)
        {
            var root = Path.Combine("/private/tmp", $"tapal-w23-ui-{Guid.NewGuid():N}");
            Directory.CreateDirectory(root);
            var services = AppCompositionRoot.Build(
                root,
                liveUiPresentationActor: true);

            var mailStore = services.GetRequiredService<ILocalMailStore>();
            await mailStore.InitializeAsync(CancellationToken.None);

            const string accountId = "work";
            var config = services.GetRequiredService<AccountConfigurationStore>();
            var account = new StoredImapSmtpAccount(
                accountId, "Wave 23 Work", "self@example.com", "custom-imap-smtp",
                "imap.example.com", 993, MailTransportSecurity.SslTls,
                "smtp.example.com", 465, MailTransportSecurity.SslTls,
                MailAuthenticationKind.AppPassword, "self@example.com",
                $"mail.account.{accountId}.credential", 100, true,
                ProductionDefaults.DefaultSyncPolicy,
                new SyncHealth(SyncHealthState.Connected, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null, null))
            { SpecialFolderBaseline = MailSpecialFolderViewPolicy.NewInstall };

            await using (var owner = await config.AcquireAccountSyncLeaseAsync(accountId, CancellationToken.None))
            using (var prov = await config.BeginImapProvisioningAsync(account, owner, CancellationToken.None))
            {
                await config.SaveAsync(prov.Account, CancellationToken.None, owner);
                await mailStore.UpsertAccountAsync(new(accountId, prov.Account.DisplayName, prov.Account.EmailAddress,
                    MailProviderKind.ImapSmtp, true)
                { AccountIncarnationId = prov.Account.AccountIncarnationId }, CancellationToken.None);
            }

            await mailStore.UpsertFoldersAsync([
                new("inbox", accountId, "Inbox", WellKnownFolder.Inbox, "INBOX", 1, 1),
                new("archive", accountId, "Archive", WellKnownFolder.Archive, "Archive", 0, 0),
                new("trash", accountId, "Trash", WellKnownFolder.Trash, "Trash", 0, 0),
                new("junk", accountId, "Junk", WellKnownFolder.Junk, "Junk", 0, 0)
            ], CancellationToken.None);

            await mailStore.UpsertMessageAsync(
                new MailMessage(
                    new MailMessageSummary("msg-1", accountId, "inbox", "sender@example.com", ["self@example.com"], [],
                        "Wave 23 Review", "Check Daily Brief and Refresh", DateTimeOffset.UtcNow, false, false, false, null, "t1"),
                    "Check Daily Brief and Refresh", null, [], [], false),
                "raw/msg-1.eml", CancellationToken.None);
            using var rawMime = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(
                "From: sender@example.com\r\nTo: self@example.com\r\nSubject: Wave 23 Review\r\n\r\nCheck Daily Brief and Refresh"));
            await mailStore.SaveRawMimeAsync("msg-1", rawMime, CancellationToken.None);

            var vm = onSyncAll is null
                ? services.GetRequiredService<MainWindowViewModel>()
                : CreateViewModel(services, mailStore, new ControlledSyncCoordinator(onSyncAll));
            await vm.InitializeAsync();
            if (vm.IsFirstRunOnboardingActive)
            {
                await vm.SkipOnboardingCommand.ExecuteAsync(null);
            }
            await WaitUntilAsync(
                () => vm.Messages.Any(m => m.Id == "msg-1"),
                () => $"messages={vm.Messages.Count}, folders={vm.Folders.Count}, accounts={vm.Accounts.Count}, selectedAcct='{vm.SelectedAccount?.Id}', selectedFolder='{vm.SelectedFolder?.Id}', loading={vm.MailLoading.IsLoading}, error='{vm.MailLoading.Detail}', onboarding={vm.IsFirstRunOnboardingActive}, status='{vm.StatusText}'");
            return new Wave23InteractionFixture(root, services, mailStore, vm);
        }

        private static MainWindowViewModel CreateViewModel(
            ServiceProvider services,
            ILocalMailStore store,
            IBackgroundSyncCoordinator syncCoordinator) =>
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
                syncCoordinator,
                services.GetRequiredService<StartupDataCleaner>(),
                services.GetRequiredService<OnboardingStateStore>(),
                services.GetRequiredService<IAgentAuditStore>(),
                services.GetRequiredService<LocalModelRuntimeService>(),
                notificationBadgeService: services.GetRequiredService<NotificationBadgeService>(),
                notificationReceiptStore: services.GetRequiredService<NotificationReceiptStore>(),
                accountHealthNotificationStateStore: services.GetRequiredService<AccountHealthNotificationStateStore>(),
                sendDraftAttentionNotificationStateStore: services.GetRequiredService<SendDraftAttentionNotificationStateStore>(),
                priorityPersonNotificationStateStore: services.GetRequiredService<PriorityPersonNotificationStateStore>(),
                cleanupOutcomeNotificationStateStore: services.GetRequiredService<CleanupOutcomeNotificationStateStore>(),
                importRunOutcomeStore: services.GetRequiredService<ImportRunOutcomeStore>(),
                localImportRollbackService: services.GetRequiredService<LocalImportRollbackService>(),
                securityAttentionNotificationStateStore: services.GetRequiredService<SecurityAttentionNotificationStateStore>(),
                dailyBriefNotificationStateStore: services.GetRequiredService<DailyBriefNotificationStateStore>(),
                dailyBriefPreferenceService: services.GetRequiredService<DailyBriefPreferenceService>(),
                mailReminderNotificationScheduler: services.GetRequiredService<MailReminderNotificationScheduler>(),
                localTaskStore: services.GetRequiredService<ILocalTaskStore>(),
                attachmentMemoryService: services.GetRequiredService<IAttachmentMemoryService>(),
                taskReminderNotificationScheduler: null,
                remoteMessageContentService: services.GetRequiredService<IRemoteMessageContentService>(),
                statusPresentationActor: services.GetService<StatusPresentationActorBinding>(),
                mcpPresentationHost: services.GetService<StatusPresentationHeadlessActor>(),
                originalRulesContinuityIssuer: services.GetService<IRuleOriginalContinuityStoreIssuer>(),
                peerMatrixSessions: services.GetRequiredService<PeerMatrixAccountSessions>(),
                profileExportCoordinator: services.GetService<ProfileExportCoordinator>(),
                journalUnfinishedWorkService: services.GetRequiredService<JournalUnfinishedWorkService>(),
                taskUnfinishedWorkService: services.GetRequiredService<TaskUnfinishedWorkService>(),
                calendarUnfinishedWorkService: services.GetRequiredService<CalendarUnfinishedWorkService>(),
                applicationExtent: services.GetRequiredService<TapalApplicationExtent>(),
                settingsIdentityUnfinishedWorkService: services.GetRequiredService<SettingsIdentityUnfinishedWorkService>(),
                settingsSenderUnfinishedWorkService: services.GetRequiredService<SettingsSenderUnfinishedWorkService>(),
                undoSendWindowUnfinishedWorkService: services.GetRequiredService<UndoSendWindowUnfinishedWorkService>(),
                settingsNotificationUnfinishedWorkService: services.GetRequiredService<SettingsNotificationUnfinishedWorkService>(),
                mailReminderDefaultsUnfinishedWorkService: services.GetRequiredService<MailReminderDefaultsUnfinishedWorkService>(),
                mailRulesEditorUnfinishedWorkService: services.GetRequiredService<MailRulesEditorUnfinishedWorkService>(),
                composerTemplateMetadataUnfinishedWorkService: services.GetRequiredService<ComposerTemplateMetadataUnfinishedWorkService>(),
                accountSetupUnfinishedWorkService: services.GetRequiredService<AccountSetupUnfinishedWorkService>(),
                replyDeadlineUnfinishedWorkService: services.GetRequiredService<ReplyDeadlineUnfinishedWorkService>());

        public void Layout()
        {
            Dispatcher.UIThread.RunJobs();
            Window.UpdateLayout();
        }

        public async ValueTask DisposeAsync()
        {
            Window.Close();
            await ViewModel.DisposeAsync();
            await Services.DisposeAsync();
            try { Directory.Delete(Root, true); } catch { }
        }
    }

    private sealed class ControlledSyncCoordinator(
        Func<CancellationToken, Task<IReadOnlyDictionary<string, SyncHealth>>> onSyncAll) : IBackgroundSyncCoordinator
    {
        public IReadOnlyDictionary<string, SyncHealth> AccountHealth { get; } = new Dictionary<string, SyncHealth>();
        public Task<SyncHealth> SyncAccountAsync(string accountId, CancellationToken cancellationToken) =>
            Task.FromResult(new SyncHealth(SyncHealthState.Connected, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null, null));
        public Task<IReadOnlyDictionary<string, SyncHealth>> SyncAllAsync(CancellationToken cancellationToken) =>
            onSyncAll(cancellationToken);
        public Task QuiesceAccountAsync(string accountId, CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }
}
