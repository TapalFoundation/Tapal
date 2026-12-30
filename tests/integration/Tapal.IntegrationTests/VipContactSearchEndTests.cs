using Microsoft.Data.Sqlite;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Data.Store.Sqlite;

namespace Tapal.IntegrationTests;

public sealed class VipContactSearchEndTests
{
    [Fact]
    public async Task Focus_and_vip_search_preserve_no_boost_when_empty_then_prioritize_multi_address_vip_contacts()
    {
        var root = Directory.CreateTempSubdirectory("tapal-vip-search-").FullName;
        try
        {
            var databasePath = Path.Combine(root, "tapal.db");
            var store = new SqliteLocalMailStore(
                new TapalStoreOptions(
                    databasePath,
                    Path.Combine(root, "blobs"),
                    EncryptAtRest: false,
                    EnableFullTextSearch: true));

            const string accountId = "acct-vip";
            const string inboxId = "folder-vip-inbox";
            await store.UpsertAccountAsync(
                new MailAccount(accountId, "VIP Reader", "reader@example.test", MailProviderKind.ImapSmtp, true)
                {
                    AccountIncarnationId = Guid.NewGuid().ToString("N")
                },
                CancellationToken.None);
            await store.UpsertFoldersAsync(
                [new MailFolder(inboxId, accountId, "Inbox", WellKnownFolder.Inbox, "INBOX", 0, 0)],
                CancellationToken.None);

            await SeedMessageAsync(
                store, "msg-other", accountId, inboxId,
                "Regular Read <regular-read@example.com>", "Normal read update",
                new DateTimeOffset(2026, 5, 20, 9, 0, 0, TimeSpan.Zero),
                isRead: true, isFlagged: false);
            await SeedMessageAsync(
                store, "msg-unread", accountId, inboxId,
                "Regular Unread <regular-unread@example.com>", "Normal unread update",
                new DateTimeOffset(2026, 5, 19, 9, 0, 0, TimeSpan.Zero),
                isRead: false, isFlagged: false);
            await SeedMessageAsync(
                store, "msg-lookalike", accountId, inboxId,
                "Lookalike <vip1@example.com.attacker.test>", "Lookalike sender",
                new DateTimeOffset(2026, 5, 18, 9, 0, 0, TimeSpan.Zero),
                isRead: true, isFlagged: false);
            await SeedMessageAsync(
                store, "msg-vip-alt", accountId, inboxId,
                "vip-alt@example.com", "VIP secondary address note",
                new DateTimeOffset(2026, 5, 11, 9, 0, 0, TimeSpan.Zero),
                isRead: true, isFlagged: false);
            await SeedMessageAsync(
                store, "msg-vip-primary", accountId, inboxId,
                "Executive VIP <VIP1@EXAMPLE.COM>", "VIP primary address note",
                new DateTimeOffset(2026, 5, 10, 9, 0, 0, TimeSpan.Zero),
                isRead: true, isFlagged: false);
            await SeedMessageAsync(
                store, "msg-flagged", accountId, inboxId,
                "Flagged Non-VIP <flagged@example.com>", "Flagged oldest item",
                new DateTimeOffset(2026, 5, 1, 9, 0, 0, TimeSpan.Zero),
                isRead: true, isFlagged: true);

            await store.UpsertContactsAsync(
                [
                    new Contact(
                        "contact-vip",
                        "Executive VIP",
                        ["VIP Display <vip1@example.com>", "vip-alt@example.com"],
                        IsFavorite: false),
                    new Contact(
                        "contact-regular",
                        "Regular Unread",
                        ["regular-unread@example.com"],
                        IsFavorite: false)
                ],
                CancellationToken.None);

            var folderFocusRequest = new MailQueryWindowRequest(
                new FolderMailQueryWindowScope(accountId, inboxId)
                {
                    InboxMode = InboxPresentationMode.Focus
                },
                TargetRawDepth: 50);
            var vipOnlyQuery = new MailSearchQuery(
                Query: string.Empty,
                AccountIds: [accountId],
                FolderId: inboxId,
                LabelId: null,
                After: null,
                Before: null,
                UnreadOnly: false,
                FlaggedOnly: false)
            {
                VipContactsOnly = true
            };

            var emptyVipFocus = await store.ReadMailWindowAsync(folderFocusRequest, CancellationToken.None);
            Assert.Equal(MailQueryWindowStatus.CompletePrefix, emptyVipFocus.Status);
            Assert.Equal(6, emptyVipFocus.Total);
            Assert.Equal(
                ["msg-flagged", "msg-unread", "msg-other", "msg-lookalike", "msg-vip-alt", "msg-vip-primary"],
                emptyVipFocus.Items.Select(item => item.Id).ToArray());
            Assert.DoesNotContain(
                emptyVipFocus.Items,
                item => item.FocusReason?.Source == InboxClassificationSource.ObservedVipContact);

            var emptyVipSearch = await store.SearchAsync(vipOnlyQuery, new PageRequest(0, 10), CancellationToken.None);
            Assert.Equal(0, emptyVipSearch.Total);
            Assert.Empty(emptyVipSearch.Items);

            var emptyVipSearchWindow = await store.ReadMailWindowAsync(
                new MailQueryWindowRequest(
                    new SearchMailQueryWindowScope(vipOnlyQuery)
                    {
                        InboxMode = InboxPresentationMode.Focus
                    },
                    TargetRawDepth: 50),
                CancellationToken.None);
            Assert.Equal(MailQueryWindowStatus.CompletePrefix, emptyVipSearchWindow.Status);
            Assert.Equal(0, emptyVipSearchWindow.Total);
            Assert.Empty(emptyVipSearchWindow.Items);

            var contactsPage = await store.ListContactsAsync(
                new ContactQuery("Executive", 10),
                new PageRequest(0, 10),
                CancellationToken.None);
            var vipContact = Assert.Single(contactsPage.Items);
            var favoriteUpdate = await store.SetContactFavoriteIfCurrentAsync(
                vipContact,
                isFavorite: true,
                CancellationToken.None);
            Assert.Equal(ContactFavoriteUpdateDisposition.Applied, favoriteUpdate);

            var activeVipFocus = await store.ReadMailWindowAsync(folderFocusRequest, CancellationToken.None);
            Assert.Equal(MailQueryWindowStatus.CompletePrefix, activeVipFocus.Status);
            Assert.Equal(6, activeVipFocus.Total);
            Assert.Equal(
                ["msg-flagged", "msg-vip-alt", "msg-vip-primary", "msg-unread", "msg-other", "msg-lookalike"],
                activeVipFocus.Items.Select(item => item.Id).ToArray());
            Assert.Equal(InboxClassificationSource.ObservedFlag, activeVipFocus.Items[0].FocusReason?.Source);
            Assert.Equal(InboxFocusPlacement.Priority, activeVipFocus.Items[1].FocusReason?.Placement);
            Assert.Equal(InboxClassificationSource.ObservedVipContact, activeVipFocus.Items[1].FocusReason?.Source);
            Assert.Equal(InboxFocusPlacement.Priority, activeVipFocus.Items[2].FocusReason?.Placement);
            Assert.Equal(InboxClassificationSource.ObservedVipContact, activeVipFocus.Items[2].FocusReason?.Source);
            Assert.Equal(InboxClassificationSource.ObservedUnread, activeVipFocus.Items[3].FocusReason?.Source);
            Assert.Equal(InboxClassificationSource.Unknown, activeVipFocus.Items[5].FocusReason?.Source);

            var page0 = await store.SearchAsync(vipOnlyQuery, new PageRequest(0, 1), CancellationToken.None);
            var page1 = await store.SearchAsync(vipOnlyQuery, new PageRequest(1, 1), CancellationToken.None);
            Assert.Equal(2, page0.Total);
            Assert.True(page0.HasMore);
            Assert.Equal("msg-vip-alt", Assert.Single(page0.Items).Id);
            Assert.Equal(2, page1.Total);
            Assert.False(page1.HasMore);
            Assert.Equal("msg-vip-primary", Assert.Single(page1.Items).Id);

            var vipWindow = await store.ReadMailWindowAsync(
                new MailQueryWindowRequest(
                    new SearchMailQueryWindowScope(vipOnlyQuery)
                    {
                        InboxMode = InboxPresentationMode.Focus
                    },
                    TargetRawDepth: 50),
                CancellationToken.None);
            Assert.Equal(MailQueryWindowStatus.CompletePrefix, vipWindow.Status);
            Assert.Equal(2, vipWindow.Total);
            Assert.Equal(["msg-vip-alt", "msg-vip-primary"], vipWindow.Items.Select(item => item.Id).ToArray());
            Assert.All(vipWindow.Items, item =>
                Assert.Equal(InboxClassificationSource.ObservedVipContact, item.FocusReason?.Source));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            DeleteDirectorySafe(root);
        }
    }

    private static Task SeedMessageAsync(
        SqliteLocalMailStore store,
        string messageId,
        string accountId,
        string folderId,
        string from,
        string subject,
        DateTimeOffset date,
        bool isRead,
        bool isFlagged) =>
        store.UpsertMessageAsync(
            new MailMessage(
                new MailMessageSummary(
                    messageId,
                    accountId,
                    folderId,
                    from,
                    ["reader@example.test"],
                    [],
                    subject,
                    subject,
                    date,
                    isRead,
                    isFlagged,
                    HasAttachments: false,
                    ThreadId: messageId,
                    ProviderMessageId: messageId),
                subject,
                null,
                [],
                [],
                IsBodyTruncated: false),
            null,
            CancellationToken.None);

    private static void DeleteDirectorySafe(string root)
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
