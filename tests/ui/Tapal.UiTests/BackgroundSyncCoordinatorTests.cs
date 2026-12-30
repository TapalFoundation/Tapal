using Tapal.App.Services;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Data.Store.Sqlite;
using Tapal.Platform;
using Tapal.Providers.Gmail;
using Tapal.Providers.Graph;
using Tapal.Providers.ImapSmtp.Configuration;
using Tapal.Providers.ImapSmtp.Protocol;
using Tapal.Providers.ImapSmtp.Sync;
using Tapal.Providers.OAuth;

namespace Tapal.UiTests;

public sealed class BackgroundSyncCoordinatorTests
{
    [Fact]
    public async Task Sync_account_dispatches_native_gmail_and_replays_provider_neutral_queue()
    {
        using var fixture = await SyncFixture.CreateAsync();
        var gmail = new FakeGmailClient();
        var graph = new FakeGraphClient();
        var coordinator = fixture.CreateCoordinator(gmail, graph);
        var account = fixture.NativeAccount("acct-gmail", "Gmail", "reader@gmail.com", GmailProvider.Descriptor.Id);
        await fixture.SaveAccountAsync(account, CancellationToken.None);
        await fixture.SecretStore.SaveAsync(account.SecretName, "gmail-token", CancellationToken.None);
        await fixture.EnqueueOperationAsync(
            account.AccountId,
            MessageOperationKind.Send,
            new SendMailRequest(
                account.EmailAddress,
                ["target@example.com"],
                [],
                [],
                "Native Gmail send",
                "Body",
                null,
                []),
            cancellationToken: CancellationToken.None);

        var health = await coordinator.SyncAccountAsync(account.AccountId, CancellationToken.None);
        var pending = await fixture.Store.GetPendingOperationsAsync(10, CancellationToken.None);

        Assert.Equal(SyncHealthState.Connected, health.State);
        Assert.Equal(1, gmail.ListLabelsCalls);
        Assert.Equal("Native Gmail send", Assert.Single(gmail.Sent).Subject);
        Assert.Empty(pending);
        Assert.Equal(0, fixture.Imap.ListFoldersCalls);
    }

