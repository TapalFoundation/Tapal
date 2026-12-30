// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
namespace Tapal.Core.Contracts;

/// <summary>Exact persisted Chat100 shape. Exported history never authenticates,
/// reconnects, restores provider sessions or revives original live references.</summary>
public static class LocalPeerChatStorageFormat
{
    public const int MinimumCatalog = 100;
    public const string MigrationFingerprint = "db3f8298939edc6f963b24d88ad21164acb51edc65c76214a1e38f7dc4fa792d";
    public const string StoreIdentityTableFingerprint = "b1f8d335326e198341554c8856562732402a4b23f7ed762fb07397ef2e3aef36";
    public static IReadOnlyList<ProfileLogicalSqlColumn> StoreIdentityColumns { get; } = Array.AsReadOnly<ProfileLogicalSqlColumn>([
        new("id","integer",1,ProfileLogicalSqlReferenceKind.None,null),
        new("namespace","text",0,ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute,null),
        new("revision","integer",0,ProfileLogicalSqlReferenceKind.None,null),
    ]);
    public const string AccountTableFingerprint = "6f309461920e97d3cdac27f945f46b992a1457e760bba7382428f7f93f69a87b";
    public static IReadOnlyList<ProfileLogicalSqlColumn> AccountColumns { get; } = Array.AsReadOnly<ProfileLogicalSqlColumn>([
        new("id","text",1,ProfileLogicalSqlReferenceKind.None,null),
        new("incarnation","text",0,ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute,null),
        new("revision","integer",0,ProfileLogicalSqlReferenceKind.None,null),
        new("protocol_id","text",0,ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute,null),
        new("endpoint","text",0,ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute,null),
        new("user_id","text",0,ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute,null),
        new("device_id","text",0,ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute,null),
        new("display_name","text",0,ProfileLogicalSqlReferenceKind.SerializedOrInlineCarrier,null),
        new("sync_cursor","text",0,ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute,null),
        new("created_at_utc","text",0,ProfileLogicalSqlReferenceKind.None,null),
        new("updated_at_utc","text",0,ProfileLogicalSqlReferenceKind.None,null),
        new("removed_at_utc","text",0,ProfileLogicalSqlReferenceKind.None,null),
        new("creation_operation_id","text",0,ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute,null),
        new("creation_fingerprint","text",0,ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute,null),
        new("last_batch_operation_id","text",0,ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute,null),
        new("last_batch_fingerprint","text",0,ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute,null),
    ]);
    public const string ConversationTableFingerprint = "9d00c0bf8ace326f065eeb5cb44ad449d0e91973c1ce0867f4081be51b267432";
    public static IReadOnlyList<ProfileLogicalSqlColumn> ConversationColumns { get; } = Array.AsReadOnly<ProfileLogicalSqlColumn>([
        new("id","text",1,ProfileLogicalSqlReferenceKind.None,null),
        new("account_id","text",0,ProfileLogicalSqlReferenceKind.ForeignRow,"peer_chat_accounts"),
        new("incarnation","text",0,ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute,null),
        new("revision","integer",0,ProfileLogicalSqlReferenceKind.None,null),
        new("provider_conversation_id","text",0,ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute,null),
        new("title","text",0,ProfileLogicalSqlReferenceKind.SerializedOrInlineCarrier,null),
        new("encryption_state","integer",0,ProfileLogicalSqlReferenceKind.None,null),
        new("history_coverage","integer",0,ProfileLogicalSqlReferenceKind.None,null),
        new("updated_at_utc","text",0,ProfileLogicalSqlReferenceKind.None,null),
        new("removed_at_utc","text",0,ProfileLogicalSqlReferenceKind.None,null),
    ]);
    public const string MessageTableFingerprint = "b2e0f0aa262b1dbcc89e53c80bccd84a1340143bfcc3c368a215fdde8d04671a";
    public static IReadOnlyList<ProfileLogicalSqlColumn> MessageColumns { get; } = Array.AsReadOnly<ProfileLogicalSqlColumn>([
        new("id","text",1,ProfileLogicalSqlReferenceKind.None,null),
        new("conversation_id","text",0,ProfileLogicalSqlReferenceKind.ForeignRow,"peer_chat_conversations"),
        new("incarnation","text",0,ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute,null),
        new("revision","integer",0,ProfileLogicalSqlReferenceKind.None,null),
        new("provider_event_id","text",0,ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute,null),
        new("sender_id","text",0,ProfileLogicalSqlReferenceKind.InertPathOrProviderRoute,null),
        new("sent_at_utc","text",0,ProfileLogicalSqlReferenceKind.None,null),
        new("content_kind","integer",0,ProfileLogicalSqlReferenceKind.None,null),
        new("content","text",0,ProfileLogicalSqlReferenceKind.SerializedOrInlineCarrier,null),
        new("observed_at_utc","text",0,ProfileLogicalSqlReferenceKind.None,null),
        new("removed_at_utc","text",0,ProfileLogicalSqlReferenceKind.None,null),
    ]);
}
