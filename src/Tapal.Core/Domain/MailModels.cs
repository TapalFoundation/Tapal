namespace Tapal.Core.Domain;

public enum MailProviderKind
{
    ImapSmtp,
    Gmail,
    MicrosoftGraph,
    AppleMailImport,
    ThunderbirdImport,
    Maildir,
    Pop3
}

public enum WellKnownFolder
{
    Inbox,
    Sent,
    Drafts,
    Trash,
    Junk,
    Archive,
    AllMail,
    Custom
}

public enum MessageOperationKind
{
    Send,
    SaveDraft,
    Move,
    Delete,
    Restore,
    Flag,
    Unflag,
    MarkRead,
    MarkUnread,
    Archive,
    ApplyLabel,
    RemoveLabel
}

public enum MailAuthenticationKind
{
    BasicPassword,
    AppPassword,
    OAuth2Bearer
}

public sealed class ProviderOperationRejectedException : InvalidOperationException
{
    public ProviderOperationRejectedException(string message)
        : base(message)
    {
    }
}

public sealed record MailAccount(
    string Id,
    string DisplayName,
    string PrimaryAddress,
    MailProviderKind ProviderKind,
    bool IsEnabled);

public sealed record MailIdentity(
    string Id,
    string AccountId,
    string EmailAddress,
    string DisplayName,
    string? SignatureHtml);

public sealed record MailFolder(
    string Id,
    string AccountId,
    string Name,
    WellKnownFolder Kind,
    string? ProviderPath,
    long TotalCount,
    long UnreadCount);

public sealed record MailLabel(
    string Id,
    string AccountId,
    string Name,
    string? Color,
    string? ProviderPath = null);

public sealed record MailThread(
    string Id,
    string AccountId,
    string Subject,
    DateTimeOffset LastMessageAt,
    int MessageCount);

public sealed record MailMessageSummary(
    string Id,
    string AccountId,
    string FolderId,
    string From,
    IReadOnlyList<string> To,
    IReadOnlyList<string> Cc,
    string Subject,
    string BodyPreview,
    DateTimeOffset Date,
    bool IsRead,
    bool IsFlagged,
    bool HasAttachments,
    string? ThreadId,
    string? ProviderMessageId = null);

public sealed record MailMessage(
    MailMessageSummary Summary,
    string PlainTextBody,
    string? HtmlBody,
    IReadOnlyList<MimePart> Parts,
    IReadOnlyList<AttachmentMetadata> Attachments,
    bool IsBodyTruncated);

public sealed record MimePart(
    string ContentType,
    string? FileName,
    long SizeBytes,
    string StorageKey);

public sealed record AttachmentMetadata(
    string Id,
    string FileName,
    string ContentType,
    long SizeBytes,
    string ContentHash,
    string StorageKey);

public sealed record AttachmentMemoryItem(
    AttachmentMetadata Attachment,
    string MessageId,
    string AccountId,
    string AccountDisplayName,
    string AccountAddress,
    bool IsAccountEnabled,
    string MessageSubject,
    string Sender,
    DateTimeOffset MessageDate,
    int MatchingContentCount,
    bool IsAvailableLocally);

public sealed record Contact(
    string Id,
    string DisplayName,
    IReadOnlyList<string> EmailAddresses,
    string? Organization = null,
    string? Notes = null,
    bool IsFavorite = false,
    string? ExternalUid = null,
    string? PhotoUri = null,
    string? SourceAccountId = null);

public sealed record ContactPhotoDownload(
    byte[] Bytes,
    string ContentType);

public sealed record CalendarEvent(
    string Id,
    string? ExternalUid,
    string Summary,
    DateTimeOffset StartsAt,
    DateTimeOffset EndsAt,
    string? Location,
    string? OrganizerEmail,
    IReadOnlyList<string> AttendeeEmails,
    string? RecurrenceRule = null,
    int? ReminderMinutesBefore = null,
    string? TimeZoneId = null,
    string? AvailabilityStatus = null,
    string? RecurrenceParentId = null,
    DateTimeOffset? RecurrenceOriginalStartsAt = null,
    string? RecurrenceExceptionKind = null,
    IReadOnlyList<int>? ReminderOffsetsMinutesBefore = null,
    string? SourceAccountId = null);

public enum LocalTaskStatus
{
    Open,
    InProgress,
    Completed,
    Cancelled
}

public enum TaskWritebackReviewState
{
    LocalOnly,
    ReviewRequested,
    Rejected,
    Applied,
    Failed
}

public sealed record LocalTaskItem(
    string Id,
    string Title,
    string Notes,
    LocalTaskStatus Status,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset UpdatedAtUtc,
    DateTimeOffset? DueAtUtc = null,
    DateTimeOffset? ReminderAtUtc = null,
    DateTimeOffset? CompletedAtUtc = null,
    string? SourceMessageId = null,
    string? SourceAccountId = null,
    string? SourceMessageSubject = null,
    string? SourceSender = null,
    TaskWritebackReviewState WritebackReviewState = TaskWritebackReviewState.LocalOnly,
    string? WritebackProviderAccountId = null,
    DateTimeOffset? ReminderNotifiedAtUtc = null,
    DateTimeOffset? NativeReminderScheduledAtUtc = null,
    DateTimeOffset? NativeReminderScheduledForUtc = null);

public sealed record LocalTaskDraft(
    string? Id,
    string Title,
    string Notes,
    LocalTaskStatus Status,
    DateTimeOffset? DueAtUtc = null,
    DateTimeOffset? ReminderAtUtc = null,
    string? SourceMessageId = null,
    string? SourceAccountId = null,
    string? SourceMessageSubject = null,
    string? SourceSender = null);

public sealed record QueuedMailOperation(
    string Id,
    MessageOperationKind Kind,
    string AccountId,
    string? MessageId,
    DateTimeOffset CreatedAt,
    string SerializedPayload,
    int AttemptCount,
    DateTimeOffset? LastAttemptAt = null,
    string? LastError = null,
    DateTimeOffset? AvailableAt = null,
    DateTimeOffset? ReplayLeaseExpiresAt = null,
    bool RequiresReview = false,
    bool HasConflict = false,
    bool IsPaused = false);

public sealed record SyncCheckpoint(
    string AccountId,
    string FolderId,
    string ProviderState,
    DateTimeOffset UpdatedAt);
