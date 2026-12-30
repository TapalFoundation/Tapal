using Tapal.Core.Contracts;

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

/// <summary>
/// Historical active-store sample identity. A reserved ID is a quarantine candidate,
/// not proof of fixture creation: legacy rows have no signed seeding receipt.
/// </summary>
public static class LegacySampleMailboxIdentity
{
    public const string AccountId = "sample-executive-mail";
    public const string PrimaryAddress = "you@sample.tapal";

    public static bool IsReservedAccountId(string? accountId) =>
        string.Equals(accountId, AccountId, StringComparison.Ordinal);

    public static bool MatchesOriginalSeed(MailAccount account) =>
        IsReservedAccountId(account.Id) &&
        string.Equals(account.DisplayName, "Sample Mail", StringComparison.Ordinal) &&
        string.Equals(account.PrimaryAddress, PrimaryAddress, StringComparison.Ordinal) &&
        account.ProviderKind == MailProviderKind.Maildir &&
        account.AccountIncarnationId is null;
}

public sealed record MailAccount(
    string Id,
    string DisplayName,
    string PrimaryAddress,
    MailProviderKind ProviderKind,
    bool IsEnabled)
{
    // Null identifies a legacy or restored account whose incarnation has not been verified.
    public string? AccountIncarnationId { get; init; }
    // A creation baseline only. Existing SQL rows retain their saved preference.
    // Null is a SQL-only new-account caller; configured legacy accounts pass ExistingInstall explicitly.
    public MailSpecialFolderViewPolicy? InitialSpecialFolderPolicy { get; init; }
    public bool? InitialSpecialFolderBaselineNewInstall { get; init; }
}

// Immutable non-authoritative data. The App account owner issues each identity
// lifetime/revision and compares the original encrypted document before Apply.
public sealed record MailIdentityRecipientDefaults(
    int SchemaVersion, string AccountIncarnationId, string IdentityId,
    string IdentityIncarnationId, string Revision, string EmailAddress, string Cc, string Bcc)
{
    // Same established identity-item admission; this is a count bound, not
    // additional byte funding for the owning document or recovery capture.
    public const int MaximumRecipientDefaultsItems = 4096;
}

// Entered draft data, never account/provider authority. Baselines describe the
// exact field contribution; edited fields cannot be reclaimed by address equality.
public sealed record ComposerRecipientDefaultsState(
    int SchemaVersion, string? AccountId, string? AccountIncarnationId,
    string? IdentityId, string? IdentityIncarnationId, string? DefaultsRevision,
    string CcBase, string CcApplied, string BccBase, string BccApplied,
    bool CcEdited, bool BccEdited, bool RequiresReview, bool DefaultsSuppressed)
{
    public static ComposerRecipientDefaultsState Unproven(string cc, string bcc) =>
        new(1, null, null, null, null, null, cc, cc, bcc, bcc, false, false, true, false);
}

public sealed record MailIdentity(
    string Id,
    string AccountId,
    string EmailAddress,
    string DisplayName,
    string? SignatureHtml)
{
    public const int CurrentRecipientDefaultsContractVersion = 1;
    // Must-understand nested format fence. Legacy null is omitted, preserving
    // its original JSON shape. This grants no provider or identity authority.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? RecipientDefaultsContractVersion { get; init; }
}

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
    string? ProviderMessageId = null)
{
    /// <summary>False when Date is only a stable storage/sorting fallback.</summary>
    public bool HasKnownDate { get; init; } = true;

    /// <summary>Local row observation generation; absent outside a verified local-store projection.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? LocalIncarnationToken { get; init; }

    /// <summary>Display-only local raw-MIME Importance observation; never a provider capability or portable claim.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public MailImportance RecordedImportance { get; init; } = MailImportance.Unknown;

    // A local query display hint, never portable state or action authority.
    // A value-mismatching copy cannot expose this last observation. This is not
    // erasure, an equal-value ABA fence, or authority for a later live query.
    private readonly FocusReasonSnapshot? focusReasonSnapshot;
    [System.Text.Json.Serialization.JsonIgnore]
    public InboxPresentationReason? FocusReason
    {
        get => focusReasonSnapshot is { } observed && observed.Matches(this) ? observed.Reason : null;
        init => focusReasonSnapshot = value is null ? null : new(
            Id, AccountId, FolderId, LocalIncarnationToken, ProviderMessageId,
            From, Date, HasKnownDate, IsRead, IsFlagged, value);
    }

    private sealed record FocusReasonSnapshot(
        string Id, string AccountId, string FolderId, string? Incarnation, string? ProviderId,
        string From, DateTimeOffset Date, bool HasKnownDate, bool IsRead, bool IsFlagged,
        InboxPresentationReason Reason)
    {
        internal bool Matches(MailMessageSummary current) =>
            string.Equals(Id, current.Id, StringComparison.Ordinal) &&
            string.Equals(AccountId, current.AccountId, StringComparison.Ordinal) &&
            string.Equals(FolderId, current.FolderId, StringComparison.Ordinal) &&
            string.Equals(Incarnation, current.LocalIncarnationToken, StringComparison.Ordinal) &&
            string.Equals(ProviderId, current.ProviderMessageId, StringComparison.Ordinal) &&
            string.Equals(From, current.From, StringComparison.Ordinal) &&
            Date.EqualsExact(current.Date) && HasKnownDate == current.HasKnownDate &&
            IsRead == current.IsRead && IsFlagged == current.IsFlagged;
    }

    /// <summary>Bounded evidence captured from parsed MIME; unknown is not a non-list claim.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public InboxMailingListEvidence MailingListEvidence { get; init; } = InboxMailingListEvidence.Unknown;

    /// <summary>Latest locally admitted Gmail category for this exact row; otherwise Unknown. This is not live provider state.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public InboxCategoryEvidence CategoryEvidence { get; init; } = InboxCategoryEvidence.Unknown;
}

