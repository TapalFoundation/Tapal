using Tapal.App.Services;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Data.Store.Sqlite;
using Tapal.Platform;

namespace Tapal.IntegrationTests;

public sealed class PriorityPersonNotificationStateStoreTests
{
    [Fact]
    public async Task Existing_mail_is_baselined_and_only_later_candidates_are_delivered_once()
    {
        var root = Directory.CreateTempSubdirectory("tapal-priority-state-").FullName;
        try
        {
            var platform = new LocalDevelopmentPlatformServices(root);
            var store = new PriorityPersonNotificationStateStore(platform);
            var now = DateTimeOffset.UtcNow;
            var existing = Candidate("private-existing-message", "Existing private subject");

            var baseline = await store.ObserveAsync(
                [existing],
                isCompleteSnapshot: true,
                suppressNewCandidates: false,
                now,
                CancellationToken.None);

            Assert.True(baseline.Persisted);
            Assert.True(baseline.BaselineCreated);
            Assert.Empty(baseline.Pending);

            var incoming = Candidate("private-new-message", "New private subject");
            var observed = await store.ObserveAsync(
                [incoming, existing],
                isCompleteSnapshot: true,
                suppressNewCandidates: false,
                now.AddMinutes(1),
                CancellationToken.None);
            var pending = Assert.Single(observed.Pending);
            Assert.Equal(incoming.MessageId, pending.MessageId);
            Assert.True(await store.MarkDeliveredAsync([pending], now.AddMinutes(2), CancellationToken.None));

            var deliveredJson = await File.ReadAllTextAsync(
                Path.Combine(platform.Paths.ConfigDirectory, "priority-person-notifications.json"));
            var repeated = await store.ObserveAsync(
                [incoming, existing],
                isCompleteSnapshot: true,
                suppressNewCandidates: false,
                now.AddMinutes(3),
                CancellationToken.None);
            Assert.Empty(repeated.Pending);
            Assert.Equal(
                deliveredJson,
                await File.ReadAllTextAsync(
                    Path.Combine(platform.Paths.ConfigDirectory, "priority-person-notifications.json")));

            var lateVisibleHistorical = Candidate(
                "private-historical-message",
                "Historical private subject",
                now.AddDays(-2));
            Assert.Empty((await store.ObserveAsync(
                [incoming, existing, lateVisibleHistorical],
                isCompleteSnapshot: true,
                suppressNewCandidates: false,
                now.AddMinutes(4),
                CancellationToken.None)).Pending);
        }
        finally
        {
            DeleteTemporaryRoot(root);
        }
    }

    [Fact]
    public async Task Vip_correction_baselines_existing_mail_and_missing_pending_candidate_is_cleared()
    {
        var root = Directory.CreateTempSubdirectory("tapal-priority-correction-").FullName;
        try
        {
            var store = new PriorityPersonNotificationStateStore(
                new LocalDevelopmentPlatformServices(root));
            var now = DateTimeOffset.UtcNow;
            await store.ObserveAsync([], true, false, now, CancellationToken.None);
            var candidate = Candidate("private-vip-change", "Private VIP change subject");

            var suppressed = await store.ObserveAsync(
                [candidate],
                true,
                suppressNewCandidates: true,
                now.AddMinutes(1),
                CancellationToken.None);
            Assert.True(suppressed.BaselineCreated);
            Assert.Empty(suppressed.Pending);

            var later = Candidate("private-later-message", "Private later subject");
            Assert.Single((await store.ObserveAsync(
                [later, candidate],
                true,
                suppressNewCandidates: false,
                now.AddMinutes(2),
                CancellationToken.None)).Pending);
            await store.ObserveAsync(
                [candidate],
                true,
                suppressNewCandidates: false,
                now.AddMinutes(3),
                CancellationToken.None);
            Assert.DoesNotContain(
                await store.ListAsync(CancellationToken.None),
                state => state.IsPending);
        }
        finally
        {
            DeleteTemporaryRoot(root);
        }
    }

