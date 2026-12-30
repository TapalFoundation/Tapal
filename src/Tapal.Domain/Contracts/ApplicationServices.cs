using Tapal.Core.Domain;
using Tapal.Core.Security;
using System.Text.Json.Serialization;

namespace Tapal.Core.Contracts;

public sealed record PageRequest(int Offset, int Limit);

public sealed record PageResult<T>(
    IReadOnlyList<T> Items,
    int Offset,
    int Limit,
    long Total,
    bool HasMore);

/// <summary>
/// One account- and row-incarnation-bound reader observation. Message, labels,
/// and the raw MIME pointer are selected from one local-store snapshot.
/// </summary>
public enum MailReaderRawStatus
{
    AbsentPointer,
    Complete,
    NotLoadedAtDisplayLimit
}

public sealed record MailReaderSnapshot(
    MailMessage Message,
    IReadOnlyList<MailLabel> Labels,
    string RawMime,
    MailReaderRawStatus RawStatus)
{
    [JsonIgnore]
    public LocalArchiveMessageSource? LocalArchiveSource { get; init; }
    /// <summary>
    /// Opaque fingerprint of the raw pointer captured with this SQL snapshot.
    /// Keep it out of presentation text and serialized UI state.
    /// </summary>
    [JsonIgnore]
    public string? RawPointerWitness { get; init; }

    /// <summary>Exact account lifetime observed in the reader's message snapshot.</summary>
    [JsonIgnore]
    public string? AccountIncarnationId { get; init; }

    /// <summary>Digest issued for the full message projection inside this reader snapshot.</summary>
    [JsonIgnore]
    public string? ContentWitness { get; init; }
}

public enum SelectedOriginalRawMimeStreamStatus
{
    Complete,
    SelectionChanged,
    AbsentPointer
}

/// <summary>
/// Complete means the captured artifact was streamed through its authenticated
/// terminal and EOF (or plaintext EOF). The caller must publish its destination
/// only after Complete and a separate current-selection check.
/// </summary>
public sealed record SelectedOriginalRawMimeStreamResult(
    SelectedOriginalRawMimeStreamStatus Status,
    long BytesWritten);

/// <summary>Presentation order only. Every mode retains the complete query membership.</summary>
public enum InboxPresentationMode
{
    Classic,
    Focus,
    Grouped
}

/// <summary>
/// Local presentation only. Sent/Drafts control folder navigation; Junk/Trash
/// control membership in the virtual All Mail view. Neither changes sync or
/// directly named folder/independent search results. Existing account rows
/// retain the all-included choice until an explicit per-account edit.
/// </summary>
public sealed record MailSpecialFolderViewPolicy(
    bool ShowSentFolder,
    bool ShowDraftsFolder,
    bool IncludeJunkInAllMail,
    bool IncludeTrashInAllMail)
{
    public static MailSpecialFolderViewPolicy ExistingInstall { get; } = new(true, true, true, true);
    public static MailSpecialFolderViewPolicy NewInstall { get; } = new(true, true, false, false);
}

// Captured local SQL row and its immutable removal generation. This is a
// query/presentation witness, never a portable account or provider authority.
public sealed record AccountSpecialFolderPolicySnapshot(
    string AccountId, string LocalGeneration, MailProviderKind ProviderKind,
    string? AccountIncarnationId, bool NewInstallBaseline,
    MailSpecialFolderViewPolicy Policy, long Revision);

/// <summary>One explicit local read-state choice; query booleans retain legacy API compatibility.</summary>
public enum MailSearchReadState { Any, Unread, Read }

/// <summary>Explicit local Importance criterion. Any retains the historical unfiltered query.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<MailSearchImportance>))]
public enum MailSearchImportance { Any = 0, High = 1, Normal = 2, Low = 3 }

public static class MailSearchImportancePolicy
{
    public static MailImportance? Resolve(MailSearchImportance value) => value switch
    {
        MailSearchImportance.Any => null,
        MailSearchImportance.High => MailImportance.High,
        MailSearchImportance.Normal => MailImportance.Normal,
        MailSearchImportance.Low => MailImportance.Low,
        _ => throw new ArgumentOutOfRangeException(nameof(value), "The local Importance filter is unsupported.")
    };
}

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

    /// <summary>
    /// Opt-in local virtual All Mail membership. Null retains the historic
    /// unfiltered query; an explicit FolderId or FolderKind wins over this scope.
    /// </summary>
    public MailSpecialFolderViewPolicy? AllMailSpecialFolders { get; init; }

    // The complete selected-account or unified-account policy cohort is
    // validated inside the same SQL snapshot that supplies count and pages.
    public IReadOnlyList<AccountSpecialFolderPolicySnapshot>? SpecialFolderAccountPolicies { get; init; }

    /// <summary>
    /// Opt-in local single-account incarnation. AccountIds must contain exactly
    /// its one account; stale or missing incarnations hold rather than widen.
    /// This observation does not authorize a remote provider search.
    /// </summary>
    public string? ExpectedAccountIncarnationId { get; init; }

    /// <summary>Maximum literal text length for the local subject-only facet.</summary>
    public const int MaximumSubjectCharacters = 4096;

    /// <summary>Literal substring of locally stored subject headers; provider routes may refuse this scope.</summary>
    public string Subject { get; init; } = string.Empty;

    public string From { get; init; } = string.Empty;

    public string To { get; init; } = string.Empty;

    /// <summary>Local read-only facet. It cannot be combined with legacy UnreadOnly.</summary>
    public bool ReadOnly { get; init; }

    public static MailSearchReadState ResolveReadState(bool unreadOnly, bool readOnly) =>
        unreadOnly && readOnly
            ? throw new ArgumentException("Read and unread filters cannot be combined.")
            : readOnly ? MailSearchReadState.Read
            : unreadOnly ? MailSearchReadState.Unread : MailSearchReadState.Any;

    /// <summary>Intersect with locally recognized Drafts folders; not unsaved or queued composer work.</summary>
    public bool DraftsOnly { get; init; }

    /// <summary>Local From-address match against contacts marked VIP in the same read snapshot.</summary>
    public bool VipContactsOnly { get; init; }

    /// <summary>Matches only locally recorded explicit MIME Importance evidence.</summary>
    public MailSearchImportance Importance { get; init; }

    public bool HasAttachments { get; init; }

    public bool CleanupCandidateOnly { get; init; }

    public IReadOnlyList<string>? IncludedMessageIds { get; init; }

    public DateTimeOffset? AfterInstant { get; init; }

    public DateTimeOffset? BeforeInstantExclusive { get; init; }
}

/// <summary>Half-open overlap range; zero-duration events match by their start instant.</summary>
public sealed record CalendarEventQuery(
    DateTimeOffset? StartsAfter,
    DateTimeOffset? EndsBefore,
    string? Query)
{
    /// <summary>Explicit viewing/reminder zone for date-only and floating values; no device-zone inference.</summary>
    public string? ContextTimeZoneId { get; init; }
    /// <summary>Include series masters and exceptions whose original instant falls in the requested half-open range.</summary>
    public bool IncludeRecurrenceContext { get; init; }
}

/// <summary>Observed account-bound provider mapping, not a creation receipt or remote revision token.</summary>
public sealed record ProviderCalendarEventIdentity(string EventId, string AccountId, string ProviderEventId);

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
    string? ContentTypePrefix = null)
{
    public const int MaximumQueryCharacters = 4096;
    public const int MaximumSenderCharacters = 320;
    public const int MaximumContentTypeCharacters = 1024;
    // Optional metadata predicates. Positional callers/deconstruction stay compatible.
    // Dates are instants; the Files editor resolves its explicit civil-day bounds once.
    public string? SenderContains { get; init; }
    public string? ExactContentType { get; init; }
    public DateTimeOffset? DateAtOrAfterUtc { get; init; }
    public DateTimeOffset? DateBeforeUtc { get; init; }
    public long? MinimumSizeBytes { get; init; }
    public long? MaximumSizeBytes { get; init; }
    // When set, this is the incarnation of the one selected account, not its label.
    public string? ScopedAccountIncarnationId { get; init; }
}

