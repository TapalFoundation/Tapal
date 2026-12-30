namespace Tapal.Data.Store.Sqlite;

public static partial class SqliteSchema
{
    public const string AccountRemovalIntentMigrationId = "0064_account_removal_intent";

    public const string AccountRemovalIntentMigrationSql = """
        -- No account FK: the selected delete transaction must retain this
        -- operation's receipt after its account and generation rows are gone.
        CREATE TABLE account_removal_intents (
            account_id TEXT PRIMARY KEY NOT NULL,
            operation_id TEXT NOT NULL UNIQUE CHECK (length(operation_id) = 32),
            local_generation TEXT NOT NULL CHECK (length(local_generation) = 32),
            mode TEXT NOT NULL CHECK (mode IN ('DeleteLocalData', 'KeepLocalArchive')),
            stage TEXT NOT NULL CHECK (stage IN
                ('Begun', 'MutationAdmitted', 'DeletingLocal', 'LocalDeleted', 'LocalArchived')),
            is_sealed INTEGER NOT NULL DEFAULT 0 CHECK (is_sealed IN (0, 1)),
            created_at_utc TEXT NOT NULL,
            updated_at_utc TEXT NOT NULL
        );

        CREATE TRIGGER account_removal_intent_insert_fence
        BEFORE INSERT ON accounts
        WHEN EXISTS(SELECT 1 FROM account_removal_intents WHERE account_id = NEW.id)
        BEGIN
            SELECT RAISE(ABORT, 'Account ID is held by an unfinished removal');
        END;

        CREATE TRIGGER account_removal_intent_identity_fence
        BEFORE UPDATE OF id, display_name, primary_address, provider_kind, account_incarnation_id ON accounts
        WHEN EXISTS(SELECT 1 FROM account_removal_intents
            WHERE account_id = OLD.id OR account_id = NEW.id)
        BEGIN
            SELECT RAISE(ABORT, 'Account identity is held by an unfinished removal');
        END;

        CREATE TRIGGER account_removal_intent_enable_fence
        BEFORE UPDATE OF is_enabled ON accounts
        WHEN NEW.is_enabled != 0 AND EXISTS(
            SELECT 1 FROM account_removal_intents WHERE account_id = OLD.id)
        BEGIN
            SELECT RAISE(ABORT, 'Account sync is held by an unfinished removal');
        END;

        CREATE TRIGGER account_removal_intent_delete_fence
        BEFORE DELETE ON accounts
        WHEN EXISTS(SELECT 1 FROM account_removal_intents
            WHERE account_id = OLD.id AND stage != 'DeletingLocal')
        BEGIN
            SELECT RAISE(ABORT, 'Account deletion requires its removal intent transaction');
        END;
        """;
}
