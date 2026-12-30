namespace Tapal.Data.Store.Sqlite;

public static partial class SqliteSchema
{
    public const string EmlxSourceProvenanceMigrationId = "0045_emlx_source_provenance";

    // These are observations, not ownership receipts. Historical evidence remains
    // after an imported account/folder is removed, so there are no cascading FKs.
    // The original MIME bytes are stored separately by the atomic import command;
    // container/envelope/trailer hashes certify observed source bytes only.
    public const string EmlxSourceProvenanceMigrationSql = """
        CREATE TABLE local_import_emlx_source_observations (
            run_fingerprint TEXT NOT NULL CHECK(typeof(run_fingerprint) = 'text' AND length(run_fingerprint) = 24),
            source_id TEXT NOT NULL CHECK(typeof(source_id) = 'text' AND length(source_id) = 32),
            target_account_id TEXT NOT NULL CHECK(typeof(target_account_id) = 'text'),
            destination_folder_id TEXT NOT NULL CHECK(typeof(destination_folder_id) = 'text'),
            private_absolute_path TEXT NOT NULL CHECK(typeof(private_absolute_path) = 'text'),
            policy_version INTEGER NOT NULL CHECK(policy_version = 1),
            maximum_mime_bytes INTEGER NOT NULL CHECK(maximum_mime_bytes > 0),
            maximum_trailer_bytes INTEGER NOT NULL CHECK(maximum_trailer_bytes BETWEEN 0 AND 67108864),
            maximum_mime_depth INTEGER NOT NULL CHECK(maximum_mime_depth BETWEEN 1 AND 256),
            maximum_entities INTEGER NOT NULL CHECK(maximum_entities > 0),
            maximum_decoded_attachment_bytes INTEGER NOT NULL CHECK(maximum_decoded_attachment_bytes > 0),
            maximum_aggregate_decoded_bytes INTEGER NOT NULL
                CHECK(maximum_aggregate_decoded_bytes >= maximum_decoded_attachment_bytes),
            maximum_projected_text_characters INTEGER NOT NULL CHECK(maximum_projected_text_characters > 0),
            envelope_length INTEGER NOT NULL CHECK(envelope_length BETWEEN 2 AND 12),
            mime_offset INTEGER NOT NULL CHECK(mime_offset = envelope_length),
            mime_length INTEGER NOT NULL CHECK(mime_length BETWEEN 0 AND maximum_mime_bytes),
            trailer_offset INTEGER NOT NULL CHECK(trailer_offset = mime_offset + mime_length),
            trailer_length INTEGER NOT NULL CHECK(trailer_length BETWEEN 0 AND maximum_trailer_bytes),
            container_length INTEGER NOT NULL CHECK(container_length = trailer_offset + trailer_length),
            envelope_fingerprint TEXT NOT NULL,
            mime_fingerprint TEXT NOT NULL,
            trailer_fingerprint TEXT NOT NULL,
            container_fingerprint TEXT NOT NULL,
            observed_at_utc TEXT NOT NULL,
            PRIMARY KEY(run_fingerprint, source_id)
        );
        CREATE TRIGGER local_import_emlx_source_observations_immutable
        BEFORE UPDATE ON local_import_emlx_source_observations
        BEGIN SELECT RAISE(ABORT, 'EMLX source observations are immutable.'); END;
        -- REPLACE may suppress DELETE triggers. A repeat key is admissible only
        -- when every retained value is identical, including the private path.
        CREATE TRIGGER local_import_emlx_source_observations_insert_collision
        BEFORE INSERT ON local_import_emlx_source_observations
        WHEN EXISTS (
            SELECT 1 FROM local_import_emlx_source_observations AS prior
            WHERE prior.run_fingerprint IS NEW.run_fingerprint
                AND prior.source_id IS NEW.source_id
                AND (
                    prior.target_account_id IS NOT NEW.target_account_id OR
                    prior.destination_folder_id IS NOT NEW.destination_folder_id OR
                    prior.private_absolute_path IS NOT NEW.private_absolute_path OR
                    prior.policy_version IS NOT NEW.policy_version OR
                    prior.maximum_mime_bytes IS NOT NEW.maximum_mime_bytes OR
                    prior.maximum_trailer_bytes IS NOT NEW.maximum_trailer_bytes OR
                    prior.maximum_mime_depth IS NOT NEW.maximum_mime_depth OR
                    prior.maximum_entities IS NOT NEW.maximum_entities OR
                    prior.maximum_decoded_attachment_bytes IS NOT NEW.maximum_decoded_attachment_bytes OR
                    prior.maximum_aggregate_decoded_bytes IS NOT NEW.maximum_aggregate_decoded_bytes OR
                    prior.maximum_projected_text_characters IS NOT NEW.maximum_projected_text_characters OR
                    prior.envelope_length IS NOT NEW.envelope_length OR
                    prior.mime_offset IS NOT NEW.mime_offset OR
                    prior.mime_length IS NOT NEW.mime_length OR
                    prior.trailer_offset IS NOT NEW.trailer_offset OR
                    prior.trailer_length IS NOT NEW.trailer_length OR
                    prior.container_length IS NOT NEW.container_length OR
                    prior.envelope_fingerprint IS NOT NEW.envelope_fingerprint OR
                    prior.mime_fingerprint IS NOT NEW.mime_fingerprint OR
                    prior.trailer_fingerprint IS NOT NEW.trailer_fingerprint OR
                    prior.container_fingerprint IS NOT NEW.container_fingerprint OR
                    prior.observed_at_utc IS NOT NEW.observed_at_utc))
        BEGIN SELECT RAISE(ABORT, 'An EMLX source key cannot be replaced.'); END;
        CREATE TRIGGER local_import_emlx_source_observations_no_delete
        BEFORE DELETE ON local_import_emlx_source_observations
        BEGIN SELECT RAISE(ABORT, 'EMLX source observations cannot be deleted.'); END;

        -- A link is committed in the same transaction as the Created message or
        -- a fully verified exact Duplicate outcome. Duplicate never grants
        -- ownership; its nullable creation token is an observed row generation.
        CREATE TABLE local_import_emlx_message_links (
            run_fingerprint TEXT NOT NULL,
            source_id TEXT NOT NULL,
            message_id TEXT NOT NULL,
            disposition TEXT NOT NULL CHECK(disposition IN ('Created', 'Duplicate')),
            mime_fingerprint TEXT NOT NULL,
            creation_token TEXT NULL,
            linked_at_utc TEXT NOT NULL,
            PRIMARY KEY(run_fingerprint, source_id),
            FOREIGN KEY(run_fingerprint, source_id)
                REFERENCES local_import_emlx_source_observations(run_fingerprint, source_id),
            CHECK(disposition <> 'Created' OR creation_token IS NOT NULL)
        );
        CREATE INDEX ix_local_import_emlx_message_links_message
            ON local_import_emlx_message_links(message_id);
        CREATE TRIGGER local_import_emlx_message_links_immutable
        BEFORE UPDATE ON local_import_emlx_message_links
        BEGIN SELECT RAISE(ABORT, 'EMLX message links are immutable.'); END;
        CREATE TRIGGER local_import_emlx_message_links_insert_collision
        BEFORE INSERT ON local_import_emlx_message_links
        WHEN EXISTS (
            SELECT 1 FROM local_import_emlx_message_links AS prior
            WHERE prior.run_fingerprint IS NEW.run_fingerprint
                AND prior.source_id IS NEW.source_id
                AND (prior.message_id IS NOT NEW.message_id OR
                     prior.disposition IS NOT NEW.disposition OR
                     prior.mime_fingerprint IS NOT NEW.mime_fingerprint OR
                     prior.creation_token IS NOT NEW.creation_token OR
                     prior.linked_at_utc IS NOT NEW.linked_at_utc))
        BEGIN SELECT RAISE(ABORT, 'An EMLX message link cannot be replaced.'); END;
        CREATE TRIGGER local_import_emlx_message_links_no_delete
        BEFORE DELETE ON local_import_emlx_message_links
        BEGIN SELECT RAISE(ABORT, 'EMLX message links cannot be deleted.'); END;
        """;
}
