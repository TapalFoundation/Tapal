namespace Tapal.Data.Store.Sqlite;

public static partial class SqliteSchema
{
    public const string AccountRemovalGenerationMigrationId = "0063_account_removal_generation";

    public const string AccountRemovalGenerationMigrationSql = """
        CREATE TABLE account_removal_generations (
            account_id TEXT PRIMARY KEY NOT NULL REFERENCES accounts(id) ON DELETE CASCADE,
            generation TEXT NOT NULL UNIQUE CHECK (length(generation) = 32)
        );

        -- Legacy and Gmail rows can lack a provider incarnation. This durable
        -- local-row identity is independent of provider configuration.
        INSERT INTO account_removal_generations(account_id, generation)
        SELECT id, lower(hex(randomblob(16))) FROM accounts;

        CREATE TRIGGER account_removal_generation_after_insert
        AFTER INSERT ON accounts
        BEGIN
            INSERT INTO account_removal_generations(account_id, generation)
            VALUES(NEW.id, lower(hex(randomblob(16))));
        END;

        CREATE TRIGGER account_removal_generation_immutable
        BEFORE UPDATE ON account_removal_generations
        BEGIN
            SELECT RAISE(ABORT, 'Account removal generation is immutable');
        END;
        """;
}
