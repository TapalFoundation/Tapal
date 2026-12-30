using Tapal.App.Services;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Data.Store.Sqlite;
using Tapal.Platform;

namespace Tapal.IntegrationTests;

public sealed class SecurityAndDailyBriefNotificationStateStoreTests
{
    [Fact]
    public async Task Security_state_baselines_history_delivers_new_mail_once_and_clears_missing_pending()
    {
        var root = Directory.CreateTempSubdirectory("tapal-security-state-").FullName;
        try
        {
            var platform = new LocalDevelopmentPlatformServices(root);
            var store = new SecurityAttentionNotificationStateStore(platform);
            var now = DateTimeOffset.UtcNow;
            var historical = SecurityCandidate("private-historical-security", now.AddMinutes(-1));

            var baseline = await store.ObserveAsync(
                [historical],
                isCompleteSnapshot: true,
                suppressNewCandidates: false,
                now,
                CancellationToken.None);
            Assert.True(baseline.BaselineCreated);
            Assert.Empty(baseline.Pending);

            var incoming = SecurityCandidate("private-new-security", now.AddMinutes(1));
            var pending = Assert.Single((await store.ObserveAsync(
                [incoming, historical],
                true,
                false,
                now.AddMinutes(2),
                CancellationToken.None)).Pending);
            Assert.True(await store.MarkDeliveredAsync([pending], now.AddMinutes(3), CancellationToken.None));
            Assert.Empty((await store.ObserveAsync(
                [incoming, historical],
                true,
                false,
                now.AddMinutes(4),
                CancellationToken.None)).Pending);

            var later = SecurityCandidate("private-missing-security", now.AddMinutes(5));
            Assert.Single((await store.ObserveAsync(
                [later, incoming, historical],
                true,
                false,
                now.AddMinutes(6),
                CancellationToken.None)).Pending);
            await store.ObserveAsync(
                [incoming, historical],
                true,
                false,
                now.AddMinutes(7),
                CancellationToken.None);
            Assert.DoesNotContain(await store.ListAsync(CancellationToken.None), state => state.IsPending);
        }
        finally
        {
            DeleteTemporaryRoot(root);
        }
    }

