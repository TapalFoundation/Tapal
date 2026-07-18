namespace Tapal.Data.Store.Sqlite;

public static class SqliteSchema
{
    public const int CurrentVersion = 23;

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
        (LocalImportLegacyAliasesMigrationId, LocalImportLegacyAliasesMigrationSql)
    ];
}
