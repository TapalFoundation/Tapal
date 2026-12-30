// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Text;

namespace Tapal.Data.Store.Sqlite;

public static partial class SqliteSchema
{
    public const string MailFutureRoutingMigrationId = "0118_mail_future_routing_ledger";
    public const string MailFutureRoutingBusinessSchemaSql = """
        CREATE TABLE rule_future_activations (
            id TEXT NOT NULL COLLATE BINARY CHECK(typeof(id)='text' AND length(id) BETWEEN 1 AND 32 AND length(CAST(id AS BLOB)) BETWEEN 1 AND 128 AND instr(id,char(0))=0 AND length(id)=32 AND id NOT GLOB '*[^0-9a-f]*' AND id<>'00000000000000000000000000000000'),
            original_activation_id TEXT NOT NULL COLLATE BINARY CHECK(typeof(original_activation_id)='text' AND length(original_activation_id) BETWEEN 1 AND 32 AND length(CAST(original_activation_id AS BLOB)) BETWEEN 1 AND 128 AND instr(original_activation_id,char(0))=0 AND length(original_activation_id)=32 AND original_activation_id NOT GLOB '*[^0-9a-f]*' AND original_activation_id<>'00000000000000000000000000000000'),
            owner_account_id TEXT NOT NULL COLLATE BINARY CHECK(typeof(owner_account_id)='text' AND length(owner_account_id) BETWEEN 1 AND 4096 AND length(CAST(owner_account_id AS BLOB)) BETWEEN 1 AND 16384 AND instr(owner_account_id,char(0))=0),
            source_account_id TEXT NOT NULL COLLATE BINARY CHECK(typeof(source_account_id)='text' AND length(source_account_id) BETWEEN 1 AND 4096 AND length(CAST(source_account_id AS BLOB)) BETWEEN 1 AND 16384 AND instr(source_account_id,char(0))=0),
            source_account_incarnation_id TEXT NOT NULL COLLATE BINARY CHECK(typeof(source_account_incarnation_id)='text' AND length(source_account_incarnation_id) BETWEEN 1 AND 32 AND length(CAST(source_account_incarnation_id AS BLOB)) BETWEEN 1 AND 128 AND instr(source_account_incarnation_id,char(0))=0 AND length(source_account_incarnation_id)=32 AND source_account_incarnation_id NOT GLOB '*[^0-9a-f]*' AND source_account_incarnation_id<>'00000000000000000000000000000000'),
            source_database_epoch TEXT NOT NULL COLLATE BINARY CHECK(typeof(source_database_epoch)='text' AND length(source_database_epoch) BETWEEN 1 AND 32 AND length(CAST(source_database_epoch AS BLOB)) BETWEEN 1 AND 128 AND instr(source_database_epoch,char(0))=0 AND length(source_database_epoch)=32 AND source_database_epoch NOT GLOB '*[^0-9a-f]*'),
            observed_list_id TEXT NOT NULL COLLATE BINARY CHECK(typeof(observed_list_id)='text' AND length(observed_list_id) BETWEEN 1 AND 253 AND length(CAST(observed_list_id AS BLOB)) BETWEEN 1 AND 1012 AND instr(observed_list_id,char(0))=0),
            rule_id TEXT NOT NULL COLLATE BINARY CHECK(typeof(rule_id)='text' AND length(rule_id) BETWEEN 1 AND 8192 AND length(CAST(rule_id AS BLOB)) BETWEEN 1 AND 32768 AND instr(rule_id,char(0))=0),
            rule_fingerprint TEXT NOT NULL COLLATE BINARY CHECK(typeof(rule_fingerprint)='text' AND length(rule_fingerprint) BETWEEN 1 AND 64 AND length(CAST(rule_fingerprint AS BLOB)) BETWEEN 1 AND 256 AND instr(rule_fingerprint,char(0))=0 AND length(rule_fingerprint)=64 AND rule_fingerprint NOT GLOB '*[^0-9a-f]*'),
            provider_kind TEXT NOT NULL COLLATE BINARY CHECK(typeof(provider_kind)='text' AND length(provider_kind) BETWEEN 1 AND 64 AND length(CAST(provider_kind AS BLOB)) BETWEEN 1 AND 256 AND instr(provider_kind,char(0))=0),
            primary_address TEXT NOT NULL COLLATE BINARY CHECK(typeof(primary_address)='text' AND length(primary_address) BETWEEN 1 AND 4096 AND length(CAST(primary_address AS BLOB)) BETWEEN 1 AND 16384 AND instr(primary_address,char(0))=0),
            writer_generation TEXT NOT NULL COLLATE BINARY CHECK(typeof(writer_generation)='text' AND length(writer_generation) BETWEEN 1 AND 32 AND length(CAST(writer_generation AS BLOB)) BETWEEN 1 AND 128 AND instr(writer_generation,char(0))=0 AND length(writer_generation)=32 AND writer_generation NOT GLOB '*[^0-9a-f]*' AND writer_generation<>'00000000000000000000000000000000'),
            imap_authority_sha256 TEXT NOT NULL COLLATE BINARY CHECK(typeof(imap_authority_sha256)='text' AND length(imap_authority_sha256) BETWEEN 1 AND 64 AND length(CAST(imap_authority_sha256 AS BLOB)) BETWEEN 1 AND 256 AND instr(imap_authority_sha256,char(0))=0 AND length(imap_authority_sha256)=64 AND imap_authority_sha256 NOT GLOB '*[^0-9a-f]*'),
            source_folder_id TEXT NOT NULL COLLATE BINARY CHECK(typeof(source_folder_id)='text' AND length(source_folder_id) BETWEEN 1 AND 4096 AND length(CAST(source_folder_id AS BLOB)) BETWEEN 1 AND 16384 AND instr(source_folder_id,char(0))=0),
            source_folder_provider_path TEXT NOT NULL COLLATE BINARY CHECK(typeof(source_folder_provider_path)='text' AND length(source_folder_provider_path) BETWEEN 1 AND 4096 AND length(CAST(source_folder_provider_path AS BLOB)) BETWEEN 1 AND 16384 AND instr(source_folder_provider_path,char(0))=0),
            source_uid_validity INTEGER NOT NULL CHECK(typeof(source_uid_validity)='integer' AND source_uid_validity BETWEEN 1 AND 4294967295),
            activation_uidnext_floor INTEGER NOT NULL CHECK(typeof(activation_uidnext_floor)='integer' AND activation_uidnext_floor BETWEEN 1 AND 4294967295),
            destination_folder_id TEXT NOT NULL COLLATE BINARY CHECK(typeof(destination_folder_id)='text' AND length(destination_folder_id) BETWEEN 1 AND 4096 AND length(CAST(destination_folder_id AS BLOB)) BETWEEN 1 AND 16384 AND instr(destination_folder_id,char(0))=0),
            destination_folder_provider_path TEXT NOT NULL COLLATE BINARY CHECK(typeof(destination_folder_provider_path)='text' AND length(destination_folder_provider_path) BETWEEN 1 AND 4096 AND length(CAST(destination_folder_provider_path AS BLOB)) BETWEEN 1 AND 16384 AND instr(destination_folder_provider_path,char(0))=0),
            destination_uid_validity INTEGER NOT NULL CHECK(typeof(destination_uid_validity)='integer' AND destination_uid_validity BETWEEN 1 AND 4294967295),
            phase INTEGER NOT NULL CHECK(typeof(phase)='integer' AND phase BETWEEN 0 AND 4),
            original_phase INTEGER NOT NULL CHECK(typeof(original_phase)='integer' AND original_phase BETWEEN 0 AND 4),
            revision INTEGER NOT NULL CHECK(typeof(revision)='integer' AND revision BETWEEN 1 AND 9223372036854775806),
            original_revision INTEGER NOT NULL CHECK(typeof(original_revision)='integer' AND original_revision BETWEEN 1 AND 9223372036854775806),
            scanned_through_uid INTEGER NOT NULL CHECK(typeof(scanned_through_uid)='integer' AND scanned_through_uid BETWEEN 0 AND 4294967294),
            high_water_exclusive INTEGER NOT NULL CHECK(typeof(high_water_exclusive)='integer' AND high_water_exclusive BETWEEN 1 AND 4294967295),
            hold_reason INTEGER NOT NULL CHECK(typeof(hold_reason)='integer' AND hold_reason BETWEEN 0 AND 10),
            created_at TEXT NOT NULL COLLATE BINARY CHECK(typeof(created_at)='text' AND length(created_at) BETWEEN 1 AND 33 AND length(CAST(created_at AS BLOB)) BETWEEN 1 AND 132 AND instr(created_at,char(0))=0),
            updated_at TEXT NOT NULL COLLATE BINARY CHECK(typeof(updated_at)='text' AND length(updated_at) BETWEEN 1 AND 33 AND length(CAST(updated_at AS BLOB)) BETWEEN 1 AND 132 AND instr(updated_at,char(0))=0),
            activation_input_sha256 TEXT NOT NULL COLLATE BINARY CHECK(typeof(activation_input_sha256)='text' AND length(activation_input_sha256) BETWEEN 1 AND 64 AND length(CAST(activation_input_sha256 AS BLOB)) BETWEEN 1 AND 256 AND instr(activation_input_sha256,char(0))=0 AND length(activation_input_sha256)=64 AND activation_input_sha256 NOT GLOB '*[^0-9a-f]*'),
            base_file_generation TEXT NOT NULL COLLATE BINARY CHECK(typeof(base_file_generation)='text' AND length(base_file_generation) BETWEEN 1 AND 32 AND length(CAST(base_file_generation AS BLOB)) BETWEEN 1 AND 128 AND instr(base_file_generation,char(0))=0 AND length(base_file_generation)=32 AND base_file_generation NOT GLOB '*[^0-9a-f]*' AND base_file_generation<>'00000000000000000000000000000000'),
            base_file_sha256 TEXT NOT NULL COLLATE BINARY CHECK(typeof(base_file_sha256)='text' AND length(base_file_sha256) BETWEEN 1 AND 64 AND length(CAST(base_file_sha256 AS BLOB)) BETWEEN 1 AND 256 AND instr(base_file_sha256,char(0))=0 AND length(base_file_sha256)=64 AND base_file_sha256 NOT GLOB '*[^0-9a-f]*'),
            preparation_message_id TEXT NOT NULL COLLATE BINARY CHECK(typeof(preparation_message_id)='text' AND length(preparation_message_id) BETWEEN 1 AND 1000 AND length(CAST(preparation_message_id AS BLOB)) BETWEEN 1 AND 4000 AND instr(preparation_message_id,char(0))=0),
            preparation_message_incarnation TEXT NOT NULL COLLATE BINARY CHECK(typeof(preparation_message_incarnation)='text' AND length(preparation_message_incarnation) BETWEEN 1 AND 32 AND length(CAST(preparation_message_incarnation AS BLOB)) BETWEEN 1 AND 128 AND instr(preparation_message_incarnation,char(0))=0 AND length(preparation_message_incarnation)=32 AND preparation_message_incarnation NOT GLOB '*[^0-9a-f]*' AND preparation_message_incarnation<>'00000000000000000000000000000000'),
            preparation_content_witness TEXT NOT NULL COLLATE BINARY CHECK(typeof(preparation_content_witness)='text' AND length(preparation_content_witness) BETWEEN 1 AND 64 AND length(CAST(preparation_content_witness AS BLOB)) BETWEEN 1 AND 256 AND instr(preparation_content_witness,char(0))=0 AND length(preparation_content_witness)=64 AND preparation_content_witness NOT GLOB '*[^0-9a-f]*'),
            preparation_raw_pointer_witness TEXT NOT NULL COLLATE BINARY CHECK(typeof(preparation_raw_pointer_witness)='text' AND length(preparation_raw_pointer_witness) BETWEEN 1 AND 64 AND length(CAST(preparation_raw_pointer_witness AS BLOB)) BETWEEN 1 AND 256 AND instr(preparation_raw_pointer_witness,char(0))=0 AND length(preparation_raw_pointer_witness)=64 AND preparation_raw_pointer_witness NOT GLOB '*[^0-9a-f]*'),
            preparation_raw_mime_sha256 TEXT NOT NULL COLLATE BINARY CHECK(typeof(preparation_raw_mime_sha256)='text' AND length(preparation_raw_mime_sha256) BETWEEN 1 AND 64 AND length(CAST(preparation_raw_mime_sha256 AS BLOB)) BETWEEN 1 AND 256 AND instr(preparation_raw_mime_sha256,char(0))=0 AND length(preparation_raw_mime_sha256)=64 AND preparation_raw_mime_sha256 NOT GLOB '*[^0-9a-f]*'),
            published_file_generation TEXT COLLATE BINARY CHECK(published_file_generation IS NULL OR (typeof(published_file_generation)='text' AND length(published_file_generation) BETWEEN 1 AND 32 AND length(CAST(published_file_generation AS BLOB)) BETWEEN 1 AND 128 AND instr(published_file_generation,char(0))=0 AND length(published_file_generation)=32 AND published_file_generation NOT GLOB '*[^0-9a-f]*' AND published_file_generation<>'00000000000000000000000000000000')),
            published_file_sha256 TEXT COLLATE BINARY CHECK(published_file_sha256 IS NULL OR (typeof(published_file_sha256)='text' AND length(published_file_sha256) BETWEEN 1 AND 64 AND length(CAST(published_file_sha256 AS BLOB)) BETWEEN 1 AND 256 AND instr(published_file_sha256,char(0))=0 AND length(published_file_sha256)=64 AND published_file_sha256 NOT GLOB '*[^0-9a-f]*')),
            page_id TEXT COLLATE BINARY CHECK(page_id IS NULL OR (typeof(page_id)='text' AND length(page_id) BETWEEN 1 AND 32 AND length(CAST(page_id AS BLOB)) BETWEEN 1 AND 128 AND instr(page_id,char(0))=0 AND length(page_id)=32 AND page_id NOT GLOB '*[^0-9a-f]*' AND page_id<>'00000000000000000000000000000000')),
            page_request_sha256 TEXT COLLATE BINARY CHECK(page_request_sha256 IS NULL OR (typeof(page_request_sha256)='text' AND length(page_request_sha256) BETWEEN 1 AND 64 AND length(CAST(page_request_sha256 AS BLOB)) BETWEEN 1 AND 256 AND instr(page_request_sha256,char(0))=0 AND length(page_request_sha256)=64 AND page_request_sha256 NOT GLOB '*[^0-9a-f]*')),
            page_input_sha256 TEXT COLLATE BINARY CHECK(page_input_sha256 IS NULL OR (typeof(page_input_sha256)='text' AND length(page_input_sha256) BETWEEN 1 AND 64 AND length(CAST(page_input_sha256 AS BLOB)) BETWEEN 1 AND 256 AND instr(page_input_sha256,char(0))=0 AND length(page_input_sha256)=64 AND page_input_sha256 NOT GLOB '*[^0-9a-f]*')),
            page_cohort_sha256 TEXT COLLATE BINARY CHECK(page_cohort_sha256 IS NULL OR (typeof(page_cohort_sha256)='text' AND length(page_cohort_sha256) BETWEEN 1 AND 64 AND length(CAST(page_cohort_sha256 AS BLOB)) BETWEEN 1 AND 256 AND instr(page_cohort_sha256,char(0))=0 AND length(page_cohort_sha256)=64 AND page_cohort_sha256 NOT GLOB '*[^0-9a-f]*')),
            page_expected_revision INTEGER CHECK(page_expected_revision IS NULL OR (typeof(page_expected_revision)='integer' AND page_expected_revision BETWEEN 1 AND 9223372036854775806)),
            page_committed_revision INTEGER CHECK(page_committed_revision IS NULL OR (typeof(page_committed_revision)='integer' AND page_committed_revision BETWEEN 1 AND 9223372036854775806)),
            page_after_uid INTEGER CHECK(page_after_uid IS NULL OR (typeof(page_after_uid)='integer' AND page_after_uid BETWEEN 0 AND 4294967294)),
            page_through_uid INTEGER CHECK(page_through_uid IS NULL OR (typeof(page_through_uid)='integer' AND page_through_uid BETWEEN 0 AND 4294967294)),
            page_high_water_exclusive INTEGER CHECK(page_high_water_exclusive IS NULL OR (typeof(page_high_water_exclusive)='integer' AND page_high_water_exclusive BETWEEN 1 AND 4294967295)),
            page_uid_validity INTEGER CHECK(page_uid_validity IS NULL OR (typeof(page_uid_validity)='integer' AND page_uid_validity BETWEEN 1 AND 4294967295)),
            page_requested_span INTEGER CHECK(page_requested_span IS NULL OR (typeof(page_requested_span)='integer' AND page_requested_span BETWEEN 1 AND 256)),
            page_observed_count INTEGER CHECK(page_observed_count IS NULL OR (typeof(page_observed_count)='integer' AND page_observed_count BETWEEN 0 AND 256)),
            PRIMARY KEY(id),
            FOREIGN KEY(owner_account_id) REFERENCES accounts(id) ON DELETE RESTRICT ON UPDATE RESTRICT,
            CHECK(provider_kind='ImapSmtp'),
            CHECK(activation_uidnext_floor<=high_water_exclusive AND scanned_through_uid>=activation_uidnext_floor-1 AND scanned_through_uid<high_water_exclusive),
            CHECK((phase=4) OR (id=original_activation_id AND owner_account_id=source_account_id AND phase=original_phase AND revision=original_revision)),
            CHECK((published_file_generation IS NULL AND published_file_sha256 IS NULL AND phase<>1) OR (published_file_generation IS NOT NULL AND published_file_sha256 IS NOT NULL)),
            CHECK((page_id IS NULL AND page_request_sha256 IS NULL AND page_input_sha256 IS NULL AND page_cohort_sha256 IS NULL AND page_expected_revision IS NULL AND page_committed_revision IS NULL AND page_after_uid IS NULL AND page_through_uid IS NULL AND page_high_water_exclusive IS NULL AND page_uid_validity IS NULL AND page_requested_span IS NULL AND page_observed_count IS NULL) OR (page_id IS NOT NULL AND page_request_sha256 IS NOT NULL AND page_input_sha256 IS NOT NULL AND page_cohort_sha256 IS NOT NULL AND page_expected_revision IS NOT NULL AND page_committed_revision IS NOT NULL AND page_after_uid IS NOT NULL AND page_through_uid IS NOT NULL AND page_high_water_exclusive IS NOT NULL AND page_uid_validity IS NOT NULL AND page_requested_span IS NOT NULL AND page_observed_count IS NOT NULL AND
                page_expected_revision<page_committed_revision AND page_committed_revision<=CASE WHEN phase=4 THEN original_revision ELSE revision END AND
                page_uid_validity=source_uid_validity AND page_after_uid>=activation_uidnext_floor-1 AND
                page_after_uid<page_high_water_exclusive AND page_through_uid=MIN(page_high_water_exclusive-1,page_after_uid+page_requested_span) AND
                page_through_uid<=scanned_through_uid AND page_high_water_exclusive<=high_water_exclusive AND page_observed_count<=page_requested_span)),
            CHECK(length(observed_list_id) BETWEEN 3 AND 253 AND observed_list_id NOT GLOB '*[^A-Za-z0-9._+-]*' AND
                substr(observed_list_id,1,1)<>'.' AND substr(observed_list_id,-1)<>'.' AND instr(observed_list_id,'..')=0 AND instr(observed_list_id,'.')>0)
        ) WITHOUT ROWID;
        CREATE UNIQUE INDEX ix_rule_future_active_list ON rule_future_activations(source_database_epoch,source_account_id,source_account_incarnation_id,source_folder_provider_path,source_uid_validity,observed_list_id COLLATE NOCASE) WHERE phase=1;
        CREATE INDEX ix_rule_future_owner ON rule_future_activations(owner_account_id COLLATE BINARY,id COLLATE BINARY);
        CREATE TABLE rule_future_arrivals (
            activation_id TEXT NOT NULL COLLATE BINARY CHECK(typeof(activation_id)='text' AND length(activation_id) BETWEEN 1 AND 32 AND length(CAST(activation_id AS BLOB)) BETWEEN 1 AND 128 AND instr(activation_id,char(0))=0 AND length(activation_id)=32 AND activation_id NOT GLOB '*[^0-9a-f]*' AND activation_id<>'00000000000000000000000000000000'),
            observed_uid INTEGER NOT NULL CHECK(typeof(observed_uid)='integer' AND observed_uid BETWEEN 1 AND 4294967295),
            original_page_id TEXT NOT NULL COLLATE BINARY CHECK(typeof(original_page_id)='text' AND length(original_page_id) BETWEEN 1 AND 32 AND length(CAST(original_page_id AS BLOB)) BETWEEN 1 AND 128 AND instr(original_page_id,char(0))=0 AND length(original_page_id)=32 AND original_page_id NOT GLOB '*[^0-9a-f]*' AND original_page_id<>'00000000000000000000000000000000'),
            original_page_revision INTEGER NOT NULL CHECK(typeof(original_page_revision)='integer' AND original_page_revision BETWEEN 1 AND 9223372036854775806),
            revision INTEGER NOT NULL CHECK(typeof(revision)='integer' AND revision BETWEEN 1 AND 9223372036854775806),
            original_revision INTEGER NOT NULL CHECK(typeof(original_revision)='integer' AND original_revision BETWEEN 1 AND 9223372036854775806),
            state INTEGER NOT NULL CHECK(typeof(state)='integer' AND state BETWEEN 0 AND 7),
            original_state INTEGER NOT NULL CHECK(typeof(original_state)='integer' AND original_state BETWEEN 0 AND 7),
            source_message_id TEXT COLLATE BINARY CHECK(source_message_id IS NULL OR (typeof(source_message_id)='text' AND length(source_message_id) BETWEEN 1 AND 1000 AND length(CAST(source_message_id AS BLOB)) BETWEEN 1 AND 4000 AND instr(source_message_id,char(0))=0)),
            source_message_incarnation TEXT COLLATE BINARY CHECK(source_message_incarnation IS NULL OR (typeof(source_message_incarnation)='text' AND length(source_message_incarnation) BETWEEN 1 AND 32 AND length(CAST(source_message_incarnation AS BLOB)) BETWEEN 1 AND 128 AND instr(source_message_incarnation,char(0))=0 AND length(source_message_incarnation)=32 AND source_message_incarnation NOT GLOB '*[^0-9a-f]*' AND source_message_incarnation<>'00000000000000000000000000000000')),
            content_witness TEXT COLLATE BINARY CHECK(content_witness IS NULL OR (typeof(content_witness)='text' AND length(content_witness) BETWEEN 1 AND 64 AND length(CAST(content_witness AS BLOB)) BETWEEN 1 AND 256 AND instr(content_witness,char(0))=0 AND length(content_witness)=64 AND content_witness NOT GLOB '*[^0-9a-f]*')),
            raw_pointer_witness TEXT COLLATE BINARY CHECK(raw_pointer_witness IS NULL OR (typeof(raw_pointer_witness)='text' AND length(raw_pointer_witness) BETWEEN 1 AND 64 AND length(CAST(raw_pointer_witness AS BLOB)) BETWEEN 1 AND 256 AND instr(raw_pointer_witness,char(0))=0 AND length(raw_pointer_witness)=64 AND raw_pointer_witness NOT GLOB '*[^0-9a-f]*')),
            raw_mime_sha256 TEXT COLLATE BINARY CHECK(raw_mime_sha256 IS NULL OR (typeof(raw_mime_sha256)='text' AND length(raw_mime_sha256) BETWEEN 1 AND 64 AND length(CAST(raw_mime_sha256 AS BLOB)) BETWEEN 1 AND 256 AND instr(raw_mime_sha256,char(0))=0 AND length(raw_mime_sha256)=64 AND raw_mime_sha256 NOT GLOB '*[^0-9a-f]*')),
            observed_list_id TEXT COLLATE BINARY CHECK(observed_list_id IS NULL OR (typeof(observed_list_id)='text' AND length(observed_list_id) BETWEEN 1 AND 253 AND length(CAST(observed_list_id AS BLOB)) BETWEEN 1 AND 1012 AND instr(observed_list_id,char(0))=0)),
            execution_id TEXT COLLATE BINARY CHECK(execution_id IS NULL OR (typeof(execution_id)='text' AND length(execution_id) BETWEEN 1 AND 32 AND length(CAST(execution_id AS BLOB)) BETWEEN 1 AND 128 AND instr(execution_id,char(0))=0 AND length(execution_id)=32 AND execution_id NOT GLOB '*[^0-9a-f]*' AND execution_id<>'00000000000000000000000000000000')),
            hold_reason INTEGER NOT NULL CHECK(typeof(hold_reason)='integer' AND hold_reason BETWEEN 0 AND 10),
            created_at TEXT NOT NULL COLLATE BINARY CHECK(typeof(created_at)='text' AND length(created_at) BETWEEN 1 AND 33 AND length(CAST(created_at AS BLOB)) BETWEEN 1 AND 132 AND instr(created_at,char(0))=0),
            updated_at TEXT NOT NULL COLLATE BINARY CHECK(typeof(updated_at)='text' AND length(updated_at) BETWEEN 1 AND 33 AND length(CAST(updated_at AS BLOB)) BETWEEN 1 AND 132 AND instr(updated_at,char(0))=0),
            PRIMARY KEY(activation_id,observed_uid),
            FOREIGN KEY(activation_id) REFERENCES rule_future_activations(id) ON DELETE RESTRICT ON UPDATE RESTRICT,
            CHECK((content_witness IS NULL AND raw_pointer_witness IS NULL AND raw_mime_sha256 IS NULL AND observed_list_id IS NULL) OR (content_witness IS NOT NULL AND raw_pointer_witness IS NOT NULL AND raw_mime_sha256 IS NOT NULL AND observed_list_id IS NOT NULL)),
            CHECK((source_message_id IS NULL AND source_message_incarnation IS NULL) OR (source_message_id IS NOT NULL AND source_message_incarnation IS NOT NULL)),
            CHECK(content_witness IS NULL OR source_message_id IS NOT NULL),
            CHECK(state NOT IN (2,3,4,5) OR content_witness IS NOT NULL),
            CHECK((state IN (3,4,5) AND execution_id IS NOT NULL) OR (state NOT IN (3,4,5))),
            CHECK(state=6 OR (state=original_state AND revision=original_revision)),
            CHECK(observed_list_id IS NULL OR (length(observed_list_id) BETWEEN 3 AND 253 AND observed_list_id NOT GLOB '*[^A-Za-z0-9._+-]*' AND
                substr(observed_list_id,1,1)<>'.' AND substr(observed_list_id,-1)<>'.' AND instr(observed_list_id,'..')=0 AND instr(observed_list_id,'.')>0))
        ) WITHOUT ROWID;
        CREATE INDEX ix_rule_future_pending ON rule_future_arrivals(activation_id,state,observed_uid);
        CREATE TRIGGER rule_future_activation_no_replace BEFORE INSERT ON rule_future_activations
        WHEN EXISTS(SELECT 1 FROM rule_future_activations WHERE id=NEW.id)
        BEGIN SELECT RAISE(ABORT,'A future activation identity cannot be replaced.'); END;
        CREATE TRIGGER rule_future_cursor_monotone BEFORE UPDATE ON rule_future_activations
        WHEN NEW.id IS NOT OLD.id OR NEW.original_activation_id IS NOT OLD.original_activation_id OR
             NEW.owner_account_id IS NOT OLD.owner_account_id OR NEW.source_database_epoch IS NOT OLD.source_database_epoch OR
             NEW.activation_uidnext_floor IS NOT OLD.activation_uidnext_floor OR NEW.source_uid_validity IS NOT OLD.source_uid_validity OR
             NEW.source_account_id IS NOT OLD.source_account_id OR
             NEW.source_account_incarnation_id IS NOT OLD.source_account_incarnation_id OR
             NEW.observed_list_id IS NOT OLD.observed_list_id OR
             NEW.rule_id IS NOT OLD.rule_id OR
             NEW.rule_fingerprint IS NOT OLD.rule_fingerprint OR
             NEW.provider_kind IS NOT OLD.provider_kind OR
             NEW.primary_address IS NOT OLD.primary_address OR
             NEW.writer_generation IS NOT OLD.writer_generation OR
             NEW.imap_authority_sha256 IS NOT OLD.imap_authority_sha256 OR
             NEW.source_folder_id IS NOT OLD.source_folder_id OR
             NEW.source_folder_provider_path IS NOT OLD.source_folder_provider_path OR
             NEW.destination_folder_id IS NOT OLD.destination_folder_id OR
             NEW.destination_folder_provider_path IS NOT OLD.destination_folder_provider_path OR
             NEW.destination_uid_validity IS NOT OLD.destination_uid_validity OR
             NEW.activation_input_sha256 IS NOT OLD.activation_input_sha256 OR
             NEW.base_file_generation IS NOT OLD.base_file_generation OR
             NEW.base_file_sha256 IS NOT OLD.base_file_sha256 OR
             NEW.preparation_message_id IS NOT OLD.preparation_message_id OR
             NEW.preparation_message_incarnation IS NOT OLD.preparation_message_incarnation OR
             NEW.preparation_content_witness IS NOT OLD.preparation_content_witness OR
             NEW.preparation_raw_pointer_witness IS NOT OLD.preparation_raw_pointer_witness OR
             NEW.preparation_raw_mime_sha256 IS NOT OLD.preparation_raw_mime_sha256 OR
             NEW.created_at IS NOT OLD.created_at OR
             NEW.scanned_through_uid<OLD.scanned_through_uid OR NEW.high_water_exclusive<OLD.high_water_exclusive OR
             NEW.revision<>OLD.revision+1 OR OLD.phase=4
        BEGIN SELECT RAISE(ABORT,'A future activation cannot change identity, rewind or resume imported history.'); END;
        CREATE TRIGGER rule_future_work_no_replace BEFORE INSERT ON rule_future_arrivals
        WHEN EXISTS(SELECT 1 FROM rule_future_arrivals WHERE activation_id=NEW.activation_id AND observed_uid=NEW.observed_uid)
        BEGIN SELECT RAISE(ABORT,'An observed future UID cannot replace existing work.'); END;
        CREATE TRIGGER rule_future_work_parent BEFORE INSERT ON rule_future_arrivals
        WHEN NOT EXISTS(SELECT 1 FROM rule_future_activations a WHERE a.id=NEW.activation_id AND
            NEW.observed_uid>=a.activation_uidnext_floor AND NEW.observed_uid<=a.scanned_through_uid AND
            ((a.phase=4 AND NEW.state=6) OR (a.phase<>4 AND NEW.state<>6)))
        BEGIN SELECT RAISE(ABORT,'A future UID requires its exact retained parent interval.'); END;
        CREATE TRIGGER rule_future_work_current_update BEFORE UPDATE ON rule_future_arrivals
        WHEN NEW.activation_id IS NOT OLD.activation_id OR NEW.observed_uid IS NOT OLD.observed_uid OR
            NEW.original_page_id IS NOT OLD.original_page_id OR NEW.original_page_revision IS NOT OLD.original_page_revision OR
            NEW.created_at IS NOT OLD.created_at OR NEW.revision<>OLD.revision+1 OR
            NEW.original_revision<>NEW.revision OR NEW.original_state<>NEW.state OR OLD.state=6
        BEGIN SELECT RAISE(ABORT,'A future UID cannot change its original coordinates or resume imported history.'); END;
        CREATE TRIGGER rule_future_work_delete BEFORE DELETE ON rule_future_arrivals
        WHEN OLD.state<>2 AND NOT EXISTS(SELECT 1 FROM rule_future_activations a
            JOIN account_removal_intents removal ON removal.account_id=a.owner_account_id
            WHERE a.id=OLD.activation_id AND removal.stage='DeletingLocal')
        BEGIN SELECT RAISE(ABORT,'Pending or unknown future work cannot be evicted for capacity.'); END;
        CREATE TRIGGER rule_future_activation_delete BEFORE DELETE ON rule_future_activations
        WHEN NOT EXISTS(SELECT 1 FROM account_removal_intents removal
            WHERE removal.account_id=OLD.owner_account_id AND removal.stage='DeletingLocal')
        BEGIN SELECT RAISE(ABORT,'Retained activation identities cannot be evicted or reused for capacity.'); END;
        """;

