using Tapal.Core.Domain;

namespace Tapal.Providers.Graph;

public sealed record GraphAccountSettings(
    string AccountId,
    string DisplayName,
    string EmailAddress,
    string CredentialSecretName,
    int MaxMessagesPerFolder = 250,
    string? ContactFolderId = null);

public sealed record GraphSyncOptions(
    bool DownloadBodies,
    int BodyDownloadLimitPerFolder);

public sealed record GraphMessageQuery(
    string? Filter,
    string? Search);

public sealed record GraphMailFolder(
    string Id,
    string DisplayName,
    WellKnownFolder Kind,
    long TotalCount,
    long UnreadCount,
    string? ParentFolderId);

public sealed record GraphCategory(
    string Id,
    string DisplayName,
    string? Color);

public sealed record GraphMessageSummary(
    string Id,
    string FolderId,
    string? ConversationId,
    string From,
    IReadOnlyList<string> To,
    IReadOnlyList<string> Cc,
    string Subject,
    string BodyPreview,
    DateTimeOffset Date,
    bool IsRead,
    bool IsFlagged,
    bool HasAttachments,
    IReadOnlyList<string> CategoryIds);

public sealed record GraphAttachment(
    string Id,
    string FileName,
    string ContentType,
    byte[] Content);

public sealed record GraphMessage(
    GraphMessageSummary Summary,
    string PlainTextBody,
    string? HtmlBody,
    byte[] RawMime,
    IReadOnlyList<MimePart> Parts,
    IReadOnlyList<GraphAttachment> Attachments);

public sealed record GraphMessageState(
    bool Exists,
    string? FolderId,
    bool IsRead,
    bool IsFlagged,
    IReadOnlyList<string> CategoryIds);

public sealed record GraphDraftRequest(
    string From,
    IReadOnlyList<string> To,
    IReadOnlyList<string> Cc,
    IReadOnlyList<string> Bcc,
    string Subject,
    string PlainTextBody,
    string? HtmlBody,
    IReadOnlyList<GraphAttachment> Attachments,
    string? ClientOperationId = null);

public sealed record GraphSendResult(
    bool Sent,
    string ProviderMessageId,
    DateTimeOffset CompletedAt,
    string? ErrorMessage = null);

public sealed record GraphMoveOperation(
    string MessageId,
    string DestinationFolderId);

public sealed record GraphDeleteOperation(
    string MessageId,
    bool Permanent);

public sealed record GraphReadOperation(
    string MessageId,
    bool IsRead);

public sealed record GraphFlagOperation(
    string MessageId,
    bool IsFlagged);

public sealed record GraphCategoryUpdateOperation(
    string MessageId,
    IReadOnlyList<string> Categories);

public sealed class GraphRateLimitException : Exception
{
    public GraphRateLimitException(TimeSpan? retryAfter, string? message = null)
        : base(BuildMessage(retryAfter, message))
    {
        RetryAfter = retryAfter;
    }

    public TimeSpan? RetryAfter { get; }

    private static string BuildMessage(TimeSpan? retryAfter, string? message)
    {
        var detail = string.IsNullOrWhiteSpace(message)
            ? "Microsoft Graph mail rate limit exceeded."
            : message;
        return retryAfter is null
            ? $"{detail} Retry later."
            : $"{detail} Retry after {Math.Ceiling(retryAfter.Value.TotalSeconds)} second(s).";
    }
}
