// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Runtime.ExceptionServices;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    private static readonly System.Text.UTF8Encoding HistoricalSourceUtf8 = new(false,true);
    // Current and historical transports stay the existing ProfileSqlQuery.
    // This product adapter issues no read owner, connection or native frame.
    private async Task RequireHistoricalHeaderSourceLedgerAsync(ProfileSqlBorrowedRead retained,
        string originalEpoch, CancellationToken token)
    {
        RequireProfileLogicalSqlRead(retained);
        ProfileSqlQueryCommand? command = null; ProfileSqlQueryReader? reader = null; Exception? first = null;
        long sessionCount = 0, pageCount = 0, declineCount = 0, rawTextBytes = 0;
        var sessions = new List<ImapHistorySession>(); var records = new List<ImapHistoryIntervalRecord>();
        try
        {
            command = retained.Query.CreateCommand("""
                SELECT (SELECT count(*) FROM imap_history_sessions),
                  (SELECT count(*) FROM imap_history_intervals WHERE row_kind=0),
                  (SELECT count(*) FROM imap_history_intervals WHERE row_kind=1),
                  (SELECT count(*) FROM imap_history_intervals),
                  (SELECT coalesce(sum(length(CAST(session_id AS BLOB))+length(CAST(source_profile_epoch AS BLOB))+
                    length(CAST(account_id AS BLOB))+length(CAST(account_incarnation_id AS BLOB))+length(CAST(local_folder_id AS BLOB))+
                    length(CAST(folder_provider_path AS BLOB))+length(CAST(writer_generation AS BLOB))+
                    length(CAST(created_at AS BLOB))+length(CAST(updated_at AS BLOB))),0) FROM imap_history_sessions) +
                  (SELECT coalesce(sum(length(CAST(session_id AS BLOB))+length(CAST(page_id AS BLOB))+
                    coalesce(length(CAST(observed_uids AS BLOB)),0)+coalesce(length(CAST(incoming_summary_id AS BLOB)),0)+
                    coalesce(length(CAST(decline_reason AS BLOB)),0)+coalesce(length(CAST(candidate_message_id AS BLOB)),0)+
                    coalesce(length(CAST(resolution_page_id AS BLOB)),0)+length(CAST(observed_at AS BLOB))),0) FROM imap_history_intervals);
                """);
            reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
            if (!await reader.ReadAsync(token).ConfigureAwait(false)) throw new ProfileSqlMalformedException();
            sessionCount = reader.GetInt64(0); pageCount = reader.GetInt64(1); declineCount = reader.GetInt64(2);
            var allRows = reader.GetInt64(3); rawTextBytes = reader.GetInt64(4);
            if (sessionCount is < 0 or > ImapHistoryInput.MaximumSessions || pageCount is < 0 or > ImapHistoryInput.MaximumPages ||
                declineCount is < 0 or > ImapHistoryInput.MaximumDeclines || allRows != checked(pageCount + declineCount) ||
                rawTextBytes < 0 || rawTextBytes > checked((long)ImapHistoryInput.MaximumMetadataBytes * retained.Query.SourceTextUnitBytes) ||
                await reader.ReadAsync(token).ConfigureAwait(false)) throw new ProfileSqlCapacityException();
        }
        catch (Exception error) { first = error; retained.Record(error,ProfileSqlClassify(error,ProfileLogicalSqlFault.Read)); }
        finally { await RetireProfileSqlHelperAsync(retained,reader,command,error => first ??= error).ConfigureAwait(false); }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        // Fund actual model/UTF16 and fixed UID-list overlap before model reads.
        retained.Query.ReserveOwned(checked(rawTextBytes * retained.Query.SourceWireTextUpperMultiplier * 3 +
            (sessionCount + pageCount + declineCount) * 512 + pageCount * ImapHistoryInput.MaximumUidSpan * sizeof(uint)),
            checked((int)(sessionCount + pageCount + declineCount) * 32 + 256));
        try
        {
            await Read("imap_history_sessions",ImapHistoryStorageFormat.SessionsColumns,sessionCount).ConfigureAwait(false);
            await Read("imap_history_intervals",ImapHistoryStorageFormat.IntervalsColumns,checked(pageCount + declineCount)).ConfigureAwait(false);
            ImapHistoryLedgerPolicy.ValidateWholeLedger(sessions,records,originalEpoch);
        }
        finally { sessions.Clear(); records.Clear(); }
        async Task Read(string table, IReadOnlyList<ProfileLogicalSqlColumn> columns, long expected)
        {
            ProfileSqlQueryCommand? actualCommand = null; ProfileSqlQueryReader? actualReader = null; Exception? failure = null; long rows = 0;
            try
            {
                RequireProfileLogicalSqlRead(retained);
                var projection = columns.Select(column => column.Name + ",typeof(" + column.Name + ")," +
                    "CASE WHEN typeof(" + column.Name + ")='text' THEN length(CAST(" + column.Name + " AS BLOB)) ELSE 0 END");
                actualCommand = retained.Query.CreateCommand("SELECT _rowid_," + string.Join(",",projection) +
                    " FROM " + table + " ORDER BY _rowid_ LIMIT $bound;");
                actualCommand.AddParameter("$bound",checked(expected + 1));
                actualReader = await actualCommand.ExecuteReaderAsync(token).ConfigureAwait(false);
                while (await actualReader.ReadAsync(token).ConfigureAwait(false))
                {
                    token.ThrowIfCancellationRequested(); RequireProfileLogicalSqlRead(retained);
                    if (rows >= expected) throw new ProfileSqlCapacityException();
                    var fields = new ProfileTransferSqlField[columns.Count];
                    for (var index = 0; index < columns.Count; index++)
                    {
                        var column = columns[index]; var offset = 1 + index * 3; var kind = actualReader.GetString(offset + 1);
                        var disposition = column.DeclaredType == "integer" ? ProfileTransferSqlDisposition.IntegerObservation : ProfileTransferSqlDisposition.TextObservation;
                        ProfileTransferSqlValue value;
                        if (kind == "null") value = new(ProfileTransferSqlValueKind.Null,0,null,ProfileTransferSqlPresence.Null,disposition);
                        else if (kind == "integer" && column.DeclaredType == "integer")
                            value = new(ProfileTransferSqlValueKind.Integer,actualReader.GetInt64(offset),null,ProfileTransferSqlPresence.Present,disposition);
                        else if (kind == "text" && column.DeclaredType == "text")
                        {
                            var maximum = column.Name switch
                            {
                                "session_id" or "source_profile_epoch" or "account_incarnation_id" or "writer_generation" or "page_id" or "resolution_page_id" => 32,
                                "created_at" or "updated_at" or "observed_at" => 28,
                                "incoming_summary_id" or "decline_reason" => 64,
                                "observed_uids" => 2817, _ => 4096
                            };
                            var length = actualReader.GetInt64(offset + 2);
                            if (length is < 1 || length > checked(maximum * retained.Query.SourceTextUnitBytes)) throw new ProfileSqlCapacityException();
                            var text = actualReader.GetString(offset);
                            if (HistoricalSourceUtf8.GetByteCount(text) > maximum) throw new ProfileSqlCapacityException();
                            value = new(ProfileTransferSqlValueKind.Text,0,text,ProfileTransferSqlPresence.Present,disposition);
                        }
                        else throw new ProfileSqlMalformedException();
                        fields[index] = new(column.Name,value);
                    }
                    var policy = ProfileTransferSqlCarrierPolicy.Specification(table,ProfileTransferSqlCarrierPolicy.HistoricalHeadersSourceCatalog);
                    var observed = new ProfileTransferSqlArchiveRow(table,policy.SchemaSha256,ProfileTransferSqlCarrierPolicy.HistoricalHeadersSourceCatalog,
                        0,rows,actualReader.GetInt64(0),fields);
                    if (table == "imap_history_sessions") sessions.Add(ImapHistoryLedgerPolicy.CaptureSession(observed));
                    else records.Add(ImapHistoryLedgerPolicy.CaptureRecord(observed));
                    rows++;
                }
                if (rows != expected) throw new ProfileSqlMalformedException();
            }
            catch (Exception error) { failure = error; retained.Record(error,ProfileSqlClassify(error,ProfileLogicalSqlFault.Read)); }
            finally { await RetireProfileSqlHelperAsync(retained,actualReader,actualCommand,error => failure ??= error).ConfigureAwait(false); }
            if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
        }
    }
}