    [Fact]
    public async Task Corrupt_state_fails_closed_preserving_bytes_and_clean_state_is_bounded()
    {
        var root = Directory.CreateTempSubdirectory("tapal-priority-corrupt-").FullName;
        try
        {
            var platform = new LocalDevelopmentPlatformServices(root);
            Directory.CreateDirectory(platform.Paths.ConfigDirectory);
            var corruptPath = Path.Combine(platform.Paths.ConfigDirectory, "priority-person-notifications.json");
            await File.WriteAllTextAsync(corruptPath, "{broken-json");
            var corruptStore = new PriorityPersonNotificationStateStore(platform);
            var now = DateTimeOffset.UtcNow;

            await Assert.ThrowsAsync<InvalidDataException>(() => corruptStore.ListAsync(CancellationToken.None));
            await Assert.ThrowsAsync<InvalidDataException>(() => corruptStore.ObserveAsync(
                [Candidate("corrupt-private-message", "Corrupt private subject")],
                isCompleteSnapshot: false,
                suppressNewCandidates: true,
                now,
                CancellationToken.None));
            Assert.Equal("{broken-json", await File.ReadAllTextAsync(corruptPath));

            var cleanRoot = Directory.CreateTempSubdirectory("tapal-priority-clean-").FullName;
            try
            {
                var cleanPlatform = new LocalDevelopmentPlatformServices(cleanRoot);
                var path = Path.Combine(cleanPlatform.Paths.ConfigDirectory, "priority-person-notifications.json");
                var store = new PriorityPersonNotificationStateStore(cleanPlatform);

                for (var batch = 0; batch < 5; batch++)
                {
                    var candidates = Enumerable.Range(0, PriorityPersonNotificationStateStore.MaxCandidates)
                        .Select(index => Candidate(
                            $"private-message-{batch}-{index}",
                            $"Private subject {batch}-{index}"))
                        .ToArray();
                    await store.ObserveAsync(
                        candidates,
                        isCompleteSnapshot: false,
                        suppressNewCandidates: true,
                        now.AddMinutes(batch),
                        CancellationToken.None);
                }

                Assert.Equal(
                    PriorityPersonNotificationStateStore.MaxStates,
                    (await store.ListAsync(CancellationToken.None)).Count);
                var json = await File.ReadAllTextAsync(path);
                Assert.DoesNotContain("private-message-", json, StringComparison.Ordinal);
                Assert.DoesNotContain("Private subject", json, StringComparison.Ordinal);
                Assert.DoesNotContain("priority-private@example.com", json, StringComparison.Ordinal);
                Assert.Contains("messageFingerprint", json, StringComparison.Ordinal);
            }
            finally
            {
                if (Directory.Exists(cleanRoot))
                {
                    Directory.Delete(cleanRoot, recursive: true);
                }
            }
        }
        finally
        {
            DeleteTemporaryRoot(root);
        }
    }

    [Fact]
    public async Task Sqlite_priority_query_enforces_unread_inbox_enabled_account_and_exact_sender()
    {
        var root = Directory.CreateTempSubdirectory("tapal-priority-query-").FullName;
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
                    new MailFolder("enabled-inbox", "enabled", "Inbox", WellKnownFolder.Inbox, "INBOX", 4, 3),
                    new MailFolder("enabled-sent", "enabled", "Sent", WellKnownFolder.Sent, "Sent", 1, 0),
                    new MailFolder("disabled-inbox", "disabled", "Inbox", WellKnownFolder.Inbox, "INBOX", 1, 1)
                ],
                CancellationToken.None);
            foreach (var summary in new[]
                     {
                         Summary("match", "enabled", "enabled-inbox", "VIP Person <vip@example.com>", isRead: false),
                         Summary("lookalike", "enabled", "enabled-inbox", "attacker-vip@example.com", isRead: false),
                         Summary("read", "enabled", "enabled-inbox", "vip@example.com", isRead: true),
                         Summary("sent", "enabled", "enabled-sent", "vip@example.com", isRead: false),
                         Summary("disabled", "disabled", "disabled-inbox", "vip@example.com", isRead: false)
                     })
            {
                await store.UpsertMessageAsync(
                    new MailMessage(summary, string.Empty, null, [], [], false),
                    rawMimeStorageKey: $"raw/{summary.Id}.eml",
                    cancellationToken: CancellationToken.None);
            }

            var messages = await store.ListUnreadInboxFromSendersAsync(
                ["VIP Person <VIP@example.com>"],
                50,
                CancellationToken.None);

            Assert.Equal("match", Assert.Single(messages).Id);
            Assert.Equal("vip@example.com", MailAddressIdentity.Normalize(messages[0].From));
        }
        finally
        {
            DeleteTemporaryRoot(root);
        }
    }

    private static PriorityPersonNotificationCandidate Candidate(
        string messageId,
        string subject,
        DateTimeOffset? messageDateUtc = null) =>
        new(
            messageId,
            "private-account",
            "priority-private@example.com",
            "Private Priority Person",
            subject,
            messageDateUtc ?? DateTimeOffset.UtcNow);

    private static MailMessageSummary Summary(
        string id,
        string accountId,
        string folderId,
        string from,
        bool isRead) =>
        new(
            id,
            accountId,
            folderId,
            from,
            To: ["recipient@example.com"],
            Cc: [],
            Subject: $"Private subject {id}",
            BodyPreview: $"Private preview {id}",
            Date: DateTimeOffset.UtcNow,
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
