using Tapal.Core.Domain;
using Tapal.Core.Contracts;

namespace Tapal.Providers.Gmail;

public sealed record GmailAccountSettings(
    string AccountId,
    string DisplayName,
    string EmailAddress,
    string CredentialSecretName,
    int MaxMessagesPerLabel = 250,
    string? SearchQuery = null)
{
    public string? AccountIncarnationId { get; init; }
    public MailSpecialFolderViewPolicy? InitialSpecialFolderPolicy { get; init; }
    public bool? InitialSpecialFolderBaselineNewInstall { get; init; }
    public GoogleOAuthPrincipal? GooglePrincipal { get; init; }
    public string? WriterGeneration { get; init; }
}

public sealed record GmailSyncOptions(
    bool DownloadBodies,
    int BodyDownloadLimitPerLabel);

public sealed record GmailLabel(
    string Id,
    string Name,
    string Type,
    string? Color);

public sealed record GmailMessageSummary(
    string Id,
    string ThreadId,
    IReadOnlyList<string> LabelIds,
    string From,
    IReadOnlyList<string> To,
    IReadOnlyList<string> Cc,
    string Subject,
    string Snippet,
    DateTimeOffset Date,
    bool IsUnread,
    bool IsStarred,
    bool HasAttachments);

/// <summary>
/// One bounded Gmail messages.list page. Null continuation means an injected
/// client did not establish page coverage; it must not be treated as complete.
/// </summary>
public sealed record GmailMessageSummaryWindow(
    IReadOnlyList<GmailMessageSummary> Summaries,
    bool? HasContinuation);

/// <summary>
/// One bounded messages.list page with its opaque continuation and the JSON bytes
/// read for the list and metadata responses. A terminal page is an observation
/// of this traversal, not a durable mailbox snapshot or exact provider total.
/// </summary>
public sealed record GmailMessageSummaryPage(
    IReadOnlyList<GmailMessageSummary> Summaries,
    string? NextPageToken,
    int JsonBytes);

public sealed record GmailAttachment(
    string Id,
    string FileName,
    string ContentType,
    byte[] Content);

public sealed record GmailMessage(
    GmailMessageSummary Summary,
    string PlainTextBody,
    string? HtmlBody,
    byte[] RawMime,
    IReadOnlyList<MimePart> Parts,
    IReadOnlyList<GmailAttachment> Attachments);

public sealed record GmailMessageState(
    bool Exists,
    IReadOnlyList<string> LabelIds)
{
    // Descriptive positive observation from the original bounded state reader.
    // Historical constructors/defaults do not manufacture this observation.
    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasPositiveReadObservation { get; init; }
}

public sealed record GmailDraftRequest(
    string From,
    IReadOnlyList<string> To,
    IReadOnlyList<string> Cc,
    IReadOnlyList<string> Bcc,
    string Subject,
    string PlainTextBody,
    string? HtmlBody,
    IReadOnlyList<GmailAttachment> Attachments,
    string? ClientOperationId = null);

public sealed record GmailSendResult(
    bool Sent,
    string ProviderMessageId,
    DateTimeOffset CompletedAt,
    string? ErrorMessage = null);

public sealed record GmailLabelMutation(
    string MessageId,
    IReadOnlyList<string> AddLabelIds,
    IReadOnlyList<string> RemoveLabelIds);

public sealed record GmailDeleteOperation(
    string MessageId,
    bool Permanent);

public sealed class GmailRateLimitException : Exception
{
    public GmailRateLimitException(TimeSpan? retryAfter, string? message = null)
        : base(BuildMessage(retryAfter, message))
    {
        RetryAfter = retryAfter;
    }

    public TimeSpan? RetryAfter { get; }

    private static string BuildMessage(TimeSpan? retryAfter, string? message)
    {
        var detail = string.IsNullOrWhiteSpace(message)
            ? "Gmail API rate limit exceeded."
            : message;
        return retryAfter is null
            ? $"{detail} Retry later."
            : $"{detail} Retry after {Math.Ceiling(retryAfter.Value.TotalSeconds)} second(s).";
    }
}
