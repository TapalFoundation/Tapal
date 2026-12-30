using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Core.Intelligence;

namespace Tapal.Data.Store;

public sealed record TapalStoreOptions(
    string DatabasePath,
    string BlobRoot,
    bool EncryptAtRest,
    bool EnableFullTextSearch,
    string EncryptionKeyName = "tapal.local-store.key")
{
    // Selected established-profile routing data only, never continuity/effect
    // authority. Every operation holds if DB/key/root or epoch is unavailable.
    public RuleContinuityProfileBinding? RequiredExistingProfile { get; init; }
}

public sealed record StoreHealth(
    bool DatabaseAvailable,
    bool FullTextSearchAvailable,
    bool EncryptionAvailable,
    string Summary);

public static class AccountBoundMailExportLimits
{
    public const int MaximumArtifactBytes = SelectedOriginalMessageReadLimits.MaximumRawMimeObservationBytes;
}

/// <summary>A local label write for one captured account lifetime; no provider effect is implied.</summary>
public enum OriginalAccountLabelSaveDisposition
{
    Acknowledged,
    HeldOriginalChanged,
    HeldIdentityConflict,
    HeldInvalidInput,
    HeldUnsupported
}

public sealed record OriginalAccountLabelSaveResult(
    string AccountId, string AccountIncarnationId, string LabelId,
    OriginalAccountLabelSaveDisposition Disposition,
    string? CleanupFaultType = null);

public enum OriginalAccountLabelViewDisposition
{
    VerifiedOriginalSnapshot,
    HeldOriginalChanged,
    HeldUnsupported
}

public sealed record OriginalAccountLabelViewResult(
    string AccountId, string AccountIncarnationId, string LabelId,
    OriginalAccountLabelViewDisposition Disposition);

public sealed record AccountLocalDataSummary(
    bool AccountExists,
    long FolderCount,
    long MessageCount,
    long AttachmentCount,
    long AttachmentBytes,
    long PendingOperationCount,
    long SyncCheckpointCount,
    long ContactCount = 0,
    long CalendarEventCount = 0);

public sealed record AccountLocalDataDeletionResult(
    bool AccountExisted,
    long DeletedFolderCount,
    long DeletedMessageCount,
    long DeletedAttachmentCount,
    long DeletedAttachmentBytes,
    long DeletedPendingOperationCount,
    long DeletedSyncCheckpointCount,
    int DeletedBlobFileCount,
    long DeletedContactCount = 0,
    long DeletedCalendarEventCount = 0)
{
    /// <summary>Captured references awaiting ownership-safe reclamation; not a count of distinct files.</summary>
    public long DeferredBlobReferenceCount { get; init; }
    public bool BlobCleanupDeferred => DeferredBlobReferenceCount > 0;
    // DeletedAttachmentBytes describes removed attachment metadata. It does not
    // measure reclaimed physical storage; DeletedBlobFileCount reports file removals.
}

public sealed record AccountPersonalInformationDeletionResult(
    long DeletedContactCount,
    long DeletedCalendarEventCount,
    int DeletedPhotoCount = 0,
    int DeletedPhotoMetadataCount = 0,
    int DeletedMergeResolutionCount = 0,
    bool PhotoCleanupDeferred = false,
    int RemainingPhotoFiles = 0);

/// <summary>A single SQLite snapshot of a local row and its removal scope.</summary>
public sealed record AccountRemovalLocalObservation(
    MailAccount Account,
    AccountLocalDataSummary LocalData,
    string LocalGeneration);

/// <summary>
/// Optional conditional removal capability. Implementations must compare the
/// local generation inside the transaction that performs each SQL mutation.
/// </summary>
public interface IAccountRemovalGenerationStore
{
    Task<AccountRemovalLocalObservation?> ObserveAccountRemovalAsync(
        string accountId, CancellationToken cancellationToken);

    Task SetAccountEnabledForRemovalAsync(
        string accountId, string expectedGeneration, bool isEnabled, CancellationToken cancellationToken);

    Task<AccountPersonalInformationDeletionResult> DeleteAccountPersonalInformationForRemovalAsync(
        string accountId, string expectedGeneration, CancellationToken cancellationToken);

    Task PrepareAccountLocalArchiveForRemovalAsync(
        string accountId, string expectedGeneration, CancellationToken cancellationToken);

    Task<AccountLocalDataDeletionResult> DeleteAccountLocalDataForRemovalAsync(
        string accountId, string expectedGeneration, CancellationToken cancellationToken);
}

public enum AccountRemovalSqlMode
{
    DeleteLocalData,
    KeepLocalArchive
}

public enum AccountRemovalSqlStage
{
    Begun,
    MutationAdmitted,
    LocalDeleted,
    LocalArchived
}

public sealed record AccountRemovalSqlIntentStart(
    string AccountId,
    Guid OperationId,
    string ExpectedLocalGeneration,
    AccountRemovalSqlMode Mode,
    AccountRemovalSqlReviewedIdentity? ReviewedIdentity = null);

/// <summary>
/// Required by cross-store removal orchestration. Null on the start request
/// preserves the earlier SQL-only intent contract, which does not prove a
/// configured account's reviewed provider identity.
/// </summary>
public sealed record AccountRemovalSqlReviewedIdentity(
    string PrimaryAddress,
    string? AccountIncarnationId,
    MailProviderKind ProviderKind);

/// <summary>A durable SQL-only receipt. Sealed still retains the account-ID reuse fence.</summary>
public sealed record AccountRemovalSqlIntent(
    string AccountId,
    Guid OperationId,
    string LocalGeneration,
    AccountRemovalSqlMode Mode,
    AccountRemovalSqlStage Stage,
    bool IsSealed,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt)
{
    public AccountRemovalSqlPersonalInformationReceipt? PersonalInformationReceipt { get; init; }
}

/// <summary>Counts committed with the selected operation's contact/calendar prune.</summary>
public sealed record AccountRemovalSqlPersonalInformationReceipt(
    string AccountId,
    Guid OperationId,
    string LocalGeneration,
    long DeletedContactCount,
    long DeletedCalendarEventCount,
    DateTimeOffset CompletedAtUtc);

/// <summary>
/// Optional SQL prerequisite for a later cross-store removal protocol. This API
/// does not prove configuration, credential, photo or private-decision cleanup.
/// </summary>
public interface IAccountRemovalSqlIntentStore
{
    Task<AccountRemovalSqlIntent> BeginAccountRemovalSqlIntentAsync(
        AccountRemovalSqlIntentStart request, CancellationToken cancellationToken);

