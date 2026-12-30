using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Tapal.Ai;
using Tapal.App.Diagnostics;
using Tapal.App.Services;
using Tapal.Core.Calendar;
using Tapal.Core.Contacts;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Core.Intelligence;
using Tapal.Core.Mime;
using Tapal.Core.Product;
using Tapal.Core.Security;
using Tapal.Data.Store;
using Tapal.Data.Store.Blob;
using Tapal.Data.Store.Sqlite;
using Tapal.Import.AppleMail;
using Tapal.Import.Thunderbird;
using Tapal.Mcp;
using Tapal.Mime;
using Tapal.Platform;
using Tapal.Providers.ImapSmtp.Configuration;
using Tapal.Providers.ImapSmtp.Protocol;
using Tapal.Providers.ImapSmtp.Sync;
using Tapal.Providers.Gmail;
using Tapal.Providers.Graph;
using Tapal.Release;

namespace Tapal.App.ViewModels;

// A returned handler is not proof that a rule changed mail. Keep the native
// attempt's admission outcome separate from the Rules domain status.
public enum NativeRulesAttemptDisposition { None, Held, AdmissionFaulted, HandlerReturned, HandlerFaulted, PresentationUnconfirmed }

// Only source-authored categories and counts cross into the native Rules tree.
// User rule text, file paths, and the mutable MailRuleStatus never do.
public enum NativeRulesDomainOutcome
{
    NotRecorded, NoChange, SnapshotUnavailable, NeedsRuleInput, NeedsSelection,
    ApplyAdmissionHeld, NoSavedRules, CoreCanceled, CoreFailed, PreviewReady,
    DryRunReady, SaveAcknowledged, DeleteAcknowledged, ReorderAcknowledged, ExportAcknowledged,
    ImportAcknowledged, ImportUnconfirmed, ApplySettled, ApplyUnconfirmed, EditorReviewRequired,
    OriginalUndoLocalAcknowledged, OriginalUndoHeld, OriginalUndoUnconfirmed
}

public sealed record NativeRulesAttemptResult(
    long AttemptId, string Action, NativeRulesAttemptDisposition Disposition,
    NativeRulesDomainOutcome DomainOutcome = NativeRulesDomainOutcome.NotRecorded,
    int ItemCount = 0, int SkippedCount = 0, int HeldCount = 0,
    int HeldImportedRulesCount = 0, bool ReviewRequired = false);

// Distinguish a rejected presentation mutation from an action failure. The
// actor-bound setter is not installed yet; this type is a native catch boundary.
internal sealed class StatusPresentationAffinityException : InvalidOperationException
{
    internal StatusPresentationAffinityException()
        : base("Status presentation requires its bound actor.") { }

    // A Rules handler may have acknowledged durable work before presentation
    // failed. Keep its content-free result on the original tracked exception.
    internal NativeRulesAttemptResult? RulesObservation { get; private set; }

    internal void PreserveRulesObservation(NativeRulesAttemptResult observation) =>
        RulesObservation ??= observation;
}

public sealed partial class MainWindowViewModel
{
    // The bridge checks UI access separately. An unbound VM keeps its legacy
    // policy, while a bound headless or off-actor VM cannot own a Mac overlay.
    internal bool IsNativeAccessibilityBridgeBindingEligible =>
        AllowsAppEffect(TapalAppEffect.NativeIntegration) && !disposed &&
        (statusPresentationActor is null ||
         (!statusPresentationActor.IsHeadless && statusPresentationActor.IsCurrentActor));

    internal void AssertNativeAccessibilityActor()
    {
        RequireAppEffect(TapalAppEffect.NativeIntegration);
        if (statusPresentationActor is not null && !statusPresentationActor.IsCurrentActor)
            throw new StatusPresentationAffinityException();
    }

    public bool TryRunNativeAccessibilityAction(string actionId)
    {
        AssertNativeAccessibilityActor();
        // Only the dedicated same-publication route may act on a scoped
        // active-onboarding Settings page. Raw IDs cannot borrow that input.
        if (HasActiveOnboardingLocalReviewRequest || actionId.StartsWith("onboarding-review-", StringComparison.Ordinal)) return false;
        // First-item native controls require a captured-element token and the
        // dedicated nonwaiting route. Direct/raw generic callers are held.
        if (IsNativeFilesFirstActionIdentifier(actionId)) return false;

        if (TryRunNativeSampleWalkthroughAction(actionId) is { } sampleWalkthroughResult) return sampleWalkthroughResult;

        if (TryRunNativeCommandAction(actionId) is { } commandResult) return commandResult;

        if (TryRunNativePreparedDraftAction(actionId) is { } preparedDraftResult) return preparedDraftResult;

        if (TryRunNativeMailboxAction(actionId) is { } mailboxResult) return mailboxResult;

        if (TryRunNativeComposerAction(actionId) is { } composerResult) return composerResult;

        if (TryRunNativeMessageAction(actionId) is { } messageResult) return messageResult;

        if (TryRunNativeHomeAndFilesAction(actionId) is { } homeAndFilesResult) return homeAndFilesResult;

        if (TryRunNativeSettingsAction(actionId) is { } settingsResult) return settingsResult;

        return TryRunNativeOnboardingAction(actionId);
    }

    // This managed snapshot is never copied into a native AX title, value, or
    // action identifier. The bridge publishes only an opaque token for it.
    internal sealed record NativeReminderActionSnapshot(
        MessageRowViewModel Row,
        string MessageId,
        string AccountId,
        string Subject,
        string Sender,
        string SnoozeDelayDays,
        string FollowUpDelayDays,
        string FollowUpNote,
        long SelectedReminderRevision,
        long ContentPresentationGeneration,
        object OriginalSourceWitness);

    internal NativeReminderActionSnapshot? CaptureNativeReminderActionSnapshot()
    {
        AssertNativeAccessibilityActor();
        if (!Dispatcher.UIThread.CheckAccess() || disposed || IsFirstRunOnboardingActive ||
            !HasRealAccounts || !IsInboxMailLayoutVisible ||
            !IsResponsiveContentWorkspaceVisible ||
            mailContentPresentationLeaseGate.IsHeld || SelectedMessage is not { } row)
            return null;

        var original = CaptureOriginalMailReminderAdmission();
        if (original is null) return null;

        return new NativeReminderActionSnapshot(
            row, row.Id, row.AccountId, row.Subject, row.Sender,
            ReminderDelayDays, FollowUpDelayDays, FollowUpNote,
            Volatile.Read(ref mailReminderSelectionRevision),
            mailContentPresentationLeaseGate.Generation, original);
    }

    internal bool TryRunCapturedNativeReminderAction(
        NativeReminderActionSnapshot snapshot, bool followUp)
    {
        AssertNativeAccessibilityActor();
        if (!Dispatcher.UIThread.CheckAccess() || disposed || IsFirstRunOnboardingActive ||
            !HasRealAccounts || !IsInboxMailLayoutVisible ||
            !IsResponsiveContentWorkspaceVisible ||
            !mailContentPresentationLeaseGate.CanRead(snapshot.ContentPresentationGeneration) ||
            !ReferenceEquals(SelectedMessage, snapshot.Row) ||
            !string.Equals(snapshot.MessageId, snapshot.Row.Id, StringComparison.Ordinal) ||
            !string.Equals(snapshot.AccountId, snapshot.Row.AccountId, StringComparison.Ordinal) ||
            !string.Equals(snapshot.Subject, snapshot.Row.Subject, StringComparison.Ordinal) ||
            !string.Equals(snapshot.Sender, snapshot.Row.Sender, StringComparison.Ordinal) ||
            !string.Equals(snapshot.SnoozeDelayDays, ReminderDelayDays, StringComparison.Ordinal) ||
            !string.Equals(snapshot.FollowUpDelayDays, FollowUpDelayDays, StringComparison.Ordinal) ||
            !string.Equals(snapshot.FollowUpNote, FollowUpNote, StringComparison.Ordinal) ||
            snapshot.OriginalSourceWitness is not OriginalMailReminderAdmission original ||
            !OwnsOriginalMailReminderAdmission(original))
            return false;

        var intent = new ReminderActionIntent(
            new ReminderMessageIntent(
                snapshot.MessageId, snapshot.AccountId, snapshot.Subject, snapshot.Sender),
            snapshot.SnoozeDelayDays, snapshot.FollowUpDelayDays,
            snapshot.FollowUpNote, snapshot.SelectedReminderRevision, original);
        var delay = followUp ? snapshot.FollowUpDelayDays : snapshot.SnoozeDelayDays;
        if (!int.TryParse(delay, NumberStyles.Integer, CultureInfo.InvariantCulture,
                out var days) || days is < 1 or > 365 ||
            !OwnsOriginalMailReminderAdmission(original))
            return false;
        var kind = followUp ? MailReminderKind.FollowUp : MailReminderKind.Snooze;
        var dueAt = DateTimeOffset.UtcNow.AddDays(days);
        var note = followUp
            ? string.IsNullOrWhiteSpace(snapshot.FollowUpNote)
                ? "Follow up" : snapshot.FollowUpNote
            : $"Snoozed for {days} day(s)";
        QueueNativeMailAction(
            () => RunOriginalMailReminderSaveAsync(intent, kind, dueAt, note),
            followUp ? "Follow up message" : "Snooze message");
        return true;
    }

    internal void ReportNativeReminderActionHeld()
    {
        AssertNativeAccessibilityActor();
        if (!disposed)
            StatusText = "Native reminder action changed; review the selected message and try again.";
    }

