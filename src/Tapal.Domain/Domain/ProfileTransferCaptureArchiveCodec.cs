using System.Buffers.Binary;
using System.Security.Cryptography;
using Tapal.Core.Contracts;

namespace Tapal.Core.Domain;

/// <summary>Strict incremental closed TPCA0001 through TPCA0115 archive syntax over a fixed caller-owned
/// control. This codec creates no IO, hash, source query, alias nonce or authority.
/// Real copied bridge and encompassing output/source owners remain caller debts.</summary>
public static class ProfileTransferCaptureArchiveCodec
{
    public const int ControlBytes = 143, HeaderBytes = 24, TerminalBytes = 141;
    public const int MaximumControlBytes = 149;
    public static int RequiredControlBytes(int schema) { Schema(schema); return InheritedSyntaxSchema(schema) is 5 or 6 or 7 or 8 or 9 or 10 or 11 or 12 or 13 or 14 or 15 or 16 ? MaximumControlBytes : ControlBytes; }
    public const int MaximumSources = 256;
    // Explicit array payload owned by one State (not CLR heap/GC metadata).
    public const int StateOwnedArrayBytes = 4216;
    // Closed inherited syntax only. These predicates confer no source,
    // provider, current-reference, import or complete-profile authority.
    public static bool HasDocumentNamespaceSyntax(int schema) { Schema(schema); return InheritedSyntaxSchema(schema) is 2 or 3 or 4 or 5 or 6 or 7 or 8 or 9 or 10 or 11 or 12 or 13 or 14 or 15 or 16; }
    public static bool HasImportedSoundLeafSyntax(int schema) { Schema(schema); return InheritedSyntaxSchema(schema) is 3 or 4 or 5 or 6 or 7 or 8 or 9 or 10 or 11 or 12 or 13 or 14 or 15 or 16; }
    public static bool HasRulesEpisodeSyntax(int schema) { Schema(schema); return InheritedSyntaxSchema(schema) is 4 or 5 or 6 or 7 or 8 or 9 or 10 or 11 or 12 or 13 or 14 or 15 or 16; }
    private const ushort DocumentNamespaceMarker = 0x8000;
    public static bool HasStopRetentionAndVcardOriginSyntax(int? schema) => StopRetentionAndVcardOriginFormat.IsCapture(schema);
    public static bool HasSubscriptionCurrentActionsSyntax(int? schema) => HasStopRetentionAndVcardOriginSyntax(schema) || MailSubscriptionCurrentActionsFormat.IsCapture(schema);
    public static bool SupportsArchiveSchema(int schema) => HasSubscriptionCurrentActionsSyntax(schema) || MailCleaningCohortStorageFormat.IsCapture(schema) || MimeCleaningProtectionEvidenceFormat.IsCapture(schema) || schema is >= 1 and <= 103;
    public static bool HasTrackedSendSyntax(int schema) => HasSubscriptionCurrentActionsSyntax(schema) || MailCleaningCohortStorageFormat.IsCapture(schema) || MimeCleaningProtectionEvidenceFormat.IsCapture(schema) || schema is 80 or 81 or 82 or 83 or 84 or 85 or 86 or 87 or 88 or 89 or 90 or 91 or 92 or 93 or 94 or 95 or 96 or 97 or 98 or 99 or 100 or 101 or 102 or 103;
    public static bool HasComposerPreservedInputSyntax(int schema) => HasSubscriptionCurrentActionsSyntax(schema) || MailCleaningCohortStorageFormat.IsCapture(schema) || MimeCleaningProtectionEvidenceFormat.IsCapture(schema) || schema is 83 or 84 or 85 or 86 or 87 or 88 or 89 or 90 or 91 or 92 or 93 or 94 or 95 or 96 or 97 or 98 or 99 or 100 or 101 or 102 or 103;
    public static bool HasComposerManagedInputSyntax(int schema) => HasSubscriptionCurrentActionsSyntax(schema) || MailCleaningCohortStorageFormat.IsCapture(schema) || MimeCleaningProtectionEvidenceFormat.IsCapture(schema) || schema is 86 or 87 or 88 or 89 or 90 or 91 or 92 or 93 or 94 or 95 or 96 or 97 or 98 or 99 or 100 or 101 or 102 or 103;
    public static bool HasHistoricalHeadersCatalogSyntax(int schema) => schema is 50 or 51 or 52;
    public static bool HasReplyWatchCatalogSyntax(int schema) => schema is 53 or 54 or 55 or 56 or 57 or 58 or 59 or 60 or 61 or 62 or 63 or 64;
    public static bool HasSpecialFolderPolicyCatalogSyntax(int schema) => schema is 65 or 66 or 67 or 68 or 69 or 70 or 71 or 72 or 73 or 74 or 75 or 76;
    public static bool HasGraphClaimInstancesCatalogSyntax(int schema) => HasSubscriptionCurrentActionsSyntax(schema) || MailCleaningCohortStorageFormat.IsCapture(schema) || MimeCleaningProtectionEvidenceFormat.IsCapture(schema) || schema is 77 or 78 or 79 or 80 or 81 or 82 or 83 or 84 or 85 or 86 or 87 or 88 or 89 or 90 or 91 or 92 or 93 or 94 or 95 or 96 or 97 or 98 or 99 or 100 or 101 or 102 or 103;
    public static bool HasFilesSearchCatalogSyntax(int schema) => schema is 47 or 48 or 49;
    public static bool HasMailSubscriptionCatalogSyntax(int schema) => schema is 89 or 90 or 91;
    public static bool HasMailSubscriptionUserMarkCatalogSyntax(int schema) => schema is 92 or 93 or 94;
    public static bool HasMailFutureRoutingCatalogSyntax(int schema) => HasSubscriptionCurrentActionsSyntax(schema) || MailCleaningCohortStorageFormat.IsCapture(schema) || MimeCleaningProtectionEvidenceFormat.IsCapture(schema) || schema is 95 or 96 or 97 or 98 or 99 or 100 or 101 or 102 or 103;
    public static bool HasCleaningProtectionEvidenceSyntax(int schema) => HasSubscriptionCurrentActionsSyntax(schema) || MailCleaningCohortStorageFormat.IsCapture(schema) || MimeCleaningProtectionEvidenceFormat.IsCapture(schema);
    public static bool HasFrozenCleaningCohortSyntax(int schema) => HasSubscriptionCurrentActionsSyntax(schema) || MailCleaningCohortStorageFormat.IsCapture(schema);
    public static bool HasFutureRuleExecutionSyntax(int schema)=> HasSubscriptionCurrentActionsSyntax(schema) || MailCleaningCohortStorageFormat.IsCapture(schema) || MimeCleaningProtectionEvidenceFormat.IsCapture(schema) || schema is 101 or 102 or 103;
    public static bool HasCleaningFullWidthSyntax(int schema) => HasSubscriptionCurrentActionsSyntax(schema) || MailCleaningCohortStorageFormat.IsCapture(schema) || MimeCleaningProtectionEvidenceFormat.IsCapture(schema) || schema is 98 or 99 or 100 or 101 or 102 or 103;
    public static int MaximumSourceTablesForSchema(int schema) => HasStopRetentionAndVcardOriginSyntax(schema) ?
        StopRetentionAndVcardOriginFormat.SelectedTableCount : HasFrozenCleaningCohortSyntax(schema) ?
        MailCleaningCohortStorageFormat.SelectedTableCount : HasMailFutureRoutingCatalogSyntax(schema) ?
        MailFutureRoutingLedgerStorageFormat.SelectedTableCount : HasMailSubscriptionCatalogSyntax(schema) || HasMailSubscriptionUserMarkCatalogSyntax(schema) ?
        ProfileLogicalSqlLimits.MaximumTables : ProfileLogicalSqlLimits.LegacyMaximumTables;
    private static void Schema(int schema) => Need(SupportsArchiveSchema(schema));
    // Successor framing appends document contributors without relabeling
    // any previous archive. All other syntax and resource limits are inherited.
    public static int InheritedSyntaxSchema(int schema)
    { Schema(schema); if(StopRetentionAndVcardOriginFormat.IsCapture(schema))return StopRetentionAndVcardOriginFormat.InheritedCapture(schema); if(MailSubscriptionCurrentActionsFormat.IsCapture(schema))return MailSubscriptionCurrentActionsFormat.InheritedCapture(schema); if(MailCleaningCohortStorageFormat.IsCapture(schema))return MailCleaningCohortStorageFormat.InheritedCapture(schema); if(MimeCleaningProtectionEvidenceFormat.IsCapture(schema))return MimeCleaningProtectionEvidenceFormat.InheritedCapture(schema); return schema switch { 17 => 14, 18 => 15, 19 => 16, 20 => 14, 21 => 15, 22 => 16, 23 => 14, 24 => 15, 25 => 16, 26 => 14, 27 => 15, 28 => 16, 29 => 14, 30 => 15, 31 => 16, 32 => 14, 33 => 15, 34 => 16, 35 => 14, 36 => 15, 37 => 16, 38 => 14, 39 => 15, 40 => 16, 41 => 14, 42 => 15, 43 => 16, 44 => 14, 45 => 15, 46 => 16, 47 => 14, 48 => 15, 49 => 16, 50 => 14, 51 => 15, 52 => 16, 53 => 14, 54 => 15, 55 => 16, 56 => 14, 57 => 15, 58 => 16, 59 => 14, 60 => 15, 61 => 16, 62 => 14, 63 => 15, 64 => 16, 65 => 14, 66 => 15, 67 => 16, 68 => 14, 69 => 15, 70 => 16, 71 => 14, 72 => 15, 73 => 16, 74 => 14, 75 => 15, 76 => 16, 77 => 14, 78 => 15, 79 => 16, 80 => 14, 81 => 15, 82 => 16, 83 => 14, 84 => 15, 85 => 16, 86 => 14, 87 => 15, 88 => 16, 89 => 14, 90 => 15, 91 => 16, 92 => 14, 93 => 15, 94 => 16, 95 => 14, 96 => 15, 97 => 16, 98 => 14, 99 => 15, 100 => 16, 101=>14,102=>15,103=>16, _ => schema }; }
    public static bool HasMailOutcomeHistorySyntax(int? schema) => schema is StopRetentionAndVcardOriginFormat.CaptureMailHistory or StopRetentionAndVcardOriginFormat.CaptureMailBodyHistory or MailSubscriptionCurrentActionsFormat.CaptureMailHistory or MailSubscriptionCurrentActionsFormat.CaptureMailBodyHistory or MailCleaningCohortStorageFormat.CaptureMailHistory or MailCleaningCohortStorageFormat.CaptureMailBodyHistory or MimeCleaningProtectionEvidenceFormat.CaptureMailHistory or MimeCleaningProtectionEvidenceFormat.CaptureMailBodyHistory || schema is 12 or 13 or 15 or 16 or 18 or 19 or 21 or 22 or 24 or 25 or 27 or 28 or 30 or 31 or 33 or 34 or 36 or 37 or 39 or 40 or 42 or 43 or 45 or 46 or 48 or 49 or 51 or 52 or 54 or 55 or 57 or 58 or 60 or 61 or 63 or 64 or 66 or 67 or 69 or 70 or 72 or 73 or 75 or 76 or 78 or 79 or 81 or 82 or 84 or 85 or 87 or 88 or 90 or 91 or 93 or 94 or 96 or 97 or 99 or 100 or 102 or 103;
    public static bool HasMailOutcomeBodyCoverageSyntax(int? schema) => schema is StopRetentionAndVcardOriginFormat.CaptureMailBodyHistory or MailSubscriptionCurrentActionsFormat.CaptureMailBodyHistory or MailCleaningCohortStorageFormat.CaptureMailBodyHistory or MimeCleaningProtectionEvidenceFormat.CaptureMailBodyHistory || schema is 13 or 16 or 19 or 22 or 25 or 28 or 31 or 34 or 37 or 40 or 43 or 46 or 49 or 52 or 55 or 58 or 61 or 64 or 67 or 70 or 73 or 76 or 79 or 82 or 85 or 88 or 91 or 94 or 97 or 100 or 103;
    public static bool HasCurrentDocumentRosterSyntax(int? schema) => HasSubscriptionCurrentActionsSyntax(schema) || MailCleaningCohortStorageFormat.IsCapture(schema) || MimeCleaningProtectionEvidenceFormat.IsCapture(schema) || schema is 17 or 18 or 19 or 20 or 21 or 22 or 23 or 24 or 25 or 26 or 27 or 28 or 29 or 30 or 31 or 32 or 33 or 34 or 35 or 36 or 37 or 38 or 39 or 40 or 41 or 42 or 43 or 44 or 45 or 46 or 47 or 48 or 49 or 50 or 51 or 52 or 53 or 54 or 55 or 56 or 57 or 58 or 59 or 60 or 61 or 62 or 63 or 64 or 65 or 66 or 67 or 68 or 69 or 70 or 71 or 72 or 73 or 74 or 75 or 76 or 77 or 78 or 79 or 80 or 81 or 82 or 83 or 84 or 85 or 86 or 87 or 88 or 89 or 90 or 91 or 92 or 93 or 94 or 95 or 96 or 97 or 98 or 99 or 100 or 101 or 102 or 103;
    public static int DocumentDefinitionCountForSchema(int schema)
    {
        Schema(schema);
        return HasComposerPreservedInputSyntax(schema) ? ProfileTransferDocumentArchiveCodec.ComposerPreservedInputFixedDocumentDefinitionCount :
            schema is 71 or 72 or 73 or 74 or 75 or 76 or 77 or 78 or 79 or 80 or 81 or 82 ? ProfileTransferDocumentArchiveCodec.ReplyDeadlineFixedDocumentDefinitionCount :
            schema is 44 or 45 or 46 or 47 or 48 or 49 or 50 or 51 or 52 or 53 or 54 or 55 or 56 or 57 or 58 or 59 or 60 or 61 or 62 or 63 or 64 or 65 or 66 or 67 or 68 or 69 or 70 ? ProfileTransferDocumentArchiveCodec.AccountSetupFixedDocumentDefinitionCount :
            schema is 41 or 42 or 43 ? ProfileTransferDocumentArchiveCodec.ComposerTemplateMetadataFixedDocumentDefinitionCount :
            schema is 38 or 39 or 40 ? ProfileTransferDocumentArchiveCodec.MailRulesEditorFixedDocumentDefinitionCount :
            schema is 35 or 36 or 37 ? ProfileTransferDocumentArchiveCodec.MailReminderDefaultsFixedDocumentDefinitionCount :
            schema is 32 or 33 or 34 ? ProfileTransferDocumentArchiveCodec.SettingsNotificationFixedDocumentDefinitionCount :
            schema is 29 or 30 or 31 ? ProfileTransferDocumentArchiveCodec.UndoSendWindowFixedDocumentDefinitionCount :
            schema is 26 or 27 or 28 ? ProfileTransferDocumentArchiveCodec.SettingsSenderFixedDocumentDefinitionCount :
            schema is 23 or 24 or 25 ? ProfileTransferDocumentArchiveCodec.SettingsIdentityFixedDocumentDefinitionCount :
            schema is 20 or 21 or 22 ? ProfileTransferDocumentArchiveCodec.TaskCalendarFixedDocumentDefinitionCount :
            HasCurrentDocumentRosterSyntax(schema) ? ProfileTransferDocumentArchiveCodec.JournalFixedDocumentDefinitionCount :
            ProfileTransferDocumentArchiveCodec.LegacyFixedDocumentDefinitionCount;
    }
    private const long MaximumAliasGroups = 50_000_000;
    private const long MaximumOccurrences = 556_870_912, MaximumEdges = 70_000_000;
    private static InvalidDataException Invalid() => new("The capture archive is invalid, incomplete or outside its closed framing limits.");
    private static void Need(bool condition) { if (!condition) throw Invalid(); }
    private static void Defined<T>(T value) where T : struct, Enum => Need(Enum.IsDefined(value));
    private static void Nonnegative(long value) => Need(value >= 0);
    private static void Length(long value) => Need(value >= 0 && value <= ProfileTransferEnvelopeLimits.MaximumPayloadBytes);
    private static long Add(long left, long right) { var value = checked(left + right); Length(value); return value; }
    private static bool Hex(string? value) => value is not null && HexSpan(value.AsSpan());
    private static bool HexSpan(ReadOnlySpan<char> value)
    { if (value.Length != 64) return false; foreach (var c in value) if (c is not (>= '0' and <= '9' or >= 'a' and <= 'f')) return false; return true; }
    private static void Hash(string? value) => Need(Hex(value));
    private static void OptionalHash(string? value) { if (value is not null) Hash(value); }
    private static void OptionalLength(long? value) { if (value is { } actual) Length(actual); }
    private static void OptionalCount(long? value) { if (value is { } actual) Nonnegative(actual); }
    private static void Header(ProfileTransferCaptureHeader value)
    { ArgumentNullException.ThrowIfNull(value); Schema(value.SchemaVersion); Need(value.DeclaredSourceCount is >= 0 and <= MaximumSources && (!HasMailOutcomeHistorySyntax(value.SchemaVersion) || value.DeclaredSourceCount == 9)); }
    private static byte Tag(ProfileTransferCaptureRecord value) => value switch
    {
        ProfileTransferCaptureSourceDeclaration => 1,
        ProfileTransferCaptureSourceOutcome => 2,
        ProfileTransferCapturePayloadDeclaration => 3,
        ProfileTransferCaptureTableObservation => 4,
        ProfileTransferCaptureDocumentFact => 5,
        ProfileTransferCaptureRootObservation => 6,
        ProfileTransferCaptureSqlNamespace or ProfileTransferCaptureDocumentAssetNamespace => 7,
        ProfileTransferCaptureAliasDefinition => 9,
        ProfileTransferCaptureAssetOccurrence => 10,
        ProfileTransferCaptureParentEdge => 11,
        ProfileTransferCaptureParentObservation => 12,
        ProfileTransferCaptureHistoricalOccurrence or ProfileTransferCaptureRulesEpisodeCorrespondence => 13,
        ProfileTransferCaptureProjectionObservation => 14,
        ProfileTransferCapturePeerMembershipWitness => 15,
        ProfileTransferCaptureTarget => 8,
        _ => throw Invalid()
    };
    private static int BodyBytes(ProfileTransferCaptureRecord value) => value switch
    {
        ProfileTransferCaptureSourceDeclaration => 8,
        ProfileTransferCaptureSourceOutcome => 77,
        ProfileTransferCapturePayloadDeclaration => 65,
        ProfileTransferCaptureTableObservation => 134,
        ProfileTransferCaptureDocumentFact => 81,
        ProfileTransferCaptureRootObservation => 78,
        ProfileTransferCaptureSqlNamespace or ProfileTransferCaptureDocumentAssetNamespace => 79,
        ProfileTransferCaptureAliasDefinition v => v.ExactImportedSoundLeaf is null ? 20 : 75,
        ProfileTransferCaptureAssetOccurrence => 51,
        ProfileTransferCaptureParentEdge => 58,
        ProfileTransferCaptureParentObservation => 76,
        ProfileTransferCaptureHistoricalOccurrence => 39,
        ProfileTransferCaptureRulesEpisodeCorrespondence => 60,
        ProfileTransferCaptureProjectionObservation => 32,
        ProfileTransferCapturePeerMembershipWitness => 97,
        ProfileTransferCapturePackTarget => 132,
        ProfileTransferCaptureSoundTarget or ProfileTransferCaptureRulesEpisodeTarget => 94,
        ProfileTransferCaptureOmissionTarget => 11,
        _ => throw Invalid()
    };
    public static int MeasureHeader(ProfileTransferCaptureHeader value) { Header(value); return HeaderBytes; }
    public static int MeasureRecord(ProfileTransferCaptureRecord value) => MeasureRecord(value, 1);
    public static int MeasureRecord(ProfileTransferCaptureRecord value, int schemaVersion)
    { ArgumentNullException.ThrowIfNull(value); Validate(value, schemaVersion); return checked(9 + BodyBytes(value)); }
    public static int MeasureTerminal() => TerminalBytes;
    public static int MeasureTerminal(int schema) { Schema(schema); return InheritedSyntaxSchema(schema) is 5 or 6 or 7 or 8 or 9 or 10 or 11 or 12 or 13 or 14 or 15 or 16 ? MaximumControlBytes : TerminalBytes; }