    Task<AccountRemovalSqlIntent?> ObserveAccountRemovalSqlIntentAsync(
        string accountId, CancellationToken cancellationToken);

    Task<AccountRemovalSqlIntent?> ObserveAccountRemovalSqlIntentAsync(
        string accountId, Guid operationId, string expectedLocalGeneration,
        CancellationToken cancellationToken);

    Task<AccountRemovalSqlIntent> AdvanceAccountRemovalSqlIntentAsync(
        string accountId, Guid operationId, string expectedLocalGeneration, CancellationToken cancellationToken);

    /// <summary>
    /// Atomically delete account-owned contacts and calendar events and retain
    /// their exact-operation counts. An exact retry reads the receipt without
    /// repeating the prune; new rows after that receipt are a review hold.
    /// </summary>
    Task<AccountRemovalSqlPersonalInformationReceipt> DeleteAccountPersonalInformationForIntentAsync(
        string accountId, Guid operationId, string expectedLocalGeneration,
        CancellationToken cancellationToken);

    Task PrepareAccountLocalArchiveForIntentAsync(
        string accountId, Guid operationId, string expectedLocalGeneration, CancellationToken cancellationToken);

    Task<AccountLocalDataDeletionResult> DeleteAccountLocalDataForIntentAsync(
        string accountId, Guid operationId, string expectedLocalGeneration, CancellationToken cancellationToken);

    /// <summary>Seal the SQL stage without releasing the same-ID fence.</summary>
    Task<AccountRemovalSqlIntent> FinalizeAccountRemovalSqlIntentAsync(
        string accountId, Guid operationId, string expectedLocalGeneration, CancellationToken cancellationToken);
}

/// <summary>
/// A diagnostic SQL-only restart classification. Even a sealed SQL outcome does
/// not prove private decisions, photos, credentials, or configuration completed.
/// </summary>
public enum AccountRemovalSqlRecoveryState
{
    IntentAbsent,
    HistoricalOrMissingPopReceipt,
    Prepared,
    MutationAdmitted,
    TerminalSqlPendingExternalCleanup,
    SealedSqlExternalCleanupUnverified,
    HeldForReview
}

/// <summary>
/// The reviewed identity echoes the request. It is verified only in the
/// Prepared, MutationAdmitted and terminal SQL states; negative states carry
/// no account-identity authorization.
/// </summary>
public sealed record AccountRemovalSqlEvidenceObservation(
    string AccountId,
    Guid OperationId,
    string LocalGeneration,
    AccountRemovalSqlMode Mode,
    AccountRemovalSqlReviewedIdentity? ReviewedIdentity,
    AccountRemovalSqlRecoveryState State,
    AccountRemovalSqlIntent? Intent);

/// <summary>
/// Optional read-only evidence observation for exact-operation recovery. The
/// caller must independently verify configuration, private, photo and credential
/// receipts before any cross-store completion or irreversible action.
/// </summary>
public interface IAccountRemovalSqlEvidenceStore
{
    Task<AccountRemovalSqlEvidenceObservation> ObserveAccountRemovalSqlEvidenceAsync(
        AccountRemovalSqlIntentStart request, CancellationToken cancellationToken);
}

/// <summary>
/// The user confirmed a retry of the exact review cycle displayed in the
/// backlog. The store issues the durable receipt only if that cycle is current.
/// </summary>
public sealed record ReviewedOperationRetryDecision(
    string OperationId,
    string AccountId,
    MessageOperationKind Kind,
    long ReviewGeneration,
    string? ObservedMessageId,
    int ObservedAttemptCount,
    DateTimeOffset? ObservedLastAttemptAt,
    string? ObservedErrorPreview,
    bool ObservedErrorWasTruncated,
    DateTimeOffset ConfirmedAt);

public enum ContactPhotoPointerUpdateResult
{
    StaleOrMissing,
    Updated,
    StagedPhotoUnavailable,
    SourceHeld
}

public sealed record NotificationBadgeMailboxState(
    long AllUnread,
    long PriorityUnread,
    long OperationAttention);

public interface INotificationBadgeStore
{
    Task<NotificationBadgeMailboxState> GetNotificationBadgeMailboxStateAsync(
        CancellationToken cancellationToken);

    Task<NotificationBadgeMailboxState> GetNotificationBadgeMailboxStateAsync(
        IReadOnlyCollection<string> accountIds,
        CancellationToken cancellationToken);
}

public static class OperationReplayLease
{
    public static OperationReplayLeaseOptions DefaultOptions { get; } = new(
        Duration: TimeSpan.FromMinutes(15),
        RenewalInterval: TimeSpan.FromMinutes(5));

    public static TimeSpan Duration => DefaultOptions.Duration;

    public static string CreateOwner(string provider, string accountId) =>
        $"{provider}:{accountId}:{Environment.ProcessId}:{Guid.NewGuid():N}";
}

public sealed record OperationReplayLeaseOptions(
    TimeSpan Duration,
    TimeSpan RenewalInterval)
{
    public void Validate()
    {
        if (Duration <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(Duration), "Replay lease duration must be positive.");
        }

        if (RenewalInterval <= TimeSpan.Zero || RenewalInterval >= Duration)
        {
            throw new ArgumentOutOfRangeException(
                nameof(RenewalInterval),
                "Replay lease renewal must be positive and shorter than the lease duration.");
        }
    }
}

/// <summary>
/// Publishes discovered folder metadata without replacing any existing
/// observed counts. A new folder starts with unknown/zero local counts.
/// Implementations must validate ownership and write atomically.
/// </summary>
public interface IFolderMetadataWriteStore
{
    Task UpsertFolderMetadataPreservingCountsAsync(
        IReadOnlyList<MailFolder> folders,
        CancellationToken cancellationToken);
}

/// <summary>
/// Revalidates a claimed queued operation against its current durable row and
/// actual local message owner immediately before provider replay starts.
/// A false result holds dispatch; unsupported stores must not be treated as admitted.
/// </summary>
public interface IClaimedOperationReplayAdmissionStore
{
    Task<bool> AdmitClaimedOperationReplayAsync(
        QueuedMailOperation operation,
        string leaseOwner,
        CancellationToken cancellationToken);
}

