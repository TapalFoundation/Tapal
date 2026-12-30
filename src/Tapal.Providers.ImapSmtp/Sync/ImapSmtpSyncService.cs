using System.Security.Cryptography;
using System.Text;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Platform;
using Tapal.Providers.ImapSmtp.Configuration;
using Tapal.Providers.ImapSmtp.Protocol;
using Tapal.Providers.Shared;

namespace Tapal.Providers.ImapSmtp.Sync;

// UseIdleWhenAvailable is retained for source compatibility. Neither value
// activates IMAP IDLE; the current sync performs one finite polling pass.
public sealed record ImapSmtpSyncOptions(
    bool DownloadBodies,
    int BodyDownloadLimitPerFolder,
    bool UseIdleWhenAvailable);

public sealed record OutboxReplaySummary(
    int Processed,
    int Sent,
    int Failed,
    DateTimeOffset CompletedAt);

public sealed partial class ImapSmtpSyncService
{
    private readonly IImapGateway imapGateway;
    private readonly ISmtpGateway smtpGateway;
    private readonly IPop3Gateway pop3Gateway;
    private readonly ILocalMailStore store;
    private readonly IProviderReceivedOriginalConsumer? receivedOriginalConsumer;
    private readonly ISecretStore secretStore;
    private readonly OperationReplayLeaseOptions replayLeaseOptions;
    private readonly IImapAccountWriterAdmission? accountWriterAdmission;

    public ImapSmtpSyncService(
        IImapGateway imapGateway,
        ISmtpGateway smtpGateway,
        IPop3Gateway pop3Gateway,
        ILocalMailStore store,
        ISecretStore secretStore,
        OperationReplayLeaseOptions? replayLeaseOptions = null,
        IImapAccountWriterAdmission? accountWriterAdmission = null,
        IProviderReceivedOriginalConsumer? receivedOriginalConsumer = null)
    {
        this.imapGateway = imapGateway;
        this.smtpGateway = smtpGateway;
        this.pop3Gateway = pop3Gateway;
        this.store = store;
        this.receivedOriginalConsumer = receivedOriginalConsumer;
        this.secretStore = secretStore;
        this.accountWriterAdmission = accountWriterAdmission;
        this.replayLeaseOptions = replayLeaseOptions ?? OperationReplayLease.DefaultOptions;
        this.replayLeaseOptions.Validate();
    }

    public Task<ProviderSyncSummary> SyncAsync(
        ImapSmtpAccountSettings settings,
        ImapSmtpSyncOptions options,
        CancellationToken cancellationToken) =>
        settings.PreferPop3Import ? RejectUnboundPopAsync(settings) :
            RunWithAccountWriterAsync(settings.AccountId, owner => SyncWithWriterAsync(settings, options, owner, cancellationToken), cancellationToken);

    public Task<ProviderSyncSummary> SyncSearchAsync(
        ImapSmtpAccountSettings settings,
        ImapSmtpSyncOptions options,
        MailSearchQuery query,
        CancellationToken cancellationToken)
    {
        if (settings.PreferPop3Import) return RejectUnboundPopAsync(settings);
        ArgumentNullException.ThrowIfNull(query);

        // Local VIP, MIME Importance, Drafts-folder, Read-only, Subject and account-incarnation facets have no supported
        // remote translation. Refuse through the same builder before borrowing
        // an account writer. Existing POP and unscoped paths retain their order.
        if (query.VipContactsOnly || query.Importance != MailSearchImportance.Any || query.DraftsOnly || query.ReadOnly || !string.IsNullOrWhiteSpace(query.Subject) || query.ExpectedAccountIncarnationId is not null)
            _ = ImapSearchQueryBuilder.FromMailSearchQuery(query);
        return RunWithAccountWriterAsync(settings.AccountId, owner => SyncWithWriterCoreAsync(settings, options,
            ImapSearchQueryBuilder.FromMailSearchQuery(query), owner, cancellationToken), cancellationToken);
    }

    private static Task<ProviderSyncSummary> RejectUnboundPopAsync(ImapSmtpAccountSettings settings) =>
        Task.FromException<ProviderSyncSummary>(settings.Pop3 is null
            ? new InvalidOperationException("POP3 import is selected, but no POP3 endpoint is configured.")
            : new ProviderSyncFailedException(new ImapContentSyncProgress(settings.AccountId).Snapshot(),
                new NotSupportedException("POP reception requires an explicitly enrolled source and SyncPop3Async; unbound POP synchronization is unavailable.")));

    public Task<ProviderSyncSummary> SyncWithWriterAsync(ImapSmtpAccountSettings settings, ImapSmtpSyncOptions options,
        ProviderAccountWriterLease owner, CancellationToken cancellationToken) =>
        SyncWithWriterCoreAsync(settings, options, null, owner, cancellationToken);

    private ProviderAccountWriter RequireAccountWriter()
    {
        if (store is not IProviderAccountWriterStore bound || !bound.AccountWriter.IsBoundTo(store) ||
            accountWriterAdmission is null || !ReferenceEquals(bound.AccountWriter, accountWriterAdmission.Writer))
            throw new NotSupportedException("IMAP sync requires account admission bound to its actual local store.");
        return bound.AccountWriter;
    }

    private async Task<ProviderSyncSummary> SyncWithWriterCoreAsync(ImapSmtpAccountSettings settings,
        ImapSmtpSyncOptions options, RemoteMessageSearchQuery? query, ProviderAccountWriterLease owner, CancellationToken cancellationToken)
    {
        if (settings.PreferPop3Import) return await RejectUnboundPopAsync(settings);
        using var operation = owner.RetainOperation(RequireAccountWriter(), settings.AccountId);
        await accountWriterAdmission!.AdmitAsync(settings, owner, cancellationToken);
        return await SyncCoreAsync(settings, options, query, cancellationToken);
    }

    // A second observation after queue replay keeps normal account health from
    // missing a retained case issued after the newest-window summary returned.
    public async Task<bool> HasRetainedDestinationScanIntentWithWriterAsync(
        ImapSmtpAccountSettings settings, ProviderAccountWriterLease owner,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(owner);
        if (settings.PreferPop3Import || settings.Imap is null)
            throw new InvalidOperationException("Retained destination state requires a current incoming account configuration.");
        using var operation = owner.RetainOperation(RequireAccountWriter(), settings.AccountId);
        await accountWriterAdmission!.AdmitAsync(settings, owner, cancellationToken);
        return await ReadRetainedDestinationScanIntentAsync(settings.AccountId, cancellationToken);
    }

    private async Task<bool> ReadRetainedDestinationScanIntentAsync(string accountId, CancellationToken cancellationToken)
    {
        try
        {
            if (store is not IImapMoveSeparationStore intentStore)
                throw new NotSupportedException("Retained destination state is unavailable in this local store.");
            return await intentStore.HasRetainedImapDestinationScanIntentAsync(accountId, cancellationToken);
        }
        catch (OperationCanceledException) { throw; }
        catch (LocalStoreFailureException) { throw; }
        catch (Exception error)
        {
            // A local observation failure cannot be treated as an absent case
            // or classified from provider/protocol words in an SQLite error.
            throw new LocalStoreFailureException(LocalStoreFailureKind.Unavailable,
                "Tapal could not inspect retained local recovery state.",
                "Open Settings > Diagnostics to review local mail recovery, then retry sync.", error);
        }
    }

