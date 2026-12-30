namespace Tapal.Data.Store.Sqlite;

public static partial class SqliteSchema
{
    public const string Pop3ContentRouteMigrationId = "0038_pop3_content_route";

    // Only route constraints change. Retained rows are copied before admission triggers
    // are restored: old Committed/Held headers need not have current fetch tickets.
    // CHECK assertions abort the surrounding migration transaction on any copy mismatch.
    // This does not activate POP, create source bindings, or grant fetch/publication authority.
    public const string Pop3ContentRouteMigrationSql = """
        -- Route-only upgrade. Do not replay ordinary admission on retained terminal history.

        CREATE TABLE provider_content_fetch_tickets_upgrade38 (
            token TEXT PRIMARY KEY NOT NULL CHECK(typeof(token) = 'text' AND length(token) = 32),
            account_id TEXT NOT NULL CHECK(typeof(account_id) = 'text'),
            message_id TEXT NOT NULL CHECK(typeof(message_id) = 'text'),
            folder_id TEXT NOT NULL CHECK(typeof(folder_id) = 'text'),
            route TEXT NOT NULL CHECK(route IN ('Gmail', 'Graph', 'Imap', 'Pop3')),
            provider_message_id TEXT NOT NULL CHECK(typeof(provider_message_id) = 'text'),
            imap_mailbox_path TEXT NULL,
            imap_uid_validity INTEGER NULL,
            created_at_utc TEXT NOT NULL CHECK(typeof(created_at_utc) = 'text'),
            is_current INTEGER NOT NULL CHECK(typeof(is_current) = 'integer' AND is_current IN (0, 1)),
            is_cancelled INTEGER NOT NULL CHECK(typeof(is_cancelled) = 'integer' AND is_cancelled IN (0, 1)),
            CHECK(is_cancelled = 0 OR is_current = 0),
            CHECK((route = 'Imap' AND imap_mailbox_path IS NOT NULL AND typeof(imap_mailbox_path) = 'text'
                    AND imap_uid_validity IS NOT NULL AND typeof(imap_uid_validity) = 'integer'
                    AND imap_uid_validity > 0 AND imap_uid_validity <= 4294967295)
                OR (route IN ('Gmail', 'Graph', 'Pop3') AND imap_mailbox_path IS NULL AND imap_uid_validity IS NULL))
        );

        CREATE TABLE provider_content_publications_upgrade38 (
            fetch_token TEXT NOT NULL CHECK(typeof(fetch_token) = 'text' AND length(fetch_token) = 32 AND fetch_token NOT GLOB '*[^0-9a-f]*') PRIMARY KEY,
            account_id TEXT NOT NULL CHECK(typeof(account_id) = 'text'),
            message_id TEXT NOT NULL CHECK(typeof(message_id) = 'text'),
            folder_id TEXT NOT NULL CHECK(typeof(folder_id) = 'text'),
            route TEXT NOT NULL CHECK(route IN ('Gmail', 'Graph', 'Imap', 'Pop3')),
            provider_message_id TEXT NOT NULL CHECK(typeof(provider_message_id) = 'text'),
            imap_mailbox_path TEXT NULL CHECK(imap_mailbox_path IS NULL OR typeof(imap_mailbox_path) = 'text'),
            imap_uid_validity INTEGER NULL CHECK(imap_uid_validity IS NULL OR (typeof(imap_uid_validity) = 'integer' AND imap_uid_validity >= 1 AND imap_uid_validity <= 4294967295)),
            prepared_at_utc TEXT NOT NULL CHECK(typeof(prepared_at_utc) = 'text'),
            payload_version INTEGER NOT NULL CHECK(typeof(payload_version) = 'integer' AND payload_version >= 1 AND payload_version <= 1),
            payload_sha256 TEXT NOT NULL CHECK(typeof(payload_sha256) = 'text' AND length(payload_sha256) = 64 AND payload_sha256 NOT GLOB '*[^0-9a-f]*'),
            projection_status INTEGER NOT NULL CHECK(typeof(projection_status) = 'integer' AND projection_status >= 1 AND projection_status <= 2),
            diagnostic_codes_json TEXT NOT NULL CHECK(typeof(diagnostic_codes_json) = 'text' AND length(diagnostic_codes_json) <= 256 AND json_valid(diagnostic_codes_json) AND json_type(diagnostic_codes_json) = 'array'),
            planned_blob_count INTEGER NOT NULL CHECK(typeof(planned_blob_count) = 'integer' AND planned_blob_count >= 1 AND planned_blob_count <= 4097),
            attachment_count INTEGER NOT NULL CHECK(typeof(attachment_count) = 'integer' AND attachment_count >= 0 AND attachment_count <= 4096),
            state TEXT NOT NULL CHECK(state IN ('Planned', 'Committed', 'Held')),
            completed_at_utc TEXT NULL CHECK(completed_at_utc IS NULL OR typeof(completed_at_utc) = 'text'),
            hold_code TEXT NULL CHECK(hold_code IS NULL OR typeof(hold_code) = 'text'),
            CHECK(planned_blob_count = attachment_count + 1),
            CHECK((projection_status = 1 AND diagnostic_codes_json = '[]') OR (projection_status = 2 AND attachment_count = 0 AND json_array_length(diagnostic_codes_json) BETWEEN 1 AND 11)),
            CHECK((route = 'Imap' AND imap_mailbox_path IS NOT NULL AND imap_uid_validity IS NOT NULL) OR (route IN ('Gmail', 'Graph', 'Pop3') AND imap_mailbox_path IS NULL AND imap_uid_validity IS NULL)),
            CHECK((state = 'Planned' AND completed_at_utc IS NULL AND hold_code IS NULL) OR (state = 'Committed' AND completed_at_utc IS NOT NULL AND hold_code IS NULL) OR (state = 'Held' AND completed_at_utc IS NOT NULL AND hold_code IS NOT NULL AND hold_code IN ('TicketStale','Cancelled','ScopeMismatch','TargetMissing','LocationUncertain','PendingLocalOperation','PlanMismatch','PublicationUnavailable','ArchiveInvalid','ArchiveLimit','InvalidContent','ResourceLimit')))
        );

        CREATE TEMP TABLE provider_content_route_upgrade38_assert (
            ticket_count INTEGER NOT NULL, publication_count INTEGER NOT NULL,
            valid INTEGER NOT NULL CHECK(typeof(valid) = 'integer' AND valid = 1)
        );

        INSERT INTO provider_content_route_upgrade38_assert(ticket_count, publication_count, valid)
        SELECT (SELECT COUNT(*) FROM provider_content_fetch_tickets),
               (SELECT COUNT(*) FROM provider_content_publications), 1;

        -- DROP must not discard unrecognized schema objects or cascade into other tables.
        -- Autoindexes are checked separately: exactly the two original PRIMARY KEY indexes.
        UPDATE provider_content_route_upgrade38_assert SET valid = CASE WHEN
            (SELECT COUNT(*) FROM main.sqlite_schema WHERE type = 'trigger'
                AND tbl_name COLLATE NOCASE IN ('provider_content_fetch_tickets', 'provider_content_publications')) = 10
            AND NOT EXISTS(SELECT 1 FROM main.sqlite_schema WHERE type = 'trigger'
                AND tbl_name COLLATE NOCASE IN ('provider_content_fetch_tickets', 'provider_content_publications')
                AND NOT ((name = 'provider_fetch_insert_identity' AND tbl_name = 'provider_content_fetch_tickets') OR
                        (name = 'provider_fetch_immutable' AND tbl_name = 'provider_content_fetch_tickets') OR
                        (name = 'provider_fetch_preserve_evidence' AND tbl_name = 'provider_content_fetch_tickets') OR
                        (name = 'provider_content_publication_admission' AND tbl_name = 'provider_content_publications') OR
                        (name = 'provider_content_publication_diagnostics' AND tbl_name = 'provider_content_publications') OR
                        (name = 'provider_content_publication_no_replace' AND tbl_name = 'provider_content_publications') OR
                        (name = 'provider_content_publication_no_delete' AND tbl_name = 'provider_content_publications') OR
                        (name = 'provider_content_publication_transition' AND tbl_name = 'provider_content_publications') OR
                        (name = 'provider_content_publication_terminal_plan_complete' AND tbl_name = 'provider_content_publications') OR
                        (name = 'provider_content_publication_commit_complete' AND tbl_name = 'provider_content_publications')))
            AND (SELECT COUNT(*) FROM main.sqlite_schema WHERE type = 'index' AND sql IS NOT NULL
                AND tbl_name COLLATE NOCASE IN ('provider_content_fetch_tickets', 'provider_content_publications')) = 5
            AND NOT EXISTS(SELECT 1 FROM main.sqlite_schema WHERE type = 'index' AND sql IS NOT NULL
                AND tbl_name COLLATE NOCASE IN ('provider_content_fetch_tickets', 'provider_content_publications')
                AND NOT ((name = 'ix_provider_fetch_current_target' AND tbl_name = 'provider_content_fetch_tickets') OR
                        (name = 'ix_provider_fetch_current_message' AND tbl_name = 'provider_content_fetch_tickets') OR
                        (name = 'ix_provider_fetch_current_folder' AND tbl_name = 'provider_content_fetch_tickets') OR
                        (name = 'ix_provider_content_publications_message' AND tbl_name = 'provider_content_publications') OR
                        (name = 'ix_provider_content_publications_account_planned' AND tbl_name = 'provider_content_publications')))
            AND (SELECT COUNT(*) FROM main.sqlite_schema WHERE type = 'index' AND sql IS NULL
                AND tbl_name COLLATE NOCASE IN ('provider_content_fetch_tickets', 'provider_content_publications')) = 2
            AND NOT EXISTS(SELECT 1 FROM main.sqlite_schema WHERE type = 'index' AND sql IS NULL
                AND tbl_name COLLATE NOCASE IN ('provider_content_fetch_tickets', 'provider_content_publications')
                AND NOT ((name = 'sqlite_autoindex_provider_content_fetch_tickets_1' AND tbl_name = 'provider_content_fetch_tickets')
                    OR (name = 'sqlite_autoindex_provider_content_publications_1' AND tbl_name = 'provider_content_publications')))
            AND NOT EXISTS(SELECT 1 FROM main.sqlite_schema s
                CROSS JOIN pragma_foreign_key_list(s.name, 'main') fk
                WHERE s.type = 'table'
                    AND fk."table" COLLATE NOCASE IN ('provider_content_fetch_tickets', 'provider_content_publications'))
            THEN 1 ELSE 0 END;

        -- Only the unrenamed schema35/36 table definitions are recognized. Unknown
        -- columns, constraints, collations or table options require deliberate review.
        WITH expected_table_sql(name, definition) AS (VALUES
            ('provider_content_fetch_tickets', 'CREATE TABLE provider_content_fetch_tickets (
            token TEXT PRIMARY KEY NOT NULL CHECK(typeof(token) = ''text'' AND length(token) = 32),
            account_id TEXT NOT NULL CHECK(typeof(account_id) = ''text''),
            message_id TEXT NOT NULL CHECK(typeof(message_id) = ''text''),
            folder_id TEXT NOT NULL CHECK(typeof(folder_id) = ''text''),
            route TEXT NOT NULL CHECK(route IN (''Gmail'', ''Graph'', ''Imap'')),
            provider_message_id TEXT NOT NULL CHECK(typeof(provider_message_id) = ''text''),
            imap_mailbox_path TEXT NULL,
            imap_uid_validity INTEGER NULL,
            created_at_utc TEXT NOT NULL CHECK(typeof(created_at_utc) = ''text''),
            is_current INTEGER NOT NULL CHECK(typeof(is_current) = ''integer'' AND is_current IN (0, 1)),
            is_cancelled INTEGER NOT NULL CHECK(typeof(is_cancelled) = ''integer'' AND is_cancelled IN (0, 1)),
            CHECK(is_cancelled = 0 OR is_current = 0),
            CHECK((route = ''Imap'' AND imap_mailbox_path IS NOT NULL AND typeof(imap_mailbox_path) = ''text''
                    AND imap_uid_validity IS NOT NULL AND typeof(imap_uid_validity) = ''integer''
                    AND imap_uid_validity > 0 AND imap_uid_validity <= 4294967295)
                OR (route IN (''Gmail'', ''Graph'') AND imap_mailbox_path IS NULL AND imap_uid_validity IS NULL))
        )'),
            ('provider_content_publications', 'CREATE TABLE provider_content_publications (
            fetch_token TEXT NOT NULL CHECK(typeof(fetch_token) = ''text'' AND length(fetch_token) = 32 AND fetch_token NOT GLOB ''*[^0-9a-f]*'') PRIMARY KEY,
            account_id TEXT NOT NULL CHECK(typeof(account_id) = ''text''),
            message_id TEXT NOT NULL CHECK(typeof(message_id) = ''text''),
            folder_id TEXT NOT NULL CHECK(typeof(folder_id) = ''text''),
            route TEXT NOT NULL CHECK(route IN (''Gmail'', ''Graph'', ''Imap'')),
            provider_message_id TEXT NOT NULL CHECK(typeof(provider_message_id) = ''text''),
            imap_mailbox_path TEXT NULL CHECK(imap_mailbox_path IS NULL OR typeof(imap_mailbox_path) = ''text''),
            imap_uid_validity INTEGER NULL CHECK(imap_uid_validity IS NULL OR (typeof(imap_uid_validity) = ''integer'' AND imap_uid_validity >= 1 AND imap_uid_validity <= 4294967295)),
            prepared_at_utc TEXT NOT NULL CHECK(typeof(prepared_at_utc) = ''text''),
            payload_version INTEGER NOT NULL CHECK(typeof(payload_version) = ''integer'' AND payload_version >= 1 AND payload_version <= 1),
            payload_sha256 TEXT NOT NULL CHECK(typeof(payload_sha256) = ''text'' AND length(payload_sha256) = 64 AND payload_sha256 NOT GLOB ''*[^0-9a-f]*''),
            projection_status INTEGER NOT NULL CHECK(typeof(projection_status) = ''integer'' AND projection_status >= 1 AND projection_status <= 2),
            diagnostic_codes_json TEXT NOT NULL CHECK(typeof(diagnostic_codes_json) = ''text'' AND length(diagnostic_codes_json) <= 256 AND json_valid(diagnostic_codes_json) AND json_type(diagnostic_codes_json) = ''array''),
            planned_blob_count INTEGER NOT NULL CHECK(typeof(planned_blob_count) = ''integer'' AND planned_blob_count >= 1 AND planned_blob_count <= 4097),
            attachment_count INTEGER NOT NULL CHECK(typeof(attachment_count) = ''integer'' AND attachment_count >= 0 AND attachment_count <= 4096),
            state TEXT NOT NULL CHECK(state IN (''Planned'', ''Committed'', ''Held'')),
            completed_at_utc TEXT NULL CHECK(completed_at_utc IS NULL OR typeof(completed_at_utc) = ''text''),
            hold_code TEXT NULL CHECK(hold_code IS NULL OR typeof(hold_code) = ''text''),
            CHECK(planned_blob_count = attachment_count + 1),
            CHECK((projection_status = 1 AND diagnostic_codes_json = ''[]'') OR (projection_status = 2 AND attachment_count = 0 AND json_array_length(diagnostic_codes_json) BETWEEN 1 AND 11)),
            CHECK((route = ''Imap'' AND imap_mailbox_path IS NOT NULL AND imap_uid_validity IS NOT NULL) OR (route IN (''Gmail'', ''Graph'') AND imap_mailbox_path IS NULL AND imap_uid_validity IS NULL)),
            CHECK((state = ''Planned'' AND completed_at_utc IS NULL AND hold_code IS NULL) OR (state = ''Committed'' AND completed_at_utc IS NOT NULL AND hold_code IS NULL) OR (state = ''Held'' AND completed_at_utc IS NOT NULL AND hold_code IS NOT NULL AND hold_code IN (''TicketStale'',''Cancelled'',''ScopeMismatch'',''TargetMissing'',''LocationUncertain'',''PendingLocalOperation'',''PlanMismatch'',''PublicationUnavailable'',''ArchiveInvalid'',''ArchiveLimit'',''InvalidContent'',''ResourceLimit'')))
        )')),
        actual_table_sql(name, definition) AS (
            SELECT name, trim(replace(sql, char(13) || char(10), char(10)), char(9) || char(10) || char(13) || ' ')
            FROM main.sqlite_schema WHERE type = 'table'
                AND name IN ('provider_content_fetch_tickets', 'provider_content_publications'))
        UPDATE provider_content_route_upgrade38_assert SET valid = CASE WHEN
            (SELECT COUNT(*) FROM actual_table_sql) = 2
            AND NOT EXISTS(SELECT 1 FROM expected_table_sql e LEFT JOIN actual_table_sql a ON a.name = e.name
                WHERE trim(replace(e.definition, char(13) || char(10), char(10)), char(9) || char(10) || char(13) || ' ')
                    IS NOT CASE WHEN substr(a.definition, -1) = ';'
                    THEN substr(a.definition, 1, length(a.definition) - 1) ELSE a.definition END)
            THEN 1 ELSE 0 END;

        WITH expected_columns(table_name, cid, name, type, not_null, default_value, pk, hidden) AS (VALUES
            ('provider_content_fetch_tickets', 0, 'token', 'TEXT', 1, NULL, 1, 0),
            ('provider_content_fetch_tickets', 1, 'account_id', 'TEXT', 1, NULL, 0, 0),
            ('provider_content_fetch_tickets', 2, 'message_id', 'TEXT', 1, NULL, 0, 0),
            ('provider_content_fetch_tickets', 3, 'folder_id', 'TEXT', 1, NULL, 0, 0),
            ('provider_content_fetch_tickets', 4, 'route', 'TEXT', 1, NULL, 0, 0),
            ('provider_content_fetch_tickets', 5, 'provider_message_id', 'TEXT', 1, NULL, 0, 0),
            ('provider_content_fetch_tickets', 6, 'imap_mailbox_path', 'TEXT', 0, NULL, 0, 0),
            ('provider_content_fetch_tickets', 7, 'imap_uid_validity', 'INTEGER', 0, NULL, 0, 0),
            ('provider_content_fetch_tickets', 8, 'created_at_utc', 'TEXT', 1, NULL, 0, 0),
            ('provider_content_fetch_tickets', 9, 'is_current', 'INTEGER', 1, NULL, 0, 0),
            ('provider_content_fetch_tickets', 10, 'is_cancelled', 'INTEGER', 1, NULL, 0, 0),
            ('provider_content_publications', 0, 'fetch_token', 'TEXT', 1, NULL, 1, 0),
            ('provider_content_publications', 1, 'account_id', 'TEXT', 1, NULL, 0, 0),
            ('provider_content_publications', 2, 'message_id', 'TEXT', 1, NULL, 0, 0),
            ('provider_content_publications', 3, 'folder_id', 'TEXT', 1, NULL, 0, 0),
            ('provider_content_publications', 4, 'route', 'TEXT', 1, NULL, 0, 0),
            ('provider_content_publications', 5, 'provider_message_id', 'TEXT', 1, NULL, 0, 0),
            ('provider_content_publications', 6, 'imap_mailbox_path', 'TEXT', 0, NULL, 0, 0),
            ('provider_content_publications', 7, 'imap_uid_validity', 'INTEGER', 0, NULL, 0, 0),
            ('provider_content_publications', 8, 'prepared_at_utc', 'TEXT', 1, NULL, 0, 0),
            ('provider_content_publications', 9, 'payload_version', 'INTEGER', 1, NULL, 0, 0),
            ('provider_content_publications', 10, 'payload_sha256', 'TEXT', 1, NULL, 0, 0),
            ('provider_content_publications', 11, 'projection_status', 'INTEGER', 1, NULL, 0, 0),
            ('provider_content_publications', 12, 'diagnostic_codes_json', 'TEXT', 1, NULL, 0, 0),
            ('provider_content_publications', 13, 'planned_blob_count', 'INTEGER', 1, NULL, 0, 0),
            ('provider_content_publications', 14, 'attachment_count', 'INTEGER', 1, NULL, 0, 0),
            ('provider_content_publications', 15, 'state', 'TEXT', 1, NULL, 0, 0),
            ('provider_content_publications', 16, 'completed_at_utc', 'TEXT', 0, NULL, 0, 0),
            ('provider_content_publications', 17, 'hold_code', 'TEXT', 0, NULL, 0, 0)),
        actual_columns AS (
            SELECT 'provider_content_fetch_tickets' AS table_name, * FROM pragma_table_xinfo('provider_content_fetch_tickets', 'main')
            UNION ALL
            SELECT 'provider_content_publications' AS table_name, * FROM pragma_table_xinfo('provider_content_publications', 'main'))
        UPDATE provider_content_route_upgrade38_assert SET valid = CASE WHEN
            (SELECT COUNT(*) FROM actual_columns) = 29
            AND NOT EXISTS(SELECT 1 FROM expected_columns e LEFT JOIN actual_columns a
                ON a.table_name = e.table_name AND a.cid = e.cid
                WHERE a.name IS NOT e.name OR a.type IS NOT e.type OR a."notnull" IS NOT e.not_null
                    OR a.dflt_value IS NOT e.default_value OR a.pk IS NOT e.pk OR a.hidden IS NOT e.hidden)
            THEN 1 ELSE 0 END;

        INSERT INTO provider_content_fetch_tickets_upgrade38 (token, account_id, message_id, folder_id, route, provider_message_id, imap_mailbox_path, imap_uid_validity, created_at_utc, is_current, is_cancelled)
        SELECT token, account_id, message_id, folder_id, route, provider_message_id, imap_mailbox_path, imap_uid_validity, created_at_utc, is_current, is_cancelled FROM provider_content_fetch_tickets;

        UPDATE provider_content_route_upgrade38_assert SET valid = CASE WHEN
            (SELECT COUNT(*) FROM provider_content_fetch_tickets) = (SELECT COUNT(*) FROM provider_content_fetch_tickets_upgrade38)
            AND NOT EXISTS(SELECT 1 FROM provider_content_fetch_tickets o LEFT JOIN provider_content_fetch_tickets_upgrade38 n ON n.token = o.token
                WHERE NOT ((typeof(o.token) = typeof(n.token) AND CAST(o.token AS BLOB) IS CAST(n.token AS BLOB))
                    AND (typeof(o.account_id) = typeof(n.account_id) AND CAST(o.account_id AS BLOB) IS CAST(n.account_id AS BLOB))
                    AND (typeof(o.message_id) = typeof(n.message_id) AND CAST(o.message_id AS BLOB) IS CAST(n.message_id AS BLOB))
                    AND (typeof(o.folder_id) = typeof(n.folder_id) AND CAST(o.folder_id AS BLOB) IS CAST(n.folder_id AS BLOB))
                    AND (typeof(o.route) = typeof(n.route) AND CAST(o.route AS BLOB) IS CAST(n.route AS BLOB))
                    AND (typeof(o.provider_message_id) = typeof(n.provider_message_id) AND CAST(o.provider_message_id AS BLOB) IS CAST(n.provider_message_id AS BLOB))
                    AND (typeof(o.imap_mailbox_path) = typeof(n.imap_mailbox_path) AND CAST(o.imap_mailbox_path AS BLOB) IS CAST(n.imap_mailbox_path AS BLOB))
                    AND (typeof(o.imap_uid_validity) = typeof(n.imap_uid_validity) AND CAST(o.imap_uid_validity AS BLOB) IS CAST(n.imap_uid_validity AS BLOB))
                    AND (typeof(o.created_at_utc) = typeof(n.created_at_utc) AND CAST(o.created_at_utc AS BLOB) IS CAST(n.created_at_utc AS BLOB))
                    AND (typeof(o.is_current) = typeof(n.is_current) AND CAST(o.is_current AS BLOB) IS CAST(n.is_current AS BLOB))
                    AND (typeof(o.is_cancelled) = typeof(n.is_cancelled) AND CAST(o.is_cancelled AS BLOB) IS CAST(n.is_cancelled AS BLOB))))
            THEN 1 ELSE 0 END;

        INSERT INTO provider_content_publications_upgrade38 (fetch_token, account_id, message_id, folder_id, route, provider_message_id, imap_mailbox_path, imap_uid_validity, prepared_at_utc, payload_version, payload_sha256, projection_status, diagnostic_codes_json, planned_blob_count, attachment_count, state, completed_at_utc, hold_code)
        SELECT fetch_token, account_id, message_id, folder_id, route, provider_message_id, imap_mailbox_path, imap_uid_validity, prepared_at_utc, payload_version, payload_sha256, projection_status, diagnostic_codes_json, planned_blob_count, attachment_count, state, completed_at_utc, hold_code FROM provider_content_publications;

        UPDATE provider_content_route_upgrade38_assert SET valid = CASE WHEN
            (SELECT COUNT(*) FROM provider_content_publications) = (SELECT COUNT(*) FROM provider_content_publications_upgrade38)
            AND NOT EXISTS(SELECT 1 FROM provider_content_publications o LEFT JOIN provider_content_publications_upgrade38 n ON n.fetch_token = o.fetch_token
                WHERE NOT ((typeof(o.fetch_token) = typeof(n.fetch_token) AND CAST(o.fetch_token AS BLOB) IS CAST(n.fetch_token AS BLOB))
                    AND (typeof(o.account_id) = typeof(n.account_id) AND CAST(o.account_id AS BLOB) IS CAST(n.account_id AS BLOB))
                    AND (typeof(o.message_id) = typeof(n.message_id) AND CAST(o.message_id AS BLOB) IS CAST(n.message_id AS BLOB))
                    AND (typeof(o.folder_id) = typeof(n.folder_id) AND CAST(o.folder_id AS BLOB) IS CAST(n.folder_id AS BLOB))
                    AND (typeof(o.route) = typeof(n.route) AND CAST(o.route AS BLOB) IS CAST(n.route AS BLOB))
                    AND (typeof(o.provider_message_id) = typeof(n.provider_message_id) AND CAST(o.provider_message_id AS BLOB) IS CAST(n.provider_message_id AS BLOB))
                    AND (typeof(o.imap_mailbox_path) = typeof(n.imap_mailbox_path) AND CAST(o.imap_mailbox_path AS BLOB) IS CAST(n.imap_mailbox_path AS BLOB))
                    AND (typeof(o.imap_uid_validity) = typeof(n.imap_uid_validity) AND CAST(o.imap_uid_validity AS BLOB) IS CAST(n.imap_uid_validity AS BLOB))
                    AND (typeof(o.prepared_at_utc) = typeof(n.prepared_at_utc) AND CAST(o.prepared_at_utc AS BLOB) IS CAST(n.prepared_at_utc AS BLOB))
                    AND (typeof(o.payload_version) = typeof(n.payload_version) AND CAST(o.payload_version AS BLOB) IS CAST(n.payload_version AS BLOB))
                    AND (typeof(o.payload_sha256) = typeof(n.payload_sha256) AND CAST(o.payload_sha256 AS BLOB) IS CAST(n.payload_sha256 AS BLOB))
                    AND (typeof(o.projection_status) = typeof(n.projection_status) AND CAST(o.projection_status AS BLOB) IS CAST(n.projection_status AS BLOB))
                    AND (typeof(o.diagnostic_codes_json) = typeof(n.diagnostic_codes_json) AND CAST(o.diagnostic_codes_json AS BLOB) IS CAST(n.diagnostic_codes_json AS BLOB))
                    AND (typeof(o.planned_blob_count) = typeof(n.planned_blob_count) AND CAST(o.planned_blob_count AS BLOB) IS CAST(n.planned_blob_count AS BLOB))
                    AND (typeof(o.attachment_count) = typeof(n.attachment_count) AND CAST(o.attachment_count AS BLOB) IS CAST(n.attachment_count AS BLOB))
                    AND (typeof(o.state) = typeof(n.state) AND CAST(o.state AS BLOB) IS CAST(n.state AS BLOB))
                    AND (typeof(o.completed_at_utc) = typeof(n.completed_at_utc) AND CAST(o.completed_at_utc AS BLOB) IS CAST(n.completed_at_utc AS BLOB))
                    AND (typeof(o.hold_code) = typeof(n.hold_code) AND CAST(o.hold_code AS BLOB) IS CAST(n.hold_code AS BLOB))))
            THEN 1 ELSE 0 END;

        -- Remove direct cross-table dependencies before dropping either original table.

        DROP TRIGGER provider_fetch_insert_identity;

        DROP TRIGGER provider_fetch_immutable;

        DROP TRIGGER provider_fetch_preserve_evidence;

        DROP TRIGGER provider_fetch_attachments_replacement_insert;

        DROP TRIGGER provider_fetch_attachments_replacement_update;

        DROP TRIGGER provider_fetch_mime_parts_replacement_insert;

        DROP TRIGGER provider_fetch_mime_parts_replacement_update;

        DROP TRIGGER provider_fetch_labels_replacement_insert;

        DROP TRIGGER provider_fetch_labels_replacement_update;

        DROP TRIGGER provider_fetch_operation_queue_replacement_insert;

        DROP TRIGGER provider_fetch_operation_queue_replacement_update;

        DROP TRIGGER provider_fetch_provider_message_aliases_replacement_insert;

        DROP TRIGGER provider_fetch_provider_message_aliases_replacement_update;

        DROP TRIGGER provider_fetch_messages_insert;

        DROP TRIGGER provider_fetch_messages_update;

        DROP TRIGGER provider_fetch_messages_delete;

        DROP TRIGGER provider_fetch_attachments_insert;

        DROP TRIGGER provider_fetch_attachments_update;

        DROP TRIGGER provider_fetch_attachments_delete;

        DROP TRIGGER provider_fetch_mime_parts_insert;

        DROP TRIGGER provider_fetch_mime_parts_update;

        DROP TRIGGER provider_fetch_mime_parts_delete;

        DROP TRIGGER provider_fetch_message_labels_insert;

        DROP TRIGGER provider_fetch_message_labels_update;

        DROP TRIGGER provider_fetch_message_labels_delete;

        DROP TRIGGER provider_fetch_accounts_insert;

        DROP TRIGGER provider_fetch_accounts_update;

        DROP TRIGGER provider_fetch_accounts_delete;

        DROP TRIGGER provider_fetch_labels_insert;

        DROP TRIGGER provider_fetch_labels_update;

        DROP TRIGGER provider_fetch_labels_delete;

        DROP TRIGGER provider_fetch_provider_message_locations_insert;

        DROP TRIGGER provider_fetch_provider_message_locations_update;

        DROP TRIGGER provider_fetch_provider_message_locations_delete;

        DROP TRIGGER provider_fetch_provider_message_aliases_insert;

        DROP TRIGGER provider_fetch_provider_message_aliases_update;

        DROP TRIGGER provider_fetch_provider_message_aliases_delete;

        DROP TRIGGER provider_fetch_operation_queue_insert;

        DROP TRIGGER provider_fetch_operation_queue_update;

        DROP TRIGGER provider_fetch_operation_queue_delete;

        DROP TRIGGER provider_fetch_folders_insert;

        DROP TRIGGER provider_fetch_folders_update;

        DROP TRIGGER provider_fetch_folders_delete;

        DROP TRIGGER provider_content_publication_admission;

        DROP TRIGGER provider_content_publication_diagnostics;

        DROP TRIGGER provider_content_publication_no_replace;

        DROP TRIGGER provider_content_publication_no_delete;

        DROP TRIGGER provider_content_publication_transition;

        DROP TRIGGER provider_content_blob_plan_admission;

        DROP TRIGGER provider_content_previous_message_admission;

        DROP TRIGGER provider_content_previous_attachments_admission;

        DROP TRIGGER provider_content_previous_parts_admission;

        DROP TRIGGER provider_content_previous_labels_admission;

        DROP TRIGGER provider_content_publication_terminal_plan_complete;

        DROP TRIGGER provider_content_publication_commit_complete;

        DROP TRIGGER provider_content_message_projection_assignment;

        DROP TRIGGER provider_content_message_historical_lineage;

        DROP TRIGGER provider_content_message_historical_lineage_update;

        DROP TABLE provider_content_fetch_tickets;

        DROP TABLE provider_content_publications;

        ALTER TABLE provider_content_fetch_tickets_upgrade38 RENAME TO provider_content_fetch_tickets;

        ALTER TABLE provider_content_publications_upgrade38 RENAME TO provider_content_publications;

        -- Restore access paths and every dependency verbatim, after both final names exist.

        CREATE UNIQUE INDEX ix_provider_fetch_current_target
            ON provider_content_fetch_tickets(account_id, message_id) WHERE is_current = 1;

        CREATE INDEX ix_provider_fetch_current_message
            ON provider_content_fetch_tickets(message_id) WHERE is_current = 1;

        CREATE INDEX ix_provider_fetch_current_folder
            ON provider_content_fetch_tickets(folder_id) WHERE is_current = 1;

        CREATE INDEX ix_provider_content_publications_message ON provider_content_publications(message_id, account_id, state, fetch_token);

        CREATE INDEX ix_provider_content_publications_account_planned
        ON provider_content_publications(account_id, fetch_token)
        WHERE state = 'Planned';

        CREATE TRIGGER provider_fetch_insert_identity
        BEFORE INSERT ON provider_content_fetch_tickets
        WHEN EXISTS(SELECT 1 FROM provider_content_fetch_tickets WHERE token = NEW.token)
          OR (NEW.is_current = 1 AND EXISTS(SELECT 1 FROM provider_content_fetch_tickets
              WHERE account_id = NEW.account_id AND message_id = NEW.message_id AND is_current = 1))
        BEGIN
            SELECT RAISE(ABORT, 'A provider fetch token cannot be replaced.');
        END;

        CREATE TRIGGER provider_fetch_immutable
        BEFORE UPDATE ON provider_content_fetch_tickets
        WHEN NEW.token IS NOT OLD.token OR NEW.account_id IS NOT OLD.account_id
          OR NEW.message_id IS NOT OLD.message_id OR NEW.folder_id IS NOT OLD.folder_id
          OR NEW.route IS NOT OLD.route OR NEW.provider_message_id IS NOT OLD.provider_message_id
          OR NEW.imap_mailbox_path IS NOT OLD.imap_mailbox_path
          OR NEW.imap_uid_validity IS NOT OLD.imap_uid_validity
          OR NEW.created_at_utc IS NOT OLD.created_at_utc
          OR NEW.is_current > OLD.is_current OR NEW.is_cancelled < OLD.is_cancelled
        BEGIN
            SELECT RAISE(ABORT, 'A provider fetch observation cannot be rebound or renewed.');
        END;

        CREATE TRIGGER provider_fetch_preserve_evidence
        BEFORE DELETE ON provider_content_fetch_tickets
        BEGIN
            SELECT RAISE(ABORT, 'Provider fetch observations are retained evidence.');
        END;

        CREATE TRIGGER provider_fetch_attachments_replacement_insert
        BEFORE INSERT ON attachments
        BEGIN
            UPDATE provider_content_fetch_tickets SET is_current = 0
            WHERE is_current = 1 AND (message_id IN (SELECT message_id FROM attachments WHERE id = NEW.id));
        END;

        CREATE TRIGGER provider_fetch_attachments_replacement_update
        BEFORE UPDATE ON attachments
        BEGIN
            UPDATE provider_content_fetch_tickets SET is_current = 0
            WHERE is_current = 1 AND (message_id IN (SELECT message_id FROM attachments WHERE id = NEW.id));
        END;

        CREATE TRIGGER provider_fetch_mime_parts_replacement_insert
        BEFORE INSERT ON mime_parts
        BEGIN
            UPDATE provider_content_fetch_tickets SET is_current = 0
            WHERE is_current = 1 AND (message_id IN (SELECT message_id FROM mime_parts WHERE id = NEW.id));
        END;

        CREATE TRIGGER provider_fetch_mime_parts_replacement_update
        BEFORE UPDATE ON mime_parts
        BEGIN
            UPDATE provider_content_fetch_tickets SET is_current = 0
            WHERE is_current = 1 AND (message_id IN (SELECT message_id FROM mime_parts WHERE id = NEW.id));
        END;

        CREATE TRIGGER provider_fetch_labels_replacement_insert
        BEFORE INSERT ON labels
        BEGIN
            UPDATE provider_content_fetch_tickets SET is_current = 0
            WHERE is_current = 1 AND (account_id IN (SELECT account_id FROM labels WHERE id = NEW.id) OR message_id IN (SELECT message_id FROM message_labels WHERE label_id = NEW.id));
        END;

        CREATE TRIGGER provider_fetch_labels_replacement_update
        BEFORE UPDATE ON labels
        BEGIN
            UPDATE provider_content_fetch_tickets SET is_current = 0
            WHERE is_current = 1 AND (account_id IN (SELECT account_id FROM labels WHERE id = NEW.id) OR message_id IN (SELECT message_id FROM message_labels WHERE label_id = NEW.id));
        END;

        CREATE TRIGGER provider_fetch_operation_queue_replacement_insert
        BEFORE INSERT ON operation_queue
        BEGIN
            UPDATE provider_content_fetch_tickets SET is_current = 0
            WHERE is_current = 1 AND (account_id IN (SELECT account_id FROM operation_queue WHERE id = NEW.id) OR message_id IN (SELECT message_id FROM operation_queue WHERE id = NEW.id));
        END;

        CREATE TRIGGER provider_fetch_operation_queue_replacement_update
        BEFORE UPDATE ON operation_queue
        BEGIN
            UPDATE provider_content_fetch_tickets SET is_current = 0
            WHERE is_current = 1 AND (account_id IN (SELECT account_id FROM operation_queue WHERE id = NEW.id) OR message_id IN (SELECT message_id FROM operation_queue WHERE id = NEW.id));
        END;

        CREATE TRIGGER provider_fetch_provider_message_aliases_replacement_insert
        BEFORE INSERT ON provider_message_aliases
        BEGIN
            UPDATE provider_content_fetch_tickets SET is_current = 0
            WHERE is_current = 1 AND (message_id IN (SELECT message_id FROM provider_message_aliases WHERE account_id = NEW.account_id AND folder_provider_path = NEW.folder_provider_path AND provider_message_id = NEW.provider_message_id AND uid_validity = NEW.uid_validity) OR account_id = NEW.account_id);
        END;

        CREATE TRIGGER provider_fetch_provider_message_aliases_replacement_update
        BEFORE UPDATE ON provider_message_aliases
        BEGIN
            UPDATE provider_content_fetch_tickets SET is_current = 0
            WHERE is_current = 1 AND (message_id IN (SELECT message_id FROM provider_message_aliases WHERE account_id = NEW.account_id AND folder_provider_path = NEW.folder_provider_path AND provider_message_id = NEW.provider_message_id AND uid_validity = NEW.uid_validity) OR account_id = NEW.account_id);
        END;

        CREATE TRIGGER provider_fetch_messages_insert
        AFTER INSERT ON messages
        BEGIN
            UPDATE provider_content_fetch_tickets SET is_current = 0
            WHERE is_current = 1 AND (message_id = NEW.id);
        END;

        CREATE TRIGGER provider_fetch_messages_update
        AFTER UPDATE ON messages
        BEGIN
            UPDATE provider_content_fetch_tickets SET is_current = 0
            WHERE is_current = 1 AND (message_id = OLD.id OR message_id = NEW.id);
        END;

        CREATE TRIGGER provider_fetch_messages_delete
        AFTER DELETE ON messages
        BEGIN
            UPDATE provider_content_fetch_tickets SET is_current = 0
            WHERE is_current = 1 AND (message_id = OLD.id);
        END;

        CREATE TRIGGER provider_fetch_attachments_insert
        AFTER INSERT ON attachments
        BEGIN
            UPDATE provider_content_fetch_tickets SET is_current = 0
            WHERE is_current = 1 AND (message_id = NEW.message_id);
        END;

        CREATE TRIGGER provider_fetch_attachments_update
        AFTER UPDATE ON attachments
        BEGIN
            UPDATE provider_content_fetch_tickets SET is_current = 0
            WHERE is_current = 1 AND (message_id = OLD.message_id OR message_id = NEW.message_id);
        END;

        CREATE TRIGGER provider_fetch_attachments_delete
        AFTER DELETE ON attachments
        BEGIN
            UPDATE provider_content_fetch_tickets SET is_current = 0
            WHERE is_current = 1 AND (message_id = OLD.message_id);
        END;

        CREATE TRIGGER provider_fetch_mime_parts_insert
        AFTER INSERT ON mime_parts
        BEGIN
            UPDATE provider_content_fetch_tickets SET is_current = 0
            WHERE is_current = 1 AND (message_id = NEW.message_id);
        END;

        CREATE TRIGGER provider_fetch_mime_parts_update
        AFTER UPDATE ON mime_parts
        BEGIN
            UPDATE provider_content_fetch_tickets SET is_current = 0
            WHERE is_current = 1 AND (message_id = OLD.message_id OR message_id = NEW.message_id);
        END;

        CREATE TRIGGER provider_fetch_mime_parts_delete
        AFTER DELETE ON mime_parts
        BEGIN
            UPDATE provider_content_fetch_tickets SET is_current = 0
            WHERE is_current = 1 AND (message_id = OLD.message_id);
        END;

        CREATE TRIGGER provider_fetch_message_labels_insert
        AFTER INSERT ON message_labels
        BEGIN
            UPDATE provider_content_fetch_tickets SET is_current = 0
            WHERE is_current = 1 AND (message_id = NEW.message_id);
        END;

        CREATE TRIGGER provider_fetch_message_labels_update
        AFTER UPDATE ON message_labels
        BEGIN
            UPDATE provider_content_fetch_tickets SET is_current = 0
            WHERE is_current = 1 AND (message_id = OLD.message_id OR message_id = NEW.message_id);
        END;

        CREATE TRIGGER provider_fetch_message_labels_delete
        AFTER DELETE ON message_labels
        BEGIN
            UPDATE provider_content_fetch_tickets SET is_current = 0
            WHERE is_current = 1 AND (message_id = OLD.message_id);
        END;

        CREATE TRIGGER provider_fetch_accounts_insert
        AFTER INSERT ON accounts
        BEGIN
            UPDATE provider_content_fetch_tickets SET is_current = 0
            WHERE is_current = 1 AND (account_id = NEW.id);
        END;

        CREATE TRIGGER provider_fetch_accounts_update
        AFTER UPDATE ON accounts
        BEGIN
            UPDATE provider_content_fetch_tickets SET is_current = 0
            WHERE is_current = 1 AND (account_id = OLD.id OR account_id = NEW.id);
        END;

        CREATE TRIGGER provider_fetch_accounts_delete
        AFTER DELETE ON accounts
        BEGIN
            UPDATE provider_content_fetch_tickets SET is_current = 0
            WHERE is_current = 1 AND (account_id = OLD.id);
        END;

        CREATE TRIGGER provider_fetch_labels_insert
        AFTER INSERT ON labels
        BEGIN
            UPDATE provider_content_fetch_tickets SET is_current = 0
            WHERE is_current = 1 AND (account_id = NEW.account_id OR message_id IN (SELECT message_id FROM message_labels WHERE label_id = NEW.id));
        END;

        CREATE TRIGGER provider_fetch_labels_update
        AFTER UPDATE ON labels
        BEGIN
            UPDATE provider_content_fetch_tickets SET is_current = 0
            WHERE is_current = 1 AND (account_id = OLD.account_id OR account_id = NEW.account_id OR message_id IN (SELECT message_id FROM message_labels WHERE label_id = OLD.id OR label_id = NEW.id));
        END;

        CREATE TRIGGER provider_fetch_labels_delete
        BEFORE DELETE ON labels
        BEGIN
            UPDATE provider_content_fetch_tickets SET is_current = 0
            WHERE is_current = 1 AND (account_id = OLD.account_id OR message_id IN (SELECT message_id FROM message_labels WHERE label_id = OLD.id));
        END;

        CREATE TRIGGER provider_fetch_provider_message_locations_insert
        AFTER INSERT ON provider_message_locations
        BEGIN
            UPDATE provider_content_fetch_tickets SET is_current = 0
            WHERE is_current = 1 AND (account_id = NEW.account_id OR message_id = NEW.message_id);
        END;

        CREATE TRIGGER provider_fetch_provider_message_locations_update
        AFTER UPDATE ON provider_message_locations
        BEGIN
            UPDATE provider_content_fetch_tickets SET is_current = 0
            WHERE is_current = 1 AND (account_id = OLD.account_id OR message_id = OLD.message_id OR account_id = NEW.account_id OR message_id = NEW.message_id);
        END;

        CREATE TRIGGER provider_fetch_provider_message_locations_delete
        AFTER DELETE ON provider_message_locations
        BEGIN
            UPDATE provider_content_fetch_tickets SET is_current = 0
            WHERE is_current = 1 AND (account_id = OLD.account_id OR message_id = OLD.message_id);
        END;

        CREATE TRIGGER provider_fetch_provider_message_aliases_insert
        AFTER INSERT ON provider_message_aliases
        BEGIN
            UPDATE provider_content_fetch_tickets SET is_current = 0
            WHERE is_current = 1 AND (account_id = NEW.account_id OR message_id = NEW.message_id);
        END;

        CREATE TRIGGER provider_fetch_provider_message_aliases_update
        AFTER UPDATE ON provider_message_aliases
        BEGIN
            UPDATE provider_content_fetch_tickets SET is_current = 0
            WHERE is_current = 1 AND (account_id = OLD.account_id OR message_id = OLD.message_id OR account_id = NEW.account_id OR message_id = NEW.message_id);
        END;

        CREATE TRIGGER provider_fetch_provider_message_aliases_delete
        AFTER DELETE ON provider_message_aliases
        BEGIN
            UPDATE provider_content_fetch_tickets SET is_current = 0
            WHERE is_current = 1 AND (account_id = OLD.account_id OR message_id = OLD.message_id);
        END;

        CREATE TRIGGER provider_fetch_operation_queue_insert
        AFTER INSERT ON operation_queue
        BEGIN
            UPDATE provider_content_fetch_tickets SET is_current = 0
            WHERE is_current = 1 AND (message_id = NEW.message_id OR account_id = NEW.account_id);
        END;

        CREATE TRIGGER provider_fetch_operation_queue_update
        AFTER UPDATE ON operation_queue
        BEGIN
            UPDATE provider_content_fetch_tickets SET is_current = 0
            WHERE is_current = 1 AND (message_id = OLD.message_id OR account_id = OLD.account_id OR message_id = NEW.message_id OR account_id = NEW.account_id);
        END;

        CREATE TRIGGER provider_fetch_operation_queue_delete
        AFTER DELETE ON operation_queue
        BEGIN
            UPDATE provider_content_fetch_tickets SET is_current = 0
            WHERE is_current = 1 AND (message_id = OLD.message_id OR account_id = OLD.account_id);
        END;

        CREATE TRIGGER provider_fetch_folders_insert
        AFTER INSERT ON folders
        BEGIN
            UPDATE provider_content_fetch_tickets SET is_current = 0
            WHERE is_current = 1 AND (folder_id = NEW.id);
        END;

        CREATE TRIGGER provider_fetch_folders_update
        AFTER UPDATE OF id, account_id, provider_path, kind ON folders
        BEGIN
            UPDATE provider_content_fetch_tickets SET is_current = 0
            WHERE is_current = 1 AND (folder_id = OLD.id OR folder_id = NEW.id);
        END;

        CREATE TRIGGER provider_fetch_folders_delete
        AFTER DELETE ON folders
        BEGIN
            UPDATE provider_content_fetch_tickets SET is_current = 0
            WHERE is_current = 1 AND (folder_id = OLD.id);
        END;

        CREATE TRIGGER provider_content_publication_admission
        BEFORE INSERT ON provider_content_publications
        WHEN NEW.state IS NOT 'Planned' OR NOT EXISTS(
            SELECT 1 FROM provider_content_fetch_tickets t WHERE t.token = NEW.fetch_token
                AND t.is_current = 1 AND t.is_cancelled = 0
                AND t.account_id IS NEW.account_id AND t.message_id IS NEW.message_id
                AND t.folder_id IS NEW.folder_id AND t.route IS NEW.route
                AND t.provider_message_id IS NEW.provider_message_id
                AND t.imap_mailbox_path IS NEW.imap_mailbox_path
                AND t.imap_uid_validity IS NEW.imap_uid_validity)
        BEGIN
            SELECT RAISE(ABORT, 'A provider publication requires its current exact fetch ticket.');
        END;

        CREATE TRIGGER provider_content_publication_diagnostics
        BEFORE INSERT ON provider_content_publications
        WHEN EXISTS(SELECT 1 FROM json_each(NEW.diagnostic_codes_json) WHERE type IS NOT 'integer' OR value NOT BETWEEN 1 AND 11)
            OR (SELECT COUNT(*) FROM json_each(NEW.diagnostic_codes_json)) !=
               (SELECT COUNT(DISTINCT value) FROM json_each(NEW.diagnostic_codes_json))
            OR NEW.diagnostic_codes_json IS NOT (
                SELECT '[' || COALESCE(group_concat(value, ','), '') || ']'
                FROM (SELECT value FROM json_each(NEW.diagnostic_codes_json) ORDER BY value))
        BEGIN
            SELECT RAISE(ABORT, 'Provider projection diagnostics must be canonical sorted distinct known codes.');
        END;

        CREATE TRIGGER provider_content_publication_no_replace
        BEFORE INSERT ON provider_content_publications
        WHEN EXISTS(SELECT 1 FROM provider_content_publications WHERE fetch_token = NEW.fetch_token)
        BEGIN
            SELECT RAISE(ABORT, 'A provider publication outcome cannot be replaced.');
        END;

        CREATE TRIGGER provider_content_publication_no_delete
        BEFORE DELETE ON provider_content_publications
        BEGIN
            SELECT RAISE(ABORT, 'Provider publication outcomes are retained.');
        END;

        CREATE TRIGGER provider_content_publication_transition
        BEFORE UPDATE ON provider_content_publications
        WHEN NEW.fetch_token IS NOT OLD.fetch_token OR
            NEW.account_id IS NOT OLD.account_id OR
            NEW.message_id IS NOT OLD.message_id OR
            NEW.folder_id IS NOT OLD.folder_id OR
            NEW.route IS NOT OLD.route OR
            NEW.provider_message_id IS NOT OLD.provider_message_id OR
            NEW.imap_mailbox_path IS NOT OLD.imap_mailbox_path OR
            NEW.imap_uid_validity IS NOT OLD.imap_uid_validity OR
            NEW.prepared_at_utc IS NOT OLD.prepared_at_utc OR
            NEW.payload_version IS NOT OLD.payload_version OR
            NEW.payload_sha256 IS NOT OLD.payload_sha256 OR
            NEW.projection_status IS NOT OLD.projection_status OR
            NEW.diagnostic_codes_json IS NOT OLD.diagnostic_codes_json OR
            NEW.planned_blob_count IS NOT OLD.planned_blob_count OR
            NEW.attachment_count IS NOT OLD.attachment_count OR OLD.state IS NOT 'Planned' OR NEW.state NOT IN ('Committed', 'Held')
        BEGIN
            SELECT RAISE(ABORT, 'A provider publication can only finish once without rebinding.');
        END;

        CREATE TRIGGER provider_content_blob_plan_admission
        BEFORE INSERT ON provider_content_publication_blobs
        WHEN NOT EXISTS(SELECT 1 FROM provider_content_publications p WHERE p.fetch_token = NEW.fetch_token AND p.state = 'Planned'
            AND NEW.ordinal < p.planned_blob_count AND (NEW.kind = 'RawMime' OR (p.projection_status = 1 AND NEW.ordinal <= p.attachment_count)))
            OR (NEW.kind = 'Attachment' AND NEW.plaintext_length +
                (SELECT COALESCE(SUM(plaintext_length), 0) FROM provider_content_publication_blobs WHERE fetch_token = NEW.fetch_token AND kind = 'Attachment') > 268435456)
        BEGIN
            SELECT RAISE(ABORT, 'A provider blob plan does not match its planned publication.');
        END;

        CREATE TRIGGER provider_content_previous_message_admission
        BEFORE INSERT ON provider_content_previous_messages
        WHEN NOT EXISTS(SELECT 1 FROM provider_content_publications p WHERE p.fetch_token = NEW.fetch_token AND p.state = 'Planned' AND p.message_id IS NEW.id AND p.account_id IS NEW.account_id AND p.folder_id IS NEW.folder_id)
        BEGIN
            SELECT RAISE(ABORT, 'The prior aggregate must match its planned provider target.');
        END;

        CREATE TRIGGER provider_content_previous_attachments_admission
        BEFORE INSERT ON provider_content_previous_attachments
        WHEN NOT EXISTS(SELECT 1 FROM provider_content_publications p JOIN provider_content_previous_messages h ON h.fetch_token = p.fetch_token
            WHERE p.fetch_token = NEW.fetch_token AND p.state = 'Planned' AND h.id IS NEW.message_id
              AND (SELECT COUNT(*) FROM provider_content_previous_attachments WHERE fetch_token = NEW.fetch_token) < h.attachment_count)
        BEGIN
            SELECT RAISE(ABORT, 'Prior aggregate children require their exact bounded header.');
        END;

        CREATE TRIGGER provider_content_previous_parts_admission
        BEFORE INSERT ON provider_content_previous_parts
        WHEN NOT EXISTS(SELECT 1 FROM provider_content_publications p JOIN provider_content_previous_messages h ON h.fetch_token = p.fetch_token
            WHERE p.fetch_token = NEW.fetch_token AND p.state = 'Planned' AND h.id IS NEW.message_id
              AND (SELECT COUNT(*) FROM provider_content_previous_parts WHERE fetch_token = NEW.fetch_token) < h.part_count)
        BEGIN
            SELECT RAISE(ABORT, 'Prior aggregate children require their exact bounded header.');
        END;

        CREATE TRIGGER provider_content_previous_labels_admission
        BEFORE INSERT ON provider_content_previous_labels
        WHEN NOT EXISTS(SELECT 1 FROM provider_content_publications p JOIN provider_content_previous_messages h ON h.fetch_token = p.fetch_token
            WHERE p.fetch_token = NEW.fetch_token AND p.state = 'Planned' AND h.id IS NEW.message_id AND p.account_id IS NEW.label_account_id
              AND (SELECT COUNT(*) FROM provider_content_previous_labels WHERE fetch_token = NEW.fetch_token) < h.label_count)
        BEGIN
            SELECT RAISE(ABORT, 'Prior aggregate children require their exact bounded header.');
        END;

        CREATE TRIGGER provider_content_publication_terminal_plan_complete
        BEFORE UPDATE ON provider_content_publications
        WHEN NEW.state IN ('Committed', 'Held') AND (
            (SELECT COUNT(*) FROM provider_content_publication_blobs WHERE fetch_token = NEW.fetch_token) != NEW.planned_blob_count
            OR (SELECT COUNT(*) FROM provider_content_publication_blobs WHERE fetch_token = NEW.fetch_token AND kind = 'RawMime' AND ordinal = 0) != 1
            OR (SELECT COUNT(*) FROM provider_content_publication_blobs WHERE fetch_token = NEW.fetch_token AND kind = 'Attachment') != NEW.attachment_count)
        BEGIN
            SELECT RAISE(ABORT, 'A terminal provider publication requires its complete immutable blob plan.');
        END;

        CREATE TRIGGER provider_content_publication_commit_complete
        BEFORE UPDATE ON provider_content_publications
        WHEN NEW.state = 'Committed' AND (
            NOT EXISTS(SELECT 1 FROM provider_content_previous_messages h WHERE h.fetch_token = NEW.fetch_token
                AND h.id IS NEW.message_id AND h.account_id IS NEW.account_id AND h.folder_id IS NEW.folder_id
                AND h.attachment_count = (SELECT COUNT(*) FROM provider_content_previous_attachments WHERE fetch_token = NEW.fetch_token)
                AND h.part_count = (SELECT COUNT(*) FROM provider_content_previous_parts WHERE fetch_token = NEW.fetch_token)
                AND h.label_count = (SELECT COUNT(*) FROM provider_content_previous_labels WHERE fetch_token = NEW.fetch_token))
            OR NOT EXISTS(SELECT 1 FROM messages m JOIN provider_content_publication_blobs b ON b.fetch_token = NEW.fetch_token AND b.ordinal = 0
                WHERE m.id IS NEW.message_id AND m.account_id IS NEW.account_id AND m.folder_id IS NEW.folder_id
                  AND m.raw_mime_storage_key IS b.storage_key AND m.content_publication_token IS NEW.fetch_token
                  AND m.content_projection_status IS NEW.projection_status
                  AND m.content_diagnostic_codes_json IS NEW.diagnostic_codes_json))
        BEGIN
            SELECT RAISE(ABORT, 'Provider publication acknowledgement requires a complete archive and live selection.');
        END;

        CREATE TRIGGER provider_content_message_projection_assignment
        BEFORE UPDATE OF content_projection_status, content_diagnostic_codes_json, content_publication_token ON messages
        WHEN NOT (
            (NEW.content_projection_status = 0 AND NEW.content_diagnostic_codes_json = '[]'
                AND (NEW.content_publication_token IS OLD.content_publication_token
                    OR (OLD.content_publication_token IS NULL AND EXISTS(SELECT 1 FROM provider_content_publications p
                        WHERE p.fetch_token IS NEW.content_publication_token AND p.state = 'Committed'
                          AND p.message_id IS NEW.id AND p.account_id IS NEW.account_id))))
            OR EXISTS(SELECT 1 FROM provider_content_publications p JOIN provider_content_publication_blobs b ON b.fetch_token = p.fetch_token AND b.ordinal = 0
                WHERE p.fetch_token IS NEW.content_publication_token AND p.state = 'Planned'
                  AND p.message_id IS NEW.id AND p.account_id IS NEW.account_id AND p.folder_id IS NEW.folder_id
                  AND b.storage_key IS NEW.raw_mime_storage_key
                  AND p.projection_status IS NEW.content_projection_status
                  AND p.diagnostic_codes_json IS NEW.content_diagnostic_codes_json))
        BEGIN
            SELECT RAISE(ABORT, 'Provider projection assignment requires its planned exact publication.');
        END;

        CREATE TRIGGER provider_content_message_historical_lineage
        AFTER INSERT ON messages
        BEGIN
            UPDATE messages SET content_publication_token = (
                SELECT fetch_token FROM provider_content_publications WHERE message_id = NEW.id AND account_id = NEW.account_id
                    AND state = 'Committed' ORDER BY fetch_token LIMIT 1)
            WHERE id = NEW.id AND content_projection_status = 0 AND content_publication_token IS NULL
                AND EXISTS(SELECT 1 FROM provider_content_publications WHERE message_id = NEW.id AND account_id = NEW.account_id AND state = 'Committed');
        END;

        CREATE TRIGGER provider_content_message_historical_lineage_update
        AFTER UPDATE OF id, account_id ON messages
        WHEN NEW.id IS NOT OLD.id OR NEW.account_id IS NOT OLD.account_id
        BEGIN
            UPDATE messages SET content_publication_token = (
                SELECT fetch_token FROM provider_content_publications WHERE message_id = NEW.id AND account_id = NEW.account_id
                    AND state = 'Committed' ORDER BY fetch_token LIMIT 1)
            WHERE id = NEW.id AND content_projection_status = 0 AND content_publication_token IS NULL
                AND EXISTS(SELECT 1 FROM provider_content_publications WHERE message_id = NEW.id AND account_id = NEW.account_id AND state = 'Committed');
        END;

        UPDATE provider_content_route_upgrade38_assert SET valid = CASE WHEN
            ticket_count = (SELECT COUNT(*) FROM provider_content_fetch_tickets)
            AND publication_count = (SELECT COUNT(*) FROM provider_content_publications)
            AND (SELECT COUNT(*) FROM sqlite_schema WHERE type = 'trigger' AND name IN (
                    'provider_fetch_insert_identity',
                    'provider_fetch_immutable',
                    'provider_fetch_preserve_evidence',
                    'provider_fetch_attachments_replacement_insert',
                    'provider_fetch_attachments_replacement_update',
                    'provider_fetch_mime_parts_replacement_insert',
                    'provider_fetch_mime_parts_replacement_update',
                    'provider_fetch_labels_replacement_insert',
                    'provider_fetch_labels_replacement_update',
                    'provider_fetch_operation_queue_replacement_insert',
                    'provider_fetch_operation_queue_replacement_update',
                    'provider_fetch_provider_message_aliases_replacement_insert',
                    'provider_fetch_provider_message_aliases_replacement_update',
                    'provider_fetch_messages_insert',
                    'provider_fetch_messages_update',
                    'provider_fetch_messages_delete',
                    'provider_fetch_attachments_insert',
                    'provider_fetch_attachments_update',
                    'provider_fetch_attachments_delete',
                    'provider_fetch_mime_parts_insert',
                    'provider_fetch_mime_parts_update',
                    'provider_fetch_mime_parts_delete',
                    'provider_fetch_message_labels_insert',
                    'provider_fetch_message_labels_update',
                    'provider_fetch_message_labels_delete',
                    'provider_fetch_accounts_insert',
                    'provider_fetch_accounts_update',
                    'provider_fetch_accounts_delete',
                    'provider_fetch_labels_insert',
                    'provider_fetch_labels_update',
                    'provider_fetch_labels_delete',
                    'provider_fetch_provider_message_locations_insert',
                    'provider_fetch_provider_message_locations_update',
                    'provider_fetch_provider_message_locations_delete',
                    'provider_fetch_provider_message_aliases_insert',
                    'provider_fetch_provider_message_aliases_update',
                    'provider_fetch_provider_message_aliases_delete',
                    'provider_fetch_operation_queue_insert',
                    'provider_fetch_operation_queue_update',
                    'provider_fetch_operation_queue_delete',
                    'provider_fetch_folders_insert',
                    'provider_fetch_folders_update',
                    'provider_fetch_folders_delete',
                    'provider_content_publication_admission',
                    'provider_content_publication_diagnostics',
                    'provider_content_publication_no_replace',
                    'provider_content_publication_no_delete',
                    'provider_content_publication_transition',
                    'provider_content_blob_plan_admission',
                    'provider_content_previous_message_admission',
                    'provider_content_previous_attachments_admission',
                    'provider_content_previous_parts_admission',
                    'provider_content_previous_labels_admission',
                    'provider_content_publication_terminal_plan_complete',
                    'provider_content_publication_commit_complete',
                    'provider_content_message_projection_assignment',
                    'provider_content_message_historical_lineage',
                    'provider_content_message_historical_lineage_update')) = 58
            AND (SELECT COUNT(*) FROM sqlite_schema WHERE type = 'index' AND name IN (
                    'ix_provider_fetch_current_target',
                    'ix_provider_fetch_current_message',
                    'ix_provider_fetch_current_folder',
                    'ix_provider_content_publications_message',
                    'ix_provider_content_publications_account_planned')) = 5
            THEN 1 ELSE 0 END;

        DROP TABLE provider_content_route_upgrade38_assert;
        """;
}
