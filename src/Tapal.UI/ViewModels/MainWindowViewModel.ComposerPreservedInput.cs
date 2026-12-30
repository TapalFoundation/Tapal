// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Runtime.ExceptionServices;
using CommunityToolkit.Mvvm.Input;
using Innvt.Framework.Core.Lifetime;
using Tapal.App.Services;
using Tapal.Core.Domain;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    // One bounded product action and the actual two origin objects. A Keep
    // origin remains alive for the user's separately chosen selection. Check
    // closes its previous, settled observation before admitting a fresh one.
    private readonly OperationAdmission composerPreservedActionAdmission = new(1);
    private ComposerPreservedInputChoice? composerPreservedChoice;
    private ComposerRecoveryService.PreservedInputCheckOperation? composerPreservedCheck;
    private Task? composerPreservedActualAction, composerPreservedClose, composerPreservedCloseDrive;
    private (OperationAdmission.Reservation Reservation, Task Actual)? composerPreservedUnconfirmedBinding;
    private bool composerPreservedClosed, composerPreservedBusy;
    private IAsyncRelayCommand? composerPreservedInputActivity;
    // Busy truth is the SAME encompassing action, including outer capture
    // retirement; CTK notification/monitor delivery cannot shorten this Task.
    public bool IsComposerPreservedInputRunning => composerPreservedActualAction is { IsCompleted: false };
    private Exception? composerPreservedFailure, composerPreservedRetirementFailure;
    private long composerPreservedStatusRevision;
    private string composerPreservedStatusKey = "composer.preserved.ready";
    public string ComposerPreservedInputStatus => ShellLocalization[composerPreservedStatusKey].Text;
    public bool HasCapturedComposerInputSelection => composerPreservedChoice?.Acknowledgement is not null;

    private bool CanEnterComposerPreservedInput => initialized && !disposed &&
        !mailContentActorHandoffUnavailable && !Volatile.Read(ref startupShutdownRequested) &&
        !Volatile.Read(ref backgroundOwnedWorkClosed) && !Volatile.Read(ref composerPreservedClosed) &&
        !composerPreservedBusy && !IsComposerPreservedInputRunning &&
        composerPreservedUnconfirmedBinding is null && composerPreservedRetirementFailure is null &&
        Avalonia.Threading.Dispatcher.UIThread.CheckAccess() &&
        (statusPresentationActor is null || statusPresentationActor.IsCurrentActor);

    public bool CanCheckPreservedComposerInputs => CanEnterComposerPreservedInput;
    public bool CanKeepBothComposerInputs => CanEnterComposerPreservedInput &&
        composerPreservedChoice is null && IsComposerEditable && !IsComposerRecoverySaveSuppressed &&
        Volatile.Read(ref replyPreparationMutationDepth) == 0 && forwardComposerMutationExpectation is null &&
        composerRecoveryLoaded && HasComposerRecovery && uncertainComposerSubmission is null &&
        composerRecoveryState is { IsRetired: false, PreparedDraft: null, PreparedSend: null,
            PreparedScheduledSend: null, PreservedInput: null };
    public bool CanSelectCapturedComposerInput => CanEnterComposerPreservedInput &&
        composerPreservedChoice is { Acknowledgement.SelectionTask: null } choice && choice.SourceCurrent();

    [RelayCommand(CanExecute = nameof(CanKeepBothComposerInputs), FlowExceptionsToTaskScheduler = true)]
    private Task KeepBothComposerInputsAsync() => StartComposerPreservedAction(ComposerPreservedAction.Keep);

    [RelayCommand(CanExecute = nameof(CanCheckPreservedComposerInputs), FlowExceptionsToTaskScheduler = true)]
    private Task CheckPreservedComposerInputsAsync() => StartComposerPreservedAction(ComposerPreservedAction.Check);

    [RelayCommand(CanExecute = nameof(CanSelectCapturedComposerInput), FlowExceptionsToTaskScheduler = true)]
    private Task SelectCapturedComposerInputAsync() => StartComposerPreservedAction(ComposerPreservedAction.Select);

    private enum ComposerPreservedAction { Keep, Check, Select, Upgrade, DiscardCopy, KeepCurrent, ResumeCopy, ContinueManaged, UseObservedMain, VerifyOrdinaryClose }

    private Task StartComposerPreservedAction(ComposerPreservedAction action, ComposerPreservedCopyViewModel? copy = null)
    {
        if (!(action switch { ComposerPreservedAction.Keep => CanKeepBothComposerInputs,
                ComposerPreservedAction.Select => CanSelectCapturedComposerInput,
                ComposerPreservedAction.Upgrade => CanUpgradePreservedComposerInputs,
                ComposerPreservedAction.ContinueManaged => CanContinuePreservedComposerAction,
                ComposerPreservedAction.UseObservedMain => CanUseObservedComposerRecovery,
                ComposerPreservedAction.ResumeCopy => copy is not null && CanResumeComposerPreservedCopy(copy),
                ComposerPreservedAction.KeepCurrent => copy is not null && CanKeepCurrentComposerInput(copy),
                ComposerPreservedAction.DiscardCopy => copy is { IsDiscardReview: true } && CanDiscardComposerPreservedCopy(copy),
                _ => CanCheckPreservedComposerInputs }) || !CanBeginComposerPreservedCompletion() ||
            !composerPreservedActionAdmission.TryReserve(out var reservation))
            // ExecuteAsync can be called reentrantly even when CanExecute is
            // false. Keep its original unfinished task instead of replacing
            // ExecutionTask with a quick refusal while cleanup is still live.
            return composerPreservedActualAction is { IsCompleted: false } pending ? pending : Task.CompletedTask;

        Task? actual = null;
        BackgroundOwnedInvocationScope? setupInvocation = null;
        ComposerPreservedActionCompletion? completionFrame = null;
        var completionSetupAttempted = false;
        TaskCompletionSource<bool>? entry = null;
        ComposerRecoveryCodec.Captured? capture = null;
        ComposerPreservedInputChoice? choice = null;
        IAsyncRelayCommand? activity = null;
        var actor = statusPresentationActor;
        var locale = ShellLocalization;
        var localeRevision = LocalizationCaptionRevision;
        bool ActorCurrent() => !disposed && !mailContentActorHandoffUnavailable &&
            !Volatile.Read(ref startupShutdownRequested) && !Volatile.Read(ref backgroundOwnedWorkClosed) &&
            Avalonia.Threading.Dispatcher.UIThread.CheckAccess() && ReferenceEquals(statusPresentationActor, actor) &&
            (actor is null || actor.IsCurrentActor) && ReferenceEquals(statusPresentationActor, actor);
        bool PublicationCurrent() => ActorCurrent() &&
            ReferenceEquals(ShellLocalization, locale) && LocalizationCaptionRevision == localeRevision;
        void NotifyActivity()
        {
            // Task identity is independent of the selected language or a newer
            // editor/card observation. Those never turn live cleanup into idle.
            if (ActorCurrent() && actual is not null && activity is not null &&
                ReferenceEquals(composerPreservedActualAction, actual) &&
                ReferenceEquals(composerPreservedInputActivity, activity))
            {
                // The same admitted synchronous setup scope also covers this
                // local callback; no nested marker or separate owner is needed.
                OnPropertyChanged(nameof(IsComposerPreservedInputRunning));
            }
        }
        try
        {
            // This synchronous factory already owns the original reservation.
            // Reuse the SAME owner marker across every admitted setup/catch
            // callback, including borrowed save-hold and status publication.
            // It ends before the separate terminal reporter is released.
            setupInvocation = new BackgroundOwnedInvocationScope(this);
            activity = action switch
            {
                ComposerPreservedAction.Keep => KeepBothComposerInputsCommand,
                ComposerPreservedAction.Check or ComposerPreservedAction.VerifyOrdinaryClose => CheckPreservedComposerInputsCommand,
                ComposerPreservedAction.Select => SelectCapturedComposerInputCommand,
                ComposerPreservedAction.Upgrade => UpgradePreservedComposerInputsCommand,
                ComposerPreservedAction.ContinueManaged => ContinuePreservedComposerActionCommand,
                ComposerPreservedAction.UseObservedMain => UseObservedComposerRecoveryCommand,
                ComposerPreservedAction.ResumeCopy when copy is not null => copy.ResumeCommand,
                ComposerPreservedAction.KeepCurrent when copy is not null => copy.KeepCommand,
                ComposerPreservedAction.DiscardCopy when copy is not null => copy.ConfirmDiscardCommand,
                _ => throw ComposerPreservedHeld()
            };
            // Commit only after the SAME original admission fence, without a
            // callback before capturing input. The terminal reporter binds this
            // private command identity; locale renewal reads only task truth.
            composerPreservedInputActivity = activity;
            if (action == ComposerPreservedAction.Keep)
            {
                // Revoke old restore/forward tails before capturing any callback
                // predicate. The SAME original builder includes raw empty input.
                var attempt = Interlocked.Increment(ref composerRestoreAttemptVersion);
                var forward = Interlocked.Increment(ref forwardPreparationVersion);
                choice = CaptureComposerPreservedChoice(attempt, forward);
                capture = BuildComposerRecoverySnapshot(includeEmpty: true) ?? throw ComposerPreservedHeld();
                if (!choice.SourceCurrent()) throw ComposerPreservedHeld();
                choice.Capture = capture;
                composerPreservedChoice = choice; // Retain before any fallible producer/binding.
                capture = null;
                // The service reservation also captures exact original A and
                // raw B synchronously, before this command's first await.
                choice.Operation = composerRecoveryService.ReservePreservedInputs(
                    choice.Original, choice.Capture.Snapshot, CancellationToken.None);
                choice.Capture.Dispose(); choice.Capture = null;
            }
            else if (action == ComposerPreservedAction.Select)
            {
                choice = composerPreservedChoice ?? throw ComposerPreservedHeld();
                if (!choice.BeginSelection()) throw ComposerPreservedHeld();
            }
            else if (action == ComposerPreservedAction.VerifyOrdinaryClose)
            {
                var attempt = Interlocked.Increment(ref composerRestoreAttemptVersion);
                var forward = Interlocked.Increment(ref forwardPreparationVersion);
                choice = CaptureComposerPreservedChoice(attempt, forward, requireRecovery: false, requireEditor: false);
                choice.CloseEditor = Composer; choice.CloseEditorEdit = Composer.EditRevision;
                choice.CloseInputMutationRevision = Composer.AcceptedMutationRevision;
                composerOrdinaryCloseChoice = choice; // Before original capture/reservation can fail.
                choice.Capture = BuildComposerRecoverySnapshot(includeEmpty: true) ?? throw ComposerPreservedHeld();
                if (!choice.SourceCurrent()) throw ComposerPreservedHeld();
                choice.CloseCoverage = (profileExportCoordinator ?? throw ComposerPreservedHeld())
                    .ReserveComposerCloseCoverage(composerRecoveryService, choice.Capture.Snapshot);
            }
            else if (action != ComposerPreservedAction.Check)
                _ = PrepareManagedComposerInput(action, copy, out choice);
            entry = new(TaskCreationOptions.RunContinuationsAsynchronously);
            actual = RunComposerPreservedActionAsync(action, choice, PublicationCurrent, entry.Task);
            composerPreservedActualAction = actual;
            completionSetupAttempted = true;
            completionFrame = BeginComposerPreservedCompletion(actual, activity, actor, reservation);
            NotifyActivity();
            entry.SetResult(true);
            return actual;
        }
        catch (Exception error)
        {
            composerPreservedFailure ??= error;
            // A failed marker construction grants no callback-safe setup
            // scope. Retain the original action/error and refuse publication;
            // never retry construction or call UI receivers unguarded.
            if (setupInvocation is null) composerPreservedRetirementFailure ??= error;
            var retainedCapture = capture ?? choice?.Capture;
            // Capacity custody belongs to the encompassing actual task's full
            // close, including setup/binding failure. Do not dispose/null it
            // here and thereby lose that exact task's receiving reference.
            if (retainedCapture is not null && choice?.CapacityHeld != true &&
                action != ComposerPreservedAction.VerifyOrdinaryClose)
            {
                try { retainedCapture.RecordBodyFailure(error); }
                catch (Exception retirement) { composerPreservedRetirementFailure ??= retirement; }
                try
                {
                    retainedCapture.Dispose();
                    if (choice is not null && ReferenceEquals(choice.Capture, retainedCapture)) choice.Capture = null;
                }
                catch (Exception retirement) { composerPreservedRetirementFailure ??= retirement; }
            }
            if (actual is null)
            {
                if (choice is { CapacityHeld: true } ||
                    action == ComposerPreservedAction.VerifyOrdinaryClose && choice is not null)
                {
                    // No actual body has run. Retain the SAME action behind
                    // its unopened entry barrier before faulting that barrier;
                    // its unconditional finally owns the full private close.
                    entry ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
                    actual = RunComposerPreservedActionAsync(action, choice, PublicationCurrent, entry.Task);
                }
                else actual = Task.FromException(error);
                composerPreservedActualAction = actual;
            }
            // A synchronous failure still gets its own independent reporting
            // frame before Bind can settle the action admission. Never repeat
            // a helper whose return may already be unconfirmed.
            completionFrame ??= GetComposerPreservedCompletion(actual);
            if (completionFrame is null && !completionSetupAttempted)
            {
                completionSetupAttempted = true;
                try { completionFrame = BeginComposerPreservedCompletion(actual, activity, actor, reservation); }
                catch (Exception reportingSetup)
                {
                    completionFrame = GetComposerPreservedCompletion(actual);
                    if (completionFrame is null || completionFrame.SetupFailure is not null ||
                        !ReferenceEquals(completionFrame.Receipt.RetentionFailure, reportingSetup))
                        composerPreservedRetirementFailure ??= reportingSetup;
                }
            }
            if (completionSetupAttempted && completionFrame is null)
                composerPreservedRetirementFailure ??= error; // No reporting frame was received.
            // Retry only this SAME original binding when its initial receiver
            // did not confirm return. An already confirmed terminal Bind must
            // not be replayed against a retired reservation.
            try
            {
                if (completionFrame?.BindingConfirmed != true)
                {
                    reservation.Bind(actual);
                    if (completionFrame is not null) completionFrame.BindingConfirmed = true;
                }
            }
            catch (Exception registration)
            {
                composerPreservedRetirementFailure ??= registration;
                composerPreservedUnconfirmedBinding = (reservation, actual);
            }
            entry?.TrySetException(error); // Original asynchronous-continuation barrier.
            if (setupInvocation is not null)
            {
                try { PublishComposerPreservedStatus("composer.preserved.held", PublicationCurrent); }
                catch (Exception reporting) { composerPreservedRetirementFailure ??= reporting; }
                try { NotifyActivity(); }
                catch (Exception reporting) { composerPreservedRetirementFailure ??= reporting; }
            }
            return actual;
        }
        finally
        {
            var feedback = completionFrame ?? GetComposerPreservedCompletion(actual);
            try { setupInvocation?.Dispose(); }
            catch (Exception retirement)
            {
                if (feedback is not null) feedback.SetupFailure ??= retirement;
                lock (backgroundOwnedWorkGate) composerPreservedRetirementFailure ??= retirement;
            }
            finally
            {
                // This reporter never belongs to the action it observes. End
                // the synchronous setup marker before opening its barrier;
                // its dispatched callback uses the original UI task marker.
                ReleaseComposerPreservedCompletion(feedback);
            }
        }
    }

    private async Task RunComposerPreservedActionAsync(ComposerPreservedAction action,
        ComposerPreservedInputChoice? choice, Func<bool> publicationCurrent, Task<bool> entry)
    {
        Exception? first = null;
        try
        {
            await entry;
            await InvokeBackgroundOwnedUiTaskAsync(async () =>
            {
                if (!publicationCurrent()) throw ComposerPreservedHeld();
                var gateEntered = false;
                Exception? bodyFailure = null;
                try
                {
                    composerPreservedBusy = true;
                    NotifyComposerPreservedInputChanged(publicationCurrent);
                    // Observation-only coverage must not own this UI gate while
                    // draining activated domain writers: a legitimate writer
                    // can itself need the gate in its retained UI callback.
                    // Every existing mutation/Check action keeps its old gate.
                    if (action != ComposerPreservedAction.VerifyOrdinaryClose)
                    {
                        await composerRecoveryGate.WaitAsync();
                        gateEntered = true;
                    }
                    if (!publicationCurrent()) throw ComposerPreservedHeld();
                    if (action == ComposerPreservedAction.Keep)
                    {
                        if (choice is null || !ReferenceEquals(composerPreservedChoice, choice) || !choice.SourceCurrent())
                            throw ComposerPreservedHeld();
                        var operation = choice.Operation ?? throw ComposerPreservedHeld();
                        // This full task performs guard then archive. Keep never
                        // selects B or changes any raw editor fields.
                        choice.ActualKeep = operation.StartAsync(CancellationToken.None);
                        choice.Acknowledgement = await choice.ActualKeep;
                        choice.ReceiveMain(operation.KnownGuard ?? throw ComposerPreservedHeld(), false);
                        PublishComposerPreservedStatus("composer.preserved.kept", () => publicationCurrent() && choice.SourceCurrent());
                    }
                    else if (action == ComposerPreservedAction.Select)
                    {
                        if (choice is null || !ReferenceEquals(composerPreservedChoice, choice) ||
                            !choice.SourceCurrent() || choice.Acknowledgement is not { } acknowledgement)
                            throw ComposerPreservedHeld();
                        choice.ActualSelection = acknowledgement.SelectCurrentAsync(CancellationToken.None);
                        choice.KnownSelected = await choice.ActualSelection; // Real result retained before UI callbacks.
                        choice.ReceiveMain(choice.KnownSelected, true);
                        PublishComposerPreservedStatus("composer.preserved.selected", () => publicationCurrent() && choice.SourceCurrent());
                    }
                    else if (action == ComposerPreservedAction.VerifyOrdinaryClose)
                    {
                        if (choice?.CloseCoverage is not { } coverage || !ReferenceEquals(composerOrdinaryCloseChoice, choice) ||
                            !choice.SourceCurrent()) throw ComposerPreservedHeld();
                        choice.ActualCloseCoverage = coverage.StartAsync(CancellationToken.None);
                        // Prepared observation is NOT Full. App alone consumes
                        // the exact live exclusive witness, then releases it
                        // before awaiting ordinary shutdown. This original full
                        // action stays busy through all real pause/read cleanup.
                        await choice.ActualCloseCoverage;
                    }
                    else if (action != ComposerPreservedAction.Check)
                    {
                        if (choice is null) throw ComposerPreservedHeld();
                        await RunManagedComposerInputAsync(action, choice, publicationCurrent);
                    }
                    else
                    {
                        // Closing a settled original Check is outside its own
                        // producer. If its cleanup fails, keep it and refuse a
                        // fresh read; no unbounded failed-origin history.
                        if (composerPreservedCheck is { } previous)
                        {
                            InvalidateComposerPreservedObservation(publicationCurrent);
                            try { await previous.DisposeAsync(); }
                            catch (Exception cleanup)
                            { composerPreservedRetirementFailure ??= cleanup; throw; }
                            composerPreservedCheck = null;
                            composerManagedChoice = null;
                        }
                        if (!publicationCurrent()) throw ComposerPreservedHeld();
                        var check = composerPreservedCheck = composerRecoveryService.ReservePreservedInputCheck();
                        var observation = await check.StartAsync(CancellationToken.None);
                        PublishComposerPreservedObservation(check, observation, publicationCurrent);
                        var key = observation.Disposition switch
                        {
                            ComposerRecoveryService.PreservedInputCheckDisposition.ArchiveAbsent => "composer.preserved.absent",
                            ComposerRecoveryService.PreservedInputCheckDisposition.ArchiveRetired => "composer.preserved.retired",
                            ComposerRecoveryService.PreservedInputCheckDisposition.ArchiveOnly => "composer.preserved.archive-only",
                            ComposerRecoveryService.PreservedInputCheckDisposition.StagedOnly => "composer.preserved.staged-only",
                            ComposerRecoveryService.PreservedInputCheckDisposition.PairVerified => "composer.preserved.verified",
                            ComposerRecoveryService.PreservedInputCheckDisposition.ManagedReady => "composer.preserved.managed-ready",
                            ComposerRecoveryService.PreservedInputCheckDisposition.ManagedStagedExpected or
                                ComposerRecoveryService.PreservedInputCheckDisposition.ManagedStagedTarget => "composer.preserved.managed-staged",
                            _ => "composer.preserved.conflict"
                        };
                        PublishComposerPreservedStatus(key, publicationCurrent);
                    }
                }
                catch (Exception error)
                {
                    bodyFailure = error;
                    composerPreservedFailure ??= error;
                    if (action == ComposerPreservedAction.Keep && choice?.Operation?.KnownGuard is not null)
                        try { choice.HoldKnownGuard(); }
                        catch (Exception reporting) { composerPreservedRetirementFailure ??= reporting; }
                    try { PublishComposerPreservedStatus("composer.preserved.held", publicationCurrent); }
                    catch (Exception reporting) { composerPreservedRetirementFailure ??= reporting; }
                }
                finally
                {
                    void Retire(Action cleanup)
                    {
                        try { cleanup(); }
                        catch (Exception error)
                        {
                            composerPreservedRetirementFailure ??= error;
                            bodyFailure ??= error;
                        }
                    }
                    if (gateEntered) Retire(() => composerRecoveryGate.Release());
                    composerPreservedBusy = false;
                    Retire(() => { if (publicationCurrent()) NotifyComposerPreservedInputChanged(publicationCurrent); });
                }
                if (bodyFailure is not null) ExceptionDispatchInfo.Capture(bodyFailure).Throw();
            });
        }
        catch (Exception error) { first = error; composerPreservedFailure ??= error; }
        finally
        {
            if (choice is { Capture: { } capacityCapture } &&
                (choice.CapacityHeld || action == ComposerPreservedAction.VerifyOrdinaryClose))
            {
                if (first is not null)
                    try { capacityCapture.RecordBodyFailure(first); }
                    catch (Exception error) { composerPreservedRetirementFailure ??= error; }
                var capacityRetired = false;
                try
                {
                    // Sole close invocation for this path: the cached original
                    // output task remains retained even when entry/publication
                    // failed. Dispose alone cannot confirm physical retirement.
                    choice.CaptureRetirement = capacityCapture.RetireUnreceivedAsync();
                    await choice.CaptureRetirement;
                    if (ReferenceEquals(choice.Capture, capacityCapture)) choice.Capture = null;
                    if (ReferenceEquals(composerManagedChoice, choice)) composerManagedChoice = null;
                    capacityRetired = true;
                }
                catch (Exception error) { composerPreservedRetirementFailure ??= error; first ??= error; }
                if (choice.CapacityHeld && capacityRetired && first is null)
                    try
                    {
                        // The awaited UI wrapper has already ended; this exact
                        // outer-finally publication still belongs to the full
                        // action, so reuse its original synchronous marker.
                        using var invocation = new BackgroundOwnedInvocationScope(this);
                        PublishComposerPreservedStatus("composer.preserved.capacity-help", () => publicationCurrent() && choice.SourceCurrent());
                        if (publicationCurrent()) NotifyComposerPreservedInputChanged(publicationCurrent);
                    }
                    catch (Exception error) { composerPreservedRetirementFailure ??= error; first ??= error; }
            }
            // The real UI slots retain their own receiving custody. Release
            // only actual service-return custody after the complete action/UI
            // task settles, including a successful result refused by stale UI.
            // The original ordinary (unbound) compatibility route is unchanged.
            void ReleaseReturned(ComposerRecoverySnapshot? returned)
            {
                if (returned is null) return;
                try { _ = ComposerRecoveryAttachmentOutput.ClearOwned(returned); }
                catch (Exception error) { composerPreservedRetirementFailure ??= error; first ??= error; }
            }
            if (choice?.ActualManaged?.IsCompletedSuccessfully == true) ReleaseReturned(choice.KnownManaged?.Main);
            if (choice?.ActualSelection?.IsCompletedSuccessfully == true) ReleaseReturned(choice.KnownSelected);
            if (choice?.ActualKeep?.IsCompletedSuccessfully == true) ReleaseReturned(choice.Operation?.KnownGuard);
            if (choice?.Capture is { } capture)
            {
                if (first is not null)
                    try { capture.RecordBodyFailure(first); }
                    catch (Exception error) { composerPreservedRetirementFailure ??= error; }
                try { capture.Dispose(); choice.Capture = null; }
                catch (Exception error) { composerPreservedRetirementFailure ??= error; first ??= error; }
            }
        }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
    }

    private ComposerPreservedInputChoice CaptureComposerPreservedChoice(long attempt, long forward,
        bool requireRecovery = true, bool requireEditor = true)
    {
        var actor = statusPresentationActor;
        var editor = Composer;
        var stamp = composerPublicationSession.CaptureStamp();
        var editRevision = editor.EditRevision;
        var original = composerRecoveryState;
        if (requireRecovery && original is null) throw ComposerPreservedHeld();
        var expectedState = original;
        var expectedPending = pendingComposerRecoverySnapshot;
        var expectedPredecessor = composerReplacementPredecessor;
        var expectedConflict = composerRecoveryConflict;
        var expectedConflictIntent = Interlocked.Read(ref composerRecoveryConflictIntent);
        long? receivingConflictIntent = null;
        var expectedLoaded = composerRecoveryLoaded;
        var expectedHas = HasComposerRecovery;
        var visibility = Volatile.Read(ref hasComposerRecoveryRefreshRevision);
        var account = CaptureSelectedAccountFlight();
        var accountIntent = selectedAccountSelectionIntentRevision;
        var accountIncarnation = account.Account?.AccountIncarnationId;
        var identity = SelectedComposerIdentity;
        var identityIntent = Interlocked.Read(ref selectedComposerIdentityIntentRevision);
        var open = IsComposerOpen;
        var openIntent = Interlocked.Read(ref isComposerOpenIntentRevision);
        var locale = ShellLocalization;
        var localeRevision = LocalizationCaptionRevision;
        var slotIntents = new[]
        {
            Interlocked.Read(ref composerRecoveryAttachmentSlotIntents[0]),
            Interlocked.Read(ref composerRecoveryAttachmentSlotIntents[1]),
            Interlocked.Read(ref composerRecoveryAttachmentSlotIntents[3])
        };
        var receivingSlot = -1;
        long receivingSlotIntent = 0;
        ComposerRecoverySnapshot? receivingValue = null;
        bool? receivingConflict = null;
        var receivingLoaded = false;
        var receivingVisibility = false;
        var plannedVisibility = 0L;
        var plannedHas = false;

        bool ContextCurrent() => !disposed && !mailContentActorHandoffUnavailable &&
            !Volatile.Read(ref startupShutdownRequested) && !Volatile.Read(ref backgroundOwnedWorkClosed) &&
            Avalonia.Threading.Dispatcher.UIThread.CheckAccess() && ReferenceEquals(statusPresentationActor, actor) &&
            (actor is null || actor.IsCurrentActor) && ReferenceEquals(statusPresentationActor, actor) &&
            ReferenceEquals(Composer, editor) && OwnsSelectedAccountFlight(account) &&
            selectedAccountSelectionIntentRevision == accountIntent && account.Account?.AccountIncarnationId == accountIncarnation &&
            ReferenceEquals(ShellLocalization, locale) && LocalizationCaptionRevision == localeRevision;
        int IntentIndex(int slot) => slot == 3 ? 2 : slot;
        bool SlotCurrent(int index, ComposerRecoverySnapshot? expected)
        {
            var actualIntent = Interlocked.Read(ref composerRecoveryAttachmentSlotIntents[index]);
            return (actualIntent == slotIntents[IntentIndex(index)] || receivingSlot == index && actualIntent == receivingSlotIntent) &&
                (ReferenceEquals(GetComposerRecoveryAttachmentSlot(index), expected) ||
                    receivingSlot == index && ReferenceEquals(GetComposerRecoveryAttachmentSlot(index), receivingValue));
        }
        bool Current() => ContextCurrent() &&
            Interlocked.Read(ref composerRestoreAttemptVersion) == attempt &&
            Interlocked.Read(ref forwardPreparationVersion) == forward &&
            composerPublicationSession.IsCurrent(stamp) && editor.EditRevision == editRevision &&
            (!requireEditor || IsComposerEditable && !IsComposerRecoverySaveSuppressed) &&
            Volatile.Read(ref replyPreparationMutationDepth) == 0 &&
            (!requireRecovery || composerRecoveryLoaded && HasComposerRecovery) &&
            (composerRecoveryLoaded == expectedLoaded || receivingLoaded && composerRecoveryLoaded) &&
            (HasComposerRecovery == expectedHas || receivingVisibility && HasComposerRecovery == plannedHas) &&
            (Volatile.Read(ref hasComposerRecoveryRefreshRevision) == visibility || receivingVisibility &&
                Volatile.Read(ref hasComposerRecoveryRefreshRevision) == plannedVisibility) &&
            SlotCurrent(0, expectedState) && SlotCurrent(1, expectedPending) && SlotCurrent(3, expectedPredecessor) &&
            (composerRecoveryConflict == expectedConflict || composerRecoveryConflict == receivingConflict) &&
            (Interlocked.Read(ref composerRecoveryConflictIntent) == expectedConflictIntent ||
                Interlocked.Read(ref composerRecoveryConflictIntent) == receivingConflictIntent) &&
            uncertainComposerSubmission is null && ReferenceEquals(SelectedComposerIdentity, identity) &&
            Interlocked.Read(ref selectedComposerIdentityIntentRevision) == identityIntent &&
            IsComposerOpen == open && Interlocked.Read(ref isComposerOpenIntentRevision) == openIntent;

        bool BeginSelection()
        {
            if (!Current()) return false;
            attempt = Interlocked.Increment(ref composerRestoreAttemptVersion);
            forward = Interlocked.Increment(ref forwardPreparationVersion);
            return Current();
        }
        bool Store(int index, ComposerRecoverySnapshot value)
        {
            if (!Current()) return false;
            receivingSlot = index; receivingValue = value;
            receivingSlotIntent = unchecked(slotIntents[IntentIndex(index)] + 1);
            try { return TrySetComposerRecoveryAttachmentSlotOwned(index, value, Current); }
            finally
            {
                if (ReferenceEquals(GetComposerRecoveryAttachmentSlot(index), value) &&
                    Interlocked.Read(ref composerRecoveryAttachmentSlotIntents[index]) == receivingSlotIntent)
                {
                    slotIntents[IntentIndex(index)] = receivingSlotIntent;
                    if (index == 0) expectedState = value;
                    else if (index == 1) expectedPending = value;
                    else if (index == 3) expectedPredecessor = value;
                }
                receivingSlot = -1; receivingValue = null;
            }
        }
        bool SetSaveHold(bool held)
        {
            if (!Current()) return false;
            receivingConflict = held;
            receivingConflictIntent = unchecked(expectedConflictIntent + 1);
            try { return TrySetComposerRecoveryConflictOwned(held, Current); }
            finally
            {
                if (composerRecoveryConflict == held && Interlocked.Read(ref composerRecoveryConflictIntent) == receivingConflictIntent)
                { expectedConflict = held; expectedConflictIntent = receivingConflictIntent.Value; }
                receivingConflict = null; receivingConflictIntent = null;
            }
        }
        bool ReceiveManaged(ComposerRecoverySnapshot value)
        {
            if (!Current() || !Store(0, value) || !Current() || !Store(1, value) || !Current()) return false;
            receivingLoaded = true;
            try { composerRecoveryLoaded = true; }
            finally { if (composerRecoveryLoaded) expectedLoaded = true; receivingLoaded = false; }
            if (!Current()) return false;
            receivingVisibility = true; plannedHas = !value.IsRetired;
            plannedVisibility = unchecked(visibility + 1);
            try
            {
                if (!TrySetHasComposerRecoveryOwned(plannedHas, Current)) return false;
            }
            finally
            {
                if (Volatile.Read(ref hasComposerRecoveryRefreshRevision) == plannedVisibility)
                { visibility = plannedVisibility; expectedHas = HasComposerRecovery; }
                receivingVisibility = false;
            }
            return Current() && TrySetComposerRecoveryUpdatedAtUtcOwned(value.IsRetired ? null : value.UpdatedAtUtc, Current);
        }
        void Receive(ComposerRecoverySnapshot value, bool selected)
        {
            if (!Current()) return;
            var previous = expectedState;
            if (!Store(0, value) || !Current()) return;
            if (ReferenceEquals(expectedPending, previous) && (!Store(1, value) || !Current())) return;
            if (ReferenceEquals(expectedPredecessor, previous) && (!Store(3, value) || !Current())) return;
            if (!SetSaveHold(!selected)) return;
            _ = TrySetComposerRecoveryUpdatedAtUtcOwned(value.UpdatedAtUtc, Current);
            if (Current()) NotifyComposerSubmissionChanged(Current);
        }
        void HoldKnownGuard()
        {
            if (SetSaveHold(true) && Current()) NotifyComposerSubmissionChanged(Current);
        }
        return new(original, Current, ContextCurrent, () => attempt, BeginSelection, Receive, ReceiveManaged, SetSaveHold, HoldKnownGuard);
    }

    private sealed class ComposerPreservedInputChoice(ComposerRecoverySnapshot? original,
        Func<bool> sourceCurrent, Func<bool> contextCurrent, Func<long> restoreAttempt, Func<bool> beginSelection,
        Action<ComposerRecoverySnapshot, bool> receiveMain, Func<ComposerRecoverySnapshot, bool> receiveManagedMain,
        Func<bool, bool> setSaveHold, Action holdKnownGuard)
    {
        internal ComposerRecoverySnapshot Original => original ?? throw ComposerPreservedHeld();
        internal Func<bool> SourceCurrent { get; } = sourceCurrent;
        internal Func<bool> ContextCurrent { get; } = contextCurrent;
        internal Func<long> RestoreAttempt { get; } = restoreAttempt;
        internal Func<bool> BeginSelection { get; } = beginSelection;
        internal Action<ComposerRecoverySnapshot, bool> ReceiveMain { get; } = receiveMain;
        internal Func<ComposerRecoverySnapshot, bool> ReceiveManagedMain { get; } = receiveManagedMain;
        internal Func<bool, bool> SetSaveHold { get; } = setSaveHold;
        internal Action HoldKnownGuard { get; } = holdKnownGuard;
        internal ComposerRecoveryCodec.Captured? Capture;
        internal bool CapacityHeld;
        internal Task? CaptureRetirement;
        internal ComposerRecoveryService.PreservedInputOperation? Operation;
        internal ComposerRecoveryService.PreservedInputAcknowledgement? Acknowledgement;
        internal Task<ComposerRecoveryService.PreservedInputAcknowledgement>? ActualKeep, ActualPublication;
        internal Task<ComposerRecoverySnapshot>? ActualSelection;
        internal ComposerRecoverySnapshot? KnownSelected;
        internal ComposerRecoveryService.PreservedInputCheckOperation? ManagedCheck;
        internal ComposerRecoveryService.PreservedInputCheckOperation.ManagedInputAction? ManagedAction;
        internal ComposerRecoveryService.PreservedInputCheckOperation.ManagedEditorReview? EditorReview;
        internal Task<ComposerRecoverySnapshot>? ActualEditorReview;
        internal Task<ComposerRecoveryService.PreservedInputCheckOperation.ManagedInputResult>? ActualManaged;
        internal ComposerRecoveryService.PreservedInputCheckOperation.ManagedInputResult? KnownManaged;
        internal ComposeDraftViewModel? CloseEditor;
        internal long CloseEditorEdit, CloseInputMutationRevision;
        internal ProfileExportCoordinator.ComposerCloseCoverageOperation? CloseCoverage;
        internal Task? ActualCloseCoverage;
        internal ProfileExportCoordinator.ComposerCloseCoverageObservation? KnownCloseCoverage;
    }

    private void PublishComposerPreservedStatus(string key, Func<bool> current)
    {
        if (!current()) return;
        var assignment = Interlocked.Increment(ref composerPreservedStatusRevision);
        bool Owns() => current() && assignment == Interlocked.Read(ref composerPreservedStatusRevision);
        if (!Owns()) return;
        OnPropertyChanging(nameof(ComposerPreservedInputStatus));
        if (!Owns()) return;
        composerPreservedStatusKey = key;
        OnPropertyChanged(nameof(ComposerPreservedInputStatus));
    }

    private void NotifyComposerPreservedInputChanged(Func<bool>? continuation = null)
    {
        foreach (var name in new[] { nameof(CanKeepBothComposerInputs), nameof(CanCheckPreservedComposerInputs),
                     nameof(CanSelectCapturedComposerInput), nameof(HasCapturedComposerInputSelection),
                     nameof(CanUpgradePreservedComposerInputs), nameof(CanContinuePreservedComposerAction),
                     nameof(CanUseObservedComposerRecovery), nameof(ComposerPreservedCopies), nameof(HasManagedComposerCopies) })
        {
            if (continuation?.Invoke() == false) return;
            OnPropertyChanged(name);
        }
        if (continuation?.Invoke() == false) return;
        KeepBothComposerInputsCommand.NotifyCanExecuteChanged();
        if (continuation?.Invoke() == false) return;
        CheckPreservedComposerInputsCommand.NotifyCanExecuteChanged();
        if (continuation?.Invoke() == false) return;
        SelectCapturedComposerInputCommand.NotifyCanExecuteChanged();
        if (continuation?.Invoke() == false) return;
        UpgradePreservedComposerInputsCommand.NotifyCanExecuteChanged();
        if (continuation?.Invoke() == false) return;
        ContinuePreservedComposerActionCommand.NotifyCanExecuteChanged();
        if (continuation?.Invoke() == false) return;
        UseObservedComposerRecoveryCommand.NotifyCanExecuteChanged();
        foreach (var copy in composerPreservedCopies)
        {
            if (continuation?.Invoke() == false) return;
            copy.NotifyActions(() => continuation?.Invoke() != false);
        }
    }

    private Task CloseComposerPreservedInputOwnershipAsync()
    {
        RequireIndependentBackgroundOwnedWorkClose();
        lock (backgroundOwnedWorkGate)
        {
            Volatile.Write(ref composerPreservedClosed, true);
            if (composerPreservedClose is not null) return composerPreservedClose;
            var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            composerPreservedClose = completion.Task; // Before reentrant close work.
            composerPreservedCloseDrive = CloseAsync(completion);
            return composerPreservedClose;
        }
        async Task CloseAsync(TaskCompletionSource<bool> completion)
        {
            Exception? first = composerPreservedFailure ?? composerPreservedRetirementFailure;
            async Task Join(Task? actual)
            {
                if (actual is null) return;
                try { await actual.ConfigureAwait(false); }
                catch (Exception error) { first ??= error; }
            }
            try
            {
                Task? drain = null;
                try { drain = composerPreservedActionAdmission.CloseAdmission(); }
                catch (Exception error) { first ??= error; composerPreservedRetirementFailure ??= error; }
                // Direct/forced close must release the exact held coverage
                // BEFORE joining the action which awaits that release. The
                // original coordinator/domain ancestry still refuses self-close.
                Task? coverageDrain = null;
                if (composerOrdinaryCloseChoice?.CloseCoverage is { } coverage)
                    try { coverageDrain = coverage.ReleaseAndJoinAsync(shutdown: true); }
                    catch (Exception error) { first ??= error; composerPreservedRetirementFailure ??= error; }
                // This named actual Task is independent of observer setup and
                // is joined even when acquiring the shared drain failed.
                await Join(composerPreservedActualAction);
                await Join(coverageDrain);
                if (composerPreservedUnconfirmedBinding is { } binding && drain?.IsCompleted != true)
                {
                    // The exact original task is now terminal; same-task Bind
                    // uses Framework's existing terminal observation, not a new
                    // observer/producer or invented completion acknowledgement.
                    try { binding.Reservation.Bind(binding.Actual); composerPreservedUnconfirmedBinding = null; }
                    catch (Exception error) { first ??= error; composerPreservedRetirementFailure ??= error; }
                }
                if (drain is null)
                    try { drain = composerPreservedActionAdmission.CloseAdmission(); }
                    catch (Exception error) { first ??= error; composerPreservedRetirementFailure ??= error; }
                await Join(drain);
                // Snapshot after action drain: even a synchronous failed action
                // registered its distinct reporting frame before terminal Bind.
                // Callback self/ancestor close is refused by the SAME marker;
                // independent close joins real observation/dispatch before origins.
                if (composerPreservedCompletion is { } feedback)
                {
                    await Join(feedback.Observer);
                    await Join(feedback.Reporter);
                    await Join(feedback.Dispatch);
                    if (feedback.HasUnreceivedReturn) await Join(feedback.UnreceivedReturn.Task);
                }
                // Admission is drained before origin snapshots; every admitted
                // choice has registered its actual operations by this point.
                if (composerPreservedChoice?.Capture is { } capture)
                    try { capture.Dispose(); composerPreservedChoice.Capture = null; }
                    catch (Exception error) { composerPreservedRetirementFailure ??= error; first ??= error; }
                if (composerManagedChoice?.Capture is { } managedCapture)
                    try { managedCapture.Dispose(); composerManagedChoice.Capture = null; }
                    catch (Exception error) { composerPreservedRetirementFailure ??= error; first ??= error; }
                if (composerPreservedChoice?.Operation is { } keep)
                    try { await keep.DisposeAsync(); }
                    catch (Exception error) { composerPreservedRetirementFailure ??= error; first ??= error; }
                if (composerPreservedCheck is { } check)
                    try { await check.DisposeAsync(); }
                    catch (Exception error) { composerPreservedRetirementFailure ??= error; first ??= error; }
                first ??= composerPreservedRetirementFailure ?? composerPreservedFailure;
            }
            catch (Exception error) { first ??= error; composerPreservedRetirementFailure ??= error; }
            finally
            {
                if (first is null) completion.TrySetResult(true);
                else completion.TrySetException(first);
            }
        }
    }

    private static InvalidOperationException ComposerPreservedHeld() => new(
        "The exact original inputs or their cleanup could not be confirmed. Both inputs and known outcomes remain for review.");
}