    // Individual closed records for a caller-owned intermediate tape. This
    // shares the exact TPCA record syntax, but has no archive header/state or
    // cross-record/source/Prepared authority. The real writer still validates
    // complete phase ordering, source/group bindings and terminal counts.
    public static int EncodeRecord(ProfileTransferCaptureRecord value, Span<byte> destination) =>
        Encode(value, destination, 1);
    public static int EncodeRecord(ProfileTransferCaptureRecord value, Span<byte> destination, int schemaVersion) =>
        Encode(value, destination, schemaVersion);

    // The caller owns and pre-admits the decoded DTO/string destinations and
    // keeps the exact input bytes retained for this synchronous decode. A
    // header or terminal is not a standalone capture record.
    public static ProfileTransferCaptureRecord DecodeRecord(Span<byte> exactRecord) => DecodeRecord(exactRecord, 1);
    public static ProfileTransferCaptureRecord DecodeRecord(Span<byte> exactRecord, int schemaVersion)
    {
        Schema(schemaVersion);
        Need(exactRecord.Length >= 9 && exactRecord.Length <= RequiredControlBytes(schemaVersion));
        var tag = exactRecord[0]; Need(tag != 255);
        var bodyBytes = ReadBodyLength(tag, exactRecord, schemaVersion);
        Need(exactRecord.Length == checked(9 + bodyBytes));
        return Decode(tag, exactRecord[9..], schemaVersion);
    }

    private static void Locator(ProfileTransferCaptureLocator value, int schemaVersion)
    {
        Need(value.SourceId < MaximumSources); Defined(value.Carrier); Defined(value.Role);
        Need(value.Role != ProfileTransferDocumentRole.Historical ||
            InheritedSyntaxSchema(schemaVersion) == 14 && value.Carrier == ProfileTransferCaptureCarrier.Sql &&
            value.SourceId >= 8 && value.SourceOccurrence == value.SourceId - 8);
        Nonnegative(value.RowOrNodeOrdinal); Nonnegative(value.FieldOrdinal); Nonnegative(value.ElementOrdinal); Nonnegative(value.SourceOccurrence);
        Need(value.PayloadGroup != 0);
    }
    // Exact new SQL-cell historical purpose over the existing tag13/locator.
    // These labels are inert syntax, never a source/binding/restore grant.
    private static bool FrozenCleaningContext(int sourceCatalog,int rowActionFormat) =>
        sourceCatalog==MailCleaningCohortStorageFormat.SourceCatalog
            ? rowActionFormat==MailSubscriptionCurrentActionsFormat.LegacyMoveRowActionFormat
            : (MailSubscriptionCurrentActionsFormat.IsSourceCatalog(sourceCatalog) || StopRetentionAndVcardOriginFormat.IsSourceCatalog(sourceCatalog)) && rowActionFormat is
                MailSubscriptionCurrentActionsFormat.LegacyMoveRowActionFormat or MailSubscriptionCurrentActionsFormat.RowActionFormat;
    private static bool FrozenCleaningJsonField(int fieldOrdinal,out bool intent,
        int sourceCatalog=MailCleaningCohortStorageFormat.SourceCatalog,int rowActionFormat=1)
    {
        intent = false;
        if(!FrozenCleaningContext(sourceCatalog,rowActionFormat))return false;
        var columns=MailSubscriptionCurrentActionsFormat.IsSourceCatalog(sourceCatalog) || StopRetentionAndVcardOriginFormat.IsSourceCatalog(sourceCatalog)
            ? MailSubscriptionCurrentActionsTransferFormat.BatchColumns : MailCleaningCohortTransferFormat.BatchColumns;
        if (fieldOrdinal < 0 || fieldOrdinal >= columns.Count) return false;
        var name = columns[fieldOrdinal].Name;
        intent = name == "intent_json"; return intent || name == "receipt_json";
    }
    // Old258 remains literal. A new receipt has one top episode + at most
    // two queue episodes per256 rows; the combined SQL-row tail adds intent1.
    public static int FrozenCleaningSqlHistoricalRelationLimit(int sourceCatalog=MailCleaningCohortStorageFormat.SourceCatalog,
        int rowActionFormat=1,bool includeIntent=false) => !FrozenCleaningContext(sourceCatalog,rowActionFormat)?0:
        rowActionFormat==MailSubscriptionCurrentActionsFormat.RowActionFormat
            ? checked(2*MailCleaningCohortStorageFormat.MaximumChildRows+(includeIntent?2:1))
            : MailCleaningCohortStorageFormat.MaximumChildRows+2;
    public static bool IsFrozenCleaningSqlHistoricalLocation(int schemaVersion,
        ProfileTransferCaptureLocator locator,ProfileTransferDocumentRelationKind kind,
        int sourceCatalog=MailCleaningCohortStorageFormat.SourceCatalog,int rowActionFormat=1)
    {
        if (!HasFrozenCleaningCohortSyntax(schemaVersion) ||
            (MailSubscriptionCurrentActionsFormat.IsSourceCatalog(sourceCatalog) || StopRetentionAndVcardOriginFormat.IsSourceCatalog(sourceCatalog)) && !HasSubscriptionCurrentActionsSyntax(schemaVersion) ||
            !FrozenCleaningJsonField(locator.FieldOrdinal,out var intent,sourceCatalog,rowActionFormat)) return false;
        var maximumQueued=rowActionFormat==MailSubscriptionCurrentActionsFormat.RowActionFormat
            ? 2*MailCleaningCohortStorageFormat.MaximumChildRows : MailCleaningCohortStorageFormat.MaximumChildRows;
        return FrozenCleaningSqlHistoricalLocationCore(schemaVersion,locator,kind,intent,maximumQueued);
    }

    // The outer TPCA record carries no actual SQL row-action selector. This is
    // only its new-frame syntax envelope; source observations and incoming
    // owned row witnesses must separately apply the actual semantic overload.
    private static bool FrozenCleaningSqlHistoricalSyntaxEnvelope(int schemaVersion,
        ProfileTransferCaptureLocator locator,ProfileTransferDocumentRelationKind kind)
    {
        if (!HasSubscriptionCurrentActionsSyntax(schemaVersion))
            return IsFrozenCleaningSqlHistoricalLocation(schemaVersion,locator,kind);
        if (!FrozenCleaningJsonField(locator.FieldOrdinal,out var intent)) return false;
        return FrozenCleaningSqlHistoricalLocationCore(schemaVersion,locator,kind,intent,
            2*MailCleaningCohortStorageFormat.MaximumChildRows);
    }

