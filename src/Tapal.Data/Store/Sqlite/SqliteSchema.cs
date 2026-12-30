namespace Tapal.Data.Store.Sqlite;

public static partial class SqliteSchema
{
    public const int CurrentVersion = Tapal.Core.Domain.StopRetentionAndVcardOriginFormat.SourceCatalog;

    public const string InitialMigrationId = "0001_local_mail_store";

    public const string AgentAuditMigrationId = "0002_agent_audit_events";

    public const string MessageProviderIdMigrationId = "0003_message_provider_ids";

    public const string LabelProviderPathMigrationId = "0004_label_provider_paths";

    public const string OperationAvailableAtMigrationId = "0005_operation_available_at";

    public const string ContactProfileFieldsMigrationId = "0006_contact_profile_fields";

    public const string CalendarRecurrenceRuleMigrationId = "0007_calendar_recurrence_rule";

    public const string CalendarReminderMigrationId = "0008_calendar_reminders";

    public const string CalendarTimeZoneMigrationId = "0009_calendar_time_zone";

    public const string CalendarAvailabilityMigrationId = "0010_calendar_availability";

    public const string CalendarRecurrenceExceptionMigrationId = "0011_calendar_recurrence_exceptions";

    public const string CalendarRecurrenceExceptionKindMigrationId = "0012_calendar_recurrence_exception_kind";

    public const string CalendarReminderOffsetsMigrationId = "0013_calendar_reminder_offsets";

    public const string ContactExternalUidMigrationId = "0014_contact_external_uid";

    public const string ContactPhotoUriMigrationId = "0015_contact_photo_uri";

    public const string OperationReplayLeaseMigrationId = "0016_operation_replay_lease";

    public const string NotificationBadgeIndexesMigrationId = "0017_notification_badge_indexes";

    public const string SecurityAttentionIndexMigrationId = "0018_security_attention_index";

    public const string PersonalInformationSourceAccountMigrationId = "0019_personal_information_source_account";

    public const string AttachmentMemoryIndexMigrationId = "0020_attachment_memory_index";

    public const string CleaningSearchCandidateMigrationId = "0021_cleaning_search_candidates";

    public const string LocalImportOwnershipMigrationId = "0022_local_import_ownership";

    public const string LocalImportLegacyAliasesMigrationId = "0023_local_import_legacy_aliases";

    public const string InitialMigrationSql = """
        CREATE TABLE IF NOT EXISTS schema_migrations (
            id TEXT PRIMARY KEY NOT NULL,
            applied_at_utc TEXT NOT NULL
        );

        CREATE TABLE IF NOT EXISTS accounts (
            id TEXT PRIMARY KEY NOT NULL,
            display_name TEXT NOT NULL,
            primary_address TEXT NOT NULL,
            provider_kind TEXT NOT NULL,
            is_enabled INTEGER NOT NULL
        );

        CREATE TABLE IF NOT EXISTS identities (
            id TEXT PRIMARY KEY NOT NULL,
            account_id TEXT NOT NULL REFERENCES accounts(id) ON DELETE CASCADE,
            email_address TEXT NOT NULL,
            display_name TEXT NOT NULL,
            signature_html TEXT NULL
        );

        CREATE TABLE IF NOT EXISTS folders (
            id TEXT PRIMARY KEY NOT NULL,
            account_id TEXT NOT NULL REFERENCES accounts(id) ON DELETE CASCADE,
            name TEXT NOT NULL,
            kind TEXT NOT NULL,
            provider_path TEXT NULL,
            total_count INTEGER NOT NULL,
            unread_count INTEGER NOT NULL
        );

        CREATE INDEX IF NOT EXISTS ix_folders_account_id ON folders(account_id);

        CREATE TABLE IF NOT EXISTS labels (
            id TEXT PRIMARY KEY NOT NULL,
            account_id TEXT NOT NULL REFERENCES accounts(id) ON DELETE CASCADE,
            name TEXT NOT NULL,
            color TEXT NULL
        );

        CREATE TABLE IF NOT EXISTS threads (
            id TEXT PRIMARY KEY NOT NULL,
            account_id TEXT NOT NULL REFERENCES accounts(id) ON DELETE CASCADE,
            subject TEXT NOT NULL,
            last_message_at_utc TEXT NOT NULL,
            message_count INTEGER NOT NULL
        );

        CREATE TABLE IF NOT EXISTS messages (
            id TEXT PRIMARY KEY NOT NULL,
            account_id TEXT NOT NULL REFERENCES accounts(id) ON DELETE CASCADE,
            folder_id TEXT NOT NULL REFERENCES folders(id) ON DELETE CASCADE,
            thread_id TEXT NULL,
            from_address TEXT NOT NULL,
            to_json TEXT NOT NULL,
            cc_json TEXT NOT NULL,
            subject TEXT NOT NULL,
            body_preview TEXT NOT NULL,
            date_utc TEXT NOT NULL,
            is_read INTEGER NOT NULL,
            is_flagged INTEGER NOT NULL,
            has_attachments INTEGER NOT NULL,
            raw_mime_storage_key TEXT NULL,
            plain_text_body TEXT NULL,
            html_body TEXT NULL,
            is_body_truncated INTEGER NOT NULL DEFAULT 0
        );

        CREATE INDEX IF NOT EXISTS ix_messages_account_folder_date ON messages(account_id, folder_id, date_utc DESC);
        CREATE INDEX IF NOT EXISTS ix_messages_thread_id ON messages(thread_id);

        CREATE TABLE IF NOT EXISTS mime_parts (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            message_id TEXT NOT NULL REFERENCES messages(id) ON DELETE CASCADE,
            content_type TEXT NOT NULL,
            file_name TEXT NULL,
            size_bytes INTEGER NOT NULL,
            storage_key TEXT NOT NULL
        );

        CREATE TABLE IF NOT EXISTS attachments (
            id TEXT PRIMARY KEY NOT NULL,
            message_id TEXT NOT NULL REFERENCES messages(id) ON DELETE CASCADE,
            file_name TEXT NOT NULL,
            content_type TEXT NOT NULL,
            size_bytes INTEGER NOT NULL,
            content_hash TEXT NOT NULL,
            storage_key TEXT NOT NULL
        );

        CREATE INDEX IF NOT EXISTS ix_attachments_message_id ON attachments(message_id);

        CREATE TABLE IF NOT EXISTS message_labels (
            message_id TEXT NOT NULL REFERENCES messages(id) ON DELETE CASCADE,
            label_id TEXT NOT NULL REFERENCES labels(id) ON DELETE CASCADE,
            PRIMARY KEY (message_id, label_id)
        );

        CREATE TABLE IF NOT EXISTS contacts (
            id TEXT PRIMARY KEY NOT NULL,
            display_name TEXT NOT NULL,
            email_json TEXT NOT NULL
        );

        CREATE TABLE IF NOT EXISTS calendar_events (
            id TEXT PRIMARY KEY NOT NULL,
            external_uid TEXT NULL,
            summary TEXT NOT NULL,
            starts_at_utc TEXT NOT NULL,
            ends_at_utc TEXT NOT NULL,
            location TEXT NULL,
            organizer_email TEXT NULL,
            attendee_json TEXT NOT NULL
        );

        CREATE TABLE IF NOT EXISTS operation_queue (
            id TEXT PRIMARY KEY NOT NULL,
            kind TEXT NOT NULL,
            account_id TEXT NOT NULL,
            message_id TEXT NULL,
            created_at_utc TEXT NOT NULL,
            payload TEXT NOT NULL,
            attempt_count INTEGER NOT NULL,
            last_attempt_at_utc TEXT NULL,
            last_error TEXT NULL,
            status TEXT NOT NULL
        );

        CREATE INDEX IF NOT EXISTS ix_operation_queue_status_created ON operation_queue(status, created_at_utc);

        CREATE TABLE IF NOT EXISTS sync_checkpoints (
            account_id TEXT NOT NULL,
            folder_id TEXT NOT NULL,
            provider_state TEXT NOT NULL,
            updated_at_utc TEXT NOT NULL,
            PRIMARY KEY (account_id, folder_id)
        );

        CREATE VIRTUAL TABLE IF NOT EXISTS messages_fts USING fts5(
            message_id UNINDEXED,
            subject,
            sender,
            recipients,
            body_preview,
            attachment_names
        );
        """;

