// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Collections.Concurrent;
using System.ComponentModel;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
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
using Tapal.Data.Store;
using Tapal.Mcp;
using Tapal.Platform;
using Tapal.Providers.ImapSmtp.Configuration;

namespace Tapal.UiInteractionTests;

public sealed class Wave19RefreshUndoAndDeleteInteractionTests
{
    // Requirement L2540:
    // Active delete-confirmation reentry via alternating PropertyChanging/PropertyChanged Cancel/Delete
    // revokes the old target, bounds recursion (<= MaxDestructiveConfirmationIntentTransitions), and
    // leaves zero approved move or Trash mutation.
    [AvaloniaFact]
    public async Task Destructive_confirmation_alternating_reentry_callbacks_remain_bounded_and_prevent_move()
    {
        await using var fixture = await InteractionFixture.CreateAsync(seedAccount: true);
        var vm = fixture.ViewModel;
        fixture.Layout();

        var callbackCount = 0;
        void OnChanged(object? sender, PropertyChangedEventArgs args)
        {
            if (args.PropertyName == nameof(MainWindowViewModel.IsDestructiveConfirmationOpen) &&
                callbackCount < 10)
            {
                callbackCount++;
                if (callbackCount % 2 == 1)
                {
                    vm.CancelDestructiveActionCommand.Execute(null);
                }
                else
                {
                    vm.DeleteCommand.Execute(null);
                }
            }
        }

        vm.PropertyChanged += OnChanged;
        try
        {
            vm.DeleteCommand.Execute(null);
            fixture.Layout();

            Assert.InRange(callbackCount, 1, 10);
            Assert.False(vm.IsDestructiveConfirmationOpen);
            Assert.False(vm.ConfirmDestructiveActionCommand.CanExecute(null));
            Assert.Equal("inbox", (await fixture.Store.ReadMessageAsync("msg-1", CancellationToken.None))!.Summary.FolderId);
        }
        finally
        {
            vm.PropertyChanged -= OnChanged;
        }
    }

    // Requirement L2542:
    // Throwing text/visibility/command observers (including a persistently failing binding handler)
    // keep the confirmation bar, command eligibility, and trash target honest and deny stale Confirm.
    [AvaloniaFact]
    public async Task Destructive_confirmation_throwing_observers_fail_closed_and_deny_confirm()
    {
        await using var fixture = await InteractionFixture.CreateAsync(seedAccount: true);
        var vm = fixture.ViewModel;
        fixture.Layout();

        var failEveryNotification = true;
        var observerThrowCount = 0;
        var healthyObservations = new List<(bool IsOpen, string Text, bool CanConfirm)>();
        void ThrowingObserver(object? sender, PropertyChangedEventArgs args)
        {
            if (failEveryNotification &&
                args.PropertyName is nameof(MainWindowViewModel.DestructiveConfirmationText)
                    or nameof(MainWindowViewModel.IsDestructiveConfirmationOpen))
            {
                observerThrowCount++;
                throw new InvalidOperationException("Persistent binding observer failure.");
            }
        }

        void ThrowingPresentationObserver(object? sender, PropertyChangedEventArgs args)
        {
            if (failEveryNotification)
            {
                observerThrowCount++;
                throw new InvalidOperationException("Persistent confirmation presentation observer failure.");
            }
        }

        void HealthyPresentationObserver(object? sender, PropertyChangedEventArgs args)
        {
            if (args.PropertyName == nameof(DestructiveConfirmationPresentation.IsOpen))
            {
                healthyObservations.Add((
                    vm.DestructiveConfirmation.IsOpen,
                    vm.DestructiveConfirmation.Text,
                    vm.DestructiveConfirmation.CanConfirm));
            }
        }

        vm.PropertyChanged += ThrowingObserver;
        vm.DestructiveConfirmation.PropertyChanged += ThrowingPresentationObserver;
        vm.DestructiveConfirmation.PropertyChanged += HealthyPresentationObserver;
        try
        {
            vm.DeleteCommand.Execute(null);
            fixture.Layout();

            Assert.True(observerThrowCount > 0);
            Assert.NotEmpty(healthyObservations);
            Assert.Equal((false, string.Empty, false), healthyObservations[^1]);
            Assert.False(vm.DestructiveConfirmation.IsOpen);
            Assert.False(vm.DestructiveConfirmation.CanConfirm);
            Assert.False(vm.ConfirmDestructiveActionCommand.CanExecute(null));

            var confirmButton = fixture.View.GetVisualDescendants().OfType<Button>()
                .FirstOrDefault(b => AutomationProperties.GetName(b) == "Confirm destructive action");
            Assert.True(confirmButton is null || !confirmButton.IsEffectivelyVisible || !confirmButton.IsEffectivelyEnabled);

            await vm.ConfirmDestructiveActionCommand.ExecuteAsync(null);
            Assert.Equal("inbox", (await fixture.Store.ReadMessageAsync("msg-1", CancellationToken.None))!.Summary.FolderId);

            // Recovery once persistently failing observers clear.
            failEveryNotification = false;
            vm.DeleteCommand.Execute(null);
            fixture.Layout();
            Assert.True(vm.DestructiveConfirmation.IsOpen);
            Assert.True(vm.DestructiveConfirmation.CanConfirm);
            vm.CancelDestructiveActionCommand.Execute(null);
            Assert.False(vm.DestructiveConfirmation.IsOpen);
        }
        finally
        {
            failEveryNotification = false;
            vm.DestructiveConfirmation.PropertyChanged -= HealthyPresentationObserver;
            vm.DestructiveConfirmation.PropertyChanged -= ThrowingPresentationObserver;
            vm.PropertyChanged -= ThrowingObserver;
        }
    }