    [Fact]
    public async Task Remote_message_conflict_stays_visible_without_blocking_later_account_sync()
    {
        using var fixture = await SyncFixture.CreateAsync();
        var gmail = new FakeGmailClient();
        gmail.MissingMessageIds.Add("removed-provider-message");
        var coordinator = fixture.CreateCoordinator(gmail, new FakeGraphClient());
        var account = fixture.NativeAccount(
            "acct-gmail-conflict",
            "Gmail",
            "reader@gmail.com",
            GmailProvider.Descriptor.Id);
        await fixture.SaveAccountAsync(account, CancellationToken.None);
        await fixture.SecretStore.SaveAsync(account.SecretName, "gmail-token", CancellationToken.None);
        await fixture.SeedLocalMessageAsync(account.AccountId, "local-removed-message", "INBOX", "removed-provider-message", CancellationToken.None);
        await fixture.EnqueueOperationAsync(
            account.AccountId,
            MessageOperationKind.MarkRead,
            new MarkReadMailOperation(
                new RemoteMessageLocation("INBOX", "removed-provider-message"),
                IsRead: true),
            "local-removed-message",
            CancellationToken.None);

        var first = await coordinator.SyncAccountAsync(account.AccountId, CancellationToken.None);
        var second = await coordinator.SyncAccountAsync(account.AccountId, CancellationToken.None);
        var conflict = Assert.Single(await fixture.Store.ListQueuedOperationsAsync(10, CancellationToken.None));

        Assert.Equal(SyncHealthState.Connected, first.State);
        Assert.Equal(SyncHealthState.Connected, second.State);
        Assert.True(conflict.HasConflict);
        Assert.Null(second.NextRetryAt);
        Assert.Contains("dismiss", second.UserAction, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("will not retry", second.RetryStatus, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(2, gmail.ListLabelsCalls);

        await fixture.Store.CancelOperationAsync(conflict.Id, DateTimeOffset.UtcNow, CancellationToken.None);
        var afterDismiss = await coordinator.SyncAccountAsync(account.AccountId, CancellationToken.None);

        Assert.Equal(SyncHealthState.Connected, afterDismiss.State);
        Assert.Null(afterDismiss.UserAction);
        Assert.Null(afterDismiss.LastError);
        Assert.Equal(3, gmail.ListLabelsCalls);
    }

    [Fact]
    public async Task Overlapping_account_syncs_share_one_provider_run()
    {
        using var fixture = await SyncFixture.CreateAsync();
        var gmail = new FakeGmailClient { BlockListLabels = true };
        var coordinator = fixture.CreateCoordinator(gmail, new FakeGraphClient());
        var account = fixture.NativeAccount("acct-overlap", "Gmail", "reader@gmail.com", GmailProvider.Descriptor.Id);
        await fixture.SaveAccountAsync(account, CancellationToken.None);
        await fixture.SecretStore.SaveAsync(account.SecretName, "gmail-token", CancellationToken.None);

        var firstSync = coordinator.SyncAccountAsync(account.AccountId, CancellationToken.None);
        await gmail.ListLabelsEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var secondSync = coordinator.SyncAccountAsync(account.AccountId, CancellationToken.None);
        await Task.Delay(100);
        gmail.AllowListLabels.TrySetResult();
        var results = await Task.WhenAll(firstSync, secondSync);

        Assert.All(results, health => Assert.Equal(SyncHealthState.Connected, health.State));
        Assert.Equal(1, gmail.ListLabelsCalls);
    }

    [Fact]
    public async Task Separate_coordinators_share_one_account_sync_process_lease()
    {
        using var fixture = await SyncFixture.CreateAsync();
        var gmail = new FakeGmailClient { BlockListLabels = true };
        var firstCoordinator = fixture.CreateCoordinator(gmail, new FakeGraphClient());
        var secondCoordinator = fixture.CreateCoordinator(gmail, new FakeGraphClient());
        var account = fixture.NativeAccount("acct-process-overlap", "Gmail", "reader@gmail.com", GmailProvider.Descriptor.Id);
        await fixture.SaveAccountAsync(account, CancellationToken.None);
        await fixture.SecretStore.SaveAsync(account.SecretName, "gmail-token", CancellationToken.None);

        var firstSync = firstCoordinator.SyncAccountAsync(account.AccountId, CancellationToken.None);
        await gmail.ListLabelsEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var competing = await secondCoordinator.SyncAccountAsync(account.AccountId, CancellationToken.None);

        Assert.Equal(SyncHealthState.Syncing, competing.State);
        Assert.Contains("another Tapal window", competing.RetryStatus, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, gmail.ListLabelsCalls);
        gmail.AllowListLabels.TrySetResult();
        Assert.Equal(SyncHealthState.Connected, (await firstSync).State);
    }

    [Fact]
    public async Task Separate_coordinator_quiescence_waits_for_account_sync_process_lease()
    {
        using var fixture = await SyncFixture.CreateAsync();
        var gmail = new FakeGmailClient { BlockListLabels = true };
        var syncingCoordinator = fixture.CreateCoordinator(gmail, new FakeGraphClient());
        var quiescingCoordinator = fixture.CreateCoordinator(gmail, new FakeGraphClient());
        var account = fixture.NativeAccount("acct-process-quiesce", "Gmail", "reader@gmail.com", GmailProvider.Descriptor.Id);
        await fixture.SaveAccountAsync(account, CancellationToken.None);
        await fixture.SecretStore.SaveAsync(account.SecretName, "gmail-token", CancellationToken.None);

        var sync = syncingCoordinator.SyncAccountAsync(account.AccountId, CancellationToken.None);
        await gmail.ListLabelsEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var quiesce = quiescingCoordinator.QuiesceAccountAsync(account.AccountId, CancellationToken.None);
        await Task.Delay(100);
        Assert.False(quiesce.IsCompleted);

        gmail.AllowListLabels.TrySetResult();
        await sync;
        await quiesce.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Account_quiescence_waits_for_active_provider_sync()
    {
        using var fixture = await SyncFixture.CreateAsync();
        var gmail = new FakeGmailClient { BlockListLabels = true };
        var coordinator = fixture.CreateCoordinator(gmail, new FakeGraphClient());
        var account = fixture.NativeAccount("acct-quiesce", "Gmail", "reader@gmail.com", GmailProvider.Descriptor.Id);
        await fixture.SaveAccountAsync(account, CancellationToken.None);
        await fixture.SecretStore.SaveAsync(account.SecretName, "gmail-token", CancellationToken.None);

        var sync = coordinator.SyncAccountAsync(account.AccountId, CancellationToken.None);
        await gmail.ListLabelsEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var quiesce = coordinator.QuiesceAccountAsync(account.AccountId, CancellationToken.None);
        await Task.Delay(100);
        Assert.False(quiesce.IsCompleted);

        gmail.AllowListLabels.TrySetResult();
        await sync;
        await quiesce.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Account_removed_during_sync_is_not_recreated_by_health_persistence()
    {
        using var fixture = await SyncFixture.CreateAsync();
        var gmail = new FakeGmailClient { BlockListLabels = true };
        var coordinator = fixture.CreateCoordinator(gmail, new FakeGraphClient());
        var account = fixture.NativeAccount("acct-remove-race", "Gmail", "reader@gmail.com", GmailProvider.Descriptor.Id);
        await fixture.SaveAccountAsync(account, CancellationToken.None);
        await fixture.SecretStore.SaveAsync(account.SecretName, "gmail-token", CancellationToken.None);

        var sync = coordinator.SyncAccountAsync(account.AccountId, CancellationToken.None);
        await gmail.ListLabelsEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            using var competingLeaseTimeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                fixture.Configuration.AcquireAccountSyncLeaseAsync(account.AccountId, competingLeaseTimeout.Token));
        }
        finally
        {
            gmail.AllowListLabels.TrySetResult();
        }
        var result = await sync;

        Assert.Equal(SyncHealthState.Connected, result.State);
        var removalError = await Assert.ThrowsAsync<NotSupportedException>(() =>
            fixture.RemoveAccountAsync(account.AccountId, CancellationToken.None));
        Assert.Contains("exact-operation", removalError.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Single(await fixture.Configuration.ListAsync(CancellationToken.None));
        Assert.Equal(SyncHealthState.Connected, Assert.Single(coordinator.AccountHealth.Values).State);
    }

    [Fact]
    public async Task Account_paused_during_sync_stays_paused_after_provider_returns()
    {
        using var fixture = await SyncFixture.CreateAsync();
        var gmail = new FakeGmailClient { BlockListLabels = true };
        var coordinator = fixture.CreateCoordinator(gmail, new FakeGraphClient());
        var account = fixture.NativeAccount("acct-pause-race", "Gmail", "reader@gmail.com", GmailProvider.Descriptor.Id);
        await fixture.SaveAccountAsync(account, CancellationToken.None);
        await fixture.SecretStore.SaveAsync(account.SecretName, "gmail-token", CancellationToken.None);

        var sync = coordinator.SyncAccountAsync(account.AccountId, CancellationToken.None);
        await gmail.ListLabelsEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            var ownershipError = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                fixture.Configuration.UpdateAsync(
                    account.AccountId,
                    current => current with
                    {
                        SyncPolicy = (current.SyncPolicy ?? ProductionDefaults.DefaultSyncPolicy) with { IsEnabled = false },
                        Health = new SyncHealth(
                            SyncHealthState.Paused,
                            current.Health?.LastSuccessfulSync,
                            DateTimeOffset.UtcNow,
                            "Resume this account when you want to sync again.",
                            null)
                    },
                    CancellationToken.None));
            Assert.Contains("retained account ownership", ownershipError.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            gmail.AllowListLabels.TrySetResult();
        }
        var firstResult = await sync;
        Assert.Equal(SyncHealthState.Connected, firstResult.State);

        await using (var pauseOwner = await fixture.Configuration.AcquireAccountSyncLeaseAsync(account.AccountId, CancellationToken.None))
        {
            await fixture.Configuration.UpdateAsync(
                account.AccountId,
                current => current with
                {
                    SyncPolicy = (current.SyncPolicy ?? ProductionDefaults.DefaultSyncPolicy) with { IsEnabled = false },
                    Health = new SyncHealth(
                        SyncHealthState.Paused,
                        current.Health?.LastSuccessfulSync,
                        DateTimeOffset.UtcNow,
                        "Resume this account when you want to sync again.",
                        null)
                },
                CancellationToken.None,
                pauseOwner);
        }

        var result = await coordinator.SyncAccountAsync(account.AccountId, CancellationToken.None);
        Assert.Equal(SyncHealthState.Paused, result.State);
        Assert.Equal(1, gmail.ListLabelsCalls);
        var stored = Assert.Single(await fixture.Configuration.ListAsync(CancellationToken.None));
        Assert.False(stored.SyncPolicy?.IsEnabled);
        Assert.Equal(SyncHealthState.Paused, stored.Health?.State);
    }

    [Fact]
    public async Task Sync_account_dispatches_native_graph_and_replays_provider_neutral_queue()
    {
        using var fixture = await SyncFixture.CreateAsync();
        var gmail = new FakeGmailClient();
        var graph = new FakeGraphClient();
        var coordinator = fixture.CreateCoordinator(gmail, graph);
        var account = fixture.NativeAccount("acct-graph", "Outlook", "reader@outlook.com", GraphProvider.Descriptor.Id);
        await fixture.SaveAccountAsync(account, CancellationToken.None);
        await fixture.SecretStore.SaveAsync(account.SecretName, "graph-token", CancellationToken.None);
        await fixture.SeedLocalMessageAsync(account.AccountId, "local-graph-1", "inbox", "graph-provider-1", CancellationToken.None);
        await fixture.EnqueueOperationAsync(
            account.AccountId,
            MessageOperationKind.MarkRead,
            new MarkReadMailOperation(
                new RemoteMessageLocation("inbox", "graph-provider-1"),
                IsRead: true),
            "local-graph-1",
            CancellationToken.None);

        var health = await coordinator.SyncAccountAsync(account.AccountId, CancellationToken.None);
        var pending = await fixture.Store.GetPendingOperationsAsync(10, CancellationToken.None);

        Assert.Equal(SyncHealthState.Connected, health.State);
        Assert.Equal(1, graph.ListFoldersCalls);
        var read = Assert.Single(graph.ReadSets);
        Assert.Equal("graph-provider-1", read.MessageId);
        Assert.True(read.IsRead);
        Assert.Empty(pending);
        Assert.Equal(0, fixture.Imap.ListFoldersCalls);
    }

    [Fact]
    public async Task Paused_account_never_contacts_provider_or_replays_queue()
    {
        using var fixture = await SyncFixture.CreateAsync();
        var gmail = new FakeGmailClient();
        var coordinator = fixture.CreateCoordinator(gmail, new FakeGraphClient());
        var account = fixture.NativeAccount("acct-paused", "Paused Gmail", "paused@gmail.com", GmailProvider.Descriptor.Id);
        await fixture.SaveAccountAsync(account, CancellationToken.None);
        await fixture.SecretStore.SaveAsync(account.SecretName, "gmail-token", CancellationToken.None);
        await fixture.EnqueueOperationAsync(
            account.AccountId,
            MessageOperationKind.Send,
            new SendMailRequest(
                account.EmailAddress,
                ["target@example.com"],
                [],
                [],
                "Must stay queued",
                "Body",
                null,
                []),
            cancellationToken: CancellationToken.None);
        await using (var pauseOwner = await fixture.Configuration.AcquireAccountSyncLeaseAsync(account.AccountId, CancellationToken.None))
        {
            await fixture.Configuration.UpdateAsync(
                account.AccountId,
                current => current with
                {
                    SyncPolicy = (current.SyncPolicy ?? ProductionDefaults.DefaultSyncPolicy) with { IsEnabled = false }
                },
                CancellationToken.None,
                pauseOwner);
        }

        var direct = await coordinator.SyncAccountAsync(account.AccountId, CancellationToken.None);
        var all = await coordinator.SyncAllAsync(CancellationToken.None);
        var pending = await fixture.Store.GetPendingOperationsAsync(10, CancellationToken.None);

        Assert.Equal(SyncHealthState.Paused, direct.State);
        Assert.Equal(SyncHealthState.Paused, all[account.AccountId].State);
        Assert.Equal(0, gmail.ListLabelsCalls);
        Assert.Single(pending);
        Assert.Empty(gmail.Sent);
        Assert.Equal(0, fixture.Imap.ListFoldersCalls);
    }

    [Fact]
    public async Task Sync_account_persists_rate_limit_retry_status_and_timeline()
    {
        using var fixture = await SyncFixture.CreateAsync();
        var gmail = new FakeGmailClient
        {
            ListLabelsException = new InvalidOperationException("429 quota rate limit exceeded")
        };
        var coordinator = fixture.CreateCoordinator(gmail, new FakeGraphClient());
        var account = fixture.NativeAccount("acct-gmail", "Gmail", "reader@gmail.com", GmailProvider.Descriptor.Id);
        await fixture.SaveAccountAsync(account, CancellationToken.None);
        await fixture.SecretStore.SaveAsync(account.SecretName, "gmail-token", CancellationToken.None);

        var health = await coordinator.SyncAccountAsync(account.AccountId, CancellationToken.None);
        var stored = Assert.Single(await fixture.Configuration.ListAsync(CancellationToken.None));

        Assert.Equal(SyncHealthState.RateLimited, health.State);
        Assert.NotNull(health.NextRetryAt);
        Assert.Contains("quota", health.RetryStatus, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, health.ConsecutiveFailureCount);
        Assert.Equal(SyncHealthState.RateLimited, stored.Health?.State);
        Assert.NotNull(stored.SyncHealthTimeline);
        Assert.Contains(stored.SyncHealthTimeline, item => item.State == SyncHealthState.Syncing);
        Assert.Contains(stored.SyncHealthTimeline, item =>
            item.State == SyncHealthState.RateLimited &&
            item.Summary.Contains("quota", StringComparison.OrdinalIgnoreCase) &&
            item.NextRetryAt is not null);
    }

    [Fact]
    public async Task OAuth_reconnect_failure_is_typed_as_auth_expired_without_automatic_retry()
    {
        using var fixture = await SyncFixture.CreateAsync();
        var gmail = new FakeGmailClient
        {
            ListLabelsException = new OAuthReconnectRequiredException(
                "gmail",
                "The Google sign-in session expired or was revoked. Sign in again.")
        };
        var coordinator = fixture.CreateCoordinator(gmail, new FakeGraphClient());
        var account = fixture.NativeAccount(
            "acct-auth-expired",
            "Gmail",
            "reader@gmail.com",
            GmailProvider.Descriptor.Id);
        await fixture.SaveAccountAsync(account, CancellationToken.None);
        await fixture.SecretStore.SaveAsync(account.SecretName, "expired-token", CancellationToken.None);

        var health = await coordinator.SyncAccountAsync(account.AccountId, CancellationToken.None);
        var stored = Assert.Single(await fixture.Configuration.ListAsync(CancellationToken.None));

        Assert.Equal(SyncHealthState.AuthExpired, health.State);
        Assert.Null(health.NextRetryAt);
        Assert.Contains("Sign in again", health.UserAction, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("The provider authorization expired or no longer grants the required access.", health.LastError);
        Assert.Equal(SyncHealthState.AuthExpired, stored.Health?.State);
        Assert.DoesNotContain("expired-token", System.Text.Json.JsonSerializer.Serialize(stored), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Sync_health_never_persists_raw_provider_exception_content()
    {
        using var fixture = await SyncFixture.CreateAsync();
        var gmail = new FakeGmailClient
        {
            ListLabelsException = new IOException(
                "Network failed for ceo@example.com with bearer abcdefghijklmnopqrstuvwxyz123456 at /Users/private/mail.")
        };
        var coordinator = fixture.CreateCoordinator(gmail, new FakeGraphClient());
        var account = fixture.NativeAccount("acct-redacted-sync", "Gmail", "reader@gmail.com", GmailProvider.Descriptor.Id);
        await fixture.SaveAccountAsync(account, CancellationToken.None);
        await fixture.SecretStore.SaveAsync(account.SecretName, "gmail-token", CancellationToken.None);

        var health = await coordinator.SyncAccountAsync(account.AccountId, CancellationToken.None);
        var stored = Assert.Single(await fixture.Configuration.ListAsync(CancellationToken.None));
        var serialized = System.Text.Json.JsonSerializer.Serialize(stored);

        Assert.Equal(SyncHealthState.Offline, health.State);
        Assert.Equal("The provider could not be reached over the current network.", health.LastError);
        Assert.DoesNotContain("ceo@example.com", serialized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("abcdefghijklmnopqrstuvwxyz123456", serialized, StringComparison.Ordinal);
        Assert.DoesNotContain("/Users/private", serialized, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Local_storage_failure_pauses_automatic_sync_with_redacted_recovery_guidance()
    {
        using var fixture = await SyncFixture.CreateAsync();
        var gmail = new FakeGmailClient
        {
            ListLabelsException = new LocalStoreFailureException(
                LocalStoreFailureKind.DiskFull,
                "Tapal could not save mail because this device does not have enough free storage.",
                "Free storage on this device, then retry. Tapal did not discard the existing local mailbox.",
                new IOException("No space left at /Users/private/Tapal/tapal.db for ceo@example.com"))
        };
        var coordinator = fixture.CreateCoordinator(gmail, new FakeGraphClient());
        var account = fixture.NativeAccount("acct-storage-failure", "Gmail", "reader@gmail.com", GmailProvider.Descriptor.Id);
        await fixture.SaveAccountAsync(account, CancellationToken.None);
        await fixture.SecretStore.SaveAsync(account.SecretName, "gmail-token", CancellationToken.None);

        var health = await coordinator.SyncAccountAsync(account.AccountId, CancellationToken.None);
        var stored = Assert.Single(await fixture.Configuration.ListAsync(CancellationToken.None));
        var serialized = System.Text.Json.JsonSerializer.Serialize(stored);

        Assert.Equal(SyncHealthState.ManualActionRequired, health.State);
        Assert.Null(health.NextRetryAt);
        Assert.Contains("free storage", health.UserAction, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("paused", health.RetryStatus, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("/Users/private", serialized, StringComparison.Ordinal);
        Assert.DoesNotContain("ceo@example.com", serialized, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class SyncFixture : IDisposable
    {
        private SyncFixture(
            string root,
            LocalDevelopmentPlatformServices platform,
            SqliteLocalMailStore store,
            AccountConfigurationStore configuration,
            FakeImapGateway imap)
        {
            Root = root;
            Platform = platform;
            Store = store;
            Configuration = configuration;
            Imap = imap;
        }

        public string Root { get; }

        public LocalDevelopmentPlatformServices Platform { get; }

        public SqliteLocalMailStore Store { get; }

        public AccountConfigurationStore Configuration { get; }

        public ISecretStore SecretStore => Platform.SecretStore;

        public FakeImapGateway Imap { get; }

        public static async Task<SyncFixture> CreateAsync()
        {
            var root = Directory.CreateTempSubdirectory("tapal-sync-dispatch-tests-").FullName;
            var platform = new LocalDevelopmentPlatformServices(root);
            var store = new SqliteLocalMailStore(
                new TapalStoreOptions(
                    Path.Combine(platform.Paths.DataDirectory, "tapal.db"),
                    Path.Combine(platform.Paths.DataDirectory, "blobs"),
                    EncryptAtRest: false,
                    EnableFullTextSearch: true),
                platform.SecretStore);
            await store.InitializeAsync(CancellationToken.None);
            return new SyncFixture(
                root,
                platform,
                store,
                new AccountConfigurationStore(platform, store),
                new FakeImapGateway());
        }

        public async Task SaveAccountAsync(StoredImapSmtpAccount account, CancellationToken cancellationToken)
        {
            await using var owner = await Configuration.AcquireAccountSyncLeaseAsync(account.AccountId, cancellationToken);
            if (account.ProviderProfileId == GmailProvider.Descriptor.Id &&
                account.AuthenticationKind == MailAuthenticationKind.OAuth2Bearer)
            {
                using var provisioning = await Configuration.BeginGmailProvisioningAsync(account, owner, cancellationToken);
                var issued = provisioning.Account;
                await Configuration.SaveAsync(issued, cancellationToken, owner);
                await Store.UpsertAccountAsync(
                    new MailAccount(
                        issued.AccountId,
                        issued.DisplayName,
                        issued.EmailAddress,
                        MailProviderKind.Gmail,
                        IsEnabled: issued.SyncPolicy?.IsEnabled ?? true)
                    {
                        AccountIncarnationId = issued.AccountIncarnationId,
                        InitialSpecialFolderPolicy = issued.InitialSpecialFolderChoice ?? issued.SpecialFolderBaseline,
                        InitialSpecialFolderBaselineNewInstall = issued.SpecialFolderBaseline == MailSpecialFolderViewPolicy.NewInstall
                    },
                    cancellationToken);
                return;
            }
            if (account.ProviderProfileId == GraphProvider.Descriptor.Id &&
                account.AuthenticationKind == MailAuthenticationKind.OAuth2Bearer)
            {
                using var provisioning = await Configuration.BeginGraphProvisioningAsync(account, owner, cancellationToken);
                var issued = provisioning.Account;
                await Configuration.SaveAsync(issued, cancellationToken, owner);
                await Store.UpsertAccountAsync(
                    new MailAccount(
                        issued.AccountId,
                        issued.DisplayName,
                        issued.EmailAddress,
                        MailProviderKind.MicrosoftGraph,
                        IsEnabled: issued.SyncPolicy?.IsEnabled ?? true)
                    {
                        AccountIncarnationId = issued.AccountIncarnationId,
                        InitialSpecialFolderPolicy = issued.InitialSpecialFolderChoice ?? issued.SpecialFolderBaseline,
                        InitialSpecialFolderBaselineNewInstall = issued.SpecialFolderBaseline == MailSpecialFolderViewPolicy.NewInstall
                    },
                    cancellationToken);
                return;
            }
            await Configuration.SaveAsync(account, cancellationToken, owner);
        }

        public async Task<QueuedMailOperation> EnqueueOperationAsync(
            string accountId,
            MessageOperationKind kind,
            object payload,
            string? messageId = null,
            CancellationToken cancellationToken = default)
        {
            var selection = await Configuration.CaptureCurrentSelectionAsync(accountId, cancellationToken);
            await using var admission = await Configuration.AcquireSameSelectedAdmissionAsync(selection, cancellationToken);
            var operation = Operation(accountId, kind, payload, messageId) with
            {
                CreationIdentity = selection.Identity
            };
            return await Store.EnqueueOperationAsync(operation, admission, cancellationToken);
        }

        public async Task SeedLocalMessageAsync(
            string accountId,
            string messageId,
            string folderProviderPath,
            string providerMessageId,
            CancellationToken cancellationToken)
        {
            var folderId = $"{accountId}:inbox";
            await Store.UpsertFoldersAsync(
                [new MailFolder(folderId, accountId, "Inbox", WellKnownFolder.Inbox, folderProviderPath, 1, 1)],
                cancellationToken);
            var summary = new MailMessageSummary(
                messageId,
                accountId,
                folderId,
                "sender@example.com",
                ["reader@example.com"],
                [],
                "Seeded queued subject",
                "Body preview",
                DateTimeOffset.UtcNow,
                IsRead: false,
                IsFlagged: false,
                HasAttachments: false,
                ThreadId: null,
                ProviderMessageId: providerMessageId);
            await Store.UpsertMessageAsync(
                new MailMessage(summary, "Body", null, [], [], false),
                null,
                cancellationToken);
        }

        public async Task<bool> RemoveAccountAsync(string accountId, CancellationToken cancellationToken)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            await using var owner = await Configuration.AcquireAccountSyncLeaseAsync(accountId, timeout.Token);
            return await Configuration.RemoveAsync(accountId, timeout.Token, owner);
        }

        public BackgroundSyncCoordinator CreateCoordinator(
            FakeGmailClient gmail,
            FakeGraphClient graph) =>
            new(
                Configuration,
                new ImapSmtpSyncService(
                    Imap,
                    new FakeSmtpGateway(),
                    new FakePop3Gateway(),
                    Store,
                    Platform.SecretStore,
                    accountWriterAdmission: Configuration),
                new GmailSyncService(
                    gmail,
                    Store,
                    Platform.SecretStore,
                    queueCreationIdentityIssuer: Configuration),
                new GraphMailSyncService(
                    graph,
                    Store,
                    Platform.SecretStore,
                    queueCreationIdentityIssuer: Configuration));

        public StoredImapSmtpAccount NativeAccount(
            string accountId,
            string displayName,
            string emailAddress,
            string providerProfileId) =>
            new(
                AccountId: accountId,
                DisplayName: displayName,
                EmailAddress: emailAddress,
                ProviderProfileId: providerProfileId,
                ImapHost: string.Empty,
                ImapPort: 0,
                ImapSecurity: MailTransportSecurity.StartTls,
                SmtpHost: string.Empty,
                SmtpPort: 0,
                SmtpSecurity: MailTransportSecurity.StartTls,
                AuthenticationKind: MailAuthenticationKind.OAuth2Bearer,
                CredentialUserName: emailAddress,
                SecretName: $"mail.account.{accountId}.oauth",
                MaxMessagesPerFolder: 25,
                DownloadBodies: false,
                SyncPolicy: ProductionDefaults.DefaultSyncPolicy with
                {
                    HeaderBatchSize = 25,
                    BodyDownloadLimitPerFolder = 0,
                    DownloadBodies = false
                },
                Health: ProductionDefaults.NotConfiguredHealth,
                Identities:
                [
                    new MailIdentity(
                        $"{accountId}:primary",
                        accountId,
                        emailAddress,
                        displayName,
                        null)
                ],
                Aliases: [])
            {
                GooglePrincipal = providerProfileId == GmailProvider.Descriptor.Id
                    ? new GoogleOAuthPrincipal(GoogleOAuthPrincipal.CanonicalIssuer, $"google-sub-{emailAddress}")
                    : null,
                MicrosoftPrincipal = providerProfileId == GraphProvider.Descriptor.Id
                    ? new MicrosoftOAuthPrincipal(
                        "11111111-2222-3333-4444-555555555555",
                        "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee",
                        "https://login.microsoftonline.com/11111111-2222-3333-4444-555555555555/v2.0",
                        $"microsoft-sub-{emailAddress}")
                    : null
            };

        public QueuedMailOperation Operation(
            string accountId,
            MessageOperationKind kind,
            object payload,
            string? messageId = null) =>
            new(
                $"{kind.ToString().ToLowerInvariant()}-{Guid.NewGuid():N}",
                kind,
                accountId,
                messageId,
                DateTimeOffset.UtcNow,
                ProviderNeutralMailOperationPayloads.Serialize(kind, payload),
                AttemptCount: 0);

        public void Dispose()
        {
            try
            {
                Directory.Delete(Root, recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    private sealed class FakeGmailClient :
        IGmailApiClient,
        IGmailMailboxIdentityObservationClient,
        IGmailGoogleSubjectObservationClient
    {
        public string ObservedEmail { get; init; } = "reader@gmail.com";

        public string ObservedSubject { get; init; } = "google-sub-reader@gmail.com";

        public Exception? ListLabelsException { get; init; }

        public int ListLabelsCalls { get; private set; }

        public bool BlockListLabels { get; init; }

        public TaskCompletionSource ListLabelsEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource AllowListLabels { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public List<GmailDraftRequest> Sent { get; } = [];

        public HashSet<string> MissingMessageIds { get; } = new(StringComparer.Ordinal);

        public Task<GmailMailboxIdentityObservation> ObserveCurrentMailboxIdentityAsync(
            string accessToken,
            CancellationToken cancellationToken) =>
            Task.FromResult(new GmailMailboxIdentityObservation(
                GmailMailboxIdentityObservationOutcome.Observed,
                ObservedEmail,
                GmailMailboxIdentityObservationIssue.None));

        public Task<GmailGoogleSubjectObservation> ObserveGoogleSubjectAsync(
            string accessToken,
            CancellationToken cancellationToken) =>
            Task.FromResult(new GmailGoogleSubjectObservation(
                GmailMailboxIdentityObservationOutcome.Observed,
                ObservedSubject,
                GmailMailboxIdentityObservationIssue.None));

        public async Task<IReadOnlyList<GmailLabel>> ListLabelsAsync(
            GmailAccountSettings settings,
            string accessToken,
            CancellationToken cancellationToken)
        {
            ListLabelsCalls++;
            if (ListLabelsException is not null)
            {
                throw ListLabelsException;
            }

            if (BlockListLabels)
            {
                ListLabelsEntered.TrySetResult();
                await AllowListLabels.Task.WaitAsync(cancellationToken);
            }

            return [];
        }

        public Task<IReadOnlyList<GmailMessageSummary>> ListMessageSummariesAsync(
            GmailAccountSettings settings,
            string accessToken,
            string labelId,
            int limit,
            string? searchQuery,
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<GmailMessageSummary>>([]);

        public Task<GmailMessage?> GetMessageAsync(
            GmailAccountSettings settings,
            string accessToken,
            string messageId,
            CancellationToken cancellationToken) =>
            Task.FromResult<GmailMessage?>(null);

        public Task<GmailSendResult> SendAsync(
            GmailAccountSettings settings,
            string accessToken,
            GmailDraftRequest request,
            CancellationToken cancellationToken)
        {
            Sent.Add(request);
            return Task.FromResult(new GmailSendResult(true, "sent-gmail", DateTimeOffset.UtcNow));
        }

        public Task<string> CreateDraftAsync(
            GmailAccountSettings settings,
            string accessToken,
            GmailDraftRequest request,
            CancellationToken cancellationToken) =>
            Task.FromResult("draft-gmail");

        public Task ModifyLabelsAsync(
            GmailAccountSettings settings,
            string accessToken,
            GmailLabelMutation mutation,
            CancellationToken cancellationToken)
        {
            if (MissingMessageIds.Contains(mutation.MessageId))
            {
                throw new ProviderMessageNotFoundException("gmail", "Gmail");
            }

            return Task.CompletedTask;
        }

        public Task TrashAsync(
            GmailAccountSettings settings,
            string accessToken,
            string messageId,
            CancellationToken cancellationToken)
        {
            if (MissingMessageIds.Contains(messageId))
            {
                throw new ProviderMessageNotFoundException("gmail", "Gmail");
            }

            return Task.CompletedTask;
        }

        public Task DeleteAsync(
            GmailAccountSettings settings,
            string accessToken,
            string messageId,
            CancellationToken cancellationToken)
        {
            if (MissingMessageIds.Contains(messageId))
            {
                throw new ProviderMessageNotFoundException("gmail", "Gmail");
            }

            return Task.CompletedTask;
        }
    }

    private sealed class FakeGraphClient : IGraphMailClient, IGraphMailboxIdentityObservationClient, IGraphTenantUserObservationClient
    {
        public string ObservedTenantId { get; init; } = "11111111-2222-3333-4444-555555555555";

        public string ObservedUserObjectId { get; init; } = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee";

        public string ObservedEmail { get; init; } = "reader@outlook.com";

        public int ListFoldersCalls { get; private set; }

        public List<GraphReadOperation> ReadSets { get; } = [];

        public Task<GraphMailboxIdentityObservation> ObserveCurrentMailboxIdentityAsync(
            string accessToken,
            CancellationToken cancellationToken) =>
            Task.FromResult(new GraphMailboxIdentityObservation(
                GraphMailboxIdentityObservationOutcome.Observed,
                ObservedUserObjectId,
                ObservedEmail,
                ObservedEmail,
                GraphMailboxIdentityObservationIssue.None));

        public Task<GraphTenantUserObservation> ObserveTenantUserAsync(
            string accessToken,
            CancellationToken cancellationToken) =>
            Task.FromResult(new GraphTenantUserObservation(
                ObservedTenantId,
                ObservedUserObjectId,
                GraphTenantUserObservationIssue.None));

        public Task<IReadOnlyList<GraphMailFolder>> ListFoldersAsync(
            GraphAccountSettings settings,
            string accessToken,
            CancellationToken cancellationToken)
        {
            ListFoldersCalls++;
            return Task.FromResult<IReadOnlyList<GraphMailFolder>>([]);
        }

        public Task<IReadOnlyList<GraphCategory>> ListCategoriesAsync(
            GraphAccountSettings settings,
            string accessToken,
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<GraphCategory>>([]);

        public Task<IReadOnlyList<GraphMessageSummary>> ListMessagesAsync(
            GraphAccountSettings settings,
            string accessToken,
            string folderId,
            int limit,
            GraphMessageQuery? query,
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<GraphMessageSummary>>([]);

        public Task<GraphMessage?> GetMessageAsync(
            GraphAccountSettings settings,
            string accessToken,
            string messageId,
            CancellationToken cancellationToken) =>
            Task.FromResult<GraphMessage?>(null);

        public Task<GraphSendResult> SendAsync(
            GraphAccountSettings settings,
            string accessToken,
            GraphDraftRequest request,
            CancellationToken cancellationToken) =>
            Task.FromResult(new GraphSendResult(Accepted: true, ObservedAt: DateTimeOffset.UtcNow));

        public Task<string> CreateDraftAsync(
            GraphAccountSettings settings,
            string accessToken,
            GraphDraftRequest request,
            CancellationToken cancellationToken) =>
            Task.FromResult("draft-graph");

        public Task MoveAsync(
            GraphAccountSettings settings,
            string accessToken,
            GraphMoveOperation operation,
            CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public Task DeleteAsync(
            GraphAccountSettings settings,
            string accessToken,
            GraphDeleteOperation operation,
            CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public Task SetReadAsync(
            GraphAccountSettings settings,
            string accessToken,
            GraphReadOperation operation,
            CancellationToken cancellationToken)
        {
            ReadSets.Add(operation);
            return Task.CompletedTask;
        }

        public Task SetFlagAsync(
            GraphAccountSettings settings,
            string accessToken,
            GraphFlagOperation operation,
            CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public Task SetCategoriesAsync(
            GraphAccountSettings settings,
            string accessToken,
            GraphCategoryUpdateOperation operation,
            CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }

    private sealed class FakeImapGateway : IImapGateway
    {
        public int ListFoldersCalls { get; private set; }

        public Task<IReadOnlyList<RemoteMailFolder>> ListFoldersAsync(
            ImapSmtpAccountSettings settings,
            string secret,
            CancellationToken cancellationToken)
        {
            ListFoldersCalls++;
            return Task.FromResult<IReadOnlyList<RemoteMailFolder>>([]);
        }

        public Task<IReadOnlyList<RemoteMessageSummary>> FetchMessageSummariesAsync(
            ImapSmtpAccountSettings settings,
            string secret,
            RemoteMailFolder folder,
            int limit,
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<RemoteMessageSummary>>([]);

        public Task<IReadOnlyList<RemoteMessageSummary>> SearchMessageSummariesAsync(
            ImapSmtpAccountSettings settings,
            string secret,
            RemoteMailFolder folder,
            int limit,
            RemoteMessageSearchQuery query,
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<RemoteMessageSummary>>([]);

        public Task<RemoteMessage?> FetchMessageAsync(
            ImapSmtpAccountSettings settings,
            string secret,
            RemoteMailFolder folder,
            string providerMessageId,
            CancellationToken cancellationToken) =>
            Task.FromResult<RemoteMessage?>(null);

        public Task SaveDraftAsync(
            ImapSmtpAccountSettings settings,
            string secret,
            SendMailRequest draft,
            string draftsFolderProviderPath,
            CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public Task<RemoteMessageMoveResult> MoveMessageAsync(
            ImapSmtpAccountSettings settings,
            string secret,
            RemoteMessageLocation message,
            string destinationFolderProviderPath,
            CancellationToken cancellationToken) =>
            Task.FromResult(new RemoteMessageMoveResult(
                new RemoteMessageLocation(destinationFolderProviderPath, message.ProviderMessageId, 1),
                message.UidValidity ?? 1,
                1));

        public Task DeleteMessageAsync(
            ImapSmtpAccountSettings settings,
            string secret,
            RemoteMessageLocation message,
            bool permanent,
            CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public Task SetMessageFlagsAsync(
            ImapSmtpAccountSettings settings,
            string secret,
            RemoteMessageLocation message,
            bool? isRead,
            bool? isFlagged,
            CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }

    private sealed class FakeSmtpGateway : ISmtpGateway
    {
        public Task<SendMailResult> SendAsync(
            ImapSmtpAccountSettings settings,
            string secret,
            SendMailRequest request,
            CancellationToken cancellationToken) =>
            Task.FromResult(new SendMailResult(true, "sent-imap", DateTimeOffset.UtcNow));
    }

    private sealed class FakePop3Gateway : IPop3Gateway
    {
        public Task<IReadOnlyList<RemoteMessage>> ImportMessagesAsync(
            ImapSmtpAccountSettings settings,
            string secret,
            int limit,
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<RemoteMessage>>([]);
    }
}
