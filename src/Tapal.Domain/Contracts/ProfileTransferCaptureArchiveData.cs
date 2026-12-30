[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("Tapal.Data")]

namespace Tapal.Core.Contracts;

// TPCA0001 and explicitly versioned TPCA0002/TPCA0003/TPCA0004 are closed archive syntax.
// These types confer no source, native,
// identity, effect, stage, Prepared, cross-item join or restore authority.
public enum ProfileTransferCaptureSourceFamily : byte
{ MailSql = 1, TaskSql = 2, RulesSql = 3, Document = 4, ManagedBlob = 5, Photo = 6, Recovery = 7, Sound = 8, MailOutcomeHistory = 9 }
public enum ProfileTransferCaptureStateFamily : byte { NoOriginalReadEnum = 0, LogicalSql = 1, RulesSql = 2 }
public enum ProfileTransferCaptureCapability : byte { Unobserved, Supported, Unsupported, Unqualified }
public enum ProfileTransferCaptureStorage : byte { Unobserved, Absent, Present, Unavailable }
public enum ProfileTransferCapturePolicy : byte { InertPayload, PresenceOnly, StructuralOmission, UnresolvedModelReference }
public enum ProfileTransferCaptureCommit : byte { Unobserved, OriginalCommitKnown }
public enum ProfileTransferCaptureGroupKind : byte { LogicalPayload = 1, TaskContainer = 2, DocumentPayload = 3, AssetPack = 4, SoundItem = 5, RulesHistory = 6 }
public enum ProfileTransferCaptureSelector : byte { WholeItem, Rows, LateTaskMetadata }
public enum ProfileTransferCaptureRoot : byte { ManagedBlob = 1, Photo = 2, HistoricalModelReference = 3, Sound = 4, Recovery = 5, MailOutcomeHistory = 6 }
public enum ProfileTransferCaptureAliasSpace : byte { None, SqlAsset, SqlHistory, DocumentHistory, DocumentAsset }
public enum ProfileTransferCaptureDocumentAssetKind : byte { ImportedNotificationSound = 1 }
public enum ProfileTransferCaptureCarrier : byte { Sql = 1, Document = 2, Task = 3, Sound = 4 }
public enum ProfileTransferCaptureAssetPresence : byte { Null = 1, Empty = 2, Value = 3 }
public enum ProfileTransferCaptureKeyEncoding : byte { None, Utf8, Utf16LittleEndian, Utf16BigEndian, SqlInteger, SqlReal, Blob }
public enum ProfileTransferCaptureParentFamily : byte { Account = 1, Message, Attachment, Contact, Journal, Publication, HistoricalEpisode }
public enum ProfileTransferCaptureScalarPresence : byte { Unobserved, Null, Malformed, Known }
// Integer SQL state is preserved signed, including values outside TEXT domains.
// Each TEXT family admits only the actual Source7 table's closed domain.
public enum ProfileTransferCaptureInertStateFamily : byte
{ Unobserved, Null, Malformed, SqlInteger, DraftOrProviderPublicationText, GenericBlobPublicationText, ImportBlobPublicationText, DeferredDeletionText }
public enum ProfileTransferCaptureResolution : byte { NoValue, Unresolved, Matched, HistoricalMissing, PrivateModelOmitted, StructuralAuthorityOmitted }
public enum ProfileTransferCaptureJoin : byte { Unobserved, Resolved, MissingHistorical, Unqualified }
public enum ProfileTransferCaptureDisposition : byte
{ Included, AuthorityOmitted, SecretOmitted, PrivatePathOmitted, DiagnosticOmitted, FreshConsentRequired, UnresolvedModelReference, DerivedOrHelperPresence, HistoryMissing, Unqualified, Unsupported, Absent }
public enum ProfileTransferCaptureTargetTag : byte { PackRecord = 1, SoundItem = 2, MissingHistorical = 3, PrivateModelOmitted = 4, StructuralAuthorityOmitted = 5, RulesEpisode = 6 }

public sealed record ProfileTransferCaptureHeader(long ObservedCaptureUnixMilliseconds, int DeclaredSourceCount)
{
    // The original constructor/deconstruction defaults to exact TPCA0001.
    // A caller explicitly requests TPCA0002/TPCA0003/TPCA0004; cloning retains this immutable value.
    public int SchemaVersion { get; init; } = 1;
}
public sealed record ProfileTransferCaptureRepairHeld(byte DefinitionOrdinal, ProfileTransferDocumentRole Role,
    int SourceOccurrence, ProfileTransferDocumentPresence Presence);
public readonly record struct ProfileTransferCaptureLocator(ushort SourceId, ProfileTransferCaptureCarrier Carrier,
    uint PayloadGroup, long RowOrNodeOrdinal, int FieldOrdinal, int ElementOrdinal,
    ProfileTransferDocumentRole Role, int SourceOccurrence);
