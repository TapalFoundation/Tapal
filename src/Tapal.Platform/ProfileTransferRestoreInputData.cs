using Tapal.Core.Contracts;

namespace Tapal.Platform;

/// <summary>Explicit caller capacity policy. It neither selects an input nor
/// authorizes an import. Counts refer to Tapal-owned payload/reference capacity;
/// runtime heap/GC and SDK-internal allocations remain dependencies. Descriptor
/// capacity includes the selected Windows private-file helper identity token
/// alongside actual simultaneously owned files.</summary>
public sealed record ProfileTransferRestoreInputBudget(long MaximumOwnedMemoryBytes,
    long MaximumPrivateStagingBytes, int MaximumOpenDescriptors)
{
    public ProfileTransferMailOutcomeHistoryBudget? MailOutcomeHistory { get; init; }
}

// Applicability is inert evidence issued by the current retained input. It
// never supplies the private dispatch plan, consumed row or target authority.
[Flags]
public enum ProfileTransferRestoreApplicabilityHold : ulong
{
    None = 0,
    PeerMembershipUnavailable = 1,
    OriginalSqlOutcomeIncomplete = 2,
    UnsupportedNonemptyCarrier = 4,
    UnsupportedNonemptySqlFamily = 8,
    StructuralSchemaUnavailable = 16,
    DifferentSqlSource = 32,
    PeerParentCapacityExceeded = 64,
    PeerManifestCapacityExceeded = 128,
    PeerStoreUnavailable = 256,
    PeerAccountCapacityExceeded = 512,
    PeerContentNeedsUnsupportedCrypto = 1024,
    ConfiguredMappingCapacityExceeded = 2048,
    MailAssetWriterCapacityExceeded = 4096,
    MailAssetFileMainOutcomeRequired = 8192
}
public enum ProfileTransferRestoreItemApplicability
{ ValidatedControl, ValidatedEmptyCarrier, CandidateStructuralSchemaEvidence, CandidateInertPeerHistory, Refused, CandidateJournalEntries, CandidateLocalCalendarRoots, CandidateLocalContacts, CandidateLocalMailAccounts, CandidateLocalMailFolders, CandidateLocalStructuredMailMessages, CandidateLocalMailAssetPack, CandidateLocalMailAssetChildren, CandidateInertHistoricalHeaders, CandidateSavedMailSubscriptions, CandidateInactiveFutureRouting, CandidateInertMailCleaningCohorts }
public sealed record ProfileTransferRestoreItemApplicabilityObservation(
    int ManifestOrdinal, string ItemId, string PlaintextSha256, ProfileTransferPayloadKind Kind, int PayloadSchema,
    long PlaintextLength, ProfileTransferRestoreItemApplicability Applicability,
    ProfileTransferRestoreApplicabilityHold Holds)
{
    public ushort? SourceId { get; init; }
    public uint? PayloadGroup { get; init; }
    public ushort? SourceTableOrdinal { get; init; }
    public ushort? KnownTableId { get; init; }
    public string? TableName { get; init; }
    public int? SourceCatalog { get; init; }
    public long? ObservedRows { get; init; }
    public long? DeliveredRows { get; init; }
    public byte? OriginalReadState { get; init; }
    public ProfileTransferCaptureCommit? OriginalSourceCommit { get; init; }
    public ProfileTransferDocumentExcludedPresence? OriginalFailurePresence { get; init; }
    public long? OriginalRetirementFailures { get; init; }
}
public sealed record ProfileTransferRestoreApplicabilityObservation(
    string SourceEpoch, ProfileTransferRestoreObservationFormat Format, int ObservationSchema,
    IReadOnlyList<ProfileTransferRestoreItemApplicabilityObservation> Items,
    ProfileTransferRestoreApplicabilityHold Holds)
{
    public bool IncludesJournalEntries { get; init; }
    public bool IncludesLocalCalendarRoots { get; init; }
    public bool IncludesLocalContacts { get; init; }
    public bool IncludesLocalMailAccounts { get; init; }
    public bool IncludesLocalMailFolders { get; init; }
    public bool IncludesLocalStructuredMailMessages { get; init; }
    public bool IncludesSavedMailSubscriptions { get; init; }
    public bool IncludesLocalMailAssets { get; init; }
    public bool IncludesInertHistoricalHeaders { get; init; }
    // A separate original Task writer prerequisite may be admitted while the
    // main carrier stays Quarantined; this never reports global completion.
    public bool IncludesLocalTaskWriterPrerequisite { get; init; }
    public bool IncludesAppearanceWriterPrerequisite { get; init; }
    // Genuine legacy Main-only applicability does not establish peer history.
    public bool IncludesLegacyMainSqlSource { get; init; }
    public bool PeerHistoryApplicabilityComplete => !IncludesLegacyMainSqlSource && !IncludesLocalMailAssets &&
        Holds == ProfileTransferRestoreApplicabilityHold.None &&
        !IncludesInertHistoricalHeaders && !IncludesJournalEntries && !IncludesLocalCalendarRoots && !IncludesLocalContacts && !IncludesLocalMailAccounts && !IncludesLocalMailFolders && !IncludesLocalStructuredMailMessages && !IncludesSavedMailSubscriptions;
    public bool WholeRestorePrepared => false;
    public bool HasDurableQuarantine => false;
    public bool TargetSelected => false;
}
public sealed class ProfileTransferRestoreApplicabilityRefusedException(
    ProfileTransferRestoreApplicabilityObservation observation)
    : IOException("This retained input includes unsupported or incomplete restore carriers. No restore consumption or target row write occurred.")
{
    public ProfileTransferRestoreApplicabilityObservation Observation { get; } = observation;
}

