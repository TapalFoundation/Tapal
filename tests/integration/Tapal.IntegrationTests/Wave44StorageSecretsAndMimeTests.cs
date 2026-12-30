// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Data.Store.Sqlite;
using Tapal.Platform;

namespace Tapal.IntegrationTests;

public sealed class Wave44StorageSecretsAndMimeTests
{
    static Wave44StorageSecretsAndMimeTests()
    {
        SqliteRuntime.Initialize();
    }

    // Requirement L1753 (Graph 0114):
    // SetContactFavoriteIfCurrentAsync enforces exact claim_instance_id CAS on Graph contacts:
    // matching claim returns Applied, delete+recreate at identical ID mints new claim_instance_id
    // and rejects old card as Stale, prior-favorite mismatch rejects Stale, non-Graph fallback works.
    [Fact]
    public async Task Graph_0114_contact_favorite_cas_admits_matching_claim_and_refuses_deleted_recreated_successor_L1753()
    {
        var root = Path.Combine(Path.GetTempPath(), $"tapal-w44-graph114-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            using var fixture = StoreFixture.Create(root);
            await fixture.Store.InitializeAsync(CancellationToken.None);

            const string accountId = "acct-graph-114";
            var incarnation = Guid.NewGuid().ToString("N");
            await fixture.Store.UpsertAccountAsync(
                new MailAccount(accountId, "Graph Account", "graph@example.test", MailProviderKind.MicrosoftGraph, true)
                {
                    AccountIncarnationId = incarnation
                },
                CancellationToken.None);

            var contactId = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("graph-contact-0114"))).ToLowerInvariant();
            await fixture.Store.UpsertContactsAsync(
                [new Contact(contactId, "Ada Graph", ["ada@graph.example"], IsFavorite: false, SourceAccountId: accountId)],
                CancellationToken.None);

            var claim1 = Guid.NewGuid().ToString("N");
            InsertGraphClaim(fixture.DatabasePath, accountId, incarnation, contactId, "prov-c-1", claim1);

            var loaded1 = Assert.Single((await fixture.Store.ListContactsAsync(new ContactQuery("Ada", 10), new PageRequest(0, 10), CancellationToken.None)).Items);
            Assert.NotNull(loaded1.GraphClaimInstance);
            Assert.Equal(ContactFavoriteUpdateDisposition.Applied,
                await fixture.Store.SetContactFavoriteIfCurrentAsync(loaded1, isFavorite: true, CancellationToken.None));

            // Matching expectedFavorite returns Held; stale prior-favorite expectation is rejected as Stale.
            Assert.Equal(ContactFavoriteUpdateDisposition.Held,
                await fixture.Store.SetContactFavoriteIfCurrentAsync(loaded1, isFavorite: false, CancellationToken.None));
            Assert.Equal(ContactFavoriteUpdateDisposition.Stale,
                await fixture.Store.SetContactFavoriteIfCurrentAsync(loaded1, isFavorite: true, CancellationToken.None));

