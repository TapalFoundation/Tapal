using System.Globalization;
using System.Text;
using Microsoft.Data.Sqlite;
using Tapal.Core.Domain;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    public async Task<ImapDestinationScanPageResult> ApplyUnselectedImapDestinationScanPageAsync(
        ProviderAccountWriterLease owner, ImapDestinationScanPageRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(owner);
        var captured = CaptureImapDestinationScanPage(request, cancellationToken);
        var start = request.Start;
        // The selected caller must re-admit the exact current configuration and
        // provider observation under this same retained writer. This store can
        // bind persisted evidence but cannot read encrypted account settings.
        using var operation = owner.RetainOperation(AccountWriter, start.Request.AccountId);
        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical1 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical1.EnterLifecycleExecution();
        try
        {
            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical2 = RetainProfileSqlResource(connection);
            try
            {
                var transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: false));
                using var profilePhysical3 = RetainProfileSqlResourceSynchronously(transaction);
                try
                {

                    var retained = await ReadImapDestinationScanStartAsync(connection, transaction,
                        start.Request.AccountId, start.Request.MessageId, cancellationToken);
                    if (retained != start)
                        return new(ImapDestinationScanPageOutcome.NotEligible, 0);
                    var destinationFolder = await ReadImapDestinationScanFolderAsync(connection, transaction,
                        start, cancellationToken);
                    // A complete provider interval may legitimately contain zero summaries.
                    // Bind its observed mailbox even then, before a page can advance.
                    if (destinationFolder is null ||
                        request.ObservedDestinationFolderProviderPath != destinationFolder.Value.ProviderPath)
                        return new(ImapDestinationScanPageOutcome.NotEligible, 0);

        var previous = await ScalarAsync<long>(connection, """
            SELECT COALESCE(MAX(through_uid),0) FROM imap_destination_scan_pages
            WHERE scan_generation IS $scan;
            """, cancellationToken, transaction, ("$scan", start.ScanGeneration));
                    var persistedThrough = checked((uint)previous);
                    if (persistedThrough != request.RequestedAfterUid)
                        return new(ImapDestinationScanPageOutcome.Stale, persistedThrough);

                    var applied = 0;
                    var notApplied = 0;
                    foreach (var snapshot in captured)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (snapshot.Summary.FolderId != destinationFolder.Value.Id ||
                            snapshot.Location.FolderProviderPath != destinationFolder.Value.ProviderPath)
                            throw new InvalidOperationException("The IMAP scan summary does not belong to the exact destination folder.");
                        var decision = await ResolveProviderSnapshotAsync(connection, transaction,
                            snapshot.Summary, snapshot.Location, cancellationToken);
                        if (decision.Disposition == ProviderSnapshotDisposition.Applied)
                        {
                            var summary = decision.Summary ?? throw new InvalidOperationException(
                                "An applied IMAP scan identity has no resolved summary.");
                            if (!await UpsertSynchronizedSummaryAsync(connection, transaction, summary,
                                    providerIdentityResolved: true, cancellationToken))
                            {
                                if (!await ShouldSkipAbsentSummaryAsync(connection, transaction,
                                        summary.AccountId, summary.Id, cancellationToken))
                                    throw new InvalidOperationException("A declined IMAP scan summary has no queued-operation hold.");
                                decision = ProviderSnapshotDecision.Declined(
                                    ProviderSnapshotDisposition.ReviewAbsentQueuedOperation,
                                    snapshot.Summary.AccountId, snapshot.Location, summary.Id);
                            }
                            else
                            {
                                await RefreshSynchronizedSummaryFtsAsync(connection, transaction,
                                    bulk: false, summary.Id, cancellationToken);
                                applied = checked(applied + 1);
                            }
                        }
                        if (decision.Disposition != ProviderSnapshotDisposition.Applied)
                        {
                            RequireExactDecline(decision, snapshot.Summary.AccountId, snapshot.Location);
                            notApplied = checked(notApplied + 1);
                        }
                        var publicOutcome = ToPublicOutcome(decision);
                        if ((publicOutcome == ProviderSummaryIngestOutcome.Applied) !=
                            (decision.Disposition == ProviderSnapshotDisposition.Applied))
                            throw new InvalidOperationException("The IMAP scan decision has an inconsistent outcome.");
                        RequireImapDestinationScanCandidate(decision.CandidateMessageId);
            var insertDecision = CreateCommand(connection, """
                INSERT INTO imap_destination_scan_page_decisions(scan_generation,through_uid,observed_uid,
                    incoming_summary_id,disposition,candidate_message_id)
                VALUES($scan,$through,$uid,$incoming,$disposition,$candidate);
                """, transaction);
                        await using var profilePhysical4 = RetainProfileSqlResource(insertDecision);
                        try
                        {
                            AddParameter(insertDecision, "$scan", start.ScanGeneration);
                            AddParameter(insertDecision, "$through", request.ScannedThroughUid);
                            AddParameter(insertDecision, "$uid", uint.Parse(snapshot.Location.ProviderMessageId,
                                NumberStyles.None, CultureInfo.InvariantCulture));
                            AddParameter(insertDecision, "$incoming", snapshot.Summary.Id);
                            AddParameter(insertDecision, "$disposition", decision.Disposition.ToString());
                            AddParameter(insertDecision, "$candidate", decision.CandidateMessageId);
                            if (await insertDecision.ExecuteNonQueryAsync(cancellationToken) != 1)
                                throw new InvalidDataException("An IMAP scan decision was not retained exactly once.");

                        }
                        catch (Exception profileBodyFailure)
                        {profilePhysical4.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                    }

                    {
            var insertPage = CreateCommand(connection, """
            INSERT INTO imap_destination_scan_pages(scan_generation,after_uid,through_uid,
                requested_uid_span,observed_count,applied_count,not_applied_count,committed_at_utc)
            VALUES($scan,$after,$through,$span,$observed,$applied,$notApplied,$committed);
            """, transaction);
                        await using var profilePhysical5 = RetainProfileSqlResource(insertPage);
                        try
                        {
                            AddParameter(insertPage, "$scan", start.ScanGeneration);
                            AddParameter(insertPage, "$after", request.RequestedAfterUid);
                            AddParameter(insertPage, "$through", request.ScannedThroughUid);
                            AddParameter(insertPage, "$span", request.RequestedUidSpan);
                            AddParameter(insertPage, "$observed", captured.Length);
                            AddParameter(insertPage, "$applied", applied);
                            AddParameter(insertPage, "$notApplied", notApplied);
                            AddParameter(insertPage, "$committed", FormatInstant(DateTimeOffset.UtcNow));
                            if (await insertPage.ExecuteNonQueryAsync(cancellationToken) != 1)
                                throw new InvalidDataException("An IMAP scan page was not committed exactly once.");
                        }
                        catch (Exception profileBodyFailure)
                        {profilePhysical5.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                    }
                    await transaction.CommitAsync(cancellationToken);
                    return new(ImapDestinationScanPageOutcome.Committed, request.ScannedThroughUid, applied, notApplied);

                }
                catch (Exception profileBodyFailure)
                {profilePhysical3.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

            }
            catch (Exception profileBodyFailure)
            {profilePhysical2.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical1.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    private static async Task<(string Id, string ProviderPath)?> ReadImapDestinationScanFolderAsync(SqliteConnection connection,
        SqliteTransaction transaction, ImapDestinationScanStart start, CancellationToken ct)
    {
        var command = CreateCommand(connection, """
            SELECT folder.id,intent.destination_folder_path FROM imap_destination_scan_intents intent
            JOIN accounts account ON account.id=intent.account_id
            JOIN messages message ON message.account_id=intent.account_id
                AND message.id=intent.message_id
            JOIN folders folder ON folder.account_id=intent.account_id
                AND folder.provider_path=intent.destination_folder_path
            WHERE intent.account_id IS $account AND intent.message_id IS $message
                AND intent.scan_token IS $intent
                AND intent.writer_generation IS $generation
                AND account.provider_kind='ImapSmtp'
                AND intent.account_incarnation_id IS NOT NULL
                AND account.account_incarnation_id IS intent.account_incarnation_id
                AND typeof(account.is_enabled)='integer' AND account.is_enabled=1;
            """, transaction);
        await using var profilePhysical6 = RetainProfileSqlResource(command);
        try
        {
            AddParameter(command, "$account", start.Request.AccountId);
            AddParameter(command, "$message", start.Request.MessageId);
            AddParameter(command, "$intent", start.Request.IntentScanToken);
            AddParameter(command, "$generation", start.Request.AdmittedWriterGeneration);
            var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(ct));
            await using var profilePhysical7 = RetainProfileSqlResource(reader);
            try
            {
                if (!await reader.ReadAsync(ct)) return null;
                var folder = (Id: reader.GetString(0), ProviderPath: reader.GetString(1));
                if (await reader.ReadAsync(ct)) return null;
                return folder;

            }
            catch (Exception profileBodyFailure)
            {profilePhysical7.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical6.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    private static ProviderMessageSnapshot[] CaptureImapDestinationScanPage(
        ImapDestinationScanPageRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Start);
        ArgumentNullException.ThrowIfNull(request.Summaries);
        ValidateImapDestinationScanStartRequest(request.Start.Request);
        RequireImapSeparationText(request.ObservedDestinationFolderProviderPath);
        RequireImapSeparationGeneration(request.Start.ScanGeneration);
        if (request.RequestedUidSpan is < 1 or > 256 ||
            request.RequestedAfterUid >= request.Start.Request.HighWaterExclusive)
            throw new ArgumentOutOfRangeException(nameof(request), "The IMAP scan page needs a bounded incomplete UID interval.");
        var through = (uint)Math.Min((ulong)request.Start.Request.HighWaterExclusive - 1,
            (ulong)request.RequestedAfterUid + (uint)request.RequestedUidSpan);
        if (through <= request.RequestedAfterUid || request.ScannedThroughUid != through ||
            request.Summaries.Count > request.RequestedUidSpan)
            throw new ArgumentException("The IMAP scan page does not advance the exact bounded UID interval.", nameof(request));
        var captured = new ProviderMessageSnapshot[request.Summaries.Count];
        var previousUid = request.RequestedAfterUid;
        for (var index = 0; index < captured.Length; index++)
        {
            ct.ThrowIfCancellationRequested();
            var snapshot = request.Summaries[index] ?? throw new ArgumentException("An IMAP scan snapshot is missing.", nameof(request));
            var summary = snapshot.Summary ?? throw new ArgumentException("An IMAP scan summary is missing.", nameof(request));
            var location = snapshot.Location ?? throw new ArgumentException("An IMAP scan location is missing.", nameof(request));
            RequireImapSeparationText(summary.Id);
            if (!uint.TryParse(location.ProviderMessageId, NumberStyles.None, CultureInfo.InvariantCulture, out var uid) ||
                uid == 0 || uid <= previousUid || uid > through ||
                location.ProviderMessageId != uid.ToString(CultureInfo.InvariantCulture) ||
                location.UidValidity != request.Start.Request.UidValidity ||
                summary.AccountId != request.Start.Request.AccountId ||
                summary.ProviderMessageId != location.ProviderMessageId ||
                summary.To is null || summary.Cc is null)
                throw new ArgumentException("An IMAP scan snapshot has an out-of-range or mismatched identity.", nameof(request));
            captured[index] = new ProviderMessageSnapshot(summary with
            {
                To = Array.AsReadOnly(summary.To.ToArray()),
                Cc = Array.AsReadOnly(summary.Cc.ToArray())
            }, location);
            previousUid = uid;
        }
        return captured;
    }

    private static void RequireImapDestinationScanCandidate(string? candidate)
    {
        if (candidate is null) return;
        if (candidate.Length > 4096 || candidate.Contains('\0') ||
            new UTF8Encoding(false, true).GetByteCount(candidate) > 16384)
            throw new InvalidDataException("An IMAP scan decision has an oversized or invalid local identity.");
    }
}
