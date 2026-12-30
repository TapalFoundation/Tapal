// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Tapal.Core.Contracts;

namespace Tapal.Core.Domain;

/// <summary>Closed inert SQL121 capture/restore shapes. Stored identities and
/// receipts are history; none grants live publication, writer or replay authority.</summary>
public static class MailCleaningCohortTransferFormat
{
    public const int SelectedSchemaObjectCount = 148; //139 retained +3 tables +2 indices +4 triggers.
    public const int DefinitionSqlCharacters = 11972, RestoreSqlCharacters = 14083, MigrationSqlCharacters = 27441; //27423 on LF +18 original AppendLine CR characters.
    public const string MigrationFingerprint = "9f44bdd2d3f0c104895ff7eb66be3dd296304ad57dc39de38c2ca50a5a195e3f";
    public const string MailCleaningCohortsFingerprint = "83e1ee62000ba851f083472b4e564c9ef2c39a7b5900285dd2a5fc657e65d2d9";
    public const string MailCleaningCohortMembersFingerprint = "bb32e0624661e07b3c796920228cc0c4331ace850f53d1bd7da0a1a9be65f3a7";
    public const string MailCleaningCohortBatchesFingerprint = "aa7e01425524cb47dc5112b0ab2fe9651e70df78e5ea768ff9d0f465b290283a";
    public const string RestoreImportItemsV10Fingerprint = "8a8aad4640b2345acfd84bb38516c15e70c74bb89ce492d39365b20bca2c37cc";
    public const string RestoreImportQuarantineItemsV10Fingerprint = "033b0a6df02ad348fc909aa345ba976c4b853cff522496f03a204121ef8021a6";
    public const string RestoreImportItemObservationsV10Fingerprint = "c81f75be2d3ea46d19297c1b23bca80ec78c618b01bf4b77614a8d8c50c74524";
    public const string RestoreImportTypedIdentityMapsV10Fingerprint = "4487367710cddfe1a2bc544e76bbb77a61c19b554aa6c1ee6962cc56f0ad602b";
    public const string MailCleaningCohortsOwnerFingerprint = "09b76bb10a58df590bde46c5cdeb101292050aea9463215a8b2cc5963b2a9e0e";
    public const string MailCleaningCohortBatchesPhaseFingerprint = "f91bbf65a2b1023a04dc323a8dcc2835450253230028e548afa2ce17d96249ce";
    public const string MailCleaningCohortCoordinatesImmutableFingerprint = "9514efabc24ce75e5b711e45498c207e59fb1af3201bf38a9bc92d15cb843154";
    public const string MailCleaningCohortSourceImmutableFingerprint = "9d2421a1591509da198db929e9939cd6f821f1bd77b02d754bd66e316626cbe6";
    public const string MailCleaningCohortBatchRangeGuardFingerprint = "b453faa7f0d920793f845dac2edbab231354feaebf71af4847d4b8bf86b321e4";
    public const string MailCleaningCohortBatchIdentityImmutableFingerprint = "988bd4ee8d0a3cb2ccc1e70518356790389b680d71d8a96654471e64e7a6d57c";
    public static IReadOnlyList<ProfileLogicalSqlColumn> CohortColumns { get; } = Array.AsReadOnly<ProfileLogicalSqlColumn>([
        new("id", "text", 1, ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute, null),
        new("owner_account_id", "text", 0, ProfileLogicalSqlReferenceKind.ForeignRow, "accounts"),
        new("source_epoch", "text", 0, ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute, null),
        new("source_account_id", "text", 0, ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute, null),
        new("source_account_incarnation", "text", 0, ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute, null),
        new("source_account_generation", "text", 0, ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute, null),
        new("source_provider_kind", "text", 0, ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute, null),
        new("source_folder_id", "text", 0, ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute, null),
        new("observed_list_id", "text", 0, ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute, null),
        new("membership_sha256", "text", 0, ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute, null),
        new("frozen_count", "integer", 0, ProfileLogicalSqlReferenceKind.None, null),
        new("folder_count", "integer", 0, ProfileLogicalSqlReferenceKind.None, null),
        new("unknown_list_count", "integer", 0, ProfileLogicalSqlReferenceKind.None, null),
        new("revision", "integer", 0, ProfileLogicalSqlReferenceKind.None, null),
        new("review_generation", "integer", 0, ProfileLogicalSqlReferenceKind.None, null),
        new("review_sha256", "text", 0, ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute, null),
        new("reviewed_count", "integer", 0, ProfileLogicalSqlReferenceKind.None, null),
        new("eligible_count", "integer", 0, ProfileLogicalSqlReferenceKind.None, null),
        new("protected_count", "integer", 0, ProfileLogicalSqlReferenceKind.None, null),
        new("unknown_count", "integer", 0, ProfileLogicalSqlReferenceKind.None, null),
        new("changed_count", "integer", 0, ProfileLogicalSqlReferenceKind.None, null),
        new("destination_folder_id", "text", 0, ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute, null),
        new("destination_provider_path", "text", 0, ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute, null),
        new("destination_display_name", "text", 0, ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute, null),
        new("uses_published_headers", "integer", 0, ProfileLogicalSqlReferenceKind.None, null),
        new("phase", "text", 0, ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute, null),
        new("header_bytes", "integer", 0, ProfileLogicalSqlReferenceKind.None, null),
        new("member_bytes", "integer", 0, ProfileLogicalSqlReferenceKind.None, null),
        new("intent_bytes", "integer", 0, ProfileLogicalSqlReferenceKind.None, null),
        new("receipt_bytes", "integer", 0, ProfileLogicalSqlReferenceKind.None, null),
        new("original_cohort_id", "text", 0, ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute, null),
        new("original_database_epoch", "text", 0, ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute, null),
        new("original_revision", "integer", 0, ProfileLogicalSqlReferenceKind.None, null),
        new("original_phase", "text", 0, ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute, null),
    ]);
    public static IReadOnlyList<ProfileLogicalSqlColumn> MemberColumns { get; } = Array.AsReadOnly<ProfileLogicalSqlColumn>([
        new("cohort_id", "text", 1, ProfileLogicalSqlReferenceKind.ForeignRow, MailCleaningCohortStorageFormat.CohortsTable),
        new("ordinal", "integer", 2, ProfileLogicalSqlReferenceKind.None, null),
        new("message_id", "text", 0, ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute, null),
        new("message_incarnation", "text", 0, ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute, null),
        new("review_generation", "integer", 0, ProfileLogicalSqlReferenceKind.None, null),
        new("review_state", "text", 0, ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute, null),
        new("review_sha256", "text", 0, ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute, null),
        new("batch_id", "text", 0, ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute, null),
        new("operation_id", "text", 0, ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute, null),
        new("outcome", "text", 0, ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute, null),
        new("queue_operation_id", "text", 0, ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute, null),
        new("committed_placement_generation", "text", 0, ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute, null),
        new("physical_settlement_known", "integer", 0, ProfileLogicalSqlReferenceKind.None, null),
        new("cleanup_held", "integer", 0, ProfileLogicalSqlReferenceKind.None, null),
    ]);
    public static IReadOnlyList<ProfileLogicalSqlColumn> BatchColumns { get; } = Array.AsReadOnly<ProfileLogicalSqlColumn>([
        new("cohort_id", "text", 1, ProfileLogicalSqlReferenceKind.ForeignRow, MailCleaningCohortStorageFormat.CohortsTable),
        new("id", "text", 2, ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute, null),
        new("first_ordinal", "integer", 0, ProfileLogicalSqlReferenceKind.None, null),
        new("member_count", "integer", 0, ProfileLogicalSqlReferenceKind.None, null),
        new("parent_revision", "integer", 0, ProfileLogicalSqlReferenceKind.None, null),
        new("review_generation", "integer", 0, ProfileLogicalSqlReferenceKind.None, null),
        new("membership_sha256", "text", 0, ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute, null),
        new("review_sha256", "text", 0, ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute, null),
        new("destination_folder_id", "text", 0, ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute, null),
        new("destination_provider_path", "text", 0, ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute, null),
        new("uses_published_headers", "integer", 0, ProfileLogicalSqlReferenceKind.None, null),
        new("intent_sha256", "text", 0, ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute, null),
        new("intent_json", "blob", 0, ProfileLogicalSqlReferenceKind.SerializedOrInlineCarrier, null),
        new("receipt_sha256", "text", 0, ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute, null),
        new("receipt_json", "blob", 0, ProfileLogicalSqlReferenceKind.SerializedOrInlineCarrier, null),
        new("phase", "text", 0, ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute, null),
        new("revision", "integer", 0, ProfileLogicalSqlReferenceKind.None, null),
        new("file_publication_known", "integer", 0, ProfileLogicalSqlReferenceKind.None, null),
        new("physical_settlement_known", "integer", 0, ProfileLogicalSqlReferenceKind.None, null),
        new("file_retirement_known", "integer", 0, ProfileLogicalSqlReferenceKind.None, null),
        new("original_phase", "text", 0, ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute, null),
        new("header_bytes", "integer", 0, ProfileLogicalSqlReferenceKind.None, null),
    ]);

    public static bool IsCohortTable(string table) => table is MailCleaningCohortStorageFormat.CohortsTable or
        MailCleaningCohortStorageFormat.MembersTable or MailCleaningCohortStorageFormat.BatchesTable;

    public static int MaximumRetainedJsonBytes(string column) =>
        ProfileTransferDocumentArchiveCodec.MaximumCleaningSqlValueBytes(column);

}