    public const string AgentAuditMigrationSql = """
        CREATE TABLE IF NOT EXISTS agent_audit_events (
            id TEXT PRIMARY KEY NOT NULL,
            timestamp_utc TEXT NOT NULL,
            client_id TEXT NOT NULL,
            client_display_name TEXT NOT NULL,
            surface TEXT NOT NULL,
            action TEXT NOT NULL,
            outcome TEXT NOT NULL,
            detail TEXT NOT NULL
        );

        CREATE INDEX IF NOT EXISTS ix_agent_audit_events_timestamp
            ON agent_audit_events(timestamp_utc DESC);
        """;

    public const string MessageProviderIdMigrationSql = """
        ALTER TABLE messages ADD COLUMN provider_message_id TEXT NULL;
        """;

    public const string LabelProviderPathMigrationSql = """
        ALTER TABLE labels ADD COLUMN provider_path TEXT NULL;
        """;

    public const string OperationAvailableAtMigrationSql = """
        ALTER TABLE operation_queue ADD COLUMN available_at_utc TEXT NULL;
        CREATE INDEX IF NOT EXISTS ix_operation_queue_status_available_created
            ON operation_queue(status, available_at_utc, created_at_utc);
        """;

    public const string ContactProfileFieldsMigrationSql = """
        ALTER TABLE contacts ADD COLUMN organization TEXT NULL;
        ALTER TABLE contacts ADD COLUMN notes TEXT NULL;
        ALTER TABLE contacts ADD COLUMN is_favorite INTEGER NOT NULL DEFAULT 0;
        """;

    public const string CalendarRecurrenceRuleMigrationSql = """
        ALTER TABLE calendar_events ADD COLUMN recurrence_rule TEXT NULL;
        """;

    public const string CalendarReminderMigrationSql = """
        ALTER TABLE calendar_events ADD COLUMN reminder_minutes_before INTEGER NULL;
        """;

    public const string CalendarTimeZoneMigrationSql = """
        ALTER TABLE calendar_events ADD COLUMN time_zone_id TEXT NULL;
        """;

    public const string CalendarAvailabilityMigrationSql = """
        ALTER TABLE calendar_events ADD COLUMN availability_status TEXT NULL;
        """;

    public const string CalendarRecurrenceExceptionMigrationSql = """
        ALTER TABLE calendar_events ADD COLUMN recurrence_parent_id TEXT NULL;
        ALTER TABLE calendar_events ADD COLUMN recurrence_original_starts_at_utc TEXT NULL;
        CREATE INDEX IF NOT EXISTS ix_calendar_events_recurrence_parent
            ON calendar_events(recurrence_parent_id, recurrence_original_starts_at_utc);
        """;

    public const string CalendarRecurrenceExceptionKindMigrationSql = """
        ALTER TABLE calendar_events ADD COLUMN recurrence_exception_kind TEXT NULL;
        """;

    public const string CalendarReminderOffsetsMigrationSql = """
        ALTER TABLE calendar_events ADD COLUMN reminder_offsets_json TEXT NULL;
        """;

    public const string ContactExternalUidMigrationSql = """
        ALTER TABLE contacts ADD COLUMN external_uid TEXT NULL;
        CREATE INDEX IF NOT EXISTS ix_contacts_external_uid ON contacts(external_uid);
        """;

    public const string ContactPhotoUriMigrationSql = """
        ALTER TABLE contacts ADD COLUMN photo_uri TEXT NULL;
        """;

    public const string OperationReplayLeaseMigrationSql = """
        ALTER TABLE operation_queue ADD COLUMN lease_owner TEXT NULL;
        ALTER TABLE operation_queue ADD COLUMN lease_expires_at_utc TEXT NULL;
        CREATE INDEX IF NOT EXISTS ix_operation_queue_replay_claim
            ON operation_queue(account_id, status, available_at_utc, lease_expires_at_utc, created_at_utc);
        """;

    public const string NotificationBadgeIndexesMigrationSql = """
        CREATE INDEX IF NOT EXISTS ix_messages_badge_unread
            ON messages(account_id, folder_id, is_flagged)
            WHERE is_read = 0;
        CREATE INDEX IF NOT EXISTS ix_operation_queue_badge_attention
            ON operation_queue(account_id, status)
            WHERE status IN ('review_required', 'conflict');
        """;

    public const string SecurityAttentionIndexMigrationSql = """
        CREATE INDEX IF NOT EXISTS ix_messages_folder_unread_date
            ON messages(folder_id, is_read, date_utc DESC);
        """;

