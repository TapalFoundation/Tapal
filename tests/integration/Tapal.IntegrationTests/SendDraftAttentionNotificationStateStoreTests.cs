using System.Text.Json;
using Tapal.App.Services;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Data.Store.Sqlite;
using Tapal.Platform;
using Tapal.Providers.ImapSmtp.Configuration;

namespace Tapal.IntegrationTests;

public sealed class SendDraftAttentionNotificationStateStoreTests
{
    [Fact]
    public async Task Review_state_is_pending_until_delivered_and_rearms_after_confirmed_retry()
    {
        var root = Directory.CreateTempSubdirectory("tapal-send-draft-state-").FullName;
        try
        {
            var platform = new LocalDevelopmentPlatformServices(root);
            var store = new SendDraftAttentionNotificationStateStore(platform);
            var now = DateTimeOffset.UtcNow;
            var review = Operation(
                "private-operation-id",
                MessageOperationKind.Send,
                requiresReview: true,
                payload: "private recipient and subject");

            var first = await store.ObserveAsync([review], true, now, CancellationToken.None);

            Assert.True(first.Persisted);
            var candidate = Assert.Single(first.Pending);
            Assert.Equal(SendDraftAttentionState.OutcomeUncertain, candidate.State);
            Assert.True(await store.MarkDeliveredAsync([candidate], now.AddSeconds(1), CancellationToken.None));
            var path = Path.Combine(
                platform.Paths.ConfigDirectory,
                "send-draft-attention-notifications.json");
            var deliveredJson = await File.ReadAllTextAsync(path);
            Assert.Empty((await store.ObserveAsync([review], true, now.AddMinutes(1), CancellationToken.None)).Pending);
            Assert.Equal(deliveredJson, await File.ReadAllTextAsync(path));

            var ordinaryRetry = review with
            {
                RequiresReview = false,
                LastError = null,
                AvailableAt = now.AddMinutes(2)
            };
            var retry = await store.ObserveAsync([ordinaryRetry], true, now.AddMinutes(2), CancellationToken.None);
            Assert.Empty(retry.Pending);

            var recurring = await store.ObserveAsync([review], true, now.AddMinutes(3), CancellationToken.None);
            Assert.Single(recurring.Pending);

            await store.ObserveAsync([], true, now.AddMinutes(4), CancellationToken.None);
            Assert.Empty(await store.ListAsync(CancellationToken.None));
        }
        finally
        {
            DeleteTemporaryRoot(root);
        }
    }

    [Fact]
    public async Task Routine_outgoing_work_and_retry_backoff_stay_quiet_while_conflicts_are_actionable()
    {
        var root = Directory.CreateTempSubdirectory("tapal-send-draft-routine-").FullName;
        try
        {
            var store = new SendDraftAttentionNotificationStateStore(
                new LocalDevelopmentPlatformServices(root));
            var now = DateTimeOffset.UtcNow;
            var pending = Operation("pending-send", MessageOperationKind.Send);
            var scheduledRetry = Operation("scheduled-draft", MessageOperationKind.SaveDraft) with
            {
                AttemptCount = 3,
                LastError = "private provider failure",
                AvailableAt = now.AddHours(1)
            };
            var processing = Operation("processing-send", MessageOperationKind.Send) with
            {
                ReplayLeaseExpiresAt = now.AddMinutes(5)
            };
            var unrelated = Operation("move-operation", MessageOperationKind.Move) with
            {
                RequiresReview = true
            };
            var conflict = Operation("conflicted-draft", MessageOperationKind.SaveDraft) with
            {
                HasConflict = true,
                LastError = "private conflict detail"
            };

            var result = await store.ObserveAsync(
                [pending, scheduledRetry, processing, unrelated, conflict],
                true,
                now,
                CancellationToken.None);

            var candidate = Assert.Single(result.Pending);
            Assert.Equal("conflicted-draft", candidate.OperationId);
            Assert.Equal(MessageOperationKind.SaveDraft, candidate.Kind);
            Assert.Equal(SendDraftAttentionState.RemoteConflict, candidate.State);
        }
        finally
        {
            DeleteTemporaryRoot(root);
        }
    }

