namespace Tapal.Core.Domain;

/// <summary>
/// Metadata-only queue observation. It cannot be used for provider replay or
/// compared with an original recovery payload.
/// </summary>
public sealed record QueuedMailOperationSummary(
    string Id,
    MessageOperationKind Kind,
    string AccountId,
    string? MessageId,
    DateTimeOffset CreatedAt,
    int AttemptCount,
    DateTimeOffset? LastAttemptAt,
    string? LastError,
    DateTimeOffset? AvailableAt,
    DateTimeOffset? ReplayLeaseExpiresAt,
    bool RequiresReview,
    bool HasConflict,
    bool IsPaused,
    bool IsAwaitingUndoWindow,
    string? UndoPresentationGeneration,
    string QueueStatus,
    bool OutboundPayloadWithinReplayBudget,
    bool IdentityAvailable,
    bool ErrorWasTruncated)
{
    /// <summary>Monotonic cycle identity for a review-required queue row; zero cannot authorize retry.</summary>
    public long ReviewGeneration { get; init; }

    public static QueuedMailOperationSummary FromOperation(QueuedMailOperation operation) => new(
        operation.Id, operation.Kind, operation.AccountId, operation.MessageId,
        operation.CreatedAt, operation.AttemptCount, operation.LastAttemptAt,
        operation.LastError, operation.AvailableAt, operation.ReplayLeaseExpiresAt,
        operation.RequiresReview, operation.HasConflict, operation.IsPaused,
        operation.IsAwaitingUndoWindow, operation.UndoPresentationGeneration,
        operation.QueueStatus, true, true, false);
}

public sealed record HeldSendSummaryPage(
    IReadOnlyList<QueuedMailOperationSummary> Items,
    long? NextRowId);

public sealed record QueuedOperationSummaryPage(
    IReadOnlyList<QueuedMailOperationSummary> Items,
    long? NextRowId);