    public const string PersonalInformationSourceAccountMigrationSql = """
        ALTER TABLE contacts ADD COLUMN source_account_id TEXT NULL;
        ALTER TABLE calendar_events ADD COLUMN source_account_id TEXT NULL;
        CREATE INDEX IF NOT EXISTS ix_contacts_source_account_id
            ON contacts(source_account_id);
        CREATE INDEX IF NOT EXISTS ix_calendar_events_source_account_id
            ON calendar_events(source_account_id);
        """;

    public const string AttachmentMemoryIndexMigrationSql = """
        CREATE INDEX IF NOT EXISTS ix_attachments_content_hash
            ON attachments(content_hash);
        CREATE VIRTUAL TABLE IF NOT EXISTS attachments_fts USING fts5(
            attachment_id UNINDEXED,
            file_name,
            content_type,
            message_subject,
            sender
        );
        DELETE FROM attachments_fts;
        INSERT INTO attachments_fts (
            attachment_id, file_name, content_type, message_subject, sender)
        SELECT
            attachment.id,
            attachment.file_name,
            attachment.content_type,
            message.subject,
            message.from_address
        FROM attachments AS attachment
        JOIN messages AS message ON message.id = attachment.message_id;
        """;

    public const string CleaningSearchCandidateMigrationSql = """
        CREATE TABLE IF NOT EXISTS cleaning_search_candidates (
            message_id TEXT PRIMARY KEY NOT NULL REFERENCES messages(id) ON DELETE CASCADE,
            generated_at_utc TEXT NOT NULL
        );
        CREATE INDEX IF NOT EXISTS ix_cleaning_search_candidates_generated
            ON cleaning_search_candidates(generated_at_utc DESC);
        """;

    public const string LocalImportOwnershipMigrationSql = """
        CREATE TABLE IF NOT EXISTS local_import_owned_items (
            run_fingerprint TEXT NOT NULL,
            item_kind TEXT NOT NULL,
            local_id TEXT NOT NULL,
            content_fingerprint TEXT NOT NULL,
            state TEXT NOT NULL,
            recorded_at_utc TEXT NOT NULL,
            updated_at_utc TEXT NOT NULL,
            PRIMARY KEY (run_fingerprint, item_kind, local_id)
        );
        CREATE INDEX IF NOT EXISTS ix_local_import_owned_items_run_state
            ON local_import_owned_items(run_fingerprint, state, updated_at_utc);
        """;

    public const string LocalImportLegacyAliasesMigrationSql = """
        CREATE TABLE IF NOT EXISTS local_import_legacy_aliases (
            item_kind TEXT NOT NULL,
            canonical_id TEXT NOT NULL,
            legacy_id TEXT NOT NULL,
            account_id TEXT NOT NULL,
            folder_id TEXT NOT NULL,
            content_fingerprint TEXT NOT NULL,
            migrated_at_utc TEXT NOT NULL,
            last_verified_at_utc TEXT NOT NULL,
            PRIMARY KEY (item_kind, canonical_id),
            UNIQUE (item_kind, legacy_id)
        );
        CREATE INDEX IF NOT EXISTS ix_local_import_legacy_aliases_legacy
            ON local_import_legacy_aliases(item_kind, legacy_id);
        """;

    public const string ProviderMessageIdentityMigrationId = "0024_provider_message_identity";

    public const string ProviderMessageIdentityMigrationSql = """
        CREATE TABLE IF NOT EXISTS provider_message_locations (
            account_id TEXT NOT NULL,
            message_id TEXT NOT NULL,
            folder_provider_path TEXT NOT NULL,
            provider_message_id TEXT NOT NULL,
            uid_validity INTEGER NULL,
            pending_operation_id TEXT NULL,
            pending_destination_path TEXT NULL,
            PRIMARY KEY (account_id, message_id)
        );
        CREATE INDEX IF NOT EXISTS ix_provider_message_locations_pending
            ON provider_message_locations(pending_operation_id);
        CREATE TABLE IF NOT EXISTS provider_message_aliases (
            account_id TEXT NOT NULL,
            folder_provider_path TEXT NOT NULL,
            provider_message_id TEXT NOT NULL,
            uid_validity INTEGER NOT NULL DEFAULT 0,
            message_id TEXT NOT NULL,
            PRIMARY KEY (account_id, folder_provider_path, provider_message_id, uid_validity)
        );
        CREATE INDEX IF NOT EXISTS ix_provider_message_aliases_local
            ON provider_message_aliases(account_id, message_id);
        CREATE INDEX IF NOT EXISTS ix_operation_queue_message_order
            ON operation_queue(account_id, message_id, created_at_utc);
        CREATE TRIGGER IF NOT EXISTS delete_account_provider_message_identity
        AFTER DELETE ON accounts
        BEGIN
            DELETE FROM provider_message_aliases WHERE account_id = OLD.id;
            DELETE FROM provider_message_locations WHERE account_id = OLD.id;
        END;
        """;

    public const string HeldSendMigrationId = "0025_held_send_presentation";

    public const string HeldSendMigrationSql = """
        ALTER TABLE operation_queue ADD COLUMN undo_presentation_generation TEXT NULL;
        CREATE INDEX IF NOT EXISTS ix_operation_queue_held_send
            ON operation_queue(status, created_at_utc) WHERE status = 'send_undo_hold';
        """;

    public const string MessageBccMigrationId = "0026_message_bcc";

    public const string MessageBccMigrationSql = """
        ALTER TABLE messages ADD COLUMN bcc_json TEXT NOT NULL DEFAULT '[]';
        """;

    public const string LocalImportMessageCreationMigrationId = "0027_local_import_message_creation";

