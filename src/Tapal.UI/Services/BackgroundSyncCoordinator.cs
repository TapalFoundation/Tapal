using System.Collections.Concurrent;
using Innvt.Framework.Abstractions.Services;
using Innvt.Framework.Core.Services;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Platform;
using Tapal.Providers.Gmail;
using Tapal.Providers.Graph;
using Tapal.Providers.ImapSmtp.Sync;

namespace Tapal.App.Services;

// Purpose-only carrier on the original awaited worker/view/VM route. Public
// SyncHealth and replay records retain their old constructor/equality/wire.
internal sealed class OriginalSyncCycleResult(
    IReadOnlyDictionary<string, SyncHealth> accountHealth,
    OriginalSubscriptionCompletionInvocation? completionEvidence)
{
    internal IReadOnlyDictionary<string, SyncHealth> AccountHealth { get; } = accountHealth;
    internal OriginalSubscriptionCompletionInvocation? CompletionEvidence { get; } = completionEvidence;
}

public sealed partial class BackgroundSyncCoordinator : IBackgroundSyncCoordinator
{
    private readonly AccountConfigurationStore configurationStore;
    private readonly TapalApplicationExtent applicationExtent;
    private readonly ImapSmtpSyncService imapSmtpSyncService;
    private readonly GmailSyncService gmailSyncService;
    private readonly GraphMailSyncService graphMailSyncService;
    private readonly ConcurrentDictionary<string, SyncHealth> accountHealth = [];
    private readonly ConcurrentDictionary<string, SemaphoreSlim> accountSyncGates = [];

    public BackgroundSyncCoordinator(
        AccountConfigurationStore configurationStore,
        ImapSmtpSyncService imapSmtpSyncService,
        GmailSyncService gmailSyncService,
        GraphMailSyncService graphMailSyncService, TapalApplicationExtent? applicationExtent = null,
        Func<MailRuleService>? futureRoutingRules = null,
        TapalSyncCursorConflictService? cursorConflictGuard = null)
    {
        this.configurationStore = configurationStore;
        this.applicationExtent = applicationExtent ?? TapalApplicationExtent.Full;
        this.imapSmtpSyncService = imapSmtpSyncService;
        this.gmailSyncService = gmailSyncService;
        this.graphMailSyncService = graphMailSyncService;
        this.futureRoutingRules = futureRoutingRules;
        CursorConflictGuard = cursorConflictGuard ?? new TapalSyncCursorConflictService();
    }

    public TapalSyncCursorConflictService CursorConflictGuard { get; }

    public SyncEventAdmissionOutcome EvaluateIncomingSyncEvent(
        string streamId,
        SyncIncomingEventEnvelope envelope,
        DateTimeOffset observedUtc,
        SyncConflictResolutionPolicy requestedEditPolicy = SyncConflictResolutionPolicy.DomainValidatedMerge) =>
        CursorConflictGuard.EvaluateIncomingEvent(streamId, envelope, observedUtc, requestedEditPolicy);

    public SyncCursorSnapshot AcknowledgeMaterializedSyncCursor(
        string streamId,
        string? materializedCursor,
        long sequenceGeneration,
        DateTimeOffset verifiedUtc,
        bool clearResolvedGap = false) =>
        CursorConflictGuard.AcknowledgeMaterializedCursor(
            streamId,
            materializedCursor,
            sequenceGeneration,
            verifiedUtc,
            clearResolvedGap);

    public IReadOnlyDictionary<string, SyncHealth> AccountHealth => accountHealth;

    public Task<SyncHealth> SyncAccountAsync(string accountId, CancellationToken cancellationToken) =>
        SyncAccountCoreAsync(accountId,cancellationToken,completionEvidence:null);

    internal Task<SyncHealth> SyncAccountWithOriginalCompletionAsync(string accountId,
        OriginalSubscriptionCompletionInvocation completionEvidence, CancellationToken token) =>
        SyncAccountCoreAsync(accountId,token,completionEvidence);

    private async Task<SyncHealth> SyncAccountCoreAsync(string accountId,
        CancellationToken cancellationToken, OriginalSubscriptionCompletionInvocation? completionEvidence)
    {
        var account = (await configurationStore.ListAsync(cancellationToken))
            .FirstOrDefault(item => item.AccountId == accountId);
        if (account is null)
        {
            return new SyncHealth(
                SyncHealthState.ManualActionRequired,
                LastSuccessfulSync: null,
                LastAttemptAt: DateTimeOffset.UtcNow,
                UserAction: "Add or reconnect this account.",
                LastError: "This account is not configured.");
        }

        if (AccountConfigurationStore.IsConnectionVerificationHeld(account))
        {
            var held = AccountConfigurationStore.ConnectionVerificationHoldHealth(account);
            accountHealth[account.AccountId] = held;
            return held;
        }

        if (!(account.SyncPolicy?.IsEnabled ?? true))
        {
            var paused = PausedHealth(account);
            accountHealth[account.AccountId] = paused;
            return paused;
        }

        return await SyncConfiguredAccountOnceAsync(account, cancellationToken,completionEvidence);
    }

