using System.Text;
using Microsoft.Data.Sqlite;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Data.Store.Sqlite;

namespace Tapal.IntegrationTests;

public sealed class FilesSearchIndexEndTests
{
    [Fact]
    public async Task Files_search_index_verifies_startup_trust_preserves_one_row_per_attachment_and_matches_combined_filters()
    {
        var root = Directory.CreateTempSubdirectory("tapal-files-index-").FullName;
        try
        {
            var databasePath = Path.Combine(root, "tapal.db");
            var store = new SqliteLocalMailStore(
                new TapalStoreOptions(
                    databasePath,
                    Path.Combine(root, "blobs"),
                    EncryptAtRest: false,
                    EnableFullTextSearch: true));

            var account1Incarnation = Guid.NewGuid().ToString("N");
            var account2Incarnation = Guid.NewGuid().ToString("N");
            await store.UpsertAccountAsync(
                new MailAccount("acct-files-1", "Files Primary", "primary@example.test", MailProviderKind.ImapSmtp, true)
                {
                    AccountIncarnationId = account1Incarnation
                },
                CancellationToken.None);
            await store.UpsertAccountAsync(
                new MailAccount("acct-files-2", "Files Secondary", "secondary@example.test", MailProviderKind.ImapSmtp, true)
                {
                    AccountIncarnationId = account2Incarnation
                },
                CancellationToken.None);
            await store.UpsertFoldersAsync(
                [
                    new MailFolder("folder-files-1", "acct-files-1", "Inbox", WellKnownFolder.Inbox, "INBOX", 0, 0),
                    new MailFolder("folder-files-2", "acct-files-2", "Inbox", WellKnownFolder.Inbox, "INBOX", 0, 0)
                ],
                CancellationToken.None);

            var msg1Date = new DateTimeOffset(2026, 5, 10, 9, 0, 0, TimeSpan.Zero);
            var msg2Date = new DateTimeOffset(2026, 5, 15, 9, 0, 0, TimeSpan.Zero);
            var msgOtherDate = new DateTimeOffset(2026, 5, 2, 9, 0, 0, TimeSpan.Zero);

            await SeedMessageAsync(store, "msg-files-1", "acct-files-1", "folder-files-1",
                "Alice <alice@example.com>", "Quarterly packet", msg1Date);
            await SeedMessageAsync(store, "msg-files-2", "acct-files-1", "folder-files-1",
                "Alice <alice@example.com>", "Quarterly follow-up", msg2Date);
            await SeedMessageAsync(store, "msg-files-other-sender", "acct-files-1", "folder-files-1",
                "Bob <bob@example.com>", "Quarterly budget", msg1Date);
            await SeedMessageAsync(store, "msg-files-outside-date", "acct-files-1", "folder-files-1",
                "Alice <alice@example.com>", "Quarterly archive", msgOtherDate);
            await SeedMessageAsync(store, "msg-files-acct2", "acct-files-2", "folder-files-2",
                "Alice <alice@example.com>", "Quarterly secondary", msg1Date);

            var multi1 = await store.SaveAttachmentAsync(
                "msg-files-1", "quarterly-summary.pdf", "application/pdf",
                new MemoryStream(new byte[400]), CancellationToken.None);
            var multi2 = await store.SaveAttachmentAsync(
                "msg-files-1", "quarterly-chart.png", "image/png",
                new MemoryStream(new byte[450]), CancellationToken.None);
            var secondMatch = await store.SaveAttachmentAsync(
                "msg-files-2", "quarterly-appendix.pdf", "application/pdf",
                new MemoryStream(new byte[600]), CancellationToken.None);
            await store.SaveAttachmentAsync(
                "msg-files-1", "quarterly-tiny.pdf", "application/pdf",
                new MemoryStream(new byte[32]), CancellationToken.None);
            await store.SaveAttachmentAsync(
                "msg-files-1", "quarterly-huge.pdf", "application/pdf",
                new MemoryStream(new byte[2048]), CancellationToken.None);
            await store.SaveAttachmentAsync(
                "msg-files-other-sender", "quarterly-bob.pdf", "application/pdf",
                new MemoryStream(new byte[400]), CancellationToken.None);
            await store.SaveAttachmentAsync(
                "msg-files-outside-date", "quarterly-old.pdf", "application/pdf",
                new MemoryStream(new byte[400]), CancellationToken.None);
            await store.SaveAttachmentAsync(
                "msg-files-acct2", "quarterly-acct2.pdf", "application/pdf",
                new MemoryStream(new byte[400]), CancellationToken.None);

            await store.InitializeAsync(CancellationToken.None);

            await using (var connection = new SqliteConnection(
                new SqliteConnectionStringBuilder { DataSource = databasePath }.ToString()))
            {
                await connection.OpenAsync();
                await using var check = connection.CreateCommand();
                check.CommandText = """
                    SELECT
                        (SELECT trusted FROM files_search_index_state WHERE singleton = 1),
                        (SELECT COUNT(*) FROM files_search_documents),
                        (SELECT COUNT(*) FROM attachments),
                        (SELECT COUNT(*) FROM files_search_documents WHERE message_id = 'msg-files-1');
                    """;
                await using var reader = await check.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                Assert.Equal(1L, reader.GetInt64(0));
                Assert.Equal(8L, reader.GetInt64(1));
                Assert.Equal(reader.GetInt64(2), reader.GetInt64(1));
                Assert.Equal(4L, reader.GetInt64(3));
            }

            var combinedQuery = new AttachmentMemoryQuery(
                Query: "quarterly",
                AccountIds: ["acct-files-1"])
            {
                SenderContains = "alice@example.com",
                ExactContentType = "application/pdf",
                DateAtOrAfterUtc = new DateTimeOffset(2026, 5, 10, 0, 0, 0, TimeSpan.Zero),
                DateBeforeUtc = new DateTimeOffset(2026, 5, 16, 0, 0, 0, TimeSpan.Zero),
                MinimumSizeBytes = 100,
                MaximumSizeBytes = 1000,
                ScopedAccountIncarnationId = account1Incarnation
            };

            var page0 = await store.SearchAttachmentsAsync(combinedQuery, new PageRequest(0, 1), CancellationToken.None);
            var page1 = await store.SearchAttachmentsAsync(combinedQuery, new PageRequest(1, 1), CancellationToken.None);

            Assert.Equal(2, page0.Total);
            Assert.True(page0.HasMore);
            Assert.Equal(2, page1.Total);
            Assert.False(page1.HasMore);
            var combinedIds = new[] { Assert.Single(page0.Items).Attachment.Id, Assert.Single(page1.Items).Attachment.Id };
            Assert.Contains(multi1.Id, combinedIds);
            Assert.Contains(secondMatch.Id, combinedIds);
            Assert.All(page0.Items.Concat(page1.Items), item =>
            {
                Assert.Equal("acct-files-1", item.AccountId);
                Assert.Equal(account1Incarnation, item.AccountIncarnationId);
                Assert.Equal("application/pdf", item.Attachment.ContentType);
                Assert.InRange(item.Attachment.SizeBytes, 100, 1000);
            });

            var multiPage = await store.SearchAttachmentsAsync(
                new AttachmentMemoryQuery("quarterly", ["acct-files-1"])
                {
                    ScopedAccountIncarnationId = account1Incarnation
                },
                new PageRequest(0, 10),
                CancellationToken.None);
            Assert.Contains(multiPage.Items, item => item.Attachment.Id == multi1.Id);
            Assert.Contains(multiPage.Items, item => item.Attachment.Id == multi2.Id);

            await Assert.ThrowsAsync<InvalidDataException>(() =>
                store.SearchAttachmentsAsync(
                    combinedQuery with { ScopedAccountIncarnationId = account2Incarnation },
                    new PageRequest(0, 10),
                    CancellationToken.None));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            DeleteDirectorySafe(root);
        }
    }

