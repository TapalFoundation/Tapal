// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
namespace Tapal.Data.Store.Sqlite;

public static partial class SqliteSchema
{
    // Tentative111 source recipe only; Root has not allocated this identity.
    public const string ImapHistoricalHeadersMigrationId = "0111_imap_historical_headers";
    public const string ImapHistoricalHeadersMigrationFingerprint = "07b066ed400582c95352279bddeeb2a2af23e168f15dc90eb4e58eede136ffd1";
    public static string ImapHistoricalHeadersMigrationSql => ImapHistoricalHeadersSchemaSql + "\n" + BuildSupportedRestoreHistoricalHeadersCatalogSchema();
    public const string ImapHistoricalHeadersSchemaSql = """
        -- Unallocated historical-header migration BODY nomination only.
        -- No migration identity, CurrentVersion or published wire selector is assigned.
        CREATE TABLE imap_history_sessions (
            session_id TEXT PRIMARY KEY NOT NULL CHECK(length(session_id)=32 AND session_id NOT GLOB '*[^0-9a-f]*'),
            source_profile_epoch TEXT NOT NULL CHECK(length(source_profile_epoch)=32 AND source_profile_epoch NOT GLOB '*[^0-9a-f]*'),
            account_id TEXT NOT NULL CHECK(length(CAST(account_id AS BLOB)) BETWEEN 1 AND 4096),
            account_incarnation_id TEXT NOT NULL CHECK(length(account_incarnation_id)=32 AND account_incarnation_id NOT GLOB '*[^0-9a-f]*'),
            local_folder_id TEXT NOT NULL CHECK(length(CAST(local_folder_id AS BLOB)) BETWEEN 1 AND 4096),
            folder_provider_path TEXT NOT NULL CHECK(length(CAST(folder_provider_path AS BLOB)) BETWEEN 1 AND 4096),
            writer_generation TEXT NOT NULL CHECK(length(writer_generation)=32 AND writer_generation NOT GLOB '*[^0-9a-f]*'),
            target_activation INTEGER NOT NULL CHECK(target_activation IN (0,1)),
            revision INTEGER NOT NULL CHECK(revision BETWEEN 1 AND 9223372036854775806),
            phase INTEGER NOT NULL CHECK(phase IN (0,1,2,3,4)),
            uid_validity INTEGER CHECK(uid_validity BETWEEN 1 AND 4294967295),
            high_water_exclusive INTEGER CHECK(high_water_exclusive BETWEEN 1 AND 4294967295),
            scanned_through_uid INTEGER NOT NULL CHECK(scanned_through_uid BETWEEN 0 AND 4294967294),
            created_at TEXT NOT NULL CHECK(length(created_at)=28),
            updated_at TEXT NOT NULL CHECK(length(updated_at)=28),
            CHECK(typeof(session_id)='text' AND typeof(source_profile_epoch)='text' AND typeof(account_id)='text' AND typeof(account_incarnation_id)='text' AND
                  typeof(local_folder_id)='text' AND typeof(folder_provider_path)='text' AND typeof(writer_generation)='text' AND typeof(target_activation)='integer' AND
                  typeof(revision)='integer' AND typeof(phase)='integer' AND typeof(scanned_through_uid)='integer' AND typeof(created_at)='text' AND typeof(updated_at)='text' AND
                  typeof(uid_validity) IN ('null','integer') AND typeof(high_water_exclusive) IN ('null','integer')),
            CHECK ((uid_validity IS NULL AND high_water_exclusive IS NULL AND scanned_through_uid=0 AND phase IN (0,2,3)) OR
                   (uid_validity IS NOT NULL AND high_water_exclusive IS NOT NULL AND scanned_through_uid<high_water_exclusive AND phase IN (1,2,3,4))),
            CHECK (phase<>4 OR scanned_through_uid=high_water_exclusive-1)
        );
        CREATE TABLE imap_history_intervals (
            session_id TEXT NOT NULL,
            page_id TEXT NOT NULL CHECK(length(page_id)=32 AND page_id NOT GLOB '*[^0-9a-f]*'),
            row_kind INTEGER NOT NULL CHECK(row_kind IN (0,1)),
            observed_uid INTEGER NOT NULL CHECK(observed_uid BETWEEN 0 AND 4294967295),
            expected_revision INTEGER NOT NULL CHECK(expected_revision BETWEEN 1 AND 9223372036854775805),
            uid_validity INTEGER NOT NULL CHECK(uid_validity BETWEEN 1 AND 4294967295),
            high_water_exclusive INTEGER NOT NULL CHECK(high_water_exclusive BETWEEN 1 AND 4294967295),
            after_uid INTEGER NOT NULL CHECK(after_uid BETWEEN 0 AND 4294967294 AND after_uid<high_water_exclusive),
            through_uid INTEGER NOT NULL CHECK(through_uid BETWEEN 0 AND 4294967294 AND through_uid>=after_uid AND through_uid<high_water_exclusive),
            observed_uids TEXT,
            observed_count INTEGER,
            applied_count INTEGER,
            not_applied_count INTEGER,
            incoming_summary_id TEXT,
            decline_reason TEXT,
            candidate_message_id TEXT,
            parent_kind INTEGER,
            parent_uid INTEGER,
            resolution_page_id TEXT,
            resolution_kind INTEGER,
            resolution_uid INTEGER,
            observed_at TEXT NOT NULL CHECK(length(observed_at)=28),
            PRIMARY KEY(session_id,page_id,row_kind,observed_uid),
            FOREIGN KEY(session_id) REFERENCES imap_history_sessions(session_id) ON DELETE RESTRICT ON UPDATE RESTRICT,
            FOREIGN KEY(session_id,page_id,parent_kind,parent_uid) REFERENCES imap_history_intervals(session_id,page_id,row_kind,observed_uid) ON DELETE RESTRICT ON UPDATE RESTRICT,
            FOREIGN KEY(session_id,resolution_page_id,resolution_kind,resolution_uid) REFERENCES imap_history_intervals(session_id,page_id,row_kind,observed_uid) ON DELETE RESTRICT ON UPDATE RESTRICT,
            CHECK(typeof(session_id)='text' AND typeof(page_id)='text' AND typeof(row_kind)='integer' AND typeof(observed_uid)='integer' AND typeof(expected_revision)='integer' AND
                  typeof(uid_validity)='integer' AND typeof(high_water_exclusive)='integer' AND typeof(after_uid)='integer' AND typeof(through_uid)='integer' AND typeof(observed_at)='text' AND
                  typeof(observed_uids) IN ('null','text') AND typeof(observed_count) IN ('null','integer') AND typeof(applied_count) IN ('null','integer') AND typeof(not_applied_count) IN ('null','integer') AND
                  typeof(incoming_summary_id) IN ('null','text') AND typeof(decline_reason) IN ('null','text') AND typeof(candidate_message_id) IN ('null','text') AND
                  typeof(parent_kind) IN ('null','integer') AND typeof(parent_uid) IN ('null','integer') AND typeof(resolution_page_id) IN ('null','text') AND typeof(resolution_kind) IN ('null','integer') AND typeof(resolution_uid) IN ('null','integer')),
            CHECK(through_uid=MIN(high_water_exclusive-1,after_uid+256)),
            CHECK((row_kind=0 AND observed_uid=0 AND observed_uids IS NOT NULL AND length(CAST(observed_uids AS BLOB)) BETWEEN 1 AND 2817 AND
                   observed_count IS NOT NULL AND applied_count IS NOT NULL AND not_applied_count IS NOT NULL AND
                   observed_count BETWEEN 0 AND 256 AND applied_count BETWEEN 0 AND 256 AND not_applied_count BETWEEN 0 AND 256 AND
                   applied_count+not_applied_count=observed_count AND incoming_summary_id IS NULL AND decline_reason IS NULL AND candidate_message_id IS NULL AND
                   parent_kind IS NULL AND parent_uid IS NULL AND resolution_page_id IS NULL AND resolution_kind IS NULL AND resolution_uid IS NULL) OR
                  (row_kind=1 AND observed_uid>after_uid AND observed_uid<=through_uid AND observed_uids IS NULL AND observed_count IS NULL AND applied_count IS NULL AND not_applied_count IS NULL AND
                   incoming_summary_id IS NOT NULL AND decline_reason IS NOT NULL AND parent_kind IS NOT NULL AND parent_uid IS NOT NULL AND
                   length(incoming_summary_id)=64 AND incoming_summary_id NOT GLOB '*[^0-9a-f]*' AND
                   decline_reason IN ('PendingDestination','ObsoleteOrConflictingRoute','ReviewPendingMove','ReviewUnverifiableEpoch','ReviewDerivedIdentityConflict','ReviewUnconfirmedRetainedIdentity','ReviewAbsentQueuedOperation') AND
                   (candidate_message_id IS NULL OR length(CAST(candidate_message_id AS BLOB)) BETWEEN 1 AND 4096) AND parent_kind=0 AND parent_uid=0 AND
                   ((resolution_page_id IS NULL AND resolution_kind IS NULL AND resolution_uid IS NULL) OR
                    (resolution_page_id IS NOT NULL AND resolution_kind IS NOT NULL AND resolution_uid IS NOT NULL AND
                     length(resolution_page_id)=32 AND resolution_page_id NOT GLOB '*[^0-9a-f]*' AND resolution_kind=0 AND resolution_uid=0))))
        );
        CREATE UNIQUE INDEX imap_history_page_revision ON imap_history_intervals(session_id,expected_revision) WHERE row_kind=0;
        CREATE INDEX imap_history_unresolved ON imap_history_intervals(session_id,observed_uid) WHERE row_kind=1 AND resolution_page_id IS NULL;
        CREATE TRIGGER imap_history_session_no_replace BEFORE INSERT ON imap_history_sessions
        WHEN EXISTS(SELECT 1 FROM imap_history_sessions WHERE session_id=NEW.session_id)
        BEGIN SELECT RAISE(ABORT,'A historical-header session cannot replace its original history.'); END;
        CREATE TRIGGER imap_history_session_no_delete BEFORE DELETE ON imap_history_sessions
        BEGIN SELECT RAISE(ABORT,'Historical-header session receipts cannot be deleted by an ordinary writer.'); END;
        CREATE TRIGGER imap_history_session_source_immutable BEFORE UPDATE ON imap_history_sessions
        WHEN OLD.session_id IS NOT NEW.session_id OR OLD.source_profile_epoch IS NOT NEW.source_profile_epoch OR OLD.account_id IS NOT NEW.account_id OR
             OLD.account_incarnation_id IS NOT NEW.account_incarnation_id OR OLD.local_folder_id IS NOT NEW.local_folder_id OR OLD.folder_provider_path IS NOT NEW.folder_provider_path OR
             OLD.writer_generation IS NOT NEW.writer_generation OR OLD.created_at IS NOT NEW.created_at OR
             OLD.target_activation=1 AND NEW.target_activation<>1 OR NEW.revision<>OLD.revision+1 OR
             OLD.uid_validity IS NOT NULL AND (OLD.uid_validity IS NOT NEW.uid_validity OR OLD.high_water_exclusive IS NOT NEW.high_water_exclusive) OR
             NEW.scanned_through_uid<OLD.scanned_through_uid
        BEGIN SELECT RAISE(ABORT,'Historical-header source stamps and cursor history cannot be retargeted.'); END;
        CREATE TRIGGER imap_history_interval_no_replace BEFORE INSERT ON imap_history_intervals
        WHEN EXISTS(SELECT 1 FROM imap_history_intervals WHERE session_id=NEW.session_id AND page_id=NEW.page_id AND row_kind=NEW.row_kind AND observed_uid=NEW.observed_uid)
        BEGIN SELECT RAISE(ABORT,'An issued historical-header observation cannot replace an earlier receipt.'); END;
        CREATE TRIGGER imap_history_interval_no_delete BEFORE DELETE ON imap_history_intervals
        BEGIN SELECT RAISE(ABORT,'Historical-header interval and decline receipts cannot be deleted by an ordinary writer.'); END;
        CREATE TRIGGER imap_history_interval_parent BEFORE INSERT ON imap_history_intervals
        WHEN NEW.row_kind=1 AND NOT EXISTS(SELECT 1 FROM imap_history_intervals p WHERE p.session_id=NEW.session_id AND p.page_id=NEW.page_id AND p.row_kind=0 AND p.observed_uid=0 AND
            p.expected_revision=NEW.expected_revision AND p.uid_validity=NEW.uid_validity AND p.high_water_exclusive=NEW.high_water_exclusive AND p.after_uid=NEW.after_uid AND p.through_uid=NEW.through_uid AND
            instr(p.observed_uids,','||NEW.observed_uid||',')>0)
        BEGIN SELECT RAISE(ABORT,'A declined UID requires its exact original observed page.'); END;
        CREATE TRIGGER imap_history_interval_immutable BEFORE UPDATE ON imap_history_intervals
        WHEN OLD.session_id IS NOT NEW.session_id OR OLD.page_id IS NOT NEW.page_id OR OLD.row_kind IS NOT NEW.row_kind OR OLD.observed_uid IS NOT NEW.observed_uid OR
             OLD.expected_revision IS NOT NEW.expected_revision OR OLD.uid_validity IS NOT NEW.uid_validity OR OLD.high_water_exclusive IS NOT NEW.high_water_exclusive OR
             OLD.after_uid IS NOT NEW.after_uid OR OLD.through_uid IS NOT NEW.through_uid OR OLD.observed_uids IS NOT NEW.observed_uids OR OLD.observed_count IS NOT NEW.observed_count OR
             OLD.applied_count IS NOT NEW.applied_count OR OLD.not_applied_count IS NOT NEW.not_applied_count OR OLD.incoming_summary_id IS NOT NEW.incoming_summary_id OR
             OLD.decline_reason IS NOT NEW.decline_reason OR OLD.candidate_message_id IS NOT NEW.candidate_message_id OR OLD.parent_kind IS NOT NEW.parent_kind OR OLD.parent_uid IS NOT NEW.parent_uid OR
             OLD.observed_at IS NOT NEW.observed_at OR OLD.row_kind<>1 OR OLD.resolution_page_id IS NOT NULL OR NEW.resolution_page_id IS NULL OR
             NOT EXISTS(SELECT 1 FROM imap_history_intervals p WHERE p.session_id=NEW.session_id AND p.page_id=NEW.resolution_page_id AND p.row_kind=0 AND p.observed_uid=0 AND
               p.expected_revision>OLD.expected_revision AND p.uid_validity=OLD.uid_validity AND p.high_water_exclusive=OLD.high_water_exclusive AND
               OLD.observed_uid>p.after_uid AND OLD.observed_uid<=p.through_uid AND instr(p.observed_uids,','||OLD.observed_uid||',')>0 AND
               NOT EXISTS(SELECT 1 FROM imap_history_intervals d WHERE d.session_id=p.session_id AND d.page_id=p.page_id AND d.row_kind=1 AND d.observed_uid=OLD.observed_uid))
        BEGIN SELECT RAISE(ABORT,'Only a later exact Applied UID observation may annotate a declined history receipt.'); END;
        CREATE TRIGGER imap_history_interval_insert_resolution BEFORE INSERT ON imap_history_intervals
        WHEN NEW.row_kind=1 AND (NEW.resolution_page_id IS NOT NULL OR NEW.resolution_kind IS NOT NULL OR NEW.resolution_uid IS NOT NULL OR
            EXISTS(SELECT 1 FROM imap_history_intervals d WHERE d.session_id=NEW.session_id AND d.row_kind=1 AND d.observed_uid=NEW.observed_uid AND d.resolution_page_id=NEW.page_id))
        BEGIN SELECT RAISE(ABORT,'A Decline cannot bypass complete-page resolution or invalidate an earlier Applied observation.'); END;
        """;
}