    public Task<IReadOnlyDictionary<string, SyncHealth>> SyncAllAsync(CancellationToken cancellationToken) =>
        SyncAllCoreAsync(cancellationToken,completionEvidence:null);

    internal Task<IReadOnlyDictionary<string, SyncHealth>> SyncAllWithOriginalCompletionAsync(
        OriginalSubscriptionCompletionInvocation completionEvidence, CancellationToken token) =>
        SyncAllCoreAsync(token,completionEvidence);

    private async Task<IReadOnlyDictionary<string, SyncHealth>> SyncAllCoreAsync(
        CancellationToken cancellationToken, OriginalSubscriptionCompletionInvocation? completionEvidence)
    {
        var accounts = await configurationStore.ListAsync(cancellationToken);
        foreach (var account in accounts)
        {
            if (AccountConfigurationStore.IsConnectionVerificationHeld(account))
            {
                accountHealth[account.AccountId] = AccountConfigurationStore.ConnectionVerificationHoldHealth(account);
            }
            else if (account.SyncPolicy?.IsEnabled ?? true)
            {
                await SyncConfiguredAccountOnceAsync(account, cancellationToken,completionEvidence);
            }
            else
            {
                accountHealth[account.AccountId] = PausedHealth(account);
            }
        }

        return new Dictionary<string, SyncHealth>(accountHealth);
    }