public abstract record ProfileTransferCaptureRecord;
// TPCA5 inert membership evidence only. ParentId is the original exported
// account/conversation row ID; it gains meaning only through the same sealed
// input's unique parent witness. Store uses OriginalId=epoch and Incarnation=
// namespace. No field is a current reference, credential or import permission.
public enum ProfileTransferCapturePeerKind : byte { Store = 1, Account, Conversation, Message }
public sealed record ProfileTransferCapturePeerMembershipWitness(ushort SourceId,
    uint PayloadGroup, ushort SourceTableOrdinal, ushort KnownTableId,
    long PageOrdinal, long RowOrdinal, long? SourceRowId,
    ProfileTransferCapturePeerKind Kind, long WitnessOrdinal,
    string OriginalId, string Incarnation, string? ParentId,
    bool Removed, int SourceCatalog) : ProfileTransferCaptureRecord;
public sealed record ProfileTransferCaptureSourceDeclaration(ushort SourceId, ProfileTransferCaptureSourceFamily Family, ushort ConfiguredRosterOrdinal, ProfileTransferCaptureCapability Capability, ProfileTransferCaptureStorage Storage, ProfileTransferCapturePolicy Policy) : ProfileTransferCaptureRecord;
public sealed record ProfileTransferCaptureSourceOutcome(ushort SourceId, ProfileTransferCaptureStateFamily StateFamily, byte OriginalReadState, byte? OriginalFault, ProfileTransferCaptureCommit Commit, ProfileTransferDocumentExcludedPresence FirstFailurePresence, long RetirementFailureCount, int? ObservedCatalog, long? ObservedUserVersion, long? ObservedJournalHead, ProfileLogicalSqlTextEncoding? ObservedTextEncoding, string? ObservedSchemaSha256, uint HistoryPayloadGroup) : ProfileTransferCaptureRecord;
public sealed record ProfileTransferCapturePayloadDeclaration(ushort SourceId, ProfileTransferCaptureGroupKind GroupKind, uint GroupOrdinal, string ManifestItemId, ProfileTransferPayloadKind ManifestKind, int PayloadSchema, ProfileTransferCaptureSelector Selector, long FirstLogicalOrdinal, long LogicalCount, ProfileTransferDocumentRole SourceRole) : ProfileTransferCaptureRecord;
public sealed record ProfileTransferCaptureTableObservation(ushort SourceId, ushort SourceTableOrdinal, ushort KnownTableId, ProfileLogicalSqlTableClass Classification, bool HasRowId, ProfileLogicalSqlTextEncoding Encoding, string SchemaSha256, long ObservedRows, long ObservedRawBytes, long DeliveredRows, long DeliveredPages, long DeliveredEncodedBytes, long DirectBlobCarriers, long SerializedCarriers, string? PageSequenceSha256, uint PayloadGroup) : ProfileTransferCaptureRecord;
public sealed record ProfileTransferCaptureDocumentFact(ushort SourceId, byte DefinitionOrdinal, ProfileTransferDocumentRole Role, int SourceOccurrence, uint FactOrdinal, ProfileTransferDocumentPresence Presence, int? SourceSchema, ProfileTransferDocumentSourceForm? SourceForm, ProfileTransferDocumentEncoding? Encoding, long? SourceFileLength, long PortableLogicalLength, string? PortableLogicalSha256, uint PayloadGroup, ProfileTransferCaptureRepairHeld? RepairHeld, ProfileTransferCaptureDisposition Disposition) : ProfileTransferCaptureRecord;
public sealed record ProfileTransferCaptureRootObservation(ushort SourceId, ProfileTransferCaptureRoot Root, ProfileTransferCaptureCapability Capability, ProfileTransferCaptureStorage Storage, long? Entries, long? Files, long? Directories, long? Unreferenced, long? Orphans, long? Matched, long? HistoryMissing, long? Unqualified, ProfileTransferCaptureDisposition Disposition) : ProfileTransferCaptureRecord;
public sealed record ProfileTransferCaptureSqlNamespace(ushort SourceId, ushort NamespaceOrdinal, string ExactActualPrefix, long ActualAliasGroupCount) : ProfileTransferCaptureRecord;
// V2/V3 tag7 syntax, distinguished by a closed high-bit source marker.
// The public SourceId is the original declared Document source, never the marker.
public sealed record ProfileTransferCaptureDocumentAssetNamespace(ushort SourceId, ushort NamespaceOrdinal,
    string ExactActualPrefix, long ActualAliasGroupCount) : ProfileTransferCaptureRecord;
