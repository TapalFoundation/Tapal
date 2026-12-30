// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
namespace Tapal.Data.Store.Sqlite;

public static partial class SqliteSchema
{
    // Append-only original history. No credentials, provider session or decryption keys.
    public const string LocalPeerChatMigrationId = "0100_local_peer_chat_history";
    public const string LocalPeerChatMigrationSql = """
        CREATE TABLE peer_chat_store_identity (
            id INTEGER NOT NULL PRIMARY KEY CHECK(typeof(id)='integer' AND id=1),
            namespace TEXT NOT NULL COLLATE BINARY CHECK(typeof(namespace)='text' AND length(namespace)=32 AND namespace NOT GLOB '*[^0-9a-f]*' AND namespace<>'00000000000000000000000000000000'),
            revision INTEGER NOT NULL CHECK(typeof(revision)='integer' AND revision>=0 AND revision<9223372036854775807)
        ) WITHOUT ROWID;
        INSERT INTO peer_chat_store_identity(id,namespace,revision) VALUES(1,lower(hex(randomblob(16))),0);
        CREATE TABLE peer_chat_accounts (
            id TEXT NOT NULL COLLATE BINARY PRIMARY KEY CHECK(typeof(id)='text' AND length(id)=32 AND id NOT GLOB '*[^0-9a-f]*'),
            incarnation TEXT NOT NULL COLLATE BINARY CHECK(typeof(incarnation)='text' AND length(incarnation)=32 AND incarnation NOT GLOB '*[^0-9a-f]*'),
            revision INTEGER NOT NULL CHECK(typeof(revision)='integer' AND revision>=0 AND revision<9223372036854775807),
            protocol_id TEXT NOT NULL COLLATE BINARY CHECK(typeof(protocol_id)='text' AND protocol_id='matrix'),
            endpoint TEXT NOT NULL COLLATE BINARY CHECK(typeof(endpoint)='text' AND length(CAST(endpoint AS BLOB)) BETWEEN 1 AND 4000 AND instr(endpoint,char(0))=0),
            user_id TEXT NOT NULL COLLATE BINARY CHECK(typeof(user_id)='text' AND length(CAST(user_id AS BLOB)) BETWEEN 1 AND 4000 AND instr(user_id,char(0))=0),
            device_id TEXT NOT NULL COLLATE BINARY CHECK(typeof(device_id)='text' AND length(CAST(device_id AS BLOB)) BETWEEN 1 AND 4000 AND instr(device_id,char(0))=0),
            display_name TEXT NOT NULL CHECK(typeof(display_name)='text' AND length(CAST(display_name AS BLOB))<=2048 AND instr(display_name,char(0))=0),
            sync_cursor TEXT CHECK(sync_cursor IS NULL OR (typeof(sync_cursor)='text' AND length(CAST(sync_cursor AS BLOB)) BETWEEN 1 AND 16384 AND instr(sync_cursor,char(0))=0)),
            created_at_utc TEXT NOT NULL CHECK(typeof(created_at_utc)='text' AND length(created_at_utc)=33),
            updated_at_utc TEXT NOT NULL CHECK(typeof(updated_at_utc)='text' AND length(updated_at_utc)=33),
            removed_at_utc TEXT CHECK(removed_at_utc IS NULL OR (typeof(removed_at_utc)='text' AND length(removed_at_utc)=33)),
            creation_operation_id TEXT NOT NULL COLLATE BINARY UNIQUE CHECK(typeof(creation_operation_id)='text' AND length(creation_operation_id)=32 AND creation_operation_id NOT GLOB '*[^0-9a-f]*'),
            creation_fingerprint TEXT NOT NULL COLLATE BINARY CHECK(typeof(creation_fingerprint)='text' AND length(creation_fingerprint)=64 AND creation_fingerprint NOT GLOB '*[^0-9a-f]*'),
            last_batch_operation_id TEXT COLLATE BINARY CHECK(last_batch_operation_id IS NULL OR (typeof(last_batch_operation_id)='text' AND length(last_batch_operation_id)=32 AND last_batch_operation_id NOT GLOB '*[^0-9a-f]*')),
            last_batch_fingerprint TEXT COLLATE BINARY CHECK(last_batch_fingerprint IS NULL OR (typeof(last_batch_fingerprint)='text' AND length(last_batch_fingerprint)=64 AND last_batch_fingerprint NOT GLOB '*[^0-9a-f]*')),
            CHECK((last_batch_operation_id IS NULL)=(last_batch_fingerprint IS NULL))
        ) WITHOUT ROWID;
        CREATE UNIQUE INDEX ix_peer_chat_accounts_active_provider ON peer_chat_accounts(protocol_id,endpoint,user_id,device_id) WHERE removed_at_utc IS NULL;
        CREATE TABLE peer_chat_conversations (
            id TEXT NOT NULL COLLATE BINARY PRIMARY KEY CHECK(typeof(id)='text' AND length(id)=32 AND id NOT GLOB '*[^0-9a-f]*'),
            account_id TEXT NOT NULL COLLATE BINARY REFERENCES peer_chat_accounts(id) ON DELETE RESTRICT,
            incarnation TEXT NOT NULL COLLATE BINARY CHECK(typeof(incarnation)='text' AND length(incarnation)=32 AND incarnation NOT GLOB '*[^0-9a-f]*'),
            revision INTEGER NOT NULL CHECK(typeof(revision)='integer' AND revision>=0 AND revision<9223372036854775807),
            provider_conversation_id TEXT NOT NULL COLLATE BINARY CHECK(typeof(provider_conversation_id)='text' AND length(CAST(provider_conversation_id AS BLOB)) BETWEEN 1 AND 4000 AND instr(provider_conversation_id,char(0))=0),
            title TEXT NOT NULL CHECK(typeof(title)='text' AND length(CAST(title AS BLOB))<=2048 AND instr(title,char(0))=0),
            encryption_state INTEGER NOT NULL CHECK(typeof(encryption_state)='integer' AND encryption_state IN(0,1,2)),
            history_coverage INTEGER NOT NULL CHECK(typeof(history_coverage)='integer' AND history_coverage IN(0,1)),
            updated_at_utc TEXT NOT NULL CHECK(typeof(updated_at_utc)='text' AND length(updated_at_utc)=33),
            removed_at_utc TEXT CHECK(removed_at_utc IS NULL OR (typeof(removed_at_utc)='text' AND length(removed_at_utc)=33))
        ) WITHOUT ROWID;
        CREATE UNIQUE INDEX ix_peer_chat_conversations_active_provider ON peer_chat_conversations(account_id,provider_conversation_id) WHERE removed_at_utc IS NULL;
        CREATE TABLE peer_chat_messages (
            id TEXT NOT NULL COLLATE BINARY PRIMARY KEY CHECK(typeof(id)='text' AND length(id)=32 AND id NOT GLOB '*[^0-9a-f]*'),
            conversation_id TEXT NOT NULL COLLATE BINARY REFERENCES peer_chat_conversations(id) ON DELETE RESTRICT,
            incarnation TEXT NOT NULL COLLATE BINARY CHECK(typeof(incarnation)='text' AND length(incarnation)=32 AND incarnation NOT GLOB '*[^0-9a-f]*'),
            revision INTEGER NOT NULL CHECK(typeof(revision)='integer' AND revision>=0 AND revision<9223372036854775807),
            provider_event_id TEXT NOT NULL COLLATE BINARY CHECK(typeof(provider_event_id)='text' AND length(CAST(provider_event_id AS BLOB)) BETWEEN 1 AND 4000 AND instr(provider_event_id,char(0))=0),
            sender_id TEXT NOT NULL COLLATE BINARY CHECK(typeof(sender_id)='text' AND length(CAST(sender_id AS BLOB)) BETWEEN 1 AND 4000 AND instr(sender_id,char(0))=0),
            sent_at_utc TEXT NOT NULL CHECK(typeof(sent_at_utc)='text' AND length(sent_at_utc)=33),
            content_kind INTEGER NOT NULL CHECK(typeof(content_kind)='integer' AND content_kind IN(0,1,2,3)),
            content TEXT NOT NULL CHECK(typeof(content)='text' AND length(CAST(content AS BLOB))<=262144 AND instr(content,char(0))=0),
            observed_at_utc TEXT NOT NULL CHECK(typeof(observed_at_utc)='text' AND length(observed_at_utc)=33),
            removed_at_utc TEXT CHECK(removed_at_utc IS NULL OR (typeof(removed_at_utc)='text' AND length(removed_at_utc)=33)),
            CHECK(content_kind NOT IN(2,3) OR content='')
        ) WITHOUT ROWID;
        CREATE UNIQUE INDEX ix_peer_chat_messages_active_provider ON peer_chat_messages(conversation_id,provider_event_id) WHERE removed_at_utc IS NULL;
        CREATE INDEX ix_peer_chat_messages_history ON peer_chat_messages(conversation_id,sent_at_utc,id);
        """;
}