[Flags]
public enum ProfileTransferRestoreInputHold : ulong
{
    None = 0,
    WholeConfiguredCoverageNotEstablished = 1,
    LegacyRulesArchiveOnly = 2,
    SqlCarrierRelationsNotImplemented = 4,
    DocumentCarrierRelationsNotImplemented = 8,
    TaskCarrierRelationsNotImplemented = 16,
    PhotoMetadataGraphNotImplemented = 32,
    HistoricalRelationsNotImplemented = 64,
    OtherPayloadSyntaxNotImplemented = 128,
    SourceReportsIncompleteCoverage = 256,
    // Archived peer history is readable source data only. Its persisted live
    // bindings need an explicit restore policy before any target admission.
    PeerChatRestorePolicyRequired = 512
}

public enum ProfileTransferRestoreObservationFormat { Tpca1 = 1, Tpca2 = 2, LegacyTraf1 = 3, Tpca3 = 4, Tpca4 = 5, Tpca5 = 6, Tpca6 = 7, Tpca7 = 8, Tpca8 = 9, Tpca9 = 10, Tpca10 = 11, Tpca11 = 12, Tpca12 = 13, Tpca13 = 14, Tpca14 = 15, Tpca15 = 16, Tpca16 = 17, Tpca17 = 18, Tpca18 = 19, Tpca19 = 20, Tpca20 = 21, Tpca21 = 22, Tpca22 = 23, Tpca23 = 24, Tpca24 = 25, Tpca25 = 26, Tpca26 = 27, Tpca27 = 28, Tpca28 = 29, Tpca29 = 30, Tpca30 = 31, Tpca31 = 32, Tpca32 = 33, Tpca33 = 34, Tpca34 = 35, Tpca35 = 36, Tpca36 = 37, Tpca37 = 38, Tpca38 = 39, Tpca39 = 40, Tpca40 = 41, Tpca41 = 42, Tpca42 = 43, Tpca43 = 44, Tpca44 = 45, Tpca45 = 46, Tpca46 = 47, Tpca47 = 48, Tpca48 = 49, Tpca49 = 50, Tpca50 = 51, Tpca51 = 52, Tpca52 = 53, Tpca53 = 54, Tpca54 = 55, Tpca55 = 56, Tpca56 = 57, Tpca57 = 58, Tpca58 = 59, Tpca59 = 60, Tpca60 = 61, Tpca61 = 62, Tpca62 = 63, Tpca63 = 64, Tpca64 = 65, Tpca65 = 66, Tpca66 = 67, Tpca67 = 68, Tpca68 = 69, Tpca69 = 70, Tpca70 = 71, Tpca71 = 72, Tpca72 = 73, Tpca73 = 74, Tpca74 = 75, Tpca75 = 76, Tpca76 = 77, Tpca77 = 78, Tpca78 = 79, Tpca79 = 80, Tpca80 = 81, Tpca81 = 82, Tpca82 = 83, Tpca83 = 84, Tpca84 = 85, Tpca85 = 86, Tpca86 = 87, Tpca87 = 88, Tpca88 = 89 }