    public async Task QuiesceAccountAsync(string accountId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        var gate = accountSyncGates.GetOrAdd(accountId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        gate.Release();
        await configurationStore.WaitForAccountSyncQuiescenceAsync(accountId, cancellationToken);
    }

    private async Task<SyncHealth> SyncConfiguredAccountOnceAsync(
        StoredImapSmtpAccount account,
        CancellationToken cancellationToken,
        OriginalSubscriptionCompletionInvocation? completionEvidence = null)
    {
        var gate = accountSyncGates.GetOrAdd(account.AccountId, _ => new SemaphoreSlim(1, 1));
        var acquiredImmediately = await gate.WaitAsync(0, cancellationToken);
        if (!acquiredImmediately)
        {
            await gate.WaitAsync(cancellationToken);
        }

        try
        {
            var latest = (await configurationStore.ListAsync(cancellationToken))
                .FirstOrDefault(item => item.AccountId == account.AccountId);
            if (latest is null)
            {
                return new SyncHealth(
                    SyncHealthState.ManualActionRequired,
                    LastSuccessfulSync: null,
                    LastAttemptAt: DateTimeOffset.UtcNow,
                    UserAction: "Add or reconnect this account.",
                    LastError: "This account is not configured.");
            }

            if (AccountConfigurationStore.IsConnectionVerificationHeld(latest))
            {
                var held = AccountConfigurationStore.ConnectionVerificationHoldHealth(latest);
                accountHealth[latest.AccountId] = held;
                return held;
            }

            if (!(latest.SyncPolicy?.IsEnabled ?? true))
            {
                var paused = PausedHealth(latest);
                accountHealth[latest.AccountId] = paused;
                return paused;
            }

            if (!acquiredImmediately &&
                accountHealth.TryGetValue(account.AccountId, out var completedHealth) &&
                completedHealth.State != SyncHealthState.Syncing)
            {
                return completedHealth;
            }

            if (completionEvidence is not null)
            {
                var originalOwner=configurationStore.TryAcquireAccountSyncLease(latest.AccountId);
                if (originalOwner is null)
                {
                    var syncingElsewhere=SyncingElsewhereHealth(latest);
                    accountHealth[latest.AccountId]=syncingElsewhere;
                    return syncingElsewhere;
                }
                OriginalSubscriptionAccountReturn<SyncHealth>? actualReturn=null;
                Exception? accountFailure=null;
                try
                {
                    actualReturn=completionEvidence.StartAccountReturn(originalOwner,latest.AccountId,
                        (capture,ct)=>SyncConfiguredAccountAsync(latest,originalOwner,ct,completionCapture:capture),
                        cancellationToken);
                    var health=await actualReturn.TakeResultAsync();
                    // The original invocation owns its compact envelope BEFORE
                    // another account starts. This handle is borrowed only.
                    _=actualReturn.TakeClosedEvidence();
                    return health;
                }
                catch(Exception originalFailure)
                {
                    accountFailure=originalFailure;
                    throw;
                }
                finally
                {
                    try
                    {
                        if(actualReturn is null)await originalOwner.DisposeAsync();
                        else await actualReturn.RejectAsync();
                    }
                    catch(Exception retirement)
                    {
                        if(accountFailure is not null)throw new AggregateException(accountFailure,retirement);
                        throw;
                    }
                }
            }

            await using var processLease = configurationStore.TryAcquireAccountSyncLease(latest.AccountId);
            if (processLease is null)
            {
                var syncingElsewhere = SyncingElsewhereHealth(latest);
                accountHealth[latest.AccountId] = syncingElsewhere;
                return syncingElsewhere;
            }

            return await SyncConfiguredAccountAsync(latest, processLease, cancellationToken);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<SyncHealth> SyncConfiguredAccountAsync(
        StoredImapSmtpAccount account, ProviderAccountWriterLease owner,
        CancellationToken cancellationToken,
        OriginalAccountSyncClaim? expectedOriginal = null,
        OriginalAccountSyncExecution? originalExecution = null,
        OriginalSubscriptionAccountCaptureContext? completionCapture = null)
    {
        var startedAt = DateTimeOffset.UtcNow;
        var staged = await configurationStore.UpdateAsync(
            account.AccountId,
            current =>
            {
                if (expectedOriginal is not null && !expectedOriginal.Matches(current))
                    throw new OriginalAccountStageMismatchException();
                if (expectedOriginal is not null && originalExecution is not null)
                    originalExecution.StagedOriginal = true;
                if (AccountConfigurationStore.IsConnectionVerificationHeld(current) || !(current.SyncPolicy?.IsEnabled ?? true))
                {
                    return current;
                }

                var syncing = new SyncHealth(
                    SyncHealthState.Syncing,
                    current.Health?.LastSuccessfulSync,
                    startedAt,
                    UserAction: null,
                    LastError: null,
                    ConsecutiveFailureCount: current.Health?.ConsecutiveFailureCount ?? 0);
                return SyncHealthTimeline.WithHealthEvent(
                    current,
                    syncing,
                    "Sync started.",
                    startedAt);
            },
            cancellationToken);
        if (staged is null)
        {
            return RemovedDuringSyncHealth(account, startedAt);
        }

        if (expectedOriginal is not null &&
            (originalExecution?.StagedOriginal != true || !expectedOriginal.Matches(staged)))
            return OriginalAccountChangedHealth(account.AccountId, startedAt);

        if (AccountConfigurationStore.IsConnectionVerificationHeld(staged))
        {
            var held = AccountConfigurationStore.ConnectionVerificationHoldHealth(staged);
            accountHealth[staged.AccountId] = held;
            return held;
        }

        if (!(staged.SyncPolicy?.IsEnabled ?? true))
        {
            var paused = PausedHealth(staged);
            accountHealth[staged.AccountId] = paused;
            return paused;
        }

        account = staged;
        accountHealth[account.AccountId] = account.Health!;

        ProviderSyncSummary? providerProgress = null;
        var postReplayRetainedObservationUncertain = false;
        try
        {
            var policy = account.SyncPolicy ?? ProductionDefaults.DefaultSyncPolicy;
            // The staged configuration result is the logical effect-start
            // snapshot. Retained writer ownership prevents a different
            // connection/principal/incarnation from taking this account while
            // provider and replay work use this exact staged value.
            if (originalExecution is not null) originalExecution.ProviderMayHaveStarted = true;
            var summary = await SyncProviderAsync(account, policy, owner, cancellationToken);
            providerProgress = ProviderSyncPresentation.ForAccount(summary, account.AccountId);
            if (ProviderSyncPresentation.RequiresRecovery(providerProgress))
            {
                var held = ProviderSyncPresentation.WithProgress(new SyncHealth(
                    SyncHealthState.ManualActionRequired,
                    account.Health?.LastSuccessfulSync,
                    summary.CompletedAt,
                    UserAction: "Review retained content publication state before retrying this account.",
                    LastError: "Provider sync stopped for content recovery review; acknowledged changes remain saved.",
                    NextRetryAt: null,
                    RetryStatus: "Provider sync is incomplete. Queued operations were not replayed.",
                    ConsecutiveFailureCount: account.Health?.ConsecutiveFailureCount ?? 0), providerProgress);
                return await PersistHealthIfActiveAsync(account.AccountId, held,
                    "Sync stopped for content recovery review; queued operations were not replayed. " +
                    ProviderSyncPresentation.Describe(providerProgress), summary.CompletedAt, cancellationToken);
            }
            var replayAllowed = applicationExtent.Availability(TapalAppEffect.ProviderMailChanges).IsAvailable;
            if (replayAllowed && originalExecution is not null) originalExecution.ReplayMayHaveStarted = true;
            // An empty summary is only this process's no-replay observation. No
            // eligible claim, queued-row change or provider write occurred here.
            var replay = replayAllowed
                ? await ReplayQueuedOperationsAsync(account, policy, owner, cancellationToken,completionCapture)
                : new ProviderOperationReplaySummary(0, 0, 0, DateTimeOffset.UtcNow);
            var retainedObservationFailedAfterReplayFailure = false;

            if (!IsNativeGmail(account) && !IsNativeGraph(account))
            {
                // Replay can issue a retained destination case after the
                // newest-window summary was observed. Recheck under this same
                // account owner before assigning a successful-sync timestamp.
                postReplayRetainedObservationUncertain = true;
                try
                {
                    var retained = await imapSmtpSyncService.HasRetainedDestinationScanIntentWithWriterAsync(
                        AccountConfigurationStore.ToSettings(account), owner, cancellationToken);
                    var accepted = providerProgress ?? throw new InvalidDataException("Provider sync returned no account progress.");
                    providerProgress = accepted with
                    {
                        HasRetainedImapDestinationScanIntent = accepted.HasRetainedImapDestinationScanIntent || retained
                    };
                    postReplayRetainedObservationUncertain = false;
                }
                catch (Exception error) when (error is not OperationCanceledException && replay.Failed > 0)
                {
                    // Keep an already acknowledged replay failure primary. The
                    // retained state is unknown, so do not stamp a new success.
                    retainedObservationFailedAfterReplayFailure = true;
                    System.Diagnostics.Debug.WriteLine($"Post-replay retained-state observation failed: {error.GetType().Name}");
                }
            }

            var health = replay.Failed > 0
                ? new SyncHealth(
                    SyncHealthState.Faulted,
                    retainedObservationFailedAfterReplayFailure ? account.Health?.LastSuccessfulSync :
                        ProviderSyncPresentation.SuccessfulCompletion(providerProgress) ?? account.Health?.LastSuccessfulSync,
                    replay.CompletedAt,
                    UserAction: "Open account settings and review queued provider actions.",
                    LastError: $"{replay.Failed} queued operation(s) failed to replay." +
                        (replay.HasHeldReview ? " Other mail actions remain held for review." : string.Empty) +
                        (retainedObservationFailedAfterReplayFailure
                            ? " Retained local recovery state could not be inspected." : string.Empty),
                    NextRetryAt: replay.CompletedAt.AddMinutes(10),
                    RetryStatus: "Tapal will retry queued operations on the next sync after you review provider actions." +
                        (retainedObservationFailedAfterReplayFailure
                            ? " Review local mail recovery state in Diagnostics before retrying." : string.Empty),
                    ConsecutiveFailureCount: (account.Health?.ConsecutiveFailureCount ?? 0) + 1)
                : replay.HasHeldReview
                    ? new SyncHealth(
                        SyncHealthState.ManualActionRequired,
                        ProviderSyncPresentation.SuccessfulCompletion(providerProgress) ?? account.Health?.LastSuccessfulSync,
                        replay.CompletedAt,
                        UserAction: "Open Settings > Diagnostics to review held mail actions and their provider state.",
                        LastError: "One or more queued mail actions remain held for review." +
                            (replay.Conflicted > 0
                                ? $" {replay.Conflicted} other queued operation(s) stopped after a remote message change."
                                : string.Empty),
                        NextRetryAt: null,
                        RetryStatus: "Mail sync completed; held actions will not retry automatically.",
                        ConsecutiveFailureCount: 0)
                : replay.Conflicted > 0
                    ? new SyncHealth(
                        SyncHealthState.Connected,
                        ProviderSyncPresentation.SuccessfulCompletion(providerProgress) ?? account.Health?.LastSuccessfulSync,
                        replay.CompletedAt,
                        UserAction: "Open Settings > Diagnostics to review and dismiss the stopped mail action.",
                        LastError: $"{replay.Conflicted} queued operation(s) stopped because provider mail or its destination changed.",
                        NextRetryAt: null,
                        RetryStatus: "Mail sync completed. Conflicted actions will not retry automatically.",
                        ConsecutiveFailureCount: 0)
                    : new SyncHealth(
                        SyncHealthState.Connected,
                        ProviderSyncPresentation.SuccessfulCompletion(providerProgress) ?? account.Health?.LastSuccessfulSync,
                        replay.CompletedAt,
                        UserAction: null,
                        LastError: null,
                        RetryStatus: summary.ContentOutcomes is null ? "Account is up to date." : "Selected sync work completed.",
                        ConsecutiveFailureCount: 0);
            if (!replayAllowed && health.State == SyncHealthState.Connected)
                health = health with { RetryStatus = "Receiving completed; outgoing provider actions remain paused in this preview." };
            health = ProviderSyncPresentation.WithProgress(health, providerProgress);
            return await PersistHealthIfActiveAsync(
                account.AccountId,
                health,
                replay.Failed > 0
                    ? $"{replay.Failed} queued operation(s) failed after provider sync."
                    : replay.HasHeldReview
                        ? "Mail sync completed; one or more queued mail actions remain held for review."
                        : replay.Conflicted > 0
                            ? $"Sync completed; {replay.Conflicted} queued operation(s) stopped after a remote message change."
                            : providerProgress?.HasRetainedImapDestinationScanIntent == true
                                ? "Sync observed a retained IMAP destination recovery case; review is required. " + ProviderSyncPresentation.Describe(providerProgress)
                            : ProviderSyncPresentation.RequiresSummaryReview(providerProgress)
                                ? "Sync left provider data unverified or unapplied; review is required. " + ProviderSyncPresentation.Describe(providerProgress)
                                : (replayAllowed ? "Sync completed. " : "Receiving completed; outgoing provider actions remain paused. ") + ProviderSyncPresentation.Describe(providerProgress),
                replay.CompletedAt,
                cancellationToken);
        }
        catch (OperationCanceledException exception)
        {
            completionCapture?.RecordBodyFailure(exception);
            var progress = ProviderSyncPresentation.SafeProgress(exception, providerProgress, account.AccountId);
            var stoppedAt = DateTimeOffset.UtcNow;
            var stopped = new SyncHealth(
                SyncHealthState.Ready,
                (postReplayRetainedObservationUncertain ? null :
                    ProviderSyncPresentation.SuccessfulCompletion(providerProgress)) ?? account.Health?.LastSuccessfulSync,
                stoppedAt,
                UserAction: "Refresh this account when you are ready to try again.",
                LastError: null,
                NextRetryAt: stoppedAt,
                RetryStatus: "Sync stopped; acknowledged changes remain saved.",
                ConsecutiveFailureCount: account.Health?.ConsecutiveFailureCount ?? 0);
            stopped = ProviderSyncPresentation.WithProgress(stopped, progress);
            try
            {
                await PersistHealthIfActiveAsync(account.AccountId, stopped,
                    "Sync was stopped before completion. " + ProviderSyncPresentation.Describe(progress),
                    stoppedAt, CancellationToken.None);
            }
            catch (Exception persistenceError)
            {
                accountHealth[account.AccountId] = stopped;
                System.Diagnostics.Debug.WriteLine($"Sync cancellation health persistence failed: {persistenceError.GetType().Name}");
            }
            throw;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            completionCapture?.RecordBodyFailure(exception);
            var progress = ProviderSyncPresentation.SafeProgress(exception, providerProgress, account.AccountId);
            var cause = ProviderSyncPresentation.Cause(exception);
            var fault = ToUserActionableHealth(cause, account, startedAt);
            if (!postReplayRetainedObservationUncertain &&
                ProviderSyncPresentation.SuccessfulCompletion(providerProgress) is { } completedAt)
                fault = fault with { LastSuccessfulSync = completedAt };
            fault = ProviderSyncPresentation.WithProgress(fault, progress);
            try
            {
                return await PersistHealthIfActiveAsync(account.AccountId, fault,
                    SyncFailureSummary(fault, cause) + " " + ProviderSyncPresentation.Describe(progress),
                    DateTimeOffset.UtcNow, cancellationToken);
            }
            catch (Exception persistenceError)
            {
                accountHealth[account.AccountId] = fault;
                System.Diagnostics.Debug.WriteLine($"Sync failure health persistence failed: {persistenceError.GetType().Name}");
                return fault;
            }
        }
    }

    private async Task<SyncHealth> PersistHealthIfActiveAsync(
        string accountId,
        SyncHealth health,
        string summary,
        DateTimeOffset occurredAt,
        CancellationToken cancellationToken)
    {
        var persisted = await configurationStore.UpdateAsync(
            accountId,
            current =>
                !AccountConfigurationStore.IsConnectionVerificationHeld(current) && (current.SyncPolicy?.IsEnabled ?? true)
                    ? SyncHealthTimeline.WithHealthEvent(current, health, summary, occurredAt)
                    : current,
            cancellationToken);
        if (persisted is null)
        {
            accountHealth.TryRemove(accountId, out _);
            return RemovedDuringSyncHealth(accountId, health.LastSuccessfulSync, occurredAt);
        }

        if (AccountConfigurationStore.IsConnectionVerificationHeld(persisted))
        {
            var held = AccountConfigurationStore.ConnectionVerificationHoldHealth(persisted);
            accountHealth[accountId] = held;
            return held;
        }

        if (!(persisted.SyncPolicy?.IsEnabled ?? true))
        {
            var paused = PausedHealth(persisted);
            accountHealth[accountId] = paused;
            return paused;
        }

        accountHealth[accountId] = health;
        return health;
    }

    private static SyncHealth RemovedDuringSyncHealth(
        StoredImapSmtpAccount account,
        DateTimeOffset attemptedAt) =>
        RemovedDuringSyncHealth(account.AccountId, account.Health?.LastSuccessfulSync, attemptedAt);

    private static SyncHealth RemovedDuringSyncHealth(
        string accountId,
        DateTimeOffset? lastSuccessfulSync,
        DateTimeOffset attemptedAt) =>
        new(
            SyncHealthState.Paused,
            lastSuccessfulSync,
            attemptedAt,
            UserAction: "No action is needed if you removed this account intentionally.",
            LastError: null,
            NextRetryAt: null,
            RetryStatus: $"Account '{accountId}' was removed while sync was finishing.",
            ConsecutiveFailureCount: 0);

    private static SyncHealth PausedHealth(StoredImapSmtpAccount account) =>
        new(
            SyncHealthState.Paused,
            account.Health?.LastSuccessfulSync,
            account.Health?.LastAttemptAt,
            UserAction: "Resume this account in Settings when you want Tapal to contact the provider again.",
            LastError: null,
            NextRetryAt: null,
            RetryStatus: "Automatic sync is paused.",
            ConsecutiveFailureCount: 0);

    private static SyncHealth SyncingElsewhereHealth(StoredImapSmtpAccount account)
    {
        if (account.Health?.State == SyncHealthState.Syncing)
        {
            return account.Health with
            {
                RetryStatus = "Another Tapal window is syncing this account."
            };
        }

        return new SyncHealth(
            SyncHealthState.Syncing,
            account.Health?.LastSuccessfulSync,
            DateTimeOffset.UtcNow,
            UserAction: null,
            LastError: null,
            NextRetryAt: null,
            RetryStatus: "Another Tapal window is syncing this account.",
            ConsecutiveFailureCount: account.Health?.ConsecutiveFailureCount ?? 0);
    }

    private Task<ProviderSyncSummary> SyncProviderAsync(
        StoredImapSmtpAccount account,
        SyncPolicy policy, ProviderAccountWriterLease owner,
        CancellationToken cancellationToken)
    {
        if (IsNativeGmail(account))
        {
            HostOAuthInteractiveCapability.RequireProviderAccess(cancellationToken);
            return gmailSyncService.SyncWithWriterAsync(
                ToGmailSettings(account, policy),
                new GmailSyncOptions(
                    DownloadBodies: policy.DownloadBodies,
                    BodyDownloadLimitPerLabel: policy.BodyDownloadLimitPerFolder),
                owner, cancellationToken);
        }

        if (IsNativeGraph(account))
        {
            HostOAuthInteractiveCapability.RequireProviderAccess(cancellationToken);
            return graphMailSyncService.SyncWithWriterAsync(
                ToGraphSettings(account, policy),
                new GraphSyncOptions(
                    DownloadBodies: policy.DownloadBodies,
                    BodyDownloadLimitPerFolder: policy.BodyDownloadLimitPerFolder),
                owner, cancellationToken);
        }

        return imapSmtpSyncService.SyncWithWriterAsync(
            AccountConfigurationStore.ToSettings(account),
            new ImapSmtpSyncOptions(
                DownloadBodies: policy.DownloadBodies,
                BodyDownloadLimitPerFolder: policy.BodyDownloadLimitPerFolder,
                UseIdleWhenAvailable: false),
            owner, cancellationToken);
    }

    private Task<ProviderOperationReplaySummary> ReplayQueuedOperationsAsync(
        StoredImapSmtpAccount account,
        SyncPolicy policy, ProviderAccountWriterLease owner,
        CancellationToken cancellationToken,
        OriginalSubscriptionAccountCaptureContext? completionCapture = null)
    {
        var replayLimit = Math.Clamp(policy.HeaderBatchSize, 25, 250);
        if(completionCapture is not null)
        {
            if(IsNativeGmail(account))return gmailSyncService.ReplayWithWriterAsync(
                ToGmailSettings(account,policy),replayLimit,owner,completionCapture,cancellationToken);
            if(IsNativeGraph(account))return graphMailSyncService.ReplayWithWriterAsync(
                ToGraphSettings(account,policy),replayLimit,owner,completionCapture,cancellationToken);
            return imapSmtpSyncService.ReplayWithWriterAsync(AccountConfigurationStore.ToSettings(account),
                replayLimit,owner,completionCapture,cancellationToken);
        }
        if (IsNativeGmail(account))
        {
            return gmailSyncService.ReplayWithWriterAsync(
                ToGmailSettings(account, policy),
                replayLimit,
                owner,
                cancellationToken);
        }

        if (IsNativeGraph(account))
        {
            return graphMailSyncService.ReplayWithWriterAsync(
                ToGraphSettings(account, policy),
                replayLimit,
                owner, cancellationToken);
        }

        return imapSmtpSyncService.ReplayWithWriterAsync(
            AccountConfigurationStore.ToSettings(account),
            replayLimit, owner,
            cancellationToken);
    }

    private static bool IsNativeGmail(StoredImapSmtpAccount account) =>
        account.ProviderProfileId == GmailProvider.Descriptor.Id &&
        account.AuthenticationKind == MailAuthenticationKind.OAuth2Bearer;

    private static bool IsNativeGraph(StoredImapSmtpAccount account) =>
        account.ProviderProfileId == GraphProvider.Descriptor.Id &&
        account.AuthenticationKind == MailAuthenticationKind.OAuth2Bearer;

    private static GmailAccountSettings ToGmailSettings(
        StoredImapSmtpAccount account,
        SyncPolicy policy) =>
        new(
            AccountId: account.AccountId,
            DisplayName: account.DisplayName,
            EmailAddress: account.EmailAddress,
            CredentialSecretName: account.SecretName,
            MaxMessagesPerLabel: Math.Clamp(policy.HeaderBatchSize, 25, 500))
        {
            AccountIncarnationId = account.AccountIncarnationId,
            InitialSpecialFolderPolicy = account.InitialSpecialFolderChoice ?? account.SpecialFolderBaseline ?? MailSpecialFolderViewPolicy.ExistingInstall,
            InitialSpecialFolderBaselineNewInstall = account.SpecialFolderBaseline == MailSpecialFolderViewPolicy.NewInstall,
            GooglePrincipal = account.GooglePrincipal,
            WriterGeneration = account.WriterGeneration
        };

    private static GraphAccountSettings ToGraphSettings(
        StoredImapSmtpAccount account,
        SyncPolicy policy) =>
        new(
            AccountId: account.AccountId,
            DisplayName: account.DisplayName,
            EmailAddress: account.EmailAddress,
            CredentialSecretName: account.SecretName,
            MaxMessagesPerFolder: Math.Clamp(policy.HeaderBatchSize, 25, 1000),
            ContactFolderId: account.ContactFolderSelection?.IsSpecificFolder == true
                ? account.ContactFolderSelection.FolderId
                : null)
        {
            AccountIncarnationId = account.AccountIncarnationId,
            InitialSpecialFolderPolicy = account.InitialSpecialFolderChoice ?? account.SpecialFolderBaseline ?? MailSpecialFolderViewPolicy.ExistingInstall,
            InitialSpecialFolderBaselineNewInstall = account.SpecialFolderBaseline == MailSpecialFolderViewPolicy.NewInstall,
            MicrosoftPrincipal = account.MicrosoftPrincipal,
            WriterGeneration = account.WriterGeneration
        };

    private static SyncHealth ToUserActionableHealth(
        Exception exception,
        StoredImapSmtpAccount account,
        DateTimeOffset attemptedAt)
    {
        if (exception is LocalStoreFailureException storageFailure)
        {
            return new SyncHealth(
                SyncHealthState.ManualActionRequired,
                account.Health?.LastSuccessfulSync,
                attemptedAt,
                storageFailure.UserAction,
                storageFailure.Message,
                NextRetryAt: null,
                RetryStatus: "Automatic provider sync is paused until local mailbox storage is safe.",
                ConsecutiveFailureCount: (account.Health?.ConsecutiveFailureCount ?? 0) + 1);
        }

        if (HostOAuthInteractiveCapability.IsMobileUnavailable &&
            exception is MobileOAuthProviderUnavailableException)
        {
            return new SyncHealth(
                SyncHealthState.ManualActionRequired,
                account.Health?.LastSuccessfulSync,
                attemptedAt,
                UserAction: "Use Tapal on a supported desktop host until mobile provider access is available.",
                LastError: HostOAuthInteractiveCapability.MobileProviderAccessUnavailableMessage,
                NextRetryAt: null,
                RetryStatus: "Automatic provider sync is held on this mobile build.",
                ConsecutiveFailureCount: (account.Health?.ConsecutiveFailureCount ?? 0) + 1);
        }

        var message = exception.Message;
        var lower = message.ToLowerInvariant();
        var state = exception is IOAuthFailure { Kind: OAuthFailureKind.RateLimited }
            ? SyncHealthState.RateLimited
            : exception is IOAuthFailure { Kind: OAuthFailureKind.TokenEndpointRejected }
                ? SyncHealthState.Faulted
            : exception is IOAuthFailure { Kind: OAuthFailureKind.ReconnectRequired }
                ? SyncHealthState.AuthExpired
                : lower switch
            {
                var value when value.Contains("auth", StringComparison.Ordinal) ||
                               value.Contains("login", StringComparison.Ordinal) ||
                               value.Contains("credential", StringComparison.Ordinal) =>
                    account.AuthenticationKind is MailAuthenticationKind.AppPassword
                        ? SyncHealthState.NeedsAppPassword
                        : SyncHealthState.AuthExpired,
                var value when value.Contains("rate", StringComparison.Ordinal) ||
                               value.Contains("throttle", StringComparison.Ordinal) ||
                               value.Contains("quota", StringComparison.Ordinal) ||
                               value.Contains("429", StringComparison.Ordinal) =>
                    SyncHealthState.RateLimited,
                var value when value.Contains("network", StringComparison.Ordinal) ||
                               value.Contains("timed out", StringComparison.Ordinal) ||
                               value.Contains("offline", StringComparison.Ordinal) =>
                    SyncHealthState.Offline,
                var value when value.Contains("smtp", StringComparison.Ordinal) ||
                               value.Contains("imap", StringComparison.Ordinal) =>
                    SyncHealthState.ServerRejected,
                _ => SyncHealthState.Faulted
            };

        DateTimeOffset? nextRetryAt = state switch
        {
            SyncHealthState.RateLimited => attemptedAt.AddMinutes(15),
            SyncHealthState.Offline => attemptedAt.AddMinutes(5),
            SyncHealthState.Faulted => attemptedAt.AddMinutes(10),
            _ => null
        };
        var retryStatus = state switch
        {
            SyncHealthState.RateLimited => "Provider quota or throttle detected; retry is scheduled after the rate-limit window.",
            SyncHealthState.Offline => "Network or server reachability failed; retry is scheduled automatically.",
            SyncHealthState.Faulted => "Tapal will retry after the fault cooldown unless the next attempt needs user action.",
            SyncHealthState.NeedsAppPassword or SyncHealthState.AuthExpired or SyncHealthState.ServerRejected =>
                "Reconnect or update provider settings before retrying.",
            _ => null
        };
        var action = state switch
        {
            SyncHealthState.NeedsAppPassword => "Create or update the provider app password, then reconnect this account.",
            SyncHealthState.AuthExpired => "Sign in again so Tapal can refresh provider access.",
            SyncHealthState.RateLimited => "Tapal will retry automatically after the provider quota or rate limit resets.",
            SyncHealthState.Offline => "Check the network connection; Tapal will retry when the account is reachable.",
            SyncHealthState.ServerRejected => "Check the provider server settings and whether IMAP/SMTP access is enabled.",
            _ => "Open account settings and review the provider error."
        };

        return new SyncHealth(
            state,
            account.Health?.LastSuccessfulSync,
            attemptedAt,
            action,
            SafeSyncError(state),
            nextRetryAt,
            retryStatus,
            (account.Health?.ConsecutiveFailureCount ?? 0) + 1);
    }

    private static string SafeSyncError(SyncHealthState state) =>
        state switch
        {
            SyncHealthState.NeedsAppPassword => "The provider rejected the saved app password.",
            SyncHealthState.AuthExpired => "The provider authorization expired or no longer grants the required access.",
            SyncHealthState.RateLimited => "The provider temporarily limited sync requests.",
            SyncHealthState.Offline => "The provider could not be reached over the current network.",
            SyncHealthState.ServerRejected => "The mail server rejected the sync request.",
            _ => "The provider sync did not complete."
        };

    private static string SyncFailureSummary(SyncHealth health, Exception cause) =>
        HostOAuthInteractiveCapability.IsMobileUnavailable && cause is MobileOAuthProviderUnavailableException
            ? "Sync held because mobile provider access is unavailable on this build."
            : health.State switch
        {
            SyncHealthState.NeedsAppPassword => "Sync blocked by app-password authentication.",
            SyncHealthState.AuthExpired => "Sync blocked by expired or missing provider authorization.",
            SyncHealthState.RateLimited => "Sync deferred by provider quota or rate limiting.",
            SyncHealthState.Offline => "Sync deferred while the account is offline or unreachable.",
            SyncHealthState.ServerRejected => "Sync blocked by provider server rejection.",
            SyncHealthState.ManualActionRequired => "Sync stopped because local mailbox storage needs attention.",
            _ => "Sync failed."
        };
}
