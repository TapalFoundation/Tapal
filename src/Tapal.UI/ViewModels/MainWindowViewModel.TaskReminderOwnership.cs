using Tapal.App.Services;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private sealed class TaskReminderPresentationAttempt(
        long revision, bool isDue, bool isExternal, long headlineAtIngress)
    {
        internal long Revision { get; } = revision;
        internal bool IsDue { get; } = isDue;
        internal bool IsExternal { get; } = isExternal;
        internal long HeadlineAtIngress { get; } = headlineAtIngress;
        internal bool Overlapped { get; set; }
        internal TaskCompletionSource<bool> Settlement { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed record TaskReminderNativeOutcome(
        long Revision,
        TaskReminderDispatchResult? Due,
        TaskReminderScheduleReconciliation? Schedule,
        string? FailureKind,
        bool IsExternal);

    private sealed class TaskReminderOutcomeSlot
    {
        internal TaskReminderNativeOutcome? Outcome { get; set; }
        internal bool AuditInProgress { get; set; }
        internal bool AuditAccepted { get; set; }
    }

    private const string TaskReminderStatusReviewCopy =
        "Task reminder device state or an earlier native outcome needs review. A new foreground check cannot prove what the device accepted earlier.";
    private const string TaskReminderCapacityReviewCopy =
        "An earlier task reminder check was held at capacity; no native check started for that held request. Device reminder state still needs review.";
    private const int MaxActiveTaskReminderAttempts = 4;
    private const int MaxOutstandingTaskReminderOutcomes = 32;

    private readonly object taskReminderPresentationGate = new();
    private readonly SemaphoreSlim taskReminderPublicationGate = new(1, 1);
    private readonly HashSet<TaskReminderPresentationAttempt> taskReminderActiveAttempts = [];
    private readonly Dictionary<long, TaskReminderOutcomeSlot> taskReminderOutstandingOutcomes = [];
    private ActorResultPublicationHandoff? taskReminderResultHandoff;
    private TaskCompletionSource<bool>? taskReminderCapacityAnnouncement;
    private Task? taskReminderCloseJoin;
    private long taskReminderPresentationRevision;
    private long taskReminderStatusAssignmentRevision;
    private long taskReminderStatusEventRevision;
    private bool taskReminderPresentationClosed;
    private bool taskReminderStatusNeedsReview;
    private bool taskReminderCapacityHeld;
    private bool taskReminderCapacityAnnouncementPending;
    private long taskReminderCapacityEventRevision;
    private long taskReminderCapacityRefusalRevision;
    private bool taskReminderStatusNotificationDebt;
    private bool taskReminderAuditActive;
    private bool taskReminderScheduleNeedsReview;
    private bool taskReminderDueAttemptActive;

    public string TaskReminderNotificationStatus
    {
        get
        {
            lock (taskReminderPresentationGate)
                return taskReminderCapacityHeld
                    ? TaskReminderCapacityReviewCopy
                    : taskReminderStatusNeedsReview || taskReminderStatusNotificationDebt
                        ? TaskReminderStatusReviewCopy : taskReminderNotificationStatus;
        }
    }

    private void InitializeTaskReminderPresentationOwner(
        StatusPresentationActorBinding? actor,
        StatusPresentationHeadlessActor? headlessHost)
    {
        if (actor is { IsHeadless: false, IsCurrentActor: true })
            taskReminderResultHandoff = ActorResultPublicationHandoff.ForCurrentLiveActor(actor);
        else if (actor is { IsHeadless: true, IsCurrentActor: true } &&
                 headlessHost is not null && ReferenceEquals(headlessHost.Binding, actor))
            taskReminderResultHandoff = ActorResultPublicationHandoff.ForHeadlessHost(headlessHost);
    }

    private TaskReminderPresentationAttempt? BeginTaskReminderPresentationAttempt(
        bool isDue, bool isExternal = false, bool committedPolicyEffect = false)
    {
        TaskReminderPresentationAttempt? attempt = null;
        var announceReview = false;
        TaskCompletionSource<bool>? capacityAnnouncement = null;
        lock (taskReminderPresentationGate)
        {
            if (taskReminderPresentationClosed || disposed ||
                (isDue && taskReminderDueAttemptActive) ||
                (!isExternal && !committedPolicyEffect && taskReminderResultHandoff is null &&
                 !(statusPresentationActor is null &&
                   global::Avalonia.Application.Current is null)))
                return null;
            var capacity = taskReminderActiveAttempts.Count >=
                    MaxActiveTaskReminderAttempts + (committedPolicyEffect ? 1 : 0) ||
                taskReminderOutstandingOutcomes.Count >=
                    MaxOutstandingTaskReminderOutcomes + (committedPolicyEffect ? 1 : 0);
            if (capacity)
            {
                taskReminderPresentationRevision = checked(taskReminderPresentationRevision + 1);
                taskReminderCapacityRefusalRevision = taskReminderPresentationRevision;
                foreach (var prior in taskReminderActiveAttempts)
                    prior.Overlapped = true;
                announceReview = !taskReminderStatusNeedsReview ||
                    !taskReminderCapacityHeld || taskReminderCapacityAnnouncementPending ||
                    taskReminderStatusNotificationDebt;
                taskReminderStatusNeedsReview = true;
                taskReminderCapacityHeld = true;
                if (!isDue) taskReminderScheduleNeedsReview = true;
                if (announceReview)
                {
                    taskReminderCapacityAnnouncementPending = true;
                    taskReminderCapacityEventRevision =
                        checked(taskReminderCapacityEventRevision + 1);
                }
                if (announceReview &&
                    (taskReminderCapacityAnnouncement is null ||
                     taskReminderCapacityAnnouncement.Task.IsCompleted))
                    capacityAnnouncement = taskReminderCapacityAnnouncement =
                        new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            }
            else
            {
                attempt = new TaskReminderPresentationAttempt(
                    checked(++taskReminderPresentationRevision), isDue, isExternal,
                    Interlocked.Read(ref forwardStatusAssignmentVersion));
                if (taskReminderActiveAttempts.Count != 0)
                {
                    foreach (var prior in taskReminderActiveAttempts)
                        prior.Overlapped = true;
                    attempt.Overlapped = true;
                }
                if (isExternal || attempt.Overlapped)
                {
                    announceReview = !taskReminderStatusNeedsReview;
                    taskReminderStatusNeedsReview = true;
                    if (isExternal) taskReminderScheduleNeedsReview = true;
                }
                taskReminderActiveAttempts.Add(attempt);
                taskReminderOutstandingOutcomes.Add(attempt.Revision, new TaskReminderOutcomeSlot());
                if (isDue) taskReminderDueAttemptActive = true;
            }
        }
        // Registration precedes every callback. An observer may start another
        // operation, but both results then require an isolated later check.
        if (announceReview)
        {
            if (IsCurrentTaskReminderPresentationActor)
            {
                try { _ = AuditRetainedTaskReminderOutcomes(); }
                catch (Exception error) when (error is not OutOfMemoryException)
                { /* The exact outcome remains retained for a later actor turn. */ }
                TryAnnounceTaskReminderStatus();
                capacityAnnouncement?.TrySetResult(true);
            }
            else if (capacityAnnouncement is not null)
                _ = RunTaskReminderCapacityAnnouncementAsync(capacityAnnouncement);
        }
        return attempt;
    }

    private async Task RunTaskReminderCapacityAnnouncementAsync(
        TaskCompletionSource<bool> settlement)
    {
        try
        {
            await taskReminderPublicationGate.WaitAsync(CancellationToken.None);
            try
            {
                if (taskReminderResultHandoff is null) return;
                StatusActorSubmission submission;
                try
                {
                    submission = taskReminderResultHandoff.TrySubmit(
                        () =>
                        {
                            if (!AuditRetainedTaskReminderOutcomes()) return;
                            TryAnnounceTaskReminderStatus();
                        });
                }
                catch (Exception error) when (error is not OutOfMemoryException)
                { return; }
                if (submission.Admission != StatusActorAdmission.Accepted ||
                    submission.Receipt is null) return;
                try
                {
                    if (await submission.Receipt.Settlement !=
                        StatusActorTurnOutcome.Completed)
                        return;
                }
                catch (Exception error) when (error is not OutOfMemoryException)
                { /* The capacity hold remains authoritative. */ }
            }
            finally { taskReminderPublicationGate.Release(); }
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        { /* The private capacity hold remains until a later owned review. */ }
        finally { settlement.TrySetResult(true); }
    }

    private void RecordTaskReminderOutcome(
        TaskReminderPresentationAttempt attempt,
        TaskReminderDispatchResult? due = null,
        TaskReminderScheduleReconciliation? schedule = null,
        string? failureKind = null)
    {
        var outcome = new TaskReminderNativeOutcome(
            attempt.Revision, due, schedule, failureKind, attempt.IsExternal);
        lock (taskReminderPresentationGate)
        {
            if (taskReminderOutstandingOutcomes.TryGetValue(attempt.Revision, out var slot))
                slot.Outcome = outcome;
        }
    }

    private void RetireTaskReminderCapacityOnActor(
        TaskReminderPresentationAttempt attempt)
    {
        if (!TaskReminderAuditMayContinue()) return;
        long refusalRevision;
        lock (taskReminderPresentationGate)
        {
            refusalRevision = taskReminderCapacityRefusalRevision;
            if (taskReminderPresentationClosed || !taskReminderCapacityHeld ||
                attempt.Revision <= refusalRevision)
                return;
            // Only an accepted actor result turn can replace the earlier
            // refusal copy. The raw event below announces the new getter.
            taskReminderCapacityHeld = false;
        }
        if (PublishTaskReminderRawStatusEvent(clearDebtBeforeEvent: true)) return;
        lock (taskReminderPresentationGate)
        {
            if (taskReminderCapacityRefusalRevision != refusalRevision ||
                taskReminderCapacityHeld) return;
            // A failed early binding observer leaves the earlier refusal
            // copy as the visible truth. A later accepted actor turn retries.
            taskReminderCapacityHeld = true;
            taskReminderStatusNeedsReview = true;
            taskReminderCapacityAnnouncementPending = true;
            taskReminderCapacityEventRevision =
                checked(taskReminderCapacityEventRevision + 1);
        }
    }

    private bool TaskReminderPresenterIsClosed
    {
        get
        {
            lock (taskReminderPresentationGate)
                return taskReminderPresentationClosed || Volatile.Read(ref disposed);
        }
    }

    private void RecordDetachedTaskReminderOutcome(
        TaskReminderScheduleReconciliation? schedule,
        string? failureKind)
    {
        // An already committed policy/Task write retains its native effect
        // after the reminder view closes. Its outer operation owns the close
        // join; this callback-free receipt keeps the native outcome separate
        // from the unavailable UI actor.
        lock (taskReminderPresentationGate)
        {
            var revision = checked(++taskReminderPresentationRevision);
            taskReminderOutstandingOutcomes.Add(revision,
                new TaskReminderOutcomeSlot
                {
                    Outcome = new TaskReminderNativeOutcome(
                        revision, null, schedule, failureKind, IsExternal: true)
                });
            taskReminderStatusNeedsReview = true;
            taskReminderScheduleNeedsReview = true;
        }
    }

    private bool CanAdmitTaskReminderPolicyWrite()
    {
        lock (taskReminderPresentationGate)
            return !taskReminderPresentationClosed && !Volatile.Read(ref disposed) &&
                taskReminderOutstandingOutcomes.Count < MaxOutstandingTaskReminderOutcomes;
    }

    private bool AuditRetainedTaskReminderOutcomes()
    {
        if (!TaskReminderAuditMayContinue()) return false;
        lock (taskReminderPresentationGate)
        {
            // An audit observer may reenter a Task command. Only the first
            // drain owns the revision order; nested turns retain their slots.
            if (taskReminderAuditActive || taskReminderPresentationClosed) return false;
            taskReminderAuditActive = true;
        }
        try
        {
            // A failed/closed actor handoff leaves a complete typed receipt.
            // Later accepted turns replay at most the finite ledger capacity.
            for (var processed = 0;
                 processed < MaxOutstandingTaskReminderOutcomes + 3;
                 processed++)
            {
                if (!TaskReminderAuditMayContinue()) return false;
                long revision;
                TaskReminderOutcomeSlot slot;
                TaskReminderNativeOutcome outcome;
                lock (taskReminderPresentationGate)
                {
                    if (taskReminderPresentationClosed) return false;
                    var acknowledged = taskReminderOutstandingOutcomes
                        .Where(pair => pair.Value.AuditAccepted &&
                            !pair.Value.AuditInProgress)
                        .OrderBy(pair => pair.Key).FirstOrDefault();
                    if (acknowledged.Value is not null)
                    {
                        taskReminderOutstandingOutcomes.Remove(acknowledged.Key);
                        continue;
                    }
                    var next = taskReminderOutstandingOutcomes
                        .Where(pair => pair.Value.Outcome is not null &&
                            !pair.Value.AuditInProgress && !pair.Value.AuditAccepted)
                        .OrderBy(pair => pair.Key).FirstOrDefault();
                    if (next.Value is null) return true;
                    revision = next.Key;
                    slot = next.Value;
                    outcome = slot.Outcome!;
                    slot.AuditInProgress = true;
                }
                try
                {
                    var detail = outcome.Due is { } due
                        ? $"Due={due.DueCount}; native-owned={due.NativeOwnedDueCount}; delivered={due.DeliveredCount}; held={due.HeldCount}; receipt failures={due.ReceiptFailureCount}; authorization={due.AuthorizationStatus}"
                        : outcome.Schedule is { } schedule
                            ? $"Open={schedule.OpenReminderCount}; scheduled={schedule.ScheduledCount}; native-owned due={schedule.NativeOwnedDueCount}; policy-held={schedule.PolicyHeldCount}; capacity-held={schedule.CapacityHeldCount}; handoff failures={schedule.NativeHandoffFailureCount}; receipt failures={schedule.ReceiptFailureCount}; reconciled={schedule.Reconciled}; authorization={schedule.AuthorizationStatus}"
                            : $"Native effect returned no confirmed result; failure kind={outcome.FailureKind ?? "Unknown"}";
                    if (!TaskReminderAuditMayContinue())
                    {
                        lock (taskReminderPresentationGate)
                        {
                            if (taskReminderOutstandingOutcomes.TryGetValue(revision, out var current) &&
                                ReferenceEquals(current, slot))
                                current.AuditInProgress = false;
                        }
                        return false;
                    }
                    AddAudit("TAPAL", "Task reminder native outcome", detail);
                    // AddAudit returned after its in-memory Insert. An observer
                    // may have closed this owner during that call; preserve
                    // this acknowledged insertion without logging later slots.
                    var stillOnActor = IsCurrentTaskReminderPresentationActor;
                    lock (taskReminderPresentationGate)
                    {
                        if (taskReminderOutstandingOutcomes.TryGetValue(revision, out var current) &&
                            ReferenceEquals(current, slot) &&
                            ReferenceEquals(current.Outcome, outcome))
                        {
                            current.AuditAccepted = true;
                            current.AuditInProgress = false;
                            if (!taskReminderPresentationClosed && stillOnActor)
                                taskReminderOutstandingOutcomes.Remove(revision);
                        }
                    }
                    if (!TaskReminderAuditMayContinue()) return false;
                }
                catch
                {
                    // Insert can throw after storage via a collection
                    // observer. The receipt stays retained; a later replay
                    // can duplicate an in-memory audit, never a native effect.
                    lock (taskReminderPresentationGate)
                    {
                        if (taskReminderOutstandingOutcomes.TryGetValue(revision, out var current) &&
                            ReferenceEquals(current, slot))
                        {
                            current.AuditInProgress = false;
                            taskReminderStatusNeedsReview = true;
                        }
                    }
                    throw;
                }
            }
            lock (taskReminderPresentationGate)
                taskReminderStatusNeedsReview = true;
            return false;
        }
        finally
        {
            lock (taskReminderPresentationGate)
                taskReminderAuditActive = false;
        }
    }

    private bool TaskReminderAuditMayContinue()
    {
        if (!IsCurrentTaskReminderPresentationActor) return false;
        lock (taskReminderPresentationGate)
            return !taskReminderPresentationClosed;
    }

    private bool IsCurrentTaskReminderPresentationActor =>
        !disposed && (statusPresentationActor?.IsCurrentActor == true ||
                      (statusPresentationActor is null &&
                       global::Avalonia.Application.Current is null));

    private bool OwnsTaskReminderPresentation(TaskReminderPresentationAttempt attempt)
    {
        if (!IsCurrentTaskReminderPresentationActor) return false;
        lock (taskReminderPresentationGate)
            return !taskReminderPresentationClosed && !attempt.IsExternal &&
                !attempt.Overlapped &&
                taskReminderActiveAttempts.Contains(attempt) &&
                taskReminderPresentationRevision == attempt.Revision;
    }

    private bool MayStartTaskReminderNativeEffect(TaskReminderPresentationAttempt attempt)
    {
        lock (taskReminderPresentationGate)
            return !Volatile.Read(ref disposed) && !taskReminderPresentationClosed &&
                taskReminderActiveAttempts.Contains(attempt);
    }

    private void HoldTaskReminderPresentation(TaskReminderPresentationAttempt attempt)
    {
        var announce = false;
        lock (taskReminderPresentationGate)
        {
            if (!taskReminderPresentationClosed &&
                taskReminderPresentationRevision == attempt.Revision)
            {
                announce = !taskReminderStatusNeedsReview;
                taskReminderStatusNeedsReview = true;
            }
        }
        if (announce && IsCurrentTaskReminderPresentationActor)
            TryAnnounceTaskReminderStatus();
    }

    private void MarkUnpresentedTaskReminderEffect()
    {
        var announce = false;
        lock (taskReminderPresentationGate)
        {
            if (taskReminderPresentationClosed) return;
            taskReminderPresentationRevision = checked(taskReminderPresentationRevision + 1);
            foreach (var active in taskReminderActiveAttempts)
                active.Overlapped = true;
            announce = !taskReminderStatusNeedsReview;
            taskReminderStatusNeedsReview = true;
            taskReminderScheduleNeedsReview = true;
        }
        if (announce && IsCurrentTaskReminderPresentationActor)
            TryAnnounceTaskReminderStatus();
    }

    private void TryAnnounceTaskReminderStatus()
    {
        _ = PublishTaskReminderRawStatusEvent(clearDebtBeforeEvent: false);
    }

    private bool PublishTaskReminderRawStatusEvent(bool clearDebtBeforeEvent)
    {
        if (!TaskReminderAuditMayContinue()) return false;
        long eventRevision;
        long capacityEventRevision;
        lock (taskReminderPresentationGate)
        {
            eventRevision = checked(++taskReminderStatusEventRevision);
            capacityEventRevision = taskReminderCapacityEventRevision;
            if (clearDebtBeforeEvent) taskReminderStatusNotificationDebt = false;
        }
        try
        {
            OnPropertyChanged(nameof(TaskReminderNotificationStatus));
            lock (taskReminderPresentationGate)
            {
                if (taskReminderPresentationClosed ||
                    !IsCurrentTaskReminderPresentationActor) return false;
                if (capacityEventRevision == taskReminderCapacityEventRevision)
                    taskReminderCapacityAnnouncementPending = false;
            }
            return true;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // A failed early subscriber can prevent the binding from seeing
            // this event. Keep raw-event debt until an exact later owned
            // status publication emits the current value successfully.
            lock (taskReminderPresentationGate)
            {
                if (eventRevision == taskReminderStatusEventRevision)
                {
                    taskReminderStatusNotificationDebt = true;
                    taskReminderStatusNeedsReview = true;
                    if (taskReminderCapacityHeld)
                    {
                        taskReminderCapacityAnnouncementPending = true;
                        taskReminderCapacityEventRevision =
                            checked(taskReminderCapacityEventRevision + 1);
                    }
                }
            }
            return false;
        }
    }

    private bool SetTaskReminderStatusFromAttempt(
        string value, TaskReminderPresentationAttempt attempt,
        Func<bool>? ownsEditorEffect = null, bool scheduleConfirmed = false)
    {
        if (!OwnsTaskReminderPresentation(attempt) ||
            !OwnsTaskReminderEditorEffect(ownsEditorEffect))
        {
            HoldTaskReminderPresentation(attempt);
            return false;
        }
        var assignment = checked(++taskReminderStatusAssignmentRevision);
        try
        {
            OnPropertyChanging(nameof(TaskReminderNotificationStatus));
            if (assignment != taskReminderStatusAssignmentRevision ||
                !OwnsTaskReminderPresentation(attempt) ||
                !OwnsTaskReminderEditorEffect(ownsEditorEffect))
            {
                HoldTaskReminderPresentation(attempt);
                return false;
            }
            lock (taskReminderPresentationGate)
            {
                if (taskReminderPresentationRevision != attempt.Revision ||
                    attempt.Overlapped || taskReminderPresentationClosed) return false;
                // An isolated due check does not establish that an earlier
                // direct native schedule reconciliation was presented. Keep
                // that separate schedule review hold until a current owned
                // reconciliation has confirmed the schedule itself.
                if (attempt.IsDue && taskReminderScheduleNeedsReview) return false;
                taskReminderNotificationStatus = value;
                if (!attempt.IsDue) taskReminderScheduleNeedsReview = !scheduleConfirmed;
                taskReminderStatusNeedsReview = taskReminderScheduleNeedsReview ||
                    taskReminderOutstandingOutcomes.Count != 0;
            }
            if (!PublishTaskReminderRawStatusEvent(clearDebtBeforeEvent: true))
            {
                HoldTaskReminderPresentation(attempt);
                return false;
            }
            var stillOwns = assignment == taskReminderStatusAssignmentRevision &&
                OwnsTaskReminderPresentation(attempt) &&
                OwnsTaskReminderEditorEffect(ownsEditorEffect);
            if (!stillOwns) HoldTaskReminderPresentation(attempt);
            return stillOwns;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            HoldTaskReminderPresentation(attempt);
            return false;
        }
    }

    private async Task<bool> PublishTaskReminderOnActorAsync(
        TaskReminderPresentationAttempt attempt, Action publish)
    {
        await taskReminderPublicationGate.WaitAsync(CancellationToken.None);
        try
        {
            void PublishWithCapacityRetirement()
            {
                try { publish(); }
                finally { RetireTaskReminderCapacityOnActor(attempt); }
            }
            if (taskReminderResultHandoff is null)
            {
                if (!IsCurrentTaskReminderPresentationActor)
                {
                    HoldTaskReminderPresentation(attempt);
                    return false;
                }
                try { PublishWithCapacityRetirement(); return true; }
                catch (Exception error) when (error is not OutOfMemoryException)
                { HoldTaskReminderPresentation(attempt); return false; }
            }

            StatusActorSubmission submission;
            try { submission = taskReminderResultHandoff.TrySubmit(PublishWithCapacityRetirement); }
            catch (Exception error) when (error is not OutOfMemoryException)
            { HoldTaskReminderPresentation(attempt); return false; }
            if (submission.Admission != StatusActorAdmission.Accepted ||
                submission.Receipt is null)
            {
                HoldTaskReminderPresentation(attempt);
                return false;
            }
            try
            {
                if (await submission.Receipt.Settlement == StatusActorTurnOutcome.Completed)
                    return true;
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            { /* A native effect result remains separate from its failed view turn. */ }
            HoldTaskReminderPresentation(attempt);
            return false;
        }
        finally { taskReminderPublicationGate.Release(); }
    }

    private void EndTaskReminderPresentationAttempt(TaskReminderPresentationAttempt? attempt)
    {
        if (attempt is null) return;
        lock (taskReminderPresentationGate)
        {
            if (attempt.IsDue) taskReminderDueAttemptActive = false;
            taskReminderActiveAttempts.Remove(attempt);
            if (taskReminderOutstandingOutcomes.TryGetValue(attempt.Revision, out var slot) &&
                slot.Outcome is null)
                slot.Outcome = new TaskReminderNativeOutcome(
                    attempt.Revision, null, null, "NoConfirmedNativeResult", attempt.IsExternal);
            attempt.Settlement.TrySetResult(true);
        }
    }

    private async Task EndExternalTaskReminderPresentationAsync(
        TaskReminderPresentationAttempt? attempt,
        TaskReminderScheduleReconciliation? result,
        string? failureKind)
    {
        if (attempt is null) return;
        try
        {
            RecordTaskReminderOutcome(attempt, schedule: result, failureKind: failureKind);
            // Committed Task writes can resume off the UI actor. The native
            // effect is independent, but the bound review label still needs
            // an owned actor announcement after that effect settles.
            _ = await PublishTaskReminderOnActorAsync(attempt, () =>
            {
                if (!AuditRetainedTaskReminderOutcomes()) return;
                TryAnnounceTaskReminderStatus();
            });
        }
        finally { EndTaskReminderPresentationAttempt(attempt); }
    }

    private Task CloseTaskReminderPresentationOwner()
    {
        lock (taskReminderPresentationGate)
        {
            if (taskReminderCloseJoin is not null) return taskReminderCloseJoin;
            taskReminderPresentationClosed = true;
            taskReminderStatusNeedsReview = true;
            Task handoff = Task.CompletedTask;
            Task fault = Task.CompletedTask;
            try { handoff = taskReminderResultHandoff?.CloseAdmission() ?? handoff; }
            catch (Exception error) when (error is not OutOfMemoryException)
            { fault = Task.FromException(error); }
            return taskReminderCloseJoin = Task.WhenAll(
                taskReminderActiveAttempts.Select(attempt => attempt.Settlement.Task)
                    .Append(taskReminderCapacityAnnouncement?.Task ?? Task.CompletedTask)
                    .Append(handoff).Append(fault));
        }
    }
}
