using Tapal.Core.Domain;

namespace Tapal.Providers.Gmail;

public sealed record GmailAccountSettings(
    string AccountId,
    string DisplayName,
    string EmailAddress,
    string CredentialSecretName,
    int MaxMessagesPerLabel = 250,
    string? SearchQuery = null);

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
    IReadOnlyList<string> LabelIds);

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
