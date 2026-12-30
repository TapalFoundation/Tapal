namespace Tapal.Data.Store.Sqlite;

public static partial class SqliteSchema
{
    public const string SpecialFolderPolicyMigrationId = "0113_account_special_folder_policy";

    // ALTER retains the historical include-everything view for every existing
    // SQL row. All actual new INSERT owners supply the documented fresh policy.
    // The existing account-removal generation is this row's immutable lifetime.
    public static string BuildSpecialFolderPolicyMigrationSql() => """
        ALTER TABLE accounts ADD COLUMN special_show_sent INTEGER NOT NULL DEFAULT 1
            CHECK(special_show_sent IN (0,1));
        ALTER TABLE accounts ADD COLUMN special_show_drafts INTEGER NOT NULL DEFAULT 1
            CHECK(special_show_drafts IN (0,1));
        ALTER TABLE accounts ADD COLUMN special_include_junk INTEGER NOT NULL DEFAULT 1
            CHECK(special_include_junk IN (0,1));
        ALTER TABLE accounts ADD COLUMN special_include_trash INTEGER NOT NULL DEFAULT 1
            CHECK(special_include_trash IN (0,1));
        ALTER TABLE accounts ADD COLUMN special_policy_revision INTEGER NOT NULL DEFAULT 0
            CHECK(special_policy_revision >= 0);
        ALTER TABLE accounts ADD COLUMN special_policy_new_install_baseline INTEGER NOT NULL DEFAULT 0
            CHECK(special_policy_new_install_baseline IN (0,1));
        """ + BuildSpecialFolderPolicyRestoreCatalog113Migration();
}
