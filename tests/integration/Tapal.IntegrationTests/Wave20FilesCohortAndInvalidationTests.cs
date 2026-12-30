// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using Microsoft.Data.Sqlite;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Data.Store.Sqlite;

namespace Tapal.IntegrationTests;

public sealed class Wave20FilesCohortAndInvalidationTests
{
    [Fact]
    public async Task L1079_window_cohort_enforces_cross_page_receipt_stale_offset_refusal_and_empty_terminal_proof()
    {
        var root = Directory.CreateTempSubdirectory("tapal-w20-cohort-").FullName;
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
                new MailAccount("acct-cohort", "Cohort Primary", "cohort@example.test", MailProviderKind.ImapSmtp, true)
                {
                    AccountIncarnationId = accountIncarnation
                },
                CancellationToken.None);
            await store.UpsertFoldersAsync(
                [new MailFolder("folder-cohort-inbox", "acct-cohort", "Inbox", WellKnownFolder.Inbox, "INBOX", 0, 0)],
                CancellationToken.None);

            for (var i = 0; i < 5; i++)
            {
                var msgId = $"msg-cohort-{i}";
                await SeedMessageAsync(
                    store,
                    msgId,
                    "acct-cohort",
                    "folder-cohort-inbox",
                    "sender@example.com",
                    $"Cohort Subject {i}",
                    new DateTimeOffset(2026, 6, 1 + i, 9, 0, 0, TimeSpan.Zero));
                await store.SaveAttachmentAsync(
                    msgId,
                    $"cohort-{i}.pdf",
                    "application/pdf",
                    new MemoryStream(new byte[128 + i]),
                    CancellationToken.None);
            }

            await store.InitializeAsync(CancellationToken.None);
            IAttachmentMemoryWindowService window = store;
            var query = new AttachmentMemoryQuery(string.Empty, []);

            // Page 0 establishes cohort + query fingerprint.
            var page0 = await window.SearchAttachmentWindowAsync(query, new PageRequest(0, 2), expectedWindow: null, CancellationToken.None);
            Assert.Equal(5, page0.Page.Total);
            Assert.Equal(2, page0.Page.Items.Count);
            Assert.True(page0.Page.HasMore);
            Assert.False(string.IsNullOrWhiteSpace(page0.Receipt.CohortToken));
            Assert.False(string.IsNullOrWhiteSpace(page0.Receipt.QueryFingerprint));

            // Page 1 using exact receipt succeeds and returns same cohort token.
            var page1 = await window.SearchAttachmentWindowAsync(query, new PageRequest(2, 2), page0.Receipt, CancellationToken.None);
            Assert.Equal(5, page1.Page.Total);
            Assert.Equal(2, page1.Page.Items.Count);
            Assert.True(page1.Page.HasMore);
            Assert.Equal(page0.Receipt, page1.Receipt);