    private static bool FrozenCleaningSqlHistoricalLocationCore(int schemaVersion,
        ProfileTransferCaptureLocator locator,ProfileTransferDocumentRelationKind kind,bool intent,int maximumQueued)
    {
        if (locator.Carrier != ProfileTransferCaptureCarrier.Sql || locator.SourceId >= MaximumSources ||
            locator.PayloadGroup == 0 || locator.RowOrNodeOrdinal < 0 ||
            locator.RowOrNodeOrdinal >= ProfileLogicalSqlLimits.MaximumRows) return false;
        var source = locator.Role == ProfileTransferDocumentRole.Current
            ? locator.SourceId == 0 && locator.SourceOccurrence == 0
            : locator.Role == ProfileTransferDocumentRole.Historical && InheritedSyntaxSchema(schemaVersion) == 14 &&
                locator.SourceId >= 8 && locator.SourceOccurrence == locator.SourceId - 8;
        if (!source) return false;
        return kind == ProfileTransferDocumentRelationKind.CleaningBatchEpisode ? locator.ElementOrdinal == 0 :
            kind == ProfileTransferDocumentRelationKind.QueuedOperationEpisode && !intent &&
                locator.ElementOrdinal>0 && locator.ElementOrdinal<=maximumQueued;
    }
    public static bool IsFrozenCleaningSqlHistoricalPath(int fieldOrdinal,int relationOrdinal,
        ProfileTransferDocumentRelationKind kind,string? jsonPath,
        int sourceCatalog=MailCleaningCohortStorageFormat.SourceCatalog,int rowActionFormat=1)
    {
        if (!FrozenCleaningJsonField(fieldOrdinal,out var intent,sourceCatalog,rowActionFormat) || jsonPath is null) return false;
        if (kind == ProfileTransferDocumentRelationKind.CleaningBatchEpisode)
            return relationOrdinal == 0 && jsonPath == "$/id";
        var current=rowActionFormat==MailSubscriptionCurrentActionsFormat.RowActionFormat;
        var prefix=current?"$/currentActionsReceipt/rows/":"$/items/";
        var suffix=current && jsonPath.EndsWith("/read/queueOperationId",StringComparison.Ordinal)
            ? "/read/queueOperationId" : current?"/move/queueOperationId":"/queueOperationId";
        var maximumQueued=current?2*MailCleaningCohortStorageFormat.MaximumChildRows:MailCleaningCohortStorageFormat.MaximumChildRows;
        if (intent || kind != ProfileTransferDocumentRelationKind.QueuedOperationEpisode ||
            relationOrdinal<=0 || relationOrdinal>maximumQueued ||
            !jsonPath.StartsWith(prefix,StringComparison.Ordinal) || !jsonPath.EndsWith(suffix,StringComparison.Ordinal) ||
            jsonPath.Length <= prefix.Length + suffix.Length) return false;
        var item = jsonPath.AsSpan(prefix.Length,jsonPath.Length - prefix.Length - suffix.Length);
        return int.TryParse(item,System.Globalization.NumberStyles.None,System.Globalization.CultureInfo.InvariantCulture,out var ordinal) &&
            ordinal is >= 0 and < MailCleaningCohortStorageFormat.MaximumChildRows &&
            item.SequenceEqual(ordinal.ToString(System.Globalization.CultureInfo.InvariantCulture).AsSpan());
    }
    private static void Relation(ProfileTransferCaptureAliasSpace space, byte kind, ushort ns, long ordinal, bool allowNone, int schemaVersion = 1)
    {
        Defined(space); Nonnegative(ordinal);
        if (space == ProfileTransferCaptureAliasSpace.None) { Need(allowNone && kind == 0 && ns == 0 && ordinal == 0); return; }
        Need(ns is > 0 and <= MaximumSources && ordinal > 0);
        switch (space)
        {
            case ProfileTransferCaptureAliasSpace.SqlAsset: Need(kind == 0 && ordinal <= MaximumAliasGroups); break;
            case ProfileTransferCaptureAliasSpace.SqlHistory: Defined((ProfileTransferSqlRelationKind)kind); break;
            case ProfileTransferCaptureAliasSpace.DocumentHistory: Defined((ProfileTransferDocumentRelationKind)kind); break;
            case ProfileTransferCaptureAliasSpace.DocumentAsset:
                Need((HasDocumentNamespaceSyntax(schemaVersion)) && kind == (byte)ProfileTransferCaptureDocumentAssetKind.ImportedNotificationSound && ordinal <= 8); break;
            default: throw Invalid();
        }
    }
    private static void Validate(ProfileTransferCaptureRecord value, int schemaVersion = 1)
    {
        Schema(schemaVersion);
        switch (value)
        {
            case ProfileTransferCaptureSourceDeclaration v:
            {
                Need(v.SourceId < MaximumSources && v.ConfiguredRosterOrdinal < MaximumSources);
                Need(v.Family != ProfileTransferCaptureSourceFamily.MailOutcomeHistory || HasMailOutcomeHistorySyntax(schemaVersion) && v.SourceId == 8 && v.ConfiguredRosterOrdinal == 8);
                Need(!HasMailOutcomeHistorySyntax(schemaVersion) || (v.SourceId == 8) == (v.Family == ProfileTransferCaptureSourceFamily.MailOutcomeHistory));
                Defined(v.Family); Defined(v.Capability); Defined(v.Storage); Defined(v.Policy); break;
            }
            case ProfileTransferCaptureSourceOutcome v:
            {
                Need(v.SourceId < MaximumSources); Defined(v.StateFamily); Defined(v.Commit);
                Need(v.FirstFailurePresence is ProfileTransferDocumentExcludedPresence.Unobserved or ProfileTransferDocumentExcludedPresence.Absent or ProfileTransferDocumentExcludedPresence.Present);
                Nonnegative(v.RetirementFailureCount); OptionalHash(v.ObservedSchemaSha256);
                if (v.ObservedTextEncoding is { } encoding) Defined(encoding);
                if (v.ObservedJournalHead is { } head) Nonnegative(head);
                if (v.ObservedUserVersion is { } version) Need(version is >= int.MinValue and <= int.MaxValue);
                switch (v.StateFamily)
                {
                    case ProfileTransferCaptureStateFamily.NoOriginalReadEnum:
                        Need(v.OriginalReadState == 0 && v.OriginalFault is null && v.Commit == ProfileTransferCaptureCommit.Unobserved &&
                            v.ObservedCatalog is null && v.ObservedUserVersion is null && v.ObservedJournalHead is null && v.ObservedTextEncoding is null && v.ObservedSchemaSha256 is null); break;
                    case ProfileTransferCaptureStateFamily.LogicalSql:
                    {
                        Defined((ProfileLogicalSqlReadState)v.OriginalReadState);
                        if (v.OriginalFault is { } fault) Defined((ProfileLogicalSqlFault)fault);
                        Need((v.OriginalReadState == (byte)ProfileLogicalSqlReadState.Complete) == (v.Commit == ProfileTransferCaptureCommit.OriginalCommitKnown));
                        Need(v.OriginalReadState != (byte)ProfileLogicalSqlReadState.Complete || v.OriginalFault is null); break;
                    }
                    case ProfileTransferCaptureStateFamily.RulesSql:
                    {
                        Defined((RuleOriginalSourceSqlReadState)v.OriginalReadState);
                        if (v.OriginalFault is { } fault) Defined((RuleOriginalSourceSqlFault)fault);
                        Need(v.ObservedUserVersion is null && v.ObservedTextEncoding is null);
                        Need(v.OriginalReadState != (byte)RuleOriginalSourceSqlReadState.Complete || v.OriginalFault is null); break;
                    }
                    default: throw Invalid();
                }
                break;
            }
            case ProfileTransferCapturePayloadDeclaration v:
            {
                Need(v.SourceId < MaximumSources && v.GroupOrdinal > 0); Defined(v.GroupKind); Defined(v.ManifestKind); Defined(v.Selector); Defined(v.SourceRole);
                Need(v.SourceRole != ProfileTransferDocumentRole.Historical || InheritedSyntaxSchema(schemaVersion) == 14 &&
                    v.Selector == ProfileTransferCaptureSelector.WholeItem && v.FirstLogicalOrdinal == 0 && v.LogicalCount == 1 &&
                    (v.GroupKind == ProfileTransferCaptureGroupKind.LogicalPayload && v.SourceId >= 8 &&
                        v.ManifestKind is (ProfileTransferPayloadKind.LogicalMailboxData or ProfileTransferPayloadKind.NonRunnableProviderQueueArchive) ||
                     v.GroupKind == ProfileTransferCaptureGroupKind.AssetPack && v.SourceId == 6 &&
                        v.ManifestKind == ProfileTransferPayloadKind.PortableAssetPack));
                Hash(v.ManifestItemId);
                Need((StopRetentionAndVcardOriginFormat.IsCapture(schemaVersion) && v.PayloadSchema == StopRetentionAndVcardOriginFormat.SqlTable ||
                        MailSubscriptionCurrentActionsFormat.IsCapture(schemaVersion) && v.PayloadSchema == MailSubscriptionCurrentActionsFormat.SqlTable ||
                        MailCleaningCohortStorageFormat.IsCapture(schemaVersion) && v.PayloadSchema == MailCleaningCohortStorageFormat.SqlTable ||
                        HasCleaningProtectionEvidenceSyntax(schemaVersion) &&
                            (v.PayloadSchema == MimeCleaningProtectionEvidenceFormat.SqlTable ||
                             v.PayloadSchema == 10 && v.ManifestKind == ProfileTransferPayloadKind.NonRunnableProviderQueueArchive)) &&
                    v.SourceId == 0 && v.GroupKind == ProfileTransferCaptureGroupKind.LogicalPayload &&
                    v.ManifestKind is (ProfileTransferPayloadKind.LogicalMailboxData or ProfileTransferPayloadKind.NonRunnableProviderQueueArchive) &&
                    v.Selector == ProfileTransferCaptureSelector.WholeItem && v.SourceRole == ProfileTransferDocumentRole.Current &&
                    v.FirstLogicalOrdinal == 0 && v.LogicalCount == 1 ||
                    (HasStopRetentionAndVcardOriginSyntax(schemaVersion) && v.PayloadSchema == StopRetentionAndVcardOriginFormat.SqlTable ||
                        HasSubscriptionCurrentActionsSyntax(schemaVersion) && v.PayloadSchema == MailSubscriptionCurrentActionsFormat.SqlTable ||
                        MailCleaningCohortStorageFormat.IsCapture(schemaVersion) && v.PayloadSchema == MailCleaningCohortStorageFormat.SqlTable ||
                        HasCleaningProtectionEvidenceSyntax(schemaVersion) &&
                            (v.PayloadSchema == MimeCleaningProtectionEvidenceFormat.SqlTable ||
                             v.PayloadSchema == 10 && v.ManifestKind == ProfileTransferPayloadKind.NonRunnableProviderQueueArchive)) &&
                    v.SourceId >= 8 && v.SourceRole == ProfileTransferDocumentRole.Historical &&
                    v.GroupKind == ProfileTransferCaptureGroupKind.LogicalPayload &&
                    v.ManifestKind is (ProfileTransferPayloadKind.LogicalMailboxData or ProfileTransferPayloadKind.NonRunnableProviderQueueArchive) &&
                    v.Selector == ProfileTransferCaptureSelector.WholeItem && v.FirstLogicalOrdinal == 0 && v.LogicalCount == 1 ||
                    v.PayloadSchema == 1 || (HasHistoricalHeadersCatalogSyntax(schemaVersion) && v.PayloadSchema == 3 ||
                    HasReplyWatchCatalogSyntax(schemaVersion) && v.PayloadSchema == 4 ||
                    HasSpecialFolderPolicyCatalogSyntax(schemaVersion) && v.PayloadSchema == 5 ||
                    HasGraphClaimInstancesCatalogSyntax(schemaVersion) && v.PayloadSchema == 6) &&
                    v.SourceId == 0 && v.GroupKind == ProfileTransferCaptureGroupKind.LogicalPayload &&
                    v.ManifestKind is (ProfileTransferPayloadKind.LogicalMailboxData or ProfileTransferPayloadKind.NonRunnableProviderQueueArchive) &&
                    v.Selector == ProfileTransferCaptureSelector.WholeItem && v.SourceRole == ProfileTransferDocumentRole.Current &&
                    v.FirstLogicalOrdinal == 0 && v.LogicalCount == 1 ||
                    HasTrackedSendSyntax(schemaVersion) && v.PayloadSchema is >= 2 and <= 7 &&
                    v.SourceId >= 8 && v.SourceRole == ProfileTransferDocumentRole.Historical &&
                    v.GroupKind == ProfileTransferCaptureGroupKind.LogicalPayload &&
                    v.ManifestKind is (ProfileTransferPayloadKind.LogicalMailboxData or ProfileTransferPayloadKind.NonRunnableProviderQueueArchive) &&
                    (v.PayloadSchema != 7 || v.ManifestKind == ProfileTransferPayloadKind.NonRunnableProviderQueueArchive) &&
                    v.Selector == ProfileTransferCaptureSelector.WholeItem && v.FirstLogicalOrdinal == 0 && v.LogicalCount == 1 ||
                    HasTrackedSendSyntax(schemaVersion) && v.PayloadSchema == 7 && v.SourceId == 0 &&
                    v.GroupKind == ProfileTransferCaptureGroupKind.LogicalPayload &&
                    v.ManifestKind == ProfileTransferPayloadKind.NonRunnableProviderQueueArchive &&
                    v.Selector == ProfileTransferCaptureSelector.WholeItem && v.SourceRole == ProfileTransferDocumentRole.Current &&
                    v.FirstLogicalOrdinal == 0 && v.LogicalCount == 1 ||
                    HasTrackedSendSyntax(schemaVersion) && v.SourceId == 3 &&
                    v.GroupKind == ProfileTransferCaptureGroupKind.DocumentPayload &&
                    ((v.PayloadSchema == 7 || HasComposerPreservedInputSyntax(schemaVersion) && v.PayloadSchema == 8 ||
                      HasComposerManagedInputSyntax(schemaVersion) && v.PayloadSchema == 9) &&
                     v.ManifestKind == ProfileTransferPayloadKind.NonRunnableProviderQueueArchive ||
                     (v.PayloadSchema == 2 || HasComposerManagedInputSyntax(schemaVersion) && v.PayloadSchema == 3) &&
                     v.ManifestKind == ProfileTransferPayloadKind.PrivateDocumentArchive) &&
                    v.Selector == ProfileTransferCaptureSelector.WholeItem && v.SourceRole != ProfileTransferDocumentRole.Historical &&
                    v.FirstLogicalOrdinal == 0 && v.LogicalCount == 1);
                if (HasTrackedSendSyntax(schemaVersion) && v.GroupKind == ProfileTransferCaptureGroupKind.LogicalPayload &&
                    v.ManifestKind is (ProfileTransferPayloadKind.LogicalMailboxData or ProfileTransferPayloadKind.NonRunnableProviderQueueArchive))
                    Need(v.SourceId == 0 && v.SourceRole == ProfileTransferDocumentRole.Current
                        ? v.PayloadSchema == (v.ManifestKind == ProfileTransferPayloadKind.LogicalMailboxData ? 6 : 7) ||
                            HasCleaningProtectionEvidenceSyntax(schemaVersion) &&
                                (v.PayloadSchema == MimeCleaningProtectionEvidenceFormat.SqlTable ||
                                 v.PayloadSchema == 10 && v.ManifestKind == ProfileTransferPayloadKind.NonRunnableProviderQueueArchive) ||
                            StopRetentionAndVcardOriginFormat.IsCapture(schemaVersion) && v.PayloadSchema == StopRetentionAndVcardOriginFormat.SqlTable ||
                            MailSubscriptionCurrentActionsFormat.IsCapture(schemaVersion) && v.PayloadSchema == MailSubscriptionCurrentActionsFormat.SqlTable ||
                        MailCleaningCohortStorageFormat.IsCapture(schemaVersion) && v.PayloadSchema == MailCleaningCohortStorageFormat.SqlTable
                        : v.SourceId >= 8 && v.SourceRole == ProfileTransferDocumentRole.Historical &&
                            (HasCleaningProtectionEvidenceSyntax(schemaVersion) &&
                                (v.PayloadSchema == MimeCleaningProtectionEvidenceFormat.SqlTable ||
                                 v.PayloadSchema == 10 && v.ManifestKind == ProfileTransferPayloadKind.NonRunnableProviderQueueArchive) ||
                            HasStopRetentionAndVcardOriginSyntax(schemaVersion) && v.PayloadSchema == StopRetentionAndVcardOriginFormat.SqlTable ||
                            HasSubscriptionCurrentActionsSyntax(schemaVersion) && v.PayloadSchema == MailSubscriptionCurrentActionsFormat.SqlTable ||
                        MailCleaningCohortStorageFormat.IsCapture(schemaVersion) && v.PayloadSchema == MailCleaningCohortStorageFormat.SqlTable ||
                            v.PayloadSchema is >= 1 and <= 6 || v.PayloadSchema == 7 &&
                                v.ManifestKind == ProfileTransferPayloadKind.NonRunnableProviderQueueArchive));
                Nonnegative(v.FirstLogicalOrdinal); Nonnegative(v.LogicalCount);
                _ = checked(v.FirstLogicalOrdinal + v.LogicalCount);
                Need(v.ManifestKind != ProfileTransferPayloadKind.SourceSnapshotObservations);
                Need(v.GroupKind != ProfileTransferCaptureGroupKind.AssetPack || v.ManifestKind == ProfileTransferPayloadKind.PortableAssetPack);
                Need(v.GroupKind == ProfileTransferCaptureGroupKind.AssetPack || v.ManifestKind != ProfileTransferPayloadKind.PortableAssetPack);
                Need(v.Selector == ProfileTransferCaptureSelector.WholeItem || v.GroupKind == ProfileTransferCaptureGroupKind.TaskContainer); break;
            }
            case ProfileTransferCaptureTableObservation v:
            {
                Need(v.SourceId < MaximumSources && v.SourceTableOrdinal < MaximumSourceTablesForSchema(schemaVersion) && v.KnownTableId < ProfileTransferSqlCarrierPolicy.CaptureKnownTableCountForSchema(schemaVersion)); Defined(v.Classification); Defined(v.Encoding); Hash(v.SchemaSha256); OptionalHash(v.PageSequenceSha256);
                Need(v.ObservedRows is >= 0 and <= 10_000_000 && v.DeliveredRows >= 0 && v.DeliveredRows <= v.ObservedRows);
                Length(v.ObservedRawBytes); Length(v.DeliveredEncodedBytes); Nonnegative(v.DeliveredPages); Nonnegative(v.DirectBlobCarriers); Nonnegative(v.SerializedCarriers);
                Need(v.DeliveredPages <= v.DeliveredRows && v.DirectBlobCarriers <= checked(v.DeliveredRows * 256) && v.SerializedCarriers <= checked(v.DeliveredRows * 256)); break;
            }
            case ProfileTransferCaptureDocumentFact v:
            {
                Need(v.SourceId < MaximumSources && v.DefinitionOrdinal < DocumentDefinitionCountForSchema(schemaVersion) && v.FactOrdinal < 128); Defined(v.Role); Need(ProfileTransferDocumentArchiveCodec.IsFixedDocumentRole(v.Role)); Defined(v.Presence); Defined(v.Disposition); Nonnegative(v.SourceOccurrence);
                if (v.SourceSchema is { } schema) Need(schema > 0);
                // Earlier frames may still describe an unsupported future
                // schema without any carried payload. Only a parsed Doc24
                // payload is barred from claiming schema7 in TPCA0001..0058.
                if (v.DefinitionOrdinal == 24 && v.PayloadGroup != 0)
                {
                    if (schemaVersion <= 58) Need(v.SourceSchema is null or <= 6);
                    else if (schemaVersion <= 61) Need(v.SourceSchema is null or <= 7);
                    else if (!HasTrackedSendSyntax(schemaVersion)) Need(v.SourceSchema is null or <= 8);
                }
                if (v.DefinitionOrdinal == 11 && v.PayloadGroup != 0)
                {
                    if (!HasTrackedSendSyntax(schemaVersion)) Need(v.SourceSchema is null or <= 4);
                    else if (!HasComposerPreservedInputSyntax(schemaVersion)) Need(v.SourceSchema is null or <= 5);
                }
                // Doc6/7 schema 2 carries the all-account approved cohort,
                // planned skips and cleanup debt. Earlier frames retain only
                // schema-1 payload meaning; unsupported no-payload facts may
                // still report a future observed source schema.
                if (v.DefinitionOrdinal is 6 or 7 && v.PayloadGroup != 0 &&
                    schemaVersion <= 67) Need(v.SourceSchema is null or <= 1);
                // Doc7 schema 3 first belongs to TPCA0074. A historical
                // frame may describe an observed future schema without a
                // payload, but it cannot carry the new closed document model.
                if (v.DefinitionOrdinal == 7 && v.PayloadGroup != 0 &&
                    schemaVersion <= 73) Need(v.SourceSchema is null or <= 2);
                // Width-only documents first belong to the new explicit family.
                // Unsupported metadata with no payload may still report a later
                // observed source schema; old payload frames retain old meaning.
                if (v.PayloadGroup != 0)
                {
                    if (v.DefinitionOrdinal == 6) Need(HasSubscriptionCurrentActionsSyntax(schemaVersion)
                        ? v.SourceSchema is null or <= MailSubscriptionCurrentActionsFormat.IntentSchema
                        : MailCleaningCohortStorageFormat.IsCapture(schemaVersion)
                        ? v.SourceSchema is null or <= MailCleaningCohortStorageFormat.LinkedIntentSchema
                        : HasCleaningFullWidthSyntax(schemaVersion)
                        ? v.SourceSchema is null or <= OriginalCleaningDurableFormat.IntentDocumentSchema
                        : v.SourceSchema is null or <= 2);
                    if (v.DefinitionOrdinal == 7) Need(HasSubscriptionCurrentActionsSyntax(schemaVersion)
                        ? v.SourceSchema is null or <= MailSubscriptionCurrentActionsFormat.HistorySchema
                        : MailCleaningCohortStorageFormat.IsCapture(schemaVersion)
                        ? v.SourceSchema is null or <= MailCleaningCohortStorageFormat.LinkedHistorySchema
                        : HasCleaningFullWidthSyntax(schemaVersion)
                        ? v.SourceSchema is null or <= OriginalCleaningDurableFormat.HistoryDocumentSchema
                        : v.SourceSchema is null or <= 3);
                }
                if (v.SourceForm is { } form) Defined(form);
                if (v.Encoding is { } encoding) Defined(encoding);
                OptionalLength(v.SourceFileLength); Length(v.PortableLogicalLength); OptionalHash(v.PortableLogicalSha256);
                if (v.Presence == ProfileTransferDocumentPresence.Present && v.DefinitionOrdinal == 16)
                {
                    // Definition16 is AuthorizationOnly: retain the observed
                    // schema/form and require fresh consent, never grant content.
                    Need(v.SourceSchema == 1 && v.SourceForm is (ProfileTransferDocumentSourceForm.Plaintext or ProfileTransferDocumentSourceForm.AuthenticatedEnvelope) &&
                        v.Encoding is null && v.SourceFileLength is null && v.PortableLogicalLength == 0 && v.PortableLogicalSha256 is null &&
                        v.PayloadGroup == 0 && v.RepairHeld is null && v.Disposition == ProfileTransferCaptureDisposition.FreshConsentRequired);
                }
                else Need(v.Presence != ProfileTransferDocumentPresence.Present || (v.SourceForm is not null && v.Encoding is not null));
                Need(v.Presence != ProfileTransferDocumentPresence.Absent || (v.SourceSchema is null && v.SourceForm is null && v.Encoding is null && v.SourceFileLength is null && v.PayloadGroup == 0));
                Need(v.PayloadGroup != 0 || (v.PortableLogicalLength == 0 && v.PortableLogicalSha256 is null));
                Need(v.PayloadGroup == 0 || v.PortableLogicalSha256 is not null);
                if (v.RepairHeld is { } held) { Need(held.DefinitionOrdinal < DocumentDefinitionCountForSchema(schemaVersion)); Defined(held.Role); Need(ProfileTransferDocumentArchiveCodec.IsFixedDocumentRole(held.Role)); Defined(held.Presence); Nonnegative(held.SourceOccurrence); }
                break;
            }
            case ProfileTransferCaptureRootObservation v:
            {
                Need(v.Root != ProfileTransferCaptureRoot.MailOutcomeHistory || HasMailOutcomeHistorySyntax(schemaVersion) && v.SourceId == 8);
                Need(v.SourceId < MaximumSources); Defined(v.Root); Defined(v.Capability); Defined(v.Storage); Defined(v.Disposition);
                OptionalCount(v.Entries); OptionalCount(v.Files); OptionalCount(v.Directories); OptionalCount(v.Unreferenced); OptionalCount(v.Orphans); OptionalCount(v.Matched); OptionalCount(v.HistoryMissing); OptionalCount(v.Unqualified);
                if (v.Root == ProfileTransferCaptureRoot.HistoricalModelReference)
                    Need(v.Disposition == ProfileTransferCaptureDisposition.UnresolvedModelReference && v.Entries is null && v.Files is null && v.Directories is null && v.Unreferenced is null && v.Orphans is null && v.Matched is null && v.HistoryMissing is null && v.Unqualified is null && v.Capability == ProfileTransferCaptureCapability.Unobserved && v.Storage == ProfileTransferCaptureStorage.Unobserved);
                break;
            }
            case ProfileTransferCaptureSqlNamespace v:
            {
                Need(v.SourceId < MaximumSources && v.NamespaceOrdinal is > 0 and <= MaximumSources && v.ActualAliasGroupCount is >= 0 and <= MaximumAliasGroups);
                Need(v.ExactActualPrefix is { Length: 67 } && v.ExactActualPrefix.StartsWith("a_", StringComparison.Ordinal) && v.ExactActualPrefix[66] == '_' && HexSpan(v.ExactActualPrefix.AsSpan(2, 64))); break;
            }
            case ProfileTransferCaptureDocumentAssetNamespace v:
            {
                Need((HasDocumentNamespaceSyntax(schemaVersion)) && v.SourceId < MaximumSources && v.NamespaceOrdinal is > 0 and <= MaximumSources &&
                    v.ActualAliasGroupCount is >= 0 and <= 8);
                Need(v.ExactActualPrefix is { Length: 67 } && v.ExactActualPrefix.StartsWith("d_", StringComparison.Ordinal) &&
                    v.ExactActualPrefix[66] == '_' && HexSpan(v.ExactActualPrefix.AsSpan(2, 64))); break;
            }
            case ProfileTransferCapturePackTarget v:
            {
                Need(HasMailOutcomeHistorySyntax(schemaVersion) || v.Root != ProfileTransferAssetRootKind.MailOutcomeHistory && v.Type is not (ProfileTransferAssetType.MailOutcomeHistory or ProfileTransferAssetType.MailOutcomeBodyCoverage));
                Need(HasMailOutcomeBodyCoverageSyntax(schemaVersion) || v.Type!=ProfileTransferAssetType.MailOutcomeBodyCoverage);
                Nonnegative(v.TargetOrdinal); Need(v.PayloadGroup > 0 &&
                    ProfileTransferAssetPackCodec.ContentSchemaAllowed(v.Root, v.Type, v.Disposition, v.Schema) &&
                    (v.Schema != 7 || HasGraphClaimInstancesCatalogSyntax(schemaVersion)) &&
                    (v.Schema != 8 || schemaVersion == 88 || HasMailSubscriptionCatalogSyntax(schemaVersion) || (HasMailSubscriptionUserMarkCatalogSyntax(schemaVersion) || HasMailFutureRoutingCatalogSyntax(schemaVersion))) &&
                    (v.Schema != 9 || HasMailSubscriptionCatalogSyntax(schemaVersion) || (HasMailSubscriptionUserMarkCatalogSyntax(schemaVersion) || HasMailFutureRoutingCatalogSyntax(schemaVersion))) &&
                    (v.Schema != 10 || (HasMailSubscriptionUserMarkCatalogSyntax(schemaVersion) || HasMailFutureRoutingCatalogSyntax(schemaVersion))) &&
                    (v.Schema != 11 || HasMailFutureRoutingCatalogSyntax(schemaVersion)) &&
                    (v.Schema != MimeCleaningProtectionEvidenceFormat.PhotoScope || HasCleaningProtectionEvidenceSyntax(schemaVersion)) &&
                    (v.Schema != MailCleaningCohortStorageFormat.PhotoScope || HasFrozenCleaningCohortSyntax(schemaVersion)) &&
                    (v.Schema != MailSubscriptionCurrentActionsFormat.PhotoScope || HasSubscriptionCurrentActionsSyntax(schemaVersion)) &&
                    (v.Schema != StopRetentionAndVcardOriginFormat.PhotoScope || HasStopRetentionAndVcardOriginSyntax(schemaVersion)));
                Hash(v.ManifestItemId); Hash(v.OperationNamespace); Hash(v.PlaintextSha256); Nonnegative(v.RecordOrdinal); Length(v.PlaintextLength); Defined(v.Disposition);
                Need(ProfileTransferAssetPackCodec.TypeAllowed(v.Root, v.Type)); break;
            }
            case ProfileTransferCaptureSoundTarget v:
            {
                Nonnegative(v.TargetOrdinal); Need(v.PayloadGroup > 0 && v.Schema == 1); Hash(v.ManifestItemId); Hash(v.CanonicalWaveSha256); Defined(v.ManifestKind); Defined(v.Disposition); Length(v.CanonicalWaveLength);
                Need(v.ManifestKind != ProfileTransferPayloadKind.SourceSnapshotObservations && v.ManifestKind != ProfileTransferPayloadKind.PortableAssetPack); break;
            }
            case ProfileTransferCaptureRulesEpisodeTarget v:
            {
                Need(HasRulesEpisodeSyntax(schemaVersion)); Nonnegative(v.TargetOrdinal);
                Need(v.PayloadGroup > 0 && v.Schema == 1 &&
                    v.EpisodeOrdinal is >= 0 and < RuleOriginalExecutionCodec.MaximumSourceSqlRows && (v.RosterFormat is >= 1 and <= 3 || HasMailFutureRoutingCatalogSyntax(schemaVersion) && v.RosterFormat == 5 || HasFutureRuleExecutionSyntax(schemaVersion) && v.RosterFormat==4));
                Hash(v.ManifestItemId); Hash(v.PlaintextSha256); Length(v.PlaintextLength); break;
            }
            case ProfileTransferCaptureOmissionTarget v:
            {
                Nonnegative(v.TargetOrdinal); Defined(v.Reason); Defined(v.OriginalPresence);
                Need(v.TargetTag switch
                {
                    ProfileTransferCaptureTargetTag.MissingHistorical => v.Reason == ProfileTransferCaptureDisposition.HistoryMissing,
                    ProfileTransferCaptureTargetTag.PrivateModelOmitted => v.Reason == ProfileTransferCaptureDisposition.UnresolvedModelReference,
                    ProfileTransferCaptureTargetTag.StructuralAuthorityOmitted => v.Reason is ProfileTransferCaptureDisposition.AuthorityOmitted or ProfileTransferCaptureDisposition.SecretOmitted or ProfileTransferCaptureDisposition.PrivatePathOmitted,
                    _ => false
                }); break;
            }
            case ProfileTransferCaptureAliasDefinition v:
            {
                Relation(v.AliasSpace, v.RelationKind, v.NamespaceOrdinal, v.CanonicalPositiveOrdinal, false, schemaVersion); Nonnegative(v.TargetOrdinal);
                if (HasImportedSoundLeafSyntax(schemaVersion) && v.AliasSpace == ProfileTransferCaptureAliasSpace.DocumentAsset)
                    ImportedSoundLeaf(v.ExactImportedSoundLeaf);
                else Need(v.ExactImportedSoundLeaf is null);
                break;
            }
            case ProfileTransferCaptureAssetOccurrence v:
            {
                Need(v.OccurrenceOrdinal is >= 0 and < MaximumOccurrences); Locator(v.Locator, schemaVersion); Defined(v.Presence); Defined(v.Encoding); Defined(v.Resolution);
                Relation(v.AliasSpace, v.RelationKind, v.NamespaceOrdinal, v.AliasOrdinal, true, schemaVersion);
                Need(v.Presence == ProfileTransferCaptureAssetPresence.Value ? v.Encoding != ProfileTransferCaptureKeyEncoding.None && v.Resolution != ProfileTransferCaptureResolution.NoValue : v.Encoding == ProfileTransferCaptureKeyEncoding.None && v.AliasSpace == ProfileTransferCaptureAliasSpace.None && v.Resolution == ProfileTransferCaptureResolution.NoValue);
                Need(v.Resolution != ProfileTransferCaptureResolution.Matched || v.AliasSpace != ProfileTransferCaptureAliasSpace.None); break;
            }
            case ProfileTransferCaptureParentEdge v:
            {
                Defined(v.Family); Locator(v.Child, schemaVersion); Locator(v.Parent, schemaVersion); Defined(v.Observation); break;
            }
            case ProfileTransferCaptureParentObservation v:
            {
                Defined(v.Family); Locator(v.Locator, schemaVersion); Defined(v.LengthPresence); Defined(v.HashPresence); Defined(v.StateFamily);
                if (v.LengthPresence == ProfileTransferCaptureScalarPresence.Known) Nonnegative(v.ObservedLength); else Need(v.ObservedLength == 0);
                Need((v.HashPresence == ProfileTransferCaptureScalarPresence.Known) == (v.ObservedContentHash is not null)); OptionalHash(v.ObservedContentHash);
                Need(v.StateFamily switch
                {
                    ProfileTransferCaptureInertStateFamily.Unobserved or ProfileTransferCaptureInertStateFamily.Null or ProfileTransferCaptureInertStateFamily.Malformed => v.OriginalInertState == 0,
                    ProfileTransferCaptureInertStateFamily.SqlInteger => true,
                    ProfileTransferCaptureInertStateFamily.DraftOrProviderPublicationText => v.OriginalInertState is 1 or 2 or 3,
                    ProfileTransferCaptureInertStateFamily.GenericBlobPublicationText => v.OriginalInertState is 2 or 3 or 4 or 5,
                    ProfileTransferCaptureInertStateFamily.ImportBlobPublicationText => v.OriginalInertState is 2 or 6,
                    ProfileTransferCaptureInertStateFamily.DeferredDeletionText => v.OriginalInertState == 7,
                    _ => false
                }); break;
            }
            case ProfileTransferCaptureHistoricalOccurrence v:
            {
                Locator(v.Locator, schemaVersion); Need(v.AliasSpace is ProfileTransferCaptureAliasSpace.SqlHistory or ProfileTransferCaptureAliasSpace.DocumentHistory); Defined(v.Observation);
                Relation(v.AliasSpace, v.OriginalRelationKind, 1, v.CanonicalPositiveOrdinal, false);
                if (HasFrozenCleaningCohortSyntax(schemaVersion) && v.AliasSpace == ProfileTransferCaptureAliasSpace.DocumentHistory &&
                    v.Locator.Carrier == ProfileTransferCaptureCarrier.Sql)
                    Need(FrozenCleaningSqlHistoricalSyntaxEnvelope(schemaVersion,v.Locator,(ProfileTransferDocumentRelationKind)v.OriginalRelationKind) &&
                        v.CanonicalPositiveOrdinal <= MaximumAliasGroups && v.Observation == ProfileTransferCaptureJoin.Unqualified);
                break;
            }
            case ProfileTransferCaptureRulesEpisodeCorrespondence v:
            {
                Need(HasRulesEpisodeSyntax(schemaVersion) && v.MailSourceId < MaximumSources && v.RulesPayloadGroup > 0 &&
                    v.SourceTableOrdinal >= 0 && v.KnownTableId < ProfileTransferSqlCarrierPolicy.CaptureKnownTableCountForSchema(schemaVersion) && v.KeyFieldOrdinal >= 0 &&
                    v.EpisodeOrdinal is >= 0 and < RuleOriginalExecutionCodec.MaximumSourceSqlRows && (v.RosterFormat is >= 1 and <= 3 || HasMailFutureRoutingCatalogSyntax(schemaVersion) && v.RosterFormat == 5 || HasFutureRuleExecutionSyntax(schemaVersion) && v.RosterFormat==4));
                Nonnegative(v.PageOrdinal); Nonnegative(v.RowOrdinal); Nonnegative(v.TargetOrdinal);
                Defined(v.Role); Need(ProfileTransferDocumentArchiveCodec.IsFixedDocumentRole(v.Role)); Nonnegative(v.SourceOccurrence); Defined(v.Observation); break;
            }
            case ProfileTransferCaptureProjectionObservation v:
            {
                Need(v.SourceId == v.Locator.SourceId); Locator(v.Locator, schemaVersion); Defined(v.Disposition); Defined(v.OriginalPresence); break;
            }
            case ProfileTransferCapturePeerMembershipWitness v:
            {
                Need((InheritedSyntaxSchema(schemaVersion) is 5 or 6 or 7 or 8 or 9 or 10 or 11 or 12 or 13 or 14 or 15 or 16) && v.SourceId < MaximumSources && v.PayloadGroup != 0 &&
                    v.SourceTableOrdinal < ProfileLogicalSqlLimits.MaximumTablesForCatalog(v.SourceCatalog) &&
                    v.KnownTableId < ProfileTransferSqlCarrierPolicy.CaptureKnownTableCountForSchema(schemaVersion) &&
                    v.SourceCatalog >= 100 && v.SourceCatalog <= (HasStopRetentionAndVcardOriginSyntax(schemaVersion)?StopRetentionAndVcardOriginFormat.SourceCatalog:HasSubscriptionCurrentActionsSyntax(schemaVersion)?MailSubscriptionCurrentActionsFormat.SourceCatalog:HasFrozenCleaningCohortSyntax(schemaVersion)?MailCleaningCohortStorageFormat.SourceCatalog:HasCleaningProtectionEvidenceSyntax(schemaVersion)?MimeCleaningProtectionEvidenceFormat.SourceCatalog:HasFutureRuleExecutionSyntax(schemaVersion)?119:HasMailFutureRoutingCatalogSyntax(schemaVersion) ? 118 : HasMailSubscriptionUserMarkCatalogSyntax(schemaVersion) ? 117 : HasMailSubscriptionCatalogSyntax(schemaVersion) ? 116 : schemaVersion == 88 ? 115 : HasGraphClaimInstancesCatalogSyntax(schemaVersion) ? 114 : HasSpecialFolderPolicyCatalogSyntax(schemaVersion) ? 113 : HasReplyWatchCatalogSyntax(schemaVersion) ? 112 : HasHistoricalHeadersCatalogSyntax(schemaVersion) ? 111 : HasFilesSearchCatalogSyntax(schemaVersion) ? 110 : InheritedSyntaxSchema(schemaVersion) is 14 or 15 or 16 ? 109 : InheritedSyntaxSchema(schemaVersion) is 11 or 12 or 13 ? 108 : schemaVersion == 10 ? 107 : schemaVersion == 9 ? 106 : schemaVersion == 8 ? 105 : schemaVersion == 7 ? 104 : schemaVersion == 6 ? 103 : 102));
                Defined(v.Kind); Nonnegative(v.PageOrdinal); Nonnegative(v.RowOrdinal); Nonnegative(v.WitnessOrdinal);
                var selected = ProfileTransferSqlCarrierPolicy.SelectCapturedTable(v.KnownTableId, v.SourceCatalog);
                Need(selected.SourceTableOrdinal == v.SourceTableOrdinal &&
                    ProfileTransferSqlCarrierPolicy.CapturedPeerKind(selected.Policy.Name) == v.Kind &&
                    selected.Policy.HasSourceRowId == v.SourceRowId.HasValue);
                Need(Innvt.Framework.Chat.Abstractions.PeerChatInputFormats.IsNonzeroLowercaseHex32(v.OriginalId) &&
                    Innvt.Framework.Chat.Abstractions.PeerChatInputFormats.IsNonzeroLowercaseHex32(v.Incarnation));
                if (v.Kind is ProfileTransferCapturePeerKind.Conversation or ProfileTransferCapturePeerKind.Message)
                    Need(Innvt.Framework.Chat.Abstractions.PeerChatInputFormats.IsNonzeroLowercaseHex32(v.ParentId));
                else Need(v.ParentId is null);
                if (v.Kind == ProfileTransferCapturePeerKind.Store) Need(!v.Removed && v.RowOrdinal == 0);
                break;
            }
            default: throw Invalid();
        }
    }

