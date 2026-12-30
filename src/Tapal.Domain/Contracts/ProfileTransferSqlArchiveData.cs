namespace Tapal.Core.Contracts;

// Closed inert archive data. Nothing here issues a source read, account, writer,
// Prepared artifact, deletion, sync, schedule, replay or restored destination.
public enum ProfileTransferSqlDisposition
{
    TextObservation, IntegerObservation, AuthorityDetailsOmitted, DiagnosticDetailsOmitted,
    PrivatePathDetailsOmitted, AssembledAssetReference, ClassifiedPhotoReference,
    ClosedStringListJson, ClosedInt32ListJson, ClosedCalendarTemporalJson,
    RemappedArchivalRelationship, SequenceHistoricalScalar,
    ExistingQueuedPolicy, ExistingActualRulesProjection, DerivedCountObservationOnly,
    InertCleaningBatchDocument
}
public enum ProfileTransferSqlValueKind
{ Null, Integer, RealBits, Text, ClosedStringListJson, ClosedInt32ListJson, ClosedCalendarTemporalJson, AssetReference, ArchivalRelationship, DetailsOmitted, Blob }
public enum ProfileTransferSqlPresence { Null, Empty, Present }
public enum ProfileTransferSqlRelationKind
{
    ProviderFetchEpisode, ContentPublicationEpisode, ContentCreationEpisode, RuleCreationEpisode,
    BlobCaptureAttempt, RestoredAccountReservation, ImportRun, ImportSource,
    ProviderInventoryEpisode, ProviderIssuanceEpisode, ImapScanIntent, ImapScanEpisode, ImapSummaryEpisode,
    AccountRemovalEpisode, RestoredAccountEpisode, PopScopeEpisode
}

// The raw source key is confined to an actual retained capture mapping. It must
// never be written to an archive/log/diagnostic. This key and any supplied mapping
// are data, not evidence that a genuine assembler issued the archival reference.
public sealed record ProfileTransferSqlRelationshipKey(ProfileTransferSqlRelationKind Kind, string RawSourceKey,
    string SourceTableName, long SourceRowOrdinal, string SourceColumnName);
public sealed record ProfileTransferSqlValue(ProfileTransferSqlValueKind Kind, long NumberBits,
    string? Text, ProfileTransferSqlPresence Presence, ProfileTransferSqlDisposition Disposition,
    ProfileTransferSqlRelationKind? RelationKind = null)
{
    // Borrowed from the real projection owner. Only the closed SQL121
    // inert Cleaning document columns admit this inert byte representation.
    public ReadOnlyMemory<byte> Bytes { get; init; }
}
public sealed record ProfileTransferSqlField(string Name, ProfileTransferSqlValue Value);
public sealed class ProfileTransferSqlArchiveRow
{
    public ProfileTransferSqlArchiveRow(string tableName, string sourceSchemaSha256, int sourceCatalog,
        long sourcePageOrdinal, long sourceRowOrdinal, long? sourceRowId, IReadOnlyList<ProfileTransferSqlField> fields)
    {
        TableName = tableName; SourceSchemaSha256 = sourceSchemaSha256; SourceCatalog = sourceCatalog;
        SourcePageOrdinal = sourcePageOrdinal; SourceRowOrdinal = sourceRowOrdinal; SourceRowId = sourceRowId;
        Fields = Array.AsReadOnly(fields.ToArray());
    }
    public string TableName { get; }
    public string SourceSchemaSha256 { get; }
    public int SourceCatalog { get; }
    public long SourcePageOrdinal { get; }
    public long SourceRowOrdinal { get; }
    public long? SourceRowId { get; }
    public IReadOnlyList<ProfileTransferSqlField> Fields { get; }
}
public sealed record ProfileTransferSqlTableObservation(string TableName, string SourceSchemaSha256,
    ProfileLogicalSqlTableClass SourceClassification, long ObservedRowCount, long DeliveredRowCount,
    long DeliveredPageCount, long DeliveredEncodedBytes, ProfileLogicalSqlReadState SourceReadState,
    ProfileLogicalSqlFault? SourceFault);
public sealed record ProfileTransferSqlColumnPolicy(string Name, string DeclaredType, int PrimaryKeyOrder,
    ProfileLogicalSqlReferenceKind ReferenceKind, string? ReferencedTable,
    ProfileTransferSqlDisposition Disposition, ProfileTransferSqlRelationKind? RelationKind);
public sealed class ProfileTransferSqlTablePolicy
{
    public ProfileTransferSqlTablePolicy(string name, string schemaSha256, int minimumCatalog,
        bool hasSourceRowId, bool derived, IReadOnlyList<ProfileTransferSqlColumnPolicy> columns)
    {
        Name = name; SchemaSha256 = schemaSha256; MinimumCatalog = minimumCatalog;
        HasSourceRowId = hasSourceRowId; Derived = derived; Columns = Array.AsReadOnly(columns.ToArray());
    }
    public string Name { get; }
    public string SchemaSha256 { get; }
    public int MinimumCatalog { get; }
    public bool HasSourceRowId { get; }
    public bool Derived { get; }
    public IReadOnlyList<ProfileTransferSqlColumnPolicy> Columns { get; }
}
