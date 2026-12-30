namespace Tapal.Core.Contracts;

/// <summary>Closed persisted Journal shape. Historical claims are data; live epoch/incarnation verification is separate.</summary>
public static class LocalJournalStorageFormat
{
    public const int MinimumCatalog = 99;
    public const string EntryTableFingerprint = "39ad3f8f5e4383d7e4ff105d20576b67aa4e04e4032a31b11b7a5bbc8525fb31";
    public const string LinkTableFingerprint = "63209914db8213323be0de24fd0e92d13a3e9395f1776cb0e3df2e675201e10e";
    public const string MigrationFingerprint = "5d7ffebdc934018bbc10fa61992fdecb56e9388b242a6bb4af2a8fd3be9aa493";
    public const string TaskLinkTableFingerprint = "f69f8f7504df09d13b4793b5a497572e5e40f71b352835619afcb523b4a66327";
    public const string TaskLinkMigrationFingerprint = "be912a84ea253d12aefde72c7d411c4e7473583856cb290ce7580e88cdc5c53b";
    public const string PeerLinkTableFingerprint = "bfbe2cfb62b24b56a6c09e9144dcb9d447a8fa835c52a6ed85cdff2d8344a109";
    public const string PeerLinkMigrationFingerprint = "1b222e04103932ab14d5642dff595cdbb245995ba82948ce8cc5e38c09e2fa86";
    public static IReadOnlyList<ProfileLogicalSqlColumn> PeerLinkColumns { get; } = Array.AsReadOnly<ProfileLogicalSqlColumn>([
        new("id","text",1,ProfileLogicalSqlReferenceKind.None,null),
        new("entry_id","text",0,ProfileLogicalSqlReferenceKind.ForeignRow,"journal_entries"),
        new("kind","integer",0,ProfileLogicalSqlReferenceKind.None,null),
        new("source_database_epoch","text",0,ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute,null),
        new("chat_namespace","text",0,ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute,null),
        new("account_id","text",0,ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute,null),
        new("account_incarnation","text",0,ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute,null),
        new("conversation_id","text",0,ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute,null),
        new("conversation_incarnation","text",0,ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute,null),
        new("message_id","text",0,ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute,null),
        new("message_incarnation","text",0,ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute,null),
    ]);
    public static IReadOnlyList<ProfileLogicalSqlColumn> TaskLinkColumns { get; } = Array.AsReadOnly<ProfileLogicalSqlColumn>([
        new("id","text",1,ProfileLogicalSqlReferenceKind.None,null),
        new("entry_id","text",0,ProfileLogicalSqlReferenceKind.ForeignRow,"journal_entries"),
        new("task_store_incarnation","text",0,ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute,null),
        new("task_id","text",0,ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute,null),
        new("task_incarnation","integer",0,ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute,null)
    ]);
    public static IReadOnlyList<ProfileLogicalSqlColumn> EntryColumns { get; } = Array.AsReadOnly<ProfileLogicalSqlColumn>([
        new("id","text",1,ProfileLogicalSqlReferenceKind.None,null),
        new("incarnation","text",0,ProfileLogicalSqlReferenceKind.None,null),
        new("revision","integer",0,ProfileLogicalSqlReferenceKind.None,null),
        new("local_date","text",0,ProfileLogicalSqlReferenceKind.None,null),
        new("title","text",0,ProfileLogicalSqlReferenceKind.SerializedOrInlineCarrier,null),
        new("body","text",0,ProfileLogicalSqlReferenceKind.SerializedOrInlineCarrier,null),
        new("created_at_utc","text",0,ProfileLogicalSqlReferenceKind.None,null),
        new("updated_at_utc","text",0,ProfileLogicalSqlReferenceKind.None,null),
        new("deleted_at_utc","text",0,ProfileLogicalSqlReferenceKind.None,null),
        new("creation_operation_id","text",0,ProfileLogicalSqlReferenceKind.None,null),
        new("creation_fingerprint","text",0,ProfileLogicalSqlReferenceKind.None,null)
    ]);
    public static IReadOnlyList<ProfileLogicalSqlColumn> LinkColumns { get; } = Array.AsReadOnly<ProfileLogicalSqlColumn>([
        new("id","text",1,ProfileLogicalSqlReferenceKind.None,null),
        new("entry_id","text",0,ProfileLogicalSqlReferenceKind.ForeignRow,"journal_entries"),
        new("kind","integer",0,ProfileLogicalSqlReferenceKind.None,null),
        new("civil_date","text",0,ProfileLogicalSqlReferenceKind.None,null),
        new("source_database_epoch","text",0,ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute,null),
        new("source_id","text",0,ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute,null),
        new("source_incarnation","text",0,ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute,null),
        new("source_account_id","text",0,ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute,null),
        new("source_account_incarnation","text",0,ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute,null)
    ]);
}