    private static int Encode(ProfileTransferCaptureRecord value, Span<byte> destination, int schemaVersion)
    {
        var bytes = MeasureRecord(value, schemaVersion); Need(destination.Length >= bytes);
        var w = new Fields(destination[..bytes]); w.Byte(Tag(value)); w.I64(bytes - 9);
        switch (value)
        {
            case ProfileTransferCaptureSourceDeclaration v:
            {
                w.U16(v.SourceId); w.Byte((byte)v.Family); w.U16(v.ConfiguredRosterOrdinal); w.Byte((byte)v.Capability); w.Byte((byte)v.Storage); w.Byte((byte)v.Policy); break;
            }
            case ProfileTransferCaptureSourceOutcome v:
            {
                w.U16(v.SourceId); w.Byte((byte)v.StateFamily); w.Byte(v.OriginalReadState); w.Flag(v.OriginalFault is not null); w.Byte(v.OriginalFault ?? 0); w.Byte((byte)v.Commit); w.Byte((byte)v.FirstFailurePresence); w.I64(v.RetirementFailureCount);
                var mask = (v.ObservedCatalog is null ? 0u : 1u) | (v.ObservedUserVersion is null ? 0u : 2u) | (v.ObservedJournalHead is null ? 0u : 4u) | (v.ObservedTextEncoding is null ? 0u : 8u) | (v.ObservedSchemaSha256 is null ? 0u : 16u);
                w.U32(mask); w.I32(v.ObservedCatalog ?? 0); w.I64(v.ObservedUserVersion ?? 0); w.I64(v.ObservedJournalHead ?? 0); w.Byte(v.ObservedTextEncoding is { } e ? (byte)e : (byte)0); w.Hex(v.ObservedSchemaSha256); w.U32(v.HistoryPayloadGroup); break;
            }
            case ProfileTransferCapturePayloadDeclaration v:
            {
                w.U16(v.SourceId); w.Byte((byte)v.GroupKind); w.U32(v.GroupOrdinal); w.Hex(v.ManifestItemId); w.I32((int)v.ManifestKind); w.I32(v.PayloadSchema); w.Byte((byte)v.Selector); w.I64(v.FirstLogicalOrdinal); w.I64(v.LogicalCount); w.Byte((byte)v.SourceRole); break;
            }
            case ProfileTransferCaptureTableObservation v:
            {
                w.U16(v.SourceId); w.U16(v.SourceTableOrdinal); w.U16(v.KnownTableId); w.Byte((byte)v.Classification); w.Flag(v.HasRowId); w.Byte((byte)v.Encoding); w.Hex(v.SchemaSha256); w.I64(v.ObservedRows); w.I64(v.ObservedRawBytes); w.I64(v.DeliveredRows); w.I64(v.DeliveredPages); w.I64(v.DeliveredEncodedBytes); w.I64(v.DirectBlobCarriers); w.I64(v.SerializedCarriers); w.Flag(v.PageSequenceSha256 is not null); w.Hex(v.PageSequenceSha256); w.U32(v.PayloadGroup); break;
            }
            case ProfileTransferCaptureDocumentFact v:
            {
                w.U16(v.SourceId); w.Byte(v.DefinitionOrdinal); w.Byte((byte)v.Role); w.I32(v.SourceOccurrence); w.U32(v.FactOrdinal); w.Byte((byte)v.Presence); w.I32(v.SourceSchema ?? 0); w.Flag(v.SourceSchema is not null); w.Byte(v.SourceForm is { } form ? (byte)form : (byte)255); w.Byte(v.Encoding is { } e ? (byte)e : (byte)255); w.I64(v.SourceFileLength ?? 0); w.Flag(v.SourceFileLength is not null); w.I64(v.PortableLogicalLength); w.Hex(v.PortableLogicalSha256); w.U32(v.PayloadGroup);
                w.Byte(v.RepairHeld?.DefinitionOrdinal ?? 255); w.Byte(v.RepairHeld is { } held ? (byte)held.Role : (byte)255); w.I32(v.RepairHeld?.SourceOccurrence ?? 0); w.Byte(v.RepairHeld is { } h ? (byte)h.Presence : (byte)0); w.Byte((byte)v.Disposition); break;
            }
            case ProfileTransferCaptureRootObservation v:
            {
                w.U16(v.SourceId); w.Byte((byte)v.Root); w.Byte((byte)v.Capability); w.Byte((byte)v.Storage); w.Optional(v.Entries); w.Optional(v.Files); w.Optional(v.Directories); w.Optional(v.Unreferenced); w.Optional(v.Orphans); w.Optional(v.Matched); w.Optional(v.HistoryMissing); w.Optional(v.Unqualified); w.Byte((byte)v.Disposition); break;
            }
            case ProfileTransferCaptureSqlNamespace v:
            {
                w.U16(v.SourceId); w.U16(v.NamespaceOrdinal); w.Ascii(v.ExactActualPrefix); w.I64(v.ActualAliasGroupCount); break;
            }
            case ProfileTransferCaptureDocumentAssetNamespace v:
            {
                w.U16((ushort)(v.SourceId | DocumentNamespaceMarker)); w.U16(v.NamespaceOrdinal); w.Ascii(v.ExactActualPrefix); w.I64(v.ActualAliasGroupCount); break;
            }
            case ProfileTransferCaptureAliasDefinition v:
            {
                w.Byte((byte)v.AliasSpace); w.Byte(v.RelationKind); w.U16(v.NamespaceOrdinal); w.I64(v.CanonicalPositiveOrdinal); w.I64(v.TargetOrdinal);
                if (v.ExactImportedSoundLeaf is { } leaf) { w.I32(51); w.ImportedSoundLeaf(leaf); }
                break;
            }
            case ProfileTransferCaptureAssetOccurrence v:
            {
                w.I64(v.OccurrenceOrdinal); w.Locator(v.Locator); w.Byte((byte)v.Presence); w.Byte((byte)v.Encoding); w.Byte((byte)v.AliasSpace); w.Byte(v.RelationKind); w.U16(v.NamespaceOrdinal); w.I64(v.AliasOrdinal); w.Byte((byte)v.Resolution); break;
            }
            case ProfileTransferCaptureParentEdge v:
            {
                w.Byte((byte)v.Family); w.Locator(v.Child); w.Locator(v.Parent); w.Byte((byte)v.Observation); break;
            }
            case ProfileTransferCaptureParentObservation v:
            {
                w.Byte((byte)v.Family); w.Locator(v.Locator); w.Byte((byte)v.LengthPresence); w.I64(v.ObservedLength); w.Byte((byte)v.HashPresence); w.Hex(v.ObservedContentHash); w.Byte((byte)v.StateFamily); w.I32(v.OriginalInertState); break;
            }
            case ProfileTransferCaptureHistoricalOccurrence v:
            {
                w.Locator(v.Locator); w.Byte((byte)v.AliasSpace); w.Byte(v.OriginalRelationKind); w.I64(v.CanonicalPositiveOrdinal); w.Byte((byte)v.Observation); break;
            }
            case ProfileTransferCaptureRulesEpisodeCorrespondence v:
            {
                w.U16(v.MailSourceId); w.U32(v.RulesPayloadGroup); w.I32(v.SourceTableOrdinal); w.U16(v.KnownTableId);
                w.I32(v.KeyFieldOrdinal); w.I64(v.PageOrdinal); w.I64(v.RowOrdinal); w.Optional(v.SourceRowId);
                w.I32(v.EpisodeOrdinal); w.I64(v.TargetOrdinal); w.Byte(v.RosterFormat); w.Byte((byte)v.Role);
                w.I32(v.SourceOccurrence); w.Byte((byte)v.Observation); break;
            }
            case ProfileTransferCaptureProjectionObservation v:
            {
                w.U16(v.SourceId); w.Locator(v.Locator); w.Byte((byte)v.Disposition); w.Byte((byte)v.OriginalPresence); break;
            }
            case ProfileTransferCapturePeerMembershipWitness v:
            {
                w.U16(v.SourceId); w.U32(v.PayloadGroup); w.U16(v.SourceTableOrdinal); w.U16(v.KnownTableId);
                w.I64(v.PageOrdinal); w.I64(v.RowOrdinal); w.Optional(v.SourceRowId);
                w.Byte((byte)v.Kind); w.I64(v.WitnessOrdinal); w.Identity(v.OriginalId);
                w.Identity(v.Incarnation); w.Identity(v.ParentId); w.Flag(v.Removed); w.I32(v.SourceCatalog); break;
            }
            case ProfileTransferCapturePackTarget v:
            {
                w.I64(v.TargetOrdinal); w.Byte(1); w.U32(v.PayloadGroup); w.Hex(v.ManifestItemId); w.Hex(v.OperationNamespace); w.Byte((byte)v.Root); w.I64(v.RecordOrdinal); w.Byte((byte)v.Type); w.I32(v.Schema); w.I64(v.PlaintextLength); w.Hex(v.PlaintextSha256); w.Byte((byte)v.Disposition); break;
            }
            case ProfileTransferCaptureSoundTarget v:
            {
                w.I64(v.TargetOrdinal); w.Byte(2); w.U32(v.PayloadGroup); w.Hex(v.ManifestItemId); w.I32((int)v.ManifestKind); w.I32(v.Schema); w.I64(v.CanonicalWaveLength); w.Hex(v.CanonicalWaveSha256); w.Byte((byte)v.Disposition); break;
            }
            case ProfileTransferCaptureRulesEpisodeTarget v:
            {
                w.I64(v.TargetOrdinal); w.Byte(6); w.U32(v.PayloadGroup); w.Hex(v.ManifestItemId); w.I32(v.Schema);
                w.I32(v.EpisodeOrdinal); w.Byte(v.RosterFormat); w.I64(v.PlaintextLength); w.Hex(v.PlaintextSha256); break;
            }
            case ProfileTransferCaptureOmissionTarget v:
            {
                w.I64(v.TargetOrdinal); w.Byte((byte)v.TargetTag); w.Byte((byte)v.Reason); w.Byte((byte)v.OriginalPresence); break;
            }
            default: throw Invalid();
        }
        w.End(); return bytes;
    }
    private static ProfileTransferCaptureRecord Decode(byte tag, Span<byte> body, int schemaVersion)
    {
        var r = new Fields(body);
        ProfileTransferCaptureRecord value;
        switch (tag)
        {
            case 1: value = new ProfileTransferCaptureSourceDeclaration(r.U16(), (ProfileTransferCaptureSourceFamily)r.Byte(), r.U16(), (ProfileTransferCaptureCapability)r.Byte(), (ProfileTransferCaptureStorage)r.Byte(), (ProfileTransferCapturePolicy)r.Byte()); break;
            case 2:
            {
                var source = r.U16(); var family = (ProfileTransferCaptureStateFamily)r.Byte(); var state = r.Byte(); var fp = r.Flag(); var fault = r.Byte();
                var commit = (ProfileTransferCaptureCommit)r.Byte(); var first = (ProfileTransferDocumentExcludedPresence)r.Byte(); var retirement = r.I64();
                var mask = r.U32(); Need((mask & ~31u) == 0); var catalog = r.I32(); var version = r.I64(); var head = r.I64(); var encoding = r.Byte(); var hash = r.Hex(); var group = r.U32();
                Need(fp || fault == 0); Need((mask & 1) != 0 || catalog == 0); Need((mask & 2) != 0 || version == 0); Need((mask & 4) != 0 || head == 0); Need((mask & 8) != 0 || encoding == 0); Need((mask & 16) != 0 || ZeroHash(hash));
                value = new ProfileTransferCaptureSourceOutcome(source, family, state, fp ? fault : null, commit, first, retirement,
                    (mask & 1) != 0 ? catalog : null, (mask & 2) != 0 ? version : null, (mask & 4) != 0 ? head : null,
                    (mask & 8) != 0 ? (ProfileLogicalSqlTextEncoding)encoding : null, (mask & 16) != 0 ? hash : null, group); break;
            }
            case 3: value = new ProfileTransferCapturePayloadDeclaration(r.U16(), (ProfileTransferCaptureGroupKind)r.Byte(), r.U32(), r.Hex(), (ProfileTransferPayloadKind)r.I32(), r.I32(), (ProfileTransferCaptureSelector)r.Byte(), r.I64(), r.I64(), (ProfileTransferDocumentRole)r.Byte()); break;
            case 4:
            {
                var source = r.U16(); var ordinal = r.U16(); var known = r.U16(); var classification = (ProfileLogicalSqlTableClass)r.Byte(); var rowid = r.Flag(); var encoding = (ProfileLogicalSqlTextEncoding)r.Byte(); var schema = r.Hex();
                var rows = r.I64(); var raw = r.I64(); var delivered = r.I64(); var pages = r.I64(); var bytes = r.I64(); var direct = r.I64(); var serialized = r.I64(); var hp = r.Flag(); var hash = r.Hex(); var group = r.U32();
                Need(hp || ZeroHash(hash)); value = new ProfileTransferCaptureTableObservation(source, ordinal, known, classification, rowid, encoding, schema, rows, raw, delivered, pages, bytes, direct, serialized, hp ? hash : null, group); break;
            }
            case 5:
            {
                var source = r.U16(); var def = r.Byte(); var role = (ProfileTransferDocumentRole)r.Byte(); var occurrence = r.I32(); var fact = r.U32(); var presence = (ProfileTransferDocumentPresence)r.Byte();
                var schema = r.I32(); var sp = r.Flag(); var form = r.Byte(); var encoding = r.Byte(); var length = r.I64(); var lp = r.Flag(); var logical = r.I64(); var hash = r.Hex(); var group = r.U32();
                var heldDef = r.Byte(); var heldRole = r.Byte(); var heldOccurrence = r.I32(); var heldPresence = r.Byte(); var disposition = (ProfileTransferCaptureDisposition)r.Byte();
                Need(sp || schema == 0); Need(lp || length == 0); Need(group != 0 || ZeroHash(hash));
                ProfileTransferCaptureRepairHeld? held = null;
                if (heldDef == 255) Need(heldRole == 255 && heldOccurrence == 0 && heldPresence == 0);
                else held = new(heldDef, (ProfileTransferDocumentRole)heldRole, heldOccurrence, (ProfileTransferDocumentPresence)heldPresence);
                value = new ProfileTransferCaptureDocumentFact(source, def, role, occurrence, fact, presence, sp ? schema : null,
                    form == 255 ? null : (ProfileTransferDocumentSourceForm)form, encoding == 255 ? null : (ProfileTransferDocumentEncoding)encoding,
                    lp ? length : null, logical, group != 0 ? hash : null, group, held, disposition); break;
            }
            case 6: value = new ProfileTransferCaptureRootObservation(r.U16(), (ProfileTransferCaptureRoot)r.Byte(), (ProfileTransferCaptureCapability)r.Byte(), (ProfileTransferCaptureStorage)r.Byte(), r.Optional(), r.Optional(), r.Optional(), r.Optional(), r.Optional(), r.Optional(), r.Optional(), r.Optional(), (ProfileTransferCaptureDisposition)r.Byte()); break;
            case 7:
            {
                var source = r.U16(); var ordinal = r.U16();
                if ((source & DocumentNamespaceMarker) != 0)
                {
                    Need(HasDocumentNamespaceSyntax(schemaVersion)); source = (ushort)(source & ~DocumentNamespaceMarker);
                    value = new ProfileTransferCaptureDocumentAssetNamespace(source, ordinal, r.Ascii67('d'), r.I64());
                }
                else value = new ProfileTransferCaptureSqlNamespace(source, ordinal, r.Ascii67(), r.I64());
                break;
            }
            case 8:
            {
                var ordinal = r.I64(); var target = r.Byte();
                value = target switch
                {
                    1 => new ProfileTransferCapturePackTarget(ordinal, r.U32(), r.Hex(), r.Hex(), (ProfileTransferAssetRootKind)r.Byte(), r.I64(), (ProfileTransferAssetType)r.Byte(), r.I32(), r.I64(), r.Hex(), (ProfileTransferAssetReferenceDisposition)r.Byte()),
                    2 => new ProfileTransferCaptureSoundTarget(ordinal, r.U32(), r.Hex(), (ProfileTransferPayloadKind)r.I32(), r.I32(), r.I64(), r.Hex(), (ProfileTransferAssetReferenceDisposition)r.Byte()),
                    6 when HasRulesEpisodeSyntax(schemaVersion) => new ProfileTransferCaptureRulesEpisodeTarget(ordinal, r.U32(), r.Hex(), r.I32(), r.I32(), r.Byte(), r.I64(), r.Hex()),
                    3 or 4 or 5 => new ProfileTransferCaptureOmissionTarget(ordinal, (ProfileTransferCaptureTargetTag)target, (ProfileTransferCaptureDisposition)r.Byte(), (ProfileTransferDocumentExcludedPresence)r.Byte()),
                    _ => throw Invalid()
                }; break;
            }
            case 9:
            {
                var alias = new ProfileTransferCaptureAliasDefinition((ProfileTransferCaptureAliasSpace)r.Byte(), r.Byte(), r.U16(), r.I64(), r.I64());
                if (HasImportedSoundLeafSyntax(schemaVersion) && alias.AliasSpace == ProfileTransferCaptureAliasSpace.DocumentAsset)
                { Need(r.I32() == 51); alias = alias with { ExactImportedSoundLeaf = r.ImportedSoundLeaf() }; }
                value = alias; break;
            }
            case 10: value = new ProfileTransferCaptureAssetOccurrence(r.I64(), r.Locator(), (ProfileTransferCaptureAssetPresence)r.Byte(), (ProfileTransferCaptureKeyEncoding)r.Byte(), (ProfileTransferCaptureAliasSpace)r.Byte(), r.Byte(), r.U16(), r.I64(), (ProfileTransferCaptureResolution)r.Byte()); break;
            case 11: value = new ProfileTransferCaptureParentEdge((ProfileTransferCaptureParentFamily)r.Byte(), r.Locator(), r.Locator(), (ProfileTransferCaptureJoin)r.Byte()); break;
            case 12:
            {
                var family = (ProfileTransferCaptureParentFamily)r.Byte(); var locator = r.Locator(); var lp = (ProfileTransferCaptureScalarPresence)r.Byte(); var length = r.I64(); var hp = (ProfileTransferCaptureScalarPresence)r.Byte(); var hash = r.Hex(); var sf = (ProfileTransferCaptureInertStateFamily)r.Byte(); var state = r.I32();
                Need(hp == ProfileTransferCaptureScalarPresence.Known || ZeroHash(hash)); value = new ProfileTransferCaptureParentObservation(family, locator, lp, length, hp, hp == ProfileTransferCaptureScalarPresence.Known ? hash : null, sf, state); break;
            }
            case 13:
                value = HasRulesEpisodeSyntax(schemaVersion) && body.Length == 60
                    ? new ProfileTransferCaptureRulesEpisodeCorrespondence(r.U16(), r.U32(), r.I32(), r.U16(), r.I32(), r.I64(), r.I64(), r.Optional(), r.I32(), r.I64(), r.Byte(), (ProfileTransferDocumentRole)r.Byte(), r.I32(), (ProfileTransferCaptureJoin)r.Byte())
                    : new ProfileTransferCaptureHistoricalOccurrence(r.Locator(), (ProfileTransferCaptureAliasSpace)r.Byte(), r.Byte(), r.I64(), (ProfileTransferCaptureJoin)r.Byte()); break;
            case 14: value = new ProfileTransferCaptureProjectionObservation(r.U16(), r.Locator(), (ProfileTransferCaptureDisposition)r.Byte(), (ProfileTransferDocumentExcludedPresence)r.Byte()); break;
            case 15:
            {
                Need(InheritedSyntaxSchema(schemaVersion) is 5 or 6 or 7 or 8 or 9 or 10 or 11 or 12 or 13 or 14 or 15 or 16);
                var source = r.U16(); var group = r.U32(); var table = r.U16(); var known = r.U16();
                var page = r.I64(); var row = r.I64(); var rowId = r.Optional();
                var kind = (ProfileTransferCapturePeerKind)r.Byte(); var ordinal = r.I64();
                var id = r.Identity(); var incarnation = r.Identity(); var parent = r.Identity();
                value = new ProfileTransferCapturePeerMembershipWitness(source, group, table, known, page, row,
                    rowId, kind, ordinal, id, incarnation, parent.All(static c => c == '0') ? null : parent,
                    r.Flag(), r.I32()); break;
            }
            default: throw Invalid();
        }
        r.End(); Validate(value, schemaVersion); Need(BodyBytes(value) == body.Length); return value;
    }
    private static bool ZeroHash(string value) => value.All(static c => c == '0');
    private static void ImportedSoundLeaf(string? value)
    {
        Need(value is { Length: 51 } && value.StartsWith("tapal-imported-", StringComparison.Ordinal) &&
            value.EndsWith(".wav", StringComparison.Ordinal));
        foreach (var c in value!.AsSpan(15, 32)) Need(c is >= '0' and <= '9' or >= 'a' and <= 'f');
    }

