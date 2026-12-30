namespace Tapal.Core.Domain;

/// <summary>
/// One bounded, payload-free observation of the original queued operation ID.
/// Missing after a queue attempt is uncertain; it does not authorize reinsertion.
/// </summary>
public enum ExactQueuedOperationState
{
    Missing,
    Exact,
    Mismatch,
    Unavailable
}

/// <summary>
/// Status and attempt metadata are returned only for an exact immutable identity.
/// No queued request payload or diagnostic is disclosed by this observation.
/// </summary>
public sealed record ExactQueuedOperationObservation(
    ExactQueuedOperationState State,
    string? QueueStatus = null,
    int AttemptCount = 0,
    DateTimeOffset? LastAttemptAt = null,
    bool HasLease = false);

/// <summary>
/// Result of the scheduled-only insert admission. NotInserted can mean the
/// deadline guard failed at insertion or the original ID already existed;
/// neither result authorizes another queue attempt after phase advancement.
/// </summary>
public enum ScheduledSendAdmissionState
{
    Inserted,
    DeadlineNotSafelyFuture,
    NotInserted
}
