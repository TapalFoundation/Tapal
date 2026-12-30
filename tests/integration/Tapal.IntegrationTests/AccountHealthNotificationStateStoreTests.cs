using System.Text.Json;
using Tapal.App.Services;
using Tapal.Core.Domain;
using Tapal.Platform;

namespace Tapal.IntegrationTests;

public sealed class AccountHealthNotificationStateStoreTests
{
    [Fact]
    public async Task Actionable_state_is_pending_until_delivered_and_rearms_only_after_recovery()
    {
        var root = Directory.CreateTempSubdirectory("tapal-account-health-state-").FullName;
        try
        {
            var platform = new LocalDevelopmentPlatformServices(root);
            var store = new AccountHealthNotificationStateStore(platform);
            var now = DateTimeOffset.UtcNow;
            var issue = Health(SyncHealthState.AuthExpired);

            var first = await store.ObserveAsync(
                new Dictionary<string, SyncHealth> { ["private-account-id"] = issue },
                now,
                CancellationToken.None);

            Assert.True(first.Persisted);
            var candidate = Assert.Single(first.Pending);
            Assert.Equal(SyncHealthState.AuthExpired, candidate.State);
            Assert.True(await store.MarkDeliveredAsync([candidate], now.AddSeconds(1), CancellationToken.None));

            var repeated = await store.ObserveAsync(
                new Dictionary<string, SyncHealth> { ["private-account-id"] = issue },
                now.AddMinutes(1),
                CancellationToken.None);
            Assert.Empty(repeated.Pending);

            var transient = await store.ObserveAsync(
                new Dictionary<string, SyncHealth>
                {
                    ["private-account-id"] = Health(SyncHealthState.RateLimited)
                },
                now.AddMinutes(2),
                CancellationToken.None);
            Assert.Empty(transient.Pending);

            var sameIssueAfterTransient = await store.ObserveAsync(
                new Dictionary<string, SyncHealth> { ["private-account-id"] = issue },
                now.AddMinutes(3),
                CancellationToken.None);
            Assert.Empty(sameIssueAfterTransient.Pending);

            await store.ObserveAsync(
                new Dictionary<string, SyncHealth>
                {
                    ["private-account-id"] = Health(SyncHealthState.Connected)
                },
                now.AddMinutes(4),
                CancellationToken.None);
            var recurring = await store.ObserveAsync(
                new Dictionary<string, SyncHealth> { ["private-account-id"] = issue },
                now.AddMinutes(5),
                CancellationToken.None);
            Assert.Single(recurring.Pending);

            var json = await File.ReadAllTextAsync(
                Path.Combine(platform.Paths.ConfigDirectory, "account-health-notifications.json"));
            Assert.DoesNotContain("private-account-id", json, StringComparison.Ordinal);
            Assert.Contains("accountFingerprint", json, StringComparison.Ordinal);
        }
        finally
        {
            DeleteTemporaryRoot(root);
        }
    }

    [Fact]
    public async Task Transient_states_stay_quiet_and_corrupt_state_recovers_on_write()
    {
        var root = Directory.CreateTempSubdirectory("tapal-account-health-corrupt-").FullName;
        var validRoot = Directory.CreateTempSubdirectory("tapal-account-health-transient-").FullName;
        try
        {
            var platform = new LocalDevelopmentPlatformServices(root);
            Directory.CreateDirectory(platform.Paths.ConfigDirectory);
            var path = Path.Combine(platform.Paths.ConfigDirectory, "account-health-notifications.json");
            await File.WriteAllTextAsync(path, "{broken-json");
            var store = new AccountHealthNotificationStateStore(platform);
            var markException = await Assert.ThrowsAsync<InvalidDataException>(() => store.MarkDeliveredAsync(
                [new AccountHealthNotificationCandidate("missing-account", SyncHealthState.AuthExpired)],
                DateTimeOffset.UtcNow,
                CancellationToken.None));
            Assert.Contains("Private notification state is unavailable", markException.Message, StringComparison.Ordinal);

            var observeException = await Assert.ThrowsAsync<InvalidDataException>(() => store.ObserveAsync(
                new Dictionary<string, SyncHealth>
                {
                    ["account-offline"] = Health(SyncHealthState.Offline),
                    ["account-limited"] = Health(SyncHealthState.RateLimited),
                    ["account-paused"] = Health(SyncHealthState.Paused)
                },
                DateTimeOffset.UtcNow,
                CancellationToken.None));
            Assert.Contains("Private notification state is unavailable", observeException.Message, StringComparison.Ordinal);
            Assert.Equal("{broken-json", await File.ReadAllTextAsync(path));

            var validPlatform = new LocalDevelopmentPlatformServices(validRoot);
            var validPath = Path.Combine(validPlatform.Paths.ConfigDirectory, "account-health-notifications.json");
            var validStore = new AccountHealthNotificationStateStore(validPlatform);
            Assert.False(await validStore.MarkDeliveredAsync(
                [new AccountHealthNotificationCandidate("missing-account", SyncHealthState.AuthExpired)],
                DateTimeOffset.UtcNow,
                CancellationToken.None));

            var transient = await validStore.ObserveAsync(
                new Dictionary<string, SyncHealth>
                {
                    ["account-offline"] = Health(SyncHealthState.Offline),
                    ["account-limited"] = Health(SyncHealthState.RateLimited),
                    ["account-paused"] = Health(SyncHealthState.Paused)
                },
                DateTimeOffset.UtcNow,
                CancellationToken.None);

            Assert.True(transient.Persisted);
            Assert.Empty(transient.Pending);
            Assert.Equal(3, (await validStore.ListAsync(CancellationToken.None)).Count);
            Assert.Equal(
                AccountHealthNotificationStateStore.CurrentSchemaVersion,
                JsonDocument.Parse(await File.ReadAllTextAsync(validPath))
                    .RootElement.GetProperty("schemaVersion").GetInt32());
            var unchangedJson = await File.ReadAllTextAsync(validPath);

            await validStore.ObserveAsync(
                new Dictionary<string, SyncHealth>
                {
                    ["account-offline"] = Health(SyncHealthState.Offline),
                    ["account-limited"] = Health(SyncHealthState.RateLimited),
                    ["account-paused"] = Health(SyncHealthState.Paused)
                },
                DateTimeOffset.UtcNow.AddHours(1),
                CancellationToken.None);

            Assert.Equal(unchangedJson, await File.ReadAllTextAsync(validPath));
        }
        finally
        {
            DeleteTemporaryRoot(root);
            DeleteTemporaryRoot(validRoot);
        }
    }