    [Fact]
    public async Task Security_state_corrupt_fails_closed_and_clean_state_is_private_and_bounded()
    {
        var root = Directory.CreateTempSubdirectory("tapal-security-private-").FullName;
        try
        {
            var corruptRoot = Directory.CreateTempSubdirectory("tapal-security-corrupt-").FullName;
            try
            {
                var corruptPlatform = new LocalDevelopmentPlatformServices(corruptRoot);
                Directory.CreateDirectory(corruptPlatform.Paths.ConfigDirectory);
                var corruptPath = Path.Combine(corruptPlatform.Paths.ConfigDirectory, "security-attention-notifications.json");
                await File.WriteAllTextAsync(corruptPath, "{broken-json");
                var corruptStore = new SecurityAttentionNotificationStateStore(corruptPlatform);
                var corruptNow = DateTimeOffset.UtcNow;

                await Assert.ThrowsAsync<InvalidDataException>(() => corruptStore.ListAsync(CancellationToken.None));
                await Assert.ThrowsAsync<InvalidDataException>(() => corruptStore.ObserveAsync(
                    [SecurityCandidate("corrupt-security", corruptNow)],
                    isCompleteSnapshot: false,
                    suppressNewCandidates: true,
                    corruptNow,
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
            var path = Path.Combine(platform.Paths.ConfigDirectory, "security-attention-notifications.json");
            var store = new SecurityAttentionNotificationStateStore(platform);
            var now = DateTimeOffset.UtcNow;

            for (var batch = 0; batch < 5; batch++)
            {
                var candidates = Enumerable.Range(0, SecurityAttentionNotificationStateStore.MaxCandidates)
                    .Select(index => SecurityCandidate($"private-security-{batch}-{index}", now.AddMinutes(batch)))
                    .ToArray();
                await store.ObserveAsync(
                    candidates,
                    isCompleteSnapshot: false,
                    suppressNewCandidates: true,
                    now.AddMinutes(batch),
                    CancellationToken.None);
            }

            Assert.Equal(
                SecurityAttentionNotificationStateStore.MaxStates,
                (await store.ListAsync(CancellationToken.None)).Count);
            var json = await File.ReadAllTextAsync(path);
            Assert.Contains("messageFingerprint", json, StringComparison.Ordinal);
            Assert.DoesNotContain("private-security-", json, StringComparison.Ordinal);
            Assert.DoesNotContain("private-security@example.com", json, StringComparison.Ordinal);
            Assert.DoesNotContain("Private security subject", json, StringComparison.Ordinal);
        }
        finally
        {
            DeleteTemporaryRoot(root);
        }
    }

    [Fact]
    public async Task Sqlite_security_query_is_bounded_to_unread_enabled_inbox_and_conservative_signals()
    {
        var root = Directory.CreateTempSubdirectory("tapal-security-query-").FullName;
        try
        {
            var store = new SqliteLocalMailStore(
                new TapalStoreOptions(
                    Path.Combine(root, "tapal.db"),
                    Path.Combine(root, "blobs"),
                    EncryptAtRest: false,
                    EnableFullTextSearch: false));
            await store.UpsertAccountAsync(
                new MailAccount("enabled", "Enabled", "enabled@example.com", MailProviderKind.ImapSmtp, true),
                CancellationToken.None);
            await store.UpsertAccountAsync(
                new MailAccount("disabled", "Disabled", "disabled@example.com", MailProviderKind.ImapSmtp, false),
                CancellationToken.None);
            await store.UpsertFoldersAsync(
                [
                    new MailFolder("enabled-inbox", "enabled", "Inbox", WellKnownFolder.Inbox, "INBOX", 604, 603),
                    new MailFolder("enabled-sent", "enabled", "Sent", WellKnownFolder.Sent, "Sent", 1, 1),
                    new MailFolder("disabled-inbox", "disabled", "Inbox", WellKnownFolder.Inbox, "INBOX", 1, 1)
                ],
                CancellationToken.None);
            var now = DateTimeOffset.UtcNow;
            var filler = Enumerable.Range(0, 600)
                .Select(index => Summary(
                    $"filler-{index}",
                    "enabled",
                    "enabled-inbox",
                    $"Ordinary project update {index}",
                    isRead: false,
                    now.AddMinutes(-index)))
                .ToArray();
            await store.UpsertMessageSummariesAsync(filler, CancellationToken.None);
            foreach (var summary in new[]
                     {
                         Summary("signal", "enabled", "enabled-inbox", "Security alert: new sign-in", false, now.AddMinutes(2)),
                         Summary("read", "enabled", "enabled-inbox", "Suspicious activity detected", true, now),
                         Summary("sent", "enabled", "enabled-sent", "Password changed", false, now),
                         Summary("disabled", "disabled", "disabled-inbox", "Fraud alert", false, now),
                         Summary("body-only", "enabled", "enabled-inbox", "Ordinary update", false, now)
                     })
            {
                await store.UpsertMessageAsync(
                    new MailMessage(
                        summary,
                        PlainTextBody: summary.Id == "body-only" ? "security alert in body only" : string.Empty,
                        HtmlBody: null,
                        Parts: [],
                        Attachments: [],
                        IsBodyTruncated: false),
                    $"raw/{summary.Id}.eml",
                    CancellationToken.None);
            }

            var messages = await store.ListUnreadInboxSecurityCandidatesAsync(50, CancellationToken.None);

            Assert.Equal("signal", Assert.Single(messages).Id);
        }
        finally
        {
            DeleteTemporaryRoot(root);
        }
    }

    [Fact]
    public async Task Daily_brief_baselines_today_delivers_next_day_once_and_updates_pending_counts()
    {
        var root = Directory.CreateTempSubdirectory("tapal-daily-brief-").FullName;
        try
        {
            var store = new DailyBriefNotificationStateStore(
                new LocalDevelopmentPlatformServices(root));
            var now = DateTimeOffset.UtcNow;
            var today = BriefCandidate("2026-07-13", unread: 100);

            var baseline = await store.ObserveAsync(today, false, now, CancellationToken.None);
            Assert.True(baseline.BaselineCreated);
            Assert.Null(baseline.Pending);

            var tomorrow = BriefCandidate("2026-07-14", unread: 120);
            var pending = Assert.IsType<DailyBriefNotificationCandidate>(
                (await store.ObserveAsync(tomorrow, false, now.AddDays(1), CancellationToken.None)).Pending);
            Assert.Equal(120, pending.UnreadCount);

            var updated = BriefCandidate("2026-07-14", unread: 125);
            var refreshed = Assert.IsType<DailyBriefNotificationCandidate>(
                (await store.ObserveAsync(updated, false, now.AddDays(1).AddMinutes(5), CancellationToken.None)).Pending);
            Assert.Equal(125, refreshed.UnreadCount);
            Assert.True(await store.MarkDeliveredAsync(refreshed, now.AddDays(1).AddMinutes(6), CancellationToken.None));
            Assert.Null((await store.ObserveAsync(
                updated,
                false,
                now.AddDays(1).AddMinutes(7),
                CancellationToken.None)).Pending);
        }
        finally
        {
            DeleteTemporaryRoot(root);
        }
    }

    [Fact]
    public async Task Daily_brief_corrupt_state_fails_closed_and_clean_state_retains_31_private_count_snapshots()
    {
        var root = Directory.CreateTempSubdirectory("tapal-daily-private-").FullName;
        try
        {
            var corruptRoot = Directory.CreateTempSubdirectory("tapal-daily-corrupt-").FullName;
            try
            {
                var corruptPlatform = new LocalDevelopmentPlatformServices(corruptRoot);
                Directory.CreateDirectory(corruptPlatform.Paths.ConfigDirectory);
                var corruptPath = Path.Combine(corruptPlatform.Paths.ConfigDirectory, "daily-brief-notifications.json");
                await File.WriteAllTextAsync(corruptPath, "{broken-json");
                var corruptStore = new DailyBriefNotificationStateStore(corruptPlatform);

                await Assert.ThrowsAsync<InvalidDataException>(() => corruptStore.ListAsync(CancellationToken.None));
                await Assert.ThrowsAsync<InvalidDataException>(() => corruptStore.ObserveAsync(
                    BriefCandidate("2026-01-01", unread: 1),
                    suppressNewCandidate: true,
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
            var path = Path.Combine(platform.Paths.ConfigDirectory, "daily-brief-notifications.json");
            var store = new DailyBriefNotificationStateStore(platform);
            var now = DateTimeOffset.UtcNow;

            for (var day = 0; day < 40; day++)
            {
                var date = new DateOnly(2026, 1, 1).AddDays(day).ToString("yyyy-MM-dd");
                await store.ObserveAsync(
                    BriefCandidate(date, unread: day + 1),
                    suppressNewCandidate: true,
                    now.AddDays(day),
                    CancellationToken.None);
            }

            Assert.Equal(DailyBriefNotificationStateStore.MaxStates, (await store.ListAsync(CancellationToken.None)).Count);
            var json = await File.ReadAllTextAsync(path);
            Assert.Contains("unreadCount", json, StringComparison.Ordinal);
            Assert.DoesNotContain("private@example.com", json, StringComparison.Ordinal);
            Assert.DoesNotContain("Private subject", json, StringComparison.Ordinal);
            Assert.DoesNotContain("messageId", json, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            DeleteTemporaryRoot(root);
        }
    }

    private static SecurityAttentionNotificationCandidate SecurityCandidate(
        string messageId,
        DateTimeOffset date) =>
        new(
            messageId,
            "private-account",
            "Private Security <private-security@example.com>",
            "Private security subject",
            date);

    private static DailyBriefNotificationCandidate BriefCandidate(string date, long unread) =>
        new(date, unread, PriorityUnreadCount: 3, OperationAttentionCount: 2, DueReminderCount: 1);

    private static MailMessageSummary Summary(
        string id,
        string accountId,
        string folderId,
        string subject,
        bool isRead,
        DateTimeOffset date) =>
        new(
            id,
            accountId,
            folderId,
            From: "service@example.com",
            To: ["recipient@example.com"],
            Cc: [],
            subject,
            BodyPreview: $"Private preview {id}",
            date,
            IsRead: isRead,
            IsFlagged: false,
            HasAttachments: false,
            ThreadId: null);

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
