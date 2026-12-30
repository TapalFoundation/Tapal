using Tapal.Core.Domain;

namespace Tapal.Ai;

public enum AiConnectorKind
{
    LocalRules,
    LocalLlm,
    CloudLlm
}

public enum AiWorkflowKind
{
    SummarizeInbox,
    PrepareReply,
    DraftReply,
    TriageInbox,
    CleanNewsletters,
    ExtractTasks,
    MeetingPrep,
    FollowUpReminders,
    DetectVip,
    InboxZeroCoach
}

public enum AiActionDisposition
{
    SuggestOnly,
    RequiresApproval
}

public sealed record AiAnalysisOptions(
    bool IsEnabled,
    bool UseLocalEmbeddings,
    bool AllowCloudConnectors,
    int Limit = 25)
{
    public static AiAnalysisOptions LocalOnly { get; } =
        new(IsEnabled: true, UseLocalEmbeddings: false, AllowCloudConnectors: false);
}

public sealed record AiConnectorDescriptor(
    AiConnectorKind Kind,
    string Name,
    bool SendsMailContentOffDevice,
    bool IsEnabled);

public sealed record AiThreadSummary(
    string ThreadId,
    string Subject,
    string Summary,
    IReadOnlyList<string> KeyPoints,
    IReadOnlyList<string> MessageIds);

public sealed record AiAccountDigest(
    int MessageCount,
    int UnreadCount,
    int FlaggedCount,
    int NeedsReplyCount,
    int NewsletterCount,
    int MeetingCount,
    string Summary);

public sealed record AiSourceMessage(
    string MessageId,
    string Subject,
    string Sender,
    string Preview);

public sealed record AiPriorityInboxItem(
    MailMessageSummary Message,
    int Score,
    string Reason)
{
    public int ConfidencePercent { get; init; } = 50;

    public string SuggestedAction { get; init; } = "Review message";

    public IReadOnlyList<AiSourceMessage> SourceMessages { get; init; } = [];
}

public sealed record AiFollowUpSuggestion(
    string MessageId,
    string Subject,
    string Contact,
    DateTimeOffset SuggestedFor,
    string Reason);

public sealed record AiUnsubscribeSuggestion(
    string MessageId,
    string Subject,
    string Sender,
    string Reason);

public sealed record AiMeetingExtraction(
    string SourceMessageId,
    string Subject,
    DateTimeOffset? SuggestedStart,
    IReadOnlyList<string> Participants,
    string Reason);

public sealed record AiEmbeddingIndexSummary(
    bool IsEnabled,
    int IndexedMessageCount,
    int Dimensions,
    string Status);

public sealed record AiSemanticSearchRequest(
    string Query,
    int Limit = 10,
    bool RebuildIndex = true);

public sealed record AiSemanticSearchHit(
    MailMessageSummary Message,
    double Score,
    string Reason);

public sealed record AiSemanticSearchResult(
    string Query,
    string IndexStatus,
    string PrivacyNote,
    IReadOnlyList<AiSemanticSearchHit> Hits)
{
    public bool IsEnabled { get; init; } = true;
}

public sealed record AiMailboxOverview(
    AiConnectorDescriptor Connector,
    AiAnalysisOptions Options,
    AiAccountDigest Digest,
    AiThreadSummary? FeaturedThread,
    IReadOnlyList<AiPriorityInboxItem> PriorityInbox,
    IReadOnlyList<AiFollowUpSuggestion> FollowUps,
    IReadOnlyList<AiUnsubscribeSuggestion> UnsubscribeSuggestions,
    IReadOnlyList<AiMeetingExtraction> MeetingExtractions,
    AiEmbeddingIndexSummary EmbeddingIndex);

public sealed record AiWorkflowRequest(
    AiWorkflowKind Kind,
    string? MessageId = null,
    int Limit = 25,
    string? ExpectedAccountId = null)
{
    // Optional provenance for actual verified App reply workflows. Existing
    // mailbox/MCP callers preserve their established constructor contract.
    public string? ExpectedMessageLocalIncarnationToken { get; init; }
}

public enum AiCalendarContextStatus { Complete, Unavailable, NeedsReview }

/// <summary>Calendar provenance is separate from mail IDs and never grants an occurrence mutation.</summary>
public sealed record AiCalendarOccurrenceSource(
    string OccurrenceKey, string MasterEventId, string SourceEventId, string? SourceAccountId,
    DateTimeOffset StartsAt, DateTimeOffset EndsAt);

public sealed record AiCalendarContext(
    AiCalendarContextStatus Status, DateTimeOffset RangeStart, DateTimeOffset RangeEnd,
    string ContextTimeZoneId, int? TotalOccurrences,
    IReadOnlyList<AiCalendarOccurrenceSource> PresentedOccurrences)
{
    public string? SourceStatus { get; init; }
    public string? SourceFailure { get; init; }
    public string? ExpansionStatus { get; init; }
    public IReadOnlyList<string> ObservationCodes { get; init; } = [];
    public int ObservationCount { get; init; }
}

public sealed record AiWorkflowResult(
    AiWorkflowKind Kind,
    AiActionDisposition Disposition,
    string Title,
    string Summary,
    IReadOnlyList<string> Suggestions,
    IReadOnlyList<string> SourceMessageIds)
{
    public bool IsEnabled { get; init; } = true;

    public int ConfidencePercent { get; init; } = 50;

    public string Explanation { get; init; } = "Generated from local mailbox signals.";

    public string SuggestedAction { get; init; } = "Review suggestions";

    public IReadOnlyList<AiSourceMessage> SourceMessages { get; init; } = [];

    public AiCalendarContext? CalendarContext { get; init; }
}

public sealed record AiTextGenerationRequest(
    string Purpose,
    IReadOnlyList<MailMessageSummary> Messages,
    string? ExtraInstruction);

public sealed record AiTextGenerationResult(
    string Summary,
    IReadOnlyList<string> KeyPoints);
