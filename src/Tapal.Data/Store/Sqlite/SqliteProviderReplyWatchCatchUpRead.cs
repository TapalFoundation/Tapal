// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Microsoft.Data.Sqlite;
using Tapal.Core.Contracts;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore : IProviderReplyWatchCatchUpStore
{
    public Task<ProviderReplyWatchCatchUpPage> ReadReplyWatchCatchUpPageAsync(
        MailSourceLifetimeClaim watched, long afterCommitOrder, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(watched);
        if (!IsCompleteMailSourceLifetimeClaim(watched) || afterCommitOrder is < 0 or > 9223372036854775806L)
            throw new ArgumentException("The original reply-watch cursor is unavailable.");
        return ReadReplyWatchCatchUpPageCoreAsync(watched, afterCommitOrder, cancellationToken);
    }

    private async Task<ProviderReplyWatchCatchUpPage> ReadReplyWatchCatchUpPageCoreAsync(
        MailSourceLifetimeClaim watched, long afterCommitOrder, CancellationToken token)
    {
        var lease = await AcquireOperationLeaseAsync(token);
        await using var physicalLease = RetainProfileSqlResource(lease);
        using var execution = physicalLease.EnterLifecycleExecution();
        try
        {
            await InitializeCoreAsync(token);
            var connection = await OpenConnectionAsync(token);
            await using var physicalConnection = RetainProfileSqlResource(connection);
            try
            {
                var transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: true));
                using var physicalTransaction = RetainProfileSqlResourceSynchronously(transaction);
                try
                {
                    var encoding = await ReadProviderFetchEncodingAsync(connection, transaction, token);
                    var highWater = await ScalarAsync<long>(connection, """
                        SELECT COALESCE(MAX(reply_watch_commit_order),0)
                        FROM provider_content_publications WHERE reply_watch_origin_version=1;
                        """, token, transaction);
                    var orderUnavailable = await ScalarAsync<long>(connection, """
                        SELECT EXISTS(SELECT 1 FROM provider_content_publications publication
                            JOIN provider_content_fetch_tickets ticket ON ticket.token=publication.fetch_token
                            WHERE publication.reply_watch_origin_version=2 AND publication.account_id=$account
                                AND ticket.account_id=publication.account_id
                                AND ticket.account_incarnation_id=$incarnation);
                        """, token, transaction, ("$account", watched.AccountId),
                        ("$incarnation",watched.AccountIncarnationId)) == 1;
                    var values = new List<ProviderCommittedInboxOriginal>(ProviderReplyWatchCheckResult.MaximumCandidatesPerProviderInvocation);
                    var more = false;
                    if (afterCommitOrder <= highWater)
                    {
                        // Immutable ORIGINAL journal/ticket/raw-plan columns only.
                        // Never join current messages to reconstruct an old incarnation.
                        // Byte ceilings admit the existing UTF-8/UTF-16 database encodings;
                        // decoded canonical token/hash validation remains exact below.
                        var command = CreateCommand(connection, """
                            SELECT CASE WHEN length(CAST(p.account_id AS BLOB)) BETWEEN 1 AND 4000 THEN CAST(p.account_id AS BLOB) END,
                                CASE WHEN length(CAST(t.account_incarnation_id AS BLOB)) BETWEEN 32 AND 128 THEN CAST(t.account_incarnation_id AS BLOB) END,
                                CASE WHEN length(CAST(p.message_id AS BLOB)) BETWEEN 1 AND 4000 THEN CAST(p.message_id AS BLOB) END,
                                CASE WHEN length(CAST(p.reply_watch_message_incarnation AS BLOB)) BETWEEN 32 AND 128 THEN CAST(p.reply_watch_message_incarnation AS BLOB) END,
                                CASE WHEN length(CAST(p.folder_id AS BLOB)) BETWEEN 1 AND 16384 THEN CAST(p.folder_id AS BLOB) END,
                                CASE WHEN length(CAST(p.fetch_token AS BLOB)) BETWEEN 32 AND 128 THEN CAST(p.fetch_token AS BLOB) END,
                                CASE WHEN length(CAST(p.route AS BLOB)) BETWEEN 1 AND 16 THEN CAST(p.route AS BLOB) END,
                                CASE WHEN length(CAST(raw.storage_key AS BLOB)) BETWEEN 1 AND 16384 THEN CAST(raw.storage_key AS BLOB) END,
                                CASE WHEN length(CAST(raw.sha256 AS BLOB)) BETWEEN 64 AND 256 THEN CAST(raw.sha256 AS BLOB) END,raw.plaintext_length,
                                p.reply_watch_commit_order
                            FROM provider_content_publications p
                            JOIN provider_content_fetch_tickets t ON t.token=p.fetch_token
                            JOIN provider_content_publication_blobs raw ON raw.fetch_token=p.fetch_token AND raw.ordinal=0
                            WHERE p.account_id=$account AND t.account_id=p.account_id
                                AND t.account_incarnation_id=$incarnation AND t.message_id=p.message_id
                                AND t.folder_id=p.folder_id AND t.route=p.route
                                AND p.state='Committed' AND p.projection_status=1
                                AND p.reply_watch_origin_version=1 AND raw.kind='RawMime'
                                AND p.reply_watch_commit_order>$after AND p.reply_watch_commit_order<=$high
                            ORDER BY p.reply_watch_commit_order LIMIT 9;
                            """, transaction);
                        await using var physicalCommand = RetainProfileSqlResource(command);
                        try
                        {
                            AddParameter(command,"$account",watched.AccountId);
                            AddParameter(command,"$incarnation",watched.AccountIncarnationId);
                            AddParameter(command,"$after",afterCommitOrder);
                            AddParameter(command,"$high",highWater);
                            var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(token));
                            await using var physicalReader = RetainProfileSqlResource(reader);
                            try
                            {
                                long previous = afterCommitOrder;
                                while (await reader.ReadAsync(token))
                                {
                                    token.ThrowIfCancellationRequested();
                                    if (values.Count == ProviderReplyWatchCheckResult.MaximumCandidatesPerProviderInvocation)
                                    { more = true; break; }
                                    string Text(int ordinal) => ReadProviderFetchText(reader, ordinal, encoding) ?? throw InvalidProviderPublication();
                                    var source = new MailSourceLifetimeClaim(Text(0),Text(1),Text(2),Text(3));
                                    var folder=Text(4); var fetch=Text(5); var routeText=Text(6);
                                    var rawKey=Text(7); var hash=Text(8);
                                    var length=reader.GetInt64(9); var order=reader.GetInt64(10);
                                    if (!IsCompleteMailSourceLifetimeClaim(source) || source.AccountId!=watched.AccountId ||
                                        source.AccountIncarnationId!=watched.AccountIncarnationId || !IsProviderFetchToken(fetch) ||
                                        !Enum.TryParse<ProviderContentFetchRoute>(routeText,out var route) ||
                                        route is not (ProviderContentFetchRoute.Imap or ProviderContentFetchRoute.Gmail or ProviderContentFetchRoute.Graph) ||
                                        route.ToString()!=routeText || hash.Length!=64 ||
                                        hash.Any(c=>c is not (>= '0' and <= '9') and not (>= 'a' and <= 'f')) ||
                                        length is < 0 or > 67108864 || order<=previous || order>highWater)
                                        throw InvalidProviderPublication();
                                    values.Add(new(source,folder,fetch,route,FingerprintSelectedRawPointer(rawKey),hash,length,order));
                                    previous=order;
                                }
                            }
                            catch (Exception error)
                            { physicalReader.RecordBodyFailure(error); ProfileMutationDomain.RecordCurrentBodyFailure(error); throw; }
                        }
                        catch (Exception error)
                        { physicalCommand.RecordBodyFailure(error); ProfileMutationDomain.RecordCurrentBodyFailure(error); throw; }
                    }
                    await transaction.CommitAsync(token);
                    return new(highWater,Array.AsReadOnly(values.ToArray()),more,orderUnavailable,afterCommitOrder>highWater);
                }
                catch (Exception error)
                { physicalTransaction.RecordBodyFailure(error); ProfileMutationDomain.RecordCurrentBodyFailure(error); throw; }
            }
            catch (Exception error)
            { physicalConnection.RecordBodyFailure(error); ProfileMutationDomain.RecordCurrentBodyFailure(error); throw; }
        }
        catch (Exception error)
        { physicalLease.RecordBodyFailure(error); ProfileMutationDomain.RecordCurrentBodyFailure(error); throw; }
    }
}
