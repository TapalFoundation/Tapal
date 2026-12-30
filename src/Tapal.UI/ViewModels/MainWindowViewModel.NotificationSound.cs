using CommunityToolkit.Mvvm.Input;
using Avalonia.Threading;
using Tapal.App.Services;
using Tapal.Platform;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private NotificationSoundSelection draftNotificationSound = NotificationSoundSelection.System;
    private long notificationSoundDraftStorageRevision;
    private readonly object notificationSoundImportGate = new();
    private CancellationTokenSource? notificationSoundImportCancellation;
    private Task notificationSoundImportJoin = Task.CompletedTask;
    private bool notificationSoundImportAdmission;

    // An explicit equal choice still supersedes an older picker/import intent.
    // Notifications may synchronously reenter this setter, so storage belongs
    // only to the newest admitted intent, including after PropertyChanging.
    public NotificationSoundSelection DraftNotificationSound
    {
        get => draftNotificationSound;
        private set => SetNotificationSoundDraft(value, null);
    }

    private void SetNotificationSoundDraft(
        NotificationSoundSelection value, Func<bool>? ownsImportView, bool acceptRaw = true)
    {
        RequireNotificationSoundActor();
        if (ownsImportView is not null && !NotificationSoundViewIsCurrent(ownsImportView)) return;
        var account = CaptureSelectedAccountFlight(); var accountStorage = selectedAccountStorageRevision;
        if (acceptRaw) settingsNotificationRawIngressDepth = checked(settingsNotificationRawIngressDepth + 1);
        SettingsNotificationOriginalRawIngress? ingress = null;
        Exception? first = null;
        try
        {
            if (acceptRaw && !settingsNotificationRecoveryClosed) ingress = CaptureNotificationRequestedRaw(nameof(DraftNotificationSound), value);
            var intent = checked(++notificationSoundIntentRevision);
            if (acceptRaw) InvalidateNotificationUnfinishedInput();
            if (settingsNotificationRecoveryClosed || Equals(draftNotificationSound, value)) return;
            OnPropertyChanging(nameof(DraftNotificationSound));
            if (intent != notificationSoundIntentRevision || disposed ||
                !OwnsSelectedAccountFlight(account) || accountStorage != selectedAccountStorageRevision ||
                (ownsImportView is not null && !NotificationSoundViewIsCurrent(ownsImportView))) return;
            draftNotificationSound = value;
            var storage = checked(++notificationSoundDraftStorageRevision);
            if (acceptRaw) ObserveNotificationRawStore(ingress);
            else if (settingsNotificationRawProjectionDepth != 0 && settingsNotificationRawDirty)
                CaptureAcceptedNotificationUnfinishedInput();
            OnPropertyChanged(nameof(DraftNotificationSound));
            if (storage != notificationSoundDraftStorageRevision ||
                intent != notificationSoundIntentRevision || disposed ||
                (ownsImportView is not null && !NotificationSoundViewIsCurrent(ownsImportView))) return;
            OnPropertyChanged(nameof(HasImportedDeviceSound));
            NotifyNotificationSettingsChanged(true);
        }
        catch (Exception error) { first = error; throw; }
        finally
        {
            if (acceptRaw)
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
    }

    private NotificationSoundStatus notificationSoundCapability = new(
        NotificationSoundControl.Unavailable,
        "Notification sounds have not been checked on this device.");
    private long notificationSoundCapabilityStorageRevision;
    private long notificationSoundCapabilityQueryRevision;
    public NotificationSoundStatus NotificationSoundCapability
    {
        get => notificationSoundCapability;
        set => TrySetNotificationSoundCapability(value);
    }

    private bool TrySetNotificationSoundCapability(
        NotificationSoundStatus value, Func<bool>? stillOwns = null)
    {
        if (stillOwns is not null && !stillOwns()) return false;
        var revision = checked(++notificationSoundCapabilityStorageRevision);
        if (Equals(notificationSoundCapability, value)) return true;
        OnPropertyChanging(nameof(NotificationSoundCapability));
        if (revision != notificationSoundCapabilityStorageRevision ||
            (stillOwns is not null && !stillOwns())) return false;
        notificationSoundCapability = value;
        OnNotificationSoundCapabilityChanged(value, revision, stillOwns);
        // An equal nested observation advances the ownership ticket but has
        // no field event of its own; announce the still-current stored value.
        if (!disposed && (statusPresentationActor is null || statusPresentationActor.IsCurrentActor) &&
            Equals(notificationSoundCapability, value))
            OnPropertyChanged(nameof(NotificationSoundCapability));
        return revision == notificationSoundCapabilityStorageRevision &&
            Equals(notificationSoundCapability, value) &&
            (stillOwns is null || stillOwns());
    }

    private NotificationSoundSelection appliedNotificationSoundSelection =
        NotificationSoundSelection.System;
    private long notificationSoundIntentRevision;
    private long notificationSettingsReceiptRevision;
    private long accountSoundSaveRevision;
    private bool accountSoundSaveAdmission;
    private NotificationSoundSelection? lastImportedSoundAdmission;
    private bool lastImportedSoundAdmitted;

    public long NotificationSoundIntentRevision => notificationSoundIntentRevision;
    public long NotificationSoundAccountIntentRevision => selectedAccountSelectionIntentRevision;

    public bool CanContinueNotificationSoundPicker(
        long soundIntent, long accountIntent, AccountNodeViewModel? account,
        NotificationSoundStatus capability) =>
        OwnsNotificationSoundIntent(soundIntent) &&
        selectedAccountSelectionIntentRevision == accountIntent &&
        ReferenceEquals(SelectedAccount, account) &&
        ReferenceEquals(NotificationSoundCapability, capability) &&
        CanImportNotificationSound;

    private bool isNotificationSoundImportRunning;
    public bool IsNotificationSoundImportRunning
    {
        get => isNotificationSoundImportRunning;
        private set
        {
            RequireNotificationSoundActor();
            if (isNotificationSoundImportRunning == value) return;
            OnPropertyChanging(nameof(IsNotificationSoundImportRunning));
            isNotificationSoundImportRunning = value;
            OnPropertyChanged(nameof(IsNotificationSoundImportRunning));
            OnPropertyChanged(nameof(CanImportNotificationSound));
        }
    }

    private void RequireNotificationSoundActor()
    {
        if (statusPresentationActor is { IsCurrentActor: false } ||
            (statusPresentationActor is null && global::Avalonia.Application.Current is not null &&
             !Dispatcher.UIThread.CheckAccess()))
            throw new StatusPresentationAffinityException();
    }

    private bool OwnsNotificationSoundIntent(long intent) =>
        !disposed && (statusPresentationActor is null || statusPresentationActor.IsCurrentActor) &&
        notificationSoundIntentRevision == intent;

    private void OnNotificationSoundCapabilityChanged(
        NotificationSoundStatus value, long revision, Func<bool>? stillOwns)
    {
        bool Owns() => revision == notificationSoundCapabilityStorageRevision &&
            Equals(notificationSoundCapability, value) &&
            (stillOwns is null || stillOwns());
        if (!Owns()) return;
        OnPropertyChanged(nameof(NotificationSoundStatusText));
        if (!Owns()) return;
        OnPropertyChanged(nameof(CanSelectAppNotificationSound));
        if (!Owns()) return;
        OnPropertyChanged(nameof(CanImportNotificationSound));
        if (!Owns()) return;
        OnPropertyChanged(nameof(CanOpenSystemNotificationSoundSettings));
        if (!Owns()) return;
        OnPropertyChanged(nameof(CanSetSelectedAccountSound));
        if (!Owns()) return;
        OnPropertyChanged(nameof(HasImportedDeviceSound));
        if (!Owns()) return;
        OnPropertyChanged(nameof(SelectedAccountSoundStatus));
        if (!Owns()) return;
        NotifyNotificationSettingsChanged(false);
    }

    public bool CanSelectAppNotificationSound =>
        NotificationSoundCapability.Control == NotificationSoundControl.AppSelected;

    public bool CanImportNotificationSound =>
        CanSelectAppNotificationSound && NotificationSoundCapability.CanImport &&
        !IsNotificationSoundImportRunning && !notificationSoundImportAdmission;

    public bool CanOpenSystemNotificationSoundSettings =>
        NotificationSoundCapability.CanOpenSystemSettings;

    public string NotificationSoundStatusText =>
        $"Sound draft: {DescribeSound(DraftNotificationSound)}. Saved: " +
        $"{DescribeSound(appliedNotificationSoundSelection)}" +
        ImportedSoundStatusSuffix(appliedNotificationSoundSelection) +
        $". {NotificationSoundCapability.Detail}";

    public bool CanSetSelectedAccountSound =>
        CanSetSelectedAccountNotificationMode && CanSelectAppNotificationSound;

    public bool CanResetSelectedAccountSound =>
        CanSetSelectedAccountNotificationMode && SelectedAccount?.SoundOverride is not null;

    public bool HasImportedDeviceSound =>
        CanSetSelectedAccountSound &&
        DraftNotificationSound.Mode == NotificationSoundMode.Imported &&
        OperatingSystem.IsIOS();

    public NotificationSoundSelection? SelectedAccountSoundOverride =>
        SelectedAccount?.SoundOverride;

    public string SelectedAccountSoundStatus
    {
        get
        {
            if (SelectedAccount is not { IsUnified: false } account)
                return "Select a connected account to choose its notification sound.";
            var sound = account.SoundOverride;
            if (sound is not null && !sound.IsValid)
                return "The stored sound selection is invalid; account alerts may be held. Use Device clears it.";
            if (sound is { Mode: NotificationSoundMode.Imported } && !OperatingSystem.IsIOS())
                return $"Stored override ({DescribeSound(sound)}) is unavailable on this device; account alerts may be held. Use Device clears it. {NotificationSoundCapability.Detail}";
            if (sound is { Mode: NotificationSoundMode.Imported } &&
                !LastImportedSoundWasAdmitted(sound))
                return $"{account.Name}: imported sound needs a current device check. Tapal validates its retained file before native delivery; use the sample to check it now.";
            if (!CanSelectAppNotificationSound)
                return $"{account.Name}: {(sound is null ? "uses the device sound" : DescribeSound(sound))}. {NotificationSoundCapability.Detail}";
            return $"{account.Name}: {(sound is null ? "uses the device sound" : DescribeSound(sound))}. Quiet accounts, Focus, quiet hours, and system permission can still suppress it.";
        }
    }

    private static bool IsSoundAdmittedOnCurrentDevice(NotificationSoundSelection sound)
    {
        if (!sound.IsValid) return false;
        if (OperatingSystem.IsAndroid()) return sound.Mode == NotificationSoundMode.System;
        if (OperatingSystem.IsMacOS()) return sound.Mode != NotificationSoundMode.Imported;
        if (!OperatingSystem.IsIOS()) return sound.Mode == NotificationSoundMode.System;
        if (OperatingSystem.IsIOS() && sound.Mode == NotificationSoundMode.Imported)
        {
            try
            {
                return NotificationSoundAssets.IsAdmittedImportedSound(
                    sound.AssetName!, NotificationSoundAssets.GetAppleLibraryDirectory());
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
                InvalidOperationException or DllNotFoundException or EntryPointNotFoundException)
            {
                return false;
            }
        }
        return true;
    }

    private bool LastImportedSoundWasAdmitted(NotificationSoundSelection sound) =>
        lastImportedSoundAdmitted && Equals(lastImportedSoundAdmission, sound);

    private string ImportedSoundStatusSuffix(NotificationSoundSelection sound)
    {
        if (sound.Mode != NotificationSoundMode.Imported) return string.Empty;
        if (!OperatingSystem.IsIOS())
            return " (unavailable on this device; alerts using it may be held)";
        return LastImportedSoundWasAdmitted(sound)
            ? " (last verified locally; device playback still depends on system settings)"
            : " (requires a current local check on Apply or sample)";
    }

    private static Task<bool> ValidateNotificationSoundAsync(
        NotificationSoundSelection sound, CancellationToken cancellationToken)
    {
        if (sound.Mode != NotificationSoundMode.Imported)
            return Task.FromResult(IsSoundAdmittedOnCurrentDevice(sound));
        // Imported WAV read-back can touch several MiB; do not run it from a
        // binding getter or on the live presentation actor.
        return Task.Run(() => IsSoundAdmittedOnCurrentDevice(sound), cancellationToken);
    }

    private void RecordImportedSoundAdmission(NotificationSoundSelection sound, bool accepted)
    {
        if (sound.Mode != NotificationSoundMode.Imported) return;
        lastImportedSoundAdmission = sound;
        lastImportedSoundAdmitted = accepted;
        OnPropertyChanged(nameof(HasImportedDeviceSound));
        OnPropertyChanged(nameof(NotificationSoundStatusText));
        OnPropertyChanged(nameof(SelectedAccountSoundStatus));
    }

    private static string DescribeSound(NotificationSoundSelection sound) => sound.Mode switch
    {
        NotificationSoundMode.System => "system default",
        NotificationSoundMode.TapalSoft => "Tapal soft tone",
        NotificationSoundMode.Silent => "silent",
        NotificationSoundMode.Imported => "imported sound",
        _ => "unavailable"
    };

    private async Task RefreshNotificationSoundCapabilityAsync(
        CancellationToken cancellationToken, bool editorOwnedPublication = false,
        Func<bool>? ownsObservation = null)
    {
        var query = Interlocked.Increment(ref notificationSoundCapabilityQueryRevision);
        NotificationSoundStatus capability;
        try
        {
            capability = await platformServices.GetNotificationSoundStatusAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            capability = new NotificationSoundStatus(
                NotificationSoundControl.Unavailable,
                "The device sound capability could not be confirmed.");
        }
        if (statusPresentationActor?.IsHeadless == true)
            capability = new NotificationSoundStatus(
                NotificationSoundControl.Unavailable,
                "Sound controls and samples require the live device app.");
        // Bound headless actors do not expose a cross-thread dispatcher. An
        // async query resumed off actor cannot mutate a public capability.
        void Publish()
        {
            TrySetNotificationSoundCapability(capability,
                () => query == Volatile.Read(ref notificationSoundCapabilityQueryRevision) &&
                    (ownsObservation is null || ownsObservation()));
        }
        if (editorOwnedPublication)
            await PublishNotificationEditorOnActorAsync(Publish);
        else
            await PublishNotificationSoundOnActorAsync(Publish);
    }

    [RelayCommand]
    private void UseSystemNotificationSound() => SetNotificationSound(NotificationSoundSelection.System);

    [RelayCommand]
    private void UseTapalSoftNotificationSound() => SetNotificationSound(NotificationSoundSelection.TapalSoft);

    [RelayCommand]
    private void UseSilentNotificationSound() => SetNotificationSound(NotificationSoundSelection.Silent);

    private void SetNotificationSound(NotificationSoundSelection selection)
    {
        RequireNotificationSoundActor();
        var before = CaptureNotificationEditorPresentation();
        if (!CanSelectAppNotificationSound || !selection.IsValid)
        {
            SetStatusText("This device manages notification sounds outside Tapal.",
                _ => OwnsNotificationEditorPresentation(before));
            return;
        }
        var expectedIntent = checked(notificationSoundIntentRevision + 1);
        var owner = before with { Sound = expectedIntent };
        DraftNotificationSound = selection;
        if (OwnsNotificationEditorPresentation(owner) && Equals(DraftNotificationSound, selection))
            SetStatusText($"Notification sound draft: {DescribeSound(selection)}",
                _ => OwnsNotificationEditorPresentation(owner) && Equals(DraftNotificationSound, selection));
    }

    private NotificationSoundAssets.ProfileSoundSelection? notificationSoundSelection;
    private sealed class OwnedSoundUiInvocation
    {
        internal readonly TaskCompletionSource Start = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task<NotificationSoundImportResult?>? Body;
        internal Task<long?>? Runner;
        internal long? Receipt;
        internal long Intent;
        internal Func<bool>? OwnsView;
    }

    public Task<long?>? TryImportOwnedNotificationSoundAsync(object originatingControl,
        CancellationToken token, Func<bool> ownsView)
    {
        RequireNotificationSoundActor();
        ArgumentNullException.ThrowIfNull(originatingControl); ArgumentNullException.ThrowIfNull(ownsView);
        if (statusPresentationActor?.IsHeadless == true || global::Avalonia.Application.Current is null)
            throw new NotSupportedException("The native file picker belongs to the live UI actor.");
        if (!CanAdmitNotificationRawAction || !CanImportNotificationSound || !NotificationSoundViewIsCurrent(ownsView)) return Task.FromResult<long?>(null);
        var physical = platformServices is IPlatformPhysicalOwnership routed ? routed.PhysicalPlatformOwner : platformServices;
        if (physical is not IProfileSoundAssetSourcePlatform soundPlatform) return null;
        var intent = notificationSoundIntentRevision; var account = SelectedAccount;
        var accountIntent = selectedAccountSelectionIntentRevision; var capability = NotificationSoundCapability;
        var operation = CancellationTokenSource.CreateLinkedTokenSource(token);
        var ui = new OwnedSoundUiInvocation { Intent = intent, OwnsView = ownsView };
        NotificationSoundAssets.ProfileSoundSelection? selection = null;
        bool OwnsSelectedView() => !disposed && !operation.IsCancellationRequested &&
            NotificationSoundViewIsCurrent(ownsView) && ReferenceEquals(SelectedAccount, account) &&
            accountIntent == selectedAccountSelectionIntentRevision &&
            ReferenceEquals(NotificationSoundCapability, capability) && NotificationSoundCapability.CanImport;
        Task Publish(NotificationSoundImportResult? result) => PublishOwnedNotificationSoundOutcomeAsync(selection!, ui,
            result, operation, intent, account, accountIntent, capability, ownsView);
        try { selection = soundPlatform.ProfileSoundSource.TryReserveConfiguredSelection(originatingControl, this, OwnsSelectedView, operation.Token); }
        catch { operation.Dispose(); throw; }
        if (selection is null) { operation.Dispose(); return null; }
        try
        {
            lock (notificationSoundImportGate)
            {
                if (disposed || notificationSoundImportAdmission) return CloseUnusedNotificationSoundSelectionAsync(selection, operation);
                var actualRunner = RunOwnedNotificationSoundAsync(selection, ui, operation); ui.Runner = actualRunner;
                var prior = notificationSoundImportJoin;
                var joined = prior.IsCompletedSuccessfully ? actualRunner : Task.WhenAll(prior, actualRunner);
                notificationSoundImportJoin = joined; // Main owns the actual start-blocked runner before fallible child admission.
                selection.BindActualCallerProducer(this, actualRunner);
                ui.Body = selection.RunBodyAsync(Publish, ui.Start.Task); // Real child producer before any UI callback.
                notificationSoundSelection = selection;
                notificationSoundImportCancellation = operation; notificationSoundImportAdmission = true;
            }
            using var callback = selection.EnterPreparationCallback();
            try { IsNotificationSoundImportRunning = true; }
            catch (Exception error) { selection.RecordCallerBodyFailure(error); throw; }
        }
        catch (Exception error)
        {
            selection.RecordCallerBodyFailure(error);
            try { operation.Cancel(); } catch { }
            if (ui.Runner is null) return CloseFailedNotificationSoundSelectionAsync(selection, operation, error);
        }
        finally { ui.Start.TrySetResult(); }
        return ui.Runner;
    }

    private static async Task<long?> CloseUnusedNotificationSoundSelectionAsync(
        NotificationSoundAssets.ProfileSoundSelection selected, CancellationTokenSource operation)
    {
        try { await selected.CloseAfterBodyAsync().ConfigureAwait(false); }
        finally { operation.Dispose(); }
        return null;
    }
    private static async Task<long?> CloseFailedNotificationSoundSelectionAsync(
        NotificationSoundAssets.ProfileSoundSelection selected, CancellationTokenSource operation, Exception first)
    {
        try { await selected.CloseAfterBodyAsync().ConfigureAwait(false); } catch { /* Real B remains in the issuer. */ }
        try { operation.Dispose(); } catch { }
        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw(); return null;
    }
    private async Task PublishOwnedNotificationSoundOutcomeAsync(NotificationSoundAssets.ProfileSoundSelection selected,
        OwnedSoundUiInvocation ui, NotificationSoundImportResult? result, CancellationTokenSource operation,
        long intent, AccountNodeViewModel? account, long accountIntent, NotificationSoundStatus capability, Func<bool> ownsView)
    {
        Exception? first = null;
        try
        {
            await PublishNotificationSoundOnActorAsync(() =>
            {
                var owns = OwnsNotificationSoundImport(intent, account, accountIntent, capability, operation, ownsView);
                var status = result?.Detail; var statusIntent = intent;
                if (owns && result is { Succeeded: true, Selection: { IsValid: true } selection })
                {
                    if (selection.Mode == NotificationSoundMode.Imported) RecordImportedSoundAdmission(selection, true);
                    owns = OwnsNotificationSoundImport(intent, account, accountIntent, capability, operation, ownsView);
                }
                if (owns && result is { Succeeded: true, Selection: { IsValid: true } draft })
                {
                    SetNotificationSoundDraft(draft, ownsView); statusIntent = checked(intent + 1);
                    owns = OwnsNotificationSoundImport(statusIntent, account, accountIntent, capability, operation, ownsView) && Equals(DraftNotificationSound, draft);
                    if (owns) ui.Receipt = statusIntent;
                    status = "Imported sound is ready as a draft. Choose Apply to save it.";
                }
                if (owns && status is not null && OwnsNotificationSoundImport(statusIntent, account, accountIntent, capability, operation, ownsView)) StatusText = status;
            });
        }
        catch (Exception error) { first = error; selected.RecordCallerBodyFailure(error); }
        try { await PublishNotificationSoundOnActorAsync(() => FinishNotificationSoundImportOnActor(operation)); }
        catch (Exception error) { first ??= error; selected.RecordCallerBodyFailure(error); }
        if (first is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
    }
    private async Task<long?> RunOwnedNotificationSoundAsync(NotificationSoundAssets.ProfileSoundSelection selected,
        OwnedSoundUiInvocation ui, CancellationTokenSource operation)
    {
        Exception? first = null;
        try
        {
            await ui.Start.Task;
            if (ui.Body is { } body) await body;
            else first = selected.ActualCallerBodyFailure ?? new InvalidOperationException("The sound selection producer was not admitted.");
        }
        catch (Exception error) { first = selected.ActualCallerBodyFailure ?? error; }
        // The child producer (including UI outcome/finish) has settled. The full
        // caller now joins physical selection then the same outer writer, outside child frames.
        try { await selected.CloseAfterBodyAsync(); }
        catch (Exception error)
        {
            first ??= selected.ActualProducerBodyFailure ?? error;
            try
            {
                await PublishNotificationSoundOnActorAsync(() =>
                {
                    using var callback = selected.EnterPreparationCallback(); // Genuine still-running caller, not native permission.
                    RecordNotificationSoundPickerCleanupFailure();
                    if (!disposed && !operation.IsCancellationRequested && NotificationSoundViewIsCurrent(ui.OwnsView!) &&
                        (ui.Receipt ?? ui.Intent) == notificationSoundIntentRevision)
                        StatusText = "Selected-sound access cleanup was incomplete. Review the current sound selection before continuing.";
                });
            }
            catch { /* Actual raw A/physical debt already retained. */ }
        }
        finally
        {
            // Admission failure before child start has never published the busy flag.
            ReleaseNotificationSoundImportSlot(operation);
            if (first is null) { lock (notificationSoundImportGate) if (ReferenceEquals(notificationSoundSelection, selected)) notificationSoundSelection = null; }
            try { operation.Dispose(); } catch (Exception error) { first ??= error; }
        }
        if (first is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
        return ui.Receipt;
    }

    // The view owns the transient picker grant and stream. Only admitted, canonical
    // audio is copied into the app's Library/Sounds by the platform service.
    public Task<long?> ImportNotificationSoundFromPickerAsync(
        Stream source, CancellationToken cancellationToken, Func<bool> ownsView)
    {
        RequireNotificationSoundActor();
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(ownsView);
        if (statusPresentationActor?.IsHeadless == true ||
            global::Avalonia.Application.Current is null)
            throw new NotSupportedException("The native file picker belongs to the live UI actor.");
        if (!CanAdmitNotificationRawAction || !NotificationSoundViewIsCurrent(ownsView))
            return Task.FromResult<long?>(null);
        if (!CanImportNotificationSound || disposed)
        {
            if (!disposed)
                StatusText = "Imported notification sounds are unavailable on this device.";
            return Task.FromResult<long?>(null);
        }

        var intent = notificationSoundIntentRevision;
        var account = SelectedAccount;
        var accountIntent = selectedAccountSelectionIntentRevision;
        var capability = NotificationSoundCapability;
        var operation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (notificationSoundImportGate)
        {
            if (disposed || notificationSoundImportAdmission)
            {
                operation.Dispose();
                return Task.FromResult<long?>(null);
            }
            notificationSoundImportAdmission = true;
            notificationSoundImportCancellation = operation;
            // A CanImport observer can admit B before A's callback tail has
            // settled. Shutdown must join both, not replace A with B.
            var priorJoin = notificationSoundImportJoin;
            notificationSoundImportJoin = priorJoin.IsCompleted
                ? completion.Task
                : Task.WhenAll(priorJoin, completion.Task);
        }
        try
        {
            IsNotificationSoundImportRunning = true;
        }
        catch
        {
            if (isNotificationSoundImportRunning)
            {
                isNotificationSoundImportRunning = false;
                try { OnPropertyChanged(nameof(IsNotificationSoundImportRunning)); }
                catch (Exception) { /* Release remains mandatory. */ }
            }
            if (ReleaseNotificationSoundImportSlot(operation))
            {
                try { OnPropertyChanged(nameof(CanImportNotificationSound)); }
                catch (Exception) { /* The original callback failure is retained. */ }
            }
            completion.TrySetResult(true);
            operation.Dispose();
            throw;
        }
        return RunNotificationSoundImportAsync(source, operation, completion,
            intent, account, accountIntent, capability, ownsView);
    }

    private static bool NotificationSoundViewIsCurrent(Func<bool> ownsView)
    {
        try { return ownsView(); }
        catch (Exception) { return false; }
    }

    private async Task<long?> RunNotificationSoundImportAsync(
        Stream source, CancellationTokenSource operation, TaskCompletionSource<bool> completion,
        long intent, AccountNodeViewModel? account, long accountIntent,
        NotificationSoundStatus capability, Func<bool> ownsView)
    {
        NotificationSoundImportResult? result = null;
        string? failure = null;
        long? importedDraftIntentReceipt = null;
        try
        {
            if (OwnsNotificationSoundImport(intent, account, accountIntent, capability,
                    operation, ownsView))
                result = await platformServices.ImportNotificationSoundAsync(source, operation.Token);
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested)
        {
            // Cancellation or shutdown may leave a private admitted asset, but
            // neither makes it the current draft or a delivered sound.
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
            InvalidDataException or InvalidOperationException or NotSupportedException or
            DllNotFoundException or EntryPointNotFoundException)
        {
            failure = "The selected audio was not admitted as a notification sound.";
        }
        finally
        {
            try
            {
                await PublishNotificationSoundOnActorAsync(() =>
                {
                    var owns = OwnsNotificationSoundImport(intent, account, accountIntent,
                        capability, operation, ownsView);
                    var status = failure ?? result?.Detail;
                    long statusIntent = intent;
                    if (owns && result is { Succeeded: true, Selection: { IsValid: true } selection })
                    {
                        // The import backend has just verified its retained
                        // content hash. This is a UI receipt, not effect authority.
                        if (selection.Mode == NotificationSoundMode.Imported)
                            RecordImportedSoundAdmission(selection, accepted: true);
                        if (!OwnsNotificationSoundImport(intent, account, accountIntent,
                                capability, operation, ownsView))
                            owns = false;
                    }
                    if (owns && result is { Succeeded: true, Selection: { IsValid: true } selectionForDraft })
                    {
                        SetNotificationSoundDraft(selectionForDraft, ownsView);
                        statusIntent = checked(intent + 1);
                        owns = OwnsNotificationSoundImport(statusIntent, account, accountIntent,
                                   capability, operation, ownsView) &&
                               Equals(DraftNotificationSound, selectionForDraft);
                        if (owns)
                            importedDraftIntentReceipt = statusIntent;
                        status = "Imported sound is ready as a draft. Choose Apply to save it.";
                    }
                    // Only the unchanged, owned draft may receive this status.
                    // Admission remains held until the actor publishes finish.
                    if (owns && status is not null &&
                        OwnsNotificationSoundImport(statusIntent, account, accountIntent,
                            capability, operation, ownsView))
                        StatusText = status;
                });
            }
            finally
            {
                try
                {
                    await PublishNotificationSoundOnActorAsync(() =>
                        FinishNotificationSoundImportOnActor(operation));
                }
                finally
                {
                    // If shutdown or a presentation callback prevented actor
                    // publication, release only this producer's gate slot.
                    // A newer reentrant import must never be cleared here.
                    ReleaseNotificationSoundImportSlot(operation);
                    completion.TrySetResult(true);
                    operation.Dispose();
                }
            }
        }
        return importedDraftIntentReceipt;
    }

    public void RecordNotificationSoundPickerCleanupFailure()
    {
        RequireNotificationSoundActor();
        if (disposed) return;
        AddAudit("TAPAL", "Selected sound file access cleanup incomplete",
            "A local picker grant could not be released; no file path or audio recorded");
    }

    private bool ReleaseNotificationSoundImportSlot(CancellationTokenSource operation)
    {
        lock (notificationSoundImportGate)
        {
            if (!ReferenceEquals(notificationSoundImportCancellation, operation))
                return false;
            notificationSoundImportCancellation = null;
            notificationSoundImportAdmission = false;
            return true;
        }
    }

    private void FinishNotificationSoundImportOnActor(CancellationTokenSource operation)
    {
        RequireNotificationSoundActor();
        try
        {
            // Property callbacks can reenter. Admission still blocks a second
            // import while the busy flag changes and status observers run.
            IsNotificationSoundImportRunning = false;
        }
        finally
        {
            // A throwing PropertyChanging callback must not leave a settled
            // producer permanently busy. The gate release is identity-bound.
            if (isNotificationSoundImportRunning)
            {
                isNotificationSoundImportRunning = false;
                try { OnPropertyChanged(nameof(IsNotificationSoundImportRunning)); }
                catch (Exception) { /* A foreign observer cannot retain ownership. */ }
            }
            if (ReleaseNotificationSoundImportSlot(operation))
                OnPropertyChanged(nameof(CanImportNotificationSound));
        }
    }

    private bool OwnsNotificationSoundImport(
        long intent, AccountNodeViewModel? account, long accountIntent,
        NotificationSoundStatus capability, CancellationTokenSource operation,
        Func<bool> ownsView) =>
        OwnsNotificationSoundIntent(intent) && !operation.IsCancellationRequested &&
        NotificationSoundViewIsCurrent(ownsView) &&
        IsNotificationSoundImportRunning &&
        ReferenceEquals(SelectedAccount, account) &&
        accountIntent == selectedAccountSelectionIntentRevision &&
        ReferenceEquals(NotificationSoundCapability, capability) &&
        CanSelectAppNotificationSound && NotificationSoundCapability.CanImport;

    private async Task PublishNotificationSoundOnActorAsync(Action publish)
    {
        if (disposed) return;
        if (statusPresentationActor is { IsHeadless: true })
        {
            if (statusPresentationActor.IsCurrentActor) publish();
            return;
        }
        if (Dispatcher.UIThread.CheckAccess())
        {
            if (statusPresentationActor is null || statusPresentationActor.IsCurrentActor)
                publish();
            return;
        }
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (!disposed && (statusPresentationActor is null || statusPresentationActor.IsCurrentActor))
                publish();
        });
    }

    private Task CloseNotificationSoundImportOwnership()
    {
        var physical = platformServices is IPlatformPhysicalOwnership routed ? routed.PhysicalPlatformOwner : platformServices;
        if (physical is IProfileSoundAssetSourcePlatform sound) sound.ProfileSoundSource.RequireNotCurrentSelectionProducer();
        CancellationTokenSource? operation;
        Task join;
        lock (notificationSoundImportGate)
        {
            operation = notificationSoundImportCancellation;
            join = notificationSoundImportJoin;
        }
        try { operation?.Cancel(); }
        catch (ObjectDisposedException) { /* Completion already owns release. */ }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // A cancellation callback fault is separate from the actual import
            // producer. Never let that fault bypass the producer join.
            return Task.WhenAll(join, Task.FromException(error));
        }
        return join;
    }

    [RelayCommand]
    private async Task OpenSystemNotificationSoundSettingsAsync()
    {
        if (!CanOpenSystemNotificationSoundSettings)
        {
            StatusText = "This device has no notification sound settings handoff.";
            return;
        }
        StatusText = await platformServices.OpenNotificationSoundSettingsAsync(CancellationToken.None)
            ? "Opened device notification channel settings. Refresh after returning to Tapal."
            : "The device did not open notification channel settings.";
    }

    [RelayCommand]
    private async Task SetSelectedAccountSoundAsync(string? mode)
    {
        RequireNotificationSoundActor();
        if (!CanAdmitNotificationRawAction) return;
        if ((mode == "Use Device" ? !CanResetSelectedAccountSound : !CanSetSelectedAccountSound) ||
            SelectedAccount is null || IsAccountLifecycleBusy || accountSoundSaveAdmission)
        {
            StatusText = "Select an account with a sound choice to change or clear its override.";
            return;
        }
        NotificationSoundSelection? selection = mode switch
        {
            "Use Device" => null,
            "System" => NotificationSoundSelection.System,
            "Tapal Soft" => NotificationSoundSelection.TapalSoft,
            "Silent" => NotificationSoundSelection.Silent,
            "Imported" when DraftNotificationSound.Mode == NotificationSoundMode.Imported =>
                DraftNotificationSound,
            _ => null
        };
        if (mode != "Use Device" && selection is null)
        {
            StatusText = "This sound cannot be assigned on this device; choose a supported sound.";
            return;
        }
        var saveRevision = checked(++accountSoundSaveRevision);
        var accountAtRequest = SelectedAccount!;
        var accountIntent = selectedAccountSelectionIntentRevision;
        var soundIntent = notificationSoundIntentRevision;
        var capabilityAtRequest = NotificationSoundCapability;
        if (selection is not null)
        {
            var admitted = await ValidateNotificationSoundAsync(selection, CancellationToken.None);
            if (disposed || saveRevision != accountSoundSaveRevision ||
                !ReferenceEquals(accountAtRequest, SelectedAccount) ||
                accountIntent != selectedAccountSelectionIntentRevision ||
                soundIntent != notificationSoundIntentRevision ||
                !ReferenceEquals(capabilityAtRequest, NotificationSoundCapability)) return;
            RecordImportedSoundAdmission(selection, admitted);
            if (disposed || saveRevision != accountSoundSaveRevision ||
                !ReferenceEquals(accountAtRequest, SelectedAccount) ||
                accountIntent != selectedAccountSelectionIntentRevision ||
                soundIntent != notificationSoundIntentRevision ||
                !ReferenceEquals(capabilityAtRequest, NotificationSoundCapability)) return;
            if (!admitted)
            {
                StatusText = "This sound cannot be assigned on this device; choose a supported sound.";
                return;
            }
        }
        var accountId = accountAtRequest.Id;
        accountSoundSaveAdmission = true;
        string outcome = "Account sound choice was not confirmed; review account settings.";
        var acknowledged = false;
        try
        {
            IsAccountLifecycleBusy = true;
            if (disposed || saveRevision != accountSoundSaveRevision ||
                !ReferenceEquals(accountAtRequest, SelectedAccount) ||
                accountIntent != selectedAccountSelectionIntentRevision ||
                soundIntent != notificationSoundIntentRevision ||
                !ReferenceEquals(capabilityAtRequest, NotificationSoundCapability))
                return;
            var updated = await accountConfigurationStore.UpdateAsync(
                accountId, account => account with { SoundOverride = selection }, CancellationToken.None);
            if (updated is not null)
            {
                acknowledged = true;
                outcome = "Account sound choice saved; future mail reminders need device schedule review.";
                await ReloadAccountsAsync(CancellationToken.None);
                var reconciled = await ReconcileNativeMailReminderScheduleAsync(CancellationToken.None);
                if (reconciled)
                    outcome = "Account sound choice saved and future mail reminders reconciled.";
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
            InvalidDataException or InvalidOperationException or NotSupportedException)
        {
            // A post-write refresh failure does not revoke the acknowledged
            // account preference; the reminder schedule remains unconfirmed.
        }
        finally
        {
            try
            {
                await PublishNotificationSoundOnActorAsync(() =>
                {
                    var releaseTransition = Interlocked.Read(
                        ref providerContentRecoveryLifecycleTransitionVersion);
                    try
                    {
                        try { IsAccountLifecycleBusy = false; }
                        catch (Exception error) when (error is not OutOfMemoryException)
                        {
                            // A foreign PropertyChanging callback may throw
                            // before Toolkit stores false. Recover only if no
                            // newer lifecycle transition or sound save owns
                            // the still-busy backing field. A stored false or
                            // an advanced transition must not be replayed.
                            if (saveRevision == accountSoundSaveRevision &&
                                Interlocked.Read(ref providerContentRecoveryLifecycleTransitionVersion) ==
                                    releaseTransition && IsAccountLifecycleBusy)
                            {
                                isAccountLifecycleBusy = false;
                                AdvanceProviderContentRecoveryLifecycleTransition();
                                try { NotifyMessageUndoChanged(); }
                                catch (Exception) { /* Finish remaining owned notifications. */ }
                                if (Interlocked.Read(ref providerContentRecoveryLifecycleTransitionVersion) ==
                                    releaseTransition + 1 && !IsAccountLifecycleBusy)
                                {
                                    try { NotifyProviderContentRecoveryCommands(); }
                                    catch (Exception) { /* Busy state is already stored. */ }
                                }
                                if (Interlocked.Read(ref providerContentRecoveryLifecycleTransitionVersion) ==
                                    releaseTransition + 1 && !IsAccountLifecycleBusy)
                                {
                                    try { OnPropertyChanged(nameof(IsAccountLifecycleBusy)); }
                                    catch (Exception) { /* No observer may retain the save admission. */ }
                                }
                            }
                        }
                    }
                    finally { accountSoundSaveAdmission = false; }
                    if (acknowledged && !disposed)
                        AddAudit("User", "Account notification sound choice saved",
                            "One account; no audio or account name recorded");
                    if (disposed || saveRevision != accountSoundSaveRevision ||
                        Interlocked.Read(ref providerContentRecoveryLifecycleTransitionVersion) !=
                            releaseTransition + 1 ||
                        !string.Equals(SelectedAccount?.Id, accountId, StringComparison.Ordinal)) return;
                    StatusText = outcome;
                });
            }
            finally
            {
                // If presentation was skipped during shutdown, release the
                // private admission without clearing a newer reentrant save.
                if (saveRevision == accountSoundSaveRevision)
                    accountSoundSaveAdmission = false;
            }
        }
    }

    private static NotificationSoundSelection EffectiveSound(
        NotificationPreferences preferences,
        StoredImapSmtpAccount? account = null) =>
        NotificationPreferenceService.EffectiveSound(preferences, account);

    // A digest inherits an account sound only when every included item names
    // the same nonblank account. Unknown or mixed scope uses the device choice.
    private static string? SingleNotificationAccountId(IEnumerable<string?> accountIds)
    {
        string? single = null;
        var found = false;
        foreach (var accountId in accountIds)
        {
            if (string.IsNullOrWhiteSpace(accountId) ||
                (found && !string.Equals(single, accountId, StringComparison.Ordinal)))
                return null;
            single = accountId;
            found = true;
        }
        return found ? single : null;
    }

    private async Task<NotificationSoundSelection> SoundForSingleAccountAsync(
        NotificationPreferences preferences, string? accountId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(accountId)) return EffectiveSound(preferences);
        // Read the persisted account record rather than a selected UI node.
        // A local archive or unknown ID has no account override.
        var accounts = await accountConfigurationStore.ListAsync(cancellationToken);
        return EffectiveSound(preferences,
            accounts.FirstOrDefault(account =>
                string.Equals(account.AccountId, accountId, StringComparison.Ordinal)));
    }
}