    [Fact]
    public async Task Files_search_index_fails_closed_when_index_trust_is_revoked_or_state_refused()
    {
        var root = Directory.CreateTempSubdirectory("tapal-files-untrusted-").FullName;
        try
        {
            var databasePath = Path.Combine(root, "tapal.db");
            var options = new TapalStoreOptions(
                databasePath,
                Path.Combine(root, "blobs"),
                EncryptAtRest: false,
                EnableFullTextSearch: true);
            var store = new SqliteLocalMailStore(options);

            await store.UpsertAccountAsync(
                new MailAccount("acct-untrusted", "Files Untrusted", "untrusted@example.test", MailProviderKind.ImapSmtp, true)
                {
                    AccountIncarnationId = Guid.NewGuid().ToString("N")
                },
                CancellationToken.None);
            await store.UpsertFoldersAsync(
                [new MailFolder("folder-untrusted", "acct-untrusted", "Inbox", WellKnownFolder.Inbox, "INBOX", 0, 0)],
                CancellationToken.None);
            await SeedMessageAsync(store, "msg-untrusted", "acct-untrusted", "folder-untrusted",
                "Alice <alice@example.com>", "Board packet", new DateTimeOffset(2026, 5, 10, 9, 0, 0, TimeSpan.Zero));
            await store.SaveAttachmentAsync(
                "msg-untrusted", "board-report.pdf", "application/pdf",
                new MemoryStream(Encoding.UTF8.GetBytes("board payload")), CancellationToken.None);

            await store.InitializeAsync(CancellationToken.None);
            var healthy = await store.SearchAttachmentsAsync(
                new AttachmentMemoryQuery("board", []),
                new PageRequest(0, 10),
                CancellationToken.None);
            Assert.Equal(1, healthy.Total);

            await using (var connection = new SqliteConnection(
                new SqliteConnectionStringBuilder { DataSource = databasePath }.ToString()))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = "UPDATE files_search_index_state SET trusted = 0 WHERE singleton = 1;";
                await command.ExecuteNonQueryAsync();
            }

            await Assert.ThrowsAsync<InvalidDataException>(() =>
                store.SearchAttachmentsAsync(
                    new AttachmentMemoryQuery("board", []),
                    new PageRequest(0, 10),
                    CancellationToken.None));

            await using (var connection = new SqliteConnection(
                new SqliteConnectionStringBuilder { DataSource = databasePath }.ToString()))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = "DELETE FROM files_search_index_state WHERE singleton = 1;";
                await command.ExecuteNonQueryAsync();
            }

