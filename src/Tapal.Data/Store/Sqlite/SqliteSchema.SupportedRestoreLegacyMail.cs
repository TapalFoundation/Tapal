// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
namespace Tapal.Data.Store.Sqlite;

public static partial class SqliteSchema
{
    // Append only. V1–V6 are historical shapes with their original floors.
    // Only local Mail kinds8–10 admit authentic legacy94–99 source catalogs;
    // this table does not issue source, provider or selected-original rights.
    public const string SupportedRestoreLegacyMailMigrationId = "0108_supported_restore_legacy_mail";
    public static string BuildSupportedRestoreLegacyMailSchema() => """
        CREATE TABLE restore_import_item_observations_v7 (
            attempt_id TEXT NOT NULL COLLATE BINARY,
            manifest_ordinal INTEGER NOT NULL CHECK(typeof(manifest_ordinal)='integer' AND manifest_ordinal BETWEEN 0 AND 128),
            evidence_format INTEGER NOT NULL CHECK(typeof(evidence_format)='integer' AND evidence_format=7),
            source_id INTEGER NOT NULL CHECK(typeof(source_id)='integer' AND source_id BETWEEN 0 AND 65535),
            payload_group INTEGER NOT NULL CHECK(typeof(payload_group)='integer' AND payload_group BETWEEN 1 AND 4294967295),
            source_table_ordinal INTEGER NOT NULL CHECK(typeof(source_table_ordinal)='integer' AND source_table_ordinal BETWEEN 0 AND 127),
            known_table_id INTEGER NOT NULL CHECK(typeof(known_table_id)='integer' AND known_table_id BETWEEN 0 AND 111),
            source_catalog INTEGER NOT NULL CHECK(typeof(source_catalog)='integer' AND source_catalog BETWEEN 94 AND 108),
            text_encoding INTEGER NOT NULL CHECK(typeof(text_encoding)='integer' AND text_encoding BETWEEN 0 AND 2),
            schema_sha256 TEXT NOT NULL COLLATE BINARY CHECK(typeof(schema_sha256)='text' AND length(schema_sha256)=64 AND schema_sha256 NOT GLOB '*[^0-9a-f]*'),
            delivered_rows INTEGER NOT NULL CHECK(typeof(delivered_rows)='integer' AND delivered_rows BETWEEN 0 AND 9223372036854775806),
            PRIMARY KEY(attempt_id,manifest_ordinal),
            UNIQUE(attempt_id,manifest_ordinal,source_id,payload_group,source_table_ordinal,known_table_id,source_catalog),
            FOREIGN KEY(attempt_id,manifest_ordinal) REFERENCES restore_import_items(attempt_id,manifest_ordinal) ON DELETE RESTRICT
        ) WITHOUT ROWID;
        CREATE TABLE restore_import_typed_identity_maps_v7 (
            attempt_id TEXT NOT NULL COLLATE BINARY,
            manifest_ordinal INTEGER NOT NULL CHECK(typeof(manifest_ordinal)='integer' AND manifest_ordinal BETWEEN 0 AND 128),
            page_ordinal INTEGER NOT NULL CHECK(typeof(page_ordinal)='integer' AND page_ordinal BETWEEN 0 AND 9223372036854775806),
            row_ordinal INTEGER NOT NULL CHECK(typeof(row_ordinal)='integer' AND row_ordinal BETWEEN 0 AND 9223372036854775806),
            evidence_format INTEGER NOT NULL CHECK(typeof(evidence_format)='integer' AND evidence_format=7),
            source_id INTEGER NOT NULL CHECK(typeof(source_id)='integer' AND source_id BETWEEN 0 AND 65535),
            payload_group INTEGER NOT NULL CHECK(typeof(payload_group)='integer' AND payload_group BETWEEN 1 AND 4294967295),
            source_table_ordinal INTEGER NOT NULL CHECK(typeof(source_table_ordinal)='integer' AND source_table_ordinal BETWEEN 0 AND 127),
            known_table_id INTEGER NOT NULL CHECK(typeof(known_table_id)='integer' AND known_table_id BETWEEN 0 AND 111),
            source_catalog INTEGER NOT NULL CHECK(typeof(source_catalog)='integer' AND source_catalog BETWEEN 94 AND 108),
            source_row_id INTEGER,
            kind INTEGER NOT NULL CHECK(typeof(kind)='integer' AND kind BETWEEN 1 AND 10 AND (kind IN (8,9,10) OR source_catalog>=100)),
            source_lifetime_state TEXT NOT NULL COLLATE BINARY CHECK(source_lifetime_state IN ('Captured','Unavailable')),
            original_id TEXT NOT NULL COLLATE BINARY CHECK(typeof(original_id)='text' AND length(original_id) BETWEEN 1 AND 65536 AND instr(original_id,char(0))=0),
            original_incarnation TEXT COLLATE BINARY,
            original_revision INTEGER,
            original_parent_id TEXT COLLATE BINARY CHECK(original_parent_id IS NULL OR (typeof(original_parent_id)='text' AND ((kind<=7 AND length(original_parent_id)=32 AND original_parent_id NOT GLOB '*[^0-9a-f]*' AND original_parent_id<>'00000000000000000000000000000000') OR (kind IN (9,10) AND length(original_parent_id) BETWEEN 1 AND 65536 AND instr(original_parent_id,char(0))=0)))),
            original_removed INTEGER NOT NULL CHECK(typeof(original_removed)='integer' AND original_removed BETWEEN 0 AND 1),
            target_epoch TEXT NOT NULL COLLATE BINARY CHECK(typeof(target_epoch)='text' AND length(target_epoch)=32 AND target_epoch NOT GLOB '*[^0-9a-f]*' AND target_epoch<>'00000000000000000000000000000000'),
            target_namespace TEXT COLLATE BINARY CHECK(target_namespace IS NULL OR (typeof(target_namespace)='text' AND length(target_namespace)=32 AND target_namespace NOT GLOB '*[^0-9a-f]*' AND target_namespace<>'00000000000000000000000000000000')),
            target_id TEXT NOT NULL COLLATE BINARY CHECK(typeof(target_id)='text' AND length(target_id) BETWEEN 1 AND 65536 AND instr(target_id,char(0))=0),
            target_lifetime_state TEXT NOT NULL COLLATE BINARY CHECK(target_lifetime_state IN ('Captured','Unavailable')),
            target_incarnation TEXT COLLATE BINARY,
            target_revision INTEGER,
            target_parent_id TEXT COLLATE BINARY,
            PRIMARY KEY(attempt_id,manifest_ordinal,page_ordinal,row_ordinal),
            UNIQUE(attempt_id,source_id,source_table_ordinal,page_ordinal,row_ordinal),
            FOREIGN KEY(attempt_id,manifest_ordinal,source_id,payload_group,source_table_ordinal,known_table_id,source_catalog) REFERENCES restore_import_item_observations_v7(attempt_id,manifest_ordinal,source_id,payload_group,source_table_ordinal,known_table_id,source_catalog) ON DELETE RESTRICT,
            CHECK((kind BETWEEN 1 AND 5 AND source_lifetime_state='Captured' AND typeof(original_incarnation)='text' AND length(original_incarnation)=32 AND original_incarnation NOT GLOB '*[^0-9a-f]*' AND original_incarnation<>'00000000000000000000000000000000' AND typeof(original_revision)='integer' AND original_revision>=0 AND length(original_id)<=1000 AND length(target_id)<=1000) OR (kind=6 AND known_table_id=13 AND source_lifetime_state='Unavailable' AND original_incarnation IS NULL AND original_revision IS NULL AND original_parent_id IS NULL AND original_removed=0 AND target_namespace IS NULL AND target_id IS original_id AND source_row_id IS NOT NULL) OR (kind=7 AND known_table_id=15 AND source_lifetime_state='Unavailable' AND original_incarnation IS NULL AND original_revision IS NULL AND original_parent_id IS NULL AND original_removed=0 AND target_namespace IS NULL AND source_row_id IS NOT NULL) OR (kind IN (8,9,10) AND source_lifetime_state='Unavailable' AND original_incarnation IS NULL AND original_revision IS NULL AND original_removed=0 AND target_namespace IS NULL AND source_row_id IS NOT NULL AND ((kind=8 AND original_parent_id IS NULL) OR (kind IN (9,10) AND original_parent_id IS NOT NULL)))),
            CHECK((kind=1 AND known_table_id=91) OR (kind=2 AND known_table_id=92) OR (kind=3 AND known_table_id=93) OR (kind=4 AND known_table_id=94) OR (kind=5 AND known_table_id=88) OR (kind=6 AND known_table_id=13) OR (kind=7 AND known_table_id=15) OR (kind=8 AND known_table_id=6) OR (kind=9 AND known_table_id=20) OR (kind=10 AND known_table_id=55)),
            CHECK((kind=5 AND target_namespace IS NULL AND original_parent_id IS NULL AND substr(target_id,1,8)='journal-' AND length(target_id)=40 AND substr(target_id,9) NOT GLOB '*[^0-9a-f]*') OR (kind BETWEEN 1 AND 4 AND target_namespace IS NOT NULL AND length(original_id)=32 AND original_id NOT GLOB '*[^0-9a-f]*' AND original_id<>'00000000000000000000000000000000' AND length(target_id)=32 AND target_id NOT GLOB '*[^0-9a-f]*' AND target_id<>'00000000000000000000000000000000') OR kind=6 OR (kind=7 AND substr(target_id,1,8)='contact-' AND length(target_id)=40 AND substr(target_id,9) NOT GLOB '*[^0-9a-f]*' AND target_id<>original_id) OR (kind IN (8,9,10) AND length(target_id)=32 AND target_id NOT GLOB '*[^0-9a-f]*' AND target_id<>'00000000000000000000000000000000' AND target_id<>original_id)),
            CHECK((kind BETWEEN 1 AND 6 AND target_lifetime_state='Captured' AND typeof(target_incarnation)='text' AND length(target_incarnation)=32 AND target_incarnation NOT GLOB '*[^0-9a-f]*' AND target_incarnation<>'00000000000000000000000000000000' AND typeof(target_revision)='integer' AND target_revision=0) OR (kind IN (7,8,9) AND target_lifetime_state='Unavailable' AND target_incarnation IS NULL AND target_revision IS NULL) OR (kind=10 AND target_lifetime_state='Captured' AND typeof(target_incarnation)='text' AND length(target_incarnation)=32 AND target_incarnation NOT GLOB '*[^0-9a-f]*' AND target_revision IS NULL)),
            CHECK((kind NOT IN (9,10) AND target_parent_id IS NULL) OR (kind IN (9,10) AND typeof(target_parent_id)='text' AND length(target_parent_id)=32 AND target_parent_id NOT GLOB '*[^0-9a-f]*' AND target_parent_id<>'00000000000000000000000000000000'))
        ) WITHOUT ROWID;
        """;
}