public interface IAttachmentMemoryService
{
    Task<PageResult<AttachmentMemoryItem>> SearchAttachmentsAsync(
        AttachmentMemoryQuery query,
        PageRequest page,
        CancellationToken cancellationToken);
}

/// <summary>
/// A local database cohort and the exact normalized search scope. It is only
/// a paging witness; a later row action must reverify its own row identity.
/// </summary>
public sealed record AttachmentMemoryWindowReceipt(
    string CohortToken, string QueryFingerprint);

public sealed record AttachmentMemoryWindowPage(
    PageResult<AttachmentMemoryItem> Page,
    AttachmentMemoryWindowReceipt Receipt);

/// <summary>
/// Optional coherent Files paging capability. Continuations supply the
/// first page's receipt and fail closed when the local source changes.
/// </summary>
public interface IAttachmentMemoryWindowService
{
    Task<AttachmentMemoryWindowPage> SearchAttachmentWindowAsync(
        AttachmentMemoryQuery query,
        PageRequest page,
        AttachmentMemoryWindowReceipt? expectedWindow,
        CancellationToken cancellationToken);
}

/// <summary>Only a matched local read snapshot may report Verified.</summary>
public enum AttachmentSourceVerificationStatus
{
    Held,
    Verified
}

/// <summary>
/// Read-only point-in-time observation, not authority for a later UI action.
/// The caller must still own the exact Files row and selected-account flight.
/// </summary>
public sealed record AttachmentSourceVerificationReceipt(AttachmentSourceVerificationStatus Status);

/// <summary>Optional exact-source capability alongside ordinary Files paging.</summary>
public interface IAttachmentSourceVerificationService
{
    Task<AttachmentSourceVerificationReceipt> VerifyAttachmentSourceAsync(
        AttachmentMemoryItem captured, CancellationToken cancellationToken);
}

public interface IMailQueryService
{
    /// <summary>
    /// Observe only an established existing journal identity and bounded profile
    /// row comparison. Unsupported implementations hold. This never initializes
    /// or grants initial continuity, original absence, or Apply authority.
    /// </summary>
    Task<RuleOriginalJournalIdentityObservation> ObserveEstablishedOriginalRuleJournalIdentityAsync(
        RuleOriginalJournalIdentityObservationRequest request,
        CancellationToken cancellationToken) =>
        Task.FromResult(new RuleOriginalJournalIdentityObservation(
            RuleOriginalJournalIdentityDisposition.Unsupported, null, null,
            RuleOriginalJournalProfileBinding.None));

    /// <summary>
    /// Observe one previously reserved original Rules Apply execution in the
    /// already initialized local store. Unsupported implementations hold by
    /// default. This read never grants authority to retry an unresolved Apply.
    /// </summary>
    Task<RuleOriginalExecutionObservation> ObserveOriginalRuleExecutionAsync(
        RuleOriginalExecutionObservationRequest request,
        CancellationToken cancellationToken) =>
        Task.FromResult(new RuleOriginalExecutionObservation(
            RuleOriginalExecutionObservationDisposition.Unsupported,
            null, null, null, null, null, null, null, null));

    /// <summary>Complete finite exact-list cohort; unsupported sources never fall back to Search or ID reads.</summary>
    Task<OriginalMailingListCleaningCohort> ReadOriginalMailingListCleaningCohortAsync(
        OriginalMailingListCleaningScope scope, CancellationToken cancellationToken) =>
        Task.FromResult(new OriginalMailingListCleaningCohort(
            OriginalMailingListCleaningDisposition.Unavailable, scope, null, 0, 0, 0, []));

    /// <summary>Explicit metadata-only protection input selection. Legacy or
    /// unsupported evidence remains Unknown; no implicit raw read is permitted.</summary>
    Task<OriginalMailingListCleaningCohort> ReadOriginalMailingListCleaningPublishedCohortAsync(
        OriginalMailingListCleaningScope scope, CancellationToken cancellationToken) =>
        Task.FromResult(new OriginalMailingListCleaningCohort(
            OriginalMailingListCleaningDisposition.Unavailable, scope, null, 0, 0, 0, []));

    /// <summary>Only the exact current source/destination route pair; no all-folders fallback.</summary>
    Task<OriginalMailingListCleaningRoutes> ReadOriginalMailingListCleaningRoutesAsync(
        OriginalMailingListCleaningScope scope, string destinationFolderId, CancellationToken cancellationToken) =>
        Task.FromResult(new OriginalMailingListCleaningRoutes(
            OriginalMailingListCleaningDisposition.Unavailable, scope, null, destinationFolderId, []));

    /// <summary>Read only the original account/message lifetimes and displayed content digest.</summary>
    Task<MailMessage?> ReadOriginalSelectedMessageAsync(
        SelectedOriginalMessageSource source, string contentWitness,
        CancellationToken cancellationToken) => Task.FromResult<MailMessage?>(null);

    /// <summary>Explicit bounded original read. Unsupported implementations never fall back to an unbounded read.</summary>
    Task<SelectedOriginalMessageBoundedReadResult> ReadOriginalSelectedMessageBoundedAsync(
        SelectedOriginalMessageBoundedReadRequest request, CancellationToken cancellationToken) =>
        Task.FromResult(new SelectedOriginalMessageBoundedReadResult(
            SelectedOriginalMessageBoundedReadStatus.Unavailable, null, null, null, null));

    /// <summary>Stream one original account/message lifetime and captured immutable raw pointer.</summary>
    Task<SelectedOriginalRawMimeStreamResult> StreamOriginalSelectedRawMimeAsync(
        SelectedOriginalMessageSource source, string rawPointerWitness,
        Stream unpublishedDestination, CancellationToken cancellationToken) =>
        Task.FromResult(new SelectedOriginalRawMimeStreamResult(
            SelectedOriginalRawMimeStreamStatus.SelectionChanged, 0));

    /// <summary>
    /// Explicit bounded original raw stream. Unsupported sources return Unavailable;
    /// never fall back to the old strong or ID-only raw API. The caller owns the
    /// unpublished destination, its finite raw sink and later currentness checks.
    /// </summary>
    Task<SelectedOriginalRawMimeBoundedStreamResult> StreamOriginalSelectedRawMimeBoundedAsync(
        SelectedOriginalRawMimeBoundedStreamRequest request,
        Stream unpublishedDestination, CancellationToken cancellationToken) =>
        Task.FromResult(new SelectedOriginalRawMimeBoundedStreamResult(
            SelectedOriginalRawMimeBoundedStreamStatus.Unavailable, 0));

    Task<byte[]?> ReadLocalArchiveAttachmentAsync(LocalArchiveMessageSource source,
        AttachmentMetadata captured, int maximumBytes, CancellationToken cancellationToken) =>
        Task.FromResult<byte[]?>(null);

    Task<LocalArchiveRawMimeRead?> PrepareLocalArchiveRawMimeReadAsync(
        LocalArchiveMessageSource source, string rawPointerWitness, CancellationToken cancellationToken) =>
        Task.FromResult<LocalArchiveRawMimeRead?>(null);

    Task<MailReaderSnapshot?> ReadSelectedMessageSnapshotAsync(
        string accountId,
        string messageId,
        string localIncarnationToken,
        int maximumRawMimeBytes,
        CancellationToken cancellationToken) =>
        Task.FromException<MailReaderSnapshot?>(
            new NotSupportedException("A coherent selected-message reader is not available."));

