namespace Tapal.App.ViewModels;

internal enum FilesPageProducerAdmission { Closed, CapacityHeld, Accepted }

internal readonly record struct FilesPageProducerStart(
    FilesPageProducerAdmission Admission, Task? Producer);

/// <summary>
/// Files-only admission and lifetime owner. An accepted body must await its
/// actual store read and every accepted actor-publication receipt before it
/// returns. The ViewModel must await CloseAsync before releasing either.
/// Search, Load More and initial Files reads use the actor coordinator.
/// </summary>
internal sealed class FilesPageProducerCoordinator
{
    private const int DefaultMaximumActiveFlights = 4;
    private const int AbsoluteMaximumActiveFlights = 8;

    internal sealed class Flight(FilesPageProducerCoordinator owner, long id)
    {
        internal long Id { get; } = id;
        internal CancellationToken Token => Cancellation.Token;
        internal bool IsCurrent => owner.IsCurrent(this);
        internal CancellationTokenSource Cancellation { get; } = new();
        internal TaskCompletionSource<bool> Retirement { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<bool>? CancellationSettlement { get; set; }
        internal bool ProducerCompleted { get; set; }
    }

    private readonly object gate = new();
    private readonly HashSet<Flight> active = [];
    private readonly int maximumActiveFlights;
    private Flight? current;
    private Task? closeTask;
    private long nextId;
    private bool closed;

    internal FilesPageProducerCoordinator(int maximumActiveFlights = DefaultMaximumActiveFlights)
    {
        if (maximumActiveFlights is < 1 or > AbsoluteMaximumActiveFlights)
            throw new ArgumentOutOfRangeException(nameof(maximumActiveFlights));
        this.maximumActiveFlights = maximumActiveFlights;
    }

    /// <summary>
    /// Registers a flight before running any caller code or cancel callback.
    /// A full active set refuses work without allocating a new flight; it
    /// revokes/cancels the old current flight because the new user intent has
    /// superseded it. Closed and capacity-held are distinct for truthful UI
    /// feedback. Accepted Producer is the actual body Task; CloseAsync also
    /// retains its retirement and cancellation callbacks.
    /// </summary>
    internal FilesPageProducerStart TryStartLatest(Func<Flight, Task> body)
    {
        ArgumentNullException.ThrowIfNull(body);
        Flight? flight = null;
        FilesPageProducerAdmission admission;
        (Flight Flight, TaskCompletionSource<bool> Settlement)? priorCancellation;
        lock (gate)
        {
            if (closed) return new(FilesPageProducerAdmission.Closed, null);
            var prior = current;
            if (active.Count >= maximumActiveFlights)
            {
                // A refused newer intent still revokes the old publisher.
                // Do not start a query, allocate a flight, or evict a tracked
                // body whose cancellation may take time to settle.
                current = null;
                admission = FilesPageProducerAdmission.CapacityHeld;
            }
            else
            {
                flight = new Flight(this, checked(++nextId));
                active.Add(flight);
                current = flight;
                admission = FilesPageProducerAdmission.Accepted;
            }
            priorCancellation = ReserveCancellationUnderGate(prior);
        }

        // Cancellation may synchronously reenter and attempt admission. The
        // accepted flight, if any, was already registered. A capacity refusal
        // has no body and leaves its older flight non-current.
        if (priorCancellation is { } reservation)
            _ = RunCancellationAsync(reservation.Flight, reservation.Settlement);
        return flight is null
            ? new(admission, null)
            : new(admission, RunCoreAsync(flight, body));
    }

    /// <summary>
    /// A query edit can supersede the current publisher without starting a
    /// replacement read. The retired producer remains joined by CloseAsync.
    /// </summary>
    internal void RevokeCurrent()
    {
        (Flight Flight, TaskCompletionSource<bool> Settlement)? cancellation;
        lock (gate)
        {
            var prior = current;
            current = null;
            cancellation = ReserveCancellationUnderGate(prior);
        }
        if (cancellation is { } reservation)
            _ = RunCancellationAsync(reservation.Flight, reservation.Settlement);
    }

