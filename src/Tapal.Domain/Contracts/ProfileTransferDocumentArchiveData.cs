namespace Tapal.Core.Contracts;

// Pure historical data. These types issue no source read, provider/native grant,
// current-account binding, stage descriptor, restore decision or replay permission.
public enum ProfileTransferDocumentPresence : byte { Absent, Present }
public enum ProfileTransferDocumentRole : byte
{ Current, LegacyBackup, PreparedTemporary, ResetHeld, ResetNew, ResetJournal, Historical = 6 }
public enum ProfileTransferDocumentSourceForm : byte { Plaintext, AuthenticatedEnvelope, RepairJournal }
public enum ProfileTransferDocumentEncoding : byte { Utf8, Utf16LittleEndian, Utf16BigEndian }
public enum ProfileTransferDocumentValueKind : byte
{ Null, Text, Number, Boolean, List, Object, Excluded, HistoricalRelationship, UnresolvedHistoryLookup, UnresolvedAsset, ArchiveHistoricalReference }
public enum ProfileTransferDocumentExcludedPresence : byte { Unobserved, Absent, Null, Empty, Present }
public enum ProfileTransferDocumentRelationKind : byte
{ ImportRun, AccountRemovalEpisode, TaskCreationEpisode, DocumentScanEpisode, CleaningBatchEpisode, QueuedOperationEpisode }

// RawSourceKey is private source input to a future genuine scoped assembler. It
// is NEVER written by the archive codec. A witness/native/storage fingerprint
// cannot be passed to this contract merely because it resembles a logical key.
public sealed record ProfileTransferDocumentRelationshipKey(
    ProfileTransferDocumentRelationKind Kind, string RawSourceKey,
    string CapturedRelativeName, ProfileTransferDocumentRole SourceRole,
    string JsonPath, string? ActualAccountContext, string? ActualRunContext)
{
    public ProfileTransferDocumentSqlOccurrence? SqlOccurrence { get; init; }
}

/// <summary>Actual SQL occurrence labels only; no file provenance or permission.
/// ImportedCohortId namespaces an already-inert archived alias, never a current
/// native operation. The original capture owns its genuine ordinal issuance.</summary>
public sealed record ProfileTransferDocumentSqlOccurrence(string TableName,
    long RowOrdinal, string ColumnName, string? ImportedCohortId = null);
public sealed record ProfileTransferDocumentSourceSlot(
    int DefinitionOrdinal, ProfileTransferDocumentRole Role, int SourceOccurrence);
public sealed record ProfileTransferDocumentField(string Name, ProfileTransferDocumentValue Value);

public sealed class ProfileTransferDocumentValue
{
    private ProfileTransferDocumentValue(ProfileTransferDocumentValueKind kind, string? text = null,
        bool boolean = false, ProfileTransferDocumentValue[]? items = null,
        ProfileTransferDocumentField[]? fields = null,
        ProfileTransferDocumentExcludedPresence excludedPresence = default,
        ProfileTransferDocumentRelationshipKey? relationship = null, ProfileTransferDocumentRelationKind? historicalKind = null)
    {
        Kind = kind; Text = text; Boolean = boolean; ExcludedPresence = excludedPresence;
        Relationship = relationship; HistoricalKind = historicalKind; Items = Array.AsReadOnly(items ?? []);
        Fields = Array.AsReadOnly(fields ?? []);
    }
    public ProfileTransferDocumentValueKind Kind { get; }
    public string? Text { get; }
    public bool Boolean { get; }
    public IReadOnlyList<ProfileTransferDocumentValue> Items { get; }
    public IReadOnlyList<ProfileTransferDocumentField> Fields { get; }
    public ProfileTransferDocumentExcludedPresence ExcludedPresence { get; }
    public ProfileTransferDocumentRelationshipKey? Relationship { get; }
    public ProfileTransferDocumentRelationKind? HistoricalKind { get; }
    public static ProfileTransferDocumentValue Null() => new(ProfileTransferDocumentValueKind.Null);
    public static ProfileTransferDocumentValue String(string value) => new(ProfileTransferDocumentValueKind.Text,
        value ?? throw new ArgumentNullException(nameof(value)));
    public static ProfileTransferDocumentValue Number(string exactJsonNumber) => new(ProfileTransferDocumentValueKind.Number,
        exactJsonNumber ?? throw new ArgumentNullException(nameof(exactJsonNumber)));
    public static ProfileTransferDocumentValue BooleanValue(bool value) => new(ProfileTransferDocumentValueKind.Boolean, boolean: value);
    public static ProfileTransferDocumentValue List(IReadOnlyList<ProfileTransferDocumentValue> values) =>
        new(ProfileTransferDocumentValueKind.List, items: values.ToArray());
    public static ProfileTransferDocumentValue Object(IReadOnlyList<ProfileTransferDocumentField> values) =>
        new(ProfileTransferDocumentValueKind.Object, fields: values.OrderBy(x => x.Name, StringComparer.Ordinal).ToArray());
    public static ProfileTransferDocumentValue Excluded(string category, ProfileTransferDocumentExcludedPresence presence) =>
        new(ProfileTransferDocumentValueKind.Excluded, category, excludedPresence: presence);
    public static ProfileTransferDocumentValue HistoricalRelation(ProfileTransferDocumentRelationshipKey actualOccurrence) =>
        new(ProfileTransferDocumentValueKind.HistoricalRelationship, relationship:
            actualOccurrence ?? throw new ArgumentNullException(nameof(actualOccurrence)));
    public static ProfileTransferDocumentValue ArchiveHistoricalReference(ProfileTransferDocumentRelationKind kind, string actualArchiveReference) =>
        new(ProfileTransferDocumentValueKind.ArchiveHistoricalReference,actualArchiveReference,historicalKind: kind);
    public static ProfileTransferDocumentValue UnresolvedHistory(string category, ProfileTransferDocumentExcludedPresence presence,
        ProfileTransferDocumentRelationshipKey? actualLookup = null) =>
        new(ProfileTransferDocumentValueKind.UnresolvedHistoryLookup, category, excludedPresence: presence, relationship: actualLookup);
    public static ProfileTransferDocumentValue UnresolvedAsset(string category, ProfileTransferDocumentExcludedPresence presence) =>
        new(ProfileTransferDocumentValueKind.UnresolvedAsset, category, excludedPresence: presence);
}

