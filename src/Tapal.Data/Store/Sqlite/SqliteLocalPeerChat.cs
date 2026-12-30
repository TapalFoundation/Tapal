// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text.Json;
using Innvt.Framework.Chat.Abstractions;
using Microsoft.Data.Sqlite;
using Tapal.Core.Contracts;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore : IPeerChatHistoryStore
{
    private sealed record PeerAccountRow(PeerChatAccountSnapshot Snapshot, string CreationOperation,
        string CreationFingerprint, string? LastBatchOperation, string? LastBatchFingerprint);

    public Task<PeerChatStoreVersion> ReadPeerChatStoreVersionAsync(CancellationToken cancellationToken) =>
        RunPeerChatTransactionAsync(false, ReadPeerStoreAsync, cancellationToken);

    public Task<IReadOnlyList<PeerChatAccountSnapshot>> ReadPeerChatAccountsAsync(CancellationToken cancellationToken) =>
        RunPeerChatTransactionAsync(false, async (connection, transaction, epoch, token) =>
        {
            var store = await ReadPeerStoreAsync(connection, transaction, epoch, token).ConfigureAwait(false);
            await PreflightPeerTableAsync(connection, transaction, "peer_chat_accounts", "1", [], token).ConfigureAwait(false);
            var count = await ScalarAsync<long>(connection,
                "SELECT count(*) FROM peer_chat_accounts WHERE removed_at_utc IS NULL;", token, transaction).ConfigureAwait(false);
            if (count > LocalPeerChatInput.MaximumAccounts)
                throw new InvalidDataException("The original peer account list exceeds its admitted bound.");
            var rows = await ReadPeerRowsAsync(connection, transaction,
                "SELECT " + PeerAccountProjection + " FROM peer_chat_accounts WHERE removed_at_utc IS NULL ORDER BY id COLLATE BINARY LIMIT $limit;",
                reader => ReadPeerAccount(reader, store).Snapshot, LocalPeerChatInput.MaximumAccounts, token,
                ("$limit", LocalPeerChatInput.MaximumAccounts + 1)).ConfigureAwait(false);
            if (rows.Count != count) throw new InvalidDataException("The peer account read is incomplete in its own snapshot.");
            return (IReadOnlyList<PeerChatAccountSnapshot>)Array.AsReadOnly(rows.ToArray());
        }, cancellationToken);

    public Task<PeerChatMutationResult> RecordPeerChatAccountAsync(PeerChatStoreVersion expected,
        string creationOperationId, PeerChatAccountDraft provider, CancellationToken cancellationToken)
    {
        var original = LocalPeerChatInput.Capture(expected); LocalPeerChatInput.Hex(creationOperationId);
        var captured = LocalPeerChatInput.Capture(provider); var fingerprint = PeerFingerprint(captured);
        return RunPeerChatTransactionAsync(true, async (connection, transaction, epoch, token) =>
        {
            var store = await ReadPeerStoreAsync(connection, transaction, epoch, token).ConfigureAwait(false);
            if (!SamePeerStoreLifetime(original, store)) return PeerChanged(store);
            await PreflightPeerTableAsync(connection, transaction, "peer_chat_accounts", "1", [], token).ConfigureAwait(false);
            var replay = await ReadPeerAccountByAsync(connection, transaction, store,
                "creation_operation_id=$key COLLATE BINARY", creationOperationId, token).ConfigureAwait(false);
            if (replay is not null)
                return replay.CreationFingerprint == fingerprint && replay.Snapshot.RemovedAtUtc is null
                    ? new(PeerChatMutationDisposition.Acknowledged, store, replay.Snapshot)
                    : new(PeerChatMutationDisposition.CreationConflict, store);
            if (original.Revision != store.Revision) return PeerChanged(store);
            var active = await ScalarAsync<long>(connection,
                "SELECT count(*) FROM peer_chat_accounts WHERE removed_at_utc IS NULL;", token, transaction).ConfigureAwait(false);
            if (active >= LocalPeerChatInput.MaximumAccounts)
                throw new InvalidOperationException("Remove an original peer account before adding another.");
            var duplicate = await ScalarAsync<long>(connection, """
                SELECT count(*) FROM peer_chat_accounts WHERE removed_at_utc IS NULL AND
                    protocol_id=$protocol COLLATE BINARY AND endpoint=$endpoint COLLATE BINARY AND
                    user_id=$user COLLATE BINARY AND device_id=$device COLLATE BINARY;
                """, token, transaction, ("$protocol", captured.ProtocolId), ("$endpoint", captured.Endpoint),
                ("$user", captured.UserId), ("$device", captured.DeviceId)).ConfigureAwait(false);
            if (duplicate != 0) return new(PeerChatMutationDisposition.CreationConflict, store);
            var id = NewPeerIdentity(); var incarnation = NewPeerIdentity(); var now = FormatInstant(DateTimeOffset.UtcNow);
            await PeerWriteAsync(connection, transaction, """
                INSERT INTO peer_chat_accounts(id,incarnation,revision,protocol_id,endpoint,user_id,device_id,display_name,
                    created_at_utc,updated_at_utc,creation_operation_id,creation_fingerprint)
                VALUES($id,$incarnation,0,$protocol,$endpoint,$user,$device,$name,$now,$now,$operation,$fingerprint);
                """, token, ("$id", id), ("$incarnation", incarnation), ("$protocol", captured.ProtocolId),
                ("$endpoint", captured.Endpoint), ("$user", captured.UserId), ("$device", captured.DeviceId),
                ("$name", captured.DisplayName), ("$now", now), ("$operation", creationOperationId), ("$fingerprint", fingerprint)).ConfigureAwait(false);
            store = await AdvancePeerStoreAsync(connection, transaction, store, token).ConfigureAwait(false);
            var account = await ReadPeerAccountByAsync(connection, transaction, store, "id=$key COLLATE BINARY", id, token).ConfigureAwait(false)
                ?? throw new InvalidDataException("The created peer account is unavailable in its own transaction.");
            return new(PeerChatMutationDisposition.Acknowledged, store, account.Snapshot);
        }, cancellationToken);
    }

    public Task<PeerChatMutationResult> ApplyPeerChatBatchAsync(PeerChatAccountVersion expected,
        PeerChatIncomingBatch batch, CancellationToken cancellationToken)
    {
        var original = LocalPeerChatInput.Capture(expected); var captured = LocalPeerChatInput.Capture(batch);
        var fingerprint = PeerFingerprint(captured);
        return RunPeerChatTransactionAsync(true, async (connection, transaction, epoch, token) =>
        {
            var store = await ReadPeerStoreAsync(connection, transaction, epoch, token).ConfigureAwait(false);
            var row = await ReadCurrentPeerAccountAsync(connection, transaction, store, original.Source, token).ConfigureAwait(false);
            if (row is null || row.Snapshot.RemovedAtUtc is not null) return PeerChanged(store);
            if (row.LastBatchOperation == captured.OperationId)
                return row.LastBatchFingerprint == fingerprint
                    ? new(PeerChatMutationDisposition.Acknowledged, store, row.Snapshot)
                    : new(PeerChatMutationDisposition.CreationConflict, store);
            if (row.Snapshot.Version.Revision != original.Revision || row.Snapshot.SyncCursor != captured.ExpectedCursor)
                return PeerChanged(store);
            var now = FormatInstant(DateTimeOffset.UtcNow);
            // Every observed room/event and the cursor share this one original transaction.
            // Any conflict or failed byte/type admission faults the whole batch; no prefix advances.
            foreach (var room in captured.Conversations)
                await RecordPeerConversationAsync(connection, transaction, row.Snapshot.Version.Source, room, now, token).ConfigureAwait(false);
            await PeerWriteAsync(connection, transaction, """
                UPDATE peer_chat_accounts SET revision=revision+1,sync_cursor=$cursor,updated_at_utc=$now,
                    last_batch_operation_id=$operation,last_batch_fingerprint=$fingerprint
                WHERE id=$id COLLATE BINARY AND incarnation=$incarnation COLLATE BINARY AND revision=$revision AND removed_at_utc IS NULL;
                """, token, ("$cursor", captured.NextCursor), ("$now", now), ("$operation", captured.OperationId),
                ("$fingerprint", fingerprint), ("$id", original.Source.AccountId), ("$incarnation", original.Source.Incarnation),
                ("$revision", original.Revision)).ConfigureAwait(false);
            store = await AdvancePeerStoreAsync(connection, transaction, store, token).ConfigureAwait(false);
            var acknowledged = await ReadCurrentPeerAccountAsync(connection, transaction, store, original.Source, token).ConfigureAwait(false)
                ?? throw new InvalidDataException("The changed peer account is unavailable in its own transaction.");
            return new(PeerChatMutationDisposition.Acknowledged, store, acknowledged.Snapshot);
        }, cancellationToken);
    }

    public Task<PeerChatHistoryPage<PeerChatConversationSnapshot>> ReadPeerChatConversationsAsync(PeerChatAccountReference account,
        PeerChatHistoryPageRequest page, CancellationToken cancellationToken)
    {
        var source = LocalPeerChatInput.Capture(account); var window = LocalPeerChatInput.Capture(page);
        return RunPeerChatTransactionAsync(false, async (connection, transaction, epoch, token) =>
        {
            var store = await ReadPeerStoreAsync(connection, transaction, epoch, token).ConfigureAwait(false);
            var original = await ReadCurrentPeerAccountAsync(connection, transaction, store, source, token).ConfigureAwait(false);
            if (original is null || original.Snapshot.RemovedAtUtc is not null)
                return EmptyPeerPage<PeerChatConversationSnapshot>(original is null ? PeerChatSourceDisposition.OriginalUnavailable : PeerChatSourceDisposition.Removed, window);
            var values = new (string Name, object? Value)[] { ("$parent", source.AccountId) };
            await PreflightPeerTableAsync(connection, transaction, "peer_chat_conversations", "account_id=$parent COLLATE BINARY", values, token).ConfigureAwait(false);
            var total = await ScalarAsync<long>(connection, "SELECT count(*) FROM peer_chat_conversations WHERE account_id=$parent COLLATE BINARY AND removed_at_utc IS NULL;", token, transaction, values).ConfigureAwait(false);
            var rows = await ReadPeerRowsAsync(connection, transaction, "SELECT " + PeerConversationProjection + """
                 FROM peer_chat_conversations WHERE account_id=$parent COLLATE BINARY AND removed_at_utc IS NULL
                 ORDER BY updated_at_utc DESC,id COLLATE BINARY LIMIT $limit OFFSET $offset;
                """, reader => ReadPeerConversation(reader, source), window.Limit, token,
                ("$parent", source.AccountId), ("$limit", window.Limit), ("$offset", window.Offset)).ConfigureAwait(false);
            return PeerPage(rows, window, total);
        }, cancellationToken);
    }

    public Task<PeerChatHistoryPage<PeerChatMessageSnapshot>> ReadPeerChatMessagesAsync(PeerChatConversationReference conversation,
        PeerChatHistoryPageRequest page, CancellationToken cancellationToken)
    {
        var source = LocalPeerChatInput.Capture(conversation); var window = LocalPeerChatInput.Capture(page);
        return RunPeerChatTransactionAsync(false, async (connection, transaction, epoch, token) =>
        {
            var store = await ReadPeerStoreAsync(connection, transaction, epoch, token).ConfigureAwait(false);
            var original = await ObservePeerConversationAsync(connection, transaction, store, source, token).ConfigureAwait(false);
            if (original.Disposition != PeerChatSourceDisposition.Available)
                return EmptyPeerPage<PeerChatMessageSnapshot>(original.Disposition, window);
            var values = new (string Name, object? Value)[] { ("$parent", source.ConversationId) };
            await PreflightPeerTableAsync(connection, transaction, "peer_chat_messages", "conversation_id=$parent COLLATE BINARY", values, token).ConfigureAwait(false);
            var total = await ScalarAsync<long>(connection, "SELECT count(*) FROM peer_chat_messages WHERE conversation_id=$parent COLLATE BINARY AND removed_at_utc IS NULL;", token, transaction, values).ConfigureAwait(false);
            var rows = await ReadPeerRowsAsync(connection, transaction, "SELECT " + PeerMessageProjection + """
                 FROM peer_chat_messages WHERE conversation_id=$parent COLLATE BINARY AND removed_at_utc IS NULL
                 ORDER BY sent_at_utc DESC,id COLLATE BINARY LIMIT $limit OFFSET $offset;
                """, reader => ReadPeerMessage(reader, source), window.Limit, token,
                ("$parent", source.ConversationId), ("$limit", window.Limit), ("$offset", window.Offset)).ConfigureAwait(false);
            return PeerPage(rows, window, total);
        }, cancellationToken);
    }

    public Task<PeerChatConversationObservation> ObservePeerChatConversationAsync(PeerChatConversationReference source,
        CancellationToken cancellationToken)
    {
        var captured = LocalPeerChatInput.Capture(source);
        return RunPeerChatTransactionAsync(false, async (connection, transaction, epoch, token) =>
            await ObservePeerConversationAsync(connection, transaction,
                await ReadPeerStoreAsync(connection, transaction, epoch, token).ConfigureAwait(false), captured, token).ConfigureAwait(false), cancellationToken);
    }

    public Task<PeerChatMessageObservation> ObservePeerChatMessageAsync(PeerChatMessageReference source,
        CancellationToken cancellationToken)
    {
        var captured = LocalPeerChatInput.Capture(source);
        return RunPeerChatTransactionAsync(false, async (connection, transaction, epoch, token) =>
            await ObservePeerMessageAsync(connection, transaction,
                await ReadPeerStoreAsync(connection, transaction, epoch, token).ConfigureAwait(false), captured, token).ConfigureAwait(false), cancellationToken);
    }

    public Task<PeerChatMutationResult> ForgetPeerChatAccountAsync(PeerChatAccountVersion expected, CancellationToken cancellationToken)
    {
        var original = LocalPeerChatInput.Capture(expected);
        return RunPeerChatTransactionAsync(true, async (connection, transaction, epoch, token) =>
        {
            var store = await ReadPeerStoreAsync(connection, transaction, epoch, token).ConfigureAwait(false);
            var row = await ReadCurrentPeerAccountAsync(connection, transaction, store, original.Source, token).ConfigureAwait(false);
            if (row is null || row.Snapshot.RemovedAtUtc is not null || row.Snapshot.Version != original) return PeerChanged(store);
            var now = FormatInstant(DateTimeOffset.UtcNow);
            await ClearPeerDescendantsAsync(connection, transaction, original.Source.AccountId, null, now, token, advanceAccount: false).ConfigureAwait(false);
            await PeerWriteAsync(connection, transaction, """
                UPDATE peer_chat_accounts SET revision=revision+1,display_name='',sync_cursor=NULL,removed_at_utc=$now,
                    updated_at_utc=$now,last_batch_operation_id=NULL,last_batch_fingerprint=NULL
                WHERE id=$id COLLATE BINARY AND incarnation=$incarnation COLLATE BINARY AND revision=$revision;
                """, token, ("$now", now), ("$id", original.Source.AccountId), ("$incarnation", original.Source.Incarnation),
                ("$revision", original.Revision)).ConfigureAwait(false);
            store = await AdvancePeerStoreAsync(connection, transaction, store, token).ConfigureAwait(false);
            return new(PeerChatMutationDisposition.Acknowledged, store,
                (await ReadCurrentPeerAccountAsync(connection, transaction, store, original.Source, token).ConfigureAwait(false))!.Snapshot);
        }, cancellationToken);
    }

    public Task<PeerChatMutationResult> ForgetPeerChatConversationAsync(PeerChatConversationVersion expected, CancellationToken cancellationToken)
    {
        var original = LocalPeerChatInput.Capture(expected);
        return RunPeerChatTransactionAsync(true, async (connection, transaction, epoch, token) =>
        {
            var store = await ReadPeerStoreAsync(connection, transaction, epoch, token).ConfigureAwait(false);
            var row = await ObservePeerConversationAsync(connection, transaction, store, original.Source, token).ConfigureAwait(false);
            if (row.Disposition != PeerChatSourceDisposition.Available || row.Original!.Version != original) return PeerChanged(store);
            var now = FormatInstant(DateTimeOffset.UtcNow);
            await ClearPeerDescendantsAsync(connection, transaction, original.Source.Account.AccountId,
                original.Source.ConversationId, now, token).ConfigureAwait(false);
            return new(PeerChatMutationDisposition.Acknowledged,
                await AdvancePeerStoreAsync(connection, transaction, store, token).ConfigureAwait(false));
        }, cancellationToken);
    }

    public Task<PeerChatMutationResult> ForgetPeerChatMessageAsync(PeerChatMessageVersion expected, CancellationToken cancellationToken)
    {
        var original = LocalPeerChatInput.Capture(expected);
        return RunPeerChatTransactionAsync(true, async (connection, transaction, epoch, token) =>
        {
            var store = await ReadPeerStoreAsync(connection, transaction, epoch, token).ConfigureAwait(false);
            var row = await ObservePeerMessageAsync(connection, transaction, store, original.Source, token).ConfigureAwait(false);
            if (row.Disposition != PeerChatSourceDisposition.Available || row.Original!.Version != original) return PeerChanged(store);
            var now = FormatInstant(DateTimeOffset.UtcNow);
            await PeerWriteAsync(connection, transaction, """
                UPDATE peer_chat_messages SET revision=revision+1,content='',removed_at_utc=$now,observed_at_utc=$now
                WHERE id=$id COLLATE BINARY AND incarnation=$incarnation COLLATE BINARY AND revision=$revision;
                """, token, ("$now", now), ("$id", original.Source.MessageId), ("$incarnation", original.Source.Incarnation),
                ("$revision", original.Revision)).ConfigureAwait(false);
            await AdvancePeerAccountRevisionAsync(connection, transaction, original.Source.Conversation.Account.AccountId, now, token).ConfigureAwait(false);
            return new(PeerChatMutationDisposition.Acknowledged,
                await AdvancePeerStoreAsync(connection, transaction, store, token).ConfigureAwait(false));
        }, cancellationToken);
    }

    public Task<PeerChatMutationResult> ResetPeerChatHistoryAsync(PeerChatStoreVersion expected, CancellationToken cancellationToken)
    {
        var original = LocalPeerChatInput.Capture(expected);
        return RunPeerChatTransactionAsync(true, async (connection, transaction, epoch, token) =>
        {
            var store = await ReadPeerStoreAsync(connection, transaction, epoch, token).ConfigureAwait(false);
            if (original != store) return PeerChanged(store);
            // Explicit original-store reset. Rotation invalidates every old local claim.
            await ExecuteNonQueryAsync(connection, "DELETE FROM peer_chat_messages;", token, transaction).ConfigureAwait(false);
            await ExecuteNonQueryAsync(connection, "DELETE FROM peer_chat_conversations;", token, transaction).ConfigureAwait(false);
            await ExecuteNonQueryAsync(connection, "DELETE FROM peer_chat_accounts;", token, transaction).ConfigureAwait(false);
            await PeerWriteAsync(connection, transaction, "UPDATE peer_chat_store_identity SET namespace=$namespace,revision=0 WHERE id=1;",
                token, ("$namespace", NewPeerIdentity())).ConfigureAwait(false);
            return new(PeerChatMutationDisposition.Acknowledged,
                await ReadPeerStoreAsync(connection, transaction, epoch, token).ConfigureAwait(false));
        }, cancellationToken);
    }

    private Task<T> RunPeerChatTransactionAsync<T>(bool write,
        Func<SqliteConnection, SqliteTransaction, string, CancellationToken, Task<T>> body, CancellationToken token) =>
        RunLocalProfileTransactionAsync(write, body, token, null,
            static (result, failures) => result is PeerChatMutationResult { Disposition: PeerChatMutationDisposition.Acknowledged } acknowledged
                ? new PeerChatAcknowledgedCleanupException(acknowledged, new AggregateException(failures)) : null,
            static failure => new PeerChatCommitUncertainException(failure),
            "The original profile identity is unavailable for peer history.");

    private static bool SamePeerStoreLifetime(PeerChatStoreVersion left, PeerChatStoreVersion right) =>
        left.OriginalStoreEpoch == right.OriginalStoreEpoch && left.StoreNamespace == right.StoreNamespace;
    private static bool SamePeerAccountLifetime(PeerChatAccountReference source, PeerChatStoreVersion store) =>
        source.OriginalStoreEpoch == store.OriginalStoreEpoch && source.StoreNamespace == store.StoreNamespace;
    private static PeerChatMutationResult PeerChanged(PeerChatStoreVersion store) => new(PeerChatMutationDisposition.OriginalChanged, store);
    private static string NewPeerIdentity() => Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture);
    private static string PeerFingerprint<T>(T value) => Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));
    private static PeerChatHistoryPage<T> EmptyPeerPage<T>(PeerChatSourceDisposition disposition, PeerChatHistoryPageRequest page) =>
        new(disposition, Array.Empty<T>(), page.Offset, page.Limit, 0, false);
    private static PeerChatHistoryPage<T> PeerPage<T>(List<T> rows, PeerChatHistoryPageRequest page, long total)
    {
        if (total < 0 || rows.Count != Math.Min((long)page.Limit, Math.Max(total - page.Offset, 0)))
            throw new InvalidDataException("The original peer history page is incomplete in its own snapshot.");
        return new(PeerChatSourceDisposition.Available, Array.AsReadOnly(rows.ToArray()), page.Offset, page.Limit,
            total, (long)page.Offset + rows.Count < total);
    }

    private static Task PeerWriteAsync(SqliteConnection connection, SqliteTransaction transaction, string sql,
        CancellationToken token, params (string Name, object? Value)[] values) =>
        WriteLocalProfileRowAsync(connection, transaction, sql,
            "The peer history change did not affect its one original row.", token, values);

    private static async Task<PeerChatStoreVersion> ReadPeerStoreAsync(SqliteConnection connection,
        SqliteTransaction transaction, string epoch, CancellationToken token)
    {
        var rows = await ReadPeerRowsAsync(connection, transaction, """
            SELECT id,typeof(id),namespace,typeof(namespace),length(CAST(namespace AS BLOB)),revision,typeof(revision)
            FROM peer_chat_store_identity LIMIT 2;
            """, reader =>
        {
            if (reader.GetString(1) != "integer" || reader.GetInt64(0) != 1)
                throw new InvalidDataException("The original peer history namespace is invalid.");
            var source = new PeerChatStoreVersion(epoch, LocalProfileStoredText(reader, 2, 32), PeerRevision(reader, 5));
            return LocalPeerChatInput.Capture(source);
        }, 1, token).ConfigureAwait(false);
        return rows.Count == 1 ? rows[0] : throw new InvalidDataException("The original peer history namespace is unavailable.");
    }

    private static async Task<PeerChatStoreVersion> AdvancePeerStoreAsync(SqliteConnection connection,
        SqliteTransaction transaction, PeerChatStoreVersion store, CancellationToken token)
    {
        await PeerWriteAsync(connection, transaction,
            "UPDATE peer_chat_store_identity SET revision=revision+1 WHERE id=1 AND namespace=$namespace COLLATE BINARY AND revision=$revision;",
            token, ("$namespace", store.StoreNamespace), ("$revision", store.Revision)).ConfigureAwait(false);
        return await ReadPeerStoreAsync(connection, transaction, store.OriginalStoreEpoch, token).ConfigureAwait(false);
    }

    private static async Task<PeerAccountRow?> ReadCurrentPeerAccountAsync(SqliteConnection connection,
        SqliteTransaction transaction, PeerChatStoreVersion store, PeerChatAccountReference source, CancellationToken token)
    {
        if (!SamePeerAccountLifetime(source, store)) return null;
        var row = await ReadPeerAccountByAsync(connection, transaction, store,
            "id=$key COLLATE BINARY", source.AccountId, token).ConfigureAwait(false);
        return row is not null && row.Snapshot.Version.Source == source ? row : null;
    }

    private static async Task<PeerAccountRow?> ReadPeerAccountByAsync(SqliteConnection connection,
        SqliteTransaction transaction, PeerChatStoreVersion store, string predicate, string key, CancellationToken token)
    {
        var values = new (string Name, object? Value)[] { ("$key", key) };
        await PreflightPeerTableAsync(connection, transaction, "peer_chat_accounts", predicate, values, token).ConfigureAwait(false);
        var rows = await ReadPeerRowsAsync(connection, transaction,
            "SELECT " + PeerAccountProjection + " FROM peer_chat_accounts WHERE " + predicate + " LIMIT 2;",
            reader => ReadPeerAccount(reader, store), 1, token, values).ConfigureAwait(false);
        return rows.Count == 0 ? null : rows[0];
    }

    private static async Task<PeerChatConversationObservation> ObservePeerConversationAsync(SqliteConnection connection,
        SqliteTransaction transaction, PeerChatStoreVersion store, PeerChatConversationReference source, CancellationToken token)
    {
        var account = await ReadCurrentPeerAccountAsync(connection, transaction, store, source.Account, token).ConfigureAwait(false);
        if (account is null) return new(PeerChatSourceDisposition.OriginalUnavailable, source, null);
        var values = new (string Name, object? Value)[] { ("$key", source.ConversationId), ("$parent", source.Account.AccountId) };
        var predicate = "id=$key COLLATE BINARY AND account_id=$parent COLLATE BINARY";
        await PreflightPeerTableAsync(connection, transaction, "peer_chat_conversations", predicate, values, token).ConfigureAwait(false);
        var rows = await ReadPeerRowsAsync(connection, transaction,
            "SELECT " + PeerConversationProjection + " FROM peer_chat_conversations WHERE " + predicate + " LIMIT 2;",
            reader => ReadPeerConversation(reader, source.Account), 1, token, values).ConfigureAwait(false);
        if (rows.Count == 0 || rows[0].Version.Source != source)
            return new(PeerChatSourceDisposition.OriginalUnavailable, source, null);
        var row = rows[0];
        return new(account.Snapshot.RemovedAtUtc is not null || row.RemovedAtUtc is not null
            ? PeerChatSourceDisposition.Removed : PeerChatSourceDisposition.Available, source, row);
    }

    private static async Task<PeerChatMessageObservation> ObservePeerMessageAsync(SqliteConnection connection,
        SqliteTransaction transaction, PeerChatStoreVersion store, PeerChatMessageReference source, CancellationToken token)
    {
        var conversation = await ObservePeerConversationAsync(connection, transaction, store, source.Conversation, token).ConfigureAwait(false);
        if (conversation.Original is null) return new(PeerChatSourceDisposition.OriginalUnavailable, source, null);
        var values = new (string Name, object? Value)[] { ("$key", source.MessageId), ("$parent", source.Conversation.ConversationId) };
        var predicate = "id=$key COLLATE BINARY AND conversation_id=$parent COLLATE BINARY";
        await PreflightPeerTableAsync(connection, transaction, "peer_chat_messages", predicate, values, token).ConfigureAwait(false);
        var rows = await ReadPeerRowsAsync(connection, transaction,
            "SELECT " + PeerMessageProjection + " FROM peer_chat_messages WHERE " + predicate + " LIMIT 2;",
            reader => ReadPeerMessage(reader, source.Conversation), 1, token, values).ConfigureAwait(false);
        if (rows.Count == 0 || rows[0].Version.Source != source)
            return new(PeerChatSourceDisposition.OriginalUnavailable, source, null);
        var row = rows[0];
        return new(conversation.Disposition == PeerChatSourceDisposition.Removed || row.RemovedAtUtc is not null
            ? PeerChatSourceDisposition.Removed : PeerChatSourceDisposition.Available, source, row);
    }

    private static async Task RecordPeerConversationAsync(SqliteConnection connection, SqliteTransaction transaction,
        PeerChatAccountReference account, PeerChatIncomingConversation incoming, string now, CancellationToken token)
    {
        var values = new (string Name, object? Value)[] { ("$parent", account.AccountId), ("$remote", incoming.ProviderConversationId) };
        const string predicate = "account_id=$parent COLLATE BINARY AND provider_conversation_id=$remote COLLATE BINARY AND removed_at_utc IS NULL";
        await PreflightPeerTableAsync(connection, transaction, "peer_chat_conversations", predicate, values, token).ConfigureAwait(false);
        var rows = await ReadPeerRowsAsync(connection, transaction,
            "SELECT " + PeerConversationProjection + " FROM peer_chat_conversations WHERE " + predicate + " LIMIT 2;",
            reader => ReadPeerConversation(reader, account), 1, token, values).ConfigureAwait(false);
        PeerChatConversationReference source;
        if (rows.Count == 0)
        {
            source = new(account, NewPeerIdentity(), NewPeerIdentity());
            await PeerWriteAsync(connection, transaction, """
                INSERT INTO peer_chat_conversations(id,account_id,incarnation,revision,provider_conversation_id,title,
                    encryption_state,history_coverage,updated_at_utc)
                VALUES($id,$parent,$incarnation,0,$remote,$title,$encrypted,$coverage,$now);
                """, token, ("$id", source.ConversationId), ("$parent", account.AccountId), ("$incarnation", source.Incarnation),
                ("$remote", incoming.ProviderConversationId), ("$title", incoming.Title), ("$encrypted", (int)incoming.Encryption),
                ("$coverage", incoming.IsLimited ? 1 : 0), ("$now", now)).ConfigureAwait(false);
        }
        else
        {
            var old = rows[0]; source = old.Version.Source;
            if (old.Encryption == PeerChatEncryptionState.Required && incoming.Encryption == PeerChatEncryptionState.NotRequired)
                throw new InvalidDataException("An encrypted original conversation cannot silently become plaintext.");
            await PeerWriteAsync(connection, transaction, """
                UPDATE peer_chat_conversations SET revision=revision+1,title=$title,encryption_state=$encrypted,
                    history_coverage=$coverage,updated_at_utc=$now
                WHERE id=$id COLLATE BINARY AND incarnation=$incarnation COLLATE BINARY AND revision=$revision;
                """, token, ("$title", incoming.Title), ("$encrypted", (int)(incoming.Encryption == PeerChatEncryptionState.Unknown ? old.Encryption : incoming.Encryption)),
                ("$coverage", incoming.IsLimited || old.Coverage == PeerChatLocalHistoryCoverage.Limited ? 1 : 0),
                ("$now", now), ("$id", source.ConversationId),
                ("$incarnation", source.Incarnation), ("$revision", old.Version.Revision)).ConfigureAwait(false);
        }
        foreach (var message in incoming.Messages)
            await RecordPeerMessageAsync(connection, transaction, source, message, now, token).ConfigureAwait(false);
    }

    private static async Task RecordPeerMessageAsync(SqliteConnection connection, SqliteTransaction transaction,
        PeerChatConversationReference conversation, PeerChatIncomingMessage incoming, string now, CancellationToken token)
    {
        var values = new (string Name, object? Value)[] { ("$parent", conversation.ConversationId), ("$remote", incoming.ProviderEventId) };
        const string predicate = "conversation_id=$parent COLLATE BINARY AND provider_event_id=$remote COLLATE BINARY AND removed_at_utc IS NULL";
        await PreflightPeerTableAsync(connection, transaction, "peer_chat_messages", predicate, values, token).ConfigureAwait(false);
        var rows = await ReadPeerRowsAsync(connection, transaction,
            "SELECT " + PeerMessageProjection + " FROM peer_chat_messages WHERE " + predicate + " LIMIT 2;",
            reader => ReadPeerMessage(reader, conversation), 1, token, values).ConfigureAwait(false);
        if (rows.Count == 0)
        {
            await PeerWriteAsync(connection, transaction, """
                INSERT INTO peer_chat_messages(id,conversation_id,incarnation,revision,provider_event_id,sender_id,
                    sent_at_utc,content_kind,content,observed_at_utc)
                VALUES($id,$parent,$incarnation,0,$remote,$sender,$sent,$kind,$content,$now);
                """, token, ("$id", NewPeerIdentity()), ("$parent", conversation.ConversationId), ("$incarnation", NewPeerIdentity()),
                ("$remote", incoming.ProviderEventId), ("$sender", incoming.SenderId), ("$sent", FormatInstant(incoming.SentAtUtc)),
                ("$kind", (int)incoming.Kind), ("$content", incoming.Content), ("$now", now)).ConfigureAwait(false);
            return;
        }
        var old = rows[0];
        if (old.SenderId != incoming.SenderId || old.SentAtUtc != incoming.SentAtUtc)
            throw new InvalidDataException("A provider event cannot replace its original sender or timestamp.");
        if (old.Kind == incoming.Kind && old.Content == incoming.Content) return;
        // Redaction is an original observation, not an edit of an existing peer event.
        // Later decryption/edit interpretation needs its genuine provider/crypto owner.
        if (incoming.Kind != PeerChatContentKind.Redacted || incoming.Content.Length != 0)
            throw new InvalidDataException("A provider event cannot silently replace its original content.");
        await PeerWriteAsync(connection, transaction, """
            UPDATE peer_chat_messages SET revision=revision+1,content_kind=3,content='',observed_at_utc=$now
            WHERE id=$id COLLATE BINARY AND incarnation=$incarnation COLLATE BINARY AND revision=$revision;
            """, token, ("$now", now), ("$id", old.Version.Source.MessageId), ("$incarnation", old.Version.Source.Incarnation),
            ("$revision", old.Version.Revision)).ConfigureAwait(false);
    }

    private static async Task ClearPeerDescendantsAsync(SqliteConnection connection, SqliteTransaction transaction,
        string accountId, string? conversationId, string now, CancellationToken token, bool advanceAccount = true)
    {
        var values = new (string Name, object? Value)[] { ("$account", accountId), ("$conversation", conversationId), ("$now", now) };
        // Tombstones preserve identity while removing message bodies from this live store.
        // This does not erase already-created encrypted backups or claim physical media wiping.
        await ExecuteNonQueryAsync(connection, """
            UPDATE peer_chat_messages SET revision=revision+1,content='',removed_at_utc=$now,observed_at_utc=$now
            WHERE removed_at_utc IS NULL AND conversation_id IN
                (SELECT id FROM peer_chat_conversations WHERE account_id=$account COLLATE BINARY AND
                    ($conversation IS NULL OR id=$conversation COLLATE BINARY));
            """, token, transaction, values).ConfigureAwait(false);
        await ExecuteNonQueryAsync(connection, """
            UPDATE peer_chat_conversations SET revision=revision+1,title='',removed_at_utc=$now,updated_at_utc=$now
            WHERE account_id=$account COLLATE BINARY AND removed_at_utc IS NULL AND
                ($conversation IS NULL OR id=$conversation COLLATE BINARY);
            """, token, transaction, values).ConfigureAwait(false);
        if (advanceAccount) await AdvancePeerAccountRevisionAsync(connection, transaction, accountId, now, token).ConfigureAwait(false);
    }

    private static Task AdvancePeerAccountRevisionAsync(SqliteConnection connection, SqliteTransaction transaction,
        string accountId, string now, CancellationToken token) => PeerWriteAsync(connection, transaction,
            "UPDATE peer_chat_accounts SET revision=revision+1,updated_at_utc=$now WHERE id=$id COLLATE BINARY AND removed_at_utc IS NULL;",
            token, ("$id", accountId), ("$now", now));

    private const string PeerAccountProjection = """
        id,typeof(id),length(CAST(id AS BLOB)),incarnation,typeof(incarnation),length(CAST(incarnation AS BLOB)),revision,typeof(revision),
        protocol_id,typeof(protocol_id),length(CAST(protocol_id AS BLOB)),endpoint,typeof(endpoint),length(CAST(endpoint AS BLOB)),
        user_id,typeof(user_id),length(CAST(user_id AS BLOB)),device_id,typeof(device_id),length(CAST(device_id AS BLOB)),
        display_name,typeof(display_name),length(CAST(display_name AS BLOB)),sync_cursor,typeof(sync_cursor),length(CAST(sync_cursor AS BLOB)),
        created_at_utc,typeof(created_at_utc),length(CAST(created_at_utc AS BLOB)),updated_at_utc,typeof(updated_at_utc),length(CAST(updated_at_utc AS BLOB)),
        removed_at_utc,typeof(removed_at_utc),length(CAST(removed_at_utc AS BLOB)),creation_operation_id,typeof(creation_operation_id),length(CAST(creation_operation_id AS BLOB)),
        creation_fingerprint,typeof(creation_fingerprint),length(CAST(creation_fingerprint AS BLOB)),
        last_batch_operation_id,typeof(last_batch_operation_id),length(CAST(last_batch_operation_id AS BLOB)),
        last_batch_fingerprint,typeof(last_batch_fingerprint),length(CAST(last_batch_fingerprint AS BLOB))
        """;
    private const string PeerConversationProjection = """
        id,typeof(id),length(CAST(id AS BLOB)),incarnation,typeof(incarnation),length(CAST(incarnation AS BLOB)),revision,typeof(revision),
        account_id,typeof(account_id),length(CAST(account_id AS BLOB)),provider_conversation_id,typeof(provider_conversation_id),length(CAST(provider_conversation_id AS BLOB)),
        title,typeof(title),length(CAST(title AS BLOB)),encryption_state,typeof(encryption_state),history_coverage,typeof(history_coverage),
        updated_at_utc,typeof(updated_at_utc),length(CAST(updated_at_utc AS BLOB)),removed_at_utc,typeof(removed_at_utc),length(CAST(removed_at_utc AS BLOB))
        """;
    private const string PeerMessageProjection = """
        id,typeof(id),length(CAST(id AS BLOB)),incarnation,typeof(incarnation),length(CAST(incarnation AS BLOB)),revision,typeof(revision),
        conversation_id,typeof(conversation_id),length(CAST(conversation_id AS BLOB)),provider_event_id,typeof(provider_event_id),length(CAST(provider_event_id AS BLOB)),
        sender_id,typeof(sender_id),length(CAST(sender_id AS BLOB)),sent_at_utc,typeof(sent_at_utc),length(CAST(sent_at_utc AS BLOB)),
        content_kind,typeof(content_kind),content,typeof(content),length(CAST(content AS BLOB)),
        observed_at_utc,typeof(observed_at_utc),length(CAST(observed_at_utc AS BLOB)),removed_at_utc,typeof(removed_at_utc),length(CAST(removed_at_utc AS BLOB))
        """;

    private static PeerAccountRow ReadPeerAccount(SqliteDataReader reader, PeerChatStoreVersion store)
    {
        var source = new PeerChatAccountReference(store.OriginalStoreEpoch, store.StoreNamespace,
            LocalProfileStoredText(reader, 0, 32), LocalProfileStoredText(reader, 3, 32));
        _ = LocalPeerChatInput.Capture(source);
        var provider = LocalPeerChatInput.Capture(new PeerChatAccountDraft(LocalProfileStoredText(reader, 8, 32),
            LocalProfileStoredText(reader, 11, 4_000), LocalProfileStoredText(reader, 14, 4_000),
            LocalProfileStoredText(reader, 17, 4_000), LocalProfileStoredText(reader, 20, 2_048, true)));
        var cursor = LocalProfileStoredOptionalText(reader, 23, 16_384);
        if (cursor is not null) LocalPeerChatInput.Text(cursor, LocalPeerChatInput.MaximumCursorCharacters);
        var created = PeerInstant(reader, 26); var updated = PeerInstant(reader, 29); var removed = PeerOptionalInstant(reader, 32);
        if (updated < created || removed is not null && removed < created)
            throw new InvalidDataException("The original peer account chronology is invalid.");
        var operation = LocalProfileStoredText(reader, 35, 32); LocalPeerChatInput.Hex(operation);
        var fingerprint = PeerHash(reader, 38); var lastOperation = LocalProfileStoredOptionalText(reader, 41, 32);
        var lastFingerprint = reader.GetString(45) == "null" ? null : PeerHash(reader, 44);
        if ((lastOperation is null) != (lastFingerprint is null))
            throw new InvalidDataException("The original peer batch acknowledgment is incomplete.");
        if (lastOperation is not null) LocalPeerChatInput.Hex(lastOperation);
        return new(new(new(source, PeerRevision(reader, 6)), provider, cursor, created, updated, removed),
            operation, fingerprint, lastOperation, lastFingerprint);
    }

    private static PeerChatConversationSnapshot ReadPeerConversation(SqliteDataReader reader, PeerChatAccountReference account)
    {
        var source = new PeerChatConversationReference(account, LocalProfileStoredText(reader, 0, 32), LocalProfileStoredText(reader, 3, 32));
        _ = LocalPeerChatInput.Capture(source);
        if (LocalProfileStoredText(reader, 8, 32) != account.AccountId)
            throw new InvalidDataException("The peer conversation is outside its original account.");
        var remote = LocalProfileStoredText(reader, 11, 4_000); LocalPeerChatInput.Identity(remote);
        var title = LocalProfileStoredText(reader, 14, 2_048, true); LocalPeerChatInput.Text(title, LocalPeerChatInput.MaximumTitleCharacters);
        var encrypted = (PeerChatEncryptionState)PeerInteger(reader, 17, 0, 2);
        var coverage = (PeerChatLocalHistoryCoverage)PeerInteger(reader, 19, 0, 1);
        return new(new(source, PeerRevision(reader, 6)), remote, title, encrypted, coverage, PeerInstant(reader, 21), PeerOptionalInstant(reader, 24));
    }

    private static PeerChatMessageSnapshot ReadPeerMessage(SqliteDataReader reader, PeerChatConversationReference conversation)
    {
        var source = new PeerChatMessageReference(conversation, LocalProfileStoredText(reader, 0, 32), LocalProfileStoredText(reader, 3, 32));
        _ = LocalPeerChatInput.Capture(source);
        if (LocalProfileStoredText(reader, 8, 32) != conversation.ConversationId)
            throw new InvalidDataException("The peer event is outside its original conversation.");
        var remote = LocalProfileStoredText(reader, 11, 4_000); LocalPeerChatInput.Identity(remote);
        var sender = LocalProfileStoredText(reader, 14, 4_000); LocalPeerChatInput.Identity(sender);
        var kind = (PeerChatContentKind)PeerInteger(reader, 20, 0, 3);
        var content = LocalProfileStoredText(reader, 22, 262_144, true);
        LocalPeerChatInput.Text(content, LocalPeerChatInput.MaximumContentCharacters, true);
        if (kind is PeerChatContentKind.Unsupported or PeerChatContentKind.Redacted && content.Length != 0)
            throw new InvalidDataException("The unavailable peer event contains fabricated readable content.");
        return new(new(source, PeerRevision(reader, 6)), remote, sender, PeerInstant(reader, 17), kind,
            content, PeerInstant(reader, 25), PeerOptionalInstant(reader, 28));
    }

    private static long PeerRevision(SqliteDataReader reader, int field) => PeerInteger(reader, field, 0, long.MaxValue - 1);
    private static long PeerInteger(SqliteDataReader reader, int field, long minimum, long maximum)
    {
        if (reader.GetString(field + 1) != "integer") throw new InvalidDataException("The stored peer number has an invalid type.");
        var value = reader.GetInt64(field);
        return value >= minimum && value <= maximum ? value : throw new InvalidDataException("The stored peer number is outside its admitted range.");
    }
    private static string PeerHash(SqliteDataReader reader, int field)
    {
        var value = LocalProfileStoredText(reader, field, 64);
        if (value.Length != 64 || value.Any(c => c is not (>= '0' and <= '9' or >= 'a' and <= 'f')))
            throw new InvalidDataException("The peer acknowledgment fingerprint is invalid.");
        return value;
    }
    private static DateTimeOffset PeerInstant(SqliteDataReader reader, int field)
    {
        var raw = LocalProfileStoredText(reader, field, 33); var parsed = ParseInstant(raw);
        return FormatInstant(parsed) == raw ? parsed : throw new InvalidDataException("The peer timestamp is not canonical UTC.");
    }
    private static DateTimeOffset? PeerOptionalInstant(SqliteDataReader reader, int field) =>
        reader.GetString(field + 1) == "null" ? null : PeerInstant(reader, field);

    private static Task<List<T>> ReadPeerRowsAsync<T>(SqliteConnection connection, SqliteTransaction transaction,
        string sql, Func<SqliteDataReader, T> project, int maximumRows, CancellationToken token,
        params (string Name, object? Value)[] values) =>
        ReadLocalProfileRowsAsync(connection, transaction, sql, project, maximumRows, token, values);

    private static async Task PreflightPeerTableAsync(SqliteConnection connection, SqliteTransaction transaction,
        string table, string predicate, (string Name, object? Value)[] values, CancellationToken token)
    {
        // Only private literal table/predicate callers reach this boundary. Size/type
        // admission covers every scoped row before count/page or native text callbacks.
        var policy = table switch
        {
            "peer_chat_accounts" => PeerAccountAdmission,
            "peer_chat_conversations" => PeerConversationAdmission,
            "peer_chat_messages" => PeerMessageAdmission,
            _ => throw new ArgumentException("This original history table is not admitted.", nameof(table))
        };
        var invalid = await ScalarAsync<long>(connection,
            "SELECT count(*) FROM " + table + " WHERE (" + predicate + ") AND coalesce((" + policy + "),0)=0;",
            token, transaction, values).ConfigureAwait(false);
        if (invalid != 0) throw new InvalidDataException("An original peer history field is invalid or too large; the history remains held.");
    }

    private const string PeerAccountAdmission = """
        typeof(id)='text' AND length(CAST(id AS BLOB))=32 AND typeof(incarnation)='text' AND length(CAST(incarnation AS BLOB))=32 AND
        typeof(revision)='integer' AND revision>=0 AND revision<9223372036854775807 AND
        typeof(protocol_id)='text' AND protocol_id='matrix' AND
        typeof(endpoint)='text' AND length(CAST(endpoint AS BLOB)) BETWEEN 1 AND 4000 AND
        typeof(user_id)='text' AND length(CAST(user_id AS BLOB)) BETWEEN 1 AND 4000 AND
        typeof(device_id)='text' AND length(CAST(device_id AS BLOB)) BETWEEN 1 AND 4000 AND
        typeof(display_name)='text' AND length(CAST(display_name AS BLOB))<=2048 AND
        (sync_cursor IS NULL OR (typeof(sync_cursor)='text' AND length(CAST(sync_cursor AS BLOB)) BETWEEN 1 AND 16384)) AND
        typeof(created_at_utc)='text' AND length(CAST(created_at_utc AS BLOB))=33 AND
        typeof(updated_at_utc)='text' AND length(CAST(updated_at_utc AS BLOB))=33 AND
        (removed_at_utc IS NULL OR (typeof(removed_at_utc)='text' AND length(CAST(removed_at_utc AS BLOB))=33)) AND
        typeof(creation_operation_id)='text' AND length(CAST(creation_operation_id AS BLOB))=32 AND
        typeof(creation_fingerprint)='text' AND length(CAST(creation_fingerprint AS BLOB))=64 AND
        (last_batch_operation_id IS NULL OR (typeof(last_batch_operation_id)='text' AND length(CAST(last_batch_operation_id AS BLOB))=32)) AND
        (last_batch_fingerprint IS NULL OR (typeof(last_batch_fingerprint)='text' AND length(CAST(last_batch_fingerprint AS BLOB))=64)) AND
        (last_batch_operation_id IS NULL)=(last_batch_fingerprint IS NULL)
        """;
    private const string PeerConversationAdmission = """
        typeof(id)='text' AND length(CAST(id AS BLOB))=32 AND typeof(account_id)='text' AND length(CAST(account_id AS BLOB))=32 AND
        typeof(incarnation)='text' AND length(CAST(incarnation AS BLOB))=32 AND typeof(revision)='integer' AND revision>=0 AND revision<9223372036854775807 AND
        typeof(provider_conversation_id)='text' AND length(CAST(provider_conversation_id AS BLOB)) BETWEEN 1 AND 4000 AND
        typeof(title)='text' AND length(CAST(title AS BLOB))<=2048 AND typeof(encryption_state)='integer' AND encryption_state IN(0,1,2) AND
        typeof(history_coverage)='integer' AND history_coverage IN(0,1) AND
        typeof(updated_at_utc)='text' AND length(CAST(updated_at_utc AS BLOB))=33 AND
        (removed_at_utc IS NULL OR (typeof(removed_at_utc)='text' AND length(CAST(removed_at_utc AS BLOB))=33))
        """;
    private const string PeerMessageAdmission = """
        typeof(id)='text' AND length(CAST(id AS BLOB))=32 AND typeof(conversation_id)='text' AND length(CAST(conversation_id AS BLOB))=32 AND
        typeof(incarnation)='text' AND length(CAST(incarnation AS BLOB))=32 AND typeof(revision)='integer' AND revision>=0 AND revision<9223372036854775807 AND
        typeof(provider_event_id)='text' AND length(CAST(provider_event_id AS BLOB)) BETWEEN 1 AND 4000 AND
        typeof(sender_id)='text' AND length(CAST(sender_id AS BLOB)) BETWEEN 1 AND 4000 AND
        typeof(sent_at_utc)='text' AND length(CAST(sent_at_utc AS BLOB))=33 AND typeof(content_kind)='integer' AND content_kind IN(0,1,2,3) AND
        typeof(content)='text' AND length(CAST(content AS BLOB))<=262144 AND (content_kind NOT IN(2,3) OR content='') AND
        typeof(observed_at_utc)='text' AND length(CAST(observed_at_utc AS BLOB))=33 AND
        (removed_at_utc IS NULL OR (typeof(removed_at_utc)='text' AND length(CAST(removed_at_utc AS BLOB))=33))
        """;
}
