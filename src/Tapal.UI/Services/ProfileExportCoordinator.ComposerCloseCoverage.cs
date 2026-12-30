// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Runtime.ExceptionServices;
using Tapal.Core.Contracts;

namespace Tapal.App.Services;

public sealed partial class ProfileExportCoordinator
{
    private ComposerCloseCoverageOperation? composerCloseCoverage;

    internal ComposerCloseCoverageOperation ReserveComposerCloseCoverage(ComposerRecoveryService actualComposer,
        ComposerRecoverySnapshot rawCurrent)
    {
        ArgumentNullException.ThrowIfNull(actualComposer);
        ArgumentNullException.ThrowIfNull(rawCurrent);
        RequireNotCurrentCaptureProducer(); domain.RequireNotCurrentDomainProducer();
        lock (gate)
        {
            if (closing || sources is null || firstRetirement is not null ||
                composerCloseCoverage is { } previous && !previous.Full.IsCompletedSuccessfully &&
                    !previous.HasCleanRetirementReturn) throw Held();
            sources.Documents.RequireComposerCoverageOwner(actualComposer); // Pure original binding, before any pause/worker effect.
            return composerCloseCoverage = new(this, actualComposer, rawCurrent);
        }
    }

    // A source-only observation held by the SAME actual operation and exclusive
    // original pause. It is NOT Full, cleanup, Save, Discard or export authority.
    internal enum ComposerCloseCoverageKind { Covered, NotCovered, AdmissionHeld }

    internal sealed class ComposerCloseCoverageObservation
    {
        internal ComposerCloseCoverageOperation Operation { get; }
        internal ComposerCloseCoverageKind Kind { get; }
        internal bool InputCovered => Kind == ComposerCloseCoverageKind.Covered;
        internal ComposerCloseCoverageObservation(ComposerCloseCoverageOperation actual, bool covered)
            : this(actual, covered ? ComposerCloseCoverageKind.Covered : ComposerCloseCoverageKind.NotCovered) { }
        internal ComposerCloseCoverageObservation(ComposerCloseCoverageOperation actual, ComposerCloseCoverageKind kind)
        { Operation = actual; Kind = kind; }
    }

    internal sealed class ComposerCloseCoverageOperation
    {
        private readonly ProfileExportCoordinator owner;
        private readonly Sources sources;
        private readonly ComposerRecoveryService composer;
        private readonly ComposerRecoverySnapshot raw;
        private readonly TaskCompletionSource<ComposerCloseCoverageObservation> observation =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> full = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> entry = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Task? actualDrive, actualSettlement, actualWorkerJoin, actualWorkerDrainBody, actualPauseClose,
            actualWorkerClose, actualWorkerReleaseBody, actualWorkerResumeRetirementBody, actualQuiesce;
        private Task<bool>? actualCapture;
        private Task<IProfileMutationPause>? actualPause;
        private IProfileMutationPause? pause;
        private BackgroundSyncRuntime.ProfileCaptureWorkerPause? worker;
        private bool started, releaseRequested, shutdownRequested, retirementReturned;
        private Exception? first, retirement;
        internal Task<ComposerCloseCoverageObservation> Observation => observation.Task;
        internal Task Full => full.Task;
        internal bool ShutdownRequested { get { lock (owner.gate) return shutdownRequested || owner.closing; } }
        // A body fault remains on Full/FIRST. This separate fact requires the
        // original physical pause/worker closes and actual producer tails, not
        // a fabricated cleanup flag supplied by a caller.
        internal bool HasCleanRetirementReturn
        { get { lock (owner.gate) return
            !started && releaseRequested && actualDrive is null && full.Task.IsCompletedSuccessfully ||
            retirementReturned && actualDrive?.IsCompleted == true && full.Task.IsCompleted; } }

        internal ComposerCloseCoverageOperation(ProfileExportCoordinator owner,
            ComposerRecoveryService composer, ComposerRecoverySnapshot raw)
        { this.owner = owner; sources = owner.sources ?? throw Held(); this.composer = composer; this.raw = raw; }

        internal Task StartAsync(CancellationToken token)
        {
            lock (owner.gate)
            {
                if (releaseRequested || owner.closing || !ReferenceEquals(owner.composerCloseCoverage, this)) throw Held();
                if (started) return full.Task;
                started = true; // Full/observation/release exist before producer entry.
                // Drive cannot enter frame/worker/domain callbacks until both
                // real task receivers have been retained under this owner.
                actualDrive = DriveAsync(entry.Task, token);
                actualSettlement = SettleFullAsync(actualDrive);
            }
            entry.TrySetResult(true); // Outside the monitor; continuations async.
            return full.Task;
        }

        internal bool IsCurrentHeldObservation(ComposerCloseCoverageObservation actual)
        {
            lock (owner.gate)
                return !owner.closing && ReferenceEquals(owner.composerCloseCoverage, this) &&
                    started && !releaseRequested && first is null && retirement is null &&
                    ReferenceEquals(actual.Operation, this) && actual.InputCovered &&
                    observation.Task.IsCompletedSuccessfully && ReferenceEquals(observation.Task.Result, actual) &&
                    actualCapture?.IsCompletedSuccessfully == true && pause?.IsExclusive == true &&
                    !full.Task.IsCompleted;
        }