    // Exact bounded scalar cursor; no decoder, JSON parser or hidden byte array.
    private ref struct Fields
    {
        private Span<byte> memory;
        private int position;
        internal Fields(Span<byte> memory) { this.memory = memory; position = 0; }
        private Span<byte> Take(int count) { Need(count >= 0 && count <= memory.Length - position); var result = memory.Slice(position, count); position += count; return result; }
        internal void End() => Need(position == memory.Length);
        internal void Byte(byte value) => Take(1)[0] = value;
        internal byte Byte() => Take(1)[0];
        internal void Flag(bool value) => Byte(value ? (byte)1 : (byte)0);
        internal bool Flag() { var value = Byte(); Need(value <= 1); return value == 1; }
        internal void U16(ushort value) => BinaryPrimitives.WriteUInt16LittleEndian(Take(2), value);
        internal ushort U16() => BinaryPrimitives.ReadUInt16LittleEndian(Take(2));
        internal void U32(uint value) => BinaryPrimitives.WriteUInt32LittleEndian(Take(4), value);
        internal uint U32() => BinaryPrimitives.ReadUInt32LittleEndian(Take(4));
        internal void I32(int value) => BinaryPrimitives.WriteInt32LittleEndian(Take(4), value);
        internal int I32() => BinaryPrimitives.ReadInt32LittleEndian(Take(4));
        internal void I64(long value) => BinaryPrimitives.WriteInt64LittleEndian(Take(8), value);
        internal long I64() => BinaryPrimitives.ReadInt64LittleEndian(Take(8));
        internal void Optional(long? value) { Flag(value is not null); I64(value ?? 0); }
        internal long? Optional() { var present = Flag(); var value = I64(); Need(present || value == 0); return present ? value : null; }
        internal void Locator(ProfileTransferCaptureLocator value)
        { U16(value.SourceId); Byte((byte)value.Carrier); U32(value.PayloadGroup); I64(value.RowOrNodeOrdinal); I32(value.FieldOrdinal); I32(value.ElementOrdinal); Byte((byte)value.Role); I32(value.SourceOccurrence); }
        internal ProfileTransferCaptureLocator Locator() => new(U16(), (ProfileTransferCaptureCarrier)Byte(), U32(), I64(), I32(), I32(), (ProfileTransferDocumentRole)Byte(), I32());
        private static int Digit(char value) => value <= '9' ? value - '0' : value - 'a' + 10;
        internal void Hex(string? value)
        {
            var destination = Take(32);
            if (value is null) { destination.Clear(); return; }
            for (var i = 0; i < 32; i++) destination[i] = (byte)((Digit(value[i * 2]) << 4) | Digit(value[i * 2 + 1]));
        }
        internal string Hex()
        {
            var bytes = Take(32);
            var state = (BinaryPrimitives.ReadUInt64LittleEndian(bytes), BinaryPrimitives.ReadUInt64LittleEndian(bytes[8..]), BinaryPrimitives.ReadUInt64LittleEndian(bytes[16..]), BinaryPrimitives.ReadUInt64LittleEndian(bytes[24..]));
            return string.Create(64, state, static (text, words) =>
            {
                const string digits = "0123456789abcdef";
                for (var i = 0; i < 32; i++)
                {
                    var word = (i / 8) switch { 0 => words.Item1, 1 => words.Item2, 2 => words.Item3, _ => words.Item4 };
                    var b = (byte)(word >> ((i % 8) * 8)); text[i * 2] = digits[b >> 4]; text[i * 2 + 1] = digits[b & 15];
                }
            });
        }
        internal void Identity(string? value)
        {
            var destination = Take(16);
            if (value is null) { destination.Clear(); return; }
            for (var i = 0; i < 16; i++) destination[i] = (byte)((Digit(value[2 * i]) << 4) | Digit(value[2 * i + 1]));
        }
        internal string Identity() => Convert.ToHexStringLower(Take(16));
        internal void Ascii(string value) { var bytes = Take(67); for (var i = 0; i < 67; i++) bytes[i] = (byte)value[i]; }
        internal void ImportedSoundLeaf(string value)
        { var bytes = Take(51); for (var i = 0; i < bytes.Length; i++) bytes[i] = (byte)value[i]; }
        internal string ImportedSoundLeaf()
        {
            var bytes = Take(51);
            Need(bytes[..15].SequenceEqual("tapal-imported-"u8) && bytes[47..].SequenceEqual(".wav"u8));
            for (var i = 15; i < 47; i++) Need(bytes[i] is >= (byte)'0' and <= (byte)'9' or >= (byte)'a' and <= (byte)'f');
            Span<char> text = stackalloc char[51];
            for (var i = 0; i < text.Length; i++) text[i] = (char)bytes[i];
            return new string(text); // Only the caller-admitted exact102B UTF16 result is retained.
        }
        internal string Ascii67(char prefix = 'a')
        {
            var bytes = Take(67); Need(bytes[0] == prefix && bytes[1] == '_' && bytes[66] == '_');
            // Reuse the bounded hex constructor without allocating UTF8 scratch.
            var inner = bytes.Slice(2, 64);
            for (var i = 0; i < 64; i++) Need(inner[i] is >= (byte)'0' and <= (byte)'9' or >= (byte)'a' and <= (byte)'f');
            // The immutable result is bounded67 characters. No raw source key.
            return string.Create(67, (Prefix: prefix, A: BinaryPrimitives.ReadUInt64LittleEndian(bytes[2..]), B: BinaryPrimitives.ReadUInt64LittleEndian(bytes[10..]), C: BinaryPrimitives.ReadUInt64LittleEndian(bytes[18..]), D: BinaryPrimitives.ReadUInt64LittleEndian(bytes[26..]), E: BinaryPrimitives.ReadUInt64LittleEndian(bytes[34..]), F: BinaryPrimitives.ReadUInt64LittleEndian(bytes[42..]), G: BinaryPrimitives.ReadUInt64LittleEndian(bytes[50..]), H: BinaryPrimitives.ReadUInt64LittleEndian(bytes[58..])), static (text, words) =>
            {
                text[0] = words.Prefix; text[1] = '_'; text[66] = '_';
                for (var i = 0; i < 64; i++)
                { var word = (i / 8) switch { 0 => words.A, 1 => words.B, 2 => words.C, 3 => words.D, 4 => words.E, 5 => words.F, 6 => words.G, _ => words.H }; text[i + 2] = (char)(byte)(word >> ((i % 8) * 8)); }
            });
        }
    }

