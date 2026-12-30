using System.Runtime.ExceptionServices;
using Microsoft.Data.Sqlite;
using Tapal.Core.Contracts;
using Innvt.Framework.Chat.Abstractions;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    private static async Task<JournalEntrySnapshot?> ReadJournalEntryInTransactionAsync(SqliteConnection connection,
        SqliteTransaction transaction, string epoch, string id, CancellationToken token)
    {
        SqliteCommand? command = null; SqliteDataReader? reader = null; Exception? first = null;
        JournalEntry? entry = null;
        try
        {
            command = CreateCommand(connection, """
                SELECT id, typeof(id), length(CAST(id AS BLOB)),
                    incarnation, typeof(incarnation), length(CAST(incarnation AS BLOB)),
                    revision, typeof(revision),
                    local_date, typeof(local_date), length(CAST(local_date AS BLOB)),
                    title, typeof(title), length(CAST(title AS BLOB)),
                    body, typeof(body), length(CAST(body AS BLOB)),
                    created_at_utc, typeof(created_at_utc), length(CAST(created_at_utc AS BLOB)),
                    updated_at_utc, typeof(updated_at_utc), length(CAST(updated_at_utc AS BLOB)),
                    deleted_at_utc, typeof(deleted_at_utc), length(CAST(deleted_at_utc AS BLOB))
                FROM journal_entries WHERE id=$id COLLATE BINARY LIMIT 2;
                """, transaction);
            AddParameter(command, "$id", id);
            reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(token).ConfigureAwait(false));
            if (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                var storedId = JournalStoredText(reader, 0, 4_000);
                var incarnation = JournalStoredText(reader, 3, 128);
                if (reader.GetString(7) != "integer" || reader.GetInt64(6) < 0)
                    throw new InvalidDataException("The stored journal revision is invalid.");
                var revision = reader.GetInt64(6);
                var date = JournalDate(JournalStoredText(reader, 8, 40));
                var title = JournalStoredText(reader, 11, 800, allowEmpty: true);
                var body = JournalStoredText(reader, 14, 262_144, allowEmpty: true);
                var created = ParseInstant(JournalStoredText(reader, 17, 256));
                var updated = ParseInstant(JournalStoredText(reader, 20, 256));
                DateTimeOffset? deleted = reader.GetString(24) == "null" ? null : ParseInstant(JournalStoredText(reader, 23, 256));
                if (storedId != id) throw new InvalidDataException("The stored journal identity is invalid.");
                entry = CaptureStoredJournalEntry(storedId, incarnation, revision, date, title, body, created, updated, deleted);
                if (await reader.ReadAsync(token).ConfigureAwait(false))
                    throw new InvalidDataException("The journal identity is not unique.");
            }
        }
        catch (Exception error) { first = error; ProfileMutationDomain.RecordCurrentBodyFailure(error); }
        finally
        {
            if (reader is not null) try { await RetireProfileSqlResourceAsync(reader).ConfigureAwait(false); } catch (Exception error) { first ??= error; }
            if (command is not null) try { await RetireProfileSqlResourceAsync(command).ConfigureAwait(false); } catch (Exception error) { first ??= error; }
        }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        if (entry is null) return null;
        var links = await ReadJournalLinksAsync(connection, transaction, id, token).ConfigureAwait(false);
        return new(new(epoch, entry.Id, entry.Incarnation, entry.Revision), entry, links);
    }

    private static JournalEntry CaptureStoredJournalEntry(string id, string incarnation, long revision, DateOnly date,
        string title, string body, DateTimeOffset created, DateTimeOffset updated, DateTimeOffset? deleted)
    {
        LocalJournalInput.Identity(id); LocalJournalInput.Hex(incarnation);
        _ = LocalJournalInput.Capture(new JournalEntryDraft(date, title, body));
        if (revision < 0 || created.Offset != TimeSpan.Zero || updated.Offset != TimeSpan.Zero ||
            deleted is { Offset: var offset } && offset != TimeSpan.Zero || updated < created)
            throw new InvalidDataException("The stored journal chronology or identity is invalid.");
        return new(id, incarnation, revision, date, title, body, created, updated, deleted);
    }

    private static string JournalStoredText(SqliteDataReader reader, int start, int maximumBytes, bool allowEmpty = false) =>
        LocalProfileStoredText(reader, start, maximumBytes, allowEmpty, "A stored journal field is invalid or too large.");

    private static string? JournalStoredOptionalText(SqliteDataReader reader, int start, int maximumBytes) =>
        reader.GetString(start + 1) == "null" ? null : JournalStoredText(reader, start, maximumBytes);

    private static async Task<IReadOnlyList<JournalLink>> ReadJournalLinksAsync(SqliteConnection connection,
        SqliteTransaction transaction, string entryId, CancellationToken token)
    {
        SqliteCommand? command = null; SqliteDataReader? reader = null; Exception? first = null;
        var links = new List<JournalLink>();
        try
        {
            command = CreateCommand(connection, """
                SELECT id,typeof(id),length(CAST(id AS BLOB)),kind,typeof(kind),
                    civil_date,typeof(civil_date),length(CAST(civil_date AS BLOB)),
                    source_database_epoch,typeof(source_database_epoch),length(CAST(source_database_epoch AS BLOB)),
                    source_id,typeof(source_id),length(CAST(source_id AS BLOB)),
                    source_incarnation,typeof(source_incarnation),length(CAST(source_incarnation AS BLOB)),
                    source_account_id,typeof(source_account_id),length(CAST(source_account_id AS BLOB)),
                    source_account_incarnation,typeof(source_account_incarnation),length(CAST(source_account_incarnation AS BLOB)),
                    NULL,'null',NULL,NULL,'null',
                    NULL,'null',NULL,NULL,'null',NULL,NULL,'null',NULL,'null','null'
                FROM journal_links WHERE entry_id=$entry COLLATE BINARY
                UNION ALL
                SELECT id,typeof(id),length(CAST(id AS BLOB)),5,'integer',
                    NULL,'null',NULL,NULL,'null',NULL,
                    task_id,typeof(task_id),length(CAST(task_id AS BLOB)),
                    NULL,'null',NULL,NULL,'null',NULL,NULL,'null',NULL,
                    task_store_incarnation,typeof(task_store_incarnation),length(CAST(task_store_incarnation AS BLOB)),
                    task_incarnation,typeof(task_incarnation),
                    NULL,'null',NULL,NULL,'null',NULL,NULL,'null',NULL,'null','null'
                FROM journal_task_links WHERE entry_id=$entry COLLATE BINARY
                UNION ALL
                SELECT id,typeof(id),length(CAST(id AS BLOB)),kind,typeof(kind),
                    NULL,'null',NULL,
                    source_database_epoch,typeof(source_database_epoch),length(CAST(source_database_epoch AS BLOB)),
                    CASE kind WHEN 6 THEN conversation_id ELSE message_id END,
                    CASE kind WHEN 6 THEN typeof(conversation_id) ELSE typeof(message_id) END,
                    CASE kind WHEN 6 THEN length(CAST(conversation_id AS BLOB)) ELSE length(CAST(message_id AS BLOB)) END,
                    CASE kind WHEN 6 THEN conversation_incarnation ELSE message_incarnation END,
                    CASE kind WHEN 6 THEN typeof(conversation_incarnation) ELSE typeof(message_incarnation) END,
                    CASE kind WHEN 6 THEN length(CAST(conversation_incarnation AS BLOB)) ELSE length(CAST(message_incarnation AS BLOB)) END,
                    account_id,typeof(account_id),length(CAST(account_id AS BLOB)),
                    account_incarnation,typeof(account_incarnation),length(CAST(account_incarnation AS BLOB)),
                    NULL,'null',NULL,NULL,'null',
                    chat_namespace,typeof(chat_namespace),length(CAST(chat_namespace AS BLOB)),
                    conversation_id,typeof(conversation_id),length(CAST(conversation_id AS BLOB)),
                    conversation_incarnation,typeof(conversation_incarnation),length(CAST(conversation_incarnation AS BLOB)),
                    typeof(message_id),typeof(message_incarnation)
                FROM journal_peer_links WHERE entry_id=$entry COLLATE BINARY
                ORDER BY id COLLATE BINARY LIMIT 65;
                """, transaction);
            AddParameter(command, "$entry", entryId);
            reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(token).ConfigureAwait(false));
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                if (links.Count == LocalJournalInput.MaximumLinksPerEntry || reader.GetString(4) != "integer")
                    throw new InvalidDataException("The journal link cohort is invalid or incomplete.");
                var linkId = JournalStoredText(reader, 0, 128);
                LocalJournalInput.Hex(linkId);
                var kind = reader.GetInt64(3);
                var date = JournalStoredOptionalText(reader, 5, 40);
                var epoch = JournalStoredOptionalText(reader, 8, 128);
                var sourceId = JournalStoredOptionalText(reader, 11, 4_000);
                var incarnation = JournalStoredOptionalText(reader, 14, 512);
                var accountId = JournalStoredOptionalText(reader, 17, 4_000);
                var accountIncarnation = JournalStoredOptionalText(reader, 20, 128);
                var taskStore = JournalStoredOptionalText(reader, 23, 128);
                var taskIncarnationType = reader.GetString(27);
                var taskIncarnation = taskIncarnationType == "integer" ? reader.GetInt64(26) : (long?)null;
                var chatNamespace = JournalStoredOptionalText(reader, 28, 128);
                var conversationId = JournalStoredOptionalText(reader, 31, 128);
                var conversationIncarnation = JournalStoredOptionalText(reader, 34, 128);
                var peerMessageType = reader.GetString(37);
                var peerMessageIncarnationType = reader.GetString(38);
                if (kind != 7 && (peerMessageType != "null" || peerMessageIncarnationType != "null") ||
                    kind == 7 && (peerMessageType != "text" || peerMessageIncarnationType != "text") ||
                    kind is not (6 or 7) && (chatNamespace is not null || conversationId is not null || conversationIncarnation is not null))
                    throw new InvalidDataException("The original Journal peer claim shape is invalid.");
                if (taskIncarnationType is not ("integer" or "null") ||
                    kind != 5 && (taskStore is not null || taskIncarnation is not null) ||
                    links.Any(link => link.Id == linkId))
                    throw new InvalidDataException("The original Journal link identity or Task claim shape is invalid.");
                JournalSourceReference source = kind switch
                {
                    1 when date is not null && epoch is null && sourceId is null && incarnation is null && accountId is null && accountIncarnation is null =>
                        new JournalDateReference(JournalDate(date)),
                    2 when date is null && epoch is not null && sourceId is not null && incarnation is not null && accountId is not null && accountIncarnation is not null =>
                        new JournalMailReference(epoch, new(accountId, accountIncarnation, sourceId, incarnation)),
                    3 when date is null && epoch is not null && sourceId is not null && incarnation is not null && accountId is null && accountIncarnation is null =>
                        new JournalCalendarReference(epoch, sourceId, incarnation),
                    4 when date is null && epoch is not null && sourceId is not null && incarnation is not null && accountId is null && accountIncarnation is null =>
                        new JournalEntryReference(epoch, sourceId, incarnation),
                    5 when date is null && epoch is null && sourceId is not null && incarnation is null && accountId is null && accountIncarnation is null &&
                        taskStore is not null && taskIncarnation is > 0 => new JournalTaskReference(new(taskStore,sourceId,taskIncarnation.Value)),
                    6 when date is null && epoch is not null && sourceId is not null && incarnation is not null &&
                        accountId is not null && accountIncarnation is not null && chatNamespace is not null &&
                        sourceId == conversationId && incarnation == conversationIncarnation =>
                        new JournalPeerConversationReference(new(new(epoch,chatNamespace,accountId,accountIncarnation),sourceId,incarnation)),
                    7 when date is null && epoch is not null && sourceId is not null && incarnation is not null &&
                        accountId is not null && accountIncarnation is not null && chatNamespace is not null &&
                        conversationId is not null && conversationIncarnation is not null =>
                        new JournalPeerMessageReference(new(new(new(epoch,chatNamespace,accountId,accountIncarnation),
                            conversationId,conversationIncarnation),sourceId,incarnation)),
                    _ => throw new InvalidDataException("The stored journal source family is invalid.")
                };
                links.Add(new(linkId, LocalJournalInput.Capture(source)));
            }
        }
        catch (Exception error) { first = error; ProfileMutationDomain.RecordCurrentBodyFailure(error); }
        finally
        {
            if (reader is not null) try { await RetireProfileSqlResourceAsync(reader).ConfigureAwait(false); } catch (Exception error) { first ??= error; }
            if (command is not null) try { await RetireProfileSqlResourceAsync(command).ConfigureAwait(false); } catch (Exception error) { first ??= error; }
        }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        return Array.AsReadOnly(links.ToArray());
    }

    private static Task WriteJournalPeerLinkAsync(SqliteConnection connection, SqliteTransaction transaction,
        string entryId, string linkId, JournalSourceReference source, CancellationToken token)
    {
        var message = (source as JournalPeerMessageReference)?.Source;
        var conversation = source is JournalPeerConversationReference room ? room.Source :
            message?.Conversation ?? throw new ArgumentException("The source is not an original peer relationship.", nameof(source));
        var account = conversation.Account;
        return JournalWriteAsync(connection, transaction, """
            INSERT INTO journal_peer_links(id,entry_id,kind,source_database_epoch,chat_namespace,
                account_id,account_incarnation,conversation_id,conversation_incarnation,message_id,message_incarnation)
            VALUES($id,$entry,$kind,$epoch,$namespace,$account,$accountIncarnation,
                $conversation,$conversationIncarnation,$message,$messageIncarnation);
            """, token, ("$id",linkId), ("$entry",entryId), ("$kind",message is null ? 6 : 7),
            ("$epoch",account.OriginalStoreEpoch), ("$namespace",account.StoreNamespace),
            ("$account",account.AccountId), ("$accountIncarnation",account.Incarnation),
            ("$conversation",conversation.ConversationId), ("$conversationIncarnation",conversation.Incarnation),
            ("$message",message?.MessageId), ("$messageIncarnation",message?.Incarnation));
    }

    private readonly record struct JournalSourceFields(int Kind, string? Date, string? Epoch, string? Id,
        string? Incarnation, string? Account, string? AccountIncarnation);

    private static JournalSourceFields JournalSourceColumns(JournalSourceReference source) => source switch
    {
        JournalDateReference date => new(1, DateText(date.Date), null, null, null, null, null),
        JournalMailReference mail => new(2, null, mail.DatabaseEpoch, mail.Source.MessageId,
            mail.Source.MessageLocalIncarnationToken, mail.Source.AccountId, mail.Source.AccountIncarnationId),
        JournalCalendarReference calendar => new(3, null, calendar.DatabaseEpoch, calendar.EventId, calendar.Incarnation, null, null),
        JournalEntryReference entry => new(4, null, entry.DatabaseEpoch, entry.EntryId, entry.Incarnation, null, null),
        _ => throw new ArgumentException("The source family is unsupported.", nameof(source))
    };

    private static async Task<bool> IsJournalSourceAvailableAsync(SqliteConnection connection, SqliteTransaction transaction,
        string epoch, JournalSourceReference source, CancellationToken token)
    {
        if (source is JournalDateReference) return true;
        // The selected Mail/Journal SQL owner cannot certify a separate Task
        // namespace or row. This is honestly unavailable through this API.
        if (source is JournalTaskReference) return false;
        if (source is JournalPeerConversationReference conversation)
        {
            var store = await ReadPeerStoreAsync(connection, transaction, epoch, token).ConfigureAwait(false);
            return (await ObservePeerConversationAsync(connection, transaction, store, conversation.Source, token).ConfigureAwait(false))
                .Disposition == PeerChatSourceDisposition.Available;
        }
        if (source is JournalPeerMessageReference message)
        {
            var store = await ReadPeerStoreAsync(connection, transaction, epoch, token).ConfigureAwait(false);
            return (await ObservePeerMessageAsync(connection, transaction, store, message.Source, token).ConfigureAwait(false))
                .Disposition == PeerChatSourceDisposition.Available;
        }
        var fields = JournalSourceColumns(source);
        if (fields.Epoch != epoch) return false;
        if (source is JournalMailReference mail)
            return await ObserveMailSourceLifetimeInTransactionAsync(connection, transaction, mail.Source, token).ConfigureAwait(false);
        string sql = source switch
        {
            JournalCalendarReference => """
                SELECT EXISTS(SELECT 1 FROM calendar_events AS event
                    JOIN calendar_event_versions AS version ON version.event_id COLLATE BINARY=event.id
                    WHERE event.id=$id COLLATE BINARY AND version.incarnation=$incarnation COLLATE BINARY);
                """,
            JournalEntryReference => """
                SELECT EXISTS(SELECT 1 FROM journal_entries WHERE id=$id COLLATE BINARY
                    AND incarnation=$incarnation COLLATE BINARY AND deleted_at_utc IS NULL);
                """,
            _ => throw new ArgumentException("The source family is unsupported.", nameof(source))
        };
        var matched = await ScalarAsync<long>(connection, sql, token, transaction,
            ("$id", fields.Id), ("$incarnation", fields.Incarnation)).ConfigureAwait(false);
        if (matched is not (0 or 1)) throw new InvalidDataException("The original journal source observation is invalid.");
        return matched == 1;
    }
}