    public const string MailFutureRoutingRestore118SchemaSql = """
        CREATE TABLE restore_import_items_v10 (
            attempt_id TEXT NOT NULL COLLATE BINARY REFERENCES restore_import_attempts(id) ON DELETE RESTRICT,
            manifest_ordinal INTEGER NOT NULL CHECK(typeof(manifest_ordinal)='integer' AND manifest_ordinal>=0 AND manifest_ordinal<=999999),
            item_id TEXT NOT NULL COLLATE BINARY CHECK(typeof(item_id)='text' AND length(item_id)=64 AND item_id NOT GLOB '*[^0-9a-f]*'),
            payload_kind INTEGER NOT NULL CHECK(typeof(payload_kind)='integer' AND payload_kind>=0 AND payload_kind<=255),
            payload_schema INTEGER NOT NULL CHECK(typeof(payload_schema)='integer' AND payload_schema>=0 AND payload_schema<=2147483647),
            plaintext_length INTEGER NOT NULL CHECK(typeof(plaintext_length)='integer' AND plaintext_length>=0 AND plaintext_length<=68719476736),
            plaintext_sha256 TEXT NOT NULL COLLATE BINARY CHECK(typeof(plaintext_sha256)='text' AND length(plaintext_sha256)=64 AND plaintext_sha256 NOT GLOB '*[^0-9a-f]*'),
            state TEXT NOT NULL CHECK(state IN ('Planned','Imported','Quarantined','ValidatedControl','ValidatedEmpty')),
            source_id INTEGER CHECK(source_id IS NULL OR (typeof(source_id)='integer' AND source_id>=0 AND source_id<=65535)),
            payload_group INTEGER CHECK(payload_group IS NULL OR (typeof(payload_group)='integer' AND payload_group>=1 AND payload_group<=4294967295)),
            source_table_ordinal INTEGER CHECK(source_table_ordinal IS NULL OR (typeof(source_table_ordinal)='integer' AND source_table_ordinal>=0 AND source_table_ordinal<=130)),
            source_catalog INTEGER CHECK(source_catalog IS NULL OR (typeof(source_catalog)='integer' AND source_catalog>=94 AND source_catalog<=118)),
            delivered_rows INTEGER NOT NULL CHECK(typeof(delivered_rows)='integer' AND delivered_rows>=0 AND delivered_rows<=9223372036854775806),
            CHECK(source_table_ordinal IS NULL OR source_table_ordinal<=128 OR (source_catalog IS NOT NULL AND source_catalog=118)),
            PRIMARY KEY(attempt_id,manifest_ordinal)
        ) WITHOUT ROWID;
        CREATE TABLE restore_import_quarantine_items_v10 (
            attempt_id TEXT NOT NULL COLLATE BINARY,
            manifest_ordinal INTEGER NOT NULL CHECK(typeof(manifest_ordinal)='integer' AND manifest_ordinal>=0 AND manifest_ordinal<=999999),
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
            FOREIGN KEY(attempt_id,manifest_ordinal) REFERENCES restore_import_items_v10(attempt_id,manifest_ordinal) ON DELETE RESTRICT,
            CHECK((state='Planned' AND native_observation_sha256 IS NULL) OR (state='Committed' AND native_observation_sha256 IS NOT NULL))
        ) WITHOUT ROWID;
        CREATE TABLE restore_import_item_observations_v10 (
            attempt_id TEXT NOT NULL COLLATE BINARY,
            manifest_ordinal INTEGER NOT NULL CHECK(typeof(manifest_ordinal)='integer' AND manifest_ordinal BETWEEN 0 AND 999999),
            evidence_format INTEGER NOT NULL CHECK(typeof(evidence_format)='integer' AND evidence_format=10),
            source_id INTEGER NOT NULL CHECK(typeof(source_id)='integer' AND source_id BETWEEN 0 AND 65535),
            payload_group INTEGER NOT NULL CHECK(typeof(payload_group)='integer' AND payload_group BETWEEN 1 AND 4294967295),
            source_table_ordinal INTEGER NOT NULL CHECK(typeof(source_table_ordinal)='integer' AND source_table_ordinal BETWEEN 0 AND 130),
            known_table_id INTEGER NOT NULL CHECK(typeof(known_table_id)='integer' AND known_table_id BETWEEN 0 AND 131),
            source_catalog INTEGER NOT NULL CHECK(typeof(source_catalog)='integer' AND source_catalog BETWEEN 94 AND 118),
            text_encoding INTEGER NOT NULL CHECK(typeof(text_encoding)='integer' AND text_encoding BETWEEN 0 AND 2),
            schema_sha256 TEXT NOT NULL COLLATE BINARY CHECK(typeof(schema_sha256)='text' AND length(schema_sha256)=64 AND schema_sha256 NOT GLOB '*[^0-9a-f]*'),
            delivered_rows INTEGER NOT NULL CHECK(typeof(delivered_rows)='integer' AND delivered_rows BETWEEN 0 AND 9223372036854775806),
            PRIMARY KEY(attempt_id,manifest_ordinal),
            CHECK((source_catalog<=117 AND source_table_ordinal<=128 AND known_table_id<=129) OR (source_catalog=118 AND ((known_table_id<=129 AND source_table_ordinal<=128) OR (known_table_id=130 AND source_table_ordinal=129) OR (known_table_id=131 AND source_table_ordinal=130)))),
            UNIQUE(attempt_id,manifest_ordinal,source_id,payload_group,source_table_ordinal,known_table_id,source_catalog),
            FOREIGN KEY(attempt_id,manifest_ordinal) REFERENCES restore_import_items_v10(attempt_id,manifest_ordinal) ON DELETE RESTRICT
        ) WITHOUT ROWID;
        CREATE TABLE restore_import_typed_identity_maps_v10 (
            attempt_id TEXT NOT NULL COLLATE BINARY,
            manifest_ordinal INTEGER NOT NULL CHECK(typeof(manifest_ordinal)='integer' AND manifest_ordinal BETWEEN 0 AND 999999),
            page_ordinal INTEGER NOT NULL CHECK(typeof(page_ordinal)='integer' AND page_ordinal BETWEEN 0 AND 9223372036854775806),
            row_ordinal INTEGER NOT NULL CHECK(typeof(row_ordinal)='integer' AND row_ordinal BETWEEN 0 AND 9223372036854775806),
            evidence_format INTEGER NOT NULL CHECK(typeof(evidence_format)='integer' AND evidence_format=10),
            source_id INTEGER NOT NULL CHECK(typeof(source_id)='integer' AND source_id BETWEEN 0 AND 65535),
            payload_group INTEGER NOT NULL CHECK(typeof(payload_group)='integer' AND payload_group BETWEEN 1 AND 4294967295),
            source_table_ordinal INTEGER NOT NULL CHECK(typeof(source_table_ordinal)='integer' AND source_table_ordinal BETWEEN 0 AND 130),
            known_table_id INTEGER NOT NULL CHECK(typeof(known_table_id)='integer' AND known_table_id BETWEEN 0 AND 131),
            source_catalog INTEGER NOT NULL CHECK(typeof(source_catalog)='integer' AND source_catalog BETWEEN 94 AND 118),
            source_row_id INTEGER,
            kind INTEGER NOT NULL CHECK(typeof(kind)='integer' AND kind BETWEEN 1 AND 11 AND (kind IN (8,9,10,11) OR source_catalog>=100)),
            source_lifetime_state TEXT NOT NULL COLLATE BINARY CHECK(source_lifetime_state IN ('Captured','Unavailable')),
            original_id TEXT NOT NULL COLLATE BINARY CHECK(typeof(original_id)='text' AND length(original_id) BETWEEN 1 AND 65536 AND instr(original_id,char(0))=0),
            original_incarnation TEXT COLLATE BINARY,
            original_revision INTEGER,
            original_parent_id TEXT COLLATE BINARY CHECK(original_parent_id IS NULL OR (typeof(original_parent_id)='text' AND ((kind<=7 AND length(original_parent_id)=32 AND original_parent_id NOT GLOB '*[^0-9a-f]*' AND original_parent_id<>'00000000000000000000000000000000') OR (kind IN (9,10,11) AND length(original_parent_id) BETWEEN 1 AND 65536 AND instr(original_parent_id,char(0))=0)))),
            original_removed INTEGER NOT NULL CHECK(typeof(original_removed)='integer' AND original_removed BETWEEN 0 AND 1),
            target_epoch TEXT NOT NULL COLLATE BINARY CHECK(typeof(target_epoch)='text' AND length(target_epoch)=32 AND target_epoch NOT GLOB '*[^0-9a-f]*' AND target_epoch<>'00000000000000000000000000000000'),
            target_namespace TEXT COLLATE BINARY CHECK(target_namespace IS NULL OR (typeof(target_namespace)='text' AND length(target_namespace)=32 AND target_namespace NOT GLOB '*[^0-9a-f]*' AND target_namespace<>'00000000000000000000000000000000')),
            target_id TEXT NOT NULL COLLATE BINARY CHECK(typeof(target_id)='text' AND length(target_id) BETWEEN 1 AND 65536 AND instr(target_id,char(0))=0),
            target_lifetime_state TEXT NOT NULL COLLATE BINARY CHECK(target_lifetime_state IN ('Captured','Unavailable')),
            target_incarnation TEXT COLLATE BINARY,
            target_revision INTEGER,
            target_parent_id TEXT COLLATE BINARY,
            PRIMARY KEY(attempt_id,manifest_ordinal,page_ordinal,row_ordinal),
            CHECK((source_catalog<=117 AND source_table_ordinal<=128 AND known_table_id<=129 AND kind<=10) OR (source_catalog=118 AND ((kind<=10 AND known_table_id<=129 AND source_table_ordinal<=128) OR (kind=11 AND known_table_id=130 AND source_table_ordinal=129)))),
            UNIQUE(attempt_id,source_id,source_table_ordinal,page_ordinal,row_ordinal),
            FOREIGN KEY(attempt_id,manifest_ordinal,source_id,payload_group,source_table_ordinal,known_table_id,source_catalog) REFERENCES restore_import_item_observations_v10(attempt_id,manifest_ordinal,source_id,payload_group,source_table_ordinal,known_table_id,source_catalog) ON DELETE RESTRICT,
            CHECK((kind=11 AND source_catalog=118 AND known_table_id=130 AND source_table_ordinal=129 AND source_lifetime_state='Unavailable' AND original_incarnation IS NULL AND original_revision IS NULL AND original_parent_id IS NOT NULL AND original_removed=0 AND target_namespace IS NULL AND source_row_id IS NULL) OR (kind BETWEEN 1 AND 5 AND source_lifetime_state='Captured' AND typeof(original_incarnation)='text' AND length(original_incarnation)=32 AND original_incarnation NOT GLOB '*[^0-9a-f]*' AND original_incarnation<>'00000000000000000000000000000000' AND typeof(original_revision)='integer' AND original_revision>=0 AND length(original_id)<=1000 AND length(target_id)<=1000) OR (kind=6 AND known_table_id=13 AND source_lifetime_state='Unavailable' AND original_incarnation IS NULL AND original_revision IS NULL AND original_parent_id IS NULL AND original_removed=0 AND target_namespace IS NULL AND target_id IS original_id AND source_row_id IS NOT NULL) OR (kind=7 AND known_table_id=15 AND source_lifetime_state='Unavailable' AND original_incarnation IS NULL AND original_revision IS NULL AND original_parent_id IS NULL AND original_removed=0 AND target_namespace IS NULL AND source_row_id IS NOT NULL) OR (kind IN (8,9,10) AND source_lifetime_state='Unavailable' AND original_incarnation IS NULL AND original_revision IS NULL AND original_removed=0 AND target_namespace IS NULL AND source_row_id IS NOT NULL AND ((kind=8 AND original_parent_id IS NULL) OR (kind IN (9,10) AND original_parent_id IS NOT NULL)))),
            CHECK((kind=11 AND source_catalog=118 AND known_table_id=130 AND source_table_ordinal=129) OR (kind=1 AND known_table_id=91) OR (kind=2 AND known_table_id=92) OR (kind=3 AND known_table_id=93) OR (kind=4 AND known_table_id=94) OR (kind=5 AND known_table_id=88) OR (kind=6 AND known_table_id=13) OR (kind=7 AND known_table_id=15) OR (kind=8 AND known_table_id=6) OR (kind=9 AND known_table_id=20) OR (kind=10 AND known_table_id=55)),
            CHECK((kind=11 AND length(original_id)=32 AND original_id NOT GLOB '*[^0-9a-f]*' AND original_id<>'00000000000000000000000000000000' AND length(target_id)=32 AND target_id NOT GLOB '*[^0-9a-f]*' AND target_id<>'00000000000000000000000000000000' AND target_id<>original_id) OR (kind=5 AND target_namespace IS NULL AND original_parent_id IS NULL AND substr(target_id,1,8)='journal-' AND length(target_id)=40 AND substr(target_id,9) NOT GLOB '*[^0-9a-f]*') OR (kind BETWEEN 1 AND 4 AND target_namespace IS NOT NULL AND length(original_id)=32 AND original_id NOT GLOB '*[^0-9a-f]*' AND original_id<>'00000000000000000000000000000000' AND length(target_id)=32 AND target_id NOT GLOB '*[^0-9a-f]*' AND target_id<>'00000000000000000000000000000000') OR kind=6 OR (kind=7 AND substr(target_id,1,8)='contact-' AND length(target_id)=40 AND substr(target_id,9) NOT GLOB '*[^0-9a-f]*' AND target_id<>original_id) OR (kind IN (8,9,10) AND length(target_id)=32 AND target_id NOT GLOB '*[^0-9a-f]*' AND target_id<>'00000000000000000000000000000000' AND target_id<>original_id)),
            CHECK((kind=11 AND target_lifetime_state='Unavailable' AND target_incarnation IS NULL AND target_revision IS NULL) OR (kind BETWEEN 1 AND 6 AND target_lifetime_state='Captured' AND typeof(target_incarnation)='text' AND length(target_incarnation)=32 AND target_incarnation NOT GLOB '*[^0-9a-f]*' AND target_incarnation<>'00000000000000000000000000000000' AND typeof(target_revision)='integer' AND target_revision=0) OR (kind IN (7,8,9) AND target_lifetime_state='Unavailable' AND target_incarnation IS NULL AND target_revision IS NULL) OR (kind=10 AND target_lifetime_state='Captured' AND typeof(target_incarnation)='text' AND length(target_incarnation)=32 AND target_incarnation NOT GLOB '*[^0-9a-f]*' AND target_revision IS NULL)),
            CHECK((kind NOT IN (9,10,11) AND target_parent_id IS NULL) OR (kind IN (9,10,11) AND typeof(target_parent_id)='text' AND length(target_parent_id)=32 AND target_parent_id NOT GLOB '*[^0-9a-f]*' AND target_parent_id<>'00000000000000000000000000000000'))
        ) WITHOUT ROWID;
        """;