/// <summary>Gmail account and verified Google principal for one complete PIM observation.</summary>
public sealed record GmailPimObservationScope(
    string AccountId,
    string PrimaryAddress,
    string AccountIncarnationId,
    string GoogleIssuer,
    string GoogleSubject);

/// <summary>
/// Store-issued checkpoint generation. Its private digest binds the exact account,
/// resource, row presence, SQLite text type, and bounded raw bytes of both columns.
/// A parsed timestamp is never used as a compare-and-swap generation.
/// </summary>
public sealed class GmailPimCheckpointGeneration
{
    private readonly byte[] digest;

    internal GmailPimCheckpointGeneration(bool isPresent, byte[] digest)
    {
        IsPresent = isPresent;
        this.digest = (byte[])digest.Clone();
    }

    public bool IsPresent { get; }

    internal ReadOnlySpan<byte> Digest => digest;
}

public sealed record GmailPimCheckpointBaseline(
    SyncCheckpoint? Checkpoint,
    GmailPimCheckpointGeneration Generation);

/// <summary>Both checkpoint rows observed in one SQLite read transaction.</summary>
public sealed record GmailPimObservationBaseline(
    string AccountId,
    GmailPimCheckpointBaseline Calendar,
    GmailPimCheckpointBaseline Contacts);

/// <summary>This capability reads only; it cannot publish a provider observation.</summary>
public interface IGmailPimObservationBaselineStore
{
    Task<GmailPimObservationBaseline> ReadGmailPimObservationBaselineAsync(
        string accountId,
        CancellationToken cancellationToken);
}

public enum GmailPimObservationResource
{
    Calendar,
    Contacts
}

public enum GmailPimObservationMode
{
    FullReadback,
    IncrementalReplay
}

public enum GmailPimSyncCursorKind
{
    None,
    GoogleCalendarNextSyncToken,
    GooglePeopleNextSyncToken
}

public sealed record GmailPimCalendarObservationEntry(string ProviderResourceId, CalendarEvent Event);
public sealed record GmailPimContactObservationEntry(string ProviderResourceId, Contact Contact);

/// <summary>Typed input for a future transaction-bound checkpoint serializer.</summary>
public sealed record GmailPimNextCheckpointState(
    GmailPimObservationResource Resource,
    GmailPimObservationMode Mode,
    DateTimeOffset StartsAfterUtc,
    DateTimeOffset EndsBeforeUtc,
    int MaxItems,
    int PageSize,
    string? ProviderSyncCursor,
    GmailPimSyncCursorKind ProviderSyncCursorKind,
    bool IsComplete,
    DateTimeOffset CompletedAtUtc,
    int ImportedCount,
    int DistinctProviderTombstoneCount,
    string AccountIncarnationId,
    string GoogleSubject,
    int QueryShapeVersion);

/// <summary>All inputs that a future single-transaction commit must admit together.</summary>
public sealed record GmailPimObservationCommit(
    GmailPimObservationScope Scope,
    GmailPimCheckpointGeneration CalendarGeneration,
    GmailPimCheckpointGeneration ContactsGeneration,
    bool CalendarObservationComplete,
    bool ContactsObservationComplete,
    IReadOnlyList<GmailPimCalendarObservationEntry> CalendarEntries,
    IReadOnlyList<GmailPimContactObservationEntry> ContactEntries,
    IReadOnlyList<string> CalendarProviderTombstoneIds,
    IReadOnlyList<string> ContactProviderTombstoneIds,
    GmailPimNextCheckpointState CalendarNextCheckpoint,
    GmailPimNextCheckpointState ContactsNextCheckpoint);

public sealed record GmailPimObservationCommitResult(
    int CalendarInserted,
    int CalendarUpdated,
    int CalendarDeleted,
    int ContactsInserted,
    int ContactsUpdated,
    int ContactsDeleted);

/// <summary>
/// Mandatory account-writer-owned commit capability for a complete Gmail PIM observation.
/// Both resource inventories, tombstones, and checkpoints publish in one store transaction.
/// </summary>
public interface IGmailPimObservationCommitStore : IGmailPimObservationBaselineStore
{
    /// <summary>Compatibility commit entry that retains its own account operation.</summary>
    Task<GmailPimObservationCommitResult> CommitGmailPimObservationAsync(
        GmailPimObservationCommit observation,
        ProviderAccountWriterLease accountWriter,
        CancellationToken cancellationToken);

    /// <summary>Selected bridge commit while its single account operation remains retained across provider read and local publication.</summary>
    Task<GmailPimObservationCommitResult> CommitGmailPimObservationUnderRetainedOwnerAsync(
        GmailPimObservationCommit observation,
        ProviderAccountWriterLease accountWriter,
        CancellationToken cancellationToken);
}

public interface ILocalMailStore : IMailQueryService, IPersonalInformationService
{
    /// <summary>Same-instance normal UpsertAccount/SetAccountEnabled observation; null means unsupported.</summary>
    /// <remarks>This is not a transaction, physical-retirement or removal/incarnation receipt.</remarks>
    long? NormalAccountMutationEpoch => null;
    int NormalAccountMutationInFlight => 0;

    /// <summary>Change only the photo pointer when the complete observed contact row is still current.</summary>
    Task<ContactPhotoPointerUpdateResult> TryReplaceContactPhotoAsync(
        Contact expectedContact,
        string newPhotoUri,
        CancellationToken cancellationToken) =>
        Task.FromException<ContactPhotoPointerUpdateResult>(new NotSupportedException("Conditional contact-photo updates are unavailable."));

    /// <summary>Search the complete contact table for a reference before a cached photo is retired.</summary>
    Task<bool> IsContactPhotoReferencedAsync(string photoUri, CancellationToken cancellationToken) =>
        Task.FromException<bool>(new NotSupportedException("Complete contact-photo reference inspection is unavailable."));

    /// <summary>Atomically compare and insert a local timed calendar import. Never overwrite conflicting or provider rows.</summary>
    Task<LocalCalendarImportResult> ImportLocalCalendarEventAsync(
        LocalCalendarImportRequest request,
        CancellationToken cancellationToken) =>
        Task.FromException<LocalCalendarImportResult>(new NotSupportedException("Atomic local calendar import is not supported."));

    /// <summary>Compare the complete original selected attachment cohort in the same transaction as a local event write.</summary>
    Task<LocalCalendarImportResult> ImportOriginalSelectedCalendarEventAsync(
        LocalCalendarImportRequest request, SelectedOriginalMessageSource source,
        IReadOnlyList<AttachmentMetadata> attachments, CancellationToken cancellationToken) =>
        Task.FromResult(new LocalCalendarImportResult(LocalCalendarImportDisposition.SourceHeld, null));

