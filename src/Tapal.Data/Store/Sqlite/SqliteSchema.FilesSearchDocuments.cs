namespace Tapal.Data.Store.Sqlite;

public static partial class SqliteSchema
{
    // Full ID reserved by Root for coherent private source preparation only.
    public const string FilesSearchDocumentsMigrationId = "0110_files_search_documents";
    public const string FilesSearchIndexDefinitionSha256 = "25f0962051d0c11f8ed2c2271ebfe97cd60afc168170ee786486caffbe2086d7";
    public const string FilesSearchDocumentsMigrationFingerprint = "71da30d2d8800f41f38f5368f0ae1215f728aae9c788d4e6786eee3104115508";
    public static string FilesSearchDocumentsMigrationSql => FilesSearchIndexSchemaSql + "\n" + BuildSupportedRestoreFilesCatalogSchema();
    private const string FilesSearchIndexSchemaSql = """
        DROP TABLE attachments_fts;

        CREATE TABLE files_search_documents (
            document_id INTEGER PRIMARY KEY AUTOINCREMENT CHECK(document_id > 0),
            attachment_id TEXT NOT NULL COLLATE BINARY UNIQUE CHECK(typeof(attachment_id)='text'),
            message_id TEXT NOT NULL COLLATE BINARY CHECK(typeof(message_id)='text'),
            file_name TEXT NOT NULL CHECK(typeof(file_name)='text'),
            content_type TEXT NOT NULL CHECK(typeof(content_type)='text'),
            message_subject TEXT NOT NULL CHECK(typeof(message_subject)='text'),
            sender TEXT NOT NULL CHECK(typeof(sender)='text')
        );

        CREATE INDEX ix_files_search_documents_message ON files_search_documents(message_id);

        CREATE TABLE files_search_index_state (
            singleton INTEGER NOT NULL PRIMARY KEY CHECK(singleton=1),
            definition_version INTEGER NOT NULL CHECK(definition_version=1),
            tokenizer_version INTEGER NOT NULL CHECK(tokenizer_version=1),
            query_version INTEGER NOT NULL CHECK(query_version=1),
            trusted INTEGER NOT NULL CHECK(trusted IN (0,1)),
            generation TEXT NOT NULL CHECK(typeof(generation)='text' AND length(generation)=32
                AND length(CAST(generation AS BLOB))=32 AND generation NOT GLOB '*[^0-9a-f]*')
        ) WITHOUT ROWID;

        CREATE VIRTUAL TABLE files_search_fts USING fts5(
            attachment_id UNINDEXED, file_name, content_type, message_subject, sender,
            content='files_search_documents', content_rowid='document_id',
            tokenize='unicode61 remove_diacritics 1', prefix='2 3'
        );

        CREATE TRIGGER files_search_documents_identity_immutable
        BEFORE UPDATE OF document_id,attachment_id,message_id ON files_search_documents
        BEGIN
        SELECT CASE WHEN NOT (NEW.document_id IS OLD.document_id AND NEW.attachment_id IS OLD.attachment_id AND NEW.message_id IS OLD.message_id) THEN RAISE(ABORT, 'Files document identity is immutable.') END;
        END;

        CREATE TRIGGER files_search_documents_insert
        AFTER INSERT ON files_search_documents
        BEGIN
        INSERT INTO files_search_fts(rowid,attachment_id,file_name,content_type,message_subject,sender) SELECT NEW.document_id,NEW.attachment_id,NEW.file_name,NEW.content_type,NEW.message_subject,NEW.sender WHERE (SELECT trusted FROM files_search_index_state WHERE singleton=1)=1;
        SELECT CASE WHEN changes() IS NOT (SELECT trusted FROM files_search_index_state WHERE singleton=1) THEN RAISE(ABORT,'Files posting insertion was skipped.') END;
        UPDATE files_search_index_state SET generation=lower(hex(randomblob(16))) WHERE singleton=1;
        SELECT CASE WHEN changes()!=1 THEN RAISE(ABORT,'Files index receipt unavailable.') END;
        END;

        CREATE TRIGGER files_search_documents_update
        AFTER UPDATE OF file_name,content_type,message_subject,sender ON files_search_documents
        BEGIN
        INSERT INTO files_search_fts(files_search_fts,rowid,attachment_id,file_name,content_type,message_subject,sender) SELECT 'delete',OLD.document_id,OLD.attachment_id,OLD.file_name,OLD.content_type,OLD.message_subject,OLD.sender WHERE (SELECT trusted FROM files_search_index_state WHERE singleton=1)=1;
        SELECT CASE WHEN changes() IS NOT (SELECT trusted FROM files_search_index_state WHERE singleton=1) THEN RAISE(ABORT,'Files old posting removal was skipped.') END;
        INSERT INTO files_search_fts(rowid,attachment_id,file_name,content_type,message_subject,sender) SELECT NEW.document_id,NEW.attachment_id,NEW.file_name,NEW.content_type,NEW.message_subject,NEW.sender WHERE (SELECT trusted FROM files_search_index_state WHERE singleton=1)=1;
        SELECT CASE WHEN changes() IS NOT (SELECT trusted FROM files_search_index_state WHERE singleton=1) THEN RAISE(ABORT,'Files posting replacement was skipped.') END;
        UPDATE files_search_index_state SET generation=lower(hex(randomblob(16))) WHERE singleton=1;
        SELECT CASE WHEN changes()!=1 THEN RAISE(ABORT,'Files index receipt unavailable.') END;
        END;

        CREATE TRIGGER files_search_documents_delete
        AFTER DELETE ON files_search_documents
        BEGIN
        INSERT INTO files_search_fts(files_search_fts,rowid,attachment_id,file_name,content_type,message_subject,sender) SELECT 'delete',OLD.document_id,OLD.attachment_id,OLD.file_name,OLD.content_type,OLD.message_subject,OLD.sender WHERE (SELECT trusted FROM files_search_index_state WHERE singleton=1)=1;
        SELECT CASE WHEN changes() IS NOT (SELECT trusted FROM files_search_index_state WHERE singleton=1) THEN RAISE(ABORT,'Files old posting deletion was skipped.') END;
        UPDATE files_search_index_state SET generation=lower(hex(randomblob(16))) WHERE singleton=1;
        SELECT CASE WHEN changes()!=1 THEN RAISE(ABORT,'Files index receipt unavailable.') END;
        END;

        CREATE TRIGGER files_search_attachments_rowid_update_guard
        BEFORE UPDATE OF rowid ON attachments
        BEGIN
        SELECT CASE WHEN NOT (NEW.rowid IS OLD.rowid) THEN RAISE(ABORT, 'Files physical-row identity cannot be rewritten.') END;
        END;

        CREATE TRIGGER files_search_messages_rowid_update_guard
        BEFORE UPDATE OF rowid ON messages
        BEGIN
        SELECT CASE WHEN NOT (NEW.rowid IS OLD.rowid) THEN RAISE(ABORT, 'Files physical-row identity cannot be rewritten.') END;
        END;

        CREATE TRIGGER files_search_attachments_insert_preimage
        BEFORE INSERT ON attachments
        BEGIN
        SELECT CASE WHEN NOT ((SELECT trusted FROM files_search_index_state WHERE singleton=1)=0 OR (NOT EXISTS(
            SELECT 1 FROM attachments a JOIN messages m ON m.id=a.message_id
            WHERE (a.id IS NEW.id) AND NOT EXISTS(
                SELECT 1 FROM files_search_documents d WHERE d.attachment_id IS a.id
                AND d.message_id IS a.message_id AND d.file_name IS a.file_name
                AND d.content_type IS a.content_type AND d.message_subject IS m.subject AND d.sender IS m.from_address))
            AND NOT EXISTS(SELECT 1 FROM files_search_documents d WHERE (d.attachment_id IS NEW.id) AND NOT EXISTS(
                SELECT 1 FROM attachments a JOIN messages m ON m.id=a.message_id
                WHERE a.id IS d.attachment_id AND a.message_id IS d.message_id
                AND a.file_name IS d.file_name AND a.content_type IS d.content_type
                AND m.subject IS d.message_subject AND m.from_address IS d.sender)))) THEN RAISE(ABORT, 'Files attachment preimage projection is incomplete.') END;
        END;

        CREATE TRIGGER files_search_attachments_update_preimage
        BEFORE UPDATE OF id,message_id,file_name,content_type ON attachments
        BEGIN
        SELECT CASE WHEN NOT ((SELECT trusted FROM files_search_index_state WHERE singleton=1)=0 OR (NOT EXISTS(
            SELECT 1 FROM attachments a JOIN messages m ON m.id=a.message_id
            WHERE (a.id IS OLD.id OR a.id IS NEW.id) AND NOT EXISTS(
                SELECT 1 FROM files_search_documents d WHERE d.attachment_id IS a.id
                AND d.message_id IS a.message_id AND d.file_name IS a.file_name
                AND d.content_type IS a.content_type AND d.message_subject IS m.subject AND d.sender IS m.from_address))
            AND NOT EXISTS(SELECT 1 FROM files_search_documents d WHERE (d.attachment_id IS OLD.id OR d.attachment_id IS NEW.id) AND NOT EXISTS(
                SELECT 1 FROM attachments a JOIN messages m ON m.id=a.message_id
                WHERE a.id IS d.attachment_id AND a.message_id IS d.message_id
                AND a.file_name IS d.file_name AND a.content_type IS d.content_type
                AND m.subject IS d.message_subject AND m.from_address IS d.sender)))) THEN RAISE(ABORT, 'Files attachment preimage projection is incomplete.') END;
        END;

        CREATE TRIGGER files_search_attachments_delete_preimage
        BEFORE DELETE ON attachments
        BEGIN
        SELECT CASE WHEN NOT ((SELECT trusted FROM files_search_index_state WHERE singleton=1)=0 OR (NOT EXISTS(
            SELECT 1 FROM attachments a JOIN messages m ON m.id=a.message_id
            WHERE (a.id IS OLD.id) AND NOT EXISTS(
                SELECT 1 FROM files_search_documents d WHERE d.attachment_id IS a.id
                AND d.message_id IS a.message_id AND d.file_name IS a.file_name
                AND d.content_type IS a.content_type AND d.message_subject IS m.subject AND d.sender IS m.from_address))
            AND NOT EXISTS(SELECT 1 FROM files_search_documents d WHERE (d.attachment_id IS OLD.id) AND NOT EXISTS(
                SELECT 1 FROM attachments a JOIN messages m ON m.id=a.message_id
                WHERE a.id IS d.attachment_id AND a.message_id IS d.message_id
                AND a.file_name IS d.file_name AND a.content_type IS d.content_type
                AND m.subject IS d.message_subject AND m.from_address IS d.sender)) OR (NOT EXISTS(SELECT 1 FROM messages WHERE id IS OLD.message_id)
                    AND NOT EXISTS(SELECT 1 FROM files_search_documents d WHERE d.attachment_id IS OLD.id
                        AND (d.message_id IS NOT OLD.message_id OR d.file_name IS NOT OLD.file_name OR d.content_type IS NOT OLD.content_type))))) THEN RAISE(ABORT, 'Files attachment preimage projection is incomplete.') END;
        END;

        CREATE TRIGGER files_search_attachments_insert
        AFTER INSERT ON attachments
        BEGIN
        DELETE FROM files_search_documents WHERE attachment_id IS NEW.id;
        INSERT INTO files_search_documents(attachment_id,message_id,file_name,content_type,message_subject,sender)
        SELECT a.id,a.message_id,a.file_name,a.content_type,m.subject,m.from_address
        FROM attachments a JOIN messages m ON m.id=a.message_id WHERE a.id IS NEW.id;
        SELECT CASE WHEN NOT (NOT EXISTS(
            SELECT 1 FROM attachments a JOIN messages m ON m.id=a.message_id
            WHERE (a.id IS NEW.id) AND NOT EXISTS(
                SELECT 1 FROM files_search_documents d WHERE d.attachment_id IS a.id
                AND d.message_id IS a.message_id AND d.file_name IS a.file_name
                AND d.content_type IS a.content_type AND d.message_subject IS m.subject AND d.sender IS m.from_address))
            AND NOT EXISTS(SELECT 1 FROM files_search_documents d WHERE (d.attachment_id IS NEW.id) AND NOT EXISTS(
                SELECT 1 FROM attachments a JOIN messages m ON m.id=a.message_id
                WHERE a.id IS d.attachment_id AND a.message_id IS d.message_id
                AND a.file_name IS d.file_name AND a.content_type IS d.content_type
                AND m.subject IS d.message_subject AND m.from_address IS d.sender))) THEN RAISE(ABORT, 'Files attachment insertion projection is incomplete.') END;
        END;

        CREATE TRIGGER files_search_attachments_update
        AFTER UPDATE OF id,message_id,file_name,content_type ON attachments
        BEGIN
        DELETE FROM files_search_documents WHERE
            ((OLD.id IS NOT NEW.id OR OLD.message_id IS NOT NEW.message_id) AND (attachment_id IS OLD.id OR attachment_id IS NEW.id))
            OR (attachment_id IS NEW.id AND NOT EXISTS(SELECT 1 FROM messages WHERE id IS NEW.message_id));
        UPDATE files_search_documents SET file_name=NEW.file_name,content_type=NEW.content_type,
            message_subject=(SELECT subject FROM messages WHERE id IS NEW.message_id),
            sender=(SELECT from_address FROM messages WHERE id IS NEW.message_id)
        WHERE attachment_id IS NEW.id AND message_id IS NEW.message_id AND EXISTS(SELECT 1 FROM messages WHERE id IS NEW.message_id)
            AND (file_name IS NOT NEW.file_name OR content_type IS NOT NEW.content_type
                OR message_subject IS NOT (SELECT subject FROM messages WHERE id IS NEW.message_id)
                OR sender IS NOT (SELECT from_address FROM messages WHERE id IS NEW.message_id));
        INSERT INTO files_search_documents(attachment_id,message_id,file_name,content_type,message_subject,sender)
        SELECT a.id,a.message_id,a.file_name,a.content_type,m.subject,m.from_address
        FROM attachments a JOIN messages m ON m.id=a.message_id WHERE a.id IS NEW.id AND NOT EXISTS(SELECT 1 FROM files_search_documents WHERE attachment_id IS NEW.id);
        SELECT CASE WHEN NOT (NOT EXISTS(
            SELECT 1 FROM attachments a JOIN messages m ON m.id=a.message_id
            WHERE (a.id IS OLD.id OR a.id IS NEW.id) AND NOT EXISTS(
                SELECT 1 FROM files_search_documents d WHERE d.attachment_id IS a.id
                AND d.message_id IS a.message_id AND d.file_name IS a.file_name
                AND d.content_type IS a.content_type AND d.message_subject IS m.subject AND d.sender IS m.from_address))
            AND NOT EXISTS(SELECT 1 FROM files_search_documents d WHERE (d.attachment_id IS OLD.id OR d.attachment_id IS NEW.id) AND NOT EXISTS(
                SELECT 1 FROM attachments a JOIN messages m ON m.id=a.message_id
                WHERE a.id IS d.attachment_id AND a.message_id IS d.message_id
                AND a.file_name IS d.file_name AND a.content_type IS d.content_type
                AND m.subject IS d.message_subject AND m.from_address IS d.sender))) THEN RAISE(ABORT, 'Files attachment update projection is incomplete.') END;
        END;

        CREATE TRIGGER files_search_attachments_delete
        AFTER DELETE ON attachments
        BEGIN
        DELETE FROM files_search_documents WHERE attachment_id IS OLD.id;
        SELECT CASE WHEN NOT (NOT EXISTS(
            SELECT 1 FROM attachments a JOIN messages m ON m.id=a.message_id
            WHERE (a.id IS OLD.id) AND NOT EXISTS(
                SELECT 1 FROM files_search_documents d WHERE d.attachment_id IS a.id
                AND d.message_id IS a.message_id AND d.file_name IS a.file_name
                AND d.content_type IS a.content_type AND d.message_subject IS m.subject AND d.sender IS m.from_address))
            AND NOT EXISTS(SELECT 1 FROM files_search_documents d WHERE (d.attachment_id IS OLD.id) AND NOT EXISTS(
                SELECT 1 FROM attachments a JOIN messages m ON m.id=a.message_id
                WHERE a.id IS d.attachment_id AND a.message_id IS d.message_id
                AND a.file_name IS d.file_name AND a.content_type IS d.content_type
                AND m.subject IS d.message_subject AND m.from_address IS d.sender))) THEN RAISE(ABORT, 'Files attachment deletion projection is incomplete.') END;
        END;

        CREATE TRIGGER files_search_messages_insert_capacity
        BEFORE INSERT ON messages
        BEGIN
        SELECT CASE WHEN NOT ((SELECT COUNT(*) FROM (SELECT a.id FROM attachments a WHERE a.message_id IS NEW.id LIMIT 8193))<=8192
        AND (SELECT COUNT(*) FROM (SELECT d.document_id FROM files_search_documents d WHERE (d.message_id IS NEW.id) OR d.attachment_id IN (SELECT a.id FROM attachments a WHERE a.message_id IS NEW.id) LIMIT 8193))<=8192) THEN RAISE(ABORT, 'Files parent metadata fanout exceeds its finite limit.') END;
        SELECT CASE WHEN NOT ((SELECT trusted FROM files_search_index_state WHERE singleton=1)=0 OR (NOT EXISTS(
            SELECT 1 FROM attachments a JOIN messages m ON m.id=a.message_id
            WHERE (a.message_id IS NEW.id) AND NOT EXISTS(
                SELECT 1 FROM files_search_documents d WHERE d.attachment_id IS a.id
                AND d.message_id IS a.message_id AND d.file_name IS a.file_name
                AND d.content_type IS a.content_type AND d.message_subject IS m.subject AND d.sender IS m.from_address))
            AND NOT EXISTS(SELECT 1 FROM files_search_documents d WHERE ((d.message_id IS NEW.id) OR d.attachment_id IN (SELECT a.id FROM attachments a WHERE a.message_id IS NEW.id)) AND NOT EXISTS(
                SELECT 1 FROM attachments a JOIN messages m ON m.id=a.message_id
                WHERE a.id IS d.attachment_id AND a.message_id IS d.message_id
                AND a.file_name IS d.file_name AND a.content_type IS d.content_type
                AND m.subject IS d.message_subject AND m.from_address IS d.sender)))) THEN RAISE(ABORT, 'Files parent preimage projection is incomplete.') END;
        END;

        CREATE TRIGGER files_search_messages_update_capacity
        BEFORE UPDATE OF id,subject,from_address ON messages
        WHEN OLD.id IS NOT NEW.id OR OLD.subject IS NOT NEW.subject OR OLD.from_address IS NOT NEW.from_address
        BEGIN
        SELECT CASE WHEN NOT ((SELECT COUNT(*) FROM (SELECT a.id FROM attachments a WHERE a.message_id IS OLD.id OR a.message_id IS NEW.id LIMIT 8193))<=8192
        AND (SELECT COUNT(*) FROM (SELECT d.document_id FROM files_search_documents d WHERE (d.message_id IS OLD.id OR d.message_id IS NEW.id) OR d.attachment_id IN (SELECT a.id FROM attachments a WHERE a.message_id IS OLD.id OR a.message_id IS NEW.id) LIMIT 8193))<=8192) THEN RAISE(ABORT, 'Files parent metadata fanout exceeds its finite limit.') END;
        SELECT CASE WHEN NOT ((SELECT trusted FROM files_search_index_state WHERE singleton=1)=0 OR (NOT EXISTS(
            SELECT 1 FROM attachments a JOIN messages m ON m.id=a.message_id
            WHERE (a.message_id IS OLD.id OR a.message_id IS NEW.id) AND NOT EXISTS(
                SELECT 1 FROM files_search_documents d WHERE d.attachment_id IS a.id
                AND d.message_id IS a.message_id AND d.file_name IS a.file_name
                AND d.content_type IS a.content_type AND d.message_subject IS m.subject AND d.sender IS m.from_address))
            AND NOT EXISTS(SELECT 1 FROM files_search_documents d WHERE ((d.message_id IS OLD.id OR d.message_id IS NEW.id) OR d.attachment_id IN (SELECT a.id FROM attachments a WHERE a.message_id IS OLD.id OR a.message_id IS NEW.id)) AND NOT EXISTS(
                SELECT 1 FROM attachments a JOIN messages m ON m.id=a.message_id
                WHERE a.id IS d.attachment_id AND a.message_id IS d.message_id
                AND a.file_name IS d.file_name AND a.content_type IS d.content_type
                AND m.subject IS d.message_subject AND m.from_address IS d.sender)))) THEN RAISE(ABORT, 'Files parent preimage projection is incomplete.') END;
        END;

        CREATE TRIGGER files_search_messages_delete_capacity
        BEFORE DELETE ON messages
        BEGIN
        SELECT CASE WHEN NOT ((SELECT COUNT(*) FROM (SELECT a.id FROM attachments a WHERE a.message_id IS OLD.id LIMIT 8193))<=8192
        AND (SELECT COUNT(*) FROM (SELECT d.document_id FROM files_search_documents d WHERE (d.message_id IS OLD.id) OR d.attachment_id IN (SELECT a.id FROM attachments a WHERE a.message_id IS OLD.id) LIMIT 8193))<=8192) THEN RAISE(ABORT, 'Files parent metadata fanout exceeds its finite limit.') END;
        SELECT CASE WHEN NOT ((SELECT trusted FROM files_search_index_state WHERE singleton=1)=0 OR (NOT EXISTS(
            SELECT 1 FROM attachments a JOIN messages m ON m.id=a.message_id
            WHERE (a.message_id IS OLD.id) AND NOT EXISTS(
                SELECT 1 FROM files_search_documents d WHERE d.attachment_id IS a.id
                AND d.message_id IS a.message_id AND d.file_name IS a.file_name
                AND d.content_type IS a.content_type AND d.message_subject IS m.subject AND d.sender IS m.from_address))
            AND NOT EXISTS(SELECT 1 FROM files_search_documents d WHERE ((d.message_id IS OLD.id) OR d.attachment_id IN (SELECT a.id FROM attachments a WHERE a.message_id IS OLD.id)) AND NOT EXISTS(
                SELECT 1 FROM attachments a JOIN messages m ON m.id=a.message_id
                WHERE a.id IS d.attachment_id AND a.message_id IS d.message_id
                AND a.file_name IS d.file_name AND a.content_type IS d.content_type
                AND m.subject IS d.message_subject AND m.from_address IS d.sender)))) THEN RAISE(ABORT, 'Files parent preimage projection is incomplete.') END;
        END;

        CREATE TRIGGER files_search_messages_insert
        AFTER INSERT ON messages
        BEGIN
        DELETE FROM files_search_documents WHERE (files_search_documents.message_id IS NEW.id) OR files_search_documents.attachment_id IN (SELECT a.id FROM attachments a WHERE a.message_id IS NEW.id);
        INSERT INTO files_search_documents(attachment_id,message_id,file_name,content_type,message_subject,sender)
        SELECT a.id,a.message_id,a.file_name,a.content_type,m.subject,m.from_address
        FROM attachments a JOIN messages m ON m.id=a.message_id WHERE a.message_id IS NEW.id;
        SELECT CASE WHEN NOT (NOT EXISTS(
            SELECT 1 FROM attachments a JOIN messages m ON m.id=a.message_id
            WHERE (a.message_id IS NEW.id) AND NOT EXISTS(
                SELECT 1 FROM files_search_documents d WHERE d.attachment_id IS a.id
                AND d.message_id IS a.message_id AND d.file_name IS a.file_name
                AND d.content_type IS a.content_type AND d.message_subject IS m.subject AND d.sender IS m.from_address))
            AND NOT EXISTS(SELECT 1 FROM files_search_documents d WHERE ((d.message_id IS NEW.id) OR d.attachment_id IN (SELECT a.id FROM attachments a WHERE a.message_id IS NEW.id)) AND NOT EXISTS(
                SELECT 1 FROM attachments a JOIN messages m ON m.id=a.message_id
                WHERE a.id IS d.attachment_id AND a.message_id IS d.message_id
                AND a.file_name IS d.file_name AND a.content_type IS d.content_type
                AND m.subject IS d.message_subject AND m.from_address IS d.sender))) THEN RAISE(ABORT, 'Files parent insertion/victim projection is incomplete.') END;
        END;

        CREATE TRIGGER files_search_messages_update
        AFTER UPDATE OF id,subject,from_address ON messages
        WHEN OLD.id IS NOT NEW.id OR OLD.subject IS NOT NEW.subject OR OLD.from_address IS NOT NEW.from_address
        BEGIN
        DELETE FROM files_search_documents WHERE
            (OLD.id IS NOT NEW.id AND ((files_search_documents.message_id IS OLD.id OR files_search_documents.message_id IS NEW.id) OR files_search_documents.attachment_id IN (SELECT a.id FROM attachments a WHERE a.message_id IS OLD.id OR a.message_id IS NEW.id))) OR
            (OLD.id IS NEW.id AND ((files_search_documents.message_id IS OLD.id OR files_search_documents.message_id IS NEW.id) OR files_search_documents.attachment_id IN (SELECT a.id FROM attachments a WHERE a.message_id IS OLD.id OR a.message_id IS NEW.id)) AND NOT EXISTS(
                SELECT 1 FROM attachments a JOIN messages m ON m.id=a.message_id
                WHERE a.id IS files_search_documents.attachment_id AND a.message_id IS files_search_documents.message_id));
        UPDATE files_search_documents SET message_subject=NEW.subject,sender=NEW.from_address
        WHERE OLD.id IS NEW.id AND message_id IS NEW.id
            AND (message_subject IS NOT NEW.subject OR sender IS NOT NEW.from_address);
        INSERT INTO files_search_documents(attachment_id,message_id,file_name,content_type,message_subject,sender)
        SELECT a.id,a.message_id,a.file_name,a.content_type,m.subject,m.from_address
        FROM attachments a JOIN messages m ON m.id=a.message_id WHERE (a.message_id IS OLD.id OR a.message_id IS NEW.id) AND NOT EXISTS(SELECT 1 FROM files_search_documents d WHERE d.attachment_id IS a.id);
        SELECT CASE WHEN NOT (NOT EXISTS(
            SELECT 1 FROM attachments a JOIN messages m ON m.id=a.message_id
            WHERE (a.message_id IS OLD.id OR a.message_id IS NEW.id) AND NOT EXISTS(
                SELECT 1 FROM files_search_documents d WHERE d.attachment_id IS a.id
                AND d.message_id IS a.message_id AND d.file_name IS a.file_name
                AND d.content_type IS a.content_type AND d.message_subject IS m.subject AND d.sender IS m.from_address))
            AND NOT EXISTS(SELECT 1 FROM files_search_documents d WHERE ((d.message_id IS OLD.id OR d.message_id IS NEW.id) OR d.attachment_id IN (SELECT a.id FROM attachments a WHERE a.message_id IS OLD.id OR a.message_id IS NEW.id)) AND NOT EXISTS(
                SELECT 1 FROM attachments a JOIN messages m ON m.id=a.message_id
                WHERE a.id IS d.attachment_id AND a.message_id IS d.message_id
                AND a.file_name IS d.file_name AND a.content_type IS d.content_type
                AND m.subject IS d.message_subject AND m.from_address IS d.sender))) THEN RAISE(ABORT, 'Files parent update/victim projection is incomplete.') END;
        END;

        CREATE TRIGGER files_search_messages_delete
        AFTER DELETE ON messages
        BEGIN
        DELETE FROM files_search_documents WHERE (files_search_documents.message_id IS OLD.id) OR files_search_documents.attachment_id IN (SELECT a.id FROM attachments a WHERE a.message_id IS OLD.id);
        SELECT CASE WHEN NOT (NOT EXISTS(
            SELECT 1 FROM attachments a JOIN messages m ON m.id=a.message_id
            WHERE (a.message_id IS OLD.id) AND NOT EXISTS(
                SELECT 1 FROM files_search_documents d WHERE d.attachment_id IS a.id
                AND d.message_id IS a.message_id AND d.file_name IS a.file_name
                AND d.content_type IS a.content_type AND d.message_subject IS m.subject AND d.sender IS m.from_address))
            AND NOT EXISTS(SELECT 1 FROM files_search_documents d WHERE ((d.message_id IS OLD.id) OR d.attachment_id IN (SELECT a.id FROM attachments a WHERE a.message_id IS OLD.id)) AND NOT EXISTS(
                SELECT 1 FROM attachments a JOIN messages m ON m.id=a.message_id
                WHERE a.id IS d.attachment_id AND a.message_id IS d.message_id
                AND a.file_name IS d.file_name AND a.content_type IS d.content_type
                AND m.subject IS d.message_subject AND m.from_address IS d.sender))) THEN RAISE(ABORT, 'Files parent deletion projection is incomplete.') END;
        END;

        INSERT INTO files_search_index_state(singleton,definition_version,tokenizer_version,query_version,trusted,generation)
        VALUES(1,1,1,1,0,lower(hex(randomblob(16))));
        -- Original startup owns bounded reconciliation/rebuild/rank-1 validation.
        -- No persisted Trusted flag is accepted as a startup baseline by itself.
        """;
}