    Task<SelectedOriginalRawMimeStreamResult> StreamSelectedOriginalRawMimeAsync(
        string accountId,
        string messageId,
        string localIncarnationToken,
        string rawPointerWitness,
        Stream unpublishedDestination,
        CancellationToken cancellationToken) =>
        Task.FromException<SelectedOriginalRawMimeStreamResult>(
            new NotSupportedException("A selected-original raw stream is not available."));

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

    /// <summary>
    /// Observe one exact original label source and requested local membership
    /// in one established-store snapshot. False means held or mismatched;
    /// this point-in-time observation does not authorize provider delivery.
    /// Unsupported query services hold by default.
    /// </summary>
    Task<bool> VerifyExactMessageLabelSnapshotAsync(
        MessageLabelEffectRequest request, CancellationToken cancellationToken) =>
        Task.FromResult(false);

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

/// <summary>A typed route for one point-in-time mailbox prefix read.</summary>
public abstract record MailQueryWindowScope
{
    public InboxPresentationMode InboxMode { get; init; } = InboxPresentationMode.Classic;
    public InboxGroupingDimension GroupedDimension { get; init; } = InboxGroupingDimension.Sender;
}

public sealed record UnifiedInboxMailQueryWindowScope : MailQueryWindowScope;

public sealed record FolderMailQueryWindowScope(string AccountId, string FolderId) : MailQueryWindowScope;

public sealed record SearchMailQueryWindowScope(MailSearchQuery Query) : MailQueryWindowScope;

/// <summary>
/// TargetRawDepth counts source-query rows, before UI post-filters or conversation grouping.
/// The store copies any mutable query collections before its first await.
/// </summary>
public sealed record MailQueryWindowRequest(MailQueryWindowScope Scope, int TargetRawDepth);

public enum MailQueryWindowStatus
{
    CompletePrefix,
    Held
}

/// <summary>
/// A complete prefix is one consistent database snapshot. Held results must not be
/// published as a refreshed list; cancellation and unexpected failures throw.
/// </summary>
public sealed record MailQueryWindowResult(
    IReadOnlyList<MailMessageSummary> Items,
    int RawRowsRead,
    long Total,
    bool HasMore,
    MailQueryWindowStatus Status,
    string? HoldReason);

/// <summary>
/// Optional capability alongside IMailQueryService, preserving existing paging implementers.
/// </summary>
public interface IMailQueryWindowService
{
    Task<MailQueryWindowResult> ReadMailWindowAsync(
        MailQueryWindowRequest request,
        CancellationToken cancellationToken);
}

/// <summary>What the local store can prove about one requested message move.</summary>
public enum MessageMoveEffectDisposition
{
    Committed,
    NoEffect,
    Unconfirmed
}

/// <summary>
/// A committed queue ID is present only after a returned SQL commit. The
/// attempted ID identifies an ambiguous queued request but is not proof that
/// its row exists. CleanupHeld never demotes a committed effect.
/// </summary>
public sealed record MessageMoveEffectResult(
    MessageMoveEffectDisposition Disposition,
    string AccountId,
    string MessageId,
    string DestinationFolderId,
    string? PreviousFolderId,
    string? CommittedQueueOperationId,
    string? AttemptedQueueOperationId,
    bool CleanupHeld,
    string? ReviewDetail)
{
    // Issued only by a typed move's exact committed SQL transaction. A row
    // incarnation alone cannot distinguish A -> B -> A folder history.
    public string? CommittedPlacementGeneration { get; init; }

    // Read before the guarded folder UPDATE in the same committed transaction
    // that produced CommittedPlacementGeneration. Only an exact acknowledged
    // restore may carry this predecessor to an earlier owned Undo receipt.
    public string? PreviousPlacementGeneration { get; init; }

    // The local account generation is observed in the same SQL transaction
    // that committed this queued placement. It cannot be recaptured at Undo.
    public string? CommittedLocalAccountGeneration { get; init; }

    // Exact confirmed IMAP route read in the original queued-move transaction.
    // The UI's provider-neutral payload may omit UIDVALIDITY; Undo must not
    // replace this source with a later latest-location query.
    public RemoteMessageLocation? CommittedImapSourceLocation { get; init; }

    // A pending original was cancelled in the same transaction as a local
    // restore. This is not a newly queued provider Restore operation.
    public string? CancelledOriginalQueueOperationId { get; init; }
    public string? AttemptedOriginalCancellationId { get; init; }
}

/// <summary>
/// Exact original queued IMAP move and local placement for an informed Undo.
/// The retained original operation carries its complete payload, issue time and
/// selected writer; current IDs or a later queue read never replace it.
/// </summary>
public sealed record PendingOriginalImapMoveUndoRequest(
    QueuedMailOperation OriginalOperation,
    string OriginalSourceFolderId,
    string OriginalDestinationFolderId,
    MessageMoveExpectedRoute OriginalRoute,
    string ExpectedLocalIncarnationToken,
    string ExpectedLocalAccountGeneration,
    string ExpectedCommittedPlacementGeneration,
    RemoteMessageLocation ExpectedCommittedImapSourceLocation);

/// <summary>
/// Captured only from the committed original Move receipt. This bounded value
/// carries queue creation and local route proof without copying the provider
/// payload into a second document. Earlier batches have no such authority.
/// </summary>
public sealed record OriginalCleaningReplayWitness(
    int Version,
    string QueueOperationId,
    MessageOperationKind Kind,
    string AccountId,
    string MessageId,
    DateTimeOffset CreatedAtUtc,
    string PayloadSha256,
    QueueCreationIdentity Writer,
    MessageMoveExpectedRoute Route,
    string DestinationFolderId,
    string LocalIncarnationToken,
    string LocalAccountGeneration,
    string CommittedPlacementGeneration)
{
    public RemoteMessageLocation? CommittedImapSourceLocation { get; init; }
}

/// <summary>
/// A Cleaning replay control changes only the exact original queue status.
/// The typed move and encrypted attempt receipt remain immutable; this request
/// must be sourced from that committed receipt.
/// </summary>
public enum OriginalCleaningReplayTransition { Pause, Resume, Cancel }

public sealed record OriginalCleaningReplayTransitionRequest(
    OriginalCleaningReplayWitness OriginalWitness,
    OriginalCleaningReplayTransition Transition);

/// <summary>
/// Committed means the exact original queue status changed before provider
/// entry. NoEffect proves this invocation changed no queue row. Unconfirmed
/// holds an entered transition whose commit outcome could not be proved.
/// CleanupHeld never retracts a known disposition or authorizes replay.
/// </summary>
public sealed record OriginalCleaningReplayTransitionResult(
    MessageMoveEffectDisposition Disposition,
    string OriginalQueueOperationId,
    bool CleanupHeld,
    string? ReviewDetail)
{
    public string? ChangedOriginalQueueOperationId { get; init; }
    public string? CancelledOriginalQueueOperationId { get; init; }
    public string? AttemptedOriginalCancellationId { get; init; }
}

/// <summary>What one exact selected-reader label change proved locally.</summary>
public enum MessageLabelEffectDisposition
{
    Committed,
    NoEffect,
    Unconfirmed
}

/// <summary>
/// Immutable original account, message, folder and label claims. The store
/// checks these together in the same transaction as the membership delta and
/// optional provider queue insertion. The provider location is a local route
/// claim, not proof that the remote provider has accepted a change.
/// </summary>
public sealed record MessageLabelEffectRequest(
    string AccountId,
    string AccountIncarnationId,
    string MessageId,
    string MessageLocalIncarnationToken,
    string SourceFolderId,
    RemoteMessageLocation SourceLocation,
    string LabelId,
    string LabelName,
    string? LabelProviderPath,
    bool Apply);

/// <summary>
/// Committed means the local membership/queue transaction returned its commit
/// acknowledgement. MembershipChanged distinguishes an actual link delta from
/// an idempotent queued action. CleanupHeld cannot retract that acknowledgement.
/// </summary>
public sealed record MessageLabelEffectResult(
    MessageLabelEffectDisposition Disposition,
    string AccountId,
    string MessageId,
    string LabelId,
    bool Apply,
    bool MembershipChanged,
    string? CommittedQueueOperationId,
    string? AttemptedQueueOperationId,
    bool CleanupHeld,
    string? ReviewDetail)
{
    /// <summary>
    /// True only when the original account and message incarnations plus the
    /// requested folder and label identities and routes were verified in one
    /// local transaction and membership was already settled there. This is
    /// not a provider receipt. Unsupported producers leave this false.
    /// </summary>
    public bool VerifiedExactAlreadySettledMembership { get; init; }
}

/// <summary>
/// The observed source row and both selected folder routes. Provider paths are
/// effective paths (provider_path, or name when absent). The store checks them
/// again in the move transaction; this is not a remote provider receipt.
/// </summary>
public sealed record MessageMoveExpectedRoute(
    string SourceFolderId,
    WellKnownFolder SourceFolderKind,
    string SourceFolderProviderPath,
    string SourceProviderMessageId,
    uint? SourceUidValidity,
    WellKnownFolder DestinationFolderKind,
    string DestinationFolderProviderPath);

public enum AutomaticMarkReadDisposition
{
    Committed,
    AlreadyRead
}

/// <summary>
/// Committed identifies this original reader's own local transaction. AlreadyRead
/// observes settled state under both original lifetimes and creates no queue row.
/// Neither disposition is a remote provider acknowledgement.
/// </summary>
public sealed record AutomaticMarkReadResult(
    SelectedOriginalMessageSource Source,
    AutomaticMarkReadDisposition Disposition,
    string? CommittedQueueOperationId);

public interface IMailCommandService
{
    /// <summary>
    /// Apply a local-only label delta under the original reader's account and
    /// message lifetimes. Legacy ID-only callers retain their own overloads.
    /// </summary>
    Task<MessageLabelEffectResult> UpdateMessageLabelWithEffectAsync(
        MessageLabelEffectRequest request, CancellationToken cancellationToken) =>
        Task.FromException<MessageLabelEffectResult>(new NotSupportedException(
            "Exact local message-label effects are not supported."));

