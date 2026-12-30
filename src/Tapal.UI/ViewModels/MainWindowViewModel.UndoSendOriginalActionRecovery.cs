// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Globalization;
using Innvt.Framework.Core.Lifetime;
using Innvt.Framework.Core.Recovery;
using Tapal.App.Services;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private readonly OperationAdmission undoSendOriginalActionAdmission = new(1);
    private readonly List<UndoSendOriginalActionOwner> undoSendOriginalActions = new();
    private readonly List<UndoSendWindowSubmittedChange> undoSendHistoricalChanges = new();
    private readonly List<Task> undoSendTerminalNotifications = new();
    private FormRecoverySession<UndoSendWindowUnfinishedInput>? undoSendRecoverySession;
    private UndoSendWindowConfigurationObservation undoSendOriginalConfiguration =
        new(UndoSendWindowConfigurationObservationKind.Unobserved, null);
    private UndoSendWindowConfigurationObservation undoSendLatestConfiguration =
        new(UndoSendWindowConfigurationObservationKind.Unobserved, null);
    private bool undoSendRecoveryRawDirty, undoSendRecoveryClosed;
    private int undoSendRawIngressDepth;
    private long undoSendHistoricalChangeSequence, undoSendOriginalActionIntakeRevision;
    private Exception? undoSendRecoveryOriginalFailure, undoSendRecoveryNotificationFailure;
    private Task<UndoSendWindowPreferences>? undoSendInitialReadTask;
    private Task? undoSendUnarchivedTerminalNotification, undoSendUnarchivedRecoveryTask;
    private UndoSendOriginalActionOwner? undoSendUnarchivedOriginalAction;
    private (long Intent, string? RequestedRaw)? undoSendNewestRawIngress;
    private sealed record UndoSendOriginalActionOwner(UndoSendWindowOriginalChange Original,
        FormRecoverySession<UndoSendWindowUnfinishedInput> Session);

    private bool OwnsUndoSendRecoveryInput => !disposed && !undoSendRecoveryClosed &&
        !Volatile.Read(ref startupShutdownRequested) &&
        (statusPresentationActor is null || statusPresentationActor.IsCurrentActor);
    private IEnumerable<UndoSendOriginalActionOwner> RetainedUndoSendOriginalActions =>
        undoSendUnarchivedOriginalAction is { } original
            ? undoSendOriginalActions.Append(original) : undoSendOriginalActions;
    private IEnumerable<UndoSendOriginalActionOwner> CurrentUndoSendOriginalActions =>
        RetainedUndoSendOriginalActions.Where(owner => ReferenceEquals(owner.Session, undoSendRecoverySession));
    private bool HasRunningUndoSendOriginalAction => RetainedUndoSendOriginalActions.Any(owner =>
        owner.Original.ActualFullActionTask is not { IsCompleted: true });
    private bool HasUnretiredUndoSendOriginalDomain => RetainedUndoSendOriginalActions.Any(owner =>
        owner.Original.OriginalProducerEntryObserved && !owner.Original.OriginalDomainManagedRetired);
    private bool CanEnterUndoSendOriginalChange => OwnsUndoSendRecoveryInput && undoSendRawIngressDepth == 0 &&
        !undoSendRecoveryBusy && !HasRunningUndoSendOriginalAction;
    public bool CanApplyUndoSendWindow => CanEnterUndoSendOriginalChange;
    public bool CanResetUndoSendWindow => CanEnterUndoSendOriginalChange;

    private void BeginUndoSendRawIngress(long originalIntent, string? requestedRaw)
    {
        try { undoSendRawIngressDepth = checked(undoSendRawIngressDepth + 1); }
        catch (Exception error) { undoSendRecoveryOriginalFailure ??= error; throw; }
        undoSendNewestRawIngress = (originalIntent, requestedRaw);
        undoSendOrdinaryCloseCapture = null; undoSendVerifiedCheckpointSnapshot = null; undoSendRecoveryRawDirty = true;
        undoSendRecoveryNotificationDebt = true;
    }
    private void EndUndoSendRawIngress() => undoSendRawIngressDepth--;
    private static UndoSendWindowConfigurationObservation CopyUndoSendConfiguration(
        UndoSendWindowConfigurationObservation source) => source with {
            Preferences = source.Preferences is { } preferences ? preferences with { } : null };
    private UndoSendWindowRawInput CaptureUndoSendRawInput() => new(undoSendWindowDraftSeconds,
        Volatile.Read(ref undoSendWindowDraftIntentRevision), CopyUndoSendConfiguration(undoSendOriginalConfiguration),
        CopyUndoSendConfiguration(undoSendLatestConfiguration), undoSendNewestRawIngress?.RequestedRaw,
        undoSendNewestRawIngress?.Intent);
    private UndoSendWindowUnfinishedInput CaptureUndoSendCompleteInput() => new(1,
        CaptureUndoSendRawInput(), Array.AsReadOnly(undoSendHistoricalChanges.Concat(
            CurrentUndoSendOriginalActions.Select(owner => owner.Original.CopyPortableObservation())).ToArray()));
    private FormRecoverySession<UndoSendWindowUnfinishedInput> AcceptUndoSendRecoveryInput()
    {
        undoSendVerifiedCheckpointSnapshot = null;
        var complete = CaptureUndoSendCompleteInput();
        _ = UndoSendWindowUnfinishedWorkContract.Capture(new(complete, 1, 0,
            Array.Empty<Innvt.Framework.Abstractions.Recovery.FormSubmittedInput<UndoSendWindowUnfinishedInput>>()));
        if (undoSendRecoverySession is null)
            undoSendRecoverySession = new(this, complete, undoSendWindowUnfinishedWorkService?.Store);
        else undoSendRecoverySession.AcceptInput(complete);
        return undoSendRecoverySession;
    }
    private void CaptureAcceptedUndoSendRaw(long originalIntent)
    {
        if (!undoSendRecoveryRawDirty || originalIntent != Volatile.Read(ref undoSendWindowDraftIntentRevision)) return;
        undoSendOrdinaryCloseCapture = null; undoSendVerifiedCheckpointSnapshot = null;
        try { AcceptUndoSendRecoveryInput(); }
        catch (Exception error) { undoSendRecoveryOriginalFailure ??= error; throw; }
    }
    private void RecordUndoSendRecoveryLoadReturn(UndoSendWindowPreferences actual)
    {
        undoSendLatestConfiguration = new(UndoSendWindowConfigurationObservationKind.PreferencesReturned, actual with { });
        if (!undoSendRecoveryRawDirty) undoSendOriginalConfiguration = CopyUndoSendConfiguration(undoSendLatestConfiguration);
        else AcceptUndoSendRecoveryInput();
    }
    private void RecordUndoSendRecoveryLoadHeld()
    {
        undoSendLatestConfiguration = new(UndoSendWindowConfigurationObservationKind.HeldForReview, null);
        if (!undoSendRecoveryRawDirty) undoSendOriginalConfiguration = CopyUndoSendConfiguration(undoSendLatestConfiguration);
        else AcceptUndoSendRecoveryInput();
    }

    private Task StartUndoSendOriginalChange(UndoSendWindowSubmittedOperation operation,
        Func<UndoSendWindowOriginalChange, Task> originalBody)
    {
        // OnPropertyChanging may run arbitrary callbacks before the requested
        // field is stored. No action can change its intent or submit old backing
        // while that raw ingress is unresolved, including equality and ABA.
        if (!CanEnterUndoSendOriginalChange) return Task.CompletedTask;
        var originalIntent = Interlocked.Increment(ref undoSendWindowDraftIntentRevision);
        undoSendOriginalActionIntakeRevision = checked(undoSendOriginalActionIntakeRevision + 1);
        undoSendOrdinaryCloseCapture = null; undoSendVerifiedCheckpointSnapshot = null; undoSendRecoveryRawDirty = true;
        undoSendRecoveryNotificationDebt = true;
        var input = CaptureUndoSendRawInput();
        int? parsed = operation == UndoSendWindowSubmittedOperation.Apply &&
            int.TryParse(input.RawSeconds, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) &&
            UndoSendWindowPreferenceService.IsAllowed(seconds) ? seconds : null;
        if (CurrentUndoSendOriginalActions.Count() + undoSendHistoricalChanges.Count >=
            UndoSendWindowUnfinishedWorkContract.MaximumSubmittedCaptures ||
            !undoSendOriginalActionAdmission.TryReserve(out var reservation))
        {
            var held = new InvalidOperationException("Keep the complete Undo Send input; original action capacity is held.");
            undoSendRecoveryOriginalFailure ??= held;
            return Task.FromException(held);
        }
        UndoSendWindowOriginalChange? original = null;
        FormRecoverySession<UndoSendWindowUnfinishedInput>? session = null;
        TaskCompletionSource<bool>? entry = null;
        Task? actual = null;
        try
        {
            original = new(this, undoSendWindowPreferenceService,
                checked(++undoSendHistoricalChangeSequence), operation, input, parsed);
            session = AcceptUndoSendRecoveryInput();
            undoSendUnarchivedOriginalAction = new(original, session); // retain before fallible collection publication
            undoSendOriginalActions.Add(undoSendUnarchivedOriginalAction);
            undoSendUnarchivedOriginalAction = null;
            AcceptUndoSendRecoveryInput();
            original.RetainSharedAction(session.CaptureSubmission(original));
            entry = new(TaskCreationOptions.RunContinuationsAsynchronously);
            actual = RunOriginalAsync(original, session, entry.Task);
            original.RetainFullActionTask(actual);
            session.RetainActionTask(original.SharedOriginalAction!, actual);
            reservation.Bind(actual);
            RetainUndoSendTerminalNotification(actual);
            entry.SetResult(true);
            return actual;
        }
        catch (Exception error)
        {
            undoSendRecoveryOriginalFailure ??= error; original?.ObserveActionFailure(error);
            if (actual is null)
            {
                actual = Task.FromException(error); original?.RetainFullActionTask(actual);
                if (original?.SharedOriginalAction is { } frame) session!.RetainActionTask(frame, actual);
                reservation.Bind(actual); // exact returned fault Task, no producer entry
            }
            else entry!.TrySetException(error);
            return actual;
        }
        async Task RunOriginalAsync(UndoSendWindowOriginalChange change,
            FormRecoverySession<UndoSendWindowUnfinishedInput> originalSession, Task<bool> barrier)
        {
            try
            {
                await barrier;
                if (!OwnsUndoSendRecoveryInput || undoSendRawIngressDepth != 0 ||
                    originalIntent != Volatile.Read(ref undoSendWindowDraftIntentRevision))
                    throw new InvalidOperationException("A newer Undo Send choice preceded the original producer entry.");
                await originalBody(change);
                originalSession.ObserveActionReturn(change.SharedOriginalAction!, change);
                AcceptUndoSendRecoveryInput();
            }
            catch (Exception error)
            {
                change.ObserveActionFailure(error);
                try { originalSession.RecordActionFailure(change.SharedOriginalAction!, change, error); AcceptUndoSendRecoveryInput(); }
                catch (Exception reporting) { undoSendRecoveryOriginalFailure ??= reporting; }
                throw;
            }
            finally { undoSendOrdinaryCloseCapture = null; }
        }
    }

    private void RetainUndoSendTerminalNotification(Task actual)
    {
        var notification = NotifyAfterOriginalAsync(actual);
        undoSendUnarchivedTerminalNotification = notification;
        undoSendTerminalNotifications.Add(notification);
        undoSendUnarchivedTerminalNotification = null;
        async Task NotifyAfterOriginalAsync(Task original)
        {
            try { await original; } catch { /* original receiver/session retains the actual error */ }
            if (statusPresentationActor is { IsHeadless: true } || !OwnsUndoSendRecoveryInput) return;
            try { await InvokeBackgroundOwnedUiTaskAsync(() => {
                if (OwnsUndoSendRecoveryInput) NotifyUndoSendRecovery(); return Task.CompletedTask; }); }
            catch (Exception error) { undoSendRecoveryOriginalFailure ??= error; throw; }
        }
    }

    private Task CloseUndoSendOriginalActionOwnership()
    {
        undoSendRecoveryClosed = true; undoSendRecoverySession?.CloseInput();
        undoSendOrdinaryCloseCapture = null;
        return Task.WhenAll(undoSendOriginalActionAdmission.CloseAdmission(), undoSendRecoveryAdmission.CloseAdmission(),
            Task.WhenAll(RetainedUndoSendOriginalActions.Select(owner => owner.Original.ActualFullActionTask ?? Task.CompletedTask)),
            Task.WhenAll(undoSendRecoveryTasks), Task.WhenAll(undoSendTerminalNotifications),
            undoSendUnarchivedTerminalNotification ?? Task.CompletedTask, undoSendUnarchivedRecoveryTask ?? Task.CompletedTask,
            undoSendInitialReadTask ?? Task.CompletedTask);
    }
}
