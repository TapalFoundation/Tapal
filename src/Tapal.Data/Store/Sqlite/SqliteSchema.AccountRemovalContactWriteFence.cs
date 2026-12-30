namespace Tapal.Data.Store.Sqlite;

public static partial class SqliteSchema
{
    // Account-row ownership fence for removal operations. A separate canonical
    // cache-path identity and cross-account URI fence are still required before
    // any cached photo bytes can be deleted.
    public const string AccountRemovalContactWriteFenceMigrationId =
        "0083_account_removal_contact_write_fence";

    public const string AccountRemovalContactWriteFenceMigrationSql = """
        -- Intent rows remain after terminal SQL outcomes. Block stale sync,
        -- imports and account-ID reuse from restoring an owned contact from
        -- Begin onward; this also covers the archived account's sealed state.
        CREATE TRIGGER account_removal_contact_insert_fence
        BEFORE INSERT ON contacts
        WHEN EXISTS(SELECT 1 FROM account_removal_intents i
                WHERE i.account_id IS NEW.source_account_id)
          OR EXISTS(SELECT 1 FROM contacts prior
                JOIN account_removal_intents i ON i.account_id IS prior.source_account_id
                WHERE prior.id IS NEW.id COLLATE BINARY)
        BEGIN SELECT RAISE(ABORT,'A retained removal intent blocks contact insertion or replacement.'); END;

        -- A contact can be moved into or out of an intent-owned account by an
        -- UPDATE even when its photo URI is unchanged. UPDATE OR REPLACE can
        -- also take a held row's ID from an unrelated owner without firing a
        -- DELETE trigger on that conflict. Protect both owner and target ID.
        CREATE TRIGGER account_removal_contact_update_fence
        BEFORE UPDATE ON contacts
        WHEN EXISTS(SELECT 1 FROM account_removal_intents i
                WHERE i.account_id IS OLD.source_account_id
                   OR i.account_id IS NEW.source_account_id)
          OR EXISTS(SELECT 1 FROM contacts prior
                JOIN account_removal_intents i ON i.account_id IS prior.source_account_id
                WHERE prior.id IS NEW.id COLLATE BINARY
                  AND prior.id IS NOT OLD.id COLLATE BINARY)
        BEGIN SELECT RAISE(ABORT,'A retained removal intent blocks contact updates or reassignment.'); END;

        -- The only admitted contact DELETE for an intent-owned account is the
        -- unsealed PIM cleanup interval. Migration 0082 independently requires
        -- the exact raw photo-pointer preimage for each selected row there.
        CREATE TRIGGER account_removal_contact_delete_stage_fence
        BEFORE DELETE ON contacts
        WHEN EXISTS(SELECT 1 FROM account_removal_intents i
                WHERE i.account_id IS OLD.source_account_id
                  AND (i.stage<>'MutationAdmitted' OR i.is_sealed<>0
                       OR i.personal_info_deleted_at_utc IS NOT NULL))
        BEGIN SELECT RAISE(ABORT,'Contact deletion requires its admitted removal PIM transaction.'); END;
        """;
}
