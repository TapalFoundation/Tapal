// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Tapal.App.Services;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Data.Store.Sqlite;

namespace Tapal.IntegrationTests;

public sealed class Wave49FilesCohortMigrationAndRestoreIntegrationTests
{
    static Wave49FilesCohortMigrationAndRestoreIntegrationTests()
    {
        SqliteRuntime.Initialize();
    }

    [Fact]
    public async Task L1271_migration_ledger_122_duplicate_0097_and_0114_live_sql_restore_integrity()
    {
        Assert.Equal(123, SqliteSchema.CurrentVersion);
        Assert.Equal(123, SqliteSchema.Migrations.Count);
        Assert.Equal("0097_rule_original_undo", SqliteSchema.RuleOriginalUndoMigrationId);
        Assert.Equal("0097_generic_blob_writer_bindings", SqliteSchema.GenericBlobWriterBindingsMigrationId);
        Assert.Equal(SqliteSchema.RuleOriginalUndoMigrationId, SqliteSchema.Migrations[95].Id);
        Assert.Equal(SqliteSchema.GenericBlobWriterBindingsMigrationId, SqliteSchema.Migrations[96].Id);
        Assert.Equal(SqliteSchema.FilesSearchDocumentsMigrationId, SqliteSchema.Migrations[109].Id);
        Assert.Equal(SqliteSchema.GraphContactClaimInstancesMigrationId, SqliteSchema.Migrations[113].Id);
        Assert.Equal(SqliteSchema.MailSubscriptionCurrentActionsMigrationId, SqliteSchema.Migrations[121].Id);
        Assert.Equal(SqliteSchema.StopRetentionAndVcardOriginMigrationId, SqliteSchema.Migrations[122].Id);

        var distinctIds = SqliteSchema.Migrations.Select(m => m.Id).Distinct(StringComparer.Ordinal).ToArray();
        Assert.Equal(123, distinctIds.Length);

        var registry = new TapalSchemaCompatibilityRegistryService();
        var catalogEntries = SqliteSchema.Migrations.Select((m, idx) => (idx + 1, m.Id)).ToList();
        var catalogResult = registry.ValidateSqliteMigrationCatalogContiguity(catalogEntries);
        Assert.True(catalogResult.IsValid, catalogResult.FailureReason);
        Assert.Equal(123, catalogResult.CatalogCount);

        var root = CreateWorkDirectory("tapal-w49-mig-");
        try
        {
            var dbPath = Path.Combine(root, "tapal.db");
            var blobsDir = Path.Combine(root, "blobs");
            var options = new TapalStoreOptions(dbPath, blobsDir, EncryptAtRest: false, EnableFullTextSearch: true);
            var store = new SqliteLocalMailStore(options);
            await store.InitializeAsync(CancellationToken.None);
            Assert.True(store.IsFilesSearchIndexTrustedAtStartup);

            var appliedIds = new List<string>();
            await using (var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString()))
            {
                await conn.OpenAsync();
                await using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText = "SELECT id FROM schema_migrations ORDER BY id COLLATE BINARY;";
                    await using var reader = await cmd.ExecuteReaderAsync();
                    while (await reader.ReadAsync())
                    {
                        appliedIds.Add(reader.GetString(0));
                    }
                }

                var expectedSorted = SqliteSchema.Migrations.Select(m => m.Id).OrderBy(id => id, StringComparer.Ordinal).ToArray();
                Assert.Equal(expectedSorted, appliedIds);

                var tables = new HashSet<string>(StringComparer.Ordinal);
                await using (var tableCmd = conn.CreateCommand())
                {
                    tableCmd.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table';";
                    await using var tableReader = await tableCmd.ExecuteReaderAsync();
                    while (await tableReader.ReadAsync())
                    {
                        tables.Add(tableReader.GetString(0));
                    }
                }

                Assert.Contains("graph_contact_link_claims", tables);
                Assert.Contains("restore_import_items_v10", tables);
                Assert.Contains("restore_import_quarantine_items_v10", tables);
                Assert.Contains("restore_import_item_observations_v10", tables);
                Assert.Contains("restore_import_typed_identity_maps_v10", tables);
                Assert.Contains("files_search_documents", tables);
                Assert.Contains("files_search_fts", tables);
            }

