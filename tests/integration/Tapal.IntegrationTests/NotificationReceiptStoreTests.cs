using System.Text.Json;
using System.Text.Json.Serialization;
using Tapal.App.Services;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Data.Store.Sqlite;
using Tapal.Platform;
using Tapal.Release;

namespace Tapal.IntegrationTests;

public sealed class NotificationReceiptStoreTests
{
    private static readonly DateTimeOffset Now =
        new(2026, 7, 12, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Receipts_are_content_free_deduplicated_persistent_and_corruption_tolerant()
    {
        var root = Directory.CreateTempSubdirectory("tapal-notification-receipts-").FullName;
        try
        {
            var platform = new LocalDevelopmentPlatformServices(root);
            var store = new NotificationReceiptStore(platform);
            const string privateEventKey = "calendar-event:Board review with ceo@example.com";
            var held = Draft(
                privateEventKey,
                NotificationReceiptStatus.Suppressed,
                NotificationReceiptReasonCode.QuietHours,
                Now);

            Assert.True(await store.RecordAsync(held, CancellationToken.None));
            Assert.True(await store.RecordAsync(held with { OccurredAtUtc = Now.AddMinutes(1) }, CancellationToken.None));
            Assert.True(await store.RecordAsync(
                held with
                {
                    Status = NotificationReceiptStatus.Delivered,
                    ReasonCode = NotificationReceiptReasonCode.SavedPolicy,
                    OccurredAtUtc = Now.AddMinutes(2)
                },
                CancellationToken.None));

            var receipts = await new NotificationReceiptStore(platform).ListRecentAsync(10, CancellationToken.None);
            Assert.Equal(2, receipts.Count);
            Assert.Equal(NotificationReceiptStatus.Delivered, receipts[0].Status);
            Assert.Equal(NotificationReceiptStatus.Suppressed, receipts[1].Status);
            Assert.Equal(Now.AddMinutes(1), receipts[1].OccurredAtUtc);
            Assert.All(receipts, receipt => Assert.Equal(24, receipt.EventFingerprint.Length));

            var receiptPath = Path.Combine(platform.Paths.ConfigDirectory, "notification-receipts.json");
            var json = await File.ReadAllTextAsync(receiptPath);
            Assert.DoesNotContain(privateEventKey, json, StringComparison.Ordinal);
            Assert.DoesNotContain("Board review", json, StringComparison.Ordinal);
            Assert.DoesNotContain("ceo@example.com", json, StringComparison.Ordinal);
            Assert.Contains("Quiet hours held this notification", json, StringComparison.Ordinal);

            await File.WriteAllTextAsync(receiptPath, "{broken-json");
            await Assert.ThrowsAsync<InvalidDataException>(() => store.ListRecentAsync(10, CancellationToken.None));
            Assert.False(await store.RecordAsync(held, CancellationToken.None));
            Assert.Equal("{broken-json", await File.ReadAllTextAsync(receiptPath));
        }
        finally
        {
            DeleteTemporaryRoot(root);
        }
    }

    [Fact]
    public async Task Receipt_retention_is_bounded_and_diagnostics_export_is_support_safe()
    {
        var root = Directory.CreateTempSubdirectory("tapal-notification-receipt-diagnostics-").FullName;
        try
        {
            var platform = new LocalDevelopmentPlatformServices(root);
            var receiptStore = new NotificationReceiptStore(platform);
            var receiptPath = Path.Combine(platform.Paths.ConfigDirectory, "notification-receipts.json");
            Directory.CreateDirectory(platform.Paths.ConfigDirectory);
            var seeded = Enumerable.Range(0, NotificationReceiptStore.MaxReceipts)
                .Select(index => new NotificationReceipt(
                    $"receipt-{index}",
                    $"{index:x24}",
                    NotificationPolicyCategory.CalendarReminder,
                    NotificationReceiptStatus.Suppressed,
                    NotificationReceiptReasonCode.FocusMode,
                    "The saved Focus mode held this notification.",
                    "Private",
                    "calendar",
                    NotificationAuthorizationStatus.Authorized,
                    IsUserInitiated: false,
                    Now.AddSeconds(-index)))
                .ToArray();
            var jsonOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web)
            {
                WriteIndented = true,
                Converters = { new JsonStringEnumConverter() }
            };
            await File.WriteAllTextAsync(
                receiptPath,
                JsonSerializer.Serialize(
                    new NotificationReceiptDocument(NotificationReceiptStore.CurrentSchemaVersion, seeded),
                    jsonOptions));

            Assert.True(await receiptStore.RecordAsync(
                Draft(
                    "private-subject:Quarterly acquisition",
                    NotificationReceiptStatus.PermissionRequired,
                    NotificationReceiptReasonCode.PermissionDenied,
                    Now.AddMinutes(1)),
                CancellationToken.None));
            Assert.Equal(
                NotificationReceiptStore.MaxReceipts,
                (await receiptStore.ListRecentAsync(NotificationReceiptStore.MaxReceipts, CancellationToken.None)).Count);

            var localStore = new SqliteLocalMailStore(
                new TapalStoreOptions(
                    Path.Combine(platform.Paths.DataDirectory, "tapal.db"),
                    Path.Combine(platform.Paths.DataDirectory, "blobs"),
                    EncryptAtRest: false,
                    EnableFullTextSearch: false),
                platform.SecretStore);
            var importRunStore = new ImportRunOutcomeStore(platform);
            var importHandle = Assert.IsType<ImportRunHandle>(await importRunStore.StartAsync(
                ImportRunKind.AppleMail,
                Now,
                CancellationToken.None));
            Assert.True(await importRunStore.CompleteAsync(
                importHandle,
                ImportRunOutcome.NeedsReview,
                importedCount: 12,
                skippedCount: 1,
                reviewCount: 2,
                Now.AddMinutes(1),
                CancellationToken.None));
            var diagnostics = new DiagnosticsBundleService(
                platform,
                new AccountConfigurationStore(platform),
                localStore,
                new InMemoryCrashDiagnosticsSink(),
                receiptStore,
                importRunStore);
            var result = await diagnostics.ExportAsync(CancellationToken.None);
            var bundle = await File.ReadAllTextAsync(result.Path);

            Assert.Equal(250, result.NotificationReceiptCount);
            Assert.Contains("notificationReceipts", bundle, StringComparison.Ordinal);
            Assert.Contains("importRuns", bundle, StringComparison.Ordinal);
            Assert.Contains("AppleMail", bundle, StringComparison.Ordinal);
            Assert.Contains("NeedsReview", bundle, StringComparison.Ordinal);
            Assert.Contains("PermissionDenied", bundle, StringComparison.Ordinal);
            Assert.DoesNotContain("Quarterly acquisition", bundle, StringComparison.Ordinal);
            Assert.DoesNotContain("private-subject", bundle, StringComparison.Ordinal);
            Assert.DoesNotContain("/Users/private/Library/Mail", bundle, StringComparison.Ordinal);
        }
        finally
        {
            DeleteTemporaryRoot(root);
        }
    }

    private static NotificationReceiptDraft Draft(
        string eventKey,
        NotificationReceiptStatus status,
        NotificationReceiptReasonCode reasonCode,
        DateTimeOffset occurredAt) =>
        new(
            eventKey,
            NotificationPolicyCategory.CalendarReminder,
            status,
            reasonCode,
            "Private",
            "calendar",
            NotificationAuthorizationStatus.Authorized,
            IsUserInitiated: false,
            occurredAt);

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