public sealed record ProfileTransferCaptureAliasDefinition(ProfileTransferCaptureAliasSpace AliasSpace, byte RelationKind, ushort NamespaceOrdinal, long CanonicalPositiveOrdinal, long TargetOrdinal) : ProfileTransferCaptureRecord
{
    // V3 DocumentAsset syntax only: exact original imported leaf copied from
    // the genuine closed sound/receipt issuer. Data confers no source or target rights.
    // The existing constructor/deconstruction and v1/v2 default remain unchanged.
    public string? ExactImportedSoundLeaf { get; init; }
}
public sealed record ProfileTransferCaptureAssetOccurrence(long OccurrenceOrdinal, ProfileTransferCaptureLocator Locator, ProfileTransferCaptureAssetPresence Presence, ProfileTransferCaptureKeyEncoding Encoding, ProfileTransferCaptureAliasSpace AliasSpace, byte RelationKind, ushort NamespaceOrdinal, long AliasOrdinal, ProfileTransferCaptureResolution Resolution) : ProfileTransferCaptureRecord;
public sealed record ProfileTransferCaptureParentEdge(ProfileTransferCaptureParentFamily Family, ProfileTransferCaptureLocator Child, ProfileTransferCaptureLocator Parent, ProfileTransferCaptureJoin Observation) : ProfileTransferCaptureRecord;
public sealed record ProfileTransferCaptureParentObservation(ProfileTransferCaptureParentFamily Family, ProfileTransferCaptureLocator Locator, ProfileTransferCaptureScalarPresence LengthPresence, long ObservedLength, ProfileTransferCaptureScalarPresence HashPresence, string? ObservedContentHash, ProfileTransferCaptureInertStateFamily StateFamily, int OriginalInertState) : ProfileTransferCaptureRecord;
public sealed record ProfileTransferCaptureHistoricalOccurrence(ProfileTransferCaptureLocator Locator, ProfileTransferCaptureAliasSpace AliasSpace, byte OriginalRelationKind, long CanonicalPositiveOrdinal, ProfileTransferCaptureJoin Observation) : ProfileTransferCaptureRecord;

// Opaque same-read source transport, not archival syntax or a copied status.
// Construction is internal to Core's trusted Data/Mime assemblies. No public
// factory, subclass, record clone, rebind or guard/settlement mutation exists.
public sealed class ProfileTransferRulesEpisodeSourceBorrow
{
    private readonly object registry, receiver, stage, seal, sourceOwner, sourceFrame;
    private readonly uint group;
    private readonly ProfileTransferRulesArchiveData produced;
    private readonly Action requireCurrent, requireSettled;
    internal ProfileTransferRulesEpisodeSourceBorrow(object registry, object receiver, object stage,
        object seal, uint group, object sourceOwner, object sourceFrame, ProfileTransferRulesArchiveData produced,
        Action fixedRequireCurrent, Action fixedRequireSettled)
    {
        ArgumentNullException.ThrowIfNull(registry); ArgumentNullException.ThrowIfNull(receiver);
        ArgumentNullException.ThrowIfNull(stage); ArgumentNullException.ThrowIfNull(seal);
        ArgumentNullException.ThrowIfNull(sourceOwner); ArgumentNullException.ThrowIfNull(sourceFrame);
        ArgumentNullException.ThrowIfNull(produced); ArgumentNullException.ThrowIfNull(fixedRequireCurrent);
        ArgumentNullException.ThrowIfNull(fixedRequireSettled);
        if (group == 0) throw new InvalidOperationException("The actual Rules source borrow is not bound.");
        fixedRequireCurrent();
        this.registry = registry; this.receiver = receiver; this.stage = stage; this.seal = seal;
        this.group = group; this.sourceOwner = sourceOwner; this.sourceFrame = sourceFrame;
        this.produced = produced; requireCurrent = fixedRequireCurrent; requireSettled = fixedRequireSettled;
    }
    private void RequireExact(object registry, object receiver, object stage, object seal, uint group)
    {
        if (!ReferenceEquals(this.registry, registry) || !ReferenceEquals(this.receiver, receiver) ||
            !ReferenceEquals(this.stage, stage) || !ReferenceEquals(this.seal, seal) || this.group != group ||
            sourceOwner is null || sourceFrame is null)
            throw new InvalidOperationException("The actual Rules source borrow has a different owner or stage.");
    }
    public void RequireCurrent(object registry, object receiver, object stage, object seal, uint group)
    { RequireExact(registry, receiver, stage, seal, group); requireCurrent(); }
    public void RequireSettled(object registry, object receiver, object stage, object seal, uint group)
    { RequireExact(registry, receiver, stage, seal, group); requireSettled(); }
    public ProfileTransferRulesArchiveData CopyActualProduced(object registry, object receiver, object stage, object seal, uint group)
    { RequireCurrent(registry, receiver, stage, seal, group); return produced; }
}