    private async Task<T> RunWithAccountWriterAsync<T>(string accountId,
        Func<ProviderAccountWriterLease, Task<T>> action, CancellationToken cancellationToken,
        ImapHistoricalHeaderOperation? originalHistory = null)
    {
        var owner = await RequireAccountWriter().AcquireAsync(accountId, cancellationToken);
        T result = default!;
        Exception? primary = null;
        try { result = await action(owner); }
        catch (Exception error) { primary = error; }
        try { await owner.DisposeAsync(); }
        catch (Exception cleanup)
        {
            if (originalHistory is not null) originalHistory.AccountCleanupFailure ??= cleanup;
            if (primary is null)
            {
                if (result is ImapHistoryWriteResult history) throw new ImapHistoryAcknowledgedCleanupException(history, [cleanup]);
                if (result is ProviderSyncSummary summary) throw new ProviderSyncFailedException(summary, cleanup);
                var failure = new InvalidOperationException("Provider work returned, but releasing account ownership failed. Review acknowledged work before retrying.", cleanup);
                if (result is ProviderOperationReplaySummary replay)
                {
                    failure.Data["AcknowledgedProcessed"] = replay.Processed;
                    failure.Data["AcknowledgedSucceeded"] = replay.Succeeded;
                    failure.Data["AcknowledgedFailed"] = replay.Failed;
                    failure.Data["AcknowledgedConflicted"] = replay.Conflicted;
                    failure.Data["AcknowledgedCompletedAt"] = replay.CompletedAt;
                }
                throw failure;
            }
            try { primary.Data["AccountLeaseCleanupFailureType"] = cleanup.GetType().FullName; } catch { }
        }
        if (primary is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(primary).Throw();
        return result;
    }

    private async Task<ProviderSyncSummary> SyncCoreAsync(
        ImapSmtpAccountSettings settings,
        ImapSmtpSyncOptions options,
        RemoteMessageSearchQuery? searchQuery,
        CancellationToken cancellationToken)
    {
        if (settings.PreferPop3Import && settings.Pop3 is null)
            throw new InvalidOperationException("POP3 import is selected, but no POP3 endpoint is configured.");

        if (settings.PreferPop3Import)
            throw new ProviderSyncFailedException(new ImapContentSyncProgress(settings.AccountId).Snapshot(),
                new NotSupportedException("POP reception requires an explicitly enrolled source and SyncPop3Async; unbound POP synchronization is unavailable."));

        var progress = new ImapContentSyncProgress(settings.AccountId);
        try
        {
            // Validate direct callers too, before any store write or gateway fetch.
            if (settings.MaxMessagesPerFolder is < 1 or > ProviderSummaryIngestResult.MaximumBatchSize)
                throw new ArgumentOutOfRangeException(nameof(settings.MaxMessagesPerFolder),
                    "The IMAP summary limit must be between 1 and 100,000.");
            await store.InitializeAsync(cancellationToken);
            if (store is IProviderContentFetchStore fetchObservations &&
                store is IProviderContentPublicationRecoveryStore recovery)
            {
                bool recoveryRequired;
                try { recoveryRequired = await ImapContentRecoveryRequiredAsync(settings.AccountId, fetchObservations, recovery, cancellationToken); }
                catch
                {
                    progress.RequireRecoveryReview();
                    throw;
                }
                if (recoveryRequired)
                {
                    progress.RequireRecoveryReview();
                    return progress.Snapshot();
                }
            }
            var secret = await ReadSecretAsync(settings, cancellationToken);
            await store.UpsertAccountAsync(ToAccount(settings), cancellationToken);
            var folders = await imapGateway.ListFoldersAsync(settings, secret, cancellationToken);
            progress.FoldersDiscovered = folders.Count;
            await store.UpsertFoldersAsync(folders.Select(folder => ToFolder(settings, folder)).ToArray(), cancellationToken);
            var attemptedRoutes = new HashSet<(string AccountId, string Mailbox, string Uid, uint? Epoch)>();
            var attemptedMessageIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var folder in folders)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var fetchedSummaries = searchQuery is null
                    ? await imapGateway.FetchMessageSummariesAsync(settings, secret, folder,
                        settings.MaxMessagesPerFolder, cancellationToken)
                    : await imapGateway.SearchMessageSummariesAsync(settings, secret, folder,
                        settings.MaxMessagesPerFolder, searchQuery, cancellationToken);
                var summaryCount = fetchedSummaries.Count;
                if (summaryCount < 0 || summaryCount > settings.MaxMessagesPerFolder ||
                    summaryCount > ProviderSummaryIngestResult.MaximumBatchSize)
                    throw new InvalidDataException("The IMAP summary response exceeds the configured or hard batch limit.");
                // Capture order before ingestion awaits; body outcomes address these
                // exact entries even when the gateway supplied a mutable collection.
                var summaries = new RemoteMessageSummary[summaryCount];
                for (var index = 0; index < summaryCount; index++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    summaries[index] = fetchedSummaries[index] ?? throw new InvalidDataException("An IMAP summary is missing.");
                }
                var mappedSummaries = summaries.Select(summary => ToSummary(settings, folder, summary)).ToArray();
                var notAppliedSummaries = 0;
                IReadOnlyList<ProviderSummaryIngestOutcome>? summaryOutcomes = null;
                if (store is IProviderMessageIdentityStore identityStore)
                {
                    var ingest = await identityStore.UpsertProviderMessageSummariesAsync(
                        summaries.Select((summary, index) => new ProviderMessageSnapshot(mappedSummaries[index],
                            new RemoteMessageLocation(folder.ProviderPath, summary.ProviderMessageId, summary.UidValidity))).ToArray(),
                        cancellationToken);
                    if (ingest is null || ingest.Applied < 0 || ingest.NotApplied < 0 || ingest.Observed != mappedSummaries.Length)
                        throw new InvalidDataException("The provider summary ingestion outcome is invalid.");
                    progress.MessagesImported = checked(progress.MessagesImported + ingest.Applied);
                    progress.NotAppliedMessageSummaries = checked(progress.NotAppliedMessageSummaries + ingest.NotApplied);
                    notAppliedSummaries = ingest.NotApplied;
                    summaryOutcomes = ingest.Outcomes;
                }
                else
                {
                    await store.UpsertMessageSummariesAsync(mappedSummaries, cancellationToken);
                    // Legacy stores do not expose a per-summary acceptance result.
                    progress.MessagesImported = checked(progress.MessagesImported + mappedSummaries.Length);
                }

                if (options.DownloadBodies)
                {
                    for (var index = 0; index < Math.Min(summaries.Length, options.BodyDownloadLimitPerFolder); index++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        // A declined summary is not a content admission attempt. Preserve
                        // the original bounded source window rather than backfilling it.
                        if (summaryOutcomes is not null && summaryOutcomes[index] != ProviderSummaryIngestOutcome.Applied)
                            continue;
                        var summary = summaries[index];
                        var location = new RemoteMessageLocation(folder.ProviderPath, summary.ProviderMessageId, summary.UidValidity);
                        if (!attemptedRoutes.Add((settings.AccountId, location.FolderProviderPath,
                                location.ProviderMessageId, location.UidValidity))) continue;
                        ImapContentAttempt attempt;
                        if (!ValidImapContentLocation(location))
                            attempt = new(ImapContentAttemptKind.NotAdmitted);
                        else if (imapGateway is IImapRawMimeGateway rawGateway && store is IProviderContentFetchStore fetchStore &&
                            store is IProviderContentPublicationStore publicationStore && store is IProviderContentPublicationRecoveryStore)
                            attempt = await DownloadGuardedImapContentAsync(settings, secret, mappedSummaries[index], location,
                                attemptedMessageIds, rawGateway, fetchStore,
                                publicationStore, receivedOriginalConsumer?.IsEnabled == true, progress.ReplyWatchConsumption, cancellationToken);
                        else
                            attempt = new(ImapContentAttemptKind.Unsupported);
                        progress.Record(attempt);
                        if (receivedOriginalConsumer?.IsEnabled == true &&
                            (attempt.Failure is not null || attempt.RecoveryReviewRequired) &&
                            attempt.Kind == ImapContentAttemptKind.CompleteCommitted)
                            progress.ReplyWatchConsumption.RecordHeldCommit(attempt.ReceivedOriginal);
                        if (attempt.Failure is not null)
                            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(attempt.Failure).Throw();
                        if (attempt.RecoveryReviewRequired) return progress.Snapshot();
                        if (attempt.ReceivedOriginal is { } original && receivedOriginalConsumer is not null)
                            await progress.ReplyWatchConsumption.ObserveAsync(receivedOriginalConsumer, original, cancellationToken);
                    }
                }
                // An unapplied summary cannot advance this folder's checkpoint. The
                // bounded newest-window fetch still needs a durable rescan design.
                if (notAppliedSummaries == 0)
                    await store.SaveSyncCheckpointAsync(new SyncCheckpoint(settings.AccountId, FolderId(settings, folder),
                        $"path={folder.ProviderPath};total={folder.TotalCount};unread={folder.UnreadCount};idle_observed={folder.SupportsIdle};idle_active=false;search={searchQuery is not null}",
                        DateTimeOffset.UtcNow), cancellationToken);
            }
            progress.HasRetainedDestinationScanIntent = await ReadRetainedDestinationScanIntentAsync(
                settings.AccountId, cancellationToken);
            return progress.Snapshot();
        }
        catch (OperationCanceledException error)
        {
            throw new ProviderSyncCanceledException(progress.Snapshot(), error);
        }
        catch (Exception error)
        {
            throw new ProviderSyncFailedException(progress.Snapshot(), error);
        }
    }

    public async Task<OutboxReplaySummary> ReplayOutboxAsync(
        ImapSmtpAccountSettings settings,
        int limit,
        CancellationToken cancellationToken)
    {
        var replay = await ReplayQueuedOperationsAsync(settings, limit, cancellationToken);
        return new OutboxReplaySummary(
            Processed: replay.Processed,
            Sent: replay.Succeeded,
            Failed: replay.Failed,
            CompletedAt: replay.CompletedAt);
    }

    public Task<ProviderOperationReplaySummary> ReplayQueuedOperationsAsync(
        ImapSmtpAccountSettings settings, int limit, CancellationToken cancellationToken) =>
        RunWithAccountWriterAsync(settings.AccountId,
            owner => ReplayWithWriterAsync(settings, limit, owner, cancellationToken), cancellationToken);

    public async Task<ProviderOperationReplaySummary> ReplayWithWriterAsync(ImapSmtpAccountSettings settings, int limit,
        ProviderAccountWriterLease owner, CancellationToken cancellationToken)
    {
        using var operation = owner.RetainOperation(RequireAccountWriter(), settings.AccountId);
        await accountWriterAdmission!.AdmitAsync(settings, owner, cancellationToken);
        return await ReplayQueuedOperationsCoreAsync(settings, limit, owner, cancellationToken);
    }

    public async Task<ProviderOperationReplaySummary> ReplayWithWriterAsync(ImapSmtpAccountSettings settings,int limit,
        ProviderAccountWriterLease owner,OriginalSubscriptionAccountCaptureContext completionCapture,CancellationToken cancellationToken)
    {
        using var operation=owner.RetainOperation(RequireAccountWriter(),settings.AccountId);
        await accountWriterAdmission!.AdmitAsync(settings,owner,cancellationToken);
        return await ReplayQueuedOperationsCoreAsync(settings,limit,owner,cancellationToken,completionCapture:completionCapture);
    }

    private async Task<ProviderOperationReplaySummary> ReplayQueuedOperationsCoreAsync(
        ImapSmtpAccountSettings settings, int limit, ProviderAccountWriterLease owner,
        CancellationToken cancellationToken,IQueueCreationIdentityAdmission? futureAccount=null,
        IRetainedMailRuleDocumentAdmission? futureDocument=null,string? futureExecutionId=null,
        OriginalSubscriptionAccountCaptureContext? completionCapture=null)
    {
        if(futureExecutionId is not null && (limit!=1 || futureAccount is null || futureDocument is null ||
            store is not IClaimedProviderCompletionStore {RequiresOwnedClaimedCompletion:true}))
            throw new InvalidOperationException("Genuine original future replay ownership is unavailable.");
        var secret = await ReadSecretAsync(settings, cancellationToken);
        var leaseOwner = OperationReplayLease.CreateOwner("imap-smtp", settings.AccountId);
        var replayLimit = Math.Max(1, limit);
        var processed = 0;
        var succeeded = 0;
        var failed = 0;
        if (store is IClaimedProviderCompletionStore { RequiresOwnedClaimedCompletion: true } completions)
        {
            if (accountWriterAdmission is not IRetainedQueueCreationIdentityIssuer completionIssuer)
                throw new InvalidOperationException("Selected replay requires actual retained completion ownership.");
            while (processed < replayLimit)
            {
                async Task ReplayActual(ClaimedProviderCompletionContext completion,CancellationToken bodyCancellation)
                {
                    var counts=await ReplayOwnedClaimBodyAsync(settings,secret,owner,completion,bodyCancellation);
                    succeeded+=counts.Succeeded;failed+=counts.Failed;
                }
                var flight = futureExecutionId is null
                    ?completionCapture is null
                        ?completions.StartNextClaimedReplay(settings.AccountId,leaseOwner,replayLeaseOptions,completionIssuer,owner,ReplayActual,cancellationToken)
                        :completionCapture.StartNextClaimedReplay(completions,settings.AccountId,leaseOwner,replayLeaseOptions,completionIssuer,owner,ReplayActual,cancellationToken)
                    :completions.StartExactFutureRuleReplay(settings.AccountId,leaseOwner,replayLeaseOptions,completionIssuer,
                        futureAccount!,futureDocument!,futureExecutionId,ReplayActual,cancellationToken);
                if (!completions.OwnsClaimedCompletionOperation(flight))
                    throw new InvalidOperationException("Selected completion origin is unconfirmed.");
                ClaimedProviderCompletionResult? result = null; Exception? first = null;
                try { result = await flight.TakeResultAsync(); } catch (Exception error) { first = error; }
                try { await flight.CloseAsync(); } catch (Exception error) { first ??= result?.FirstFailure ?? error; }
                if(completionCapture is not null)
                    first=completionCapture.ObserveClosedOperationPreservingFailure(flight,result,first);
                if (first is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
                if (result is null || !result.ClaimSnapshotCommitted)
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(result?.FirstFailure ??
                        new InvalidOperationException("The actual claim observation is unconfirmed.")).Throw();
                if (!result.HadClaim) break;
                processed++;
                if (!result.TerminalCommitted || result.RetirementFailure is not null || result.BodyFailed)
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(result.FirstFailure ??
                        new InvalidOperationException("Selected completion is held.")).Throw();
            }
        }
        else
        {
        while (processed < replayLimit)
        {
            var claimedAt = DateTimeOffset.UtcNow;
            var operation = (await store.ClaimPendingOperationsAsync(
                    settings.AccountId,
                    1,
                    leaseOwner,
                    claimedAt,
                    claimedAt + replayLeaseOptions.Duration,
                    cancellationToken))
                .SingleOrDefault();
            if (operation is null)
            {
                break;
            }

            processed++;
            var moveCommitted = false;
            try
            {
                if (!string.Equals(operation.AccountId, settings.AccountId, StringComparison.Ordinal))
                    throw new OperationReplayLeaseLostException(operation.Id);
                await OperationReplayLeaseRunner.RunAsync(
                    store,
                    operation,
                    leaseOwner,
                    replayLeaseOptions,
                    async providerCancellation =>
                    {
                        // This lease remains held across the provider callback. Re-observe
                        // current configuration and the stored creation lifetime before it.
                        await accountWriterAdmission!.AdmitAsync(settings, owner, providerCancellation);
                        RequireImapQueueCreationIdentity(settings, operation);
                        var resolved = await ResolveOperationLocationAsync(operation, providerCancellation);
                        if (IsLocationChangingOperation(resolved))
                        {
                            await ReplayMoveAsync(settings, secret, operation, resolved, leaseOwner, providerCancellation);
                            moveCommitted = true;
                        }
                        else
                        {
                            await ReplayOrVerifyOperationAsync(settings, secret, resolved, providerCancellation);
                        }
                    },
                    cancellationToken);
                if (moveCommitted || await store.MarkClaimedOperationCompletedAsync(
                        operation.Id,
                        leaseOwner,
                        DateTimeOffset.UtcNow,
                        cancellationToken))
                {
                    succeeded++;
                }
                else
                {
                    failed++;
                }
            }
            catch (OperationReplayLeaseLostException) when (moveCommitted)
            {
                // A renewal can race the atomic completion removing the processing lease.
                // The fenced transaction has already persisted both identity and completion.
                succeeded++;
            }
            catch (OperationReplayLeaseLostException)
            {
                // Admission can reject malformed JSON. Classify by kind only:
                // decoding Delete here could throw before the held row is marked
                // for review, leaving its payload actionable after lease expiry.
                var reason = OperationReplayRecovery.RequiresManualReview(operation.Kind)
                    ? ReplayReviewReason(operation)
                    : "Tapal could not verify this queued action’s local message owner, provider item, or replay lease. Review it before retrying.";
                if (!await store.MarkClaimedOperationRequiresReviewAsync(
                        operation.Id, leaseOwner, reason, DateTimeOffset.UtcNow, CancellationToken.None))
                    throw;
                failed++;
            }
            catch (ProviderMessageNotFoundException) when (
                !OperationReplayRecovery.RequiresManualReview(operation.Kind))
            {
                var resolvedAt = DateTimeOffset.UtcNow;
                if (!IsLocationChangingOperation(operation) &&
                    OperationReplayRecovery.MissingMessageSatisfiesOperation(operation))
                {
                    if (await store.MarkClaimedOperationCompletedAsync(
                            operation.Id,
                            leaseOwner,
                            resolvedAt,
                            CancellationToken.None))
                    {
                        succeeded++;
                    }
                    else
                    {
                        failed++;
                    }
                }
                else if (!await store.MarkClaimedOperationConflictAsync(
                             operation.Id,
                             leaseOwner,
                             OperationReplayRecovery.ConflictReason(operation.Kind),
                             resolvedAt,
                             CancellationToken.None))
                {
                    failed++;
                }
            }
            catch (ProviderDestinationNotFoundException) when (
                !OperationReplayRecovery.RequiresManualReview(operation.Kind))
            {
                if (!await store.MarkClaimedOperationConflictAsync(
                        operation.Id,
                        leaseOwner,
                        OperationReplayRecovery.ConflictReason(operation.Kind),
                        DateTimeOffset.UtcNow,
                        CancellationToken.None))
                {
                    failed++;
                }
            }
            catch (Exception exception) when (
                (IsLocationChangingOperation(operation) ||
                 exception is ProviderMessageLocationUncertainException or ProviderMessageIdentityChangedException ||
                 OperationReplayRecovery.RequiresManualReview(operation.Kind)) &&
                exception is not OperationCanceledException &&
                exception is not ProviderOperationRejectedException)
            {
                await store.MarkClaimedOperationRequiresReviewAsync(
                    operation.Id,
                    leaseOwner,
                    ReplayReviewReason(operation),
                    DateTimeOffset.UtcNow,
                    cancellationToken);
                failed++;
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                if (!await store.MarkClaimedOperationFailedAsync(
                    operation,
                    leaseOwner,
                    "IMAP/SMTP operation failed. Review the account and retry.",
                    DateTimeOffset.UtcNow,
                    cancellationToken))
                    throw new OperationReplayLeaseLostException(operation.Id, exception);
                failed++;
            }
        }

        }

        var unresolvedConflicts = await store.CountOperationConflictsAsync(
            settings.AccountId,
            cancellationToken);
        var hasHeldReview = await store.HasReviewRequiredOperationsAsync(
            settings.AccountId, cancellationToken);
        return new ProviderOperationReplaySummary(
            Processed: processed,
            Succeeded: succeeded,
            Failed: failed,
            CompletedAt: DateTimeOffset.UtcNow,
            Conflicted: unresolvedConflicts,
            HasHeldReview: hasHeldReview);
    }

    private async Task ReplayOrVerifyOperationAsync(
        ImapSmtpAccountSettings settings,
        string secret,
        QueuedMailOperation operation,
        CancellationToken cancellationToken)
    {
        OperationReplayCompletionFlight.RequireOriginalSubscriptionReadSource(store,operation);
        if (OperationReplayRecovery.RequiresProviderStateVerification(operation))
        {
            var match = await OperationReplayCompletionFlight.ObserveSubscriptionMoveRecoveryStateAsync(
                store, operation, token => MatchProviderStateAsync(settings, secret, operation, token),
                cancellationToken);
            if (match == ProviderOperationStateMatch.Applied)
            {
                OperationReplayCompletionFlight.Record(ClaimedProviderObservation.RecoveredApplied);
                return;
            }

            if (match == ProviderOperationStateMatch.Unknown)
            {
                throw new ProviderOperationStateVerificationException("IMAP", operation.Id);
            }
        }

        await ReplayOperationAsync(settings, secret, operation, cancellationToken);
    }

    private static bool IsLocationChangingOperation(QueuedMailOperation operation) =>
        operation.Kind is MessageOperationKind.Move or MessageOperationKind.Restore or MessageOperationKind.Archive ||
        operation.Kind == MessageOperationKind.Delete && !DeserializeOperation<DeleteMailOperation>(operation).Permanent;

    private static string ReplayReviewReason(QueuedMailOperation operation) =>
        OperationReplayRecovery.RequiresManualReview(operation.Kind)
            ? OperationReplayRecovery.ReviewReason(operation.Kind)
            : "Tapal could not confirm this message's current identity at the mail service. " +
              "This action and dependent actions are stopped until its location can be reconciled.";

    private static RemoteMessageLocation? OperationLocation(QueuedMailOperation operation) =>
        ProviderNeutralMailOperationPayloads.Deserialize(operation) switch
        {
            MoveMailOperation move => move.Message,
            ArchiveMailOperation archive => archive.Message,
            DeleteMailOperation delete => delete.Message,
            FlagMailOperation flag => flag.Message,
            MarkReadMailOperation read => read.Message,
            _ => null
        };

    private async Task<QueuedMailOperation> ResolveOperationLocationAsync(
        QueuedMailOperation operation,
        CancellationToken cancellationToken)
    {
        var original = OperationLocation(operation);
        if (original is null)
        {
            return operation;
        }

        // A legacy entry without a local ID cannot participate in per-message ordering.
        // Quarantine it instead of guessing an identity after other workers may claim work.
        var messageId = operation.MessageId ?? throw new ProviderMessageLocationUncertainException(operation.Id);
        var location = store is IProviderMessageIdentityStore identities
            ? await identities.ResolveProviderMessageLocationAsync(
                operation.AccountId, messageId, original, cancellationToken)
            : original;
        object payload = ProviderNeutralMailOperationPayloads.Deserialize(operation) switch
        {
            MoveMailOperation move => move with { Message = location },
            ArchiveMailOperation archive => archive with { Message = location },
            DeleteMailOperation delete => delete with { Message = location },
            FlagMailOperation flag => flag with { Message = location },
            MarkReadMailOperation read => read with { Message = location },
            var other => other
        };
        return operation with
        {
            MessageId = messageId,
            SerializedPayload = ProviderNeutralMailOperationPayloads.Serialize(operation.Kind, payload)
        };
    }

    private async Task ReplayMoveAsync(
        ImapSmtpAccountSettings settings,
        string secret,
        QueuedMailOperation claimedOperation,
        QueuedMailOperation resolvedOperation,
        string leaseOwner,
        CancellationToken cancellationToken)
    {
        // The resolved provider route may differ from the immutable queued
        // payload after an earlier move. SQL must still bind the original claim.
        var operation = resolvedOperation;
        if (operation.Id != claimedOperation.Id || operation.AccountId != claimedOperation.AccountId ||
            operation.MessageId != claimedOperation.MessageId || operation.Kind != claimedOperation.Kind ||
            operation.CreationIdentity != claimedOperation.CreationIdentity)
            throw new OperationReplayLeaseLostException(claimedOperation.Id);
        if (store is not IProviderMessageIdentityStore identities)
        {
            throw new InvalidOperationException("IMAP moves require a store that persists message identity changes.");
        }

        var source = OperationLocation(operation)!;
        string destinationPath;
        IImapTrashMoveGateway? trashMoveGateway = null;
        if (operation.Kind == MessageOperationKind.Delete)
        {
            trashMoveGateway = imapGateway as IImapTrashMoveGateway ??
                throw new NotSupportedException(
                    "IMAP Trash replay requires a gateway that rechecks the destination before moving a message.");
            var remoteTrash = (await imapGateway.ListFoldersAsync(settings, secret, cancellationToken))
                .Where(folder => folder.Kind == WellKnownFolder.Trash &&
                    !string.IsNullOrWhiteSpace(folder.ProviderPath))
                .Select(folder => folder.ProviderPath)
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            var localFolders = await store.ListFoldersAsync(operation.AccountId, cancellationToken);
            if (remoteTrash.Length != 1 ||
                !localFolders.Any(folder => folder.AccountId == operation.AccountId &&
                    string.Equals(folder.ProviderPath, remoteTrash[0], StringComparison.Ordinal)))
            {
                throw new ProviderDestinationNotFoundException("imap-smtp", "IMAP");
            }

            destinationPath = remoteTrash[0];
        }
        else
        {
            destinationPath = operation.Kind == MessageOperationKind.Archive
                ? DeserializeOperation<ArchiveMailOperation>(operation).ArchiveFolderProviderPath
                : DeserializeOperation<MoveMailOperation>(operation).DestinationFolderProviderPath;
        }

        if (string.Equals(source.FolderProviderPath, destinationPath, StringComparison.Ordinal))
        {
            OperationReplayCompletionFlight.Record(ClaimedProviderObservation.LocalNoAction);
            if (!await OperationReplayCompletionFlight.CompleteAsync(store, operation.Id, leaseOwner, DateTimeOffset.UtcNow, cancellationToken))
            {
                throw new OperationReplayLeaseLostException(operation.Id);
            }

            return;
        }

        await OperationReplayCompletionFlight.VerifyRequiredSubscriptionReadBeforeMoveAsync(
            store, claimedOperation, async (requiredSource, token) =>
            {
                if (requiredSource != source || imapGateway is not IImapOperationStateGateway stateGateway)
                    return false;
                var state = await stateGateway.GetMessageStateAsync(settings, secret,
                    requiredSource, token).ConfigureAwait(false);
                return state.Exists && state.HasPositiveReadObservation && state.IsRead;
            }, cancellationToken).ConfigureAwait(false);
        if (!await identities.BeginClaimedProviderMoveAsync(
                claimedOperation, leaseOwner, source, destinationPath, DateTimeOffset.UtcNow, cancellationToken))
        {
            throw new OperationReplayLeaseLostException(operation.Id);
        }

        // The durable intent precedes the wire request. A crash or an unpersisted ACK
        // must never turn into an automatic second move or a mutation of the old UID.
        RemoteMessageMoveResult result;
        try
        {
            result = trashMoveGateway is null
                ? await imapGateway.MoveMessageAsync(
                    settings, secret, source, destinationPath, cancellationToken)
                : await trashMoveGateway.MoveMessageToTrashAsync(
                    settings, secret, source, destinationPath, cancellationToken);
        }
        catch (ImapMoveNotStartedException exception)
        {
            OperationReplayCompletionFlight.RecordMoveNotStarted();
            OperationReplayCompletionFlight.RecordFailure(exception);
            // Persist the proof even if preflight was cancelled. Lease/identity fences
            // still decide whether this worker may release its own durable intent.
            if (!await OperationReplayCompletionFlight.AbortMoveAsync(identities, claimedOperation, leaseOwner, source, destinationPath, "The IMAP move was not submitted to the mail server. Review the connection, destination and mailbox identity before retrying.", DateTimeOffset.UtcNow, CancellationToken.None))
            {
                throw new OperationReplayLeaseLostException(operation.Id, exception);
            }
            if (exception.InnerException is OperationCanceledException cancellation)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(cancellation).Throw();
            }
            throw;
        }
        OperationReplayCompletionFlight.RecordMoveResponse(result.Destination, result.SourceUidValidity, result.DestinationUidValidity);
        if (result.Destination is not { UidValidity: > 0 } destination ||
            result.SourceUidValidity == 0 ||
            source.UidValidity is { } sourceEpoch && sourceEpoch != result.SourceUidValidity ||
            result.DestinationUidValidity != destination.UidValidity ||
            !uint.TryParse(destination.ProviderMessageId, System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var destinationUid) || destinationUid == 0 ||
            !string.Equals(destination.FolderProviderPath, destinationPath, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("The IMAP server did not confirm a complete destination message identity.");
        }

        if (!await OperationReplayCompletionFlight.CompleteMoveAsync(identities, claimedOperation, leaseOwner, destination, DateTimeOffset.UtcNow, cancellationToken))
        {
            throw new OperationReplayLeaseLostException(operation.Id);
        }
    }

    private async Task<ProviderOperationStateMatch> MatchProviderStateAsync(
        ImapSmtpAccountSettings settings,
        string secret,
        QueuedMailOperation operation,
        CancellationToken cancellationToken)
    {
        if (imapGateway is not IImapOperationStateGateway stateGateway)
        {
            return ProviderOperationStateMatch.Unknown;
        }

        var message = operation.Kind switch
        {
            MessageOperationKind.Move or MessageOperationKind.Restore =>
                DeserializeOperation<MoveMailOperation>(operation).Message,
            MessageOperationKind.Delete => DeserializeOperation<DeleteMailOperation>(operation).Message,
            MessageOperationKind.Flag or MessageOperationKind.Unflag =>
                DeserializeOperation<FlagMailOperation>(operation).Message,
            MessageOperationKind.MarkRead or MessageOperationKind.MarkUnread =>
                DeserializeOperation<MarkReadMailOperation>(operation).Message,
            MessageOperationKind.Archive => DeserializeOperation<ArchiveMailOperation>(operation).Message,
            _ => null
        };
        if (message is null)
        {
            return ProviderOperationStateMatch.Unknown;
        }

        var state = await stateGateway.GetMessageStateAsync(
            settings,
            secret,
            message,
            cancellationToken);
        if (!state.Exists)
        {
            return OperationReplayRecovery.IsSubscriptionRead(operation)?ProviderOperationStateMatch.Unknown:ProviderOperationStateMatch.Applied;
        }

        var applied = operation.Kind switch
        {
            MessageOperationKind.Flag or MessageOperationKind.Unflag =>
                state.IsFlagged == DeserializeOperation<FlagMailOperation>(operation).IsFlagged,
            MessageOperationKind.MarkRead or MessageOperationKind.MarkUnread =>
                state.IsRead == DeserializeOperation<MarkReadMailOperation>(operation).IsRead,
            MessageOperationKind.Delete =>
                !DeserializeOperation<DeleteMailOperation>(operation).Permanent && state.IsDeleted,
            _ => false
        };
        if(applied && OperationReplayRecovery.IsSubscriptionRead(operation))
            OperationReplayCompletionFlight.RecordOriginalSubscriptionReadObservation(operation,MailSubscriptionReadProviderObservation.PresentRead);
        return applied ? ProviderOperationStateMatch.Applied : ProviderOperationStateMatch.NotApplied;
    }

    public async Task<QueuedMailOperation> QueueSendAsync(
        ImapSmtpAccountSettings settings,
        SendMailRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        OutboundQueuePayloadAdmission.AdmitAccountId(settings.AccountId, cancellationToken);
        var serializedPayload = SerializeOutboundRequest(
            MessageOperationKind.Send, request, null, cancellationToken);
        var operation = new QueuedMailOperation(
            Id: $"send-{Guid.NewGuid():N}",
            Kind: MessageOperationKind.Send,
            AccountId: settings.AccountId,
            MessageId: null,
            CreatedAt: DateTimeOffset.UtcNow,
            SerializedPayload: serializedPayload,
            AttemptCount: 0);

        return await EnqueueBoundQueueOperationAsync(settings, operation, cancellationToken);
    }

    public Task<QueuedMailOperation> QueueDraftAsync(
        ImapSmtpAccountSettings settings,
        SendMailRequest draft,
        string draftsFolderProviderPath,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        OutboundQueuePayloadAdmission.AdmitAccountId(settings.AccountId, cancellationToken);
        var serializedPayload = SerializeOutboundRequest(
            MessageOperationKind.SaveDraft, draft, draftsFolderProviderPath, cancellationToken);
        var operation = new QueuedMailOperation(
            Id: $"savedraft-{Guid.NewGuid():N}",
            Kind: MessageOperationKind.SaveDraft,
            AccountId: settings.AccountId,
            MessageId: null,
            CreatedAt: DateTimeOffset.UtcNow,
            SerializedPayload: serializedPayload,
            AttemptCount: 0);
        return EnqueueBoundQueueOperationAsync(settings, operation, cancellationToken);
    }

    private static string SerializeOutboundRequest(
        MessageOperationKind kind, SendMailRequest request,
        string? draftsFolderProviderPath, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (kind is not (MessageOperationKind.Send or MessageOperationKind.SaveDraft))
            throw new ArgumentOutOfRangeException(nameof(kind));
        using var lists = OutboundQueuePayloadAdmission.Capture(
            request.From, request.To, request.Cc, request.Bcc,
            request.Subject, request.PlainTextBody, request.HtmlBody,
            request.ClientOperationId, request.Attachments,
            static attachment => new OutboundQueuePayloadAdmission.AttachmentFields(
                null, attachment.FileName, attachment.ContentType, attachment.Content),
            static fields => new RemoteAttachment(fields.FileName!, fields.ContentType!, fields.Content!),
            requireAttachmentId: false, draftsFolderProviderPath: draftsFolderProviderPath,
            requireDraftsFolder: kind == MessageOperationKind.SaveDraft, token: cancellationToken);
        var admitted = request with
        {
            To = lists.To, Cc = lists.Cc, Bcc = lists.Bcc,
            Attachments = lists.Attachments
        };
        object payload = kind == MessageOperationKind.Send
            ? admitted
            : new SaveDraftOperation(admitted, draftsFolderProviderPath!);
        var serializedPayload = ProviderNeutralMailOperationPayloads.Serialize(kind, payload);
        OutboundQueuePayloadAdmission.VerifySerializedLength(serializedPayload, cancellationToken);
        return serializedPayload;
    }

    public Task<QueuedMailOperation> QueueMoveAsync(
        ImapSmtpAccountSettings settings,
        RemoteMessageLocation message,
        string destinationFolderProviderPath,
        string? localMessageId,
        CancellationToken cancellationToken) =>
        QueueProviderOperationAsync(
            settings,
            MessageOperationKind.Move,
            localMessageId,
            new MoveMailOperation(message, destinationFolderProviderPath),
            cancellationToken);

    public Task<QueuedMailOperation> QueueDeleteAsync(
        ImapSmtpAccountSettings settings,
        RemoteMessageLocation message,
        bool permanent,
        string? localMessageId,
        CancellationToken cancellationToken) =>
        QueueProviderOperationAsync(
            settings,
            MessageOperationKind.Delete,
            localMessageId,
            new DeleteMailOperation(message, permanent),
            cancellationToken);

    public Task<QueuedMailOperation> QueueFlagAsync(
        ImapSmtpAccountSettings settings,
        RemoteMessageLocation message,
        bool isFlagged,
        string? localMessageId,
        CancellationToken cancellationToken) =>
        QueueProviderOperationAsync(
            settings,
            isFlagged ? MessageOperationKind.Flag : MessageOperationKind.Unflag,
            localMessageId,
            new FlagMailOperation(message, isFlagged),
            cancellationToken);

    public Task<QueuedMailOperation> QueueMarkReadAsync(
        ImapSmtpAccountSettings settings,
        RemoteMessageLocation message,
        bool isRead,
        string? localMessageId,
        CancellationToken cancellationToken) =>
        QueueProviderOperationAsync(
            settings,
            isRead ? MessageOperationKind.MarkRead : MessageOperationKind.MarkUnread,
            localMessageId,
            new MarkReadMailOperation(message, isRead),
            cancellationToken);

    public Task<QueuedMailOperation> QueueArchiveAsync(
        ImapSmtpAccountSettings settings,
        RemoteMessageLocation message,
        string archiveFolderProviderPath,
        string? localMessageId,
        CancellationToken cancellationToken) =>
        QueueProviderOperationAsync(
            settings,
            MessageOperationKind.Archive,
            localMessageId,
            new ArchiveMailOperation(message, archiveFolderProviderPath),
            cancellationToken);

    public Task<QueuedMailOperation> QueueRestoreAsync(
        ImapSmtpAccountSettings settings,
        RemoteMessageLocation message,
        string destinationFolderProviderPath,
        string? localMessageId,
        CancellationToken cancellationToken) =>
        QueueProviderOperationAsync(
            settings,
            MessageOperationKind.Restore,
            localMessageId,
            new MoveMailOperation(message, destinationFolderProviderPath),
            cancellationToken);

    private async Task ReplayOperationAsync(
        ImapSmtpAccountSettings settings,
        string secret,
        QueuedMailOperation operation,
        CancellationToken cancellationToken)
    {
        switch (operation.Kind)
        {
            case MessageOperationKind.Send:
                var sendIdentity = ProviderOperationIdentity.FromQueueOperation(operation.Id);
                var send = (await Task.Run(
                    () => DeserializeOperation<SendMailRequest>(operation, cancellationToken),
                    cancellationToken)) with
                {
                    ClientOperationId = sendIdentity
                };
                try
                {
                    var result = await smtpGateway.SendAsync(settings, secret, send, cancellationToken);
                    OperationReplayCompletionFlight.Record(result.Sent ? ClaimedProviderObservation.Acknowledged : ClaimedProviderObservation.Rejected);
                    if (!result.Sent)
                    {
                        var rejected = new ProviderOperationRejectedException(result.ErrorMessage ?? "SMTP send failed.");
                        OperationReplayCompletionFlight.RecordFailure(rejected);
                        throw rejected;
                    }
                }
                catch (Exception error)
                {
                    OperationReplayCompletionFlight.RecordFailure(error);
                    throw;
                }
                finally { ClearOutboundAttachmentBytes(send); }

                break;

            case MessageOperationKind.SaveDraft:
                var draftIdentity = ProviderOperationIdentity.FromQueueOperation(operation.Id);
                var draft = await Task.Run(
                    () => DeserializeOperation<SaveDraftOperation>(operation, cancellationToken),
                    cancellationToken);
                try
                {
                    await imapGateway.SaveDraftAsync(
                        settings,
                        secret,
                        draft.Draft with
                        {
                            ClientOperationId = draftIdentity
                        },
                        draft.DraftsFolderProviderPath,
                        cancellationToken);
                    OperationReplayCompletionFlight.Record(ClaimedProviderObservation.Acknowledged);
                }
                catch (Exception error)
                {
                    OperationReplayCompletionFlight.RecordFailure(error);
                    throw;
                }
                finally { ClearOutboundAttachmentBytes(draft.Draft); }
                break;

            case MessageOperationKind.Move:
            case MessageOperationKind.Restore:
            case MessageOperationKind.Archive:
                throw new InvalidOperationException("IMAP moves must commit through the message identity store.");

            case MessageOperationKind.Delete:
                var delete = DeserializeOperation<DeleteMailOperation>(operation);
                await imapGateway.DeleteMessageAsync(
                    settings,
                    secret,
                    delete.Message,
                    delete.Permanent,
                    cancellationToken);
                OperationReplayCompletionFlight.Record(ClaimedProviderObservation.Acknowledged);
                break;

            case MessageOperationKind.Flag:
            case MessageOperationKind.Unflag:
                var flag = DeserializeOperation<FlagMailOperation>(operation);
                await imapGateway.SetMessageFlagsAsync(
                    settings,
                    secret,
                    flag.Message,
                    isRead: null,
                    isFlagged: flag.IsFlagged,
                    cancellationToken);
                OperationReplayCompletionFlight.Record(ClaimedProviderObservation.Acknowledged);
                break;

            case MessageOperationKind.MarkRead:
            case MessageOperationKind.MarkUnread:
                var read = DeserializeOperation<MarkReadMailOperation>(operation);
                await imapGateway.SetMessageFlagsAsync(
                    settings,
                    secret,
                    read.Message,
                    isRead: read.IsRead,
                    isFlagged: null,
                    cancellationToken);
                if(OperationReplayRecovery.IsSubscriptionRead(operation))
                    OperationReplayCompletionFlight.RecordOriginalSubscriptionReadObservation(operation,MailSubscriptionReadProviderObservation.Acknowledged);
                OperationReplayCompletionFlight.Record(ClaimedProviderObservation.Acknowledged);
                break;

            default:
                throw new NotSupportedException($"Operation kind '{operation.Kind}' is not supported by IMAP/SMTP replay.");
        }
    }

    private static TOperation DeserializeOperation<TOperation>(
        QueuedMailOperation operation, CancellationToken cancellationToken = default)
    {
        return ProviderNeutralMailOperationPayloads.Deserialize<TOperation>(operation, cancellationToken);
    }

    private static void ClearOutboundAttachmentBytes(SendMailRequest request)
    {
        foreach (var attachment in request.Attachments)
            if (attachment?.Content is { } content) CryptographicOperations.ZeroMemory(content);
    }

    private async Task<QueuedMailOperation> QueueProviderOperationAsync<TPayload>(
        ImapSmtpAccountSettings settings,
        MessageOperationKind kind,
        string? localMessageId,
        TPayload payload,
        CancellationToken cancellationToken)
    {
        var location = payload switch
        {
            MoveMailOperation move => move.Message,
            ArchiveMailOperation archive => archive.Message,
            DeleteMailOperation delete => delete.Message,
            FlagMailOperation flag => flag.Message,
            MarkReadMailOperation read => read.Message,
            _ => null
        };
        if (localMessageId is null && location is not null)
        {
            if (location.UidValidity is not > 0)
            {
                throw new InvalidOperationException("A message action requires its local identity or a known IMAP UIDVALIDITY.");
            }

            localMessageId = store is IProviderMessageIdentityStore identities
                ? await identities.FindProviderMessageLocalIdAsync(settings.AccountId, location, cancellationToken)
                : null;
            localMessageId ??= StableId(settings.AccountId, location.FolderProviderPath, location.ProviderMessageId,
                location.UidValidity.Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        cancellationToken.ThrowIfCancellationRequested();
        var serializedPayload = ProviderNeutralMailOperationPayloads.Serialize(kind, payload!);
        if (kind is MessageOperationKind.Send or MessageOperationKind.SaveDraft)
            OutboundQueuePayloadAdmission.VerifySerializedLength(serializedPayload, cancellationToken);
        var operation = new QueuedMailOperation(
            Id: $"{kind.ToString().ToLowerInvariant()}-{Guid.NewGuid():N}",
            Kind: kind,
            AccountId: settings.AccountId,
            MessageId: localMessageId,
            CreatedAt: DateTimeOffset.UtcNow,
            SerializedPayload: serializedPayload,
            AttemptCount: 0);

        return await EnqueueBoundQueueOperationAsync(settings, operation, cancellationToken);
    }

    private async Task<string> ReadSecretAsync(
        ImapSmtpAccountSettings settings,
        CancellationToken cancellationToken)
    {
        var secret = await secretStore.ReadAsync(settings.Credential.SecretName, cancellationToken);
        if (string.IsNullOrWhiteSpace(secret))
        {
            throw new InvalidOperationException($"Missing secret '{settings.Credential.SecretName}' for {settings.DisplayName}.");
        }

        return secret;
    }

    private static MailAccount ToAccount(ImapSmtpAccountSettings settings) =>
        new(
            Id: settings.AccountId,
            DisplayName: settings.DisplayName,
            PrimaryAddress: settings.EmailAddress,
            ProviderKind: settings.PreferPop3Import ? MailProviderKind.Pop3 : MailProviderKind.ImapSmtp,
            IsEnabled: true) { AccountIncarnationId = settings.AccountIncarnationId,
          InitialSpecialFolderPolicy = settings.InitialSpecialFolderPolicy ?? MailSpecialFolderViewPolicy.NewInstall,
          InitialSpecialFolderBaselineNewInstall = settings.InitialSpecialFolderBaselineNewInstall ??
              (settings.InitialSpecialFolderPolicy is null) };

    private static MailFolder ToFolder(
        ImapSmtpAccountSettings settings,
        RemoteMailFolder folder) =>
        new(
            Id: FolderId(settings, folder),
            AccountId: settings.AccountId,
            Name: folder.DisplayName,
            Kind: folder.Kind,
            ProviderPath: folder.ProviderPath,
            TotalCount: folder.TotalCount,
            UnreadCount: folder.UnreadCount);

    private static MailMessageSummary ToSummary(
        ImapSmtpAccountSettings settings,
        RemoteMailFolder folder,
        RemoteMessageSummary summary) =>
        new(
            Id: summary.UidValidity is > 0 and { } epoch
                ? StableId(settings.AccountId, folder.ProviderPath, summary.ProviderMessageId,
                    epoch.ToString(System.Globalization.CultureInfo.InvariantCulture))
                : MessageId(settings, folder, summary.ProviderMessageId),
            AccountId: settings.AccountId,
            FolderId: FolderId(settings, folder),
            From: summary.From,
            To: summary.To,
            Cc: summary.Cc,
            Subject: summary.Subject,
            BodyPreview: summary.BodyPreview,
            Date: summary.Date,
            IsRead: summary.IsRead,
            IsFlagged: summary.IsFlagged,
            HasAttachments: summary.HasAttachments,
            ThreadId: summary.ThreadId is null ? null : StableId(settings.AccountId, summary.ThreadId),
            ProviderMessageId: summary.ProviderMessageId);

    private static string FolderId(ImapSmtpAccountSettings settings, RemoteMailFolder folder) =>
        StableId(settings.AccountId, "folder", folder.ProviderPath);

    private static string MessageId(
        ImapSmtpAccountSettings settings,
        RemoteMailFolder folder,
        string providerMessageId) =>
        StableId(settings.AccountId, folder.ProviderPath, providerMessageId);

    private static string StableId(params string[] parts)
    {
        var joined = string.Join('\u001f', parts);
        var bytes = System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(joined));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }
    private async Task<(int Succeeded, int Failed)> ReplayOwnedClaimBodyAsync(
        ImapSmtpAccountSettings settings, string secret, ProviderAccountWriterLease owner, ClaimedProviderCompletionContext completion,
        CancellationToken cancellationToken)
    {
        var operation = completion.Claim;
        var leaseOwner = completion.LeaseOwner;
        var succeeded = 0; var failed = 0;
            var moveCommitted = false;
            try
            {
                if (!string.Equals(operation.AccountId, settings.AccountId, StringComparison.Ordinal))
                    throw new OperationReplayLeaseLostException(operation.Id);
                await OperationReplayLeaseRunner.RunAsync(
                    store,
                    operation,
                    leaseOwner,
                    replayLeaseOptions,
                    async providerCancellation =>
                    {
                        // This lease remains held across the provider callback. Re-observe
                        // current configuration and the stored creation lifetime before it.
                        await accountWriterAdmission!.AdmitAsync(settings, owner, providerCancellation);
                        RequireImapQueueCreationIdentity(settings, operation);
                        var resolved = await ResolveOperationLocationAsync(operation, providerCancellation);
                        if (IsLocationChangingOperation(resolved))
                        {
                            await ReplayMoveAsync(settings, secret, operation, resolved, leaseOwner, providerCancellation);
                            moveCommitted = true;
                        }
                        else
                        {
                            await ReplayOrVerifyOperationAsync(settings, secret, resolved, providerCancellation);
                        }
                    },
                    cancellationToken);
                if (moveCommitted || await completion.CompleteAsync(DateTimeOffset.UtcNow))
                {
                    succeeded++;
                }
                else
                {
                    failed++;
                }
            }
            catch (OperationReplayLeaseLostException caught) when (moveCommitted || completion.TerminalCommitted)
            {
                completion.RecordFirstFailure(caught);
                // A renewal can race the atomic completion removing the processing lease.
                // The fenced transaction has already persisted both identity and completion.
                succeeded++;
            }
            catch (OperationReplayLeaseLostException caught)
            {
                completion.RecordFirstFailure(caught);
                // Admission can reject malformed JSON. Classify by kind only:
                // decoding Delete here could throw before the held row is marked
                // for review, leaving its payload actionable after lease expiry.
                var reason = OperationReplayRecovery.RequiresManualReview(operation.Kind)
                    ? ReplayReviewReason(operation)
                    : "Tapal could not verify this queued action’s local message owner, provider item, or replay lease. Review it before retrying.";
                if (!await completion.HoldAsync(reason, DateTimeOffset.UtcNow))
                    throw;
                failed++;
            }
            catch (ProviderMessageNotFoundException) when (
                !OperationReplayRecovery.RequiresManualReview(operation.Kind))
            {
                var resolvedAt = DateTimeOffset.UtcNow;
                if (!IsLocationChangingOperation(operation) &&
                    OperationReplayRecovery.MissingMessageSatisfiesOperation(operation))
                {
                    if (await completion.CompleteAsync(resolvedAt))
                    {
                        succeeded++;
                    }
                    else
                    {
                        failed++;
                    }
                }
                else if (!await completion.ConflictAsync(OperationReplayRecovery.ConflictReason(operation.Kind), resolvedAt))
                {
                    failed++;
                }
            }
            catch (ProviderDestinationNotFoundException) when (
                !OperationReplayRecovery.RequiresManualReview(operation.Kind))
            {
                if (!await completion.ConflictAsync(OperationReplayRecovery.ConflictReason(operation.Kind), DateTimeOffset.UtcNow))
                {
                    failed++;
                }
            }
            catch (Exception exception) when (
                (IsLocationChangingOperation(operation) ||
                 exception is ProviderMessageLocationUncertainException or ProviderMessageIdentityChangedException ||
                 OperationReplayRecovery.RequiresManualReview(operation.Kind)) &&
                exception is not OperationCanceledException &&
                exception is not ProviderOperationRejectedException)
            {
                completion.RecordFirstFailure(exception);
                await completion.HoldAsync(ReplayReviewReason(operation), DateTimeOffset.UtcNow);
                failed++;
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                completion.RecordFirstFailure(exception);
                if (!await completion.FailAsync("IMAP/SMTP operation failed. Review the account and retry.", DateTimeOffset.UtcNow))
                    throw new OperationReplayLeaseLostException(operation.Id, exception);
                failed++;
            }
        if (!completion.TerminalCommitted) throw new OperationReplayLeaseLostException(operation.Id);
        return (succeeded, failed);
    }

}
