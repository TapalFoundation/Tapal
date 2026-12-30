// SPDX-License-Identifier: Apache-2.0
// Copyright Tapal contributors
using CommunityToolkit.Mvvm.Input;
using Innvt.Framework.Core.Localization;
using Tapal.App.Localization;
using Tapal.App.Services;
using Tapal.Core.Contracts;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private long appearanceLanguageAssignmentRevision;
    private TapalShellLocalizationState shellLocalization = TapalLocalizationResources.Create(
        null, AppearancePreferenceReadState.Pending);
    public TapalShellLocalizationState ShellLocalization => shellLocalization;
    public ScriptDirectionResolution ShellScriptDirection => shellLocalization.ScriptDirection;
    public bool IsShellRightToLeft => shellLocalization.IsRightToLeft;
    internal long LocalizationCaptionRevision => Volatile.Read(ref appearanceLanguageAssignmentRevision);
    public bool CanChangeInterfaceLanguage => initialized && !disposed &&
        !Volatile.Read(ref startupShutdownRequested) && !mailContentActorHandoffUnavailable &&
        Volatile.Read(ref appearancePreferenceProjectionHeld) == 0 && shellLocalization.IsWriteAvailable;

    public LocalizedText LocalizedSettingsSectionTitle => shellLocalization[
        "nav." + (SelectedSettingsSection switch
        {
            SettingsSectionGeneral => "general", SettingsSectionMail => "mail",
            SettingsSectionViewing => "viewing", SettingsSectionComposing => "composing",
            SettingsSectionRules => "rules", SettingsSectionSafety => "safety",
            SettingsSectionNotifications => "notifications", SettingsSectionCleanup => "cleanup",
            SettingsSectionPrivacy => "privacy", SettingsSectionAgents => "agents",
            SettingsSectionDiagnostics => "diagnostics", SettingsSectionAbout => "about", _ => "accounts"
        }) + ".label"];

    public LocalizedText LocalizedThemeCaption => shellLocalization.Format(
        "appearance.theme.caption", [shellLocalization[SelectedThemeMode switch
        {
            ThemeMode.Light => "appearance.theme.light", ThemeMode.Dark => "appearance.theme.dark",
            _ => "appearance.theme.system"
        }].Text]);
    public LocalizedText LocalizedDensityCaption => shellLocalization.Format(
        "appearance.density.caption", [shellLocalization[SelectedDensity switch
        {
            UiDensity.Compact => "appearance.density.compact", UiDensity.HighDensity => "appearance.density.high",
            _ => "appearance.density.comfortable"
        }].Text]);
    public LocalizedText LocalizedMotionCaption => shellLocalization.Format(
        "appearance.motion.caption", [shellLocalization[IsReducedMotionEnabled
            ? "appearance.motion.reduced" : "appearance.motion.standard"].Text]);
    public LocalizedText LocalizedContrastCaption => shellLocalization.Format(
        "appearance.contrast.caption", [shellLocalization[IsHighContrastEnabled
            ? "appearance.contrast.high" : "appearance.contrast.standard"].Text]);

    [RelayCommand(CanExecute = nameof(CanChangeInterfaceLanguage))]
    private void UseSystemInterfaceLanguage()
    {
        if (!CanChangeInterfaceLanguage) return;
        SetManualAppearanceValue((owner, edit) => TryStoreUiLanguageTag(
            null, shellLocalization.ReadState, owner, persist: true, edit));
    }

    [RelayCommand(CanExecute = nameof(CanChangeInterfaceLanguage))]
    private void UseEnglishInterfaceLanguage()
    {
        if (!CanChangeInterfaceLanguage) return;
        SetManualAppearanceValue((owner, edit) => TryStoreUiLanguageTag(
            "en", shellLocalization.ReadState, owner, persist: true, edit));
    }

    private bool TryStoreUiLanguageTag(string? tag, AppearancePreferenceReadState readState,
        Func<bool> stillOwns, bool persist, long edit = 0)
    {
        var assignment = Interlocked.Increment(ref appearanceLanguageAssignmentRevision);
        bool Owns() => stillOwns() && assignment == Volatile.Read(ref appearanceLanguageAssignmentRevision);
        if (!Owns()) return false;
        var next = TapalLocalizationResources.Create(tag, readState);
        if (!Owns()) return false;
        OnPropertyChanging(nameof(ShellLocalization));
        if (!Owns()) return false;
        shellLocalization = next; // commit coherent immutable getters before external callbacks
        if (!NotifyLocalizationPresentation(Owns)) return false;
        if (persist && initialized && edit == Volatile.Read(ref appearancePreferenceEditRevision))
        {
            AddAudit("User", "Interface language changed", tag is null ? "System" : "Explicit original resources");
            if (Owns()) _ = StartAppearanceSaveOnActor(edit);
        }
        return Owns();
    }

    private bool NotifyLocalizationPresentation(Func<bool> stillOwns)
    {
        PublishEmlImportLocalization(stillOwns);
        // The original appearance notification-debt owner owns all these aliases.
        if (!NotifyComposerPreservedCopyCaptions(stillOwns)) return false;
        if (!NotifySavedSearchDescriptionLocalization(stillOwns)) return false;
        if (!NotifyMailFocusLocalization(stillOwns)) return false;
        if (!NotifyMailSubscriptionLocalMetricsLocalization(stillOwns)) return false;
        if (!NotifyFutureMailRoutingLocalization(stillOwns)) return false;
        NotifyNativeVacation();
        if (!stillOwns()) return false;
        foreach (var name in new[] { nameof(ObservedMailingListsCoverage), nameof(ObservedMailingListsEvidenceNote),
                     nameof(ObservedMailingListsStatus), nameof(ObservedMailingListDetail),
                     nameof(ObservedMailingListsSortChoices), nameof(SelectedObservedMailingListsSortChoice),
                     nameof(ShellLocalization), nameof(ShellScriptDirection), nameof(IsShellRightToLeft), nameof(ComposerPreservedInputStatus), nameof(IsComposerPreservedInputRunning), nameof(LocalizedSettingsSectionTitle),
                     nameof(LocalizedThemeCaption), nameof(LocalizedDensityCaption),
                     nameof(LocalizedMotionCaption), nameof(LocalizedContrastCaption),
                     nameof(TaskSaveAttentionGuidance), nameof(HasTaskSaveAttentionGuidance),
                     nameof(CalendarCompanionSummary), nameof(CalendarWorkspaceOccurrenceObservation),
                     nameof(CalendarEditHeading), nameof(CalendarDeleteActionLabel),
                     nameof(ActiveSearchChips), nameof(AdvancedSearchReadStateIndex), nameof(AdvancedSearchImportanceIndex),
                     nameof(AttachmentMemoryTypes),
                     nameof(ActiveAttachmentMemoryFilterChips), nameof(AttachmentMemoryRemoveFilterHelp),
                     nameof(AttachmentMemoryPrivacyLine), nameof(SelectedSavedSearchDetail), nameof(AdvancedSearchBuilderAccessibilityLabel),
                     nameof(SavedSearchSaveAccountScopeDetail), nameof(SearchFilterSummary),
                     nameof(ComposerAvailabilityMessage),
                     nameof(MailboxScopeStatus), nameof(MailboxScopeAccessibilityLabel),
                     nameof(OpenedReaderContextLabel), nameof(RemoteMessageContentStatus),
                     nameof(MailReceivePreviewTitle), nameof(MailReceivePreviewDetail),
                     nameof(MailReceivePreviewDraftDetail), nameof(MailReceivePreviewQueueDetail),
                     nameof(ImapHistoryStatus), nameof(ImapHistoryProgress), nameof(ImapHistoryAccessibleSummary),
                     nameof(SavedHeadersOnlyMailNotice), nameof(AwaitingRepliesLabel), nameof(AwaitingRepliesHelp),
                     nameof(TrackRepliesAfterSendLabel), nameof(TrackRepliesAfterSendHelp),
                     nameof(PendingSentWatchStatus),
                     nameof(PendingSentRequestsLabel), nameof(PendingSentReviewLabel),
                     nameof(PendingSentStopLabel), nameof(PendingSentStopHelp), nameof(SelectedPendingSentStatus),
                     nameof(PendingSentClearLabel), nameof(PendingSentClearHelp),
                     nameof(McpHelperDraftRetainLabel), nameof(McpHelperDraftDiscardLabel),
                     nameof(McpHelperDraftHelp), nameof(McpHelperDraftStatus),
                     nameof(SelectionLabel),
                     nameof(AwaitingRepliesStatus), nameof(AwaitingDeadlineNotificationStatus),
                     nameof(AwaitingHistoryRemovalOutcome),
                     nameof(PendingSentOutcome),
                     nameof(WatchSelectedSentLabel), nameof(AwaitingRefreshLabel),
                     nameof(AwaitingCloseLabel), nameof(AwaitingCompleteLabel), nameof(AwaitingCancelLabel),
                     nameof(AwaitingRemoveHistoryLabel), nameof(AwaitingRemoveHistoryHelp),
                     nameof(AwaitingDismissUnresolvedLabel), nameof(AwaitingDismissUnresolvedHelp),
                     nameof(AwaitingOpenSourceLabel), nameof(AwaitingOpenObservedReplyLabel),
                     nameof(AwaitingOpenObservedReplyHelp), nameof(AwaitingQualifyReplyLabel),
                     nameof(AwaitingAlertRecordLabel), nameof(AwaitingAlertRecordHelp),
                     nameof(SelectedAlertRecordReview), nameof(AwaitingDeadlineOneLabel),
                     nameof(AwaitingDeadlineThreeLabel), nameof(AwaitingDeadlineSevenLabel), nameof(AwaitingNoDeadlineLabel),
                     nameof(SelectedReplyWatchStatus), nameof(SelectedReplyWatchDeadline),
                     nameof(ReplyDeadlineEditingWatch), nameof(ReplyDeadlineZone), nameof(ReplyDeadlineInputStatus),
                     nameof(ReplyDeadlineDateFormat), nameof(ReplyDeadlineCloseStatus),
                     nameof(ReplyDeadlineRecoveryStatus), nameof(ReplyDeadlineRecoveryHelp),
                     nameof(ReplyDeadlineCheckLabel), nameof(ReplyDeadlineKeepLabel),
                     nameof(ReplyDeadlineResumeLabel), nameof(ReplyDeadlineDiscardLabel),
                     nameof(SelectedUnresolvedReplyStatus), nameof(AwaitingHistoryLabel),
                     nameof(SpecialFolderPolicyStatus), nameof(SpecialFolderPolicyPreviewNavigation),
                     nameof(SpecialFolderPolicyPreviewAllMail) })
        {
            if (!stillOwns()) return false;
            NotifyAppearanceFieldOrMarkDebt(name, LanguageNotificationDebt);
            if (!stillOwns()) return false;
        }
        return NotifyComposerRecipientDefaults(stillOwns) &&
            NotifySettingsIdentityRecovery(stillOwns) && NotifySettingsSenderRecovery(stillOwns) &&
            NotifyNotificationDraftRecovery(stillOwns) &&
            NotifyMailReminderDefaultsRecovery(stillOwns) &&
            NotifyMailRulesEditorRecovery(stillOwns) &&
            NotifyComposerTemplateMetadataRecovery(stillOwns) &&
            NotifyAccountSetupRecovery(stillOwns) &&
            NotifyUndoSendRecovery(stillOwns) &&
            RefreshPeerChatLocalization(stillOwns) &&
             NotifyTaskPriorityLocalization(stillOwns) &&
            NotifyPaneToggleAffordanceChanged(stillOwns) &&
            NotifyInterfaceLanguageCommandAvailability(stillOwns);
    }

    private bool NotifyMailFocusLocalization(Func<bool> stillOwns)
    {
        var localization = ShellLocalization;
        // The original page publishes this one row vector before its visible
        // notifications. Include staged rows without exposing held content.
        var originalRows = loadedMessageRows;
        bool Current() => stillOwns() && !disposed &&
            (statusPresentationActor is null || statusPresentationActor.IsCurrentActor) &&
            ReferenceEquals(ShellLocalization, localization) &&
            ReferenceEquals(loadedMessageRows, originalRows);
        bool Held()
        {
            MarkAppearanceNotificationDebt(LanguageNotificationDebt);
            return false;
        }
        if (!Current()) return Held();
        foreach (var row in originalRows)
        {
            if (!Current()) return Held();
            if (row.InboxMode != InboxPresentationMode.Focus) continue;
            var summary = row.Summary;
            var summaryRevision = row.SummaryRevision;
            bool CurrentRow() => Current() &&
                ReferenceEquals(row.Summary, summary) &&
                row.SummaryRevision == summaryRevision;
            try
            {
                if (!row.RefreshFocusLocalization(localization, CurrentRow))
                    return Held();
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                MarkAppearanceNotificationDebt(LanguageNotificationDebt);
                throw;
            }
        }
        if (!Current()) return Held();
        return true;
    }

    private bool NotifyInterfaceLanguageCommandAvailability(Func<bool> stillOwns)
    {
        if (!stillOwns()) return false;
        NotifyAppearanceFieldOrMarkDebt(nameof(CanChangeInterfaceLanguage), LanguageNotificationDebt);
        if (!stillOwns()) return false;
        try
        {
            UseSystemInterfaceLanguageCommand.NotifyCanExecuteChanged();
            if (!stillOwns()) return false;
            UseEnglishInterfaceLanguageCommand.NotifyCanExecuteChanged();
            return stillOwns();
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            MarkAppearanceNotificationDebt(LanguageNotificationDebt);
            throw;
        }
    }
}
