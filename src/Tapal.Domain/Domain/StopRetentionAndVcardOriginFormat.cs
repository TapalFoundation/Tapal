// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Tapal.Core.Contracts;

namespace Tapal.Core.Domain;

/// <summary>Closed SQL123 constants and column views for provider fetch WITHOUT ROWID
/// custody, Stop removal tombstones/capacity, and local vCard origin witnesses.
/// Static catalog values never grant source capture, removal, or restore authority.</summary>
public static class StopRetentionAndVcardOriginFormat
{
    public const int SourceCatalog = 123;
    public const string MigrationId = "0123_stop_retention_and_vcard_origin_custody";

    public const string VcardOriginWitnessesTable = "local_import_vcard_origin_witnesses";
    public const string StopRemovalAdmissionsTable = "provider_content_stop_removal_admissions";
    public const string StopRemovalTombstonesTable = "provider_content_stop_removal_tombstones";
    public const string StopRemovalTombstonesAccountIndex = "ix_provider_stop_removal_tombstones_account";

    public const int KnownTableCount = 138, SelectedTableCount = 137;
    public const int SelectedSchemaObjectCount = MailSubscriptionCurrentActionsTransferFormat.SelectedSchemaObjectCount;

    public const ushort VcardOriginWitnessesKnownTableId = 135,
        StopRemovalAdmissionsKnownTableId = 136,
        StopRemovalTombstonesKnownTableId = 137;
    public const int VcardOriginWitnessesSelectedOrdinal = 134,
        StopRemovalAdmissionsSelectedOrdinal = 135,
        StopRemovalTombstonesSelectedOrdinal = 136;

    public const int Capture = 113, CaptureMailHistory = 114, CaptureMailBodyHistory = 115;
    public const int RulesSource = 7, RulesArchive = 7, SqlTable = 14, QueuedSql = 14,
        LogicalSection = 9, PhotoScope = 15;

    public const int RestoreSqlCharacters = 14335, MigrationSqlCharacters = 61911;
    public const string MigrationFingerprint = "193c0c39e7c413a559592f6b3563c8d460eab2ca889506292415a23e5f883fe0";

    public const string ProviderContentFetchTicketsFingerprint = "3445d20f9bd3d349a8a66a7b7bfee8f06cde27c69762b9c299da6462c9b7e6b9";
    public const string LocalImportVcardOriginWitnessesFingerprint = "5b8cabfb57ed16017b81282bd67bb152f256438245c9d6ee91fcb6abcda063f9";
    public const string ProviderContentStopRemovalAdmissionsFingerprint = "0b5db1ab7913daee6616def7790fa989b16f35c31d9d74561b533a93981138e7";
    public const string ProviderContentStopRemovalTombstonesFingerprint = "711a81272eb5f212e93db5544e8d160c1ce7618969eadc19e3cd415d6f37e00d";
    public const string IxProviderStopRemovalTombstonesAccountFingerprint = "773570e5aed1e876d1820f998056c70baebfa075afc73a5ee7d9a7c4677128e2";

    public const string RestoreImportItemsV10Fingerprint = "0bc68751aeebd70784cada2284f9fbc38f88d9316136abc04a43648ac49dc939";
    public const string RestoreImportQuarantineItemsV10Fingerprint = "033b0a6df02ad348fc909aa345ba976c4b853cff522496f03a204121ef8021a6";
    public const string RestoreImportItemObservationsV10Fingerprint = "e872f02870b1d9d44d02ebb10aa8260a4f9bfb449a63091440b48170be6ac32c";
    public const string RestoreImportTypedIdentityMapsV10Fingerprint = "4ad60836b5b089c18461d8b421dc98dbff86d90af4c0682511460f48558e1e2c";

    public const string LocalImportVcardOriginInsertFingerprint = "e77529f3b92fe41380103e2133a900c8fcdd7c645b73147fe8a59735a4b4975d";
    public const string LocalImportVcardOriginNoUpdateFingerprint = "19ea450f4814fdf7b2b8f1aa99c92ae3ac03fd4ab810369d19a89fe501bbaf88";
    public const string LocalImportVcardOriginNoDeleteFingerprint = "d86431747789581ac1f9dfb03c9a4230f91a1b3c170a40b8bdb68f0b7ad2988c";
    public const string RestoredAccountReservationAdmitFingerprint = "9c9bc2fcf245bf7cb3bdb8d7f3af84cc4fc3e2522fb462fd2f90b97fb929ae82";

