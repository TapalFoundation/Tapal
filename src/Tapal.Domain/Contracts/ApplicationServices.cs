using Tapal.Core.Domain;
using Tapal.Core.Security;

namespace Tapal.Core.Contracts;

public sealed record PageRequest(int Offset, int Limit);

public sealed record PageResult<T>(
    IReadOnlyList<T> Items,
    int Offset,
    int Limit,
    long Total,
    bool HasMore);

public sealed record MailSearchQuery(
    string Query,
    IReadOnlyList<string> AccountIds,
    string? FolderId,
    string? LabelId,
    DateOnly? After,
    DateOnly? Before,
    bool UnreadOnly,
    bool FlaggedOnly)
{
    public WellKnownFolder? FolderKind { get; init; }

    public string From { get; init; } = string.Empty;

    public string To { get; init; } = string.Empty;

    public bool HasAttachments { get; init; }

    public bool CleanupCandidateOnly { get; init; }

    public IReadOnlyList<string>? IncludedMessageIds { get; init; }

    public DateTimeOffset? AfterInstant { get; init; }

    public DateTimeOffset? BeforeInstantExclusive { get; init; }
}

public sealed record CalendarEventQuery(
    DateTimeOffset? StartsAfter,
    DateTimeOffset? EndsBefore,
    string? Query);

public sealed record ContactQuery(
    string Query,
    int Limit);

public sealed record ContactCard(
    Contact Contact,
    int RelatedMessageCount,
    DateTimeOffset? LastMessageAt);

public sealed record AttachmentMemoryQuery(
    string Query,
    IReadOnlyList<string> AccountIds,
    string? ContentTypePrefix = null);

public interface IAttachmentMemoryService
{
    Task<PageResult<AttachmentMemoryItem>> SearchAttachmentsAsync(
        AttachmentMemoryQuery query,
        PageRequest page,
        CancellationToken cancellationToken);
}

public interface IMailQueryService
{
    Task<IReadOnlyList<MailAccount>> ListAccountsAsync(CancellationToken cancellationToken);

    Task<IReadOnlyList<MailFolder>> ListFoldersAsync(
        string? accountId,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<MailLabel>> ListLabelsAsync(
        string? accountId,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<MailLabel>> ListMessageLabelsAsync(
        string messageId,
        CancellationToken cancellationToken);

    Task<PageResult<MailMessageSummary>> ListUnifiedInboxAsync(
        PageRequest page,
        CancellationToken cancellationToken);

    Task<PageResult<MailMessageSummary>> ListMessagesAsync(
        string accountId,
        string folderId,
        PageRequest page,
        CancellationToken cancellationToken);

    Task<MailMessage?> ReadMessageAsync(
        string messageId,
        CancellationToken cancellationToken);

    Task<PageResult<MailMessageSummary>> SearchAsync(
        MailSearchQuery query,
        PageRequest page,
        CancellationToken cancellationToken);
}

public interface IMailCommandService
{
    Task<QueuedMailOperation> QueueOperationAsync(
        QueuedMailOperation operation,
        CancellationToken cancellationToken);

    Task UpdateMessageStateAsync(
        string messageId,
        bool? isRead,
        bool? isFlagged,
        CancellationToken cancellationToken);

    Task MoveMessageToFolderAsync(
        string messageId,
        string folderId,
        CancellationToken cancellationToken);
}

public interface IPersonalInformationService
{
    Task UpsertContactsAsync(
        IReadOnlyList<Contact> contacts,
        CancellationToken cancellationToken);

    Task DeleteContactsAsync(
        IReadOnlyList<string> contactIds,
        CancellationToken cancellationToken);

    Task<PageResult<Contact>> ListContactsAsync(
        ContactQuery query,
        PageRequest page,
        CancellationToken cancellationToken);

    Task<ContactCard?> GetContactCardAsync(
        string emailAddress,
        CancellationToken cancellationToken);

    Task UpsertCalendarEventsAsync(
        IReadOnlyList<CalendarEvent> events,
        CancellationToken cancellationToken);

    Task<PageResult<CalendarEvent>> ListCalendarEventsAsync(
        CalendarEventQuery query,
        PageRequest page,
        CancellationToken cancellationToken);

    Task DeleteCalendarEventAsync(
        string eventId,
        CancellationToken cancellationToken);
}

public interface ILocalTaskStore
{
    Task<PageResult<LocalTaskItem>> SearchAsync(
        LocalTaskQuery query,
        PageRequest page,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<LocalTaskItem>> ListAsync(
        bool includeClosed,
        CancellationToken cancellationToken);

    Task<LocalTaskItem?> GetAsync(
        string taskId,
        CancellationToken cancellationToken);

    Task<LocalTaskItem> SaveAsync(
        LocalTaskDraft draft,
        CancellationToken cancellationToken);

    Task<LocalTaskItem> SetStatusAsync(
        string taskId,
        LocalTaskStatus status,
        CancellationToken cancellationToken);

    Task<LocalTaskItem> RequestWritebackReviewAsync(
        string taskId,
        string? providerAccountId,
        CancellationToken cancellationToken);

    Task<LocalTaskItem> KeepLocalAsync(
        string taskId,
        CancellationToken cancellationToken);

    Task MarkRemindersNotifiedAsync(
        IReadOnlyCollection<string> taskIds,
        DateTimeOffset notifiedAtUtc,
        CancellationToken cancellationToken);

    Task ReplaceNativeReminderScheduleStateAsync(
        IReadOnlyDictionary<string, DateTimeOffset> scheduledForByTaskId,
        DateTimeOffset acceptedAtUtc,
        IReadOnlySet<string>? retainedTaskIds,
        CancellationToken cancellationToken);

    Task DeleteAsync(
        string taskId,
        CancellationToken cancellationToken);
}

public enum LocalTaskNativeScheduleFilter
{
    Any,
    Scheduled,
    Unscheduled
}

public sealed record LocalTaskQuery(
    string SearchText = "",
    bool IncludeClosed = false,
    bool PendingRemindersOnly = false,
    DateTimeOffset? ReminderAtOrBeforeUtc = null,
    DateTimeOffset? ReminderAfterUtc = null,
    LocalTaskNativeScheduleFilter NativeSchedule = LocalTaskNativeScheduleFilter.Any);

public interface IAgentAuditStore
{
    Task AppendAgentAuditEventAsync(
        AgentAuditEvent auditEvent,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<AgentAuditEvent>> ListAgentAuditEventsAsync(
        int limit,
        CancellationToken cancellationToken);
}
