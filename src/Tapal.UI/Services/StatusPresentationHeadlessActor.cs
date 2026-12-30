namespace Tapal.App.Services;

/// <summary>
/// Owns a bounded headless presentation worker. This is a low-level capability:
/// a future fixture must keep its provider and view model private, observe every
/// accepted receipt, and dispose that view model in the reserved final turn.
/// </summary>
public sealed class StatusPresentationHeadlessActor
{
    private readonly object gate = new();
    private readonly StatusPresentationSerialActor actor;
    private bool normalAdmissionStopped;
    private bool teardownAccepted;

    public StatusPresentationHeadlessActor(int pendingCapacity = 16)
    {
        if (pendingCapacity < 2)
            throw new ArgumentOutOfRangeException(nameof(pendingCapacity));

        actor = new StatusPresentationSerialActor(pendingCapacity);
        Binding = new StatusPresentationActorBinding(actor);
    }

    public StatusPresentationActorBinding Binding { get; }

    // Reserve one queued slot for actor-owned view-model disposal. The worker
    // itself is private, so external callers cannot bypass this admission limit.
    public StatusActorSubmission TrySubmitNormal(
        Action action,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(action);
        Action? executeInline;
        StatusActorSubmission submission;
        lock (gate)
        {
            if (normalAdmissionStopped)
                return new(StatusActorAdmission.Closed, null);
            submission = actor.TryPrepareSubmission(
                action, cancellationToken, reservedPendingSlots: 1, out executeInline);
        }

        executeInline?.Invoke();
        return submission;
    }

    public void StopNormalAdmission()
    {
        lock (gate)
            normalAdmissionStopped = true;
    }

    // Call after normal admission stops. A Busy result is an invariant failure
    // while accepted normal receipts settle; it is not permission to dispose a
    // view model on the caller thread or to remove its backing files.
    public StatusActorSubmission TrySubmitTeardown(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (actor.IsActorThread)
            throw new InvalidOperationException("Teardown must be submitted outside the actor turn.");
        lock (gate)
        {
            if (!normalAdmissionStopped)
                throw new InvalidOperationException("Stop normal admission before submitting teardown.");
            if (teardownAccepted)
                return new(StatusActorAdmission.Closed, null);

            var submission = actor.TrySubmit(action);
            if (submission.Admission == StatusActorAdmission.Accepted)
                teardownAccepted = true;
            return submission;
        }
    }

    // Closing holds queued, unclaimed work. Await Completion outside the actor
    // before interpreting closure as quiescence or releasing VM-owned resources.
    public Task CloseAdmission()
    {
        if (actor.IsActorThread)
            throw new InvalidOperationException("Close admission outside the actor turn.");
        lock (gate)
        {
            normalAdmissionStopped = true;
            return actor.CloseAdmission();
        }
    }

    public Task Completion => actor.Completion;
}
