namespace Tapal.Data.Store.Sqlite;

public static partial class SqliteSchema
{
    public const string MessageMimeListEvidenceMigrationId = "0085_message_mime_list_evidence";

    // Existing messages remain unknown. A row is present only for a bounded,
    // parser-observed MIME List-ID, never for a provider label or sender guess.
    public const string MessageMimeListEvidenceMigrationSql = """
        -- Historical v1 rows remain null and readable. New plans must bind a
        -- separately framed v2 digest without rebuilding the v1 journal table.
        ALTER TABLE provider_content_publications ADD COLUMN list_evidence_sha256 TEXT NULL
            CHECK(list_evidence_sha256 IS NULL OR
                (typeof(list_evidence_sha256) = 'text' AND length(list_evidence_sha256) = 64
                 AND list_evidence_sha256 NOT GLOB '*[^0-9a-f]*'));

        CREATE TRIGGER provider_content_list_evidence_new_plan
        BEFORE INSERT ON provider_content_publications
        WHEN NEW.list_evidence_sha256 IS NULL
        BEGIN
            SELECT RAISE(ABORT, 'New provider plans require versioned List-ID evidence binding.');
        END;

        CREATE TRIGGER provider_content_list_evidence_immutable
        BEFORE UPDATE OF list_evidence_sha256 ON provider_content_publications
        WHEN NEW.list_evidence_sha256 IS NOT OLD.list_evidence_sha256
        BEGIN
            SELECT RAISE(ABORT, 'Provider List-ID evidence binding is immutable.');
        END;

        CREATE TABLE message_mime_list_evidence (
            message_id TEXT NOT NULL COLLATE BINARY PRIMARY KEY
                REFERENCES messages(id) ON DELETE CASCADE,
            observed_list_id TEXT NOT NULL COLLATE BINARY CHECK(
                typeof(observed_list_id) = 'text' AND
                length(observed_list_id) BETWEEN 3 AND 253 AND
                length(CAST(observed_list_id AS BLOB)) = length(observed_list_id) AND
                observed_list_id GLOB '*.*' AND
                observed_list_id NOT GLOB '*[^A-Za-z0-9._+-]*' AND
                observed_list_id NOT GLOB '*..*' AND
                substr(observed_list_id, 1, 1) != '.' AND
                substr(observed_list_id, -1, 1) != '.'),
            source INTEGER NOT NULL CHECK(typeof(source) = 'integer' AND source = 5)
        ) WITHOUT ROWID;

        CREATE INDEX ix_message_mime_list_evidence_lookup
            ON message_mime_list_evidence(observed_list_id, message_id);

        -- Summary reads only expose evidence selected by the currently committed
        -- complete content publication. A historical v1 receipt grants no List-ID.
        CREATE VIEW selected_message_mime_list_evidence AS
        SELECT e.message_id, e.observed_list_id
        FROM message_mime_list_evidence e
        JOIN messages m ON m.id = e.message_id
        JOIN provider_content_publications p ON p.fetch_token = m.content_publication_token
        JOIN provider_content_publication_blobs b ON b.fetch_token = p.fetch_token AND b.ordinal = 0
        WHERE m.content_projection_status = 1 AND p.state = 'Committed'
          AND p.message_id IS m.id AND p.account_id IS m.account_id
          AND p.payload_version = 1 AND p.list_evidence_sha256 IS NOT NULL
          AND p.projection_status = 1 AND b.kind = 'RawMime'
          AND b.storage_key IS m.raw_mime_storage_key;

        -- A separate content writer may replace the MIME or its projection.
        -- Provider publication restores its newly verified value later in the
        -- same transaction. Summary-only updates preserve equal content fields.
        CREATE TRIGGER message_mime_list_evidence_content_change
        AFTER UPDATE OF id, account_id, raw_mime_storage_key, plain_text_body, html_body,
            body_preview, subject, from_address, to_json, cc_json, bcc_json,
            is_body_truncated, has_attachments, content_projection_status,
            content_publication_token ON messages
        WHEN NEW.id IS NOT OLD.id OR NEW.account_id IS NOT OLD.account_id OR
             NEW.content_projection_status IS NOT OLD.content_projection_status OR
             NEW.content_publication_token IS NOT OLD.content_publication_token OR
             NEW.raw_mime_storage_key IS NOT OLD.raw_mime_storage_key OR
             NEW.plain_text_body IS NOT OLD.plain_text_body OR
             NEW.html_body IS NOT OLD.html_body OR
             NEW.body_preview IS NOT OLD.body_preview OR
             NEW.subject IS NOT OLD.subject OR
             NEW.from_address IS NOT OLD.from_address OR
             NEW.to_json IS NOT OLD.to_json OR
             NEW.cc_json IS NOT OLD.cc_json OR
             NEW.bcc_json IS NOT OLD.bcc_json OR
             NEW.is_body_truncated IS NOT OLD.is_body_truncated OR
             NEW.has_attachments IS NOT OLD.has_attachments
        BEGIN
            DELETE FROM message_mime_list_evidence WHERE message_id = OLD.id OR message_id = NEW.id;
        END;
        """;
}