    [Fact]
    public async Task Corrupt_state_fails_closed_and_clean_state_is_bounded_and_never_persists_mail_details()
    {
        var root = Directory.CreateTempSubdirectory("tapal-send-draft-private-").FullName;
        try
        {
            var corruptRoot = Directory.CreateTempSubdirectory("tapal-send-draft-corrupt-").FullName;
            try
            {
                var corruptPlatform = new LocalDevelopmentPlatformServices(corruptRoot);
                Directory.CreateDirectory(corruptPlatform.Paths.ConfigDirectory);
                var corruptPath = Path.Combine(
                    corruptPlatform.Paths.ConfigDirectory,
                    "send-draft-attention-notifications.json");
                await File.WriteAllTextAsync(corruptPath, "{broken-json");
                var corruptStore = new SendDraftAttentionNotificationStateStore(corruptPlatform);

                await Assert.ThrowsAsync<InvalidDataException>(() => corruptStore.ListAsync(CancellationToken.None));
                await Assert.ThrowsAsync<InvalidDataException>(() => corruptStore.MarkDeliveredAsync(
                    [new SendDraftAttentionNotificationCandidate(
                        "missing-private-id",
                        "missing-private-account",
                        MessageOperationKind.Send,
                        SendDraftAttentionState.OutcomeUncertain)],
                    DateTimeOffset.UtcNow,
                    CancellationToken.None));
                Assert.Equal("{broken-json", await File.ReadAllTextAsync(corruptPath));
            }
            finally
            {
                if (Directory.Exists(corruptRoot))
                {
                    Directory.Delete(corruptRoot, recursive: true);
                }
            }

            var platform = new LocalDevelopmentPlatformServices(root);
            var path = Path.Combine(
                platform.Paths.ConfigDirectory,
                "send-draft-attention-notifications.json");
            var store = new SendDraftAttentionNotificationStateStore(platform);
            Assert.False(await store.MarkDeliveredAsync(
                [new SendDraftAttentionNotificationCandidate(
                    "missing-private-id",
                    "missing-private-account",
                    MessageOperationKind.Send,
                    SendDraftAttentionState.OutcomeUncertain)],
                DateTimeOffset.UtcNow,
                CancellationToken.None));
            var operations = Enumerable.Range(0, SendDraftAttentionNotificationStateStore.MaxOperations + 40)
                .Select(index => Operation(
                    $"private-operation-{index}",
                    index % 2 == 0 ? MessageOperationKind.Send : MessageOperationKind.SaveDraft,
                    accountId: $"private-account-{index}",
                    requiresReview: true,
                    payload: $"recipient-{index}@private.example subject-{index}"))
                .ToArray();

            var result = await store.ObserveAsync(
                operations,
                isCompleteSnapshot: false,
                DateTimeOffset.UtcNow,
                CancellationToken.None);

            Assert.True(result.Persisted);
            Assert.Equal(SendDraftAttentionNotificationStateStore.MaxOperations, result.Pending.Count);
            Assert.Equal(
                SendDraftAttentionNotificationStateStore.MaxOperations,
                (await store.ListAsync(CancellationToken.None)).Count);
            var json = await File.ReadAllTextAsync(path);
            Assert.DoesNotContain("private-operation-", json, StringComparison.Ordinal);
            Assert.DoesNotContain("private-account-", json, StringComparison.Ordinal);
            Assert.DoesNotContain("@private.example", json, StringComparison.Ordinal);
            Assert.DoesNotContain("subject-", json, StringComparison.Ordinal);
            Assert.Contains("operationFingerprint", json, StringComparison.Ordinal);
            Assert.Equal(
                SendDraftAttentionNotificationStateStore.CurrentSchemaVersion,
                JsonDocument.Parse(json).RootElement.GetProperty("schemaVersion").GetInt32());
        }
        finally
        {
            DeleteTemporaryRoot(root);
        }
    }

