// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Globalization;
using Tapal.Core.Domain;

namespace Tapal.Data.Store.Sqlite;

public static partial class SqliteSchema
{
    public const string MailCleaningCohortsMigrationId = MailCleaningCohortStorageFormat.MigrationId;

    // Root-selected retained field maxima; these are not SQLite physical or heap reservations.
    public static string BuildMailCleaningCohorts121TableSchema()
    {
        var budget = MailCleaningCohortStorageFormat.SelectedBudget;
        return """
        CREATE TABLE mail_cleaning_cohorts (
            id TEXT PRIMARY KEY NOT NULL CHECK(length(id)=32),
            owner_account_id TEXT NOT NULL REFERENCES accounts(id) ON DELETE RESTRICT,
            source_epoch TEXT NOT NULL CHECK(length(source_epoch)=32),
            source_account_id TEXT NOT NULL,
            source_account_incarnation TEXT NOT NULL CHECK(length(source_account_incarnation)=32),
            source_account_generation TEXT NOT NULL CHECK(length(source_account_generation)=32),
            source_provider_kind TEXT NOT NULL,
            source_folder_id TEXT NOT NULL,
            observed_list_id TEXT NOT NULL,
            membership_sha256 TEXT NOT NULL CHECK(length(membership_sha256)=64),
            frozen_count INTEGER NOT NULL CHECK(typeof(frozen_count)='integer' AND (frozen_count BETWEEN 0 AND $MEMBERS$)),
            folder_count INTEGER NOT NULL CHECK(typeof(folder_count)='integer' AND (folder_count>=frozen_count)),
            unknown_list_count INTEGER NOT NULL CHECK(typeof(unknown_list_count)='integer' AND (unknown_list_count BETWEEN 0 AND folder_count)),
            revision INTEGER NOT NULL CHECK(typeof(revision)='integer' AND (revision>0)),
            review_generation INTEGER NOT NULL CHECK(typeof(review_generation)='integer' AND (review_generation>=0)),
            review_sha256 TEXT CHECK(review_sha256 IS NULL OR length(review_sha256)=64),
            reviewed_count INTEGER NOT NULL DEFAULT 0 CHECK(typeof(reviewed_count)='integer' AND (reviewed_count BETWEEN 0 AND frozen_count)),
            eligible_count INTEGER NOT NULL DEFAULT 0 CHECK(typeof(eligible_count)='integer' AND (eligible_count BETWEEN 0 AND reviewed_count)),
            protected_count INTEGER NOT NULL DEFAULT 0 CHECK(typeof(protected_count)='integer' AND (protected_count BETWEEN 0 AND reviewed_count)),
            unknown_count INTEGER NOT NULL DEFAULT 0 CHECK(typeof(unknown_count)='integer' AND (unknown_count BETWEEN 0 AND reviewed_count)),
            changed_count INTEGER NOT NULL DEFAULT 0 CHECK(typeof(changed_count)='integer' AND (changed_count BETWEEN 0 AND reviewed_count)),
            destination_folder_id TEXT,
            destination_provider_path TEXT,
            destination_display_name TEXT,
            uses_published_headers INTEGER NOT NULL CHECK(typeof(uses_published_headers)='integer' AND (uses_published_headers IN(0,1))),
            phase TEXT NOT NULL CHECK(phase IN('Frozen','Reviewing','ReviewComplete','Approved','Paused','Held','Terminal','ImportedInert')),
            header_bytes INTEGER NOT NULL CHECK(typeof(header_bytes)='integer' AND (header_bytes BETWEEN 0 AND $PARENT_BYTES$)),
            member_bytes INTEGER NOT NULL DEFAULT 0 CHECK(typeof(member_bytes)='integer' AND (member_bytes BETWEEN 0 AND $MEMBER_BYTES$)),
            intent_bytes INTEGER NOT NULL DEFAULT 0 CHECK(typeof(intent_bytes)='integer' AND (intent_bytes BETWEEN 0 AND $INTENT_BYTES$)),
            receipt_bytes INTEGER NOT NULL DEFAULT 0 CHECK(typeof(receipt_bytes)='integer' AND (receipt_bytes BETWEEN 0 AND $RECEIPT_BYTES$)),
            original_cohort_id TEXT,
            original_database_epoch TEXT,
            original_revision INTEGER CHECK(original_revision IS NULL OR (typeof(original_revision)='integer' AND original_revision>0)),
            original_phase TEXT CHECK(original_phase IS NULL OR original_phase IN('Frozen','Reviewing','ReviewComplete','Approved','Paused','Held','Terminal','ImportedInert')),
            CHECK(eligible_count+protected_count+unknown_count+changed_count=reviewed_count),
            CHECK((phase='ImportedInert' AND original_phase IS NOT NULL AND original_revision IS NOT NULL) OR
                (phase!='ImportedInert' AND original_phase IS NULL AND original_revision IS NULL)),
            CHECK((destination_folder_id IS NULL AND destination_provider_path IS NULL AND destination_display_name IS NULL) OR
                (destination_folder_id IS NOT NULL AND destination_provider_path IS NOT NULL AND destination_display_name IS NOT NULL)),
            CHECK(phase NOT IN('ReviewComplete','Approved') OR
                (reviewed_count=frozen_count AND review_sha256 IS NOT NULL))
        ) WITHOUT ROWID;
        CREATE TABLE mail_cleaning_cohort_members (
            cohort_id TEXT NOT NULL REFERENCES mail_cleaning_cohorts(id) ON DELETE RESTRICT,
            ordinal INTEGER NOT NULL CHECK(typeof(ordinal)='integer' AND (ordinal>=0)),
            message_id TEXT NOT NULL,
            message_incarnation TEXT NOT NULL CHECK(length(message_incarnation)=32),
            review_generation INTEGER NOT NULL DEFAULT 0 CHECK(typeof(review_generation)='integer' AND (review_generation>=0)),
            review_state TEXT NOT NULL DEFAULT 'Unreviewed' CHECK(review_state IN('Unreviewed','Eligible','Protected','Unknown','ChangedMissing')),
            review_sha256 TEXT CHECK(review_sha256 IS NULL OR length(review_sha256)=64),
            batch_id TEXT,
            operation_id TEXT CHECK(operation_id IS NULL OR length(operation_id) BETWEEN 32 AND 40),
            outcome TEXT NOT NULL DEFAULT 'Unentered' CHECK(outcome IN('Unentered','Excluded','LocalCommitted','ProviderQueued','NoEffect','EffectUnconfirmed')),
            queue_operation_id TEXT,
            committed_placement_generation TEXT,
            physical_settlement_known INTEGER NOT NULL DEFAULT 0 CHECK(typeof(physical_settlement_known)='integer' AND (physical_settlement_known IN(0,1))),
            cleanup_held INTEGER NOT NULL DEFAULT 0 CHECK(typeof(cleanup_held)='integer' AND (cleanup_held IN(0,1))),
            PRIMARY KEY(cohort_id,ordinal),
            UNIQUE(cohort_id,message_id,message_incarnation),
            CHECK(review_state='Unreviewed' OR review_sha256 IS NOT NULL),
            CHECK(outcome!='ProviderQueued' OR queue_operation_id IS NOT NULL),
            CHECK(outcome NOT IN('LocalCommitted','ProviderQueued') OR committed_placement_generation IS NOT NULL)
        ) WITHOUT ROWID;
        CREATE TABLE mail_cleaning_cohort_batches (
            cohort_id TEXT NOT NULL REFERENCES mail_cleaning_cohorts(id) ON DELETE RESTRICT,
            id TEXT NOT NULL CHECK(length(id)=32),
            first_ordinal INTEGER NOT NULL CHECK(typeof(first_ordinal)='integer' AND (first_ordinal>=0)),
            member_count INTEGER NOT NULL CHECK(typeof(member_count)='integer' AND (member_count BETWEEN 1 AND 256)),
            parent_revision INTEGER NOT NULL CHECK(typeof(parent_revision)='integer' AND (parent_revision>0)),
            review_generation INTEGER NOT NULL CHECK(typeof(review_generation)='integer' AND (review_generation>0)),
            membership_sha256 TEXT NOT NULL CHECK(length(membership_sha256)=64),
            review_sha256 TEXT NOT NULL CHECK(length(review_sha256)=64),
            destination_folder_id TEXT NOT NULL,
            destination_provider_path TEXT NOT NULL,
            uses_published_headers INTEGER NOT NULL CHECK(typeof(uses_published_headers)='integer' AND (uses_published_headers IN(0,1))),
            intent_sha256 TEXT NOT NULL CHECK(length(intent_sha256)=64),
            intent_json BLOB CHECK(intent_json IS NULL OR length(intent_json)<=4194304),
            receipt_sha256 TEXT CHECK(receipt_sha256 IS NULL OR length(receipt_sha256)=64),
            receipt_json BLOB CHECK(receipt_json IS NULL OR length(receipt_json)<=16777216),
            phase TEXT NOT NULL CHECK(phase IN('Reserved','PublicationKnown','Entered','Settling','Settled','Held','ImportedInert')),
            revision INTEGER NOT NULL CHECK(typeof(revision)='integer' AND (revision>0)),
            file_publication_known INTEGER NOT NULL DEFAULT 0 CHECK(typeof(file_publication_known)='integer' AND (file_publication_known IN(0,1))),
            physical_settlement_known INTEGER NOT NULL DEFAULT 0 CHECK(typeof(physical_settlement_known)='integer' AND (physical_settlement_known IN(0,1))),
            file_retirement_known INTEGER NOT NULL DEFAULT 0 CHECK(typeof(file_retirement_known)='integer' AND (file_retirement_known IN(0,1))),
            original_phase TEXT CHECK(original_phase IS NULL OR original_phase IN('Reserved','PublicationKnown','Entered','Settling','Settled','Held','ImportedInert')),
            header_bytes INTEGER NOT NULL CHECK(typeof(header_bytes)='integer' AND (header_bytes BETWEEN 0 AND $BATCH_BYTES$)),
            PRIMARY KEY(cohort_id,id),
            CHECK((phase='ImportedInert' AND original_phase IS NOT NULL) OR (phase!='ImportedInert' AND original_phase IS NULL)),
            CHECK(phase!='Settled' OR (receipt_json IS NOT NULL AND receipt_sha256 IS NOT NULL AND physical_settlement_known=1 AND file_retirement_known=1))
        ) WITHOUT ROWID;
        CREATE INDEX mail_cleaning_cohorts_owner ON mail_cleaning_cohorts(owner_account_id,phase,id);
        CREATE INDEX mail_cleaning_cohort_batches_phase ON mail_cleaning_cohort_batches(cohort_id,phase,first_ordinal);
        CREATE TRIGGER mail_cleaning_cohort_coordinates_immutable
        BEFORE UPDATE ON mail_cleaning_cohort_members
        WHEN NEW.cohort_id IS NOT OLD.cohort_id OR NEW.ordinal IS NOT OLD.ordinal OR
             NEW.message_id IS NOT OLD.message_id OR NEW.message_incarnation IS NOT OLD.message_incarnation OR
             (OLD.operation_id IS NOT NULL AND NEW.operation_id IS NOT OLD.operation_id) OR
             (OLD.outcome IN('LocalCommitted','ProviderQueued','NoEffect') AND NEW.outcome IS NOT OLD.outcome) OR
             (OLD.queue_operation_id IS NOT NULL AND NEW.queue_operation_id IS NOT OLD.queue_operation_id) OR
             (OLD.committed_placement_generation IS NOT NULL AND NEW.committed_placement_generation IS NOT OLD.committed_placement_generation)
        BEGIN SELECT RAISE(ABORT,'Frozen Cleaning membership cannot be rebound.'); END;
        CREATE TRIGGER mail_cleaning_cohort_source_immutable
        BEFORE UPDATE ON mail_cleaning_cohorts
        WHEN NEW.id IS NOT OLD.id OR NEW.owner_account_id IS NOT OLD.owner_account_id OR
             NEW.source_epoch IS NOT OLD.source_epoch OR NEW.source_account_id IS NOT OLD.source_account_id OR
             NEW.source_account_incarnation IS NOT OLD.source_account_incarnation OR
             NEW.source_account_generation IS NOT OLD.source_account_generation OR
             NEW.source_provider_kind IS NOT OLD.source_provider_kind OR NEW.source_folder_id IS NOT OLD.source_folder_id OR
             NEW.observed_list_id IS NOT OLD.observed_list_id OR NEW.membership_sha256 IS NOT OLD.membership_sha256 OR
             NEW.frozen_count IS NOT OLD.frozen_count OR
             (OLD.phase='ImportedInert' AND NEW.phase IS NOT OLD.phase)
        BEGIN SELECT RAISE(ABORT,'Frozen Cleaning source cannot be rebound.'); END;
        CREATE TRIGGER mail_cleaning_cohort_batch_range_guard
        BEFORE INSERT ON mail_cleaning_cohort_batches
        WHEN NEW.phase!='ImportedInert' AND
             (NOT EXISTS(SELECT 1 FROM mail_cleaning_cohorts p WHERE p.id=NEW.cohort_id AND
                 p.phase='Approved' AND p.revision=NEW.parent_revision AND p.review_generation=NEW.review_generation AND
                 p.membership_sha256=NEW.membership_sha256 AND p.review_sha256=NEW.review_sha256 AND
                 NEW.first_ordinal<=p.frozen_count-NEW.member_count) OR
              EXISTS(SELECT 1 FROM mail_cleaning_cohort_batches b WHERE b.cohort_id=NEW.cohort_id AND
                 b.phase NOT IN('ImportedInert','Settled') AND NEW.first_ordinal<b.first_ordinal+b.member_count AND
                 b.first_ordinal<NEW.first_ordinal+NEW.member_count))
        BEGIN SELECT RAISE(ABORT,'The exact frozen Cleaning child range is unavailable.'); END;
        CREATE TRIGGER mail_cleaning_cohort_batch_identity_immutable
        BEFORE UPDATE ON mail_cleaning_cohort_batches
        WHEN NEW.cohort_id IS NOT OLD.cohort_id OR NEW.id IS NOT OLD.id OR NEW.first_ordinal IS NOT OLD.first_ordinal OR
             NEW.member_count IS NOT OLD.member_count OR NEW.parent_revision IS NOT OLD.parent_revision OR
             NEW.review_generation IS NOT OLD.review_generation OR NEW.membership_sha256 IS NOT OLD.membership_sha256 OR
             NEW.review_sha256 IS NOT OLD.review_sha256 OR NEW.destination_folder_id IS NOT OLD.destination_folder_id OR
             NEW.destination_provider_path IS NOT OLD.destination_provider_path OR
             NEW.uses_published_headers IS NOT OLD.uses_published_headers OR NEW.intent_sha256 IS NOT OLD.intent_sha256 OR
             NEW.intent_json IS NOT OLD.intent_json OR
             (OLD.receipt_json IS NOT NULL AND OLD.phase IN('Settling','Settled','Held','ImportedInert') AND
                 (NEW.receipt_json IS NOT OLD.receipt_json OR NEW.receipt_sha256 IS NOT OLD.receipt_sha256)) OR
             (OLD.file_publication_known=1 AND NEW.file_publication_known!=1) OR
             (OLD.file_retirement_known=1 AND NEW.file_retirement_known!=1) OR
             (OLD.physical_settlement_known=1 AND NEW.physical_settlement_known!=1) OR
             (OLD.phase='ImportedInert' AND NEW.phase IS NOT OLD.phase)
        BEGIN SELECT RAISE(ABORT,'A frozen Cleaning child cannot be rebound.'); END;
        """.Replace("$MEMBERS$",budget.MaximumMembers.ToString(CultureInfo.InvariantCulture),StringComparison.Ordinal)
            .Replace("$MEMBER_BYTES$",budget.MaximumMemberBytes.ToString(CultureInfo.InvariantCulture),StringComparison.Ordinal)
            .Replace("$PARENT_BYTES$",budget.MaximumParentBytes.ToString(CultureInfo.InvariantCulture),StringComparison.Ordinal)
            .Replace("$BATCH_BYTES$",budget.MaximumBatchBytes.ToString(CultureInfo.InvariantCulture),StringComparison.Ordinal)
            .Replace("$INTENT_BYTES$",budget.MaximumIntentBytes.ToString(CultureInfo.InvariantCulture),StringComparison.Ordinal)
            .Replace("$RECEIPT_BYTES$",budget.MaximumReceiptBytes.ToString(CultureInfo.InvariantCulture),StringComparison.Ordinal);
    }
}
