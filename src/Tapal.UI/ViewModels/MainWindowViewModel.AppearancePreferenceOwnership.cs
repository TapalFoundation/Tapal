using Tapal.App.Services;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private long appearanceThemeAssignmentRevision;
    private long appearanceMotionAssignmentRevision;
    private long appearanceContrastAssignmentRevision;
    private const int ThemeNotificationDebt = 1;
    private const int DensityNotificationDebt = 2;
    private const int MotionNotificationDebt = 4;
    private const int ContrastNotificationDebt = 8;
    private const int LanguageNotificationDebt = 16;
    private int appearanceNotificationDebt;
    private int appearanceNotificationDebtNoticeActive;
    private int appearanceNotificationDebtReplayActive;

    public ThemeMode SelectedThemeMode
    {
        get => selectedThemeMode;
        set => SetManualAppearanceValue(
            (owner, edit) => TryStoreThemeMode(value, owner,
                persist: true, edit: edit));
    }

    public bool IsReducedMotionEnabled
    {
        get => isReducedMotionEnabled;
        set => SetManualAppearanceValue(
            (owner, edit) => TryStoreReducedMotion(value, hasOverride: true,
                stillOwns: owner, persist: true, edit: edit));
    }

    public bool IsHighContrastEnabled
    {
        get => isHighContrastEnabled;
        set => SetManualAppearanceValue(
            (owner, edit) => TryStoreHighContrast(value, owner,
                persist: true, edit: edit));
    }

    private void SetManualAppearanceValue(
        Func<Func<bool>, long, bool> store)
    {
        // The public edit revokes a pending reset before PropertyChanging,
        // even when the requested value equals the displayed one.
        var edit = Interlocked.Increment(ref appearancePreferenceEditRevision);
        bool Owns() => !disposed && !Volatile.Read(ref startupShutdownRequested) &&
            edit == Volatile.Read(ref appearancePreferenceEditRevision);
        if (mailContentActorHandoffUnavailable)
        {
            if (Owns()) Volatile.Write(ref appearancePreferenceProjectionHeld, 1);
            return;
        }
        if (statusPresentationActor is { IsCurrentActor: false })
        {
            _ = PublishManualAppearanceValueAsync(store, edit, Owns);
            return;
        }
        try
        {
            if (Owns()) _ = store(Owns, edit);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (Owns()) Volatile.Write(ref appearancePreferenceProjectionHeld, 1);
            _ = ReportAppearancePreferenceHoldAsync(edit,
                "Appearance changed, but this view could not confirm it. Reopen Settings.",
                error.GetType().Name);
        }
    }

    private async Task PublishManualAppearanceValueAsync(
        Func<Func<bool>, long, bool> store, long edit, Func<bool> owns)
    {
        try
        {
            var committed = await PublishMailContentRefreshProjectionAsync(
                () => owns() && store(owns, edit),
                CancellationToken.None).ConfigureAwait(false);
            if (!committed && owns())
                Volatile.Write(ref appearancePreferenceProjectionHeld, 1);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (owns()) Volatile.Write(ref appearancePreferenceProjectionHeld, 1);
            await ReportAppearancePreferenceHoldAsync(edit,
                "Appearance changed, but this view could not confirm it. Reopen Settings.",
                error.GetType().Name).ConfigureAwait(false);
        }
    }

    private bool TryStoreThemeMode(
        ThemeMode value, Func<bool> stillOwns, bool persist, long edit = 0)
    {
        var assignment = Interlocked.Increment(ref appearanceThemeAssignmentRevision);
        bool Owns() => stillOwns() &&
            assignment == Volatile.Read(ref appearanceThemeAssignmentRevision);
        if (!Owns()) return false;
        if (selectedThemeMode != value)
        {
            OnPropertyChanging(nameof(SelectedThemeMode));
            if (!Owns()) return false;
            selectedThemeMode = value;
            try { OnSelectedThemeModeChanged(value); }
            catch
            {
                TryNotifyCurrentAppearanceField(
                    nameof(SelectedThemeMode), selectedThemeMode == value,
                    ThemeNotificationDebt);
                if (selectedThemeMode == value)
                    MarkAppearanceNotificationDebt(ThemeNotificationDebt);
                throw;
            }
            if (!Owns())
            {
                TryNotifyCurrentAppearanceField(
                    nameof(SelectedThemeMode), selectedThemeMode == value,
                    ThemeNotificationDebt);
                return false;
            }
            NotifyAppearanceFieldOrMarkDebt(
                nameof(SelectedThemeMode), ThemeNotificationDebt);
            if (!Owns()) return false;
        }
        if (persist && initialized && edit == Volatile.Read(ref appearancePreferenceEditRevision))
        {
            AddAudit("User", "Appearance changed", $"{ThemeModeLabel} theme");
            if (Owns()) _ = StartAppearanceSaveOnActor(edit);
        }
        return Owns();
    }

    private bool TryStoreReducedMotion(
        bool value, bool hasOverride, Func<bool> stillOwns,
        bool persist, long edit = 0)
    {
        var assignment = Interlocked.Increment(ref appearanceMotionAssignmentRevision);
        bool Owns() => stillOwns() &&
            assignment == Volatile.Read(ref appearanceMotionAssignmentRevision);
        if (!Owns()) return false;
        var valueChanged = isReducedMotionEnabled != value;
        if (valueChanged)
        {
            OnPropertyChanging(nameof(IsReducedMotionEnabled));
            if (!Owns()) return false;
        }
        if (!Owns()) return false;
        isReducedMotionEnabled = value;
        hasReducedMotionOverride = hasOverride;
        if (valueChanged)
        {
            try { OnIsReducedMotionEnabledChanged(value); }
            catch
            {
                TryNotifyCurrentAppearanceField(
                    nameof(IsReducedMotionEnabled),
                    isReducedMotionEnabled == value && hasReducedMotionOverride == hasOverride,
                    MotionNotificationDebt);
                if (isReducedMotionEnabled == value &&
                    hasReducedMotionOverride == hasOverride)
                    MarkAppearanceNotificationDebt(MotionNotificationDebt);
                throw;
            }
            if (!Owns())
            {
                TryNotifyCurrentAppearanceField(
                    nameof(IsReducedMotionEnabled),
                    isReducedMotionEnabled == value && hasReducedMotionOverride == hasOverride,
                    MotionNotificationDebt);
                return false;
            }
            NotifyAppearanceFieldOrMarkDebt(
                nameof(IsReducedMotionEnabled), MotionNotificationDebt);
            if (!Owns()) return false;
        }
        if (persist && initialized && edit == Volatile.Read(ref appearancePreferenceEditRevision))
        {
            AddAudit("User", "Appearance changed",
                value ? "Reduced motion" : "Standard motion");
            if (Owns()) _ = StartAppearanceSaveOnActor(edit);
        }
        return Owns();
    }

    private bool TryStoreHighContrast(
        bool value, Func<bool> stillOwns, bool persist, long edit = 0)
    {
        var assignment = Interlocked.Increment(ref appearanceContrastAssignmentRevision);
        bool Owns() => stillOwns() &&
            assignment == Volatile.Read(ref appearanceContrastAssignmentRevision);
        if (!Owns()) return false;
        if (isHighContrastEnabled != value)
        {
            OnPropertyChanging(nameof(IsHighContrastEnabled));
            if (!Owns()) return false;
            isHighContrastEnabled = value;
            try { OnIsHighContrastEnabledChanged(value); }
            catch
            {
                TryNotifyCurrentAppearanceField(
                    nameof(IsHighContrastEnabled), isHighContrastEnabled == value,
                    ContrastNotificationDebt);
                if (isHighContrastEnabled == value)
                    MarkAppearanceNotificationDebt(ContrastNotificationDebt);
                throw;
            }
            if (!Owns())
            {
                TryNotifyCurrentAppearanceField(
                    nameof(IsHighContrastEnabled), isHighContrastEnabled == value,
                    ContrastNotificationDebt);
                return false;
            }
            NotifyAppearanceFieldOrMarkDebt(
                nameof(IsHighContrastEnabled), ContrastNotificationDebt);
            if (!Owns()) return false;
        }
        if (persist && initialized && edit == Volatile.Read(ref appearancePreferenceEditRevision))
        {
            AddAudit("User", "Appearance changed",
                value ? "High contrast" : "Standard contrast");
            if (Owns()) _ = StartAppearanceSaveOnActor(edit);
        }
        return Owns();
    }

    private void NotifyAppearanceFieldOrMarkDebt(string propertyName, int debt)
    {
        try { OnPropertyChanged(propertyName); }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            MarkAppearanceNotificationDebt(debt);
            throw;
        }
    }

    private void TryNotifyCurrentAppearanceField(
        string propertyName, bool current, int debt)
    {
        if (!current || disposed ||
            statusPresentationActor is { IsCurrentActor: false }) return;
        try { OnPropertyChanged(propertyName); }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            MarkAppearanceNotificationDebt(debt);
            System.Diagnostics.Debug.WriteLine(
                $"Appearance field notification held: {error.GetType().Name}");
        }
    }

    private void MarkAppearanceNotificationDebt(int debt)
    {
        Interlocked.Or(ref appearanceNotificationDebt, debt);
        Volatile.Write(ref appearancePreferenceProjectionHeld, 1);
        if (disposed || statusPresentationActor is { IsCurrentActor: false } ||
            Interlocked.Exchange(ref appearanceNotificationDebtNoticeActive, 1) != 0)
            return;
        try
        {
            // This is the current stored field's notification obligation, not
            // the superseded setter's effect receipt. A newer equal edit may
            // have retained the same value without completing these callbacks.
            try { OnPropertyChanged(nameof(ViewingSettingsOverviewState)); }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                System.Diagnostics.Debug.WriteLine(
                    $"Appearance held notice deferred: {error.GetType().Name}");
            }
            try { NotifySettingsOverviewChanged(); }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                System.Diagnostics.Debug.WriteLine(
                    $"Appearance overview notice deferred: {error.GetType().Name}");
            }
        }
        finally { Volatile.Write(ref appearanceNotificationDebtNoticeActive, 0); }
    }

    private bool TryReplayAppearanceNotificationDebt(Func<bool> stillOwns)
    {
        if (!stillOwns() ||
            statusPresentationActor is { IsCurrentActor: false }) return false;
        if (Volatile.Read(ref appearanceNotificationDebt) == 0) return true;
        if (Interlocked.Exchange(ref appearanceNotificationDebtReplayActive, 1) != 0)
            return false;
        try
        {
            // One bounded pass. Remove each bit before the callback so a
            // reentrant failed notification can add it back without being
            // erased by an older tail. A changed assignment keeps the debt.
            foreach (var bit in new[] { ThemeNotificationDebt,
                         DensityNotificationDebt, MotionNotificationDebt,
                         ContrastNotificationDebt, LanguageNotificationDebt })
            {
                if ((Volatile.Read(ref appearanceNotificationDebt) & bit) == 0)
                    continue;
                if (!stillOwns()) return false;
                var edit = Volatile.Read(ref appearancePreferenceEditRevision);
                var assignment = bit switch
                {
                    ThemeNotificationDebt => Volatile.Read(ref appearanceThemeAssignmentRevision),
                    DensityNotificationDebt => Volatile.Read(ref selectedDensityAssignmentRevision),
                    MotionNotificationDebt => Volatile.Read(ref appearanceMotionAssignmentRevision),
                    LanguageNotificationDebt => Volatile.Read(ref appearanceLanguageAssignmentRevision),
                    _ => Volatile.Read(ref appearanceContrastAssignmentRevision)
                };
                Interlocked.And(ref appearanceNotificationDebt, ~bit);
                try
                {
                    switch (bit)
                    {
                        case ThemeNotificationDebt:
                            OnSelectedThemeModeChanged(selectedThemeMode);
                            OnPropertyChanged(nameof(SelectedThemeMode));
                            break;
                        case DensityNotificationDebt:
                            OnSelectedDensityChanged(selectedDensity, persist: false,
                                stillOwns);
                            OnPropertyChanged(nameof(SelectedDensity));
                            break;
                        case MotionNotificationDebt:
                            OnIsReducedMotionEnabledChanged(isReducedMotionEnabled);
                            OnPropertyChanged(nameof(IsReducedMotionEnabled));
                            break;
                        case LanguageNotificationDebt:
                            if (!NotifyLocalizationPresentation(stillOwns))
                            { MarkAppearanceNotificationDebt(bit); return false; }
                            break;
                        default:
                            OnIsHighContrastEnabledChanged(isHighContrastEnabled);
                            OnPropertyChanged(nameof(IsHighContrastEnabled));
                            break;
                    }
                }
                catch (Exception error) when (error is not OutOfMemoryException)
                {
                    MarkAppearanceNotificationDebt(bit);
                    System.Diagnostics.Debug.WriteLine(
                        $"Appearance notification replay held: {error.GetType().Name}");
                    return false;
                }
                var currentAssignment = bit switch
                {
                    ThemeNotificationDebt => Volatile.Read(ref appearanceThemeAssignmentRevision),
                    DensityNotificationDebt => Volatile.Read(ref selectedDensityAssignmentRevision),
                    MotionNotificationDebt => Volatile.Read(ref appearanceMotionAssignmentRevision),
                    LanguageNotificationDebt => Volatile.Read(ref appearanceLanguageAssignmentRevision),
                    _ => Volatile.Read(ref appearanceContrastAssignmentRevision)
                };
                if (!stillOwns() ||
                    edit != Volatile.Read(ref appearancePreferenceEditRevision) ||
                    assignment != currentAssignment)
                {
                    MarkAppearanceNotificationDebt(bit);
                    return false;
                }
            }
            return stillOwns() && Volatile.Read(ref appearanceNotificationDebt) == 0;
        }
        finally { Volatile.Write(ref appearanceNotificationDebtReplayActive, 0); }
    }

    private sealed record AppearanceSaveSnapshot(
        string ThemeMode, string Density, bool? ReducedMotion, bool HighContrast, string? UiLanguageTag);

    private AppearanceSaveSnapshot CaptureAppearanceSaveSnapshot() => new(
        SelectedThemeMode.ToString(), DensityLabel,
        hasReducedMotionOverride ? IsReducedMotionEnabled : null,
        IsHighContrastEnabled, shellLocalization.SelectedLanguageTag);

    private bool OwnsAppearancePreferenceOperation(
        FilesPageProducerCoordinator.Flight flight, long edit) =>
        !disposed && !Volatile.Read(ref startupShutdownRequested) &&
        flight.IsCurrent &&
        edit == Volatile.Read(ref appearancePreferenceEditRevision);

    private bool TryStoreAppearanceProjectionHold(
        bool held, Func<bool> stillOwns, bool forceNotification = false)
    {
        if (!stillOwns()) return false;
        if (!held && !TryReplayAppearanceNotificationDebt(stillOwns))
            return false;
        var value = held ? 1 : 0;
        if (Volatile.Read(ref appearancePreferenceProjectionHeld) == value &&
            !forceNotification)
            return stillOwns();
        Volatile.Write(ref appearancePreferenceProjectionHeld, value);
        try
        {
            OnPropertyChanged(nameof(ViewingSettingsOverviewState));
            if (!stillOwns()) return false;
            NotifySettingsOverviewChanged(stillOwns);
            if (!stillOwns()) return false;
            return NotifyInterfaceLanguageCommandAvailability(stillOwns);
        }
        catch
        {
            if (stillOwns())
                Volatile.Write(ref appearancePreferenceProjectionHeld, 1);
            throw;
        }
    }

    private void QueueOwnedAppearancePreferenceSave(bool userDensityIntent)
    {
        if (!initialized ||
            (!userDensityIntent && applyingAppearancePreferences) ||
            applyingPlatformReducedMotionPreference)
            return;

        // Reserve before any actor handoff, including an equal nested edit.
        var edit = Interlocked.Increment(ref appearancePreferenceEditRevision);
        if (mailContentActorHandoffUnavailable || disposed ||
            Volatile.Read(ref startupShutdownRequested))
        {
            if (edit == Volatile.Read(ref appearancePreferenceEditRevision))
                Volatile.Write(ref appearancePreferenceProjectionHeld, 1);
            return;
        }
        if (statusPresentationActor is { IsCurrentActor: false })
        {
            _ = QueueAppearanceSaveOnActorAsync(edit);
            return;
        }
        _ = StartAppearanceSaveOnActor(edit);
    }

    private async Task QueueAppearanceSaveOnActorAsync(long edit)
    {
        Task? producer = null;
        try
        {
            var admitted = await JoinStartedPreferenceProducerAsync(() =>
                PublishMailContentRefreshProjectionAsync(() =>
            {
                if (disposed || mailContentActorHandoffUnavailable ||
                    edit != Volatile.Read(ref appearancePreferenceEditRevision))
                    return false;
                producer = StartAppearanceSaveOnActor(edit);
                return true;
            }, CancellationToken.None), () => producer).ConfigureAwait(false);
            if (!admitted && edit == Volatile.Read(ref appearancePreferenceEditRevision))
            {
                Volatile.Write(ref appearancePreferenceProjectionHeld, 1);
                await ReportAppearancePreferenceHoldAsync(edit,
                    "Appearance settings could not reach the current view. Reopen Settings.",
                    "ActorAdmissionHeld").ConfigureAwait(false);
            }
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (edit == Volatile.Read(ref appearancePreferenceEditRevision))
                Volatile.Write(ref appearancePreferenceProjectionHeld, 1);
            await ReportAppearancePreferenceHoldAsync(edit,
                "Appearance settings could not reach the current view. Reopen Settings.",
                error.GetType().Name).ConfigureAwait(false);
            System.Diagnostics.Debug.WriteLine(
                $"Appearance save admission held: {error.GetType().Name}");
        }
    }

    private Task StartAppearanceSaveOnActor(long edit)
    {
        if (statusPresentationActor is { IsCurrentActor: false })
            throw new StatusPresentationAffinityException();
        if (edit != Volatile.Read(ref appearancePreferenceEditRevision))
            return Task.CompletedTask;

        // Capture all five appearance intentions on one actor turn before TryStartLatest can
        // cancel an older flight and invoke a reentrant callback.
        var snapshot = CaptureAppearanceSaveSnapshot();
        var start = appearancePreferenceProducers.TryStartLatest(flight =>
            RunAppearanceSaveAsync(flight, edit, snapshot));
        if (start.Producer is not null) return start.Producer;
        if (edit == Volatile.Read(ref appearancePreferenceEditRevision))
        {
            _ = TryStoreAppearanceProjectionHold(true,
                () => edit == Volatile.Read(ref appearancePreferenceEditRevision));
            _ = ReportAppearancePreferenceHoldAsync(edit,
                "Appearance settings are busy or closing. Retry the current choice.",
                start.Admission.ToString());
        }
        return Task.CompletedTask;
    }

    private async Task RunAppearanceSaveAsync(
        FilesPageProducerCoordinator.Flight flight, long edit,
        AppearanceSaveSnapshot snapshot)
    {
        var acquired = false;
        var acknowledged = false;
        Exception? uncertainty = null;
        try
        {
            await appearancePreferenceSaveLock.WaitAsync(flight.Token)
                .ConfigureAwait(false);
            acquired = true;
            if (!OwnsAppearancePreferenceOperation(flight, edit)) return;
            // A cancellation after this point cannot assert that the write
            // did not happen. Its receipt describes only the durable effect.
            try
            {
                _ = await appearancePreferenceService.SaveAsync(
                    snapshot.ThemeMode, snapshot.Density,
                    snapshot.ReducedMotion, snapshot.HighContrast, snapshot.UiLanguageTag,
                    CancellationToken.None).ConfigureAwait(false);
                acknowledged = true;
                Volatile.Write(ref appearancePreferenceLastDurableReceipt,
                    new AppearancePreferenceDurableReceipt(edit, false, true, null));
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                uncertainty = error;
                Volatile.Write(ref appearancePreferenceLastDurableReceipt,
                    new AppearancePreferenceDurableReceipt(
                        edit, false, false, error.GetType().Name));
            }
        }
        catch (OperationCanceledException) when (flight.Token.IsCancellationRequested)
        {
            // The file gate was not acquired for this superseded request.
            return;
        }
        finally
        {
            if (acquired) appearancePreferenceSaveLock.Release();
        }

        if (!OwnsAppearancePreferenceOperation(flight, edit)) return;
        if (uncertainty is not null)
        {
            await ReportAppearancePreferenceHoldAsync(edit,
                "Appearance settings could not be confirmed. Reopen Settings to verify them.",
                uncertainty.GetType().Name).ConfigureAwait(false);
            return;
        }
        if (!acknowledged) return;
        try
        {
            var projected = await PublishMailContentRefreshProjectionAsync(() =>
            {
                bool Owns() => OwnsAppearancePreferenceOperation(flight, edit);
                return Owns() && TryStoreAppearanceProjectionHold(false, Owns);
            }, flight.Token).ConfigureAwait(false);
            if (!projected && OwnsAppearancePreferenceOperation(flight, edit))
                await ReportAppearancePreferenceHoldAsync(edit,
                    "Appearance was saved, but this view could not confirm it. Reopen Settings.",
                    "ProjectionHeld").ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (OwnsAppearancePreferenceOperation(flight, edit))
                await ReportAppearancePreferenceHoldAsync(edit,
                    "Appearance was saved, but this view could not confirm it. Reopen Settings.",
                    error.GetType().Name).ConfigureAwait(false);
        }
    }

    private Task ResetOwnedAppearancePreferencesAsync(CancellationToken cancellationToken)
    {
        // A full reset supersedes an earlier Viewing Reset's captured density
        // write before either operation waits on the shared appearance gate.
        var edit = Interlocked.Increment(ref appearancePreferenceEditRevision);
        if (mailContentActorHandoffUnavailable || disposed ||
            Volatile.Read(ref startupShutdownRequested))
        {
            if (edit == Volatile.Read(ref appearancePreferenceEditRevision))
                Volatile.Write(ref appearancePreferenceProjectionHeld, 1);
            return Task.CompletedTask;
        }
        if (statusPresentationActor is { IsCurrentActor: false })
            return QueueAppearanceResetOnActorAsync(cancellationToken, edit);
        return StartAppearanceResetOnActor(cancellationToken, edit);
    }

    private async Task QueueAppearanceResetOnActorAsync(
        CancellationToken cancellationToken, long edit)
    {
        Task? producer = null;
        try
        {
            var admitted = await JoinStartedPreferenceProducerAsync(() =>
                PublishMailContentRefreshProjectionAsync(() =>
            {
                if (disposed || mailContentActorHandoffUnavailable ||
                    cancellationToken.IsCancellationRequested ||
                    edit != Volatile.Read(ref appearancePreferenceEditRevision))
                    return false;
                producer = StartAppearanceResetOnActor(cancellationToken, edit);
                return true;
            }, cancellationToken), () => producer).ConfigureAwait(false);
            if (!admitted && edit == Volatile.Read(ref appearancePreferenceEditRevision))
            {
                Volatile.Write(ref appearancePreferenceProjectionHeld, 1);
                await ReportAppearancePreferenceHoldAsync(edit,
                    "Appearance reset could not reach the current view. Reopen Settings.",
                    "ActorAdmissionHeld").ConfigureAwait(false);
            }
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (edit == Volatile.Read(ref appearancePreferenceEditRevision))
                Volatile.Write(ref appearancePreferenceProjectionHeld, 1);
            await ReportAppearancePreferenceHoldAsync(edit,
                "Appearance reset could not reach the current view. Reopen Settings.",
                error.GetType().Name).ConfigureAwait(false);
            System.Diagnostics.Debug.WriteLine(
                $"Appearance reset admission held: {error.GetType().Name}");
        }
    }

    private Task StartAppearanceResetOnActor(
        CancellationToken cancellationToken, long edit)
    {
        if (statusPresentationActor is { IsCurrentActor: false })
            throw new StatusPresentationAffinityException();
        if (edit != Volatile.Read(ref appearancePreferenceEditRevision) ||
            cancellationToken.IsCancellationRequested)
            return Task.CompletedTask;
        var start = appearancePreferenceProducers.TryStartLatest(flight =>
            RunAppearanceResetAsync(flight, edit, cancellationToken));
        if (start.Producer is not null) return start.Producer;
        if (edit == Volatile.Read(ref appearancePreferenceEditRevision))
        {
            _ = TryStoreAppearanceProjectionHold(true,
                () => edit == Volatile.Read(ref appearancePreferenceEditRevision));
            _ = ReportAppearancePreferenceHoldAsync(edit,
                "Appearance reset is busy or closing. Retry before relying on defaults.",
                start.Admission.ToString());
        }
        return Task.CompletedTask;
    }

    private async Task RunAppearanceResetAsync(
        FilesPageProducerCoordinator.Flight flight, long edit,
        CancellationToken admissionToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            flight.Token, admissionToken);
        AppearancePreferences? acknowledged = null;
        Exception? uncertainty = null;
        var acquired = false;
        try
        {
            await appearancePreferenceSaveLock.WaitAsync(linked.Token)
                .ConfigureAwait(false);
            acquired = true;
            if (!OwnsAppearancePreferenceOperation(flight, edit) ||
                linked.IsCancellationRequested) return;
            try
            {
                acknowledged = await appearancePreferenceService.ResetAsync(
                    CancellationToken.None).ConfigureAwait(false);
                Volatile.Write(ref appearancePreferenceLastDurableReceipt,
                    new AppearancePreferenceDurableReceipt(edit, true, true, null));
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                uncertainty = error;
                Volatile.Write(ref appearancePreferenceLastDurableReceipt,
                    new AppearancePreferenceDurableReceipt(
                        edit, true, false, error.GetType().Name));
            }
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested)
        {
            return;
        }
        finally
        {
            if (acquired) appearancePreferenceSaveLock.Release();
        }

        if (!OwnsAppearancePreferenceOperation(flight, edit)) return;
        if (uncertainty is not null)
        {
            await ReportAppearancePreferenceHoldAsync(edit,
                "Appearance reset could not be confirmed. Reopen Settings to verify it.",
                uncertainty.GetType().Name).ConfigureAwait(false);
            return;
        }
        if (acknowledged is null) return;
        try
        {
            var projected = await PublishMailContentRefreshProjectionAsync(() =>
            {
                bool Owns() => OwnsAppearancePreferenceOperation(flight, edit);
                if (!Owns()) return false;
                if (!TryStoreAppearanceProjectionHold(false, Owns))
                    return false;
                if (!ApplyAppearancePreferences(acknowledged, Owns) ||
                    !Owns()) return false;
                _ = SetStatusText("Appearance settings reset", _ => Owns());
                if (!Owns()) return false;
                AddAudit("User", "Appearance reset",
                    "Default appearance restored");
                return Owns();
            }, linked.Token).ConfigureAwait(false);
            if (!projected && OwnsAppearancePreferenceOperation(flight, edit))
                await ReportAppearancePreferenceHoldAsync(edit,
                    "Appearance defaults were saved, but this view could not confirm them. Reopen Settings.",
                    "ProjectionHeld").ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            await ReportAppearancePreferenceHoldAsync(edit,
                "Appearance defaults were saved, but this view could not confirm them. Reopen Settings.",
                error.GetType().Name).ConfigureAwait(false);
        }
    }

    private async Task ReportAppearancePreferenceHoldAsync(
        long edit, string headline, string errorType)
    {
        try
        {
            _ = await PublishMailContentRefreshProjectionAsync(() =>
            {
                bool Owns() => !disposed &&
                    edit == Volatile.Read(ref appearancePreferenceEditRevision);
                if (!Owns()) return false;
                if (!TryStoreAppearanceProjectionHold(true, Owns,
                        forceNotification: true))
                    return false;
                if (!SetStatusText(headline, _ => Owns())) return false;
                if (Owns())
                    AddAudit("TAPAL", "Appearance settings held", errorType);
                return Owns();
            }, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception reportError) when (reportError is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine(
                $"Appearance preference hold report failed: {reportError.GetType().Name}");
        }
    }
}
