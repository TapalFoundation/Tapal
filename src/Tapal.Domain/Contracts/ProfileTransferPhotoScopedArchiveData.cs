namespace Tapal.Core.Contracts;

// These values describe archive syntax only. They do not authorize a source
// read, publication, principal match, cleanup or restored target effect.
public enum ProfileTransferPhotoScopedVariant : byte { PublishedPair = 1, SourceHistoryMetadata = 2 }
public enum ProfileTransferPhotoSourceRole : byte { CurrentPhotoCache = 1, HistoricalRecoveryPhoto = 2 }
public enum ProfileTransferPhotoSourceForm : byte { AuthenticatedEnvelope = 1, PlaintextLegacy = 2 }
public enum ProfileTransferPhotoDirectoryForm : byte { CurrentHashedAccount = 1, LegacySafeSegmentAccount = 2, RootMarker = 3 }
public enum ProfileTransferPhotoResolution : byte
{
    CurrentCachedContact = 1, RemovalCachedContact = 2, HistoricalCachedContact = 3,
    AuthenticatedSidecarOnlyHistorical = 4, LegacyAuthorityIncompleteHistory = 5,
    PlaintextLegacyHistory = 6, AuthenticatedMetadataWithoutStoredDigest = 7, SourceHistoryMetadata = 8
}
public enum ProfileTransferPhotoAuthentication : byte
{ AuthenticatedEnvelope = 1, UnauthenticatedPlaintext = 2, UnauthenticatedAsciiControl = 3 }
public enum ProfileTransferPhotoIntegrity : byte
{ StoredDigestMatched = 1, NoStoredImageDigest = 2, UnpublishedBytesOnly = 3, ImageAbsent = 4 }
public enum ProfileTransferPhotoGenerationRelation : byte
{ NotApplicable = 0, ExactObservedWriter = 1, AdvancedObservedSettings = 2, HistoricalCreationOnly = 3, LegacyMissing = 4 }
public enum ProfileTransferPhotoContextAvailability : byte
{ CompleteCopiedContext = 1, CapturedHistoryContextUnavailable = 2, LegacyAuthorityIncomplete = 3, NotRequiredForSourceHistory = 4 }
public enum ProfileTransferPhotoSourceUriRedaction : byte
{ NoNonemptyPrivateUriObserved = 0, PrivateSourceUriRedacted = 1 }
public enum ProfileTransferPhotoSourceHistoryStatus : byte
{ NotSourceHistory = 0, OrphanPublishedMetadata = 1, UnpublishedMetadata = 2 }
public enum ProfileTransferPhotoMaterialKind : byte { None = 0, AdmittedImage = 1, UnpublishedBytes = 2 }
public enum ProfileTransferPhotoImageAgreement : byte
{ NotApplicable = 0, LengthAndKnownTypeAgree = 1, LengthAgreesDeclaredTypeUnrecognized = 2 }
public enum ProfileTransferPhotoObservedMediaType : byte { Jpeg = 1, Png = 2, Gif = 3, Webp = 4, Bmp = 5 }
public enum ProfileTransferPhotoDocumentCollection : byte { Account = 1, TerminalAccountRemovalReceipt = 2 }
public enum ProfileTransferPhotoControlKind : byte { RootRemovalIntent = 1, AccountPendingMarker = 2 }
public enum ProfileTransferPhotoControlSourceFormat : byte
{ RootAccountHash64 = 1, RootAccountAndLegacyHash128 = 2, RootOperationV2_197 = 3, AccountMarkerHash64 = 4 }
public enum ProfileTransferPhotoContentRole : byte { ScopedMetadata = 1, ControlHistory = 2 }

public sealed record ProfileTransferPhotoSqlAnchor(string ManifestItemId, long SourceNamespaceOrdinal,
    int Catalog, ushort TableOrdinal, long SourceRowOrdinal, long SourcePageOrdinal, long? SourceRowId);
public sealed record ProfileTransferPhotoDocumentAnchor(string ManifestItemId, long SourceNamespaceOrdinal,
    byte DefinitionOrdinal, ProfileTransferDocumentRole DocumentRole, int SourceOccurrence,
    ProfileTransferPhotoDocumentCollection Collection, int RowOrdinal);
public sealed record ProfileTransferPhotoHistoryAnchor(string ContainerItemId, long EpisodeOrdinal, long SourceNamespaceOrdinal);
public sealed record ProfileTransferPhotoMaterialObservation(ProfileTransferAssetRecordReference Reference,
    long ObservedLength, string ComputedSha256, ProfileTransferPhotoObservedMediaType? ObservedMediaType = null);