    /// <summary>
    /// Revoke only the exact retained flight. A privacy-policy invalidation
    /// must not cancel a newer explicit user request admitted after it read
    /// the older automatic flight's reference.
    /// </summary>
    internal void RevokeCurrentIf(Flight expected)
    {
        ArgumentNullException.ThrowIfNull(expected);
        (Flight Flight, TaskCompletionSource<bool> Settlement)? cancellation;
        lock (gate)
        {
            if (!ReferenceEquals(current, expected)) return;
            current = null;
            cancellation = ReserveCancellationUnderGate(expected);
        }
        if (cancellation is { } reservation)
            _ = RunCancellationAsync(reservation.Flight, reservation.Settlement);
    }

    private bool IsCurrent(Flight flight)
    {
        lock (gate)
            return !closed && ReferenceEquals(current, flight) &&
                !flight.ProducerCompleted && flight.CancellationSettlement is null;
    }

    private (Flight Flight, TaskCompletionSource<bool> Settlement)? ReserveCancellationUnderGate(
        Flight? flight)
    {
        if (flight is null || flight.ProducerCompleted || flight.CancellationSettlement is not null)
            return null;
        var settlement = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        flight.CancellationSettlement = settlement;
        return (flight, settlement);
    }

    private static async Task RunCancellationAsync(
        Flight flight, TaskCompletionSource<bool> settlement)
    {
        try
        {
            await flight.Cancellation.CancelAsync().ConfigureAwait(false);
            settlement.TrySetResult(true);
        }
        catch (Exception error)
        {
            settlement.TrySetException(error);
            _ = settlement.Task.Exception;
        }
    }

    private async Task RunCoreAsync(Flight flight, Func<Flight, Task> body)
    {
        Exception? producerError = null;
        try
        {
            if (!flight.IsCurrent) return;
            await body(flight).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            producerError = error;
            throw;
        }
        finally
        {
            Task cancellation;
            lock (gate)
            {
                flight.ProducerCompleted = true;
                if (ReferenceEquals(current, flight)) current = null;
                cancellation = flight.CancellationSettlement?.Task ?? Task.CompletedTask;
            }
            // A cancellation callback may await this returned producer Task.
            // Retire it separately, then signal the close join; never await
            // callback settlement from this producer's own finally block.
            _ = RetireAsync(flight, cancellation, producerError);
        }
    }

    private async Task RetireAsync(Flight flight, Task cancellation, Exception? producerError)
    {
        Exception? error = producerError;
        try { await cancellation.ConfigureAwait(false); }
        catch (Exception fault)
        {
            error = error is null ? fault : new AggregateException(error, fault);
        }
        try { flight.Cancellation.Dispose(); }
        catch (Exception fault)
        {
            error = error is null ? fault : new AggregateException(error, fault);
        }
        lock (gate)
        {
            active.Remove(flight);
            if (error is null) flight.Retirement.TrySetResult(true);
            else
            {
                flight.Retirement.TrySetException(error);
                _ = flight.Retirement.Task.Exception;
            }
        }
    }

    /// <summary>
    /// Close admission before cancellation callbacks, then join every flight
    /// registered at closure. Await outside a live or headless actor turn.
    /// The method is idempotent and retains the same close outcome.
    /// </summary>
    internal Task CloseAsync()
    {
        List<(Flight Flight, TaskCompletionSource<bool> Settlement)> cancellations = [];
        Task join;
        lock (gate)
        {
            if (closeTask is not null) return closeTask;
            closed = true;
            foreach (var flight in active)
            {
                var reservation = ReserveCancellationUnderGate(flight);
                if (reservation is { } item) cancellations.Add(item);
            }
            closeTask = Task.WhenAll(active.Select(flight => flight.Retirement.Task));
            join = closeTask;
        }
        foreach (var (flight, settlement) in cancellations)
            _ = RunCancellationAsync(flight, settlement);
        return join;
    }
}