    // State size depends only on the permitted256 actual source slots, never on
    // records/keys/aliases. Detailed joins are the caller's four-tape obligation.
    private sealed class State
    {
        internal ProfileTransferCaptureHeader Header { get; private set; }
        internal readonly byte[] Families = new byte[MaximumSources];
        internal readonly byte[] Outcomes = new byte[MaximumSources];
        internal readonly byte[] RootMasks = new byte[MaximumSources];
        internal readonly ushort[] NextTables = new ushort[MaximumSources];
        internal readonly long[] NamespaceCounts = new long[MaximumSources];
        internal readonly ushort[] NamespaceSources = new ushort[MaximumSources];
        internal readonly byte[] NamespaceKinds = new byte[MaximumSources];
        internal readonly long[] Counts = new long[15];
        internal long Encoded = HeaderBytes;
        private int phase, declarations, outcomes, namespaces;
        private uint groups;
        private ulong aliasKey;
        private long lastAlias;
        internal State(ProfileTransferCaptureHeader header) { Header = header with { }; }
        internal void BindReadHeader(ProfileTransferCaptureHeader header)
        { Need(declarations == 0 && groups == 0 && outcomes == 0 && phase == 0); Header = header with { }; }
        private void Source(ushort id) => Need(id < declarations && Families[id] != 0);
        private void Group(uint ordinal, bool allowNone = false) => Need((allowNone && ordinal == 0) || (ordinal != 0 && ordinal <= groups));
        private void Located(ProfileTransferCaptureLocator locator) { Source(locator.SourceId); Group(locator.PayloadGroup); }
        private void Alias(ProfileTransferCaptureAliasSpace space, ushort ns, long ordinal)
        {
            if (space is not (ProfileTransferCaptureAliasSpace.SqlAsset or ProfileTransferCaptureAliasSpace.DocumentAsset)) return;
            Need(ns > 0 && ns <= namespaces && NamespaceKinds[ns - 1] == (byte)space &&
                ordinal > 0 && ordinal <= NamespaceCounts[ns - 1]);
        }
        internal void Admit(ProfileTransferCaptureRecord value)
        {
            Validate(value, Header.SchemaVersion); var tag = Tag(value);
            var nextPhase = tag switch { 1 => 0, 3 or 4 or 5 or 6 => 1, 7 => 2, 8 or 9 => 3, 10 or 11 or 12 or 13 or 14 or 15 => 4, 2 => 5, _ => throw Invalid() };
            Need(nextPhase >= phase && phase != 6);
            if (tag != 1) Need(declarations == Header.DeclaredSourceCount);
            switch (value)
            {
                case ProfileTransferCaptureSourceDeclaration v:
                    Need(declarations < Header.DeclaredSourceCount && v.SourceId == declarations && v.ConfiguredRosterOrdinal == declarations);
                    Families[declarations++] = (byte)v.Family; break;
                case ProfileTransferCaptureSourceOutcome v:
                {
                    Source(v.SourceId); Need(v.SourceId == outcomes && Outcomes[v.SourceId] == 0); Group(v.HistoryPayloadGroup, true);
                    var family = (ProfileTransferCaptureSourceFamily)Families[v.SourceId];
                    Need(v.StateFamily == (family switch { ProfileTransferCaptureSourceFamily.MailSql or ProfileTransferCaptureSourceFamily.TaskSql => ProfileTransferCaptureStateFamily.LogicalSql, ProfileTransferCaptureSourceFamily.RulesSql => ProfileTransferCaptureStateFamily.RulesSql, _ => ProfileTransferCaptureStateFamily.NoOriginalReadEnum }));
                    if (family == ProfileTransferCaptureSourceFamily.MailSql)
                    {
                        if (v.ObservedCatalog is { } catalog) Need(catalog >= 94 && catalog <= (HasStopRetentionAndVcardOriginSyntax(Header.SchemaVersion)?StopRetentionAndVcardOriginFormat.SourceCatalog:HasSubscriptionCurrentActionsSyntax(Header.SchemaVersion)?MailSubscriptionCurrentActionsFormat.SourceCatalog:HasFrozenCleaningCohortSyntax(Header.SchemaVersion)?MailCleaningCohortStorageFormat.SourceCatalog:HasCleaningProtectionEvidenceSyntax(Header.SchemaVersion)?MimeCleaningProtectionEvidenceFormat.SourceCatalog:HasFutureRuleExecutionSyntax(Header.SchemaVersion)?119:HasMailFutureRoutingCatalogSyntax(Header.SchemaVersion) ? 118 : HasMailSubscriptionUserMarkCatalogSyntax(Header.SchemaVersion) ? 117 : HasMailSubscriptionCatalogSyntax(Header.SchemaVersion) ? 116 : Header.SchemaVersion == 88 ? 115 : HasGraphClaimInstancesCatalogSyntax(Header.SchemaVersion) ? 114 : HasSpecialFolderPolicyCatalogSyntax(Header.SchemaVersion) ? 113 : HasReplyWatchCatalogSyntax(Header.SchemaVersion) ? 112 : HasHistoricalHeadersCatalogSyntax(Header.SchemaVersion) ? 111 : HasFilesSearchCatalogSyntax(Header.SchemaVersion) ? 110 : InheritedSyntaxSchema(Header.SchemaVersion) is 14 or 15 or 16 ? 109 : InheritedSyntaxSchema(Header.SchemaVersion) is 11 or 12 or 13 ? 108 : Header.SchemaVersion == 10 ? 107 : Header.SchemaVersion == 9 ? 106 : Header.SchemaVersion == 8 ? 105 : Header.SchemaVersion == 7 ? 104 : Header.SchemaVersion == 6 ? 103 : Header.SchemaVersion == 5 ? 102 : 101));
                        Need(v.ObservedUserVersion is null);
                        if (v.OriginalReadState == (byte)ProfileLogicalSqlReadState.Complete) Need(v.ObservedCatalog is not null && v.ObservedTextEncoding is not null && v.ObservedSchemaSha256 is not null);
                    }
                    else if (family == ProfileTransferCaptureSourceFamily.TaskSql)
                    {
                        Need(v.ObservedCatalog is null && v.ObservedSchemaSha256 is null && v.ObservedJournalHead is null);
                        if (v.OriginalReadState == (byte)ProfileLogicalSqlReadState.Complete) Need(v.ObservedUserVersion is not null && v.ObservedTextEncoding is not null);
                    }
                    else if (family == ProfileTransferCaptureSourceFamily.RulesSql && v.ObservedCatalog is { } format) Need(format is >= 1 and <= 3 || HasMailFutureRoutingCatalogSyntax(Header.SchemaVersion) && format == 5);
                    Outcomes[v.SourceId] = 1; outcomes++; break;
                }
                case ProfileTransferCapturePayloadDeclaration v:
                    Source(v.SourceId); Need(v.GroupOrdinal == checked(groups + 1)); groups++; break;
                case ProfileTransferCaptureTableObservation v:
                    Source(v.SourceId); Need(Families[v.SourceId] == (byte)ProfileTransferCaptureSourceFamily.MailSql && v.SourceTableOrdinal == NextTables[v.SourceId]);
                    Group(v.PayloadGroup, v.DeliveredRows == 0); NextTables[v.SourceId]++; break;
                case ProfileTransferCaptureDocumentFact v:
                    Source(v.SourceId); Need(Families[v.SourceId] == (byte)ProfileTransferCaptureSourceFamily.Document && v.FactOrdinal == Counts[4]); Group(v.PayloadGroup, true); break;
                case ProfileTransferCaptureRootObservation v:
                {
                    Source(v.SourceId); var bit = (byte)(1 << ((byte)v.Root - 1)); Need((RootMasks[v.SourceId] & bit) == 0);
                    var expected = v.Root switch { ProfileTransferCaptureRoot.ManagedBlob => ProfileTransferCaptureSourceFamily.ManagedBlob, ProfileTransferCaptureRoot.Photo => ProfileTransferCaptureSourceFamily.Photo, ProfileTransferCaptureRoot.Sound => ProfileTransferCaptureSourceFamily.Sound, ProfileTransferCaptureRoot.Recovery => ProfileTransferCaptureSourceFamily.Recovery, ProfileTransferCaptureRoot.MailOutcomeHistory => ProfileTransferCaptureSourceFamily.MailOutcomeHistory, _ => ProfileTransferCaptureSourceFamily.Document };
                    Need(Families[v.SourceId] == (byte)expected); RootMasks[v.SourceId] |= bit; break;
                }
                case ProfileTransferCaptureSqlNamespace v:
                    Source(v.SourceId); Need(Families[v.SourceId] == (byte)ProfileTransferCaptureSourceFamily.MailSql && v.NamespaceOrdinal == namespaces + 1 && namespaces < MaximumSources);
                    NamespaceCounts[namespaces] = v.ActualAliasGroupCount; NamespaceSources[namespaces] = v.SourceId;
                    NamespaceKinds[namespaces++] = (byte)ProfileTransferCaptureAliasSpace.SqlAsset; break;
                case ProfileTransferCaptureDocumentAssetNamespace v:
                    Source(v.SourceId); Need(HasDocumentNamespaceSyntax(Header.SchemaVersion) && Families[v.SourceId] == (byte)ProfileTransferCaptureSourceFamily.Document &&
                        v.NamespaceOrdinal == namespaces + 1 && namespaces < MaximumSources);
                    NamespaceCounts[namespaces] = v.ActualAliasGroupCount; NamespaceSources[namespaces] = v.SourceId;
                    NamespaceKinds[namespaces++] = (byte)ProfileTransferCaptureAliasSpace.DocumentAsset; break;
                case ProfileTransferCaptureTarget v:
                    Need(v.TargetOrdinal == Counts[7]);
                    if (v is ProfileTransferCapturePackTarget pack) Group(pack.PayloadGroup);
                    if (v is ProfileTransferCaptureSoundTarget sound) Group(sound.PayloadGroup);
                    if (v is ProfileTransferCaptureRulesEpisodeTarget rules) Group(rules.PayloadGroup); break;
                case ProfileTransferCaptureAliasDefinition v:
                {
                    Need(v.TargetOrdinal < Counts[7]); Alias(v.AliasSpace, v.NamespaceOrdinal, v.CanonicalPositiveOrdinal);
                    var key = ((ulong)(byte)v.AliasSpace << 24) | ((ulong)v.RelationKind << 16) | v.NamespaceOrdinal;
                    Need(key > aliasKey || (key == aliasKey && v.CanonicalPositiveOrdinal > lastAlias)); aliasKey = key; lastAlias = v.CanonicalPositiveOrdinal; break;
                }
                case ProfileTransferCaptureAssetOccurrence v:
                    Need(v.OccurrenceOrdinal == Counts[9]); Located(v.Locator); Alias(v.AliasSpace, v.NamespaceOrdinal, v.AliasOrdinal);
                    if (v.AliasSpace is ProfileTransferCaptureAliasSpace.SqlAsset or ProfileTransferCaptureAliasSpace.DocumentAsset)
                        Need(NamespaceSources[v.NamespaceOrdinal - 1] == v.Locator.SourceId);
                    if (v.AliasSpace == ProfileTransferCaptureAliasSpace.DocumentAsset)
                        Need(v.Locator.Carrier == ProfileTransferCaptureCarrier.Document); break;
                case ProfileTransferCaptureParentEdge v: Located(v.Child); Located(v.Parent); Need(Counts[10] < MaximumEdges); break;
                case ProfileTransferCaptureParentObservation v: Located(v.Locator); break;
                case ProfileTransferCaptureHistoricalOccurrence v:
                    Located(v.Locator);
                    if (HasFrozenCleaningCohortSyntax(Header.SchemaVersion) && v.AliasSpace == ProfileTransferCaptureAliasSpace.DocumentHistory &&
                        v.Locator.Carrier == ProfileTransferCaptureCarrier.Sql)
                        Need(Families[v.Locator.SourceId] == (byte)ProfileTransferCaptureSourceFamily.MailSql);
                    break;
                case ProfileTransferCaptureRulesEpisodeCorrespondence v:
                    Source(v.MailSourceId); Group(v.RulesPayloadGroup);
                    Need(Families[v.MailSourceId] == (byte)ProfileTransferCaptureSourceFamily.MailSql && v.TargetOrdinal < Counts[7]); break;
                case ProfileTransferCaptureProjectionObservation v: Located(v.Locator); break;
                case ProfileTransferCapturePeerMembershipWitness v:
                    Source(v.SourceId); Group(v.PayloadGroup);
                    Need(Families[v.SourceId] == (byte)ProfileTransferCaptureSourceFamily.MailSql &&
                        v.WitnessOrdinal == Counts[14]); break;
                default: throw Invalid();
            }
            phase = nextPhase; Counts[tag - 1] = checked(Counts[tag - 1] + 1); Encoded = Add(Encoded, checked(9 + BodyBytes(value)));
        }
        internal ProfileTransferCaptureSummary Finish()
        {
            Need(phase != 6 && declarations == Header.DeclaredSourceCount && outcomes == declarations);
            var length = Add(Encoded, MeasureTerminal(Header.SchemaVersion)); var total = 0L;
            for (var i = 0; i < (InheritedSyntaxSchema(Header.SchemaVersion) is 5 or 6 or 7 or 8 or 9 or 10 or 11 or 12 or 13 or 14 or 15 or 16 ? 15 : 14); i++) total = checked(total + Counts[i]);
            phase = 6; Encoded = length;
            return new(Header, new(Counts[0], Counts[1], Counts[2], Counts[3], Counts[4], Counts[5], Counts[6], Counts[7], Counts[8], Counts[9], Counts[10], Counts[11], Counts[12], Counts[13]) { PeerMembershipWitnesses = Counts[14] }, total, length);
        }
        internal void Clear()
        { Array.Clear(Families); Array.Clear(Outcomes); Array.Clear(RootMasks); Array.Clear(NextTables); Array.Clear(NamespaceCounts); Array.Clear(NamespaceSources); Array.Clear(NamespaceKinds); Array.Clear(Counts); }
    }

