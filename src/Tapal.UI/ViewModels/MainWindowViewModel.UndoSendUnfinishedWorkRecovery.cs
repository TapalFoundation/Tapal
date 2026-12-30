// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using CommunityToolkit.Mvvm.Input;
using Innvt.Framework.Abstractions.Persistence;
using Innvt.Framework.Abstractions.Recovery;
using Innvt.Framework.Core.Lifetime;
using Innvt.Framework.Core.Recovery;
using Tapal.App.Services;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private readonly OperationAdmission undoSendRecoveryAdmission = new(1);
    private readonly List<Task> undoSendRecoveryTasks = new();
    private readonly List<UndoSendRecoveryOperationOwner> undoSendRecoveryOperations = new();
    private readonly List<UndoSendOriginalReadOwner> undoSendOriginalReads = new();
    private bool undoSendRecoveryBusy, undoSendRecoveryNotificationDebt;
    private string undoSendRecoveryStatus = "";
    private FormRecoverySession<UndoSendWindowUnfinishedInput>.Reservation<DocumentReadOutcome<FormRecoveryPayload<UndoSendWindowUnfinishedInput>>>? undoSendReadFrame;
    private IObservedDocumentState<FormRecoveryPayload<UndoSendWindowUnfinishedInput>>? undoSendBoundCheckpoint;
    private UndoSendOrdinaryCloseCapture? undoSendOrdinaryCloseCapture;
    private FormRecoverySnapshot<UndoSendWindowUnfinishedInput>? undoSendVerifiedCheckpointSnapshot;
    private sealed record UndoSendOrdinaryCloseCapture(FormRecoverySnapshot<UndoSendWindowUnfinishedInput>? Snapshot,
        long RawIntent, long Assignment, bool Dirty);
    private sealed class UndoSendRecoveryOperationOwner(object frame, IAsyncDisposable originalOperation)
    {
        internal readonly object Frame = frame;
        internal readonly IAsyncDisposable OriginalOperation = originalOperation;
        internal readonly ProfileDocumentMutationOwnership.MutationSettlement Settlement = new();
        internal Task? ActualFullTask;
        internal Exception? FirstFailure, ReportingFailure;
        internal bool ManagedRetirementObserved;
    }
    private sealed class UndoSendOriginalReadOwner
    {
        internal readonly ProfileDocumentMutationOwnership.MutationSettlement Settlement = new();
        internal Task<UndoSendWindowPreferences>? ActualFullTask;
        internal UndoSendWindowPreferences? ActualReturn;
        internal Exception? FirstFailure;
        internal bool ManagedRetirementObserved;
    }
    private static bool IsUndoSendManagedRetirementReturned(ProfileDocumentMutationOwnership.MutationSettlement settlement) =>
        settlement.ManagedWriterRetirementConfirmed || settlement.KnownOrdinaryUnbound;
    private bool HasRunningUndoSendRecovery => undoSendRecoveryBusy || undoSendRecoveryTasks.Any(task => !task.IsCompleted) ||
        undoSendUnarchivedRecoveryTask is { IsCompleted: false };
    private bool HasUnretiredUndoSendRecovery => undoSendRecoveryOperations.Any(owner =>
        !owner.ManagedRetirementObserved) || undoSendOriginalReads.Any(owner => !owner.ManagedRetirementObserved);
    private bool CanPresentUndoSendRecovery => OwnsUndoSendRecoveryInput && statusPresentationActor?.IsHeadless != true &&
        !mailContentActorHandoffUnavailable;
    public bool IsUndoSendRecoveryConfigured => undoSendWindowUnfinishedWorkService?.IsConfiguredForCurrentProfile == true;
    public string UndoSendRecoveryStatus => HasUnretiredUndoSendOriginalDomain || HasUnretiredUndoSendRecovery ||
        undoSendRecoveryOriginalFailure is not null || undoSendRecoveryNotificationFailure is not null ||
        undoSendRecoveryStatus.Length == 0 && !IsUndoSendRecoveryConfigured
        ? UndoSendRecoveryText("held") : undoSendRecoveryStatus;
    public string UndoSendDraftStatusLabel => UndoSendRecoveryText("status");
    public string UndoSendDraftCheckLabel => UndoSendRecoveryText("check.label");
    public string UndoSendDraftKeepLabel => UndoSendRecoveryText("keep.label");
    public string UndoSendDraftResumeLabel => UndoSendRecoveryText("resume.label");
    public string UndoSendDraftDiscardLabel => UndoSendRecoveryText("discard.label");
    public string UndoSendDraftHelpText => UndoSendRecoveryText("help");
    public bool CanCheckUndoSendDraft => CanPresentUndoSendRecovery && IsUndoSendRecoveryConfigured &&
        undoSendRawIngressDepth == 0 && !HasRunningUndoSendOriginalAction && !HasRunningUndoSendRecovery &&
        !HasUnretiredUndoSendOriginalDomain && !HasUnretiredUndoSendRecovery && undoSendRecoveryOriginalFailure is null &&
        undoSendRecoveryNotificationFailure is null;
    public bool CanKeepUndoSendDraft => CanCheckUndoSendDraft && undoSendRecoveryRawDirty;
    public bool CanResumeUndoSendDraft => CanCheckUndoSendDraft && !undoSendRecoveryRawDirty &&
        !CurrentUndoSendOriginalActions.Any() && undoSendHistoricalChanges.Count == 0;
    private bool HasUnresolvedHistoricalUndoSendChange => undoSendHistoricalChanges.Any(change =>
        change.Observation is UndoSendWindowChangeObservationKind.OutcomeUnknown or UndoSendWindowChangeObservationKind.NotInvoked ||
        change.ManagedRetirement != UndoSendWindowManagedRetirementObservationKind.ManagedWriterRetirementObserved &&
            !(change.Observation == UndoSendWindowChangeObservationKind.RefusedBeforeInvocation &&
                change.ManagedRetirement == UndoSendWindowManagedRetirementObservationKind.NotEntered)) ||
        undoSendRecoverySession?.Current.ImmutablePayload.Submissions.Any(item => item.Description != FormSubmissionDescription.Returned) == true;
    public bool CanDiscardUndoSendDraft => CanCheckUndoSendDraft && undoSendRecoveryRawDirty &&
        !HasUnresolvedHistoricalUndoSendChange && CurrentUndoSendOriginalActions.All(owner =>
            owner.Original.ActualFullActionTask is { IsCompletedSuccessfully: true } &&
            owner.Original.SharedOriginalAction is { OriginalReturnObserved: true, FirstFailure: null } &&
            (owner.Original.HasGenuineBeforeServiceRefusal || owner.Original.HasGenuineReturnedDomainAndRetirement));
    private string UndoSendRecoveryText(string key) => ShellLocalization["settings.undo-send-recovery." + key].Text;

    private bool NotifyUndoSendRecovery(Func<bool>? continuation = null)
    {
        var raw = Volatile.Read(ref undoSendWindowDraftIntentRevision); var language = LocalizationCaptionRevision;
        bool Current() => continuation?.Invoke() != false && CanPresentUndoSendRecovery &&
            raw == Volatile.Read(ref undoSendWindowDraftIntentRevision) && language == LocalizationCaptionRevision;
        undoSendRecoveryNotificationDebt = true;
        foreach (var name in new[] { nameof(UndoSendRecoveryStatus), nameof(IsUndoSendRecoveryConfigured),
            nameof(CanCheckUndoSendDraft), nameof(CanKeepUndoSendDraft), nameof(CanResumeUndoSendDraft), nameof(CanDiscardUndoSendDraft),
            nameof(UndoSendDraftStatusLabel), nameof(UndoSendDraftCheckLabel), nameof(UndoSendDraftKeepLabel), nameof(UndoSendDraftResumeLabel),
            nameof(UndoSendDraftDiscardLabel), nameof(UndoSendDraftHelpText), nameof(CanApplyUndoSendWindow), nameof(CanResetUndoSendWindow) })
        { if (!Current()) return false; OnPropertyChanged(name); }
        foreach (var command in new[] { CheckUndoSendDraftCommand, KeepUndoSendDraftCommand, ResumeUndoSendDraftCommand,
            DiscardUndoSendDraftCommand, ApplyUndoSendWindowCommand, ResetUndoSendWindowCommand })
        { if (!Current()) return false; command.NotifyCanExecuteChanged(); }
        if (!Current()) return false;
        undoSendRecoveryNotificationDebt = false; return true;
    }

    private Task StartUndoSendRecovery(Func<FormRecoverySession<UndoSendWindowUnfinishedInput>, Func<bool>, Task> body)
    {
        if (!CanCheckUndoSendDraft || !undoSendRecoveryAdmission.TryReserve(out var admission)) return Task.CompletedTask;
        FormRecoverySession<UndoSendWindowUnfinishedInput>? session = null;
        FormRecoverySnapshot<UndoSendWindowUnfinishedInput>? snapshot = null;
        long intent = 0;
        TaskCompletionSource<bool>? entry = null; Task? actual = null;
        try
        {
            session = undoSendRecoverySession ?? AcceptUndoSendRecoveryInput(); snapshot = session.Current;
            intent = Volatile.Read(ref undoSendWindowDraftIntentRevision);
            undoSendRecoveryBusy = true; undoSendOrdinaryCloseCapture = null;
            undoSendVerifiedCheckpointSnapshot = null; undoSendRecoveryNotificationDebt = true;
            entry = new(TaskCreationOptions.RunContinuationsAsynchronously); actual = RunAsync(entry.Task);
            undoSendUnarchivedRecoveryTask = actual; // retain actual Task before fallible publication/binding
            undoSendRecoveryTasks.Add(actual); undoSendUnarchivedRecoveryTask = null;
            admission.Bind(actual); RetainUndoSendTerminalNotification(actual);
            entry.SetResult(true); return actual;
        }
        catch (Exception error)
        {
            undoSendRecoveryOriginalFailure ??= error;
            if (actual is null)
            {
                undoSendRecoveryBusy = false; actual = Task.FromException(error);
                undoSendUnarchivedRecoveryTask = actual;
                undoSendRecoveryTasks.Add(actual); undoSendUnarchivedRecoveryTask = null; admission.Bind(actual);
            }
            else entry!.TrySetException(error); // settle the retained original barrier Task, no producer entry
            return actual;
        }
        async Task RunAsync(Task<bool> barrier)
        {
            try
            {
                await barrier;
                await InvokeBackgroundOwnedUiTaskAsync(async () => {
                    bool Current() => CanPresentUndoSendRecovery && ReferenceEquals(session, undoSendRecoverySession) &&
                        ReferenceEquals(snapshot, session!.Current) && undoSendRawIngressDepth == 0 &&
                        intent == Volatile.Read(ref undoSendWindowDraftIntentRevision);
                    if (Current()) await body(session!, Current);
                });
            }
            catch (Exception error) { undoSendRecoveryOriginalFailure ??= error; throw; }
            finally { undoSendRecoveryBusy = false; undoSendOrdinaryCloseCapture = null; }
        }
    }

    private async Task<FormRecoverySession<UndoSendWindowUnfinishedInput>.Completion<TResult>> RunUndoSendRecoveryOperation<TResult>(
        FormRecoverySession<UndoSendWindowUnfinishedInput> session,
        FormRecoverySession<UndoSendWindowUnfinishedInput>.Reservation<TResult> frame) where TResult : class
    {
        if (frame.OriginalOperation is not { } operation) return session.Inspect(frame);
        var owner = new UndoSendRecoveryOperationOwner(frame, operation);
        undoSendRecoveryOperations.Add(owner); // custody before actual lower admission
        try
        {
            var actual = ProfileDocumentMutationOwnership.RunConditionalDocumentOperationAsync(
                undoSendWindowUnfinishedWorkService, operation, owner.Settlement);
            owner.ActualFullTask = actual;
            await actual;
            owner.ManagedRetirementObserved = IsUndoSendManagedRetirementReturned(owner.Settlement);
            if (owner.Settlement.ActualOriginalOperationTask is not Task<TResult> originalTask)
                throw new InvalidOperationException("The actual original recovery Start Task is missing.");
            session.RetainStartTask(frame, originalTask);
            return session.Inspect(frame);
        }
        catch (Exception error)
        {
            owner.FirstFailure ??= error;
            try
            { owner.ManagedRetirementObserved = IsUndoSendManagedRetirementReturned(owner.Settlement); }
            catch (Exception retirement) { owner.ReportingFailure ??= retirement; }
            try
            {
                if (owner.Settlement.ActualOriginalOperationTask is Task<TResult> originalTask)
                    session.RetainStartTask(frame, originalTask);
                session.RecordReservationFailure(frame, owner, error);
            }
            catch (Exception reporting) { owner.ReportingFailure ??= reporting; }
            throw;
        }
    }
    private async Task<UndoSendWindowPreferences> ReadOriginalUndoSendForRecovery()
    {
        var owner = new UndoSendOriginalReadOwner(); undoSendOriginalReads.Add(owner);
        try
        {
            var actual = undoSendWindowPreferenceService.LoadObservedAsync(CancellationToken.None, owner.Settlement);
            owner.ActualFullTask = actual; var returned = await actual; owner.ActualReturn = returned;
            owner.ManagedRetirementObserved = IsUndoSendManagedRetirementReturned(owner.Settlement);
            if (!owner.ManagedRetirementObserved)
                throw new InvalidOperationException("The actual original preference read retirement remains unconfirmed.");
            return returned;
        }
        catch (Exception error)
        {
            owner.FirstFailure ??= error;
            try { owner.ManagedRetirementObserved = IsUndoSendManagedRetirementReturned(owner.Settlement); }
            catch (Exception retirement) { undoSendRecoveryOriginalFailure ??= retirement; }
            throw;
        }
    }

    private async Task<bool> ReadUndoSendCheckpoint(FormRecoverySession<UndoSendWindowUnfinishedInput> session, Func<bool> current)
    {
        if (!current()) return false;
        undoSendReadFrame = session.ReserveRead();
        var result = await RunUndoSendRecoveryOperation(session, undoSendReadFrame);
        if (!current()) return false;
        undoSendRecoveryStatus = UndoSendRecoveryText(result.Disposition != FormRecoveryCompletion.CurrentObservation ? "held" :
            result.ObservedRecord?.State == VersionedDocumentState.Active ? "found" : "empty");
        return result.Disposition == FormRecoveryCompletion.CurrentObservation;
    }
    private bool MatchesUndoSendBoundCheckpoint(IObservedDocumentState<FormRecoveryPayload<UndoSendWindowUnfinishedInput>>? observed) =>
        observed is not null && undoSendBoundCheckpoint is { } bound &&
        ReferenceEquals(observed.OriginalIssuer, bound.OriginalIssuer) && ReferenceEquals(observed.OriginalGeneration, bound.OriginalGeneration) &&
        observed.Record.State == bound.Record.State && observed.Record.RecordIdentity == bound.Record.RecordIdentity &&
        observed.Record.Revision == bound.Record.Revision && (observed.Record.ImmutablePayload is null
            ? bound.Record.ImmutablePayload is null : bound.Record.ImmutablePayload is { } original &&
                UndoSendWindowUnfinishedWorkDocumentCodec.EquivalentPayload(observed.Record.ImmutablePayload, original));
    private async Task KeepUndoSendCheckpoint(FormRecoverySession<UndoSendWindowUnfinishedInput> session, Func<bool> current)
    {
        if (!await ReadUndoSendCheckpoint(session, current) || !current()) return;
        var observed = undoSendReadFrame!.ActualReturnedRecord!;
        var prior = undoSendReadFrame.ActualKnownOutcome!.Observation;
        if (observed.State == VersionedDocumentState.Active && !MatchesUndoSendBoundCheckpoint(prior))
        { undoSendRecoveryStatus = UndoSendRecoveryText("other"); return; }
        var id = observed.State == VersionedDocumentState.Active ? observed.RecordIdentity! : Guid.NewGuid().ToString("N");
        var frame = session.ReserveKeep(id); var result = await RunUndoSendRecoveryOperation(session, frame);
        if (result.KnownOutcome is { Disposition: DocumentChangeDisposition.ReplacedVerified, PublishedAndVerified: { } verified } outcome &&
            ReferenceEquals(outcome.MatchedOriginal, prior) && verified.Record.State == VersionedDocumentState.Active &&
            verified.Record.RecordIdentity == id && verified.Record.Revision == (prior?.Record.Revision ?? 0) + 1 &&
            UndoSendWindowUnfinishedWorkDocumentCodec.EquivalentPayload(verified.Record.ImmutablePayload!, frame.Snapshot.ImmutablePayload))
        {
            undoSendBoundCheckpoint = verified; // retain real successor even if newer raw input exists
            if (result.Disposition == FormRecoveryCompletion.CurrentCheckpoint && ReferenceEquals(frame.Snapshot, session.Current))
                undoSendVerifiedCheckpointSnapshot = session.Current;
        }
        if (current()) undoSendRecoveryStatus = UndoSendRecoveryText(
            result.Disposition == FormRecoveryCompletion.CurrentCheckpoint ? "kept" : "changed");
    }
    [RelayCommand(CanExecute = nameof(CanCheckUndoSendDraft))]
    private Task CheckUndoSendDraftAsync() => StartUndoSendRecovery(async (session, current) => {
        _ = await ReadUndoSendCheckpoint(session, current); });
    [RelayCommand(CanExecute = nameof(CanKeepUndoSendDraft))]
    private Task KeepUndoSendDraftAsync() => !CanKeepUndoSendDraft ? Task.CompletedTask : StartUndoSendRecovery(KeepUndoSendCheckpoint);
    [RelayCommand(CanExecute = nameof(CanResumeUndoSendDraft))]
    private Task ResumeUndoSendDraftAsync() => !CanResumeUndoSendDraft ? Task.CompletedTask : StartUndoSendRecovery(async (session, current) => {
        if (!await ReadUndoSendCheckpoint(session, current) || !current() ||
            undoSendReadFrame?.ActualReturnedRecord is not { State: VersionedDocumentState.Active, ImmutablePayload: { } originalPayload }) return;
        var payload = UndoSendWindowUnfinishedWorkContract.Capture(originalPayload); var input = payload.ImmutableRawInput;
        var fresh = await ReadOriginalUndoSendForRecovery(); if (!current()) return;
        if (!session.Resume(undoSendReadFrame)) return;
        undoSendHistoricalChanges.Clear(); undoSendHistoricalChanges.AddRange(input.OriginalChanges);
        undoSendHistoricalChangeSequence = input.OriginalChanges.Count == 0 ? 0 : input.OriginalChanges[^1].HistoricalChangeSequence;
        undoSendRecoveryRawDirty = true;
        undoSendOriginalConfiguration = CopyUndoSendConfiguration(input.CurrentInput.OriginalConfiguration);
        RecordUndoSendRecoveryLoadReturn(fresh);
        undoSendBoundCheckpoint = undoSendReadFrame.ActualKnownOutcome?.Observation;
        var changed = input.CurrentInput.LatestConfiguration.Preferences != fresh;
        ProjectUndoSendRawWithoutActions(input.CurrentInput.RequestedRawIntentRevision is not null
            ? input.CurrentInput.RequestedRawSeconds : input.CurrentInput.RawSeconds);
        var version = session.Current; var raw = Volatile.Read(ref undoSendWindowDraftIntentRevision);
        bool OwnsProjection() => CanPresentUndoSendRecovery && undoSendRawIngressDepth == 0 &&
            raw == Volatile.Read(ref undoSendWindowDraftIntentRevision) && ReferenceEquals(version, session.Current);
        if (!NotifyUndoSendRawProjection(OwnsProjection)) return;
        undoSendRecoveryStatus = UndoSendRecoveryText(changed || HasUnresolvedHistoricalUndoSendChange ? "review" : "resumed");
        // Resume only changes raw editor memory. It never calls Apply, Reset or a send producer.
    });
    private void ProjectUndoSendRawWithoutActions(string? raw)
    {
        var intent = Interlocked.Increment(ref undoSendWindowDraftIntentRevision);
        undoSendWindowDraftAssignmentRevision = checked(undoSendWindowDraftAssignmentRevision + 1);
        undoSendWindowDraftSeconds = raw!; undoSendNewestRawIngress = (intent, raw);
        undoSendOrdinaryCloseCapture = null; undoSendVerifiedCheckpointSnapshot = null; undoSendRecoveryNotificationDebt = true;
        AcceptUndoSendRecoveryInput();
    }
    private bool NotifyUndoSendRawProjection(Func<bool> current)
    {
        if (!current()) return false; OnPropertyChanged(nameof(UndoSendWindowDraftSeconds));
        if (!current()) return false; OnPropertyChanged(nameof(UndoSendWindowPreview));
        return current();
    }
    [RelayCommand(CanExecute = nameof(CanDiscardUndoSendDraft))]
    private Task DiscardUndoSendDraftAsync() => !CanDiscardUndoSendDraft ? Task.CompletedTask : StartUndoSendRecovery(async (session, current) => {
        if (!await ReadUndoSendCheckpoint(session, current) || !current()) return;
        var fresh = await ReadOriginalUndoSendForRecovery(); if (!current()) return;
        if (undoSendLatestConfiguration.Preferences != fresh)
        { undoSendRecoveryStatus = UndoSendRecoveryText("original-changed"); return; }
        if (undoSendBoundCheckpoint is not null)
        {
            if (!MatchesUndoSendBoundCheckpoint(undoSendReadFrame?.ActualKnownOutcome?.Observation))
            { undoSendRecoveryStatus = UndoSendRecoveryText("changed"); return; }
            var frame = session.ReserveDiscard(); var result = await RunUndoSendRecoveryOperation(session, frame);
            if (result.KnownOutcome is { Disposition: DocumentChangeDisposition.RetiredVerified, PublishedAndVerified: { } retired })
                undoSendBoundCheckpoint = retired;
            if (!current() || result.Disposition != FormRecoveryCompletion.CurrentRetirement)
            { if (current()) undoSendRecoveryStatus = UndoSendRecoveryText("changed"); return; }
        }
        // Explicit local discard never retires a different unbound saved document.
        session.CloseInput(); undoSendHistoricalChanges.Clear(); undoSendBoundCheckpoint = null;
        undoSendRecoveryRawDirty = false; RecordUndoSendRecoveryLoadReturn(fresh);
        undoSendRecoverySession = null;
        ProjectUndoSendRawWithoutActions(fresh.Seconds.ToString(System.Globalization.CultureInfo.InvariantCulture));
        var version = undoSendRecoverySession!.Current; var raw = Volatile.Read(ref undoSendWindowDraftIntentRevision);
        bool OwnsProjection() => CanPresentUndoSendRecovery && raw == Volatile.Read(ref undoSendWindowDraftIntentRevision) &&
            undoSendRawIngressDepth == 0 && ReferenceEquals(version, undoSendRecoverySession.Current);
        if (NotifyUndoSendRawProjection(OwnsProjection)) undoSendRecoveryStatus = UndoSendRecoveryText("discarded");
    });

    private bool CanOwnUndoSendOrdinaryClose => CanPresentUndoSendRecovery && undoSendRawIngressDepth == 0 &&
        !HasRunningUndoSendOriginalAction && !HasRunningUndoSendRecovery &&
        !HasUnretiredUndoSendOriginalDomain && !HasUnretiredUndoSendRecovery;
    internal async Task<bool> PrepareUndoSendOrdinaryDesktopCloseAsync()
    {
        undoSendOrdinaryCloseCapture = null;
        if (!CanOwnUndoSendOrdinaryClose) return false;
        if (undoSendRecoveryRawDirty)
        {
            if (!CanCheckUndoSendDraft) return false;
            var session = undoSendRecoverySession ?? AcceptUndoSendRecoveryInput();
            if (!session.HasCurrentCheckpoint) await StartUndoSendRecovery(KeepUndoSendCheckpoint);
            await Task.WhenAll(undoSendTerminalNotifications.ToArray()); // actual outside-owned close caller, never self-join
            if (!CanOwnUndoSendOrdinaryClose || undoSendRecoveryOriginalFailure is not null || undoSendRecoveryNotificationFailure is not null ||
                undoSendRecoveryNotificationDebt || !session.HasCurrentCheckpoint ||
                !ReferenceEquals(undoSendVerifiedCheckpointSnapshot, session.Current) ||
                undoSendBoundCheckpoint?.Record.State != VersionedDocumentState.Active ||
                !UndoSendWindowUnfinishedWorkDocumentCodec.EquivalentPayload(undoSendBoundCheckpoint.Record.ImmutablePayload!, session.Current.ImmutablePayload))
                return false;
        }
        undoSendOrdinaryCloseCapture = new(undoSendRecoverySession?.Current,
            Volatile.Read(ref undoSendWindowDraftIntentRevision), undoSendWindowDraftAssignmentRevision, undoSendRecoveryRawDirty);
        return true;
    }
    internal bool TryConsumeUndoSendOrdinaryDesktopClose() => undoSendOrdinaryCloseCapture is { } capture &&
        CanOwnUndoSendOrdinaryClose && capture.RawIntent == Volatile.Read(ref undoSendWindowDraftIntentRevision) &&
        capture.Assignment == undoSendWindowDraftAssignmentRevision && capture.Dirty == undoSendRecoveryRawDirty &&
        ReferenceEquals(capture.Snapshot, undoSendRecoverySession?.Current) && (!capture.Dirty ||
            undoSendRecoveryOriginalFailure is null && undoSendRecoveryNotificationFailure is null && !undoSendRecoveryNotificationDebt &&
            undoSendRecoverySession?.HasCurrentCheckpoint == true && ReferenceEquals(undoSendVerifiedCheckpointSnapshot, capture.Snapshot));
    internal void ReleaseUndoSendOrdinaryDesktopClose() => undoSendOrdinaryCloseCapture = null;
}