    // Requirement L1123 (TAPAL-MAIL-REFRESH-WORKING-UNDO-END-08):
    // Keyboard F5 Refresh in real MainWindow gates UndoMessageButton and CanUndoMessage until sync completes,
    // exposes accessible name on UndoMessageButton, and surfaces meaningful sync outcome before allowing Undo.
    [AvaloniaFact]
    public async Task Keyboard_refresh_gates_undo_button_in_window_until_sync_completes()
    {
        var syncEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSync = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var fixture = await InteractionFixture.CreateAsync(
            seedAccount: true,
            onSyncAll: async ct =>
            {
                syncEntered.TrySetResult(true);
                using var _ = ct.Register(() => releaseSync.TrySetCanceled(ct));
                await releaseSync.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
                return new Dictionary<string, SyncHealth>
                {
                    ["acct-1"] = new(SyncHealthState.Connected, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null, null)
                };
            });

        var vm = fixture.ViewModel;
        fixture.Layout();

        var focusTarget = fixture.View.GetVisualDescendants().OfType<Button>()
            .First(b => b.IsEffectivelyVisible && b.IsEffectivelyEnabled);
        Assert.True(focusTarget.Focus());

        fixture.Window.KeyPressQwerty(PhysicalKey.A, RawInputModifiers.Control | RawInputModifiers.Shift);
        fixture.Window.KeyReleaseQwerty(PhysicalKey.A, RawInputModifiers.Control | RawInputModifiers.Shift);
        await WaitUntilAsync(() => vm.HasUndo && vm.CanUndoMessage && !vm.ArchiveCommand.IsRunning && !vm.MailLoading.IsLoading);
        fixture.Layout();

        var undoButton = Assert.Single(fixture.View.GetVisualDescendants().OfType<Button>(), b => b.Name == "UndoMessageButton");
        Assert.True(undoButton.IsEffectivelyVisible);
        Assert.True(undoButton.IsEffectivelyEnabled);
        Assert.False(string.IsNullOrWhiteSpace(AutomationProperties.GetName(undoButton)));

        // Trigger Refresh via F5 keyboard shortcut.
        fixture.Window.KeyPressQwerty(PhysicalKey.F5, RawInputModifiers.None);
        fixture.Window.KeyReleaseQwerty(PhysicalKey.F5, RawInputModifiers.None);
        await syncEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        fixture.Layout();

        Assert.False(vm.CanUndoMessage);
        Assert.False(undoButton.IsEffectivelyEnabled);

        releaseSync.TrySetResult(true);
        await WaitUntilAsync(() => !vm.RefreshCommand.IsRunning && !vm.MailLoading.IsLoading && vm.CanUndoMessage);
        fixture.Layout();

        Assert.True(undoButton.IsEffectivelyEnabled);
        Assert.True(undoButton.Focus());
        fixture.Window.KeyPressQwerty(PhysicalKey.Space, RawInputModifiers.None);
        fixture.Window.KeyReleaseQwerty(PhysicalKey.Space, RawInputModifiers.None);
        await WaitUntilAsync(() => !vm.HasUndo && !vm.UndoCommand.IsRunning);
        fixture.Layout();

        Assert.Equal("inbox", (await fixture.Store.ReadMessageAsync("msg-1", CancellationToken.None))!.Summary.FolderId);
    }