    private bool? TryRunNativeMessageAction(string actionId)
    {
        if (!IsFirstRunOnboardingActive &&
            HasRealAccounts &&
            IsInboxMailLayoutVisible &&
            IsResponsiveContentWorkspaceVisible &&
            !mailContentPresentationLeaseGate.IsHeld &&
            HasSelectedMessage &&
            actionId.StartsWith("message-", StringComparison.OrdinalIgnoreCase))
        {
            if (string.Equals(actionId, "message-reply", StringComparison.OrdinalIgnoreCase))
                return QueueNativeMessageAction(ReplyAsync, "Reply",
                    requiresReader: true);

            if (string.Equals(actionId, "message-reply-all", StringComparison.OrdinalIgnoreCase))
                return QueueNativeMessageAction(ReplyAllAsync, "Reply all",
                    requiresReader: true);

            if (string.Equals(actionId, "message-forward", StringComparison.OrdinalIgnoreCase))
                return QueueNativeMessageAction(
                    () => ForwardAsync(CancellationToken.None), "Forward message",
                    requiresReader: true);

            if (string.Equals(actionId, "message-archive", StringComparison.OrdinalIgnoreCase))
                return QueueNativeMessageAction(ArchiveAsync, "Archive",
                    requiresTargets: true);

            if (string.Equals(actionId, "message-delete", StringComparison.OrdinalIgnoreCase))
            {
                Delete();
                StatusText = IsDestructiveConfirmationOpen ? "Confirm delete" : StatusText;
                return IsDestructiveConfirmationOpen;
            }

            if (string.Equals(actionId, "message-junk", StringComparison.OrdinalIgnoreCase))
                return QueueNativeMessageAction(MoveToJunkAsync, "Move to Junk",
                    requiresTargets: true);

            if (string.Equals(actionId, "message-move", StringComparison.OrdinalIgnoreCase))
                return QueueNativeMessageAction(MoveToSelectedFolderAsync,
                    "Move message", requiresTargets: true,
                    requiresMoveTarget: true);

            if (string.Equals(actionId, "message-flag", StringComparison.OrdinalIgnoreCase))
                return QueueNativeMessageAction(ToggleFlagAsync, "Flag message",
                    requiresTargets: true);

            if (string.Equals(actionId, "message-snooze", StringComparison.OrdinalIgnoreCase))
            {
                if (!TryCaptureNativeOriginalReminderAction(MailReminderKind.Snooze,
                        out var intent, out var dueAt, out var note)) return false;
                return QueueNativeMessageAction(
                    () => RunOriginalMailReminderSaveAsync(intent, MailReminderKind.Snooze,
                        dueAt, note),
                    "Snooze message", requiresReader: true,
                    onSuperseded: () => RunOriginalMailReminderSaveAsync(intent,
                        MailReminderKind.Snooze, dueAt, note));
            }

            if (string.Equals(actionId, "message-follow-up", StringComparison.OrdinalIgnoreCase))
            {
                if (!TryCaptureNativeOriginalReminderAction(MailReminderKind.FollowUp,
                        out var intent, out var dueAt, out var note)) return false;
                return QueueNativeMessageAction(
                    () => RunOriginalMailReminderSaveAsync(intent, MailReminderKind.FollowUp,
                        dueAt, note),
                    "Follow up message", requiresReader: true,
                    onSuperseded: () => RunOriginalMailReminderSaveAsync(intent,
                        MailReminderKind.FollowUp, dueAt, note));
            }

            if (string.Equals(actionId, "message-next", StringComparison.OrdinalIgnoreCase))
                return QueueNativeMessageAction(SelectNextMessageAsync, "Next message");

            if (string.Equals(actionId, "message-previous", StringComparison.OrdinalIgnoreCase))
                return QueueNativeMessageAction(SelectPreviousMessageAsync,
                    "Previous message");

            if (string.Equals(actionId, "message-toggle-tools", StringComparison.OrdinalIgnoreCase))
            {
                ToggleMessageTools();
                return true;
            }

            return false;
        }

        if (!IsFirstRunOnboardingActive &&
            HasRealAccounts &&
            IsInboxMailLayoutVisible &&
            !mailContentPresentationLeaseGate.IsHeld &&
            IsDestructiveConfirmationOpen &&
            actionId.StartsWith("destructive-", StringComparison.OrdinalIgnoreCase))
        {
            if (string.Equals(actionId, "destructive-cancel", StringComparison.OrdinalIgnoreCase))
            {
                CancelDestructiveAction();
                StatusText = "Destructive action cancelled";
                return true;
            }

            if (string.Equals(actionId, "destructive-confirm", StringComparison.OrdinalIgnoreCase))
            {
                if (!CanConfirmDestructiveAction || isDestructiveConfirmationRequestInProgress)
                    return false;
                QueueNativeMailAction(ConfirmDestructiveActionAsync, "Confirm destructive action");
                return true;
            }

            return false;
        }

        if (!IsFirstRunOnboardingActive &&
            IsMailWorkspaceVisible &&
            actionId.StartsWith("pane-", StringComparison.OrdinalIgnoreCase))
        {
            if (string.Equals(actionId, "pane-collapse-accounts", StringComparison.OrdinalIgnoreCase))
            {
                if (!IsSidebarVisible)
                {
                    return false;
                }

                ToggleSidebar();
                return true;
            }

            if (string.Equals(actionId, "pane-expand-accounts", StringComparison.OrdinalIgnoreCase))
            {
                if (IsSidebarVisible)
                {
                    return false;
                }

                ToggleSidebar();
                return true;
            }

            if (string.Equals(actionId, "pane-collapse-message-list", StringComparison.OrdinalIgnoreCase))
            {
                if (!IsMessageListPaneVisible)
                {
                    return false;
                }

                ToggleMessageList();
                return true;
            }

            if (string.Equals(actionId, "pane-expand-message-list", StringComparison.OrdinalIgnoreCase))
            {
                if (IsMessageListPaneVisible)
                {
                    return false;
                }

                ToggleMessageList();
                return true;
            }

            if (string.Equals(actionId, "pane-collapse-content", StringComparison.OrdinalIgnoreCase))
            {
                if (!IsContentWorkspaceVisible)
                {
                    return false;
                }

                ToggleContentWorkspace();
                return true;
            }

            if (string.Equals(actionId, "pane-expand-content", StringComparison.OrdinalIgnoreCase))
            {
                if (IsContentWorkspaceVisible)
                {
                    return false;
                }

                ToggleContentWorkspace();
                return true;
            }

            if (string.Equals(actionId, "pane-collapse-status", StringComparison.OrdinalIgnoreCase))
            {
                if (!IsStatusBarVisible)
                {
                    return false;
                }

                ToggleStatusBar();
                return true;
            }

            if (string.Equals(actionId, "pane-expand-status", StringComparison.OrdinalIgnoreCase))
            {
                if (IsStatusBarVisible)
                {
                    return false;
                }

                ToggleStatusBar();
                return true;
            }

            return false;
        }

        if (!IsFirstRunOnboardingActive &&
            (string.Equals(actionId, "rail-collapse-menu", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(actionId, "rail-expand-menu", StringComparison.OrdinalIgnoreCase)))
        {
            var shouldExpand = string.Equals(actionId, "rail-expand-menu", StringComparison.OrdinalIgnoreCase);
            if (IsRightRailVisible == shouldExpand)
            {
                return false;
            }

            var layoutInput = ReceiveShellLayoutInput(CaptureRequestedShellLayoutInput() with { ContextRail = shouldExpand });
            if (!TryPublishRequestedShellLayout(layoutInput, FilesSurfaceProperty.IsRightRailVisible)) return false;
            SetStatusText(shouldExpand ? "Context Rail expanded" : "Context Rail collapsed", _ => OwnsShellLayoutInput(layoutInput));
            return OwnsShellLayoutInput(layoutInput); // Original native action does not save or queue a save.
        }

        if (!IsFirstRunOnboardingActive &&
            actionId.StartsWith("rail-open-", StringComparison.OrdinalIgnoreCase))
        {
            var module = RightRailModuleCatalog.FindByNativeAction(actionId);
            if (module is null || !IsRightRailOpenActionVisible(module.Kind))
            {
                StatusText = "Connect mail to show this workspace";
                return false;
            }

            switch (module.Kind)
            {
                case RightRailModuleKind.Mail:
                    OpenMailWorkspace();
                    return true;
                case RightRailModuleKind.Cleanup:
                    OpenCleaningWorkspace();
                    return true;
                case RightRailModuleKind.Calendar:
                    OpenCalendarCompanion();
                    return true;
                case RightRailModuleKind.Journal:
                    if (!CanOpenJournalWorkspace) return false;
                    OpenJournalWorkspace();
                    return IsJournalSection;
                case RightRailModuleKind.Contacts:
                    OpenContactsCompanion();
                    return true;
                case RightRailModuleKind.Tasks:
                    OpenTasksCompanion();
                    return true;
                case RightRailModuleKind.Files:
                    OpenFilesCompanion();
                    return true;
                case RightRailModuleKind.Assistant:
                    OpenAiCompanion();
                    return true;
                case RightRailModuleKind.MailSetup:
                    OpenProvidersWorkspace();
                    return true;
                case RightRailModuleKind.Helpers:
                    OpenAgentsSettings();
                    return true;
                case RightRailModuleKind.Activity:
                    OpenAuditWorkspace();
                    return true;
                case RightRailModuleKind.Settings:
                    OpenSettingsWorkspace();
                    return true;
                case RightRailModuleKind.Commands:
                    OpenCommandPalette();
                    return true;
                case RightRailModuleKind.Shortcuts:
                    ToggleShortcutOverlay();
                    return true;
                default:
                    return false;
            }
        }

        return null;
    }

    private bool? TryRunNativeHomeAndFilesAction(string actionId)
    {
        if (IsExecutiveHomeVisible && !IsFirstRunOnboardingActive)
        {
            if (string.Equals(actionId, "home-connect-mail", StringComparison.OrdinalIgnoreCase))
            {
                return AddMailAccountWithFeedback("Connect mail");
            }

            if (string.Equals(actionId, "home-privacy-choices", StringComparison.OrdinalIgnoreCase))
            {
                OpenPrivacySettings();
                return true;
            }

            if (string.Equals(actionId, "home-sample-mail", StringComparison.OrdinalIgnoreCase))
            {
                QueueNativeMailAction(OpenSampleMailboxAsync, "Open sample walkthrough");
                return true;
            }

        }

        if (IsConnectedDailyBriefVisible && !IsFirstRunOnboardingActive)
        {
            var readerAction =
                string.Equals(actionId, "daily-toggle-message-tools", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(actionId, "daily-preview-selected-attachment", StringComparison.OrdinalIgnoreCase);
            if (actionId.StartsWith("daily-", StringComparison.OrdinalIgnoreCase) &&
                (readerAction
                    ? !IsResponsiveContentWorkspaceVisible || !HasVisibleSelectedMessage
                    : !IsResponsiveMessageListPaneVisible))
            {
                return false;
            }

            if (string.Equals(actionId, "daily-open-priority", StringComparison.OrdinalIgnoreCase))
            {
                if (!CanOpenDailyBriefPriorityMessage)
                {
                    return false;
                }

                OpenDailyBriefPriorityMessage();
                return true;
            }

            if (string.Equals(actionId, "daily-correct-priority", StringComparison.OrdinalIgnoreCase))
            {
                if (!CanOpenDailyBriefPriorityMessage || IsDailyBriefCorrectionEditorOpen)
                {
                    return false;
                }

                OpenDailyBriefCorrectionEditor();
                return true;
            }

            if (actionId.StartsWith("daily-correction-lane-", StringComparison.OrdinalIgnoreCase))
            {
                if (!IsDailyBriefCorrectionEditorOpen)
                {
                    return false;
                }

                var laneKey = actionId["daily-correction-lane-".Length..];
                var lane = laneKey.ToLowerInvariant() switch
                {
                    "now" => DailyBriefLane.Now,
                    "action" => DailyBriefLane.Action,
                    "read" => DailyBriefLane.Read,
                    "later" => DailyBriefLane.Later,
                    "review" => DailyBriefLane.Review,
                    _ => (DailyBriefLane?)null
                };
                if (lane is null)
                {
                    return false;
                }

                SelectedDailyBriefLaneOption = DailyBriefLaneOptions.First(option => option.Lane == lane);
                StatusText = $"Daily Brief lane set to {lane}";
                return true;
            }

            if (string.Equals(actionId, "daily-correction-apply", StringComparison.OrdinalIgnoreCase))
            {
                if (!IsDailyBriefCorrectionEditorOpen || !CanSaveDailyBriefCorrection)
                {
                    return false;
                }

                QueueNativeMailAction(SaveDailyBriefCorrectionAsync, "Apply Daily Brief correction");
                return true;
            }

            if (string.Equals(actionId, "daily-correction-cancel", StringComparison.OrdinalIgnoreCase))
            {
                if (!IsDailyBriefCorrectionEditorOpen)
                {
                    return false;
                }

                CancelDailyBriefCorrection();
                return true;
            }

            if (string.Equals(actionId, "daily-correction-undo", StringComparison.OrdinalIgnoreCase))
            {
                if (!CanUndoDailyBriefCorrection)
                {
                    return false;
                }

                QueueNativeMailAction(UndoDailyBriefCorrectionAsync, "Undo Daily Brief correction");
                return true;
            }

            if (string.Equals(actionId, "daily-review-unread", StringComparison.OrdinalIgnoreCase))
            {
                QueueNativeMailAction(OpenUnreadMailboxAsync, "Unread mailbox");
                return true;
            }

            if (string.Equals(actionId, "daily-open-cleaning", StringComparison.OrdinalIgnoreCase))
            {
                OpenCleaningWorkspace();
                StatusText = "Cleaning Assistant workspace";
                return true;
            }

            if (string.Equals(actionId, "daily-toggle-message-tools", StringComparison.OrdinalIgnoreCase))
            {
                ToggleMessageTools();
                return true;
            }

            if (string.Equals(actionId, "daily-preview-selected-attachment", StringComparison.OrdinalIgnoreCase))
            {
                var leaseGeneration = mailContentPresentationLeaseGate.Generation;
                if (!mailContentPresentationLeaseGate.CanRead(leaseGeneration)) return false;
                var row = VisibleSelectedMessage;
                var detail = VisibleSelectedMessageDetail;
                var attachment = detail.Attachments.FirstOrDefault();
                bool Owns() => mailContentPresentationLeaseGate.CanRead(leaseGeneration) &&
                    ReferenceEquals(VisibleSelectedMessage, row) &&
                    ReferenceEquals(VisibleSelectedMessageDetail, detail);
                if (row is null || attachment is null || !attachment.PreviewCommand.CanExecute(null))
                {
                    if (Owns()) StatusText = "No previewable attachment selected";
                    return false;
                }
                if (!Owns()) return false;

                _ = attachment.PreviewCommand.ExecuteAsync(null);
                if (Owns()) StatusText = "Attachment preview requested";
                return true;
            }
        }

        if (IsCleanSection && !IsFirstRunOnboardingActive)
        {
            if (string.Equals(actionId, "clean-scan-all-mail", StringComparison.OrdinalIgnoreCase))
            {
                if (IsCleaningAssistantScanRunning)
                {
                    StatusText = "Cleaning scan already running";
                    return false;
                }

                _ = RefreshCleaningAssistantAsync();
                StatusText = "Cleaning scan started";
                return true;
            }

            if (string.Equals(actionId, "clean-cancel-scan", StringComparison.OrdinalIgnoreCase))
            {
                if (!CanCancelCleaningAssistantScan())
                {
                    return false;
                }

                CancelCleaningAssistantScan();
                return true;
            }

            if (string.Equals(actionId, "clean-connect-mail", StringComparison.OrdinalIgnoreCase))
            {
                return AddMailAccountWithFeedback("Connect mail");
            }

            if (string.Equals(actionId, "clean-back-to-mail", StringComparison.OrdinalIgnoreCase))
            {
                OpenMailWorkspace();
                return true;
            }

            if (string.Equals(actionId, "clean-toggle-overview-details", StringComparison.OrdinalIgnoreCase))
            {
                StatusText = IsCleaningOverviewDetailsExpanded
                    ? "Hiding cleanup details"
                    : "Showing cleanup details";
                QueueNativeCleanAction(ToggleCleaningOverviewDetailsAsync, "Toggle cleanup details");
                return true;
            }

            if (string.Equals(actionId, "clean-toggle-decision-details", StringComparison.OrdinalIgnoreCase))
            {
                if (!HasVisibleCleaningGroups)
                {
                    StatusText = "No cleanup decision selected";
                    return false;
                }

                StatusText = IsCleaningDecisionDetailsExpanded
                    ? "Hiding decision details"
                    : "Showing decision details";
                QueueNativeCleanAction(ToggleCleaningDecisionDetailsAsync, "Toggle decision details");
                return true;
            }

            if (string.Equals(actionId, "clean-apply-decision", StringComparison.OrdinalIgnoreCase))
            {
                if (IsCleaningActionConfirmationOpen)
                {
                    StatusText = "Finish the pending cleanup confirmation first";
                    return false;
                }

                if (!CanApplyCleaningAction)
                {
                    StatusText = "Choose a cleanup group and action first";
                    return false;
                }

                StatusText = "Cleaning decision requested";
                QueueNativeCleanAction(ApplyCleaningGroupActionAsync, "Apply cleanup decision");
                return true;
            }

            if (string.Equals(actionId, "clean-confirm-decision", StringComparison.OrdinalIgnoreCase))
            {
                if (!IsCleaningActionConfirmationOpen)
                {
                    return false;
                }

                StatusText = "Cleanup decision confirmed";
                QueueNativeCleanAction(ConfirmCleaningGroupActionAsync, "Confirm cleanup decision");
                return true;
            }

            if (string.Equals(actionId, "clean-cancel-decision", StringComparison.OrdinalIgnoreCase))
            {
                if (!IsCleaningActionConfirmationOpen)
                {
                    return false;
                }

                QueueNativeCleanAction(CancelCleaningGroupActionAsync, "Cancel cleanup decision");
                return true;
            }
        }

        if (IsFilesInspector &&
            IsCompanionInspectorOpen &&
            !IsFirstRunOnboardingActive)
        {
            if (actionId.StartsWith("files-search:", StringComparison.Ordinal))
            {
                var input = CaptureFilesPageIntake();
                var requested = actionId["files-search:".Length..].Trim();
                AttachmentMemorySearchText = requested;
                var stored = AfterFilesSearchTextStore(input, requested);
                if (stored is null || !OwnsFilesPageIntake(stored)) return false;
                QueueNativeMailAction(() => SearchAttachmentMemoryAtIntakeAsync(stored), "Search files");
                return true;
            }

            if (string.Equals(actionId, "files-refresh", StringComparison.OrdinalIgnoreCase))
            {
                var input = CaptureFilesPageIntake();
                QueueNativeMailAction(() => SearchAttachmentMemoryAtIntakeAsync(input), "Refresh files");
                return true;
            }

            if (string.Equals(actionId, "files-clear-search", StringComparison.OrdinalIgnoreCase))
            {
                if (string.IsNullOrWhiteSpace(AttachmentMemorySearchText))
                {
                    return false;
                }

                var input = CaptureFilesPageIntake();
                AttachmentMemorySearchText = string.Empty;
                var stored = AfterFilesSearchTextStore(input, string.Empty);
                if (stored is null || !OwnsFilesPageIntake(stored)) return false;
                QueueNativeMailAction(() => SearchAttachmentMemoryAtIntakeAsync(stored), "Clear file search");
                return true;
            }

            if (string.Equals(actionId, "files-toggle-current-account", StringComparison.OrdinalIgnoreCase))
            {
                if (!CanScopeAttachmentMemoryToCurrentAccount)
                {
                    return false;
                }

                IsAttachmentMemoryCurrentAccountOnly = !IsAttachmentMemoryCurrentAccountOnly;
                StatusText = IsAttachmentMemoryCurrentAccountOnly
                    ? "Files limited to current account"
                    : "Files shown across accounts";
                return true;
            }

            if (string.Equals(actionId, "files-load-more", StringComparison.OrdinalIgnoreCase))
            {
                if (!CanLoadMoreAttachmentMemory)
                {
                    return false;
                }

                var input = CaptureFilesPageIntake();
                QueueNativeMailAction(async () =>
                {
                    _ = await StartFilesPageAsync(false, CancellationToken.None,
                        input.AccountFlight, null, originalInput: input);
                }, "Load more files");
                return true;
            }
        }

        return null;
    }

    private bool? TryRunNativeSettingsAction(string actionId)
    {
        if (TryRunNativeSettingsPrivacyAction(actionId) is { } privacyResult) return privacyResult;

        if (TryRunNativeSettingsAccountsAction(actionId) is { } accountsResult) return accountsResult;

        if (TryRunNativeSettingsAccountNotificationsAction(actionId) is { } accountNotificationsResult) return accountNotificationsResult;

        if (TryRunNativeSettingsGeneralAction(actionId) is { } generalResult) return generalResult;

        if (TryRunNativeSettingsViewingAction(actionId) is { } viewingResult) return viewingResult;

        if (TryRunNativeSettingsMailAction(actionId) is { } mailResult) return mailResult;

        if (TryRunNativeSettingsComposingAction(actionId) is { } composingResult) return composingResult;

        if (TryRunNativeSettingsRulesAction(actionId) is { } rulesResult) return rulesResult;

        if (TryRunNativeSettingsSafetyAction(actionId) is { } safetyResult) return safetyResult;

        if (TryRunNativeSettingsNotificationsAction(actionId) is { } notificationsResult) return notificationsResult;

        if (TryRunNativeSettingsCleanupAction(actionId) is { } cleanupResult) return cleanupResult;

        if (TryRunNativeSettingsAgentsAction(actionId) is { } agentsResult) return agentsResult;

        if (TryRunNativeSettingsDiagnosticsAction(actionId) is { } diagnosticsResult) return diagnosticsResult;

        if (TryRunNativeSettingsSectionOpenAction(actionId) is { } sectionOpenResult) return sectionOpenResult;

        return null;
    }

    private bool TryRunNativeOnboardingAction(string actionId)
    {
        if (!IsOnboardingWizardOpen || HasActiveOnboardingLocalReviewRequest)
        {
            return false;
        }

        if (string.Equals(actionId, "get-started", StringComparison.OrdinalIgnoreCase))
        {
            if (!IsOnboardingWelcomeStep || IsSampleWalkthroughVisible)
            {
                return false;
            }

            return RunSynchronousOnboardingAction(GetStartedCore, "Guided setup started");
        }

        if (string.Equals(actionId, "welcome-sample-mail", StringComparison.OrdinalIgnoreCase))
        {
            if (!IsOnboardingWelcomeStep || IsSampleWalkthroughVisible)
            {
                return false;
            }

            QueueNativeMailAction(OpenSampleMailboxFromWelcomeAsync, "Open sample walkthrough from Welcome");
            return true;
        }

        if (!IsOnboardingSetupStep)
        {
            return false;
        }

        if (actionId.StartsWith("setup-email:", StringComparison.Ordinal))
        {
            Onboarding.EmailAddress = actionId["setup-email:".Length..];
            StatusText = Onboarding.HasUsableEmailAddress
                ? "Provider setup suggested"
                : "Email address updated";
            return true;
        }

        if (string.Equals(actionId, "setup-open-service-options", StringComparison.OrdinalIgnoreCase))
        {
            if (!IsAccountOnboardingStep || !Onboarding.IsProviderSelectionVisible)
            {
                return false;
            }

            if (Onboarding.IsAdvancedServerSettingsOpen)
            {
                StatusText = "Mail service options already open";
                return false;
            }

            Onboarding.IsAdvancedServerSettingsOpen = true;
            StatusText = "Mail service options open";
            return true;
        }

        if (actionId.StartsWith("setup-provider:", StringComparison.OrdinalIgnoreCase))
        {
            if (!IsAccountOnboardingStep || !Onboarding.IsProviderChoiceCardsVisible)
            {
                return false;
            }

            return TrySelectNativeSetupProvider(actionId["setup-provider:".Length..]);
        }

        if (actionId.StartsWith("setup-username:", StringComparison.Ordinal))
        {
            if (!CanUpdateNativeSetupCredentialField())
            {
                return false;
            }

            Onboarding.CredentialUserName = actionId["setup-username:".Length..];
            StatusText = string.IsNullOrWhiteSpace(Onboarding.CredentialUserName)
                ? "Sign-in username cleared"
                : "Sign-in username updated";
            return true;
        }

        if (actionId.StartsWith("setup-secret:", StringComparison.Ordinal))
        {
            if (!CanUpdateNativeSetupCredentialField() || !Onboarding.IsSecretEntryVisible)
            {
                return false;
            }

            Onboarding.Secret = actionId["setup-secret:".Length..];
            StatusText = string.IsNullOrWhiteSpace(Onboarding.Secret)
                ? "Sign-in secret cleared"
                : "Sign-in secret updated";
            return true;
        }

        if (actionId.StartsWith("setup-incoming-host:", StringComparison.Ordinal))
        {
            if (!CanUpdateNativeSetupManualServerField())
            {
                return false;
            }

            Onboarding.IncomingHost = actionId["setup-incoming-host:".Length..];
            StatusText = "Incoming server updated";
            return true;
        }

        if (actionId.StartsWith("setup-incoming-port:", StringComparison.Ordinal))
        {
            if (!CanUpdateNativeSetupManualServerField())
            {
                return false;
            }

            Onboarding.IncomingPort = actionId["setup-incoming-port:".Length..];
            StatusText = "Incoming port updated";
            return true;
        }

        if (actionId.StartsWith("setup-outgoing-host:", StringComparison.Ordinal))
        {
            if (!CanUpdateNativeSetupManualServerField())
            {
                return false;
            }

            Onboarding.OutgoingHost = actionId["setup-outgoing-host:".Length..];
            StatusText = "Outgoing server updated";
            return true;
        }

        if (actionId.StartsWith("setup-outgoing-port:", StringComparison.Ordinal))
        {
            if (!CanUpdateNativeSetupManualServerField())
            {
                return false;
            }

            Onboarding.OutgoingPort = actionId["setup-outgoing-port:".Length..];
            StatusText = "Outgoing port updated";
            return true;
        }

        if (string.Equals(actionId, "setup-back", StringComparison.OrdinalIgnoreCase))
        {
            return RunSynchronousOnboardingAction(PreviousOnboardingCore, "Previous setup step");
        }

        if (string.Equals(actionId, "setup-next", StringComparison.OrdinalIgnoreCase))
        {
            var continuedWithoutMail = IsAccountOnboardingStep && !HasRealAccounts;
            StartNativeOnboardingNavigation(OnboardingNavigationAction.Next,
                continuedWithoutMail ? "Continuing without mail" : "Next setup step");
            return true;
        }

        if (string.Equals(actionId, "setup-skip-step", StringComparison.OrdinalIgnoreCase))
        {
            if (!IsSkipCurrentOnboardingVisible)
            {
                return false;
            }

            StartNativeOnboardingNavigation(OnboardingNavigationAction.SkipStep, "Setup step skipped");
            return true;
        }

        if (string.Equals(actionId, "setup-skip-all", StringComparison.OrdinalIgnoreCase))
        {
            if (!IsSkipAllOnboardingVisible)
            {
                return false;
            }

            StartNativeOnboardingNavigation(OnboardingNavigationAction.SkipAll, "Setup skipped");
            return true;
        }

        if (string.Equals(actionId, "setup-show-diagnostics", StringComparison.OrdinalIgnoreCase))
        {
            if (!Onboarding.HasUsableEmailAddress || Onboarding.IsNativeOAuthProvider)
            {
                AccountSetupStatus = "Enter an email address before checking mail-service details.";
                StatusText = "Email needed for setup check";
                return false;
            }

            ShowProviderDiagnostics();
            return true;
        }

        if (string.Equals(actionId, "setup-connect-account", StringComparison.OrdinalIgnoreCase))
        {
            if (!IsAccountOnboardingStep ||
                (!Onboarding.IsRecommendedOAuthActionVisible && !Onboarding.IsManualConnectActionVisible))
            {
                return false;
            }

            _ = CreateAccountAsync();
            return true;
        }

        if (string.Equals(actionId, "setup-recovery-retry", StringComparison.OrdinalIgnoreCase))
        {
            if (!IsAccountSetupRecoveryVisible || !CanRetryAccountSetup)
            {
                return false;
            }

            TrackNativeAccessibilityAction(RetryAccountSetupRecoveryAsync());
            return true;
        }

        if (string.Equals(actionId, "setup-recovery-review", StringComparison.OrdinalIgnoreCase))
        {
            if (!IsAccountSetupRecoveryVisible || !CanReviewAccountSetup)
            {
                return false;
            }

            ReviewAccountSetup();
            return true;
        }

        return false;
    }

    private bool? TryRunNativeSampleWalkthroughAction(string actionId)
    {
        if (actionId.StartsWith("sample-walkthrough-", StringComparison.OrdinalIgnoreCase))
        {
            if (!IsSampleWalkthroughVisible) return false;
            if (string.Equals(actionId, "sample-walkthrough-close", StringComparison.OrdinalIgnoreCase))
            {
                CloseSampleWalkthrough();
                return true;
            }
            if (string.Equals(actionId, "sample-walkthrough-review", StringComparison.OrdinalIgnoreCase) &&
                CanReviewSampleProtection)
            {
                ReviewSampleProtection();
                return true;
            }
            if (string.Equals(actionId, "sample-walkthrough-preview", StringComparison.OrdinalIgnoreCase) &&
                CanPreviewSampleCleanup)
            {
                PreviewSampleCleanup();
                return true;
            }
            if (string.Equals(actionId, "sample-walkthrough-apply", StringComparison.OrdinalIgnoreCase) &&
                CanApplySampleCleanup)
            {
                ApplySampleCleanup();
                return true;
            }
            if (string.Equals(actionId, "sample-walkthrough-undo", StringComparison.OrdinalIgnoreCase) &&
                CanUndoSampleCleanup)
            {
                UndoSampleCleanup();
                return true;
            }
            if (string.Equals(actionId, "sample-walkthrough-replay", StringComparison.OrdinalIgnoreCase) &&
                CanReplaySampleCleanup)
            {
                ReplaySampleCleanup();
                return true;
            }
            return false;
        }

        return null;
    }

    private bool? TryRunNativeCommandAction(string actionId)
    {
        if (!IsFirstRunOnboardingActive && !IsCommandPaletteOpen &&
            string.Equals(actionId, "held-send-review-load-more", StringComparison.OrdinalIgnoreCase))
        {
            if (!HasMoreHeldSendItems) return false;
            QueueNativeMailAction(LoadMoreHeldSendItemsAsync, "Load more held sends");
            return true;
        }

        if (IsCommandPaletteOpen && actionId.StartsWith("command-palette-", StringComparison.OrdinalIgnoreCase))
        {
            if (actionId.StartsWith("command-palette-search:", StringComparison.Ordinal))
            {
                CommandPaletteQuery = actionId["command-palette-search:".Length..];
                StatusText = "Commands filtered";
                return true;
            }

            if (string.Equals(actionId, "command-palette-close", StringComparison.OrdinalIgnoreCase))
            {
                CloseCommandPalette();
                StatusText = "Commands closed";
                return true;
            }

            if (string.Equals(actionId, "command-palette-run-selected", StringComparison.OrdinalIgnoreCase) &&
                CanRunSelectedCommandPaletteAction)
            {
                var invocation = CaptureCommandPaletteInvocation();
                if (invocation is null) return false;
                QueueNativeMailAction(
                    () => RunSelectedCommandPaletteActionCoreAsync(invocation),
                    "Run selected command");
                return true;
            }

            return false;
        }

        return null;
    }

    private bool? TryRunNativePreparedDraftAction(string actionId)
    {
        if (!IsFirstRunOnboardingActive && actionId.StartsWith("prepared-draft-", StringComparison.OrdinalIgnoreCase))
        {
            if (string.Equals(actionId, "prepared-draft-close-review", StringComparison.OrdinalIgnoreCase))
            {
                if (!IsPreparedDraftReviewOpen) return false;
                ClosePreparedDraftReview();
                return true;
            }
            if (!CanReviewDraftPublication) return false;
            if (string.Equals(actionId, "prepared-draft-review", StringComparison.OrdinalIgnoreCase))
            {
                QueueNativeMailAction(ReviewPreparedDraftAsync, "Review original prepared draft");
                return true;
            }
            if (string.Equals(actionId, "prepared-draft-save-copy", StringComparison.OrdinalIgnoreCase))
                return TryRequestPreparedDraftPrivateCopy();
            if (string.Equals(actionId, "prepared-draft-check", StringComparison.OrdinalIgnoreCase))
            {
                QueueNativeMailAction(CheckDraftPublicationAsync, "Check original draft save");
                return true;
            }
            if (string.Equals(actionId, "prepared-draft-continue", StringComparison.OrdinalIgnoreCase))
            {
                QueueNativeMailAction(ContinueDraftPublicationAsync, "Continue original draft save");
                return true;
            }
            if (string.Equals(actionId, "prepared-draft-discard", StringComparison.OrdinalIgnoreCase))
            {
                QueueNativeMailAction(DiscardPreparedDraftPublicationAsync, "Discard original draft intent");
                return true;
            }
            return false;
        }

        return null;
    }

    private bool? TryRunNativeMailboxAction(string actionId)
    {
        if (!IsFirstRunOnboardingActive &&
            HasRealAccounts &&
            IsInboxMailLayoutVisible &&
            IsResponsiveMessageListPaneVisible &&
            (string.Equals(actionId, "mail-selection-start", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(actionId, "mail-selection-finish", StringComparison.OrdinalIgnoreCase)))
        {
            ToggleBulkSelectionMode();
            return true;
        }

        if (!IsFirstRunOnboardingActive &&
            HasRealAccounts &&
            IsInboxMailLayoutVisible &&
            IsResponsiveMessageListPaneVisible &&
            actionId.StartsWith("mailbox-filter-", StringComparison.OrdinalIgnoreCase))
        {
            return TrySelectNativeMailboxFilter(actionId);
        }

        if (!IsFirstRunOnboardingActive &&
            HasRealAccounts &&
            IsInboxMailLayoutVisible &&
            IsResponsiveMessageListPaneVisible &&
            string.Equals(actionId, "mail-search-clear", StringComparison.OrdinalIgnoreCase))
        {
            if (!HasActiveSearch)
            {
                return false;
            }

            var clear = AdmitMailSearchMutation(MailSearchMutationKind.ClearAll);
            if (clear is null) return false;
            if (QueueNativeMailAction(() => RunAdmittedMailSearchMutationAsync(clear),
                    "Clear search filters")) return true;
            ReportHeldMailSearchMutation(clear);
            return false;
        }

        if (!IsFirstRunOnboardingActive &&
            HasRealAccounts &&
            IsInboxMailLayoutVisible &&
            IsResponsiveMessageListPaneVisible &&
            actionId.StartsWith("mail-search:", StringComparison.Ordinal))
        {
            var search = AdmitMailSearchMutation(MailSearchMutationKind.NativeInput,
                nativeText: actionId["mail-search:".Length..].Trim());
            if (search is null) return false;
            if (QueueNativeMailAction(() => RunAdmittedMailSearchMutationAsync(search),
                    "Search mail")) return true;
            ReportHeldMailSearchMutation(search);
            return false;
        }

        return null;
    }

    private bool? TryRunNativeComposerAction(string actionId)
    {
        if (!IsFirstRunOnboardingActive &&
            HasRealAccounts &&
            string.Equals(actionId, "compose-new-message", StringComparison.OrdinalIgnoreCase))
        {
            ComposeNew();
            StatusText = IsComposerOpen ? "New message" : StatusText;
            return IsComposerOpen;
        }

        if (!IsFirstRunOnboardingActive &&
            HasRealAccounts &&
            IsComposerOpen &&
            actionId.StartsWith("composer-", StringComparison.OrdinalIgnoreCase))
        {
            if (actionId.StartsWith("composer-to:", StringComparison.Ordinal) ||
                actionId.StartsWith("composer-subject:", StringComparison.Ordinal) ||
                actionId.StartsWith("composer-body:", StringComparison.Ordinal))
            {
                if (!IsComposerEditable) { StatusText = ComposerAvailabilityMessage; return false; }
            }
            if (actionId.StartsWith("composer-to:", StringComparison.Ordinal))
            {
                Composer.To = actionId["composer-to:".Length..].Trim();
                StatusText = "Composer recipient updated";
                return true;
            }

            if (actionId.StartsWith("composer-subject:", StringComparison.Ordinal))
            {
                Composer.Subject = actionId["composer-subject:".Length..].Trim();
                StatusText = "Composer subject updated";
                return true;
            }

            if (actionId.StartsWith("composer-body:", StringComparison.Ordinal))
            {
                Composer.Body = actionId["composer-body:".Length..];
                StatusText = "Composer body updated";
                return true;
            }

            if (string.Equals(actionId, "composer-save-draft", StringComparison.OrdinalIgnoreCase))
            {
                if (!CanQueueComposerOperation)
                {
                    StatusText = ComposerAvailabilityMessage;
                    return false;
                }

                QueueNativeMailAction(SaveDraftAsync, "Save draft");
                return true;
            }

            if (string.Equals(actionId, "composer-send", StringComparison.OrdinalIgnoreCase))
            {
                if (!CanSendComposerOperation)
                {
                    StatusText = ComposerReadinessDetail;
                    return false;
                }

                QueueNativeMailAction(SendAsync, "Send message");
                return true;
            }

            if (string.Equals(actionId, "composer-format-bold", StringComparison.OrdinalIgnoreCase))
            {
                InsertComposerBold();
                return true;
            }

            if (string.Equals(actionId, "composer-format-italic", StringComparison.OrdinalIgnoreCase))
            {
                InsertComposerItalic();
                return true;
            }

            if (string.Equals(actionId, "composer-format-bulleted-list", StringComparison.OrdinalIgnoreCase))
            {
                InsertComposerBulletList();
                return true;
            }

            if (string.Equals(actionId, "composer-format-quote-block", StringComparison.OrdinalIgnoreCase))
            {
                InsertComposerQuoteBlock();
                return true;
            }

            if (string.Equals(actionId, "composer-close", StringComparison.OrdinalIgnoreCase))
            {
                CloseComposer();
                StatusText = "Composer closed";
                return true;
            }

            return false;
        }

        return null;
    }

    private bool IsRightRailOpenActionVisible(RightRailModuleKind kind) =>
        kind switch
        {
            RightRailModuleKind.Mail => IsMailRailItemVisible,
            RightRailModuleKind.Cleanup => IsCleanRailItemVisible,
            RightRailModuleKind.Calendar => IsCalendarRailItemVisible,
            RightRailModuleKind.Journal => IsJournalRailItemVisible,
            RightRailModuleKind.Contacts => IsContactsRailItemVisible,
            RightRailModuleKind.Tasks => IsTasksRailItemVisible,
            RightRailModuleKind.Files => IsFilesRailItemVisible,
            RightRailModuleKind.Assistant => IsAiRailItemVisible,
            RightRailModuleKind.MailSetup => IsProvidersRailItemVisible,
            RightRailModuleKind.Helpers => IsAgentsRailItemVisible,
            RightRailModuleKind.Activity => IsAuditRailItemVisible,
            RightRailModuleKind.Settings => IsSettingsRailItemVisible,
            RightRailModuleKind.Commands => IsCommandPaletteRailItemVisible,
            RightRailModuleKind.Shortcuts => IsShortcutsRailItemVisible,
            _ => false
        };

    private void StartNativeOnboardingNavigation(OnboardingNavigationAction action, string feedback)
    {
        Exception? initialFeedbackFailure = null;
        var actual = StartOnboardingNavigationAsync(action, initialFeedback: feedback,
            retainInitialFeedbackFailure: error => initialFeedbackFailure = error);
        TrackNativeAccessibilityAction(actual);
        // The registered factory invokes the original feedback synchronously.
        // Preserve its old native handler fault surface, without inspecting a
        // later task/store result or mistaking HandlerReturned for completion.
        if (initialFeedbackFailure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(initialFeedbackFailure).Throw();
    }

    private bool CanUpdateNativeSetupCredentialField() =>
        IsOnboardingSetupStep &&
        IsAccountOnboardingStep &&
        Onboarding.IsManualCredentialEntryVisible;

    private bool CanUpdateNativeSetupManualServerField() =>
        CanUpdateNativeSetupCredentialField() &&
        Onboarding.IsManualServerSettingsVisible;

    private bool TrySelectNativeSetupProvider(string providerId) => RunSynchronousOnboardingAction(original =>
    {
        var provider = Onboarding.ProviderOptions.FirstOrDefault(
            item => string.Equals(item.Id, providerId, StringComparison.OrdinalIgnoreCase));
        if (provider is null) return false;
        var choice = Onboarding.ProviderChoiceCards.FirstOrDefault(
            item => string.Equals(item.ProviderId, provider.Id, StringComparison.OrdinalIgnoreCase));
        var statusName = choice?.Title ?? provider.DisplayName;
        return SelectOnboardingProviderOwned(original, provider, choice, statusName);
    });

    private bool TrySelectNativeMailboxFilter(string actionId)
    {
        var folderKind = actionId.ToLowerInvariant() switch
        {
            "mailbox-filter-inbox" => WellKnownFolder.Inbox,
            "mailbox-filter-sent" => WellKnownFolder.Sent,
            "mailbox-filter-drafts" => WellKnownFolder.Drafts,
            "mailbox-filter-archive" => WellKnownFolder.Archive,
            "mailbox-filter-junk" => WellKnownFolder.Junk,
            "mailbox-filter-trash" => WellKnownFolder.Trash,
            _ => (WellKnownFolder?)null
        };

        if (folderKind is null)
        {
            return false;
        }

        var folder = Folders.FirstOrDefault(candidate => candidate.Kind == folderKind.Value);
        if (folder is null)
        {
            return false;
        }

        SelectedFolder = folder;
        StatusText = $"{folder.Name} mailbox";
        return true;
    }

    private sealed record NativeMessageTargetStamp(
        MessageRowViewModel Row,
        long SummaryRevision,
        string AccountId,
        string MessageId,
        string LocalIncarnationToken);

    private sealed record NativeMessageActionWitness(
        MailContentListReceipt List,
        long ContentGeneration,
        AccountNodeViewModel? Account,
        long AccountSetterRevision,
        long AccountSelectionIntentRevision,
        MessageRowViewModel Row,
        long RowSetterRevision,
        long RowStorageRevision,
        long RowSummaryRevision,
        string AccountId,
        string MessageId,
        string LocalIncarnationToken,
        NativeMessageTargetStamp[] TargetRows,
        VerifiedMailReaderReceipt? Reader,
        bool RequiresMoveTarget,
        FolderMoveTargetViewModel? MoveTarget);

    private bool OwnsNativeMessageActionWitness(
        NativeMessageActionWitness witness) =>
        !disposed &&
        (statusPresentationActor is null || statusPresentationActor.IsCurrentActor) &&
        mailContentPresentationLeaseGate.CanRead(witness.ContentGeneration) &&
        ReferenceEquals(mailContentListReceipt, witness.List) &&
        OwnsMailContentListReceipt(witness.List) &&
        ReferenceEquals(selectedAccount, witness.Account) &&
        selectedAccountSetterRevision == witness.AccountSetterRevision &&
        selectedAccountSelectionIntentRevision ==
            witness.AccountSelectionIntentRevision &&
        ReferenceEquals(selectedMessage, witness.Row) &&
        selectedMessageSetterRevision == witness.RowSetterRevision &&
        selectedMessageStorageRevision == witness.RowStorageRevision &&
        witness.Row.SummaryRevision == witness.RowSummaryRevision &&
        string.Equals(witness.Row.AccountId,
            witness.AccountId, StringComparison.Ordinal) &&
        string.Equals(witness.Row.Id,
            witness.MessageId, StringComparison.Ordinal) &&
        string.Equals(witness.Row.Summary.LocalIncarnationToken,
            witness.LocalIncarnationToken, StringComparison.Ordinal) &&
        messageRows.StagedContains(witness.Row) &&
        OwnsNativeMessageTargetCohort(witness.TargetRows) &&
        (witness.Reader is null || ReferenceEquals(
            CaptureCurrentVerifiedMailReader(), witness.Reader)) &&
        (!witness.RequiresMoveTarget ||
            ReferenceEquals(SelectedMoveTarget, witness.MoveTarget));

    private bool OwnsNativeMessageTargetCohort(
        NativeMessageTargetStamp[] stamps)
    {
        if (stamps.Length == 0) return true;
        var current = TargetRows().ToArray();
        if (current.Length != stamps.Length) return false;
        for (var index = 0; index < stamps.Length; index++)
        {
            var stamp = stamps[index];
            var row = current[index];
            if (!ReferenceEquals(row, stamp.Row) ||
                row.SummaryRevision != stamp.SummaryRevision ||
                !string.Equals(row.AccountId, stamp.AccountId,
                    StringComparison.Ordinal) ||
                !string.Equals(row.Id, stamp.MessageId,
                    StringComparison.Ordinal) ||
                !string.Equals(row.Summary.LocalIncarnationToken,
                    stamp.LocalIncarnationToken, StringComparison.Ordinal))
                return false;
        }
        return true;
    }

    private bool TryCaptureNativeOriginalReminderAction(
        MailReminderKind kind, out ReminderActionIntent intent,
        out DateTimeOffset dueAt, out string note)
    {
        intent = CaptureReminderActionIntent();
        dueAt = default;
        note = string.Empty;
        if (intent.OriginalSource is not { } source ||
            !OwnsOriginalMailReminderAdmission(source)) return false;
        var value = kind == MailReminderKind.Snooze
            ? intent.SnoozeDelayDays : intent.FollowUpDelayDays;
        if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture,
                out var days) || days is < 1 or > 365 ||
            !OwnsOriginalMailReminderAdmission(source)) return false;
        dueAt = DateTimeOffset.UtcNow.AddDays(days);
        note = kind == MailReminderKind.Snooze
            ? $"Snoozed for {days} day(s)"
            : string.IsNullOrWhiteSpace(intent.FollowUpNote)
                ? "Follow up" : intent.FollowUpNote;
        return true;
    }

    private bool QueueNativeMessageAction(
        Func<Task> action, string failureLabel,
        bool requiresReader = false, bool requiresTargets = false,
        bool requiresMoveTarget = false,
        Func<Task>? onSuperseded = null)
    {
        if (statusPresentationActor is { IsCurrentActor: false } ||
            !HasVerifiedMailContentPresentation ||
            selectedMessage is not { } row ||
            mailContentListReceipt is not { } list ||
            string.IsNullOrWhiteSpace(row.Summary.LocalIncarnationToken) ||
            requiresMoveTarget && SelectedMoveTarget is null) return false;
        var reader = requiresReader ? CaptureCurrentVerifiedMailReader() : null;
        if (requiresReader && reader?.Completion.Kind !=
                MailReaderCompletionKind.VerifiedContent) return false;
        MessageRowViewModel[] targetRows =
            requiresTargets ? TargetRows().ToArray() : [];
        if (requiresTargets &&
            (targetRows.Length == 0 || targetRows.Any(target =>
                string.IsNullOrWhiteSpace(
                    target.Summary.LocalIncarnationToken)))) return false;
        var targetStamps = targetRows.Select(target => new NativeMessageTargetStamp(
            target, target.SummaryRevision, target.AccountId, target.Id,
            target.Summary.LocalIncarnationToken!)).ToArray();
        var witness = new NativeMessageActionWitness(
            list, mailContentPresentationLeaseGate.Generation,
            selectedAccount, selectedAccountSetterRevision,
            selectedAccountSelectionIntentRevision, row,
            selectedMessageSetterRevision, selectedMessageStorageRevision,
            row.SummaryRevision, row.AccountId, row.Id,
            row.Summary.LocalIncarnationToken!, targetStamps, reader,
            requiresMoveTarget, requiresMoveTarget ? SelectedMoveTarget : null);
        if (!OwnsNativeMessageActionWitness(witness)) return false;
        return QueueNativeMailAction(() =>
        {
            if (!OwnsNativeMessageActionWitness(witness))
                return onSuperseded?.Invoke() ?? Task.CompletedTask;
            return action();
        }, failureLabel, witness);
    }

    private bool QueueNativeMailAction(Func<Task> action, string failureLabel,
        NativeMessageActionWitness? messageWitness = null) =>
        QueueNativeMailAction(action, failureLabel, messageWitness, out _, out _);

    private bool QueueNativeMailAction(Func<Task> action, string failureLabel,
        NativeMessageActionWitness? messageWitness, out Task? originalRunner,
        out Task<NativeMailAttemptResult>? originalResult, bool intakeRefused = false)
    {
        originalRunner = null; originalResult = null;
        var attemptId = Interlocked.Increment(ref nativeMailAttemptId);
        var revision = Interlocked.Increment(ref nativeMailPublicationRevision);
        var statusVersion = Interlocked.Read(ref forwardStatusAssignmentVersion);
        var scope = CaptureNativeMailPresentationScope();
        var start = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var completion = new TaskCompletionSource<NativeMailAttemptResult>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        originalResult = completion.Task; // Exact completion before reservation/publication callbacks.
        try
        {
            var outcome = intakeRefused ? null : TryReserveNativeMailOutcome(attemptId, failureLabel,
                false, completion.Task, null, messageWitness);
            if (outcome is null)
            {
                completion.TrySetResult(new NativeMailAttemptResult(attemptId,
                    failureLabel, NativeMailAttemptDisposition.HeldBeforeStart, false));
                lock (nativeMailQueueGate) latestNativeMailAttempt = completion.Task;
                lock (nativeAccessibilityActionGate)
                    latestNativeAccessibilityAction = completion.Task;
                if (!IsPublishingNativeMailOutcome && CanStartNativeMailWork())
                    _ = TryPublishNativeMailOutcomeSnapshotOnActor();
                return false;
            }
            // The existing runner still waits for its original gate. Retain it
            // on the requesting owner before Attach/Track/start callbacks.
            var runner = RunNativeMailActionAsync(action, failureLabel, attemptId,
                revision, statusVersion, scope, start.Task, completion, outcome);
            originalRunner = runner;
            AttachNativeMailOutcomeRunner(outcome, runner);
            var tracked = TryTrackNativeMailRunner(runner, completion.Task);
            if (!tracked)
            {
                lock (nativeMailQueueGate) latestNativeMailAttempt = completion.Task;
                lock (nativeAccessibilityActionGate)
                    latestNativeAccessibilityAction = completion.Task;
            }
            start.TrySetResult(tracked);
            return tracked;
        }
        catch (Exception failure)
        {
            // A caller may still join an already-created runner after this
            // original setup throws. Never leave its start gate stranded.
            start.TrySetResult(false);
            if (originalRunner is null) completion.TrySetException(failure);
            throw;
        }
    }

    private sealed class NativeRulesOutcomeCapture(long attemptId)
    {
        public long AttemptId { get; } = attemptId;
        public NativeRulesDomainOutcome Outcome { get; set; } = NativeRulesDomainOutcome.NotRecorded;
        public int ItemCount { get; set; }
        public int SkippedCount { get; set; }
        public int HeldCount { get; set; }
        public int HeldImportedRulesCount { get; set; }
        public bool ReviewRequired { get; set; }
        public bool Closed { get; set; }
    }

    // Both native reservations are owned while this sink is installed. The
    // nine corresponding visible wrappers cannot enter their cores then.
    private NativeRulesOutcomeCapture? activeNativeRulesOutcome;
    private long latestNativeRulesAttemptId;
    private string nativeRulesAttemptStatus = "No native Rules action has been attempted.";
    private Task<NativeRulesAttemptResult> latestNativeRulesAttempt = Task.FromResult(
        new NativeRulesAttemptResult(0, string.Empty, NativeRulesAttemptDisposition.None));

    public string NativeRulesAttemptStatus => nativeRulesAttemptStatus;

    public Task<NativeRulesAttemptResult> WaitForLatestNativeRulesAttemptAsync(
        CancellationToken cancellationToken = default)
    {
        Task<NativeRulesAttemptResult> attemptTask;
        lock (nativeAccessibilityActionGate)
            attemptTask = latestNativeRulesAttempt;
        return attemptTask.WaitAsync(cancellationToken);
    }

    private void QueueNativeMailRulesAction(
        Func<Task> coreAction, string failureLabel, bool admittedApply = false,
        Func<MailRulesApplyOperationLease, NativeRulesOutcomeCapture, Func<Task>>? captureOwnedCore = null,
        MailRulesEditorOriginalAction? originalAction = null, bool intakeRefused = false)
    {
        // Give even a held intent its own result before any busy report can
        // reenter the UI. Waiting on the latest native task must not wait for
        // the preceding, admitted Rules action instead.
        var attemptId = Interlocked.Increment(ref latestNativeRulesAttemptId);
        var completion = new TaskCompletionSource<NativeRulesAttemptResult>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        originalAction?.RetainNativeAttempt(completion.Task);
        // A raw/recovery refusal still owns its new typed result, but enters
        // neither the outcome admission nor native/Rules gates or a producer.
        var outcome = intakeRefused ? null : TryReserveNativeMailOutcome(attemptId, failureLabel,
            true, null, completion.Task);
        lock (nativeAccessibilityActionGate)
        {
            latestNativeRulesAttempt = completion.Task;
            latestNativeAccessibilityAction = completion.Task;
        }
        if (outcome is null)
        {
            completion.TrySetResult(new NativeRulesAttemptResult(attemptId,
                failureLabel, NativeRulesAttemptDisposition.Held,
                NativeRulesDomainOutcome.NoChange));
            if (!IsPublishingNativeMailOutcome && CanStartNativeMailWork())
                _ = TryPublishNativeMailOutcomeSnapshotOnActor();
            return;
        }
        // Retain the wrapper's typed completion before any busy/status
        // callback. The later registered runner is a distinct real Task.
        if (!TryTrackNativeMailRunner(ObserveNativeMailTaskAsync(completion.Task),
                replaceLatestAccessibility: false))
        {
            completion.TrySetResult(new NativeRulesAttemptResult(attemptId,
                failureLabel, NativeRulesAttemptDisposition.Held,
                NativeRulesDomainOutcome.NoChange));
            AttachNativeMailOutcomeRunner(outcome, null);
            return;
        }

        Task? actualRunner = null;
        var nativeReserved = false;
        var rulesReserved = false;
        var revision = Interlocked.Increment(ref nativeMailPublicationRevision);
        var statusVersion = Interlocked.Read(ref forwardStatusAssignmentVersion);
        var scope = CaptureNativeMailPresentationScope();
        TaskCompletionSource<bool>? runnerStart = null;
        MailRulesApplyOperationLease? applyOperation = null;
        NativeRulesOutcomeCapture? ownedCapture = null;
        Func<Task>? capturedCore = null;
        Exception? ownedAdmissionFailure = null;
        try
        {
            if (!CanStartNativeMailWork())
            {
                FinishNativeRulesAttempt(completion,
                    new NativeRulesAttemptResult(attemptId, failureLabel,
                        NativeRulesAttemptDisposition.Held, NativeRulesDomainOutcome.NoChange),
                    $"Native Rules attempt {attemptId}: {failureLabel} held; verified actor unavailable.",
                    propagateAffinityFault: false);
                return;
            }
            // Reserve both gates synchronously. A held intent never waits and
            // never replays after an older Apply has changed the mailbox.
            nativeReserved = nativeMailActionLock.Wait(0);
            if (!nativeReserved)
            {
                ReportMailRulesActionBusy();
                FinishNativeRulesAttempt(completion,
                    new NativeRulesAttemptResult(attemptId, failureLabel, NativeRulesAttemptDisposition.Held,
                        NativeRulesDomainOutcome.NoChange),
                    $"Native Rules attempt {attemptId}: {failureLabel} held; another mail action is in progress. No rule action started.");
                return;
            }

            rulesReserved = TryBeginMailRulesAction();
            if (!rulesReserved)
            {
                FinishNativeRulesAttempt(completion,
                    new NativeRulesAttemptResult(attemptId, failureLabel, NativeRulesAttemptDisposition.Held,
                        NativeRulesDomainOutcome.NoChange),
                    $"Native Rules attempt {attemptId}: {failureLabel} held; another rule action is in progress. No rule action started.");
                return;
            }

            if (admittedApply) applyOperation = BeginMailRulesApplyOperation();
            if (captureOwnedCore is not null)
            {
                if (applyOperation is null)
                    throw new InvalidOperationException("Original Rules capture requires its existing Apply lease.");
                // This private callback-free factory captures the whole original
                // Apply or Undo source under the already admitted lease. The
                // same actual per-flight sink reaches the eventual runner; no
                // Stage wrapper, second lease or later source recapture occurs.
                ownedCapture = new NativeRulesOutcomeCapture(attemptId);
                capturedCore = captureOwnedCore(applyOperation, ownedCapture) ??
                    throw new InvalidOperationException("Original Rules capture did not return its owned core.");
            }
            runnerStart = new(TaskCreationOptions.RunContinuationsAsynchronously);
            // Register the actual runner before admission's observable status.
            // A callback can close the VM or select a different Rules scope.
            var runner = RunReservedNativeMailRulesActionAsync(
                coreAction, failureLabel, attemptId, completion, applyOperation,
                revision, statusVersion, scope, runnerStart.Task, outcome, capturedCore, ownedCapture, originalAction);
            actualRunner = runner;
            originalAction?.RetainNativeRunner(runner);
            AttachNativeMailOutcomeRunner(outcome, runner);
            if (!TryTrackNativeMailRunner(runner, replaceLatestAccessibility: false))
            {
                runnerStart.TrySetResult(false);
                FinishNativeRulesAttempt(completion,
                    new NativeRulesAttemptResult(attemptId, failureLabel,
                        NativeRulesAttemptDisposition.Held, NativeRulesDomainOutcome.NoChange),
                    $"Native Rules attempt {attemptId}: {failureLabel} held; mail queue admission unavailable.",
                    propagateAffinityFault: false);
                return;
            }
            PublishNativeRulesAttemptStatus(attemptId,
                $"Native Rules attempt {attemptId}: {failureLabel} admitted and running.");
            if (!CanStartNativeMailWork())
            {
                runnerStart.TrySetResult(false);
                FinishNativeRulesAttempt(completion,
                    new NativeRulesAttemptResult(attemptId, failureLabel,
                        NativeRulesAttemptDisposition.Held, NativeRulesDomainOutcome.NoChange),
                    $"Native Rules attempt {attemptId}: {failureLabel} held after publication; no core started.",
                    propagateAffinityFault: false);
                return;
            }
            // The registered runner now owns both reservations and the apply
            // lease. Its core cannot reenter the visible Rules gate.
            nativeReserved = false;
            rulesReserved = false;
            applyOperation = null;
            runnerStart.TrySetResult(true);
        }
        catch (StatusPresentationAffinityException exception)
        {
            if (captureOwnedCore is not null || originalAction is not null) ownedAdmissionFailure ??= exception;
            // The tracked task was installed before admission. A presentation
            // fault cannot claim that the Rules action itself failed.
            exception.PreserveRulesObservation(new NativeRulesAttemptResult(
                attemptId, failureLabel, NativeRulesAttemptDisposition.PresentationUnconfirmed,
                ReviewRequired: true));
            completion.TrySetException(exception);
            AppStartupTrace.Write("Native Rules presentation fault; outcome unconfirmed.");
            throw;
        }
        catch (Exception error)
        {
            if (captureOwnedCore is not null || originalAction is not null) ownedAdmissionFailure ??= error;
            FinishNativeRulesAttempt(completion,
                new NativeRulesAttemptResult(attemptId, failureLabel, NativeRulesAttemptDisposition.AdmissionFaulted),
                $"Native Rules attempt {attemptId}: {failureLabel} could not be admitted. No rule action started.",
                propagateAffinityFault: false);
            throw;
        }
        finally
        {
            if (captureOwnedCore is null && originalAction is null)
            {
                AttachNativeMailOutcomeRunner(outcome, actualRunner);
                runnerStart?.TrySetResult(false);
                applyOperation?.Dispose();
                if (rulesReserved) mailRulesActionGate.Release();
                if (nativeReserved) nativeMailActionLock.Release();
            }
            else
            {
                // The new original-source admission may fail before a runner
                // exists. Retain A before reporting/cleanup B, release the
                // actual start promise, and attempt each still-owned retirement.
                try { AttachNativeMailOutcomeRunner(outcome, actualRunner); }
                catch (Exception error) { originalAction?.ObserveRetirementObservationFailure(error); ownedAdmissionFailure ??= error; }
                try { runnerStart?.TrySetResult(false); }
                catch (Exception error) { originalAction?.ObserveRetirementObservationFailure(error); ownedAdmissionFailure ??= error; }
                try { applyOperation?.Dispose(); }
                catch (Exception error) { originalAction?.ObserveRetirementObservationFailure(error); ownedAdmissionFailure ??= error; }
                if (rulesReserved)
                    try { mailRulesActionGate.Release(); }
                    catch (Exception error) { originalAction?.ObserveRetirementObservationFailure(error); ownedAdmissionFailure ??= error; }
                if (nativeReserved)
                    try { nativeMailActionLock.Release(); }
                    catch (Exception error) { originalAction?.ObserveRetirementObservationFailure(error); ownedAdmissionFailure ??= error; }
                if (ownedAdmissionFailure is not null)
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ownedAdmissionFailure).Throw();
            }
        }
    }

    private async Task RunReservedNativeMailRulesActionAsync(
        Func<Task> coreAction, string failureLabel, long attemptId,
        TaskCompletionSource<NativeRulesAttemptResult> completion,
        MailRulesApplyOperationLease? applyOperation,
        long revision, long statusVersion, NativeMailPresentationScope scope,
        Task<bool> start, NativeMailOutcomeEntry outcome, Func<Task>? capturedCore,
        NativeRulesOutcomeCapture? ownedCapture, MailRulesEditorOriginalAction? originalAction)
    {
        if (!await start.ConfigureAwait(false))
        {
            originalAction?.ObserveBeforeBodyRefusal();
            return;
        }
        using var ownedApplyOperation = applyOperation;
        var disposition = NativeRulesAttemptDisposition.HandlerReturned;
        StatusPresentationAffinityException? affinityFault = null;
        Task? handlerTask = null;
        var capture = ownedCapture ?? new NativeRulesOutcomeCapture(attemptId);
        lock (nativeAccessibilityActionGate) activeNativeRulesOutcome = capture;
        try
        {
            // The existing native handler intentionally catches core failures.
            // Observe them first without changing its cancellation/error flow.
            async Task ObservedCoreAsync()
            {
                try
                {
                    if (capturedCore is not null)
                    {
                        if (ownedApplyOperation is null || ownedCapture is null ||
                            !ReferenceEquals(capture, ownedCapture) || capture.AttemptId != attemptId)
                            throw new InvalidOperationException("Original Rules runner lost its exact Apply lease or sink.");
                        await capturedCore();
                    }
                    else await coreAction();
                }
                catch (OperationCanceledException)
                {
                    RecordNativeRulesCoreInterruption(NativeRulesDomainOutcome.CoreCanceled);
                    throw;
                }
                catch (StatusPresentationAffinityException)
                {
                    RecordNativeRulesPresentationInterruption();
                    throw;
                }
                catch (Exception)
                {
                    RecordNativeRulesCoreInterruption(NativeRulesDomainOutcome.CoreFailed);
                    throw;
                }
            }
            _ = await PublishMailContentRefreshProjectionAsync(() =>
            {
                if (!CanStartNativeMailWork() ||
                    !TryRecordNativeMailOutcomeMayStart(outcome)) return false;
                handlerTask = RunNativeMailActionBodyAsync(ObservedCoreAsync,
                    failureLabel, revision, statusVersion, scope);
                return handlerTask is not null;
            }, nativeMailQueueClose.Token).ConfigureAwait(false);
            if (handlerTask is null)
            {
                originalAction?.ObserveBeforeBodyRefusal();
                disposition = NativeRulesAttemptDisposition.Held;
            }
            else
                await handlerTask.ConfigureAwait(false);
        }
        catch (StatusPresentationAffinityException exception)
        {
            affinityFault = exception;
            disposition = NativeRulesAttemptDisposition.PresentationUnconfirmed;
        }
        catch (OperationCanceledException) when (
            nativeMailQueueClose.IsCancellationRequested && handlerTask is null)
        {
            disposition = NativeRulesAttemptDisposition.Held;
        }
        catch (Exception)
        {
            // The normal handler already reports action exceptions. This is
            // for an unexpected failure in that handler or its presentation.
            disposition = NativeRulesAttemptDisposition.HandlerFaulted;
        }
        finally
        {
            if (handlerTask is not null)
            {
                try { await handlerTask.ConfigureAwait(false); }
                catch { /* Preserve the original typed interruption below. */ }
            }
            NativeRulesAttemptResult result;
            lock (nativeAccessibilityActionGate)
            {
                if (affinityFault is not null) capture.ReviewRequired = true;
                capture.Closed = true;
                if (ReferenceEquals(activeNativeRulesOutcome, capture)) activeNativeRulesOutcome = null;
                result = new NativeRulesAttemptResult(capture.AttemptId, failureLabel, disposition,
                    capture.Outcome, capture.ItemCount, capture.SkippedCount,
                    capture.HeldCount, capture.HeldImportedRulesCount, capture.ReviewRequired);
            }
            try { mailRulesActionGate.Release(); }
            finally
            {
                try { nativeMailActionLock.Release(); }
                finally
                {
                    if (affinityFault is not null)
                    {
                        affinityFault.PreserveRulesObservation(result);
                        completion.TrySetException(affinityFault);
                        AppStartupTrace.Write("Native Rules presentation fault; outcome unconfirmed.");
                    }
                    else
                    {
                        // Retain the typed domain observation before an actor
                        // result-notification callback can fail or close.
                        completion.TrySetResult(result);
                        await PublishNativeRulesCompletionStatusAsync(result,
                            $"Native Rules attempt {attemptId}: {failureLabel} handler " +
                            (disposition == NativeRulesAttemptDisposition.HandlerReturned ? "returned. " : "faulted. ") +
                            DescribeNativeRulesDomainOutcome(result))
                            .ConfigureAwait(false);
                    }
                }
            }
        }
    }

    private void RecordNativeRulesDomainOutcome(
        NativeRulesDomainOutcome outcome, int itemCount = 0, int skippedCount = 0,
        int heldCount = 0, int heldImportedRulesCount = 0, bool reviewRequired = false)
    {
        lock (nativeAccessibilityActionGate)
        {
            var capture = activeNativeRulesOutcome;
            if (capture is null || capture.Closed) return;
            capture.Outcome = outcome;
            capture.ItemCount = Math.Max(0, itemCount);
            capture.SkippedCount = Math.Max(0, skippedCount);
            capture.HeldCount = Math.Max(0, heldCount);
            capture.HeldImportedRulesCount = Math.Max(0, heldImportedRulesCount);
            capture.ReviewRequired = reviewRequired;
        }
    }

    private void RecordNativeRulesCoreInterruption(NativeRulesDomainOutcome interruption)
    {
        lock (nativeAccessibilityActionGate)
        {
            var capture = activeNativeRulesOutcome;
            if (capture is null || capture.Closed) return;
            if (capture.Outcome == NativeRulesDomainOutcome.NotRecorded)
                capture.Outcome = interruption;
            capture.ReviewRequired = true;
        }
    }

    private void RecordNativeRulesPresentationInterruption()
    {
        lock (nativeAccessibilityActionGate)
        {
            var capture = activeNativeRulesOutcome;
            if (capture is not null && !capture.Closed)
                capture.ReviewRequired = true;
        }
    }

    private static string DescribeNativeRulesDomainOutcome(NativeRulesAttemptResult result)
    {
        var detail = result.DomainOutcome switch
        {
            NativeRulesDomainOutcome.NoChange =>
                "No requested rule change was acknowledged in this attempt; review the current Rules state.",
            NativeRulesDomainOutcome.SnapshotUnavailable =>
                "Current local Rules snapshot unavailable. Reload Rules before retrying.",
            NativeRulesDomainOutcome.NeedsRuleInput =>
                "Rule draft needs a name and match text; no save was started.",
            NativeRulesDomainOutcome.NeedsSelection =>
                "Select a saved rule before this action; no change was started.",
            NativeRulesDomainOutcome.EditorReviewRequired =>
                "Rules editor selection or draft needs review. Choose New Rule explicitly for a new rule, or select and edit a saved row before saving.",
            NativeRulesDomainOutcome.ApplyAdmissionHeld =>
                "Apply could not read and admit saved rules. No apply action started; restore Rules before retrying.",
            NativeRulesDomainOutcome.NoSavedRules =>
                "No saved rules are available to Apply. Save a rule first.",
            NativeRulesDomainOutcome.CoreCanceled =>
                "Rule action was interrupted; its outcome is not confirmed. Review before retrying.",
            NativeRulesDomainOutcome.CoreFailed =>
                "Rule action reported an error; its outcome is not confirmed. Review before retrying.",
            NativeRulesDomainOutcome.PreviewReady =>
                $"Preview ready with {result.ItemCount} preview item(s). No mail changed." +
                DescribeHeldImportedRules(result),
            NativeRulesDomainOutcome.DryRunReady =>
                $"Dry run returned {result.ItemCount} preview item(s). No mail changed." +
                DescribeHeldImportedRules(result),
            NativeRulesDomainOutcome.SaveAcknowledged =>
                "Rule save acknowledged. Verify the current list before another edit.",
            NativeRulesDomainOutcome.DeleteAcknowledged =>
                "Rule deletion acknowledged. Verify the current list before another edit.",
            NativeRulesDomainOutcome.ReorderAcknowledged =>
                "Rule reorder acknowledged. Verify the current list before another edit.",
            NativeRulesDomainOutcome.ExportAcknowledged =>
                $"Export routine returned for {result.ItemCount} rule(s). Verify tapal-mail-rules-export.json in the Tapal config folder.",
            NativeRulesDomainOutcome.ImportAcknowledged =>
                $"Import save acknowledged for {result.ItemCount} rule(s) from the Tapal config exchange file. Review the current list.",
            NativeRulesDomainOutcome.ImportUnconfirmed =>
                "Import may have saved rules; review the current list before retrying.",
            NativeRulesDomainOutcome.ApplySettled =>
                $"Local Apply pass ended: {result.ItemCount} action(s) acknowledged, " +
                $"{result.SkippedCount} skipped, {result.HeldCount} held at queue admission." +
                DescribeHeldImportedRules(result) +
                (result.ReviewRequired ? " Review admissions and mailbox before retrying." : string.Empty) +
                " Provider replay may still be pending.",
            NativeRulesDomainOutcome.ApplyUnconfirmed =>
                $"Apply has {result.ItemCount} earlier local acknowledgement(s); " +
                "the next outcome is unconfirmed. Review the mailbox before retrying." +
                DescribeHeldImportedRules(result),
            NativeRulesDomainOutcome.OriginalUndoLocalAcknowledged =>
                $"All {result.ItemCount} original move group(s) were restored locally. Read, flag and label effects remain unchanged; provider delivery is unconfirmed.",
            NativeRulesDomainOutcome.OriginalUndoHeld =>
                "The whole original move Undo is known Held; no restore was committed. Review this exact attempt before any explicit retry.",
            NativeRulesDomainOutcome.OriginalUndoUnconfirmed =>
                "The original move Undo outcome is unconfirmed. Review this same attempt; no restore replay is granted.",
            _ => "No Rules outcome was confirmed for this attempt. Review Rules state and mailbox before retrying."
        };
        if (!result.ReviewRequired) return detail;
        return result.DomainOutcome switch
        {
            NativeRulesDomainOutcome.ApplySettled or NativeRulesDomainOutcome.ApplyUnconfirmed or
                NativeRulesDomainOutcome.ImportUnconfirmed or NativeRulesDomainOutcome.CoreCanceled or
                NativeRulesDomainOutcome.CoreFailed => detail,
            _ => detail + " A later step was interrupted; review before retrying."
        };
    }

    private static string DescribeHeldImportedRules(NativeRulesAttemptResult result) =>
        result.HeldImportedRulesCount == 0 ? string.Empty :
            $" {result.HeldImportedRulesCount} imported rule(s) were held for source-generation review in this pass.";

    private void FinishNativeRulesAttempt(
        TaskCompletionSource<NativeRulesAttemptResult> completion,
        NativeRulesAttemptResult result, string status,
        bool propagateAffinityFault = true)
    {
        StatusPresentationAffinityException? affinityFault = null;
        try { PublishNativeRulesAttemptStatus(result.AttemptId, status); }
        catch (StatusPresentationAffinityException exception)
        {
            affinityFault = exception;
            exception.PreserveRulesObservation(result with
            {
                Disposition = NativeRulesAttemptDisposition.PresentationUnconfirmed,
                ReviewRequired = true
            });
            AppStartupTrace.Write("Native Rules presentation fault; outcome unconfirmed.");
        }
        catch (Exception)
        {
            AppStartupTrace.Write("Native Rules attempt status could not be published.");
        }
        finally
        {
            if (affinityFault is null) completion.TrySetResult(result);
            else completion.TrySetException(affinityFault);
        }
        if (propagateAffinityFault && affinityFault is not null)
            throw affinityFault;
    }

    private void PublishNativeRulesAttemptStatus(long attemptId, string status)
    {
        // A first admitted attempt can finish after a second one is held.
        // Its late completion must not erase the later attempt's AX result.
        if (attemptId != Volatile.Read(ref latestNativeRulesAttemptId) ||
            !CanStartNativeMailWork()) return;
        nativeRulesAttemptStatus = status;
        OnPropertyChanged(nameof(NativeRulesAttemptStatus));
    }

    private void QueueNativeCleanAction(Func<Task> action, string failureLabel)
    {
        TrackNativeAccessibilityAction(RunNativeCleanActionAsync(action, failureLabel));
    }

    private void QueueNativeCleaningReplayAction(Func<Task> action, string failureLabel)
    {
        // Retain the native wrapper, including its semaphore wait and error UI,
        // as a separate original Task. The generated command retains its own Full.
        if (!TryStartCleaningReplayNativeOwnedTask(
                owner => RunNativeCleanActionAsync(action, failureLabel, owner),
                out var actual)) return;
        TrackNativeAccessibilityAction(actual);
    }

    private void QueueNativeAgentAction(Func<Task> action, string failureLabel)
    {
        TrackNativeAccessibilityAction(RunNativeAgentActionAsync(action, failureLabel));
    }

    private void QueueNativeDiagnosticsAction(Func<Task> action, string failureLabel)
    {
        TrackNativeAccessibilityAction(RunNativeDiagnosticsActionAsync(action, failureLabel));
    }

    private bool QueueNativePublicBacklogAction(
        string failureLabel, PublicBacklogTaskKind kind)
    {
        // The original native wrapper also owns its semaphore wait and error
        // presentation. A refused duplicate must not replace the admitted waiter.
        if (!TryStartPublicSyncBacklogNativeTask(failureLabel, kind, out var actual)) return false;
        TrackNativeAccessibilityAction(actual);
        return true;
    }

    public Task WaitForNativeAccessibilityActionAsync(CancellationToken cancellationToken = default)
    {
        Task actionTask;
        lock (nativeAccessibilityActionGate)
        {
            actionTask = latestNativeAccessibilityAction;
        }

        return actionTask.WaitAsync(cancellationToken);
    }

    private void TrackNativeAccessibilityAction(Task actionTask)
    {
        lock (nativeAccessibilityActionGate)
        {
            latestNativeAccessibilityAction = actionTask;
        }
    }

    private async Task RunNativeMailActionAsync(
        Func<Task> action, string failureLabel, long attemptId, long revision,
        long statusVersion, NativeMailPresentationScope scope, Task<bool> start,
        TaskCompletionSource<NativeMailAttemptResult> completion,
        NativeMailOutcomeEntry outcome)
    {
        var acquired = false;
        var mayHaveStarted = false;
        Task? actionTask = null;
        try
        {
            if (!await start.ConfigureAwait(false))
            {
                completion.TrySetResult(new(attemptId, failureLabel,
                    NativeMailAttemptDisposition.HeldBeforeStart, false));
                return;
            }
            await nativeMailActionLock.WaitAsync(nativeMailQueueClose.Token)
                .ConfigureAwait(false);
            acquired = true;
            var admitted = await PublishMailContentRefreshProjectionAsync(() =>
            {
                if (!CanStartNativeMailWork() ||
                    !TryRecordNativeMailOutcomeMayStart(outcome)) return false;
                mayHaveStarted = true;
                actionTask = action();
                return actionTask is not null;
            }, nativeMailQueueClose.Token).ConfigureAwait(false);
            if (!admitted || actionTask is null)
            {
                if (actionTask is not null)
                {
                    try { await actionTask.ConfigureAwait(false); }
                    catch { /* Retain uncertainty from the failed handoff. */ }
                }
                completion.TrySetResult(new(attemptId, failureLabel,
                    mayHaveStarted ? NativeMailAttemptDisposition.UnconfirmedAfterStart :
                        NativeMailAttemptDisposition.HeldBeforeStart, mayHaveStarted));
                return;
            }
            await actionTask.ConfigureAwait(false);
            completion.TrySetResult(new(attemptId, failureLabel,
                NativeMailAttemptDisposition.HandlerReturned, true));
        }
        catch (OperationCanceledException)
        {
            if (actionTask is not null)
            {
                try { await actionTask.ConfigureAwait(false); }
                catch { /* Its effect remains conservatively interrupted. */ }
            }
            completion.TrySetResult(new(attemptId, failureLabel,
                mayHaveStarted ? NativeMailAttemptDisposition.InterruptedAfterStart :
                    NativeMailAttemptDisposition.HeldBeforeStart, mayHaveStarted));
        }
        catch (Exception exception)
        {
            if (actionTask is not null)
            {
                try { await actionTask.ConfigureAwait(false); }
                catch { /* The first handoff fault remains the typed uncertainty. */ }
            }
            completion.TrySetResult(new(attemptId, failureLabel,
                mayHaveStarted ? NativeMailAttemptDisposition.UnconfirmedAfterStart :
                    NativeMailAttemptDisposition.HeldBeforeStart, mayHaveStarted,
                exception.GetType().Name));
            if (mayHaveStarted)
                await PublishNativeMailFailureAsync(failureLabel,
                    exception.GetType().Name, revision, statusVersion, scope)
                    .ConfigureAwait(false);
        }
        finally
        {
            if (acquired) nativeMailActionLock.Release();
        }
    }

    private async Task RunNativeMailActionBodyAsync(
        Func<Task> action, string failureLabel, long revision, long statusVersion,
        NativeMailPresentationScope scope)
    {
        try { await action().ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        catch (StatusPresentationAffinityException) { throw; }
        catch (Exception exception)
        {
            await PublishNativeMailFailureAsync(failureLabel, exception.GetType().Name,
                revision, statusVersion, scope).ConfigureAwait(false);
        }
    }

    private async Task RunNativeCleanActionAsync(Func<Task> action, string failureLabel,
        CleaningOwnedFollowup? replayOwner = null)
    {
        await nativeCleanActionLock.WaitAsync();
        try
        {
            if (replayOwner is not null && !replayOwner.IsCurrent) return;
            await action();
        }
        catch (OperationCanceledException)
        {
        }
        catch (StatusPresentationAffinityException)
        {
            throw;
        }
        catch (Exception exception)
        {
            if (replayOwner is null)
            {
                CleaningLoading.SetError($"{failureLabel} could not finish. Review the affected item before retrying.");
                StatusText = $"{failureLabel} failed";
                AddAudit("TAPAL", $"{failureLabel} native action failed", exception.GetType().Name);
                NotifyCleaningDecisionQueueChanged();
                return;
            }
            bool Current() => replayOwner.IsCurrent;
            try
            {
                // The actual action error belongs to the native outer Full. A
                // close that revokes its presentation cannot turn that error
                // into a successful retired Task.
                if (!Current()) throw;
                var loading = CleaningLoading.TrySetErrorOwned(
                    $"{failureLabel} could not finish. Review the affected item before retrying.", Current);
                if (loading.NotificationFailure is { } notification)
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(notification).Throw();
                if (!Current()) throw;
                if (!loading.IsConfirmed) throw; // A newer presentation does not erase the action error.
                _ = SetStatusText($"{failureLabel} failed", _ => Current());
                if (!Current()) throw;
                _ = AddAuditOwned("TAPAL", $"{failureLabel} native action failed",
                    exception.GetType().Name, Current);
                if (!Current()) throw;
                NotifyCleaningDecisionQueueChanged(Current);
                if (!Current()) throw;
                // Error UI is a publication about the failed original action,
                // not a successful result for the outer native Task or close.
                throw;
            }
            catch (Exception reportError) when (!ReferenceEquals(reportError, exception))
            {
                throw new AggregateException(exception, reportError);
            }
        }
        finally
        {
            nativeCleanActionLock.Release();
        }
    }

    private async Task RunNativeAgentActionAsync(Func<Task> action, string failureLabel)
    {
        try
        {
            await action();
        }
        catch (OperationCanceledException)
        {
        }
        catch (StatusPresentationAffinityException)
        {
            throw;
        }
        catch (Exception exception)
        {
            StatusText = $"{failureLabel} failed";
            AddAudit("TAPAL", $"{failureLabel} native action failed", exception.GetType().Name);
            NotifyMcpCompanionChanged();
        }
    }

    private async Task RunNativeDiagnosticsActionAsync(
        Func<Task> action, string failureLabel,
        PublicBacklogFollowup? backlogOwner = null)
    {
        await nativeDiagnosticsActionLock.WaitAsync();
        try
        {
            if (backlogOwner is not null && !backlogOwner.IsCurrent) return;
            await action();
        }
        catch (OperationCanceledException)
        {
        }
        catch (StatusPresentationAffinityException)
        {
            throw;
        }
        catch (Exception exception)
        {
            if (backlogOwner is null)
            {
                DiagnosticsBundleStatus = $"{failureLabel} failed: {DescribeStartupFailure(exception)}";
                StatusText = $"{failureLabel} failed";
                AddAudit("TAPAL", $"{failureLabel} native action failed", exception.GetType().Name);
                NotifySyncBacklogStateChanged();
                return;
            }
            bool Current() => backlogOwner.IsCurrent;
            try
            {
                // A known original command error cannot become successful
                // wrapper retirement when close revokes its display tail.
                if (!Current()) throw;
                if (!TrySetDiagnosticsBundleStatusOwned(
                        $"{failureLabel} failed: {DescribeStartupFailure(exception)}", Current)) throw;
                if (!Current() || !SetStatusText($"{failureLabel} failed", _ => Current())) throw;
                if (!Current() || !AddAuditOwned("TAPAL",
                        $"{failureLabel} native action failed", exception.GetType().Name, Current)) throw;
                if (!Current()) throw;
                NotifySyncBacklogStateChanged(Current);
                if (!Current()) throw;
                throw;
            }
            catch (Exception reporting) when (!ReferenceEquals(reporting, exception))
            {
                throw new AggregateException(exception, reporting);
            }
        }
        finally
        {
            nativeDiagnosticsActionLock.Release();
        }
    }

}
