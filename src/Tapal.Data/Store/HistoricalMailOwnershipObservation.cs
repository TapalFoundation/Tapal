namespace Tapal.Data.Store;

public enum HistoricalMailOwnershipStatus
{
    Complete,
    Partial,
    Unavailable,
    UnsupportedHistory
}

[Flags]
public enum HistoricalMailOwnershipIssue
{
    None = 0,
    MissingFolder = 1,
    ForeignFolder = 2,
    MissingLabel = 4,
    ForeignLabel = 8,
    MissingMessage = 16,
    MissingAccount = 32,
    OversizedIdentity = 64
}

public enum HistoricalMailOwnershipLinkKind { Folder, Label }

/// <summary>One retained association. Null identities are unavailable or oversized, never inferred.</summary>
public sealed record HistoricalMailOwnershipFact(
    HistoricalMailOwnershipLinkKind LinkKind,
    HistoricalMailOwnershipIssue Issues,
    string? MessageId,
    string? FolderId,
    string? LabelId,
    string? MessageAccountId,
    string? ContainerAccountId);

/// <summary>
/// Physical-row cursors are exploratory only; pages are not one cross-call
/// snapshot. Null starts before every signed SQLite rowid, including zero.
/// </summary>
public sealed record HistoricalMailOwnershipCursor(long? AfterMessageRowId = null,
    long? AfterLabelLinkRowId = null);

/// <summary>
/// Counts are lower bounds, saturated at 65; null means unavailable.
/// Unassigned includes links with no existing, safely requestable account ID.
/// </summary>
public sealed record HistoricalMailOwnershipObservation(
    string AccountId,
    DateTimeOffset ObservedAtUtc,
    HistoricalMailOwnershipStatus Status,
    bool? AccountExists,
    int? FolderLinkCount,
    int? LabelLinkCount,
    int? UnassignedLinkCount,
    IReadOnlyList<HistoricalMailOwnershipFact> Facts,
    bool HasMore,
    HistoricalMailOwnershipCursor? NextCursor);

public interface IHistoricalMailOwnershipObserver
{
    Task<HistoricalMailOwnershipObservation> ObserveHistoricalMailOwnershipAsync(
        string accountId,
        HistoricalMailOwnershipCursor? cursor,
        CancellationToken cancellationToken);
}