    /// <summary>Read an attachment with an enforced decoded byte limit; never fall back to an unbounded read.</summary>
    Task<byte[]?> ReadAttachmentBoundedAsync(
        string attachmentId,
        int maximumBytes,
        CancellationToken cancellationToken) =>
        Task.FromException<byte[]?>(new NotSupportedException("Bounded attachment reading is not supported."));

    Task InitializeAsync(CancellationToken cancellationToken);

    Task<StoreHealth> CheckHealthAsync(CancellationToken cancellationToken);

    Task UpsertAccountAsync(MailAccount account, CancellationToken cancellationToken);

    Task<AccountLocalDataSummary> GetAccountLocalDataSummaryAsync(
        string accountId,
        CancellationToken cancellationToken);

    Task SetAccountEnabledAsync(
        string accountId,
        bool isEnabled,
        CancellationToken cancellationToken);

    async Task<IReadOnlyList<MailMessageSummary>> ListUnreadInboxFromSendersAsync(
        IReadOnlyCollection<string> senderEmailAddresses,
        int limit,
        CancellationToken cancellationToken)
    {
        var normalized = senderEmailAddresses
            .Select(MailAddressIdentity.Normalize)
            .Where(address => !string.IsNullOrWhiteSpace(address))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(256)
            .ToArray();
        var messages = new Dictionary<string, MailMessageSummary>(StringComparer.Ordinal);
        foreach (var sender in normalized)
        {
            var page = await SearchAsync(
                new MailSearchQuery(
                    string.Empty,
                    [],
                    FolderId: null,
                    LabelId: null,
                    After: null,
                    Before: null,
                    UnreadOnly: true,
                    FlaggedOnly: false)
                {
                    FolderKind = WellKnownFolder.Inbox,
                    From = sender
                },
                new PageRequest(0, Math.Clamp(limit, 1, 512)),
                cancellationToken);
            foreach (var message in page.Items.Where(message =>
                         normalized.Contains(MailAddressIdentity.Normalize(message.From), StringComparer.OrdinalIgnoreCase)))
            {
                messages[message.Id] = message;
            }
        }

        return messages.Values
            .OrderByDescending(message => message.Date)
            .Take(Math.Clamp(limit, 1, 512))
            .ToArray();
    }

    async Task<IReadOnlyList<MailMessageSummary>> ListUnreadInboxSecurityCandidatesAsync(
        int limit,
        CancellationToken cancellationToken)
    {
        var page = await SearchAsync(
            new MailSearchQuery(
                string.Empty,
                [],
                FolderId: null,
                LabelId: null,
                After: null,
                Before: null,
                UnreadOnly: true,
                FlaggedOnly: false)
            {
                FolderKind = WellKnownFolder.Inbox
            },
            new PageRequest(0, Math.Clamp(limit, 1, 512)),
            cancellationToken);
        return page.Items
            .Where(SecurityAttentionClassifier.IsCandidate)
            .Take(Math.Clamp(limit, 1, 512))
            .ToArray();
    }

    Task PrepareAccountLocalArchiveAsync(
        string accountId,
        CancellationToken cancellationToken);

    Task<AccountPersonalInformationDeletionResult> DeleteAccountPersonalInformationAsync(
        string accountId,
        CancellationToken cancellationToken);

    Task<AccountLocalDataDeletionResult> DeleteAccountLocalDataAsync(
        string accountId,
        CancellationToken cancellationToken);

    Task UpsertFoldersAsync(
        IReadOnlyList<MailFolder> folders,
        CancellationToken cancellationToken);

    /// <summary>
    /// Discovers local-import folder metadata and returns committed database counts.
    /// Supplied counts are ignored. Implementations must atomically validate local
    /// account/folder ownership, upsert metadata and recount scoped messages.
    /// </summary>
    Task<IReadOnlyList<MailFolder>> UpsertLocalImportFoldersAsync(
        string accountId,
        IReadOnlyList<MailFolder> folders,
        CancellationToken cancellationToken) =>
        throw new NotSupportedException("Atomic local-import folder discovery is not supported by this store.");

    Task UpsertLabelsAsync(
        IReadOnlyList<MailLabel> labels,
        CancellationToken cancellationToken);

    /// <summary>
    /// Save exactly one local label only while the original account incarnation
    /// still exists in the same writer transaction. An unsupported store holds
    /// before any effect; callers must never fall back to the ID-only method.
    /// </summary>
    Task<OriginalAccountLabelSaveResult> UpsertLabelForOriginalAccountAsync(
        MailLabel label, string expectedAccountIncarnationId,
        CancellationToken cancellationToken) =>
        Task.FromResult(new OriginalAccountLabelSaveResult(
            label.AccountId, expectedAccountIncarnationId, label.Id,
            OriginalAccountLabelSaveDisposition.HeldUnsupported));

    /// <summary>
    /// Verify the captured account lifetime and exact saved label metadata in
    /// one read snapshot. This does not repeat or infer the preceding write.
    /// </summary>
    Task<OriginalAccountLabelViewResult> ObserveLabelForOriginalAccountAsync(
        MailLabel expectedLabel, string expectedAccountIncarnationId,
        CancellationToken cancellationToken) =>
        Task.FromResult(new OriginalAccountLabelViewResult(
            expectedLabel.AccountId, expectedAccountIncarnationId,
            expectedLabel.Id, OriginalAccountLabelViewDisposition.HeldUnsupported));

    Task UpsertMessageLabelsAsync(
        string messageId,
        IReadOnlyList<string> labelIds,
        CancellationToken cancellationToken);

    Task UpsertMessageSummariesAsync(
        IReadOnlyList<MailMessageSummary> messages,
        CancellationToken cancellationToken);

