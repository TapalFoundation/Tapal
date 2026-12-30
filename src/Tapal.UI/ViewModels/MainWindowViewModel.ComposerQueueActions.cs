using System.Globalization;
using CommunityToolkit.Mvvm.Input;
using Tapal.App.Services;
using Tapal.Core.Domain;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private int immediateSendPreferenceReadGeneration;

    [RelayCommand(CanExecute = nameof(CanQueueComposerOperation))]
    private async Task SaveDraftAsync() => await QueueDurableDraftAsync(availableAt: null);

    [RelayCommand(CanExecute = nameof(CanQueueComposerOperation))]
    private async Task ScheduleDraftAsync()
    {
        if (!CanQueueComposerOperation || !TryReadMinuteDelay(ScheduledDraftDelayMinutes, "scheduled draft", out var delayMinutes)) return;
        await QueueDurableDraftAsync(DateTimeOffset.UtcNow.AddMinutes(delayMinutes));
    }

    [RelayCommand(CanExecute = nameof(CanSendComposerOperation))]
    private async Task SendAsync()
    {
        if (!CanSendComposerOperation || !RefreshComposerRecipientReview() || !CanSendComposerOperation) return;
        // Re-read under the device-wide native lease for each new immediate
        // send. A second running Tapal instance may have applied a new window.
        // Once read, the intent below owns the interval through warning review
        // and durable queue preparation, even if the setting changes later.
        var readGeneration = Interlocked.Increment(ref immediateSendPreferenceReadGeneration);
        var clickedEpoch = composerRecoveryEpoch;
        var clickedRecoveryId = composerRecoveryId;
        var clickedRevision = composerContentRevision;
        var clickedPreparationVersion = Interlocked.Read(ref forwardPreparationVersion);
        var clickedIdentity = SelectedComposerIdentity;
        var clickedAccountId = clickedIdentity?.AccountId;
        var clickedFrom = Composer.From;
        var clickedComposerOpen = IsComposerOpen;
        var clickedReviewOpen = IsComposerSendReviewOpen;
        var clickedPendingIntent = pendingComposerSendIntent;
        var clickedTrackReplies = TrackRepliesAfterSend;
        var clickedTrackingIntentRevision = Interlocked.Read(ref trackRepliesIntentRevision);
        var clickedIdentityIntentRevision = Interlocked.Read(ref selectedComposerIdentityIntentRevision);
        var clickedStamp = composerPublicationSession.CaptureStamp();
        var clickedEditorRevision = Composer.EditRevision;
        StatusText = "Checking this device's Undo Send window before sending.";
        UndoSendWindowPreferences saved;
        try
        {
            saved = await undoSendWindowPreferenceService.LoadAsync(CancellationToken.None);
        }
        catch (UndoSendWindowRepairHoldException exception)
        {
            if (readGeneration != Volatile.Read(ref immediateSendPreferenceReadGeneration)) return;
            HoldInterruptedUndoSendReset(exception);
            StatusText = "Send held: review the interrupted Undo Send setting repair in Writing settings.";
            return;
        }
        catch (Exception exception) when (IsUndoSendPreferenceFailure(exception))
        {
            if (readGeneration != Volatile.Read(ref immediateSendPreferenceReadGeneration)) return;
            undoSendWindowPreferenceReady = false;
            UndoSendWindowStatus = "Undo Send setting could not be authenticated. New immediate sends remain held; review Writing settings.";
            StatusText = "Send held: this device's Undo Send setting is unavailable.";
            AddAudit("TAPAL", "Undo Send setting held before send", exception.GetType().Name);
            return;
        }
        // This continuation still owns the click only when the editor, sender
        // and review state are the same as before the preference await. Merely
        // being sendable again does not authorize a changed recipient or body.
        if (readGeneration != Volatile.Read(ref immediateSendPreferenceReadGeneration)) return;
        if (!CanSendComposerOperation || clickedEpoch != composerRecoveryEpoch ||
            clickedRecoveryId != composerRecoveryId || clickedRevision != composerContentRevision ||
            clickedPreparationVersion != Interlocked.Read(ref forwardPreparationVersion) ||
            !ReferenceEquals(SelectedComposerIdentity, clickedIdentity) ||
            SelectedComposerIdentity?.AccountId != clickedAccountId || Composer.From != clickedFrom ||
            IsComposerOpen != clickedComposerOpen || IsComposerSendReviewOpen != clickedReviewOpen ||
            !ReferenceEquals(pendingComposerSendIntent, clickedPendingIntent) ||
            clickedTrackingIntentRevision != Interlocked.Read(ref trackRepliesIntentRevision) ||
            clickedIdentityIntentRevision != Interlocked.Read(ref selectedComposerIdentityIntentRevision) ||
            clickedEditorRevision != Composer.EditRevision ||
            !composerPublicationSession.IsCurrent(clickedStamp) ||
            TrackRepliesAfterSend != clickedTrackReplies)
        {
            StatusText = "The draft, sender, or send review changed while Tapal checked Undo Send. Nothing was queued; review it and press Send again.";
            AddAudit("TAPAL", "Send held after composer changed", "Preference read overlapped composer change");
            return;
        }
        var previousSeconds = activeUndoSendWindowSeconds;
        activeUndoSendWindowSeconds = saved.Seconds;
        undoSendWindowPreferenceReady = true;
        if (previousSeconds != saved.Seconds)
            UndoSendWindowStatus = $"This device now holds new immediate sends for {saved.Seconds} seconds. Any un-applied draft above is only a preview; existing held sends keep their captured window.";
        await RequestComposerSendAsync(new ComposerSendIntent(
            TimeSpan.FromSeconds(saved.Seconds), false, clickedTrackReplies,
            clickedStamp, clickedTrackingIntentRevision, clickedIdentityIntentRevision, clickedEditorRevision));
    }

    [RelayCommand(CanExecute = nameof(CanSendComposerOperation))]
    private async Task SendLaterAsync()
    {
        if (!CanSendComposerOperation || !RefreshComposerRecipientReview() || !CanSendComposerOperation) return;
        var stamp = composerPublicationSession.CaptureStamp();
        var trackingIntentRevision = Interlocked.Read(ref trackRepliesIntentRevision);
        var identityIntentRevision = Interlocked.Read(ref selectedComposerIdentityIntentRevision);
        var trackReplies = TrackRepliesAfterSend;
        if (!TryReadSendLaterDelay(out var delayMinutes))
        {
            return;
        }

        await RequestComposerSendAsync(
            new ComposerSendIntent(TimeSpan.FromMinutes(delayMinutes), true,
                trackReplies, stamp, trackingIntentRevision, identityIntentRevision, Composer.EditRevision));
    }

    private bool OwnsComposerSendIntent(ComposerSendIntent intent) =>
        !disposed && !composerRecipientReviewPublishing && !composerRecipientReviewNoticeDebt && !IsComposerRecipientDefaultsHeld && composerPublicationSession.IsCurrent(intent.Stamp) &&
        intent.TrackingIntentRevision == Interlocked.Read(ref trackRepliesIntentRevision) &&
        intent.IdentityIntentRevision == Interlocked.Read(ref selectedComposerIdentityIntentRevision) &&
        intent.EditorRevision == Composer.EditRevision &&
        TrackRepliesAfterSend == intent.TrackReplies;

    private async Task RequestComposerSendAsync(ComposerSendIntent intent)
    {
        if (!OwnsComposerSendIntent(intent))
        {
            StatusText = "The original send choice changed. Review the draft and press Send again.";
            return;
        }
        // Optional tracking must remain an explicit, provider-supported
        // choice. Refuse before any review marker or queue preparation rather
        // than silently sending untracked or leaving an unsupported marker.
        var originalTrackingSender = SelectedComposerIdentity;
        var originalTrackingProvider = originalTrackingSender?.ProviderKind;
        if (intent.TrackReplies && originalTrackingProvider is not (MailProviderKind.Gmail or MailProviderKind.MicrosoftGraph))
        {
            _ = SetStatusText(ShellLocalization["mail.awaiting.send-provider-held"].Text,
                _ => OwnsComposerSendIntent(intent) &&
                    ReferenceEquals(SelectedComposerIdentity, originalTrackingSender) &&
                    SelectedComposerIdentity?.ProviderKind == originalTrackingProvider);
            return;
        }
        if (IsComposerBccPrivacyHeld) { StatusText = ComposerBccPrivacyHoldText; return; }
        if (!ValidateComposerAttachmentsForQueue())
        {
            return;
        }

        var warnings = BuildComposerSendWarnings();
        if (!OwnsComposerSendIntent(intent))
        {
            StatusText = "The original send choice changed. Review the draft and press Send again.";
            return;
        }
        if (warnings.Count == 0)
        {
            await QueueComposerSendIntentAsync(intent);
            return;
        }

        pendingComposerSendIntent = intent;
        ComposerSendReviewTitle = warnings.Count == 1
            ? "Review 1 detail before sending"
            : $"Review {warnings.Count.ToString(CultureInfo.InvariantCulture)} details before sending";
        ComposerSendReviewDetail = string.Join(
            " ",
            warnings.Select((warning, index) =>
                $"{(index + 1).ToString(CultureInfo.InvariantCulture)}. {warning}"));
        ComposerSendReviewConfirmLabel = intent.IsSendLater ? "Schedule" : "Send";
        IsComposerSendReviewOpen = true;
        StatusText = "Review the highlighted send details";
        AddAudit(
            "TAPAL",
            "Composer send review required",
            CountPhrase(warnings.Count, "safety detail", "safety details"));
        ConfirmComposerSendReviewCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(CanConfirmComposerSendReview))]
    private async Task ConfirmComposerSendReviewAsync()
    {
        var intent = pendingComposerSendIntent;
        if (intent is null || !CanSendComposerOperation || !OwnsComposerSendIntent(intent))
        {
            ClearComposerSendReview();
            StatusText = "Draft changed; review it again before sending";
            return;
        }

        await QueueComposerSendIntentAsync(intent);
    }

    [RelayCommand]
    private void CancelComposerSendReview()
    {
        ClearComposerSendReview();
        StatusText = "Send cancelled; draft kept open";
        AddAudit("User", "Composer send review cancelled", string.Empty);
    }

    private async Task QueueComposerSendIntentAsync(ComposerSendIntent intent)
    {
        if (!OwnsComposerSendIntent(intent))
        {
            StatusText = "The original send choice changed. Review the draft and press Send again.";
            return;
        }
        ClearComposerSendReview();
        if (!OwnsComposerSendIntent(intent))
        {
            StatusText = "The original send choice changed. Nothing was queued; review the draft again.";
            return;
        }
        if (intent.IsSendLater)
        {
            await QueueScheduledSendAsync(intent);
            return;
        }

        await PrepareComposerImmediateSendAsync(intent);
    }

    [RelayCommand]
    private async Task UndoQueuedSendAsync()
    {
        if (Interlocked.CompareExchange(ref scheduledSendCancellationInProgress, 1, 0) != 0)
        {
            UndoSendStatus = "The displayed scheduled send cancellation is already in progress.";
            return;
        }

        bool refreshAfter;
        try { refreshAfter = await UndoQueuedSendCoreAsync(); }
        finally { Volatile.Write(ref scheduledSendCancellationInProgress, 0); }
        if (refreshAfter) await RefreshSyncBacklogStateAsync();
    }

    private async Task<bool> UndoQueuedSendCoreAsync()
    {
        Interlocked.Increment(ref scheduledSendSummaryPresentationEpoch);
        var operation = presentedUndoableSend;
        presentedUndoableSend = null;
        if (operation is null)
        {
            UndoSendStatus = "No displayed scheduled send is available to cancel. Refresh and review the queue.";
            StatusText = "No displayed scheduled send is available to undo";
            return true;
        }

        if (string.IsNullOrEmpty(operation.Id))
        {
            UndoSendStatus = "The scheduled send identity cannot be displayed safely. Review local storage before cancelling it.";
            StatusText = "Scheduled send identity unavailable";
            return false;
        }

        bool cancelled;
        try
        {
            cancelled = await localStore.CancelScheduledSendSnapshotAsync(
                operation, CancellationToken.None);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            Interlocked.Increment(ref scheduledSendSummaryPresentationEpoch);
            presentedUndoableSend = null;
            UndoSendStatus = "Cancellation could not be confirmed. The scheduled send may still be queued or in progress.";
            StatusText = "Scheduled send cancellation needs review";
            AddAudit("TAPAL", "Scheduled send cancel held", error.GetType().Name);
            return false;
        }
        if (!cancelled)
        {
            Interlocked.Increment(ref scheduledSendSummaryPresentationEpoch);
            presentedUndoableSend = null;
            UndoSendStatus = "Cancellation was not confirmed. Review the queue before trying again.";
            StatusText = "Scheduled send cancellation needs review";
            return false;
        }

        Interlocked.Increment(ref scheduledSendSummaryPresentationEpoch);
        presentedUndoableSend = null;
        var trackingRetired = await SettlePendingSentAfterKnownCancellationAsync(
            operation.Id, operation.CreationIdentity);
        UndoSendStatus = trackingRetired
            ? "The displayed scheduled send was cancelled before replay."
            : "The scheduled send was cancelled before replay. Its reply-tracking request needs review.";
        AddAudit("User", "Send undone", operation.Id);
        StatusText = trackingRetired ? "Scheduled send cancelled" :
            "Scheduled send cancelled; reply tracking needs review";
        return true;
    }

    private void ReconcileUndoableSend(ScheduledSendCancellationSnapshot? operation, Func<bool>? continuation = null)
    {
        bool Owns() => !disposed && continuation?.Invoke() != false;
        if (!Owns()) return;
        presentedUndoableSend = null;
        if (operation is not null)
        {
            var deadline = operation.AvailableAt;
            if (string.IsNullOrEmpty(operation.Id) || deadline <= undoSendClock.GetUtcNow())
            {
                _ = TrySetUndoSendStatusOwned("A scheduled send is waiting, but its cancellation identity or window cannot be displayed safely.", Owns);
                return;
            }
            presentedUndoableSend = operation;
            _ = TrySetUndoSendStatusOwned(
                $"Latest scheduled send can be undone before {deadline.ToLocalTime():MMM d, HH:mm:ss}.", Owns);
            return;
        }

        if (UndoSendStatus.Contains("can be undone", StringComparison.OrdinalIgnoreCase) ||
            UndoSendStatus.Contains("available until", StringComparison.OrdinalIgnoreCase) ||
            UndoSendStatus.StartsWith("Scheduled send", StringComparison.OrdinalIgnoreCase))
        {
            _ = TrySetUndoSendStatusOwned("No scheduled send can be cancelled safely now. Review the queue.", Owns);
        }
    }

    private bool TryReadSendLaterDelay(out int delayMinutes)
    {
        if (TryReadMinuteDelay(SendLaterDelayMinutes, "send-later", out delayMinutes))
        {
            return true;
        }

        Interlocked.Increment(ref scheduledSendSummaryPresentationEpoch);
        presentedUndoableSend = null;
        UndoSendStatus = "Enter a send-later delay from 1 minute to 7 days.";
        return false;
    }

    private bool TryReadMinuteDelay(string value, string label, out int delayMinutes)
    {
        if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out delayMinutes) ||
            delayMinutes < 1 ||
            delayMinutes > 10_080)
        {
            StatusText = $"Enter a {label} delay from 1 minute to 7 days";
            return false;
        }

        return true;
    }
}
