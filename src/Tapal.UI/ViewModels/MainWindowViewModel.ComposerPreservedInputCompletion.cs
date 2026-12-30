// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Runtime.ExceptionServices;
using CommunityToolkit.Mvvm.Input;
using Innvt.Framework.Core.Lifetime;
using Tapal.App.Services;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    // One shared OriginalTaskAwait observer follows the original action; its
    // separately retained product reporter publishes terminal presentation.
    // A newer action cannot replace an unfinished/uncertain reporting frame.
    private ComposerPreservedActionCompletion? composerPreservedCompletion;

    private sealed class ComposerPreservedActionCompletion
    {
        internal readonly MainWindowViewModel Owner;
        internal readonly Task Actual;
        internal readonly IAsyncRelayCommand? Activity;
        internal readonly StatusPresentationActorBinding? Actor;
        internal readonly OriginalTaskAwaitReceipt Receipt;
        internal readonly TaskCompletionSource<bool> Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource<bool> UnreceivedReturn = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Func<Task>? PublicationReceiver;
        internal object ReportingReceiver;
        internal Task? Observer, Reporter, Dispatch;
        internal bool ObserverEntryAttempted, ReporterEntryAttempted, DispatchEntryAttempted;
        internal bool BindingConfirmed, PublicationReturnedNormally, PublicationRevoked, ReportingFinished;
        internal Exception? SetupFailure, ReportingFailure, ReceiptRecordingFailure, ReleaseFailure;

        internal ComposerPreservedActionCompletion(MainWindowViewModel owner, Task actual,
            IAsyncRelayCommand? activity, StatusPresentationActorBinding? actor,
            OperationAdmission.Reservation reservation)
        {
            Owner = owner; Actual = actual; Activity = activity; Actor = actor;
            Receipt = new(owner, actual, reservation.Bind, laterReportingFailureCapacity: 2);
            ReportingReceiver = Release.Task;
        }

        internal bool HasUnreceivedReturn =>
            (ObserverEntryAttempted && Observer is null) ||
            (ReporterEntryAttempted && Reporter is null) ||
            (DispatchEntryAttempted && Dispatch is null);
    }

    private ComposerPreservedActionCompletion? GetComposerPreservedCompletion(Task? actual) =>
        composerPreservedCompletion is { } frame && ReferenceEquals(frame.Actual, actual) ? frame : null;

    private bool CanBeginComposerPreservedCompletion()
    {
        if (composerPreservedCompletion is not { } frame) return true;
        // This is only a pre-effect entry fence, deliberately NOT CanExecute.
        // Availability inside a reporter cannot depend on that reporter's own
        // terminal Task. A refused entry starts/acknowledges no operation.
        if (!frame.Actual.IsCompleted || frame.Observer is not { IsCompletedSuccessfully: true } ||
            frame.Reporter is not { IsCompletedSuccessfully: true } ||
            frame.Dispatch is { IsCompleted: false } || !frame.ReportingFinished ||
            frame.HasUnreceivedReturn || frame.SetupFailure is not null || frame.ReportingFailure is not null ||
            frame.ReceiptRecordingFailure is not null || frame.ReleaseFailure is not null) return false;
        // The observer and reporter have both fully returned before reading
        // their serialized receipt; terminal reporting is not business success.
        return frame.Receipt.PhasesObserved && !frame.Receipt.ReportingIncomplete && frame.BindingConfirmed;
    }

    private ComposerPreservedActionCompletion BeginComposerPreservedCompletion(Task actual,
        IAsyncRelayCommand? activity, StatusPresentationActorBinding? actor,
        OperationAdmission.Reservation reservation)
    {
        var frame = new ComposerPreservedActionCompletion(this, actual, activity, actor, reservation);
        composerPreservedCompletion = frame; // Before helper/factory/callback entry.
        try
        {
            frame.PublicationReceiver = () => PublishComposerPreservedCompletionAsync(frame);
            frame.ReporterEntryAttempted = true;
            frame.Reporter = ReportComposerPreservedCompletionAsync(frame);
            frame.ObserverEntryAttempted = true;
            frame.Observer = OriginalTaskAwait.ObserveAsync(frame.Receipt);
            // The original entry barrier is still closed, or actual is an
            // already-terminal synchronous failure. Receipt reads are therefore
            // serialized before any later await-phase writes can progress.
            frame.BindingConfirmed = frame.Receipt.RetentionReturnedNormally;
            if (!frame.Receipt.RetentionEntered || !frame.Receipt.AwaitEntered ||
                (!frame.BindingConfirmed && frame.Receipt.RetentionFailure is null))
                throw ComposerPreservedHeld();
        }
        catch (Exception error)
        {
            frame.SetupFailure ??= error;
            lock (backgroundOwnedWorkGate) composerPreservedRetirementFailure ??= error;
            throw;
        }
        // The existing factory catch owns SAME-task Bind retry and original
        // entry faulting. Keep this raw retention error separate from F below.
        if (frame.Receipt.RetentionFailure is { } retention)
            ExceptionDispatchInfo.Capture(retention).Throw();
        return frame;
    }

    private void ReleaseComposerPreservedCompletion(ComposerPreservedActionCompletion? frame)
    {
        if (frame is null) return;
        try { frame.Release.TrySetResult(true); }
        catch (Exception error)
        {
            frame.ReleaseFailure ??= error;
            lock (backgroundOwnedWorkGate) composerPreservedRetirementFailure ??= error;
        }
    }

    private bool OwnsComposerPreservedCompletion(ComposerPreservedActionCompletion frame) =>
        ReferenceEquals(frame.Owner, this) && ReferenceEquals(composerPreservedCompletion, frame) &&
        ReferenceEquals(composerPreservedActualAction, frame.Actual) &&
        ReferenceEquals(composerPreservedInputActivity, frame.Activity) &&
        !disposed && !mailContentActorHandoffUnavailable && !Volatile.Read(ref startupShutdownRequested) &&
        !Volatile.Read(ref backgroundOwnedWorkClosed) && !Volatile.Read(ref composerPreservedClosed);

    private async Task ReportComposerPreservedCompletionAsync(ComposerPreservedActionCompletion frame)
    {
        await frame.Release.Task.ConfigureAwait(false);
        try
        {
            if (frame.Observer is not { } observer)
            {
                // A helper/factory return that was not received is not a clean
                // observation. No timeout or private signal manufactures it.
                await frame.UnreceivedReturn.Task.ConfigureAwait(false);
                return;
            }
            frame.ReportingReceiver = observer;
            await observer.ConfigureAwait(false);
            if (!frame.Receipt.PhasesObserved || !ReferenceEquals(frame.Receipt.OriginalOwner, this) ||
                !ReferenceEquals(frame.Receipt.OriginalTask, frame.Actual) || !frame.Actual.IsCompleted)
                throw ComposerPreservedHeld();
            if (!OwnsComposerPreservedCompletion(frame))
            {
                frame.PublicationRevoked = frame.ReportingFinished = true;
                return;
            }
            var receiver = frame.PublicationReceiver ?? throw ComposerPreservedHeld();
            frame.ReportingReceiver = receiver;
            frame.DispatchEntryAttempted = true;
            // Production uses the original live actor transport. The original
            // null-actor compatibility path still uses the SAME actual UI
            // dispatcher/marker, never a thread-pool publication shortcut.
            frame.Dispatch = statusPresentationActor is null
                ? InvokeTapalLiveUiTaskAsync(Avalonia.Threading.Dispatcher.UIThread,
                    () => RunBackgroundOwnedTaskBodyAsync(receiver))
                : InvokeBackgroundOwnedUiTaskAsync(receiver);
            await frame.Dispatch.ConfigureAwait(false);
            if (!frame.PublicationReturnedNormally) frame.PublicationRevoked = true;
            frame.ReportingFinished = true; // Only after actual dispatcher wrapper return.
        }
        catch (Exception error)
        {
            // Operation/retention FIRST remains in its original owner/receipt.
            // This later receiver/error pair is presentation debt, not a new
            // operation result or an acknowledgement of physical cleanup.
            frame.ReportingFailure ??= error;
            lock (backgroundOwnedWorkGate) composerPreservedRetirementFailure ??= error;
            try
            {
                if (frame.Receipt.PhasesObserved)
                    frame.Receipt.RecordReportingFailure(frame.ReportingReceiver, error);
            }
            catch (Exception recording)
            {
                frame.ReceiptRecordingFailure ??= recording;
                lock (backgroundOwnedWorkGate) composerPreservedRetirementFailure ??= recording;
            }
            throw;
        }
    }

    private Task PublishComposerPreservedCompletionAsync(ComposerPreservedActionCompletion frame)
    {
        bool Current() => OwnsComposerPreservedCompletion(frame) && frame.Actual.IsCompleted &&
            Avalonia.Threading.Dispatcher.UIThread.CheckAccess() &&
            ReferenceEquals(statusPresentationActor, frame.Actor) &&
            (frame.Actor is null || frame.Actor.IsCurrentActor) &&
            ReferenceEquals(statusPresentationActor, frame.Actor);
        // InvokeBackgroundOwnedUiTaskAsync/RunBackgroundOwnedTaskBodyAsync owns
        // the original invocation marker across every callback and its return.
        if (!Current()) { frame.PublicationRevoked = true; return Task.CompletedTask; }
        OnPropertyChanged(nameof(IsComposerPreservedInputRunning));
        if (!Current()) { frame.PublicationRevoked = true; return Task.CompletedTask; }
        NotifyComposerPreservedInputChanged(Current);
        if (!Current()) { frame.PublicationRevoked = true; return Task.CompletedTask; }
        frame.PublicationReturnedNormally = true;
        return Task.CompletedTask;
    }
}