            var reopened = new SqliteLocalMailStore(options);
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                reopened.SearchAttachmentsAsync(
                    new AttachmentMemoryQuery("board", []),
                    new PageRequest(0, 10),
                    CancellationToken.None));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            DeleteDirectorySafe(root);
        }
    }

    [Fact]
    public async Task Files_window_search_preserves_cohort_fingerprint_and_rejects_deleted_or_replaced_account()
    {
        var root = Directory.CreateTempSubdirectory("tapal-files-window-").FullName;
        try
        {
            var databasePath = Path.Combine(root, "tapal.db");
            var store = new SqliteLocalMailStore(
                new TapalStoreOptions(
                    databasePath,
                    Path.Combine(root, "blobs"),
                    EncryptAtRest: false,
                    EnableFullTextSearch: true));

            var account1Incarnation = Guid.NewGuid().ToString("N");
            var account2Incarnation = Guid.NewGuid().ToString("N");
            await store.UpsertAccountAsync(
                new MailAccount("acct-files-1", "Files Primary", "primary@example.test", MailProviderKind.ImapSmtp, true)
                {
                    AccountIncarnationId = account1Incarnation
                },
                CancellationToken.None);
            await store.UpsertAccountAsync(
                new MailAccount("acct-files-2", "Files Secondary", "secondary@example.test", MailProviderKind.ImapSmtp, true)
                {
                    AccountIncarnationId = account2Incarnation
                },
                CancellationToken.None);
            await store.UpsertFoldersAsync(
                [
                    new MailFolder("folder-files-1", "acct-files-1", "Inbox", WellKnownFolder.Inbox, "INBOX", 0, 0),
                    new MailFolder("folder-files-2", "acct-files-2", "Inbox", WellKnownFolder.Inbox, "INBOX", 0, 0)
                ],
                CancellationToken.None);

            var msg1Date = new DateTimeOffset(2026, 5, 10, 9, 0, 0, TimeSpan.Zero);
            var msg2Date = new DateTimeOffset(2026, 5, 15, 9, 0, 0, TimeSpan.Zero);

            await SeedMessageAsync(store, "msg-files-1", "acct-files-1", "folder-files-1",
                "Alice <alice@example.com>", "Quarterly packet", msg1Date);
            await SeedMessageAsync(store, "msg-files-2", "acct-files-1", "folder-files-1",
                "Alice <alice@example.com>", "Quarterly follow-up", msg2Date);
            await SeedMessageAsync(store, "msg-files-acct2", "acct-files-2", "folder-files-2",
                "Alice <alice@example.com>", "Quarterly secondary", msg1Date);

            var att1 = await store.SaveAttachmentAsync(
                "msg-files-1", "quarterly-summary.pdf", "application/pdf",
                new MemoryStream(Enumerable.Repeat((byte)'A', 400).ToArray()), CancellationToken.None);
            await store.SaveAttachmentAsync(
                "msg-files-1", "quarterly-chart.png", "image/png",
                new MemoryStream(Enumerable.Repeat((byte)'B', 450).ToArray()), CancellationToken.None);
            var att2 = await store.SaveAttachmentAsync(
                "msg-files-2", "quarterly-appendix.pdf", "application/pdf",
                new MemoryStream(Enumerable.Repeat((byte)'C', 600).ToArray()), CancellationToken.None);
            await store.SaveAttachmentAsync(
                "msg-files-acct2", "quarterly-acct2.pdf", "application/pdf",
                new MemoryStream(Enumerable.Repeat((byte)'D', 400).ToArray()), CancellationToken.None);

            var combinedQuery = new AttachmentMemoryQuery(
                Query: "quarterly",
                AccountIds: ["acct-files-1"])
            {
                SenderContains = "alice@example.com",
                ExactContentType = "application/pdf",
                DateAtOrAfterUtc = new DateTimeOffset(2026, 5, 10, 0, 0, 0, TimeSpan.Zero),
                DateBeforeUtc = new DateTimeOffset(2026, 5, 16, 0, 0, 0, TimeSpan.Zero),
                MinimumSizeBytes = 100,
                MaximumSizeBytes = 1000,
                ScopedAccountIncarnationId = account1Incarnation
            };

            IAttachmentMemoryWindowService window = store;
            var firstPage = await window.SearchAttachmentWindowAsync(
                combinedQuery,
                new PageRequest(0, 1),
                expectedWindow: null,
                CancellationToken.None);
            var secondPage = await window.SearchAttachmentWindowAsync(
                combinedQuery,
                new PageRequest(1, 1),
                firstPage.Receipt,
                CancellationToken.None);

            Assert.Equal(2, firstPage.Page.Total);
            Assert.True(firstPage.Page.HasMore);
            Assert.Equal(2, secondPage.Page.Total);
            Assert.False(secondPage.Page.HasMore);
            Assert.Equal(firstPage.Receipt, secondPage.Receipt);

            var firstItem = Assert.Single(firstPage.Page.Items);
            var secondItem = Assert.Single(secondPage.Page.Items);
            Assert.Contains(att1.Id, new[] { firstItem.Attachment.Id, secondItem.Attachment.Id });
            Assert.Contains(att2.Id, new[] { firstItem.Attachment.Id, secondItem.Attachment.Id });
            Assert.False(string.IsNullOrWhiteSpace(firstItem.AttachmentRowIncarnationToken));
            Assert.False(string.IsNullOrWhiteSpace(secondItem.AttachmentRowIncarnationToken));
            Assert.NotEqual(firstItem.AttachmentRowIncarnationToken, secondItem.AttachmentRowIncarnationToken);

            // Tampered Receipt (QueryFingerprint or CohortToken) is refused.
            var tamperedFingerprint = (firstPage.Receipt.QueryFingerprint[0] == '0' ? '1' : '0') +
                                      firstPage.Receipt.QueryFingerprint[1..];
            var tamperedCohort = (firstPage.Receipt.CohortToken[0] == '0' ? '1' : '0') +
                                 firstPage.Receipt.CohortToken[1..];
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                window.SearchAttachmentWindowAsync(
                    combinedQuery,
                    new PageRequest(1, 1),
                    firstPage.Receipt with { QueryFingerprint = tamperedFingerprint },
                    CancellationToken.None));
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                window.SearchAttachmentWindowAsync(
                    combinedQuery,
                    new PageRequest(1, 1),
                    firstPage.Receipt with { CohortToken = tamperedCohort },
                    CancellationToken.None));

            // Deleting acct-files-2 invalidates the acct-files-2 scope and rotates the cohort token.
            var acct2Query = new AttachmentMemoryQuery("quarterly", ["acct-files-2"])
            {
                ScopedAccountIncarnationId = account2Incarnation
            };
            var acct2Page = await window.SearchAttachmentWindowAsync(acct2Query, new PageRequest(0, 1), null, CancellationToken.None);
            Assert.Equal(1, acct2Page.Page.Total);

            var policy2 = (await store.ReadAccountSpecialFolderPolicyAsync("acct-files-2", CancellationToken.None))!;
            var removeOp2 = Guid.NewGuid();
            await store.BeginAccountRemovalSqlIntentAsync(
                new AccountRemovalSqlIntentStart("acct-files-2", removeOp2, policy2.LocalGeneration, AccountRemovalSqlMode.DeleteLocalData),
                CancellationToken.None);
            await store.AdvanceAccountRemovalSqlIntentAsync("acct-files-2", removeOp2, policy2.LocalGeneration, CancellationToken.None);
            await store.DeleteAccountPersonalInformationForIntentAsync("acct-files-2", removeOp2, policy2.LocalGeneration, CancellationToken.None);
            await store.DeleteAccountLocalDataForIntentAsync("acct-files-2", removeOp2, policy2.LocalGeneration, CancellationToken.None);

            await Assert.ThrowsAsync<InvalidDataException>(() =>
                window.SearchAttachmentWindowAsync(acct2Query, new PageRequest(0, 1), null, CancellationToken.None));
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                window.SearchAttachmentWindowAsync(combinedQuery, new PageRequest(1, 1), firstPage.Receipt, CancellationToken.None));

            // Replacing acct-files-1 with a new AccountIncarnationId rejects the old incarnation without leaking rows.
            var newAccount1Incarnation = Guid.NewGuid().ToString("N");
            await using (var connection = new SqliteConnection(
                new SqliteConnectionStringBuilder { DataSource = databasePath }.ToString()))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = """
                    PRAGMA foreign_keys = ON;
                    DELETE FROM attachments WHERE message_id IN (SELECT id FROM messages WHERE account_id = 'acct-files-1');
                    DELETE FROM messages WHERE account_id = 'acct-files-1';
                    DELETE FROM folders WHERE account_id = 'acct-files-1';
                    DELETE FROM accounts WHERE id = 'acct-files-1';
                    """;
                await command.ExecuteNonQueryAsync();
            }

            await store.UpsertAccountAsync(
                new MailAccount("acct-files-1", "Files Primary", "primary@example.test", MailProviderKind.ImapSmtp, true)
                {
                    AccountIncarnationId = newAccount1Incarnation
                },
                CancellationToken.None);
            await store.UpsertFoldersAsync(
                [new MailFolder("folder-files-1-v2", "acct-files-1", "Inbox", WellKnownFolder.Inbox, "INBOX", 0, 0)],
                CancellationToken.None);
            await SeedMessageAsync(store, "msg-files-1-v2", "acct-files-1", "folder-files-1-v2",
                "Alice <alice@example.com>", "Quarterly packet v2", msg1Date);
            await store.SaveAttachmentAsync(
                "msg-files-1-v2", "quarterly-replacement.pdf", "application/pdf",
                new MemoryStream(Enumerable.Repeat((byte)'E', 400).ToArray()), CancellationToken.None);

            await Assert.ThrowsAsync<InvalidDataException>(() =>
                window.SearchAttachmentWindowAsync(combinedQuery, new PageRequest(0, 1), null, CancellationToken.None));
            var replacementPage = await window.SearchAttachmentWindowAsync(
                combinedQuery with { ScopedAccountIncarnationId = newAccount1Incarnation },
                new PageRequest(0, 10),
                null,
                CancellationToken.None);
            Assert.Equal(1, replacementPage.Page.Total);
            Assert.Equal("quarterly-replacement.pdf", Assert.Single(replacementPage.Page.Items).Attachment.FileName);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            DeleteDirectorySafe(root);
        }
    }

    [Fact]
    public async Task Files_metadata_sql_handles_unknown_dates_untyped_mime_zero_byte_and_negative_legacy_size()
    {
        var root = Directory.CreateTempSubdirectory("tapal-files-metadata-sql-").FullName;
        try
        {
            var databasePath = Path.Combine(root, "tapal.db");
            var store = new SqliteLocalMailStore(
                new TapalStoreOptions(
                    databasePath,
                    Path.Combine(root, "blobs"),
                    EncryptAtRest: false,
                    EnableFullTextSearch: true));

            var accountIncarnation = Guid.NewGuid().ToString("N");
            await store.UpsertAccountAsync(
                new MailAccount("acct-meta", "Files Meta", "meta@example.test", MailProviderKind.ImapSmtp, true)
                {
                    AccountIncarnationId = accountIncarnation
                },
                CancellationToken.None);
            await store.UpsertFoldersAsync(
                [new MailFolder("folder-meta", "acct-meta", "Inbox", WellKnownFolder.Inbox, "INBOX", 0, 0)],
                CancellationToken.None);

            var msgDate = new DateTimeOffset(2026, 5, 10, 9, 0, 0, TimeSpan.Zero);
            await SeedMessageAsync(store, "msg-unknown-date", "acct-meta", "folder-meta",
                "Alice <alice@example.com>", "Unknown date packet", msgDate, hasKnownDate: false);
            await SeedMessageAsync(store, "msg-known-date", "acct-meta", "folder-meta",
                "Alice <alice@example.com>", "Known date packet", msgDate, hasKnownDate: true);

            await store.SaveAttachmentAsync(
                "msg-unknown-date", "unknown-date.pdf", "application/pdf",
                new MemoryStream(Enumerable.Repeat((byte)'U', 256).ToArray()), CancellationToken.None);
            await store.SaveAttachmentAsync(
                "msg-known-date", "masked.pdf", "application/octet-stream",
                new MemoryStream(Enumerable.Repeat((byte)'M', 256).ToArray()), CancellationToken.None);
            var zeroByte = await store.SaveAttachmentAsync(
                "msg-known-date", "empty-attachment.txt", "text/plain",
                new MemoryStream([]), CancellationToken.None);
            var negativeLegacy = await store.SaveAttachmentAsync(
                "msg-known-date", "legacy-negative.pdf", "application/pdf",
                new MemoryStream(Enumerable.Repeat((byte)'N', 128).ToArray()), CancellationToken.None);

            await using (var connection = new SqliteConnection(
                new SqliteConnectionStringBuilder { DataSource = databasePath }.ToString()))
            {
                await connection.OpenAsync();
                await using var update = connection.CreateCommand();
                update.CommandText = "UPDATE attachments SET size_bytes = -5 WHERE id = $id;";
                update.Parameters.AddWithValue("$id", negativeLegacy.Id);
                Assert.Equal(1, await update.ExecuteNonQueryAsync());
            }

            // No date filter: unknown-date attachment is included.
            var unfiltered = await store.SearchAttachmentsAsync(
                new AttachmentMemoryQuery(string.Empty, ["acct-meta"])
                {
                    ScopedAccountIncarnationId = accountIncarnation
                },
                new PageRequest(0, 10),
                CancellationToken.None);
            Assert.Contains(unfiltered.Items, item =>
                item.Attachment.FileName == "unknown-date.pdf" && !item.HasKnownMessageDate);

            // With DateAtOrAfterUtc or DateBeforeUtc: unknown-date attachment is excluded.
            var afterFiltered = await store.SearchAttachmentsAsync(
                new AttachmentMemoryQuery(string.Empty, ["acct-meta"])
                {
                    DateAtOrAfterUtc = new DateTimeOffset(2026, 5, 1, 0, 0, 0, TimeSpan.Zero),
                    ScopedAccountIncarnationId = accountIncarnation
                },
                new PageRequest(0, 10),
                CancellationToken.None);
            Assert.DoesNotContain(afterFiltered.Items, item => item.Attachment.FileName == "unknown-date.pdf");

            var beforeFiltered = await store.SearchAttachmentsAsync(
                new AttachmentMemoryQuery(string.Empty, ["acct-meta"])
                {
                    DateBeforeUtc = new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero),
                    ScopedAccountIncarnationId = accountIncarnation
                },
                new PageRequest(0, 10),
                CancellationToken.None);
            Assert.DoesNotContain(beforeFiltered.Items, item => item.Attachment.FileName == "unknown-date.pdf");

            // ExactContentType = "application/pdf" excludes "masked.pdf" ("application/octet-stream").
            var pdfOnly = await store.SearchAttachmentsAsync(
                new AttachmentMemoryQuery(string.Empty, ["acct-meta"])
                {
                    ExactContentType = "application/pdf",
                    ScopedAccountIncarnationId = accountIncarnation
                },
                new PageRequest(0, 10),
                CancellationToken.None);
            Assert.DoesNotContain(pdfOnly.Items, item => item.Attachment.FileName == "masked.pdf");

            // MinimumSizeBytes = 0, MaximumSizeBytes = 0 matches real 0-byte attachment and excludes size_bytes = -5 legacy row.
            var zeroSized = await store.SearchAttachmentsAsync(
                new AttachmentMemoryQuery(string.Empty, ["acct-meta"])
                {
                    MinimumSizeBytes = 0,
                    MaximumSizeBytes = 0,
                    ScopedAccountIncarnationId = accountIncarnation
                },
                new PageRequest(0, 10),
                CancellationToken.None);
            var matchedZero = Assert.Single(zeroSized.Items);
            Assert.Equal(zeroByte.Id, matchedZero.Attachment.Id);
            Assert.Equal("empty-attachment.txt", matchedZero.Attachment.FileName);
            Assert.Equal(0, matchedZero.Attachment.SizeBytes);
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
        bool hasKnownDate = true) =>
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
                    IsRead: true,
                    IsFlagged: false,
                    HasAttachments: true,
                    ThreadId: messageId,
                    ProviderMessageId: messageId)
                {
                    HasKnownDate = hasKnownDate
                },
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