    [Fact]
    public async Task Sqlite_outgoing_query_prioritizes_attention_over_large_unrelated_backlog()
    {
        var root = Directory.CreateTempSubdirectory("tapal-send-draft-query-").FullName;
        try
        {
            var platform = new LocalDevelopmentPlatformServices(root);
            var store = new SqliteLocalMailStore(
                new TapalStoreOptions(
                    Path.Combine(platform.Paths.DataDirectory, "tapal.db"),
                    Path.Combine(platform.Paths.DataDirectory, "blobs"),
                    EncryptAtRest: false,
                    EnableFullTextSearch: false),
                platform.SecretStore);
            var configStore = new AccountConfigurationStore(platform, store);
            await ProvisionImapAccountAsync(platform, store, configStore, "bulk-account");
            await ProvisionImapAccountAsync(platform, store, configStore, "private-account");
            var now = DateTimeOffset.UtcNow;
            var bulkSelection = await configStore.CaptureCurrentSelectionAsync("bulk-account", CancellationToken.None);
            await using (var bulkAdmission = await configStore.AcquireSameSelectedAdmissionAsync(
                             bulkSelection,
                             CancellationToken.None))
            {
                for (var index = 0; index < 600; index++)
                {
                    var markRead = Operation($"bulk-{index}", MessageOperationKind.MarkRead, accountId: "bulk-account") with
                    {
                        CreationIdentity = bulkAdmission.Identity
                    };
                    await store.EnqueueOperationAsync(markRead, bulkAdmission, CancellationToken.None);
                }
            }

            var sendPayload = ProviderNeutralMailOperationPayloads.Serialize(
                MessageOperationKind.Send,
                new SendMailRequest(
                    From: "private-account@example.test",
                    To: ["recipient@example.test"],
                    Cc: [],
                    Bcc: [],
                    Subject: "Private review subject",
                    PlainTextBody: "Private body",
                    HtmlBody: null,
                    Attachments: []));
            await IntegrationAccountAdmissionHelper.EnqueueAdmittedAsync(
                configStore,
                store,
                Operation("outgoing-review", MessageOperationKind.Send, payload: sendPayload),
                CancellationToken.None);
            var claimed = Assert.Single(await store.ClaimPendingOperationsAsync(
                "private-account",
                1,
                "private-lease-owner",
                now,
                now.AddMinutes(5),
                CancellationToken.None),
                operation => operation.Id == "outgoing-review");
            Assert.True(await store.MarkClaimedOperationRequiresReviewAsync(
                claimed.Id,
                "private-lease-owner",
                "private uncertain provider detail",
                now.AddSeconds(1),
                CancellationToken.None));

            var outgoing = await store.ListOutgoingOperationsAsync(10, CancellationToken.None);

            var review = Assert.Single(outgoing);
            Assert.Equal("outgoing-review", review.Id);
            Assert.True(review.RequiresReview);
        }
        finally
        {
            DeleteTemporaryRoot(root);
        }
    }

    [Fact]
    public async Task Schema_two_preferences_migrate_outgoing_alerts_to_enabled()
    {
        var root = Directory.CreateTempSubdirectory("tapal-notification-preferences-v2-").FullName;
        try
        {
            var platform = new LocalDevelopmentPlatformServices(root);
            Directory.CreateDirectory(platform.Paths.ConfigDirectory);
            var path = Path.Combine(platform.Paths.ConfigDirectory, "notification-preferences.json");
            await File.WriteAllTextAsync(
                path,
                """
                {
                  "schemaVersion": 2,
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
                  "notifyNewslettersAndPromotions": false,
                  "notifyAccountHealth": false
                }
                """);
            var service = new NotificationPreferenceService(platform);

            var migrated = await service.LoadAsync(CancellationToken.None);

            Assert.Equal(NotificationPreferenceService.CurrentSchemaVersion, migrated.SchemaVersion);
            Assert.False(migrated.NotifyAccountHealth);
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
                migrated.NotifyAccountHealth,
                notifySendAndDraftFailures: false,
                CancellationToken.None);

            Assert.False(saved.NotifySendAndDraftFailures);
            Assert.False((await service.LoadAsync(CancellationToken.None)).NotifySendAndDraftFailures);
        }
        finally
        {
            DeleteTemporaryRoot(root);
        }
    }

    private static Task ProvisionImapAccountAsync(
        IPlatformServices platform,
        SqliteLocalMailStore store,
        AccountConfigurationStore configStore,
        string accountId) =>
        IntegrationAccountAdmissionHelper.ProvisionImapAccountAsync(
            platform,
            store,
            new ImapSmtpAccountSettings(
                AccountId: accountId,
                DisplayName: accountId,
                EmailAddress: $"{accountId}@example.test",
                Imap: new MailServerEndpoint("imap.example.test", 993, MailTransportSecurity.SslTls),
                Smtp: new MailServerEndpoint("smtp.example.test", 465, MailTransportSecurity.SslTls),
                Pop3: null,
                Credential: new MailCredentialReference(
                    MailAuthenticationKind.AppPassword,
                    $"{accountId}@example.test",
                    $"secret-{accountId}"),
                MaxMessagesPerFolder: 250),
            secretValue: $"secret-value-{accountId}",
            existingConfigStore: configStore,
            cancellationToken: CancellationToken.None);

    private static QueuedMailOperation Operation(
        string id,
        MessageOperationKind kind,
        string accountId = "private-account",
        bool requiresReview = false,
        string payload = "{}") =>
        new(
            id,
            kind,
            accountId,
            MessageId: null,
            CreatedAt: DateTimeOffset.UtcNow,
            SerializedPayload: payload,
            AttemptCount: 0,
            RequiresReview: requiresReview);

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
