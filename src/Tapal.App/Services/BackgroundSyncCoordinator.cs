using System.Collections.Concurrent;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Providers.Gmail;
using Tapal.Providers.Graph;
using Tapal.Providers.ImapSmtp.Sync;
using Tapal.Providers.OAuth;

namespace Tapal.App.Services;

public sealed class BackgroundSyncCoordinator : IBackgroundSyncCoordinator
{
    private readonly AccountConfigurationStore configurationStore;
    private readonly ImapSmtpSyncService imapSmtpSyncService;
    private readonly GmailSyncService gmailSyncService;
    private readonly GraphMailSyncService graphMailSyncService;
    private readonly ConcurrentDictionary<string, SyncHealth> accountHealth = [];
    private readonly ConcurrentDictionary<string, SemaphoreSlim> accountSyncGates = [];

    public BackgroundSyncCoordinator(
        AccountConfigurationStore configurationStore,
        ImapSmtpSyncService imapSmtpSyncService,
        GmailSyncService gmailSyncService,
        GraphMailSyncService graphMailSyncService)
    {
        this.configurationStore = configurationStore;
        this.imapSmtpSyncService = imapSmtpSyncService;
        this.gmailSyncService = gmailSyncService;
        this.graphMailSyncService = graphMailSyncService;
    }

    public IReadOnlyDictionary<string, SyncHealth> AccountHealth => accountHealth;