public sealed record MailMessage(
    MailMessageSummary Summary,
    string PlainTextBody,
    string? HtmlBody,
    IReadOnlyList<MimePart> Parts,
    IReadOnlyList<AttachmentMetadata> Attachments,
    bool IsBodyTruncated)
{
    // Null means unspecified: a body refresh must preserve previously retained
    // recipients. An explicit empty list clears them. Private export consumes
    // this field; general JSON/helper projections must not expand implicitly.
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyList<string>? Bcc { get; init; }

    public ProviderContentObservation ContentObservation { get; init; } = ProviderContentObservation.LegacyUnobserved;

    /// <summary>
    /// Explicit provider holds never use the legacy fallback. Historical/local
    /// rows retain their existing body/attachment availability checks without
    /// being promoted to a certified provider projection.
    /// </summary>
    public bool HasUsableProjection => !ContentObservation.RequiresProjectionHold &&
        !IsBodyTruncated && (!Summary.HasAttachments || Attachments.Count > 0);
}

public sealed record MimePart(
    string ContentType,
    string? FileName,
    long SizeBytes,
    string StorageKey);

/// <summary>
/// Projected MIME header values. Null members mean the corresponding header was
/// absent. Content-ID is case-sensitive; disposition is a MIME token. This does
/// not preserve header parameters or original MIME nesting.
/// </summary>
public sealed record AttachmentMimeMetadata(string? ContentId, string? Disposition);

public sealed record AttachmentMetadata(
    string Id,
    string FileName,
    string ContentType,
    long SizeBytes,
    string ContentHash,
    string StorageKey)
{
    /// <summary>Null means unknown legacy metadata, not confirmed absent headers.</summary>
    public AttachmentMimeMetadata? MimeMetadata { get; init; }

    /// <summary>
    /// Exact local attachment-row lifetime observed with this metadata. Null
    /// means that an original-row claim was not available, not that the row
    /// may safely be matched by ID or content hash alone.
    /// </summary>
    public string? AttachmentRowIncarnationToken { get; init; }
}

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
    bool IsAvailableLocally)
{
    /// <summary>False when MessageDate is only a stable storage/sorting fallback.</summary>
    public bool HasKnownMessageDate { get; init; } = true;

    /// <summary>Null when the source message row has no valid local incarnation.</summary>
    public string? SourceMessageLocalIncarnationToken { get; init; }

    /// <summary>Null for an unverified legacy or malformed account incarnation.</summary>
    public string? AccountIncarnationId { get; init; }

    /// <summary>
    /// Null for an unverified legacy attachment row. A new row receives a new
    /// token even when its ID and content metadata repeat an older row.
    /// </summary>
    public string? AttachmentRowIncarnationToken { get; init; }
}

public sealed record Contact(
    string Id,
    string DisplayName,
    IReadOnlyList<string> EmailAddresses,
    string? Organization = null,
    string? Notes = null,
    bool IsFavorite = false,
    string? ExternalUid = null,
    string? PhotoUri = null,
    string? SourceAccountId = null)
{
    /// <summary>Null for legacy/provider-unverified links and local-only contacts.</summary>
    public ContactProviderPrincipalWitness? ProviderPrincipalWitness { get; init; }

    // A genuine local row observation, never a portable provider capability.
    [System.Text.Json.Serialization.JsonIgnore]
    public GraphContactClaimInstance? GraphClaimInstance { get; internal init; }
}

