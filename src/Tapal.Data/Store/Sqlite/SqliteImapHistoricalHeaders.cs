// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Text;
using Microsoft.Data.Sqlite;
using Tapal.Core.Domain;
using Tapal.Core.Contracts;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore : IImapHistoricalHeaderStore
{
    private const string HistoricalSessionProjection = """
        session_id,typeof(session_id),length(CAST(session_id AS BLOB)),
        source_profile_epoch,typeof(source_profile_epoch),length(CAST(source_profile_epoch AS BLOB)),
        account_id,typeof(account_id),length(CAST(account_id AS BLOB)),
        account_incarnation_id,typeof(account_incarnation_id),length(CAST(account_incarnation_id AS BLOB)),
        local_folder_id,typeof(local_folder_id),length(CAST(local_folder_id AS BLOB)),
        folder_provider_path,typeof(folder_provider_path),length(CAST(folder_provider_path AS BLOB)),
        writer_generation,typeof(writer_generation),length(CAST(writer_generation AS BLOB)),
        target_activation,typeof(target_activation),revision,typeof(revision),phase,typeof(phase),
        uid_validity,typeof(uid_validity),high_water_exclusive,typeof(high_water_exclusive),
        scanned_through_uid,typeof(scanned_through_uid),
        created_at,typeof(created_at),length(CAST(created_at AS BLOB)),
        updated_at,typeof(updated_at),length(CAST(updated_at AS BLOB))
        """;

    public Task<ImapHistorySource> CaptureHistoricalHeaderSourceAsync(string accountId, string accountIncarnation,
        string localFolderId, string folderProviderPath, string writerGeneration,
        ProviderAccountWriterLease originalOwner, ImapHistoryTransactionObservation originalTransaction, CancellationToken token)
    {
        ImapHistoryInput.Text(accountId); ImapHistoryInput.Hex(accountIncarnation); ImapHistoryInput.Text(localFolderId);
        ImapHistoryInput.Text(folderProviderPath); ImapHistoryInput.Hex(writerGeneration);
        originalOwner.RequireRetainedOperation(AccountWriter, accountId);
        return RunHistoricalReadAsync(async (connection, transaction, epoch, cancellation) =>
        {
            var source = new ImapHistorySource(epoch, accountId, accountIncarnation, localFolderId, folderProviderPath, writerGeneration);
            await RequireHistoricalSourceAsync(connection, transaction, source, epoch, originalOwner, cancellation);
            return source;
        }, token, originalTransaction);
    }

    public Task<ImapHistoryWriteResult> CreateHistoricalHeaderSessionAsync(ImapHistorySource originalSource,
        string originalSessionId, ProviderAccountWriterLease originalOwner, ImapHistoryTransactionObservation originalTransaction, CancellationToken token)
    {
        ImapHistoryInput.Source(originalSource); ImapHistoryInput.Hex(originalSessionId);
        var request = new ImapHistoryRequestIdentity(originalSessionId, null, 0);
        return RunHistoricalWriteAsync(request, originalTransaction, async (connection, transaction, epoch, cancellation) =>
        {
            await RequireHistoricalSourceAsync(connection, transaction, originalSource, epoch, originalOwner, cancellation);
            await ReadAllHistoricalLedgerAsync(connection, transaction, cancellation, epoch);
            await RequireHistoricalCapacityAsync(connection, transaction, 1, 0, 0,
                HistoricalSourceBytes(originalSource) + 128, cancellation);
            var now = HistoricalInstant(DateTimeOffset.UtcNow);
            await WriteLocalProfileRowAsync(connection, transaction, """
                INSERT INTO imap_history_sessions(session_id,source_profile_epoch,account_id,account_incarnation_id,
                    local_folder_id,folder_provider_path,writer_generation,target_activation,revision,phase,
                    uid_validity,high_water_exclusive,scanned_through_uid,created_at,updated_at)
                VALUES($id,$epoch,$account,$incarnation,$folder,$path,$generation,0,1,0,NULL,NULL,0,$now,$now);
                """, "The original historical-header session was not created.", cancellation,
                ("$id", originalSessionId), ("$epoch", epoch), ("$account", originalSource.AccountId),
                ("$incarnation", originalSource.AccountIncarnationId), ("$folder", originalSource.LocalFolderId),
                ("$path", originalSource.FolderProviderPath), ("$generation", originalSource.WriterGeneration), ("$now", now));
            var created = await RequireHistoricalSessionAsync(connection, transaction, originalSessionId, cancellation);
            await ReadAllHistoricalLedgerAsync(connection, transaction, cancellation, epoch);
            return new(request, created, 0, 0, 0, 0);
        }, token);
    }

    public Task<IReadOnlyList<ImapHistorySession>> ListHistoricalHeaderSessionsAsync(string accountId,
        string accountIncarnation, string localFolderId, string folderProviderPath, ImapHistoryTransactionObservation originalTransaction, CancellationToken token)
    {
        ImapHistoryInput.Text(accountId); ImapHistoryInput.Hex(accountIncarnation);
        ImapHistoryInput.Text(localFolderId); ImapHistoryInput.Text(folderProviderPath);
        // This local historical observation is not provider admission. InertImported
        // records can be reviewed, but can never become a live cursor by matching IDs.
        return RunHistoricalReadAsync<IReadOnlyList<ImapHistorySession>>(async (connection, transaction, epoch, cancellation) =>
        {
            await RequireHistoricalCapacityAsync(connection, transaction, 0, 0, 0, 0, cancellation);
            var all = await ReadAllHistoricalLedgerAsync(connection, transaction, cancellation, epoch);
            return Array.AsReadOnly(all.Sessions.Where(session => session.Source.AccountId == accountId &&
                session.Source.LocalFolderId == localFolderId && session.Source.FolderProviderPath == folderProviderPath &&
                (session.Source.AccountIncarnationId == accountIncarnation || session.TargetActivation == ImapHistoryTargetActivation.InertImported))
                .OrderBy(session => session.CreatedAt).ThenBy(session => session.SessionId, StringComparer.Ordinal).ToArray());
        }, token, originalTransaction);
    }

    public Task<ImapHistoryWriteResult> PauseHistoricalHeaderSessionAsync(ImapHistorySession originalSession,
        ProviderAccountWriterLease originalOwner, ImapHistoryTransactionObservation originalTransaction, CancellationToken token)
    {
        ImapHistoryInput.Session(originalSession);
        var request = new ImapHistoryRequestIdentity(originalSession.SessionId, null, originalSession.Revision);
        return RunHistoricalWriteAsync(request, originalTransaction, async (connection, transaction, epoch, cancellation) =>
        {
            await RequireHistoricalOriginalAsync(connection, transaction, originalSession, epoch, originalOwner, cancellation);
            var unresolved = await HistoricalUnresolvedAsync(connection, transaction, originalSession.SessionId, cancellation);
            await AdvanceHistoricalSessionAsync(connection, transaction, originalSession,
                originalSession.UidValidity, originalSession.HighWaterExclusive, originalSession.ScannedThroughUid,
                unresolved != 0 ? ImapHistoryPhase.Held : originalSession.Phase == ImapHistoryPhase.ExhaustedAsObserved
                    ? ImapHistoryPhase.ExhaustedAsObserved : ImapHistoryPhase.Paused, cancellation);
            var settled = await RequireHistoricalSessionAsync(connection, transaction, originalSession.SessionId, cancellation);
            await ReadAllHistoricalLedgerAsync(connection, transaction, cancellation, epoch);
            return new(request, settled, 0, 0, 0, unresolved);
        }, token);
    }

    public Task<ImapHistoryWriteResult> CommitHistoricalHeaderPageAsync(ImapHistorySession originalSession,
        string originalPageId, uint uidValidity, uint highWaterExclusive, uint throughUid,
        IReadOnlyList<ProviderMessageSnapshot> originalSnapshots, ProviderAccountWriterLease originalOwner, ImapHistoryTransactionObservation originalTransaction, CancellationToken token)
    {
        ImapHistoryInput.Session(originalSession); ImapHistoryInput.Hex(originalPageId);
        ArgumentNullException.ThrowIfNull(originalSnapshots);
        if (originalSession.TargetActivation != ImapHistoryTargetActivation.LocalOriginal ||
            originalSession.Phase == ImapHistoryPhase.ExhaustedAsObserved || originalSession.Revision >= long.MaxValue - 1 ||
            uidValidity == 0 || highWaterExclusive == 0 || originalSession.ScannedThroughUid >= highWaterExclusive ||
            originalSession.UidValidity is { } priorEpoch && priorEpoch != uidValidity ||
            originalSession.HighWaterExclusive is { } priorHigh && priorHigh != highWaterExclusive ||
            throughUid != Math.Min(highWaterExclusive - 1L, originalSession.ScannedThroughUid + 256L) ||
            originalSnapshots.Count > ImapHistoryInput.MaximumUidSpan)
            throw new InvalidOperationException("This historical-header page does not belong to its exact original interval.");
        var captured = new ProviderMessageSnapshot[originalSnapshots.Count];
        var uids = new uint[captured.Length]; long headerBytes = 0; var recipientCount = 0;
        for (var index = 0; index < captured.Length; index++)
        {
            token.ThrowIfCancellationRequested();
            var item = originalSnapshots[index] ?? throw new ArgumentException("A historical-header snapshot is missing.");
            var summary = item.Summary ?? throw new ArgumentException("A historical-header summary is missing.");
            if (summary.AccountId != originalSession.Source.AccountId || summary.FolderId != originalSession.Source.LocalFolderId ||
                item.Location.FolderProviderPath != originalSession.Source.FolderProviderPath || item.Location.UidValidity != uidValidity ||
                summary.ProviderMessageId != item.Location.ProviderMessageId ||
                !uint.TryParse(item.Location.ProviderMessageId, NumberStyles.None, CultureInfo.InvariantCulture, out var uid) ||
                uid.ToString(CultureInfo.InvariantCulture) != item.Location.ProviderMessageId)
                throw new ArgumentException("A historical-header summary changed its original account, folder or UID.");
            ImapHistoryInput.Hex(summary.Id, 64);
            if (summary.To is null || summary.Cc is null || summary.To.Count < 0 || summary.Cc.Count < 0 ||
                summary.To.Count > 4096 - recipientCount || summary.Cc.Count > 4096 - recipientCount - summary.To.Count)
                throw new ArgumentException("The historical-header recipient page exceeds its funded bound.");
            recipientCount += summary.To.Count + summary.Cc.Count;
            // Borrow the actual original array-capture owner with no body/parts.
            var immutable = CaptureGenericMessageReferences(new MailMessage(summary, "", null, [], [], false), token).Message.Summary;
            foreach (var text in new[] { immutable.Id, immutable.AccountId, immutable.FolderId, immutable.From, immutable.Subject,
                immutable.BodyPreview, immutable.ThreadId, immutable.ProviderMessageId }.Concat(immutable.To).Concat(immutable.Cc))
            {
                if (text is null) continue;
                var length = Encoding.UTF8.GetByteCount(text);
                if (length > 16384 || length > 16 * 1024 * 1024 - headerBytes)
                    throw new ArgumentException("A historical-header page exceeds its funded text bound.");
                headerBytes += length;
            }
            captured[index] = item with { Summary = immutable }; uids[index] = uid;
        }
        var uidText = ImapHistoryInput.Uids(uids, originalSession.ScannedThroughUid, throughUid);
        var request = new ImapHistoryRequestIdentity(originalSession.SessionId, originalPageId, originalSession.Revision);
        return RunHistoricalWriteAsync(request, originalTransaction, async (connection, transaction, epoch, cancellation) =>
        {
            await RequireHistoricalOriginalAsync(connection, transaction, originalSession, epoch, originalOwner, cancellation);
            // Reserve a full possible decline cohort before the first summary mutation.
            await RequireHistoricalCapacityAsync(connection, transaction, 0, 1, captured.Length,
                checked(Encoding.UTF8.GetByteCount(uidText) + 256 + captured.Length * 4352L), cancellation);
            var decisions = new ProviderSnapshotDecision[captured.Length]; var applied = 0;
            var appliedRows = new List<ImapHistoryAppliedRow>(captured.Length);
            var exactPageEligible = true;
            for (var index = 0; index < captured.Length; index++)
            {
                var snapshot = captured[index];
                var decision = await ResolveProviderSnapshotAsync(connection, transaction, snapshot.Summary, snapshot.Location, cancellation);
                if (decision.Disposition == ProviderSnapshotDisposition.Applied)
                {
                    var summary = decision.Summary ?? throw new InvalidDataException("An Applied historical-header decision has no summary.");
                    if (!await UpsertSynchronizedSummaryAsync(connection, transaction, summary, providerIdentityResolved: true, cancellation))
                    {
                        if (!await ShouldSkipAbsentSummaryAsync(connection, transaction, summary.AccountId, summary.Id, cancellation))
                            throw new InvalidDataException("A declined historical header has no recognized original hold.");
                        decision = ProviderSnapshotDecision.Declined(ProviderSnapshotDisposition.ReviewAbsentQueuedOperation,
                            snapshot.Summary.AccountId, snapshot.Location, summary.Id);
                    }
                    else
                    {
                        await RefreshSynchronizedSummaryFtsAsync(connection, transaction, bulk: false, summary.Id, cancellation);
                        applied++;
                        // Capture the resolved stable ID only after its actual upsert.
                        // A pending local move or unverified row never makes the
                        // historical write itself fail merely to offer this view.
                        var stored = await ReadSummaryAsync(connection, summary.Id, cancellation, transaction);
                        var route = await ReadConfirmedProviderLocationAsync(connection, transaction,
                            originalSession.Source.AccountId, summary.Id, cancellation);
                        if (stored?.LocalIncarnationToken is not { Length: > 0 } rowToken ||
                            stored.AccountId != originalSession.Source.AccountId ||
                            stored.FolderId != originalSession.Source.LocalFolderId ||
                            stored.ProviderMessageId != snapshot.Location.ProviderMessageId ||
                            route is null || route.PendingOperationId is not null ||
                            route.PendingDestinationPath is not null ||
                            route.Location != snapshot.Location)
                            exactPageEligible = false;
                        else
                            appliedRows.Add(new ImapHistoryAppliedRow(uids[index], summary.Id, rowToken));
                    }
                }
                if (decision.Disposition != ProviderSnapshotDisposition.Applied)
                {
                    RequireExactDecline(decision, snapshot.Summary.AccountId, snapshot.Location);
                    if (decision.CandidateMessageId is { } candidate) ImapHistoryInput.Text(candidate);
                }
                decisions[index] = decision;
            }
            var now = HistoricalInstant(DateTimeOffset.UtcNow);
            await WriteLocalProfileRowAsync(connection, transaction, """
                INSERT INTO imap_history_intervals(session_id,page_id,row_kind,observed_uid,expected_revision,uid_validity,
                    high_water_exclusive,after_uid,through_uid,observed_uids,observed_count,applied_count,not_applied_count,observed_at)
                VALUES($session,$page,0,0,$revision,$epoch,$high,$after,$through,$uids,$count,$applied,$declined,$now);
                """, "The original historical-header page receipt was not retained.", cancellation,
                ("$session", originalSession.SessionId), ("$page", originalPageId), ("$revision", originalSession.Revision),
                ("$epoch", uidValidity), ("$high", highWaterExclusive), ("$after", originalSession.ScannedThroughUid),
                ("$through", throughUid), ("$uids", uidText), ("$count", captured.Length), ("$applied", applied),
                ("$declined", captured.Length - applied), ("$now", now));
            for (var index = 0; index < decisions.Length; index++)
            {
                var decision = decisions[index];
                if (decision.Disposition != ProviderSnapshotDisposition.Applied)
                    await WriteLocalProfileRowAsync(connection, transaction, """
                        INSERT INTO imap_history_intervals(session_id,page_id,row_kind,observed_uid,expected_revision,uid_validity,
                            high_water_exclusive,after_uid,through_uid,incoming_summary_id,decline_reason,candidate_message_id,parent_kind,parent_uid,observed_at)
                        VALUES($session,$page,1,$uid,$revision,$epoch,$high,$after,$through,$incoming,$reason,$candidate,0,0,$now);
                        """, "The original historical-header decline was not retained.", cancellation,
                        ("$session", originalSession.SessionId), ("$page", originalPageId), ("$uid", uids[index]),
                        ("$revision", originalSession.Revision), ("$epoch", uidValidity), ("$high", highWaterExclusive),
                        ("$after", originalSession.ScannedThroughUid), ("$through", throughUid),
                        ("$incoming", captured[index].Summary.Id), ("$reason", decision.Disposition.ToString()),
                        ("$candidate", decision.CandidateMessageId), ("$now", now));
            }
            // Resolution annotates the old immutable receipt only after the new
            // page's actual decisions are complete; a missing UID never resolves it.
            for (var index = 0; index < decisions.Length; index++)
                if (decisions[index].Disposition == ProviderSnapshotDisposition.Applied)
                    await ExecuteNonQueryAsync(connection, """
                        UPDATE imap_history_intervals SET resolution_page_id=$page,resolution_kind=0,resolution_uid=0
                        WHERE session_id=$session AND row_kind=1 AND resolution_page_id IS NULL AND observed_uid=$uid
                          AND uid_validity=$epoch AND high_water_exclusive=$high AND expected_revision<$revision;
                        """, cancellation, transaction, ("$page", originalPageId), ("$session", originalSession.SessionId),
                        ("$uid", uids[index]), ("$epoch", uidValidity), ("$high", highWaterExclusive), ("$revision", originalSession.Revision));
            var unresolved = await HistoricalUnresolvedAsync(connection, transaction, originalSession.SessionId, cancellation);
            var through = unresolved == 0 ? throughUid : originalSession.ScannedThroughUid;
            var phase = unresolved != 0 ? ImapHistoryPhase.Held : through == highWaterExclusive - 1
                ? ImapHistoryPhase.ExhaustedAsObserved : ImapHistoryPhase.Ready;
            await AdvanceHistoricalSessionAsync(connection, transaction, originalSession, uidValidity, highWaterExclusive, through, phase, cancellation);
            var settled = await RequireHistoricalSessionAsync(connection, transaction, originalSession.SessionId, cancellation);
            await ReadAllHistoricalLedgerAsync(connection, transaction, cancellation, epoch);
            var localGeneration = await ScalarAsync<string>(connection,
                "SELECT generation FROM account_removal_generations WHERE account_id=$account COLLATE BINARY;",
                cancellation, transaction, ("$account", originalSession.Source.AccountId));
            // A later UID in this same page may have resolved to an earlier
            // stable ID. Reobserve every final route after all upserts; aliases
            // never turn an Applied count into a distinct visible-row count.
            if (appliedRows.Select(row => row.MessageId).Distinct(StringComparer.Ordinal).Count() != appliedRows.Count)
                exactPageEligible = false;
            if (exactPageEligible)
                foreach (var row in appliedRows)
                {
                    var stored = await ReadSummaryAsync(connection, row.MessageId, cancellation, transaction);
                    var route = await ReadConfirmedProviderLocationAsync(connection, transaction,
                        originalSession.Source.AccountId, row.MessageId, cancellation);
                    var uid = row.ObservedUid.ToString(CultureInfo.InvariantCulture);
                    if (stored is null || stored.AccountId != originalSession.Source.AccountId ||
                        stored.FolderId != originalSession.Source.LocalFolderId ||
                        stored.ProviderMessageId != uid || stored.LocalIncarnationToken != row.LocalIncarnationToken ||
                        route is null || route.PendingOperationId is not null ||
                        route.PendingDestinationPath is not null ||
                        route.Location.FolderProviderPath != originalSession.Source.FolderProviderPath ||
                        route.Location.ProviderMessageId != uid || route.Location.UidValidity != uidValidity)
                    { exactPageEligible = false; break; }
                }
            return new ImapHistoryWriteResult(request, settled, captured.Length, applied,
                captured.Length - applied, unresolved)
            {
                AppliedPage = exactPageEligible && applied > 0 && appliedRows.Count == applied &&
                    !string.IsNullOrWhiteSpace(localGeneration)
                    ? new ImapHistoryAppliedPage(localGeneration!, Array.AsReadOnly(appliedRows.ToArray()))
                    : null
            };
        }, token);
    }

    public Task<PageResult<MailMessageSummary>?> ReadExactAppliedPageAsync(ImapHistoryWriteResult original,
        ImapHistoryTransactionObservation originalTransaction, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(original);
        ImapHistoryInput.Session(original.Session);
        var source = original.Session.Source;
        var page = original.AppliedPage;
        if (original.Request.PageId is not { } pageId || page is null ||
            original.Request.SessionId != original.Session.SessionId ||
            original.Session.Revision != original.Request.ExpectedRevision + 1 ||
            original.Session.UidValidity is not > 0 ||
            original.Applied is < 1 or > ImapHistoryInput.MaximumUidSpan ||
            page.Rows.Count != original.Applied ||
            !Guid.TryParseExact(page.LocalAccountGeneration, "N", out var generation) ||
            generation == Guid.Empty ||
            page.Rows.Any(row => row is null || row.ObservedUid == 0 ||
                string.IsNullOrWhiteSpace(row.MessageId) ||
                !Guid.TryParseExact(row.LocalIncarnationToken, "N", out var rowGeneration) ||
                rowGeneration == Guid.Empty) ||
            page.Rows.Select(row => row.MessageId).Distinct(StringComparer.Ordinal).Count() != page.Rows.Count ||
            page.Rows.Select(row => row.ObservedUid).Distinct().Count() != page.Rows.Count)
            throw new InvalidDataException("The returned historical page has no exact local row cohort.");
        ImapHistoryInput.Hex(pageId);
        var rows = page.Rows.ToArray(); // Freeze caller-owned collections before first await.
        return RunHistoricalReadAsync<PageResult<MailMessageSummary>?>(async (connection, transaction, epoch, cancellation) =>
        {
            var observedUids = await ScalarAsync<string>(connection, """
                SELECT observed_uids FROM imap_history_intervals
                WHERE session_id=$session COLLATE BINARY AND page_id=$page COLLATE BINARY
                  AND row_kind=0 AND expected_revision=$revision
                  AND uid_validity=$uid_validity AND observed_count=$observed AND applied_count=$applied;
                """, cancellation, transaction, ("$session", original.Request.SessionId),
                ("$page", pageId), ("$revision", original.Request.ExpectedRevision),
                ("$uid_validity", original.Session.UidValidity.Value),
                ("$observed", original.Observed), ("$applied", original.Applied));
            if (observedUids is null || rows.Any(row =>
                !observedUids.Contains("," + row.ObservedUid.ToString(CultureInfo.InvariantCulture) + ",",
                    StringComparison.Ordinal)))
                throw new InvalidDataException("The returned page does not match its original saved interval.");
            if (source.ProfileEpoch != epoch || await ScalarAsync<long>(connection, """
                SELECT EXISTS(SELECT 1 FROM accounts a
                  JOIN account_removal_generations g ON g.account_id=a.id COLLATE BINARY
                  JOIN folders f ON f.account_id=a.id COLLATE BINARY
                  WHERE a.id=$account COLLATE BINARY AND a.account_incarnation_id=$incarnation COLLATE BINARY
                    AND a.is_enabled=1 AND a.provider_kind=$kind COLLATE BINARY
                    AND g.generation=$generation COLLATE BINARY
                    AND NOT EXISTS(SELECT 1 FROM account_removal_intents removal
                                   WHERE removal.account_id=a.id COLLATE BINARY)
                    AND NOT EXISTS(SELECT 1 FROM restored_account_reservations restored
                                   WHERE restored.account_id=a.id COLLATE BINARY)
                    AND f.id=$folder COLLATE BINARY AND f.provider_path=$path COLLATE BINARY);
                """, cancellation, transaction,
                ("$account", source.AccountId), ("$incarnation", source.AccountIncarnationId),
                ("$kind", MailProviderKind.ImapSmtp.ToString()),
                ("$generation", page.LocalAccountGeneration),
                ("$folder", source.LocalFolderId), ("$path", source.FolderProviderPath)) != 1)
                return null; // Known changed source, after this read transaction settles.
            var allSessions = await ReadAllHistoricalLedgerAsync(connection, transaction, cancellation, epoch);
            var currentSession = allSessions.Sessions.SingleOrDefault(session =>
                session.SessionId == original.Session.SessionId);
            if (currentSession is null) return null;
            var stoppedPhase = original.UnresolvedDeclines != 0 ? ImapHistoryPhase.Held :
                original.Session.Phase == ImapHistoryPhase.ExhaustedAsObserved
                    ? ImapHistoryPhase.ExhaustedAsObserved : ImapHistoryPhase.Paused;
            var samePageRevision = currentSession.Revision == original.Session.Revision &&
                currentSession.Phase == original.Session.Phase;
            var oneOriginalStop = currentSession.Revision == original.Session.Revision + 1 &&
                currentSession.Phase == stoppedPhase;
            if (currentSession.Source != source ||
                currentSession.TargetActivation != ImapHistoryTargetActivation.LocalOriginal ||
                (!samePageRevision && !oneOriginalStop) ||
                currentSession.CreatedAt != original.Session.CreatedAt ||
                currentSession.UpdatedAt < original.Session.UpdatedAt ||
                currentSession.UidValidity != original.Session.UidValidity ||
                currentSession.HighWaterExclusive != original.Session.HighWaterExclusive ||
                currentSession.ScannedThroughUid != original.Session.ScannedThroughUid)
                return null;
            // The only supported intervening revision without a PageHeader is
            // one original Stop/Pause with its exact resulting phase. A later
            // committed page replaces this witness as the session's last page.
            if (await ScalarAsync<long>(connection, """
                SELECT EXISTS(SELECT 1 FROM imap_history_intervals
                  WHERE session_id=$session COLLATE BINARY AND row_kind=0
                    AND expected_revision >= $after_page);
                """, cancellation, transaction,
                ("$session", original.Session.SessionId),
                ("$after_page", original.Session.Revision)) != 0)
                return null;
            var summaries = new List<MailMessageSummary>(rows.Length);
            foreach (var witness in rows)
            {
                cancellation.ThrowIfCancellationRequested();
                var summary = await ReadSummaryAsync(connection, witness.MessageId, cancellation, transaction);
                var route = await ReadConfirmedProviderLocationAsync(connection, transaction,
                    source.AccountId, witness.MessageId, cancellation);
                var expectedUid = witness.ObservedUid.ToString(CultureInfo.InvariantCulture);
                if (summary is null || summary.AccountId != source.AccountId ||
                    summary.FolderId != source.LocalFolderId ||
                    summary.ProviderMessageId != expectedUid ||
                    summary.LocalIncarnationToken != witness.LocalIncarnationToken ||
                    route is null || route.PendingOperationId is not null ||
                    route.PendingDestinationPath is not null ||
                    route.Location.FolderProviderPath != source.FolderProviderPath ||
                    route.Location.ProviderMessageId != expectedUid ||
                    route.Location.UidValidity != original.Session.UidValidity)
                    return null;
                summaries.Add(summary);
            }
            summaries.Sort(static (left, right) =>
            {
                var date = right.Date.CompareTo(left.Date);
                return date != 0 ? date : string.CompareOrdinal(left.Id, right.Id);
            });
            return new PageResult<MailMessageSummary>(Array.AsReadOnly(summaries.ToArray()),
                0, summaries.Count, summaries.Count, false);
        }, token, originalTransaction);
    }

    private Task<T> RunHistoricalReadAsync<T>(Func<SqliteConnection, SqliteTransaction, string, CancellationToken, Task<T>> body, CancellationToken token,
        ImapHistoryTransactionObservation original)
    {
        RequireNewHistoricalTransaction(original);
        return RunLocalProfileTransactionAsync(false, body, token, null, static (_, _) => null,
            static first => first, "The original profile identity is unavailable for historical headers.", historicalHeaders: original);
    }

    private static void RequireNewHistoricalTransaction(ImapHistoryTransactionObservation original)
    {
        ArgumentNullException.ThrowIfNull(original);
        if (original.Invoked) throw new InvalidOperationException("A historical-header transaction observation cannot be reused for another original request.");
        original.Invoked = true;
    }

    private Task<ImapHistoryWriteResult> RunHistoricalWriteAsync(ImapHistoryRequestIdentity request, ImapHistoryTransactionObservation original,
        Func<SqliteConnection, SqliteTransaction, string, CancellationToken, Task<ImapHistoryWriteResult>> body, CancellationToken token)
    {
        RequireNewHistoricalTransaction(original);
        return RunLocalProfileTransactionAsync(true, body, token, null,
            static (result, failures) => new ImapHistoryAcknowledgedCleanupException(result, failures),
            first => new ImapHistoryCommitUncertainException(request, first, original),
            "The original profile identity is unavailable for historical headers.", historicalHeaders: original);
    }

    private async Task RequireHistoricalSourceAsync(SqliteConnection connection, SqliteTransaction transaction,
        ImapHistorySource source, string epoch, ProviderAccountWriterLease originalOwner, CancellationToken token)
    {
        ImapHistoryInput.Source(source); originalOwner.RequireRetainedOperation(AccountWriter, source.AccountId);
        if (source.ProfileEpoch != epoch || await ScalarAsync<long>(connection, """
            SELECT EXISTS(SELECT 1 FROM accounts a JOIN folders f ON f.account_id=a.id COLLATE BINARY
                WHERE a.id=$account COLLATE BINARY AND a.account_incarnation_id=$incarnation COLLATE BINARY AND a.is_enabled=1 AND
                  a.provider_kind=$kind COLLATE BINARY AND f.id=$folder COLLATE BINARY AND f.provider_path=$path COLLATE BINARY);
            """, token, transaction, ("$account", source.AccountId), ("$incarnation", source.AccountIncarnationId),
            ("$folder", source.LocalFolderId), ("$path", source.FolderProviderPath), ("$kind", MailProviderKind.ImapSmtp.ToString())) != 1)
            throw new InvalidOperationException("The original historical-header profile/account/folder association is no longer current.");
    }

    private async Task RequireHistoricalOriginalAsync(SqliteConnection connection, SqliteTransaction transaction,
        ImapHistorySession original, string epoch, ProviderAccountWriterLease owner, CancellationToken token)
    {
        await RequireHistoricalSourceAsync(connection, transaction, original.Source, epoch, owner, token);
        var all = await ReadAllHistoricalLedgerAsync(connection, transaction, token, epoch);
        var current = all.Sessions.SingleOrDefault(session => session.SessionId == original.SessionId)
            ?? throw new InvalidDataException("The original historical-header session is missing.");
        if (current != original || original.TargetActivation != ImapHistoryTargetActivation.LocalOriginal || original.Revision >= long.MaxValue - 1)
            throw new InvalidOperationException("The original historical-header session changed or is inert imported history.");
    }

    private static Task AdvanceHistoricalSessionAsync(SqliteConnection connection, SqliteTransaction transaction, ImapHistorySession original,
        uint? epoch, uint? high, uint through, ImapHistoryPhase phase, CancellationToken token) =>
        WriteLocalProfileRowAsync(connection, transaction, """
            UPDATE imap_history_sessions SET revision=revision+1,phase=$phase,uid_validity=$epoch,high_water_exclusive=$high,
                scanned_through_uid=$through,updated_at=max(updated_at,$now) WHERE session_id=$id COLLATE BINARY AND revision=$revision AND target_activation=0;
            """, "The original historical-header session CAS did not apply.", token,
            ("$id", original.SessionId), ("$revision", original.Revision), ("$phase", (int)phase), ("$epoch", epoch),
            ("$high", high), ("$through", through), ("$now", HistoricalInstant(DateTimeOffset.UtcNow)));

    private static async Task<long> HistoricalUnresolvedAsync(SqliteConnection connection, SqliteTransaction transaction, string id, CancellationToken token)
    {
        var count = await ScalarAsync<long>(connection, "SELECT count(*) FROM imap_history_intervals WHERE session_id=$id AND row_kind=1 AND resolution_page_id IS NULL;", token, transaction, ("$id", id));
        if (count is < 0 or > ImapHistoryInput.MaximumDeclines) throw new InvalidDataException("Historical-header decline count is invalid.");
        return count;
    }

    private static async Task RequireHistoricalCapacityAsync(SqliteConnection connection, SqliteTransaction transaction,
        int sessions, int pages, int declines, long extraBytes, CancellationToken token)
    {
        var existingSessions = await ScalarAsync<long>(connection, "SELECT count(*) FROM imap_history_sessions;", token, transaction);
        var existingPages = await ScalarAsync<long>(connection, "SELECT count(*) FROM imap_history_intervals WHERE row_kind=0;", token, transaction);
        var existingDeclines = await ScalarAsync<long>(connection, "SELECT count(*) FROM imap_history_intervals WHERE row_kind=1;", token, transaction);
        var allRows = await ScalarAsync<long>(connection, "SELECT count(*) FROM imap_history_intervals;", token, transaction);
        var bytes = await ScalarAsync<long>(connection, """
            SELECT (SELECT coalesce(sum(length(CAST(session_id AS BLOB))+length(CAST(source_profile_epoch AS BLOB))+length(CAST(account_id AS BLOB))+
                length(CAST(account_incarnation_id AS BLOB))+length(CAST(local_folder_id AS BLOB))+length(CAST(folder_provider_path AS BLOB))+
                length(CAST(writer_generation AS BLOB))+length(CAST(created_at AS BLOB))+length(CAST(updated_at AS BLOB))),0) FROM imap_history_sessions) +
              (SELECT coalesce(sum(length(CAST(session_id AS BLOB))+length(CAST(page_id AS BLOB))+coalesce(length(CAST(observed_uids AS BLOB)),0)+
                coalesce(length(CAST(incoming_summary_id AS BLOB)),0)+coalesce(length(CAST(decline_reason AS BLOB)),0)+coalesce(length(CAST(candidate_message_id AS BLOB)),0)+
                coalesce(length(CAST(resolution_page_id AS BLOB)),0)+length(CAST(observed_at AS BLOB))),0) FROM imap_history_intervals);
            """, token, transaction);
        if (allRows != existingPages + existingDeclines || existingSessions < 0 || existingSessions + sessions > ImapHistoryInput.MaximumSessions || existingPages < 0 || existingPages + pages > ImapHistoryInput.MaximumPages ||
            existingDeclines < 0 || existingDeclines + declines > ImapHistoryInput.MaximumDeclines || bytes < 0 || extraBytes < 0 || bytes > ImapHistoryInput.MaximumMetadataBytes - extraBytes)
            throw new InvalidOperationException("Retained historical-header metadata reached its bounded capacity. Existing receipts remain retained; no request is silently truncated.");
    }

    private static async Task<IReadOnlyList<ImapHistorySession>> ReadHistoricalSessionsAsync(SqliteConnection connection, SqliteTransaction transaction,
        string predicate, CancellationToken token, params (string Name, object? Value)[] values)
    {
        await RequireHistoricalCapacityAsync(connection, transaction, 0, 0, 0, 0, token);
        SqliteCommand? command = null; SqliteDataReader? reader = null; Exception? first = null;
        var rows = new List<ImapHistorySession>();
        try
        {
            command = CreateCommand(connection, "SELECT " + HistoricalSessionProjection + " FROM imap_history_sessions " + predicate + ";", transaction);
            foreach (var value in values) AddParameter(command, value.Name, value.Value);
            reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(token));
            while (await reader.ReadAsync(token))
            {
                if (rows.Count >= ImapHistoryInput.MaximumSessions) throw new InvalidDataException("Stored historical-header sessions exceed their bound.");
                var i = 0;
                string Text(int maximum) { var value = LocalProfileStoredText(reader, i, maximum); i += 3; return value; }
                long? Integer(bool nullable = false)
                {
                    var kind = reader.GetString(i + 1); long? value;
                    if (kind == "null" && nullable) value = null;
                    else if (kind == "integer") value = reader.GetInt64(i);
                    else throw new InvalidDataException("A historical-header scalar has the wrong stored type.");
                    i += 2; return value;
                }
                var id = Text(32); var source = new ImapHistorySource(Text(32), Text(4096), Text(32), Text(4096), Text(4096), Text(32));
                var activation = (ImapHistoryTargetActivation)checked((int)Integer()!.Value); var revision = Integer()!.Value;
                var phase = (ImapHistoryPhase)checked((int)Integer()!.Value); var uid = Integer(true); var high = Integer(true);
                var through = checked((uint)Integer()!.Value); var created = ParseHistoricalInstant(Text(28)); var updated = ParseHistoricalInstant(Text(28));
                var row = new ImapHistorySession(id, source, activation, revision, phase, uid is null ? null : checked((uint)uid.Value),
                    high is null ? null : checked((uint)high.Value), through, created, updated);
                ImapHistoryInput.Session(row); rows.Add(row);
            }
        }
        catch (Exception error) { first = error; ProfileMutationDomain.RecordCurrentBodyFailure(error); }
        finally
        {
            if (reader is not null) try { await RetireProfileSqlResourceAsync(reader); } catch (Exception error) { first ??= error; }
            if (command is not null) try { await RetireProfileSqlResourceAsync(command); } catch (Exception error) { first ??= error; }
        }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        return rows.AsReadOnly();
    }

    private static async Task<ImapHistorySession> RequireHistoricalSessionAsync(SqliteConnection connection, SqliteTransaction transaction, string id, CancellationToken token)
    {
        var rows = await ReadHistoricalSessionsAsync(connection, transaction, "WHERE session_id=$id COLLATE BINARY", token, ("$id", id));
        return rows.Count == 1 ? rows[0] : throw new InvalidOperationException("The original historical-header session is unavailable.");
    }
    private static long HistoricalSourceBytes(ImapHistorySource source) => new[] { source.ProfileEpoch, source.AccountId, source.AccountIncarnationId,
        source.LocalFolderId, source.FolderProviderPath, source.WriterGeneration }.Sum(text => (long)Encoding.UTF8.GetByteCount(text));
    private static string HistoricalInstant(DateTimeOffset value) => ImapHistoryLedgerPolicy.Timestamp(value.ToUniversalTime());
    private static DateTimeOffset ParseHistoricalInstant(string value) => ImapHistoryLedgerPolicy.ParseTimestamp(value);

    private static readonly string[] HistoricalIntervalTextColumns =
        ["session_id", "page_id", "observed_uids", "incoming_summary_id", "decline_reason", "candidate_message_id", "resolution_page_id", "observed_at"];
    private static readonly string[] HistoricalIntervalIntegerColumns =
        ["row_kind", "observed_uid", "expected_revision", "uid_validity", "high_water_exclusive", "after_uid", "through_uid",
         "observed_count", "applied_count", "not_applied_count", "parent_kind", "parent_uid", "resolution_kind", "resolution_uid"];
    private static readonly string HistoricalIntervalProjection = string.Join(",", HistoricalIntervalTextColumns.Select(name =>
        name + ",typeof(" + name + ") AS " + name + "_type,length(CAST(" + name + " AS BLOB)) AS " + name + "_length").Concat(
        HistoricalIntervalIntegerColumns.Select(name => name + ",typeof(" + name + ") AS " + name + "_type")));

    private static async Task<IReadOnlyList<ImapHistoryIntervalRecord>> ReadHistoricalLedgerAsync(SqliteConnection connection,
        SqliteTransaction transaction, string sessionId, CancellationToken token)
    {
        await RequireHistoricalCapacityAsync(connection, transaction, 0, 0, 0, 0, token);
        SqliteCommand? command = null; SqliteDataReader? reader = null; Exception? first = null;
        var records = new List<ImapHistoryIntervalRecord>();
        try
        {
            command = CreateCommand(connection, "SELECT " + HistoricalIntervalProjection +
                " FROM imap_history_intervals WHERE session_id=$session COLLATE BINARY ORDER BY expected_revision,page_id,row_kind,observed_uid;", transaction);
            AddParameter(command, "$session", sessionId);
            reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(token));
            while (await reader.ReadAsync(token))
            {
                if (records.Count >= ImapHistoryInput.MaximumPages + ImapHistoryInput.MaximumDeclines)
                    throw new InvalidDataException("Stored historical-header ledger exceeds its bound.");
                string? Text(string name, int maximum, bool optional = false)
                {
                    var kind = reader.GetString(reader.GetOrdinal(name + "_type"));
                    if (optional && kind == "null") return null;
                    if (kind != "text") throw new InvalidDataException("A historical ledger text field has the wrong stored type.");
                    var length = reader.GetInt64(reader.GetOrdinal(name + "_length"));
                    if (length is < 1 || length > maximum) throw new InvalidDataException("A historical ledger text field exceeds its bound.");
                    return reader.GetString(reader.GetOrdinal(name));
                }
                long? Integer(string name, bool optional = false)
                {
                    var kind = reader.GetString(reader.GetOrdinal(name + "_type"));
                    if (optional && kind == "null") return null;
                    if (kind != "integer") throw new InvalidDataException("A historical ledger scalar has the wrong stored type.");
                    return reader.GetInt64(reader.GetOrdinal(name));
                }
                uint? OptionalUid(string name) => Integer(name, true) is { } value ? checked((uint)value) : null;
                int? OptionalCount(string name) => Integer(name, true) is { } value ? checked((int)value) : null;
                var record = new ImapHistoryIntervalRecord(Text("session_id", 32)!, Text("page_id", 32)!,
                    (ImapHistoryIntervalKind)checked((int)Integer("row_kind")!.Value), checked((uint)Integer("observed_uid")!.Value),
                    Integer("expected_revision")!.Value, checked((uint)Integer("uid_validity")!.Value), checked((uint)Integer("high_water_exclusive")!.Value),
                    checked((uint)Integer("after_uid")!.Value), checked((uint)Integer("through_uid")!.Value), Text("observed_uids", 2817, true),
                    OptionalCount("observed_count"), OptionalCount("applied_count"), OptionalCount("not_applied_count"), Text("incoming_summary_id", 64, true),
                    Text("decline_reason", 64, true), Text("candidate_message_id", 4096, true), OptionalCount("parent_kind"), OptionalUid("parent_uid"),
                    Text("resolution_page_id", 32, true), OptionalCount("resolution_kind"), OptionalUid("resolution_uid"), ParseHistoricalInstant(Text("observed_at", 28)!));
                ImapHistoryLedgerPolicy.ValidateRecord(record); records.Add(record);
            }
        }
        catch (Exception error) { first = error; ProfileMutationDomain.RecordCurrentBodyFailure(error); }
        finally
        {
            if (reader is not null) try { await RetireProfileSqlResourceAsync(reader); } catch (Exception error) { first ??= error; }
            if (command is not null) try { await RetireProfileSqlResourceAsync(command); } catch (Exception error) { first ??= error; }
        }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        return records.AsReadOnly();
    }

    private static async Task<(IReadOnlyList<ImapHistorySession> Sessions, IReadOnlyList<ImapHistoryIntervalRecord> Records)>
        ReadAllHistoricalLedgerAsync(SqliteConnection connection, SqliteTransaction transaction, CancellationToken token, string? originalProfileEpoch = null)
    {
        // Global counts and native encoded lengths precede the first string/row
        // materialization. Each selected session reuses the exact product parser.
        await RequireHistoricalCapacityAsync(connection, transaction, 0, 0, 0, 0, token);
        var sessions = await ReadHistoricalSessionsAsync(connection, transaction, "ORDER BY session_id", token);
        var records = new List<ImapHistoryIntervalRecord>();
        foreach (var session in sessions) records.AddRange(await ReadHistoricalLedgerAsync(connection, transaction, session.SessionId, token));
        var actualIntervalCount = await ScalarAsync<long>(connection, "SELECT count(*) FROM imap_history_intervals;", token, transaction);
        if (actualIntervalCount != records.Count)
            throw new InvalidDataException("The historical-header ledger contains an orphan or unobserved interval record.");
        ImapHistoryLedgerPolicy.ValidateWholeLedger(sessions, records, originalProfileEpoch);
        return (sessions, records.AsReadOnly());
    }
}