    public const string LocalImportMessageCreationMigrationSql = """
        ALTER TABLE local_import_owned_items ADD COLUMN creation_token TEXT NULL;
        ALTER TABLE local_import_owned_items ADD COLUMN account_id TEXT NULL;
        ALTER TABLE local_import_owned_items ADD COLUMN folder_id TEXT NULL;

        CREATE TABLE local_import_message_creations (
            message_id TEXT PRIMARY KEY NOT NULL REFERENCES messages(id) ON DELETE CASCADE,
            creation_token TEXT NOT NULL UNIQUE,
            account_id TEXT NOT NULL,
            folder_id TEXT NOT NULL,
            content_fingerprint TEXT NOT NULL,
            raw_storage_key TEXT NOT NULL,
            is_pristine INTEGER NOT NULL DEFAULT 1 CHECK (is_pristine IN (0, 1))
        );

        CREATE TABLE local_import_blob_publications (
            creation_token TEXT NOT NULL,
            ordinal INTEGER NOT NULL CHECK (ordinal >= -1),
            message_id TEXT NOT NULL,
            storage_key TEXT NOT NULL UNIQUE,
            plaintext_length INTEGER NOT NULL CHECK (plaintext_length >= 0),
            content_hash TEXT NOT NULL,
            state TEXT NOT NULL CHECK (state IN ('Pending', 'Committed')),
            created_at_utc TEXT NOT NULL,
            PRIMARY KEY (creation_token, ordinal)
        );
        CREATE INDEX ix_local_import_blob_publications_message
            ON local_import_blob_publications(message_id, creation_token);

        CREATE TRIGGER local_import_creation_immutable
        BEFORE UPDATE ON local_import_message_creations
        WHEN NEW.message_id IS NOT OLD.message_id
          OR NEW.creation_token IS NOT OLD.creation_token
          OR NEW.account_id IS NOT OLD.account_id
          OR NEW.folder_id IS NOT OLD.folder_id
          OR NEW.content_fingerprint IS NOT OLD.content_fingerprint
          OR NEW.raw_storage_key IS NOT OLD.raw_storage_key
          OR (OLD.is_pristine = 0 AND NEW.is_pristine IS NOT 0)
        BEGIN
            SELECT RAISE(ABORT, 'An import creation binding cannot be rebound or restored.');
        END;

        CREATE TRIGGER local_import_receipt_creation_immutable
        BEFORE UPDATE ON local_import_owned_items
        WHEN NEW.run_fingerprint IS NOT OLD.run_fingerprint
          OR NEW.item_kind IS NOT OLD.item_kind
          OR NEW.local_id IS NOT OLD.local_id
          OR NEW.content_fingerprint IS NOT OLD.content_fingerprint
          OR NEW.recorded_at_utc IS NOT OLD.recorded_at_utc
          OR NEW.creation_token IS NOT OLD.creation_token
          OR NEW.account_id IS NOT OLD.account_id
          OR NEW.folder_id IS NOT OLD.folder_id
        BEGIN
            SELECT RAISE(ABORT, 'An import ownership receipt cannot be rebound.');
        END;

        CREATE TRIGGER local_import_publication_immutable
        BEFORE UPDATE ON local_import_blob_publications
        WHEN NEW.creation_token IS NOT OLD.creation_token
          OR NEW.ordinal IS NOT OLD.ordinal
          OR NEW.message_id IS NOT OLD.message_id
          OR NEW.storage_key IS NOT OLD.storage_key
          OR NEW.plaintext_length IS NOT OLD.plaintext_length
          OR NEW.content_hash IS NOT OLD.content_hash
          OR NEW.created_at_utc IS NOT OLD.created_at_utc
          OR (OLD.state = 'Committed' AND NEW.state IS NOT 'Committed')
        BEGIN
            SELECT RAISE(ABORT, 'An import blob publication cannot be rebound or reversed.');
        END;

        -- A binding is inserted only after all initial message/child writes.
        -- New or replaced messages never inherit a pre-existing pristine binding.
        CREATE TRIGGER local_import_message_insert
        AFTER INSERT ON messages
        BEGIN
            UPDATE local_import_message_creations SET is_pristine = 0
            WHERE message_id = NEW.id AND is_pristine = 1;
        END;
        CREATE TRIGGER local_import_message_update
        AFTER UPDATE ON messages
        BEGIN
            UPDATE local_import_message_creations SET is_pristine = 0
            WHERE message_id IN (OLD.id, NEW.id) AND is_pristine = 1;
        END;
        CREATE TRIGGER local_import_message_delete
        AFTER DELETE ON messages
        BEGIN
            DELETE FROM local_import_message_creations WHERE message_id = OLD.id;
        END;

        -- Protect a prior owner even for INSERT OR REPLACE on connections whose
        -- recursive delete triggers are disabled. No-op attempts may preserve
        -- too much, but cannot regain deletion authority.
        CREATE TRIGGER local_import_attachment_existing_owner
        BEFORE INSERT ON attachments
        BEGIN
            UPDATE local_import_message_creations SET is_pristine = 0
            WHERE message_id IN (SELECT message_id FROM attachments WHERE id = NEW.id)
              AND is_pristine = 1;
        END;
        CREATE TRIGGER local_import_attachment_insert
        AFTER INSERT ON attachments
        BEGIN
            UPDATE local_import_message_creations SET is_pristine = 0
            WHERE message_id = NEW.message_id AND is_pristine = 1;
        END;
        CREATE TRIGGER local_import_attachment_update
        AFTER UPDATE ON attachments
        BEGIN
            UPDATE local_import_message_creations SET is_pristine = 0
            WHERE message_id IN (OLD.message_id, NEW.message_id) AND is_pristine = 1;
        END;
        CREATE TRIGGER local_import_attachment_delete
        AFTER DELETE ON attachments
        BEGIN
            UPDATE local_import_message_creations SET is_pristine = 0
            WHERE message_id = OLD.message_id AND is_pristine = 1;
        END;

        CREATE TRIGGER local_import_mime_part_existing_owner
        BEFORE INSERT ON mime_parts
        BEGIN
            UPDATE local_import_message_creations SET is_pristine = 0
            WHERE message_id IN (SELECT message_id FROM mime_parts WHERE id = NEW.id)
              AND is_pristine = 1;
        END;
        CREATE TRIGGER local_import_mime_part_insert
        AFTER INSERT ON mime_parts
        BEGIN
            UPDATE local_import_message_creations SET is_pristine = 0
            WHERE message_id = NEW.message_id AND is_pristine = 1;
        END;
        CREATE TRIGGER local_import_mime_part_update
        AFTER UPDATE ON mime_parts
        BEGIN
            UPDATE local_import_message_creations SET is_pristine = 0
            WHERE message_id IN (OLD.message_id, NEW.message_id) AND is_pristine = 1;
        END;
        CREATE TRIGGER local_import_mime_part_delete
        AFTER DELETE ON mime_parts
        BEGIN
            UPDATE local_import_message_creations SET is_pristine = 0
            WHERE message_id = OLD.message_id AND is_pristine = 1;
        END;

        CREATE TRIGGER local_import_message_label_insert
        AFTER INSERT ON message_labels
        BEGIN
            UPDATE local_import_message_creations SET is_pristine = 0
            WHERE message_id = NEW.message_id AND is_pristine = 1;
        END;
        CREATE TRIGGER local_import_message_label_update
        AFTER UPDATE ON message_labels
        BEGIN
            UPDATE local_import_message_creations SET is_pristine = 0
            WHERE message_id IN (OLD.message_id, NEW.message_id) AND is_pristine = 1;
        END;
        CREATE TRIGGER local_import_message_label_delete
        AFTER DELETE ON message_labels
        BEGIN
            UPDATE local_import_message_creations SET is_pristine = 0
            WHERE message_id = OLD.message_id AND is_pristine = 1;
        END;

        CREATE TRIGGER local_import_operation_insert
        AFTER INSERT ON operation_queue
        BEGIN
            UPDATE local_import_message_creations SET is_pristine = 0
            WHERE message_id = NEW.message_id AND is_pristine = 1;
        END;
        CREATE TRIGGER local_import_operation_update
        AFTER UPDATE ON operation_queue
        BEGIN
            UPDATE local_import_message_creations SET is_pristine = 0
            WHERE message_id IN (OLD.message_id, NEW.message_id) AND is_pristine = 1;
        END;
        CREATE TRIGGER local_import_operation_delete
        AFTER DELETE ON operation_queue
        BEGIN
            UPDATE local_import_message_creations SET is_pristine = 0
            WHERE message_id = OLD.message_id AND is_pristine = 1;
        END;

        CREATE TRIGGER local_import_provider_location_insert
        AFTER INSERT ON provider_message_locations
        BEGIN
            UPDATE local_import_message_creations SET is_pristine = 0
            WHERE message_id = NEW.message_id AND is_pristine = 1;
        END;
        CREATE TRIGGER local_import_provider_location_update
        AFTER UPDATE ON provider_message_locations
        BEGIN
            UPDATE local_import_message_creations SET is_pristine = 0
            WHERE message_id IN (OLD.message_id, NEW.message_id) AND is_pristine = 1;
        END;
        CREATE TRIGGER local_import_provider_location_delete
        AFTER DELETE ON provider_message_locations
        BEGIN
            UPDATE local_import_message_creations SET is_pristine = 0
            WHERE message_id = OLD.message_id AND is_pristine = 1;
        END;

        CREATE TRIGGER local_import_provider_alias_insert
        AFTER INSERT ON provider_message_aliases
        BEGIN
            UPDATE local_import_message_creations SET is_pristine = 0
            WHERE message_id = NEW.message_id AND is_pristine = 1;
        END;
        CREATE TRIGGER local_import_provider_alias_update
        AFTER UPDATE ON provider_message_aliases
        BEGIN
            UPDATE local_import_message_creations SET is_pristine = 0
            WHERE message_id IN (OLD.message_id, NEW.message_id) AND is_pristine = 1;
        END;
        CREATE TRIGGER local_import_provider_alias_delete
        AFTER DELETE ON provider_message_aliases
        BEGIN
            UPDATE local_import_message_creations SET is_pristine = 0
            WHERE message_id = OLD.message_id AND is_pristine = 1;
        END;
        """;