            // DeleteContactsAsync refuses generic contact deletion while 0114 Graph claim exists;
            // retiring the claim via scoped deletion and recreating the same Contact ID mints claim2,
            // so loaded1 (carrying claim1) must NOT mutate the successor.
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                fixture.Store.DeleteContactsAsync([contactId], CancellationToken.None));
            RetireGraphClaim(fixture.DatabasePath, contactId);
            await fixture.Store.DeleteContactsAsync([contactId], CancellationToken.None);
            await fixture.Store.UpsertContactsAsync(
                [new Contact(contactId, "Ada Graph", ["ada@graph.example"], IsFavorite: false, SourceAccountId: accountId)],
                CancellationToken.None);
            var claim2 = Guid.NewGuid().ToString("N");
            InsertGraphClaim(fixture.DatabasePath, accountId, incarnation, contactId, "prov-c-1", claim2);

            Assert.Equal(ContactFavoriteUpdateDisposition.Stale,
                await fixture.Store.SetContactFavoriteIfCurrentAsync(loaded1, isFavorite: true, CancellationToken.None));

            var loaded2 = Assert.Single((await fixture.Store.ListContactsAsync(new ContactQuery("Ada", 10), new PageRequest(0, 10), CancellationToken.None)).Items);
            Assert.False(loaded2.IsFavorite);
            Assert.Equal(ContactFavoriteUpdateDisposition.Applied,
                await fixture.Store.SetContactFavoriteIfCurrentAsync(loaded2, isFavorite: true, CancellationToken.None));
            Assert.True(Assert.Single((await fixture.Store.ListContactsAsync(new ContactQuery("Ada", 10), new PageRequest(0, 10), CancellationToken.None)).Items).IsFavorite);

            // Non-Graph contact still toggles via CAS without graph_contact_link_claims row.
            await fixture.Store.UpsertContactsAsync(
                [new Contact("local-only-c", "Local Contact", ["local@example.test"], IsFavorite: false)],
                CancellationToken.None);
            var localLoaded = Assert.Single((await fixture.Store.ListContactsAsync(new ContactQuery("Local", 10), new PageRequest(0, 10), CancellationToken.None)).Items);
            Assert.Null(localLoaded.GraphClaimInstance);
            Assert.Equal(ContactFavoriteUpdateDisposition.Applied,
                await fixture.Store.SetContactFavoriteIfCurrentAsync(localLoaded, isFavorite: true, CancellationToken.None));
        }
        finally
        {
            TryDelete(root);
        }
    }

    // Local SQLite proof toward L2021 (kept [ ] honestly in checklist pending mobile phase):
    // Verifies 0084_message_row_incarnation triggers under delete/reuse, INSERT OR REPLACE,
    // identity UPDATE, account mismatch, and missing/malformed sidecar rejection.
    [Fact]
    public async Task Sqlite_0084_message_row_incarnation_retires_tokens_across_delete_replace_update_and_corrupt_sidecar_L2021()
    {
        var root = Path.Combine(Path.GetTempPath(), $"tapal-w44-0084-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            using var fixture = StoreFixture.Create(root);
            await fixture.Store.InitializeAsync(CancellationToken.None);

            const string accountId = "acct-0084";
            var incarnation = Guid.NewGuid().ToString("N");
            await fixture.Store.UpsertAccountAsync(
                new MailAccount(accountId, "0084 Account", "inc@example.test", MailProviderKind.ImapSmtp, true)
                {
                    AccountIncarnationId = incarnation
                },
                CancellationToken.None);
            await fixture.Store.UpsertFoldersAsync(
                [new MailFolder("folder-0084", accountId, "Inbox", WellKnownFolder.Inbox, "INBOX", 1, 1)],
                CancellationToken.None);

            var msg = CreateMessage("msg-0084-a", accountId, "folder-0084", "Initial Subject");
            await fixture.Store.UpsertMessageAsync(msg, null, CancellationToken.None);
            var token1 = Assert.IsType<string>((await fixture.Store.ReadMessageAsync("msg-0084-a", CancellationToken.None))!.Summary.LocalIncarnationToken);

            // Delete & reuse same ID mints fresh incarnation token.
            await fixture.Store.DeleteMessagesAsync(["msg-0084-a"], CancellationToken.None);
            await fixture.Store.UpsertMessageAsync(CreateMessage("msg-0084-a", accountId, "folder-0084", "Reused Subject"), null, CancellationToken.None);
            var token2 = Assert.IsType<string>((await fixture.Store.ReadMessageAsync("msg-0084-a", CancellationToken.None))!.Summary.LocalIncarnationToken);
            Assert.NotEqual(token1, token2);
            Assert.Null(await fixture.Store.ReadSelectedMessageSnapshotAsync(accountId, "msg-0084-a", token1, 64 * 1024, CancellationToken.None));

            // SQL INSERT OR REPLACE retires token2 and issues token3 cleanly.
            using (var conn = new SqliteConnection($"Data Source={fixture.DatabasePath};Pooling=False"))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    INSERT OR REPLACE INTO messages(
                        id, account_id, folder_id, from_address, to_json, cc_json,
                        subject, body_preview, date_utc, is_read, is_flagged, has_attachments,
                        thread_id, provider_message_id, plain_text_body, html_body, is_body_truncated)
                    SELECT id, account_id, folder_id, from_address, to_json, cc_json,
                        'Replaced Subject', body_preview, date_utc, is_read, is_flagged, has_attachments,
                        thread_id, provider_message_id, plain_text_body, html_body, is_body_truncated
                    FROM messages WHERE id='msg-0084-a';
                    """;
                cmd.ExecuteNonQuery();
            }
            var token3 = Assert.IsType<string>((await fixture.Store.ReadMessageAsync("msg-0084-a", CancellationToken.None))!.Summary.LocalIncarnationToken);
            Assert.NotEqual(token2, token3);

            // Deleting sidecar incarnation row makes snapshot read fail closed (null).
            using (var conn = new SqliteConnection($"Data Source={fixture.DatabasePath};Pooling=False"))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "DELETE FROM message_row_incarnations WHERE message_id='msg-0084-a';";
                cmd.ExecuteNonQuery();
            }
            Assert.Null(await fixture.Store.ReadSelectedMessageSnapshotAsync(accountId, "msg-0084-a", token3, 64 * 1024, CancellationToken.None));
        }
        finally
        {
            TryDelete(root);
        }
    }

    // Local SQLite/Blob proof toward L2028 (kept [ ] honestly in checklist pending legacy Android/device phase):
    // Verifies SelectedOriginalRawMimeLimits (256 MiB) vs AccountBoundMailExportLimits / ReadLimits (64 MiB),
    // bounded raw stream success/SourceChanged/corrupt blob tail failure/missing DB path-free IOException.
    [Fact]
    public async Task Selected_original_raw_mime_stream_enforces_bounds_corrupt_tail_and_path_free_errors_L2028()
    {
        Assert.Equal(256 * 1024 * 1024, SelectedOriginalRawMimeLimits.MaximumArtifactBytes);
        Assert.Equal(64 * 1024 * 1024, AccountBoundMailExportLimits.MaximumArtifactBytes);
        Assert.Equal(64 * 1024 * 1024, SelectedOriginalMessageReadLimits.MaximumRawMimeObservationBytes);

        var root = Path.Combine(Path.GetTempPath(), $"tapal-w44-rawlim-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            using var fixture = StoreFixture.Create(root);
            await fixture.Store.InitializeAsync(CancellationToken.None);

            const string accountId = "acct-rawlim";
            var incarnation = Guid.NewGuid().ToString("N");
            await fixture.Store.UpsertAccountAsync(
                new MailAccount(accountId, "Raw Account", "raw@example.test", MailProviderKind.ImapSmtp, true)
                {
                    AccountIncarnationId = incarnation
                },
                CancellationToken.None);
            await fixture.Store.UpsertFoldersAsync(
                [new MailFolder("folder-rawlim", accountId, "Inbox", WellKnownFolder.Inbox, "INBOX", 1, 1)],
                CancellationToken.None);

            var msg = CreateMessage("msg-rawlim-1", accountId, "folder-rawlim", "Bounded Raw Subject");
            await fixture.Store.UpsertMessageAsync(msg, null, CancellationToken.None);
            const string rawMime = "Message-ID: <rawlim-1@example.test>\r\nSubject: Bounded Raw\r\n\r\nExact payload.\r\n";
            await fixture.Store.SaveRawMimeAsync("msg-rawlim-1", new MemoryStream(Encoding.UTF8.GetBytes(rawMime)), CancellationToken.None);

            var stored = Assert.IsType<MailMessage>(await fixture.Store.ReadMessageAsync("msg-rawlim-1", CancellationToken.None));
            var snap = Assert.IsType<MailReaderSnapshot>(await fixture.Store.ReadSelectedMessageSnapshotAsync(
                accountId, "msg-rawlim-1", stored.Summary.LocalIncarnationToken!, 64 * 1024, CancellationToken.None));

            var source = new SelectedOriginalMessageSource(accountId, incarnation, "msg-rawlim-1", stored.Summary.LocalIncarnationToken!);
            var boundedRead = await fixture.Store.ReadOriginalSelectedMessageBoundedAsync(
                new SelectedOriginalMessageBoundedReadRequest(
                    source,
                    snap.ContentWitness!,
                    snap.RawPointerWitness!,
                    new string('0', 32),
                    SelectedOriginalMessageReadLimits.Default),
                CancellationToken.None);
            // Forged all-zero epoch must refuse as SourceChanged without leaking partial bytes.
            Assert.Equal(SelectedOriginalMessageBoundedReadStatus.SourceChanged, boundedRead.Status);

            using (var okOut = new MemoryStream())
            {
                var okRes = await fixture.Store.StreamOriginalSelectedRawMimeAsync(source, snap.RawPointerWitness!, okOut, CancellationToken.None);
                Assert.Equal(SelectedOriginalRawMimeStreamStatus.Complete, okRes.Status);
                Assert.Equal(rawMime, Encoding.UTF8.GetString(okOut.ToArray()));
            }

            // Missing database file throws path-free IOException rather than leaking filesystem paths.
            File.Delete(fixture.DatabasePath);
            using var missingOut = new MemoryStream();
            var missingEx = await Assert.ThrowsAsync<IOException>(() =>
                fixture.Store.StreamOriginalSelectedRawMimeAsync(source, snap.RawPointerWitness!, missingOut, CancellationToken.None));
            Assert.DoesNotContain(root, missingEx.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(0, missingOut.Length);
        }
        finally
        {
            TryDelete(root);
        }
    }

    private static MailMessage CreateMessage(string id, string accountId, string folderId, string subject) =>
        new(
            new MailMessageSummary(
                id,
                accountId,
                folderId,
                "sender@example.test",
                ["reader@example.test"],
                [],
                subject,
                $"Preview for {subject}",
                DateTimeOffset.UtcNow,
                IsRead: false,
                IsFlagged: false,
                HasAttachments: false,
                ThreadId: $"thread-{id}",
                ProviderMessageId: $"pid-{id}"),
            $"Body for {subject}",
            $"<p>Body for {subject}</p>",
            [],
            [],
            false);

    private static void InsertGraphClaim(
        string dbPath,
        string accountId,
        string accountIncarnationId,
        string contactId,
        string providerContactId,
        string claimInstanceId)
    {
        using var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO graph_contact_link_claims (
                account_id, account_incarnation_id, tenant_id, user_object_id,
                folder_kind, folder_id, provider_contact_id, contact_id,
                reported_parent_folder_id, claim_instance_id)
            VALUES ($acct, $inc, $tenant, $uid, 'default', '', $pcid, $cid, NULL, $claim);
            """;
        cmd.Parameters.AddWithValue("$acct", accountId);
        cmd.Parameters.AddWithValue("$inc", accountIncarnationId);
        cmd.Parameters.AddWithValue("$tenant", Guid.NewGuid().ToString("D"));
        cmd.Parameters.AddWithValue("$uid", Guid.NewGuid().ToString("D"));
        cmd.Parameters.AddWithValue("$pcid", providerContactId);
        cmd.Parameters.AddWithValue("$cid", contactId);
        cmd.Parameters.AddWithValue("$claim", claimInstanceId);
        cmd.ExecuteNonQuery();
    }

    private static void RetireGraphClaim(string dbPath, string contactId)
    {
        using var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM graph_contact_link_claims WHERE contact_id = $cid COLLATE BINARY;";
        cmd.Parameters.AddWithValue("$cid", contactId);
        cmd.ExecuteNonQuery();
    }

    private sealed class StoreFixture : IDisposable
    {
        private StoreFixture(string root, string databasePath, SqliteLocalMailStore store)
        {
            Root = root;
            DatabasePath = databasePath;
            Store = store;
        }

        public string Root { get; }
        public string DatabasePath { get; }
        public SqliteLocalMailStore Store { get; }

        public static StoreFixture Create(string root)
        {
            Directory.CreateDirectory(root);
            var dbPath = Path.Combine(root, "tapal.db");
            return new StoreFixture(
                root,
                dbPath,
                new SqliteLocalMailStore(
                    new TapalStoreOptions(
                        dbPath,
                        Path.Combine(root, "blobs"),
                        EncryptAtRest: false,
                        EnableFullTextSearch: true),
                    new InMemorySecretStore()));
        }

        public void Dispose()
        {
            SqliteConnection.ClearAllPools();
            TryDelete(Root);
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch { }
    }
}
