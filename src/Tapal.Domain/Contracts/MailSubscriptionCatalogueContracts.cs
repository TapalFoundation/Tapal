// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Tapal.Core.Domain;

namespace Tapal.Core.Contracts;

/// <summary>Fresh original read version. Persisting these values grants no later action.</summary>
public sealed record MailSubscriptionEntryVersion(string DatabaseEpoch, string EntryId, long Revision);

/// <summary>A user tracking choice; source fields describe its historical local observation.</summary>
/// <remarks>This is not confirmation of subscription, unsubscribe, provider blocking or mute.</remarks>
public sealed record MailSubscriptionEntry(
    string Id, string AccountId, string AccountIncarnationId, string ListId,
    string SourceDatabaseEpoch, string SourceMessageId, string SourceMessageIncarnation,
    string SourceFolderId, DateTimeOffset SavedAtUtc, DateTimeOffset ObservedAtUtc, long Revision)
{
    public MailSubscriptionUserMark? UserMark { get; init; }
    public MailSubscriptionTrackingState UserTrackingState => UserMark?.State ?? MailSubscriptionTrackingState.NeedsReview;
}

// Explicit user tracking, not provider/rule confirmation or permission.
public enum MailSubscriptionTrackingState { NeedsReview = 0, Active = 1, Unsubscribed = 2, Blocked = 3, Muted = 4 }
public sealed record MailSubscriptionUserMark(MailSubscriptionTrackingState State, DateTimeOffset MarkedAtUtc,
    string AccountId, string DatabaseEpoch);
public sealed record MailSubscriptionUserMarkRequest(MailSubscriptionEntryVersion Expected,
    MailSubscriptionTrackingState? State);

public sealed record MailSubscriptionEntrySnapshot(
    MailSubscriptionEntryVersion Version, MailSubscriptionEntry Entry, bool AccountCurrent)
{
    // Fresh user tracking may concern an archived/imported row. Source/account
    // availability is separate and never decides this annotation's provenance.
    public bool UserMarkIsCurrent => Entry.UserMark is { } mark &&
        string.Equals(mark.AccountId, Entry.AccountId, StringComparison.Ordinal) &&
        string.Equals(mark.DatabaseEpoch, Version.DatabaseEpoch, StringComparison.Ordinal);
    // Observation only. The original source must be checked again at navigation.
    public bool SourceOriginMatchesCurrentDatabase =>
        string.Equals(Version.DatabaseEpoch, Entry.SourceDatabaseEpoch, StringComparison.Ordinal);
}

/// <summary>Null/null means this profile's saved catalogue; otherwise both exact fields are required.</summary>
public sealed record MailSubscriptionCatalogueQuery(string? AccountId = null, string? AccountIncarnationId = null)
{
    public MailSubscriptionTrackingState? UserTrackingStateFilter { get; init; }
    // Observation only. A matching view requires exact account/incarnation,
    // this expected epoch and ALL states; it is never an action capability.
    public string? MatchingListId { get; init; }
    public string? ExpectedDatabaseEpoch { get; init; }
}

public enum MailSubscriptionCatalogueDisposition { CompleteSnapshot, OriginalChanged }

/// <summary>Whole-cohort observations, never a merged state or permission.</summary>
public sealed record MailSubscriptionMatchingChoicesSummary(
    string AccountId, string AccountIncarnationId, string ListId, DateTimeOffset ObservedAtUtc,
    long Total, bool HasDifferentTrackingChoices, bool HasMixedUserMarkProvenance);

/// <summary>Count and rows share one original SQL snapshot, including an empty catalogue.</summary>
/// <remarks>Page/MatchingChoices are meaningful only for CompleteSnapshot.</remarks>
public sealed record MailSubscriptionCatalogueObservation(
    string DatabaseEpoch, PageResult<MailSubscriptionEntrySnapshot> Page)
{
    public MailSubscriptionCatalogueDisposition Disposition { get; init; }
    public MailSubscriptionMatchingChoicesSummary? MatchingChoices { get; init; }
}

/// <summary>Explicit user tracking intent. The store freshly checks this same source and List-ID.</summary>
public sealed record KeepMailSubscriptionRequest(
    string ExpectedDatabaseEpoch, MailSourceLifetimeClaim Source, string ObservedListId);

public enum MailSubscriptionMutationDisposition
{
    Acknowledged,
    AlreadyTracked,
    OriginalChanged,
    SourceUnavailable,
    AlreadyCurrent,
    MatchingChoicesRequireReview
}

public sealed record MailSubscriptionMutationResult(
    MailSubscriptionMutationDisposition Disposition,
    MailSubscriptionEntrySnapshot? Entry = null,
    MailSubscriptionEntryVersion? RemovedVersion = null)
{
    // A bounded read scope, not an elected winning row or a mutation grant.
    public MailSubscriptionCatalogueQuery? MatchingChoicesQuery { get; init; }
}

public enum MailSubscriptionSourceDisposition { Unavailable, Available }

/// <summary>A point-in-time source observation, never a navigation or provider capability.</summary>
public sealed record MailSubscriptionSourceObservation(
    MailSubscriptionSourceDisposition Disposition,
    MailSubscriptionEntryVersion Version, MailSourceLifetimeClaim? Source);