// Version4 direct observed correspondence. These scalar coordinates cannot
// recover omitted SQL keys or issue current Rules/source/import authority.
public sealed record ProfileTransferCaptureRulesEpisodeCorrespondence(ushort MailSourceId,
    uint RulesPayloadGroup, int SourceTableOrdinal, ushort KnownTableId, int KeyFieldOrdinal,
    long PageOrdinal, long RowOrdinal, long? SourceRowId, int EpisodeOrdinal,
    long TargetOrdinal, byte RosterFormat, ProfileTransferDocumentRole Role,
    int SourceOccurrence, ProfileTransferCaptureJoin Observation) : ProfileTransferCaptureRecord;
public sealed record ProfileTransferCaptureProjectionObservation(ushort SourceId, ProfileTransferCaptureLocator Locator, ProfileTransferCaptureDisposition Disposition, ProfileTransferDocumentExcludedPresence OriginalPresence) : ProfileTransferCaptureRecord;

public abstract record ProfileTransferCaptureTarget(long TargetOrdinal) : ProfileTransferCaptureRecord;
public sealed record ProfileTransferCapturePackTarget(long TargetOrdinal, uint PayloadGroup, string ManifestItemId,
    string OperationNamespace, ProfileTransferAssetRootKind Root, long RecordOrdinal, ProfileTransferAssetType Type,
    int Schema, long PlaintextLength, string PlaintextSha256, ProfileTransferAssetReferenceDisposition Disposition)
    : ProfileTransferCaptureTarget(TargetOrdinal);
public sealed record ProfileTransferCaptureSoundTarget(long TargetOrdinal, uint PayloadGroup, string ManifestItemId,
    ProfileTransferPayloadKind ManifestKind, int Schema, long CanonicalWaveLength, string CanonicalWaveSha256,
    ProfileTransferAssetReferenceDisposition Disposition) : ProfileTransferCaptureTarget(TargetOrdinal);
// The whole-stage seal is the real TPRA item seal, not an episode digest.
public sealed record ProfileTransferCaptureRulesEpisodeTarget(long TargetOrdinal,
    uint PayloadGroup, string ManifestItemId, int Schema, int EpisodeOrdinal,
    byte RosterFormat, long PlaintextLength, string PlaintextSha256)
    : ProfileTransferCaptureTarget(TargetOrdinal);
public sealed record ProfileTransferCaptureOmissionTarget(long TargetOrdinal, ProfileTransferCaptureTargetTag TargetTag,
    ProfileTransferCaptureDisposition Reason, ProfileTransferDocumentExcludedPresence OriginalPresence)
    : ProfileTransferCaptureTarget(TargetOrdinal);

// Fixed count vector: immutable scalars, no caller-mutable IReadOnlyList.
public sealed record ProfileTransferCaptureCounts(long Declarations, long Outcomes, long Payloads, long Tables,
    long Documents, long Roots, long Namespaces, long Targets, long Aliases, long Occurrences,
    long Edges, long Parents, long HistoricalRelations, long Projections)
{
    // Only TPCA5 serializes this extra counter; old positional/default syntax
    // and constructors retain their exact fourteen-count vector.
    public long PeerMembershipWitnesses { get; init; }
}
public sealed record ProfileTransferCaptureSummary(ProfileTransferCaptureHeader Header,
    ProfileTransferCaptureCounts Counts, long TotalRecords, long CompleteEncodedLength);

// A caller must pre-retain the exact bridge before issuing a codec. Native IO
// receives independently owned copied memory, never the codec's control buffer.
// JoinBorrowedMemoryAsync joins only this bridge's actual copied operations and
// borrow/context retirement. It MUST NOT join the encompassing source, full
// Stage/Registry, read lease, coordinator or output lifetime. Task success/parse
// success is no replacement for the actual bridge's cached physical ownership.
public interface IProfileTransferCaptureArchiveCopiedSink
{
    // Success means every borrowed byte has been copied before Task completion.
    // A failed copy keeps its actual borrower/child in this exact bridge until
    // cached JoinBorrowedMemoryAsync succeeds; codec memory cannot be released.
    Task WriteCopiedAsync(ReadOnlyMemory<byte> borrowedControl, CancellationToken token);
    Task JoinBorrowedMemoryAsync();
}
public interface IProfileTransferCaptureArchiveCopiedSource
{
    // Native IO fills bridge-owned memory; success copies only the returned
    // count into this codec control before completing. Zero is actual source EOF.
    // Failure retains the real copy/native borrower until its cached join.
    Task<int> ReadCopiedAsync(Memory<byte> borrowedControl, CancellationToken token);
    Task JoinBorrowedMemoryAsync();
}