    [Fact]
    public async Task State_and_pending_results_are_bounded_to_the_same_account_set()
    {
        var root = Directory.CreateTempSubdirectory("tapal-account-health-bound-").FullName;
        try
        {
            var store = new AccountHealthNotificationStateStore(new LocalDevelopmentPlatformServices(root));
            var health = Enumerable.Range(0, AccountHealthNotificationStateStore.MaxAccounts + 44)
                .ToDictionary(
                    index => $"private-account-{index}",
                    _ => Health(SyncHealthState.AuthExpired),
                    StringComparer.Ordinal);

            var result = await store.ObserveAsync(
                health,
                DateTimeOffset.UtcNow,
                CancellationToken.None);

            Assert.True(result.Persisted);
            Assert.Equal(AccountHealthNotificationStateStore.MaxAccounts, result.Pending.Count);
            Assert.Equal(
                AccountHealthNotificationStateStore.MaxAccounts,
                (await store.ListAsync(CancellationToken.None)).Count);
        }
        finally
        {
            DeleteTemporaryRoot(root);
        }
    }

    [Fact]
    public async Task Notification_preferences_migrate_account_health_to_enabled_and_can_disable_it()
    {
        var root = Directory.CreateTempSubdirectory("tapal-notification-preferences-v1-").FullName;
        try
        {
            var platform = new LocalDevelopmentPlatformServices(root);
            Directory.CreateDirectory(platform.Paths.ConfigDirectory);
            var path = Path.Combine(platform.Paths.ConfigDirectory, "notification-preferences.json");
            await File.WriteAllTextAsync(
                path,
                """
                {
                  "schemaVersion": 1,
                  "badgeMode": "Needs Attention",
                  "privacyMode": "Private",
                  "focusMode": "Normal",
                  "quietHoursEnabled": false,
                  "quietHoursStart": "18:00",
                  "quietHoursEnd": "08:00",
                  "notifyPriorityPeople": true,
                  "notifyFollowUps": true,
                  "notifyCleanupSummaries": true,
                  "notifyTransactions": false,
                  "notifyNewslettersAndPromotions": false
                }
                """);
            var service = new NotificationPreferenceService(platform);

            var migrated = await service.LoadAsync(CancellationToken.None);

            Assert.Equal(NotificationPreferenceService.CurrentSchemaVersion, migrated.SchemaVersion);
            Assert.True(migrated.NotifyAccountHealth);
            Assert.True(migrated.NotifySendAndDraftFailures);
            Assert.True(migrated.NotifySecurityAlerts);
            Assert.False(migrated.NotifyDailyBrief);

            var saved = await service.SaveAsync(
                migrated.BadgeMode,
                migrated.PrivacyMode,
                migrated.FocusMode,
                migrated.QuietHoursEnabled,
                migrated.QuietHoursStart,
                migrated.QuietHoursEnd,
                migrated.NotifyPriorityPeople,
                migrated.NotifyFollowUps,
                migrated.NotifyCleanupSummaries,
                migrated.NotifyTransactions,
                migrated.NotifyNewslettersAndPromotions,
                notifyAccountHealth: false,
                CancellationToken.None);

            Assert.False(saved.NotifyAccountHealth);
            Assert.False((await service.LoadAsync(CancellationToken.None)).NotifyAccountHealth);
        }
        finally
        {
            DeleteTemporaryRoot(root);
        }
    }

    private static SyncHealth Health(SyncHealthState state) =>
        new(
            state,
            LastSuccessfulSync: null,
            LastAttemptAt: DateTimeOffset.UtcNow,
            UserAction: null,
            LastError: null);

    private static void DeleteTemporaryRoot(string root)
    {
        try
        {
            Directory.Delete(root, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