    public const string ProviderStopRemovalTombstoneInsertFingerprint = "f4994064ad2c620618b8ca5e5d54d5b9b92d729bbd7b2aac29b807706c7b19ac";
    public const string ProviderStopRemovalTombstoneNoUpdateFingerprint = "89906517182f410f6c158769ca5a450ab1b41a9492f30d49a1dd544c326bffa0";
    public const string ProviderStopRemovalTombstoneNoDeleteFingerprint = "58c46f59646fb9dcabb96be440570f6e4d2e2f2a756d98c7f55b970400a7885a";
    public const string ProviderStopRemovalTombstoneOpIdFenceFingerprint = "8275219f315ceb8a91d593c1f3f52d3f4afb2867e058a5207d9ef333a0a67787";
    public const string ProviderStopRemovalAdmissionInsertFingerprint = "a7463f32167c31f09239e4d52f414608615f159a8f05053d0c22e4a7f0444bd5";
    public const string ProviderStopRemovalAdmissionConsumeFingerprint = "f97d6f981c67f6d36dd53af5476ad8614495142d7d1e67816b242fb9d0267031";
    public const string ProviderStopRemovalAdmissionNoUpdateFingerprint = "0fe6aa66e689229ce13105654bcdb27b19880cfc6b1f2b0c542eeaef51af5706";
    public const string ProviderStopRetiredCapacityGuardFingerprint = "afc662a9ce1346859bac94ad56f37dc61ab2313e2962798d0a989843ca4d23d2";
    public const string ProviderStopTicketRetirementDeleteFingerprint = "31cf2a878dbf90c514d45ab9e2c092f09f6a59c3280ee13f3e008ee1bc837f77";
    public const string ProviderStopOperationRetirementDeleteFingerprint = "f5b1c25371610b2ca5c418f09b27ac9744d74b551623b02a1445cac42b00603e";
    public const string ProviderStopRetiredOperationRemovalDeleteFingerprint = "896e4f7c5a9a7d969361944766a6fce65a2d6303ed558e099c7e52ad0a2ef1e4";
    public const string ProviderStopRetiredTokenRemovalDeleteFingerprint = "f19336c5caa877d1e4dc15438d4f9abe028527965429c05e575684acce362ef2";

    public static bool IsSourceCatalog(int? value) => value == SourceCatalog;
    public static bool IsCapture(int? value) => value is Capture or CaptureMailHistory or CaptureMailBodyHistory;
    public static int InheritedCapture(int value) => value switch
    {
        Capture => 14,
        CaptureMailHistory => 15,
        CaptureMailBodyHistory => 16,
        _ => throw new InvalidDataException("Unknown 0123 capture context.")
    };

    public static IReadOnlyList<ProfileLogicalSqlColumn> VcardOriginWitnessColumns { get; } = Array.AsReadOnly<ProfileLogicalSqlColumn>([
        new("run_fingerprint", "text", 1, (ProfileLogicalSqlReferenceKind)5, "local_import_owned_items"),
        new("item_kind", "text", 2, (ProfileLogicalSqlReferenceKind)5, "local_import_owned_items"),
        new("local_id", "text", 3, (ProfileLogicalSqlReferenceKind)5, "local_import_owned_items"),
        new("content_fingerprint", "text", 0, ProfileLogicalSqlReferenceKind.SerializedOrInlineCarrier, null),
        new("contact_creation_token", "text", 0, ProfileLogicalSqlReferenceKind.SerializedOrInlineCarrier, null),
        new("recorded_at_utc", "text", 0, ProfileLogicalSqlReferenceKind.SerializedOrInlineCarrier, null),
    ]);

    public static IReadOnlyList<ProfileLogicalSqlColumn> StopRemovalAdmissionColumns { get; } = Array.AsReadOnly<ProfileLogicalSqlColumn>([
        new("removal_operation_id", "text", 1, ProfileLogicalSqlReferenceKind.SerializedOrInlineCarrier, null),
        new("account_id", "text", 0, ProfileLogicalSqlReferenceKind.SerializedOrInlineCarrier, null),
        new("account_incarnation_id", "text", 0, ProfileLogicalSqlReferenceKind.SerializedOrInlineCarrier, null),
        new("removal_local_generation", "text", 0, ProfileLogicalSqlReferenceKind.SerializedOrInlineCarrier, null),
        new("expected_live_operations", "integer", 0, ProfileLogicalSqlReferenceKind.None, null),
        new("expected_live_tickets", "integer", 0, ProfileLogicalSqlReferenceKind.None, null),
        new("expected_retired_operations", "integer", 0, ProfileLogicalSqlReferenceKind.None, null),
        new("expected_retired_tokens", "integer", 0, ProfileLogicalSqlReferenceKind.None, null),
        new("retired_at_utc", "text", 0, ProfileLogicalSqlReferenceKind.SerializedOrInlineCarrier, null),
    ]);

    public static IReadOnlyList<ProfileLogicalSqlColumn> StopRemovalTombstoneColumns { get; } = Array.AsReadOnly<ProfileLogicalSqlColumn>([
        new("operation_id", "text", 1, ProfileLogicalSqlReferenceKind.SerializedOrInlineCarrier, null),
        new("account_id", "text", 0, ProfileLogicalSqlReferenceKind.SerializedOrInlineCarrier, null),
        new("account_incarnation_id", "text", 0, ProfileLogicalSqlReferenceKind.SerializedOrInlineCarrier, null),
        new("removal_operation_id", "text", 0, ProfileLogicalSqlReferenceKind.SerializedOrInlineCarrier, null),
        new("removal_local_generation", "text", 0, ProfileLogicalSqlReferenceKind.SerializedOrInlineCarrier, null),
        new("total_tickets", "integer", 0, ProfileLogicalSqlReferenceKind.None, null),
        new("source_kind", "text", 0, ProfileLogicalSqlReferenceKind.SerializedOrInlineCarrier, null),
        new("retired_at_utc", "text", 0, ProfileLogicalSqlReferenceKind.SerializedOrInlineCarrier, null),
    ]);
}