        private async Task DriveAsync(Task start, CancellationToken token)
        {
            var prior = current.Value;
            Frame? frame = null;
            try
            {
                await start.ConfigureAwait(false);
                frame = new Frame(owner, this, prior) { Live = true };
                current.Value = frame;
                token.ThrowIfCancellationRequested();
                worker = sources.Worker.ReserveProfileCapturePause();
                actualWorkerJoin = worker.JoinAsync(token);
                actualWorkerDrainBody = worker.ActualDrainBody ?? throw Held();
                await actualWorkerJoin.ConfigureAwait(false);
                await actualWorkerDrainBody.ConfigureAwait(false);
                actualPause = owner.domain.TryPauseWritersAsync(token);
                if (actualPause is null)
                {
                    // Genuine original no-pause admission, not exception-text
                    // classification or a guessed absence of physical effects.
                    observation.TrySetResult(new ComposerCloseCoverageObservation(this,
                        ComposerCloseCoverageKind.AdmissionHeld));
                }
                else
                {
                    pause = await actualPause.ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    actualCapture = sources.Documents.CaptureComposerInputCoverageAsync(pause, composer, raw, token);
                    var covered = await actualCapture.ConfigureAwait(false);
                    // All exact capture/read/parser/buffer/context returns are
                    // now received. Real domain/worker pauses remain owned.
                    observation.TrySetResult(new ComposerCloseCoverageObservation(this, covered));
                }
                // Both branches reach the SAME finally and post-finally FIRST
                // throw. A held/no-pause observation cannot swallow cleanup B.
                await release.Task.ConfigureAwait(false);
            }
            catch (Exception error)
            {
                first ??= error;
                observation.TrySetException(first);
            }
            finally
            {
                async Task Retire(Func<Task> factory, Action<Task> retain)
                {
                    try { var actual = factory(); retain(actual); await actual.ConfigureAwait(false); }
                    catch (Exception error) { first ??= error; retirement ??= error; lock (owner.gate) owner.firstRetirement ??= error; }
                }
                // No read/capture loan is released from beneath its producer.
                // Received source tasks have fully returned before pause close.
                if (actualCapture is { } capture && !capture.IsCompleted)
                    await Retire(() => capture, static _ => { });
                if (pause is { } issuedPause)
                    await Retire(() => issuedPause.DisposeAsync().AsTask(), actual => actualPauseClose = actual);
                bool stop;
                lock (owner.gate) stop = shutdownRequested || owner.closing;
                // Accepted ordinary shutdown closes worker Start before release
                // can resume it. Refused/stale preflight instead restores the
                // original source-issued worker pause normally.
                // Keep the SAME worker pause beneath uncertain read/profile
                // retirement. A failed actual pause close cannot resume source
                // work into its still-retained exclusive controls. Body A with
                // genuinely successful pause retirement remains releasable.
                var canReleaseWorker = actualPause is null || actualPauseClose?.IsCompletedSuccessfully == true;
                if (stop && worker is not null && canReleaseWorker)
                    await Retire(() => sources.Worker.QuiesceAsync(CancellationToken.None), actual => actualQuiesce = actual);
                if (worker is { } issuedWorker && canReleaseWorker)
                {
                    // Join the original cached release AND its exposed actual
                    // body/tail; raw terminal promise is not wrapper return.
                    await Retire(() => issuedWorker.DisposeAsync().AsTask(), actual => actualWorkerClose = actual);
                    actualWorkerReleaseBody = issuedWorker.ActualReleaseBody;
                    if (actualWorkerReleaseBody is { } releaseBody)
                        await Retire(() => releaseBody, static _ => { });
                    else { var error = Held(); first ??= error; retirement ??= error; lock (owner.gate) owner.firstRetirement ??= error; }
                    actualWorkerResumeRetirementBody = issuedWorker.ActualResumeRetirementBody;
                    if (actualWorkerResumeRetirementBody is { } resumeBody)
                        await Retire(() => resumeBody, static _ => { });
                    actualWorkerDrainBody ??= issuedWorker.ActualDrainBody;
                    if (actualWorkerDrainBody is { } drainBody)
                        await Retire(() => drainBody, static _ => { });
                }
                try { if (frame is not null) frame.Live = false; current.Value = prior; }
                catch (Exception error) { first ??= error; retirement ??= error; lock (owner.gate) owner.firstRetirement ??= error; }
                lock (owner.gate)
                    retirementReturned = retirement is null && pause is not null && worker is not null &&
                        actualPauseClose?.IsCompletedSuccessfully == true && actualWorkerClose?.IsCompletedSuccessfully == true &&
                        actualWorkerDrainBody?.IsCompletedSuccessfully == true && actualWorkerReleaseBody?.IsCompletedSuccessfully == true &&
                        (actualWorkerResumeRetirementBody is null || actualWorkerResumeRetirementBody.IsCompletedSuccessfully);
            }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        }

        private async Task SettleFullAsync(Task original)
        {
            try { await original.ConfigureAwait(false); full.TrySetResult(true); }
            catch (Exception error) { full.TrySetException(error); _ = full.Task.Exception; }
        }

        internal Task ReleaseAndJoinAsync(bool shutdown)
        {
            // Reuse the original coordinator/domain producer ancestry guard;
            // callbacks may not release/join their own encompassing producer.
            owner.RequireNotCurrentCaptureProducer(); owner.domain.RequireNotCurrentDomainProducer();
            lock (owner.gate)
            {
                shutdownRequested |= shutdown;
                releaseRequested = true;
                if (!started)
                {
                    // Actual admission is sealed BEFORE any Start. No producer,
                    // pause, file, key or worker effect has entered on this route.
                    observation.TrySetException(new InvalidOperationException("Composer coverage was abandoned before entry."));
                    full.TrySetResult(true);
                }
                release.TrySetResult(true);
            }
            return full.Task;
        }
    }
}
