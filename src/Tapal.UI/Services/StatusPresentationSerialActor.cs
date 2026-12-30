namespace Tapal.App.Services;

// VM construction, source tickets and StatusText publication are not wired yet.
public enum StatusActorAdmission { Accepted, Busy, Closed, CanceledBeforeAdmission }

public enum StatusActorTurnOutcome { Completed, HeldBeforeClaim, HeldActorFault }

public sealed record StatusActorTurnReceipt(long Id, Task<StatusActorTurnOutcome> Settlement);

public readonly record struct StatusActorSubmission(
    StatusActorAdmission Admission, StatusActorTurnReceipt? Receipt);

internal sealed class StatusPresentationSerialActor
{
    private sealed class Turn(long id, Action action)
    {
        internal long Id { get; } = id;
        internal Action Action { get; } = action;
        internal TaskCompletionSource<StatusActorTurnOutcome> Settlement { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private readonly object gate = new();
    private readonly Queue<Turn> pending = new();
    private readonly TaskCompletionSource<bool> stopped =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Thread worker;
    private readonly int pendingCapacity;
    private bool closed;
    private long nextId;

    internal StatusPresentationSerialActor(int pendingCapacity)
    {
        if (pendingCapacity <= 0)
            throw new ArgumentOutOfRangeException(nameof(pendingCapacity));

        this.pendingCapacity = pendingCapacity;
        worker = new Thread(Run) { IsBackground = true, Name = "Tapal status actor" };
        worker.Start();
    }

    internal bool IsActorThread => ReferenceEquals(Thread.CurrentThread, worker);

    // Await only outside this actor. CloseAdmission itself never joins the worker.
    internal Task Completion => stopped.Task;

    // Cancellation is an admission condition only. Once accepted, the receipt
    // settles even if its caller stops awaiting it. Full capacity refuses work
    // immediately; there is no unbounded queue of waiting submitters.
    internal StatusActorSubmission TrySubmit(
        Action action,
        CancellationToken cancellationToken = default,
        int reservedPendingSlots = 0)
    {
        var submission = TryPrepareSubmission(
            action, cancellationToken, reservedPendingSlots, out var executeInline);
        executeInline?.Invoke();
        return submission;
    }

    // Claim an actor-inline turn under the admission gate, but let a caller
    // holding its own short gate run the claimed action after releasing it.
    // Closure may occur between claim and execution; that turn remains accepted.
    internal StatusActorSubmission TryPrepareSubmission(
        Action action,
        CancellationToken cancellationToken,
        int reservedPendingSlots,
        out Action? executeInline)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (reservedPendingSlots < 0 || reservedPendingSlots >= pendingCapacity)
            throw new ArgumentOutOfRangeException(nameof(reservedPendingSlots));
        executeInline = null;
        Turn turn;
        bool inline;
        lock (gate)
        {
            if (closed)
                return new(StatusActorAdmission.Closed, null);
            if (cancellationToken.IsCancellationRequested)
                return new(StatusActorAdmission.CanceledBeforeAdmission, null);

            inline = IsActorThread;
            if (!inline && pending.Count >= pendingCapacity - reservedPendingSlots)
                return new(StatusActorAdmission.Busy, null);

            turn = new Turn(checked(++nextId), action);
            if (!inline)
            {
                pending.Enqueue(turn);
                Monitor.Pulse(gate);
            }
        }

        // An actor-owned turn is claimed under the gate above, even though its
        // delegate starts after that gate is released. It never waits on its
        // own full queue. A queued turn has its identity and settlement source
        // before enqueue; the receipt wrapper is returned afterward.
        if (inline)
            executeInline = () => Execute(turn);
        return new(StatusActorAdmission.Accepted,
            new StatusActorTurnReceipt(turn.Id, turn.Settlement.Task));
    }

    // This closes admission, not execution. Only queued, unclaimed turns are
    // held. An actor-inline turn claimed in TrySubmit or a worker turn claimed
    // by dequeue may begin its delegate after this call returns. Await the
    // returned Completion outside this actor to establish quiescence. A future
    // VM owner must set/check presenter D before closing to prevent publication.
    internal Task CloseAdmission()
    {
        lock (gate)
        {
            if (closed) return stopped.Task;
            closed = true;
            while (pending.Count > 0)
                pending.Dequeue().Settlement.TrySetResult(StatusActorTurnOutcome.HeldBeforeClaim);
            Monitor.PulseAll(gate);
        }
        return stopped.Task;
    }

    private void Run()
    {
        try
        {
            while (true)
            {
                Turn turn;
                lock (gate)
                {
                    while (!closed && pending.Count == 0)
                        Monitor.Wait(gate);
                    if (pending.Count == 0)
                        break;
                    // Dequeue claims the turn before closure can hold it.
                    turn = pending.Dequeue();
                }
                Execute(turn);
            }
            stopped.TrySetResult(true);
        }
        catch (Exception error)
        {
            lock (gate)
            {
                closed = true;
                while (pending.Count > 0)
                    pending.Dequeue().Settlement.TrySetResult(StatusActorTurnOutcome.HeldActorFault);
                Monitor.PulseAll(gate);
            }
            stopped.TrySetException(error);
        }
    }

    private static void Execute(Turn turn)
    {
        try
        {
            turn.Action();
            turn.Settlement.TrySetResult(StatusActorTurnOutcome.Completed);
        }
        catch (Exception error)
        {
            // A faulted receipt does not assert whether a side effect committed.
            turn.Settlement.TrySetException(error);
        }
    }
}