public sealed class MailSubscriptionAcknowledgedCleanupException(
    MailSubscriptionMutationResult acknowledged, Exception cleanup)
    : IOException("The saved-list change was committed, but storage cleanup needs attention. Refresh before another change.", cleanup)
{
    public MailSubscriptionMutationResult Acknowledged { get; } = acknowledged;
}

public sealed class MailSubscriptionCommitUncertainException(Exception failure)
    : IOException("Tapal could not confirm the saved-list change. Refresh before trying the same change again.", failure)
{ }

/// <summary>Mail-domain data on the same original encrypted mailbox owner, with no extra key or document.</summary>
public interface IMailSubscriptionCatalogueStore
{
    Task<MailSubscriptionCatalogueObservation> ReadMailSubscriptionsAsync(
        MailSubscriptionCatalogueQuery query, PageRequest page, CancellationToken cancellationToken);
    /// <summary>One whole verified local relation and folder page; never provider totals or action authority.</summary>
    Task<MailSubscriptionLocalMetricsObservation> ReadMailSubscriptionLocalMetricsAsync(
        MailSubscriptionEntryVersion expected, PageRequest folderPage, CancellationToken cancellationToken);
    Task<MailSubscriptionMutationResult> KeepMailSubscriptionAsync(
        KeepMailSubscriptionRequest request, CancellationToken cancellationToken);
    Task<MailSubscriptionMutationResult> SetMailSubscriptionUserMarkAsync(
        MailSubscriptionUserMarkRequest request, CancellationToken cancellationToken);
    Task<MailSubscriptionMutationResult> ForgetMailSubscriptionAsync(
        MailSubscriptionEntryVersion expected, CancellationToken cancellationToken);
    Task<MailSubscriptionSourceObservation> ObserveMailSubscriptionSourceAsync(
        MailSubscriptionEntryVersion expected, CancellationToken cancellationToken);
}

public static class MailSubscriptionCatalogueLimits
{
    public const int MaximumPageSize = 100;
    // The original positive MIME List-ID proof already enforces this limit.
    // This declaration bounds inert input/materialization; it is not another parser.
    public const int MaximumListIdCharacters = ObservedMailingListIdentity.MaximumCharacters;
    public const int MaximumListIdEncodedBytes = 4 * MaximumListIdCharacters;
}

// Live read projections only. Nothing here is persisted or a message/action capability.
public enum MailSubscriptionLocalMetricsDisposition
{ CompleteLocalSnapshot, OriginalChanged, AccountScopeUnavailable, HistoricalScope, ListIdentityUnavailable }

public sealed record MailSubscriptionLocalMetrics(
    bool AccountEnabled, long Total, long Read, long Unread, long UnknownReadState,
    long KnownDate, long UnknownDate, DateTimeOffset? OldestKnownReceivedAt,
    DateTimeOffset? NewestKnownReceivedAt, long Received30Days, long Received90Days,
    long FutureDate, long UnresolvedFolderMessages,
    long SavedAccountMessages, long AccountSelectedEvidenceMessages, long AccountUnknownListEvidenceMessages)
{
    public long KnownReadState => checked(Read + Unread);
    public double? ReadRatio => KnownReadState == 0 ? null : (double)Read / KnownReadState;
}

public sealed record MailSubscriptionFolderMetrics(string FolderId, string? DisplayName, bool NameElided,
    long Total, long Read, long Unread, long UnknownReadState);

public sealed record MailSubscriptionLocalMetricsObservation(
    MailSubscriptionLocalMetricsDisposition Disposition, MailSubscriptionEntryVersion Version,
    DateTimeOffset ObservedAtUtc, MailSubscriptionLocalMetrics? Metrics = null,
    PageResult<MailSubscriptionFolderMetrics>? Folders = null);

public static class MailSubscriptionLocalMetricsLimits
{
    public const int MaximumFolderPageSize = 50;
    public const int MaximumFolderLabelScalars = 256;
    public const int MaximumFolderLabelCharacters = 2 * MaximumFolderLabelScalars;
    // Full native name bytes are admitted before STRICT decoding. Oversized
    // names remain unavailable metadata; they are never sliced as SQLite TEXT.
    public const int MaximumFolderNameEncodedBytes = 2048;
    public const int MaximumFolderNameSourceCharacters = MaximumFolderNameEncodedBytes;
    // Semantic output/overlap allowance, not a CLR/native heap or query-time theorem.
    // Includes sentinel, returned/read lists, bounded native-to-managed text overlap,
    // one original entry read, fixed aggregates/controls and conservative references.
    public static long MaximumRetainedProjectionAllowanceBytes => checked(
        // Native/managed raw byte overlap, full strict source name, elided label,
        // exact ID, presentation strings, original entry and fixed controls.
        2L * (MaximumFolderPageSize + 1) *
            (MailSubscriptionCatalogueStorageFormat.MaximumSourceFolderIdEncodedBytes + MaximumFolderNameEncodedBytes)
        + 2L * (MaximumFolderPageSize + 1) *
            (MailSubscriptionCatalogueStorageFormat.MaximumSourceFolderIdCharacters + MaximumFolderNameSourceCharacters + MaximumFolderLabelCharacters)
        + 2L * MaximumFolderPageSize * (MaximumFolderLabelCharacters + 256)
        + 4L * (5 * 128 + 3 * 4000 + 1012 + 16384 + 3 * 132)
        + 64L * 1024 + 2048L * IntPtr.Size);
}