public sealed record ProfileTransferPhotoScopedProvenance(
    ProfileTransferPhotoSourceRole SourceRole, ProfileTransferPhotoSourceForm SourceForm,
    ProfileTransferPhotoDirectoryForm DirectoryForm, ProfileTransferPhotoResolution Resolution,
    ProfileTransferPhotoAuthentication Authentication, ProfileTransferPhotoIntegrity Integrity,
    ProfileTransferPhotoGenerationRelation GenerationRelation, ProfileTransferPhotoContextAvailability ContextAvailability,
    ProfileTransferPhotoSourceUriRedaction SourceUriRedaction, ProfileTransferPhotoSourceHistoryStatus SourceHistoryStatus,
    ProfileTransferPhotoMaterialKind MaterialKind, ProfileTransferPhotoImageAgreement ImageAgreement,
    ProfileTransferAssetRecordReference SelfReference, ProfileTransferPhotoMaterialObservation? Material = null,
    ProfileTransferPhotoSqlAnchor? ContactSql = null, ProfileTransferPhotoSqlAnchor? AccountSql = null,
    ProfileTransferPhotoSqlAnchor? RemovalPreimageSql = null, ProfileTransferPhotoSqlAnchor? RemovalIntentSql = null,
    ProfileTransferPhotoDocumentAnchor? AccountDocument = null, ProfileTransferPhotoHistoryAnchor? HistoryEpisode = null)
{
    public bool RequiresFreshBindingAndConsent => true;
}

public sealed class ProfileTransferPhotoScopedArchiveData
{
    public ProfileTransferPhotoScopedArchiveData(ProfileTransferPhotoScopedVariant variant,
        IReadOnlyList<ProfileTransferPhotoArchiveField> fields, ProfileTransferPhotoScopedProvenance provenance)
    {
        ArgumentNullException.ThrowIfNull(fields); ArgumentNullException.ThrowIfNull(provenance);
        if (fields.Count != 13) throw new ArgumentException("The photo field count must be thirteen.", nameof(fields));
        var snapshot = new ProfileTransferPhotoArchiveField[13];
        for (var index = 0; index < snapshot.Length; index++)
            snapshot[index] = fields[index] ?? throw new ArgumentException("A photo field is absent.", nameof(fields));
        Variant = variant; Fields = Array.AsReadOnly(snapshot); Provenance = provenance;
    }
    public ProfileTransferPhotoScopedVariant Variant { get; }
    public IReadOnlyList<ProfileTransferPhotoArchiveField> Fields { get; }
    public ProfileTransferPhotoScopedProvenance Provenance { get; }
    public int FormatVersion => 2;
    public bool RequiresFreshBindingAndConsent => true;
}

public sealed record ProfileTransferPhotoControlProvenance(
    ProfileTransferPhotoSourceRole SourceRole, ProfileTransferPhotoDirectoryForm DirectoryForm,
    ProfileTransferPhotoControlKind Kind, ProfileTransferPhotoControlSourceFormat SourceFormat,
    ProfileTransferAssetRecordReference SelfReference,
    ProfileTransferPhotoDocumentAnchor? AccountDocument = null, ProfileTransferPhotoHistoryAnchor? HistoryEpisode = null,
    ProfileTransferPhotoSqlAnchor? RemovalPreimageSql = null, ProfileTransferPhotoSqlAnchor? RemovalIntentSql = null,
    ProfileTransferAssetRecordReference? RelatedRootControl = null)
{
    public ProfileTransferPhotoAuthentication Authentication => ProfileTransferPhotoAuthentication.UnauthenticatedAsciiControl;
    public ProfileTransferPhotoGenerationRelation GenerationRelation => ProfileTransferPhotoGenerationRelation.NotApplicable;
    public bool RequiresFreshBindingAndConsent => true;
}
public sealed class ProfileTransferPhotoControlArchiveData
{
    public ProfileTransferPhotoControlArchiveData(ProfileTransferPhotoControlProvenance provenance,
        IReadOnlyList<ProfileTransferPhotoPresence> presences)
    {
        ArgumentNullException.ThrowIfNull(provenance); ArgumentNullException.ThrowIfNull(presences);
        if (presences.Count != 4) throw new ArgumentException("The control field count must be four.", nameof(presences));
        Provenance = provenance;
        Presences = Array.AsReadOnly(new[] { presences[0], presences[1], presences[2], presences[3] });
    }
    public ProfileTransferPhotoControlProvenance Provenance { get; }
    public IReadOnlyList<ProfileTransferPhotoPresence> Presences { get; }
    public int FormatVersion => 1;
    public bool RequiresFreshBindingAndConsent => true;
}