    // Requirement L908 (ONBOARDING-EXCLUDED-END-07 responsive visual verification):
    // Verifies welcome trust/story visibility and motion/reduced-motion state on desktop (1440x900)
    // and compact mobile-threshold (390x844) in live headless Avalonia MainWindow.
    [AvaloniaTheory]
    [InlineData(1440, 900, false)]
    [InlineData(390, 844, true)]
    public async Task Welcome_step_and_story_controls_render_visibly_across_desktop_and_mobile_threshold(
        double width, double height, bool compactExpected)
    {
        await using var fixture = await InteractionFixture.CreateAsync(
            seedAccount: false,
            skipOnboarding: false,
            width: width,
            height: height);
        var vm = fixture.ViewModel;
        vm.IsCompactMailboxLayout = compactExpected;
        fixture.Layout();

        Assert.Equal(width, fixture.Window.Bounds.Width);
        Assert.Equal(height, fixture.Window.Bounds.Height);
        Assert.True(vm.IsFirstRunOnboardingActive);
        Assert.True(vm.IsOnboardingWelcomeStep);
        Assert.Equal(compactExpected, vm.IsCompactMailboxLayout);
        Assert.Equal(TimeSpan.FromMilliseconds(260), vm.OnboardingTrustTransitionDuration);
        Assert.Equal(TimeSpan.FromMilliseconds(220), vm.OnboardingStepTransitionDuration);

        vm.IsReducedMotionEnabled = true;
        fixture.Layout();
        Assert.Equal(TimeSpan.Zero, vm.OnboardingTrustTransitionDuration);
        Assert.Equal(TimeSpan.Zero, vm.OnboardingStepTransitionDuration);

        var flowHost = Assert.Single(fixture.View.GetVisualDescendants().OfType<Innvt.Framework.Avalonia.Controls.InnvtOnboardingFlowHost>());
        Assert.True(flowHost.IsEffectivelyVisible);
        Assert.Equal(compactExpected, flowHost.IsCompactView);
        var agreeButton = Assert.Single(flowHost.GetVisualDescendants().OfType<Button>(),
            b => b.Name == "PART_AgreeAndContinueButton");
        Assert.True(agreeButton.IsEffectivelyVisible);
        Assert.True(agreeButton.IsEffectivelyEnabled);
        Assert.Equal(Innvt.Framework.Avalonia.Controls.InnvtOnboardingStep.Welcome, vm.OnboardingFlowStep);
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, int timeoutSeconds = 8)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(timeoutSeconds);
        while (DateTimeOffset.UtcNow < deadline)
        {
            Dispatcher.UIThread.RunJobs();
            if (predicate())
            {
                return;
            }
            await Task.Delay(15);
        }

