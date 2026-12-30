namespace Tapal.Data.Store.Sqlite;

public static partial class SqliteSchema
{
    public const string GenericBlobRetirementsMigrationId = "0042_generic_blob_retirement_observations";

    // Retained reference observations only. Neither their keys, content hashes
    // nor creation tokens grant native file ownership or deletion permission.
    // The capture command owns bounded encoded-byte/count admission and copies
    // historical values directly in the same transaction as their replacement.
    public const string GenericBlobRetirementsMigrationSql = """
        CREATE TABLE generic_blob_retirement_observations (
            operation_id TEXT NOT NULL CHECK(typeof(operation_id) = 'text' AND length(operation_id) = 32
                AND instr(operation_id, char(0)) = 0 AND operation_id NOT GLOB '*[^0-9a-f]*'),
            reason TEXT NOT NULL CHECK(typeof(reason) = 'text'
                AND reason IN ('RawReplacement', 'AttachmentReplacement', 'MessageReplacement')),
            reference_kind TEXT NOT NULL CHECK(typeof(reference_kind) = 'text'
                AND reference_kind IN ('RawMime', 'Attachment', 'MimePart')),
            reference_id TEXT NOT NULL CHECK(typeof(reference_id) = 'text'),
            message_id TEXT NOT NULL CHECK(typeof(message_id) = 'text'),
            account_id TEXT NULL CHECK(typeof(account_id) IN ('null', 'text')),
            storage_key TEXT NOT NULL CHECK(typeof(storage_key) = 'text'),
            observed_plaintext_length INTEGER NULL CHECK(observed_plaintext_length IS NULL
                OR (typeof(observed_plaintext_length) = 'integer' AND observed_plaintext_length >= 0)),
            observed_content_hash TEXT NULL CHECK(typeof(observed_content_hash) IN ('null', 'text')),
            observed_creation_token TEXT NULL CHECK(typeof(observed_creation_token) IN ('null', 'text')),
            captured_at_utc TEXT NOT NULL CHECK(typeof(captured_at_utc) = 'text'),
            PRIMARY KEY (operation_id, reference_kind, reference_id)
        ) WITHOUT ROWID;

        CREATE INDEX ix_generic_blob_retirement_observations_key
            ON generic_blob_retirement_observations(storage_key COLLATE BINARY);
        CREATE INDEX ix_generic_blob_retirement_observations_message
            ON generic_blob_retirement_observations(message_id COLLATE BINARY);

        -- The only uniqueness constraint is the declared primary key. WITHOUT
        -- ROWID prevents a separately supplied hidden rowid from replacing a
        -- different observation without colliding with that declared key.
        CREATE TRIGGER generic_blob_retirement_observations_no_replace
        BEFORE INSERT ON generic_blob_retirement_observations
        WHEN EXISTS(SELECT 1 FROM generic_blob_retirement_observations
            WHERE operation_id IS NEW.operation_id
                AND reference_kind IS NEW.reference_kind AND reference_id IS NEW.reference_id)
        BEGIN
            SELECT RAISE(ABORT, 'Generic blob retirement observations cannot be replaced.');
        END;

        CREATE TRIGGER generic_blob_retirement_observations_no_update
        BEFORE UPDATE ON generic_blob_retirement_observations
        BEGIN
            SELECT RAISE(ABORT, 'Generic blob retirement observations are immutable.');
        END;
        CREATE TRIGGER generic_blob_retirement_observations_no_delete
        BEFORE DELETE ON generic_blob_retirement_observations
        BEGIN
            SELECT RAISE(ABORT, 'Generic blob retirement observations must be retained.');
        END;
        """;
}
