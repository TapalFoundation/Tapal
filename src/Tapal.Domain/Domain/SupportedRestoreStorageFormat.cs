// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Tapal.Core.Contracts;

namespace Tapal.Core.Domain;

// Closed historical shapes only; no imported state or map is a live attempt, key or selection.
public static class SupportedRestoreStorageFormat
{
    public const int MinimumCatalog = 102;
    public const string MigrationFingerprint = "d5b117edc70eb69d8c992068b74916509c0533de8a914a0c9bd884ab121f56bb";
    public const string RestoreImportAttemptsFingerprint = "88fa9a87b6e95345fd1ba1517a77dd4b6cc36cce6482639108a73d3b80fab3c2";
    public static IReadOnlyList<ProfileLogicalSqlColumn> RestoreImportAttemptsColumns { get; } = Array.AsReadOnly<ProfileLogicalSqlColumn>([
        new("id","text",1,(ProfileLogicalSqlReferenceKind)8,null),
        new("target_epoch","text",0,(ProfileLogicalSqlReferenceKind)8,null),
        new("target_fence_sha256","text",0,(ProfileLogicalSqlReferenceKind)8,null),
        new("source_epoch","text",0,(ProfileLogicalSqlReferenceKind)8,null),
        new("manifest_sha256","text",0,(ProfileLogicalSqlReferenceKind)8,null),
        new("manifest_items","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
        new("policy_version","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
        new("state","text",0,(ProfileLogicalSqlReferenceKind)0,null),
        new("admitted_at_utc","text",0,(ProfileLogicalSqlReferenceKind)0,null),
        new("terminal_at_utc","text",0,(ProfileLogicalSqlReferenceKind)0,null),
    ]);
    public const string RestoreImportItemsFingerprint = "24df415f7f8dee6ddfa84979baa0d56e65adea12ea54671ea638214d5690ad4a";
    public static IReadOnlyList<ProfileLogicalSqlColumn> RestoreImportItemsColumns { get; } = Array.AsReadOnly<ProfileLogicalSqlColumn>([
        new("attempt_id","text",1,(ProfileLogicalSqlReferenceKind)8,null),
        new("manifest_ordinal","integer",2,(ProfileLogicalSqlReferenceKind)0,null),
        new("item_id","text",0,(ProfileLogicalSqlReferenceKind)8,null),
        new("payload_kind","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
        new("payload_schema","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
        new("plaintext_length","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
        new("plaintext_sha256","text",0,(ProfileLogicalSqlReferenceKind)0,null),
        new("state","text",0,(ProfileLogicalSqlReferenceKind)0,null),
        new("source_id","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
        new("payload_group","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
        new("source_table_ordinal","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
        new("source_catalog","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
        new("delivered_rows","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
    ]);
    public const string RestoreImportIdentityMapsFingerprint = "428719ad7b5cd841a7e9b64d558653665abc4e510f5c520ffe808cb797c647f2";
    public static IReadOnlyList<ProfileLogicalSqlColumn> RestoreImportIdentityMapsColumns { get; } = Array.AsReadOnly<ProfileLogicalSqlColumn>([
        new("attempt_id","text",1,(ProfileLogicalSqlReferenceKind)8,null),
        new("witness_ordinal","integer",2,(ProfileLogicalSqlReferenceKind)0,null),
        new("source_id","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
        new("payload_group","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
        new("source_table_ordinal","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
        new("known_table_id","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
        new("page_ordinal","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
        new("row_ordinal","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
        new("source_row_id","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
        new("kind","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
        new("original_id","text",0,(ProfileLogicalSqlReferenceKind)8,null),
        new("original_incarnation","text",0,(ProfileLogicalSqlReferenceKind)8,null),
        new("original_parent_id","text",0,(ProfileLogicalSqlReferenceKind)8,null),
        new("original_removed","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
        new("source_catalog","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
        new("target_epoch","text",0,(ProfileLogicalSqlReferenceKind)8,null),
        new("target_namespace","text",0,(ProfileLogicalSqlReferenceKind)8,null),
        new("target_id","text",0,(ProfileLogicalSqlReferenceKind)8,null),
        new("target_incarnation","text",0,(ProfileLogicalSqlReferenceKind)8,null),
    ]);
    public const string RestoreImportQuarantineItemsFingerprint = "95ba67279e8847c0297e373b1d2531accbe2093e0ac67a8f9206db072d961d69";
    public static IReadOnlyList<ProfileLogicalSqlColumn> RestoreImportQuarantineItemsColumns { get; } = Array.AsReadOnly<ProfileLogicalSqlColumn>([
        new("attempt_id","text",1,(ProfileLogicalSqlReferenceKind)8,null),
        new("manifest_ordinal","integer",2,(ProfileLogicalSqlReferenceKind)0,null),
        new("spool_storage_key","text",0,(ProfileLogicalSqlReferenceKind)2,null),
        new("storage_key","text",0,(ProfileLogicalSqlReferenceKind)2,null),
        new("plaintext_length","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
        new("plaintext_sha256","text",0,(ProfileLogicalSqlReferenceKind)0,null),
        new("publication_token","text",0,(ProfileLogicalSqlReferenceKind)8,null),
        new("native_observation_sha256","text",0,(ProfileLogicalSqlReferenceKind)0,null),
        new("writer_mode","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
        new("writer_key_configuration","text",0,(ProfileLogicalSqlReferenceKind)8,null),
        new("state","text",0,(ProfileLogicalSqlReferenceKind)0,null),
    ]);
    public const int TypedJournalMinimumCatalog = 103;
    public const string TypedJournalMigrationFingerprint = "6c7fc3043fd60ac4cc1fc59fe72ed372bcd2801500d0a4df15ef928f568b5072";
    public const string RestoreImportItemObservationsV2Fingerprint = "5d15f284f9ad303bd2ffae1a2f79be0672308dd7c055bba3707db4f3294d15f1";
    public static IReadOnlyList<ProfileLogicalSqlColumn> RestoreImportItemObservationsV2Columns { get; } = Array.AsReadOnly<ProfileLogicalSqlColumn>([
        new("attempt_id","text",1,(ProfileLogicalSqlReferenceKind)8,null),
        new("manifest_ordinal","integer",2,(ProfileLogicalSqlReferenceKind)0,null),
        new("evidence_format","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
        new("source_id","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
        new("payload_group","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
        new("source_table_ordinal","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
        new("known_table_id","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
        new("source_catalog","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
        new("text_encoding","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
        new("schema_sha256","text",0,(ProfileLogicalSqlReferenceKind)0,null),
        new("delivered_rows","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
    ]);
    public const string RestoreImportTypedIdentityMapsFingerprint = "9660672a79bc229f9cc14b57b8b21fd762b00a54eaabfe164d92b853b7306d20";
    public static IReadOnlyList<ProfileLogicalSqlColumn> RestoreImportTypedIdentityMapsColumns { get; } = Array.AsReadOnly<ProfileLogicalSqlColumn>([
        new("attempt_id","text",1,(ProfileLogicalSqlReferenceKind)8,null),
        new("manifest_ordinal","integer",2,(ProfileLogicalSqlReferenceKind)0,null),
        new("page_ordinal","integer",3,(ProfileLogicalSqlReferenceKind)0,null),
        new("row_ordinal","integer",4,(ProfileLogicalSqlReferenceKind)0,null),
        new("evidence_format","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
        new("source_id","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
        new("payload_group","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
        new("source_table_ordinal","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
        new("known_table_id","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
        new("source_catalog","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
        new("source_row_id","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
        new("kind","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
        new("original_id","text",0,(ProfileLogicalSqlReferenceKind)8,null),
        new("original_incarnation","text",0,(ProfileLogicalSqlReferenceKind)8,null),
        new("original_revision","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
        new("original_parent_id","text",0,(ProfileLogicalSqlReferenceKind)8,null),
        new("original_removed","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
        new("target_epoch","text",0,(ProfileLogicalSqlReferenceKind)8,null),
        new("target_namespace","text",0,(ProfileLogicalSqlReferenceKind)8,null),
        new("target_id","text",0,(ProfileLogicalSqlReferenceKind)8,null),
        new("target_incarnation","text",0,(ProfileLogicalSqlReferenceKind)8,null),
        new("target_revision","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
    ]);
    public const int CalendarMinimumCatalog = 104;
    public const string CalendarMigrationFingerprint = "ad61a750d956ee92268629f62024a259c8ce8d520a56d2b72fbf056e5a546aef";
    public const string RestoreImportTypedIdentityMapsV3TableName = "restore_import_typed_identity_maps_v3";
    public const string RestoreImportTypedIdentityMapsV3Fingerprint = "508d33ccdbb73b491566be0ad6ebcd9c0817d8a1a5b95fbee508b47b0d269ef8";
    public static IReadOnlyList<ProfileLogicalSqlColumn> RestoreImportTypedIdentityMapsV3Columns { get; } = Array.AsReadOnly<ProfileLogicalSqlColumn>([
        new("attempt_id","text",1,(ProfileLogicalSqlReferenceKind)8,null),
        new("manifest_ordinal","integer",2,(ProfileLogicalSqlReferenceKind)0,null),
        new("page_ordinal","integer",3,(ProfileLogicalSqlReferenceKind)0,null),
        new("row_ordinal","integer",4,(ProfileLogicalSqlReferenceKind)0,null),
        new("evidence_format","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
        new("source_id","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
        new("payload_group","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
        new("source_table_ordinal","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
        new("known_table_id","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
        new("source_catalog","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
        new("source_row_id","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
        new("kind","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
        new("source_lifetime_state","text",0,(ProfileLogicalSqlReferenceKind)0,null),
        new("original_id","text",0,(ProfileLogicalSqlReferenceKind)8,null),
        new("original_incarnation","text",0,(ProfileLogicalSqlReferenceKind)8,null),
        new("original_revision","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
        new("original_parent_id","text",0,(ProfileLogicalSqlReferenceKind)8,null),
        new("original_removed","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
        new("target_epoch","text",0,(ProfileLogicalSqlReferenceKind)8,null),
        new("target_namespace","text",0,(ProfileLogicalSqlReferenceKind)8,null),
        new("target_id","text",0,(ProfileLogicalSqlReferenceKind)8,null),
        new("target_incarnation","text",0,(ProfileLogicalSqlReferenceKind)8,null),
        new("target_revision","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
    ]);
    public const string RestoreImportItemObservationsV3TableName = "restore_import_item_observations_v3";
    public const string RestoreImportItemObservationsV3Fingerprint = "f616cbabf0582c71a530e341fa1120ce9aa5a28ae6b86bf5d98c8537f8c0ba31";
    public static IReadOnlyList<ProfileLogicalSqlColumn> RestoreImportItemObservationsV3Columns { get; } = Array.AsReadOnly<ProfileLogicalSqlColumn>([
        new("attempt_id","text",1,(ProfileLogicalSqlReferenceKind)8,null),
        new("manifest_ordinal","integer",2,(ProfileLogicalSqlReferenceKind)0,null),
        new("evidence_format","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
        new("source_id","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
        new("payload_group","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
        new("source_table_ordinal","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
        new("known_table_id","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
        new("source_catalog","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
        new("text_encoding","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
        new("schema_sha256","text",0,(ProfileLogicalSqlReferenceKind)0,null),
        new("delivered_rows","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
    ]);

    // Append-only Contacts evidence. Existing102/103/104 shapes stay unchanged.
    public const int ContactsMinimumCatalog = 105;
    public const string ContactsMigrationFingerprint = "4be669399a1339aa9fefecba78d589939021d6dc16ac32f2896ef9c8686adb91";
    public const string RestoreImportItemObservationsV4TableName = "restore_import_item_observations_v4";
    public const string RestoreImportItemObservationsV4Fingerprint = "9a73432b479bb2c457bd5042d498b4a8931d902dae4c2dcb5fcd250fff972aff";
    public static IReadOnlyList<ProfileLogicalSqlColumn> RestoreImportItemObservationsV4Columns { get; } = Array.AsReadOnly<ProfileLogicalSqlColumn>([
        new("attempt_id","text",1,(ProfileLogicalSqlReferenceKind)8,null),
        new("manifest_ordinal","integer",2,(ProfileLogicalSqlReferenceKind)0,null),
        new("evidence_format","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
        new("source_id","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
        new("payload_group","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
        new("source_table_ordinal","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
        new("known_table_id","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
        new("source_catalog","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
        new("text_encoding","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
        new("schema_sha256","text",0,(ProfileLogicalSqlReferenceKind)0,null),
        new("delivered_rows","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
    ]);
    public const string RestoreImportTypedIdentityMapsV4TableName = "restore_import_typed_identity_maps_v4";
    public const string RestoreImportTypedIdentityMapsV4Fingerprint = "3a6033caa15d932986793896496ab37f8df2498d6655a68ddd9d620c4766a38c";
    public static IReadOnlyList<ProfileLogicalSqlColumn> RestoreImportTypedIdentityMapsV4Columns { get; } = Array.AsReadOnly<ProfileLogicalSqlColumn>([
        new("attempt_id","text",1,(ProfileLogicalSqlReferenceKind)8,null),
        new("manifest_ordinal","integer",2,(ProfileLogicalSqlReferenceKind)0,null),
        new("page_ordinal","integer",3,(ProfileLogicalSqlReferenceKind)0,null),
        new("row_ordinal","integer",4,(ProfileLogicalSqlReferenceKind)0,null),
        new("evidence_format","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
        new("source_id","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
        new("payload_group","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
        new("source_table_ordinal","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
        new("known_table_id","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
        new("source_catalog","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
        new("source_row_id","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
        new("kind","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
        new("source_lifetime_state","text",0,(ProfileLogicalSqlReferenceKind)0,null),
        new("original_id","text",0,(ProfileLogicalSqlReferenceKind)8,null),
        new("original_incarnation","text",0,(ProfileLogicalSqlReferenceKind)8,null),
        new("original_revision","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
        new("original_parent_id","text",0,(ProfileLogicalSqlReferenceKind)8,null),
        new("original_removed","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
        new("target_epoch","text",0,(ProfileLogicalSqlReferenceKind)8,null),
        new("target_namespace","text",0,(ProfileLogicalSqlReferenceKind)8,null),
        new("target_id","text",0,(ProfileLogicalSqlReferenceKind)8,null),
        new("target_lifetime_state","text",0,(ProfileLogicalSqlReferenceKind)0,null),
        new("target_incarnation","text",0,(ProfileLogicalSqlReferenceKind)8,null),
        new("target_revision","integer",0,(ProfileLogicalSqlReferenceKind)0,null),
    ]);
    // Append-only106 evidence; prior V4 and historical imported lifetimes stay unchanged.
    public const int MailRootsMinimumCatalog = 106;
    public const string MailRootsMigrationFingerprint = "24fc86993207eb8dba4c59aa3c7e7e2320bde7cf73f7eb7b88b65ac6f29ece4b";
    public const string RestoreImportItemObservationsV5TableName = "restore_import_item_observations_v5";
    public const string RestoreImportItemObservationsV5Fingerprint = "0de9ed796a21ef3081cbfabb2aabfb83f1cfc833a2ae9d848cbbb3f2456b8b7b";
    public static IReadOnlyList<ProfileLogicalSqlColumn> RestoreImportItemObservationsV5Columns => RestoreImportItemObservationsV4Columns;
    public const string RestoreImportTypedIdentityMapsV5TableName = "restore_import_typed_identity_maps_v5";
    public const string RestoreImportTypedIdentityMapsV5Fingerprint = "5fd0d7b371885a2e4219a50657146b0aa7e34c39c1a77a5382a62879292174f0";
    public static IReadOnlyList<ProfileLogicalSqlColumn> RestoreImportTypedIdentityMapsV5Columns { get; } = Array.AsReadOnly<ProfileLogicalSqlColumn>([
        ..RestoreImportTypedIdentityMapsV4Columns,
        new("target_parent_id","text",0,(ProfileLogicalSqlReferenceKind)8,null),
    ]);

    // Append-only107; V6 adds only the observed local-message generation meaning.
    public const int MailMessagesMinimumCatalog = 107;
    public const string MailMessagesMigrationFingerprint = "e2e38d0d37559f607ed734e75362be107ea0952219326f4c74dfb149bd655124";
    public const string RestoreImportItemObservationsV6TableName = "restore_import_item_observations_v6";
    public const string RestoreImportItemObservationsV6Fingerprint = "782fa7ce18add80718f96e5aa4ee7dc9851939020d29463b6846968d5e7006ce";
    public static IReadOnlyList<ProfileLogicalSqlColumn> RestoreImportItemObservationsV6Columns => RestoreImportItemObservationsV5Columns;
    public const string RestoreImportTypedIdentityMapsV6TableName = "restore_import_typed_identity_maps_v6";
    public const string RestoreImportTypedIdentityMapsV6Fingerprint = "1e4b0a9bfd4a764a0c3f0ed12ee479f29029a4c1b4e4450a9cd858960e24db67";
    public static IReadOnlyList<ProfileLogicalSqlColumn> RestoreImportTypedIdentityMapsV6Columns => RestoreImportTypedIdentityMapsV5Columns;

    // Append-only108. No existing kind or historical format changes meaning.
    public const int LegacyMailMinimumCatalog = 108;
    // Explicit Main schema/readback allowance. The current transport's
    // ReserveOwned is a no-op: target and observer admission fund these before
    // their actual native/model factories. This is a bound, not a CLR heap claim.
    public const int SelectedSchemaMaximumSqlCharacters = 256 * 1024;
    public const long RequiredMainObservationBytes =
        1024L * 1024 + 64L * SelectedSchemaMaximumSqlCharacters +
        (128L + 8L * SelectedSchemaMaximumSqlCharacters) * 8L +
        2048L + (64L + 8L * 8L) * LegacyMailSchemaCharacters + 16L * 8L +
        4096L + (64L + 8L * 8L) * ManifestIdentitySchemaCharacters + 32L * 8L +
        128L * 2048L;
    // Admission, actual import and original reconciliation each constructs its
    // own schema/token/readback graph. No return/reuse is assumed to refund it.
    public const long RequiredMainRestoreBytes = 3L * RequiredMainObservationBytes;
    public const int LegacyMailSchemaCharacters = 8676;
    public const string LegacyMailMigrationFingerprint = "59d067f0ab976b05154d87c02ff8727d4d4a3b6356b7467ce4f8bcc1fef49bd1";
    public const string RestoreImportItemObservationsV7TableName = "restore_import_item_observations_v7";
    public const string RestoreImportItemObservationsV7Fingerprint = "4ef70a5f5b30bd98a26285d2868f06e716af3d4bdbe43ede239d3148e9b400d6";
    public static IReadOnlyList<ProfileLogicalSqlColumn> RestoreImportItemObservationsV7Columns => RestoreImportItemObservationsV6Columns;
    public const string RestoreImportTypedIdentityMapsV7TableName = "restore_import_typed_identity_maps_v7";
    public const string RestoreImportTypedIdentityMapsV7Fingerprint = "71166871a92392ef8ee9e9afe8be8fc389bb4d96ac2de875d0543131c4084bf0";
    public static IReadOnlyList<ProfileLogicalSqlColumn> RestoreImportTypedIdentityMapsV7Columns => RestoreImportTypedIdentityMapsV6Columns;

    // Append-only109. The old32-ID item family remains inert history.
    public const int ManifestIdentityMinimumCatalog = 109;
    public const int ManifestIdentitySchemaCharacters = 12112;
    public const string ManifestIdentityMigrationFingerprint = "aa7f749865b199e04501996cb7becd8be11be946ae7fd12e941fa9c9c4e9a10c";
    public const string RestoreImportItemsV8TableName = "restore_import_items_v8";
    public const string RestoreImportItemsV8Fingerprint = "c23dfe9f667186f89a8a37c1e21b70165e0259a94651f6dabb53452873654b32";
    public static IReadOnlyList<ProfileLogicalSqlColumn> RestoreImportItemsV8Columns => RestoreImportItemsColumns;
    public const string RestoreImportQuarantineItemsV8TableName = "restore_import_quarantine_items_v8";
    public const string RestoreImportQuarantineItemsV8Fingerprint = "a7dad2fa94c6e621154d26f04448219e61ea6081fad4f6abbd79e51f1c652813";
    public static IReadOnlyList<ProfileLogicalSqlColumn> RestoreImportQuarantineItemsV8Columns => RestoreImportQuarantineItemsColumns;
    public const string RestoreImportItemObservationsV8TableName = "restore_import_item_observations_v8";
    public const string RestoreImportItemObservationsV8Fingerprint = "bf4fe0b4b2045378984adcef2752ef0868c144834e1cff99467872775e10e04d";
    public static IReadOnlyList<ProfileLogicalSqlColumn> RestoreImportItemObservationsV8Columns => RestoreImportItemObservationsV7Columns;
    public const string RestoreImportTypedIdentityMapsV8TableName = "restore_import_typed_identity_maps_v8";
    public const string RestoreImportTypedIdentityMapsV8Fingerprint = "a7674e8653c4b58ec172e1a20fca24bebcee077644d06d533ce92e76977ec43f";
    public static IReadOnlyList<ProfileLogicalSqlColumn> RestoreImportTypedIdentityMapsV8Columns => RestoreImportTypedIdentityMapsV7Columns;
    // New110 ledger family; every V8 definition and fingerprint above stays immutable.
    public const int FilesCatalogMinimumCatalog = 110;
    public const int FilesCatalogSchemaCharacters = 12112;
    public const string RestoreImportItemsV9TableName = "restore_import_items_v9";
    public const string RestoreImportItemsV9Fingerprint = "1ef2c00b764abe4c74463385f026d4d7ef24d59f756e5fe1e35d9b2c84b84dd8";
    public static IReadOnlyList<ProfileLogicalSqlColumn> RestoreImportItemsV9Columns => RestoreImportItemsV8Columns;
    public const string RestoreImportQuarantineItemsV9TableName = "restore_import_quarantine_items_v9";
    public const string RestoreImportQuarantineItemsV9Fingerprint = "3491acb1dc46c9c91d36feff5e5c247fce65fd50e79eac95634427fabd7e0358";
    public static IReadOnlyList<ProfileLogicalSqlColumn> RestoreImportQuarantineItemsV9Columns => RestoreImportQuarantineItemsV8Columns;
    public const string RestoreImportItemObservationsV9TableName = "restore_import_item_observations_v9";
    public const string RestoreImportItemObservationsV9Fingerprint = "409bb4cc1ca1a6431b16aa1ac95f2c3bb62e4d7689578e5371a3128ab06114e7";
    public static IReadOnlyList<ProfileLogicalSqlColumn> RestoreImportItemObservationsV9Columns => RestoreImportItemObservationsV8Columns;
    public const string RestoreImportTypedIdentityMapsV9TableName = "restore_import_typed_identity_maps_v9";
    public const string RestoreImportTypedIdentityMapsV9Fingerprint = "b743c4115084bc35ad21957062838e471106ef9d151e0337974bccbe1c741f89";
    public static IReadOnlyList<ProfileLogicalSqlColumn> RestoreImportTypedIdentityMapsV9Columns => RestoreImportTypedIdentityMapsV8Columns;
    // Proposed111 writer; every immutable V9 definition above retains exact meaning.
    public const int HistoricalHeadersMinimumCatalog = 111;
    public const int HistoricalHeadersSchemaCharacters = 12121;
    public const string RestoreImportItemsV10TableName = "restore_import_items_v10";
    public const string RestoreImportItemsV10Fingerprint = "35466ecbca65d97f158151e13cc8d27ca45e21fcb403e7ec116595110c86add9";
    public static IReadOnlyList<ProfileLogicalSqlColumn> RestoreImportItemsV10Columns => RestoreImportItemsV9Columns;
    public const string RestoreImportQuarantineItemsV10TableName = "restore_import_quarantine_items_v10";
    public const string RestoreImportQuarantineItemsV10Fingerprint = "6e53db257f367866a9a27014ac380e3a047a2698684c8d5b4055b492048b6b25";
    public static IReadOnlyList<ProfileLogicalSqlColumn> RestoreImportQuarantineItemsV10Columns => RestoreImportQuarantineItemsV9Columns;
    public const string RestoreImportItemObservationsV10TableName = "restore_import_item_observations_v10";
    public const string RestoreImportItemObservationsV10Fingerprint = "7044bd87fd897c45c307b47dbbbc8f352ecc06da7c013febbba22c53f2dcf8da";
    public static IReadOnlyList<ProfileLogicalSqlColumn> RestoreImportItemObservationsV10Columns => RestoreImportItemObservationsV9Columns;
    public const string RestoreImportTypedIdentityMapsV10TableName = "restore_import_typed_identity_maps_v10";
    public const string RestoreImportTypedIdentityMapsV10Fingerprint = "f22f4348dc0c042ff9c05831a1d95dcbc4a575c1dc5ff282f64c22f53e77090e";
    public static IReadOnlyList<ProfileLogicalSqlColumn> RestoreImportTypedIdentityMapsV10Columns => RestoreImportTypedIdentityMapsV9Columns;
}