    public static Measurer CreateMeasurer(ProfileTransferCaptureHeader header) { Header(header); return new(header); }
    // Counting is performed over the same actual retained immutable records/tapes
    // later written. This result is a byte count, not reservation or permission.
    public sealed class Measurer
    {
        private readonly object gate = new();
        private readonly State state;
        private Exception? first;
        private ProfileTransferCaptureSummary? summary;
        internal Measurer(ProfileTransferCaptureHeader header) { state = new(header); }
        public void AddRecord(ProfileTransferCaptureRecord value)
        {
            lock (gate)
            {
                if (first is not null || summary is not null) throw Invalid();
                try { ArgumentNullException.ThrowIfNull(value); state.Admit(value); }
                catch (Exception error) { first ??= error; throw; }
            }
        }
        public ProfileTransferCaptureSummary Finish()
        {
            lock (gate)
            {
                if (first is not null) throw Invalid(); if (summary is not null) return summary;
                try { return summary = state.Finish(); }
                catch (Exception error) { first ??= error; throw; }
            }
        }
    }
    // One closed framing authority shared by the original writer, reader and manifest admission.
    public static ReadOnlySpan<byte> HeaderMagicForSchema(int schema)
    {
        Schema(schema);
        return schema switch
        {
            1 => "TPCA0001"u8,
            2 => "TPCA0002"u8,
            3 => "TPCA0003"u8,
            4 => "TPCA0004"u8,
            5 => "TPCA0005"u8,
            6 => "TPCA0006"u8,
            7 => "TPCA0007"u8,
            8 => "TPCA0008"u8,
            9 => "TPCA0009"u8,
            10 => "TPCA0010"u8,
            11 => "TPCA0011"u8,
            12 => "TPCA0012"u8,
            13 => "TPCA0013"u8,
            14 => "TPCA0014"u8,
            15 => "TPCA0015"u8,
            16 => "TPCA0016"u8,
            17 => "TPCA0017"u8,
            18 => "TPCA0018"u8,
            19 => "TPCA0019"u8,
            20 => "TPCA0020"u8,
            21 => "TPCA0021"u8,
            22 => "TPCA0022"u8,
            23 => "TPCA0023"u8,
            24 => "TPCA0024"u8,
            25 => "TPCA0025"u8,
            26 => "TPCA0026"u8,
            27 => "TPCA0027"u8,
            28 => "TPCA0028"u8,
            29 => "TPCA0029"u8,
            30 => "TPCA0030"u8,
            31 => "TPCA0031"u8,
            32 => "TPCA0032"u8,
            33 => "TPCA0033"u8,
            34 => "TPCA0034"u8,
            35 => "TPCA0035"u8,
            36 => "TPCA0036"u8,
            37 => "TPCA0037"u8,
            38 => "TPCA0038"u8,
            39 => "TPCA0039"u8,
            40 => "TPCA0040"u8,
            41 => "TPCA0041"u8,
            42 => "TPCA0042"u8,
            43 => "TPCA0043"u8,
            44 => "TPCA0044"u8,
            45 => "TPCA0045"u8,
            46 => "TPCA0046"u8,
            47 => "TPCA0047"u8,
            48 => "TPCA0048"u8,
            49 => "TPCA0049"u8,
            50 => "TPCA0050"u8,
            51 => "TPCA0051"u8,
            52 => "TPCA0052"u8,
            53 => "TPCA0053"u8,
            54 => "TPCA0054"u8,
            55 => "TPCA0055"u8,
            56 => "TPCA0056"u8,
            57 => "TPCA0057"u8,
            58 => "TPCA0058"u8,
            59 => "TPCA0059"u8,
            60 => "TPCA0060"u8,
            61 => "TPCA0061"u8,
            62 => "TPCA0062"u8,
            63 => "TPCA0063"u8,
            64 => "TPCA0064"u8,
            65 => "TPCA0065"u8,
            66 => "TPCA0066"u8,
            67 => "TPCA0067"u8,
            68 => "TPCA0068"u8,
            69 => "TPCA0069"u8,
            70 => "TPCA0070"u8,
            71 => "TPCA0071"u8,
            72 => "TPCA0072"u8,
            73 => "TPCA0073"u8,
            74 => "TPCA0074"u8,
            75 => "TPCA0075"u8,
            76 => "TPCA0076"u8,
            77 => "TPCA0077"u8,
            78 => "TPCA0078"u8,
            79 => "TPCA0079"u8,
            80 => "TPCA0080"u8,
            81 => "TPCA0081"u8,
            82 => "TPCA0082"u8,
            83 => "TPCA0083"u8,
            84 => "TPCA0084"u8,
            85 => "TPCA0085"u8,
            86 => "TPCA0086"u8,
            87 => "TPCA0087"u8,
            88 => "TPCA0088"u8,
            89 => "TPCA0089"u8,
            90 => "TPCA0090"u8,
            91 => "TPCA0091"u8,
            92 => "TPCA0092"u8,
            93 => "TPCA0093"u8,
            94 => "TPCA0094"u8,
            95 => "TPCA0095"u8,
            96 => "TPCA0096"u8,
            97 => "TPCA0097"u8,
            98 => "TPCA0098"u8,
            99 => "TPCA0099"u8,
            100 => "TPCA0100"u8,
            101=>"TPCA0101"u8,102=>"TPCA0102"u8,103=>"TPCA0103"u8,
            MimeCleaningProtectionEvidenceFormat.Capture=>"TPCA0104"u8,
            MimeCleaningProtectionEvidenceFormat.CaptureMailHistory=>"TPCA0105"u8,
            MimeCleaningProtectionEvidenceFormat.CaptureMailBodyHistory=>"TPCA0106"u8,
            MailCleaningCohortStorageFormat.Capture=>"TPCA0107"u8,
            MailCleaningCohortStorageFormat.CaptureMailHistory=>"TPCA0108"u8,
            MailCleaningCohortStorageFormat.CaptureMailBodyHistory=>"TPCA0109"u8,
            MailSubscriptionCurrentActionsFormat.Capture=>"TPCA0110"u8,
            MailSubscriptionCurrentActionsFormat.CaptureMailHistory=>"TPCA0111"u8,
            MailSubscriptionCurrentActionsFormat.CaptureMailBodyHistory=>"TPCA0112"u8,
            StopRetentionAndVcardOriginFormat.Capture=>"TPCA0113"u8,
            StopRetentionAndVcardOriginFormat.CaptureMailHistory=>"TPCA0114"u8,
            StopRetentionAndVcardOriginFormat.CaptureMailBodyHistory=>"TPCA0115"u8,
            _ => throw Invalid()
        };
    }
    private static void EncodeHeader(ProfileTransferCaptureHeader header, Span<byte> memory)
    {
        HeaderMagicForSchema(header.SchemaVersion).CopyTo(memory);
        var w = new Fields(memory.Slice(8, HeaderBytes - 8)); w.I32(header.SchemaVersion); w.I64(header.ObservedCaptureUnixMilliseconds); w.I32(header.DeclaredSourceCount); w.End();
    }
    private static ProfileTransferCaptureHeader DecodeHeader(Span<byte> memory)
    {
        Need(memory.Length == HeaderBytes); var r = new Fields(memory[8..]); var schema = r.I32(); Schema(schema);
        Need(memory[..8].SequenceEqual(HeaderMagicForSchema(schema)));
        var header = new ProfileTransferCaptureHeader(r.I64(), r.I32()) { SchemaVersion = schema }; r.End(); Header(header); return header;
    }
    private static void EncodeTerminal(State state, ProfileTransferCaptureSummary summary, Span<byte> memory)
    {
        var length = MeasureTerminal(state.Header.SchemaVersion);
        var w = new Fields(memory[..length]); w.Byte(255); w.I64(length - 9);
        for (var i = 0; i < (InheritedSyntaxSchema(state.Header.SchemaVersion) is 5 or 6 or 7 or 8 or 9 or 10 or 11 or 12 or 13 or 14 or 15 or 16 ? 15 : 14); i++) w.I64(state.Counts[i]);
        w.I32(summary.Header.DeclaredSourceCount); w.I64(summary.TotalRecords); w.I64(summary.CompleteEncodedLength); w.End();
    }
    private static void CheckTerminal(State state, ProfileTransferCaptureSummary summary, Span<byte> body)
    {
        Need(body.Length == MeasureTerminal(state.Header.SchemaVersion) - 9); var r = new Fields(body);
        for (var i = 0; i < (InheritedSyntaxSchema(state.Header.SchemaVersion) is 5 or 6 or 7 or 8 or 9 or 10 or 11 or 12 or 13 or 14 or 15 or 16 ? 15 : 14); i++) Need(r.I64() == state.Counts[i]);
        Need(r.I32() == summary.Header.DeclaredSourceCount && r.I64() == summary.TotalRecords && r.I64() == summary.CompleteEncodedLength); r.End();
    }
    private static int ReadBodyLength(byte tag, Span<byte> control, int schemaVersion)
    {
        var length = BinaryPrimitives.ReadInt64LittleEndian(control.Slice(1, 8));
        var expected = tag switch { 1 => 8, 2 => 77, 3 => 65, 4 => 134, 5 => 81, 6 => 78, 7 => 79, 8 => -1, 9 => 20, 10 => 51, 11 => 58, 12 => 76, 13 => 39, 14 => 32, 15 when InheritedSyntaxSchema(schemaVersion) is 5 or 6 or 7 or 8 or 9 or 10 or 11 or 12 or 13 or 14 or 15 or 16 => 97, 255 => MeasureTerminal(schemaVersion) - 9, _ => throw Invalid() };
        Need(tag == 8 ? length is 11 or 94 or 132 :
            tag == 9 && HasImportedSoundLeafSyntax(schemaVersion) ? length is 20 or 75 :
            tag == 13 && HasRulesEpisodeSyntax(schemaVersion) ? length is 39 or 60 : length == expected);
        return checked((int)length);
    }