            // Offset at or beyond total is rejected (never returns synthetic empty terminal page).
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                window.SearchAttachmentWindowAsync(query, new PageRequest(5, 2), page0.Receipt, CancellationToken.None));

            // Mismatched query fingerprint on continuation fails closed.
            var differentQuery = new AttachmentMemoryQuery("cohort", []);
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                window.SearchAttachmentWindowAsync(differentQuery, new PageRequest(2, 2), page0.Receipt, CancellationToken.None));

            // Adding a new attachment between page calls invalidates old cohort receipt.
            await SeedMessageAsync(
                store,
                "msg-cohort-late",
                "acct-cohort",
                "folder-cohort-inbox",
                "sender@example.com",
                "Cohort Late",
                new DateTimeOffset(2026, 6, 20, 9, 0, 0, TimeSpan.Zero));
            await store.SaveAttachmentAsync(
                "msg-cohort-late",
                "cohort-late.pdf",
                "application/pdf",
                new MemoryStream(new byte[256]),
                CancellationToken.None);

            await Assert.ThrowsAsync<InvalidDataException>(() =>
                window.SearchAttachmentWindowAsync(query, new PageRequest(4, 2), page0.Receipt, CancellationToken.None));

            // Fresh query starts at offset 0 to mint a new cohort receipt, then navigates to terminal page cleanly.
            var fresh0 = await window.SearchAttachmentWindowAsync(query, new PageRequest(0, 2), expectedWindow: null, CancellationToken.None);
            Assert.NotEqual(page0.Receipt.CohortToken, fresh0.Receipt.CohortToken);
            Assert.Equal(6, fresh0.Page.Total);
            Assert.True(fresh0.Page.HasMore);

            var freshLast = await window.SearchAttachmentWindowAsync(query, new PageRequest(4, 2), fresh0.Receipt, CancellationToken.None);
            Assert.Equal(fresh0.Receipt, freshLast.Receipt);
            Assert.Equal(6, freshLast.Page.Total);
            Assert.Equal(2, freshLast.Page.Items.Count);
            Assert.False(freshLast.Page.HasMore);

            // Non-matching query at offset 0 returns proven true empty terminal page.
            var emptyQuery = new AttachmentMemoryQuery("nonexistent-w20-token-xyz", []);
            var emptyPage = await window.SearchAttachmentWindowAsync(emptyQuery, new PageRequest(0, 10), expectedWindow: null, CancellationToken.None);
            Assert.Empty(emptyPage.Page.Items);
            Assert.Equal(0, emptyPage.Page.Total);
            Assert.False(emptyPage.Page.HasMore);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task L1088_cohort_token_rotates_atomically_across_sql_mutations_and_fts_tampering_fails_closed()
    {
        var root = Directory.CreateTempSubdirectory("tapal-w20-invalidate-").FullName;
        try
        {
            var databasePath = Path.Combine(root, "tapal.db");
            var blobRoot = Path.Combine(root, "blobs");
            var store = new SqliteLocalMailStore(
                new TapalStoreOptions(
                    databasePath,
                    blobRoot,
                    EncryptAtRest: false,
                    EnableFullTextSearch: true));

            var accountIncarnation = Guid.NewGuid().ToString("N");
            await store.UpsertAccountAsync(
                new MailAccount("acct-inv", "Invalidation", "inv@example.test", MailProviderKind.ImapSmtp, true)
                {
                    AccountIncarnationId = accountIncarnation
                },
                CancellationToken.None);
            await store.UpsertFoldersAsync(
                [new MailFolder("folder-inv", "acct-inv", "Inbox", WellKnownFolder.Inbox, "INBOX", 0, 0)],
                CancellationToken.None);

            await SeedMessageAsync(store, "msg-inv-1", "acct-inv", "folder-inv", "a@example.com", "Alpha doc", DateTimeOffset.UtcNow.AddMinutes(-20));
            var att1 = await store.SaveAttachmentAsync("msg-inv-1", "alpha-token.pdf", "application/pdf", new MemoryStream(new byte[64]), CancellationToken.None);
            await SeedMessageAsync(store, "msg-inv-2", "acct-inv", "folder-inv", "b@example.com", "Beta doc", DateTimeOffset.UtcNow.AddMinutes(-10));
            await store.SaveAttachmentAsync("msg-inv-2", "beta-token.pdf", "application/pdf", new MemoryStream(new byte[64]), CancellationToken.None);
            await store.InitializeAsync(CancellationToken.None);

            IAttachmentMemoryWindowService window = store;
            var query = new AttachmentMemoryQuery(string.Empty, []);

            async Task<string> CurrentCohortAsync() =>
                (await window.SearchAttachmentWindowAsync(query, new PageRequest(0, 10), null, CancellationToken.None)).Receipt.CohortToken;

            var c0 = await CurrentCohortAsync();

            // 1. Attachment UPDATE via SQLite triggers rotates cohort token.
            await using (var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = databasePath }.ToString()))
            {
                await conn.OpenAsync();
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = "UPDATE attachments SET file_name = 'alpha-renamed.pdf' WHERE id = $id;";
                cmd.Parameters.AddWithValue("$id", att1.Id);
                await cmd.ExecuteNonQueryAsync();
            }
            var c1 = await CurrentCohortAsync();
            Assert.NotEqual(c0, c1);

            // 2. Attachment REPLACE on same ID rotates cohort token.
            await SeedMessageAsync(store, "msg-inv-3", "acct-inv", "folder-inv", "c@example.com", "Gamma doc", DateTimeOffset.UtcNow.AddMinutes(-5));
            await using (var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = databasePath }.ToString()))
            {
                await conn.OpenAsync();
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    INSERT OR REPLACE INTO attachments (id, message_id, file_name, content_type, size_bytes, content_hash, storage_key, mime_metadata_known)
                    VALUES ($id, 'msg-inv-1', 'alpha-replaced.pdf', 'application/pdf', 64, $hash, $key, 0);
                    """;
                cmd.Parameters.AddWithValue("$id", att1.Id);
                cmd.Parameters.AddWithValue("$hash", att1.ContentHash);
                cmd.Parameters.AddWithValue("$key", att1.StorageKey);
                await cmd.ExecuteNonQueryAsync();
            }
            var c2 = await CurrentCohortAsync();
            Assert.NotEqual(c1, c2);

            // 3. Parent message DELETE cascade rotates cohort token and prunes files_search_documents.
            await using (var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = databasePath }.ToString()))
            {
                await conn.OpenAsync();
                await using var fk = conn.CreateCommand();
                fk.CommandText = "PRAGMA foreign_keys = ON; DELETE FROM messages WHERE id = 'msg-inv-2';";
                await fk.ExecuteNonQueryAsync();
            }
            var c3 = await CurrentCohortAsync();
            Assert.NotEqual(c2, c3);

            // Base attachments count must equal materialized files_search_documents count.
            await using (var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = databasePath }.ToString()))
            {
                await conn.OpenAsync();
                await using var check = conn.CreateCommand();
                check.CommandText = "SELECT (SELECT COUNT(*) FROM attachments) - (SELECT COUNT(*) FROM files_search_documents);";
                Assert.Equal(0L, Convert.ToInt64(await check.ExecuteScalarAsync()));
            }

            // 4. Tampered FTS index state (trusted = 0 without legitimate rebuild) causes FTS search to fail closed.
            await using (var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = databasePath }.ToString()))
            {
                await conn.OpenAsync();
                await using var tamper = conn.CreateCommand();
                tamper.CommandText = "UPDATE files_search_index_state SET trusted = 0 WHERE singleton = 1;";
                await tamper.ExecuteNonQueryAsync();
            }

            await Assert.ThrowsAsync<InvalidDataException>(() =>
                store.SearchAttachmentsAsync(new AttachmentMemoryQuery("alpha", []), new PageRequest(0, 10), CancellationToken.None));

            // Even after reopening without FTS enabled? Reopening with EnableFullTextSearch: true rebuilds & restores trust atomically.
            var reopened = new SqliteLocalMailStore(
                new TapalStoreOptions(databasePath, blobRoot, EncryptAtRest: false, EnableFullTextSearch: true));
            await reopened.InitializeAsync(CancellationToken.None);
            var restored = await reopened.SearchAttachmentsAsync(new AttachmentMemoryQuery("alpha", []), new PageRequest(0, 10), CancellationToken.None);
            Assert.Single(restored.Items);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    private static Task SeedMessageAsync(
        SqliteLocalMailStore store,
        string messageId,
        string accountId,
        string folderId,
        string from,
        string subject,
        DateTimeOffset dateUtc) =>
        store.UpsertMessageAsync(
            new MailMessage(
                new MailMessageSummary(
                    messageId,
                    accountId,
                    folderId,
                    from,
                    [$"{accountId}@example.test"],
                    [],
                    subject,
                    $"Preview {subject}",
                    dateUtc,
                    IsRead: false,
                    IsFlagged: false,
                    HasAttachments: true,
                    ThreadId: $"thread-{messageId}",
                    ProviderMessageId: $"pid-{messageId}"),
                $"Body {subject}",
                $"<p>Body {subject}</p>",
                [new MimePart("text/plain", null, 16, $"parts/{messageId}.txt")],
                [],
                false),
            $"raw/{messageId}.eml",
            CancellationToken.None);
}
