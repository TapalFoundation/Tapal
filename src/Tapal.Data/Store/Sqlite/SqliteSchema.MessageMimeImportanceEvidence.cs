namespace Tapal.Data.Store.Sqlite;

public static partial class SqliteSchema
{
    public const string MessageMimeImportanceEvidenceMigrationId = "0115_message_mime_importance_evidence";

    // Historical rows remain Unknown. No raw content is read or reclassified.
    public const string MessageMimeImportanceEvidenceMigrationSql = """
        ALTER TABLE messages ADD COLUMN mime_importance INTEGER NULL
            CHECK(mime_importance IS NULL OR
                (typeof(mime_importance) = 'integer' AND mime_importance IN (1,2,3)));
        ALTER TABLE messages ADD COLUMN mime_importance_raw_sha256 TEXT NULL
            CHECK((mime_importance IS NULL AND mime_importance_raw_sha256 IS NULL) OR
                (mime_importance IS NOT NULL AND mime_importance IN (1,2,3) AND
                 typeof(mime_importance_raw_sha256) = 'text' AND length(mime_importance_raw_sha256) = 64 AND
                 instr(mime_importance_raw_sha256, char(0)) = 0 AND
                 mime_importance_raw_sha256 NOT GLOB '*[^0-9a-f]*'));
        ALTER TABLE provider_content_publications ADD COLUMN importance_evidence_sha256 TEXT NULL
            CHECK(importance_evidence_sha256 IS NULL OR
                (typeof(importance_evidence_sha256) = 'text' AND length(importance_evidence_sha256) = 64 AND
                 instr(importance_evidence_sha256, char(0)) = 0 AND
                 importance_evidence_sha256 NOT GLOB '*[^0-9a-f]*'));

        CREATE TRIGGER provider_content_importance_new_plan
        BEFORE INSERT ON provider_content_publications
        WHEN NEW.importance_evidence_sha256 IS NULL
        BEGIN
            SELECT RAISE(ABORT, 'New provider plans require versioned MIME Importance evidence binding.');
        END;
        CREATE TRIGGER provider_content_importance_immutable
        BEFORE UPDATE OF importance_evidence_sha256 ON provider_content_publications
        WHEN NEW.importance_evidence_sha256 IS NOT OLD.importance_evidence_sha256
        BEGIN
            SELECT RAISE(ABORT, 'Provider MIME Importance evidence binding is immutable.');
        END;

        CREATE VIEW selected_message_mime_importance AS
        SELECT m.id AS message_id, m.mime_importance AS importance
        FROM messages m
        JOIN provider_content_publications p ON p.fetch_token = m.content_publication_token
        JOIN provider_content_publication_blobs b ON b.fetch_token = p.fetch_token AND b.ordinal = 0
        WHERE m.mime_importance IN (1,2,3) AND m.content_projection_status = 1
          AND p.state = 'Committed' AND p.message_id IS m.id AND p.account_id IS m.account_id
          AND p.payload_version = 1 AND p.importance_evidence_sha256 IS NOT NULL
          AND p.projection_status = 1 AND b.kind = 'RawMime'
          AND b.storage_key IS m.raw_mime_storage_key AND b.sha256 IS m.mime_importance_raw_sha256
        UNION ALL
        SELECT m.id AS message_id, m.mime_importance AS importance
        FROM messages m JOIN local_import_message_creations c ON c.message_id = m.id
        WHERE m.mime_importance IN (1,2,3) AND c.account_id IS m.account_id
          AND c.raw_storage_key IS m.raw_mime_storage_key
          AND c.content_fingerprint IS ('mime-bytes-v2:sha256:' || m.mime_importance_raw_sha256);

        CREATE TRIGGER message_mime_importance_content_change
        AFTER UPDATE OF id, account_id, raw_mime_storage_key, plain_text_body, html_body,
            body_preview, subject, from_address, to_json, cc_json, bcc_json,
            is_body_truncated, has_attachments, content_projection_status,
            content_publication_token ON messages
        WHEN NEW.id IS NOT OLD.id OR NEW.account_id IS NOT OLD.account_id OR
             NEW.content_projection_status IS NOT OLD.content_projection_status OR
             NEW.content_publication_token IS NOT OLD.content_publication_token OR
             NEW.raw_mime_storage_key IS NOT OLD.raw_mime_storage_key OR
             NEW.plain_text_body IS NOT OLD.plain_text_body OR NEW.html_body IS NOT OLD.html_body OR
             NEW.body_preview IS NOT OLD.body_preview OR NEW.subject IS NOT OLD.subject OR
             NEW.from_address IS NOT OLD.from_address OR NEW.to_json IS NOT OLD.to_json OR
             NEW.cc_json IS NOT OLD.cc_json OR NEW.bcc_json IS NOT OLD.bcc_json OR
             NEW.is_body_truncated IS NOT OLD.is_body_truncated OR NEW.has_attachments IS NOT OLD.has_attachments
        BEGIN
            UPDATE messages SET mime_importance = NULL, mime_importance_raw_sha256 = NULL WHERE id = NEW.id;
        END;
        """;

    public static string BuildImportanceRestoreCatalog115Schema() =>
        BuildGraphClaimRestoreCatalog114Schema()
            .Replace("<=114", "<=115", StringComparison.Ordinal)
            .Replace("BETWEEN 94 AND 114", "BETWEEN 94 AND 115", StringComparison.Ordinal);

    public static string BuildMessageMimeImportanceEvidenceMigrationSql() =>
        MessageMimeImportanceEvidenceMigrationSql + "\n" +
        BuildGraphClaimRestoreCatalog114Migration()
            .Replace(BuildGraphClaimRestoreCatalog114Schema(), BuildImportanceRestoreCatalog115Schema(), StringComparison.Ordinal)
            .Replace("_snapshot114", "_snapshot115", StringComparison.Ordinal);
}
