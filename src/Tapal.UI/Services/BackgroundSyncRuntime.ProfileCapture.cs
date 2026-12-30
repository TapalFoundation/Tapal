using System.Runtime.ExceptionServices;
using Innvt.Framework.Core.Lifetime;

namespace Tapal.App.Services;

public sealed partial class BackgroundSyncRuntime
{
    private static readonly AsyncLocal<InvocationMarker<BackgroundSyncRuntime>?> currentProfileWorker = new();
    private static readonly AsyncLocal<InvocationMarker<ProfileCaptureWorkerPause>?> currentPauseCallback = new();
    private ProfileCaptureWorkerPause? profileCapturePause;
    private long profileCaptureLifecycleRevision;
    private bool profileWorkerStarting;
    private Exception? profileWorkerStartFailure;
    private ProfileWorkerDiagnostic? profileWorkerDiagnostic;

    // Called under lifecycleLock: reserve the actual worker and start barrier.
    // CompleteWorkerStart invokes platform callbacks only after that lock exits.
    private WorkerStart StartWorker()
    {
        profileWorkerStarting = true;
        profileWorkerDiagnostic = new ProfileWorkerDiagnostic();
        try { return PrepareWorkerStartLocked(); }
        catch (Exception error)
        {
            profileWorkerStartFailure ??= error;
            throw;
        }
    }

    // This is a temporary contribution to the configured capture owner's
    // barrier. It neither reads profile data nor proves capture completeness.
    // Reserve the contribution and its actual join before invoking cancellation
    // or platform callbacks. The selected owner still joins every other writer.
    internal ProfileCaptureWorkerPause ReserveProfileCapturePause()
    {
        if (currentProfileWorker.Value?.IsActiveFor(this) == true ||
            currentWorkerStartCallback.Value?.IsActiveFor(this) == true ||
            currentWorkerRetirementCallback.Value?.IsActiveFor(this) == true)
            throw new InvalidOperationException("A background worker/start/retirement callback cannot capture its own profile.");

        ProfileCaptureWorkerPause contribution;
        lock (lifecycleLock)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (quiescing || profileCapturePause is not null || profileWorkerStarting ||
                profileWorkerStartFailure is not null)
                throw new InvalidOperationException("Background capture pause admission is held.");
            // A reentrant ordinary Stop callback can occur before the existing
            // StopAsync has published its join. Such a state is unavailable,
            // never an idle worker or a completed capture prerequisite.
            // A completed stop can still be faulted after a lower resource has
            // cleared its ordinary field. Join that exact promise as well; its
            // completed state is not proof that physical retirement succeeded.
            var existingStop = stoppingTask;
            if (!started && lifetimeCancellation is not null && existingStop is null)
                throw new InvalidOperationException("The existing worker retirement is unconfirmed.");

            contribution = new ProfileCaptureWorkerPause(this, profileCaptureLifecycleRevision,
                existingStop ?? worker, existingStop is null && started ? lifetimeCancellation : null,
                started || restartAfterStop, profileWorkerDiagnostic);
            profileCapturePause = contribution;
            restartAfterStop = false;
            if (contribution.OwnsWorkerLifetime)
            {
                started = false;
                stoppingTask = contribution.ActualDrain;
            }
        }

