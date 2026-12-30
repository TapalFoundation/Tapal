// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Tapal.Core.Contracts;

namespace Tapal.Core.Domain;

/// <summary>Closed SQL122 column views. Existing SQL121 views remain literal;
/// identities and provider observations in a transfer are history, never admission.</summary>
public static class MailSubscriptionCurrentActionsTransferFormat
{
    public const int SelectedSchemaObjectCount = 157; //148 original roles/guards plus9 new guards; no table/index added.
    public const int RestoreSqlCharacters = 14139, MigrationSqlCharacters = 37313;
    public const string MigrationFingerprint = "a083ea046bf3889242c870d44942481902e72e11546a95f6548dfb0a57500c26";
    public const string OperationQueueFingerprint = "8eec0d7d729af7cc39a233ff3b36a2f6738294a1a042a4c5746248457735873d";
    public const string MailCleaningCohortsFingerprint = "1610316560be6744ca69e49b55bbd38d1ba94e1e817d43432fa468aae6850d7a";
    public const string MailCleaningCohortMembersFingerprint = "fb8af12c3071f10a1620f099a27f65379c05c31e9186ea5bcc062e68fb385a61";
    public const string MailCleaningCohortBatchesFingerprint = "5764fcfd1d75b99bc5c27efe94398da3a0adbad567ade6c2b51f3d75a361c86f";
    public const string MailCleaningCohortBatchIdentityImmutableFingerprint = "381bccb3ee7ad63837e298f04e1e5e6780a48098b603c337a14a2255c1694b3f";
    public const string RestoreImportItemsV10Fingerprint = "48f05357645b86e7158c60f9070544c270c38117bfbedb0c713e6ea9ae42627f";
    public const string RestoreImportQuarantineItemsV10Fingerprint = "033b0a6df02ad348fc909aa345ba976c4b853cff522496f03a204121ef8021a6";
    public const string RestoreImportItemObservationsV10Fingerprint = "0dae66aeeb7bf6243a1110d8e0e0f8588a6ff56b84b759e112ef3da3a9bc575a";
    public const string RestoreImportTypedIdentityMapsV10Fingerprint = "73ef745b5e5ffeca2884d471308e7cbfd515ddc937de674c03feec14f4a1f148";
    public const string MailSubscriptionCurrentActionsParentGuardFingerprint = "fad4346ed80aea2e457e72a18d0169b1d5c917104859d047c5ef6e97b10480fb";
    public const string MailSubscriptionCurrentActionsParentImmutableFingerprint = "b9a2a2cf2e411dc53025259a17040be0a3730fa4422c9b6abd53428bce2de520";
    public const string MailSubscriptionCurrentActionsChildGuardFingerprint = "0c91afb4d28cdeb436826305f32a9a8c6a20b8475e068f4d107e80487ebd0caa";
    public const string MailSubscriptionCurrentActionsChildImmutableFingerprint = "ab53e30abc8b0a6b0910ffa69a6d7d4ee3108124d0e7377c8f420c3b49fa6e04";
    public const string MailSubscriptionCurrentActionsReadIdentityFingerprint = "13e1241d5020f56c961d7a47495a68cb7f7b32812c4267c7eaea7fd99abac058";
    public const string MailSubscriptionCurrentActionsReadShapeFingerprint = "7a2b3133876d5e2c638e79c380bc3ae1f03cfc5f194decb0b003ff87a62df3e6";
    public const string MailSubscriptionCurrentActionsReadShapeInsertFingerprint = "9272386e4f2289a0c87d237eafa0676f3dfe3df56d2ebe2e6d3a80a283dc223b";
    public const string MailSubscriptionCurrentActionsQueueOriginInsertFingerprint = "e41c9cd3160b815e42a9f023cbc7b5a6e9611cf31b61ff44bc5e18de2025cb5a";
    public const string MailSubscriptionCurrentActionsQueueOriginImmutableFingerprint = "425de1032a192d043f79cc2a27bea1a95acc8e873038d7cffa7964fa3cb33ca2";

    public static IReadOnlyList<ProfileLogicalSqlColumn> CohortColumns { get; } = Array.AsReadOnly<ProfileLogicalSqlColumn>([
        .. MailCleaningCohortTransferFormat.CohortColumns,
        new("row_action_format", "integer", 0, ProfileLogicalSqlReferenceKind.None, null),
        new("requested_actions", "integer", 0, ProfileLogicalSqlReferenceKind.None, null),
    ]);

    public static IReadOnlyList<ProfileLogicalSqlColumn> MemberColumns { get; } = Array.AsReadOnly<ProfileLogicalSqlColumn>([
        .. MailCleaningCohortTransferFormat.MemberColumns,
        new("read_operation_id", "text", 0, ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute, null),
        new("read_local_outcome", "text", 0, ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute, null),
        new("read_before_is_read", "integer", 0, ProfileLogicalSqlReferenceKind.None, null),
        new("read_source_placement_generation", "text", 0, ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute, null),
        new("read_queue_operation_id", "text", 0, ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute, null),
        new("read_physical_settlement_known", "integer", 0, ProfileLogicalSqlReferenceKind.None, null),
        new("read_cleanup_held", "integer", 0, ProfileLogicalSqlReferenceKind.None, null),
        new("read_provider_observation", "text", 0, ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute, null),
        new("read_provider_terminal_known", "integer", 0, ProfileLogicalSqlReferenceKind.None, null),
        new("read_provider_retirement_known", "integer", 0, ProfileLogicalSqlReferenceKind.None, null),
        new("read_provider_cleanup_held", "integer", 0, ProfileLogicalSqlReferenceKind.None, null),
        new("read_provider_folder_path", "text", 0, ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute, null),
        new("read_provider_message_id", "text", 0, ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute, null),
        new("read_provider_uid_validity", "integer", 0, ProfileLogicalSqlReferenceKind.None, null),
    ]);

    public static IReadOnlyList<ProfileLogicalSqlColumn> BatchColumns { get; } = Array.AsReadOnly<ProfileLogicalSqlColumn>([
        .. MailCleaningCohortTransferFormat.BatchColumns,
        new("row_action_format", "integer", 0, ProfileLogicalSqlReferenceKind.None, null),
    ]);

    public static IReadOnlyList<ProfileLogicalSqlColumn> QueueOriginColumns { get; } = Array.AsReadOnly<ProfileLogicalSqlColumn>([
        new("subscription_action_format", "integer", 0, ProfileLogicalSqlReferenceKind.None, null),
        new("subscription_cohort_id", "text", 0, ProfileLogicalSqlReferenceKind.ForeignRow, MailCleaningCohortStorageFormat.CohortsTable),
        new("subscription_batch_id", "text", 0, ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute, null),
        new("subscription_member_ordinal", "integer", 0, ProfileLogicalSqlReferenceKind.None, null),
        new("subscription_requested_actions", "integer", 0, ProfileLogicalSqlReferenceKind.None, null),
        new("subscription_action_leg", "text", 0, ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute, null),
        new("subscription_read_operation_id", "text", 0, ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute, null),
        new("subscription_move_operation_id", "text", 0, ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute, null),
        new("subscription_required_read_operation_id", "text", 0, ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute, null),
    ]);
}
