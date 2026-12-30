// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal Foundation contributors.
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Innvt.Framework.Core.Lifetime;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    // This is an accounting ceiling, not a Calendar workflow concurrency limit.
    private const int CalendarEditMutationAccountingCeiling = int.MaxValue;
    private readonly OperationAdmission calendarEditMutationAdmission = new(CalendarEditMutationAccountingCeiling);
    private readonly object calendarEditMutationOwnershipGate = new();
    private readonly LinkedList<CalendarEditMutationRun> calendarEditMutationRuns = new();
    private readonly TaskCompletionSource<bool> calendarEditMutationUnknownClose = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool calendarEditMutationOwnershipClosed, calendarEditMutationEverReserved;
    private bool calendarEditMutationCloseUnconfirmed;
    private Task? calendarEditMutationOwnershipClose;
    private Exception? calendarEditMutationOriginalFailure;
    private Exception? calendarEditMutationSetupFailure;
    private Exception? calendarEditMutationCloseFailure;

    private sealed class CalendarEditMutationRun
    {
        public CalendarEditMutationRun() => Node = new(this);
        public readonly LinkedListNode<CalendarEditMutationRun> Node;
        public readonly TaskCompletionSource<bool> BindingFinished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource<bool> UnknownReceipt = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public OperationAdmission.Reservation? Reservation;
        public Task? ActualTask;
        public Task? CloseRepairTask;
        public bool BindingSucceeded;
        public bool ReceiptUnconfirmed;
        public Exception? OriginalFailure;
        public Exception? SetupFailure;
        public Exception? CloseFailure;
    }

    // Both ordinary actions and the typed checkpoint parent use this SAME
    // original accounting owner. No producer runs while its monitor is held.
    private bool TryReserveCalendarEditMutationRun(out CalendarEditMutationRun? run, out Exception? failure)
    {
        run = null; failure = null;
        lock (calendarEditMutationOwnershipGate)
        {
            if (disposed || calendarEditMutationOwnershipClosed) return false;
            try
            {
                calendarEditMutationEverReserved = true;
                run = new(); // Actual holder is retained before reservation/linking.
                if (!calendarEditMutationAdmission.TryReserve(out var reservation))
                    throw new InvalidOperationException("Calendar edit ownership accounting is exhausted. No command was started.");
                run.Reservation = reservation;
                calendarEditMutationRuns.AddLast(run.Node);
                return true;
            }
            catch (Exception error)
            {
                failure = error; calendarEditMutationSetupFailure ??= error;
                if (run is not null) run.SetupFailure ??= error;
                return false;
            }
        }
    }

    private void RetainAndBindCalendarEditMutationTask(CalendarEditMutationRun run, Task actual)
    {
        lock (calendarEditMutationOwnershipGate) run.ActualTask = actual;
        try
        {
            run.Reservation!.Bind(actual);
            lock (calendarEditMutationOwnershipGate)
            {
                run.BindingSucceeded = true;
                calendarEditMutationRuns.Remove(run.Node);
            }
        }
        catch (Exception error) { RememberCalendarEditMutationSetup(run, error); }
        finally { run.BindingFinished.TrySetResult(true); }
    }

    private Task StartCalendarEditMutationOwned(Func<Task> producer)
    {
        if (!TryReserveCalendarEditMutationRun(out var received, out var failure))
            return failure is null ? Task.CompletedTask : Task.FromException(failure);
        var run = received!;
        Task? actual = null;
        try
        {
            // Preserve the original ordinary immediate prelude. The typed path
            // instead stops its SAME encompassing Task at a real start barrier.
            actual = RunCalendarEditMutationMarkedAsync(run, producer);
            if (actual is null)
            {
                var missing = new InvalidOperationException("Calendar ownership could not confirm its complete producer Task. Settlement remains held.");
                RememberCalendarEditMutationSetup(run, missing, unconfirmed: true);
                return Task.FromException(missing);
            }
            RetainAndBindCalendarEditMutationTask(run, actual);
            return actual;
        }
        catch (Exception error)
        {
            RememberCalendarEditMutationSetup(run, error, unconfirmed: actual is null);
            return actual ?? Task.FromException(error);
        }
        finally { run.BindingFinished.TrySetResult(true); }
    }

    private async Task RunCalendarEditMutationMarkedAsync(CalendarEditMutationRun run, Func<Task> producer)
    {
        var prior = currentBackgroundOwnedWork.Value;
        InvocationMarker<MainWindowViewModel>? marker = null;
        var producerInvoked = false;
        try
        {
            marker = new(this);
            currentBackgroundOwnedWork.Value = marker;
            producerInvoked = true;
            var child = producer();
            if (child is null)
            {
                RememberCalendarEditMutationSetup(run,
                    new InvalidOperationException("The Calendar producer did not confirm its Task. Its work remains held."), unconfirmed: true);
                // Unknown activity cannot be settled by a diagnostic or an artificial faulted Task.
                await run.UnknownReceipt.Task;
                return;
            }
            await child;
        }
        catch (Exception error)
        {
            if (producerInvoked) RememberCalendarEditMutationOriginal(run, error);
            else RememberCalendarEditMutationSetup(run, error);
            throw;
        }
        finally
        {
            marker?.End();
            currentBackgroundOwnedWork.Value = prior;
        }
    }

    private void RememberCalendarEditMutationOriginal(CalendarEditMutationRun run, Exception error)
    {
        lock (calendarEditMutationOwnershipGate)
        {
            run.OriginalFailure ??= error;
            calendarEditMutationOriginalFailure ??= error;
        }
    }

    private void RememberCalendarEditMutationSetup(CalendarEditMutationRun run, Exception error, bool unconfirmed = false)
    {
        lock (calendarEditMutationOwnershipGate)
        {
            run.SetupFailure ??= error;
            run.ReceiptUnconfirmed |= unconfirmed;
            calendarEditMutationSetupFailure ??= error;
        }
    }

    private void RememberCalendarEditMutationClose(Exception error, CalendarEditMutationRun? run = null)
    {
        lock (calendarEditMutationOwnershipGate)
        {
            if (run is not null) run.CloseFailure ??= error;
            calendarEditMutationCloseFailure ??= error;
        }
    }

    private Task CloseCalendarEditMutationOwnershipAsync()
    {
        // Refuse self-join before changing intake or consulting its cached close Task.
        RequireIndependentBackgroundOwnedWorkClose();
        TaskCompletionSource<bool>? starter = null;
        Task actual;
        lock (calendarEditMutationOwnershipGate)
        {
            calendarEditMutationOwnershipClosed = true;
            if (calendarEditMutationOwnershipClose is null)
            {
                starter = new(TaskCreationOptions.RunContinuationsAsynchronously);
                calendarEditMutationOwnershipClose = starter.Task;
            }
            actual = calendarEditMutationOwnershipClose;
        }
        if (starter is not null) _ = RunCalendarEditMutationCloseAsync(starter);
        return actual;
    }

    private async Task RunCalendarEditMutationCloseAsync(TaskCompletionSource<bool> completion)
    {
        Task? drain = null;
        try { drain = calendarEditMutationAdmission.CloseAdmission(); }
        catch (Exception error)
        {
            RememberCalendarEditMutationClose(error);
            lock (calendarEditMutationOwnershipGate) calendarEditMutationCloseUnconfirmed = true;
        }

        try
        {
            CalendarEditMutationRun[] runs;
            lock (calendarEditMutationOwnershipGate)
            {
                runs = new CalendarEditMutationRun[calendarEditMutationRuns.Count];
                calendarEditMutationRuns.CopyTo(runs, 0);
            }
            var joins = new Task[runs.Length];
            // Start every independent setup repair before awaiting any one of them.
            for (var index = 0; index < runs.Length; index++)
            {
                var run = runs[index];
                try
                {
                    var repair = JoinCalendarEditMutationRunAsync(run, drain);
                    lock (calendarEditMutationOwnershipGate) run.CloseRepairTask = repair;
                    joins[index] = repair;
                }
                catch (Exception error)
                {
                    RememberCalendarEditMutationClose(error, run);
                    lock (calendarEditMutationOwnershipGate) calendarEditMutationCloseUnconfirmed = true;
                    joins[index] = calendarEditMutationUnknownClose.Task;
                }
            }
            await Task.WhenAll(joins).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            RememberCalendarEditMutationClose(error);
            // Failure to retain or join a repair is not evidence that its activity ended.
            lock (calendarEditMutationOwnershipGate) calendarEditMutationCloseUnconfirmed = true;
        }

        // Always join Core even when earlier independent setup or repair attempts failed.
        if (drain is not null)
        {
            try { await drain.ConfigureAwait(false); }
            catch (Exception error) { RememberCalendarEditMutationClose(error); }
        }
        bool unconfirmed;
        Exception? first;
        lock (calendarEditMutationOwnershipGate)
        {
            unconfirmed = calendarEditMutationCloseUnconfirmed || drain is null;
            first = calendarEditMutationOriginalFailure ?? calendarEditMutationSetupFailure ?? calendarEditMutationCloseFailure;
        }
        if (unconfirmed) await calendarEditMutationUnknownClose.Task.ConfigureAwait(false);
        if (first is not null) { completion.TrySetException(first); _ = completion.Task.Exception; }
        else completion.TrySetResult(true);
    }

    private async Task JoinCalendarEditMutationRunAsync(CalendarEditMutationRun run, Task? drain)
    {
        await run.BindingFinished.Task.ConfigureAwait(false);
        Task? actual;
        bool unconfirmed;
        bool bound;
        lock (calendarEditMutationOwnershipGate)
        {
            actual = run.ActualTask;
            unconfirmed = run.ReceiptUnconfirmed;
            bound = run.BindingSucceeded;
        }
        if (actual is null || unconfirmed)
        {
            await run.UnknownReceipt.Task.ConfigureAwait(false);
            return;
        }
        try { await actual.ConfigureAwait(false); }
        catch (Exception error) { RememberCalendarEditMutationOriginal(run, error); }
        if (bound || drain?.IsCompleted == true) return;
        // Explicit closed-owner recovery binds the same now-terminal Task; it never invokes the producer.
        try
        {
            run.Reservation!.Bind(actual);
            lock (calendarEditMutationOwnershipGate) run.BindingSucceeded = true;
        }
        catch (Exception error) { RememberCalendarEditMutationClose(error, run); }
    }

    private bool IsCalendarEditMutationOwnershipQuiescent()
    {
        lock (calendarEditMutationOwnershipGate)
            if (!calendarEditMutationOwnershipClosed) return false;
        var drain = calendarEditMutationAdmission.CloseAdmission();
        lock (calendarEditMutationOwnershipGate)
        {
            if (calendarEditMutationCloseUnconfirmed || calendarEditMutationOwnershipClose?.IsCompleted != true || !drain.IsCompleted)
                return false;
            foreach (var run in calendarEditMutationRuns)
                if (run.ReceiptUnconfirmed || !run.BindingFinished.Task.IsCompleted || run.ActualTask?.IsCompleted != true ||
                    run.CloseRepairTask?.IsCompleted != true) return false;
            return true;
        }
    }
}