    /// <summary>
    /// Apply one label delta and queue entry using the retained original
    /// selected writer. No nullable admission can downgrade this to local-only.
    /// </summary>
    Task<MessageLabelEffectResult> UpdateMessageLabelWithEffectAsync(
        MessageLabelEffectRequest request, QueuedMailOperation operation,
        IQueueCreationIdentityAdmission admission,
        CancellationToken cancellationToken) =>
        Task.FromException<MessageLabelEffectResult>(new NotSupportedException(
            "Exact queued message-label effects are not supported."));

    /// <summary>Durably prepares an immediate send without making it replayable.</summary>
    Task<QueuedMailOperation> PrepareImmediateSendAsync(
        QueuedMailOperation operation, string presentationGeneration, CancellationToken cancellationToken) =>
        Task.FromException<QueuedMailOperation>(new NotSupportedException("Durable Undo-send preparation is not supported."));

    /// <summary>Prepare the first held Send under the issuer-owned selected account writer.</summary>
    Task<QueuedMailOperation> PrepareImmediateSendAsync(
        QueuedMailOperation operation, string presentationGeneration,
        IQueueCreationIdentityAdmission admission, CancellationToken cancellationToken) =>
        Task.FromException<QueuedMailOperation>(new NotSupportedException(
            "Retained selected-account Undo-send preparation is not supported."));

    /// <summary>First held Send INSERT with its original live composer intent rechecked after admission.</summary>
    Task<QueuedMailOperation> PrepareImmediateSendAsync(
        QueuedMailOperation operation, string presentationGeneration,
        IQueueCreationIdentityAdmission admission, Func<bool> originalIntent,
        CancellationToken cancellationToken) =>
        Task.FromException<QueuedMailOperation>(new NotSupportedException(
            "Original-intent Undo-send preparation is not supported."));

    /// <summary>Replaces a held presentation token; stale presenters can no longer release.</summary>
    Task<bool> RenewHeldSendPresentationAsync(
        string operationId, string expectedGeneration, string newGeneration, CancellationToken cancellationToken) =>
        Task.FromException<bool>(new NotSupportedException("Durable Undo-send presentation is not supported."));

    /// <summary>Releases only the exact held generation after its acknowledged visible interval.</summary>
    Task<bool> ReleaseHeldSendAsync(
        string operationId, string presentationGeneration, DateTimeOffset releasedAt, CancellationToken cancellationToken) =>
        Task.FromException<bool>(new NotSupportedException("Durable Undo-send release is not supported."));


    Task<QueuedMailOperation> QueueOperationAsync(
        QueuedMailOperation operation,
        CancellationToken cancellationToken);

    /// <summary>One generic provider queue write under an issuer-retained selected connection.</summary>
    Task<QueuedMailOperation> QueueOperationAsync(
        QueuedMailOperation operation, IQueueCreationIdentityAdmission admission,
        CancellationToken cancellationToken) =>
        Task.FromException<QueuedMailOperation>(new NotSupportedException(
            "Retained selected-account queue admission is not supported."));

    /// <summary>
    /// Apply every safe action for one message under one retained rules-file
    /// admission and one mail-store transaction. Ordinary commands do not use
    /// this authority. Unsupported implementations fail closed.
    /// </summary>
    Task<RuleApplyResult> ApplyMailRulePlanAsync(
        IRetainedMailRuleDocumentAdmission admission,
        RuleApplyMessagePlan plan,
        CancellationToken cancellationToken) =>
        Task.FromException<RuleApplyResult>(new NotSupportedException("Conditional rule Apply is not supported."));

    /// <summary>
    /// Apply one rule plan under its retained rules document and, for every
    /// provider queue insert, the issuer-owned selected account writer.
    /// A null account admission permits only plans with no provider queue work.
    /// </summary>
    Task<RuleApplyResult> ApplyMailRulePlanAsync(
        IRetainedMailRuleDocumentAdmission admission,
        RuleApplyMessagePlan plan,
        IQueueCreationIdentityAdmission? queueAdmission,
        CancellationToken cancellationToken) =>
        Task.FromException<RuleApplyResult>(new NotSupportedException(
            "Retained selected-account rule Apply is not supported."));

    /// <summary>
    /// Reserve a caller-created original execution and atomically commit its
    /// supplied one-account roster, local changes, queue operations, placement
    /// facts and terminal journal receipt. The caller must separately prove
    /// that its roster covers the whole original preview. Unsupported stores
    /// fail closed.
    /// </summary>
    Task<RuleOriginalApplyResult> ApplyOriginalMailRuleExecutionAsync(
        IRetainedMailRuleDocumentAdmission admission,
        RuleOriginalApplyRequest request,
        IQueueCreationIdentityAdmission? queueAdmission,
        CancellationToken cancellationToken) =>
        Task.FromException<RuleOriginalApplyResult>(new NotSupportedException(
            "Whole-original rule Apply is not supported."));

    /// <summary>One explicit whole-original move Undo. Unsupported adapters never use per-row restores.</summary>
    Task<RuleOriginalUndoPreparation> PrepareOriginalMailRuleUndoAsync(
        RuleOriginalUndoSourceRequest source, IQueueCreationIdentityAdmission? queueAdmission,
        CancellationToken cancellationToken) => Task.FromResult(new RuleOriginalUndoPreparation(null,
            "The complete original move Undo preparation is unsupported."));

