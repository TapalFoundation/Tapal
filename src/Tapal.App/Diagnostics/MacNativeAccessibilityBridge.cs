using System.Runtime.InteropServices;
using System.ComponentModel;
using System.Collections.Specialized;
using Avalonia.Threading;
using Tapal.App.ViewModels;
using Tapal.Core.Domain;

namespace Tapal.App.Diagnostics;

internal static partial class MacNativeAccessibilityBridge
{
    private static readonly AccessibilityActionCallback AccessibilityActionHandler = OnNativeAccessibilityAction;
    private static readonly object AccessibilityRefreshGate = new();
    private static WeakReference<MainWindowViewModel>? viewModelReference;
    private static MainWindowViewModel? subscribedViewModel;
    private static OnboardingViewModel? subscribedOnboarding;
    private static ComposeDraftViewModel? subscribedComposer;
    private static bool accessibilityRefreshQueued;
    private static string queuedAccessibilityRefreshStage = "Accessibility state changed";
    private static (
        bool Visible,
        bool HasUnread,
        bool HasAttachmentPreview,
        bool HasPriorityItem,
        bool CorrectionEditorOpen,
        bool CanSaveCorrection,
        bool CanUndoCorrection)? lastDailyMailAccessibilityState;
    private const int MailboxFilterInboxMask = 1 << 0;
    private const int MailboxFilterSentMask = 1 << 1;
    private const int MailboxFilterDraftsMask = 1 << 2;
    private const int MailboxFilterArchiveMask = 1 << 3;
    private const int MailboxFilterJunkMask = 1 << 4;
    private const int MailboxFilterTrashMask = 1 << 5;
    private const string WelcomeSampleMailActionId = "welcome-sample-mail";
    private const string HomeSampleMailActionId = "home-sample-mail";
    // Native patch action ids above route through MainWindowViewModel.TryRunNativeAccessibilityAction
    // to OpenSampleMailboxFromWelcomeAsync and OpenSampleMailboxAsync.

    public static void TryInstallForStartupTrace(string stage, MainWindowViewModel? viewModel = null)
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        if (viewModel is not null)
        {
            RegisterViewModel(viewModel);
        }