    public static string BuildMailFutureRoutingMigrationSql()
    {
        // Same encrypted main DB, original FK-on migration transaction. The
        // existing attempts parent and all historical helpers remain literal.
        string[] tables = ["restore_import_items_v10", "restore_import_quarantine_items_v10",
            "restore_import_item_observations_v10", "restore_import_typed_identity_maps_v10"];
        var sql = new StringBuilder();
        foreach (var table in tables) sql.Append("CREATE TABLE tapal_").Append(table).Append("_snapshot118 AS SELECT * FROM ").Append(table).AppendLine(";");
        foreach (var table in tables.Reverse()) sql.Append("DROP TABLE ").Append(table).AppendLine(";");
        sql.AppendLine(MailFutureRoutingRestore118SchemaSql);
        foreach (var table in tables) sql.Append("INSERT INTO ").Append(table).Append(" SELECT * FROM tapal_").Append(table).AppendLine("_snapshot118;");
        foreach (var table in tables.Reverse()) sql.Append("DROP TABLE tapal_").Append(table).AppendLine("_snapshot118;");
        sql.AppendLine(MailFutureRoutingBusinessSchemaSql);
        sql.AppendLine(BuildMailFutureRoutingPreview118MigrationSql());
        return sql.ToString();
    }
    // Fixed trusted compiled-statement boundaries only, never caller SQL or a
    // second SQL parser. Old96/97 migration literals stay byte-for-byte intact.
    public static string BuildMailFutureRoutingPreview118TableSchema()
    {
        const string marker="CREATE TRIGGER rule_original_capture_guard_legacy_insert";
        var source=RuleOriginalPreviewCaptureMigrationSql;
        var at=source.IndexOf(marker,StringComparison.Ordinal);
        if(at<0 || at!=source.LastIndexOf(marker,StringComparison.Ordinal))
            throw new InvalidOperationException("The original preview schema boundary changed.");
        return source[..at].Replace("AND format_version = 2)","AND format_version IN (2,5))",StringComparison.Ordinal);
    }
    public static string BuildMailFutureRoutingPreview118TriggerSchema()
    {
        const string capture="CREATE TRIGGER rule_original_capture_guard_legacy_insert";
        const string insert="CREATE TRIGGER rule_original_undo_insert_guard ";
        const string next="CREATE TRIGGER rule_original_undo_immutable ";
        const string tail="CREATE TRIGGER rule_original_undo_guard_legacy ";
        var oldCapture=RuleOriginalPreviewCaptureMigrationSql;var undo=RuleOriginalUndoMigrationSql;
        var c=oldCapture.IndexOf(capture,StringComparison.Ordinal);var i=undo.IndexOf(insert,StringComparison.Ordinal);
        var n=undo.IndexOf(next,StringComparison.Ordinal);var t=undo.IndexOf(tail,StringComparison.Ordinal);
        if(c<0 || i<0 || n<=i || t<=n) throw new InvalidOperationException("The original preview guard boundaries changed.");
        return oldCapture[c..]+"\n"+undo[i..n]+"\n"+undo[t..];
    }
    public static string BuildMailFutureRoutingPreview118MigrationSql()
    {
        // All13 original columns/rows copied with all9 guards temporarily
        // absent INSIDE the original FK-on transaction. In particular, copying
        // historical captures cannot increment the original journal head.
        string[] guards=["rule_original_capture_guard_legacy_insert","rule_original_capture_guard_insert",
            "rule_original_capture_immutable","rule_original_capture_no_delete","rule_original_capture_head_insert",
            "rule_original_capture_head_terminal","rule_original_undo_insert_guard",
            "rule_original_undo_guard_legacy","rule_original_undo_guard_capture"];
        var sql=new StringBuilder();
        foreach(var guard in guards) sql.Append("DROP TRIGGER ").Append(guard).AppendLine(";");
        sql.AppendLine("CREATE TABLE tapal_rule_original_preview_snapshot118 AS SELECT * FROM rule_original_preview_captures;");
        sql.AppendLine("DROP TABLE rule_original_preview_captures;");
        sql.AppendLine(BuildMailFutureRoutingPreview118TableSchema());
        sql.AppendLine("INSERT INTO rule_original_preview_captures SELECT * FROM tapal_rule_original_preview_snapshot118;");
        sql.AppendLine(BuildMailFutureRoutingPreview118TriggerSchema());
        sql.AppendLine("DROP TABLE tapal_rule_original_preview_snapshot118;");
        return sql.ToString();
    }

}