    public async Task<SyncHealth> SyncAccountAsync(
        string accountId,
        CancellationToken cancellationToken)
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
                LastError: $"Account '{accountId}' is not configured.");
        }

        if (!(account.SyncPolicy?.IsEnabled ?? true))
        {
            var paused = PausedHealth(account);
            accountHealth[account.AccountId] = paused;
            return paused;
        }

        return await SyncConfiguredAccountOnceAsync(account, cancellationToken);
    }

    public async Task<IReadOnlyDictionary<string, SyncHealth>> SyncAllAsync(
        CancellationToken cancellationToken)
    {
        var accounts = await configurationStore.ListAsync(cancellationToken);
        foreach (var account in accounts)
        {
            if (account.SyncPolicy?.IsEnabled ?? true)
            {
                await SyncConfiguredAccountOnceAsync(account, cancellationToken);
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
        CancellationToken cancellationToken)
    {
        var gate = accountSyncGates.GetOrAdd(account.AccountId, _ => new SemaphoreSlim(1, 1));
        var acquiredImmediately = await gate.WaitAsync(0, cancellationToken);
        if (!acquiredImmediately)
        {
            await gate.WaitAsync(cancellationToken);
        }

        try
        {
            if (!acquiredImmediately &&
                accountHealth.TryGetValue(account.AccountId, out var completedHealth) &&
                completedHealth.State != SyncHealthState.Syncing)
            {
                return completedHealth;
            }

            var latest = (await configurationStore.ListAsync(cancellationToken))
                .FirstOrDefault(item => item.AccountId == account.AccountId);
            if (latest is null)
            {
                return new SyncHealth(
                    SyncHealthState.ManualActionRequired,
                    LastSuccessfulSync: null,
                    LastAttemptAt: DateTimeOffset.UtcNow,
                    UserAction: "Add or reconnect this account.",
                    LastError: $"Account '{account.AccountId}' is not configured.");
            }

            if (!(latest.SyncPolicy?.IsEnabled ?? true))
            {
                var paused = PausedHealth(latest);
                accountHealth[latest.AccountId] = paused;
                return paused;
            }

            await using var processLease = configurationStore.TryAcquireAccountSyncLease(latest.AccountId);
            if (processLease is null)
            {
                var syncingElsewhere = SyncingElsewhereHealth(latest);
                accountHealth[latest.AccountId] = syncingElsewhere;
                return syncingElsewhere;
            }

            return await SyncConfiguredAccountAsync(latest, cancellationToken);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<SyncHealth> SyncConfiguredAccountAsync(
        StoredImapSmtpAccount account,
        CancellationToken cancellationToken)
    {
        var startedAt = DateTimeOffset.UtcNow;
        var staged = await configurationStore.UpdateAsync(
            account.AccountId,
            current =>
            {
                if (!(current.SyncPolicy?.IsEnabled ?? true))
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

        if (!(staged.SyncPolicy?.IsEnabled ?? true))
        {
            var paused = PausedHealth(staged);
            accountHealth[staged.AccountId] = paused;
            return paused;
        }

        account = staged;
        accountHealth[account.AccountId] = account.Health!;

        try
        {
            var policy = account.SyncPolicy ?? ProductionDefaults.DefaultSyncPolicy;
            var summary = await SyncProviderAsync(account, policy, cancellationToken);
            var replay = await ReplayQueuedOperationsAsync(account, policy, cancellationToken);

            var health = replay.Failed > 0
                ? new SyncHealth(
                    SyncHealthState.Faulted,
                    summary.CompletedAt,
                    replay.CompletedAt,
                    UserAction: "Open account settings and review queued provider actions.",
                    LastError: $"{replay.Failed} queued operation(s) failed to replay.",
                    NextRetryAt: replay.CompletedAt.AddMinutes(10),
                    RetryStatus: "Tapal will retry queued operations on the next sync after you review provider actions.",
                    ConsecutiveFailureCount: (account.Health?.ConsecutiveFailureCount ?? 0) + 1)
                : replay.Conflicted > 0
                    ? new SyncHealth(
                        SyncHealthState.Connected,
                        summary.CompletedAt,
                        replay.CompletedAt,
                        UserAction: "Open Settings > Diagnostics to review and dismiss the stopped mail action.",
                        LastError: $"{replay.Conflicted} queued operation(s) stopped because provider mail or its destination changed.",
                        NextRetryAt: null,
                        RetryStatus: "Mail sync completed. Conflicted actions will not retry automatically.",
                        ConsecutiveFailureCount: 0)
                    : new SyncHealth(
                        SyncHealthState.Connected,
                        summary.CompletedAt,
                        replay.CompletedAt,
                        UserAction: null,
                        LastError: null,
                        RetryStatus: "Account is up to date.",
                        ConsecutiveFailureCount: 0);
            return await PersistHealthIfActiveAsync(
                account.AccountId,
                health,
                replay.Failed > 0
                    ? $"{replay.Failed} queued operation(s) failed after provider sync."
                    : replay.Conflicted > 0
                        ? $"Sync completed; {replay.Conflicted} queued operation(s) stopped after a remote message change."
                        : $"Sync completed: {summary.FoldersDiscovered} folder(s), {summary.MessagesImported} message(s).",
                replay.CompletedAt,
                cancellationToken);
        }
        catch (OperationCanceledException)
        {
            var stoppedAt = DateTimeOffset.UtcNow;
            var stopped = new SyncHealth(
                SyncHealthState.Ready,
                account.Health?.LastSuccessfulSync,
                stoppedAt,
                UserAction: "Refresh this account when you are ready to try again.",
                LastError: null,
                NextRetryAt: stoppedAt,
                RetryStatus: "Sync stopped safely before Tapal scheduled another attempt.",
                ConsecutiveFailureCount: account.Health?.ConsecutiveFailureCount ?? 0);
            await PersistHealthIfActiveAsync(
                account.AccountId,
                stopped,
                "Sync was stopped before completion.",
                stoppedAt,
                CancellationToken.None);
            throw;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            var fault = ToUserActionableHealth(exception, account, startedAt);
            return await PersistHealthIfActiveAsync(
                account.AccountId,
                fault,
                SyncFailureSummary(fault),
                startedAt,
                cancellationToken);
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
                (current.SyncPolicy?.IsEnabled ?? true)
                    ? SyncHealthTimeline.WithHealthEvent(current, health, summary, occurredAt)
                    : current,
            cancellationToken);
        if (persisted is null)
        {
            accountHealth.TryRemove(accountId, out _);
            return RemovedDuringSyncHealth(accountId, health.LastSuccessfulSync, occurredAt);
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
        SyncPolicy policy,
        CancellationToken cancellationToken)
    {
        if (IsNativeGmail(account))
        {
            return gmailSyncService.SyncAsync(
                ToGmailSettings(account, policy),
                new GmailSyncOptions(
                    DownloadBodies: policy.DownloadBodies,
                    BodyDownloadLimitPerLabel: policy.BodyDownloadLimitPerFolder),
                cancellationToken);
        }

        if (IsNativeGraph(account))
        {
            return graphMailSyncService.SyncAsync(
                ToGraphSettings(account, policy),
                new GraphSyncOptions(
                    DownloadBodies: policy.DownloadBodies,
                    BodyDownloadLimitPerFolder: policy.BodyDownloadLimitPerFolder),
                cancellationToken);
        }

        return imapSmtpSyncService.SyncAsync(
            AccountConfigurationStore.ToSettings(account),
            new ImapSmtpSyncOptions(
                DownloadBodies: policy.DownloadBodies,
                BodyDownloadLimitPerFolder: policy.BodyDownloadLimitPerFolder,
                UseIdleWhenAvailable: policy.UsePushWhenAvailable),
            cancellationToken);
    }

    private Task<ProviderOperationReplaySummary> ReplayQueuedOperationsAsync(
        StoredImapSmtpAccount account,
        SyncPolicy policy,
        CancellationToken cancellationToken)
    {
        var replayLimit = Math.Clamp(policy.HeaderBatchSize, 25, 250);
        if (IsNativeGmail(account))
        {
            return gmailSyncService.ReplayQueuedOperationsAsync(
                ToGmailSettings(account, policy),
                replayLimit,
                cancellationToken);
        }

        if (IsNativeGraph(account))
        {
            return graphMailSyncService.ReplayQueuedOperationsAsync(
                ToGraphSettings(account, policy),
                replayLimit,
                cancellationToken);
        }

        return imapSmtpSyncService.ReplayQueuedOperationsAsync(
            AccountConfigurationStore.ToSettings(account),
            replayLimit,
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
            MaxMessagesPerLabel: Math.Clamp(policy.HeaderBatchSize, 25, 1000));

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
                : null);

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

        var message = exception.Message;
        var lower = message.ToLowerInvariant();
        var state = exception is OAuthReconnectRequiredException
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

    private static string SyncFailureSummary(SyncHealth health) =>
        health.State switch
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