        try
        {
            var windowCount = TapalInstallAvaloniaNativeAccessibilityBridge();
            TryRegisterActionCallback(stage);
            TryUpdateOnboardingAccessibilityState(stage);
            AppStartupTrace.Write($"{stage}: native accessibility bridge installed; visible NSWindow count={windowCount}.");
        }
        catch (DllNotFoundException exception)
        {
            AppStartupTrace.Write($"{stage}: native accessibility bridge unavailable: {exception.GetType().Name}.");
        }
        catch (EntryPointNotFoundException exception)
        {
            AppStartupTrace.Write($"{stage}: native accessibility bridge entry point unavailable: {exception.GetType().Name}.");
        }
        catch (Exception exception)
        {
            AppStartupTrace.WriteException($"{stage}: native accessibility bridge failed", exception);
        }
    }

    public static void TryRefreshForCurrentViewModel(string stage)
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        QueueAccessibilityStateRefresh(stage);
    }

    private static void TryRegisterActionCallback(string stage)
    {
        if (viewModelReference is null)
        {
            return;
        }

        try
        {
            TapalSetAvaloniaNativeAccessibilityActionCallback(AccessibilityActionHandler);
        }
        catch (DllNotFoundException exception)
        {
            AppStartupTrace.Write($"{stage}: native accessibility action callback unavailable: {exception.GetType().Name}.");
        }
        catch (EntryPointNotFoundException exception)
        {
            AppStartupTrace.Write($"{stage}: native accessibility action callback entry point unavailable: {exception.GetType().Name}.");
        }
        catch (Exception exception)
        {
            AppStartupTrace.WriteException($"{stage}: native accessibility action callback failed", exception);
        }
    }

    private static void RegisterViewModel(MainWindowViewModel viewModel)
    {
        viewModelReference = new WeakReference<MainWindowViewModel>(viewModel);

        if (ReferenceEquals(subscribedViewModel, viewModel))
        {
            return;
        }

        if (subscribedViewModel is not null)
        {
            subscribedViewModel.PropertyChanged -= OnViewModelPropertyChanged;
            subscribedViewModel.Folders.CollectionChanged -= OnFoldersCollectionChanged;
            subscribedViewModel.SyncBacklog.CollectionChanged -= OnSyncBacklogCollectionChanged;
        }

        if (subscribedOnboarding is not null)
        {
            subscribedOnboarding.PropertyChanged -= OnOnboardingPropertyChanged;
        }

        if (subscribedComposer is not null)
        {
            subscribedComposer.PropertyChanged -= OnComposerPropertyChanged;
            subscribedComposer.Attachments.CollectionChanged -= OnComposerAttachmentsChanged;
        }

        subscribedViewModel = viewModel;
        subscribedViewModel.PropertyChanged += OnViewModelPropertyChanged;
        subscribedViewModel.Folders.CollectionChanged += OnFoldersCollectionChanged;
        subscribedViewModel.SyncBacklog.CollectionChanged += OnSyncBacklogCollectionChanged;
        subscribedOnboarding = viewModel.Onboarding;
        subscribedOnboarding.PropertyChanged += OnOnboardingPropertyChanged;
        subscribedComposer = viewModel.Composer;
        subscribedComposer.PropertyChanged += OnComposerPropertyChanged;
        subscribedComposer.Attachments.CollectionChanged += OnComposerAttachmentsChanged;
    }

    private static void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsFirstRunOnboardingActive), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsOnboardingWelcomeStep), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsOnboardingSetupStep), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsAccountOnboardingStep), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsFinishOnboardingStep), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.OnboardingPrimaryActionLabel), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsMailWorkspaceVisible), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsExecutiveHomeVisible), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsInboxMailLayoutVisible), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsSidebarVisible), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsMessageListVisible), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsMessageListPaneVisible), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsContentWorkspaceVisible), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsStatusBarVisible), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsCompanionInspectorOpen), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.HasRealAccounts), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsComposerOpen), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.CanQueueComposerOperation), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.CanSendComposerOperation), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.SelectedAccount), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.SearchText), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsRightRailVisible), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsConnectedDailyBriefVisible), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.HasConnectedDailyBriefUnread), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.HasConnectedDailyBriefPriorityItem), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsDailyBriefCorrectionEditorOpen), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.CanSaveDailyBriefCorrection), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.CanUndoDailyBriefCorrection), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.HasSelectedMessage), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.SelectedMessage), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.SelectedMessageDetail), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsDestructiveConfirmationOpen), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsCleanSection), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.HasVisibleCleaningGroups), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.CanApplyCleaningAction), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsCleaningOverviewDetailsExpanded), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsCleaningDecisionDetailsExpanded), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsCleaningReplayCancellationAvailable), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsCleaningReplayPauseAvailable), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsCleaningReplayResumeAvailable), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsCleaningActionConfirmationOpen), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsSettingsSection), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsAuditSection), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.SelectedSettingsSection), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsSettingsGeneralSection), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsSettingsMailSection), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsSettingsComposingSection), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsSettingsRulesSection), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsSettingsSafetySection), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsSettingsCleanupSection), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsSettingsAgentsSection), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsSettingsDiagnosticsSection), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsSettingsViewingSection), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsSettingsPrivacySection), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsAccountLifecycleBusy), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsAccountRemovalConfirmationOpen), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.KeepLocalMailAfterAccountRemoval), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.MailRuleName), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.MailRulePattern), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.SenderPreferenceEmail), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.SenderPreferenceNote), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.SenderNotificationEmail), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.SenderNotificationNote), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.SelectedSenderNotificationMode), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsBlockedSenderApplyConfirmationOpen), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.SelectedMcpClient), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.McpOneTimeToken), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.SelectedSyncBacklogItem), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.HasSelectedSyncBacklogItem), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.CanCancelSelectedSyncBacklogItem), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.CanRetrySelectedSyncBacklogItem), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsReviewedOperationRetryConfirmationOpen), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.SelectedThemeMode), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.SelectedDensity), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.MessagePreviewLineCount), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsConversationGroupingEnabled), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.MarkSelectedMessageRead), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.ReaderHeaderMode), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.UseSmartAddresses), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.EmphasizeUnreadMessages), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.ShowReaderSummaryPreview), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsReducedMotionEnabled), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsHighContrastEnabled), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.BlockRemoteContent), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.RequireAttachmentConfirmation), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsAiEnabled), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(MainWindowViewModel.IsLocalEmbeddingsEnabled), StringComparison.Ordinal))
        {
            QueueAccessibilityStateRefresh("Onboarding accessibility state changed");
        }
    }

    private static void OnComposerPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (string.Equals(args.PropertyName, nameof(ComposeDraftViewModel.To), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(ComposeDraftViewModel.Subject), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(ComposeDraftViewModel.Body), StringComparison.Ordinal))
        {
            QueueAccessibilityStateRefresh("Composer field accessibility state changed");
        }
    }

    private static void OnComposerAttachmentsChanged(object? sender, NotifyCollectionChangedEventArgs args) =>
        QueueAccessibilityStateRefresh("Composer attachment accessibility state changed");

    private static void OnFoldersCollectionChanged(object? sender, NotifyCollectionChangedEventArgs args) =>
        QueueAccessibilityStateRefresh("Mailbox filter accessibility state changed");

    private static void OnSyncBacklogCollectionChanged(object? sender, NotifyCollectionChangedEventArgs args) =>
        QueueAccessibilityStateRefresh("Diagnostics backlog accessibility state changed");

    private static void OnOnboardingPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (string.Equals(args.PropertyName, nameof(OnboardingViewModel.EmailAddress), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(OnboardingViewModel.CredentialUserName), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(OnboardingViewModel.Secret), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(OnboardingViewModel.IsAdvancedServerSettingsOpen), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(OnboardingViewModel.SelectedProvider), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(OnboardingViewModel.IncomingHost), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(OnboardingViewModel.IncomingPort), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(OnboardingViewModel.OutgoingHost), StringComparison.Ordinal) ||
            string.Equals(args.PropertyName, nameof(OnboardingViewModel.OutgoingPort), StringComparison.Ordinal))
        {
            QueueAccessibilityStateRefresh("Setup account field accessibility state changed");
        }
    }

    private static void QueueAccessibilityStateRefresh(string stage)
    {
        lock (AccessibilityRefreshGate)
        {
            queuedAccessibilityRefreshStage = stage;
            if (accessibilityRefreshQueued)
            {
                return;
            }

            accessibilityRefreshQueued = true;
        }

        Dispatcher.UIThread.Post(
            () =>
            {
                string queuedStage;
                lock (AccessibilityRefreshGate)
                {
                    accessibilityRefreshQueued = false;
                    queuedStage = queuedAccessibilityRefreshStage;
                }

                TryUpdateOnboardingAccessibilityState(queuedStage);
            },
            DispatcherPriority.Background);
    }

    private static void TryUpdateOnboardingAccessibilityState(string stage)
    {
        var reference = viewModelReference;
        if (reference is null || !reference.TryGetTarget(out var viewModel))
        {
            return;
        }

        var rightRailAvailable = viewModel.IsMailWorkspaceVisible &&
                                 !viewModel.IsFirstRunOnboardingActive;
        var paneTogglesVisible = viewModel.IsInboxMailLayoutVisible &&
                                 viewModel.HasRealAccounts &&
                                 !viewModel.IsFirstRunOnboardingActive;
        var mailboxFiltersVisible = viewModel.IsInboxMailLayoutVisible &&
                                    viewModel.HasRealAccounts &&
                                    viewModel.IsMessageListVisible &&
                                    !viewModel.IsFirstRunOnboardingActive;
        var mailboxFilterMask = BuildMailboxFilterMask(viewModel);
        var composeVisible = viewModel.IsMailWorkspaceVisible &&
                             viewModel.HasRealAccounts &&
                             !viewModel.IsFirstRunOnboardingActive;
        var composerOpen = composeVisible && viewModel.IsComposerOpen;
        var selectedMessageActionsVisible = viewModel.IsInboxMailLayoutVisible &&
                                            viewModel.HasRealAccounts &&
                                            viewModel.HasSelectedMessage &&
                                            !viewModel.IsFirstRunOnboardingActive;
        var destructiveConfirmationVisible = viewModel.IsInboxMailLayoutVisible &&
                                             viewModel.HasRealAccounts &&
                                             viewModel.IsDestructiveConfirmationOpen &&
                                             !viewModel.IsFirstRunOnboardingActive;
        try
        {
            var getStartedVisible = viewModel.IsFirstRunOnboardingActive && viewModel.IsOnboardingWelcomeStep;
            var setupVisible = viewModel.IsFirstRunOnboardingActive && viewModel.IsOnboardingSetupStep;
            var accountSetupVisible = setupVisible && viewModel.IsAccountOnboardingStep;
            var finishSetupVisible = setupVisible && viewModel.IsFinishOnboardingStep;
            var homeVisible = viewModel.IsExecutiveHomeVisible && !viewModel.IsFirstRunOnboardingActive;
            var dailyMailVisible = viewModel.IsConnectedDailyBriefVisible && !viewModel.IsFirstRunOnboardingActive;
            var cleanVisible = viewModel.IsCleanSection && !viewModel.IsFirstRunOnboardingActive;
            var settingsVisible = viewModel.IsSettingsSection && !viewModel.IsFirstRunOnboardingActive;
            var accountsSettingsVisible = settingsVisible && viewModel.IsSettingsAccountsSection;
            var generalSettingsVisible = settingsVisible && viewModel.IsSettingsGeneralSection;
            var mailSettingsVisible = settingsVisible && viewModel.IsSettingsMailSection;
            var composingSettingsVisible = settingsVisible && viewModel.IsSettingsComposingSection;
            var rulesSettingsVisible = settingsVisible && viewModel.IsSettingsRulesSection;
            var safetySettingsVisible = settingsVisible && viewModel.IsSettingsSafetySection;
            var notificationsSettingsVisible = settingsVisible && viewModel.IsSettingsNotificationsSection;
            var cleanupSettingsVisible = settingsVisible && viewModel.IsSettingsCleanupSection;
            var agentsSettingsVisible = settingsVisible && viewModel.IsSettingsAgentsSection;
            var diagnosticsSettingsVisible = settingsVisible && viewModel.IsSettingsDiagnosticsSection;
            var viewingSettingsVisible = settingsVisible && viewModel.IsSettingsViewingSection;
            var privacySettingsVisible = viewModel.IsSettingsSection &&
                                         viewModel.IsSettingsPrivacySection &&
                                         !viewModel.IsFirstRunOnboardingActive;
            var dailyMailAccessibilityState = (
                Visible: dailyMailVisible,
                HasUnread: viewModel.HasConnectedDailyBriefUnread,
                HasAttachmentPreview: viewModel.SelectedMessageDetail.HasAttachments,
                HasPriorityItem: viewModel.HasConnectedDailyBriefPriorityItem,
                CorrectionEditorOpen: viewModel.IsDailyBriefCorrectionEditorOpen,
                CanSaveCorrection: viewModel.CanSaveDailyBriefCorrection,
                CanUndoCorrection: viewModel.CanUndoDailyBriefCorrection);
            if (lastDailyMailAccessibilityState != dailyMailAccessibilityState)
            {
                lastDailyMailAccessibilityState = dailyMailAccessibilityState;
                AppStartupTrace.Write(
                    $"{stage}: Daily Mail accessibility state " +
                    $"visible={dailyMailAccessibilityState.Visible}; " +
                    $"unread={dailyMailAccessibilityState.HasUnread}; " +
                    $"attachment={dailyMailAccessibilityState.HasAttachmentPreview}; " +
                    $"priority={dailyMailAccessibilityState.HasPriorityItem}; " +
                    $"editor={dailyMailAccessibilityState.CorrectionEditorOpen}; " +
                    $"save={dailyMailAccessibilityState.CanSaveCorrection}; " +
                    $"undo={dailyMailAccessibilityState.CanUndoCorrection}.");
            }
            TapalSetAvaloniaNativeAccessibilityGetStartedVisible(getStartedVisible ? 1 : 0);
            TapalSetAvaloniaNativeAccessibilitySetupVisible(setupVisible ? 1 : 0);
            TapalSetAvaloniaNativeAccessibilityAccountSetupVisible(accountSetupVisible ? 1 : 0);
            TapalSetAvaloniaNativeAccessibilitySetupFinishState(
                finishSetupVisible ? 1 : 0,
                viewModel.OnboardingPrimaryActionLabel,
                viewModel.OnboardingPrimaryActionHelpText);
            TapalSetAvaloniaNativeAccessibilityHomeVisible(homeVisible ? 1 : 0);
            TapalSetAvaloniaNativeAccessibilityDailyMailVisible(
                dailyMailAccessibilityState.Visible ? 1 : 0,
                dailyMailAccessibilityState.HasUnread ? 1 : 0,
                dailyMailAccessibilityState.HasAttachmentPreview ? 1 : 0,
                dailyMailAccessibilityState.HasPriorityItem ? 1 : 0,
                dailyMailAccessibilityState.CorrectionEditorOpen ? 1 : 0,
                dailyMailAccessibilityState.CanSaveCorrection ? 1 : 0,
                dailyMailAccessibilityState.CanUndoCorrection ? 1 : 0);
            TapalSetAvaloniaNativeAccessibilityCleanVisible(cleanVisible ? 1 : 0);
            TapalSetAvaloniaNativeAccessibilityCleanDecisionState(
                viewModel.HasVisibleCleaningGroups ? 1 : 0,
                viewModel.CanApplyCleaningAction ? 1 : 0,
                viewModel.IsCleaningActionConfirmationOpen ? 1 : 0,
                viewModel.IsCleaningOverviewDetailsExpanded ? 1 : 0,
                viewModel.IsCleaningDecisionDetailsExpanded ? 1 : 0);
            TapalSetAvaloniaNativeAccessibilitySettingsVisible(settingsVisible ? 1 : 0);
            TapalSetAvaloniaNativeAccessibilityAccountsSettingsVisible(accountsSettingsVisible ? 1 : 0);
            TapalSetAvaloniaNativeAccessibilityAccountsLifecycleState(
                accountsSettingsVisible && viewModel.Accounts.Any(account => !account.IsUnified) ? 1 : 0,
                accountsSettingsVisible && viewModel.CanManageSelectedAccount ? 1 : 0,
                accountsSettingsVisible && viewModel.CanPauseSelectedAccount ? 1 : 0,
                accountsSettingsVisible && viewModel.IsAccountRemovalConfirmationOpen ? 1 : 0,
                accountsSettingsVisible && viewModel.IsAccountRemovalKeepLocalOptionVisible ? 1 : 0,
                viewModel.KeepLocalMailAfterAccountRemoval ? 1 : 0,
                viewModel.IsAccountLifecycleBusy ? 1 : 0);
            TapalSetAvaloniaNativeAccessibilityAccountsNotificationControlsVisible(
                accountsSettingsVisible && viewModel.CanSetSelectedAccountNotificationMode ? 1 : 0);
            TapalSetAvaloniaNativeAccessibilityGeneralSettingsVisible(generalSettingsVisible ? 1 : 0);
            TapalSetAvaloniaNativeAccessibilityMailSettingsVisible(mailSettingsVisible ? 1 : 0);
            TapalSetAvaloniaNativeAccessibilityComposingSettingsVisible(composingSettingsVisible ? 1 : 0);
            TapalSetAvaloniaNativeAccessibilityRulesSettingsVisible(rulesSettingsVisible ? 1 : 0);
            TapalSetAvaloniaNativeAccessibilityRulesFields(viewModel.MailRuleName, viewModel.MailRulePattern);
            TapalSetAvaloniaNativeAccessibilitySafetySettingsVisible(
                safetySettingsVisible ? 1 : 0,
                viewModel.IsBlockedSenderApplyConfirmationOpen ? 1 : 0);
            TapalSetAvaloniaNativeAccessibilitySafetyFields(
                viewModel.SenderPreferenceEmail,
                viewModel.SenderPreferenceNote);
            TapalSetAvaloniaNativeAccessibilitySafetyNotificationFields(
                viewModel.SenderNotificationEmail,
                viewModel.SenderNotificationNote);
            TapalSetAvaloniaNativeAccessibilityNotificationsSettingsVisible(notificationsSettingsVisible ? 1 : 0);
            TapalSetAvaloniaNativeAccessibilityCleanupSettingsVisible(
                cleanupSettingsVisible ? 1 : 0,
                viewModel.IsCleaningReplayCancellationAvailable ? 1 : 0,
                viewModel.IsCleaningReplayPauseAvailable ? 1 : 0,
                viewModel.IsCleaningReplayResumeAvailable ? 1 : 0);
            TapalSetAvaloniaNativeAccessibilityAgentsSettingsVisible(
                agentsSettingsVisible ? 1 : 0,
                viewModel.HasSelectedMcpClient ? 1 : 0,
                viewModel.HasMcpOneTimeToken ? 1 : 0);
            TapalSetAvaloniaNativeAccessibilityDiagnosticsSettingsVisible(
                diagnosticsSettingsVisible ? 1 : 0,
                viewModel.CanCancelSelectedSyncBacklogItem ? 1 : 0,
                viewModel.CanRetrySelectedSyncBacklogItem ? 1 : 0,
                viewModel.IsReviewedOperationRetryConfirmationOpen ? 1 : 0,
                viewModel.CanCancelMailImport ? 1 : 0,
                viewModel.CanRequestMailImportRollback ? 1 : 0,
                viewModel.IsMailImportRollbackConfirmationOpen ? 1 : 0);
            TapalSetAvaloniaNativeAccessibilityViewingSettingsVisible(viewingSettingsVisible ? 1 : 0);
            TapalSetAvaloniaNativeAccessibilityPrivacySettingsVisible(privacySettingsVisible ? 1 : 0);
            TapalSetAvaloniaNativeAccessibilityPrivacyChoices(
                viewModel.BlockRemoteContent ? 1 : 0,
                viewModel.RequireAttachmentConfirmation ? 1 : 0,
                viewModel.IsAiEnabled ? 1 : 0,
                viewModel.IsLocalEmbeddingsEnabled ? 1 : 0);
            TapalSetAvaloniaNativeAccessibilitySetupEmailValue(viewModel.Onboarding.EmailAddress);
            TapalSetAvaloniaNativeAccessibilitySetupCredentialState(
                viewModel.Onboarding.IsCredentialEntryVisible ? 1 : 0,
                viewModel.Onboarding.IsAdvancedServerSettingsOpen ? 1 : 0,
                viewModel.Onboarding.IsManualServerSettingsVisible ? 1 : 0,
                string.IsNullOrWhiteSpace(viewModel.Onboarding.Secret) ? 0 : 1,
                viewModel.Onboarding.CredentialUserName,
                viewModel.Onboarding.IncomingHost,
                viewModel.Onboarding.IncomingPort,
                viewModel.Onboarding.OutgoingHost,
                viewModel.Onboarding.OutgoingPort);
        }
        catch (DllNotFoundException exception)
        {
            AppStartupTrace.Write($"{stage}: native accessibility state setter unavailable: {exception.GetType().Name}.");
        }
        catch (EntryPointNotFoundException exception)
        {
            AppStartupTrace.Write($"{stage}: native accessibility state setter entry point unavailable: {exception.GetType().Name}.");
        }
        catch (Exception exception)
        {
            AppStartupTrace.WriteException($"{stage}: native accessibility state setter failed", exception);
        }

        TryUpdateRightRailAccessibilityState(
            stage,
            rightRailAvailable,
            viewModel.IsRightRailVisible,
            viewModel.RightRailAccessibilityItemMask);
        TryUpdatePaneToggleAccessibilityState(
            stage,
            paneTogglesVisible,
            viewModel.IsSidebarVisible,
            viewModel.IsMessageListPaneVisible,
            viewModel.IsContentWorkspaceVisible,
            viewModel.IsStatusBarVisible);
        TryUpdateMailSearchAccessibilityState(stage, mailboxFiltersVisible, viewModel.SearchText);
        TryUpdateMailboxFilterAccessibilityState(stage, mailboxFiltersVisible, mailboxFilterMask);
        TryUpdateMailSelectionAccessibilityState(
            stage,
            mailboxFiltersVisible && viewModel.IsBulkSelectionModeToggleVisible,
            viewModel.IsMessageRowBulkSelectionVisible);
        TryUpdateComposerAccessibilityState(stage, composeVisible, composerOpen);
        TryUpdateSelectedMessageActionsAccessibilityState(stage, selectedMessageActionsVisible);
        TryUpdateDestructiveConfirmationAccessibilityState(stage, destructiveConfirmationVisible);
    }

    private static void TryUpdateRightRailAccessibilityState(
        string stage,
        bool visible,
        bool expanded,
        int availableItemMask)
    {
        try
        {
            TapalSetAvaloniaNativeAccessibilityRightRailItems(availableItemMask);
        }
        catch (DllNotFoundException exception)
        {
            AppStartupTrace.Write($"{stage}: native accessibility right rail item setter unavailable: {exception.GetType().Name}.");
        }
        catch (EntryPointNotFoundException exception)
        {
            AppStartupTrace.Write($"{stage}: native accessibility right rail item setter entry point unavailable: {exception.GetType().Name}.");
        }
        catch (Exception exception)
        {
            AppStartupTrace.WriteException($"{stage}: native accessibility right rail item setter failed", exception);
        }

        try
        {
            TapalSetAvaloniaNativeAccessibilityRightRailVisible(visible ? 1 : 0);
            TapalSetAvaloniaNativeAccessibilityRightRailExpanded(expanded ? 1 : 0);
        }
        catch (DllNotFoundException exception)
        {
            AppStartupTrace.Write($"{stage}: native accessibility right rail setter unavailable: {exception.GetType().Name}.");
        }
        catch (EntryPointNotFoundException exception)
        {
            AppStartupTrace.Write($"{stage}: native accessibility right rail setter entry point unavailable: {exception.GetType().Name}.");
        }
        catch (Exception exception)
        {
            AppStartupTrace.WriteException($"{stage}: native accessibility right rail setter failed", exception);
        }
    }

    private static void TryUpdatePaneToggleAccessibilityState(
        string stage,
        bool visible,
        bool accountsRailExpanded,
        bool messageListExpanded,
        bool contentWorkspaceExpanded,
        bool statusBarExpanded)
    {
        try
        {
            TapalSetAvaloniaNativeAccessibilityPaneToggles(
                visible ? 1 : 0,
                accountsRailExpanded ? 1 : 0,
                messageListExpanded ? 1 : 0,
                contentWorkspaceExpanded ? 1 : 0,
                statusBarExpanded ? 1 : 0);
        }
        catch (DllNotFoundException exception)
        {
            AppStartupTrace.Write($"{stage}: native accessibility pane toggle setter unavailable: {exception.GetType().Name}.");
        }
        catch (EntryPointNotFoundException exception)
        {
            AppStartupTrace.Write($"{stage}: native accessibility pane toggle setter entry point unavailable: {exception.GetType().Name}.");
        }
        catch (Exception exception)
        {
            AppStartupTrace.WriteException($"{stage}: native accessibility pane toggle setter failed", exception);
        }
    }

    private static void TryUpdateMailboxFilterAccessibilityState(string stage, bool visible, int availableMask)
    {
        try
        {
            TapalSetAvaloniaNativeAccessibilityMailboxFilters(visible ? 1 : 0, availableMask);
        }
        catch (DllNotFoundException exception)
        {
            AppStartupTrace.Write($"{stage}: native accessibility mailbox filter setter unavailable: {exception.GetType().Name}.");
        }
        catch (EntryPointNotFoundException exception)
        {
            AppStartupTrace.Write($"{stage}: native accessibility mailbox filter setter entry point unavailable: {exception.GetType().Name}.");
        }
        catch (Exception exception)
        {
            AppStartupTrace.WriteException($"{stage}: native accessibility mailbox filter setter failed", exception);
        }
    }

    private static void TryUpdateMailSelectionAccessibilityState(string stage, bool visible, bool active)
    {
        try
        {
            TapalSetAvaloniaNativeAccessibilityMailSelectionState(visible ? 1 : 0, active ? 1 : 0);
        }
        catch (DllNotFoundException exception)
        {
            AppStartupTrace.Write($"{stage}: native accessibility mail selection setter unavailable: {exception.GetType().Name}.");
        }
        catch (EntryPointNotFoundException exception)
        {
            AppStartupTrace.Write($"{stage}: native accessibility mail selection setter entry point unavailable: {exception.GetType().Name}.");
        }
        catch (Exception exception)
        {
            AppStartupTrace.WriteException($"{stage}: native accessibility mail selection setter failed", exception);
        }
    }

    private static void TryUpdateMailSearchAccessibilityState(string stage, bool visible, string value)
    {
        try
        {
            TapalSetAvaloniaNativeAccessibilityMailSearchState(visible ? 1 : 0, value);
        }
        catch (DllNotFoundException exception)
        {
            AppStartupTrace.Write($"{stage}: native accessibility mail search setter unavailable: {exception.GetType().Name}.");
        }
        catch (EntryPointNotFoundException exception)
        {
            AppStartupTrace.Write($"{stage}: native accessibility mail search setter entry point unavailable: {exception.GetType().Name}.");
        }
        catch (Exception exception)
        {
            AppStartupTrace.WriteException($"{stage}: native accessibility mail search setter failed", exception);
        }
    }

    private static void TryUpdateComposerAccessibilityState(string stage, bool composeVisible, bool composerOpen)
    {
        try
        {
            TapalSetAvaloniaNativeAccessibilityComposerState(composeVisible ? 1 : 0, composerOpen ? 1 : 0);
            if (viewModelReference?.TryGetTarget(out var viewModel) == true)
            {
                TapalSetAvaloniaNativeAccessibilityComposerFields(
                    viewModel.Composer.To,
                    viewModel.Composer.Subject,
                    viewModel.Composer.Body,
                    viewModel.CanQueueComposerOperation ? 1 : 0,
                    viewModel.CanSendComposerOperation ? 1 : 0);
            }
        }
        catch (DllNotFoundException exception)
        {
            AppStartupTrace.Write($"{stage}: native accessibility composer setter unavailable: {exception.GetType().Name}.");
        }
        catch (EntryPointNotFoundException exception)
        {
            AppStartupTrace.Write($"{stage}: native accessibility composer setter entry point unavailable: {exception.GetType().Name}.");
        }
        catch (Exception exception)
        {
            AppStartupTrace.WriteException($"{stage}: native accessibility composer setter failed", exception);
        }
    }

    private static void TryUpdateSelectedMessageActionsAccessibilityState(string stage, bool visible)
    {
        try
        {
            TapalSetAvaloniaNativeAccessibilitySelectedMessageActionsVisible(visible ? 1 : 0);
        }
        catch (DllNotFoundException exception)
        {
            AppStartupTrace.Write($"{stage}: native accessibility selected message action setter unavailable: {exception.GetType().Name}.");
        }
        catch (EntryPointNotFoundException exception)
        {
            AppStartupTrace.Write($"{stage}: native accessibility selected message action setter entry point unavailable: {exception.GetType().Name}.");
        }
        catch (Exception exception)
        {
            AppStartupTrace.WriteException($"{stage}: native accessibility selected message action setter failed", exception);
        }
    }

    private static void TryUpdateDestructiveConfirmationAccessibilityState(string stage, bool visible)
    {
        try
        {
            TapalSetAvaloniaNativeAccessibilityDestructiveConfirmationVisible(visible ? 1 : 0);
        }
        catch (DllNotFoundException exception)
        {
            AppStartupTrace.Write($"{stage}: native accessibility destructive confirmation setter unavailable: {exception.GetType().Name}.");
        }
        catch (EntryPointNotFoundException exception)
        {
            AppStartupTrace.Write($"{stage}: native accessibility destructive confirmation setter entry point unavailable: {exception.GetType().Name}.");
        }
        catch (Exception exception)
        {
            AppStartupTrace.WriteException($"{stage}: native accessibility destructive confirmation setter failed", exception);
        }
    }

    private static int BuildMailboxFilterMask(MainWindowViewModel viewModel)
    {
        var mask = 0;
        foreach (var folder in viewModel.Folders)
        {
            mask |= folder.Kind switch
            {
                WellKnownFolder.Inbox => MailboxFilterInboxMask,
                WellKnownFolder.Sent => MailboxFilterSentMask,
                WellKnownFolder.Drafts => MailboxFilterDraftsMask,
                WellKnownFolder.Archive => MailboxFilterArchiveMask,
                WellKnownFolder.Junk => MailboxFilterJunkMask,
                WellKnownFolder.Trash => MailboxFilterTrashMask,
                _ => 0
            };
        }

        return mask;
    }

    private static void OnNativeAccessibilityAction(IntPtr actionIdPointer)
    {
        var actionId = Marshal.PtrToStringUTF8(actionIdPointer) ?? string.Empty;
        var redactedActionId = RedactNativeAccessibilityActionId(actionId);
        Dispatcher.UIThread.Post(() =>
        {
            if (viewModelReference?.TryGetTarget(out var viewModel) == true &&
                viewModel.TryRunNativeAccessibilityAction(actionId))
            {
                QueueAccessibilityStateRefresh("Native accessibility action handled");
                AppStartupTrace.Write($"Native accessibility action handled: {redactedActionId}.");
                return;
            }

            QueueAccessibilityStateRefresh("Native accessibility action ignored");
            AppStartupTrace.Write($"Native accessibility action ignored: {redactedActionId}.");
        });
    }

    private static string RedactNativeAccessibilityActionId(string actionId)
    {
        if (actionId.StartsWith("setup-secret:", StringComparison.Ordinal))
        {
            return "setup-secret:<redacted>";
        }

        if (actionId.StartsWith("setup-email:", StringComparison.Ordinal))
        {
            return "setup-email:<redacted>";
        }

        if (actionId.StartsWith("setup-username:", StringComparison.Ordinal))
        {
            return "setup-username:<redacted>";
        }

        if (actionId.StartsWith("setup-incoming-host:", StringComparison.Ordinal))
        {
            return "setup-incoming-host:<redacted>";
        }

        if (actionId.StartsWith("setup-outgoing-host:", StringComparison.Ordinal))
        {
            return "setup-outgoing-host:<redacted>";
        }

        if (actionId.StartsWith("mail-search:", StringComparison.Ordinal))
        {
            return "mail-search:<redacted>";
        }

        if (actionId.StartsWith("composer-to:", StringComparison.Ordinal))
        {
            return "composer-to:<redacted>";
        }

        if (actionId.StartsWith("composer-subject:", StringComparison.Ordinal))
        {
            return "composer-subject:<redacted>";
        }

        if (actionId.StartsWith("composer-body:", StringComparison.Ordinal))
        {
            return "composer-body:<redacted>";
        }

        return actionId;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void AccessibilityActionCallback(IntPtr actionId);

    [DllImport("libAvaloniaNative", EntryPoint = "TapalInstallAvaloniaNativeAccessibilityBridge", CallingConvention = CallingConvention.Cdecl)]
    private static extern int TapalInstallAvaloniaNativeAccessibilityBridge();

    [DllImport("libAvaloniaNative", EntryPoint = "TapalSetAvaloniaNativeAccessibilityActionCallback", CallingConvention = CallingConvention.Cdecl)]
    private static extern void TapalSetAvaloniaNativeAccessibilityActionCallback(AccessibilityActionCallback callback);

    [DllImport("libAvaloniaNative", EntryPoint = "TapalSetAvaloniaNativeAccessibilityGetStartedVisible", CallingConvention = CallingConvention.Cdecl)]
    private static extern void TapalSetAvaloniaNativeAccessibilityGetStartedVisible(int visible);

    [DllImport("libAvaloniaNative", EntryPoint = "TapalSetAvaloniaNativeAccessibilitySetupVisible", CallingConvention = CallingConvention.Cdecl)]
    private static extern void TapalSetAvaloniaNativeAccessibilitySetupVisible(int visible);

    [DllImport("libAvaloniaNative", EntryPoint = "TapalSetAvaloniaNativeAccessibilityAccountSetupVisible", CallingConvention = CallingConvention.Cdecl)]
    private static extern void TapalSetAvaloniaNativeAccessibilityAccountSetupVisible(int visible);

    [DllImport("libAvaloniaNative", EntryPoint = "TapalSetAvaloniaNativeAccessibilitySetupFinishState", CallingConvention = CallingConvention.Cdecl)]
    private static extern void TapalSetAvaloniaNativeAccessibilitySetupFinishState(
        int visible,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string primaryActionTitle,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string primaryActionHelp);

    [DllImport("libAvaloniaNative", EntryPoint = "TapalSetAvaloniaNativeAccessibilityHomeVisible", CallingConvention = CallingConvention.Cdecl)]
    private static extern void TapalSetAvaloniaNativeAccessibilityHomeVisible(int visible);

    [DllImport("libAvaloniaNative", EntryPoint = "TapalSetAvaloniaNativeAccessibilityDailyMailVisible", CallingConvention = CallingConvention.Cdecl)]
    private static extern void TapalSetAvaloniaNativeAccessibilityDailyMailVisible(
        int visible,
        int hasUnread,
        int hasAttachmentPreview,
        int hasPriorityItem,
        int correctionEditorOpen,
        int canSaveCorrection,
        int canUndoCorrection);

    [DllImport("libAvaloniaNative", EntryPoint = "TapalSetAvaloniaNativeAccessibilityCleanVisible", CallingConvention = CallingConvention.Cdecl)]
    private static extern void TapalSetAvaloniaNativeAccessibilityCleanVisible(int visible);

    [DllImport("libAvaloniaNative", EntryPoint = "TapalSetAvaloniaNativeAccessibilityCleanDecisionState", CallingConvention = CallingConvention.Cdecl)]
    private static extern void TapalSetAvaloniaNativeAccessibilityCleanDecisionState(
        int hasVisibleGroups,
        int canApplyDecision,
        int confirmationOpen,
        int overviewDetailsExpanded,
        int decisionDetailsExpanded);

    [DllImport("libAvaloniaNative", EntryPoint = "TapalSetAvaloniaNativeAccessibilitySettingsVisible", CallingConvention = CallingConvention.Cdecl)]
    private static extern void TapalSetAvaloniaNativeAccessibilitySettingsVisible(int visible);

    [DllImport("libAvaloniaNative", EntryPoint = "TapalSetAvaloniaNativeAccessibilityPrivacySettingsVisible", CallingConvention = CallingConvention.Cdecl)]
    private static extern void TapalSetAvaloniaNativeAccessibilityPrivacySettingsVisible(int visible);

    [DllImport("libAvaloniaNative", EntryPoint = "TapalSetAvaloniaNativeAccessibilityGeneralSettingsVisible", CallingConvention = CallingConvention.Cdecl)]
    private static extern void TapalSetAvaloniaNativeAccessibilityGeneralSettingsVisible(int visible);

    [DllImport("libAvaloniaNative", EntryPoint = "TapalSetAvaloniaNativeAccessibilityAccountsSettingsVisible", CallingConvention = CallingConvention.Cdecl)]
    private static extern void TapalSetAvaloniaNativeAccessibilityAccountsSettingsVisible(int visible);

    [DllImport("libAvaloniaNative", EntryPoint = "TapalSetAvaloniaNativeAccessibilityAccountsLifecycleState", CallingConvention = CallingConvention.Cdecl)]
    private static extern void TapalSetAvaloniaNativeAccessibilityAccountsLifecycleState(
        int hasAccounts,
        int canManageSelectedAccount,
        int canPauseSelectedAccount,
        int removalConfirmationOpen,
        int keepLocalOptionVisible,
        int keepLocalMail,
        int lifecycleBusy);

    [DllImport("libAvaloniaNative", EntryPoint = "TapalSetAvaloniaNativeAccessibilityAccountsNotificationControlsVisible", CallingConvention = CallingConvention.Cdecl)]
    private static extern void TapalSetAvaloniaNativeAccessibilityAccountsNotificationControlsVisible(int visible);

    [DllImport("libAvaloniaNative", EntryPoint = "TapalSetAvaloniaNativeAccessibilityMailSettingsVisible", CallingConvention = CallingConvention.Cdecl)]
    private static extern void TapalSetAvaloniaNativeAccessibilityMailSettingsVisible(int visible);

    [DllImport("libAvaloniaNative", EntryPoint = "TapalSetAvaloniaNativeAccessibilityComposingSettingsVisible", CallingConvention = CallingConvention.Cdecl)]
    private static extern void TapalSetAvaloniaNativeAccessibilityComposingSettingsVisible(int visible);

    [DllImport("libAvaloniaNative", EntryPoint = "TapalSetAvaloniaNativeAccessibilityRulesSettingsVisible", CallingConvention = CallingConvention.Cdecl)]
    private static extern void TapalSetAvaloniaNativeAccessibilityRulesSettingsVisible(int visible);

    [DllImport("libAvaloniaNative", EntryPoint = "TapalSetAvaloniaNativeAccessibilityRulesFields", CallingConvention = CallingConvention.Cdecl)]
    private static extern void TapalSetAvaloniaNativeAccessibilityRulesFields(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string ruleName,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string pattern);

    [DllImport("libAvaloniaNative", EntryPoint = "TapalSetAvaloniaNativeAccessibilitySafetySettingsVisible", CallingConvention = CallingConvention.Cdecl)]
    private static extern void TapalSetAvaloniaNativeAccessibilitySafetySettingsVisible(int visible, int confirmationOpen);

    [DllImport("libAvaloniaNative", EntryPoint = "TapalSetAvaloniaNativeAccessibilitySafetyFields", CallingConvention = CallingConvention.Cdecl)]
    private static extern void TapalSetAvaloniaNativeAccessibilitySafetyFields(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string senderEmail,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string note);

    [DllImport("libAvaloniaNative", EntryPoint = "TapalSetAvaloniaNativeAccessibilitySafetyNotificationFields", CallingConvention = CallingConvention.Cdecl)]
    private static extern void TapalSetAvaloniaNativeAccessibilitySafetyNotificationFields(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string senderEmail,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string note);

    [DllImport("libAvaloniaNative", EntryPoint = "TapalSetAvaloniaNativeAccessibilityNotificationsSettingsVisible", CallingConvention = CallingConvention.Cdecl)]
    private static extern void TapalSetAvaloniaNativeAccessibilityNotificationsSettingsVisible(int visible);

    [DllImport("libAvaloniaNative", EntryPoint = "TapalSetAvaloniaNativeAccessibilityCleanupSettingsVisible", CallingConvention = CallingConvention.Cdecl)]
    private static extern void TapalSetAvaloniaNativeAccessibilityCleanupSettingsVisible(
        int visible,
        int canCancelReplay,
        int canPauseReplay,
        int canResumeReplay);

    [DllImport("libAvaloniaNative", EntryPoint = "TapalSetAvaloniaNativeAccessibilityAgentsSettingsVisible", CallingConvention = CallingConvention.Cdecl)]
    private static extern void TapalSetAvaloniaNativeAccessibilityAgentsSettingsVisible(
        int visible,
        int hasSelectedClient,
        int hasOneTimeToken);

    [DllImport("libAvaloniaNative", EntryPoint = "TapalSetAvaloniaNativeAccessibilityDiagnosticsSettingsVisible", CallingConvention = CallingConvention.Cdecl)]
    private static extern void TapalSetAvaloniaNativeAccessibilityDiagnosticsSettingsVisible(
        int visible,
        int canCancelBacklogItem,
        int canRetryBacklogItem,
        int retryConfirmationOpen,
        int canCancelMailImport,
        int canRequestMailImportRollback,
        int mailImportRollbackConfirmationOpen);

    [DllImport("libAvaloniaNative", EntryPoint = "TapalSetAvaloniaNativeAccessibilityViewingSettingsVisible", CallingConvention = CallingConvention.Cdecl)]
    private static extern void TapalSetAvaloniaNativeAccessibilityViewingSettingsVisible(int visible);

    [DllImport("libAvaloniaNative", EntryPoint = "TapalSetAvaloniaNativeAccessibilityRightRailVisible", CallingConvention = CallingConvention.Cdecl)]
    private static extern void TapalSetAvaloniaNativeAccessibilityRightRailVisible(int visible);

    [DllImport("libAvaloniaNative", EntryPoint = "TapalSetAvaloniaNativeAccessibilityRightRailExpanded", CallingConvention = CallingConvention.Cdecl)]
    private static extern void TapalSetAvaloniaNativeAccessibilityRightRailExpanded(int expanded);

    [DllImport("libAvaloniaNative", EntryPoint = "TapalSetAvaloniaNativeAccessibilityRightRailItems", CallingConvention = CallingConvention.Cdecl)]
    private static extern void TapalSetAvaloniaNativeAccessibilityRightRailItems(int availableItemMask);

    [DllImport("libAvaloniaNative", EntryPoint = "TapalSetAvaloniaNativeAccessibilityPaneToggles", CallingConvention = CallingConvention.Cdecl)]
    private static extern void TapalSetAvaloniaNativeAccessibilityPaneToggles(
        int visible,
        int accountsRailExpanded,
        int messageListExpanded,
        int contentWorkspaceExpanded,
        int statusBarExpanded);

    [DllImport("libAvaloniaNative", EntryPoint = "TapalSetAvaloniaNativeAccessibilityMailboxFilters", CallingConvention = CallingConvention.Cdecl)]
    private static extern void TapalSetAvaloniaNativeAccessibilityMailboxFilters(int visible, int availableMask);

    [DllImport("libAvaloniaNative", EntryPoint = "TapalSetAvaloniaNativeAccessibilityMailSelectionState", CallingConvention = CallingConvention.Cdecl)]
    private static extern void TapalSetAvaloniaNativeAccessibilityMailSelectionState(int visible, int active);

    [DllImport("libAvaloniaNative", EntryPoint = "TapalSetAvaloniaNativeAccessibilityMailSearchState", CallingConvention = CallingConvention.Cdecl)]
    private static extern void TapalSetAvaloniaNativeAccessibilityMailSearchState(
        int visible,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string value);

    [DllImport("libAvaloniaNative", EntryPoint = "TapalSetAvaloniaNativeAccessibilityComposerState", CallingConvention = CallingConvention.Cdecl)]
    private static extern void TapalSetAvaloniaNativeAccessibilityComposerState(int composeVisible, int composerOpen);

    [DllImport("libAvaloniaNative", EntryPoint = "TapalSetAvaloniaNativeAccessibilityComposerFields", CallingConvention = CallingConvention.Cdecl)]
    private static extern void TapalSetAvaloniaNativeAccessibilityComposerFields(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string to,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string subject,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string body,
        int canSaveDraft,
        int canSend);

    [DllImport("libAvaloniaNative", EntryPoint = "TapalSetAvaloniaNativeAccessibilitySelectedMessageActionsVisible", CallingConvention = CallingConvention.Cdecl)]
    private static extern void TapalSetAvaloniaNativeAccessibilitySelectedMessageActionsVisible(int visible);

    [DllImport("libAvaloniaNative", EntryPoint = "TapalSetAvaloniaNativeAccessibilityDestructiveConfirmationVisible", CallingConvention = CallingConvention.Cdecl)]
    private static extern void TapalSetAvaloniaNativeAccessibilityDestructiveConfirmationVisible(int visible);

    [DllImport("libAvaloniaNative", EntryPoint = "TapalSetAvaloniaNativeAccessibilityPrivacyChoices", CallingConvention = CallingConvention.Cdecl)]
    private static extern void TapalSetAvaloniaNativeAccessibilityPrivacyChoices(
        int blockRemoteContent,
        int requireAttachmentConfirmation,
        int enableLocalAi,
        int enableLocalEmbeddings);

    [DllImport("libAvaloniaNative", EntryPoint = "TapalSetAvaloniaNativeAccessibilitySetupEmailValue", CallingConvention = CallingConvention.Cdecl)]
    private static extern void TapalSetAvaloniaNativeAccessibilitySetupEmailValue([MarshalAs(UnmanagedType.LPUTF8Str)] string value);

    [DllImport("libAvaloniaNative", EntryPoint = "TapalSetAvaloniaNativeAccessibilitySetupCredentialState", CallingConvention = CallingConvention.Cdecl)]
    private static extern void TapalSetAvaloniaNativeAccessibilitySetupCredentialState(
        int credentialEntryVisible,
        int advancedServerSettingsOpen,
        int manualServerSettingsVisible,
        int secretEntered,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string credentialUserName,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string incomingHost,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string incomingPort,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string outgoingHost,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string outgoingPort);
}