    public const string AttachmentMimeMetadataMigrationId = "0028_attachment_mime_metadata";

    public const string AttachmentMimeMetadataMigrationSql = """
        ALTER TABLE attachments ADD COLUMN mime_metadata_known INTEGER NOT NULL DEFAULT 0
            CHECK (mime_metadata_known IN (0, 1));
        ALTER TABLE attachments ADD COLUMN content_id TEXT NULL;
        ALTER TABLE attachments ADD COLUMN disposition TEXT NULL;
        """;

    public const string LocalImportBlobCleanupRequestsMigrationId = "0029_local_import_blob_cleanup_requests";

    public const string LocalImportBlobCleanupRequestsMigrationSql = """
        CREATE TABLE local_import_blob_cleanup_requests (
            creation_token TEXT PRIMARY KEY NOT NULL,
            message_id TEXT NOT NULL,
            requested_at_utc TEXT NOT NULL,
            reason TEXT NOT NULL CHECK (reason = 'Rollback'),
            state TEXT NOT NULL DEFAULT 'Pending' CHECK (state = 'Pending')
        );
        CREATE INDEX ix_local_import_blob_cleanup_requests_message
            ON local_import_blob_cleanup_requests(message_id, creation_token);
        CREATE TRIGGER local_import_blob_cleanup_request_immutable
        BEFORE UPDATE ON local_import_blob_cleanup_requests
        WHEN NEW.creation_token IS NOT OLD.creation_token
          OR NEW.message_id IS NOT OLD.message_id
          OR NEW.requested_at_utc IS NOT OLD.requested_at_utc
          OR NEW.reason IS NOT OLD.reason
          OR NEW.state IS NOT OLD.state
        BEGIN
            SELECT RAISE(ABORT, 'Import blob cleanup requests are immutable.');
        END;
        """;

    public const string MessageDateKnowledgeMigrationId = "0030_message_date_knowledge";

    // Historical rows retain their existing date semantics; missing historical
    // dates cannot be recovered reliably from a stored fallback timestamp.
    public const string MessageDateKnowledgeMigrationSql = """
        ALTER TABLE messages ADD COLUMN has_known_date INTEGER NOT NULL DEFAULT 1
            CHECK (has_known_date IN (0, 1));
        """;

    public const string LocalImportSourceProvenanceMigrationId = "0031_local_import_source_provenance";