    Task ReplaceCleaningSearchCandidatesAsync(
        IReadOnlyCollection<string> messageIds,
        DateTimeOffset generatedAtUtc,
        CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>Null raw MIME key preserves the existing pointer, or leaves a new message without one.</summary>
    Task UpsertMessageAsync(
        MailMessage message,
        string? rawMimeStorageKey,
        CancellationToken cancellationToken);

    Task SaveRawMimeAsync(
        string messageId,
        Stream rawMime,
        CancellationToken cancellationToken);

    Task<string?> ReadRawMimeAsync(
        string messageId,
        CancellationToken cancellationToken);

    /// <summary>
    /// Read the original stored MIME without text decoding or newline changes.
    /// The caller owns the returned buffer and must clear it after use. Null means
    /// the raw artifact is unavailable. Unsupported stores must not synthesize
    /// allegedly original bytes by re-encoding the text-only reader.
    /// </summary>
    Task<byte[]?> ReadRawMimeBytesAsync(
        string messageId,
        CancellationToken cancellationToken) =>
        Task.FromException<byte[]?>(new NotSupportedException("Raw MIME byte access is not supported."));

    /// <summary>
    /// Read original MIME only when the current message row belongs to the expected account.
    /// Null means missing message or raw artifact; callers must not fall back to ID-only
    /// content/attachment readers when exporting account-bound data.
    /// A finite maximum is required; oversize or unauthenticated data is held,
    /// never truncated. The caller owns and clears the returned buffer.
    /// </summary>
    Task<byte[]?> ReadRawMimeBytesForAccountAsync(
        string messageId, string expectedAccountId, int maximumBytes,
        CancellationToken cancellationToken) =>
        Task.FromException<byte[]?>(new NotSupportedException("Account-bound raw MIME byte access is not supported."));

    Task<string?> ResolveLocalImportMessageIdAsync(
        string canonicalId,
        IReadOnlyList<string> legacyCandidateIds,
        string accountId,
        string folderId,
        string contentFingerprint,
        DateTimeOffset verifiedAtUtc,
        CancellationToken cancellationToken) => Task.FromResult<string?>(null);

    /// <summary>
    /// Imports exact MIME and attachments with a creation-bound receipt in one
    /// message transaction. Implementations snapshot borrowed inputs before any
    /// asynchronous use. Unsupported stores must not fall back to split upserts.
    /// </summary>
    Task<LocalImportMessageWriteResult> ImportMessageBytesAsync(
        LocalImportMessageWrite import,
        CancellationToken cancellationToken) =>
        Task.FromException<LocalImportMessageWriteResult>(
            new NotSupportedException("Atomic byte import is not supported."));

    /// <summary>Registers immutable private source provenance; unsupported stores fail closed.</summary>
    Task RegisterLocalImportSourceRunAsync(LocalImportSourceRun run, CancellationToken cancellationToken) =>
        Task.FromException(new NotSupportedException("Durable import source provenance is not supported."));

    /// <summary>Activates only the current pending Thunderbird run after its folder import completes.</summary>
    Task ActivateThunderbirdImportRunAsync(string accountId, string runFingerprint,
        IReadOnlyList<MailFolder> expectedFolders, CancellationToken cancellationToken) =>
        Task.FromException(new NotSupportedException("Durable Thunderbird import generation is not supported."));

    /// <summary>Irreversibly holds this generation before any rollback mutations.</summary>
    Task InvalidateThunderbirdImportRunAsync(string runFingerprint, CancellationToken cancellationToken) =>
        Task.FromException(new NotSupportedException("Durable Thunderbird import generation is not supported."));

    /// <summary>Null means no currently admitted Thunderbird import generation for this account.</summary>
    Task<string?> ReadActiveThunderbirdImportRunAsync(string accountId, CancellationToken cancellationToken) =>
        Task.FromResult<string?>(null);

    Task RegisterLocalImportSourceFileAsync(LocalImportSourceFile source, CancellationToken cancellationToken) =>
        Task.FromException(new NotSupportedException("Durable import source provenance is not supported."));

    Task RecordLocalImportSourceObservationAsync(LocalImportSourceObservation observation, CancellationToken cancellationToken) =>
        Task.FromException(new NotSupportedException("Durable import source provenance is not supported."));

    /// <summary>Registers one immutable, private, complete Apple EMLX container observation.</summary>
    Task RegisterLocalImportEmlxSourceAsync(LocalImportEmlxSourceObservation observation,
        CancellationToken cancellationToken) =>
        Task.FromException(new NotSupportedException("Durable EMLX source provenance is not supported."));

    Task RecordLocalImportOwnershipAsync(
        string runFingerprint,
        LocalImportOwnedItemKind kind,
        string localId,
        string contentFingerprint,
        LocalImportOwnedItemState state,
        DateTimeOffset recordedAtUtc,
        CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>Inserts a new contact and commits its planned creation receipt in one transaction.</summary>
    Task<bool> InsertOwnedImportContactAsync(string runFingerprint, Contact contact,
        string contentFingerprint, DateTimeOffset recordedAtUtc, CancellationToken cancellationToken) =>
        Task.FromException<bool>(new NotSupportedException("Creation-bound contact import is not supported."));

    /// <summary>Plan before encrypted-rule publication; commit only the exact prior plan.</summary>
    Task RecordThunderbirdRuleOwnershipAsync(
        string runFingerprint,
        string ruleId,
        string accountId,
        string creationToken,
        string contentFingerprint,
        LocalImportOwnedItemState state,
        DateTimeOffset recordedAtUtc,
        CancellationToken cancellationToken) =>
        Task.FromException(new NotSupportedException("Thunderbird rule creation receipts are not supported."));

    Task<IReadOnlyList<LocalImportOwnedItem>> ListLocalImportOwnedItemsAsync(
        string runFingerprint,
        CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<LocalImportOwnedItem>>([]);

    /// <summary>
    /// Atomically verifies captured message creation ownership and terminalizes
    /// its receipt with any removal. No generic delete fallback is permitted.
    /// Blob cleanup is separate; a successful removal does not imply reclaimed storage.
    /// </summary>
    Task<LocalImportMessageRollbackDisposition> RollbackOwnedImportMessageAsync(
        LocalImportOwnedItem expected,
        LocalImportMessageRollbackLimits limits,
        DateTimeOffset rolledBackAtUtc,
        CancellationToken cancellationToken) =>
        Task.FromException<LocalImportMessageRollbackDisposition>(
            new NotSupportedException("Creation-bound message rollback is not supported."));

    /// <summary>Verifies contact creation and current content, removes it, and terminalizes its receipt atomically.</summary>
    Task<LocalImportContactRollbackDisposition> RollbackOwnedImportContactAsync(
        LocalImportOwnedItem expected, DateTimeOffset rolledBackAtUtc, CancellationToken cancellationToken) =>
        Task.FromException<LocalImportContactRollbackDisposition>(
            new NotSupportedException("Creation-bound contact rollback is not supported."));

    Task<IReadOnlyList<LocalImportOwnershipSummary>> ListLocalImportOwnershipSummariesAsync(
        int limit,
        CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<LocalImportOwnershipSummary>>([]);

    Task<bool> SetLocalImportOwnedItemStateAsync(
        string runFingerprint,
        LocalImportOwnedItemKind kind,
        string localId,
        string contentFingerprint,
        LocalImportOwnedItemState expectedState,
        LocalImportOwnedItemState newState,
        DateTimeOffset updatedAtUtc,
        CancellationToken cancellationToken) => Task.FromResult(false);

    Task<int> DeleteMessagesAsync(
        IReadOnlyList<string> messageIds,
        CancellationToken cancellationToken) => Task.FromResult(0);

    async Task<Contact?> ReadContactAsync(
        string contactId,
        CancellationToken cancellationToken)
    {
        var page = await ListContactsAsync(
            new ContactQuery(string.Empty, 512),
            new PageRequest(0, 512),
            cancellationToken);
        return page.Items.FirstOrDefault(contact =>
            string.Equals(contact.Id, contactId, StringComparison.Ordinal));
    }

    Task<AttachmentMetadata> SaveAttachmentAsync(
        string messageId,
        string fileName,
        string contentType,
        Stream content,
        CancellationToken cancellationToken);

    Task<byte[]?> ReadAttachmentAsync(
        string attachmentId,
        CancellationToken cancellationToken);

    /// <summary>
    /// Read a verified attachment only if it still belongs to the selected
    /// message and account. A finite maximum is mandatory; missing, moved or
    /// oversized content must hold synthesized export rather than use an
    /// attachment-ID-only fallback. The caller owns and clears returned bytes.
    /// </summary>
    Task<byte[]?> ReadAttachmentBytesForMessageAccountAsync(
        string attachmentId, string expectedMessageId, string expectedAccountId,
        int maximumBytes, CancellationToken cancellationToken) =>
        Task.FromException<byte[]?>(new NotSupportedException("Account-bound attachment export is not supported."));

    /// <summary>
    /// Read bounded, authenticated bytes only while the attachment metadata,
    /// original account, message row and attachment row incarnations still
    /// match in one storage snapshot. The expected attachment metadata must
    /// carry its local row-incarnation token. Null means that exact source is unavailable;
    /// unsupported stores must hold the caller rather than use an ID-only read.
    /// The caller owns and clears returned bytes.
    /// </summary>
    Task<byte[]?> ReadAttachmentBytesForOriginalMessageAsync(
        AttachmentMetadata expectedAttachment,
        string expectedMessageId,
        string expectedAccountId,
        string expectedAccountIncarnationId,
        string expectedMessageLocalIncarnationToken,
        int maximumBytes,
        CancellationToken cancellationToken) =>
        Task.FromException<byte[]?>(new NotSupportedException(
            "Original-lifetime attachment read is not supported."));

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

    Task<IReadOnlyList<QueuedMailOperation>> ListHeldSendOperationsAsync(
        int limit, CancellationToken cancellationToken) =>
        Task.FromException<IReadOnlyList<QueuedMailOperation>>(new NotSupportedException("Durable Undo-send listing is not supported."));

    /// <summary>Finite metadata-only held-send page; no serialized request is returned.</summary>
    Task<HeldSendSummaryPage> ListHeldSendSummariesAsync(
        long afterRowId, int limit, CancellationToken cancellationToken) =>
        Task.FromException<HeldSendSummaryPage>(new NotSupportedException("Bounded held-send listing is not supported."));

    Task<bool> CancelHeldSendByIdentityAsync(
        string operationId, string accountId, string presentationGeneration,
        DateTimeOffset cancelledAt, CancellationToken cancellationToken) =>
        Task.FromException<bool>(new NotSupportedException("Bounded held-send cancellation is not supported."));

    /// <summary>Atomically cancels a matching, unattempted pending send after its held window released.</summary>
    Task<bool> CancelReleasedPreparedSendAsync(
        QueuedMailOperation original, string presentationGeneration,
        DateTimeOffset cancelledAt, CancellationToken cancellationToken) =>
        Task.FromException<bool>(new NotSupportedException("Exact released-send cancellation is not supported."));

    /// <summary>Reads a prepared send even after cancellation/completion, for recovery correlation.</summary>
    Task<QueuedMailOperation?> GetPreparedSendAsync(string operationId, CancellationToken cancellationToken) =>
        Task.FromException<QueuedMailOperation?>(new NotSupportedException("Durable Undo-send correlation is not supported."));

    /// <summary>
    /// Payload-free, all-status queue-ID occupancy for an unmarked recovery draft.
    /// It proves no ownership or delivery; unsupported reads must hold the draft.
    /// </summary>
    Task<bool> IsQueuedOperationIdOccupiedAsync(string operationId, CancellationToken cancellationToken) =>
        Task.FromException<bool>(new NotSupportedException("Exact queue-ID occupancy is not supported."));

    /// <summary>
    /// Insert one original scheduled Send only while the database clock still
    /// places its immutable due time safely in the future. Refusal and unknown
    /// completion preserve the caller's queue-may-have-committed marker.
    /// </summary>
    Task<ScheduledSendAdmissionState> EnqueueOriginalScheduledSendIfFutureAsync(
        QueuedMailOperation original, CancellationToken cancellationToken) =>
        Task.FromException<ScheduledSendAdmissionState>(new NotSupportedException(
            "Atomic future scheduled-send admission is not supported."));

    /// <summary>First scheduled Send INSERT under the issuer-owned selected account writer.</summary>
    Task<ScheduledSendAdmissionState> EnqueueOriginalScheduledSendIfFutureAsync(
        QueuedMailOperation original, IQueueCreationIdentityAdmission admission,
        CancellationToken cancellationToken) =>
        Task.FromException<ScheduledSendAdmissionState>(new NotSupportedException(
            "Retained selected-account scheduled-send admission is not supported."));

    /// <summary>First scheduled Send INSERT with the original live composer intent rechecked after admission.</summary>
    Task<ScheduledSendAdmissionState> EnqueueOriginalScheduledSendIfFutureAsync(
        QueuedMailOperation original, IQueueCreationIdentityAdmission admission,
        Func<bool>? originalIntent, CancellationToken cancellationToken) =>
        Task.FromException<ScheduledSendAdmissionState>(new NotSupportedException(
            "Original-intent scheduled-send admission is not supported."));

    /// <summary>
    /// Compare the original Send ID, account, message, creation/schedule instants
    /// and serialized payload bytes against one retained queue row, across every
    /// status. Unsupported or failed observations must hold recovery for review.
    /// An exact result does not mean the provider has accepted or sent the mail.
    /// </summary>
    Task<ExactQueuedOperationObservation> ObserveExactQueuedOperationAsync(
        QueuedMailOperation original, CancellationToken cancellationToken) =>
        Task.FromException<ExactQueuedOperationObservation>(new NotSupportedException(
            "Exact all-status queued-send observation is not supported."));

    /// <summary>
    /// Read one actionable, payload-free scheduled-send snapshot with a retained
    /// row-instance token, original due, creation claim and payload digest.
    /// Historical or malformed rows return no actionable snapshot.
    /// </summary>
    Task<ScheduledSendCancellationSnapshot?> GetLatestScheduledSendCancellationSnapshotAsync(
        DateTimeOffset now, CancellationToken cancellationToken) =>
        Task.FromException<ScheduledSendCancellationSnapshot?>(new NotSupportedException(
            "Exact scheduled-send cancellation observation is not supported."));

    /// <summary>
    /// Cancel only the displayed snapshot after rechecking its complete identity
    /// and due time under one local write lock. False is unconfirmed.
    /// </summary>
    Task<bool> CancelScheduledSendSnapshotAsync(
        ScheduledSendCancellationSnapshot original, CancellationToken cancellationToken) =>
        Task.FromException<bool>(new NotSupportedException(
            "Exact scheduled-send cancellation is not supported."));

    /// <summary>
    /// Historical generic-summary entry. A metadata-only summary cannot prove
    /// the original queued request; implementations must hold this path.
    /// </summary>
    Task<bool> CancelExactScheduledSendAsync(
        QueuedMailOperationSummary original, DateTimeOffset cancelledAt,
        CancellationToken cancellationToken) =>
        Task.FromException<bool>(new NotSupportedException(
            "Exact scheduled-send cancellation is not supported."));

    /// <summary>
    /// Cancel the exact durable Send Later marker only while its original row
    /// is still future, pending and unattempted. Both original schedule and
    /// serialized payload bytes are fenced inside the same SQL mutation.
    /// </summary>
    Task<bool> CancelOriginalScheduledSendAsync(
        QueuedMailOperation original, DateTimeOffset cancelledAt,
        CancellationToken cancellationToken) =>
        Task.FromException<bool>(new NotSupportedException(
            "Original scheduled-send cancellation is not supported."));

    Task<QueuedMailOperation> EnqueueOperationAsync(
        QueuedMailOperation operation,
        CancellationToken cancellationToken);

    /// <summary>New provider queue work must retain its current issuer through first commit.</summary>
    Task<QueuedMailOperation> EnqueueOperationAsync(
        QueuedMailOperation operation, IQueueCreationIdentityAdmission admission,
        CancellationToken cancellationToken) =>
        Task.FromException<QueuedMailOperation>(new NotSupportedException(
            "Retained queue creation admission is unavailable."));

    Task<IReadOnlyList<QueuedMailOperation>> GetPendingOperationsAsync(
        int limit,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<QueuedMailOperation>> ClaimPendingOperationsAsync(
        string accountId,
        int limit,
        string leaseOwner,
        DateTimeOffset claimedAt,
        DateTimeOffset leaseExpiresAt,
        CancellationToken cancellationToken);

    Task<bool> RenewClaimedOperationLeaseAsync(
        string operationId,
        string leaseOwner,
        DateTimeOffset renewedAt,
        DateTimeOffset leaseExpiresAt,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<QueuedMailOperation>> ListQueuedOperationsAsync(
        int limit,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<QueuedMailOperationSummary>> ListQueuedOperationSummariesAsync(
        int limit, CancellationToken cancellationToken) =>
        Task.FromException<IReadOnlyList<QueuedMailOperationSummary>>(new NotSupportedException("Bounded queue listing is not supported."));

    Task<QueuedOperationSummaryPage> ListQueuedOperationSummaryPageAsync(
        long afterRowId, int limit, CancellationToken cancellationToken) =>
        Task.FromException<QueuedOperationSummaryPage>(new NotSupportedException("Paged queue listing is not supported."));

    Task<QueuedMailOperationSummary?> GetLatestUndoableSendSummaryAsync(
        DateTimeOffset now, CancellationToken cancellationToken) =>
        Task.FromException<QueuedMailOperationSummary?>(new NotSupportedException("Bounded scheduled-send observation is not supported."));

    Task<IReadOnlyList<QueuedMailOperationSummary>> ListOutgoingOperationSummariesAsync(
        int limit, CancellationToken cancellationToken) =>
        Task.FromException<IReadOnlyList<QueuedMailOperationSummary>>(new NotSupportedException("Bounded outgoing observation is not supported."));

    /// <summary>Present one queue row only when the complete original Cleaning
    /// creation witness still matches. Missing or replaced rows remain review,
    /// not a provider success or replay-control authority.</summary>
    Task<QueuedMailOperationSummary?> ReadExactCleaningReplaySummaryAsync(
        OriginalCleaningReplayWitness witness, CancellationToken cancellationToken) =>
        Task.FromException<QueuedMailOperationSummary?>(new NotSupportedException(
            "Exact original Cleaning replay observation is not supported."));

    /// <summary>Read up to 128 complete original Cleaning witnesses through one
    /// retained queue connection. Results preserve request order; null means
    /// missing, replaced or unconfirmed, never provider completion.</summary>
    Task<IReadOnlyList<QueuedMailOperationSummary?>> ReadExactCleaningReplaySummaryPageAsync(
        IReadOnlyList<OriginalCleaningReplayWitness> witnesses, CancellationToken cancellationToken) =>
        Task.FromException<IReadOnlyList<QueuedMailOperationSummary?>>(new NotSupportedException(
            "Paged exact original Cleaning correlation is not supported."));

    /// <summary>At most64 original message sources /128 typed leg slots in
    /// one retained original summary connection. Distinct Read/Move witnesses
    /// remain exact; missing/inert/changed originals remain unavailable DATA.</summary>
    Task<IReadOnlyList<MailSubscriptionReplayRowSummary>> ReadExactOriginalSubscriptionReplaySummaryPageAsync(
        IReadOnlyList<MailSubscriptionReplayControlSource> sources,
        CancellationToken cancellationToken) =>
        Task.FromException<IReadOnlyList<MailSubscriptionReplayRowSummary>>(new NotSupportedException(
            "Exact subscription sync observation is unavailable."));

    // Exact bounded correlation includes retained completed and cancelled rows;
    // an absent row is not evidence that provider replay succeeded.
    Task<IReadOnlyList<QueuedMailOperationSummary>> ReadQueuedOperationSummariesAsync(
        IReadOnlyCollection<string> operationIds, CancellationToken cancellationToken) =>
        Task.FromException<IReadOnlyList<QueuedMailOperationSummary>>(new NotSupportedException("Bounded queue correlation is not supported."));

    /// <summary>
    /// Observe up to two metadata-only rows for one exact operation ID across
    /// all statuses after the local store has completed initialization. It
    /// holds an uninitialized store rather than causing initialization, and
    /// the exact query does not quarantine expired leases or change queue
    /// rows. Zero or multiple rows remain non-authoritative to a caller with
    /// an original operation receipt; no provider delivery is inferred.
    /// </summary>
    Task<IReadOnlyList<QueuedMailOperationSummary>>
        ReadExactQueuedOperationSummaryNoQuarantineAsync(
            string operationId, CancellationToken cancellationToken) =>
        Task.FromException<IReadOnlyList<QueuedMailOperationSummary>>(
            new NotSupportedException(
                "Non-quarantining exact queue observation is not supported."));

    async Task<QueuedMailOperation?> GetLatestUndoableSendAsync(
        DateTimeOffset now,
        CancellationToken cancellationToken) =>
        (await ListQueuedOperationsAsync(500, cancellationToken))
            .Where(operation =>
                operation.Kind == MessageOperationKind.Send &&
                operation.AttemptCount == 0 &&
                operation.LastAttemptAt is null &&
                operation.ReplayLeaseExpiresAt is null &&
                !operation.RequiresReview &&
                !operation.HasConflict &&
                !operation.IsPaused &&
                !operation.IsAwaitingUndoWindow &&
                operation.AvailableAt > now)
            .OrderByDescending(operation => operation.CreatedAt)
            .FirstOrDefault();

    async Task<IReadOnlyList<QueuedMailOperation>> ListOutgoingOperationsAsync(
        int limit,
        CancellationToken cancellationToken) =>
        (await ListQueuedOperationsAsync(limit, cancellationToken))
            .Where(operation => operation.Kind is MessageOperationKind.Send or MessageOperationKind.SaveDraft)
            .ToArray();

    Task<int> CountOperationConflictsAsync(
        string accountId,
        CancellationToken cancellationToken);

    /// <summary>Whether this account has any operation held for review. The SQLite override uses a payload-free EXISTS query.</summary>
    async Task<bool> HasReviewRequiredOperationsAsync(
        string accountId,
        CancellationToken cancellationToken) =>
        (await ListReviewRequiredOperationsAsync(accountId, 1, cancellationToken)).Count != 0;

    Task<IReadOnlyList<QueuedMailOperation>> ReadQueuedOperationsAsync(
        IReadOnlyCollection<string> operationIds,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<QueuedMailOperation>> ListReviewRequiredOperationsAsync(
        string accountId,
        int limit,
        CancellationToken cancellationToken);

    /// <summary>
    /// Legacy unclaimed transition for a never-attempted, non-outbound pending action only.
    /// Throws if the row is missing or has been claimed, attempted, held, or reviewed.
    /// Provider replay must use MarkClaimedOperationCompletedAsync.
    /// </summary>
    Task MarkOperationCompletedAsync(
        string operationId,
        DateTimeOffset completedAt,
        CancellationToken cancellationToken);

    Task<bool> MarkClaimedOperationCompletedAsync(
        string operationId,
        string leaseOwner,
        DateTimeOffset completedAt,
        CancellationToken cancellationToken);

    /// <summary>
    /// Legacy unclaimed transition for a never-attempted, non-outbound pending action only.
    /// Throws if the row is missing or has been claimed, attempted, held, or reviewed.
    /// Provider replay must use MarkClaimedOperationFailedAsync.
    /// </summary>
    Task MarkOperationFailedAsync(
        QueuedMailOperation operation,
        string error,
        DateTimeOffset attemptedAt,
        CancellationToken cancellationToken);

    Task<bool> MarkClaimedOperationFailedAsync(
        QueuedMailOperation operation,
        string leaseOwner,
        string error,
        DateTimeOffset attemptedAt,
        CancellationToken cancellationToken);

    Task<bool> MarkClaimedOperationRequiresReviewAsync(
        string operationId,
        string leaseOwner,
        string reason,
        DateTimeOffset detectedAt,
        CancellationToken cancellationToken);

    Task<bool> MarkClaimedOperationConflictAsync(
        string operationId,
        string leaseOwner,
        string reason,
        DateTimeOffset detectedAt,
        CancellationToken cancellationToken);

    /// <summary>Legacy ID-only completion is nonauthorizing and must leave reviewed work held.</summary>
    Task<bool> MarkOperationReconciledAsync(
        string operationId,
        DateTimeOffset reconciledAt,
        CancellationToken cancellationToken);

    /// <summary>Atomically record a user decision and requeue only the observed review cycle.</summary>
    Task<bool> RetryOperationAfterUserReviewAsync(
        ReviewedOperationRetryDecision decision,
        CancellationToken cancellationToken) =>
        Task.FromResult(false);

    /// <summary>Legacy ID-only retry has no durable user-decision authority.</summary>
    Task<bool> RetryOperationAfterReviewAsync(
        string operationId,
        DateTimeOffset requestedAt,
        CancellationToken cancellationToken);

    Task<bool> PauseOperationAsync(
        string operationId,
        DateTimeOffset pausedAt,
        CancellationToken cancellationToken) =>
        Task.FromResult(false);

    Task<bool> ResumeOperationAsync(
        string operationId,
        DateTimeOffset resumedAt,
        CancellationToken cancellationToken) =>
        Task.FromResult(false);

    Task<bool> CancelOperationAsync(
        string operationId,
        DateTimeOffset cancelledAt,
        CancellationToken cancellationToken);

    Task SaveSyncCheckpointAsync(
        SyncCheckpoint checkpoint,
        CancellationToken cancellationToken);

    Task<SyncCheckpoint?> ReadSyncCheckpointAsync(
        string accountId,
        string folderId,
        CancellationToken cancellationToken);
}