    public static Writer CreateWriter(ProfileTransferCaptureHeader header, Memory<byte> callerOwnedControl,
        IProfileTransferCaptureArchiveCopiedSink actualPreheldCopiedBridge)
    {
        Header(header); Need(callerOwnedControl.Length is ControlBytes or MaximumControlBytes && callerOwnedControl.Length >= RequiredControlBytes(header.SchemaVersion)); ArgumentNullException.ThrowIfNull(actualPreheldCopiedBridge);
        return new(header, callerOwnedControl, actualPreheldCopiedBridge);
    }
    public static Reader CreateReader(Memory<byte> callerOwnedControl, IProfileTransferCaptureArchiveCopiedSource actualPreheldCopiedBridge)
    {
        Need(callerOwnedControl.Length is ControlBytes or MaximumControlBytes); ArgumentNullException.ThrowIfNull(actualPreheldCopiedBridge);
        return new(callerOwnedControl, actualPreheldCopiedBridge);
    }
    // Session close is B-only: historical raw body A remains separately retained.
    // The exact actual command, copied bridge and close Task remain strongly held
    // on failure. Successful serial commands may be replaced only after their
    // actual Task tail (including linked-frame restoration) settled successfully.
    public abstract class Session : IAsyncDisposable
    {
        private sealed record Frame(Session Owner, Frame? Parent);
        private static readonly AsyncLocal<Frame?> Current = new();
        private readonly object gate = new();
        private Task? actualCommand, actualCallback, actualBridgeClose, close;
        private bool closing;
        private Exception? bodyFailure, retirementFailure;
        private protected readonly Memory<byte> Control;
        private protected Session(Memory<byte> control) { Control = control; }
        public Exception? BodyFailure { get { lock (gate) return bodyFailure; } }
        public Exception? RetirementFailure { get { lock (gate) return retirementFailure; } }
        private protected abstract Task JoinCopiedBridgeAsync();
        private protected abstract void ClearState();
        private void RequireNotCurrent()
        { for (var frame = Current.Value; frame is not null; frame = frame.Parent) if (ReferenceEquals(frame.Owner, this)) throw new InvalidOperationException("A capture codec cannot close or reenter from its actual command/callback."); }
        private protected Task<T> RunAsync<T>(Func<Task<T>> body, CancellationToken token)
        {
            RequireNotCurrent(); TaskCompletionSource start; Task<T> task;
            lock (gate)
            {
                token.ThrowIfCancellationRequested(); Need(!closing && bodyFailure is null && retirementFailure is null && (actualCommand is null || actualCommand.IsCompletedSuccessfully));
                start = new(TaskCreationOptions.RunContinuationsAsynchronously); task = RunActualAsync(start.Task, body); actualCommand = task;
            }
            start.TrySetResult(); return task;
        }
        private async Task<T> RunActualAsync<T>(Task start, Func<Task<T>> body)
        {
            await start.ConfigureAwait(false); var previous = Current.Value; Current.Value = new(this, previous);
            try { return await body().ConfigureAwait(false); }
            catch (Exception error) { lock (gate) bodyFailure ??= error; throw; }
            finally { Current.Value = previous; }
        }
        private protected async Task AwaitCopiedAsync(Task actual)
        {
            ArgumentNullException.ThrowIfNull(actual); lock (gate) actualCallback = actual;
            await actual.ConfigureAwait(false);
        }
        private protected async Task<int> AwaitCopiedAsync(Task<int> actual)
        {
            ArgumentNullException.ThrowIfNull(actual); lock (gate) actualCallback = actual;
            return await actual.ConfigureAwait(false);
        }
        public ValueTask DisposeAsync()
        {
            RequireNotCurrent(); TaskCompletionSource start; Task actual;
            lock (gate)
            {
                if (close is not null) return new(close);
                closing = true; start = new(TaskCreationOptions.RunContinuationsAsynchronously);
                actual = CloseActualAsync(start.Task, actualCommand); close = actual;
            }
            start.TrySetResult(); return new(actual);
        }
        private async Task CloseActualAsync(Task start, Task? command)
        {
            await start.ConfigureAwait(false); var previous = Current.Value; Current.Value = new(this, previous);
            try
            {
                if (command is not null) try { await command.ConfigureAwait(false); } catch (Exception error) { lock (gate) bodyFailure ??= error; }
                // Do not zero on an uncertain callback/native lower close. The
                // bridge owns its actual copied producer/borrow prerequisites.
                actualBridgeClose ??= JoinCopiedBridgeAsync(); ArgumentNullException.ThrowIfNull(actualBridgeClose);
                await actualBridgeClose.ConfigureAwait(false);
                // The callback itself is joined independently after bridge close;
                // a historical callback A is not reclassified as physical B.
                if (actualCallback is { } callback) try { await callback.ConfigureAwait(false); } catch (Exception error) { lock (gate) bodyFailure ??= error; }
                CryptographicOperations.ZeroMemory(Control.Span); ClearState();
            }
            catch (Exception error) { lock (gate) retirementFailure ??= error; throw; }
            finally { Current.Value = previous; }
        }
    }
    public sealed class Writer : Session
    {
        private readonly State state;
        private readonly IProfileTransferCaptureArchiveCopiedSink bridge;
        private bool headerWritten, ended;
        public ProfileTransferCaptureSummary? KnownSummary { get; private set; }
        internal Writer(ProfileTransferCaptureHeader header, Memory<byte> control, IProfileTransferCaptureArchiveCopiedSink bridge) : base(control)
        { state = new(header); this.bridge = bridge; }
        private protected override Task JoinCopiedBridgeAsync() => bridge.JoinBorrowedMemoryAsync();
        private protected override void ClearState() => state.Clear();
        public Task WriteHeaderAsync(CancellationToken token) => RunAsync(async () =>
        {
            Need(!headerWritten && !ended); EncodeHeader(state.Header, Control.Span);
            token.ThrowIfCancellationRequested(); await AwaitCopiedAsync(bridge.WriteCopiedAsync(Control[..HeaderBytes], token)).ConfigureAwait(false);
            headerWritten = true; return true;
        }, token);
        public Task WriteRecordAsync(ProfileTransferCaptureRecord record, CancellationToken token) => RunAsync(async () =>
        {
            Need(headerWritten && !ended); ArgumentNullException.ThrowIfNull(record);
            // All admitted record members are sealed immutable scalars/strings;
            // bytes measured and written come from this one fixed snapshot.
            var bytes = Encode(record, Control.Span, state.Header.SchemaVersion); state.Admit(record);
            token.ThrowIfCancellationRequested(); await AwaitCopiedAsync(bridge.WriteCopiedAsync(Control[..bytes], token)).ConfigureAwait(false); return true;
        }, token);
        public Task<ProfileTransferCaptureSummary> WriteTerminalAsync(CancellationToken token) => RunAsync(async () =>
        {
            Need(headerWritten && !ended); var summary = state.Finish(); EncodeTerminal(state, summary, Control.Span);
            token.ThrowIfCancellationRequested(); await AwaitCopiedAsync(bridge.WriteCopiedAsync(Control[..MeasureTerminal(state.Header.SchemaVersion)], token)).ConfigureAwait(false);
            // Store actual produced data before any later physical close/diagnostic.
            KnownSummary = summary; ended = true; return summary;
        }, token);
    }
    public sealed class Reader : Session
    {
        private readonly IProfileTransferCaptureArchiveCopiedSource bridge;
        private readonly State state = new(new(0, 0));
        private bool headerRead, ended;
        public ProfileTransferCaptureSummary? KnownSummary { get; private set; }
        internal Reader(Memory<byte> control, IProfileTransferCaptureArchiveCopiedSource bridge) : base(control) { this.bridge = bridge; }
        private protected override Task JoinCopiedBridgeAsync() => bridge.JoinBorrowedMemoryAsync();
        private protected override void ClearState() => state.Clear();
        private async Task ExactAsync(Memory<byte> destination, CancellationToken token)
        {
            var offset = 0;
            while (offset < destination.Length)
            {
                token.ThrowIfCancellationRequested(); var n = await AwaitCopiedAsync(bridge.ReadCopiedAsync(destination[offset..], token)).ConfigureAwait(false);
                Need(n > 0 && n <= destination.Length - offset); offset += n;
            }
        }
        public Task<ProfileTransferCaptureHeader> ReadHeaderAsync(CancellationToken token) => RunAsync(async () =>
        {
            Need(!headerRead && !ended); await ExactAsync(Control[..HeaderBytes], token).ConfigureAwait(false);
            var header = DecodeHeader(Control.Span[..HeaderBytes]); Need(Control.Length >= RequiredControlBytes(header.SchemaVersion)); state.BindReadHeader(header); headerRead = true; return header;
        }, token);
        public Task<ProfileTransferCaptureRecord?> ReadNextAsync(CancellationToken token) => RunAsync<ProfileTransferCaptureRecord?>(async () =>
        {
            Need(headerRead && !ended); var actualState = state;
            await ExactAsync(Control[..9], token).ConfigureAwait(false); var tag = Control.Span[0]; var length = ReadBodyLength(tag, Control.Span, actualState.Header.SchemaVersion);
            await ExactAsync(Control.Slice(9, length), token).ConfigureAwait(false);
            if (tag == 255)
            {
                var summary = actualState.Finish(); CheckTerminal(actualState, summary, Control.Span.Slice(9, length));
                token.ThrowIfCancellationRequested(); var eof = await AwaitCopiedAsync(bridge.ReadCopiedAsync(Control[..1], token)).ConfigureAwait(false);
                Need(eof == 0); KnownSummary = summary; ended = true; return null;
            }
            var record = Decode(tag, Control.Span.Slice(9, length), actualState.Header.SchemaVersion); actualState.Admit(record); return record;
        }, token);
    }
}