public sealed class GraphContactClaimInstance
{
    private readonly string contactId, sourceAccountId;
    internal string InstanceId { get; }
    internal GraphContactClaimInstance(string contactId, string sourceAccountId, string instanceId)
    {
        if (instanceId.Length != 32 || instanceId == "00000000000000000000000000000000" ||
            instanceId.Any(static c => c is not (>= '0' and <= '9' or >= 'a' and <= 'f')))
            throw new InvalidDataException("The stored Graph contact instance is invalid.");
        this.contactId = contactId; this.sourceAccountId = sourceAccountId; InstanceId = instanceId;
    }
    internal bool Matches(Contact contact) =>
        string.Equals(contact.Id, contactId, StringComparison.Ordinal) &&
        string.Equals(contact.SourceAccountId, sourceAccountId, StringComparison.Ordinal);
}

/// <summary>Origin evidence issued during a verified provider contact read or create.</summary>
public sealed record ContactProviderPrincipalWitness(
    string ProviderId,
    string AccountId,
    string AccountIncarnationId,
    string Issuer,
    string Subject,
    string ResourceId)
{
    public static bool IsGooglePeopleResourceName(string? resourceName)
    {
        const string prefix = "people/";
        if (resourceName is null || resourceName.Length <= prefix.Length || resourceName.Length > 2048 ||
            !resourceName.StartsWith(prefix, StringComparison.Ordinal))
            return false;
        foreach (var character in resourceName.AsSpan(prefix.Length))
            if (character is not (>= '0' and <= '9' or >= 'A' and <= 'Z' or >= 'a' and <= 'z' or '_' or '-'))
                return false;
        return true;
    }

    public bool IsValidFor(Contact contact) =>
        ProviderId == "gmail" &&
        !string.IsNullOrWhiteSpace(AccountId) && AccountId.Length <= 512 &&
        string.Equals(contact.SourceAccountId, AccountId, StringComparison.Ordinal) &&
        Guid.TryParseExact(AccountIncarnationId, "N", out var incarnation) &&
        incarnation != Guid.Empty && AccountIncarnationId == incarnation.ToString("N") &&
        Issuer == "https://accounts.google.com" &&
        !string.IsNullOrEmpty(Subject) && Subject.Length <= 255 &&
        Subject.All(character => character is >= '!' and <= '~') &&
        IsGooglePeopleResourceName(ResourceId) &&
        string.Equals(contact.ExternalUid, ResourceId, StringComparison.Ordinal);
}

public sealed record ContactPhotoDownload(
    byte[] Bytes,
    string ContentType);

public sealed class ContactPhotoSizeExceededException : Exception
{
    public ContactPhotoSizeExceededException()
        : base("Provider contact photo exceeds the 5 MB download limit.")
    {
    }
}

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
    string? SourceAccountId = null)
{
    /// <summary>Known temporal authority; null preserves the legacy instant-only representation.</summary>
    public Tapal.Core.Calendar.CalendarTemporalMetadata? Temporal { get; init; }
}

public enum LocalTaskStatus
{
    Open,
    InProgress,
    Completed,
    Cancelled
}

[System.Text.Json.Serialization.JsonConverter(typeof(LocalTaskPriorityJsonConverter))]
public enum LocalTaskPriority
{
    None = 0,
    Low = 1,
    Normal = 2,
    High = 3
}

// One closed content policy. Unknown values remain unavailable, never a label
// for None. An omitted update field preserves the captured existing content.
public static class LocalTaskPriorityPolicy
{
    public static bool IsSupported(LocalTaskPriority priority) => Enum.IsDefined(priority);

    public static LocalTaskPriority Resolve(LocalTaskPriority? requested, LocalTaskItem? existing = null)
    {
        var priority = requested ?? existing?.Priority ?? LocalTaskPriority.None;
        if (!IsSupported(priority)) throw new ArgumentException("The task priority is unsupported.", nameof(requested));
        return priority;
    }

    public static bool TryParse(string? value, out LocalTaskPriority priority, bool canonical = true) =>
        Enum.TryParse(value, ignoreCase: !canonical, out priority) && IsSupported(priority) &&
        (priority.ToString().Equals(value, canonical ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase) ||
            !canonical && ((int)priority).ToString(System.Globalization.CultureInfo.InvariantCulture) == value);

    public static LocalTaskPriority ParseStorage(string value) => TryParse(value, out var priority)
        ? priority : throw new InvalidDataException("The saved task priority is unsupported.");
}

