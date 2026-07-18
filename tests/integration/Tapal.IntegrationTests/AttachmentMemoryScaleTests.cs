using System.Diagnostics;
using Microsoft.Data.Sqlite;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Data.Store.Sqlite;

namespace Tapal.IntegrationTests;

public sealed class AttachmentMemoryScaleTests
{
    [Fact]
    public async Task One_hundred_thousand_files_remain_bounded_paged_scoped_and_fts_searchable()
    {
        var root = Directory.CreateTempSubdirectory("tapal-attachment-memory-scale-").FullName;
        try
        {
            var databasePath = Path.Combine(root, "tapal.db");
            var store = new SqliteLocalMailStore(
                new TapalStoreOptions(
                    databasePath,
                    Path.Combine(root, "blobs"),
                    EncryptAtRest: false,
                    EnableFullTextSearch: true));
            await store.UpsertAccountAsync(
                new MailAccount("acct-scale-1", "Scale One", "one@example.test", MailProviderKind.ImapSmtp, true),
                CancellationToken.None);
            await store.UpsertAccountAsync(
                new MailAccount("acct-scale-2", "Scale Two", "two@example.test", MailProviderKind.ImapSmtp, true),
                CancellationToken.None);
            await store.UpsertFoldersAsync(
                [
                    new MailFolder("folder-scale-1", "acct-scale-1", "Inbox", WellKnownFolder.Inbox, "INBOX", 50_000, 0),
                    new MailFolder("folder-scale-2", "acct-scale-2", "Inbox", WellKnownFolder.Inbox, "INBOX", 50_000, 0)
                ],
                CancellationToken.None);

            await using (var connection = new SqliteConnection(
                             new SqliteConnectionStringBuilder { DataSource = databasePath }.ToString()))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = """
                    PRAGMA journal_mode = WAL;
                    PRAGMA synchronous = NORMAL;
                    PRAGMA foreign_keys = ON;
                    BEGIN IMMEDIATE;

                    CREATE TEMP TABLE scale_values (value INTEGER PRIMARY KEY);
                    WITH RECURSIVE sequence(value) AS (
                        VALUES(0)
                        UNION ALL
                        SELECT value + 1 FROM sequence WHERE value < 99999
                    )
                    INSERT INTO scale_values(value) SELECT value FROM sequence;

                    INSERT INTO messages (
                        id, account_id, folder_id, thread_id, from_address, to_json, cc_json,
                        subject, body_preview, date_utc, is_read, is_flagged, has_attachments,
                        raw_mime_storage_key, plain_text_body, html_body, is_body_truncated)
                    SELECT
                        printf('attachment-scale-message-%06d', value),
                        CASE WHEN value % 2 = 0 THEN 'acct-scale-1' ELSE 'acct-scale-2' END,
                        CASE WHEN value % 2 = 0 THEN 'folder-scale-1' ELSE 'folder-scale-2' END,
                        NULL,
                        CASE WHEN value % 10000 = 5 THEN 'needle@example.test' ELSE 'sender@example.test' END,
                        '[]',
                        '[]',
                        CASE WHEN value % 10000 = 5
                            THEN printf('Needle board packet %06d', value)
                            ELSE printf('Ordinary packet %06d', value) END,
                        '',
                        printf('2030-01-%02dT%02d:00:00.0000000+00:00', (value % 28) + 1, value % 24),
                        1,
                        0,
                        1,
                        NULL,
                        NULL,
                        NULL,
                        0
                    FROM scale_values;

                    INSERT INTO attachments (
                        id, message_id, file_name, content_type, size_bytes, content_hash, storage_key)
                    SELECT
                        printf('attachment-scale-%06d', value),
                        printf('attachment-scale-message-%06d', value),
                        CASE WHEN value % 10000 = 5
                            THEN printf('needle-board-%06d.pdf', value)
                            ELSE printf('ordinary-%06d.dat', value) END,
                        CASE WHEN value % 2 = 0 THEN 'application/pdf' ELSE 'image/png' END,
                        4096 + value,
                        printf('%064x', value % 50000),
                        printf('scale/%06d', value)
                    FROM scale_values;

                    INSERT INTO attachments_fts (
                        attachment_id, file_name, content_type, message_subject, sender)
                    SELECT
                        attachment.id,
                        attachment.file_name,
                        attachment.content_type,
                        message.subject,
                        message.from_address
                    FROM attachments AS attachment
                    JOIN messages AS message ON message.id = attachment.message_id
                    WHERE attachment.id LIKE 'attachment-scale-%';

                    COMMIT;
                    """;
                var ingestTimer = Stopwatch.StartNew();
                await command.ExecuteNonQueryAsync();
                ingestTimer.Stop();
                Assert.True(
                    ingestTimer.Elapsed < TimeSpan.FromSeconds(30),
                    $"100k attachment fixture creation took {ingestTimer.Elapsed}.");
            }

            var memoryBefore = GC.GetTotalMemory(forceFullCollection: true);
            var pageTimer = Stopwatch.StartNew();
            var firstPage = await store.SearchAttachmentsAsync(
                new AttachmentMemoryQuery(string.Empty, []),
                new PageRequest(0, 40),
                CancellationToken.None);
            var secondPage = await store.SearchAttachmentsAsync(
                new AttachmentMemoryQuery(string.Empty, []),
                new PageRequest(40, 40),
                CancellationToken.None);
            pageTimer.Stop();

            var searchTimer = Stopwatch.StartNew();
            var needle = await store.SearchAttachmentsAsync(
                new AttachmentMemoryQuery("needle board", []),
                new PageRequest(0, 40),
                CancellationToken.None);
            var scopedImages = await store.SearchAttachmentsAsync(
                new AttachmentMemoryQuery(string.Empty, ["acct-scale-2"], "image/"),
                new PageRequest(0, 40),
                CancellationToken.None);
            searchTimer.Stop();
            var memoryAfter = GC.GetTotalMemory(forceFullCollection: true);

            Assert.Equal(100_000, firstPage.Total);
            Assert.Equal(40, firstPage.Items.Count);
            Assert.True(firstPage.HasMore);
            Assert.Equal(40, secondPage.Items.Count);
            Assert.Empty(
                firstPage.Items.Select(item => item.Attachment.Id)
                    .Intersect(secondPage.Items.Select(item => item.Attachment.Id)));
            Assert.All(firstPage.Items, item =>
            {
                Assert.Equal(2, item.MatchingContentCount);
                Assert.False(item.IsAvailableLocally);
            });
            Assert.Equal(10, needle.Total);
            Assert.All(needle.Items, item => Assert.Contains("needle", item.Attachment.FileName, StringComparison.OrdinalIgnoreCase));
            Assert.Equal(50_000, scopedImages.Total);
            Assert.All(scopedImages.Items, item =>
            {
                Assert.Equal("acct-scale-2", item.AccountId);
                Assert.StartsWith("image/", item.Attachment.ContentType, StringComparison.Ordinal);
            });
            Assert.True(pageTimer.Elapsed < TimeSpan.FromSeconds(5), $"Attachment paging took {pageTimer.Elapsed}.");
            Assert.True(searchTimer.Elapsed < TimeSpan.FromSeconds(5), $"Attachment search took {searchTimer.Elapsed}.");
            Assert.True(
                memoryAfter - memoryBefore < 64L * 1024 * 1024,
                $"Bounded attachment queries retained {memoryAfter - memoryBefore:N0} bytes.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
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
}