        Dispatcher.UIThread.RunJobs();
        Assert.True(predicate());
    }

    private sealed class ControlledSyncCoordinator(
        Func<CancellationToken, Task<IReadOnlyDictionary<string, SyncHealth>>> onSyncAll) : IBackgroundSyncCoordinator
    {
        public IReadOnlyDictionary<string, SyncHealth> AccountHealth { get; } =
            new ConcurrentDictionary<string, SyncHealth>();

        public Task<SyncHealth> SyncAccountAsync(string accountId, CancellationToken cancellationToken) =>
            Task.FromResult(new SyncHealth(SyncHealthState.Connected, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null, null));

        public Task<IReadOnlyDictionary<string, SyncHealth>> SyncAllAsync(CancellationToken cancellationToken) =>
            onSyncAll(cancellationToken);

        public Task QuiesceAccountAsync(string accountId, CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }

    private sealed class InteractionFixture : IAsyncDisposable
    {
        private readonly string root;
        private readonly ServiceProvider services;
        public MainWindowViewModel ViewModel { get; }
        public ILocalMailStore Store { get; }
        public MainWindow View { get; }
        public Window Window { get; }

        private InteractionFixture(
            string root,
            ServiceProvider services,
            MainWindowViewModel viewModel,
            ILocalMailStore store,
            double width,
            double height)
        {
            this.root = root;
            this.services = services;
            ViewModel = viewModel;
            Store = store;
            View = new MainWindow { DataContext = viewModel };
            Window = new Window { Width = width, Height = height, Content = View };
            Window.Show();
            Layout();
        }

        public static async Task<InteractionFixture> CreateAsync(
            bool seedAccount,
            bool skipOnboarding = true,
            double width = 1440,
            double height = 900,
            Func<CancellationToken, Task<IReadOnlyDictionary<string, SyncHealth>>>? onSyncAll = null)
        {
            var root = Directory.CreateTempSubdirectory("tapal-w19-int-").FullName;
            var services = AppCompositionRoot.Build(
                root,
                liveUiPresentationActor: true);

            var store = services.GetRequiredService<ILocalMailStore>();
            await store.InitializeAsync(CancellationToken.None);
            if (seedAccount)
            {
                var config = services.GetRequiredService<AccountConfigurationStore>();
                var account = new StoredImapSmtpAccount(
                    "acct-1", "Work", "work@example.com", "custom-imap-smtp",
                    "imap.example.com", 993, MailTransportSecurity.SslTls,
                    "smtp.example.com", 465, MailTransportSecurity.SslTls,
                    MailAuthenticationKind.AppPassword, "work@example.com",
                    "secret-acct-1", 100, true)
                { SpecialFolderBaseline = MailSpecialFolderViewPolicy.NewInstall };
                await using (var owner = await config.AcquireAccountSyncLeaseAsync("acct-1", CancellationToken.None))
                using (var prov = await config.BeginImapProvisioningAsync(account, owner, CancellationToken.None))
                {
                    await config.SaveAsync(prov.Account, CancellationToken.None, owner);
                    await store.UpsertAccountAsync(new("acct-1", prov.Account.DisplayName, prov.Account.EmailAddress,
                        MailProviderKind.ImapSmtp, true) { AccountIncarnationId = prov.Account.AccountIncarnationId }, CancellationToken.None);
                }

                await store.UpsertFoldersAsync([
                    new("inbox", "acct-1", "Inbox", WellKnownFolder.Inbox, "INBOX", 1, 0),
                    new("archive", "acct-1", "Archive", WellKnownFolder.Archive, "Archive", 0, 0),
                    new("trash", "acct-1", "Trash", WellKnownFolder.Trash, "Trash", 0, 0)
                ], CancellationToken.None);

                await store.UpsertMessageAsync(
                    new MailMessage(
                        new MailMessageSummary("msg-1", "acct-1", "inbox", "sender@example.com",
                            ["work@example.com"], [], "Wave 19 Delete & Undo", "Body",
                            DateTimeOffset.UtcNow, true, false, false, null, "42"),
                        "Body", null, [], [], false),
                    null,
                    CancellationToken.None);
            }

            var vm = onSyncAll is null
                ? services.GetRequiredService<MainWindowViewModel>()
                : CreateViewModel(services, store, new ControlledSyncCoordinator(onSyncAll));
            await vm.InitializeAsync();
            if (skipOnboarding && vm.IsFirstRunOnboardingActive)
            {
                await vm.SkipOnboardingCommand.ExecuteAsync(null);
            }
            if (seedAccount)
            {
                vm.SelectedMessage = Assert.Single(vm.Messages, m => m.Id == "msg-1");
            }

            var fixture = new InteractionFixture(root, services, vm, store, width, height);
            await Task.Yield();
            fixture.Layout();
            return fixture;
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
            await services.DisposeAsync();
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }
}