    // Historical provenance outlives outcome retention and live account/folder
    // rows. Their membership is checked when registering, not cascaded away.
    public const string LocalImportSourceProvenanceMigrationSql = """
        CREATE TABLE local_import_source_runs (
            run_fingerprint TEXT PRIMARY KEY NOT NULL,
            kind INTEGER NOT NULL CHECK (kind IN (1, 2)),
            target_account_id TEXT NOT NULL,
            policy_version INTEGER NOT NULL CHECK (policy_version = 1),
            reader_policy INTEGER NOT NULL CHECK (reader_policy IN (1, 2, 3)),
            maximum_raw_bytes INTEGER NOT NULL CHECK (maximum_raw_bytes > 0),
            maximum_mime_depth INTEGER NOT NULL CHECK (maximum_mime_depth BETWEEN 1 AND 256),
            maximum_entities INTEGER NOT NULL CHECK (maximum_entities > 0),
            maximum_decoded_attachment_bytes INTEGER NOT NULL CHECK (maximum_decoded_attachment_bytes > 0),
            maximum_aggregate_decoded_bytes INTEGER NOT NULL CHECK (maximum_aggregate_decoded_bytes >= maximum_decoded_attachment_bytes),
            maximum_projected_text_characters INTEGER NOT NULL CHECK (maximum_projected_text_characters > 0),
            maximum_encoded_record_bytes INTEGER NOT NULL CHECK (maximum_encoded_record_bytes > 0),
            maximum_envelope_bytes INTEGER NOT NULL CHECK (maximum_envelope_bytes BETWEEN 6 AND maximum_encoded_record_bytes),
            maximum_header_lookahead_bytes INTEGER NOT NULL CHECK (maximum_header_lookahead_bytes BETWEEN 1 AND maximum_encoded_record_bytes),
            created_at_utc TEXT NOT NULL
        );
        CREATE TABLE local_import_source_files (
            run_fingerprint TEXT NOT NULL REFERENCES local_import_source_runs(run_fingerprint),
            source_id TEXT NOT NULL,
            kind INTEGER NOT NULL CHECK (kind IN (1, 2)),
            private_absolute_path TEXT NOT NULL,
            destination_folder_id TEXT NOT NULL,
            registered_at_utc TEXT NOT NULL,
            PRIMARY KEY (run_fingerprint, source_id)
        );
        CREATE TABLE local_import_source_observations (
            run_fingerprint TEXT NOT NULL,
            source_id TEXT NOT NULL,
            kind INTEGER NOT NULL CHECK (kind IN (1, 2)),
            source_offset INTEGER NOT NULL CHECK (source_offset >= 0),
            encoded_length INTEGER NULL CHECK (encoded_length >= 0),
            wire_fingerprint TEXT NULL,
            mime_fingerprint TEXT NULL,
            detail_code TEXT NULL,
            PRIMARY KEY (run_fingerprint, source_id, kind, source_offset),
            FOREIGN KEY (run_fingerprint, source_id)
                REFERENCES local_import_source_files(run_fingerprint, source_id),
            CHECK ((kind = 1 AND encoded_length IS NOT NULL AND wire_fingerprint IS NOT NULL)
                OR (kind = 2 AND encoded_length IS NULL AND wire_fingerprint IS NULL
                    AND mime_fingerprint IS NULL AND detail_code IS NOT NULL))
        );
        CREATE TRIGGER local_import_source_runs_immutable BEFORE UPDATE ON local_import_source_runs
        BEGIN SELECT RAISE(ABORT, 'Import source runs are immutable.'); END;
        CREATE TRIGGER local_import_source_files_immutable BEFORE UPDATE ON local_import_source_files
        BEGIN SELECT RAISE(ABORT, 'Import source files are immutable.'); END;
        CREATE TRIGGER local_import_source_observations_immutable BEFORE UPDATE ON local_import_source_observations
        BEGIN SELECT RAISE(ABORT, 'Import source observations are immutable.'); END;
        """;

    public const string CalendarExternalUidIndexMigrationId = "0032_calendar_external_uid_index";

    public const string CalendarExternalUidIndexMigrationSql = """
        CREATE INDEX IF NOT EXISTS ix_calendar_events_external_uid ON calendar_events(external_uid);
        """;

    public const string CalendarTemporalMetadataMigrationId = "0033_calendar_temporal_metadata";

    public const string CalendarTemporalMetadataMigrationSql = """
        ALTER TABLE calendar_events ADD COLUMN temporal_json TEXT NULL;
        """;

    public const string DeferredBlobDeletionCandidatesMigrationId = "0034_deferred_blob_deletion_candidates";

    // An immutable observation of references removed by a metadata transaction.
    // Neither a stored key/hash nor a creation token grants filesystem ownership.
    public const string DeferredBlobDeletionCandidatesMigrationSql = """
        CREATE TABLE deferred_blob_deletion_candidates (
            operation_id TEXT NOT NULL,
            reason TEXT NOT NULL CHECK (reason IN ('MessageDelete', 'AccountDelete')),
            reference_kind TEXT NOT NULL CHECK (reference_kind IN ('RawMime', 'Attachment', 'MimePart')),
            reference_id TEXT NOT NULL,
            message_id TEXT NOT NULL,
            account_id TEXT NULL,
            storage_key TEXT NOT NULL,
            observed_plaintext_length INTEGER NULL,
            observed_content_hash TEXT NULL,
            observed_creation_token TEXT NULL,
            captured_at_utc TEXT NOT NULL,
            state TEXT NOT NULL DEFAULT 'PendingVerification' CHECK (state = 'PendingVerification'),
            PRIMARY KEY (operation_id, reference_kind, reference_id)
        );
        CREATE INDEX ix_deferred_blob_deletion_candidates_key
            ON deferred_blob_deletion_candidates(storage_key);
        CREATE TRIGGER deferred_blob_deletion_candidates_immutable
        BEFORE UPDATE ON deferred_blob_deletion_candidates
        BEGIN
            SELECT RAISE(ABORT, 'Deferred blob reference observations are immutable.');
        END;
        """;

    public const string ProviderContentFetchMigrationId = "0035_provider_content_fetch_tickets";

    // Source observations survive parent deletion. They never confer blob or
    // import ownership, and a stale token can never be renewed.
    public const string ProviderContentFetchMigrationSql = """
        CREATE TABLE provider_content_fetch_tickets (
            token TEXT PRIMARY KEY NOT NULL CHECK(typeof(token) = 'text' AND length(token) = 32),
            account_id TEXT NOT NULL CHECK(typeof(account_id) = 'text'),
            message_id TEXT NOT NULL CHECK(typeof(message_id) = 'text'),
            folder_id TEXT NOT NULL CHECK(typeof(folder_id) = 'text'),
            route TEXT NOT NULL CHECK(route IN ('Gmail', 'Graph', 'Imap')),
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
                OR (route IN ('Gmail', 'Graph') AND imap_mailbox_path IS NULL AND imap_uid_validity IS NULL))
        );
        CREATE UNIQUE INDEX ix_provider_fetch_current_target
            ON provider_content_fetch_tickets(account_id, message_id) WHERE is_current = 1;
        CREATE INDEX ix_provider_fetch_current_message
            ON provider_content_fetch_tickets(message_id) WHERE is_current = 1;
        CREATE INDEX ix_provider_fetch_current_folder
            ON provider_content_fetch_tickets(folder_id) WHERE is_current = 1;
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
        -- REPLACE can delete a conflicting row without recursive DELETE triggers.
        -- Inspect its prior owner before INSERT and UPDATE OR REPLACE, too.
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
        """;