            // Live 0114 Graph contact claim immutability/rebind/CAS triggers and post-VACUUM reopen.
            const string graphAccountId = "acct-w49-graph";
            var incarnation = Guid.NewGuid().ToString("N");
            await store.UpsertAccountAsync(
                new MailAccount(graphAccountId, "Graph W49", "graph-w49@example.test", MailProviderKind.MicrosoftGraph, true)
                {
                    AccountIncarnationId = incarnation
                },
                CancellationToken.None);
            var contactId = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("w49-graph-contact")));
            await store.UpsertContactsAsync(
                [new Contact(contactId, "W49 Graph", ["graph@w49.example"], IsFavorite: false, SourceAccountId: graphAccountId)],
                CancellationToken.None);

            var claim1 = Guid.NewGuid().ToString("N");
            await using (var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString()))
            {
                await conn.OpenAsync();
                await using (var insert = conn.CreateCommand())
                {
                    insert.CommandText = """
                        INSERT INTO graph_contact_link_claims (
                            account_id, account_incarnation_id, tenant_id, user_object_id,
                            folder_kind, folder_id, provider_contact_id, contact_id,
                            reported_parent_folder_id, claim_instance_id)
                        VALUES ($acct, $inc, $tenant, $uid, 'default', '', 'prov-w49-1', $cid, NULL, $claim);
                        """;
                    insert.Parameters.AddWithValue("$acct", graphAccountId);
                    insert.Parameters.AddWithValue("$inc", incarnation);
                    insert.Parameters.AddWithValue("$tenant", Guid.NewGuid().ToString("D"));
                    insert.Parameters.AddWithValue("$uid", Guid.NewGuid().ToString("D"));
                    insert.Parameters.AddWithValue("$cid", contactId);
                    insert.Parameters.AddWithValue("$claim", claim1);
                    await insert.ExecuteNonQueryAsync();
                }

                await using (var mutateClaim = conn.CreateCommand())
                {
                    mutateClaim.CommandText = "UPDATE graph_contact_link_claims SET claim_instance_id = $next WHERE contact_id = $cid COLLATE BINARY;";
                    mutateClaim.Parameters.AddWithValue("$next", Guid.NewGuid().ToString("N"));
                    mutateClaim.Parameters.AddWithValue("$cid", contactId);
                    await Assert.ThrowsAsync<SqliteException>(() => mutateClaim.ExecuteNonQueryAsync());
                }

                await using (var rebindContact = conn.CreateCommand())
                {
                    rebindContact.CommandText = "UPDATE contacts SET external_uid = 'tampered-rebind' WHERE id = $cid COLLATE BINARY;";
                    rebindContact.Parameters.AddWithValue("$cid", contactId);
                    await Assert.ThrowsAsync<SqliteException>(() => rebindContact.ExecuteNonQueryAsync());
                }
            }

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                store.DeleteContactsAsync([contactId], CancellationToken.None));

            var loaded1 = Assert.Single((await store.ListContactsAsync(
                new ContactQuery("W49 Graph", 10), new PageRequest(0, 10), CancellationToken.None)).Items);
            Assert.Equal(ContactFavoriteUpdateDisposition.Applied,
                await store.SetContactFavoriteIfCurrentAsync(loaded1, isFavorite: true, CancellationToken.None));

            await using (var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString()))
            {
                await conn.OpenAsync();
                await using var retire = conn.CreateCommand();
                retire.CommandText = "DELETE FROM graph_contact_link_claims WHERE contact_id = $cid COLLATE BINARY;";
                retire.Parameters.AddWithValue("$cid", contactId);
                await retire.ExecuteNonQueryAsync();
            }

            await store.DeleteContactsAsync([contactId], CancellationToken.None);
            await store.UpsertContactsAsync(
                [new Contact(contactId, "W49 Graph", ["graph@w49.example"], IsFavorite: false, SourceAccountId: graphAccountId)],
                CancellationToken.None);

            await using (var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString()))
            {
                await conn.OpenAsync();
                await using (var insert = conn.CreateCommand())
                {
                    insert.CommandText = """
                        INSERT INTO graph_contact_link_claims (
                            account_id, account_incarnation_id, tenant_id, user_object_id,
                            folder_kind, folder_id, provider_contact_id, contact_id,
                            reported_parent_folder_id, claim_instance_id)
                        VALUES ($acct, $inc, $tenant, $uid, 'default', '', 'prov-w49-1', $cid, NULL, $claim);
                        """;
                    insert.Parameters.AddWithValue("$acct", graphAccountId);
                    insert.Parameters.AddWithValue("$inc", incarnation);
                    insert.Parameters.AddWithValue("$tenant", Guid.NewGuid().ToString("D"));
                    insert.Parameters.AddWithValue("$uid", Guid.NewGuid().ToString("D"));
                    insert.Parameters.AddWithValue("$cid", contactId);
                    insert.Parameters.AddWithValue("$claim", Guid.NewGuid().ToString("N"));
                    await insert.ExecuteNonQueryAsync();
                }

                await using var vac = conn.CreateCommand();
                vac.CommandText = "VACUUM;";
                await vac.ExecuteNonQueryAsync();
            }

            Assert.Equal(ContactFavoriteUpdateDisposition.Stale,
                await store.SetContactFavoriteIfCurrentAsync(loaded1, isFavorite: true, CancellationToken.None));

            var reopened = new SqliteLocalMailStore(options);
            await reopened.InitializeAsync(CancellationToken.None);
            Assert.True(reopened.IsFilesSearchIndexTrustedAtStartup);

            var loaded2 = Assert.Single((await reopened.ListContactsAsync(
                new ContactQuery("W49 Graph", 10), new PageRequest(0, 10), CancellationToken.None)).Items);
            Assert.Equal(ContactFavoriteUpdateDisposition.Applied,
                await reopened.SetContactFavoriteIfCurrentAsync(loaded2, isFavorite: true, CancellationToken.None));

            // Fail-closed tamper check 1: future migration in schema_migrations preserves original bytes untouched.
            var futureDbPath = Path.Combine(root, "future-downgrade.db");
            await using (var futureConn = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = futureDbPath,
                Pooling = false,
                Mode = SqliteOpenMode.ReadWriteCreate
            }.ToString()))
            {
                await futureConn.OpenAsync();
                await using var cmd = futureConn.CreateCommand();
                cmd.CommandText = """
                    CREATE TABLE schema_migrations(id TEXT PRIMARY KEY NOT NULL, applied_at_utc TEXT NOT NULL);
                    INSERT INTO schema_migrations VALUES('0123_future_post_upgrade_schema', '2026-12-23T00:00:00Z');
                    """;
                await cmd.ExecuteNonQueryAsync();
            }

            var futureShaBefore = SHA256.HashData(await File.ReadAllBytesAsync(futureDbPath));
            var futureStore = new SqliteLocalMailStore(new TapalStoreOptions(futureDbPath, Path.Combine(root, "blobs-future"), false, true));
            var futureFailure = await Assert.ThrowsAsync<LocalStoreFailureException>(() => futureStore.InitializeAsync(CancellationToken.None));
            Assert.Equal(LocalStoreFailureKind.Unavailable, futureFailure.Kind);
            Assert.Equal(futureShaBefore, SHA256.HashData(await File.ReadAllBytesAsync(futureDbPath)));

            // Fail-closed tamper check 2: dropping 0110 trigger revokes startup trust fail-closed.
            await using (var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString()))
            {
                await conn.OpenAsync();
                await using var drop = conn.CreateCommand();
                drop.CommandText = "DROP TRIGGER files_search_documents_update;";
                await drop.ExecuteNonQueryAsync();
            }

            var tamperedStore = new SqliteLocalMailStore(options);
            await Assert.ThrowsAsync<InvalidDataException>(() => tamperedStore.InitializeAsync(CancellationToken.None));
            Assert.False(tamperedStore.IsFilesSearchIndexTrustedAtStartup);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            DeleteDirectorySafe(root);
        }
    }

    [Fact]
    public async Task L1270_L1268_search_attachment_window_cohort_incarnation_offset_empty_and_mutation_invalidation()
    {
        var root = CreateWorkDirectory("tapal-w49-cohort-");
        try
        {
            var dbPath = Path.Combine(root, "tapal.db");
            var blobsDir = Path.Combine(root, "blobs");
            var options = new TapalStoreOptions(dbPath, blobsDir, EncryptAtRest: false, EnableFullTextSearch: true);
            var store = new SqliteLocalMailStore(options);

            var incA = Guid.NewGuid().ToString("N");
            var incB = Guid.NewGuid().ToString("N");

            await store.UpsertAccountAsync(
                new MailAccount("acct-alpha", "Alpha Mail", "alpha@example.test", MailProviderKind.ImapSmtp, true)
                {
                    AccountIncarnationId = incA
                },
                CancellationToken.None);
            await store.UpsertAccountAsync(
                new MailAccount("acct-beta", "Beta Mail", "beta@example.test", MailProviderKind.ImapSmtp, true)
                {
                    AccountIncarnationId = incB
                },
                CancellationToken.None);
            await store.UpsertFoldersAsync(
                [
                    new MailFolder("folder-alpha-inbox", "acct-alpha", "Inbox", WellKnownFolder.Inbox, "INBOX", 3, 0),
                    new MailFolder("folder-beta-inbox", "acct-beta", "Inbox", WellKnownFolder.Inbox, "INBOX", 2, 0)
                ],
                CancellationToken.None);

            for (var i = 0; i < 3; i++)
            {
                await SeedAttachmentAsync(store, $"msg-a-{i}", "acct-alpha", "folder-alpha-inbox",
                    $"w49-alpha-brief-{i}.pdf", "application/pdf", new DateTimeOffset(2026, 7, 1 + i, 8, 0, 0, TimeSpan.Zero));
            }
            for (var i = 0; i < 2; i++)
            {
                await SeedAttachmentAsync(store, $"msg-b-{i}", "acct-beta", "folder-beta-inbox",
                    $"w49-beta-report-{i}.txt", "text/plain", new DateTimeOffset(2026, 7, 10 + i, 8, 0, 0, TimeSpan.Zero));
            }

            await store.InitializeAsync(CancellationToken.None);
            Assert.True(store.IsFilesSearchIndexTrustedAtStartup);
            IAttachmentMemoryWindowService window = store;

            // Multi-page cohort traversal with exact receipt preservation across pages 0, 1, 2 (terminal).
            var allQuery = new AttachmentMemoryQuery(string.Empty, []);
            var page0 = await window.SearchAttachmentWindowAsync(allQuery, new PageRequest(0, 2), expectedWindow: null, CancellationToken.None);
            var page1 = await window.SearchAttachmentWindowAsync(allQuery, new PageRequest(2, 2), page0.Receipt, CancellationToken.None);
            var page2 = await window.SearchAttachmentWindowAsync(allQuery, new PageRequest(4, 2), page0.Receipt, CancellationToken.None);

            Assert.Equal(5, page0.Page.Total);
            Assert.Equal(2, page0.Page.Items.Count);
            Assert.True(page0.Page.HasMore);
            Assert.Equal(2, page1.Page.Items.Count);
            Assert.True(page1.Page.HasMore);
            Assert.Single(page2.Page.Items);
            Assert.False(page2.Page.HasMore);
            Assert.Equal(page0.Receipt, page1.Receipt);
            Assert.Equal(page0.Receipt, page2.Receipt);

            var allIds = page0.Page.Items.Concat(page1.Page.Items).Concat(page2.Page.Items)
                .Select(i => i.Attachment.Id)
                .ToArray();
            Assert.Equal(5, allIds.Distinct(StringComparer.Ordinal).Count());

            // Offset at/beyond total fails closed rather than returning fake empty page.
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                window.SearchAttachmentWindowAsync(allQuery, new PageRequest(5, 2), page0.Receipt, CancellationToken.None));

            // Changed query fingerprint against prior cohort receipt fails closed.
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                window.SearchAttachmentWindowAsync(new AttachmentMemoryQuery("w49-alpha", []), new PageRequest(0, 2), page0.Receipt, CancellationToken.None));

            // Account-incarnation scope isolates acct-alpha vs mismatched incarnation.
            var scopedAlpha = new AttachmentMemoryQuery(string.Empty, ["acct-alpha"]) { ScopedAccountIncarnationId = incA };
            var alphaPage = await window.SearchAttachmentWindowAsync(scopedAlpha, new PageRequest(0, 10), expectedWindow: null, CancellationToken.None);
            Assert.Equal(3, alphaPage.Page.Total);
            Assert.All(alphaPage.Page.Items, item => Assert.Equal("acct-alpha", item.AccountId));

            var wrongIncarnation = new AttachmentMemoryQuery(string.Empty, ["acct-alpha"]) { ScopedAccountIncarnationId = incB };
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                window.SearchAttachmentWindowAsync(wrongIncarnation, new PageRequest(0, 10), expectedWindow: null, CancellationToken.None));

            // Proven true empty terminal result at offset 0.
            var emptyPage = await window.SearchAttachmentWindowAsync(
                new AttachmentMemoryQuery("nonexistent-w49-cohort-token", []),
                new PageRequest(0, 10),
                expectedWindow: null,
                CancellationToken.None);
            Assert.Empty(emptyPage.Page.Items);
            Assert.Equal(0, emptyPage.Page.Total);
            Assert.False(emptyPage.Page.HasMore);

            // Mid-paging SQLite write invalidates old cohort receipt; VACUUM + reopen preserves index trust and fresh cohort parity.
            await SeedAttachmentAsync(store, "msg-a-late", "acct-alpha", "folder-alpha-inbox",
                "w49-alpha-brief-late.pdf", "application/pdf", new DateTimeOffset(2026, 7, 20, 8, 0, 0, TimeSpan.Zero));

            await Assert.ThrowsAsync<InvalidDataException>(() =>
                window.SearchAttachmentWindowAsync(allQuery, new PageRequest(2, 2), page0.Receipt, CancellationToken.None));

            await using (var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString()))
            {
                await conn.OpenAsync();
                await using var vac = conn.CreateCommand();
                vac.CommandText = "VACUUM;";
                await vac.ExecuteNonQueryAsync();
            }

            var reopened = new SqliteLocalMailStore(options);
            await reopened.InitializeAsync(CancellationToken.None);
            Assert.True(reopened.IsFilesSearchIndexTrustedAtStartup);

            var fresh0 = await ((IAttachmentMemoryWindowService)reopened).SearchAttachmentWindowAsync(
                allQuery, new PageRequest(0, 10), expectedWindow: null, CancellationToken.None);
            Assert.NotEqual(page0.Receipt.CohortToken, fresh0.Receipt.CohortToken);
            Assert.Equal(6, fresh0.Page.Total);
            Assert.False(fresh0.Page.HasMore);

            var textFilter = new AttachmentMemoryQuery("alpha", []);
            var windowText = await ((IAttachmentMemoryWindowService)reopened).SearchAttachmentWindowAsync(
                textFilter, new PageRequest(0, 10), expectedWindow: null, CancellationToken.None);
            var ftsText = await reopened.SearchAttachmentsAsync(textFilter, new PageRequest(0, 10), CancellationToken.None);
            Assert.Equal(4, windowText.Page.Total);
            Assert.Equal(
                windowText.Page.Items.Select(x => x.Attachment.Id).OrderBy(x => x, StringComparer.Ordinal).ToArray(),
                ftsText.Items.Select(x => x.Attachment.Id).OrderBy(x => x, StringComparer.Ordinal).ToArray());
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            DeleteDirectorySafe(root);
        }
    }

    private static async Task SeedAttachmentAsync(
        SqliteLocalMailStore store,
        string messageId,
        string accountId,
        string folderId,
        string fileName,
        string contentType,
        DateTimeOffset receivedAt)
    {
        var summary = new MailMessageSummary(
            messageId,
            accountId,
            folderId,
            "sender@example.test",
            ["reader@example.test"],
            [],
            $"Subject {fileName}",
            $"Body {fileName}",
            receivedAt,
            IsRead: true,
            IsFlagged: false,
            HasAttachments: true,
            ThreadId: $"thread-{messageId}",
            ProviderMessageId: $"pid-{messageId}");
        var message = new MailMessage(summary, $"Body {fileName}", $"<p>{fileName}</p>", [], [], false);
        await store.UpsertMessageAsync(message, null, CancellationToken.None);
        await using var payload = new MemoryStream(Encoding.UTF8.GetBytes($"payload:{fileName}"));
        await store.SaveAttachmentAsync(messageId, fileName, contentType, payload, CancellationToken.None);
    }

    private static string CreateWorkDirectory(string prefix)
    {
        var dir = Path.Combine(Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void DeleteDirectorySafe(string root)
    {
        try
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