    Task<RuleOriginalUndoResult> RestoreOriginalMailRuleMovesAsync(
        RuleOriginalUndoRequest request, IQueueCreationIdentityAdmission? queueAdmission,
        CancellationToken cancellationToken) =>
        Task.FromException<RuleOriginalUndoResult>(new NotSupportedException("Whole-original Rules move Undo is not supported."));

    // Separate explicit v2 capture-only history. Missing adapters fail closed;
    // this method never supplies an eligible plan or invokes mail effects.
    Task<RuleOriginalHistoryListing> ListOriginalMailRuleHistoryAsync(CancellationToken cancellationToken) =>
        throw new NotSupportedException("Original history Review is not configured.");
    Task<RuleOriginalHistoryListing> ReviewOriginalMailRuleHistoryAsync(
        RuleOriginalHistoryReviewRequest request, CancellationToken cancellationToken) =>
        throw new NotSupportedException("Original history Review is not configured.");

    Task<RuleOriginalPreviewCaptureResult> RecordOriginalMailRulePreviewCaptureAsync(
        IRetainedMailRuleDocumentAdmission admission, string executionId,
        RuleOriginalEncodedPreviewCapture capture, CancellationToken cancellationToken) =>
        throw new NotSupportedException("Original no-effect capture history is not implemented.");


    /// <summary>
    /// Atomically insert a fresh read/flag operation and apply its local projection,
    /// including folder counts. Existing operation IDs reject rather than revive
    /// claimed or completed work. Unsupported implementations must not split commits.
    /// </summary>
    Task<QueuedMailOperation> ApplyMessageStateOperationAsync(
        QueuedMailOperation operation,
        CancellationToken cancellationToken) =>
        Task.FromException<QueuedMailOperation>(new NotSupportedException("Atomic message-state commands are not supported."));

    /// <summary>
    /// Apply one read/flag operation and its local projection under the
    /// issuer-retained selected account writer through the SQLite commit.
    /// </summary>
    Task<QueuedMailOperation> ApplyMessageStateOperationAsync(
        QueuedMailOperation operation, IQueueCreationIdentityAdmission admission,
        CancellationToken cancellationToken) =>
        Task.FromException<QueuedMailOperation>(new NotSupportedException(
            "Retained selected-account message-state admission is not supported."));

    /// <summary>
    /// Apply one explicit selected-row read or flag change only if the original
    /// account, row, source route and clicked state still match in one local
    /// transaction. A returned commit is local/queue acknowledgement only.
    /// </summary>
    Task<MessageStateEffectResult> ApplyOriginalMessageStateEffectAsync(
        MessageStateEffectRequest request, CancellationToken cancellationToken) =>
        Task.FromException<MessageStateEffectResult>(new NotSupportedException(
            "Exact local selected-row state effects are not supported."));

    /// <summary>Queued form of the same original state transaction.</summary>
    Task<MessageStateEffectResult> ApplyOriginalMessageStateEffectAsync(
        MessageStateEffectRequest request, QueuedMailOperation operation,
        IQueueCreationIdentityAdmission admission, CancellationToken cancellationToken) =>
        Task.FromException<MessageStateEffectResult>(new NotSupportedException(
            "Exact queued selected-row state effects are not supported."));

    /// <summary>Explicit subscription-current actions. The actual retained
    /// file publisher, fresh original source/protection and SAME original state
    /// or Move transaction are required. A returned queue receipt is not a
    /// provider acknowledgement. Unsupported implementations hold.</summary>
    Task<MailSubscriptionCurrentActionEffectResult> ApplyOriginalSubscriptionCurrentActionsAsync(
        MailSubscriptionCurrentActionEffectRequest request,
        IQueueCreationIdentityAdmission? admission, CancellationToken cancellationToken) =>
        Task.FromException<MailSubscriptionCurrentActionEffectResult>(new NotSupportedException(
            "Original subscription current actions are unavailable."));

    /// <summary>
    /// Mark one original local row read only if it is still unread in the state
    /// transaction. Deliver its committed receipt before resource cleanup can
    /// fault; AlreadyRead never invokes the callback or creates a new command.
    /// </summary>
    Task<AutomaticMarkReadResult> MarkOriginalMessageReadIfUnreadAsync(
        SelectedOriginalMessageSource source,
        Action<AutomaticMarkReadResult> onDurableCommit,
        CancellationToken cancellationToken) =>
        Task.FromException<AutomaticMarkReadResult>(new NotSupportedException(
            "Original local automatic mark-read is not supported."));

    /// <summary>
    /// Use the retained selected writer and original state transaction to insert
    /// one automatic read command only while both original lifetimes match and
    /// the row is unread. A committed callback belongs only to this own effect.
    /// </summary>
    Task<AutomaticMarkReadResult> MarkOriginalMessageReadIfUnreadAsync(
        SelectedOriginalMessageSource source, QueuedMailOperation operation,
        IQueueCreationIdentityAdmission admission,
        Action<AutomaticMarkReadResult> onDurableCommit,
        CancellationToken cancellationToken) =>
        Task.FromException<AutomaticMarkReadResult>(new NotSupportedException(
            "Original queued automatic mark-read is not supported."));

    /// <summary>
    /// Atomically enqueue a move/archive/trash/restore and relocate its local message.
    /// Validate destination/account and payload together, preserving the original
    /// provider location. Return the previous local folder from that transaction.
    /// </summary>
    Task<string> ApplyMessageMoveOperationAsync(
        QueuedMailOperation operation,
        string destinationFolderId,
        CancellationToken cancellationToken) =>
        Task.FromException<string>(new NotSupportedException("Atomic message-move commands are not supported."));

    /// <summary>Apply one move under the selected account writer through queue insertion and local relocation.</summary>
    Task<string> ApplyMessageMoveOperationAsync(
        QueuedMailOperation operation, string destinationFolderId,
        IQueueCreationIdentityAdmission admission, CancellationToken cancellationToken) =>
        Task.FromException<string>(new NotSupportedException(
            "Retained selected-account message-move admission is not supported."));

    /// <summary>
    /// Opt-in move receipt for the selected local row incarnation. A returned
    /// Committed result survives later store cleanup faults; a generic fault
    /// before commit acknowledgement is Unconfirmed. Existing callers keep
    /// the original string-returning API.
    /// </summary>
    Task<MessageMoveEffectResult> ApplyMessageMoveOperationWithEffectAsync(
        QueuedMailOperation operation, string destinationFolderId,
        string expectedLocalIncarnationToken, MessageMoveExpectedRoute expectedRoute,
        IQueueCreationIdentityAdmission admission, CancellationToken cancellationToken) =>
        Task.FromException<MessageMoveEffectResult>(new NotSupportedException(
            "Typed selected-account message-move effects are not supported."));

    /// <summary>An approved Cleaning Move also compares its original local
    /// account generation inside the queue-insert and placement transaction.</summary>
    Task<MessageMoveEffectResult> ApplyMessageMoveOperationWithEffectAsync(
        QueuedMailOperation operation, string destinationFolderId,
        string expectedLocalIncarnationToken, MessageMoveExpectedRoute expectedRoute,
        MailProviderKind expectedProviderKind, string expectedLocalAccountGeneration,
        IQueueCreationIdentityAdmission admission, CancellationToken cancellationToken) =>
        Task.FromException<MessageMoveEffectResult>(new NotSupportedException(
            "Account-generation-bound selected move effects are not supported."));

    /// <summary>Transient exact-list/protection comparison at the original local placement/queue commit, not provider replay.</summary>
    Task<MessageMoveEffectResult> ApplyMessageMoveOperationWithEffectAsync(
        QueuedMailOperation operation, string destinationFolderId,
        string expectedLocalIncarnationToken, MessageMoveExpectedRoute expectedRoute,
        MailProviderKind expectedProviderKind, string expectedLocalAccountGeneration,
        OriginalMailingListCleaningExpectation expectedCleaning,
        IQueueCreationIdentityAdmission admission, CancellationToken cancellationToken) =>
        Task.FromException<MessageMoveEffectResult>(new NotSupportedException(
            "Original exact-list guarded queued moves are not supported."));

