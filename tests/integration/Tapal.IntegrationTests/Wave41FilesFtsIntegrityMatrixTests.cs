// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Text;
using Microsoft.Data.Sqlite;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Data.Store.Sqlite;

namespace Tapal.IntegrationTests;

public sealed class Wave41FilesFtsIntegrityMatrixTests
{
    [Fact]
    public async Task Files_FTS_startup_verification_survives_VACUUM_and_blocks_tampered_index_while_keeping_relational_window_working()
    {
        var root = Path.Combine(AppContext.BaseDirectory, ".w41-scratch", $"tapal-w41-fts-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var databasePath = Path.Combine(root, "tapal.db");
        var options = new TapalStoreOptions(databasePath, Path.Combine(root, "blobs"), EncryptAtRest: false, EnableFullTextSearch: true);

        try
        {
            var store = new SqliteLocalMailStore(options);
            await store.InitializeAsync(CancellationToken.None);
            Assert.True(store.IsFilesSearchIndexTrustedAtStartup);
            Assert.Equal("Verified", store.FilesSearchIndexStartupStatus);

            var inc = Guid.NewGuid().ToString("N");
            await store.UpsertAccountAsync(
                new MailAccount("acct-fts", "FTS Owner", "fts@example.test", MailProviderKind.ImapSmtp, true) { AccountIncarnationId = inc },
                CancellationToken.None);
            await store.UpsertFoldersAsync(
                [new MailFolder("folder-fts", "acct-fts", "Inbox", WellKnownFolder.Inbox, "INBOX", 1, 0)],
                CancellationToken.None);
            await store.UpsertMessageAsync(
                new MailMessage(
                    new MailMessageSummary("msg-fts-1", "acct-fts", "folder-fts", "alice@example.test", ["fts@example.test"], [],
                        "Quarterly budget deck", "Preview", DateTimeOffset.UtcNow, true, false, true, null, "1"),
                    "Body", null, [], [], false),
                "raw/msg-fts-1.eml", CancellationToken.None);
            await store.SaveAttachmentAsync(
                "msg-fts-1", "quarterly-budget.pdf", "application/pdf",
                new MemoryStream(Encoding.UTF8.GetBytes("PDF bytes")), CancellationToken.None);

            // VACUUM + subsequent writes preserve startup trust.
            await using (var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = databasePath }.ToString()))
            {
                await conn.OpenAsync();
                await using var vac = conn.CreateCommand();
                vac.CommandText = "VACUUM;";
                await vac.ExecuteNonQueryAsync();
            }

            var reopened = new SqliteLocalMailStore(options);
            await reopened.InitializeAsync(CancellationToken.None);
            Assert.True(reopened.IsFilesSearchIndexTrustedAtStartup);

            var ftsResult = await reopened.SearchAttachmentsAsync(
                new AttachmentMemoryQuery("budget", ["acct-fts"]),
                new PageRequest(0, 10),
                CancellationToken.None);
            Assert.Equal(1, ftsResult.Total);

            // Revoking index trust blocks FTS SearchAttachmentsAsync fail-closed while relational SearchAttachmentWindowAsync stays bounded.
            await using (var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = databasePath }.ToString()))
            {
                await conn.OpenAsync();
                await using var revoke = conn.CreateCommand();
                revoke.CommandText = "UPDATE files_search_index_state SET trusted = 0 WHERE singleton = 1;";
                await revoke.ExecuteNonQueryAsync();
            }

            await Assert.ThrowsAsync<InvalidDataException>(() =>
                reopened.SearchAttachmentsAsync(new AttachmentMemoryQuery("budget", ["acct-fts"]), new PageRequest(0, 10), CancellationToken.None));

            var windowPage = await ((IAttachmentMemoryWindowService)reopened).SearchAttachmentWindowAsync(
                new AttachmentMemoryQuery("budget", ["acct-fts"]),
                new PageRequest(0, 10),
                expectedWindow: null,
                CancellationToken.None);
            Assert.Equal(1, windowPage.Page.Total);

            // Dropping one index trigger corrupts schema integrity and causes startup initialization to fail closed.
            await using (var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = databasePath }.ToString()))
            {
                await conn.OpenAsync();
                await using var drop = conn.CreateCommand();
                drop.CommandText = "DROP TRIGGER files_search_documents_update;";
                await drop.ExecuteNonQueryAsync();
            }

            var untrusted = new SqliteLocalMailStore(options);
            await Assert.ThrowsAsync<InvalidDataException>(() => untrusted.InitializeAsync(CancellationToken.None));
            Assert.False(untrusted.IsFilesSearchIndexTrustedAtStartup);
            Assert.NotEqual("Verified", untrusted.FilesSearchIndexStartupStatus);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}
