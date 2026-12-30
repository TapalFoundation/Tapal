using Innvt.Framework.Core.Lifetime;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    // These are independent original Tasks: a replay command can await a cleanup
    // follow-up, and the native accessibility wrapper can await that command.
    private readonly OperationAdmission cleaningReplayActionAdmission = new(1);
    private readonly OperationAdmission cleaningOutcomeFollowupAdmission = new(1);
    private readonly OperationAdmission cleaningReplayNativeAdmission = new(1);
    private readonly AsyncLocal<InvocationMarker<MainWindowViewModel>?> currentCleaningOwnedWork = new();
    private Exception? cleaningReplayActionFailure;
    private Exception? cleaningOutcomeFollowupFailure;
    private Exception? cleaningReplayNativeFailure;
    // The generated setters remain the ordinary, unowned UI path. An admitted
    // replay bypasses them so every callback and final property notification
    // carries the same original Full/currentness witness.
    private long cleaningBatchSummaryPublicationRevision;
    private long cleaningPreferenceSummaryPublicationRevision;
    private long cleaningReplaySummaryPublicationRevision;
    private long cleaningReplayProgressPublicationRevision;
    private long cleaningReplayVisiblePublicationRevision;
    private long cleaningReplayCancelPublicationRevision;
    private long cleaningReplayPausePublicationRevision;
    private long cleaningReplayResumePublicationRevision;

    private bool PublishCleaningBatchSummary(string value, Func<bool> owns) =>
        TrySetMailRefreshField(ref cleaningOperationBatchSummary, value,
            nameof(CleaningOperationBatchSummary), ref cleaningBatchSummaryPublicationRevision,
            () => Interlocked.Read(ref cleaningBatchSummaryPublicationRevision), owns,
            NotifyCleaningBatchSummaryChanged);

    private bool PublishCleaningPreferenceSummary(string value, Func<bool> owns) =>
        TrySetMailRefreshField(ref cleaningPreferenceSummary, value,
            nameof(CleaningPreferenceSummary), ref cleaningPreferenceSummaryPublicationRevision,
            () => Interlocked.Read(ref cleaningPreferenceSummaryPublicationRevision), owns,
            current => { _ = NotifyCleanupSettingsSummariesChanged(current); });

    private bool PublishCleaningReplaySummary(string value, Func<bool> owns) =>
        TrySetMailRefreshField(ref cleaningOperationReplaySummary, value,
            nameof(CleaningOperationReplaySummary), ref cleaningReplaySummaryPublicationRevision,
            () => Interlocked.Read(ref cleaningReplaySummaryPublicationRevision), owns,
            NotifyCleaningReplaySummaryChanged);

    private bool PublishCleaningReplayProgress(double value, Func<bool> owns) =>
        TrySetMailRefreshField(ref cleaningOperationReplayProgress, value,
            nameof(CleaningOperationReplayProgress), ref cleaningReplayProgressPublicationRevision,
            () => Interlocked.Read(ref cleaningReplayProgressPublicationRevision), owns,
            NotifyCleaningDashboardChanged);

    private bool PublishCleaningReplayVisible(bool value, Func<bool> owns) =>
        TrySetMailRefreshField(ref isCleaningOperationReplayProgressVisible, value,
            nameof(IsCleaningOperationReplayProgressVisible), ref cleaningReplayVisiblePublicationRevision,
            () => Interlocked.Read(ref cleaningReplayVisiblePublicationRevision), owns,
            NotifyCleaningDashboardChanged);

    private bool PublishCleaningReplayCanCancel(bool value, Func<bool> owns) =>
        TrySetMailRefreshField(ref isCleaningReplayCancellationAvailable, value,
            nameof(IsCleaningReplayCancellationAvailable), ref cleaningReplayCancelPublicationRevision,
            () => Interlocked.Read(ref cleaningReplayCancelPublicationRevision), owns,
            NotifyCleaningReplayCancellationChanged);

    private bool PublishCleaningReplayCanPause(bool value, Func<bool> owns) =>
        TrySetMailRefreshField(ref isCleaningReplayPauseAvailable, value,
            nameof(IsCleaningReplayPauseAvailable), ref cleaningReplayPausePublicationRevision,
            () => Interlocked.Read(ref cleaningReplayPausePublicationRevision), owns,
            NotifyCleaningReplayPauseChanged);

    private bool PublishCleaningReplayCanResume(bool value, Func<bool> owns) =>
        TrySetMailRefreshField(ref isCleaningReplayResumeAvailable, value,
            nameof(IsCleaningReplayResumeAvailable), ref cleaningReplayResumePublicationRevision,
            () => Interlocked.Read(ref cleaningReplayResumePublicationRevision), owns,
            NotifyCleaningReplayResumeChanged);

    private bool CanContinueCleaningOwnedWork() =>
        !disposed && !Volatile.Read(ref startupShutdownRequested) &&
        !Volatile.Read(ref backgroundOwnedWorkClosed);

    private Task StartCleaningReplayActionOwnedTask(Func<CleaningOwnedFollowup, Task> body) =>
        StartCleaningOwnedTask(cleaningReplayActionAdmission, body, error =>
        {
            lock (backgroundOwnedWorkGate) cleaningReplayActionFailure ??= error;
        }, out _);

    private Task StartCleaningOutcomeFollowupOwnedTask(Func<CleaningOwnedFollowup, Task> body) =>
        StartCleaningOwnedTask(cleaningOutcomeFollowupAdmission, body, error =>
        {
            lock (backgroundOwnedWorkGate) cleaningOutcomeFollowupFailure ??= error;
        }, out _);

    private bool TryStartCleaningReplayNativeOwnedTask(
        Func<CleaningOwnedFollowup, Task> body, out Task actual)
    {
        actual = StartCleaningOwnedTask(cleaningReplayNativeAdmission, body, error =>
        {
            lock (backgroundOwnedWorkGate) cleaningReplayNativeFailure ??= error;
        }, out var admitted);
        return admitted;
    }

    private Task StartCleaningOwnedTask(OperationAdmission admission,
        Func<CleaningOwnedFollowup, Task> body, Action<Exception> rememberFailure,
        out bool admitted)
    {
        TaskCompletionSource? start;
        OperationAdmission.Reservation? reservation;
        Task actual;
        var source = new CleaningOwnedFollowup(this);
        var marker = new InvocationMarker<MainWindowViewModel>(this);
        lock (backgroundOwnedWorkGate)
        {
            if (!CanContinueCleaningOwnedWork())
            {
                admitted = false;
                return Task.CompletedTask;
            }
            if (!admission.TryReserve(out reservation))
            {
                // A second generated command or native wrapper has no admitted
                // producer. Treat it as a settled no-effect refusal; the first
                // original Full remains retained by its reservation.
                admitted = false;
                return Task.CompletedTask;
            }
            admitted = true;
            // No producer callback runs until its returned Full is bound. A close
            // competing with this lock will see this reservation.
            start = new(TaskCreationOptions.RunContinuationsAsynchronously);
            actual = RunBoundAsync();
        }
        try
        {
            reservation!.Bind(actual);
            start.TrySetResult();
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            start.TrySetException(error);
            try { reservation!.Bind(actual); }
            catch (Exception) { /* Preserve a held original reservation. */ }
        }
        return actual;

        async Task RunBoundAsync()
        {
            InvocationMarker<MainWindowViewModel>? prior = null;
            var entered = false;
            try
            {
                await start!.Task;
                prior = currentCleaningOwnedWork.Value;
                currentCleaningOwnedWork.Value = marker;
                entered = true;
                if (source.IsCurrent)
                    await body(source);
            }
            catch (Exception error)
            {
                rememberFailure(error);
                throw;
            }
            finally
            {
                source.End();
                if (entered)
                {
                    marker.End();
                    currentCleaningOwnedWork.Value = prior;
                }
            }
        }
    }

    private void RequireIndependentCleaningOwnedClose()
    {
        if (currentCleaningOwnedWork.Value?.IsActiveFor(this) == true)
            throw new InvalidOperationException(
                "An original Cleaning replay or notification cannot close its own full Task.");
    }
}