/// <summary>Closed, inert compatibility data. No source/target/native/Prepared,
/// provider setup, active queue, imported writer or completion capability.</summary>
public sealed record ProfileTransferRestoreInputSummary(
    ProfileTransferRestoreObservationFormat Format, int ObservationSchema,
    long ActualObservationRecords, int ManifestItems,
    long ActualPackRecords, long ActualSoundTargets,
    bool ObservationSyntaxComplete, bool DeclaredManifestBindingsComplete,
    bool PackAndSoundTargetsComplete, ProfileTransferRestoreInputHold Holds)
{
    // Actual TPRA syntax and explicit TPCA4 direct-coordinate subset. These
    // historical scalars cannot recover raw SQL keys/page extents, resolve all
    // relationships or issue a target/import/replay/Prepared capability.
    public long ActualRulesItemsValidated { get; init; }
    public long ActualRulesEpisodeTargetsValidated { get; init; }
    public long ActualRulesCoordinatesValidated { get; init; }
    public bool RulesEpisodeCoordinateBindingsComplete { get; init; }
    // Closed TPST subset only. These scalars neither establish cross-row alias/
    // parent membership nor supply a reusable consumed carrier/import owner.
    public long ActualTpstTablesValidated { get; init; }
    public long ActualTpstRowsValidated { get; init; }
    public bool TpstTableBindingsComplete { get; init; }
    // Genuine TPTC selector/outcome subset only; full task/history relations
    // and replay/import ownership remain separate holds.
    public long ActualTaskContainersValidated { get; init; }
    public long ActualTaskRowsValidated { get; init; }
    public bool TaskContainerBindingsComplete { get; init; }
    // Current portable creation field/fact subset only: no original episode
    // identity, complete journal, replay, target or Prepared capability.
    public long ActualTaskCreationRelationsValidated { get; init; }
    public bool TaskCreationFieldCorrespondenceComplete { get; init; }
    // Selected actual portable field/alias/parent consistency only. Raw
    // original authority, complete history and replay remain explicit holds.
    public long ActualSqlPortableRelationsValidated { get; init; }
    public long ActualSqlParentEdgesValidated { get; init; }
    public bool SqlPortableWitnessMembershipComplete { get; init; }
    // Genuine completed TPAP metadata syntax/self-material subset only.
    // Current SQL/document/principal/URI/history graph and consumed-input
    // replay/import ownership remain distinct explicit holds.
    // Complete same-backup row evidence only; no fresh target mapping,
    // authentication, importer or Prepared capability follows from these facts.
    public long ActualPeerMembershipWitnessesValidated { get; init; }
    public bool PeerMembershipEvidenceComplete { get; init; }
    public long ActualPhotoSyntaxRecordsValidated { get; init; }
    public long ActualPhotoMaterialBindingsValidated { get; init; }
    public bool PhotoSelfMaterialBindingsComplete { get; init; }
    // Genuine TPQA0001 Composer syntax and declared item/schema/role/portable
    // length/hash subset only. Source occurrence/form/encoding/physical source
    // length, principal/writer/history and runnable queue authority are omitted;
    // these inert scalars cannot establish those axes or Prepared/import rights.
    public long ActualComposerArchivesValidated { get; init; }
    public long ActualComposerDocumentFactsValidated { get; init; }
    public bool ComposerPortableBindingsComplete { get; init; }
    // Supported TPDD metadata, captured Excluded-node correspondence and selected
    // current-photo account array ID/provider membership, plus TPCA3 sound leaves.
    // Missing or unsupported selected correspondence makes the aggregate incomplete.
    // These inert checks recover no principal/writer/history or replay rights.
    public long ActualDocumentArchivesValidated { get; init; }
    public long ActualDocumentSoundRelationsValidated { get; init; }
    public bool DocumentArchiveBindingsComplete { get; init; }
    public bool DocumentSoundLeafBindingsComplete { get; init; }
    // Actual definition21 omission-marker/semantic field/list-row subset only.
    // Unsupported forms, missing coordinates or repeated equal facts remain
    // incomplete. No raw model path, weight/runtime, provisioning, original
    // source/principal/history or import/Prepared capability is reconstructed.
    public long ActualDocumentLocalModelReferencesValidated { get; init; }
    public bool DocumentLocalModelReferenceBindingsComplete { get; init; }
    public bool CarrierRelationsComplete => (Holds & (ProfileTransferRestoreInputHold.SqlCarrierRelationsNotImplemented |
        ProfileTransferRestoreInputHold.DocumentCarrierRelationsNotImplemented |
        ProfileTransferRestoreInputHold.TaskCarrierRelationsNotImplemented |
        ProfileTransferRestoreInputHold.PhotoMetadataGraphNotImplemented |
        ProfileTransferRestoreInputHold.HistoricalRelationsNotImplemented |
        ProfileTransferRestoreInputHold.OtherPayloadSyntaxNotImplemented)) == 0;
    public bool WholeRestorePrepared => false;
}
