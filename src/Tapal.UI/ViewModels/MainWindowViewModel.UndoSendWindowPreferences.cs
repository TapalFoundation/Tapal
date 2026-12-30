using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Tapal.App.Services;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private readonly UndoSendWindowPreferenceService undoSendWindowPreferenceService;
    private int activeUndoSendWindowSeconds = UndoSendWindowPreferenceService.DefaultSeconds;
    private bool undoSendWindowPreferenceReady;

    private string undoSendWindowDraftSeconds =
        UndoSendWindowPreferenceService.DefaultSeconds.ToString(CultureInfo.InvariantCulture);
    private long undoSendWindowDraftIntentRevision;
    private long undoSendWindowDraftAssignmentRevision;

    public string UndoSendWindowDraftSeconds
    {
        get => undoSendWindowDraftSeconds;
        set
        {
            // Every raw edit attempt, including equality and ABA, owns a newer
            // choice before any actor or property callback can reenter.
            var intent = Interlocked.Increment(ref undoSendWindowDraftIntentRevision);
            if (undoSendRecoveryClosed || disposed) return;
            BeginUndoSendRawIngress(intent, value);
            Exception? first = null;
            try
            {
                CaptureAcceptedUndoSendRaw(intent); // requested and backing captured BEFORE callbacks
                _ = TrySetUndoSendWindowDraftSeconds(value, intent);
            }
            catch (Exception error) { first = error; undoSendRecoveryOriginalFailure ??= error; throw; }
            finally
            {
                EndUndoSendRawIngress();
                try { if (OwnsUndoSendRecoveryInput && undoSendRawIngressDepth == 0) NotifyUndoSendRecovery(); }
                catch (Exception reporting) when (first is not null)
                { undoSendRecoveryNotificationFailure ??= reporting; undoSendRecoveryNotificationDebt = true; }
            }
        }
    }

    private bool TrySetUndoSendWindowDraftSeconds(string value, long originalIntent)
    {
        var capturedBeforeNotifications = false;
        var applied = TrySetMailRefreshField(ref undoSendWindowDraftSeconds, value,
            nameof(UndoSendWindowDraftSeconds), ref undoSendWindowDraftAssignmentRevision,
            () => Volatile.Read(ref undoSendWindowDraftAssignmentRevision),
            () => !undoSendRecoveryClosed && (statusPresentationActor is null || statusPresentationActor.IsCurrentActor) &&
                !disposed && Volatile.Read(ref undoSendWindowDraftIntentRevision) == originalIntent,
            current =>
            {
                if (!current()) return;
                CaptureAcceptedUndoSendRaw(originalIntent); capturedBeforeNotifications = true;
                if (current()) OnPropertyChanged(nameof(UndoSendWindowPreview));
            });
        // Equality returns before the generic changed callback; it still owns a
        // newer explicit raw choice. A superseded outer store cannot republish.
        if (applied && !capturedBeforeNotifications &&
            originalIntent == Volatile.Read(ref undoSendWindowDraftIntentRevision))
            CaptureAcceptedUndoSendRaw(originalIntent);
        return applied;
    }

    [ObservableProperty]
    private string undoSendWindowStatus = "Loading this device's Undo Send setting.";

    public string UndoSendWindowPreview =>
        int.TryParse(UndoSendWindowDraftSeconds, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) &&
        UndoSendWindowPreferenceService.IsAllowed(seconds)
            ? $"Preview: applying this setting would hold each new immediate send for {seconds} seconds while its Undo notice stays visible. Undo can cancel only before provider dispatch; it cannot recall delivered mail. Send Later has a separate cancellation window."
            : "Choose 5, 10, 20, or 30 seconds. No setting change affects a send already held.";

    private static bool IsUndoSendPreferenceFailure(Exception exception) =>
        IsPrivateDocumentFailure(exception) || exception is NotSupportedException;

    private void HoldInterruptedUndoSendReset(UndoSendWindowRepairHoldException exception)
    {
        RecordUndoSendRecoveryLoadHeld();
        undoSendWindowPreferenceReady = false;
        var previous = exception.RetainedPreviousPath is { } retained
            ? $" The previous file was kept at {retained}."
            : " The repair journal records any moved entry; its bytes have not been confirmed as the rejected setting.";
        UndoSendWindowStatus = $"Undo Send setting repair is incomplete. New immediate sends stay held. Close Tapal and inspect {exception.JournalPath}.{previous} Restore or retain the previous file before clearing the journal and reopening Tapal.";
        AddAudit("TAPAL", "Undo Send setting repair held", "Interrupted private setting repair");
    }

    private async Task LoadUndoSendWindowPreferencesAsync(CancellationToken cancellationToken)
    {
        var originalDraftIntent = Volatile.Read(ref undoSendWindowDraftIntentRevision);
        var originalActionIntake = undoSendOriginalActionIntakeRevision;
        try
        {
            var actual = undoSendWindowPreferenceService.LoadAsync(cancellationToken);
            undoSendInitialReadTask = actual;
            var saved = await actual;
            // A delayed initial read remains historical when an explicit
            // original Apply/Reset has already admitted a newer choice.
            if (originalActionIntake != undoSendOriginalActionIntakeRevision) return;
            RecordUndoSendRecoveryLoadReturn(saved);
            activeUndoSendWindowSeconds = saved.Seconds;
            undoSendWindowPreferenceReady = true;
            // An automatic initial read cannot replace any earlier raw edit or
            // explicit Apply/Reset choice, even when it began after that choice.
            if (originalDraftIntent == 0)
                _ = TrySetUndoSendWindowDraftSeconds(
                    saved.Seconds.ToString(CultureInfo.InvariantCulture), originalDraftIntent);
            UndoSendWindowStatus = $"This device holds each new immediate send for {saved.Seconds} seconds. Existing held sends keep their captured window.";
        }
        catch (UndoSendWindowRepairHoldException exception)
        {
            if (originalActionIntake != undoSendOriginalActionIntakeRevision) return;
            HoldInterruptedUndoSendReset(exception);
        }
        catch (Exception exception) when (IsUndoSendPreferenceFailure(exception))
        {
            if (originalActionIntake != undoSendOriginalActionIntakeRevision) return;
            RecordUndoSendRecoveryLoadHeld();
            undoSendWindowPreferenceReady = false;
            UndoSendWindowStatus = "Undo Send setting could not be read. New immediate sends are held. Reset can preserve a bounded unreadable file and restore the ten-second default; larger files need manual review.";
            AddAudit("TAPAL", "Undo Send setting held", exception.GetType().Name);
        }
    }

    [RelayCommand(CanExecute = nameof(CanApplyUndoSendWindow))]
    private Task ApplyUndoSendWindowAsync() => StartUndoSendOriginalChange(
        UndoSendWindowSubmittedOperation.Apply, ApplyUndoSendWindowOriginalBodyAsync);

    private async Task ApplyUndoSendWindowOriginalBodyAsync(UndoSendWindowOriginalChange original)
    {
        // Parse at original ingress; do not borrow callback-mutated current text.
        if (original.OriginalParsedSeconds is not { } seconds)
        {
            original.ObserveInvalidApplyBeforeService();
            UndoSendWindowStatus = "Choose 5, 10, 20, or 30 seconds before applying.";
            return;
        }
        try
        {
            UndoSendWindowPreferences saved;
            try
            {
                original.ObserveOriginalProducerEntry();
                var actual = undoSendWindowPreferenceService.SaveObservedAsync(seconds, CancellationToken.None, original.RetainOriginalDomainSettlement());
                original.RetainApplyTask(actual);
                saved = await actual;
            }
            catch (Exception error) { original.ObserveDomainFailure(error); throw; }
            finally { original.ObserveOriginalManagedRetirement(); }
            original.ObserveApplyReturn(saved);
            RecordUndoSendRecoveryLoadReturn(saved);
            activeUndoSendWindowSeconds = saved.Seconds;
            undoSendWindowPreferenceReady = true;
            AcceptUndoSendRecoveryInput();
            UndoSendWindowStatus = $"New immediate sends on this device will wait {saved.Seconds} seconds. Existing held sends keep their captured window.";
            AddAudit("User", "Undo Send window applied", $"{saved.Seconds} seconds");
        }
        catch (UndoSendWindowRepairHoldException exception)
        {
            HoldInterruptedUndoSendReset(exception);
        }
        catch (Exception exception) when (IsUndoSendPreferenceFailure(exception))
        {
            undoSendWindowPreferenceReady = false;
            UndoSendWindowStatus = "Undo Send setting could not be saved. New immediate sends are held; Reset can preserve a bounded unreadable file; larger files need manual review.";
            AddAudit("TAPAL", "Undo Send setting save held", exception.GetType().Name);
        }
    }

    [RelayCommand(CanExecute = nameof(CanResetUndoSendWindow))]
    private Task ResetUndoSendWindowAsync() => StartUndoSendOriginalChange(
        UndoSendWindowSubmittedOperation.Reset, ResetUndoSendWindowOriginalBodyAsync);

    private async Task ResetUndoSendWindowOriginalBodyAsync(UndoSendWindowOriginalChange original)
    {
        var originalDraftIntent = original.InputAtEntry.RawIntentRevision;
        try
        {
            UndoSendWindowResetResult reset;
            try
            {
                original.ObserveOriginalProducerEntry();
                var actual = undoSendWindowPreferenceService.ResetObservedAsync(CancellationToken.None, original.RetainOriginalDomainSettlement());
                original.RetainResetTask(actual);
                reset = await actual;
            }
            catch (Exception error) { original.ObserveDomainFailure(error); throw; }
            finally { original.ObserveOriginalManagedRetirement(); }
            original.ObserveResetReturn(reset);
            RecordUndoSendRecoveryLoadReturn(reset.Preferences);
            activeUndoSendWindowSeconds = reset.Preferences.Seconds;
            undoSendWindowPreferenceReady = true;
            AcceptUndoSendRecoveryInput();
            var resetRaw = reset.Preferences.Seconds.ToString(CultureInfo.InvariantCulture);
            if (originalDraftIntent == Volatile.Read(ref undoSendWindowDraftIntentRevision))
                undoSendNewestRawIngress = (originalDraftIntent, resetRaw);
            _ = TrySetUndoSendWindowDraftSeconds(resetRaw, originalDraftIntent);
            UndoSendWindowStatus = reset.RetainedPreviousPath is { } retained
                ? $"Undo Send reset to 10 seconds for new immediate sends. The unreadable previous setting was kept at {retained}. Existing held sends keep their captured window."
                : "Undo Send reset to 10 seconds for new immediate sends; existing held sends keep their captured window.";
            AddAudit("User", "Undo Send window reset", reset.RetainedPreviousPath is null
                ? "10 seconds" : "10 seconds; previous file retained");
        }
        catch (UndoSendWindowRepairHoldException exception)
        {
            HoldInterruptedUndoSendReset(exception);
        }
        catch (UndoSendWindowOversizedRepairHoldException exception)
        {
            undoSendWindowPreferenceReady = false;
            UndoSendWindowStatus = $"Undo Send reset is held because {exception.SettingPath} exceeds {exception.MaximumBytes / 1024} KiB. Tapal left it unchanged. Review or archive the file before restoring a bounded setting; new immediate sends remain held.";
            AddAudit("TAPAL", "Undo Send oversized setting held", "Automatic repair size exceeded");
        }
        catch (Exception exception) when (IsUndoSendPreferenceFailure(exception))
        {
            undoSendWindowPreferenceReady = false;
            UndoSendWindowStatus = "Undo Send reset could not be saved. New immediate sends remain held; the original setting was not silently discarded.";
            AddAudit("TAPAL", "Undo Send setting reset held", exception.GetType().Name);
        }
    }
}
