// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Runtime.ExceptionServices;
using Innvt.Framework.Core.Lifetime;
using Tapal.App.Services;
using Tapal.Core.Contracts;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    // This type bound introduces no practical command quota or physical funding.
    // The existing shared admission follows each actual Core, never its observer.
    private readonly OperationAdmission inboxModeCommandAdmission = new(int.MaxValue);
    private InboxModeCommand? inboxModeCommands;
    private Task? inboxModeCommandClose;
    private readonly TaskCompletionSource inboxModeCommandCloseUnconfirmed =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Exception? inboxModeCommandCloseSetupFailure;
    private Task? inboxModeServiceClose;
    private Exception? inboxModeServiceCloseEntryFailure;
    private bool inboxModeServiceCloseEntered;

    private enum InboxModeCommandKind { Mode, FullInbox, Reset }

    private sealed class InboxModeCommand(
        InboxModeCommandKind kind, InboxPresentationMode mode, string? accountId,
        MailListSelectionWitness source, MailListContinuity captured,
        OperationAdmission.Reservation reservation)
    {
        internal readonly InboxModeCommandKind Kind = kind;
        internal readonly InboxPresentationMode Mode = mode;
        internal readonly string? AccountId = accountId;
        internal readonly MailListSelectionWitness Source = source;
        internal readonly MailListContinuity Captured = captured;
        internal readonly OperationAdmission.Reservation Reservation = reservation;
        internal readonly TaskCompletionSource Start = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource UnreceivedObservation = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal InboxModeCommand? Next;
        internal InboxModePreferenceService.WriteTicket? Ticket;
        internal Task? Actual, Observer, FallbackObserver;
        internal OriginalTaskAwaitReceipt? Observation, FallbackObservation;
        internal InboxModeCommitReceipt? Commit;
        internal Task<InboxModeCommitReceipt>? CommitTask;
        internal Exception? FirstFailure, SetupFailure, CleanupFailure;
        internal bool ObserverEntered, FallbackObserverEntered, BindingConfirmed, CorePrepared;
    }

    private void RetainInboxModeCommandFailure(InboxModeCommand command, Exception error)
    {
        Interlocked.CompareExchange(ref command.FirstFailure, error, null);
        lock (backgroundOwnedWorkGate) backgroundOwnedWorkFailure ??= command.FirstFailure;
    }

    private Task StartInboxModeCommand(InboxModeCommandKind kind, string? requestedMode = null)
    {
        // A nested ICommand.Execute receives this exact observed faulted Task.
        // Nothing has reserved a command intent or entered the file service.
        if (mailListSynchronousNotificationDepth != 0) return ObserveInboxModeRefusal();
        if (disposed || Volatile.Read(ref startupShutdownRequested) ||
            Volatile.Read(ref backgroundOwnedWorkClosed))
            return ObserveInboxModeCommandRefusal("Inbox mode changes are closed.");
        // The existing unbound host is supported only after its original
        // initialization. Before then it has no eligible ACK receiver.
        if (statusPresentationActor is null && !initialized)
            return ObserveInboxModeCommandRefusal(
                "Initialize this unbound mailbox before changing inbox modes.");
        var mode = InboxPresentationMode.Classic;
        if (kind == InboxModeCommandKind.Reset)
        {
            if (!inboxModesRecovered) return Task.CompletedTask;
        }
        else if (!IsInboxModeAvailable || kind == InboxModeCommandKind.Mode &&
                 (!Enum.TryParse(requestedMode, ignoreCase: false, out mode) || !Enum.IsDefined(mode)))
            return Task.CompletedTask;
        if (statusPresentationActor is { IsCurrentActor: false })
            return ObserveInboxModeCommandRefusal("Inbox mode changes require the original mailbox actor.");

        InboxModeCommand? command = null;
        OperationAdmission.Reservation? reservation = null;
        try
        {
            using var setup = new BackgroundOwnedInvocationScope(this);
            lock (backgroundOwnedWorkGate)
            {
                if (backgroundOwnedWorkClosed || !inboxModeCommandAdmission.TryReserve(out reservation))
                    return ObserveInboxModeCommandRefusal("Inbox mode changes are closed.");
                PruneReturnedInboxModeCommandsUnderGate();
                // This is the actual new command intent, before ticket admission
                // or opaque callbacks. A later command cannot revive this frame.
                var transition = checked(++mailListTransitionGeneration);
                if (kind == InboxModeCommandKind.Reset)
                    checked { inboxModeResetPresentationRevision++; }
                var controls = CaptureMailListControlWitness();
                var source = new MailListSelectionWitness(transition, selectedAccount, selectedFolder,
                    selectedAccountSelectionIntentRevision, selectedFolderSelectionIntentRevision, controls);
                var captured = CaptureMailListContinuity() with
                {
                    Controls = controls, ExpectedRefresh = CaptureMailRefreshIntent()
                };
                command = new(kind, mode, InboxModeAccountId, source, captured, reservation)
                { Next = inboxModeCommands };
                inboxModeCommands = command;
                command.Actual = RunInboxModeCommandCoreAsync(command);
            }
            // Core is still at its entry barrier. The exact original Task is
            // retained before the shared observer's synchronous retention phase.
            command.Observation = new OriginalTaskAwaitReceipt(command, command.Actual,
                command.Reservation.Bind, laterReportingFailureCapacity: 0);
            command.ObserverEntered = true;
            command.Observer = OriginalTaskAwait.ObserveAsync(command.Observation);
            command.BindingConfirmed = command.Observation.RetentionReturnedNormally;
            if (command.Observation.RetentionFailure is { } retention)
                ExceptionDispatchInfo.Capture(retention).Throw();
            if (!command.BindingConfirmed || !command.Observation.AwaitEntered)
                throw new InvalidOperationException("The original inbox mode task observation is unconfirmed.");
            // A scope/entry failure can return a terminal Core before it ever
            // reached Start. That same fault is already observed; admit no ticket
            // that the ended Core cannot retire.
            if (command.Actual.IsCompleted) return command.Actual;
            if (!Volatile.Read(ref command.CorePrepared) || command.Start.Task.IsCompleted)
                throw new InvalidOperationException("The original inbox mode Core entry is unconfirmed.");
            if (OwnsMailListTransitionSource(command.Source))
                command.Ticket = kind == InboxModeCommandKind.Reset
                    ? inboxModePreferenceService.AdmitReset()
                    : inboxModePreferenceService.AdmitSave(command.AccountId, command.Mode);
            command.Start.TrySetResult();
            return command.Actual;
        }
        catch (Exception error)
        {
            if (command?.Actual is not { } actual)
            {
                reservation?.AbandonBeforeTask();
                return ObserveInboxModeCommandRefusal(error);
            }
            command.SetupFailure ??= error;
            RetainInboxModeCommandFailure(command, error);
            // Only the SAME returned Core may repair its original retention.
            // Keep the barrier closed until any received fallback observer owns
            // this exact Task. A previously unreceived helper stays separate debt.
            if (command.Observer is null)
            {
                try
                {
                    command.FallbackObservation = new OriginalTaskAwaitReceipt(command, actual,
                        command.Reservation.Bind, laterReportingFailureCapacity: 0);
                    command.FallbackObserverEntered = true;
                    command.FallbackObserver = OriginalTaskAwait.ObserveAsync(command.FallbackObservation);
                    if (command.FallbackObservation.RetentionReturnedNormally)
                        command.BindingConfirmed = true;
                    if (command.FallbackObservation.RetentionFailure is { } binding)
                        command.CleanupFailure ??= binding;
                }
                catch (Exception observation) { command.CleanupFailure ??= observation; }
            }
            else if (!command.BindingConfirmed)
            {
                try { command.Reservation.Bind(actual); command.BindingConfirmed = true; }
                catch (Exception binding) { command.CleanupFailure ??= binding; }
            }
            command.Start.TrySetException(command.FirstFailure!);
            return actual;
        }
    }

    private static Task ObserveInboxModeCommandRefusal(string message) =>
        ObserveInboxModeCommandRefusal(new InvalidOperationException(message));

    private static Task ObserveInboxModeCommandRefusal(Exception error)
    {
        var refused = Task.FromException(error);
        _ = refused.Exception;
        return refused;
    }

    private async Task RunInboxModeCommandCoreAsync(InboxModeCommand command)
    {
        BackgroundOwnedInvocationScope? invocation = null;
        try
        {
            invocation = new BackgroundOwnedInvocationScope(this);
            // An observation of this actual Core reaching its original closed
            // barrier, not a permission flag or a substitute Task receipt.
            Volatile.Write(ref command.CorePrepared, true);
            await command.Start.Task;
            if (command.Ticket is not null)
                await ExecuteInboxModeCommandAsync(command);
        }
        catch (Exception error)
        {
            RetainInboxModeCommandFailure(command, error);
        }
        finally
        {
            if (command.Ticket is { } ticket)
            {
                try { ticket.Abandon(); }
                catch (Exception error)
                {
                    command.CleanupFailure ??= error;
                    RetainInboxModeCommandFailure(command, error);
                }
            }
            if (invocation is not null)
            {
                try { invocation.Dispose(); }
                catch (Exception error)
                {
                    command.CleanupFailure ??= error;
                    RetainInboxModeCommandFailure(command, error);
                }
            }
        }
        if (command.FirstFailure is { } failure) ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private void PruneReturnedInboxModeCommandsUnderGate()
    {
        InboxModeCommand? prior = null;
        var command = inboxModeCommands;
        while (command is not null)
        {
            var next = command.Next;
            // Only read the shared receipt after its actual observer returned.
            // Raw operation FIRST is also retained by the existing background owner.
            if (command.Actual is { IsCompleted: true } &&
                command.Observer is { IsCompletedSuccessfully: true } &&
                command.BindingConfirmed && command.Observation is { PhasesObserved: true })
            {
                if (prior is null) inboxModeCommands = next;
                else prior.Next = next;
                command.Next = null;
            }
            else prior = command;
            command = next;
        }
    }

    private Task GetInboxModeServiceClose()
    {
        lock (backgroundOwnedWorkGate)
        {
            if (inboxModeServiceCloseEntered)
            {
                if (inboxModeServiceCloseEntryFailure is { } entry) ExceptionDispatchInfo.Capture(entry).Throw();
                return inboxModeServiceClose ?? throw new InvalidOperationException(
                    "The original inbox mode service close has not returned its Task.");
            }
            inboxModeServiceCloseEntered = true;
        }
        try
        {
            // Retain the exact idempotent service Task before any later join.
            var actual = inboxModePreferenceService.CloseAsync();
            lock (backgroundOwnedWorkGate) inboxModeServiceClose = actual;
            return actual;
        }
        catch (Exception error)
        {
            lock (backgroundOwnedWorkGate) inboxModeServiceCloseEntryFailure = error;
            throw;
        }
    }

    private Task CloseInboxModeCommandOwnership()
    {
        // The encompassing background owner already refused self/ancestor close
        // before its admission cut. No command can enter after that same cut.
        TaskCompletionSource start;
        Task actual;
        lock (backgroundOwnedWorkGate)
        {
            if (inboxModeCommandClose is { } existing) return existing;
            start = new(TaskCreationOptions.RunContinuationsAsynchronously);
            // The actual drive remains at its original entry barrier until its
            // Task is cached. Service cancellation cannot create a second drive.
            actual = CloseInboxModeCommandsCoreAsync(start.Task);
            inboxModeCommandClose = actual;
        }
        start.TrySetResult();
        return actual;
    }

    private async Task CloseInboxModeCommandsCoreAsync(Task start)
    {
        await start.ConfigureAwait(false);
        // Cancellation callbacks are part of this actual close drive. Reuse the
        // same marker so a later callback cannot close/await its own parent.
        BackgroundOwnedInvocationScope invocation;
        try { invocation = new BackgroundOwnedInvocationScope(this); }
        catch (Exception error)
        {
            // Hold the original raw setup error before reporting. This drive
            // has not qualified cancellation or joined any command producer.
            Interlocked.CompareExchange(ref inboxModeCommandCloseSetupFailure, error, null);
            lock (backgroundOwnedWorkGate) backgroundOwnedWorkFailure ??= error;
            // No signal, timeout or replacement close is authorized. Keep this
            // SAME actual close Task and its original dependencies retained.
            await inboxModeCommandCloseUnconfirmed.Task.ConfigureAwait(false);
            ExceptionDispatchInfo.Capture(error).Throw();
            throw;
        }
        using var closeInvocation = invocation;
        Exception? first = null;
        Task? serviceClose = null;
        try { serviceClose = GetInboxModeServiceClose(); }
        catch (Exception error) { first = error; }
        var drain = inboxModeCommandAdmission.CloseAdmission();
        InboxModeCommand? head;
        lock (backgroundOwnedWorkGate) head = inboxModeCommands;
        for (var command = head; command is not null; command = command.Next)
        {
            if (command.Actual is { } actual)
            {
                try { await actual.ConfigureAwait(false); }
                catch (Exception error) { first ??= command.FirstFailure ?? error; }
                if (!command.BindingConfirmed)
                {
                    try { command.Reservation.Bind(actual); command.BindingConfirmed = true; }
                    catch (Exception error) { first ??= error; }
                }
            }
            if (command.Observer is { } observer)
            {
                try { await observer.ConfigureAwait(false); }
                catch (Exception error) { first ??= error; }
                if (command.Observation?.FirstFailure is { } observed) first ??= observed;
            }
            if (command.FallbackObserver is { } fallbackObserver)
            {
                try { await fallbackObserver.ConfigureAwait(false); }
                catch (Exception error) { first ??= error; }
                if (command.FallbackObservation?.FirstFailure is { } observed) first ??= observed;
            }
            // A received fallback observes the Task, not an older helper's
            // missing return. Keep every unreceived entry held independently.
            if (command.ObserverEntered && command.Observer is null ||
                command.FallbackObserverEntered && command.FallbackObserver is null)
                await command.UnreceivedObservation.Task.ConfigureAwait(false);
        }
        try { await drain.ConfigureAwait(false); }
        catch (Exception error) { first ??= error; }
        if (serviceClose is not null)
        {
            try { await serviceClose.ConfigureAwait(false); }
            catch (Exception error) { first ??= error; }
        }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
    }
}
