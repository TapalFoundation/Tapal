namespace Tapal.Core.Domain;

/// <summary>
/// One bounded, payload-free observation of the scheduled Send displayed for
/// cancellation. It is not authority by itself: the store rechecks every
/// field, current account custody and the deadline in its write transaction.
/// </summary>
public sealed record ScheduledSendCancellationSnapshot(
    string Id,
    string AccountId,
    string CreatedAtUtc,
    string OriginalAvailableAtUtc,
    string AvailableAtUtc,
    DateTimeOffset AvailableAt,
    QueueCreationIdentity CreationIdentity,
    string RowInstanceTokenHex,
    string PayloadSha256Hex);
