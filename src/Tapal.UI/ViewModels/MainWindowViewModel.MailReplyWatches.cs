// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal Foundation contributors.
using CommunityToolkit.Mvvm.Input;
using Innvt.Framework.Abstractions.Persistence;
using Innvt.Framework.Abstractions.Recovery;
using Innvt.Framework.Core.Recovery;
using System.Globalization;
using Tapal.App.Services;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private IReadOnlyList<MailReplyWatch> mailReplyWatches = Array.Empty<MailReplyWatch>();
    private IReadOnlyList<MailReplyWatchProgress> mailReplyWatchProgress = Array.Empty<MailReplyWatchProgress>();
    private IReadOnlyList<MailReplyWatchSendRequest> pendingSentWatches = Array.Empty<MailReplyWatchSendRequest>();
    private bool pendingSentAdmissionHeld;
    private bool mailReplyWatchAutomationHeld;
    private MailReplyWatch? selectedReplyWatch;
    private MailReplyWatchSendRequest? selectedPendingSentWatch;
    private long mailReplyWatchSelectionIntent, pendingSentSelectionIntent, mailReplyWatchActionIntent;
    private bool awaitingRepliesOpen, showReplyWatchHistory;
    private string mailReplyWatchStatusKey = "mail.awaiting.on-demand";
    private string? mailReplyWatchDeadlineStatusKey;
    private string? mailReplyWatchHistoryOutcomeKey;
    private long mailReplyWatchHistoryOutcomeRevision;
    private MailReplyWatchAlertRecordReview? selectedAlertRecordReview;
    private long selectedAlertRecordSelectionIntent, selectedAlertRecordActionIntent;
    private string? pendingSentOutcomeKey;
    private long pendingSentOutcomeRevision;
    private MailReplyWatchAction? currentReplyWatchAction;
    private readonly List<MailReplyWatchAction> replyWatchDebt = new();
    private ReplyWatchDeadlineDraft? replyWatchDeadlineDraft;
    private long replyWatchDeadlineEditIntent;
    private MailReplyWatchAction? replyDeadlineSubmittedAction;
    // Only displaced submissions whose visible pointer is about to be dropped
    // while their original full/physical tail still needs custody. Current and
    // failed actions otherwise stay in the existing pointers/replyWatchDebt.
    private const int MaximumDisplacedReplyDeadlineActions = 32;
    private readonly List<MailReplyWatchAction> replyDeadlineDisplacedActions = new(MaximumDisplacedReplyDeadlineActions);
    private ReplyDeadlineOrdinaryCloseCapture? replyDeadlineOrdinaryCloseCapture;
    private long replyDeadlineOrdinaryCloseIntent;
    private string? replyDeadlineCloseStatusKey;

    // An unsaved civil-time choice belongs to one explicit watch/view offer.
    // It stays in this VM across incidental navigation/refresh. Restart recovery
    // is separately pending; this does not create another persistent document.
    private sealed record ReplyWatchDeadlineDraft(MailReplyWatch Watch, Func<bool> OriginalCurrent,
        TimeZoneInfo Zone, CultureInfo Culture, DateOnly? OriginalLocalDay, string OriginalDateText,
        TimeSpan? Time, string DateText, long EditIntent);

    // All received child facts remain rooted by this action and the existing
    // background admission group. A completed flag never retires storage debt.
    private sealed class MailReplyWatchAction
    {
        internal readonly TaskCompletionSource Start = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly MailReplyWatchMutationObservation Mutation = new();
        internal Task Full = null!;
        internal Task? DeadlinePhysicalFull;
        internal readonly List<OriginalReplyDeadlineRecoveryOperation> DeadlinePreMailProfileOwners = new();
        internal IObservedDocumentState<FormRecoveryPayload<ReplyDeadlineUnfinishedInput>>? DeadlinePreMailKnownCheckpoint;
        internal Exception? DeadlinePreMailPresentationFailure;
        internal bool DeadlinePreMailCheckpointBoundAtFailure;
        internal bool DeadlinePreMailPresentationReviewed;
        internal Task? SourceRead, IncomingRead, DocumentRead, Navigation;
        internal Task<bool>? DeadlineEditorPublication, NavigationPublication;
        internal Task<ReplyWatchDeadlineReconciliation>? DeadlineReconciliation;
        internal ReplyWatchDeadlineReconciliationObservation? DeadlineObservation;
        internal MailReplyWatchMatchAttempt? Match;
        internal ReplyWatchDeadlineDraft? SubmittedDeadlineDraft;
        internal MailReplyWatchWriteResult? DeadlineWriteResult;
        internal FormRecoverySession<ReplyDeadlineUnfinishedInput>? DeadlineRecoverySession;
        internal FormRecoverySession<ReplyDeadlineUnfinishedInput>.OriginalAction? DeadlineRecoverySubmission;
        internal ReplyDeadlineUnfinishedInput? DeadlineSubmittedInput;
        internal FormRecoverySnapshot<ReplyDeadlineUnfinishedInput>? DeadlineSubmittedSnapshot;
        internal StatusPresentationActorBinding? DeadlineRecoveryActor;
        internal Task<bool>? DeadlineOutcomeCheckpoint, DeadlineNativeCheckpoint;
        internal Exception? DeadlineOutcomeCheckpointFailure, DeadlineNativeCheckpointFailure;
        internal bool DeadlineMailOutcomeCheckpointVerified;
        internal bool DeadlineSubmittedCheckpointVerified;
        internal MailReplyWatch? HistoryRemovalObserved;
        internal MailReplyWatch? AlertRecordReviewObserved;
        internal MailReplyWatchSendRequest? PendingMutationObserved;
        internal MailReminderService.PendingSentStopResult? PendingStopResult;
        internal TrackedSendHistoryRemovalOperation? HistoryDataOperation;
        internal TrackedSendHistoryRemovalResult? HistoryDataResult;
        internal Exception? Failure, PresentationFailure;
        internal bool HistoryRemovalRequested, HistoryRemovalInformed, HistoryRemovalKnownRefusal,
            RemovalReturned, ClearSelectionAfterRemoval;
        internal bool PendingStopRequested, PendingClearRequested, PendingMutationReturned,
            PendingClearKnownRefusal, ClearPendingSelectionAfterMutation;
        internal bool Running = true;
    }
    public IReadOnlyList<MailReplyWatch> ReplyWatches => showReplyWatchHistory ? mailReplyWatches :
        mailReplyWatches.Where(watch => watch.State == MailReplyWatchState.Waiting).ToArray();
    public IReadOnlyList<MailReplyWatchSendRequest> PendingSentWatches => showReplyWatchHistory ? pendingSentWatches :
        pendingSentWatches.Where(item => item.State is MailReplyWatchPendingSentState.Prepared or
            MailReplyWatchPendingSentState.ResponseObserved or MailReplyWatchPendingSentState.ManualReview).ToArray();
    public MailReplyWatchSendRequest? SelectedPendingSentWatch
    {
        get => selectedPendingSentWatch;
        set
        {
            var intent = checked(++pendingSentSelectionIntent);
            if (ReferenceEquals(selectedPendingSentWatch, value)) { NotifyMailReplyWatches(); return; }
            OnPropertyChanging(nameof(SelectedPendingSentWatch));
            if (intent != pendingSentSelectionIntent) return;
            selectedPendingSentWatch = value;
            OnPropertyChanged(nameof(SelectedPendingSentWatch));
            if (intent == pendingSentSelectionIntent) NotifyMailReplyWatches();
        }
    }
    public bool ShowReplyWatchHistory
    {
        get => showReplyWatchHistory;
        set
        {
            var intent = checked(++mailReplyWatchSelectionIntent);
            if (showReplyWatchHistory == value) { NotifyMailReplyWatches(); return; }
            OnPropertyChanging(nameof(ShowReplyWatchHistory));
            if (intent != mailReplyWatchSelectionIntent) return;
            showReplyWatchHistory = value;
            NotifyMailReplyWatches();
        }
    }
    public string AwaitingHistoryLabel => ShellLocalization["mail.awaiting.history"].Text;
    public string PendingSentRequestsLabel => ShellLocalization["mail.awaiting.pending-requests"].Text;
    public string PendingSentReviewLabel => ShellLocalization["mail.awaiting.review-request"].Text;
    public string PendingSentStopLabel => ShellLocalization["mail.awaiting.stop-request"].Text;
    public string PendingSentStopHelp => ShellLocalization["mail.awaiting.stop-request-help"].Text;
    public string PendingSentClearLabel => ShellLocalization["mail.awaiting.clear-terminal-request"].Text;
    public string PendingSentClearHelp => ShellLocalization[selectedPendingSentWatch?.CriticalHistoryRetained == true
        ? "mail.awaiting.critical-history-retained" : "mail.awaiting.clear-terminal-request-help"].Text;
    public bool HasTerminalPendingSentSelection => showReplyWatchHistory && selectedPendingSentWatch is { } selected &&
        selected.State is MailReplyWatchPendingSentState.Stopped or
            MailReplyWatchPendingSentState.Activated or MailReplyWatchPendingSentState.Cancelled;
    public string SelectedPendingSentStatus => selectedPendingSentWatch is not { } pending ? string.Empty :
        ShellLocalization[pending.State switch
        {
            MailReplyWatchPendingSentState.Prepared => "mail.awaiting.request-prepared",
            MailReplyWatchPendingSentState.ResponseObserved => "mail.awaiting.request-response",
            MailReplyWatchPendingSentState.ManualReview => "mail.awaiting.request-manual",
            MailReplyWatchPendingSentState.Stopped => "mail.awaiting.request-stopped",
            MailReplyWatchPendingSentState.Activated => "mail.awaiting.request-activated",
            _ => "mail.awaiting.request-send-cancelled"
        }].Text;
    public MailReplyWatch? SelectedReplyWatch
    {
        get => selectedReplyWatch;
        set
        {
            var intent = checked(++mailReplyWatchSelectionIntent); // Equal ingress supersedes old actions too.
            if (ReferenceEquals(selectedReplyWatch, value)) { NotifyMailReplyWatches(); return; }
            OnPropertyChanging(nameof(SelectedReplyWatch));
            if (intent != mailReplyWatchSelectionIntent) return;
            selectedReplyWatch = value;
            OnPropertyChanged(nameof(SelectedReplyWatch));
            if (intent == mailReplyWatchSelectionIntent) NotifyMailReplyWatches();
        }
    }
    public bool IsAwaitingRepliesVisible => awaitingRepliesOpen && IsInboxSection;
    public bool IsOrdinaryMailListVisible => !IsAwaitingRepliesVisible;
    public string AwaitingRepliesLabel => ShellLocalization["mail.awaiting.title"].Text;
    public string AwaitingRepliesHelp => ShellLocalization["mail.awaiting.help"].Text;
    public string AwaitingRepliesStatus => ShellLocalization[mailReplyWatchStatusKey].Text;
    public bool HasAwaitingDeadlineNotificationStatus => mailReplyWatchDeadlineStatusKey is not null;
    public string AwaitingDeadlineNotificationStatus => mailReplyWatchDeadlineStatusKey is { } key
        ? ShellLocalization[key].Text : string.Empty;
    public bool HasAwaitingHistoryRemovalOutcome => mailReplyWatchHistoryOutcomeKey is { } key &&
        key != mailReplyWatchStatusKey;
    public string AwaitingHistoryRemovalOutcome => HasAwaitingHistoryRemovalOutcome
        ? ShellLocalization[mailReplyWatchHistoryOutcomeKey!].Text : string.Empty;
    public bool HasPendingSentOutcome => pendingSentOutcomeKey is { } key && key != mailReplyWatchStatusKey;
    public string PendingSentOutcome => HasPendingSentOutcome
        ? ShellLocalization[pendingSentOutcomeKey!].Text : string.Empty;
    public string PendingSentWatchStatus => pendingSentAdmissionHeld
        ? ShellLocalization["mail.awaiting.request-capacity-held"].Text : pendingSentWatches.Any(item =>
        item.State == MailReplyWatchPendingSentState.ManualReview)
        ? ShellLocalization["mail.awaiting.sent-review"].Text : pendingSentWatches.Any(item =>
            item.State == MailReplyWatchPendingSentState.Prepared)
            ? ShellLocalization["mail.awaiting.send-pending"].Text : pendingSentWatches.Any(item =>
                item.State == MailReplyWatchPendingSentState.ResponseObserved)
                ? ShellLocalization["mail.awaiting.sent-pending"].Text : string.Empty;
    public string WatchSelectedSentLabel => ShellLocalization["mail.awaiting.watch-sent"].Text;
    public string AwaitingRefreshLabel => ShellLocalization["mail.awaiting.refresh"].Text;
    public string AwaitingCloseLabel => ShellLocalization["mail.awaiting.close"].Text;
    public string AwaitingCompleteLabel => ShellLocalization["mail.awaiting.complete"].Text;
    public string AwaitingCancelLabel => ShellLocalization["mail.awaiting.cancel"].Text;
    public string AwaitingRemoveHistoryLabel => ShellLocalization["mail.awaiting.remove-history"].Text;
    public string AwaitingRemoveHistoryHelp => ShellLocalization["mail.awaiting.remove-history-help"].Text;
    public string AwaitingDismissUnresolvedLabel => ShellLocalization["mail.awaiting.dismiss-unresolved"].Text;
    public string AwaitingDismissUnresolvedHelp => ShellLocalization["mail.awaiting.dismiss-unresolved-help"].Text;
    public string AwaitingOpenSourceLabel => ShellLocalization["mail.awaiting.open-source"].Text;
    public string AwaitingOpenObservedReplyLabel => ShellLocalization["mail.awaiting.open-observed-reply"].Text;
    public string AwaitingOpenObservedReplyHelp => ShellLocalization["mail.awaiting.open-observed-reply-help"].Text;
    public bool HasSelectedObservedReplyAction => HasSelectedAlertRecordAction &&
        selectedReplyWatch is { Reply: { } reply } watch &&
        MailReplyWatchInput.Reply(reply, watch.Source.Claim);
    public string AwaitingQualifyReplyLabel => ShellLocalization["mail.awaiting.qualify"].Text;
    public string AwaitingDeadlineOneLabel => ShellLocalization["mail.awaiting.deadline-one"].Text;
    public string AwaitingDeadlineThreeLabel => ShellLocalization["mail.awaiting.deadline-three"].Text;
    public string AwaitingDeadlineSevenLabel => ShellLocalization["mail.awaiting.deadline-seven"].Text;
    public string AwaitingNoDeadlineLabel => ShellLocalization["mail.awaiting.no-deadline"].Text;
    public string AwaitingAlertRecordLabel => ShellLocalization["mail.awaiting.alert-record-label"].Text;
    public string AwaitingAlertRecordHelp => ShellLocalization["mail.awaiting.alert-record-help"].Text;
    public bool HasSelectedAlertRecordAction => showReplyWatchHistory &&
        selectedReplyWatch is { State: MailReplyWatchState.ReplyObserved } selected &&
        mailReplyWatches.Where(row => row.Id == selected.Id).Take(2).ToArray() is [var current] &&
        MailReplyWatchInput.SequenceMatches([current], [selected]);
    private MailReplyWatchAlertRecordReview? CurrentSelectedAlertRecordReview =>
        HasSelectedAlertRecordAction && selectedAlertRecordReview is { } review &&
        selectedAlertRecordSelectionIntent == mailReplyWatchSelectionIntent &&
        selectedAlertRecordActionIntent == mailReplyWatchActionIntent &&
        MailReplyWatchInput.SequenceMatches([review.Watch], [selectedReplyWatch!])
            ? review : null;
    public bool HasSelectedAlertRecordReview => CurrentSelectedAlertRecordReview is not null;
    public string SelectedAlertRecordReview => CurrentSelectedAlertRecordReview is { } review
        ? ShellLocalization[review.State switch
        {
            MailReplyWatchAlertRecordState.Changed => "mail.awaiting.alert-record-changed",
            MailReplyWatchAlertRecordState.NoLinkedIntent => "mail.awaiting.alert-record-no-intent",
            MailReplyWatchAlertRecordState.NoRetainedRecord => "mail.awaiting.alert-record-no-record",
            MailReplyWatchAlertRecordState.RequestAccepted => "mail.awaiting.alert-record-accepted",
            MailReplyWatchAlertRecordState.RequestRejected => "mail.awaiting.alert-record-rejected",
            MailReplyWatchAlertRecordState.Indeterminate => "mail.awaiting.alert-record-uncertain",
            _ => "mail.awaiting.alert-record-held"
        }].Text : string.Empty;
    public string SelectedReplyWatchStatus => selectedReplyWatch is not { } watch ? "" :
        watch.State == MailReplyWatchState.Waiting && mailReplyWatchAutomationHeld
            ? ShellLocalization["mail.awaiting.capacity-held"].Text :
        watch.State == MailReplyWatchState.Waiting && mailReplyWatchProgress.FirstOrDefault(item => item.WatchId == watch.Id) is { } progress
            ? ShellLocalization[ReplyWatchProgressStatus(progress)].Text
            : ShellLocalization[watch.State switch
        {
            MailReplyWatchState.Completed => "mail.awaiting.completed",
            MailReplyWatchState.Cancelled => "mail.awaiting.cancelled",
            MailReplyWatchState.ReplyObserved => "mail.awaiting.reply-observed",
            _ => "mail.awaiting.waiting"
        }].Text;
    public string SelectedReplyWatchDeadline => selectedReplyWatch is null ? "" : selectedReplyWatch.DeadlineAtUtc is { } date
        ? ShellLocalization.Format("mail.awaiting.deadline", [date.ToLocalTime().ToString("g", System.Globalization.CultureInfo.CurrentCulture)]).Text
        : ShellLocalization["mail.awaiting.no-deadline"].Text;
    private MailReplyWatchProgress? SelectedUnresolvedReplyProgress => showReplyWatchHistory &&
        selectedReplyWatch is { State: not MailReplyWatchState.Waiting } selected &&
        mailReplyWatches.Any(row => row.Id == selected.Id && row.Version == selected.Version && row == selected)
            ? mailReplyWatchProgress.FirstOrDefault(progress => progress.WatchId == selected.Id &&
                progress.PendingReply is { Applied: false }) : null;
    public bool HasSelectedUnresolvedReplyObservation => SelectedUnresolvedReplyProgress is not null;
    public bool HasOrdinaryReplyWatchHistorySelection => showReplyWatchHistory &&
        selectedReplyWatch is { State: not MailReplyWatchState.Waiting } &&
        !HasSelectedUnresolvedReplyObservation;
    public string SelectedUnresolvedReplyStatus
    {
        get
        {
            if (selectedReplyWatch is not { } watch ||
                SelectedUnresolvedReplyProgress?.PendingReply is not { } pending) return string.Empty;
            var date = pending.Reply.ObservedAtUtc.ToLocalTime().ToString("g", System.Globalization.CultureInfo.CurrentCulture);
            return ShellLocalization.Format(watch.State == MailReplyWatchState.ReplyObserved
                ? "mail.awaiting.unresolved-selected-known-reply" : "mail.awaiting.unresolved-selected",
                [date]).Text;
        }
    }

    private bool CanUseReplyWatches => !disposed && initialized && IsInboxSection &&
        !Volatile.Read(ref startupShutdownRequested) && !Volatile.Read(ref backgroundOwnedWorkClosed) &&
        statusPresentationActor is { IsCurrentActor: true } && !mailContentActorHandoffUnavailable &&
        currentReplyWatchAction?.Running != true && replyWatchDebt.Count < 32 &&
        AllowsAppEffect(TapalAppEffect.PersonalInformation);
    private bool CanChangeReplyWatch => CanUseReplyWatches && selectedReplyWatch is { State: MailReplyWatchState.Waiting } selected &&
        mailReplyWatches.Any(row => row.Id == selected.Id && row.Version == selected.Version);
    private bool CanRemoveReplyWatchHistory => CanUseReplyWatches && showReplyWatchHistory &&
        selectedReplyWatch is { } selected && selected.State != MailReplyWatchState.Waiting &&
        mailReplyWatches.Any(row => row.Id == selected.Id && row.Version == selected.Version);
    private bool CanDismissUnresolvedReplyHistory => CanRemoveReplyWatchHistory &&
        SelectedUnresolvedReplyProgress is not null;
    private bool CanReviewSelectedAlertRecord => CanUseReplyWatches && HasSelectedAlertRecordAction;
    private bool CanReviewPendingSent => CanUseReplyWatches && selectedPendingSentWatch is { } selected &&
        pendingSentWatches.Any(row => row.OperationId == selected.OperationId && row.Version == selected.Version && row == selected);
    private bool CanStopPendingSent => CanReviewPendingSent && selectedPendingSentWatch!.State is
        MailReplyWatchPendingSentState.Prepared or MailReplyWatchPendingSentState.ResponseObserved or
        MailReplyWatchPendingSentState.ManualReview;
    private bool CanClearTerminalPendingSent => CanReviewPendingSent && HasTerminalPendingSentSelection &&
        selectedPendingSentWatch?.CanRemoveHistory == true;
    private bool CanOpenReplyWatchSource => CanUseReplyWatches && selectedReplyWatch is not null;
    private bool CanOpenObservedReply => CanUseReplyWatches && HasSelectedObservedReplyAction;
    private bool CanWatchSelectedSent => CanUseReplyWatches && CaptureReplyWatchMailAdmission(WellKnownFolder.Sent) is not null;
    private bool CanQualifySelectedReply => CanChangeReplyWatch && CaptureReplyWatchMailAdmission(WellKnownFolder.Inbox) is { } admission &&
        admission.Source.AccountId == selectedReplyWatch!.Source.Claim.AccountId &&
        admission.Source.AccountIncarnationId == selectedReplyWatch.Source.Claim.AccountIncarnationId;

    private OriginalMailReminderAdmission? CaptureReplyWatchMailAdmission(WellKnownFolder kind)
    {
        var original = CaptureOriginalMailReminderAdmission();
        return original is not null && selectedFolder is { IsUnified: false } folder &&
            folder.Kind == kind && folder.AccountId == original.Source.AccountId &&
            original.Reader.Completion.Row?.Summary.FolderId == folder.Id &&
            original.Detail is { RawMimeStatus: MailReaderRawStatus.Complete, RawPointerWitness: not null }
            ? original : null;
    }

    // This thin product alias uses the existing full parent/marker/reservation
    // and original aggregate shutdown join, as Journal already does.
    private Task StartReplyWatchAction(Func<MailReplyWatchAction, Func<bool>, Task> core,
        OriginalMailReminderAdmission? source = null, WellKnownFolder? requiredFolder = null,
        ReplyWatchDeadlineDraft? submittedDeadlineDraft = null)
    {
        if (!CanUseReplyWatches) return Task.CompletedTask;
        var actor = statusPresentationActor; var route = selectedNavigationItem; var companion = selectedCompanionItem;
        var routeIntent = filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedNavigationItem];
        var companionIntent = filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedCompanionItem];
        var originalWatch = selectedReplyWatch; var selectionIntent = mailReplyWatchSelectionIntent;
        var originalPending = selectedPendingSentWatch; var pendingIntent = pendingSentSelectionIntent;
        var account = CaptureSelectedAccountFlight(); var accountIntent = selectedAccountSelectionIntentRevision;
        var folder = selectedFolder; var folderIntent = selectedFolderSelectionIntentRevision;
        var actionIntent = checked(++mailReplyWatchActionIntent);
        var action = new MailReplyWatchAction { SubmittedDeadlineDraft = submittedDeadlineDraft };
        if (submittedDeadlineDraft is not null) replyDeadlineSubmittedAction = action;
        bool Current() => !disposed && !Volatile.Read(ref startupShutdownRequested) &&
            statusPresentationActor is { IsCurrentActor: true } && ReferenceEquals(statusPresentationActor, actor) &&
            ReferenceEquals(currentReplyWatchAction, action) && actionIntent == mailReplyWatchActionIntent &&
            ReferenceEquals(selectedNavigationItem, route) && ReferenceEquals(selectedCompanionItem, companion) &&
            routeIntent == filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedNavigationItem] &&
            companionIntent == filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedCompanionItem] &&
            selectionIntent == mailReplyWatchSelectionIntent && ReferenceEquals(selectedReplyWatch, originalWatch) &&
            pendingIntent == pendingSentSelectionIntent && ReferenceEquals(selectedPendingSentWatch, originalPending) &&
            accountIntent == selectedAccountSelectionIntentRevision && OwnsSelectedAccountFlight(account) &&
            folderIntent == selectedFolderSelectionIntentRevision && ReferenceEquals(selectedFolder, folder) &&
            (source is null || OwnsOriginalMailReminderAdmission(source) &&
                (requiredFolder is null || folder?.Kind == requiredFolder));
        currentReplyWatchAction = action; // No notification before exact operands and full parent are retained.
        var physicalFull = StartCalendarEditMutationOwned(async () =>
        {
            await action.Start.Task;
            try
            {
                if (!Current()) return;
                try { NotifyMailReplyWatches(Current); }
                catch (Exception presentation) { action.PresentationFailure = presentation; throw; }
                if (!Current()) return;
                await core(action, Current);
            }
            catch (Exception error) when (submittedDeadlineDraft is not null &&
                IsExactPreMailDeadlinePresentationFailure(action, error))
            {
                // The original Save command still faults. Only the physically
                // retired pre-Mail checkpoint is settled at this Calendar boundary;
                // no Mail writer was entered and no generic action failure is forgiven.
                action.Failure = error;
                if (Current())
                {
                    mailReplyWatchStatusKey = "mail.awaiting.held";
                    NotifyMailReplyWatches(Current);
                }
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                action.Failure = error;
                if (Current())
                {
                    if (action.DeadlineObservation?.Attempts.Any(KnownAcceptedDeadlineNative) == true)
                        mailReplyWatchDeadlineStatusKey = "mail.awaiting.deadline-native-returned-held";
                    var removalReadback = action.HistoryRemovalRequested && action.Mutation.Publications.Any(publication =>
                        publication.Purpose == MailReplyWatchPublicationPurpose.ReplyWatches && publication.ReadbackReturned);
                    if (removalReadback && action.HistoryRemovalObserved is { } removed)
                    {
                        mailReplyWatches = mailReplyWatches.Where(row => row.Id != removed.Id).ToArray();
                        mailReplyWatchProgress = mailReplyWatchProgress.Where(row => row.WatchId != removed.Id).ToArray();
                        action.ClearSelectionAfterRemoval = true;
                    }
                    var historyFailure = action.HistoryRemovalInformed
                        ? action.RemovalReturned ? "mail.awaiting.dismiss-confirmed-refresh-held" :
                            removalReadback ? "mail.awaiting.dismiss-readback-held" :
                            action.HistoryRemovalKnownRefusal ? "mail.awaiting.dismiss-changed-refresh-held" :
                            "mail.awaiting.dismiss-uncertain"
                        : action.RemovalReturned ? "mail.awaiting.history-removed-refresh-held" :
                            removalReadback ? "mail.awaiting.history-removed-readback-held" :
                            "mail.awaiting.history-removal-uncertain";
                    if (action.HistoryRemovalRequested) SetReplyWatchHistoryOutcome(historyFailure);
                    if (action.AlertRecordReviewObserved is { } reviewed &&
                        selectedAlertRecordActionIntent != mailReplyWatchActionIntent)
                    {
                        selectedAlertRecordReview = new(reviewed, MailReplyWatchAlertRecordState.Held);
                        selectedAlertRecordSelectionIntent = mailReplyWatchSelectionIntent;
                        selectedAlertRecordActionIntent = mailReplyWatchActionIntent;
                    }
                    var pendingMutationReadback = (action.PendingStopRequested || action.PendingClearRequested) &&
                        action.Mutation.Publications.Any(publication =>
                        publication.Purpose == MailReplyWatchPublicationPurpose.PendingSentState && publication.ReadbackReturned);
                    if (pendingMutationReadback && action.PendingMutationObserved is { } changed)
                    {
                        // The new version was generated inside the retained document
                        // owner. Remove the obsolete projection rather than invent it.
                        pendingSentWatches = pendingSentWatches.Where(item =>
                            item.OperationId != changed.OperationId).ToArray();
                        action.ClearPendingSelectionAfterMutation = true;
                    }
                    mailReplyWatchStatusKey = action.PendingClearRequested ?
                        action.PendingMutationReturned ? "mail.awaiting.clear-confirmed-refresh-held" :
                        action.PendingClearKnownRefusal ? "mail.awaiting.clear-held-refresh-held" :
                        pendingMutationReadback ? "mail.awaiting.clear-readback-held" : "mail.awaiting.clear-uncertain" :
                        action.PendingStopRequested ?
                        action.PendingMutationReturned ? "mail.awaiting.stop-confirmed-refresh-held" :
                        action.PendingStopResult is MailReminderService.PendingSentStopResult.WatchAlreadyActive
                            ? "mail.awaiting.request-activated-refresh-held" :
                        action.PendingStopResult is MailReminderService.PendingSentStopResult.Changed or
                            MailReminderService.PendingSentStopResult.CapacityHeld
                            ? "mail.awaiting.request-changed-refresh-held" :
                        pendingMutationReadback ? "mail.awaiting.stop-readback-held" : "mail.awaiting.stop-uncertain" :
                        action.HistoryRemovalInformed ? historyFailure :
                        action.RemovalReturned ? "mail.awaiting.history-removed-refresh-held" :
                        removalReadback ? "mail.awaiting.history-removed-readback-held" :
                        action.Mutation.Publications.Any(publication => publication.Purpose == MailReplyWatchPublicationPurpose.ReplyWatches && publication.WriteReturned)
                            ? "mail.awaiting.returned-cleanup-held" : "mail.awaiting.held";
                    if (action.PendingClearRequested || action.PendingStopRequested)
                        SetPendingSentOutcome(mailReplyWatchStatusKey);
                    try { NotifyMailReplyWatches(Current); }
                    catch (Exception presentation) { action.PresentationFailure ??= presentation; }
                }
                throw; // Original full owner retains the failure and aggregate close debt.
            }
            finally
            {
                action.Running = false;
                try
                {
                    if (Current() && action.ClearSelectionAfterRemoval) SelectedReplyWatch = null;
                    if (Current() && action.ClearPendingSelectionAfterMutation) SelectedPendingSentWatch = null;
                    else if (Current()) NotifyMailReplyWatches(Current);
                    if (action.SubmittedDeadlineDraft is { } submitted)
                    {
                        // The offer can lose mutation authority while its original
                        // write/reconciliation settles. Publish only received facts
                        // for that exact retained editor, through the same actor port.
                        bool OwnsHistoricalEditor() => !disposed &&
                            !Volatile.Read(ref startupShutdownRequested) &&
                            !Volatile.Read(ref backgroundOwnedWorkClosed) &&
                            ReferenceEquals(statusPresentationActor, actor) && actor is { IsCurrentActor: true } &&
                            ReferenceEquals(replyDeadlineSubmittedAction, action) &&
                            ReferenceEquals(replyWatchDeadlineDraft, submitted) &&
                            submitted.EditIntent == replyWatchDeadlineEditIntent;
                        var publication = PublishMailContentRefreshProjectionAsync(() =>
                        {
                            if (!OwnsHistoricalEditor()) return false;
                            NotifyReplyDeadlineEditor(OwnsHistoricalEditor);
                            return OwnsHistoricalEditor();
                        }, CancellationToken.None);
                        action.DeadlineEditorPublication = publication;
                        await publication;
                    }
                }
                catch (Exception presentation)
                {
                    action.PresentationFailure ??= presentation;
                    if (action.Failure is null) throw;
                }
                finally
                {
                    if (action.Failure is not null || action.PresentationFailure is not null)
                    {
                        try { replyWatchDebt.Add(action); }
                        catch (Exception retention)
                        {
                            action.PresentationFailure ??= retention;
                            // The original background owner still roots Full;
                            // don't let bookkeeping replace its primary failure.
                            if (action.Failure is null) throw;
                        }
                    }
                }
            }
        });
        action.DeadlinePhysicalFull = submittedDeadlineDraft is null ? null : physicalFull;
        action.Full = submittedDeadlineDraft is null ? physicalFull :
            JoinReplyDeadlineSubmittedActionAsync(action, physicalFull);
        action.Start.TrySetResult();
        return action.Full;
    }

    private static bool IsExactPreMailDeadlinePresentationFailure(MailReplyWatchAction action,
        Exception error) => ReferenceEquals(action.DeadlinePreMailPresentationFailure, error) &&
        action.DeadlinePreMailCheckpointBoundAtFailure &&
        action.DeadlinePreMailKnownCheckpoint is { Record.State: VersionedDocumentState.Active } &&
        HasOriginalPreMailDeadlineSettlement(action);

    private static bool HasOriginalPreMailDeadlineSettlement(MailReplyWatchAction action) =>
        action.Mutation.FullTask is null && !action.Mutation.WriteEntered &&
        !action.Mutation.LeaseAcquisitionEntered && action.DeadlineReconciliation is null &&
        action.DeadlinePreMailProfileOwners.Count == 2 &&
        action.DeadlinePreMailProfileOwners.All(owner =>
            owner.Full is { IsCompletedSuccessfully: true } && owner.FirstFailure is null &&
            owner.ReportingFailure is null && owner.Settlement.ManagedWriterRetirementConfirmed);

    private static bool IsRetiredPreMailDeadlinePresentationFailure(MailReplyWatchAction action) =>
        action.Full is { IsFaulted: true } && action.DeadlinePhysicalFull is { IsCompletedSuccessfully: true } &&
        action.DeadlinePreMailPresentationFailure is { } error &&
        ReferenceEquals(action.Failure, error) &&
        ReferenceEquals(action.Full.Exception?.InnerException, error) &&
        action.PresentationFailure is null &&
        action.DeadlineEditorPublication is { IsCompletedSuccessfully: true } &&
        action.DeadlinePreMailCheckpointBoundAtFailure &&
        action.DeadlinePreMailKnownCheckpoint is { Record.State: VersionedDocumentState.Active } &&
        HasOriginalPreMailDeadlineSettlement(action);

    private static bool IsReviewedPreMailDeadlinePresentationFailure(MailReplyWatchAction action) =>
        action.DeadlinePreMailPresentationReviewed &&
        IsRetiredPreMailDeadlinePresentationFailure(action);

    private async Task JoinReplyDeadlineSubmittedActionAsync(MailReplyWatchAction action,
        Task physicalFull)
    {
        await physicalFull;
        if (action.DeadlinePreMailPresentationFailure is { } error &&
            action.DeadlinePreMailCheckpointBoundAtFailure &&
            HasOriginalPreMailDeadlineSettlement(action))
        {
            if (ActionCapabilityPreviewReady(action))
            {
                var actor = action.DeadlineRecoveryActor;
                bool Current() => !disposed && !replyDeadlineRecoveryClosed &&
                    ReferenceEquals(statusPresentationActor, actor) && actor is { IsCurrentActor: true } &&
                    ReferenceEquals(replyDeadlineSubmittedAction, action) &&
                    ReferenceEquals(replyDeadlineRecovery, action.DeadlineRecoverySession) &&
                    ReferenceEquals(replyWatchDeadlineDraft, action.SubmittedDeadlineDraft) &&
                    action.SubmittedDeadlineDraft?.EditIntent == replyWatchDeadlineEditIntent;
                try
                {
                    _ = await PublishMailContentRefreshProjectionAsync(() =>
                    {
                        if (!Current()) return false;
                        replyDeadlineActionCapabilityPreview = action;
                        try { return NotifyReplyDeadlineRecovery(Current,
                            notification => action.PresentationFailure ??= notification); }
                        finally { replyDeadlineActionCapabilityPreview = null; }
                    }, CancellationToken.None);
                }
                catch (Exception notification)
                {
                    throw new AggregateException(error, notification);
                }
            }
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
        }
    }

    [RelayCommand(CanExecute = nameof(CanUseReplyWatches), FlowExceptionsToTaskScheduler = true)]
    private Task OpenAwaitingReplies() => StartReplyWatchAction(async (action, current) =>
    {
        var read = mailReminderService.ReadReplyWatchOverviewAsync(CancellationToken.None); action.DocumentRead = read;
        var overview = await read;
        if (!current()) return;
        var previousOutcome = mailReplyWatchHistoryOutcomeKey;
        var previousPendingOutcome = pendingSentOutcomeKey;
        SetReplyWatchHistoryOutcome(null); // Tentative until the full view notification returns.
        SetPendingSentOutcome(null);
        var tentativeRevision = mailReplyWatchHistoryOutcomeRevision;
        var pendingTentativeRevision = pendingSentOutcomeRevision;
        try
        {
            ApplyReplyWatchOverview(overview, "mail.awaiting.on-demand");
            NotifyMailReplyWatches(current);
            if (!current() && tentativeRevision == mailReplyWatchHistoryOutcomeRevision)
                SetReplyWatchHistoryOutcome(previousOutcome);
            if (!current() && pendingTentativeRevision == pendingSentOutcomeRevision)
                SetPendingSentOutcome(previousPendingOutcome);
        }
        catch
        {
            if (tentativeRevision == mailReplyWatchHistoryOutcomeRevision)
                SetReplyWatchHistoryOutcome(previousOutcome);
            if (pendingTentativeRevision == pendingSentOutcomeRevision)
                SetPendingSentOutcome(previousPendingOutcome);
            throw;
        }
    });
    private void ApplyReplyWatchOverview(MailReplyWatchOverview overview, string fallbackStatus)
    {
        mailReplyWatches = overview.Watches; mailReplyWatchProgress = overview.Progress;
        pendingSentWatches = overview.PendingSentWatches;
        pendingSentAdmissionHeld = overview.PendingSentAdmissionHeld ||
            overview.Watches.Count >= MailReplyWatchInput.MaximumWatches &&
            overview.PendingSentWatches.Any(item => item.State == MailReplyWatchPendingSentState.ResponseObserved);
        mailReplyWatchAutomationHeld = overview.AutomationHeld;
        awaitingRepliesOpen = true; // Commit all retained projection fields before callbacks.
        mailReplyWatchStatusKey = overview.AutomationHeld ? "mail.awaiting.capacity-held" :
            overview.Progress.Any(item => item.PendingReply is { Applied: false }) ? "mail.awaiting.progress-held" : overview.Progress.Any(item => item.OrderUnavailable)
                ? "mail.awaiting.order-unavailable" : overview.Progress.Any(item => item.HasHistoricalGap || item.FirstUnknownCommitOrder is not null)
                    ? "mail.awaiting.progress-gap" : fallbackStatus;
    }
    [RelayCommand(CanExecute = nameof(CanUseReplyWatches), FlowExceptionsToTaskScheduler = true)]
    private Task RefreshAwaitingReplies() => OpenAwaitingReplies();
    [RelayCommand(CanExecute = nameof(CanReviewSelectedAlertRecord), FlowExceptionsToTaskScheduler = true)]
    private Task ReviewSelectedAlertRecord()
    {
        if (!CanReviewSelectedAlertRecord || selectedReplyWatch is not { } observed)
            return Task.CompletedTask;
        var selectionIntent = mailReplyWatchSelectionIntent;
        return StartReplyWatchAction(async (action, current) =>
        {
            action.AlertRecordReviewObserved = observed;
            var read = mailReminderService.ReviewReplyWatchAlertRecordAsync(observed, CancellationToken.None);
            action.DocumentRead = read;
            var result = await read;
            if (!current() || selectionIntent != mailReplyWatchSelectionIntent ||
                !ReferenceEquals(selectedReplyWatch, observed)) return;
            // Store the complete result before notifying; a callback cannot
            // redirect this result to a later selection or action revision.
            selectedAlertRecordReview = result;
            selectedAlertRecordSelectionIntent = selectionIntent;
            selectedAlertRecordActionIntent = mailReplyWatchActionIntent;
            NotifyMailReplyWatches(current);
        });
    }
    [RelayCommand(CanExecute = nameof(CanReviewPendingSent), FlowExceptionsToTaskScheduler = true)]
    private Task ReviewPendingSent()
    {
        if (!CanReviewPendingSent || selectedPendingSentWatch is not { } observed) return Task.CompletedTask;
        return StartReplyWatchAction(async (action, current) =>
        {
            var read = mailReminderService.ReadReplyWatchOverviewAsync(CancellationToken.None);
            action.DocumentRead = read;
            var overview = await read;
            if (!current()) return;
            var previousOutcome = pendingSentOutcomeKey;
            SetPendingSentOutcome(null);
            var tentativeRevision = pendingSentOutcomeRevision;
            try
            {
                ApplyReplyWatchOverview(overview, "mail.awaiting.request-reviewed");
                // A stale selected object is display-only. Mutations need a fresh
                // explicit selection of this authenticated version.
                if (!pendingSentWatches.Any(item => item.OperationId == observed.OperationId &&
                    item.Version == observed.Version && item == observed))
                    action.ClearPendingSelectionAfterMutation = true;
                NotifyMailReplyWatches(current);
                if (!current() && tentativeRevision == pendingSentOutcomeRevision)
                    SetPendingSentOutcome(previousOutcome);
            }
            catch
            {
                if (tentativeRevision == pendingSentOutcomeRevision)
                    SetPendingSentOutcome(previousOutcome);
                throw;
            }
        });
    }
    [RelayCommand(CanExecute = nameof(CanStopPendingSent), FlowExceptionsToTaskScheduler = true)]
    private Task StopPendingSent() => ChangeSelectedPendingSent(clearTerminalHistory: false);
    [RelayCommand(CanExecute = nameof(CanClearTerminalPendingSent), FlowExceptionsToTaskScheduler = true)]
    private Task ClearTerminalPendingSent() => ChangeSelectedPendingSent(clearTerminalHistory: true);

    private Task ChangeSelectedPendingSent(bool clearTerminalHistory)
    {
        if (!(clearTerminalHistory ? CanClearTerminalPendingSent : CanStopPendingSent) ||
            selectedPendingSentWatch is not { } observed) return Task.CompletedTask;
        var selectedIntent = pendingSentSelectionIntent;
        return StartReplyWatchAction(async (action, current) =>
        {
            bool OwnsRequest() => current() && selectedIntent == pendingSentSelectionIntent &&
                ReferenceEquals(selectedPendingSentWatch, observed) && pendingSentWatches.Any(item =>
                    item.OperationId == observed.OperationId && item.Version == observed.Version && item == observed);
            action.PendingStopRequested = !clearTerminalHistory;
            action.PendingClearRequested = clearTerminalHistory;
            action.PendingMutationObserved = observed;
            bool changed;
            string refusedStatus;
            if (clearTerminalHistory)
            {
                if (observed.Tracked is { CreationIdentity.ProviderKind: MailProviderKind.MicrosoftGraph } tracked)
                {
                    if (localStore is not ITrackedSendHistoryRemovalStore removalStore)
                        changed=false;
                    else
                    {
                        // Reserve before composer/Doc11. No existing replay is
                        // awaited under a document gate.
                        var removal=removalStore.TryStartTrackedSendHistoryRemoval(tracked,
                            async (context,token)=>
                            {
                                if (!await PublishMailContentRefreshProjectionAsync(OwnsRequest,token)) return false;
                                await composerRecoveryGate.WaitAsync(token);
                                try
                                {
                                    if (!await PublishMailContentRefreshProjectionAsync(OwnsRequest,token)) return false;
                                    var clear=composerRecoveryService.WithInactiveReplyTrackingOriginAsync(
                                        observed.OperationId,()=>context.RemoveHistoryAsync(action.Mutation,
                                            ()=>PublishMailContentRefreshProjectionAsync(OwnsRequest,token),token),token);
                                    action.Mutation.FullTask=clear;
                                    return await clear;
                                }
                                finally { composerRecoveryGate.Release(); }
                            },CancellationToken.None);
                        action.HistoryDataOperation=removal;
                        if (removal is null) changed=false;
                        else
                        {
                            TrackedSendHistoryRemovalResult? result=null; Exception? first=null;
                            try { result=await removal.TakeResultAsync(); action.HistoryDataResult=result; }
                            catch (Exception error) { first=error; }
                            try { await removal.CloseAsync(); }
                            catch (Exception error) { first ??= result?.FirstFailure ?? error; }
                            first ??= result?.FirstFailure;
                            if (first is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
                            if (result is null || result.RetirementFailure is not null)
                                throw new InvalidOperationException("Sending history cleanup remains held.");
                            changed=result.Outcome==TrackedSendHistoryRemovalOutcome.Removed;
                        }
                    }
                }
                else
                {
                    await composerRecoveryGate.WaitAsync(CancellationToken.None);
                    try
                    {
                        if (!OwnsRequest()) return;
                        var clear=composerRecoveryService.WithInactiveReplyTrackingOriginAsync(
                            observed.OperationId,()=>mailReminderService.RemoveTerminalPendingSentWatchAsync(
                                observed,()=>PublishMailContentRefreshProjectionAsync(OwnsRequest,CancellationToken.None),
                                action.Mutation,CancellationToken.None),CancellationToken.None);
                        action.Mutation.FullTask=clear;
                        changed=await clear;
                    }
                    finally { composerRecoveryGate.Release(); }
                }
                action.PendingClearKnownRefusal = !changed;
                refusedStatus = "mail.awaiting.clear-held";
            }
            else
            {
                var stop = mailReminderService.StopPendingSentWatchAsync(observed, OwnsRequest,
                    action.Mutation, CancellationToken.None);
                action.Mutation.FullTask = stop;
                var result = await stop;
                action.PendingStopResult = result;
                changed = result == MailReminderService.PendingSentStopResult.Stopped;
                refusedStatus = result == MailReminderService.PendingSentStopResult.CapacityHeld
                    ? "mail.awaiting.request-capacity-held" : result == MailReminderService.PendingSentStopResult.WatchAlreadyActive
                        ? "mail.awaiting.request-activated" : "mail.awaiting.changed-or-limit";
            }
            if (!current()) return;
            if (!changed)
            {
                var readChanged = mailReminderService.ReadReplyWatchOverviewAsync(CancellationToken.None);
                action.DocumentRead = readChanged;
                var changedOverview = await readChanged;
                if (!current()) return;
                ApplyReplyWatchOverview(changedOverview, refusedStatus);
                mailReplyWatchStatusKey = refusedStatus;
                SetPendingSentOutcome(refusedStatus);
                if (!pendingSentWatches.Any(item => item.OperationId == observed.OperationId &&
                    item.Version == observed.Version && item == observed))
                    action.ClearPendingSelectionAfterMutation = true;
                NotifyMailReplyWatches(current);
                return;
            }
            action.PendingMutationReturned = true;
            pendingSentWatches = pendingSentWatches.Where(item =>
                item.OperationId != observed.OperationId).ToArray();
            action.ClearPendingSelectionAfterMutation = true;
            var successStatus = clearTerminalHistory ? "mail.awaiting.request-removed" :
                "mail.awaiting.request-stopped";
            mailReplyWatchStatusKey = successStatus;
            SetPendingSentOutcome(successStatus);
            var read = mailReminderService.ReadReplyWatchOverviewAsync(CancellationToken.None);
            action.DocumentRead = read;
            var overview = await read;
            if (!current()) return;
            ApplyReplyWatchOverview(overview, successStatus);
            NotifyMailReplyWatches(current);
        });
    }
    [RelayCommand]
    private void CloseAwaitingReplies()
    {
        if (statusPresentationActor is not { IsCurrentActor: true }) return;
        checked { ++mailReplyWatchActionIntent; }
        awaitingRepliesOpen = false;
        NotifyMailReplyWatches();
    }
    [RelayCommand(CanExecute = nameof(CanWatchSelectedSent), FlowExceptionsToTaskScheduler = true)]
    private Task WatchSelectedSent()
    {
        if (!CanWatchSelectedSent || CaptureReplyWatchMailAdmission(WellKnownFolder.Sent) is not { } source ||
            localStore is not IMailSourceLifetimeVerificationService verifier) return Task.CompletedTask;
        var pointer = source.Detail!.RawPointerWitness!;
        return StartReplyWatchAction(async (action, current) =>
        {
            var read = ReadReplyWatchOriginalAsync(source.Source, pointer); action.SourceRead = read;
            var observed = await read;
            if (!current() || observed is null) { if (current()) SetReplyWatchStatus("mail.awaiting.source-held", current); return; }
            MailReplyWatchSource submitted;
            try { submitted = MailReplyWatchInput.Capture(source.Source, observed, DateTimeOffset.UtcNow); }
            catch (ArgumentException) { SetReplyWatchStatus("mail.awaiting.source-held", current); return; }
            var write = mailReminderService.AddReplyWatchAsync(submitted, source.AccountName, source.Subject,
                MailReplyWatchMode.ReplyArrival, null, verifier, () => PublishMailContentRefreshProjectionAsync(current, CancellationToken.None), action.Mutation, CancellationToken.None);
            action.Mutation.FullTask = write;
            var result = await write;
            if (!current()) return;
            if (!result.Written) { SetReplyWatchStatus(result.CapacityHeld ? "mail.awaiting.capacity-held" : "mail.awaiting.changed-or-limit", current); return; }
            var list = mailReminderService.ListReplyWatchesAsync(CancellationToken.None); action.DocumentRead = list;
            var rows = await list;
            if (!current()) return;
            mailReplyWatches = rows; awaitingRepliesOpen = true;
            mailReplyWatchStatusKey = "mail.awaiting.saved";
            // Use the existing Back-to-list setter without retiring the verified
            // selected reader. Its owned callback tail preserves a newer choice.
            if (IsCompactMailboxLayout && !TrySetIsCompactMailboxReaderOpenOwned(false, current)) return;
            if (!current()) return;
            NotifyMailReplyWatches(current);
        }, source, WellKnownFolder.Sent);
    }
    private async Task<SelectedMessageMimeSecurityReceipt?> ReadReplyWatchOriginalAsync(MailSourceLifetimeClaim source, string pointer)
    {
        if (Interlocked.CompareExchange(ref selectedMimeSecurityObservationActive, 1, 0) != 0) return null;
        try { return await SelectedMessageMimeSecurityReader.ObserveReplyHeadersAsync(queryService,
            source.AccountId, source.MessageId, source.MessageLocalIncarnationToken, pointer, CancellationToken.None); }
        finally { Volatile.Write(ref selectedMimeSecurityObservationActive, 0); }
    }

    [RelayCommand(CanExecute = nameof(CanChangeReplyWatch), FlowExceptionsToTaskScheduler = true)]
    private Task CompleteReplyWatch() => ChangeSelectedReplyWatch(MailReplyWatchState.Completed, null);
    [RelayCommand(CanExecute = nameof(CanChangeReplyWatch), FlowExceptionsToTaskScheduler = true)]
    private Task CancelReplyWatch() => ChangeSelectedReplyWatch(MailReplyWatchState.Cancelled, null);
    [RelayCommand(CanExecute = nameof(CanRemoveReplyWatchHistory), FlowExceptionsToTaskScheduler = true)]
    private Task RemoveReplyWatchHistory() => RemoveSelectedReplyWatchHistory(informedUnresolved: false);
    [RelayCommand(CanExecute = nameof(CanDismissUnresolvedReplyHistory), FlowExceptionsToTaskScheduler = true)]
    private Task DismissUnresolvedReplyHistory() => RemoveSelectedReplyWatchHistory(informedUnresolved: true);

    private Task RemoveSelectedReplyWatchHistory(bool informedUnresolved)
    {
        if (!(informedUnresolved ? CanDismissUnresolvedReplyHistory : CanRemoveReplyWatchHistory) ||
            selectedReplyWatch is not { } observed) return Task.CompletedTask;
        // The informed action carries the original full unresolved record, not
        // a progress row recaptured after a view or document callback.
        var observedProgress = informedUnresolved ? SelectedUnresolvedReplyProgress : null;
        if (informedUnresolved && observedProgress is null) return Task.CompletedTask;
        return StartReplyWatchAction(async (action, current) =>
        {
            bool OwnsObservedProgress() => current() && (!informedUnresolved ||
                mailReplyWatchProgress.Any(row => row.WatchId == observedProgress!.WatchId &&
                    row.Revision == observedProgress.Revision && row == observedProgress));
            if (!OwnsObservedProgress()) return;
            action.HistoryRemovalRequested = true;
            action.HistoryRemovalInformed = informedUnresolved;
            action.HistoryRemovalObserved = observed;
            SetReplyWatchHistoryOutcome(null);
            var write = informedUnresolved
                ? mailReminderService.RemoveTerminalReplyWatchWithUnresolvedReplyAsync(
                    observed, observedProgress!, OwnsObservedProgress, action.Mutation, CancellationToken.None)
                : mailReminderService.RemoveTerminalReplyWatchAsync(observed, current,
                    action.Mutation, CancellationToken.None);
            action.Mutation.FullTask = write;
            var removal = await write;
            if (removal != MailReplyWatchHistoryRemovalResult.Removed)
            {
                action.HistoryRemovalKnownRefusal = true;
                if (current())
                {
                    var key = removal == MailReplyWatchHistoryRemovalResult.RouteUnavailable
                        ? "mail.awaiting.history-route-held" : informedUnresolved ? "mail.awaiting.dismiss-changed" :
                        removal == MailReplyWatchHistoryRemovalResult.UnresolvedReplyCheck
                            ? "mail.awaiting.history-unresolved-reply" : "mail.awaiting.history-changed";
                    SetReplyWatchHistoryOutcome(key);
                    SetReplyWatchStatus(key, current);
                }
                return;
            }
            // The returned service task includes the whole-document readback and
            // profile settlement. Retain this known result if a later view refresh fails.
            action.RemovalReturned = true;
            await ReconcileReplyWatchDeadlineActionAsync(action, current);
            if (!current()) return;
            mailReplyWatches = mailReplyWatches.Where(row => row.Id != observed.Id).ToArray();
            mailReplyWatchProgress = mailReplyWatchProgress.Where(row => row.WatchId != observed.Id).ToArray();
            var success = informedUnresolved ? "mail.awaiting.dismiss-confirmed" : "mail.awaiting.history-removed";
            mailReplyWatchStatusKey = success;
            SetReplyWatchHistoryOutcome(success);
            action.ClearSelectionAfterRemoval = true;
            var read = mailReminderService.ReadReplyWatchOverviewAsync(CancellationToken.None);
            action.DocumentRead = read;
            var overview = await read;
            if (!current()) return;
            ApplyReplyWatchOverview(overview, success);
            NotifyMailReplyWatches(current);
        });
    }
    public bool IsReplyDeadlineEditorOpen => replyWatchDeadlineDraft is not null;
    public bool CanEditReplyDeadline => replyWatchDeadlineDraft is { } draft && OwnsReplyDeadlineDraft(draft);
    public bool CanChooseReplyDeadlineTime => CanEditReplyDeadline &&
        replyWatchDeadlineDraft is { } draft && TryReadReplyDeadlineDay(draft, out _);
    public string ReplyDeadlineDateFormat => replyWatchDeadlineDraft is { } draft
        ? ShellLocalization.Format("mail.awaiting.custom-date-format",
            [draft.Culture.DateTimeFormat.ShortDatePattern]).Text : string.Empty;
    public string ReplyDeadlineDateText
    {
        get => replyWatchDeadlineDraft?.DateText ?? string.Empty;
        set => ChangeReplyDeadlineInput(draft => draft with
        {
            DateText = value ?? string.Empty,
            OriginalLocalDay = string.Equals(draft.DateText, value ?? string.Empty, StringComparison.Ordinal)
                ? draft.OriginalLocalDay : null
        });
    }
    public TimeSpan? ReplyDeadlineTime
    {
        get => replyWatchDeadlineDraft?.Time;
        set => ChangeReplyDeadlineInput(draft => draft with { Time = value });
    }
    private MailReplyWatchAction? SubmissionForReplyDeadline(ReplyWatchDeadlineDraft draft) =>
        replyDeadlineSubmittedAction is { } action && ReferenceEquals(action.SubmittedDeadlineDraft, draft)
            ? action : null;
    private static bool ReplyDeadlineReadbackConfirmed(MailReplyWatchAction action) =>
        action.DeadlineWriteResult is { Written: true } || action.Mutation.Publications.Any(publication =>
            publication.Purpose == MailReplyWatchPublicationPurpose.ReplyWatches && publication.ReadbackReturned);
    public string ReplyDeadlineEditingWatch => replyWatchDeadlineDraft is { } draft
        ? ShellLocalization.Format(SubmissionForReplyDeadline(draft) is null
            ? "mail.awaiting.custom-editing" : "mail.awaiting.custom-submitted", [draft.Watch.Subject]).Text
        : string.Empty;
    public string ReplyDeadlineZone => replyWatchDeadlineDraft is { } draft
        ? ShellLocalization.Format("mail.awaiting.custom-zone", [draft.Zone.DisplayName]).Text : string.Empty;
    public string ReplyDeadlineInputStatus
    {
        get
        {
            if (replyWatchDeadlineDraft is not { } draft) return string.Empty;
            if (SubmissionForReplyDeadline(draft) is { } action)
            {
                // The document owner may still append publication observations.
                // Until it settles, read only the returned immutable result.
                if (action.Running)
                    return ShellLocalization[action.DeadlineWriteResult is { Written: true }
                        ? "mail.awaiting.custom-confirmed-running" : "mail.awaiting.custom-saving"].Text;
                if (ReplyDeadlineReadbackConfirmed(action))
                    return ShellLocalization["mail.awaiting.custom-confirmed-review"].Text;
                if (action.Mutation.Publications.Any(publication =>
                    publication.Purpose == MailReplyWatchPublicationPurpose.ReplyWatches && publication.WriteReturned))
                    return ShellLocalization["mail.awaiting.custom-returned-review"].Text;
                if (action.Mutation.WriteEntered || action.Failure is not null)
                    return ShellLocalization["mail.awaiting.custom-outcome-review"].Text;
            }
            if (!OwnsReplyDeadlineDraft(draft))
                return ShellLocalization["mail.awaiting.custom-changed"].Text;
            if (!TryResolveReplyDeadline(draft, out var instant, out var status))
                return status == "mail.awaiting.custom-invalid-date"
                    ? ShellLocalization.Format(status, [draft.Culture.DateTimeFormat.ShortDatePattern]).Text
                    : ShellLocalization[status].Text;
            // The precise offset spelling discloses retained seconds/fractions;
            // opening or cancelling never rounds an existing saved instant.
            var local = TimeZoneInfo.ConvertTime(instant, draft.Zone);
            return ShellLocalization.Format("mail.awaiting.custom-preview",
                [local.ToString("O", CultureInfo.InvariantCulture)]).Text;
        }
    }
    private bool CanChooseReplyWatchDeadline => CanChangeReplyWatch && replyWatchDeadlineDraft is null &&
        selectedReplyWatch is { } watch && MatchesReplyDeadlineWatch(watch);
    private bool CanSaveReplyWatchDeadlineCore(bool presentationPreview) =>
        replyWatchDeadlineDraft is { } draft &&
        replyDeadlineUnfinishedWorkService?.IsConfiguredForCurrentProfile == true &&
        !replyDeadlineRecoveryBusy && (ReplyDeadlineRecoveryTasksRetired() ||
            presentationPreview && ReplyDeadlineCapabilityPreviewReady()) &&
        !HasUnretiredReplyDeadlineAction() && OwnsReplyDeadlineDraft(draft) &&
        MatchesCurrentReplyDeadlineInput(draft) &&
        TryResolveReplyDeadline(draft, out _, out _);
    private bool CanSaveReplyWatchDeadline => CanSaveReplyWatchDeadlineCore(presentationPreview: true);
    private bool CanCancelReplyWatchDeadlineEdit => !disposed &&
        !Volatile.Read(ref startupShutdownRequested) && !Volatile.Read(ref backgroundOwnedWorkClosed) &&
        statusPresentationActor is { IsCurrentActor: true } &&
        currentReplyWatchAction?.Running != true && replyWatchDeadlineDraft is not null;

    private bool MatchesReplyDeadlineWatch(MailReplyWatch watch) =>
        ReferenceEquals(selectedReplyWatch, watch) &&
        mailReplyWatches.Where(row => row.Id == watch.Id).Take(2).ToArray() is [var actual] &&
        actual.State == MailReplyWatchState.Waiting &&
        MailReplyWatchInput.SequenceMatches([actual], [watch]);
    private static bool ReplyDeadlineContextMatches(ReplyWatchDeadlineDraft draft)
    {
        var culture = CultureInfo.CurrentCulture;
        return ReferenceEquals(draft.Zone, TimeZoneInfo.Local) &&
            draft.Culture.Name == culture.Name &&
            draft.Culture.DateTimeFormat.ShortDatePattern == culture.DateTimeFormat.ShortDatePattern &&
            draft.Culture.DateTimeFormat.DateSeparator == culture.DateTimeFormat.DateSeparator &&
            draft.Culture.DateTimeFormat.Calendar.GetType() == culture.DateTimeFormat.Calendar.GetType() &&
            draft.Culture.DateTimeFormat.Calendar.TwoDigitYearMax == culture.DateTimeFormat.Calendar.TwoDigitYearMax;
    }
    private bool OwnsReplyDeadlineDraft(ReplyWatchDeadlineDraft draft) =>
        ReferenceEquals(replyWatchDeadlineDraft, draft) &&
        draft.EditIntent == replyWatchDeadlineEditIntent && CanChangeReplyWatch &&
        draft.OriginalCurrent() && MatchesReplyDeadlineWatch(draft.Watch) && ReplyDeadlineContextMatches(draft);

    private static bool TryReadReplyDeadlineDay(ReplyWatchDeadlineDraft draft, out DateOnly day)
    {
        day = default;
        if (draft.DateText.Length is 0 or > 256) return false;
        // Only untouched source spelling retains its original full year/era.
        // A genuine DateText change revokes that receipt permanently, even if
        // the user later types the same short spelling. No missing parts are inferred.
        if (draft.OriginalLocalDay is { } original && draft.DateText == draft.OriginalDateText)
        { day = original; return true; }
        var formats = draft.Culture.DateTimeFormat.GetAllDateTimePatterns('d')
            .Append("yyyy-MM-dd").Distinct(StringComparer.Ordinal);
        DateOnly? accepted = null;
        foreach (var format in formats)
        {
            if (!IsCompleteReplyDeadlineDateFormat(format)) continue;
            DateOnly candidate;
            try
            {
                if (!DateOnly.TryParseExact(draft.DateText, format, draft.Culture, DateTimeStyles.None,
                    out candidate)) continue;
            }
            catch (FormatException) { continue; }
            catch (ArgumentException) { continue; }
            if (accepted is { } previous && previous != candidate) return false;
            accepted = candidate;
        }
        if (accepted is not { } parsed) return false;
        day = parsed;
        return true;
    }
    private static bool IsCompleteReplyDeadlineDateFormat(string format)
    {
        // Only inspect format metadata for complete fields. BCL owns all date
        // parsing; custom partial patterns must not supply inferred components.
        bool year = false, month = false, day = false;
        for (var i = 0; i < format.Length;)
        {
            var token = format[i++];
            if (token == '\\') { if (i == format.Length) return false; ++i; continue; }
            if (token is '\'' or '"')
            {
                var closed = false;
                while (i < format.Length)
                {
                    var literal = format[i++];
                    if (literal == '\\') { if (i == format.Length) return false; ++i; }
                    else if (literal == token) { closed = true; break; }
                }
                if (!closed) return false;
                continue;
            }
            var count = 1;
            while (i < format.Length && format[i] == token) { ++i; ++count; }
            if (token == 'y') year = true;
            else if (token == 'M') month = true;
            else if (token == 'd' && count <= 2) day = true;
        }
        return year && month && day;
    }
    private static bool TryResolveReplyDeadline(ReplyWatchDeadlineDraft draft,
        out DateTimeOffset instant, out string status)
    {
        instant = default;
        status = "mail.awaiting.custom-required";
        if (string.IsNullOrWhiteSpace(draft.DateText) || draft.Time is not { } time) return false;
        status = "mail.awaiting.custom-invalid-date";
        if (!TryReadReplyDeadlineDay(draft, out var day)) return false;
        status = "mail.awaiting.custom-invalid-time";
        if (time < TimeSpan.Zero || time >= TimeSpan.FromDays(1)) return false;
        try
        {
            var clock = DateTime.SpecifyKind(day.ToDateTime(TimeOnly.MinValue).Add(time), DateTimeKind.Unspecified);
            status = "mail.awaiting.custom-gap";
            if (draft.Zone.IsInvalidTime(clock)) return false;
            status = "mail.awaiting.custom-fold";
            if (draft.Zone.IsAmbiguousTime(clock)) return false;
            status = "mail.awaiting.custom-range";
            instant = new DateTimeOffset(clock, draft.Zone.GetUtcOffset(clock)).ToUniversalTime();
            if (TimeZoneInfo.ConvertTime(instant, draft.Zone).DateTime != clock) return false;
            status = "mail.awaiting.custom-past";
            return instant > DateTimeOffset.UtcNow;
        }
        catch (ArgumentException) { status = "mail.awaiting.custom-range"; return false; }
    }

    [RelayCommand(CanExecute = nameof(CanChooseReplyWatchDeadline), FlowExceptionsToTaskScheduler = true)]
    private Task ChooseReplyWatchDeadline()
    {
        if (!CanChooseReplyWatchDeadline || selectedReplyWatch is not { } observed) return Task.CompletedTask;
        var zone = TimeZoneInfo.Local;
        var culture = CultureInfo.ReadOnly((CultureInfo)CultureInfo.CurrentCulture.Clone());
        DateTime? date = null;
        TimeSpan? time = null;
        if (observed.DeadlineAtUtc is { } saved)
        {
            var local = TimeZoneInfo.ConvertTime(saved, zone);
            if (local.ToUniversalTime() == saved) // A clamped conversion cannot supply an editable clock.
            {
                date = local.Date;
                time = local.TimeOfDay;
            }
        }
        return StartReplyWatchAction((_, current) =>
        {
            if (!current() || replyWatchDeadlineDraft is not null ||
                !MatchesReplyDeadlineWatch(observed) || !ReferenceEquals(zone, TimeZoneInfo.Local))
                return Task.CompletedTask;
            var text = date?.ToString("d", culture) ?? string.Empty;
            var draft = new ReplyWatchDeadlineDraft(observed, current, zone, culture,
                date is { } savedDay ? DateOnly.FromDateTime(savedDay) : null, text, time, text,
                checked(++replyWatchDeadlineEditIntent));
            if (TryReadRecoveredReplyDeadlineDraft(observed, zone, culture, out var recovered))
                draft = draft with
                {
                    // Historical text cannot revive the untouched-source date
                    // receipt after an edit/restart (including A -> B -> A).
                    OriginalLocalDay = null,
                    DateText = recovered.DateText,
                    Time = recovered.TimeTicks is { } ticks ? TimeSpan.FromTicks(ticks) : null
                };
            if (!TryRetainDisplacedReplyDeadlineSubmission())
            { ReportReplyDeadlineOrdinaryCloseHeld("mail.awaiting.custom-close-settlement"); return Task.CompletedTask; }
            replyDeadlineSubmittedAction = null;
            replyDeadlineCloseStatusKey = null;
            replyWatchDeadlineDraft = draft; // Commit before any picker/binding callback.
            AcceptReplyDeadlineRecoveryInput(draft);
            NotifyReplyDeadlineEditor(() => current() && ReferenceEquals(replyWatchDeadlineDraft, draft) &&
                draft.EditIntent == replyWatchDeadlineEditIntent);
            return Task.CompletedTask;
        });
    }
    private void ChangeReplyDeadlineInput(Func<ReplyWatchDeadlineDraft, ReplyWatchDeadlineDraft> change)
    {
        if (replyWatchDeadlineDraft is not { } original || !OwnsReplyDeadlineDraft(original)) return;
        var changed = change(original);
        if (changed == original) return; // Initial/equal native binding callbacks are not edits.
        var next = changed with { EditIntent = checked(++replyWatchDeadlineEditIntent) };
        replyWatchDeadlineDraft = next;
        AcceptReplyDeadlineRecoveryInput(next);
        NotifyReplyDeadlineEditor(() => OwnsReplyDeadlineDraft(next));
    }
    [RelayCommand(CanExecute = nameof(CanCancelReplyWatchDeadlineEdit))]
    private void CancelReplyWatchDeadlineEdit()
    {
        if (!CanCancelReplyWatchDeadlineEdit || replyWatchDeadlineDraft is not { } original) return;
        var actor = statusPresentationActor;
        if (!TryRetainDisplacedReplyDeadlineSubmission())
        { ReportReplyDeadlineOrdinaryCloseHeld("mail.awaiting.custom-close-settlement"); return; }
        var intent = checked(++replyWatchDeadlineEditIntent);
        if (!ReferenceEquals(replyWatchDeadlineDraft, original)) return;
        replyWatchDeadlineDraft = null; // Local edit only; no document/native cancellation.
        replyDeadlineSubmittedAction = null;
        replyDeadlineCloseStatusKey = HasUnretiredReplyDeadlineAction()
            ? "mail.awaiting.custom-close-settlement" : null;
        NotifyReplyDeadlineEditor(() => !disposed && ReferenceEquals(statusPresentationActor, actor) &&
            !Volatile.Read(ref startupShutdownRequested) && !Volatile.Read(ref backgroundOwnedWorkClosed) &&
            actor is { IsCurrentActor: true } && replyWatchDeadlineDraft is null && intent == replyWatchDeadlineEditIntent);
    }
    [RelayCommand(CanExecute = nameof(CanSaveReplyWatchDeadline), FlowExceptionsToTaskScheduler = true)]
    private Task SaveReplyWatchDeadline()
    {
        if (!CanSaveReplyWatchDeadlineCore(presentationPreview: false) || replyWatchDeadlineDraft is not { } draft ||
            !OwnsReplyDeadlineDraft(draft) ||
            !TryResolveReplyDeadline(draft, out var instant, out _)) return Task.CompletedTask;
        return ChangeSelectedReplyWatch(MailReplyWatchState.Waiting, instant, draft);
    }

    [RelayCommand(CanExecute = nameof(CanChangeReplyWatch), FlowExceptionsToTaskScheduler = true)]
    private Task SetReplyWatchDeadline(string? days)
    {
        if (days is not ("1" or "3" or "7" or "none")) return Task.CompletedTask;
        return ChangeSelectedReplyWatch(MailReplyWatchState.Waiting,
            days == "none" ? null : DateTimeOffset.UtcNow.AddDays(int.Parse(days, System.Globalization.CultureInfo.InvariantCulture)));
    }
    private Task ChangeSelectedReplyWatch(MailReplyWatchState state, DateTimeOffset? deadline,
        ReplyWatchDeadlineDraft? deadlineDraft = null)
    {
        if (!CanChangeReplyWatch || selectedReplyWatch is not { } observed) return Task.CompletedTask;
        if (deadlineDraft is not null && (!OwnsReplyDeadlineDraft(deadlineDraft) ||
            !ReferenceEquals(observed, deadlineDraft.Watch) ||
            !TryResolveReplyDeadline(deadlineDraft, out var chosen, out _) || chosen != deadline))
            return Task.CompletedTask;
        var submittedDeadline = state is MailReplyWatchState.Completed or MailReplyWatchState.Cancelled
            ? observed.DeadlineAtUtc : deadline;
        return StartReplyWatchAction(async (action, current) =>
        {
            bool OwnsOffer() => current() && (deadlineDraft is null ||
                ReferenceEquals(replyWatchDeadlineDraft, deadlineDraft) &&
                deadlineDraft.EditIntent == replyWatchDeadlineEditIntent &&
                MatchesReplyDeadlineWatch(deadlineDraft.Watch) && ReplyDeadlineContextMatches(deadlineDraft) &&
                submittedDeadline > DateTimeOffset.UtcNow);
            // The document calls this from its actual async owner. Every
            // actor-dependent probe therefore runs inside the original joined
            // publication turn, never on its off-actor settlement continuation.
            Task<bool> AdmitOfferAsync() => PublishMailContentRefreshProjectionAsync(() =>
                OwnsOffer() && deadlineDraft is { } offer && ReferenceEquals(replyWatchDeadlineDraft, offer) &&
                offer.EditIntent == replyWatchDeadlineEditIntent &&
                submittedDeadline > DateTimeOffset.UtcNow, CancellationToken.None);
            if (!OwnsOffer()) return;
            if (deadlineDraft is not null &&
                !await PrepareReplyDeadlineSubmissionBeforeWriteAsync(deadlineDraft, action, OwnsOffer))
                return;
            Func<Task<bool>> originalAdmission = deadlineDraft is null
                ? () => PublishMailContentRefreshProjectionAsync(current, CancellationToken.None)
                : AdmitOfferAsync;
            var write = mailReminderService.ChangeReplyWatchAsync(observed, state, submittedDeadline, null, null,
                originalAdmission, action.Mutation, CancellationToken.None); action.Mutation.FullTask = write;
            MailReplyWatchWriteResult result;
            try { result = await write; }
            catch (Exception lowerFailure) when (deadlineDraft is not null)
            {
                // A document body may have returned a concrete result even when its
                // physical writer retirement then faults. Keep that point fact on
                // the original action; the faulted Full remains the primary error.
                if (action.Mutation.Result is MailReplyWatchWriteResult returned)
                    action.DeadlineWriteResult = returned;
                if (action.DeadlineRecoverySession is { } session &&
                    action.DeadlineRecoverySubmission is { } submission)
                    try { session.RecordActionFailure(submission, action.Mutation, lowerFailure); }
                    catch (Exception bookkeeping) { action.DeadlineOutcomeCheckpointFailure = bookkeeping; }
                throw;
            }
            Exception? outcomeCheckpointFailure = null;
            if (deadlineDraft is not null)
            {
                action.DeadlineWriteResult = result; // Point fact before any later checkpoint or callback.
                try
                {
                    var checkpoint = RecordReplyDeadlineWriteOutcomeAsync(action, result);
                    action.DeadlineOutcomeCheckpoint = checkpoint;
                    action.DeadlineMailOutcomeCheckpointVerified = await checkpoint;
                    if (!action.DeadlineMailOutcomeCheckpointVerified)
                        throw new InvalidOperationException("The original deadline result has no verified recovery checkpoint.");
                }
                catch (Exception failure)
                {
                    action.DeadlineOutcomeCheckpointFailure = outcomeCheckpointFailure = failure;
                }
            }
            // A known write still owes generation reconciliation after UI revocation.
            Exception? nativeFailure = null, nativeCheckpointFailure = null;
            if (result.Written)
                try { await ReconcileReplyWatchDeadlineActionAsync(action, current); }
                catch (Exception failure) { nativeFailure = failure; }
            if (deadlineDraft is not null && result.Written && action.DeadlineMailOutcomeCheckpointVerified)
                try
                {
                    var checkpoint = RecordReplyDeadlineNativeOutcomeAsync(action);
                    action.DeadlineNativeCheckpoint = checkpoint;
                    if (!await checkpoint)
                        throw new InvalidOperationException("The returned device reconciliation has no verified recovery checkpoint.");
                }
                catch (Exception failure)
                {
                    action.DeadlineNativeCheckpointFailure = nativeCheckpointFailure = failure;
                }
            var postWriteFailures = new[] { outcomeCheckpointFailure, nativeFailure, nativeCheckpointFailure }
                .Where(failure => failure is not null).Select(failure => failure!).ToArray();
            if (postWriteFailures.Length == 1) throw postWriteFailures[0];
            if (postWriteFailures.Length > 1) throw new AggregateException(postWriteFailures);
            if (!current()) return;
            if (!result.Written) { SetReplyWatchStatus(result.CapacityHeld ? "mail.awaiting.capacity-held" : "mail.awaiting.changed-or-limit", current); return; }
            var read = mailReminderService.ListReplyWatchesAsync(CancellationToken.None); action.DocumentRead = read;
            var rows = await read;
            if (!current()) return;
            mailReplyWatches = rows; mailReplyWatchStatusKey = "mail.awaiting.updated";
            if (deadlineDraft is not null && ReferenceEquals(replyWatchDeadlineDraft, deadlineDraft) &&
                deadlineDraft.EditIntent == replyWatchDeadlineEditIntent)
            {
                replyWatchDeadlineDraft = null;
                replyDeadlineCloseStatusKey = null;
                checked { ++replyWatchDeadlineEditIntent; }
            }
            // Preserve the old row during callback publication; a fresh explicit
            // row selection is required before another versioned mutation.
            NotifyMailReplyWatches(current);
        }, submittedDeadlineDraft: deadlineDraft);
    }
    [RelayCommand(CanExecute = nameof(CanQualifySelectedReply), FlowExceptionsToTaskScheduler = true)]
    private Task QualifySelectedReply()
    {
        if (!CanQualifySelectedReply || selectedReplyWatch is not { } observed ||
            CaptureReplyWatchMailAdmission(WellKnownFolder.Inbox) is not { } incoming ||
            localStore is not IMailSourceLifetimeVerificationService verifier) return Task.CompletedTask;
        var incomingPointer = incoming.Detail!.RawPointerWitness!;
        return StartReplyWatchAction(async (action, current) =>
        {
            var match = new MailReplyWatchMatchAttempt(action.Mutation); action.Match = match;
            Task<SelectedMessageMimeSecurityReceipt?> ReadWatched()
            {
                var actual = ReadReplyWatchOriginalAsync(observed.Source.Claim, observed.Source.RawPointerWitness);
                action.SourceRead = actual; return actual;
            }
            Task<SelectedMessageMimeSecurityReceipt?> ReadIncoming()
            {
                var actual = ReadReplyWatchOriginalAsync(incoming.Source, incomingPointer);
                action.IncomingRead = actual; return actual;
            }
            match.FullTask = MailReplyWatchMatcher.MatchAsync(mailReminderService, observed,
                incoming.Source, incomingPointer, verifier, ReadWatched, ReadIncoming, current,
                () => PublishMailContentRefreshProjectionAsync(current, CancellationToken.None), match, CancellationToken.None);
            var result = await match.FullTask;
            if (match.ReturnedWrite is { Written: true })
                await ReconcileReplyWatchDeadlineActionAsync(action, current);
            if (!current() || result.Kind == MailReplyWatchMatchKind.Superseded) return;
            if (result.Kind != MailReplyWatchMatchKind.Written)
            {
                SetReplyWatchStatus(match.ReturnedWrite?.CapacityHeld == true ? "mail.awaiting.capacity-held" :
                    result.Kind == MailReplyWatchMatchKind.SourceHeld ? "mail.awaiting.source-held" :
                    result.Kind == MailReplyWatchMatchKind.Unknown ? "mail.awaiting.unknown-reply" :
                    "mail.awaiting.changed-or-limit", current);
                return;
            }
            var read = mailReminderService.ListReplyWatchesAsync(CancellationToken.None); action.DocumentRead = read;
            var rows = await read;
            if (!current()) return;
            mailReplyWatches = rows; mailReplyWatchStatusKey = "mail.awaiting.reply-observed";
            NotifyMailReplyWatches(current);
        }, incoming, WellKnownFolder.Inbox);
    }
    [RelayCommand(CanExecute = nameof(CanOpenReplyWatchSource), FlowExceptionsToTaskScheduler = true)]
    private Task OpenReplyWatchSource() => OpenSelectedReplyWatchSource(openReply: false);

    [RelayCommand(CanExecute = nameof(CanOpenObservedReply), FlowExceptionsToTaskScheduler = true)]
    private Task OpenObservedReply() => OpenSelectedReplyWatchSource(openReply: true);

    private Task OpenSelectedReplyWatchSource(bool openReply)
    {
        if (!(openReply ? CanOpenObservedReply : CanOpenReplyWatchSource) ||
            selectedReplyWatch is not { } observed) return Task.CompletedTask;
        var source = observed.Source.Claim;
        MailReplyObservation? reply = null;
        if (openReply)
        {
            if (observed.Reply is not { } capturedReply) return Task.CompletedTask;
            reply = capturedReply;
            source = capturedReply.Claim;
        }
        var originalSelectionIntent = mailReplyWatchSelectionIntent;
        return StartReplyWatchAction(async (action, current) =>
        {
            // Navigation changes its own Mail route; retain the original
            // action and watch/request choices across its folder and page awaits.
            var originalActionIntent = mailReplyWatchActionIntent;
            var originalPendingSelectionIntent = pendingSentSelectionIntent;
            var originalPendingSelection = selectedPendingSentWatch;
            var originalActor = statusPresentationActor;
            bool OriginUnchanged() => ReferenceEquals(currentReplyWatchAction, action) &&
                ReferenceEquals(statusPresentationActor, originalActor) &&
                originalActionIntent == Volatile.Read(ref mailReplyWatchActionIntent) &&
                originalSelectionIntent == Volatile.Read(ref mailReplyWatchSelectionIntent) &&
                originalPendingSelectionIntent == Volatile.Read(ref pendingSentSelectionIntent) &&
                ReferenceEquals(selectedPendingSentWatch, originalPendingSelection) &&
                ReferenceEquals(selectedReplyWatch, observed) &&
                mailReplyWatches.Any(row => row.Id == observed.Id && row.Version == observed.Version) &&
                (!openReply || HasSelectedObservedReplyAction);
            if (reply is { } originalReply)
            {
                // Saved observation is data. Re-read its exact original bytes
                // before asking the existing navigator for fresh source authority.
                var read = ReadReplyWatchOriginalAsync(originalReply.Claim, originalReply.RawPointerWitness);
                action.IncomingRead = read;
                var fresh = await read;
                if (!current() || !OriginUnchanged()) return;
                if (fresh is null || fresh.AccountId != originalReply.Claim.AccountId ||
                    fresh.MessageId != originalReply.Claim.MessageId ||
                    fresh.LocalIncarnationToken != originalReply.Claim.MessageLocalIncarnationToken ||
                    fresh.RawPointerWitness != originalReply.RawPointerWitness ||
                    fresh.RawSha256 != originalReply.RawSha256 || !fresh.ReplyHeaders.IsKnown ||
                    fresh.ReplyHeaders.MessageId != originalReply.InternetMessageId)
                {
                    SetReplyWatchStatus("mail.awaiting.reply-source-held", current);
                    return;
                }
            }
            var navigation = NavigateToVerifiedMailSourceAsync(source,
                current, OriginUnchanged, CancellationToken.None); action.Navigation = navigation;
            var result = await navigation;
            // Navigation changes its own Mail route/reader. Its returned receipt
            // is checked by the existing navigator; do not borrow that route to
            // publish a former selection's status or issue a new watch action.
            if (!openReply)
            {
                if (current()) SetReplyWatchStatus(result.Kind == SourceMailNavigationKind.Verified
                    ? "mail.awaiting.source-opened" : "mail.awaiting.source-held", current);
                return;
            }
            if (result.Kind != SourceMailNavigationKind.Verified) return;
            var publication = PublishMailContentRefreshProjectionAsync(() =>
            {
                bool OwnsNavigation() => OriginUnchanged() && OwnsSourceMailNavigationCompletion(result);
                if (!OwnsNavigation()) return false;
                // Commit the known result and lane handoff before callbacks.
                mailReplyWatchStatusKey = "mail.awaiting.reply-source-opened";
                awaitingRepliesOpen = false;
                NotifyMailReplyWatches(OwnsNavigation);
                return OwnsNavigation();
            }, CancellationToken.None);
            action.NavigationPublication = publication;
            await publication;
        });
    }
    private static string ReplyWatchProgressStatus(MailReplyWatchProgress progress) =>
        progress.PendingReply is { Applied: false } ? "mail.awaiting.progress-held" :
        progress.OrderUnavailable ? "mail.awaiting.order-unavailable" :
        progress.HasHistoricalGap || progress.FirstUnknownCommitOrder is not null ? "mail.awaiting.progress-gap" :
        "mail.awaiting.waiting";

    private void SetReplyWatchHistoryOutcome(string? key)
    { mailReplyWatchHistoryOutcomeKey = key; checked { ++mailReplyWatchHistoryOutcomeRevision; } }
    private void SetPendingSentOutcome(string? key)
    { pendingSentOutcomeKey = key; checked { ++pendingSentOutcomeRevision; } }
    private void SetReplyWatchStatus(string key, Func<bool> current)
    { if (!current()) return; mailReplyWatchStatusKey = key; NotifyMailReplyWatches(current); }
    private async Task ReconcileReplyWatchDeadlineActionAsync(MailReplyWatchAction action,
        Func<bool> current)
    {
        if (!AllowsAppEffect(TapalAppEffect.NativeIntegration))
        {
            // A prior OS generation may still be active. Revoked native access
            // is no proof of cancellation, even after this watch edit returned.
            if (current())
            {
                mailReplyWatchDeadlineStatusKey = "mail.awaiting.deadline-native-held";
                NotifyMailReplyWatches(current);
            }
            return;
        }
        action.DeadlineObservation = new ReplyWatchDeadlineReconciliationObservation();
        action.DeadlineReconciliation = mailReminderNotificationScheduler
            .ReconcileReplyWatchDeadlinesAsync(action.DeadlineObservation, CancellationToken.None);
        action.DeadlineObservation.Full = action.DeadlineReconciliation;
        var result = await action.DeadlineReconciliation;
        if (!current()) return;
        mailReplyWatchDeadlineStatusKey = result.Reconciled
            ? result.WaitingCount == 0 ? null : result.ScheduledCount > 0 ? "mail.awaiting.deadline-native-scheduled" :
                "mail.awaiting.deadline-native-local"
            : action.DeadlineObservation.Attempts.Any(KnownAcceptedDeadlineNative)
                ? "mail.awaiting.deadline-native-returned-held" : "mail.awaiting.deadline-native-held";
        NotifyMailReplyWatches(current);
    }
    private static bool KnownAcceptedDeadlineNative(ReplyWatchDeadlineAttemptObservation item) =>
        item.NativeAcceptedForGeneration || item.ProbeAcceptedForGeneration;
    private void NotifyMailReplyWatches(Func<bool>? continuation = null)
    {
        var actionIntent = mailReplyWatchActionIntent; var selection = mailReplyWatchSelectionIntent;
        var pendingSelection = pendingSentSelectionIntent;
        bool Current() => !disposed && actionIntent == mailReplyWatchActionIntent &&
            selection == mailReplyWatchSelectionIntent && pendingSelection == pendingSentSelectionIntent &&
            continuation?.Invoke() != false;
        foreach (var name in new[] { nameof(ReplyWatches), nameof(SelectedReplyWatch), nameof(ShowReplyWatchHistory), nameof(AwaitingHistoryLabel), nameof(IsAwaitingRepliesVisible),
            nameof(PendingSentWatches), nameof(SelectedPendingSentWatch), nameof(PendingSentRequestsLabel),
            nameof(PendingSentReviewLabel), nameof(PendingSentStopLabel), nameof(PendingSentStopHelp),
            nameof(PendingSentClearLabel), nameof(PendingSentClearHelp),
            nameof(HasTerminalPendingSentSelection),
            nameof(SelectedPendingSentStatus),
            nameof(IsOrdinaryMailListVisible), nameof(AwaitingRepliesLabel), nameof(AwaitingRepliesHelp), nameof(AwaitingRepliesStatus),
            nameof(HasAwaitingDeadlineNotificationStatus), nameof(AwaitingDeadlineNotificationStatus),
            nameof(HasAwaitingHistoryRemovalOutcome), nameof(AwaitingHistoryRemovalOutcome),
            nameof(HasPendingSentOutcome), nameof(PendingSentOutcome),
            nameof(PendingSentWatchStatus),
            nameof(TrackRepliesAfterSendLabel), nameof(TrackRepliesAfterSendHelp),
            nameof(WatchSelectedSentLabel), nameof(AwaitingRefreshLabel), nameof(AwaitingCloseLabel), nameof(AwaitingCompleteLabel),
            nameof(AwaitingCancelLabel), nameof(AwaitingRemoveHistoryLabel), nameof(AwaitingRemoveHistoryHelp),
            nameof(AwaitingDismissUnresolvedLabel), nameof(AwaitingDismissUnresolvedHelp),
            nameof(AwaitingOpenSourceLabel), nameof(AwaitingOpenObservedReplyLabel),
            nameof(AwaitingOpenObservedReplyHelp), nameof(HasSelectedObservedReplyAction),
            nameof(AwaitingQualifyReplyLabel), nameof(AwaitingDeadlineOneLabel),
            nameof(AwaitingDeadlineThreeLabel), nameof(AwaitingDeadlineSevenLabel), nameof(AwaitingNoDeadlineLabel),
            nameof(AwaitingAlertRecordLabel), nameof(AwaitingAlertRecordHelp),
            nameof(HasSelectedAlertRecordAction), nameof(HasSelectedAlertRecordReview),
            nameof(SelectedAlertRecordReview),
            nameof(SelectedReplyWatchStatus), nameof(SelectedReplyWatchDeadline),
            nameof(HasSelectedUnresolvedReplyObservation), nameof(HasOrdinaryReplyWatchHistorySelection),
            nameof(SelectedUnresolvedReplyStatus) })
        { if (!Current()) return; OnPropertyChanged(name); if (!Current()) return; }
        foreach (var command in new IRelayCommand[] { OpenAwaitingRepliesCommand, RefreshAwaitingRepliesCommand,
            WatchSelectedSentCommand, CompleteReplyWatchCommand, CancelReplyWatchCommand,
            RemoveReplyWatchHistoryCommand, DismissUnresolvedReplyHistoryCommand, SetReplyWatchDeadlineCommand,
            ReviewPendingSentCommand, StopPendingSentCommand, ClearTerminalPendingSentCommand,
            ReviewSelectedAlertRecordCommand,
            QualifySelectedReplyCommand, OpenReplyWatchSourceCommand, OpenObservedReplyCommand })
        { if (!Current()) return; command.NotifyCanExecuteChanged(); if (!Current()) return; }
        NotifyReplyDeadlineEditor(Current);
    }
    public bool HasReplyDeadlineCloseStatus => replyDeadlineCloseStatusKey is not null;
    public string ReplyDeadlineCloseStatus => replyDeadlineCloseStatusKey is { } key
        ? ShellLocalization[key].Text : string.Empty;

    private static bool ReplyDeadlineActionRetired(MailReplyWatchAction action)
    {
        if (IsReviewedPreMailDeadlinePresentationFailure(action)) return true;
        if (action.Full is not { IsCompletedSuccessfully: true } || action.Running ||
            action.Failure is not null || action.PresentationFailure is not null) return false;
        // Full success supplies the original join, while these actual observations
        // establish entered document/profile retirement. Running=false alone does neither.
        var mutation = action.Mutation;
        if (mutation.FullTask is { IsCompletedSuccessfully: false } ||
            mutation.BodyTask is { IsCompletedSuccessfully: false } ||
            mutation.WriteTask is { IsCompletedSuccessfully: false } ||
            mutation.ReadbackTask is { IsCompletedSuccessfully: false } ||
            action.DocumentRead is { IsCompletedSuccessfully: false } ||
            action.DeadlineReconciliation is { IsCompletedSuccessfully: false } ||
            action.DeadlineEditorPublication is { IsCompletedSuccessfully: false } ||
            mutation.BodyFailure is not null || mutation.ReportingFailure is not null ||
            mutation.RetirementFailure is not null) return false;
        if (mutation.BodyTask is not null && !mutation.BodyReturned) return false;
        if (mutation.LeaseAcquisitionEntered &&
            (mutation.LeaseAcquisitionTask is not { IsCompletedSuccessfully: true } || mutation.IssuedLease is null))
            return false;
        if (mutation.IssuedLease is not null &&
            (!mutation.RetirementEntered || !mutation.RetirementReturned ||
             mutation.RetirementTask is not { IsCompletedSuccessfully: true })) return false;
        if (mutation.ProfileSettlement.ActualWriter is not null &&
            !mutation.ProfileSettlement.ManagedWriterRetirementConfirmed) return false;
        for (var i = 0; i < mutation.AdmissionTasks.Count; ++i)
            if (!mutation.AdmissionTasks[i].IsCompletedSuccessfully) return false;
        return true;
    }
    private bool ReplyWatchDebtRetains(MailReplyWatchAction action)
    {
        // Existing debt only appends. Avoid enumerating it during a possible
        // completion append; indices below this captured count stay stable.
        var count = replyWatchDebt.Count;
        for (var i = 0; i < count; ++i)
            if (ReferenceEquals(replyWatchDebt[i], action)) return true;
        return false;
    }
    private bool TryRetainDisplacedReplyDeadlineSubmission()
    {
        for (var i = replyDeadlineDisplacedActions.Count - 1; i >= 0; --i)
        {
            var old = replyDeadlineDisplacedActions[i];
            if (ReplyDeadlineActionRetired(old) ||
                old.Full is { IsCompleted: true } && ReplyWatchDebtRetains(old))
                replyDeadlineDisplacedActions.RemoveAt(i); // Retired, or custody remains in existing debt.
        }
        if (replyDeadlineSubmittedAction is not { } original || ReplyDeadlineActionRetired(original) ||
            original.Full is { IsCompleted: true } && ReplyWatchDebtRetains(original) ||
            replyDeadlineDisplacedActions.Contains(original)) return true;
        if (replyDeadlineDisplacedActions.Count >= MaximumDisplacedReplyDeadlineActions) return false;
        replyDeadlineDisplacedActions.Add(original); // Preallocated, before dropping the only visible reference.
        return true;
    }
    private bool HasUnretiredReplyDeadlineAction()
    {
        if (replyDeadlineSubmittedAction is { } submitted && !ReplyDeadlineActionRetired(submitted) ||
            currentReplyWatchAction is { SubmittedDeadlineDraft: not null } current && !ReplyDeadlineActionRetired(current))
            return true;
        for (var i = 0; i < replyDeadlineDisplacedActions.Count; ++i)
            if (!ReplyDeadlineActionRetired(replyDeadlineDisplacedActions[i])) return true;
        var count = replyWatchDebt.Count;
        for (var i = 0; i < count; ++i)
            if (replyWatchDebt[i] is { SubmittedDeadlineDraft: not null } debt && !ReplyDeadlineActionRetired(debt))
                return true;
        return false;
    }
    private sealed record ReplyDeadlineOrdinaryCloseCapture(StatusPresentationActorBinding? Actor,
        long CloseIntent, long EditIntent, long ActionIntent, long WatchSelectionIntent, long PendingSelectionIntent,
        MailReplyWatchAction? Submitted, MailReplyWatchAction? Current, int DisplacedCount, int DebtCount,
        ReplyWatchDeadlineDraft? Draft,
        FormRecoverySession<ReplyDeadlineUnfinishedInput>? Recovery,
        FormRecoverySnapshot<ReplyDeadlineUnfinishedInput>? RecoverySnapshot,
        IObservedDocumentState<FormRecoveryPayload<ReplyDeadlineUnfinishedInput>>? BoundCheckpoint,
        int RecoveryTaskCount, int RecoveryOperationCount);
    private bool CanCheckReplyDeadlineOrdinaryClose => !disposed &&
        Avalonia.Threading.Dispatcher.UIThread.CheckAccess() &&
        !Volatile.Read(ref startupShutdownRequested) && !Volatile.Read(ref backgroundOwnedWorkClosed) &&
        (statusPresentationActor is null || statusPresentationActor is { IsCurrentActor: true, IsHeadless: false });

    internal Task<bool> PrepareReplyDeadlineOrdinaryDesktopCloseAsync()
    {
        if (!CanCheckReplyDeadlineOrdinaryClose) return Task.FromResult(false);
        replyDeadlineOrdinaryCloseCapture = null;
        checked { ++replyDeadlineOrdinaryCloseIntent; }
        var unsettled = HasUnretiredReplyDeadlineAction();
        if (replyDeadlineRecoveryBusy || !ReplyDeadlineRecoveryTasksRetired() || unsettled ||
            replyWatchDeadlineDraft is { } pending && !HasExactKeptReplyDeadlineDraft(pending))
        {
            ReportReplyDeadlineOrdinaryCloseHeld(unsettled || replyDeadlineRecoveryBusy ||
                !ReplyDeadlineRecoveryTasksRetired()
                ? "mail.awaiting.custom-close-settlement" : "mail.awaiting.custom-close-input");
            return Task.FromResult(false);
        }
        var captured = new ReplyDeadlineOrdinaryCloseCapture(statusPresentationActor, replyDeadlineOrdinaryCloseIntent,
            replyWatchDeadlineEditIntent, mailReplyWatchActionIntent, mailReplyWatchSelectionIntent,
            pendingSentSelectionIntent, replyDeadlineSubmittedAction,
            currentReplyWatchAction, replyDeadlineDisplacedActions.Count, replyWatchDebt.Count,
            replyWatchDeadlineDraft, replyDeadlineRecovery, replyDeadlineRecovery?.Current,
            replyDeadlineBoundCheckpoint, replyDeadlineRecoveryTasks.Count, replyDeadlineRecoveryOperations.Count);
        if (!MatchesReplyDeadlineOrdinaryCloseCapture(captured)) return Task.FromResult(false);
        if (replyDeadlineCloseStatusKey is not null)
        {
            var previous = replyDeadlineCloseStatusKey;
            replyDeadlineCloseStatusKey = null;
            try { NotifyReplyDeadlineEditor(() => MatchesReplyDeadlineOrdinaryCloseCapture(captured)); }
            catch
            {
                // A failed clear publication must be retryable on a later close.
                // Restore only this unchanged capture; never replace a newer offer.
                if (MatchesReplyDeadlineOrdinaryCloseCapture(captured) && replyDeadlineCloseStatusKey is null)
                    replyDeadlineCloseStatusKey = previous;
                throw;
            }
        }
        if (!MatchesReplyDeadlineOrdinaryCloseCapture(captured)) return Task.FromResult(false);
        replyDeadlineOrdinaryCloseCapture = captured;
        return Task.FromResult(true);
    }
    internal bool TryConsumeReplyDeadlineOrdinaryDesktopClose() =>
        replyDeadlineOrdinaryCloseCapture is { } captured && MatchesReplyDeadlineOrdinaryCloseCapture(captured);
    private bool MatchesReplyDeadlineOrdinaryCloseCapture(ReplyDeadlineOrdinaryCloseCapture captured) =>
        CanCheckReplyDeadlineOrdinaryClose &&
        ReferenceEquals(captured.Actor, statusPresentationActor) &&
        captured.CloseIntent == replyDeadlineOrdinaryCloseIntent && captured.EditIntent == replyWatchDeadlineEditIntent &&
        captured.ActionIntent == mailReplyWatchActionIntent &&
        ReferenceEquals(captured.Draft, replyWatchDeadlineDraft) &&
        captured.WatchSelectionIntent == mailReplyWatchSelectionIntent &&
        captured.PendingSelectionIntent == pendingSentSelectionIntent &&
        ReferenceEquals(captured.Submitted, replyDeadlineSubmittedAction) &&
        ReferenceEquals(captured.Current, currentReplyWatchAction) &&
        captured.DisplacedCount == replyDeadlineDisplacedActions.Count && captured.DebtCount == replyWatchDebt.Count &&
        ReferenceEquals(captured.Recovery, replyDeadlineRecovery) &&
        ReferenceEquals(captured.RecoverySnapshot, replyDeadlineRecovery?.Current) &&
        ReferenceEquals(captured.BoundCheckpoint, replyDeadlineBoundCheckpoint) &&
        captured.RecoveryTaskCount == replyDeadlineRecoveryTasks.Count &&
        captured.RecoveryOperationCount == replyDeadlineRecoveryOperations.Count &&
        !replyDeadlineRecoveryBusy && ReplyDeadlineRecoveryTasksRetired() &&
        (captured.Draft is null || HasExactKeptReplyDeadlineDraft(captured.Draft)) &&
        !HasUnretiredReplyDeadlineAction(); // No callback/await before the App's original shutdown admission.
    internal void ReleaseReplyDeadlineOrdinaryDesktopClose() => replyDeadlineOrdinaryCloseCapture = null;

    private void ReportReplyDeadlineOrdinaryCloseHeld(string key)
    {
        if (!CanCheckReplyDeadlineOrdinaryClose) return;
        var actor = statusPresentationActor; var draft = replyWatchDeadlineDraft;
        var edit = replyWatchDeadlineEditIntent; var action = mailReplyWatchActionIntent;
        var watchSelection = mailReplyWatchSelectionIntent; var pendingSelection = pendingSentSelectionIntent;
        var close = replyDeadlineOrdinaryCloseIntent;
        var account = selectedAccountSelectionIntentRevision; var folder = selectedFolderSelectionIntentRevision;
        var navigation = selectedNavigationItem; var companion = selectedCompanionItem;
        var routeIntent = filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedNavigationItem];
        var companionIntent = filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedCompanionItem];
        bool Current() => CanCheckReplyDeadlineOrdinaryClose && ReferenceEquals(actor, statusPresentationActor) &&
            ReferenceEquals(draft, replyWatchDeadlineDraft) && edit == replyWatchDeadlineEditIntent &&
            action == mailReplyWatchActionIntent && close == replyDeadlineOrdinaryCloseIntent &&
            watchSelection == mailReplyWatchSelectionIntent && pendingSelection == pendingSentSelectionIntent &&
            account == selectedAccountSelectionIntentRevision && folder == selectedFolderSelectionIntentRevision &&
            ReferenceEquals(navigation, selectedNavigationItem) && ReferenceEquals(companion, selectedCompanionItem) &&
            routeIntent == filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedNavigationItem] &&
            companionIntent == filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedCompanionItem];
        if (!Current()) return;
        replyDeadlineCloseStatusKey = key;
        NotifyReplyDeadlineEditor(Current);
        if (Current()) _ = SetStatusText(ShellLocalization[key].Text, _ => Current());
    }

    private void NotifyReplyDeadlineEditor(Func<bool>? continuation = null)
    {
        var actor = statusPresentationActor;
        var actionIntent = mailReplyWatchActionIntent; var selection = mailReplyWatchSelectionIntent;
        var pendingSelection = pendingSentSelectionIntent;
        var draft = replyWatchDeadlineDraft; var editIntent = replyWatchDeadlineEditIntent;
        bool Core() => !disposed && ReferenceEquals(statusPresentationActor, actor) &&
            actor is { IsCurrentActor: true } && actionIntent == mailReplyWatchActionIntent &&
            selection == mailReplyWatchSelectionIntent && pendingSelection == pendingSentSelectionIntent &&
            ReferenceEquals(replyWatchDeadlineDraft, draft) && editIntent == replyWatchDeadlineEditIntent;
        bool Current() => Core() && continuation?.Invoke() != false && Core();
        // Local typing must not rebuild the watch list or re-enter its selected-row binding.
        foreach (var name in new[] { nameof(IsReplyDeadlineEditorOpen), nameof(CanEditReplyDeadline),
            nameof(CanChooseReplyDeadlineTime), nameof(ReplyDeadlineDateText), nameof(ReplyDeadlineDateFormat),
            nameof(ReplyDeadlineTime), nameof(ReplyDeadlineEditingWatch), nameof(ReplyDeadlineZone),
            nameof(ReplyDeadlineInputStatus), nameof(HasReplyDeadlineCloseStatus), nameof(ReplyDeadlineCloseStatus) })
        { if (!Current()) return; OnPropertyChanged(name); if (!Current()) return; }
        foreach (var command in new IRelayCommand[] { ChooseReplyWatchDeadlineCommand,
            SaveReplyWatchDeadlineCommand, CancelReplyWatchDeadlineEditCommand })
        { if (!Current()) return; command.NotifyCanExecuteChanged(); if (!Current()) return; }
        if (Current()) _ = NotifyReplyDeadlineRecovery(Current);
    }
}