// The current self is a declaration, because its length/hash cannot appear in
// its own content. Decode supplies the completed terminal separately. These
// public descriptors are inert and never replace the real RecordProducer.
public sealed record ProfileTransferPhotoSelfRecordDeclaration(ProfileTransferAssetRecordReference Reference,
    ProfileTransferAssetRecordHeader Header, ProfileTransferPhotoContentRole ContentRole);
public sealed record ProfileTransferPhotoMaterialNode(ProfileTransferAssetRecordReference Reference,
    ProfileTransferAssetRecordSummary CompletedRecord, ProfileTransferPhotoMaterialKind Kind,
    ProfileTransferPhotoObservedMediaType? ObservedMediaType = null);
public sealed record ProfileTransferPhotoRelatedControlNode(ProfileTransferAssetRecordReference Reference,
    ProfileTransferAssetRecordSummary CompletedRecord, ProfileTransferPhotoControlKind Kind,
    ProfileTransferPhotoControlSourceFormat SourceFormat);
public sealed record ProfileTransferPhotoSqlTableDeclaration(string ManifestItemId, long SourceNamespaceOrdinal,
    int Catalog, ushort SourceTableOrdinal, string TableName, string SourceSchemaSha256);
public sealed record ProfileTransferPhotoSqlRowNode(ProfileTransferPhotoSqlAnchor Anchor,
    ProfileTransferItem ArchiveItem, ProfileTransferSqlArchiveRow ProjectedRow,
    long DeclaredTableRows, long DeclaredTablePages, ProfileTransferPhotoSqlTableDeclaration TableDeclaration,
    ProfileTransferPhotoHistoryAnchor? ParentEpisode = null);
public sealed record ProfileTransferPhotoDocumentNode(ProfileTransferPhotoDocumentAnchor Anchor,
    ProfileTransferItem ArchiveItem, ProfileTransferDocumentPresence Presence, int? SourceSchema,
    ProfileTransferDocumentSourceForm SourceForm, int DeclaredCollectionRows,
    ProfileTransferPhotoHistoryAnchor? ParentEpisode = null);
public sealed record ProfileTransferPhotoHistoryNode(ProfileTransferPhotoHistoryAnchor Anchor,
    ProfileTransferItem ArchiveItem, long DeclaredEpisodes, int Catalog);

public sealed class ProfileTransferPhotoArchiveGraph
{
    public ProfileTransferPhotoArchiveGraph(ProfileTransferPhotoSelfRecordDeclaration self,
        ProfileTransferAssetRecordSummary? completedSelf = null, ProfileTransferPhotoMaterialNode? material = null,
        ProfileTransferPhotoRelatedControlNode? relatedControl = null,
        IReadOnlyList<ProfileTransferPhotoSqlRowNode>? sqlRows = null,
        ProfileTransferPhotoDocumentNode? document = null, ProfileTransferPhotoHistoryNode? history = null)
    {
        ArgumentNullException.ThrowIfNull(self);
        var count = sqlRows?.Count ?? 0;
        if (count > 4) throw new ArgumentException("A photo graph has at most four SQL rows.", nameof(sqlRows));
        var rows = new ProfileTransferPhotoSqlRowNode[count];
        for (var index = 0; index < count; index++)
            rows[index] = sqlRows![index] ?? throw new ArgumentException("A SQL row node is absent.", nameof(sqlRows));
        // ProjectedRow already owns an immutable fixed field snapshot. Retain
        // that bounded actual row; do not copy its entire JSON/text payload.
        Self = self; CompletedSelf = completedSelf; Material = material; RelatedControl = relatedControl;
        SqlRows = Array.AsReadOnly(rows); Document = document; History = history;
    }
    public ProfileTransferPhotoSelfRecordDeclaration Self { get; }
    public ProfileTransferAssetRecordSummary? CompletedSelf { get; }
    public ProfileTransferPhotoMaterialNode? Material { get; }
    public ProfileTransferPhotoRelatedControlNode? RelatedControl { get; }
    public IReadOnlyList<ProfileTransferPhotoSqlRowNode> SqlRows { get; }
    public ProfileTransferPhotoDocumentNode? Document { get; }
    public ProfileTransferPhotoHistoryNode? History { get; }
}