    /// <summary>
    /// Restore one exact committed placement through the caller's retained
    /// selected writer. The owner must compare it to the original admission;
    /// this store checks account lifetime and placement generation inside the
    /// same queue-insert/local-move transaction.
    /// </summary>
    /// <summary>Explicit frozen child opt-in; default hosts issue no admission.</summary>
    Task<MessageMoveEffectResult> ApplyMessageMoveOperationWithEffectAsync(
        QueuedMailOperation operation,string destinationFolderId,string expectedLocalIncarnationToken,
        MessageMoveExpectedRoute expectedRoute,MailProviderKind expectedProviderKind,string expectedLocalAccountGeneration,
        OriginalMailingListFrozenMoveExpectation expectedFrozen,IQueueCreationIdentityAdmission admission,
        CancellationToken cancellationToken) => Task.FromException<MessageMoveEffectResult>(
            new NotSupportedException("Linked frozen Cleaning queued moves are unavailable."));

    Task<MessageMoveEffectResult> RestoreMessageMoveOperationWithEffectAsync(
        QueuedMailOperation operation, string destinationFolderId,
        string expectedAccountIncarnationId, string expectedLocalIncarnationToken,
        string expectedPlacementGeneration, MessageMoveExpectedRoute expectedRoute,
        IQueueCreationIdentityAdmission admission, CancellationToken cancellationToken) =>
        Task.FromException<MessageMoveEffectResult>(new NotSupportedException(
            "Exact queued message-move restore is not supported."));

    /// <summary>
    /// Atomically cancel one exact never-claimed original IMAP move and restore
    /// its exact local placement. Processing, retried, ambiguous and provider-
    /// entered originals remain held. No provider Restore is queued.
    /// </summary>
    Task<MessageMoveEffectResult> CancelPendingOriginalImapMoveAndRestoreWithEffectAsync(
        PendingOriginalImapMoveUndoRequest request,
        IQueueCreationIdentityAdmission admission,
        CancellationToken cancellationToken) =>
        Task.FromException<MessageMoveEffectResult>(new NotSupportedException(
            "Exact pending-original IMAP move Undo is not supported."));

    /// <summary>
    /// Change only the exact original never-entered Cleaning provider request.
    /// This API does not alter local message placement or write batch history.
    /// A later App caller must bind the request to an admitted original receipt.
    /// </summary>
    Task<OriginalCleaningReplayTransitionResult> ChangeOriginalCleaningReplayWithEffectAsync(
        OriginalCleaningReplayTransitionRequest request,
        IQueueCreationIdentityAdmission admission,
        CancellationToken cancellationToken) =>
        Task.FromException<OriginalCleaningReplayTransitionResult>(new NotSupportedException(
            "Exact original Cleaning replay transition is not supported."));

    /// <summary>One original message's remaining selected Read/Move queued
    /// sync, using distinct typed witnesses and the SAME retained issuer and
    /// native transaction. A public source value is not a provider/effect grant.</summary>
    Task<MailSubscriptionReplayRowTransitionResult> ChangeOriginalSubscriptionReplayWithEffectAsync(
        MailSubscriptionReplayTransitionRequest request,
        IQueueCreationIdentityAdmission admission,
        CancellationToken cancellationToken) =>
        Task.FromException<MailSubscriptionReplayRowTransitionResult>(new NotSupportedException(
            "Exact subscription sync control is unavailable."));

    /// <summary>
    /// Apply/remove one same-account label without replacing other memberships.
    /// Pass null for a local-only label change. Provider-backed queue creation
    /// requires the retained selected-account overload below.
    /// </summary>
    Task UpdateMessageLabelAsync(
        string messageId,
        string labelId,
        bool apply,
        QueuedMailOperation? operation,
        CancellationToken cancellationToken) =>
        Task.FromException(new NotSupportedException("Atomic message-label commands are not supported."));

    /// <summary>
    /// Apply/remove one provider-backed label and insert its matching operation
    /// under the issuer-retained selected account writer through the local commit.
    /// </summary>
    Task UpdateMessageLabelAsync(
        string messageId,
        string labelId,
        bool apply,
        QueuedMailOperation operation,
        IQueueCreationIdentityAdmission admission,
        CancellationToken cancellationToken) =>
        Task.FromException(new NotSupportedException(
            "Retained selected-account message-label admission is not supported."));

    /// <summary>
    /// Save a new local draft, its attachment metadata and its fresh provider queue
    /// entry in one transaction after preparing attachment content. Reject existing
    /// message/operation IDs and a destination that no longer matches the payload.
    /// </summary>
    Task<QueuedMailOperation> SaveDraftOperationAsync(
        QueuedMailOperation operation,
        string draftFolderId,
        CancellationToken cancellationToken) =>
        Task.FromException<QueuedMailOperation>(new NotSupportedException("Atomic draft saving is not supported."));

    /// <summary>
    /// Publish a fresh draft using the caller's stable original operation identity.
    /// Persist the complete attachment plan before file I/O and commit the draft,
    /// initial queue entry and terminal result together. Exact original-request
    /// retry may finalize a complete zero-attachment Planned journal after fresh
    /// scope/identity admission; attachment plans remain Pending without native
    /// object ownership proof. It must never republish a held attempt or adopt
    /// existing legacy rows. Unsupported stores must not fall back to the
    /// unjournaled save API. An ordinary commit exception remains uncertain.
    /// </summary>
    Task<DraftPublicationResult> PublishDraftOperationAsync(
        QueuedMailOperation operation,
        string draftFolderId,
        CancellationToken cancellationToken) =>
        Task.FromException<DraftPublicationResult>(new NotSupportedException("Durable draft publication is not supported."));

    /// <summary>A general selected-account admission is not bound to the
    /// original draft IDs; it cannot start an original draft publication.</summary>
    Task<DraftPublicationResult> PublishDraftOperationAsync(
        QueuedMailOperation operation, string draftFolderId,
        IQueueCreationIdentityAdmission admission, CancellationToken cancellationToken) =>
        Task.FromException<DraftPublicationResult>(new InvalidOperationException(
            "Draft publication requires an issuer-owned admission bound to the original draft IDs."));

    /// <summary>Retain the original issuer-minted draft-ID writer through the first
    /// Planned journal and initial draft/queue transaction.</summary>
    Task<DraftPublicationResult> PublishDraftOperationAsync(
        QueuedMailOperation operation, string draftFolderId,
        IDraftPublicationCreationAdmission admission, CancellationToken cancellationToken) =>
        Task.FromException<DraftPublicationResult>(new NotSupportedException("Retained draft publication is not supported."));

    /// <summary>
    /// Read the exact historical publication-journal outcome without publishing or renewing
    /// authority. Unknown does not exclude a separate pre-preparation cancellation
    /// fence; repeat Abandon with the complete original request to reconcile that.
    /// Require the original account/operation identity; retained evidence
    /// may survive deletion of its live account, queue and message. Invalid evidence
    /// is a failure, not absence. No foreign account identity may be disclosed.
    /// </summary>
    Task<DraftPublicationObservation> ObserveDraftPublicationAsync(
        string accountId,
        string operationId,
        CancellationToken cancellationToken) =>
        Task.FromException<DraftPublicationObservation>(new NotSupportedException("Draft publication observation is not supported."));

