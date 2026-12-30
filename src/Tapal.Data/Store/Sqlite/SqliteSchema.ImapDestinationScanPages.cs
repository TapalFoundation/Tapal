namespace Tapal.Data.Store.Sqlite;

public static partial class SqliteSchema
{
    public const string ImapDestinationScanPagesMigrationId = "0056_imap_destination_scan_pages";

    // Append-only page/decision evidence. The admission in schema 54 stays
    // immutable at cursor zero. Only a fully committed page row advances the
    // derived per-case cursor; it never proves mailbox or case completion.
    public const string ImapDestinationScanPagesMigrationSql = """
        CREATE TABLE imap_destination_scan_page_decisions (
            scan_generation TEXT NOT NULL CHECK(typeof(scan_generation)='text' AND length(scan_generation)=32 AND length(CAST(scan_generation AS BLOB))=32 AND scan_generation NOT GLOB '*[^0-9a-f]*' AND scan_generation <> '00000000000000000000000000000000'),
            through_uid INTEGER NOT NULL CHECK(typeof(through_uid)='integer' AND through_uid BETWEEN 1 AND 4294967294),
            observed_uid INTEGER NOT NULL CHECK(typeof(observed_uid)='integer' AND observed_uid BETWEEN 1 AND 4294967294),
            incoming_summary_id TEXT NOT NULL CHECK(typeof(incoming_summary_id)='text' AND length(incoming_summary_id) BETWEEN 1 AND 4096 AND instr(incoming_summary_id,char(0))=0 AND length(CAST(incoming_summary_id AS BLOB))<=16384),
            disposition TEXT NOT NULL CHECK(disposition IN ('Applied','PendingDestination','ObsoleteOrConflictingRoute','ReviewPendingMove','ReviewUnverifiableEpoch','ReviewDerivedIdentityConflict','ReviewUnconfirmedRetainedIdentity','ReviewAbsentQueuedOperation')),
            candidate_message_id TEXT NULL CHECK(candidate_message_id IS NULL OR (typeof(candidate_message_id)='text' AND length(candidate_message_id)<=4096 AND instr(candidate_message_id,char(0))=0 AND length(CAST(candidate_message_id AS BLOB))<=16384)),
            PRIMARY KEY(scan_generation,through_uid,observed_uid),
            CHECK((disposition='PendingDestination' AND candidate_message_id IS NULL)
                OR (disposition<>'PendingDestination' AND candidate_message_id IS NOT NULL))
        ) WITHOUT ROWID;

        CREATE TABLE imap_destination_scan_pages (
            scan_generation TEXT NOT NULL CHECK(typeof(scan_generation)='text' AND length(scan_generation)=32 AND length(CAST(scan_generation AS BLOB))=32 AND scan_generation NOT GLOB '*[^0-9a-f]*' AND scan_generation <> '00000000000000000000000000000000'),
            after_uid INTEGER NOT NULL CHECK(typeof(after_uid)='integer' AND after_uid BETWEEN 0 AND 4294967294),
            through_uid INTEGER NOT NULL CHECK(typeof(through_uid)='integer' AND through_uid BETWEEN 1 AND 4294967294),
            requested_uid_span INTEGER NOT NULL CHECK(typeof(requested_uid_span)='integer' AND requested_uid_span BETWEEN 1 AND 256),
            observed_count INTEGER NOT NULL CHECK(typeof(observed_count)='integer' AND observed_count BETWEEN 0 AND 256),
            applied_count INTEGER NOT NULL CHECK(typeof(applied_count)='integer' AND applied_count BETWEEN 0 AND 256),
            not_applied_count INTEGER NOT NULL CHECK(typeof(not_applied_count)='integer' AND not_applied_count BETWEEN 0 AND 256),
            committed_at_utc TEXT NOT NULL CHECK(typeof(committed_at_utc)='text' AND length(committed_at_utc) BETWEEN 1 AND 64 AND instr(committed_at_utc,char(0))=0 AND length(CAST(committed_at_utc AS BLOB))<=256),
            PRIMARY KEY(scan_generation,through_uid),
            CHECK(through_uid>after_uid AND observed_count=applied_count+not_applied_count)
        ) WITHOUT ROWID;

        CREATE TRIGGER imap_destination_scan_decisions_no_replace BEFORE INSERT ON imap_destination_scan_page_decisions
        WHEN EXISTS(SELECT 1 FROM imap_destination_scan_page_decisions old
            WHERE old.scan_generation IS NEW.scan_generation AND old.through_uid IS NEW.through_uid
                AND old.observed_uid IS NEW.observed_uid)
        BEGIN SELECT RAISE(ABORT,'An IMAP scan decision cannot replace retained history.'); END;
        CREATE TRIGGER imap_destination_scan_decisions_no_update BEFORE UPDATE ON imap_destination_scan_page_decisions
        BEGIN SELECT RAISE(ABORT,'An IMAP scan decision is immutable.'); END;
        CREATE TRIGGER imap_destination_scan_decisions_no_delete BEFORE DELETE ON imap_destination_scan_page_decisions
        BEGIN SELECT RAISE(ABORT,'An IMAP scan decision must be retained.'); END;
        CREATE TRIGGER imap_destination_scan_decisions_admit BEFORE INSERT ON imap_destination_scan_page_decisions
        WHEN NOT EXISTS(SELECT 1 FROM imap_destination_scan_admissions start
            WHERE start.scan_generation IS NEW.scan_generation
                AND NEW.through_uid<start.high_water_exclusive)
          OR EXISTS(SELECT 1 FROM imap_destination_scan_pages page
            WHERE page.scan_generation IS NEW.scan_generation AND page.through_uid IS NEW.through_uid)
        BEGIN SELECT RAISE(ABORT,'An IMAP scan decision needs an open exact scan page.'); END;

        CREATE TRIGGER imap_destination_scan_pages_no_replace BEFORE INSERT ON imap_destination_scan_pages
        WHEN EXISTS(SELECT 1 FROM imap_destination_scan_pages old
            WHERE old.scan_generation IS NEW.scan_generation AND old.through_uid IS NEW.through_uid)
        BEGIN SELECT RAISE(ABORT,'An IMAP scan page cannot replace retained history.'); END;
        CREATE TRIGGER imap_destination_scan_pages_no_update BEFORE UPDATE ON imap_destination_scan_pages
        BEGIN SELECT RAISE(ABORT,'An IMAP scan page is immutable.'); END;
        CREATE TRIGGER imap_destination_scan_pages_no_delete BEFORE DELETE ON imap_destination_scan_pages
        BEGIN SELECT RAISE(ABORT,'An IMAP scan page must be retained.'); END;
        CREATE TRIGGER imap_destination_scan_pages_admit BEFORE INSERT ON imap_destination_scan_pages
        WHEN NOT EXISTS(SELECT 1 FROM imap_destination_scan_admissions start
            WHERE start.scan_generation IS NEW.scan_generation
                AND NEW.through_uid=MIN(start.high_water_exclusive-1,
                    NEW.after_uid+NEW.requested_uid_span))
          OR NEW.after_uid IS NOT COALESCE((SELECT MAX(prior.through_uid)
                FROM imap_destination_scan_pages prior
                WHERE prior.scan_generation IS NEW.scan_generation),0)
          OR NEW.observed_count IS NOT (SELECT COUNT(*) FROM imap_destination_scan_page_decisions d
                WHERE d.scan_generation IS NEW.scan_generation AND d.through_uid IS NEW.through_uid
                    AND d.observed_uid>NEW.after_uid AND d.observed_uid<=NEW.through_uid)
          OR NEW.applied_count IS NOT (SELECT COUNT(*) FROM imap_destination_scan_page_decisions d
                WHERE d.scan_generation IS NEW.scan_generation AND d.through_uid IS NEW.through_uid
                    AND d.disposition='Applied')
          OR NEW.not_applied_count IS NOT (SELECT COUNT(*) FROM imap_destination_scan_page_decisions d
                WHERE d.scan_generation IS NEW.scan_generation AND d.through_uid IS NEW.through_uid
                    AND d.disposition<>'Applied')
          OR EXISTS(SELECT 1 FROM imap_destination_scan_page_decisions d
                WHERE d.scan_generation IS NEW.scan_generation AND d.through_uid IS NEW.through_uid
                    AND (d.observed_uid<=NEW.after_uid OR d.observed_uid>NEW.through_uid))
        BEGIN SELECT RAISE(ABORT,'An IMAP scan page requires contiguous exact committed decisions.'); END;
        """;
}
