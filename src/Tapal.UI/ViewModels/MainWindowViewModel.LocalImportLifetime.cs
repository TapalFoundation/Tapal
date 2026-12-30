// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Innvt.Framework.Core.Lifetime;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    // Five import commands and the existing serialized diagnostics lane share
    // at most three retained command frames, not parallel import writers. The
    // original TryBeginMailImport remains the sole import-CTS admission.
    private const int LocalImportMaximumCommandFrames = 3;
    private readonly OperationAdmission localImportAdmission = new(LocalImportMaximumCommandFrames);
    private readonly object localImportLifetimeGate = new();
    private readonly List<LocalImportRun> localImportRuns = new(LocalImportMaximumCommandFrames);
    private LocalImportRun? localImportCancellationOwner;
    private bool localImportClosed;
    private Task? localImportCloseTask;
    private Exception? localImportFirstFailure;
    private Exception? localImportCancellationFailure;
    private Exception? localImportCancellationScopeFailure;
    private Exception? localImportDeferredDisposalFailure;

    private sealed class LocalImportRun(OperationAdmission.Reservation reservation, Func<LocalImportRun, Task> producer)
    {
        internal readonly OperationAdmission.Reservation Reservation = reservation;
        internal readonly Func<LocalImportRun, Task> Producer = producer;
        internal readonly TaskCompletionSource ProducerReturned = new(TaskCreationOptions.RunContinuationsAsynchronously);
        // No timeout or observed Task.IsCompleted can settle an unreceived join.
        internal readonly TaskCompletionSource Unknown = new(TaskCreationOptions.RunContinuationsAsynchronously);
        // Completes only for this joined run and its exact retired CTS. A
        // coalesced Close may wait here while ordinary Cancel still returns.
        internal readonly TaskCompletionSource Retired = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task? Actual;
        internal Task? Body;
        internal BackgroundOwnedInvocationScope? Invocation;
        internal MailImportRunPresentation? Presentation;
        // The actual run already exists before its presenter is constructed.
        // These original view facts survive CTS-display revocation and attach.
        internal bool PublicationUnavailable;
        internal Exception? PresentationFirstFailure;
        internal Exception? ProducerFailure;
        internal Exception? SetupFailure;
        internal Exception? SetupRetirementFailure;
        internal Exception? BodyFailure;
        internal Exception? RetirementFailure;
        internal Exception? CancellationDisposalFailure;
        internal CancellationTokenSource? Cancellation;
        internal bool CancellationStarted;
        internal bool CancellationInProgress;
        internal bool DisposeCancellationAfterCancel;
        internal bool CancellationDisposalInProgress;
        internal bool RetirementReached;
    }

    private Task RunOwnedLocalImportAsync(Func<LocalImportRun, Task> producer)
    {
        LocalImportRun run;
        lock (localImportLifetimeGate)
        {
            if (localImportClosed || disposed || Volatile.Read(ref backgroundOwnedWorkClosed))
                return Task.CompletedTask;
            if (localImportFirstFailure is { } held)
                return Task.FromException(held);
            if (!localImportAdmission.TryReserve(out var reservation))
                return Task.FromException(new InvalidOperationException(
                    "The local import command frame limit is reached; no new import command was started."));
            run = new(reservation, producer);
            localImportRuns.Add(run);
        }

        try
        {
            // This encompassing task waits for receipt of the original body.
            // It is retained/bound before any producer callback or CTS exists.
            var actual = RunOwnedLocalImportBodyAsync(run);
            lock (localImportLifetimeGate) run.Actual = actual;
            run.Reservation.Bind(actual);
            var invocation = new BackgroundOwnedInvocationScope(this);
            run.Invocation = invocation;
            try
            {
                // Invoke synchronously on the unchanged caller context: the
                // original policy/source/generation pre-await captures stay
                // before returning this command to its original caller.
                run.Body = run.Producer(run);
            }
            catch (Exception error)
            {
                lock (localImportLifetimeGate)
                {
                    run.ProducerFailure = error;
                    localImportFirstFailure ??= error;
                }
            }
            finally
            {
                invocation.RestoreCaller();
                run.ProducerReturned.TrySetResult();
            }
            return actual;
        }
        catch (Exception error)
        {
            lock (localImportLifetimeGate)
            {
                run.SetupFailure = error;
                localImportFirstFailure ??= error;
            }
            // Only genuine failure before receipt of the full task permits
            // abandonment. A returned task with failed binding stays retained
            // without a body receipt, so the actual close remains held.
            if (run.Actual is null)
            {
                try
                {
                    run.Reservation.AbandonBeforeTask();
                    lock (localImportLifetimeGate) localImportRuns.Remove(run);
                }
                catch (Exception retirement)
                {
                    lock (localImportLifetimeGate) run.SetupRetirementFailure = retirement;
                }
            }
            throw;
        }
    }

    private async Task RunOwnedLocalImportBodyAsync(LocalImportRun run)
    {
        await run.ProducerReturned.Task;
        using var invocation = new BackgroundOwnedInvocationScope(this);
        var joined = false;
        Exception? first = null;
        try
        {
            // The original async body keeps its existing caller context and
            // awaits all of its service/read/result/finally/refresh work.
            if (run.ProducerFailure is { } producerFailure)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(producerFailure).Throw();
            var body = run.Body;
            if (body is null)
                throw new InvalidOperationException("The local import producer returned no actual task.");
            await body.ConfigureAwait(ConfigureAwaitOptions.ContinueOnCapturedContext |
                ConfigureAwaitOptions.SuppressThrowing);
            joined = true;
            run.Presentation?.RecordEmlBodyJoined();
            // Propagate the original terminal fault/cancellation, not a
            // replacement aggregate or a successful shutdown receipt.
            await body;
        }
        catch (Exception error)
        {
            first = error;
            lock (localImportLifetimeGate)
            {
                run.BodyFailure = error;
                run.Presentation?.RecordEmlBodyFailure(error);
                localImportFirstFailure ??= error;
            }
            if (!joined)
            {
                // A lost producer/join receipt is not resource retirement.
                // Keep the original full run and dependencies nonterminal.
                await run.Unknown.Task.ConfigureAwait(false);
            }
        }
        finally
        {
            if (joined)
            {
                // The original body's End normally did this already. Cover
                // only an exact run CTS stranded by an earlier setup/finally
                // fault, after the actual full body join has returned.
                try { RetireLocalImportRunCancellation(run); }
                catch (Exception error)
                {
                    first ??= error;
                    lock (localImportLifetimeGate)
                    {
                        run.RetirementFailure = error;
                        localImportFirstFailure ??= error;
                    }
                }
                bool retired;
                lock (localImportLifetimeGate)
                {
                    run.RetirementReached = true;
                    retired = RetireLocalImportFrameIfComplete(run);
                }
                if (retired)
                {
                    run.Presentation?.RecordEmlRetired();
                    run.Retired.TrySetResult();
                }
                PublishEmlImportPresentation(run.Presentation);
            }
        }
        if (first is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
    }

    private void RetireLocalImportRunCancellation(LocalImportRun run)
    {
        CancellationTokenSource? operation;
        lock (localImportLifetimeGate)
            operation = run.CancellationDisposalFailure is null && !run.CancellationDisposalInProgress
                ? run.Cancellation : null;
        if (operation is null) return;
        EndMailImport(operation, run);
    }

    private bool TryAttachLocalImportCancellation(LocalImportRun run, CancellationTokenSource operation)
    {
        lock (localImportLifetimeGate)
        {
            if (localImportClosed || !localImportRuns.Contains(run) || run.Actual is null ||
                run.Cancellation is not null || localImportCancellationOwner is not null)
                return false;
            run.Cancellation = operation;
            localImportCancellationOwner = run;
            return true;
        }
    }

    private void DisposeMailImportOperation(CancellationTokenSource operation)
    {
        LocalImportRun? run;
        lock (localImportLifetimeGate)
        {
            run = localImportCancellationOwner;
            if (run is not null && !ReferenceEquals(run.Cancellation, operation)) run = null;
        }
        // Only a genuinely untyped import uses the original direct Dispose.
        if (run is null) { operation.Dispose(); return; }
        DisposeLocalImportOperation(run, operation);
    }

    private void DisposeLocalImportOperation(LocalImportRun run, CancellationTokenSource operation)
    {
        lock (localImportLifetimeGate)
        {
            // A retained typed pair never becomes a generic legacy disposal
            // because another original path already retired/cleared this run.
            if (!ReferenceEquals(run.Cancellation, operation)) return;
            if (run.CancellationInProgress)
            {
                run.DisposeCancellationAfterCancel = true;
                return;
            }
            // No retry or second Dispose after an unknown/failed attempt.
            if (run.CancellationDisposalInProgress || run.CancellationDisposalFailure is not null) return;
            run.CancellationDisposalInProgress = true;
        }
        try { operation.Dispose(); }
        catch (Exception error)
        {
            lock (localImportLifetimeGate)
            {
                run.CancellationDisposalFailure = error;
                localImportFirstFailure ??= error;
            }
            throw;
        }
        finally
        {
            var retired = false;
            lock (localImportLifetimeGate)
            {
                run.CancellationDisposalInProgress = false;
                if (run.CancellationDisposalFailure is null)
                {
                    run.Cancellation = null;
                    if (ReferenceEquals(localImportCancellationOwner, run)) localImportCancellationOwner = null;
                    retired = RetireLocalImportFrameIfComplete(run);
                }
            }
            if (retired)
            {
                run.Presentation?.RecordEmlRetired();
                run.Retired.TrySetResult();
            }
            PublishEmlImportPresentation(run.Presentation);
        }
    }

    // Called only under the product gate; ending this already-restored marker
    // invokes no user callback and cannot alter an unrelated caller context.
    // Signal its actual retirement outside the gate.
    private bool RetireLocalImportFrameIfComplete(LocalImportRun run)
    {
        if (!run.RetirementReached || run.CancellationInProgress || run.Cancellation is not null) return false;
        run.Invocation?.Dispose();
        return localImportRuns.Remove(run);
    }

    // Only the exact typed CTS uses this seam. One outer Cancel owns the
    // reservation; nested ordinary/close requests coalesce without changing it.
    private bool TryCancelLocalImportOperation(CancellationTokenSource operation)
    {
        LocalImportRun? run;
        lock (localImportLifetimeGate)
        {
            run = localImportCancellationOwner;
            if (run is null || !ReferenceEquals(run.Cancellation, operation)) return false;
            if (run.CancellationStarted) return true;
            if (run.CancellationDisposalInProgress || run.CancellationDisposalFailure is not null)
                throw run.CancellationDisposalFailure ?? new InvalidOperationException(
                    "The original local import cancellation is held during CTS retirement.");
            run.CancellationStarted = true;
            run.CancellationInProgress = true;
        }
        Exception? first = null;
        try
        {
            // Unsafe/suppressed-registration-context token callbacks still run
            // inside this exact owner while the actual matching Cancel executes.
            using var invocation = new BackgroundOwnedInvocationScope(this);
            try { operation.Cancel(); }
            catch (Exception error)
            {
                // Retain raw Cancel FIRST before scope retirement can fail.
                first = error;
                lock (localImportLifetimeGate)
                {
                    localImportCancellationFailure ??= error;
                    localImportFirstFailure ??= error;
                }
            }
        }
        catch (Exception error)
        {
            first ??= error;
            lock (localImportLifetimeGate)
            {
                localImportCancellationScopeFailure ??= error;
                localImportFirstFailure ??= error;
            }
        }
        finally
        {
            bool dispose;
            lock (localImportLifetimeGate)
            {
                // Only this outer actual Cancel may publish its return.
                run.CancellationInProgress = false;
                dispose = run.DisposeCancellationAfterCancel;
            }
            if (dispose)
            {
                try { DisposeLocalImportOperation(run, operation); }
                catch (Exception error)
                {
                    first ??= error;
                    lock (localImportLifetimeGate)
                    {
                        localImportDeferredDisposalFailure ??= error;
                        localImportFirstFailure ??= error;
                    }
                }
            }
        }
        if (first is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
        return true;
    }

    private Task CloseLocalImportOwnership()
    {
        // Refuse self-join before closure flags, cancellation or cached close.
        RequireIndependentBackgroundOwnedWorkClose();
        TaskCompletionSource start;
        Task actual;
        lock (localImportLifetimeGate)
        {
            if (localImportCloseTask is not null) return localImportCloseTask;
            start = new(TaskCreationOptions.RunContinuationsAsynchronously);
            localImportClosed = true;
            var run = localImportCancellationOwner;
            var operation = run is { CancellationDisposalInProgress: false, CancellationDisposalFailure: null }
                ? run.Cancellation : null;
            actual = RunLocalImportCloseAsync(start.Task, run, operation);
            localImportCloseTask = actual;
        }
        start.TrySetResult();
        return actual;
    }

    private async Task RunLocalImportCloseAsync(Task start, LocalImportRun? run,
        CancellationTokenSource? operation)
    {
        await start;
        var drain = localImportAdmission.CloseAdmission();
        if (operation is not null && run is not null)
        {
            // If the exact CTS already retired, do not fall through to Cancel
            // a stale snapshot. A live outer ordinary Cancel is coalesced.
            try { TryCancelLocalImportOperation(operation); }
            catch (Exception error)
            {
                lock (localImportLifetimeGate)
                {
                    localImportCancellationFailure ??= error;
                    localImportFirstFailure ??= error;
                }
            }
        }
        await drain.ConfigureAwait(false);
        Task[] retirements;
        lock (localImportLifetimeGate)
            retirements = localImportRuns.Select(item => item.Retired.Task).ToArray();
        // Actual full tasks have joined. A coalesced ordinary Cancel may still
        // own deferred same-CTS disposal; unknown or failed retirement stays held.
        foreach (var retirement in retirements) await retirement.ConfigureAwait(false);
        Exception? first;
        lock (localImportLifetimeGate) first = localImportFirstFailure;
        if (first is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
    }
}