    /// <summary>
    /// Compare the complete original request and any retained plan. Matching
    /// Planned history becomes Held(Cancelled); a new or exact retained fence
    /// before preparation is Prevented. Preserve all plans, files and terminal
    /// history. Unresolved legacy occupancy is NotObserved, not proof of
    /// cancellation or permission to discard recovery. No legacy fallback or
    /// current live-account requirement is permitted; commit exceptions remain
    /// uncertain and must be reconciled using the original intent.
    /// </summary>
    Task<DraftPublicationAbandonmentResult> AbandonDraftPublicationAsync(
        QueuedMailOperation original,
        string draftFolderId,
        CancellationToken cancellationToken) =>
        Task.FromException<DraftPublicationAbandonmentResult>(new NotSupportedException("Draft publication abandonment is not supported."));

    /// <summary>A general selected-account admission cannot mint an original draft fence.</summary>
    Task<DraftPublicationAbandonmentResult> AbandonDraftPublicationAsync(
        QueuedMailOperation original, string draftFolderId,
        IQueueCreationIdentityAdmission admission, CancellationToken cancellationToken) =>
        Task.FromException<DraftPublicationAbandonmentResult>(new InvalidOperationException(
            "Draft cancellation requires an issuer-owned admission bound to the original draft IDs."));

    /// <summary>Retain the original issuer-minted draft-ID writer through a first cancellation-fence commit.</summary>
    Task<DraftPublicationAbandonmentResult> AbandonDraftPublicationAsync(
        QueuedMailOperation original, string draftFolderId,
        IDraftPublicationCreationAdmission admission, CancellationToken cancellationToken) =>
        Task.FromException<DraftPublicationAbandonmentResult>(new NotSupportedException("Retained draft abandonment is not supported."));

    /// <summary>Legacy ID-only entry point; implementations must reject a write without captured account ownership.</summary>
    Task UpdateMessageStateAsync(
        string messageId,
        bool? isRead,
        bool? isFlagged,
        CancellationToken cancellationToken);

    /// <summary>Account-only entry point retained for compatibility; a local state write also needs a row incarnation.</summary>
    Task UpdateMessageStateAsync(
        string accountId,
        string messageId,
        bool? isRead,
        bool? isFlagged,
        CancellationToken cancellationToken) =>
        Task.FromException(new NotSupportedException("An account-bound local state change also requires a row incarnation."));

    /// <summary>Change a local message only while its account and observed row incarnation still match.</summary>
    Task UpdateMessageStateAsync(
        string accountId,
        string messageId,
        string localIncarnationToken,
        bool? isRead,
        bool? isFlagged,
        CancellationToken cancellationToken) =>
        Task.FromException(new InvalidOperationException("Incarnation-bound local state changes are not supported."));

    Task MoveMessageToFolderAsync(
        string messageId,
        string folderId,
        CancellationToken cancellationToken);

    /// <summary>
    /// Opt-in account-bound local-only move receipt for the selected local
    /// row incarnation. Its pre-update admission can prove NoEffect; an
    /// unacknowledged commit remains Unconfirmed.
    /// </summary>
    Task<MessageMoveEffectResult> MoveMessageToFolderWithEffectAsync(
        string accountId, string messageId, string destinationFolderId,
        string expectedLocalIncarnationToken, MessageMoveExpectedRoute expectedRoute,
        CancellationToken cancellationToken) =>
        Task.FromException<MessageMoveEffectResult>(new NotSupportedException(
            "Typed account-bound local message-move effects are not supported."));

    /// <summary>
    /// Exact account-and-row-lifetime variant for a newly captured local-only
    /// move. Implementations must compare both lifetimes in the same store
    /// transaction as the route and update. The older overload remains for
    /// existing callers and is not used as an Undo/source-lifetime fallback.
    /// </summary>
    Task<MessageMoveEffectResult> MoveMessageToFolderWithEffectAsync(
        string accountId, string expectedAccountIncarnationId,
        string messageId, string destinationFolderId,
        string expectedLocalIncarnationToken, MessageMoveExpectedRoute expectedRoute,
        CancellationToken cancellationToken) =>
        Task.FromException<MessageMoveEffectResult>(new NotSupportedException(
            "Typed account-and-row-lifetime local message moves are not supported."));

    /// <summary>An approved Cleaning Move also checks its original local
    /// account generation in the local placement transaction.</summary>
    Task<MessageMoveEffectResult> MoveMessageToFolderWithEffectAsync(
        string accountId, string? expectedAccountIncarnationId,
        string messageId, string destinationFolderId,
        string expectedLocalIncarnationToken, MessageMoveExpectedRoute expectedRoute,
        MailProviderKind expectedProviderKind,
        string expectedLocalAccountGeneration, CancellationToken cancellationToken) =>
        Task.FromException<MessageMoveEffectResult>(new NotSupportedException(
            "Account-generation-bound local message moves are not supported."));

    /// <summary>Transient exact-list/protection comparison inside the original local placement transaction.</summary>
    Task<MessageMoveEffectResult> MoveMessageToFolderWithEffectAsync(
        string accountId, string? expectedAccountIncarnationId,
        string messageId, string destinationFolderId,
        string expectedLocalIncarnationToken, MessageMoveExpectedRoute expectedRoute,
        MailProviderKind expectedProviderKind, string expectedLocalAccountGeneration,
        OriginalMailingListCleaningExpectation expectedCleaning, CancellationToken cancellationToken) =>
        Task.FromException<MessageMoveEffectResult>(new NotSupportedException(
            "Original exact-list guarded local moves are not supported."));

    /// <summary>Explicit frozen child opt-in; default hosts issue no admission.</summary>
    Task<MessageMoveEffectResult> MoveMessageToFolderWithEffectAsync(
        string accountId,string? expectedAccountIncarnationId,string messageId,string destinationFolderId,
        string expectedLocalIncarnationToken,MessageMoveExpectedRoute expectedRoute,
        MailProviderKind expectedProviderKind,string expectedLocalAccountGeneration,
        OriginalMailingListFrozenMoveExpectation expectedFrozen,CancellationToken cancellationToken) =>
        Task.FromException<MessageMoveEffectResult>(new NotSupportedException("Linked frozen Cleaning moves are unavailable."));

    /// <summary>
    /// Local-only restore of the exact acknowledged folder placement; no
    /// current ID/folder lookup can upgrade a legacy Undo to this receipt.
    /// </summary>
    Task<MessageMoveEffectResult> RestoreMessageToFolderWithEffectAsync(
        string accountId, string expectedAccountIncarnationId,
        string messageId, string destinationFolderId,
        string expectedLocalIncarnationToken, string expectedPlacementGeneration,
        MessageMoveExpectedRoute expectedRoute, CancellationToken cancellationToken) =>
        Task.FromException<MessageMoveEffectResult>(new NotSupportedException(
            "Exact local message-move restore is not supported."));
}

public interface IPersonalInformationService
{
    /// <summary>
    /// Acquire every contact admitted to combined presentation in one consistent,
    /// bounded read snapshot. Legacy sample identity candidates remain stored
    /// for separate review and are not counted as visible contacts. A held result
    /// cannot be used to claim an empty or complete scan.
    /// </summary>
    Task<ContactScanResult> ReadCompleteContactScanAsync(
        ContactScanLimits limits, CancellationToken cancellationToken) =>
        Task.FromException<ContactScanResult>(
            new NotSupportedException("Complete contact scan is unavailable."));

    /// <summary>
    /// Conditionally merge exact, complete contact rows in one local transaction.
    /// Stale means an observed row changed or disappeared; Held means that its
    /// ownership or provider link cannot be merged safely. A thrown commit
    /// error may have an unknown outcome and requires a fresh read.
    /// </summary>
    Task<ContactMergeAdmissionDisposition> ApplyContactMergeIfCurrentAsync(
        ContactMergeAdmissionRequest request, CancellationToken cancellationToken) =>
        Task.FromException<ContactMergeAdmissionDisposition>(
            new NotSupportedException("Conditional contact merge is unavailable."));