// The priority-specific converter precedes the store's general enum converter.
// Stored null, undefined numbers and composite enum spellings are refused.
public sealed class LocalTaskPriorityJsonConverter : System.Text.Json.Serialization.JsonConverter<LocalTaskPriority>
{
    public override LocalTaskPriority Read(ref System.Text.Json.Utf8JsonReader reader,
        Type typeToConvert, System.Text.Json.JsonSerializerOptions options)
    {
        if (reader.TokenType == System.Text.Json.JsonTokenType.String &&
            LocalTaskPriorityPolicy.TryParse(reader.GetString(), out var named, canonical: false)) return named;
        if (reader.TokenType == System.Text.Json.JsonTokenType.Number && reader.TryGetInt32(out var number) &&
            LocalTaskPriorityPolicy.IsSupported((LocalTaskPriority)number)) return (LocalTaskPriority)number;
        throw new System.Text.Json.JsonException("The saved task priority is unsupported.");
    }
    public override void Write(System.Text.Json.Utf8JsonWriter writer, LocalTaskPriority value,
        System.Text.Json.JsonSerializerOptions options)
    {
        if (!LocalTaskPriorityPolicy.IsSupported(value))
            throw new System.Text.Json.JsonException("The saved task priority is unsupported.");
        writer.WriteStringValue(value.ToString());
    }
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
    DateTimeOffset? NativeReminderScheduledForUtc = null,
    string? ReminderVersion = null,
    string? CreationOperationId = null)
{
    public LocalTaskPriority Priority { get; init; } = LocalTaskPriority.None;
    public string? ListId { get; init; }

    // Persisted task lifetime. Legacy null is unknown; creation-operation IDs
    // and content timestamps do not replace this original-store claim.
    public string? TaskStoreIncarnationId { get; init; }
    public long? TaskIncarnation { get; init; }

    // Persisted source claims only. A reader must compare both with the live
    // account/message lifetime before using this link; legacy null is unknown.
    public string? SourceAccountIncarnationId { get; init; }
    public string? SourceMessageLocalIncarnationToken { get; init; }
}

public sealed record LocalTaskReminderSnapshot(
    string TaskId,
    DateTimeOffset ReminderAtUtc,
    string? ReminderVersion)
{
    public static LocalTaskReminderSnapshot Capture(LocalTaskItem task) =>
        new(task.Id, task.ReminderAtUtc ??
            throw new ArgumentException("The task has no reminder.", nameof(task)),
            task.ReminderVersion);
}

// A returned receipt acknowledges matching reminder generations within the
// committed local mutation. It is not a power-loss or whole-store lifetime proof.
public sealed record LocalTaskReminderNotificationCommitReceipt(
    int RequestedSnapshotCount,
    int AcknowledgedSnapshotCount)
{
    public bool AllSnapshotsAcknowledged =>
        RequestedSnapshotCount > 0 &&
        AcknowledgedSnapshotCount == RequestedSnapshotCount;
}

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
    string? SourceSender = null,
    string? CreationOperationId = null)
{
    // Null is omission: a new task uses None; an existing update preserves its priority.
    public LocalTaskPriority? Priority { get; init; }
    // Null is omission; an explicit assignment with a null ID clears membership.
    public LocalTaskListAssignment? ListAssignment { get; init; }

    // Persisted source claims only. A reader must compare both with the live
    // account/message lifetime before using this link; legacy null is unknown.
    public string? SourceAccountIncarnationId { get; init; }
    public string? SourceMessageLocalIncarnationToken { get; init; }
}

/// <summary>
/// Claimed account lifetime at queue creation. This data is not authority by
/// itself: the store must compare it with the current SQL account and the
/// selected provider's verified principal before accepting a queue effect.
/// </summary>
public sealed record QueueCreationIdentity(
    string AccountId,
    string AccountIncarnationId,
    MailProviderKind ProviderKind,
    string PrimaryAddress,
    string? PrincipalIssuer = null,
    string? PrincipalSubject = null,
    string? PrincipalTenantId = null,
    string? ImapWriterGeneration = null,
    string? ImapAuthorityDigest = null);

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
    bool IsPaused = false,
    bool IsAwaitingUndoWindow = false,
    string? UndoPresentationGeneration = null,
    string QueueStatus = "pending")
{
    // Legacy queue and recovery records keep this absent and non-actionable.
    [System.Text.Json.Serialization.JsonIgnore(
        Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public QueueCreationIdentity? CreationIdentity { get; init; }

    // NULL denotes a pre-preference held send; it retains the historic ten-second window.
    public int? UndoWindowSeconds { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public int RulesOriginFormat { get; init; }

    // Absent for every independent/historical operation. SQL insertion and
    // claiming match all typed coordinates to their actual retained child;
    // constructing or copying this DATA does not grant replay permission.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public MailSubscriptionCurrentActionQueueOrigin? SubscriptionCurrentActions { get; init; }
}

public sealed record SyncCheckpoint(
    string AccountId,
    string FolderId,
    string ProviderState,
    DateTimeOffset UpdatedAt);

public sealed record ProviderMessageSnapshot(MailMessageSummary Summary, RemoteMessageLocation Location);
