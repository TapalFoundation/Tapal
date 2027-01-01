using System.Collections.Specialized;
using System.ComponentModel;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private void NotifyMailStateChanged() => NotifyMailStateChanged(null);

    private void NotifyMailStateChanged(Func<bool>? continuation)
    {
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(HasRealAccounts));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(ConnectedAccountCount));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(LocalArchiveCount));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(AccountSourceCountSummary));
        if (continuation?.Invoke() == false) return;
        NotifyOnboardingFinishCopyChanged(continuation);
        if (continuation?.Invoke() == false) return;
        NotifyBulkSelectionStateChanged(continuation);
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(IsSettingsAccountsNoAccountState));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(IsSettingsAccountsConnectedState));
        if (continuation?.Invoke() == false) return;
        _ = NotifySettingsOverviewChanged(continuation);
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(HasSendIdentity));
        if (continuation?.Invoke() == false) return;
        NotifyComposerReadinessChanged(continuation);
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(HasMessages));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(IsNoAccountState));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(IsNoAccountReadyState));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(IsExecutiveHomeVisible));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(IsInboxMailLayoutVisible));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(IsMailToolbarVisible));
        if (continuation?.Invoke() == false) return;
        NotifyRightRailItemStateChanged(continuation);
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(IsMailLoadingState));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(IsMailErrorState));
        if (continuation?.Invoke() == false) return;
        NotifyStartupRecoveryPresentationChanged(continuation);
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(IsMessageListEmpty));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(HasActiveSearch));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(IsShowInboxEscapeNeeded));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(IsAdvancedSearchVisible));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(IsSearchNoResultsState));
        if (continuation?.Invoke() == false) return;
        if (!NotifySearchFolderExpansionChanged(continuation)) return;
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(IsMailboxEmptyState));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(IsNoMessageSelectedState));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(SelectedMailboxTitle));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(MailWindowTitle));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(AdvancedSearchBuilderDetail));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(AdvancedSearchBuilderAccessibilityLabel));
        if (continuation?.Invoke() == false) return;
        NotifyMailboxScopeChanged(continuation: continuation);
        if (continuation?.Invoke() == false) return;
        NotifyConnectedDailyBriefChanged(continuation: continuation);
        if (continuation?.Invoke() == false) return;
        NotifyAiCompanionChanged(continuation);
        if (continuation?.Invoke() == false) return;
        NotifyCleaningStateChanged(continuation);
        if (continuation?.Invoke() == false) return;
        NotifyMessageToolsChanged(continuation);
        if (continuation?.Invoke() == false) return;
        NotifyImapHistory(continuation);
        if (continuation?.Invoke() == false) return;
        NotifyMailReplyWatches(continuation);
        if (continuation?.Invoke() == false) return;
        SyncSpatialShellItems();
    }

    private void NotifyMessagePagingChanged(Func<bool>? continuation = null)
    {
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(CanLoadMoreMessages));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(IsMessagePagingStatusVisible));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(IsSavedHeadersMailFooterVisible));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(MessagePagingSummary));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(LoadMoreMessagesLabel));
        if (continuation?.Invoke() == false) return;
        LoadMoreMessagesCommand.NotifyCanExecuteChanged();
    }

    private void NotifyConnectedDailyBriefChanged(
        SelectedAccountFlight? flight = null, Func<bool>? continuation = null)
    {
        bool Owns() => MayContinueSelectedAccountFlight(flight) &&
            continuation?.Invoke() != false;
        if (!Owns()) return;
        SyncDailyBriefCorrectionSelection(flight, Owns);
        if (!Owns()) return;
        OnPropertyChanged(nameof(IsConnectedDailyBriefVisible));
        if (!Owns()) return;
        OnPropertyChanged(nameof(HasLegacySampleMailbox));
        if (!Owns()) return;
        OnPropertyChanged(nameof(IsSampleMailboxMode));
        if (!Owns()) return;
        OnPropertyChanged(nameof(IsSampleMailboxScope));
        if (!Owns()) return;
        OnPropertyChanged(nameof(IsSampleMailboxBoundaryVisible));
        if (!Owns()) return;
        OnPropertyChanged(nameof(IsExpandedDailyBriefSampleBoundaryVisible));
        if (!Owns()) return;
        OnPropertyChanged(nameof(ConnectedDailyBriefSampleBoundaryTitle));
        if (!Owns()) return;
        OnPropertyChanged(nameof(ConnectedDailyBriefSampleBoundaryDetail));
        if (!Owns()) return;
        OnPropertyChanged(nameof(ConnectedDailyBriefSampleBoundaryAccessibilityLabel));
        if (!Owns()) return;
        OnPropertyChanged(nameof(HasConnectedDailyBriefUnread));
        if (!Owns()) return;
        OnPropertyChanged(nameof(ConnectedDailyBriefEyebrow));
        if (!Owns()) return;
        OnPropertyChanged(nameof(ConnectedDailyBriefCompactLabel));
        if (!Owns()) return;
        OnPropertyChanged(nameof(ConnectedDailyBriefTitle));
        if (!Owns()) return;
        OnPropertyChanged(nameof(ConnectedDailyBriefSummary));
        if (!Owns()) return;
        OnPropertyChanged(nameof(ConnectedDailyBriefAccessibilityLabel));
        if (!Owns()) return;
        OnPropertyChanged(nameof(ConnectedDailyBriefLaneSummary));
        if (!Owns()) return;
        OnPropertyChanged(nameof(ConnectedDailyBriefLaneAccessibilityLabel));
        if (!Owns()) return;
        OnPropertyChanged(nameof(HasConnectedDailyBriefPriorityItem));
        if (!Owns()) return;
        OnPropertyChanged(nameof(IsExpandedDailyBriefPriorityVisible));
        if (!Owns()) return;
        OnPropertyChanged(nameof(ConnectedDailyBriefPriorityLane));
        if (!Owns()) return;
        OnPropertyChanged(nameof(ConnectedDailyBriefPrioritySubject));
        if (!Owns()) return;
        OnPropertyChanged(nameof(ConnectedDailyBriefPrioritySender));
        if (!Owns()) return;
        OnPropertyChanged(nameof(ConnectedDailyBriefPriorityRationale));
        if (!Owns()) return;
        OnPropertyChanged(nameof(IsConnectedDailyBriefPriorityUserCorrected));
        if (!Owns()) return;
        OnPropertyChanged(nameof(ConnectedDailyBriefPriorityCorrectionState));
        if (!Owns()) return;
        OnPropertyChanged(nameof(ConnectedDailyBriefPriorityAccessibilityLabel));
        if (!Owns()) return;
        OnPropertyChanged(nameof(ConnectedDailyBriefCorrectionScopeDetail));
        if (!Owns()) return;
        OnPropertyChanged(nameof(CanOpenDailyBriefPriorityMessage));
        if (!Owns()) return;
        OnPropertyChanged(nameof(CanSaveDailyBriefCorrection));
        if (!Owns()) return;
        OnPropertyChanged(nameof(CanUndoDailyBriefCorrection));
        if (!Owns()) return;
        OnPropertyChanged(nameof(DailyBriefUndoCorrectionHelpText));
        if (!Owns()) return;
        OnPropertyChanged(nameof(DailyBriefLearningSettingsStatus));
        if (!Owns()) return;
        OnPropertyChanged(nameof(ConnectedDailyBriefUnreadMetric));
        if (!Owns()) return;
        OnPropertyChanged(nameof(ConnectedDailyBriefUnreadState));
        if (!Owns()) return;
        OnPropertyChanged(nameof(ConnectedDailyBriefUnreadDetail));
        if (!Owns()) return;
        OnPropertyChanged(nameof(ConnectedDailyBriefUnreadAccessibilityLabel));
        if (!Owns()) return;
        OnPropertyChanged(nameof(ConnectedDailyBriefCleanupMetric));
        if (!Owns()) return;
        OnPropertyChanged(nameof(ConnectedDailyBriefCleanupState));
        if (!Owns()) return;
        OnPropertyChanged(nameof(ConnectedDailyBriefCleanupDetail));
        if (!Owns()) return;
        OnPropertyChanged(nameof(ConnectedDailyBriefCleanupAccessibilityLabel));
        if (!Owns()) return;
        OnPropertyChanged(nameof(ConnectedDailyBriefReminderMetric));
        if (!Owns()) return;
        OnPropertyChanged(nameof(ConnectedDailyBriefReminderState));
        if (!Owns()) return;
        OnPropertyChanged(nameof(ConnectedDailyBriefReminderDetail));
        if (!Owns()) return;
        OnPropertyChanged(nameof(ConnectedDailyBriefReminderAccessibilityLabel));
        if (!Owns()) return;
        OnPropertyChanged(nameof(ConnectedDailyBriefNextAction));
        if (!Owns()) return;
        OpenDailyBriefPriorityMessageCommand.NotifyCanExecuteChanged();
        if (!Owns()) return;
        OpenDailyBriefCorrectionEditorCommand.NotifyCanExecuteChanged();
        if (!Owns()) return;
        SaveDailyBriefCorrectionCommand.NotifyCanExecuteChanged();
        if (!Owns()) return;
        UndoDailyBriefCorrectionCommand.NotifyCanExecuteChanged();
        if (!Owns()) return;
    }

    private void OnMailLoadingPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (string.Equals(e.PropertyName, nameof(LoadingStateViewModel.State), StringComparison.Ordinal) ||
            string.Equals(e.PropertyName, nameof(LoadingStateViewModel.Detail), StringComparison.Ordinal))
        {
            NotifyMailStateChanged(MailLoading.NotificationContinuation);
        }
    }

    private void NotifyMessageToolsChanged() => NotifyMessageToolsChanged(null);

    private void NotifyMessageToolsChanged(Func<bool>? continuation)
    {
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(IsMessageToolsVisible));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(IsMessageHeadersToolVisible));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(IsRawSourceToolVisible));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(MessageToolsToggleLabel));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(CanSaveSelectedMessageAttachments));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(CanRecoverSelectedMessageAttachments));
        if (continuation?.Invoke() == false) return;
        NewJournalFromSelectedMailCommand.NotifyCanExecuteChanged();
        if (continuation?.Invoke() == false) return;
        FindJournalMailNotesCommand.NotifyCanExecuteChanged();
        if (continuation?.Invoke() == false) return;
        NotifyImapHistory(continuation);
        if (continuation?.Invoke() == false) return;
        NotifyMailReplyWatches(continuation);
        if (continuation?.Invoke() == false) return;
        SyncSpatialShellItems();
    }

    private void OnMessagesCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        var generation = mailContentPresentationLeaseGate.Generation;
        bool Owns() => !disposed &&
            mailContentPresentationLeaseGate.Generation == generation;
        bool Step(Action action)
        {
            if (!Owns()) return false;
            action();
            return Owns();
        }
        // A page reservation clears row storage while its checked-row
        // witnesses remain owned by that load. It is not an empty page yet.
        if (Messages.Count == 0 && IsBulkSelectionModeEnabled &&
            !mailContentPresentationLeaseGate.IsHeld &&
            !bulkSelectionScopeReviewRequired)
        {
            if (!Step(() => IsBulkSelectionModeEnabled = false)) return;
        }

        if (!Step(() => OnPropertyChanged(nameof(HasMessages)))) return;
        if (!Step(() => OnPropertyChanged(nameof(IsMessageListEmpty)))) return;
        if (!Step(() => OnPropertyChanged(nameof(IsSearchNoResultsState)))) return;
        if (!Step(() => NotifySearchFolderExpansionChanged(Owns))) return;
        if (!Step(() => OnPropertyChanged(nameof(IsMailboxEmptyState)))) return;
        if (!Step(() => OnPropertyChanged(nameof(IsNoMessageSelectedState)))) return;
        if (!Step(() => OnPropertyChanged(nameof(AdvancedSearchBuilderDetail)))) return;
        if (!Step(() => OnPropertyChanged(nameof(AdvancedSearchBuilderAccessibilityLabel)))) return;
        if (!Step(() => NotifyBulkSelectionStateChanged(Owns))) return;
        if (!Step(() => NotifyMailboxScopeChanged(continuation: Owns))) return;
        if (!Step(() => NotifyConnectedDailyBriefChanged(continuation: Owns))) return;
        _ = Step(() => SyncSpatialShellItems());
    }

    private void OnCleaningGroupsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        EnsureSelectedCleaningGroupIsVisible();
        NotifyCleaningStateChanged();
        NotifyCleaningDecisionQueueChanged();
        SyncSpatialShellItems();
    }

    private void OnCleaningLoadingPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (string.Equals(e.PropertyName, nameof(LoadingStateViewModel.State), StringComparison.Ordinal) ||
            string.Equals(e.PropertyName, nameof(LoadingStateViewModel.Detail), StringComparison.Ordinal))
        {
            NotifyCleaningStateChanged();
            NotifyCleaningDecisionQueueChanged();
        }
    }

    private void NotifyCleaningStateChanged() => NotifyCleaningStateChanged(null);

    private void NotifyCleaningStateChanged(Func<bool>? continuation)
    {
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(IsCleaningLoadingState));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(IsCleaningRateLimitedState));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(IsCleaningErrorState));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(IsCleaningScanCancelledState));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(IsNoCleaningGroups));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(IsNoAccountCleaningEmptyState));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(IsConnectedCleaningEmptyState));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(IsNoVisibleCleaningGroups));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(CleaningPrimaryEmptyTitle));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(CleaningPrimaryEmptyDetail));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(CleaningLoadingTitle));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(CleaningLoadingDetail));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(CleaningScanCancelledTitle));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(CleaningScanCancelledDetail));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(CleaningErrorTitle));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(CleaningErrorDetail));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(CleaningRateLimitedTitle));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(CleaningRateLimitedDetail));
        if (continuation?.Invoke() == false) return;
        NotifyCleaningDetailGuideChanged(continuation);
    }

    private void OnCompanionPanelCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        var continuation = sender switch
        {
            MailRefreshProjectionCollection<AuditLogEntryViewModel> audit when ReferenceEquals(audit, AuditLog) =>
                audit.NotificationContinuation,
            MailRefreshProjectionCollection<CalendarEventViewModel> events when
                ReferenceEquals(events, CalendarEvents) || ReferenceEquals(events, CalendarCancelledOccurrences) =>
                events.NotificationContinuation,
            MailRefreshProjectionCollection<CalendarConflictViewModel> conflicts when ReferenceEquals(conflicts, CalendarConflicts) =>
                conflicts.NotificationContinuation,
            FilesVisibleRowsCollection files when ReferenceEquals(files, AttachmentMemoryItems) =>
                files.NotificationContinuation,
            MailRefreshProjectionCollection<LocalModelViewModel> models when ReferenceEquals(models, LocalModels) =>
                models.NotificationContinuation,
            MailRefreshProjectionCollection<AiSemanticSearchHitViewModel> hits when ReferenceEquals(hits, SemanticSearchResults) =>
                hits.NotificationContinuation,
            MailRefreshProjectionCollection<AiApprovalItemViewModel> approvals when ReferenceEquals(approvals, AiApprovalQueue) =>
                approvals.NotificationContinuation,
            _ => null
        };
        if (continuation?.Invoke() == false) return;
        NotifyCalendarCompanionChanged(continuation);
        if (continuation?.Invoke() == false) return;
        NotifyContactsCompanionChanged(continuation);
        if (continuation?.Invoke() == false) return;
        NotifyTasksCompanionChanged(continuation);
        if (continuation?.Invoke() == false) return;
        NotifyAttachmentMemoryChanged(continuation: continuation);
        if (continuation?.Invoke() == false) return;
        NotifyAiCompanionChanged(continuation);
        if (continuation?.Invoke() == false) return;
        NotifyMcpCompanionChanged(continuation);
        if (continuation?.Invoke() == false) return;
        NotifyAuditReviewChanged(continuation);
    }

    private void NotifyAuditReviewChanged() => NotifyAuditReviewChanged(null);

    private void NotifyAuditReviewChanged(Func<bool>? continuation)
    {
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(AuditCompanionSummary));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(AuditReviewBadge));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(AuditReviewTitle));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(AuditReviewDetail));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(AuditReviewNextStep));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(AuditReviewSafetyNote));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(AuditReviewAccessibilityLabel));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(AuditReviewMetrics));
    }

    private void OnCompanionLoadingPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (string.Equals(e.PropertyName, nameof(LoadingStateViewModel.State), StringComparison.Ordinal) ||
            string.Equals(e.PropertyName, nameof(LoadingStateViewModel.Detail), StringComparison.Ordinal))
        {
            var continuation = sender is LoadingStateViewModel loading &&
                (ReferenceEquals(loading, FilesLoading) || ReferenceEquals(loading, AiLoading))
                ? loading.NotificationContinuation : null;
            if (continuation?.Invoke() == false) return;
            NotifyCalendarCompanionChanged(continuation);
            if (continuation?.Invoke() == false) return;
            NotifyContactsCompanionChanged(continuation);
            if (continuation?.Invoke() == false) return;
            NotifyTasksCompanionChanged(continuation);
            if (continuation?.Invoke() == false) return;
            NotifyAttachmentMemoryChanged(continuation: continuation);
            if (continuation?.Invoke() == false) return;
            NotifyAiCompanionChanged(continuation);
        }
    }

    private void NotifyTasksCompanionChanged() => NotifyTasksCompanionChanged(null);

    private void NotifyTasksCompanionChanged(Func<bool>? continuation)
    {
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(IsTasksLoadingState));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(IsTasksErrorState));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(HasVisibleLocalTasks));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(IsLocalTasksEmptyState));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(CanLoadMoreLocalTasks));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(HasSelectedLocalTask));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(IsLocalTaskEditorOpen));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(IsLocalTaskEditorSurfaceActive));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(CanSaveLocalTask));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(CanReturnToLocalTaskSource));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(CanDeleteLocalTask));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(CanRequestLocalTaskWritebackReview));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(CanKeepLocalTaskLocal));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(TasksCompanionTitle));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(TasksCompanionSummary));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(LocalTaskWorkspaceScopeTitle));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(LocalTaskWorkspaceSummary));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(LocalTaskEditorTitle));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(LocalTaskEditorHelpText));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(LocalTaskSourceSummary));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(LocalTaskWritebackSummary));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(LocalTaskPrivacyLine));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(TaskReminderNotificationStatus));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(IsLocalTaskInboxView));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(HasVisibleTaskWorkspaceRows));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(IsTaskWorkspaceEmpty));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(LocalTaskWorkspaceDetail));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(LocalTaskWorkspaceEmptyTitle));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(LocalTaskWorkspaceEmptyDetail));
        if (continuation?.Invoke() == false) return;
        NotifyTaskWorkspaceAvailability(continuation);
        if (continuation?.Invoke() == false) return;
        LoadMoreLocalTasksCommand.NotifyCanExecuteChanged();
    }

    private void NotifyCalendarCompanionChanged() => NotifyCalendarCompanionChanged(null);

    private void NotifyCalendarCompanionChanged(Func<bool>? continuation)
    {
        if (continuation is not null && !continuation()) return;
        NotifyCalendarMutationChanged(continuation);
        if (continuation is not null && !continuation()) return;
        OnPropertyChanged(nameof(IsCalendarLoadingState));
        if (continuation is not null && !continuation()) return;
        OnPropertyChanged(nameof(IsCalendarErrorState));
        if (continuation is not null && !continuation()) return;
        OnPropertyChanged(nameof(HasVisibleCalendarEvents));
        if (continuation is not null && !continuation()) return;
        OnPropertyChanged(nameof(IsCalendarEmptyState));
        if (continuation is not null && !continuation()) return;
        OnPropertyChanged(nameof(CalendarCompanionTitle));
        if (continuation is not null && !continuation()) return;
        OnPropertyChanged(nameof(CalendarCompanionSummary));
        if (continuation is not null && !continuation()) return;
        OnPropertyChanged(nameof(CalendarStateCards));
        if (continuation is not null && !continuation()) return;
        OnPropertyChanged(nameof(CalendarBoardTitle));
        if (continuation is not null && !continuation()) return;
        OnPropertyChanged(nameof(CalendarBoardDetail));
        if (continuation is not null && !continuation()) return;
        OnPropertyChanged(nameof(CalendarBoardNextStep));
        if (continuation is not null && !continuation()) return;
        OnPropertyChanged(nameof(CalendarBoardRangeLabel));
        if (continuation is not null && !continuation()) return;
        OnPropertyChanged(nameof(CalendarBoardEventCountLabel));
        if (continuation is not null && !continuation()) return;
        OnPropertyChanged(nameof(CalendarBoardSelectedLabel));
        if (continuation is not null && !continuation()) return;
        OnPropertyChanged(nameof(CalendarBoardAccessibilityLabel));
        if (continuation is not null && !continuation()) return;
        OnPropertyChanged(nameof(CalendarInviteSummary));
        if (continuation is not null && !continuation()) return;
        OnPropertyChanged(nameof(CalendarInviteDetail));
        if (continuation is not null && !continuation()) return;
        OnPropertyChanged(nameof(CalendarInviteAccessibilityLabel));
        if (continuation is not null && !continuation()) return;
        OnPropertyChanged(nameof(CanExportSelectedCalendarInvite));
        if (continuation is not null && !continuation()) return;
        OnPropertyChanged(nameof(CanEditSelectedCalendarSeries));
        if (continuation is not null && !continuation()) return;
        OnPropertyChanged(nameof(HasCalendarCancelledOccurrences));
        if (continuation is not null && !continuation()) return;
        OnPropertyChanged(nameof(CanRestoreSelectedCalendarCancellation));
        if (continuation is not null && !continuation()) return;
        OnPropertyChanged(nameof(HasCalendarConflicts));
        if (continuation is not null && !continuation()) return;
        OnPropertyChanged(nameof(SelectedCalendarConflictCount));
        if (continuation is not null && !continuation()) return;
        OnPropertyChanged(nameof(CalendarAvailabilitySummary));
        if (continuation is not null && !continuation()) return;
        OnPropertyChanged(nameof(CalendarAvailabilityDetail));
        if (continuation is not null && !continuation()) return;
        OnPropertyChanged(nameof(CalendarAvailabilityAccessibilityLabel));
        if (continuation is not null && !continuation()) return;
        OnPropertyChanged(nameof(CalendarCancellationSummary));
        if (continuation is not null && !continuation()) return;
        OnPropertyChanged(nameof(CalendarCancellationDetail));
        if (continuation is not null && !continuation()) return;
        OnPropertyChanged(nameof(CalendarCancellationAccessibilityLabel));
        if (continuation is not null && !continuation()) return;
        OnPropertyChanged(nameof(HasCalendarReminderAlerts));
        if (continuation is not null && !continuation()) return;
        OnPropertyChanged(nameof(DueCalendarReminderAlertCount));
        if (continuation is not null && !continuation()) return;
        OnPropertyChanged(nameof(CanSendDueCalendarReminderNotifications));
        if (continuation is not null && !continuation()) return;
        OnPropertyChanged(nameof(CalendarReminderAlertSummary));
        if (continuation is not null && !continuation()) return;
        OnPropertyChanged(nameof(CalendarReminderAlertDetail));
        if (continuation is not null && !continuation()) return;
        OnPropertyChanged(nameof(CalendarReminderAlertAccessibilityLabel));
        if (continuation is not null && !continuation()) return;
        OnPropertyChanged(nameof(SelectedMessageCalendarInviteAttachments));
        if (continuation is not null && !continuation()) return;
        OnPropertyChanged(nameof(HasSelectedMessageCalendarInviteAttachments));
        if (continuation is not null && !continuation()) return;
        OnPropertyChanged(nameof(CanImportSelectedMessageCalendarInvites));
        if (continuation is not null && !continuation()) return;
        OnPropertyChanged(nameof(SelectedMessageCalendarInviteSummary));
        if (continuation is not null && !continuation()) return;
        OnPropertyChanged(nameof(SelectedMessageCalendarInviteDetail));
        if (continuation is not null && !continuation()) return;
        OnPropertyChanged(nameof(SelectedMessageCalendarInviteAccessibilityLabel));
        if (continuation is not null && !continuation()) return;
        OnPropertyChanged(nameof(CalendarRsvpReplyDetail));
        if (continuation is not null && !continuation()) return;
        OnPropertyChanged(nameof(CalendarRsvpAccessibilityLabel));
        if (continuation is not null && !continuation()) return;
        OnPropertyChanged(nameof(CanExportCalendarRsvpReply));
        if (continuation is not null && !continuation()) return;
        OnPropertyChanged(nameof(CanPrepareCalendarRsvpMailDraft));
        if (continuation is not null && !continuation()) return;
        OnPropertyChanged(nameof(CalendarCrossAccountFreeBusySummary));
    }

    private void NotifyContactsCompanionChanged() => NotifyContactsCompanionChanged(null);

    private void NotifyContactsCompanionChanged(Func<bool>? continuation)
    {
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(ContactsCompanionTitle));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(ContactsCompanionSummary));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(ContactsStateCards));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(IsContactsLoadingState));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(IsContactsErrorState));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(HasVisibleContacts));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(IsContactsEmptyState));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(IsContactsNoResultsState));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(ContactsEmptyTitle));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(ContactsEmptyDetail));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(ContactsFeaturedName));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(ContactsFeaturedEmail));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(HasContactsFeaturedContact));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(ContactsFeaturedCardTitle));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(ContactsFeaturedAvatarInitials));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(ContactsFeaturedAvatarColor));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(ContactsFeaturedAvatarPhotoSource));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(ContactsFeaturedCanDisplayAvatarPhoto));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(ContactsFeaturedShowAvatarInitials));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(ContactsFeaturedAvatarPhotoLabel));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(ContactsFeaturedAvatarAccessibilityLabel));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(ContactsFeaturedOrganization));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(ContactsFeaturedNotes));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(ContactsFeaturedFavoriteLabel));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(ContactsFeaturedFavoriteActionLabel));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(ContactsFeaturedSenderSafetyLabel));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(ContactsFeaturedSenderSafetyDetail));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(ContactsFeaturedSenderSafetyNote));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(ContactsFeaturedProviderLinkLabel));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(ContactsFeaturedProviderLinkDetail));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(ContactsFeaturedProviderWritebackLabel));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(ContactsFeaturedProviderWritebackDetail));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(ContactsFeaturedProviderFolderLabel));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(ContactsFeaturedProviderFolderDetail));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(HasContactProviderFolderOptions));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(CanRefreshContactProviderFolders));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(CanApplyContactProviderFolder));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(SelectedContactProviderFolder));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(ContactsFeaturedProviderFolderStatus));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(ContactsFeaturedProviderFolderRecoveryAction));
        if (continuation?.Invoke() == false) return;
        NotifySelectedGraphContactFolderSyncChanged(continuation: continuation);
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(ContactsFeaturedProviderPhotoLabel));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(ContactsFeaturedProviderPhotoDetail));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(ContactsFeaturedProviderPhotoActionLabel));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(CanFetchContactsFeaturedProviderPhoto));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(ContactsFeaturedProviderPhotoStatus));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(ContactsFeaturedProviderPhotoRecoveryAction));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(CanReviewContactsFeaturedProviderWriteback));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(HasContactProviderWritebackAccountOptions));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(SelectedContactProviderWritebackAccount));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(CanConfirmContactsFeaturedProviderWriteback));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(ContactsFeaturedProviderWritebackStatus));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(ContactsFeaturedProviderWritebackRecoveryAction));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(IsContactProviderWritebackConfirmationOpen));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(ContactProviderWritebackConfirmationText));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(CanSaveContactsFeaturedSenderSafety));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(ContactsFeaturedHistory));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(ContactsFeaturedLastMessage));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(ContactsFeaturedAccessibilityLabel));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(HasContactMergeCandidates));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(ContactMergeSummary));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(ContactMergeAccessibilityLabel));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(CanMergeSelectedContactDuplicate));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(CanKeepSelectedContactDuplicateSeparate));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(ContactsBoardTitle));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(ContactsBoardDetail));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(ContactsBoardNextStep));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(ContactsBoardCountLabel));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(ContactsBoardSearchLabel));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(ContactsBoardSelectedLabel));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(ContactsBoardAccessibilityLabel));
    }

    private void OnContactMergeCandidatesCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        NotifyContactsCompanionChanged();
    }

    private void NotifyAiCompanionChanged() => NotifyAiCompanionChanged(null);

    private void NotifyAiCompanionChanged(Func<bool>? continuation)
    {
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(AiCompanionSummary));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(IsAiLoadingState));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(IsAiErrorState));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(IsAiReadyState));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(AiSafetySummary));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(AiDecisionTitle));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(AiDecisionDetail));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(AiDecisionNextStep));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(AiDecisionPrivacyNote));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(AiDecisionAccessibilityLabel));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(AiDecisionCards));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(AiLoadingTitle));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(AiLoadingDetail));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(AiErrorTitle));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(AiErrorDetail));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(HasLocalModels));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(IsLocalModelsEmptyState));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(LocalModelsEmptyDetail));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(AssistantSetupTitle));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(AssistantSetupDetail));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(AssistantSetupNextStep));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(AssistantSetupStatus));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(AssistantSetupSafetyNote));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(AssistantSetupAdvancedHint));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(AssistantSetupAccessibilityLabel));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(IsAiNoAccountGuideVisible));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(IsAiActionWorkspaceVisible));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(AiNoAccountGuideTitle));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(AiNoAccountGuideDetail));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(AiNoAccountGuideAccessibilityLabel));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(HasSemanticSearchResults));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(IsSemanticSearchNoResultsState));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(SemanticSearchEmptyTitle));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(SemanticSearchEmptyDetail));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(MeaningSearchStatus));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(MeaningSearchPrivacyNote));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(HasAiPriorityItems));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(IsAiPriorityEmptyState));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(AiPriorityEmptyDetail));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(HasAiApprovalItems));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(AssistantBirdState));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(AssistantBirdStatusLabel));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(HasPendingAiApprovals));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(IsAiApprovalEmptyState));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(AiApprovalQueueSummary));
    }

    private void OnCompanionMcpStatusPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (string.Equals(e.PropertyName, nameof(McpStatusViewModel.Transport), StringComparison.Ordinal) ||
            string.Equals(e.PropertyName, nameof(McpStatusViewModel.State), StringComparison.Ordinal))
        {
            OnPropertyChanged(nameof(McpCompanionSummary));
            NotifyMcpCompanionChanged();
        }
    }

    private void NotifyMcpCompanionChanged() => NotifyMcpCompanionChanged(null);

    private void NotifyMcpCompanionChanged(Func<bool>? continuation)
    {
        string[] properties =
        [
            nameof(McpCompanionSummary), nameof(HelperReadinessTitle), nameof(HelperReadinessDetail),
            nameof(HelperReadinessCards), nameof(HelperReadinessNextStep), nameof(HelperReadinessSafetyNote),
            nameof(HelperReadinessAccessibilityLabel), nameof(HelperServiceTitle), nameof(HelperServiceDetail),
            nameof(HelperAppSetupSummary), nameof(McpTrustSummary), nameof(McpClientListSummary),
            nameof(McpTargetSummary), nameof(McpAccessPassSummary), nameof(HasMcpClients),
            nameof(IsMcpClientsEmptyState), nameof(HasMcpConnectionTargets), nameof(IsMcpConnectionTargetsEmptyState),
            nameof(HasMcpGeneratedConfig), nameof(CanShowMcpManualEntry), nameof(McpManualConfigPath),
            nameof(McpManualSetupGuidance), nameof(IsMcpGeneratedConfigEmptyState), nameof(HasMcpConfigPreview),
            nameof(HasMcpConfigApproval), nameof(IsMcpConfigPreviewEmptyState), nameof(McpConfigPreviewEmptyDetail),
            nameof(McpGeneratedConfigEmptyDetail), nameof(HasMcpOneTimeToken), nameof(HasSelectedMcpClient)
        ];
        foreach (var property in properties)
        {
            if (!CanContinueMcpProjection || continuation?.Invoke() == false) return;
            OnPropertyChanged(property);
        }
        if (CanContinueMcpProjection && continuation?.Invoke() != false)
            _ = NotifySettingsOverviewChanged(continuation);
    }

    private void OnSettingsOverviewCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (ReferenceEquals(sender, SyncBacklog))
        {
            NotifySyncBacklogStateChanged(
                ((MailRefreshProjectionCollection<SyncBacklogItemViewModel>)SyncBacklog).NotificationContinuation);
            return;
        }

        if (ReferenceEquals(sender, MailReminders))
        {
            NotifyMailSettingsSummariesChanged();
            return;
        }

        if (ReferenceEquals(sender, ComposerTemplates))
        {
            NotifyWritingSettingsSummariesChanged();
            return;
        }

        if (ReferenceEquals(sender, MailRules) || ReferenceEquals(sender, MailRulePreview))
        {
            NotifyRulesSettingsSummariesChanged();
            return;
        }

        if (ReferenceEquals(sender, SenderPreferences))
        {
            NotifyMailSafetyChanged();
            return;
        }

        NotifySettingsOverviewChanged();
    }

    private long mailImportReviewNotificationRevision;

    private void OnMailImportReviewItemsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (disposed || !ReferenceEquals(sender, MailImportReviewItems)) return;
        NotifyMailImportReviewItemsStateChanged();
    }

    private void NotifyMailImportReviewItemsStateChanged()
    {
        var items = MailImportReviewItems;
        if (disposed) return;
        var revision = Interlocked.Increment(ref mailImportReviewNotificationRevision);
        bool OwnsNotice() => !disposed && ReferenceEquals(items, MailImportReviewItems) &&
            Interlocked.Read(ref mailImportReviewNotificationRevision) == revision;

        // Each property invalidates the current collection-derived getter; no
        // old row/context value is published. Attempt the distinct notices once
        // even after an earlier subscriber throws, without replaying that event.
        Exception? firstFailure = null;
        string[] properties =
        [
            nameof(HasMailImportReviewItems),
            nameof(IsMailImportReviewEmptyState),
            nameof(MailImportReviewSummary)
        ];
        foreach (var property in properties)
        {
            if (!OwnsNotice()) break;
            try { OnPropertyChanged(property); }
            catch (Exception error) { firstFailure ??= error; }
        }
        if (OwnsNotice())
        {
            try { _ = NotifySettingsOverviewChanged(OwnsNotice); }
            catch (Exception error) { firstFailure ??= error; }
        }
        // A nested collection event or disposal may stop the old tail, but
        // cannot discard a failure already received by this invocation.
        if (firstFailure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(firstFailure).Throw();
    }

    private void NotifySyncBacklogStateChanged(Func<bool>? continuation = null)
    {
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(HasSyncBacklogItems));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(IsSyncBacklogEmptyState));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(HasSelectedSyncBacklogItem));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(CanCancelSelectedSyncBacklogItem));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(CanRetrySelectedSyncBacklogItem));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(ReviewedOperationRetryConfirmationTitle));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(ReviewedOperationRetryConfirmationDetail));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(IsSyncBacklogWorkPaused));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(IsSyncBacklogWorkNeedsReview));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(IsSyncBacklogWorkConflict));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(IsSyncBacklogWorkScheduled));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(IsSyncBacklogWorkReady));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(SyncBacklogWorkBadge));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(SyncBacklogWorkTitle));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(SyncBacklogWorkDetail));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(SyncBacklogWorkNextStep));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(SyncBacklogWorkSafetyNote));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(SyncBacklogWorkAccessibilityLabel));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(SyncBacklogCancelActionLabel));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(SyncBacklogCancelActionHelpText));
        _ = NotifySettingsOverviewChanged(continuation);
    }

    private void OnLabelTargetsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        Interlocked.Increment(ref labelCategoryTargetsRevision);
        OnPropertyChanged(nameof(LabelCategoryManagerSummary));
        NotifyMailSettingsSummariesChanged();
    }

    private bool NotifySettingsOverviewChanged(Func<bool>? stillCurrent = null)
    {
        if (stillCurrent is not null && !stillCurrent()) return false;
        OnPropertyChanged(nameof(SettingsSectionOverviewTitle));
        if (stillCurrent is not null && !stillCurrent()) return false;
        OnPropertyChanged(nameof(SettingsSectionOverviewDetail));
        if (stillCurrent is not null && !stillCurrent()) return false;
        OnPropertyChanged(nameof(SettingsSectionOverviewState));
        if (stillCurrent is not null && !stillCurrent()) return false;
        OnPropertyChanged(nameof(SettingsSectionOverviewNextStep));
        if (stillCurrent is not null && !stillCurrent()) return false;
        OnPropertyChanged(nameof(SettingsSectionOverviewSafetyNote));
        return stillCurrent is null || stillCurrent();
    }

    private void NotifyNotificationSettingsChanged(
        bool refreshPendingState, Func<bool>? continuation = null)
    {
        var owner = CaptureNotificationEditorPresentation();
        bool Owns() => OwnsNotificationEditorPresentation(owner) &&
            continuation?.Invoke() != false;
        if (!Owns()) return;
        if (refreshPendingState)
        {
            HasNotificationSettingsPendingChanges = NotificationSettingsHasPendingState();
            if (!Owns()) return;
        }

        OnPropertyChanged(nameof(NotificationsSettingsOverviewState));
        if (!Owns()) return;
        OnPropertyChanged(nameof(NotificationsSettingsBadgeStatus));
        if (!Owns()) return;
        OnPropertyChanged(nameof(NotificationsSettingsPrivacyStatus));
        if (!Owns()) return;
        OnPropertyChanged(nameof(NotificationsSettingsFocusStatus));
        if (!Owns()) return;
        OnPropertyChanged(nameof(NotificationSoundStatusText));
        if (!Owns()) return;
        OnPropertyChanged(nameof(NotificationsSettingsQuietHoursStatus));
        if (!Owns()) return;
        OnPropertyChanged(nameof(NotificationsSettingsInterruptionStatus));
        if (!Owns()) return;
        OnPropertyChanged(nameof(NotificationsSettingsSavedStatus));
        if (!Owns()) return;
        OnPropertyChanged(nameof(NotificationsSettingsPreviewText));
        if (!Owns()) return;
        NotifySettingsOverviewChanged(Owns);
    }

    private void NotifyViewingSettingsSummariesChanged()
    {
        OnPropertyChanged(nameof(ViewingSettingsOverviewState));
        OnPropertyChanged(nameof(ViewingSettingsListStatus));
        OnPropertyChanged(nameof(ViewingSettingsReadStateStatus));
        OnPropertyChanged(nameof(ViewingSettingsReaderStatus));
        OnPropertyChanged(nameof(ViewingSettingsIdentityStatus));
        NotifySettingsOverviewChanged();
    }

    private bool NotifyMailSettingsSummariesChanged(Func<bool>? stillCurrent = null)
    {
        if (stillCurrent is not null && !stillCurrent()) return false;
        OnPropertyChanged(nameof(MailSettingsOverviewState));
        if (stillCurrent is not null && !stillCurrent()) return false;
        OnPropertyChanged(nameof(MailSettingsReminderStatus));
        if (stillCurrent is not null && !stillCurrent()) return false;
        OnPropertyChanged(nameof(MailSettingsFollowUpStatus));
        if (stillCurrent is not null && !stillCurrent()) return false;
        OnPropertyChanged(nameof(MailSettingsLabelStatus));
        if (stillCurrent is not null && !stillCurrent()) return false;
        return NotifySettingsOverviewChanged(stillCurrent);
    }

    private void NotifyWritingSettingsSummariesChanged()
    {
        OnPropertyChanged(nameof(WritingSettingsOverviewState));
        OnPropertyChanged(nameof(WritingSettingsIdentityStatus));
        OnPropertyChanged(nameof(WritingSettingsTemplateStatus));
        OnPropertyChanged(nameof(WritingSettingsVacationStatus));
        NotifySettingsOverviewChanged();
    }

    private void NotifyRulesSettingsSummariesChanged(Func<bool>? stillCurrent = null)
    {
        if (!NotifyMailRulesEditorRecovery(stillCurrent)) return;
        if (stillCurrent is not null && !stillCurrent()) return;
        OnPropertyChanged(nameof(RulesSettingsOverviewState));
        if (stillCurrent is not null && !stillCurrent()) return;
        OnPropertyChanged(nameof(RulesSettingsSavedStatus));
        if (stillCurrent is not null && !stillCurrent()) return;
        OnPropertyChanged(nameof(RulesSettingsDraftStatus));
        if (stillCurrent is not null && !stillCurrent()) return;
        OnPropertyChanged(nameof(MailRuleScopeSummary));
        if (stillCurrent is not null && !stillCurrent()) return;
        OnPropertyChanged(nameof(IsFutureMailRuleIntentVisible));
        if (stillCurrent is not null && !stillCurrent()) return;
        OnPropertyChanged(nameof(IsLegacyMailRuleEditorVisible));
        if (stillCurrent is not null && !stillCurrent()) return;
        OnPropertyChanged(nameof(IsLegacyMailRuleEditorEditable));
        if (stillCurrent is not null && !stillCurrent()) return;
        OnPropertyChanged(nameof(FutureMailRuleIntentHeading));
        if (stillCurrent is not null && !stillCurrent()) return;
        OnPropertyChanged(nameof(FutureMailRuleIntentHelp));
        if (stillCurrent is not null && !stillCurrent()) return;
        OnPropertyChanged(nameof(FutureMailRuleManagementHelp));
        if (stillCurrent is not null && !stillCurrent()) return;
        OnPropertyChanged(nameof(CanManageFutureMailRouting));
        if (stillCurrent is not null && !stillCurrent()) return;
        ManageFutureMailRoutingCommand.NotifyCanExecuteChanged();
        if (stillCurrent is not null && !stillCurrent()) return;
        OnPropertyChanged(nameof(FutureMailRuleIntentScope));
        if (stillCurrent is not null && !stillCurrent()) return;
        OnPropertyChanged(nameof(RulesSettingsPreviewStatus));
        if (stillCurrent is not null && !stillCurrent()) return;
        NotifySettingsOverviewChanged(stillCurrent);
    }

    private void EnsureSelectedCleaningGroupIsVisible(string? preferredGroupId = null)
    {
        var visible = VisibleCleaningGroups;
        var selectedId = preferredGroupId ?? SelectedCleaningGroup?.Id;
        if (!string.IsNullOrWhiteSpace(selectedId))
        {
            var preferred = visible.FirstOrDefault(group => string.Equals(group.Id, selectedId, StringComparison.Ordinal));
            if (preferred is not null)
            {
                SelectedCleaningGroup = preferred;
                return;
            }
        }

        if (SelectedCleaningGroup is not null &&
            visible.Any(group => string.Equals(group.Id, SelectedCleaningGroup.Id, StringComparison.Ordinal)))
        {
            return;
        }

        SelectedCleaningGroup = visible.FirstOrDefault();
    }

    private void NotifyCleaningDecisionQueueChanged() => NotifyCleaningDecisionQueueChanged(null);

    private void NotifyCleaningDecisionQueueChanged(Func<bool>? continuation)
    {
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(HasCleaningGroups));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(IsNoCleaningGroups));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(VisibleCleaningGroups));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(HasVisibleCleaningGroups));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(IsNoVisibleCleaningGroups));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(CleaningDecisionQueueSummary));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(CleaningDecisionQueueCountLabel));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(SelectedCleaningDecisionSummary));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(SelectedCleaningActionImpactSummary));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(SelectedCleaningProviderCapabilitySummary));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(SelectedCleaningApprovalChecklist));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(CanApplyCleaningAction));
        if (continuation?.Invoke() == false) return;
        NotifyCleaningDetailGuideChanged(continuation);
        if (continuation?.Invoke() == false) return;
        NotifyCleaningDashboardChanged(continuation);
        if (continuation?.Invoke() == false) return;
        NotifyConnectedDailyBriefChanged(continuation: continuation);
    }

    private void NotifyCleaningDetailGuideChanged() => NotifyCleaningDetailGuideChanged(null);

    private void NotifyCleaningDetailGuideChanged(Func<bool>? continuation)
    {
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(IsCleaningDetailGuideVisible));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(CleaningDetailGuideTitle));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(CleaningDetailGuideDetail));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(CleaningDetailGuideAccessibilityLabel));
    }

    private void NotifyCleaningDashboardChanged() => NotifyCleaningDashboardChanged(null);

    private void NotifyCleaningDashboardChanged(Func<bool>? continuation)
    {
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(CleaningWorkspaceSidebarSummary));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(CleaningDashboardTitle));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(CleaningDashboardDetail));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(CleaningDashboardNextStep));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(CleaningDashboardSafetyNote));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(CleaningDashboardAccessibilityLabel));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(CleaningStageSteps));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(CleaningStageMapAccessibilityLabel));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(CleaningDashboardMetrics));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(CleaningDashboardSummaryMetrics));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(CleaningDashboardDetailMetrics));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(IsCleaningOperationalDetailsPresented));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(CleaningOperationalDetailsOpacity));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(CleaningOperationalDetailsMaxHeight));
    }

    private void NotifyComposerReadinessChanged() => NotifyComposerReadinessChanged(null);

    private void NotifyComposerReadinessChanged(Func<bool>? continuation)
    {
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(CanQueueComposerOperation));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(CanSendComposerOperation));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(CanConfirmComposerSendReview));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(IsComposerActionBlocked));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(ComposerAvailabilityMessage));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(ComposerRecipientCount));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(HasComposerRecipients));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(HasInvalidComposerRecipients));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(ComposerReadinessTitle));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(ComposerReadinessDetail));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(ComposerIdentityStatus));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(ComposerRecipientStatus));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(ComposerAttachmentStatus));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(ComposerProviderSendSizeGuidance));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(HasComposerLargeAttachmentWarning));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(ComposerExceedsProviderSendCap));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(ComposerDraftProtectionStatus));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(ComposerFormattedPreviewBlocks));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(HasComposerFormattedPreview));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(ComposerFormattedPreviewStatus));
        if (continuation?.Invoke() == false || !NotifyComposerRecipientDefaults(continuation)) return;
        SaveDraftCommand.NotifyCanExecuteChanged();
        if (continuation?.Invoke() == false) return;
        ScheduleDraftCommand.NotifyCanExecuteChanged();
        if (continuation?.Invoke() == false) return;
        SendCommand.NotifyCanExecuteChanged();
        if (continuation?.Invoke() == false) return;
        SendLaterCommand.NotifyCanExecuteChanged();
        if (continuation?.Invoke() == false) return;
        ConfirmComposerSendReviewCommand.NotifyCanExecuteChanged();
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(CanContinueCurrentComposerDraft));
        if (continuation?.Invoke() == false) return;
        ContinueCurrentComposerDraftCommand.NotifyCanExecuteChanged();
        if (continuation?.Invoke() == false) return;
        NotifyComposerPreservedInputChanged(continuation);
    }

    private void NotifyComposerRecoveryVisibilityChanged() => NotifyComposerRecoveryVisibilityChanged(null);

    private void NotifyComposerRecoveryVisibilityChanged(Func<bool>? continuation)
    {
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(IsComposerRecoveryBannerVisible));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(IsComposerRecoveryInlineVisible));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(CanContinueCurrentComposerDraft));
        if (continuation?.Invoke() == false) return;
        ContinueCurrentComposerDraftCommand.NotifyCanExecuteChanged();
        if (continuation?.Invoke() == false) return;
        NotifyComposerPreservedInputChanged(continuation);
    }

}
