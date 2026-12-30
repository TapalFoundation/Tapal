using Tapal.App.Services;
using Tapal.Platform;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private long notificationEditorIntentRevision;
    private long notificationEditorEffectRevision;
    private int notificationEditorWriteInFlight;
    private long notificationEditorActiveWriteEffect;
    private long notificationEditorCancelledWriteEffect;
    private long notificationEditorCancelledEditorIntent;
    private long notificationEditorCancelledSoundIntent;
    private long notificationEditorCancelledPreviewIntent;
    private long notificationEditorCancelledEffectRevision;
    private readonly SemaphoreSlim notificationEditorEffectGate = new(1, 1);
    private readonly object notificationEditorOperationGate = new();
    private Task notificationEditorOperationJoin = Task.CompletedTask;
    private bool notificationEditorOperationClosed;
    private ActorResultPublicationHandoff? notificationEditorResultHandoff;
    private readonly SemaphoreSlim notificationEditorPublicationGate = new(1, 1);
    private Task? notificationEditorCloseJoin;
    private volatile bool notificationEditorReceiptNeedsReload;
    private volatile bool notificationEditorObservationNeedsReview;
    private long notificationEditorObservationHoldRevision;
    private NotificationPreferences? notificationRecoveredSafeDraft;
    private long notificationEditorLoadRevision;
    private long notificationEditorBackendWriteRevision;
    private long notificationEditorPreviewRevision;
    private long notificationPermissionQueryRevision;
    private long notificationPermissionNativeCompletionRevision;
    // Only native prompt/delivery effects advance this epoch. Ordinary
    // authorization reads may complete out of order without making a newer
    // admitted read stale.
    private long notificationPermissionNativeEffectRevision;
    private long notificationPermissionPublishedCompletionRevision;
    private long notificationPermissionPromptFailureCompletionRevision;
    private long notificationPermissionPromptGeneration;
    private long notificationPermissionPromptCompletedGeneration;
    private bool notificationPermissionRequestInFlight;
    private bool notificationPermissionRequestOutcomeUncertain;
    private bool notificationPermissionObservationNeedsRefresh;

    private Task TrackNotificationEditorOperation(Func<SettingsNotificationOriginalAction?, Task> operation,
        SettingsNotificationActionKind kind = SettingsNotificationActionKind.None, bool allowRecoveryOperation = false)
    {
        if (disposed || settingsNotificationRecoveryClosed || settingsNotificationRawIngressDepth != 0 ||
            Volatile.Read(ref selectedAccountSelectionTransitionDepth) != 0 ||
            settingsNotificationRecoveryBusy && !allowRecoveryOperation ||
            !allowRecoveryOperation && HasUnstoredNotificationRequestedInput()) return Task.CompletedTask;
        if (statusPresentationActor?.IsHeadless == true && mcpHeadlessHost is null)
        {
            // A binding alone has no queue for post-await actor publication.
            // Refuse before local writes or native effects rather than falsely
            // acknowledge a result that cannot be presented on its owner.
            if (statusPresentationActor.IsCurrentActor)
                StatusText = "Notification settings need a bound headless actor host to continue.";
            return Task.CompletedTask;
        }
        if (!TryAdmitNotificationFramedAction(kind)) return Task.CompletedTask;
        var original = CaptureNotificationOriginalAction(kind);
        CaptureNotificationActualSubmission(original);
        TaskCompletionSource<bool> settlement;
        lock (notificationEditorOperationGate)
        {
            if (notificationEditorOperationClosed || disposed) return Task.CompletedTask;
            if (notificationEditorResultHandoff is null)
            {
                if (statusPresentationActor is { IsHeadless: false } live &&
                    statusPresentationActor.IsCurrentActor)
                    notificationEditorResultHandoff = ActorResultPublicationHandoff.ForCurrentLiveActor(live);
                else if (mcpHeadlessHost is not null)
                    notificationEditorResultHandoff = ActorResultPublicationHandoff.ForHeadlessHost(mcpHeadlessHost);
            }
            settlement = new(TaskCreationOptions.RunContinuationsAsynchronously);
            notificationEditorOperationJoin = notificationEditorOperationJoin.IsCompleted
                ? settlement.Task
                : Task.WhenAll(notificationEditorOperationJoin, settlement.Task);
        }
        if ((notificationEditorReceiptNeedsReload || notificationEditorObservationNeedsReview) &&
            (statusPresentationActor is null || statusPresentationActor.IsCurrentActor))
        {
            try { NotifyNotificationSettingsChanged(false); }
            catch (Exception) { /* Keep the reload hold visible in the getter. */ }
        }
        var start = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var actual = RunAsync();
        try
        {
            RetainNotificationOriginalFullTask(original, actual);
            ObserveNotificationOriginalCompletion(actual);
        }
        catch (Exception error)
        {
            RecordNotificationOriginalFailure(original, original ?? (object)this, error);
            start.TrySetException(error); throw;
        }
        start.TrySetResult(true);
        return actual;

        async Task RunAsync()
        {
            Exception? first = null;
            try
            {
                await start.Task;
                RequireNotificationOriginalReporting(original);
                if (original is not null && !OwnsNotificationOriginalActionEntry(original))
                {
                    original.RefusedBeforeBody = true;
                    RecordNotificationOriginalReturn(original,
                        new SettingsNotificationEntryRefusal(original, false, "superseded-before-original-body"));
                    return;
                }
                if (original is not null) original.BodyEntered = true;
                await operation(original);
                if (original?.Frame is not null && !original.ReturnObserved)
                    RecordNotificationOriginalReturn(original, null); // actual original void-body return, not write success
            }
            catch (Exception error)
            {
                first = error; RecordNotificationOriginalFailure(original, original ?? (object)this, error); throw;
            }
            finally
            {
                try
                {
                    CaptureNotificationOriginalActionSettlement(original);
                }
                catch (Exception error)
                {
                    settingsNotificationBookkeepingFailure ??= error;
                    RecordNotificationOriginalFailure(original, original ?? (object)this, error);
                    if (first is null) throw;
                }
                finally { settlement.TrySetResult(true); }
            }
        }
    }

    private Task CloseNotificationEditorOwnership()
    {
        lock (notificationEditorOperationGate)
        {
            if (notificationEditorCloseJoin is not null) return notificationEditorCloseJoin;
            notificationEditorOperationClosed = true;
            Interlocked.Increment(ref notificationEditorEffectRevision);
            Interlocked.Increment(ref notificationPermissionQueryRevision);
            Task publication = notificationEditorResultHandoff?.Completion ?? Task.CompletedTask;
            Task closeFault = Task.CompletedTask;
            try { publication = notificationEditorResultHandoff?.CloseAdmission() ?? publication; }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                closeFault = Task.FromException(error);
            }
            return notificationEditorCloseJoin = Task.WhenAll(
                notificationEditorOperationJoin, publication, closeFault, CloseNotificationDraftRecoveryOwnership());
        }
    }

    private async Task<bool> PublishNotificationEditorOnActorAsync(
        Action publish, bool policyResult = false)
    {
        if (disposed) return false;
        void MarkHeld()
        {
            if (policyResult) notificationEditorReceiptNeedsReload = true;
            else
            {
                notificationEditorObservationNeedsReview = true;
                Interlocked.Increment(ref notificationEditorObservationHoldRevision);
            }
            // A refused handoff may run off actor. The getter still reports
            // semantic pending state immediately; announce it only if this
            // caller already owns the presentation actor.
            if (statusPresentationActor is null || statusPresentationActor.IsCurrentActor)
            {
                try { HasNotificationSettingsPendingChanges = NotificationSettingsHasPendingState(); }
                catch (Exception) { /* The private review hold remains visible on reload. */ }
            }
        }
        var handoff = notificationEditorResultHandoff;
        if (handoff is null)
        {
            if (statusPresentationActor?.IsHeadless == true)
            {
                MarkHeld();
                return false;
            }
            if (statusPresentationActor is null && global::Avalonia.Application.Current is null)
            {
                try
                {
                    publish();
                    return !disposed;
                }
                catch (Exception error) when (error is not OutOfMemoryException)
                {
                    MarkHeld();
                    return false;
                }
            }
            try
            {
                await PublishNotificationSoundOnActorAsync(publish);
                return !disposed;
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                MarkHeld();
                return false;
            }
        }
        // One editor turn at a time uses the handoff's one pending slot.
        // Other host work can still refuse admission; that is a visible hold.
        await notificationEditorPublicationGate.WaitAsync();
        try
        {
            if (disposed) return false;
            StatusActorSubmission submission;
            try
            {
                submission = handoff.TrySubmit(() =>
                {
                    if (!disposed) publish();
                });
            }
            catch (Exception)
            {
                MarkHeld();
                return false;
            }
            if (submission.Admission != StatusActorAdmission.Accepted ||
                submission.Receipt is null)
            {
                MarkHeld();
                return false;
            }
            try
            {
                var outcome = await submission.Receipt.Settlement;
                if (outcome == StatusActorTurnOutcome.Completed) return true;
            }
            catch (Exception) { /* The admitted actor callback faulted. */ }
            MarkHeld();
            return false;
        }
        finally
        {
            notificationEditorPublicationGate.Release();
        }
    }

    private bool CompleteCancelledNotificationWriteHeadline(
        long writeEffect, bool confirmedSaved, bool remindersReconciled)
    {
        if (writeEffect == 0 || notificationEditorCancelledWriteEffect != writeEffect)
            return false;
        notificationEditorCancelledWriteEffect = 0;
        var editor = notificationEditorCancelledEditorIntent;
        var sound = notificationEditorCancelledSoundIntent;
        var preview = notificationEditorCancelledPreviewIntent;
        var effect = notificationEditorCancelledEffectRevision;
        bool Owns() => !disposed && effect == notificationEditorEffectRevision &&
            editor == notificationEditorIntentRevision &&
            sound == notificationSoundIntentRevision &&
            preview == notificationEditorPreviewRevision;
        if (!Owns()) return true;
        NotificationSettingsPreviewStatus = confirmedSaved && notificationEditorReceiptNeedsReload
            ? "The earlier settings write was saved after Cancel, but this view needs a reload before its saved labels can be trusted."
            : confirmedSaved
            ? remindersReconciled
                ? $"The earlier settings write finished after Cancel and was saved. Future reminders were reconciled. {NotificationsSettingsSavedStatus}"
                : $"The earlier settings write finished after Cancel and was saved. Some future reminders need review. {NotificationsSettingsSavedStatus}"
            : "The earlier settings write finished after Cancel, but its save was not confirmed. Review local settings before relying on this draft.";
        if (!Owns()) return true;
        SetStatusText(confirmedSaved && notificationEditorReceiptNeedsReload
            ? "Earlier settings write saved after Cancel; reload this view"
            : confirmedSaved
            ? remindersReconciled
                ? "Earlier notification settings write saved after Cancel"
                : "Earlier settings write saved after Cancel; reminders need review"
            : "Earlier settings write after Cancel was not confirmed", _ => Owns());
        return true;
    }

    private readonly record struct NotificationEditorPresentationWitness(
        long Effect, long Editor, long Sound, long Preview, long Receipt, long Load);

    private NotificationEditorPresentationWitness CaptureNotificationEditorPresentation() => new(
        Volatile.Read(ref notificationEditorEffectRevision),
        notificationEditorIntentRevision,
        notificationSoundIntentRevision,
        notificationEditorPreviewRevision,
        notificationSettingsReceiptRevision,
        notificationEditorLoadRevision);

    private bool OwnsNotificationEditorPresentation(NotificationEditorPresentationWitness witness) =>
        !disposed && (statusPresentationActor is null || statusPresentationActor.IsCurrentActor) &&
        witness.Effect == Volatile.Read(ref notificationEditorEffectRevision) &&
        witness.Editor == notificationEditorIntentRevision &&
        witness.Sound == notificationSoundIntentRevision &&
        witness.Preview == notificationEditorPreviewRevision &&
        witness.Receipt == notificationSettingsReceiptRevision &&
        witness.Load == notificationEditorLoadRevision;

    private bool OwnsNotificationEditor(long intent) =>
        !disposed && intent == notificationEditorIntentRevision &&
        (statusPresentationActor is null || statusPresentationActor.IsCurrentActor);

    private void SetNotificationEditorDraft<T>(ref T field, T value, string propertyName)
    {
        RequireNotificationSoundActor();
        var account = CaptureSelectedAccountFlight(); var accountStorage = selectedAccountStorageRevision;
        settingsNotificationRawIngressDepth = checked(settingsNotificationRawIngressDepth + 1);
        SettingsNotificationOriginalRawIngress? ingress = null;
        Exception? first = null;
        try
        {
            if (!settingsNotificationRecoveryClosed) ingress = CaptureNotificationRequestedRaw(propertyName, value);
            var intent = checked(++notificationEditorIntentRevision);
            InvalidateNotificationUnfinishedInput();
            if (settingsNotificationRecoveryClosed || EqualityComparer<T>.Default.Equals(field, value)) return;
            OnPropertyChanging(propertyName);
            if (!OwnsNotificationEditor(intent) || !OwnsSelectedAccountFlight(account) ||
                accountStorage != selectedAccountStorageRevision) return;
            field = value;
            ObserveNotificationRawStore(ingress); // actual backing store remains distinct from the earlier exact request
            // Preserve Toolkit Changed-before-PropertyChanged order and newer/equal intents.
            NotifyNotificationSettingsChanged(true);
            if (disposed || (statusPresentationActor is not null && !statusPresentationActor.IsCurrentActor) ||
                !EqualityComparer<T>.Default.Equals(field, value)) return;
            OnPropertyChanged(propertyName);
        }
        catch (Exception error) { first = error; throw; }
        finally
        {
            try { SettleNotificationRawIngress(ingress, first); }
            catch (Exception error)
            {
                settingsNotificationBookkeepingFailure ??= error; settingsNotificationNotificationDebt = true;
                if (first is null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
            }
            finally { settingsNotificationRawIngressDepth--; }
            try { if (settingsNotificationRawIngressDepth == 0 && CanPresentNotificationDraft) NotifyNotificationDraftRecovery(); }
            catch (Exception error)
            {
                settingsNotificationBookkeepingFailure ??= error; settingsNotificationNotificationDebt = true;
                if (first is null) throw;
            }
        }
    }

    private bool ProjectNotificationEditorField<T>(
        ref T field, T value, string propertyName, long owner, Func<bool> stillOwns)
    {
        if (!OwnsNotificationEditor(owner) || !stillOwns()) return false;
        if (EqualityComparer<T>.Default.Equals(field, value)) return true;
        OnPropertyChanging(propertyName);
        if (!OwnsNotificationEditor(owner) || !stillOwns()) return false;
        field = value;
        if (settingsNotificationRawProjectionDepth != 0 && settingsNotificationRawDirty)
            CaptureAcceptedNotificationUnfinishedInput();
        OnPropertyChanged(propertyName);
        return OwnsNotificationEditor(owner) && stillOwns();
    }

    public string NotificationBadgeMode
    {
        get => notificationBadgeMode;
        set => SetNotificationEditorDraft(ref notificationBadgeMode, value, nameof(NotificationBadgeMode));
    }

    public string NotificationPrivacyMode
    {
        get => notificationPrivacyMode;
        set => SetNotificationEditorDraft(ref notificationPrivacyMode, value, nameof(NotificationPrivacyMode));
    }

    public string NotificationFocusMode
    {
        get => notificationFocusMode;
        set => SetNotificationEditorDraft(ref notificationFocusMode, value, nameof(NotificationFocusMode));
    }

    public bool NotificationQuietHoursEnabled
    {
        get => notificationQuietHoursEnabled;
        set => SetNotificationEditorDraft(ref notificationQuietHoursEnabled, value, nameof(NotificationQuietHoursEnabled));
    }

    public string NotificationQuietHoursStart
    {
        get => notificationQuietHoursStart;
        set => SetNotificationEditorDraft(ref notificationQuietHoursStart, value, nameof(NotificationQuietHoursStart));
    }

    public string NotificationQuietHoursEnd
    {
        get => notificationQuietHoursEnd;
        set => SetNotificationEditorDraft(ref notificationQuietHoursEnd, value, nameof(NotificationQuietHoursEnd));
    }

    public bool NotifyPriorityPeople
    {
        get => notifyPriorityPeople;
        set => SetNotificationEditorDraft(ref notifyPriorityPeople, value, nameof(NotifyPriorityPeople));
    }

    public bool NotifyFollowUps
    {
        get => notifyFollowUps;
        set => SetNotificationEditorDraft(ref notifyFollowUps, value, nameof(NotifyFollowUps));
    }

    public bool NotifyCleanupSummaries
    {
        get => notifyCleanupSummaries;
        set => SetNotificationEditorDraft(ref notifyCleanupSummaries, value, nameof(NotifyCleanupSummaries));
    }

    public bool NotifyTransactions
    {
        get => notifyTransactions;
        set => SetNotificationEditorDraft(ref notifyTransactions, value, nameof(NotifyTransactions));
    }

    public bool NotifyNewslettersAndPromotions
    {
        get => notifyNewslettersAndPromotions;
        set => SetNotificationEditorDraft(ref notifyNewslettersAndPromotions, value, nameof(NotifyNewslettersAndPromotions));
    }

    public bool NotifyAccountHealth
    {
        get => notifyAccountHealth;
        set => SetNotificationEditorDraft(ref notifyAccountHealth, value, nameof(NotifyAccountHealth));
    }

    public bool NotifySendAndDraftFailures
    {
        get => notifySendAndDraftFailures;
        set => SetNotificationEditorDraft(ref notifySendAndDraftFailures, value, nameof(NotifySendAndDraftFailures));
    }

    public bool NotifySecurityAlerts
    {
        get => notifySecurityAlerts;
        set => SetNotificationEditorDraft(ref notifySecurityAlerts, value, nameof(NotifySecurityAlerts));
    }

    public bool NotifyDailyBrief
    {
        get => notifyDailyBrief;
        set => SetNotificationEditorDraft(ref notifyDailyBrief, value, nameof(NotifyDailyBrief));
    }

    private NotificationPreferences CaptureNotificationEditorDraft() => new(
        NotificationPreferenceService.CurrentSchemaVersion,
        NotificationBadgeMode,
        NotificationPrivacyMode,
        NotificationFocusMode,
        NotificationQuietHoursEnabled,
        NotificationQuietHoursStart,
        NotificationQuietHoursEnd,
        NotifyPriorityPeople,
        NotifyFollowUps,
        NotifyCleanupSummaries,
        NotifyTransactions,
        NotifyNewslettersAndPromotions,
        NotifyAccountHealth,
        NotifySendAndDraftFailures,
        NotifySecurityAlerts,
        NotifyDailyBrief,
        DraftNotificationSound);

    private bool ProjectNotificationEditorDraft(NotificationPreferences preferences, long owner, Func<bool> stillOwns)
    {
        if (!ProjectNotificationEditorField(ref notificationBadgeMode, preferences.BadgeMode, nameof(NotificationBadgeMode), owner, stillOwns)) return false;
        if (!ProjectNotificationEditorField(ref notificationPrivacyMode, preferences.PrivacyMode, nameof(NotificationPrivacyMode), owner, stillOwns)) return false;
        if (!ProjectNotificationEditorField(ref notificationFocusMode, preferences.FocusMode, nameof(NotificationFocusMode), owner, stillOwns)) return false;
        if (!ProjectNotificationEditorField(ref notificationQuietHoursEnabled, preferences.QuietHoursEnabled, nameof(NotificationQuietHoursEnabled), owner, stillOwns)) return false;
        if (!ProjectNotificationEditorField(ref notificationQuietHoursStart, preferences.QuietHoursStart, nameof(NotificationQuietHoursStart), owner, stillOwns)) return false;
        if (!ProjectNotificationEditorField(ref notificationQuietHoursEnd, preferences.QuietHoursEnd, nameof(NotificationQuietHoursEnd), owner, stillOwns)) return false;
        if (!ProjectNotificationEditorField(ref notifyPriorityPeople, preferences.NotifyPriorityPeople, nameof(NotifyPriorityPeople), owner, stillOwns)) return false;
        if (!ProjectNotificationEditorField(ref notifyFollowUps, preferences.NotifyFollowUps, nameof(NotifyFollowUps), owner, stillOwns)) return false;
        if (!ProjectNotificationEditorField(ref notifyCleanupSummaries, preferences.NotifyCleanupSummaries, nameof(NotifyCleanupSummaries), owner, stillOwns)) return false;
        if (!ProjectNotificationEditorField(ref notifyTransactions, preferences.NotifyTransactions, nameof(NotifyTransactions), owner, stillOwns)) return false;
        if (!ProjectNotificationEditorField(ref notifyNewslettersAndPromotions, preferences.NotifyNewslettersAndPromotions, nameof(NotifyNewslettersAndPromotions), owner, stillOwns)) return false;
        if (!ProjectNotificationEditorField(ref notifyAccountHealth, preferences.NotifyAccountHealth, nameof(NotifyAccountHealth), owner, stillOwns)) return false;
        if (!ProjectNotificationEditorField(ref notifySendAndDraftFailures, preferences.NotifySendAndDraftFailures, nameof(NotifySendAndDraftFailures), owner, stillOwns)) return false;
        if (!ProjectNotificationEditorField(ref notifySecurityAlerts, preferences.NotifySecurityAlerts, nameof(NotifySecurityAlerts), owner, stillOwns)) return false;
        if (!ProjectNotificationEditorField(ref notifyDailyBrief, preferences.NotifyDailyBrief, nameof(NotifyDailyBrief), owner, stillOwns)) return false;
        return OwnsNotificationEditor(owner) && stillOwns();
    }
}
