// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
namespace Tapal.Data.Store.Sqlite;

public static partial class SqliteSchema
{
    // Append-only local restore evidence. Imported historical ledger rows never resume an attempt.
    public const string SupportedRestoreAttemptsMigrationId = "0102_supported_restore_attempts";
    public const string SupportedRestoreAttemptsMigrationSql = """
        CREATE TABLE restore_import_attempts (
            id TEXT NOT NULL COLLATE BINARY CHECK(typeof(id)='text' AND length(id)=32 AND id NOT GLOB '*[^0-9a-f]*' AND id<>'00000000000000000000000000000000'),
            target_epoch TEXT NOT NULL COLLATE BINARY CHECK(typeof(target_epoch)='text' AND length(target_epoch)=32 AND target_epoch NOT GLOB '*[^0-9a-f]*' AND target_epoch<>'00000000000000000000000000000000'),
            target_fence_sha256 TEXT NOT NULL COLLATE BINARY CHECK(typeof(target_fence_sha256)='text' AND length(target_fence_sha256)=64 AND target_fence_sha256 NOT GLOB '*[^0-9a-f]*'),
            source_epoch TEXT NOT NULL COLLATE BINARY CHECK(typeof(source_epoch)='text' AND length(source_epoch)=32 AND source_epoch NOT GLOB '*[^0-9a-f]*' AND source_epoch<>'00000000000000000000000000000000'),
            manifest_sha256 TEXT NOT NULL COLLATE BINARY CHECK(typeof(manifest_sha256)='text' AND length(manifest_sha256)=64 AND manifest_sha256 NOT GLOB '*[^0-9a-f]*'),
            manifest_items INTEGER NOT NULL CHECK(typeof(manifest_items)='integer' AND manifest_items>=1 AND manifest_items<=129),
            policy_version INTEGER NOT NULL CHECK(typeof(policy_version)='integer' AND policy_version=1),
            state TEXT NOT NULL CHECK(state IN ('Admitted','Committed','Held')),
            admitted_at_utc TEXT NOT NULL CHECK(typeof(admitted_at_utc)='text' AND length(admitted_at_utc)=33),
            terminal_at_utc TEXT CHECK(terminal_at_utc IS NULL OR (typeof(terminal_at_utc)='text' AND length(terminal_at_utc)=33)),
            PRIMARY KEY(id),
            CHECK((state='Admitted' AND terminal_at_utc IS NULL) OR (state IN ('Committed','Held') AND terminal_at_utc IS NOT NULL))
        ) WITHOUT ROWID;
        CREATE TABLE restore_import_items (
            attempt_id TEXT NOT NULL COLLATE BINARY REFERENCES restore_import_attempts(id) ON DELETE RESTRICT,
            manifest_ordinal INTEGER NOT NULL CHECK(typeof(manifest_ordinal)='integer' AND manifest_ordinal>=0 AND manifest_ordinal<=128),
            item_id TEXT NOT NULL COLLATE BINARY CHECK(typeof(item_id)='text' AND length(item_id)=32 AND item_id NOT GLOB '*[^0-9a-f]*' AND item_id<>'00000000000000000000000000000000'),
            payload_kind INTEGER NOT NULL CHECK(typeof(payload_kind)='integer' AND payload_kind>=0 AND payload_kind<=255),
            payload_schema INTEGER NOT NULL CHECK(typeof(payload_schema)='integer' AND payload_schema>=0 AND payload_schema<=2147483647),
            plaintext_length INTEGER NOT NULL CHECK(typeof(plaintext_length)='integer' AND plaintext_length>=0 AND plaintext_length<=68719476736),
            plaintext_sha256 TEXT NOT NULL COLLATE BINARY CHECK(typeof(plaintext_sha256)='text' AND length(plaintext_sha256)=64 AND plaintext_sha256 NOT GLOB '*[^0-9a-f]*'),
            state TEXT NOT NULL CHECK(state IN ('Planned','Imported','Quarantined','ValidatedControl','ValidatedEmpty')),
            source_id INTEGER CHECK(source_id IS NULL OR (typeof(source_id)='integer' AND source_id>=0 AND source_id<=65535)),
            payload_group INTEGER CHECK(payload_group IS NULL OR (typeof(payload_group)='integer' AND payload_group>=1 AND payload_group<=4294967295)),
            source_table_ordinal INTEGER CHECK(source_table_ordinal IS NULL OR (typeof(source_table_ordinal)='integer' AND source_table_ordinal>=0 AND source_table_ordinal<=127)),
            source_catalog INTEGER CHECK(source_catalog IS NULL OR (typeof(source_catalog)='integer' AND source_catalog>=94 AND source_catalog<=102)),
            delivered_rows INTEGER NOT NULL CHECK(typeof(delivered_rows)='integer' AND delivered_rows>=0 AND delivered_rows<=9223372036854775806),
            PRIMARY KEY(attempt_id,manifest_ordinal)
        ) WITHOUT ROWID;
        CREATE TABLE restore_import_identity_maps (
            attempt_id TEXT NOT NULL COLLATE BINARY REFERENCES restore_import_attempts(id) ON DELETE RESTRICT,
            witness_ordinal INTEGER NOT NULL CHECK(typeof(witness_ordinal)='integer' AND witness_ordinal>=0 AND witness_ordinal<=9223372036854775806),
            source_id INTEGER NOT NULL CHECK(typeof(source_id)='integer' AND source_id>=0 AND source_id<=65535),
            payload_group INTEGER NOT NULL CHECK(typeof(payload_group)='integer' AND payload_group>=1 AND payload_group<=4294967295),
            source_table_ordinal INTEGER NOT NULL CHECK(typeof(source_table_ordinal)='integer' AND source_table_ordinal>=0 AND source_table_ordinal<=127),
            known_table_id INTEGER NOT NULL CHECK(typeof(known_table_id)='integer' AND known_table_id>=0 AND known_table_id<=99),
            page_ordinal INTEGER NOT NULL CHECK(typeof(page_ordinal)='integer' AND page_ordinal>=0 AND page_ordinal<=9223372036854775806),
            row_ordinal INTEGER NOT NULL CHECK(typeof(row_ordinal)='integer' AND row_ordinal>=0 AND row_ordinal<=9223372036854775806),
            source_row_id INTEGER,
            kind INTEGER NOT NULL CHECK(typeof(kind)='integer' AND kind>=1 AND kind<=4),
            original_id TEXT NOT NULL COLLATE BINARY CHECK(typeof(original_id)='text' AND length(original_id)=32 AND original_id NOT GLOB '*[^0-9a-f]*' AND original_id<>'00000000000000000000000000000000'),
            original_incarnation TEXT NOT NULL COLLATE BINARY CHECK(typeof(original_incarnation)='text' AND length(original_incarnation)=32 AND original_incarnation NOT GLOB '*[^0-9a-f]*' AND original_incarnation<>'00000000000000000000000000000000'),
            original_parent_id TEXT COLLATE BINARY CHECK(original_parent_id IS NULL OR (typeof(original_parent_id)='text' AND length(original_parent_id)=32 AND original_parent_id NOT GLOB '*[^0-9a-f]*' AND original_parent_id<>'00000000000000000000000000000000')),
            original_removed INTEGER NOT NULL CHECK(typeof(original_removed)='integer' AND original_removed>=0 AND original_removed<=1),
            source_catalog INTEGER NOT NULL CHECK(typeof(source_catalog)='integer' AND source_catalog>=100 AND source_catalog<=102),
            target_epoch TEXT NOT NULL COLLATE BINARY CHECK(typeof(target_epoch)='text' AND length(target_epoch)=32 AND target_epoch NOT GLOB '*[^0-9a-f]*' AND target_epoch<>'00000000000000000000000000000000'),
            target_namespace TEXT NOT NULL COLLATE BINARY CHECK(typeof(target_namespace)='text' AND length(target_namespace)=32 AND target_namespace NOT GLOB '*[^0-9a-f]*' AND target_namespace<>'00000000000000000000000000000000'),
            target_id TEXT NOT NULL COLLATE BINARY CHECK(typeof(target_id)='text' AND length(target_id)=32 AND target_id NOT GLOB '*[^0-9a-f]*' AND target_id<>'00000000000000000000000000000000'),
            target_incarnation TEXT NOT NULL COLLATE BINARY CHECK(typeof(target_incarnation)='text' AND length(target_incarnation)=32 AND target_incarnation NOT GLOB '*[^0-9a-f]*' AND target_incarnation<>'00000000000000000000000000000000'),
            PRIMARY KEY(attempt_id,witness_ordinal)
        ) WITHOUT ROWID;
        CREATE TABLE restore_import_quarantine_items (
            attempt_id TEXT NOT NULL COLLATE BINARY,
            manifest_ordinal INTEGER NOT NULL CHECK(typeof(manifest_ordinal)='integer' AND manifest_ordinal>=0 AND manifest_ordinal<=128),
            spool_storage_key TEXT NOT NULL COLLATE BINARY CHECK(typeof(spool_storage_key)='text' AND length(spool_storage_key) BETWEEN 1 AND 256 AND instr(spool_storage_key,char(0))=0),
            storage_key TEXT NOT NULL COLLATE BINARY CHECK(typeof(storage_key)='text' AND length(storage_key) BETWEEN 1 AND 256 AND instr(storage_key,char(0))=0),
            plaintext_length INTEGER NOT NULL CHECK(typeof(plaintext_length)='integer' AND plaintext_length>=0 AND plaintext_length<=68719476736),
            plaintext_sha256 TEXT NOT NULL COLLATE BINARY CHECK(typeof(plaintext_sha256)='text' AND length(plaintext_sha256)=64 AND plaintext_sha256 NOT GLOB '*[^0-9a-f]*'),
            publication_token TEXT NOT NULL COLLATE BINARY CHECK(typeof(publication_token)='text' AND length(publication_token)=32 AND publication_token NOT GLOB '*[^0-9a-f]*' AND publication_token<>'00000000000000000000000000000000'),
            native_observation_sha256 TEXT COLLATE BINARY CHECK(native_observation_sha256 IS NULL OR (typeof(native_observation_sha256)='text' AND length(native_observation_sha256)=64 AND native_observation_sha256 NOT GLOB '*[^0-9a-f]*')),
            writer_mode INTEGER NOT NULL CHECK(typeof(writer_mode)='integer' AND writer_mode=2),
            writer_key_configuration TEXT NOT NULL CHECK(typeof(writer_key_configuration)='text' AND length(writer_key_configuration) BETWEEN 1 AND 4096 AND instr(writer_key_configuration,char(0))=0),
            state TEXT NOT NULL CHECK(state IN ('Planned','Committed')),
            PRIMARY KEY(attempt_id,manifest_ordinal),
            FOREIGN KEY(attempt_id,manifest_ordinal) REFERENCES restore_import_items(attempt_id,manifest_ordinal) ON DELETE RESTRICT,
            CHECK((state='Planned' AND native_observation_sha256 IS NULL) OR (state='Committed' AND native_observation_sha256 IS NOT NULL))
        ) WITHOUT ROWID;
        """;
}