public sealed record ProfileTransferDocumentArchiveEntry(
    ProfileTransferDocumentSourceSlot SourceSlot, string FixedDocumentName,
    ProfileTransferDocumentPresence Presence, int? SourceSchemaVersion,
    ProfileTransferDocumentSourceForm? SourceForm, ProfileTransferDocumentEncoding? SourceEncoding,
    long? SourceFileLength, ProfileTransferDocumentValue Content,
    IReadOnlyList<string> StructurallyExcludedCategories,
    ProfileTransferDocumentSourceSlot? ObservedRepairHeldSlot = null)
{
    public int FormatVersion => 1;
    public bool RequiresFreshUserIntentAndConsent => true; // Inert data, never permission.
}

// Task storage is a separate observed SQL section. Legacy local-tasks.json stays
// a separate document even when this SQL migration marker happens to be present.
public sealed record ProfileTransferTaskSqlColumn(string Name, string DeclaredType,
    int PrimaryKeyOrder, bool NotNull, int Hidden, string? DefaultSql);
public sealed record ProfileTransferTaskSqlSchemaObject(string Name, string Kind, string Table,
    long SourceRootPageObservation, string? HistoricalSql);
public sealed record ProfileTransferTaskSqlTableObservation(int SourceTableOrdinal, string Name, string PhysicalKind, string SourceSchemaSha256,
    bool HasSourceRowId, byte ObservationState, IReadOnlyList<ProfileTransferTaskSqlColumn> Columns,
    long ObservedRowCount, long ObservedRawBytes, long DeliveredRowCount,
    long DeliveredPageCount, long DeliveredEncodedBytes, long DirectBlobCarrierCount,
    long SerializedOrInlineCarrierCount, string? SourceDeliveredPageSequenceSha256,
    bool DerivedSourcePayloadStructurallyExcluded);
public sealed record ProfileTransferTaskSqlMetadata(byte ReadState, byte? Fault,
    byte StoragePresence, byte? TextEncoding, long? UserVersion,
    bool SourceReadCommitWasActuallyKnown, IReadOnlyList<ProfileTransferTaskSqlSchemaObject> Schema,
    IReadOnlyList<ProfileTransferTaskSqlTableObservation> Tables,
    ProfileTransferDocumentExcludedPresence SourceFirstFailurePresence, int SourceRetirementFailureCount)
{
    public int FormatVersion => 1;
    public bool LegacyTaskDocumentIndependentlyRequired => true;
}
public sealed record ProfileTransferTaskSqlRow(string Table, long SourcePageOrdinal,
    long SourceRowOrdinal, long? SourceRowId, ProfileTransferDocumentValue Content);