        // The live contribution owns this producer through its reserved promise;
        // synchronous callbacks cannot erase or replace that retained join.
        contribution.ActualDrainBody = DrainProfileCaptureWorkerAsync(contribution);
        return contribution;
    }

    private void RefuseProfilePauseSelfWait(ProfileCaptureWorkerPause contribution)
    {
        if (currentProfileWorker.Value?.IsActiveFor(this) == true ||
            currentPauseCallback.Value?.IsActiveFor(contribution) == true)
            throw new InvalidOperationException("The profile pause cannot join its own producer or callback.");
    }

    private async Task DrainProfileCaptureWorkerAsync(ProfileCaptureWorkerPause contribution)
    {
        var priorCallback = currentPauseCallback.Value;
        var invocation = new InvocationMarker<ProfileCaptureWorkerPause>(contribution);
        try
        {
            if (contribution.OwnsWorkerLifetime)
            {
                currentPauseCallback.Value = invocation;
                try { platformServices.NetworkAvailabilityChanged -= OnNetworkAvailabilityChanged; }
                catch (Exception error) { contribution.RecordRetirementFailure(error); }
                try { platformServices.SystemSuspending -= OnSystemSuspending; }
                catch (Exception error) { contribution.RecordRetirementFailure(error); }
                try { platformServices.SystemResumed -= OnSystemResumed; }
                catch (Exception error) { contribution.RecordRetirementFailure(error); }
                // Every cycle token is linked to this exact worker token. Cancel
                // outside lifecycleLock; never race an independently disposed
                // cycle CTS by looking it up after callbacks.
                try { contribution.WorkerLifetime!.Cancel(); }
                catch (Exception error) { contribution.RecordRetirementFailure(error); }
                finally { invocation.End(); currentPauseCallback.Value = priorCallback; }
            }

            try { await contribution.CapturedWorker.ConfigureAwait(false); }
            catch (OperationCanceledException) when (contribution.WorkerToken.IsCancellationRequested && cyclePublicationFailure is null) { }
            catch (Exception error) { contribution.RecordFailure(error); }

            if (contribution.OwnsWorkerLifetime)
            {
                lock (lifecycleLock)
                {
                    if (!ReferenceEquals(profileCapturePause, contribution) ||
                        !ReferenceEquals(lifetimeCancellation, contribution.WorkerLifetime))
                        contribution.RecordFailure(new InvalidOperationException("The retained worker owner changed."));
                    else
                    {
                        // The contribution retains these exact objects even if
                        // retirement faults after their ordinary fields clear.
                        contribution.CycleLifetime = activeCycleCancellation;
                        activeCycleCancellation = null;
                        lifetimeCancellation = null;
                    }
                }
                if (contribution.CycleLifetime is { } cycle)
                    try { cycle.Dispose(); }
                    catch (Exception error) { contribution.RecordRetirementFailure(error); }
                try { contribution.WorkerLifetime!.Dispose(); }
                catch (Exception error) { contribution.RecordRetirementFailure(error); }
            }
        }
        catch (Exception error) { contribution.RecordFailure(error); }
        finally
        {
            invocation.End();
            currentPauseCallback.Value = priorCallback;
            if (contribution.FirstFailure is { } first) contribution.Completion.TrySetException(first);
            else contribution.Completion.TrySetResult(true);
        }
    }

    private ValueTask ReleaseProfileCapturePauseAsync(ProfileCaptureWorkerPause contribution)
    {
        RefuseProfilePauseSelfWait(contribution);
        TaskCompletionSource<bool>? starter = null;
        Task actual;
        lock (lifecycleLock)
        {
            if (contribution.ReleaseCompletion is null)
            {
                starter = new(TaskCreationOptions.RunContinuationsAsynchronously);
                contribution.ReleaseCompletion = starter;
            }
            actual = contribution.ReleaseCompletion.Task;
        }
        if (starter is not null)
            contribution.ActualReleaseBody = RunProfileCaptureReleaseAsync(contribution, starter);
        return new ValueTask(actual);
    }

    private async Task RunProfileCaptureReleaseAsync(ProfileCaptureWorkerPause contribution,
        TaskCompletionSource<bool> completion)
    {
        try
        {
            await contribution.ActualDrain.ConfigureAwait(false);
            WorkerStart? restart = null;
            lock (lifecycleLock)
            {
                if (!ReferenceEquals(profileCapturePause, contribution))
                    throw new InvalidOperationException("The profile pause is not the retained contribution.");
                if (contribution.FirstFailure is { } first) ExceptionDispatchInfo.Capture(first).Throw();
                if (contribution.ResumeRequested && !disposed && !quiescing &&
                    contribution.LifecycleRevision == profileCaptureLifecycleRevision)
                    restart = StartWorker();
            }
            if (restart is not null)
            {
                var prior = currentPauseCallback.Value;
                var invocation = new InvocationMarker<ProfileCaptureWorkerPause>(contribution);
                currentPauseCallback.Value = invocation;
                try { CompleteWorkerStart(restart); }
                catch (Exception error) { contribution.RecordFailure(error); }
                finally { invocation.End(); currentPauseCallback.Value = prior; }
            }
            lock (lifecycleLock)
            {
                if (restart is not null &&
                    (quiescing || disposed || contribution.LifecycleRevision != profileCaptureLifecycleRevision))
                    contribution.RecordFailure(new InvalidOperationException("Shutdown changed during the retained worker restart."));
                if (restart is not null && contribution.FirstFailure is not null)
                {
                    contribution.ResumedWorker = worker;
                    contribution.ResumedDiagnostic = profileWorkerDiagnostic;
                    contribution.ResumedLifetime = lifetimeCancellation;
                    contribution.ResumedToken = lifetimeCancellation?.Token ?? CancellationToken.None;
                    contribution.ResumeRetirementCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    started = false;
                }
                if (contribution.FirstFailure is null)
                {
                    if (ReferenceEquals(stoppingTask, contribution.ActualDrain)) stoppingTask = null;
                    profileCapturePause = null;
                    contribution.Released = true;
                }
            }
            if (contribution.ResumeRetirementCompletion is not null)
            {
                contribution.ActualResumeRetirementBody = RetireFailedProfileResumeAsync(contribution);
                try { await contribution.ResumeRetirementCompletion.Task.ConfigureAwait(false); }
                catch (Exception error) { contribution.RecordFailure(error); }
            }
            if (contribution.FirstFailure is { } failure) ExceptionDispatchInfo.Capture(failure).Throw();
            completion.TrySetResult(true);
        }
        catch (Exception error)
        {
            contribution.RecordFailure(error);
            completion.TrySetException(contribution.FirstFailure!);
        }
    }

    private async Task RetireFailedProfileResumeAsync(ProfileCaptureWorkerPause contribution)
    {
        var priorCallback = currentPauseCallback.Value;
        var invocation = new InvocationMarker<ProfileCaptureWorkerPause>(contribution);
        try
        {
            currentPauseCallback.Value = invocation;
            try { platformServices.NetworkAvailabilityChanged -= OnNetworkAvailabilityChanged; }
            catch (Exception error) { contribution.RecordRetirementFailure(error); }
            try { platformServices.SystemSuspending -= OnSystemSuspending; }
            catch (Exception error) { contribution.RecordRetirementFailure(error); }
            try { platformServices.SystemResumed -= OnSystemResumed; }
            catch (Exception error) { contribution.RecordRetirementFailure(error); }
            if (contribution.ResumedLifetime is { } lifetime)
                try { lifetime.Cancel(); }
                catch (Exception error) { contribution.RecordRetirementFailure(error); }
            invocation.End();
            currentPauseCallback.Value = priorCallback;
            if (contribution.ResumedWorker is { } actualWorker)
                try { await actualWorker.ConfigureAwait(false); }
                catch (OperationCanceledException) when (contribution.ResumedToken.IsCancellationRequested && cyclePublicationFailure is null) { }
                catch (Exception error) { contribution.RecordFailure(error); }

            lock (lifecycleLock)
            {
                if (ReferenceEquals(lifetimeCancellation, contribution.ResumedLifetime))
                {
                    contribution.ResumedCycleLifetime = activeCycleCancellation;
                    activeCycleCancellation = null;
                    lifetimeCancellation = null;
                }
                else contribution.RecordFailure(new InvalidOperationException("The resumed worker owner changed."));
            }
            if (contribution.ResumedCycleLifetime is { } cycle)
                try { cycle.Dispose(); }
                catch (Exception error) { contribution.RecordRetirementFailure(error); }
            if (contribution.ResumedLifetime is { } retainedLifetime)
                try { retainedLifetime.Dispose(); }
                catch (Exception error) { contribution.RecordRetirementFailure(error); }
        }
        catch (Exception error) { contribution.RecordFailure(error); }
        finally
        {
            invocation.End();
            currentPauseCallback.Value = priorCallback;
            contribution.ResumeRetirementCompletion!.TrySetException(contribution.FirstFailure ??
                new InvalidOperationException("Worker restart retirement is held."));
        }
    }

    internal sealed class ProfileWorkerDiagnostic
    {
        private readonly object gate = new();
        private Exception? firstFailure;
        private Exception? bodyFailure;
        private readonly List<Exception> retirementFailures = new();
        internal Exception? FirstFailure { get { lock (gate) return bodyFailure ?? firstFailure; } }
        internal IReadOnlyList<Exception> RetirementFailures
        { get { lock (gate) return retirementFailures.ToArray(); } }
        internal void RecordBodyFailure(Exception error) { lock (gate) { bodyFailure ??= error; firstFailure ??= error; } }
        internal void RecordRetirementFailure(Exception error)
        { lock (gate) { firstFailure ??= error; retirementFailures.Add(error); } }
    }

    internal sealed class ProfileCaptureWorkerPause : IAsyncDisposable
    {
        private readonly BackgroundSyncRuntime owner;
        internal BackgroundSyncRuntime RuntimeOwner => owner;
        private readonly object failureGate = new();
        internal readonly TaskCompletionSource<bool> Completion =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly long LifecycleRevision;
        internal readonly Task CapturedWorker;
        internal readonly CancellationTokenSource? WorkerLifetime;
        internal readonly CancellationToken WorkerToken;
        internal CancellationTokenSource? CycleLifetime;
        internal Task? ActualDrainBody;
        internal TaskCompletionSource<bool>? ReleaseCompletion;
        internal Task? ActualReleaseBody;
        internal TaskCompletionSource<bool>? ResumeRetirementCompletion;
        internal Task? ActualResumeRetirementBody;
        internal Task? ResumedWorker;
        internal CancellationTokenSource? ResumedLifetime;
        internal CancellationTokenSource? ResumedCycleLifetime;
        internal CancellationToken ResumedToken;
        internal bool ResumeRequested;
        internal bool Released;
        private readonly ProfileWorkerDiagnostic? capturedDiagnostic;
        internal ProfileWorkerDiagnostic? ResumedDiagnostic;
        private readonly List<Exception> retirementFailures = new();
        private Exception? firstFailure;

        internal ProfileCaptureWorkerPause(BackgroundSyncRuntime owner, long revision,
            Task capturedWorker, CancellationTokenSource? workerLifetime, bool resumeRequested,
            ProfileWorkerDiagnostic? diagnostic)
        {
            this.owner = owner;
            LifecycleRevision = revision;
            CapturedWorker = capturedWorker;
            WorkerLifetime = workerLifetime;
            WorkerToken = workerLifetime?.Token ?? CancellationToken.None;
            ResumeRequested = resumeRequested;
            capturedDiagnostic = diagnostic;
        }

        internal Task ActualDrain => Completion.Task;
        internal Task ActualStopJoin => ResumeRetirementCompletion?.Task ?? ActualDrain;
        internal bool OwnsWorkerLifetime => WorkerLifetime is not null;
        internal Exception? FirstFailure
        {
            get
            {
                var workerBody = capturedDiagnostic?.FirstFailure ?? ResumedDiagnostic?.FirstFailure;
                lock (failureGate) return workerBody ?? firstFailure;
            }
        }
        internal IReadOnlyList<Exception> RetirementFailures
        {
            get
            {
                var workerDebt = capturedDiagnostic?.RetirementFailures ?? Array.Empty<Exception>();
                var resumedDebt = ResumedDiagnostic?.RetirementFailures ?? Array.Empty<Exception>();
                lock (failureGate) return workerDebt.Concat(resumedDebt).Concat(retirementFailures).ToArray();
            }
        }
        internal void RecordFailure(Exception error) { lock (failureGate) firstFailure ??= error; }
        internal void RecordRetirementFailure(Exception error)
        { lock (failureGate) { firstFailure ??= error; retirementFailures.Add(error); } }

        internal Task JoinAsync(CancellationToken cancellationToken)
        {
            owner.RefuseProfilePauseSelfWait(this);
            return ActualDrain.WaitAsync(cancellationToken);
        }

        public ValueTask DisposeAsync() => owner.ReleaseProfileCapturePauseAsync(this);
    }
}