    /// <summary>
    /// Change only the local favorite bit when the observed contact identity and
    /// prior favorite value still match. A provider-owned card must not be
    /// round-tripped through the generic full-row upsert for this local action.
    /// </summary>
    Task<ContactFavoriteUpdateDisposition> SetContactFavoriteIfCurrentAsync(
        Contact expectedContact, bool isFavorite, CancellationToken cancellationToken) =>
        Task.FromException<ContactFavoriteUpdateDisposition>(
            new NotSupportedException("Conditional contact favorite update is unavailable."));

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

    /// <summary>Acquire every calendar source row admitted to combined presentation in an explicit scope, or fail without a partial snapshot. Legacy sample identity candidates remain stored for separate review.</summary>
    Task<CalendarSourceReadResult> ReadCalendarOccurrenceSourcesAsync(
        CalendarOccurrenceSourceScope scope, CalendarSourceReadLimits limits, CancellationToken cancellationToken) =>
        Task.FromException<CalendarSourceReadResult>(new NotSupportedException("Complete calendar source acquisition is unavailable."));

    /// <summary>
    /// Observe an exact selected local root or child and its complete local family
    /// with row versions in one read transaction. The family cap is 4096 rows
    /// including its root, further bounded by the supplied source limits.
    /// Failure returns no context; unsupported readers never substitute unguarded reads.
    /// </summary>
    Task<CalendarMutationContextResult> ReadLocalCalendarMutationContextAsync(
        string selectedEventId, CalendarSourceReadLimits limits, CancellationToken cancellationToken) =>
        Task.FromException<CalendarMutationContextResult>(new NotSupportedException("Versioned local calendar family acquisition is unavailable."));

    /// <summary>
    /// Apply one explicit local calendar mutation against its originally observed
    /// complete-family guard. Implementations capture and validate borrowed input
    /// under bounded policy before work; unsupported stores must never delegate
    /// to unconditional upsert/delete. Storage/commit failure may have an unknown
    /// outcome; a post-commit cleanup failure carries its acknowledged result.
    /// </summary>
    Task<LocalCalendarMutationResult> ApplyLocalCalendarMutationAsync(
        LocalCalendarMutationRequest request, CancellationToken cancellationToken) =>
        Task.FromException<LocalCalendarMutationResult>(new NotSupportedException("Conditional local calendar mutation is unavailable."));

    /// <summary>Exact local ID and source-account lookup. Missing or differently owned rows return null.</summary>
    Task<ProviderCalendarEventIdentity?> GetProviderCalendarEventIdentityAsync(
        string eventId, string accountId, CancellationToken cancellationToken) =>
        Task.FromException<ProviderCalendarEventIdentity?>(new NotSupportedException("Exact provider calendar identity lookup is unavailable."));

    /// <summary>Remove only the still-matching mapping and same-account children after acknowledged provider deletion.</summary>
    Task<bool> DeleteProviderCalendarEventIfMatchingAsync(
        ProviderCalendarEventIdentity expected, CancellationToken cancellationToken) =>
        Task.FromException<bool>(new NotSupportedException("Conditional provider calendar removal is unavailable."));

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

    Task MarkReminderSnapshotsNotifiedAsync(
        IReadOnlyCollection<LocalTaskReminderSnapshot> reminders,
        DateTimeOffset notifiedAtUtc,
        CancellationToken cancellationToken);

    Task ReplaceNativeReminderSnapshotScheduleStateAsync(
        IReadOnlyDictionary<LocalTaskReminderSnapshot, DateTimeOffset> scheduledForByReminder,
        DateTimeOffset acceptedAtUtc,
        IReadOnlyCollection<LocalTaskReminderSnapshot> observedScheduledReminders,
        IReadOnlyCollection<LocalTaskReminderSnapshot>? retainedReminders,
        CancellationToken cancellationToken);

    Task DeleteAsync(
        string taskId,
        CancellationToken cancellationToken);
}

// Optional catalogue and conditional content capability of the original Task store.
// The exact observed row/list is compared inside its existing lock/transaction.
public sealed record LocalTaskWorkspacePage(PageResult<LocalTaskItem> Tasks, IReadOnlyList<LocalTaskList> Lists);
public sealed record LocalTaskWorkspaceSave(LocalTaskItem Task, IReadOnlyList<LocalTaskList>? Lists);

public interface ILocalTaskListStore
{
    Task<IReadOnlyList<LocalTaskList>> ListTaskListsAsync(CancellationToken cancellationToken);
    Task<LocalTaskWorkspacePage> SearchTaskListsAsync(LocalTaskQuery query, PageRequest page, CancellationToken cancellationToken);
    Task<LocalTaskList> CreateTaskListAsync(LocalTaskListDraft draft, CancellationToken cancellationToken);
    Task<LocalTaskList> RenameTaskListAsync(LocalTaskList expected, string name, CancellationToken cancellationToken);
    Task<bool> RemoveTaskListIfCurrentAsync(LocalTaskList expected, CancellationToken cancellationToken);
    Task<LocalTaskWorkspaceSave> SaveTaskWithListsAsync(LocalTaskItem? expected, LocalTaskDraft draft, CancellationToken cancellationToken);
}

/// <summary>
/// Optional, fail-closed mutation authority for an already observed local task.
/// Implementations compare the complete immutable expected row within the same
/// storage lock or transaction that performs the effect. A null or false result
/// means the observed row no longer matched; callers must obtain a new row
/// before asking the user to retry. This is not a whole-store incarnation proof.
/// </summary>
public interface ILocalTaskConditionalMutationStore
{
    Task<LocalTaskItem?> TrySetStatusIfCurrentAsync(
        LocalTaskItem expected, LocalTaskStatus status,
        CancellationToken cancellationToken);

    Task<LocalTaskItem?> TryRequestWritebackReviewIfCurrentAsync(
        LocalTaskItem expected, string? providerAccountId,
        CancellationToken cancellationToken);

    Task<LocalTaskItem?> TryKeepLocalIfCurrentAsync(
        LocalTaskItem expected, CancellationToken cancellationToken);

    Task<bool> TryDeleteIfCurrentAsync(
        LocalTaskItem expected, CancellationToken cancellationToken);
}

/// <summary>
/// Optional acknowledgment of each original reminder generation marked notified
/// under the store's existing mutation lock/transaction. Missing, changed,
/// duplicate or legacy unknown generations cannot acknowledge the full batch.
/// The existing void API does not supply this effect acknowledgment.
/// </summary>
public interface ILocalTaskReminderNotificationCommitStore
{
    Task<LocalTaskReminderNotificationCommitReceipt> MarkReminderSnapshotsNotifiedWithReceiptAsync(
        IReadOnlyCollection<LocalTaskReminderSnapshot> reminders,
        DateTimeOffset notifiedAtUtc,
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
    LocalTaskNativeScheduleFilter NativeSchedule = LocalTaskNativeScheduleFilter.Any)
{
    // Optional query facets compose before counting/paging. Original positional
    // construction and reminder/native consumers retain their existing defaults.
    public LocalTaskStatus? Status { get; init; }
    // Null means All; None is an exact unprioritized-task facet.
    public LocalTaskPriority? Priority { get; init; }
    // Null means All lists; a filter with a null ID means No list.
    public LocalTaskListFilter? List { get; init; }
    public DateTimeOffset? DueAtOrAfterUtc { get; init; }
    public DateTimeOffset? DueBeforeUtc { get; init; }
    // Optional exact persisted task identity, never a mutable row-version grant.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public LocalTaskReference? ExactReference { get; init; }
}

public interface IAgentAuditStore
{
    Task AppendAgentAuditEventAsync(
        AgentAuditEvent auditEvent,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<AgentAuditEvent>> ListAgentAuditEventsAsync(
        int limit,
        CancellationToken cancellationToken);
}
