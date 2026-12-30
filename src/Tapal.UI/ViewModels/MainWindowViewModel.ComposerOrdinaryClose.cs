// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Tapal.App.Services;
using Tapal.Core.Domain;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    // Witnesses of the SAME original action and real capture/pause operation;
    // no second input store, busy controller or shutdown flight is introduced.
    private ComposerPreservedInputChoice? composerOrdinaryCloseChoice;
    private Task? composerOrdinaryCloseActual, composerOrdinaryCloseRelease, composerOrdinaryCloseReleaseDrive;
    private bool composerOrdinaryCloseNoRecoveryHold;
    private bool composerOrdinaryCloseInputSealed, composerOrdinaryCloseReleaseRetired;

    // Current save holds, not historical manager choices or Ready capability.
    // The original service refuses ordinary saves over these staged states;
    // successful Resume/Keep may clear conflict and later enter its own durable
    // prepared workflow, whose existing close owner stays authoritative.
    private bool RequiresComposerInputCloseCoverage => composerRecoveryConflict ||
        composerRecoveryState?.PreservedInput is ComposerPreservedInputReference { Phase: ComposerPreservedInputPhase.Staged } or
            ComposerManagedInputReference { Transition: not null };

    private bool CanOwnComposerInputCloseContext =>
        Avalonia.Threading.Dispatcher.UIThread.CheckAccess() && !disposed &&
        !mailContentActorHandoffUnavailable && !Volatile.Read(ref startupShutdownRequested) &&
        !Volatile.Read(ref backgroundOwnedWorkClosed) && !Volatile.Read(ref composerPreservedClosed) &&
        (statusPresentationActor is null || !statusPresentationActor.IsHeadless && statusPresentationActor.IsCurrentActor) &&
        composerPreservedUnconfirmedBinding is null && composerPreservedRetirementFailure is null;

    internal bool CanBeginComposerInputOrdinaryDesktopClose() => CanOwnComposerInputCloseContext &&
        !composerPreservedBusy && !IsComposerPreservedInputRunning && CanBeginComposerPreservedCompletion() &&
        (!RequiresComposerInputCloseCoverage || !Composer.HasAcceptedInputInFlight && CanCheckPreservedComposerInputs && IsComposerEditable &&
            !IsComposerRecoverySaveSuppressed && uncertainComposerSubmission is null &&
            Volatile.Read(ref replyPreparationMutationDepth) == 0 && forwardComposerMutationExpectation is null &&
            profileExportCoordinator is not null);

    internal async Task<bool> PrepareComposerInputOrdinaryDesktopCloseAsync()
    {
        if (composerOrdinaryCloseChoice is not null || composerOrdinaryCloseActual is not null)
            await ReleaseComposerInputOrdinaryDesktopCloseAsync(shutdown: false);
        if (composerOrdinaryCloseRelease is { IsCompletedSuccessfully: false } && !composerOrdinaryCloseReleaseRetired) return false;
        composerOrdinaryCloseRelease = composerOrdinaryCloseReleaseDrive = null;
        composerOrdinaryCloseReleaseRetired = false;
        composerOrdinaryCloseNoRecoveryHold = false;
        if (!CanOwnComposerInputCloseContext || composerPreservedBusy || IsComposerPreservedInputRunning ||
            !CanBeginComposerPreservedCompletion())
        { ReportComposerInputOrdinaryDesktopCloseHeld(); return false; }
        if (!RequiresComposerInputCloseCoverage)
        {
            // Preserve ordinary, unconflicted autosave/close behavior. This
            // finite held-input fix is not a new ordinary autosave guarantee.
            composerOrdinaryCloseNoRecoveryHold = true;
            return true;
        }
        if (Composer.HasAcceptedInputInFlight || !CanCheckPreservedComposerInputs || !IsComposerEditable || IsComposerRecoverySaveSuppressed ||
            uncertainComposerSubmission is not null || Volatile.Read(ref replyPreparationMutationDepth) != 0 ||
            forwardComposerMutationExpectation is not null || profileExportCoordinator is null)
        { ReportComposerInputOrdinaryDesktopCloseHeld(); return false; }

        // Advisory memory-only original source bounds before consuming an
        // action. Invalid user text can be corrected and retried; the original
        // capture still validates again before any real pause/read producer.
        try { AdmitComposerRecoverySource(); }
        catch (InvalidOperationException) { ReportComposerInputOrdinaryDesktopCloseHeld(); return false; }
        var actual = StartComposerPreservedAction(ComposerPreservedAction.VerifyOrdinaryClose);
        composerOrdinaryCloseActual = actual; // Exact returned action, never its observation/reporter.
        var choice = composerOrdinaryCloseChoice;
        if (choice?.CloseCoverage is not { } coverage || !ReferenceEquals(composerPreservedActualAction, actual))
        { ReportComposerInputOrdinaryDesktopCloseHeld(); return false; }
        // Setup/entry/source refusal can settle actual before a producer ever
        // starts. Observe the real competing return; do not wait forever for an
        // observation from a producer which was never entered, or fabricate it.
        await Task.WhenAny(coverage.Observation, actual);
        if (!coverage.Observation.IsCompletedSuccessfully)
        { ReportComposerInputOrdinaryDesktopCloseHeld(); return false; }
        choice.KnownCloseCoverage = await coverage.Observation;
        if (!HasCurrentComposerInputOrdinaryCloseCoverage())
        { ReportComposerInputOrdinaryDesktopCloseHeld(); return false; }
        // Deliberately do not await actual/Full here: they still own the live
        // exclusive pause. App consumes this exact observation LAST and releases
        // it on rejection or after genuine ordinary admission, before shutdown.
        return true;
    }

    internal bool TryConsumeComposerInputOrdinaryDesktopClose()
    {
        if (!HasCurrentComposerInputOrdinaryCloseCoverage()) return false;
        if (composerOrdinaryCloseNoRecoveryHold) return true;
        if (composerOrdinaryCloseChoice is not { CloseEditor: { } editor } choice) return false;
        // LAST callback-free consume closes SAME editor input acceptance. Any
        // original scalar/collection callback or accepted async intake still
        // in flight refuses this seal. Queued later setters cannot store C3.
        composerOrdinaryCloseInputSealed = editor.TrySealOrdinaryCloseInput(choice, choice.CloseEditorEdit, choice.CloseInputMutationRevision);
        return composerOrdinaryCloseInputSealed;
    }

    private bool HasCurrentComposerInputOrdinaryCloseCoverage()
    {
        // No callback, parser, writer, dispatcher or filesystem/key operation.
        if (!CanOwnComposerInputCloseContext) return false;
        if (composerOrdinaryCloseNoRecoveryHold)
            return !RequiresComposerInputCloseCoverage && !composerPreservedBusy &&
                !IsComposerPreservedInputRunning && CanBeginComposerPreservedCompletion();
        if (composerOrdinaryCloseChoice is not { CloseCoverage: { } coverage, KnownCloseCoverage: { } known } choice ||
            composerOrdinaryCloseActual is not { IsCompleted: false } actual ||
            !ReferenceEquals(composerPreservedActualAction, actual) ||
            !ReferenceEquals(choice.ActualCloseCoverage, coverage.Full) ||
            GetComposerPreservedCompletion(actual) is not { BindingConfirmed: true } feedback ||
            feedback.SetupFailure is not null || feedback.ReportingFailure is not null ||
            feedback.ReceiptRecordingFailure is not null || feedback.ReleaseFailure is not null ||
            feedback.HasUnreceivedReturn || !choice.SourceCurrent()) return false;
        // This is a live original physical exclusion plus fully returned capture
        // read, not a historical acknowledgement or editor-only generation.
        return coverage.IsCurrentHeldObservation(known);
    }

    internal Task ReleaseComposerInputOrdinaryDesktopCloseAsync(bool shutdown)
    {
        RequireIndependentBackgroundOwnedWorkClose();
        var choice = composerOrdinaryCloseChoice;
        Task? coverageFull = null;
        // Synchronously signal the real original producer BEFORE any join of
        // the encompassing action/VM shutdown. Repetition joins the same Full.
        if (choice?.CloseCoverage is { } coverage)
            coverageFull = coverage.ReleaseAndJoinAsync(shutdown);
        lock (backgroundOwnedWorkGate)
        {
            if (composerOrdinaryCloseRelease is not null) return composerOrdinaryCloseRelease;
            var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            composerOrdinaryCloseRelease = completion.Task;
            composerOrdinaryCloseReleaseDrive = ReleaseAsync(completion, coverageFull, composerOrdinaryCloseActual, choice);
            return composerOrdinaryCloseRelease;
        }

        async Task ReleaseAsync(TaskCompletionSource<bool> completion, Task? producer, Task? actual,
            ComposerPreservedInputChoice? originalChoice)
        {
            Exception? first = null;
            async Task Join(Task? original)
            {
                if (original is null) return;
                try { await original; }
                catch (Exception error) { first ??= error; }
            }
            await Join(producer);
            await Join(actual);
            if (GetComposerPreservedCompletion(actual) is { } feedback)
            {
                await Join(feedback.Observer);
                await Join(feedback.Reporter);
                await Join(feedback.Dispatch);
                if (feedback.HasUnreceivedReturn) await Join(feedback.UnreceivedReturn.Task);
            }
            var originalFeedback = GetComposerPreservedCompletion(actual);
            var retired = first is null || originalChoice is { CloseCoverage: { HasCleanRetirementReturn: true },
                    CaptureRetirement.IsCompletedSuccessfully: true } && actual?.IsCompleted == true &&
                composerPreservedRetirementFailure is null && originalFeedback is { BindingConfirmed: true,
                    SetupFailure: null, ReportingFailure: null, ReceiptRecordingFailure: null, ReleaseFailure: null,
                    HasUnreceivedReturn: false, ReportingFinished: true,
                    Observer.IsCompletedSuccessfully: true, Reporter.IsCompletedSuccessfully: true } &&
                (originalFeedback.Dispatch is null || originalFeedback.Dispatch.IsCompletedSuccessfully);
            composerOrdinaryCloseReleaseRetired = retired;
            if (retired)
            {
                // On refusal only, reopen this exact input owner AFTER all
                // capture/pause/action/reporter cleanup has really returned.
                if (!shutdown && !disposed && !Volatile.Read(ref startupShutdownRequested) &&
                    !Volatile.Read(ref backgroundOwnedWorkClosed) && !Volatile.Read(ref composerPreservedClosed) &&
                    originalChoice?.CloseCoverage?.ShutdownRequested != true && composerOrdinaryCloseInputSealed &&
                    originalChoice is not null)
                {
                    originalChoice.CloseEditor?.ReleaseOrdinaryCloseInput(originalChoice);
                    composerOrdinaryCloseInputSealed = false;
                }
                if (ReferenceEquals(composerOrdinaryCloseChoice, originalChoice)) composerOrdinaryCloseChoice = null;
                if (ReferenceEquals(composerOrdinaryCloseActual, actual)) composerOrdinaryCloseActual = null;
                composerOrdinaryCloseNoRecoveryHold = false;
                // Keep the original body fault observable without relabeling
                // it physical debt or poisoning a later genuine retry.
                if (first is null) completion.TrySetResult(true);
                else completion.TrySetException(first);
            }
            else
            {
                composerPreservedRetirementFailure ??= first;
                completion.TrySetException(first ?? ComposerPreservedHeld());
            }
        }
    }

    internal void ReportComposerInputOrdinaryDesktopCloseHeld()
    {
        if (!Avalonia.Threading.Dispatcher.UIThread.CheckAccess() || disposed) return;
        using var invocation = new BackgroundOwnedInvocationScope(this);
        var actor = statusPresentationActor;
        var editor = Composer;
        var edit = editor.EditRevision;
        var stamp = composerPublicationSession.CaptureStamp();
        var locale = ShellLocalization;
        var localeRevision = LocalizationCaptionRevision;
        bool Current() => !disposed && !mailContentActorHandoffUnavailable &&
            !Volatile.Read(ref startupShutdownRequested) && !Volatile.Read(ref backgroundOwnedWorkClosed) &&
            ReferenceEquals(statusPresentationActor, actor) &&
            (actor is null || !actor.IsHeadless && actor.IsCurrentActor) &&
            ReferenceEquals(Composer, editor) && editor.EditRevision == edit && composerPublicationSession.IsCurrent(stamp) &&
            ReferenceEquals(ShellLocalization, locale) && LocalizationCaptionRevision == localeRevision;
        var text = locale["composer.preserved.close-held"].Text;
        PublishComposerPreservedStatus("composer.preserved.close-held", Current);
        if (Current()) SetStatusText(text, _ => Current());
    }
}
