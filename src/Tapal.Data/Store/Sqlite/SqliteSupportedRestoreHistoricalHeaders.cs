// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Microsoft.Data.Sqlite;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Platform;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    // One concrete receiver inside the existing encompassing Main transaction.
    // The source's authenticated row borrower remains the only entry to Add.
    private sealed class HistoricalHeaderImportRows
    {
        internal readonly List<ImapHistorySession> Sessions;
        internal readonly List<ImapHistoryIntervalRecord> Records;
        private long utf8Bytes; private int pages, declines;
        internal int SessionItem = -1, IntervalItem = -1;
        internal void RetainItem(int ordinal, bool sessionItem)
        {
            if (ordinal < 0 || (sessionItem ? SessionItem >= 0 : IntervalItem >= 0)) throw InvalidPeerRestore();
            if (sessionItem) SessionItem = ordinal; else IntervalItem = ordinal;
        }
        internal HistoricalHeaderImportRows(ProfileTransferRestoreInputSession.PeerImportPlan plan)
        {
            if (plan.HistoricalSessionRows is < 0 or > ImapHistoryInput.MaximumSessions ||
                plan.HistoricalIntervalRows is < 0 or > ImapHistoryInput.MaximumPages + ImapHistoryInput.MaximumDeclines)
                throw InvalidPeerRestore();
            Sessions = new(checked((int)plan.HistoricalSessionRows));
            Records = new(checked((int)plan.HistoricalIntervalRows));
        }
        internal void Add(ProfileTransferRestoreInputSession.OwnedConsumptionItem borrowed,
            ProfileTransferRestoreInputSession.PeerImportPlan plan, ProfileTransferSqlArchiveRow row)
        {
            var entry = borrowed.RequireCurrentImportRow(plan, row);
            if (entry.Quarantine || !ImapHistoryLedgerPolicy.IsSourceCatalog(row.SourceCatalog))
                throw InvalidPeerRestore();
            if (entry.HistoricalSessions)
            {
                if (Sessions.Count == plan.HistoricalSessionRows) throw InvalidPeerRestore();
                var session = ImapHistoryLedgerPolicy.CaptureSession(row);
                utf8Bytes = checked(utf8Bytes + ImapHistoryLedgerPolicy.MetadataBytes(session));
                if (utf8Bytes > ImapHistoryInput.MaximumMetadataBytes) throw InvalidPeerRestore();
                Sessions.Add(session);
            }
            else if (entry.HistoricalIntervals)
            {
                if (Records.Count == plan.HistoricalIntervalRows) throw InvalidPeerRestore();
                var record = ImapHistoryLedgerPolicy.CaptureRecord(row);
                if (record.RowKind == ImapHistoryIntervalKind.PageHeader) pages++; else declines++;
                if (pages > ImapHistoryInput.MaximumPages || declines > ImapHistoryInput.MaximumDeclines) throw InvalidPeerRestore();
                utf8Bytes = checked(utf8Bytes + ImapHistoryLedgerPolicy.MetadataBytes(record));
                if (utf8Bytes > ImapHistoryInput.MaximumMetadataBytes) throw InvalidPeerRestore();
                Records.Add(record);
            }
            else throw InvalidPeerRestore();
        }
        internal void Clear() { Sessions.Clear(); Records.Clear(); }
    }
    private static (string Name, object? Value)[] HistoricalImportedSessionValues(ImapHistorySession row) =>
    [
        ("session_id",row.SessionId),("source_profile_epoch",row.Source.ProfileEpoch),("account_id",row.Source.AccountId),
        ("account_incarnation_id",row.Source.AccountIncarnationId),("local_folder_id",row.Source.LocalFolderId),
        ("folder_provider_path",row.Source.FolderProviderPath),("writer_generation",row.Source.WriterGeneration),
        ("target_activation",(int)ImapHistoryTargetActivation.InertImported),("revision",row.Revision),("phase",(int)row.Phase),
        ("uid_validity",row.UidValidity is { } uid ? (long)uid : null),
        ("high_water_exclusive",row.HighWaterExclusive is { } high ? (long)high : null),
        ("scanned_through_uid",(long)row.ScannedThroughUid),("created_at",ImapHistoryLedgerPolicy.Timestamp(row.CreatedAt)),
        ("updated_at",ImapHistoryLedgerPolicy.Timestamp(row.UpdatedAt))
    ];
    private static (string Name, object? Value)[] HistoricalImportedRecordValues(ImapHistoryIntervalRecord row,
        bool includeResolution) =>
    [
        ("session_id",row.SessionId),("page_id",row.PageId),("row_kind",(int)row.RowKind),("observed_uid",(long)row.ObservedUid),
        ("expected_revision",row.ExpectedRevision),("uid_validity",(long)row.UidValidity),("high_water_exclusive",(long)row.HighWaterExclusive),
        ("after_uid",(long)row.AfterUid),("through_uid",(long)row.ThroughUid),("observed_uids",row.ObservedUids),
        ("observed_count",row.ObservedCount),("applied_count",row.AppliedCount),("not_applied_count",row.NotAppliedCount),
        ("incoming_summary_id",row.IncomingSummaryId),("decline_reason",row.DeclineReason),("candidate_message_id",row.CandidateMessageId),
        ("parent_kind",row.ParentKind),("parent_uid",row.ParentUid is { } parent ? (long)parent : null),
        ("resolution_page_id",includeResolution ? row.ResolutionPageId : null),
        ("resolution_kind",includeResolution ? row.ResolutionKind : null),
        ("resolution_uid",includeResolution && row.ResolutionUid is { } resolution ? (long)resolution : null),
        ("observed_at",ImapHistoryLedgerPolicy.Timestamp(row.ObservedAt))
    ];
    private async Task WriteHistoricalImportedRowAsync(SqliteConnection connection, SqliteTransaction transaction,
        string table, (string Name, object? Value)[] values, Action requireCurrentTarget, CancellationToken token)
    {
        var columns = table switch
        {
            "imap_history_sessions" => ImapHistoryStorageFormat.SessionsColumns,
            "imap_history_intervals" => ImapHistoryStorageFormat.IntervalsColumns,
            _ => throw InvalidPeerRestore()
        };
        if (values.Length != columns.Count || values.Where((value,index) => value.Name != columns[index].Name).Any()) throw InvalidPeerRestore();
        requireCurrentTarget(); token.ThrowIfCancellationRequested();
        var parameters = values.Select((value,index) => (Name:"$v" + index, Value:value.Value)).ToArray();
        await WriteLocalProfileRowAsync(connection,transaction,
            "INSERT INTO " + table + "(" + string.Join(",",columns.Select(column => column.Name)) + ") VALUES(" +
            string.Join(",",parameters.Select(parameter => parameter.Name)) + ");",
            "The exact inert historical-header row was not inserted.",token,parameters).ConfigureAwait(false);
        requireCurrentTarget();
        if (await ScalarAsync<long>(connection,"SELECT count(*) FROM " + table + " WHERE " +
            string.Join(" AND ",columns.Select((column,index) => column.Name + " IS $v" + index + " COLLATE BINARY")) + ";",
            token,transaction,parameters).ConfigureAwait(false) != 1) throw InvalidPeerRestore();
        requireCurrentTarget();
    }
    private async Task ImportSupportedHistoricalHeadersAsync(SqliteConnection connection, SqliteTransaction transaction,
        ProfileTransferRestoreInputSession.PeerImportPlan plan, HistoricalHeaderImportRows rows,
        Action requireCurrentTarget, CancellationToken token)
    {
        if (rows.Sessions.Count != plan.HistoricalSessionRows || rows.Records.Count != plan.HistoricalIntervalRows) throw InvalidPeerRestore();
        ImapHistoryLedgerPolicy.ValidateWholeLedger(rows.Sessions,rows.Records,plan.SourceEpoch);
        requireCurrentTarget();
        if (await ScalarAsync<long>(connection,"SELECT (SELECT count(*) FROM imap_history_sessions)+(SELECT count(*) FROM imap_history_intervals);",
            token,transaction).ConfigureAwait(false) != 0) throw InvalidPeerRestore(); // Never merge by matching IDs.
        foreach (var session in rows.Sessions)
            await WriteHistoricalImportedRowAsync(connection,transaction,"imap_history_sessions",HistoricalImportedSessionValues(session),requireCurrentTarget,token).ConfigureAwait(false);
        // The complete source graph was validated before any target insert.
        // All headers precede every decline; no imported INSERT is pre-resolved.
        foreach (var row in rows.Records.Where(row => row.RowKind == ImapHistoryIntervalKind.PageHeader))
            await WriteHistoricalImportedRowAsync(connection,transaction,"imap_history_intervals",HistoricalImportedRecordValues(row,false),requireCurrentTarget,token).ConfigureAwait(false);
        foreach (var row in rows.Records.Where(row => row.RowKind == ImapHistoryIntervalKind.Decline))
            await WriteHistoricalImportedRowAsync(connection,transaction,"imap_history_intervals",HistoricalImportedRecordValues(row,false),requireCurrentTarget,token).ConfigureAwait(false);
        // Only then may the same complete later Applied complement annotate
        // its original decline. The SQL trigger independently enforces it.
        foreach (var row in rows.Records.Where(row => row.ResolutionPageId is not null))
        {
            requireCurrentTarget(); token.ThrowIfCancellationRequested();
            await WriteLocalProfileRowAsync(connection,transaction,"""
                UPDATE imap_history_intervals SET resolution_page_id=$resolution,resolution_kind=0,resolution_uid=0
                WHERE session_id=$session AND page_id=$page AND row_kind=1 AND observed_uid=$uid
                    AND resolution_page_id IS NULL AND resolution_kind IS NULL AND resolution_uid IS NULL;
                ""","The exact historical decline resolution did not return.",token,
                ("$resolution",row.ResolutionPageId),("$session",row.SessionId),("$page",row.PageId),("$uid",(long)row.ObservedUid)).ConfigureAwait(false);
            requireCurrentTarget();
        }
        var actual = await ReadAllHistoricalLedgerAsync(connection,transaction,token).ConfigureAwait(false);
        if (actual.Sessions.Count != rows.Sessions.Count || actual.Records.Count != rows.Records.Count) throw InvalidPeerRestore();
        var expectedSessions = rows.Sessions.ToDictionary(row => row.SessionId,
            row => row with { TargetActivation = ImapHistoryTargetActivation.InertImported },StringComparer.Ordinal);
        var expectedRecords = rows.Records.ToDictionary(row => (row.SessionId,row.PageId,row.RowKind,row.ObservedUid));
        foreach (var session in actual.Sessions)
            if (!expectedSessions.TryGetValue(session.SessionId,out var expected) || session != expected) throw InvalidPeerRestore();
        foreach (var row in actual.Records)
            if (!expectedRecords.TryGetValue((row.SessionId,row.PageId,row.RowKind,row.ObservedUid),out var expected) || row != expected) throw InvalidPeerRestore();
        requireCurrentTarget(); // The encompassing original transaction still owns commit/unknown/cleanup.
    }
}