    public static IReadOnlyList<(string Id, string Sql)> Migrations { get; } =
    [
        (InitialMigrationId, InitialMigrationSql),
        (AgentAuditMigrationId, AgentAuditMigrationSql),
        (MessageProviderIdMigrationId, MessageProviderIdMigrationSql),
        (LabelProviderPathMigrationId, LabelProviderPathMigrationSql),
        (OperationAvailableAtMigrationId, OperationAvailableAtMigrationSql),
        (ContactProfileFieldsMigrationId, ContactProfileFieldsMigrationSql),
        (CalendarRecurrenceRuleMigrationId, CalendarRecurrenceRuleMigrationSql),
        (CalendarReminderMigrationId, CalendarReminderMigrationSql),
        (CalendarTimeZoneMigrationId, CalendarTimeZoneMigrationSql),
        (CalendarAvailabilityMigrationId, CalendarAvailabilityMigrationSql),
        (CalendarRecurrenceExceptionMigrationId, CalendarRecurrenceExceptionMigrationSql),
        (CalendarRecurrenceExceptionKindMigrationId, CalendarRecurrenceExceptionKindMigrationSql),
        (CalendarReminderOffsetsMigrationId, CalendarReminderOffsetsMigrationSql),
        (ContactExternalUidMigrationId, ContactExternalUidMigrationSql),
        (ContactPhotoUriMigrationId, ContactPhotoUriMigrationSql),
        (OperationReplayLeaseMigrationId, OperationReplayLeaseMigrationSql),
        (NotificationBadgeIndexesMigrationId, NotificationBadgeIndexesMigrationSql),
        (SecurityAttentionIndexMigrationId, SecurityAttentionIndexMigrationSql),
        (PersonalInformationSourceAccountMigrationId, PersonalInformationSourceAccountMigrationSql),
        (AttachmentMemoryIndexMigrationId, AttachmentMemoryIndexMigrationSql),
        (CleaningSearchCandidateMigrationId, CleaningSearchCandidateMigrationSql),
        (LocalImportOwnershipMigrationId, LocalImportOwnershipMigrationSql),
        (LocalImportLegacyAliasesMigrationId, LocalImportLegacyAliasesMigrationSql),
        (ProviderMessageIdentityMigrationId, ProviderMessageIdentityMigrationSql),
        (HeldSendMigrationId, HeldSendMigrationSql),
        (MessageBccMigrationId, MessageBccMigrationSql),
        (LocalImportMessageCreationMigrationId, LocalImportMessageCreationMigrationSql),
        (AttachmentMimeMetadataMigrationId, AttachmentMimeMetadataMigrationSql),
        (LocalImportBlobCleanupRequestsMigrationId, LocalImportBlobCleanupRequestsMigrationSql),
        (MessageDateKnowledgeMigrationId, MessageDateKnowledgeMigrationSql),
        (LocalImportSourceProvenanceMigrationId, LocalImportSourceProvenanceMigrationSql),
        (CalendarExternalUidIndexMigrationId, CalendarExternalUidIndexMigrationSql),
        (CalendarTemporalMetadataMigrationId, CalendarTemporalMetadataMigrationSql),
        (DeferredBlobDeletionCandidatesMigrationId, DeferredBlobDeletionCandidatesMigrationSql),
        (ProviderContentFetchMigrationId, ProviderContentFetchMigrationSql),
        (ProviderContentPublicationMigrationId, ProviderContentPublicationMigrationSql),
        (ProviderContentRecoveryIndexMigrationId, ProviderContentRecoveryIndexMigrationSql),
        (Pop3ContentRouteMigrationId, Pop3ContentRouteMigrationSql),
        (Pop3MaildropScopesMigrationId, Pop3MaildropScopesMigrationSql),
        (Pop3ContentTargetsMigrationId, Pop3ContentTargetsMigrationSql),
        (CalendarMutationVersionsMigrationId, CalendarMutationVersionsMigrationSql),
        (GenericBlobRetirementsMigrationId, GenericBlobRetirementsMigrationSql),
        (DraftPublicationsMigrationId, DraftPublicationsMigrationSql),
        (DraftPreparationCancellationsMigrationId, DraftPreparationCancellationsMigrationSql),
        (EmlxSourceProvenanceMigrationId, EmlxSourceProvenanceMigrationSql),
        (GenericBlobPublicationsMigrationId, GenericBlobPublicationsMigrationSql),
        (GenericBlobTargetAdmissionsMigrationId, GenericBlobTargetAdmissionsMigrationSql),
        (GenericBlobCaptureAttemptsMigrationId, GenericBlobCaptureAttemptsMigrationSql),
        (RestoredAccountReservationsMigrationId, RestoredAccountReservationsMigrationSql),
        (ImapMoveSeparationMigrationId, ImapMoveSeparationMigrationSql),
        (ImapIntentSourceLookupMigrationId, ImapIntentSourceLookupMigrationSql),
        (ThunderbirdRuleGenerationMigrationId, ThunderbirdRuleGenerationMigrationSql),
        (ImapIntentAccountDeletionHoldMigrationId, ImapIntentAccountDeletionHoldMigrationSql),
        (ImapDestinationScanAdmissionsMigrationId, ImapDestinationScanAdmissionsMigrationSql),
        (ThunderbirdRuleCustodyMigrationId, ThunderbirdRuleCustodyMigrationSql),
        (ImapDestinationScanPagesMigrationId, ImapDestinationScanPagesMigrationSql),
        (ThunderbirdRuleSupersessionMigrationId, ThunderbirdRuleSupersessionMigrationSql),
        (ImapDestinationScanGenerationMigrationId, ImapDestinationScanGenerationMigrationSql),
        (AccountIncarnationMigrationId, AccountIncarnationMigrationSql),
        (OperationReviewDecisionMigrationId, OperationReviewDecisionMigrationSql),
        (OperationProviderReconciliationHoldMigrationId, OperationProviderReconciliationHoldMigrationSql),
        (ContactImportCustodyMigrationId, ContactImportCustodyMigrationSql),
        (AccountRemovalGenerationMigrationId, AccountRemovalGenerationMigrationSql),
        (AccountRemovalIntentMigrationId, AccountRemovalIntentMigrationSql),
        (AccountRemovalPersonalInfoReceiptMigrationId, AccountRemovalPersonalInfoReceiptMigrationSql),
        (GmailContactPrincipalWitnessMigrationId, GmailContactPrincipalWitnessMigrationSql),
        (ContactProviderLinkUniquenessMigrationId, ContactProviderLinkUniquenessMigrationSql),
        (ImapIntentIncarnationMigrationId, ImapIntentIncarnationMigrationSql),
        (GraphContactDeltaCustodyMigrationId, GraphContactDeltaCustodyMigrationSql),
        (ScheduledSendOriginalAvailableMigrationId, ScheduledSendOriginalAvailableMigrationSql),
        (LegacySampleQueueHoldMigrationId, LegacySampleQueueHoldMigrationSql),
        (QueueCreationIdentityMigrationId, QueueCreationIdentityMigrationSql),
        (DraftPublicationCreationBindingMigrationId, DraftPublicationCreationBindingMigrationSql),
        (QueueRetainedInsertGuardMigrationId, QueueRetainedInsertGuardMigrationSql),
        (QueueRetainedInsertAbortMigrationId, QueueRetainedInsertAbortMigrationSql),
        (QueueRowidUpdateGuardMigrationId, QueueRowidUpdateGuardMigrationSql),
        (ScheduledSendRowInstanceMigrationId, ScheduledSendRowInstanceMigrationSql),
        (ScheduledSendCanonicalIdentityMigrationId, ScheduledSendCanonicalIdentityMigrationSql),
        (GraphContactIssuanceHistoryMigrationId, GraphContactIssuanceHistoryMigrationSql),
        (AccountRemovalPopLifecycleMigrationId, AccountRemovalPopLifecycleMigrationSql),
        (AccountRemovalPhotoPointerPreimageMigrationId, AccountRemovalPhotoPointerPreimageMigrationSql),
        (AccountRemovalContactWriteFenceMigrationId, AccountRemovalContactWriteFenceMigrationSql),
        (MessageRowIncarnationMigrationId, MessageRowIncarnationMigrationSql),
        (MessageMimeListEvidenceMigrationId, MessageMimeListEvidenceMigrationSql),
        (LocalImportMimeListEvidenceMigrationId, LocalImportMimeListEvidenceMigrationSql),
        (GmailCategoryObservationMigrationId, GmailCategoryObservationMigrationSql),
        (ProviderFetchAccountIncarnationMigrationId, ProviderFetchAccountIncarnationMigrationSql),
        (ProviderContentStopJournalMigrationId, ProviderContentStopJournalMigrationSql),
        (ProviderContentStopRetirementAdmissionMigrationId, ProviderContentStopRetirementAdmissionMigrationSql),
        (ProviderContentStopOrdinaryRetirementMigrationId, ProviderContentStopOrdinaryRetirementMigrationSql),
        (UndoSendWindowMigrationId, UndoSendWindowMigrationSql),
        (AttachmentMemoryWindowMigrationId, AttachmentMemoryWindowMigrationSql),
        (MessageFolderPlacementMigrationId, MessageFolderPlacementMigrationSql),
        (RuleOriginalExecutionJournalMigrationId, RuleOriginalExecutionJournalMigrationSql),
        (RuleOriginalPreviewCaptureMigrationId, RuleOriginalPreviewCaptureMigrationSql),
        (RuleOriginalUndoMigrationId, RuleOriginalUndoMigrationSql),
        (GenericBlobWriterBindingsMigrationId, GenericBlobWriterBindingsMigrationSql),
        (LocalJournalMigrationId, LocalJournalMigrationSql),
        (JournalTaskLinksMigrationId, JournalTaskLinksMigrationSql),
        (LocalPeerChatMigrationId, LocalPeerChatMigrationSql),
        (JournalPeerLinksMigrationId, JournalPeerLinksMigrationSql),
        (SupportedRestoreAttemptsMigrationId, SupportedRestoreAttemptsMigrationSql),
        (SupportedRestoreTypedJournalMigrationId, SupportedRestoreTypedJournalMigrationSql),
        (SupportedRestoreCalendarMigrationId, BuildSupportedRestoreCalendarSchema()),
        (SupportedRestoreContactsMigrationId, BuildSupportedRestoreContactsSchema()),
        (SupportedRestoreMailRootsMigrationId, BuildSupportedRestoreMailRootsSchema()),
        (SupportedRestoreMailMessagesMigrationId, BuildSupportedRestoreMailMessagesSchema()),
        (SupportedRestoreLegacyMailMigrationId, BuildSupportedRestoreLegacyMailSchema()),
        (SupportedRestoreManifestIdentityMigrationId, BuildSupportedRestoreManifestIdentitySchema()),
        (FilesSearchDocumentsMigrationId, FilesSearchDocumentsMigrationSql),
        (ImapHistoricalHeadersMigrationId, ImapHistoricalHeadersMigrationSql),
        (ReplyWatchPublicationLineageMigrationId, ReplyWatchPublicationLineageMigrationSql),
        (SpecialFolderPolicyMigrationId, BuildSpecialFolderPolicyMigrationSql()),
        (GraphContactClaimInstancesMigrationId, BuildGraphContactClaimInstancesMigrationSql()),
        (MessageMimeImportanceEvidenceMigrationId, BuildMessageMimeImportanceEvidenceMigrationSql()),
        (MailSubscriptionCatalogueMigrationId, BuildMailSubscriptionCatalogueMigrationSql()),
        (MailSubscriptionUserMarksMigrationId, BuildMailSubscriptionUserMarksMigrationSql()),
        (MailFutureRoutingMigrationId, BuildMailFutureRoutingMigrationSql()),
        (FutureRuleExecutionMigrationId,BuildFutureRuleExecutionMigrationSql()),
        (MimeCleaningProtectionEvidenceMigrationId,BuildMimeCleaningProtectionEvidenceMigrationSql()),
        (MailCleaningCohortsMigrationId,BuildMailCleaningCohortsMigrationSql()),
        (MailSubscriptionCurrentActionsMigrationId,BuildMailSubscriptionCurrentActionsMigrationSql()),
        (StopRetentionAndVcardOriginMigrationId, BuildStopRetentionAndVcardOriginMigrationSql())
    ];
}
