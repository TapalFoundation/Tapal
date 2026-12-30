using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.Input;
using Tapal.App.Services;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    [RelayCommand]
    private Task RefreshSenderSettingsAsync() =>
        ReloadSenderPreferencesAsync(CancellationToken.None);
    private long senderSettingsPaneRevision;
    private long senderSettingsReadRevision;
    private long senderSettingsMutationRevision;
    private long senderSettingsSelectionRevision;
    private long senderSettingsDraftRevision;
    private long senderSettingsVacationRevision;
    private long senderSettingsStatusRevision;
    private long cleaningAssistantPreviewIntentRevision;
    private readonly object senderSettingsOperationGate = new();
    private readonly SemaphoreSlim senderSettingsMutationEffectGate = new(1, 1);
    private Task senderSettingsOperationJoin = Task.CompletedTask;
    private Task senderSettingsReadPresentationJoin = Task.CompletedTask; // Close-only; never an admission fence.
    private Task? senderSettingsCloseJoin;
    private bool senderSettingsOperationClosed;
    private ActorResultPublicationHandoff? senderSettingsHandoff;
    private readonly SemaphoreSlim senderSettingsPublicationGate = new(1, 1);
    private volatile bool senderSettingsViewNeedsReview;
    private volatile bool senderSettingsPrivateStorageHeld;
    // Remote V5 consults this before granting automatic sender-image trust.
    // A read holds trust before any callback and only a fully authenticated,
    // current actor projection can reopen it.
    private int senderSettingsSnapshotTrustHeld = 1;
    // Remote V5 also compares this exact authenticated service intent with
    // the live service before every automatic grant. A mutation can start
    // between the VM's final read check and its trust-flag release.
    private long senderSettingsTrustedServiceIntentRevision = -1;
    private long senderSettingsProjectionOwner;

    public string CleaningAssistantPreview
    {
        get => cleaningAssistantPreview;
        set => _ = TrySetCleaningAssistantPreview(value);
    }

    private bool TrySetCleaningAssistantPreview(
        string value, Func<bool>? continuation = null)
    {
        if (continuation?.Invoke() == false) return false;
        var intent = checked(++cleaningAssistantPreviewIntentRevision);
        if (string.Equals(cleaningAssistantPreview, value, StringComparison.Ordinal)) return true;
        OnPropertyChanging(nameof(CleaningAssistantPreview));
        if (disposed || intent != cleaningAssistantPreviewIntentRevision ||
            (statusPresentationActor is not null && !statusPresentationActor.IsCurrentActor) ||
            continuation?.Invoke() == false) return false;
        cleaningAssistantPreview = value;
        if (!disposed && string.Equals(cleaningAssistantPreview, value, StringComparison.Ordinal) &&
            continuation?.Invoke() != false)
            OnPropertyChanged(nameof(CleaningAssistantPreview));
        return continuation?.Invoke() != false;
    }

    // Public setters reserve a user-intent ticket even for an equal choice. A
    // nested choice during PropertyChanging therefore owns the eventual store.
    private void SetSenderSetting<T>(ref T field, T value, string propertyName,
        ref long intentRevision, Action<T>? changed = null)
    {
        var raw = IsSenderRawProperty(propertyName);
        var account = raw ? CaptureSelectedAccountFlight() : default;
        var accountStorage = selectedAccountStorageRevision;
        if (raw) settingsSenderRawIngressDepth = checked(settingsSenderRawIngressDepth + 1);
        try
        {
            var intent = checked(++intentRevision);
            InvalidateSettingsSenderIntent(propertyName);
            if (settingsSenderRecoveryClosed && raw) return;
            if (EqualityComparer<T>.Default.Equals(field, value)) return;
            OnPropertyChanging(propertyName);
            if (disposed || intent != intentRevision ||
                (statusPresentationActor is not null && !statusPresentationActor.IsCurrentActor) ||
                raw && (!OwnsSelectedAccountFlight(account) || accountStorage != selectedAccountStorageRevision)) return;
            field = value;
            CaptureAcceptedSettingsSenderRaw(propertyName);
            changed?.Invoke(value);
            if (!disposed && (statusPresentationActor is null || statusPresentationActor.IsCurrentActor) &&
                EqualityComparer<T>.Default.Equals(field, value))
                OnPropertyChanged(propertyName);
            if (raw) NotifySettingsSenderRecovery();
        }
        finally { if (raw) settingsSenderRawIngressDepth--; }
    }

    private bool ProjectSenderSetting<T>(ref T field, T value, string propertyName,
        long intent, Func<bool> owns, Func<long> currentIntent,
        Action<T>? changed = null, bool notify = true)
    {
        if (!owns() || currentIntent() != intent) return false;
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            // A previous projection may have stored this value before an
            // observer faulted. The next authenticated refresh must repay
            // that field's notification before clearing the review hold.
            if (notify && senderSettingsViewNeedsReview)
                OnPropertyChanged(propertyName);
            return owns() && currentIntent() == intent;
        }
        OnPropertyChanging(propertyName);
        if (!owns() || currentIntent() != intent) return false;
        field = value;
        changed?.Invoke(value);
        // A newer equal choice does not emit its own field event. Announce the
        // stored value if it remains current; derived work still needs owns().
        if (notify && !disposed && (statusPresentationActor is null || statusPresentationActor.IsCurrentActor) &&
            EqualityComparer<T>.Default.Equals(field, value))
            OnPropertyChanged(propertyName);
        return owns() && currentIntent() == intent;
    }

    public SenderPreferenceViewModel? SelectedSenderPreference
    {
        get => selectedSenderPreference;
        set => SetSenderSetting(ref selectedSenderPreference, value,
            nameof(SelectedSenderPreference), ref senderSettingsSelectionRevision,
            OnSelectedSenderPreferenceChanged);
    }
    public SenderPreferenceKind SelectedSenderPreferenceKind
    {
        get => selectedSenderPreferenceKind;
        set => SetSenderSetting(ref selectedSenderPreferenceKind, value,
            nameof(SelectedSenderPreferenceKind), ref senderSettingsDraftRevision,
            OnSelectedSenderPreferenceKindChanged);
    }
    public string SenderPreferenceEmail
    {
        get => senderPreferenceEmail;
        set => SetSenderSetting(ref senderPreferenceEmail, value,
            nameof(SenderPreferenceEmail), ref senderSettingsDraftRevision,
            OnSenderPreferenceEmailChanged);
    }
    public string SenderPreferenceNote
    {
        get => senderPreferenceNote;
        set => SetSenderSetting(ref senderPreferenceNote, value,
            nameof(SenderPreferenceNote), ref senderSettingsDraftRevision,
            OnSenderPreferenceNoteChanged);
    }
    public string SenderPreferenceStatus
    {
        get => senderSettingsPrivateStorageHeld
            ? "Private sender preferences could not be authenticated. The original file was retained; automatic image trust is held."
            : senderSettingsViewNeedsReview || Volatile.Read(ref senderSettingsProjectionOwner) != 0
            ? "Saved sender choices need a fresh view before another change."
            : senderPreferenceStatus;
        set => SetSenderSetting(ref senderPreferenceStatus, value,
            nameof(SenderPreferenceStatus), ref senderSettingsStatusRevision);
    }
    public SenderNotificationPreferenceViewModel? SelectedSenderNotificationPreference
    {
        get => selectedSenderNotificationPreference;
        set => SetSenderSetting(ref selectedSenderNotificationPreference, value,
            nameof(SelectedSenderNotificationPreference), ref senderSettingsSelectionRevision,
            OnSelectedSenderNotificationPreferenceChanged);
    }
    public string SelectedSenderNotificationMode
    {
        get => selectedSenderNotificationMode;
        set => SetSenderSetting(ref selectedSenderNotificationMode, value,
            nameof(SelectedSenderNotificationMode), ref senderSettingsDraftRevision,
            OnSelectedSenderNotificationModeChanged);
    }
    public string SenderNotificationEmail
    {
        get => senderNotificationEmail;
        set => SetSenderSetting(ref senderNotificationEmail, value,
            nameof(SenderNotificationEmail), ref senderSettingsDraftRevision,
            OnSenderNotificationEmailChanged);
    }
    public string SenderNotificationNote
    {
        get => senderNotificationNote;
        set => SetSenderSetting(ref senderNotificationNote, value,
            nameof(SenderNotificationNote), ref senderSettingsDraftRevision,
            OnSenderNotificationNoteChanged);
    }
    public string SenderNotificationStatus
    {
        get => senderSettingsPrivateStorageHeld
            ? "Sender interruptions are held until private storage is restored."
            : senderSettingsViewNeedsReview || Volatile.Read(ref senderSettingsProjectionOwner) != 0
            ? "Saved sender interruptions need a fresh view before another change."
            : senderNotificationStatus;
        set => SetSenderSetting(ref senderNotificationStatus, value,
            nameof(SenderNotificationStatus), ref senderSettingsStatusRevision);
    }
    public string SelectedSenderTrustStatus
    {
        get => senderSettingsPrivateStorageHeld
            ? "Sender trust is held until private storage is restored."
            : senderSettingsViewNeedsReview || Volatile.Read(ref senderSettingsProjectionOwner) != 0
            ? "Sender trust view needs a refresh before relying on this selection."
            : selectedSenderTrustStatus;
        set => SetSenderSetting(ref selectedSenderTrustStatus, value,
            nameof(SelectedSenderTrustStatus), ref senderSettingsStatusRevision);
    }
    public bool VacationReplyEnabled
    {
        get => vacationReplyEnabled;
        set => SetSenderSetting(ref vacationReplyEnabled, value,
            nameof(VacationReplyEnabled), ref senderSettingsVacationRevision,
            OnVacationReplyEnabledChanged);
    }
    public string VacationReplySubject
    {
        get => vacationReplySubject;
        set => SetSenderSetting(ref vacationReplySubject, value,
            nameof(VacationReplySubject), ref senderSettingsVacationRevision);
    }
    public string VacationReplyBody
    {
        get => vacationReplyBody;
        set => SetSenderSetting(ref vacationReplyBody, value,
            nameof(VacationReplyBody), ref senderSettingsVacationRevision);
    }
    public string VacationReplyStart
    {
        get => vacationReplyStart;
        set => SetSenderSetting(ref vacationReplyStart, value,
            nameof(VacationReplyStart), ref senderSettingsVacationRevision);
    }
    public string VacationReplyEnd
    {
        get => vacationReplyEnd;
        set => SetSenderSetting(ref vacationReplyEnd, value,
            nameof(VacationReplyEnd), ref senderSettingsVacationRevision);
    }
    public string VacationReplyStatus
    {
        get => senderSettingsPrivateStorageHeld
            ? "Vacation reply settings are held until private storage is restored."
            : senderSettingsViewNeedsReview || Volatile.Read(ref senderSettingsProjectionOwner) != 0
            ? "Vacation reply view needs a refresh; the saved file was retained."
            : vacationReplyStatus;
        set => SetSenderSetting(ref vacationReplyStatus, value,
            nameof(VacationReplyStatus), ref senderSettingsStatusRevision,
            OnVacationReplyStatusChanged);
    }

    private void MarkSenderSettingsViewForReview(long? readOwner = null,
        long? mutationOwner = null, bool preserveLaterAuthenticatedRead = false,
        Func<bool>? continuation = null)
    {
        long notificationRead, notificationMutation, notificationPane, notificationServiceIntent;
        lock (senderSettingsOperationGate)
        {
            if (readOwner is not null && readOwner.Value != senderSettingsReadRevision)
                return;
            if (mutationOwner is not null && mutationOwner.Value != senderSettingsMutationRevision)
                return;
            // A later authenticated read that observed this mutation's final
            // service intent settles the source snapshot, even if an older
            // mutation result/failure callback resumes afterward. Keep the
            // user's write-outcome copy separate from automatic trust custody.
            if (preserveLaterAuthenticatedRead && !senderSettingsViewNeedsReview &&
                !senderSettingsPrivateStorageHeld &&
                Volatile.Read(ref senderSettingsSnapshotTrustHeld) == 0 &&
                Volatile.Read(ref senderSettingsTrustedServiceIntentRevision) ==
                    senderPreferenceService.MutationIntentRevision &&
                senderPreferenceService.PendingMutationCount == 0)
                return;
            notificationRead = senderSettingsReadRevision;
            notificationMutation = senderSettingsMutationRevision;
            notificationPane = senderSettingsPaneRevision;
            notificationServiceIntent = senderPreferenceService.MutationIntentRevision;
            senderSettingsViewNeedsReview = true;
            Volatile.Write(ref senderSettingsTrustedServiceIntentRevision, -1);
            Volatile.Write(ref senderSettingsSnapshotTrustHeld, 1);
        }
        bool OwnsHold() =>
            notificationRead == Volatile.Read(ref senderSettingsReadRevision) &&
            notificationMutation == Volatile.Read(ref senderSettingsMutationRevision) &&
            notificationServiceIntent == senderPreferenceService.MutationIntentRevision;
        bool OwnsNotification() => OwnsHold() && !disposed &&
            (statusPresentationActor is null || statusPresentationActor.IsCurrentActor) &&
            notificationPane == senderSettingsPaneRevision && continuation?.Invoke() != false;
        RevokeCurrentAutomaticRemoteImagesForSenderSettings();
        if (!OwnsNotification()) return;
        foreach (var property in new[]
        {
            nameof(SenderPreferenceStatus), nameof(SenderNotificationStatus),
            nameof(SelectedSenderTrustStatus), nameof(VacationReplyStatus)
        })
        {
            if (!OwnsNotification()) return;
            try { OnPropertyChanged(property); }
            catch (Exception) { /* The getter retains the fail-closed copy. */ }
            if (!OwnsNotification()) return;
        }
    }

    private async Task HoldSenderSettingsViewAsync(long? readOwner = null,
        long? mutationOwner = null, bool preserveLaterAuthenticatedRead = false)
    {
        MarkSenderSettingsViewForReview(readOwner, mutationOwner, preserveLaterAuthenticatedRead);
        if (statusPresentationActor is null || statusPresentationActor.IsCurrentActor)
            return;
        _ = await PublishSenderSettingsOnActorAsync(
            () => MarkSenderSettingsViewForReview(
                readOwner, mutationOwner, preserveLaterAuthenticatedRead));
    }

    private bool ClearSenderSettingsViewReview(long readOwner, Func<bool>? continuation = null)
    {
        bool Owns() => !disposed &&
            (statusPresentationActor is null || statusPresentationActor.IsCurrentActor) &&
            readOwner == Volatile.Read(ref senderSettingsReadRevision) &&
            continuation?.Invoke() != false;
        if (!Owns()) return false;
        lock (senderSettingsOperationGate)
        {
            if (!Owns()) return false;
            if (!senderSettingsViewNeedsReview) return true;
            senderSettingsViewNeedsReview = false;
            senderSettingsPrivateStorageHeld = false;
        }
        Exception? notificationError = null;
        foreach (var property in new[]
        {
            nameof(SenderPreferenceStatus), nameof(SenderNotificationStatus),
            nameof(SelectedSenderTrustStatus), nameof(VacationReplyStatus)
        })
        {
            if (!Owns()) break;
            try { OnPropertyChanged(property); }
            catch (Exception error) { notificationError ??= error; }
            if (!Owns()) break;
        }
        if (notificationError is not null)
        {
            try { MarkSenderSettingsViewForReview(readOwner, continuation: continuation); }
            catch (Exception) { /* Preserve the first status notification failure. */ }
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(notificationError).Throw();
        }
        return Owns();
    }

    private readonly record struct SenderSettingsReadOwner(
        long Read, long Mutation, long Pane, long Selection, long Draft,
        long Vacation, long Status, string? PreviousSender, string? PreviousNotification);

    private SenderSettingsReadOwner CaptureSenderSettingsReadOwner(long admittedRead) => new(
        admittedRead, senderSettingsMutationRevision,
        senderSettingsPaneRevision, senderSettingsSelectionRevision,
        senderSettingsDraftRevision, senderSettingsVacationRevision,
        senderSettingsStatusRevision,
        SelectedSenderPreference?.EmailAddress, SelectedSenderNotificationPreference?.EmailAddress);

    private readonly record struct SenderSettingsMutationOwner(
        long Mutation, long Pane, long Selection, long Draft, long Vacation, SettingsSenderOriginalAction? UnfinishedAction = null);

    private bool HasExactSenderHeadlessHost =>
        statusPresentationActor?.IsHeadless != true ||
        (mcpHeadlessHost is not null &&
            ReferenceEquals(mcpHeadlessHost.Binding, statusPresentationActor));

    private Task StartSenderSettingsMutationAsync(
        Func<SenderSettingsMutationOwner, Task> operation,
        bool allowDuringViewHold = false, bool requiresLiveView = false,
        SettingsSenderSubmissionKind? unfinishedKind = null) =>
        StartSenderSettingsMutationAsync(async owner =>
        {
            await operation(owner);
            return true;
        }, false, allowDuringViewHold, requiresLiveView, unfinishedKind);

    private Task<T> StartSenderSettingsMutationAsync<T>(
        Func<SenderSettingsMutationOwner, Task<T>> operation, T held,
        bool allowDuringViewHold = false, bool requiresLiveView = false,
        SettingsSenderSubmissionKind? unfinishedKind = null)
    {
        if (statusPresentationActor is { IsHeadless: true } headless &&
            !HasExactSenderHeadlessHost)
        {
            if (headless.IsCurrentActor)
            {
                try { StatusText = "Sender settings need a bound headless actor host"; }
                catch (Exception) { /* The admission remains refused. */ }
            }
            return Task.FromResult(held);
        }
        if (requiresLiveView && statusPresentationActor?.IsHeadless == true)
        {
            if (statusPresentationActor.IsCurrentActor)
            {
                try { StatusText = "This sender action requires the live Tapal view"; }
                catch (Exception) { /* The admission remains refused. */ }
            }
            return Task.FromResult(held);
        }
        if (disposed || (unfinishedKind is not null && (settingsSenderRecoveryBusy ||
            settingsSenderRecoveryFailure is not null || settingsSenderRecoveryClosed)) ||
            Volatile.Read(ref senderSettingsProjectionOwner) != 0 ||
            (senderSettingsViewNeedsReview && !allowDuringViewHold) ||
            (statusPresentationActor is not null && !statusPresentationActor.IsCurrentActor) ||
            !HasExactSenderHeadlessHost)
            return Task.FromResult(held);
        SenderSettingsMutationOwner owner = default;
        TaskCompletionSource<bool>? settlement = null;
        var busy = false;
        lock (senderSettingsOperationGate)
        {
            if (senderSettingsOperationClosed || disposed) return Task.FromResult(held);
            busy = !senderSettingsMutationEffectGate.Wait(0);
            if (!busy)
            {
                try
                {
                    if (senderSettingsHandoff is null)
                    {
                        if (statusPresentationActor is { IsHeadless: false } live && live.IsCurrentActor)
                            senderSettingsHandoff = ActorResultPublicationHandoff.ForCurrentLiveActor(live);
                    else if (statusPresentationActor?.IsHeadless == true &&
                        HasExactSenderHeadlessHost && mcpHeadlessHost is not null)
                            senderSettingsHandoff = ActorResultPublicationHandoff.ForHeadlessHost(mcpHeadlessHost);
                    }
                    owner = new SenderSettingsMutationOwner(
                        Interlocked.Increment(ref senderSettingsMutationRevision), senderSettingsPaneRevision,
                        senderSettingsSelectionRevision, senderSettingsDraftRevision,
                        senderSettingsVacationRevision, CaptureSettingsSenderAction(unfinishedKind));
                    if (owner.UnfinishedAction is { } action) action.Mutation = owner.Mutation;
                    settlement = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    senderSettingsOperationJoin = senderSettingsOperationJoin.IsCompleted
                        ? settlement.Task : Task.WhenAll(senderSettingsOperationJoin, settlement.Task);
                }
                catch (Exception actual)
                {
                    owner.UnfinishedAction?.OriginalTaskBinding.TrySetException(actual);
                    settlement?.TrySetResult(true);
                    senderSettingsMutationEffectGate.Release();
                    throw;
                }
            }
        }
        if (busy)
        {
            // This admission has no effect and does not supersede the already
            // running write. The first command still owns its saved receipt.
            try { StatusText = "A sender change is still being saved; try again when it finishes"; }
            catch (Exception) { /* Refusal remains effect-free. */ }
            return Task.FromResult(held);
        }
        var producerEntered = false;
        Task<T> actualTask;
        try { actualTask = RunAsync(); }
        catch (Exception actual)
        {
            owner.UnfinishedAction?.OriginalTaskBinding.TrySetException(actual);
            settlement!.TrySetResult(true);
            if (!producerEntered) senderSettingsMutationEffectGate.Release();
            throw;
        }
        owner.UnfinishedAction?.OriginalTaskBinding.TrySetResult(actualTask);
        if (owner.UnfinishedAction is { Frame: { } frame } original)
        {
            RetainSettingsSenderOriginalFact(original, actualTask);
            try { original.Session.RetainActionTask(frame, actualTask); }
            catch (Exception error) { original.ReportingFailure ??= error; settingsSenderRecoveryFailure ??= error; }
        }
        return actualTask;
        async Task<T> RunAsync()
        {
            producerEntered = true;
            try
            {
                var returned = await operation(owner);
                if (owner.UnfinishedAction is { KnownNoEffectRefusal: true, Frame.OriginalReturnObserved: false })
                    RecordSettingsSenderActionReturn(owner, returned);
                return returned;
            }
            catch (Exception error)
            { RecordSettingsSenderActionFailure(owner, owner.UnfinishedAction ?? (object)this, error); throw; }
            finally
            {
                try { senderSettingsMutationEffectGate.Release(); }
                finally { settlement!.TrySetResult(true); }
            }
        }
    }

    private bool OwnsSenderSettingsMutation(SenderSettingsMutationOwner owner) =>
        !disposed && (statusPresentationActor is null || statusPresentationActor.IsCurrentActor) &&
        owner.Mutation == senderSettingsMutationRevision &&
        owner.Pane == senderSettingsPaneRevision &&
        owner.Selection == senderSettingsSelectionRevision &&
        owner.Draft == senderSettingsDraftRevision &&
        owner.Vacation == senderSettingsVacationRevision;

    private bool TryPublishSenderPreferenceStatus(
        SenderSettingsMutationOwner owner, string copy)
    {
        var ticket = senderSettingsStatusRevision;
        return ProjectSenderSetting(ref senderPreferenceStatus, copy,
            nameof(SenderPreferenceStatus), ticket,
            () => OwnsSenderSettingsMutation(owner), () => senderSettingsStatusRevision);
    }

    private bool TryPublishSenderNotificationStatus(
        SenderSettingsMutationOwner owner, string copy)
    {
        var ticket = senderSettingsStatusRevision;
        return ProjectSenderSetting(ref senderNotificationStatus, copy,
            nameof(SenderNotificationStatus), ticket,
            () => OwnsSenderSettingsMutation(owner), () => senderSettingsStatusRevision);
    }

    private bool TryPublishSelectedSenderTrustStatus(
        SenderSettingsMutationOwner owner, string copy)
    {
        var ticket = senderSettingsStatusRevision;
        return ProjectSenderSetting(ref selectedSenderTrustStatus, copy,
            nameof(SelectedSenderTrustStatus), ticket,
            () => OwnsSenderSettingsMutation(owner), () => senderSettingsStatusRevision);
    }

    private bool TryPublishVacationReplyStatus(
        SenderSettingsMutationOwner owner, string copy)
    {
        var ticket = senderSettingsStatusRevision;
        return ProjectSenderSetting(ref vacationReplyStatus, copy,
            nameof(VacationReplyStatus), ticket,
            () => OwnsSenderSettingsMutation(owner), () => senderSettingsStatusRevision,
            OnVacationReplyStatusChanged);
    }

    private bool TryPublishSenderHeadline(
        SenderSettingsMutationOwner owner, string copy)
    {
        if (!OwnsSenderSettingsMutation(owner)) return false;
        var priorAssignment = Interlocked.Read(ref forwardStatusAssignmentVersion);
        if (!OwnsSenderSettingsMutation(owner) ||
            Interlocked.Read(ref forwardStatusAssignmentVersion) != priorAssignment) return false;
        return SetStatusText(copy, assignment =>
            assignment == priorAssignment + 1 && OwnsSenderSettingsMutation(owner));
    }

    private bool TryPublishCleaningSenderPreview(
        SenderSettingsMutationOwner owner, CleaningGroupViewModel group,
        long groupSelection, string copy)
    {
        bool Owns() => OwnsSenderSettingsMutation(owner) &&
            ReferenceEquals(group, SelectedCleaningGroup) &&
            groupSelection == cleaningRuleSelectionRevision;
        if (!Owns()) return false;
        var intent = cleaningAssistantPreviewIntentRevision;
        if (string.Equals(cleaningAssistantPreview, copy, StringComparison.Ordinal)) return true;
        OnPropertyChanging(nameof(CleaningAssistantPreview));
        if (!Owns() || intent != cleaningAssistantPreviewIntentRevision) return false;
        cleaningAssistantPreview = copy;
        if (Owns() && string.Equals(cleaningAssistantPreview, copy, StringComparison.Ordinal))
            OnPropertyChanged(nameof(CleaningAssistantPreview));
        return Owns() && intent == cleaningAssistantPreviewIntentRevision;
    }

    private bool TrySelectSavedSenderPreference(
        SenderSettingsMutationOwner owner, string email)
    {
        if (!OwnsSenderSettingsMutation(owner) || settingsSenderRawDirty) return false;
        var row = SenderPreferences.FirstOrDefault(item =>
            string.Equals(item.EmailAddress, email, StringComparison.OrdinalIgnoreCase));
        if (row is null) return false;
        var selectionChanged = !ReferenceEquals(selectedSenderPreference, row);
        if (!ProjectSenderSetting(ref selectedSenderPreference, row,
                nameof(SelectedSenderPreference), owner.Selection,
                () => OwnsSenderSettingsMutation(owner), () => senderSettingsSelectionRevision,
                notify: false) ||
            !ProjectSenderSetting(ref senderPreferenceEmail, row.EmailAddress,
                nameof(SenderPreferenceEmail), owner.Draft,
                () => OwnsSenderSettingsMutation(owner), () => senderSettingsDraftRevision) ||
            !ProjectSenderSetting(ref senderPreferenceNote, row.Note,
                nameof(SenderPreferenceNote), owner.Draft,
                () => OwnsSenderSettingsMutation(owner), () => senderSettingsDraftRevision))
            return false;
        if (Enum.TryParse<SenderPreferenceKind>(row.Kind, out var kind) &&
            !ProjectSenderSetting(ref selectedSenderPreferenceKind, kind,
                nameof(SelectedSenderPreferenceKind), owner.Draft,
                () => OwnsSenderSettingsMutation(owner), () => senderSettingsDraftRevision,
                OnSelectedSenderPreferenceKindChanged)) return false;
        if (selectionChanged && OwnsSenderSettingsMutation(owner) &&
            ReferenceEquals(selectedSenderPreference, row))
            OnPropertyChanged(nameof(SelectedSenderPreference));
        if (OwnsSenderSettingsMutation(owner)) NotifyMailSafetyChanged();
        return OwnsSenderSettingsMutation(owner);
    }

    private bool TrySelectSavedSenderNotificationPreference(
        SenderSettingsMutationOwner owner, string email)
    {
        if (!OwnsSenderSettingsMutation(owner) || settingsSenderRawDirty) return false;
        var row = SenderNotificationPreferences.FirstOrDefault(item =>
            string.Equals(item.EmailAddress, email, StringComparison.OrdinalIgnoreCase));
        if (row is null) return false;
        var selectionChanged = !ReferenceEquals(selectedSenderNotificationPreference, row);
        if (!ProjectSenderSetting(ref selectedSenderNotificationPreference, row,
                nameof(SelectedSenderNotificationPreference), owner.Selection,
                () => OwnsSenderSettingsMutation(owner), () => senderSettingsSelectionRevision,
                notify: false) ||
            !ProjectSenderSetting(ref senderNotificationEmail, row.EmailAddress,
                nameof(SenderNotificationEmail), owner.Draft,
                () => OwnsSenderSettingsMutation(owner), () => senderSettingsDraftRevision) ||
            !ProjectSenderSetting(ref senderNotificationNote, row.Note,
                nameof(SenderNotificationNote), owner.Draft,
                () => OwnsSenderSettingsMutation(owner), () => senderSettingsDraftRevision) ||
            !ProjectSenderSetting(ref selectedSenderNotificationMode, row.Mode,
                nameof(SelectedSenderNotificationMode), owner.Draft,
                () => OwnsSenderSettingsMutation(owner), () => senderSettingsDraftRevision,
                OnSelectedSenderNotificationModeChanged)) return false;
        if (selectionChanged && OwnsSenderSettingsMutation(owner) &&
            ReferenceEquals(selectedSenderNotificationPreference, row))
            OnPropertyChanged(nameof(SelectedSenderNotificationPreference));
        if (OwnsSenderSettingsMutation(owner)) NotifyMailSafetyChanged();
        return OwnsSenderSettingsMutation(owner);
    }

    private async Task<bool> PublishSenderSettingsMutationResultAsync(
        SenderSettingsMutationOwner owner, bool loaded, Action publish)
    {
        var applied = false;
        var turn = await PublishSenderSettingsOnActorAsync(() =>
        {
            publish();
            // A successful result may intentionally select its saved row,
            // advancing the selection/draft tickets. Only a later operation
            // or pane incarnation invalidates the acknowledged presentation.
            applied = loaded && !disposed && owner.Mutation == senderSettingsMutationRevision &&
                owner.Pane == senderSettingsPaneRevision && !senderSettingsViewNeedsReview;
        });
        if ((!turn || !applied) && owner.Mutation == senderSettingsMutationRevision)
            await HoldSenderSettingsViewAsync(mutationOwner: owner.Mutation,
                preserveLaterAuthenticatedRead: true);
        return turn && applied;
    }

    private async Task HoldSenderPreferenceMutationAsync(
        SenderSettingsMutationOwner owner, Exception error, string attemptedAction)
    {
        _ = attemptedAction;
        // A write exception does not prove whether encrypted file replacement
        // reached durable storage. Keep the source bytes and require a fresh
        // authenticated read before any further sender edit is described as
        // current. This is independent of the now-stale UI command's ticket.
        if (owner.Mutation == Volatile.Read(ref senderSettingsMutationRevision))
            await HoldSenderSettingsViewAsync(mutationOwner: owner.Mutation,
                preserveLaterAuthenticatedRead: true);
        await PublishSenderSettingsOnActorAsync(() =>
        {
            AddAudit("TAPAL", "Sender preference outcome needs review", error.GetType().Name);
            if (!OwnsSenderSettingsMutation(owner)) return;
            StatusText = "Sender choice outcome needs review";
        });
    }

    private Task<bool> PublishSenderValidationFailureAsync(
        SenderSettingsMutationOwner owner, string copy, bool interruption)
    {
        return PublishSenderSettingsOnActorAsync(() =>
        {
            if (!OwnsSenderSettingsMutation(owner)) return;
            var statusIntent = senderSettingsStatusRevision;
            _ = interruption
                ? ProjectSenderSetting(ref senderNotificationStatus, copy,
                    nameof(SenderNotificationStatus), statusIntent,
                    () => OwnsSenderSettingsMutation(owner), () => senderSettingsStatusRevision)
                : ProjectSenderSetting(ref senderPreferenceStatus, copy,
                    nameof(SenderPreferenceStatus), statusIntent,
                    () => OwnsSenderSettingsMutation(owner), () => senderSettingsStatusRevision);
        });
    }

    private bool OwnsSenderSettingsRead(SenderSettingsReadOwner owner,
        SenderPreferenceService.ReadSnapshot snapshot) =>
        !disposed && (statusPresentationActor is null || statusPresentationActor.IsCurrentActor) &&
        owner.Read == Volatile.Read(ref senderSettingsReadRevision) &&
        owner.Mutation == senderSettingsMutationRevision &&
        !snapshot.MutationWasPending && senderPreferenceService.PendingMutationCount == 0 &&
        snapshot.MutationIntentRevision == senderPreferenceService.MutationIntentRevision &&
        snapshot.CommittedRevision == senderPreferenceService.CommittedRevision;

    private Task<bool> TrackSenderSettingsRead(Func<Task<bool>> operation, long admittedRead)
    {
        TaskCompletionSource<bool> settlement;
        TaskCompletionSource<Task<bool>>? originalBinding = null;
        lock (senderSettingsOperationGate)
        {
            if (senderSettingsOperationClosed || disposed) return Task.FromResult(false);
            if (senderSettingsHandoff is null)
            {
                if (statusPresentationActor is { IsHeadless: false } live && live.IsCurrentActor)
                    senderSettingsHandoff = ActorResultPublicationHandoff.ForCurrentLiveActor(live);
                else if (statusPresentationActor?.IsHeadless == true &&
                    HasExactSenderHeadlessHost && mcpHeadlessHost is not null)
                    senderSettingsHandoff = ActorResultPublicationHandoff.ForHeadlessHost(mcpHeadlessHost);
            }
            settlement = new(TaskCreationOptions.RunContinuationsAsynchronously);
            senderSettingsOperationJoin = senderSettingsOperationJoin.IsCompleted
                ? settlement.Task : Task.WhenAll(senderSettingsOperationJoin, settlement.Task);
            try
            {
                if (statusPresentationActor is { IsHeadless: false } actor)
                {
                    originalBinding = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    // Retained before producer entry, including a synchronous
                    // read or Close between admission and actual-Task binding.
                    senderSettingsReadPresentationJoin = CompleteSenderSettingsReadPresentationAsync(
                        originalBinding.Task, senderSettingsOperationJoin,
                        senderSettingsReadPresentationJoin.IsCompletedSuccessfully
                            ? Task.CompletedTask : senderSettingsReadPresentationJoin,
                        admittedRead, actor);
                }
            }
            catch (Exception actual)
            {
                settlement.TrySetResult(true);
                originalBinding?.TrySetException(actual);
                throw;
            }
        }
        Task<bool> actualTask;
        try { actualTask = RunAsync(); }
        catch (Exception actual)
        {
            settlement.TrySetResult(true);
            originalBinding?.TrySetException(actual);
            throw;
        }
        originalBinding?.TrySetResult(actualTask);
        return actualTask; // Local Save may await this; it never awaits presentation.
        async Task<bool> RunAsync()
        {
            try { return await operation(); }
            finally { settlement.TrySetResult(true); }
        }
    }

    private async Task CompleteSenderSettingsReadPresentationAsync(
        Task<Task<bool>> originalBinding, Task registeredBusiness, Task previousPresentation,
        long admittedRead, StatusPresentationActorBinding actor)
    {
        Exception? failure = null;
        try
        {
            try { var original = await originalBinding; await original; }
            catch (Exception actual) { failure = actual; }
            // An enclosing local Save can be in this tail and can await Reload.
            // Only this close-owned helper waits for it, never Reload itself.
            await registeredBusiness;
            while (true)
            {
                Task currentBusiness;
                long currentMutation;
                lock (senderSettingsOperationGate)
                {
                    if (!OwnsRead()) break;
                    currentBusiness = senderSettingsOperationJoin;
                    currentMutation = senderSettingsMutationRevision;
                }
                await currentBusiness;
                var retryCurrentRegistration = false;
                Task? pendingOriginalTask = null;
                var notificationsReturned = false;
                Exception? callbackFailure = null;
                bool CurrentCut()
                {
                    lock (senderSettingsOperationGate)
                        return OwnsRead() && actor.IsCurrentActor &&
                            ReferenceEquals(currentBusiness, senderSettingsOperationJoin) &&
                            currentBusiness.IsCompleted && currentMutation == senderSettingsMutationRevision;
                }
                bool RegistrationChanged()
                {
                    lock (senderSettingsOperationGate)
                        return OwnsRead() && (!ReferenceEquals(currentBusiness, senderSettingsOperationJoin) ||
                            currentMutation != senderSettingsMutationRevision);
                }
                var published = await PublishSenderSettingsOnActorAsync(() =>
                {
                    if (!CurrentCut()) { retryCurrentRegistration = RegistrationChanged(); return; }
                    try
                    {
                        // A registration settles inside its producer's finally.
                        // Join the SAME actual original Task as well, including
                        // the synchronous admission-to-binding window.
                        for (var index = 0; index < settingsSenderActions.Count; index++)
                        {
                            var action = settingsSenderActions[index];
                            if (!ReferenceEquals(action.Session, settingsSenderRecovery)) continue;
                            var binding = action.OriginalTaskBinding.Task;
                            if (!binding.IsCompleted) { pendingOriginalTask = binding; return; }
                            if (binding.IsCompletedSuccessfully && !binding.Result.IsCompleted)
                            { pendingOriginalTask = binding.Result; return; }
                        }
                        // Fresh eligibility notifications only: no old read,
                        // provider settings, review or permission projection.
                        NotifyNativeVacation(CurrentCut);
                        notificationsReturned = CurrentCut();
                        retryCurrentRegistration = !notificationsReturned && RegistrationChanged();
                    }
                    catch (Exception actual)
                    {
                        callbackFailure = actual; // Before the publisher's catch.
                        throw;
                    }
                });
                if (callbackFailure is not null)
                {
                    RetainNotificationDebt(callbackFailure);
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(callbackFailure).Throw();
                }
                if (pendingOriginalTask is not null)
                {
                    try { await pendingOriginalTask; }
                    catch (Exception) { /* Original action retains its own failure; no new read/provider outcome. */ }
                    continue;
                }
                if (retryCurrentRegistration || RegistrationChanged()) continue;
                if (!published || !notificationsReturned)
                    RetainNotificationDebt(null); // False does not identify a cause.
                break;
            }
        }
        catch (Exception actual)
        { failure = failure is null ? actual : new AggregateException(failure, actual); }
        // The original prior helper remains attributed to its own read. A
        // later completion cannot drop its failure or leave its Task unjoined.
        try { await previousPresentation; }
        catch (Exception prior)
        { failure = failure is null ? prior : new AggregateException(prior, failure); }
        if (failure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();

        bool OwnsRead() => !disposed && !Volatile.Read(ref startupShutdownRequested) &&
            !Volatile.Read(ref backgroundOwnedWorkClosed) && !mailContentActorHandoffUnavailable &&
            !senderSettingsOperationClosed && !settingsSenderRecoveryClosed &&
            ReferenceEquals(actor, statusPresentationActor) && admittedRead == senderSettingsReadRevision;
        void RetainNotificationDebt(Exception? actual)
        {
            lock (senderSettingsOperationGate)
            {
                if (!OwnsRead()) return; // Close/new read/actor replacement is benign.
                settingsSenderRecoveryNotificationDebt = true;
                if (actual is not null) settingsSenderRecoveryFailure ??= actual;
            }
        }
    }

    private Task CloseSenderSettingsOwnership()
    {
        Task close;
        lock (senderSettingsOperationGate)
        {
            if (senderSettingsCloseJoin is null)
            {
                senderSettingsOperationClosed = true;
                Interlocked.Increment(ref senderSettingsReadRevision);
                Volatile.Write(ref senderSettingsTrustedServiceIntentRevision, -1);
                Volatile.Write(ref senderSettingsSnapshotTrustHeld, 1);
                Task handoff = senderSettingsHandoff?.Completion ?? Task.CompletedTask;
                try { handoff = senderSettingsHandoff?.CloseAdmission() ?? handoff; }
                catch (Exception error) when (error is not OutOfMemoryException)
                { handoff = Task.WhenAll(handoff, Task.FromException(error)); }
                Task recovery;
                try { recovery = CloseSettingsSenderRecoveryOwnership(); }
                catch (Exception error) { recovery = Task.FromException(error); }
                senderSettingsCloseJoin = Task.WhenAll(senderSettingsOperationJoin, handoff, recovery,
                    senderSettingsReadPresentationJoin, JoinOriginalNativeVacationActionsAsync(senderSettingsOperationJoin));
            }
            close = senderSettingsCloseJoin!;
        }
        RevokeCurrentAutomaticRemoteImagesForSenderSettings();
        return close;
    }

    private async Task<bool> PublishSenderSettingsOnActorAsync(Action action)
    {
        if (disposed || !HasExactSenderHeadlessHost) return false;
        var handoff = senderSettingsHandoff;
        if (handoff is null)
        {
            if (statusPresentationActor?.IsHeadless == true) return false;
            if (statusPresentationActor is null && global::Avalonia.Application.Current is null)
            {
                try { action(); return !disposed; }
                catch (Exception) { return false; }
            }
            try { await PublishNotificationSoundOnActorAsync(action); return !disposed; }
            catch (Exception) { return false; }
        }
        await senderSettingsPublicationGate.WaitAsync();
        try
        {
            if (disposed) return false;
            StatusActorSubmission submission;
            try { submission = handoff.TrySubmit(() => { if (!disposed) action(); }); }
            catch (Exception) { return false; }
            if (submission.Admission != StatusActorAdmission.Accepted || submission.Receipt is null)
                return false;
            try { return await submission.Receipt.Settlement == StatusActorTurnOutcome.Completed; }
            catch (Exception) { return false; }
        }
        finally { senderSettingsPublicationGate.Release(); }
    }

    private Task<bool> ReloadSenderPreferencesAsync(
        CancellationToken cancellationToken, long? expectedMutation = null)
    {
        if (disposed || !HasExactSenderHeadlessHost)
            return Task.FromResult(false);
        // Admission itself revokes cached automatic sender-image trust. The
        // operation registration may invoke callback-capable handoff setup;
        // a refused or failed registration remains fail closed.
        long admittedRead;
        lock (senderSettingsOperationGate)
        {
            Volatile.Write(ref senderSettingsTrustedServiceIntentRevision, -1);
            Volatile.Write(ref senderSettingsSnapshotTrustHeld, 1);
            admittedRead = Interlocked.Increment(ref senderSettingsReadRevision);
        }
        RevokeCurrentAutomaticRemoteImagesForSenderSettings();
        return TrackSenderSettingsRead(RunAsync, admittedRead);
        async Task<bool> RunAsync()
        {
            SenderSettingsReadOwner owner = default;
            var captured = false;
            try
            {
                var turn = await PublishSenderSettingsOnActorAsync(() =>
                {
                    if (disposed || admittedRead != Volatile.Read(ref senderSettingsReadRevision) ||
                        (expectedMutation is not null &&
                        expectedMutation.Value != senderSettingsMutationRevision)) return;
                    owner = CaptureSenderSettingsReadOwner(admittedRead);
                    captured = true;
                    NotifyRemoteMessageContentChanged();
                });
                return turn && captured &&
                    await ReloadSenderPreferencesCoreAsync(owner, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            { throw; }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                if (captured && owner.Read == Volatile.Read(ref senderSettingsReadRevision))
                    await HoldSenderSettingsViewAsync(owner.Read);
                return false;
            }
        }
    }

    private async Task<bool> ReloadSenderPreferencesCoreAsync(
        SenderSettingsReadOwner owner, CancellationToken cancellationToken)
    {
        SenderPreferenceService.ReadSnapshot snapshot;
        try
        {
            var originalRead = senderPreferenceService.ReadSnapshotAsync(cancellationToken);
            RetainSettingsSenderReadFact(owner.Mutation, originalRead);
            snapshot = await originalRead;
            RetainSettingsSenderReadFact(owner.Mutation, snapshot);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception error) when (IsPrivateDocumentFailure(error))
        {
            var failureIntent = senderPreferenceService.MutationIntentRevision;
            var publishedFailure = false;
            var accepted = await PublishSenderSettingsOnActorAsync(() =>
            {
                bool OwnsFailure() => !disposed &&
                    owner.Read == Volatile.Read(ref senderSettingsReadRevision) &&
                    owner.Mutation == Volatile.Read(ref senderSettingsMutationRevision) &&
                    failureIntent == senderPreferenceService.MutationIntentRevision;
                bool OwnsFailureNotification() => OwnsFailure() &&
                    (statusPresentationActor is null || statusPresentationActor.IsCurrentActor) &&
                    owner.Pane == senderSettingsPaneRevision;
                if (!OwnsFailure()) return;
                Volatile.Write(ref senderSettingsProjectionOwner, owner.Read);
                try
                {
                // Authentication failure must revoke local automatic image
                // trust before any callback. The original encrypted file is
                // retained; no saved preferences are claimed as deleted.
                remoteContentTrustedSenders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var oldSenders = SenderPreferences;
                var oldInterruptions = SenderNotificationPreferences;
                oldSenders.CollectionChanged -= OnSettingsOverviewCollectionChanged;
                oldInterruptions.CollectionChanged -= OnSettingsOverviewCollectionChanged;
                SenderPreferences = [];
                SenderNotificationPreferences = [];
                SenderPreferences.CollectionChanged += OnSettingsOverviewCollectionChanged;
                SenderNotificationPreferences.CollectionChanged += OnSettingsOverviewCollectionChanged;
                // Reset only editor groups still owned by this read. Newer
                // choices remain unsaved and held; invalid policy sources and
                // automatic image trust are revoked independently below.
                if (!settingsSenderRawDirty && OwnsFailureNotification() &&
                    owner.Selection == senderSettingsSelectionRevision)
                {
                    selectedSenderPreference = null;
                    selectedSenderNotificationPreference = null;
                }
                if (!settingsSenderRawDirty && OwnsFailureNotification() &&
                    owner.Selection == senderSettingsSelectionRevision &&
                    owner.Draft == senderSettingsDraftRevision)
                {
                    selectedSenderPreferenceKind = SenderPreferenceKind.Blocked;
                    senderPreferenceEmail = string.Empty;
                    senderPreferenceNote = string.Empty;
                    senderNotificationEmail = string.Empty;
                    senderNotificationNote = string.Empty;
                    selectedSenderNotificationMode = string.Empty;
                }
                if (!settingsSenderRawDirty && OwnsFailureNotification() &&
                    owner.Vacation == senderSettingsVacationRevision)
                {
                    vacationReplyEnabled = false;
                    vacationReplySubject = string.Empty;
                    vacationReplyBody = string.Empty;
                    vacationReplyStart = string.Empty;
                    vacationReplyEnd = string.Empty;
                }
                senderSettingsPrivateStorageHeld = true;
                NotifySettingsSenderRecovery(OwnsFailureNotification);
                MarkSenderSettingsViewForReview(owner.Read, continuation: OwnsFailureNotification);
                if (!OwnsFailureNotification()) return;
                publishedFailure = true;
                foreach (var property in new[]
                {
                    nameof(SenderPreferences), nameof(SenderNotificationPreferences),
                    nameof(SelectedSenderPreference), nameof(SelectedSenderNotificationPreference),
                    nameof(SelectedSenderPreferenceKind), nameof(SenderPreferenceEmail),
                    nameof(SenderPreferenceNote), nameof(SenderNotificationEmail),
                    nameof(SenderNotificationNote), nameof(SelectedSenderNotificationMode),
                    nameof(VacationReplyEnabled), nameof(VacationReplySubject),
                    nameof(VacationReplyBody), nameof(VacationReplyStart), nameof(VacationReplyEnd)
                })
                {
                    if (!OwnsFailureNotification()) return;
                    OnPropertyChanged(property);
                    if (!OwnsFailureNotification()) return;
                }
                NotifyMailSafetyChanged(OwnsFailureNotification);
                if (!OwnsFailureNotification() ||
                    !TryNotifyRemoteMessageContentChanged(OwnsFailureNotification)) return;
                _ = AddAuditOwned("TAPAL", "Sender preferences held", error.GetType().Name,
                    OwnsFailureNotification);
                }
                finally
                {
                    if (Volatile.Read(ref senderSettingsProjectionOwner) == owner.Read)
                        Volatile.Write(ref senderSettingsProjectionOwner, 0);
                }
            });
            if ((!accepted || !publishedFailure) &&
                owner.Read == Volatile.Read(ref senderSettingsReadRevision) &&
                owner.Mutation == Volatile.Read(ref senderSettingsMutationRevision))
                await HoldSenderSettingsViewAsync(owner.Read);
            return false;
        }

        // Stage detached immutable values before actor presentation. Neither
        // a collection event nor a selected-row callback may read a half-built
        // file result.
        var trusted = new HashSet<string>(
            snapshot.Document.RemoteContentTrustedSenders ?? [], StringComparer.OrdinalIgnoreCase);
        var senders = new ObservableCollection<SenderPreferenceViewModel>(
            snapshot.Document.Preferences.Select(item => new SenderPreferenceViewModel(item)));
        var interruptions = new ObservableCollection<SenderNotificationPreferenceViewModel>(
            (snapshot.Document.NotificationPreferences ?? [])
                .Select(item => new SenderNotificationPreferenceViewModel(item)));
        var vacation = snapshot.Document.VacationReply;
        var vacationStart = vacation.StartsAtUtc?.ToLocalTime().ToString(
            "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty;
        var vacationEnd = vacation.EndsAtUtc?.ToLocalTime().ToString(
            "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty;
        var fullyProjected = false;
        var acceptedResult = await PublishSenderSettingsOnActorAsync(() =>
        {
            bool OwnsBase() => OwnsSenderSettingsRead(owner, snapshot);
            bool OwnsPane() => OwnsBase() && owner.Pane == senderSettingsPaneRevision;
            bool OwnsSelection() => OwnsPane() &&
                owner.Selection == senderSettingsSelectionRevision;
            bool OwnsDraft() => OwnsSelection() && owner.Draft == senderSettingsDraftRevision;
            bool OwnsVacation() => OwnsPane() && owner.Vacation == senderSettingsVacationRevision;
            bool OwnsStatus() => OwnsPane() && owner.Status == senderSettingsStatusRevision;
            if (!OwnsBase()) return;
            RecordSettingsSenderReadBaseline(snapshot);
            Volatile.Write(ref senderSettingsProjectionOwner, owner.Read);
            try
            {

            // Swap three policy sources together before observers are called.
            // Remote V5's pending revocation gates remain independent and
            // continue to fail closed even if this snapshot is superseded.
            var oldSenders = SenderPreferences;
            var oldInterruptions = SenderNotificationPreferences;
            oldSenders.CollectionChanged -= OnSettingsOverviewCollectionChanged;
            oldInterruptions.CollectionChanged -= OnSettingsOverviewCollectionChanged;
            remoteContentTrustedSenders = trusted;
            SenderPreferences = senders;
            SenderNotificationPreferences = interruptions;
            senders.CollectionChanged += OnSettingsOverviewCollectionChanged;
            interruptions.CollectionChanged += OnSettingsOverviewCollectionChanged;
            // A newer row selection or field edit survives the read. The
            // current saved collections stay visible, but mixed draft labels
            // are held until a fresh complete reload.
            var selectedSender = senders.FirstOrDefault(item =>
                string.Equals(item.EmailAddress, owner.PreviousSender, StringComparison.OrdinalIgnoreCase))
                ?? senders.FirstOrDefault();
            var selectedInterruption = interruptions.FirstOrDefault(item =>
                string.Equals(item.EmailAddress, owner.PreviousNotification, StringComparison.OrdinalIgnoreCase))
                ?? interruptions.FirstOrDefault();
            if (!settingsSenderRawDirty)
            {
                if (!ProjectSenderSetting(ref selectedSenderPreference, selectedSender,
                        nameof(SelectedSenderPreference), owner.Selection, OwnsSelection,
                        () => senderSettingsSelectionRevision, notify: false) ||
                    !ProjectSenderSetting(ref selectedSenderNotificationPreference, selectedInterruption,
                        nameof(SelectedSenderNotificationPreference), owner.Selection, OwnsSelection,
                        () => senderSettingsSelectionRevision, notify: false))
                { MarkSenderSettingsViewForReview(owner.Read); return; }
                // Empty authenticated collections must also clear the previous
                // row's editor fields; a null selection alone leaves stale text.
                if (!ProjectSenderSetting(ref senderPreferenceEmail,
                            selectedSender?.EmailAddress ?? string.Empty,
                            nameof(SenderPreferenceEmail), owner.Draft, OwnsDraft,
                            () => senderSettingsDraftRevision) ||
                        !ProjectSenderSetting(ref senderPreferenceNote,
                            selectedSender?.Note ?? string.Empty,
                            nameof(SenderPreferenceNote), owner.Draft, OwnsDraft,
                            () => senderSettingsDraftRevision) ||
                        !ProjectSenderSetting(ref selectedSenderPreferenceKind,
                            Enum.TryParse<SenderPreferenceKind>(selectedSender?.Kind, out var kind)
                                ? kind : SenderPreferenceKind.Blocked,
                            nameof(SelectedSenderPreferenceKind), owner.Draft, OwnsDraft,
                            () => senderSettingsDraftRevision, OnSelectedSenderPreferenceKindChanged))
                { MarkSenderSettingsViewForReview(owner.Read); return; }
                if (!ProjectSenderSetting(ref senderNotificationEmail,
                            selectedInterruption?.EmailAddress ?? string.Empty,
                            nameof(SenderNotificationEmail), owner.Draft, OwnsDraft,
                            () => senderSettingsDraftRevision) ||
                        !ProjectSenderSetting(ref senderNotificationNote,
                            selectedInterruption?.Note ?? string.Empty,
                            nameof(SenderNotificationNote), owner.Draft, OwnsDraft,
                            () => senderSettingsDraftRevision) ||
                        !ProjectSenderSetting(ref selectedSenderNotificationMode,
                            selectedInterruption?.Mode ?? NotificationSenderPolicy.AlwaysAlert,
                            nameof(SelectedSenderNotificationMode), owner.Draft, OwnsDraft,
                            () => senderSettingsDraftRevision, OnSelectedSenderNotificationModeChanged))
                { MarkSenderSettingsViewForReview(owner.Read); return; }
                if (!ProjectSenderSetting(ref vacationReplyEnabled, vacation.IsEnabled,
                        nameof(VacationReplyEnabled), owner.Vacation, OwnsVacation,
                        () => senderSettingsVacationRevision, OnVacationReplyEnabledChanged) ||
                    !ProjectSenderSetting(ref vacationReplySubject, vacation.Subject,
                        nameof(VacationReplySubject), owner.Vacation, OwnsVacation,
                        () => senderSettingsVacationRevision) ||
                    !ProjectSenderSetting(ref vacationReplyBody, vacation.Body,
                        nameof(VacationReplyBody), owner.Vacation, OwnsVacation,
                        () => senderSettingsVacationRevision) ||
                    !ProjectSenderSetting(ref vacationReplyStart, vacationStart,
                        nameof(VacationReplyStart), owner.Vacation, OwnsVacation,
                        () => senderSettingsVacationRevision) ||
                    !ProjectSenderSetting(ref vacationReplyEnd, vacationEnd,
                        nameof(VacationReplyEnd), owner.Vacation, OwnsVacation,
                        () => senderSettingsVacationRevision))
                { MarkSenderSettingsViewForReview(owner.Read); return; }
            }
            if (!ProjectSenderSetting(ref senderPreferenceStatus,
                    senders.Count == 0 ? "No blocked or safe senders yet."
                        : $"{senders.Count} sender preference(s) saved.",
                    nameof(SenderPreferenceStatus), owner.Status, OwnsStatus,
                    () => senderSettingsStatusRevision) ||
                !ProjectSenderSetting(ref senderNotificationStatus,
                    interruptions.Count == 0 ? "No sender-specific interruptions saved."
                        : $"{interruptions.Count} sender interruption(s) saved.",
                    nameof(SenderNotificationStatus), owner.Status, OwnsStatus,
                    () => senderSettingsStatusRevision) ||
                !ProjectSenderSetting(ref vacationReplyStatus,
                    vacation.IsEnabled ? "Vacation reply is enabled for draft preparation."
                        : "Vacation reply is disabled.",
                    nameof(VacationReplyStatus), owner.Status, OwnsStatus,
                    () => senderSettingsStatusRevision, OnVacationReplyStatusChanged))
            { MarkSenderSettingsViewForReview(owner.Read); return; }
            if (!OwnsBase()) { MarkSenderSettingsViewForReview(owner.Read); return; }
            if (!ClearSenderSettingsViewReview(owner.Read, OwnsBase)) return;
            if (!OwnsBase()) { MarkSenderSettingsViewForReview(owner.Read); return; }
            OnPropertyChanged(nameof(SenderPreferences));
            if (!OwnsBase()) { MarkSenderSettingsViewForReview(owner.Read); return; }
            OnPropertyChanged(nameof(SenderNotificationPreferences));
            if (!OwnsBase()) { MarkSenderSettingsViewForReview(owner.Read); return; }
            OnPropertyChanged(nameof(SelectedSenderPreference));
            if (!OwnsBase()) { MarkSenderSettingsViewForReview(owner.Read); return; }
            OnPropertyChanged(nameof(SelectedSenderNotificationPreference));
            if (!OwnsBase()) { MarkSenderSettingsViewForReview(owner.Read); return; }
            if (!RefreshSelectedSenderTrustStatus(owner.Status, OwnsPane))
            { MarkSenderSettingsViewForReview(owner.Read); return; }
            if (!OwnsBase()) { MarkSenderSettingsViewForReview(owner.Read); return; }
            NotifyMailSafetyChanged(OwnsBase);
            if (!OwnsBase()) { MarkSenderSettingsViewForReview(owner.Read); return; }
            var releasedTrust = false;
            lock (senderSettingsOperationGate)
            {
                // A newer read reserves its revision and revokes grants under
                // this same lock. The old read cannot reopen trust between
                // that reservation and the next actor publication.
                if (OwnsBase() && !senderSettingsViewNeedsReview)
                {
                    Volatile.Write(ref senderSettingsTrustedServiceIntentRevision,
                        snapshot.MutationIntentRevision);
                    Volatile.Write(ref senderSettingsSnapshotTrustHeld, 0);
                    releasedTrust = true;
                }
            }
            if (!releasedTrust) { MarkSenderSettingsViewForReview(owner.Read); return; }
            try
            {
                fullyProjected = TryNotifyRemoteMessageContentChanged(OwnsBase) &&
                    OwnsBase() && !senderSettingsViewNeedsReview;
            }
            finally
            {
                if (!fullyProjected && owner.Read == Volatile.Read(ref senderSettingsReadRevision))
                    MarkSenderSettingsViewForReview(owner.Read);
            }
            }
            finally
            {
                if (Volatile.Read(ref senderSettingsProjectionOwner) == owner.Read)
                {
                    Volatile.Write(ref senderSettingsProjectionOwner, 0);
                    try
                    {
                        bool NotifyCurrentStatus(string property)
                        {
                            if (!OwnsBase()) { fullyProjected = false; return false; }
                            OnPropertyChanged(property);
                            var current = OwnsBase();
                            if (!current) fullyProjected = false;
                            return current;
                        }
                        _ = NotifyCurrentStatus(nameof(SenderPreferenceStatus)) &&
                            NotifyCurrentStatus(nameof(SenderNotificationStatus)) &&
                            NotifyCurrentStatus(nameof(SelectedSenderTrustStatus)) &&
                            NotifyCurrentStatus(nameof(VacationReplyStatus));
                    }
                    catch (Exception)
                    {
                        fullyProjected = false;
                        MarkSenderSettingsViewForReview(owner.Read);
                    }
                }
            }
            // Final status callbacks can fault or admit a newer read after
            // the snapshot's earlier notifications appeared confirmed.
            fullyProjected = fullyProjected && OwnsBase() && !senderSettingsViewNeedsReview;
        });
        if ((!acceptedResult || !fullyProjected) &&
            owner.Read == Volatile.Read(ref senderSettingsReadRevision) &&
            owner.Mutation == Volatile.Read(ref senderSettingsMutationRevision))
        {
            await HoldSenderSettingsViewAsync(owner.Read);
        }
        return acceptedResult && fullyProjected;
    }
}
