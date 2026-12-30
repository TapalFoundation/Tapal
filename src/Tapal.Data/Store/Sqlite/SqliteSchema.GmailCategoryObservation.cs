namespace Tapal.Data.Store.Sqlite;

public static partial class SqliteSchema
{
    public const string GmailCategoryObservationMigrationId = "0087_gmail_category_observations";

    // Version 1 Gmail category sidecar. The selected, authenticated Gmail summary
    // writer admits private HTTP observations in an immediate transaction. Shared
    // summary queries project only current Positive evidence for a bounded
    // Grouped-row note; generic summaries and labels cannot mint that evidence.
    public const string GmailCategoryObservationMigrationSql = """
        CREATE TABLE gmail_category_observations (
            message_id TEXT NOT NULL COLLATE BINARY PRIMARY KEY
                REFERENCES messages(id) ON DELETE CASCADE
                CHECK(typeof(message_id) = 'text' AND length(message_id) BETWEEN 1 AND 4096
                      AND length(CAST(message_id AS BLOB)) <= 16384 AND instr(message_id, char(0)) = 0),
            format_version INTEGER NOT NULL CHECK(typeof(format_version) = 'integer' AND format_version = 1),
            account_id TEXT NOT NULL COLLATE BINARY CHECK(
                typeof(account_id) = 'text' AND length(account_id) BETWEEN 1 AND 4096
                AND length(CAST(account_id AS BLOB)) <= 16384 AND instr(account_id, char(0)) = 0),
            account_incarnation_id TEXT NOT NULL COLLATE BINARY CHECK(
                typeof(account_incarnation_id) = 'text' AND length(account_incarnation_id) = 32
                AND account_incarnation_id NOT GLOB '*[^0-9a-f]*'
                AND account_incarnation_id <> '00000000000000000000000000000000'),
            message_row_incarnation TEXT NOT NULL COLLATE BINARY CHECK(
                typeof(message_row_incarnation) = 'text' AND length(message_row_incarnation) = 32
                AND message_row_incarnation NOT GLOB '*[^0-9a-f]*'),
            requested_provider_message_id TEXT NOT NULL COLLATE BINARY CHECK(
                typeof(requested_provider_message_id) = 'text'
                AND length(requested_provider_message_id) BETWEEN 1 AND 4096
                AND length(CAST(requested_provider_message_id AS BLOB)) <= 16384
                AND instr(requested_provider_message_id, char(0)) = 0),
            response_provider_message_id TEXT NOT NULL COLLATE BINARY CHECK(
                typeof(response_provider_message_id) = 'text'
                AND response_provider_message_id IS requested_provider_message_id),
            writer_generation TEXT NOT NULL COLLATE BINARY CHECK(
                typeof(writer_generation) = 'text' AND length(writer_generation) BETWEEN 1 AND 256
                AND length(CAST(writer_generation AS BLOB)) <= 1024
                AND instr(writer_generation, char(0)) = 0),
            mailbox_email_address TEXT NOT NULL COLLATE BINARY CHECK(
                typeof(mailbox_email_address) = 'text'
                AND length(mailbox_email_address) BETWEEN 1 AND 320
                AND length(CAST(mailbox_email_address AS BLOB)) <= 1280
                AND instr(mailbox_email_address, char(0)) = 0),
            credential_secret_name TEXT NOT NULL COLLATE BINARY CHECK(
                typeof(credential_secret_name) = 'text'
                AND length(credential_secret_name) BETWEEN 1 AND 4096
                AND length(CAST(credential_secret_name AS BLOB)) <= 16384
                AND instr(credential_secret_name, char(0)) = 0),
            principal_issuer TEXT NOT NULL COLLATE BINARY CHECK(
                typeof(principal_issuer) = 'text'
                AND principal_issuer = 'https://accounts.google.com'),
            principal_subject TEXT NOT NULL COLLATE BINARY CHECK(
                typeof(principal_subject) = 'text'
                AND length(principal_subject) BETWEEN 1 AND 255
                AND length(CAST(principal_subject AS BLOB)) = length(principal_subject)
                AND principal_subject NOT GLOB '*[^!-~]*'),
            history_id TEXT NOT NULL COLLATE BINARY CHECK(
                typeof(history_id) = 'text' AND length(history_id) BETWEEN 1 AND 32
                AND substr(history_id, 1, 1) GLOB '[1-9]'
                AND history_id NOT GLOB '*[^0-9]*'),
            observation_state TEXT NOT NULL COLLATE BINARY CHECK(
                typeof(observation_state) = 'text'
                AND observation_state IN ('Positive', 'Unknown', 'Conflict')),
            category_id TEXT NULL COLLATE BINARY,
            CHECK((observation_state = 'Positive' AND category_id IS NOT NULL AND category_id IN
                    ('CATEGORY_PERSONAL', 'CATEGORY_SOCIAL', 'CATEGORY_PROMOTIONS',
                     'CATEGORY_UPDATES', 'CATEGORY_FORUMS'))
                  OR (observation_state IN ('Unknown', 'Conflict') AND category_id IS NULL))
        ) WITHOUT ROWID;

        -- This index is inert until a future reviewed reader is activated.
        CREATE INDEX ix_gmail_category_observations_account_category
            ON gmail_category_observations(account_id, category_id, message_id)
            WHERE observation_state = 'Positive';

        -- Refuse a same-key REPLACE; future ingress must explicitly compare the
        -- existing high-water in one writer transaction, then INSERT or UPDATE.
        CREATE TRIGGER gmail_category_observation_insert_admit
        BEFORE INSERT ON gmail_category_observations
        WHEN EXISTS(SELECT 1 FROM gmail_category_observations old
                    WHERE old.message_id IS NEW.message_id)
          OR NOT EXISTS(
              SELECT 1 FROM messages m
              JOIN accounts a ON a.id = m.account_id
              JOIN message_row_incarnations v ON v.message_id = m.id
              WHERE m.id IS NEW.message_id AND m.account_id IS NEW.account_id
                AND m.provider_message_id IS NEW.requested_provider_message_id
                AND a.provider_kind = 'Gmail'
                AND typeof(a.is_enabled) = 'integer' AND a.is_enabled = 1
                AND a.account_incarnation_id IS NEW.account_incarnation_id
                AND a.primary_address IS NEW.mailbox_email_address
                AND v.incarnation IS NEW.message_row_incarnation)
        BEGIN
            SELECT RAISE(ABORT, 'Gmail category observation lacks a fresh exact row/account binding.');
        END;

        -- Decimal length plus BINARY lexical order is numeric order for the
        -- canonical nonzero, no-leading-zero history strings constrained above.
        -- Equal history can retain the same observation or become terminal
        -- Conflict; a higher Unknown supersedes an older Positive.
        CREATE TRIGGER gmail_category_observation_update_admit
        BEFORE UPDATE ON gmail_category_observations
        WHEN NEW.message_id IS NOT OLD.message_id
          OR NEW.format_version IS NOT OLD.format_version
          OR NEW.account_id IS NOT OLD.account_id
          OR NEW.account_incarnation_id IS NOT OLD.account_incarnation_id
          OR NEW.message_row_incarnation IS NOT OLD.message_row_incarnation
          OR NEW.requested_provider_message_id IS NOT OLD.requested_provider_message_id
          OR NEW.response_provider_message_id IS NOT OLD.response_provider_message_id
          OR NOT EXISTS(
              SELECT 1 FROM messages m
              JOIN accounts a ON a.id = m.account_id
              JOIN message_row_incarnations v ON v.message_id = m.id
              WHERE m.id IS OLD.message_id AND m.account_id IS OLD.account_id
                AND m.provider_message_id IS OLD.requested_provider_message_id
                AND a.provider_kind = 'Gmail'
                AND typeof(a.is_enabled) = 'integer' AND a.is_enabled = 1
                AND a.account_incarnation_id IS OLD.account_incarnation_id
                AND a.primary_address IS OLD.mailbox_email_address
                AND v.incarnation IS OLD.message_row_incarnation)
          -- Higher history may rotate credentials and the mailbox field, but
          -- every NEW value must still bind to the same current SQL owner.
          OR NOT EXISTS(
              SELECT 1 FROM messages m
              JOIN accounts a ON a.id = m.account_id
              JOIN message_row_incarnations v ON v.message_id = m.id
              WHERE m.id IS NEW.message_id AND m.account_id IS NEW.account_id
                AND m.provider_message_id IS NEW.requested_provider_message_id
                AND a.provider_kind = 'Gmail'
                AND typeof(a.is_enabled) = 'integer' AND a.is_enabled = 1
                AND a.account_incarnation_id IS NEW.account_incarnation_id
                AND a.primary_address IS NEW.mailbox_email_address
                AND v.incarnation IS NEW.message_row_incarnation)
          OR length(NEW.history_id) < length(OLD.history_id)
          OR (length(NEW.history_id) = length(OLD.history_id)
              AND NEW.history_id COLLATE BINARY < OLD.history_id)
          OR (NEW.history_id IS OLD.history_id AND (
              NEW.writer_generation IS NOT OLD.writer_generation
              OR NEW.mailbox_email_address IS NOT OLD.mailbox_email_address
              OR NEW.credential_secret_name IS NOT OLD.credential_secret_name
              OR NEW.principal_issuer IS NOT OLD.principal_issuer
              OR NEW.principal_subject IS NOT OLD.principal_subject
              OR NOT ((NEW.observation_state IS OLD.observation_state
                       AND NEW.category_id IS OLD.category_id)
                      OR (NEW.observation_state = 'Conflict'
                          AND NEW.category_id IS NULL
                          AND OLD.observation_state IN ('Positive', 'Unknown')))))
        BEGIN
            SELECT RAISE(ABORT, 'Gmail category observation would regress or rebind its history.');
        END;

        -- A deleted/replaced row, changed provider identity, or retired account
        -- may not pass its old high-water to a new local identity. These deletes
        -- affect only the new dormant sidecar and never mint category evidence.
        CREATE TRIGGER gmail_category_observation_message_insert
        AFTER INSERT ON messages
        BEGIN
            DELETE FROM gmail_category_observations WHERE message_id IS NEW.id;
        END;
        CREATE TRIGGER gmail_category_observation_message_identity_change
        AFTER UPDATE OF id, account_id, provider_message_id ON messages
        WHEN NEW.id IS NOT OLD.id OR NEW.account_id IS NOT OLD.account_id
             OR NEW.provider_message_id IS NOT OLD.provider_message_id
        BEGIN
            DELETE FROM gmail_category_observations
            WHERE message_id IS OLD.id OR message_id IS NEW.id;
        END;
        CREATE TRIGGER gmail_category_observation_message_delete
        AFTER DELETE ON messages
        BEGIN
            DELETE FROM gmail_category_observations WHERE message_id IS OLD.id;
        END;
        -- BEFORE triggers also retire the same-key or UNIQUE-token victim of
        -- INSERT/UPDATE OR REPLACE when SQLite suppresses a DELETE callback.
        CREATE TRIGGER gmail_category_observation_row_incarnation_insert_victim
        BEFORE INSERT ON message_row_incarnations
        BEGIN
            DELETE FROM gmail_category_observations
            WHERE message_id IS NEW.message_id OR message_id IN
                (SELECT prior.message_id FROM message_row_incarnations prior
                 WHERE prior.message_id IS NEW.message_id
                    OR prior.incarnation IS NEW.incarnation);
        END;
        CREATE TRIGGER gmail_category_observation_row_incarnation_update_victim
        BEFORE UPDATE OF message_id, incarnation ON message_row_incarnations
        WHEN NEW.message_id IS NOT OLD.message_id
             OR NEW.incarnation IS NOT OLD.incarnation
        BEGIN
            DELETE FROM gmail_category_observations
            WHERE message_id IS OLD.message_id OR message_id IS NEW.message_id
               OR message_id IN
                (SELECT prior.message_id FROM message_row_incarnations prior
                 WHERE prior.message_id IS NEW.message_id
                    OR prior.incarnation IS NEW.incarnation);
        END;
        CREATE TRIGGER gmail_category_observation_row_incarnation_update
        AFTER UPDATE OF message_id, incarnation ON message_row_incarnations
        WHEN NEW.message_id IS NOT OLD.message_id
             OR NEW.incarnation IS NOT OLD.incarnation
        BEGIN
            DELETE FROM gmail_category_observations
            WHERE message_id IS OLD.message_id OR message_id IS NEW.message_id;
        END;
        CREATE TRIGGER gmail_category_observation_row_incarnation_delete
        AFTER DELETE ON message_row_incarnations
        BEGIN
            DELETE FROM gmail_category_observations WHERE message_id IS OLD.message_id;
        END;
        CREATE TRIGGER gmail_category_observation_account_identity_change
        AFTER UPDATE OF provider_kind, account_incarnation_id, primary_address ON accounts
        WHEN NEW.provider_kind IS NOT OLD.provider_kind
             OR NEW.account_incarnation_id IS NOT OLD.account_incarnation_id
             OR NEW.primary_address IS NOT OLD.primary_address
        BEGIN
            DELETE FROM gmail_category_observations WHERE account_id IS OLD.id;
        END;
        CREATE TRIGGER gmail_category_observation_account_delete
        AFTER DELETE ON accounts
        BEGIN
            DELETE FROM gmail_category_observations WHERE account_id IS OLD.id;
        END;
        """;
}
