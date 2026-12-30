// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Tapal.App.Services;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Data.Store.Sqlite;

namespace Tapal.IntegrationTests;

public sealed class Wave51Schema123UpgradeAndCustodyIntegrationTests
{
    static Wave51Schema123UpgradeAndCustodyIntegrationTests()
    {
        SqliteRuntime.Initialize();
    }

    [Fact]
    public async Task Fresh_init_and_122_to_123_upgrade_preserve_fetch_tickets_rebuild_without_rowid_and_pass_registry_parity()
    {
        Assert.Equal(123, SqliteSchema.CurrentVersion);
        Assert.Equal(123, SqliteSchema.Migrations.Count);
        Assert.Equal(SqliteSchema.StopRetentionAndVcardOriginMigrationId, SqliteSchema.Migrations[^1].Id);

        var registry = new TapalSchemaCompatibilityRegistryService();
        var catalogEntries = SqliteSchema.Migrations.Select((m, idx) => (idx + 1, m.Id)).ToList();
        var catResult = registry.ValidateSqliteMigrationCatalogContiguity(catalogEntries);
        Assert.True(catResult.IsValid, catResult.FailureReason);
        Assert.Equal(123, catResult.CatalogCount);

        var root = CreateScratchDirectory("w51-mig-");
        try
        {
            // Part A: Fresh Schema 123 initialization.
            var freshDb = Path.Combine(root, "fresh.db");
            var freshStore = new SqliteLocalMailStore(new TapalStoreOptions(
                freshDb, Path.Combine(root, "fresh-blobs"), EncryptAtRest: false, EnableFullTextSearch: true));
            await freshStore.InitializeAsync(CancellationToken.None);

            await using (var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = freshDb, Pooling = false }.ToString()))
            {
                await conn.OpenAsync();
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT sql FROM sqlite_master WHERE type = 'table' AND name = 'provider_content_fetch_tickets';";
                var fetchSql = Assert.IsType<string>(await cmd.ExecuteScalarAsync());
                Assert.Contains("WITHOUT ROWID", fetchSql, StringComparison.OrdinalIgnoreCase);

                cmd.CommandText = """
                    SELECT COUNT(*) FROM sqlite_master
                    WHERE (type = 'table' AND name IN (
                        'local_import_vcard_origin_witnesses',
                        'provider_content_stop_removal_admissions',
                        'provider_content_stop_removal_tombstones'))
                       OR (type = 'index' AND name = 'ix_provider_stop_removal_tombstones_account');
                    """;
                Assert.Equal(4L, Convert.ToInt64(await cmd.ExecuteScalarAsync()));
            }

            // Part B: Transactional 122 -> 123 upgrade with historical IMAP + POP3 fetch tickets.
            var upgDb = Path.Combine(root, "upgrade122.db");
            var imapIncarnation = Guid.NewGuid().ToString("N");
            var imapToken = "11112222333344445555666677778888";
            var popToken = "88887777666655554444333322221111";
            var popScopeToken = "abcdefabcdefabcdefabcdefabcdef01";
            var popMessageId = "pop-uidl-v1-" + new string('9', 64);

            await using (var seed = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = upgDb,
                Pooling = false,
                Mode = SqliteOpenMode.ReadWriteCreate
            }.ToString()))
            {
                await seed.OpenAsync();
                await using (var fk = seed.CreateCommand())
                {
                    fk.CommandText = "PRAGMA foreign_keys = ON;";
                    await fk.ExecuteNonQueryAsync();
                }

                await using (var createMig = seed.CreateCommand())
                {
                    createMig.CommandText = "CREATE TABLE IF NOT EXISTS schema_migrations (id TEXT PRIMARY KEY NOT NULL, applied_at_utc TEXT NOT NULL);";
                    await createMig.ExecuteNonQueryAsync();
                }

                foreach (var migration in SqliteSchema.Migrations.Take(122))
                {
                    await using var migCmd = seed.CreateCommand();
                    migCmd.CommandText = migration.Sql;
                    await migCmd.ExecuteNonQueryAsync();

                    await using var recCmd = seed.CreateCommand();
                    recCmd.CommandText = "INSERT INTO schema_migrations (id, applied_at_utc) VALUES ($id, $at);";
                    recCmd.Parameters.AddWithValue("$id", migration.Id);
                    recCmd.Parameters.AddWithValue("$at", "2026-12-20T00:00:00.0000000+00:00");
                    await recCmd.ExecuteNonQueryAsync();
                }

                await using var rowCmd = seed.CreateCommand();
                rowCmd.CommandText = """
                    INSERT INTO accounts(id, display_name, primary_address, provider_kind, is_enabled, account_incarnation_id)
                    VALUES
                        ('acct-upg-imap', 'IMAP Upgrade', 'imap@example.test', 'ImapSmtp', 1, $imapInc),
                        ('acct-upg-pop', 'POP Upgrade', 'pop@example.test', 'Pop3', 1, NULL);

                    INSERT INTO folders(id, account_id, name, kind, provider_path, total_count, unread_count)
                    VALUES
                        ('folder-upg-imap', 'acct-upg-imap', 'Inbox', 'Inbox', 'INBOX', 1, 0),
                        ('folder-upg-pop', 'acct-upg-pop', 'Inbox', 'Inbox', 'INBOX', 1, 0);

                    INSERT INTO threads(id, account_id, subject, last_message_at_utc, message_count)
                    VALUES
                        ('thread-upg-imap', 'acct-upg-imap', 'IMAP Upgrade Msg', '2026-12-20T00:00:00.0000000+00:00', 1);

                    INSERT INTO messages(id, account_id, folder_id, thread_id, from_address, to_json, cc_json,
                        subject, body_preview, date_utc, is_read, is_flagged, has_attachments, provider_message_id)
                    VALUES
                        ('msg-upg-imap', 'acct-upg-imap', 'folder-upg-imap', 'thread-upg-imap', 'sender@example.test',
                         '["imap@example.test"]', '[]', 'IMAP Upgrade Msg', 'Preview',
                         '2026-12-20T00:00:00.0000000+00:00', 0, 0, 0, 'uid-imap-1');

                    INSERT INTO messages(id, account_id, folder_id, thread_id, from_address, to_json, cc_json, bcc_json,
                        subject, body_preview, date_utc, is_read, is_flagged, has_attachments, provider_message_id,
                        is_body_truncated, has_known_date, content_projection_status, content_diagnostic_codes_json, content_publication_token)
                    VALUES
                        ($popMsgId, 'acct-upg-pop', 'folder-upg-pop', NULL, '', '[]', '[]', '[]',
                         '', '', '1970-01-01T00:00:00.0000000+00:00', 0, 0, 0, 'uidl-pop-1',
                         1, 0, 0, '[]', NULL);

                    INSERT INTO provider_message_locations(account_id, message_id, folder_provider_path, provider_message_id, uid_validity)
                    VALUES('acct-upg-imap', 'msg-upg-imap', 'INBOX', 'uid-imap-1', 1);

                    INSERT INTO pop3_maildrop_scopes(scope_token, account_id, account_lifecycle_version, predecessor_scope_token,
                        host, port, security, auth_kind, principal, enrolled_at_utc, state, retired_at_utc, retirement_reason)
                    VALUES($popScope, 'acct-upg-pop', 1, NULL, 'pop.example.test', 995, 1, 0,
                        'pop@example.test', '2026-12-20T00:00:00.0000000+00:00', 'Active', NULL, NULL);

                    UPDATE pop3_account_scope_anchors
                    SET latest_scope_token = $popScope
                    WHERE account_id = 'acct-upg-pop' AND lifecycle_version = 1;

                    INSERT INTO pop3_uidl_targets(message_id, account_id, scope_token, account_lifecycle_version,
                        uidl, initial_folder_id, reserved_at_utc, is_message_current)
                    VALUES($popMsgId, 'acct-upg-pop', $popScope, 1, 'uidl-pop-1', 'folder-upg-pop',
                        '2026-12-20T00:00:00.0000000+00:00', 1);

                    INSERT INTO provider_content_fetch_tickets(
                        token, account_id, message_id, folder_id, route, provider_message_id,
                        imap_mailbox_path, imap_uid_validity, created_at_utc, is_current, is_cancelled, account_incarnation_id)
                    VALUES
                        ($imapToken, 'acct-upg-imap', 'msg-upg-imap', 'folder-upg-imap', 'Imap', 'uid-imap-1',
                         'INBOX', 1, '2026-12-20T00:00:00.0000000+00:00', 1, 0, $imapInc),
                        ($popToken, 'acct-upg-pop', $popMsgId, 'folder-upg-pop', 'Pop3', 'uidl-pop-1',
                         NULL, NULL, '2026-12-20T00:00:01.0000000+00:00', 1, 0, NULL);
                    """;
                rowCmd.Parameters.AddWithValue("$imapInc", imapIncarnation);
                rowCmd.Parameters.AddWithValue("$popScope", popScopeToken);
                rowCmd.Parameters.AddWithValue("$popMsgId", popMessageId);
                rowCmd.Parameters.AddWithValue("$imapToken", imapToken);
                rowCmd.Parameters.AddWithValue("$popToken", popToken);
                await rowCmd.ExecuteNonQueryAsync();
            }

            var upgradedStore = new SqliteLocalMailStore(new TapalStoreOptions(
                upgDb, Path.Combine(root, "upg-blobs"), EncryptAtRest: false, EnableFullTextSearch: true));
            await upgradedStore.InitializeAsync(CancellationToken.None);

            await using (var check = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = upgDb, Pooling = false }.ToString()))
            {
                await check.OpenAsync();
                await using var cmd = check.CreateCommand();
                cmd.CommandText = "SELECT COUNT(*) FROM schema_migrations;";
                Assert.Equal(123L, Convert.ToInt64(await cmd.ExecuteScalarAsync()));

                cmd.CommandText = "SELECT id FROM schema_migrations ORDER BY rowid DESC LIMIT 1;";
                Assert.Equal(SqliteSchema.StopRetentionAndVcardOriginMigrationId, Assert.IsType<string>(await cmd.ExecuteScalarAsync()));

                cmd.CommandText = "PRAGMA quick_check;";
                Assert.Equal("ok", Assert.IsType<string>(await cmd.ExecuteScalarAsync()));

                cmd.CommandText = "SELECT COUNT(*) FROM pragma_foreign_key_check;";
                Assert.Equal(0L, Convert.ToInt64(await cmd.ExecuteScalarAsync()));

                cmd.CommandText = "SELECT sql FROM sqlite_master WHERE type = 'table' AND name = 'provider_content_fetch_tickets';";
                Assert.Contains("WITHOUT ROWID", Assert.IsType<string>(await cmd.ExecuteScalarAsync()), StringComparison.OrdinalIgnoreCase);

                cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE name = 'tapal_provider_content_fetch_tickets_snapshot123';";
                Assert.Equal(0L, Convert.ToInt64(await cmd.ExecuteScalarAsync()));

                cmd.CommandText = "SELECT COUNT(*) FROM provider_content_fetch_tickets WHERE token IN ($t1, $t2);";
                cmd.Parameters.AddWithValue("$t1", imapToken);
                cmd.Parameters.AddWithValue("$t2", popToken);
                Assert.Equal(2L, Convert.ToInt64(await cmd.ExecuteScalarAsync()));

                cmd.Parameters.Clear();
                cmd.CommandText = "SELECT account_incarnation_id IS NULL FROM provider_content_fetch_tickets WHERE token = $t2;";
                cmd.Parameters.AddWithValue("$t2", popToken);
                Assert.Equal(1L, Convert.ToInt64(await cmd.ExecuteScalarAsync()));
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TryDelete(root);
        }
    }

    [Fact]
    public async Task L1874_owned_local_vcard_import_writes_witness_and_allows_unrelated_restored_account_reservation()
    {
        var root = CreateScratchDirectory("w51-vcard-");
        try
        {
            var dbPath = Path.Combine(root, "tapal.db");
            var store = new SqliteLocalMailStore(new TapalStoreOptions(
                dbPath, Path.Combine(root, "blobs"), EncryptAtRest: false, EnableFullTextSearch: true));
            await store.InitializeAsync(CancellationToken.None);

            var vcardRun = Guid.NewGuid().ToString("N")[..24];
            var contactId = "contact-vcard-w51-" + Guid.NewGuid().ToString("N")[..12];
            var contact = new Contact(contactId, "Priya Raman", ["priya@example.test"], IsFavorite: false, SourceAccountId: null);
            var fp = LocalImportFingerprint.ForContact(contact);
            var now = DateTimeOffset.UtcNow;

            await store.RecordLocalImportOwnershipAsync(
                vcardRun, LocalImportOwnedItemKind.Contact, contact.Id, fp, LocalImportOwnedItemState.Planned, now, CancellationToken.None);
            Assert.True(await store.InsertOwnedImportContactAsync(vcardRun, contact, fp, now, CancellationToken.None));

            await using (var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString()))
            {
                await conn.OpenAsync();
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    SELECT COUNT(*) FROM local_import_vcard_origin_witnesses
                    WHERE run_fingerprint = $run AND item_kind = 'Contact' AND local_id = $id
                      AND contact_creation_token IS NOT NULL;
                    """;
                cmd.Parameters.AddWithValue("$run", vcardRun);
                cmd.Parameters.AddWithValue("$id", contactId);
                Assert.Equal(1L, Convert.ToInt64(await cmd.ExecuteScalarAsync()));
            }

            await using (var writer = store.AccountWriter.TryAcquire("acct-restored-1")!)
            {
                Assert.NotNull(writer);
                var result = await ((IRestoredAccountReservationStore)store).ReserveRestoredAccountAsync(
                    writer,
                    new RestoredAccountReservationRequest(
                        Guid.NewGuid().ToString("N"),
                        Guid.NewGuid().ToString("N"),
                        new MailAccount("acct-restored-1", "Restored Alpha", "restored@example.test", MailProviderKind.ImapSmtp, IsEnabled: false)),
                    CancellationToken.None);
                Assert.Equal(RestoredAccountReservationOutcome.Reserved, result.Outcome);
            }

            // Unwitnessed NULL-account contact receipt stays fail-closed (NotEligible for new reservation).
            var unwitnessedRun = Guid.NewGuid().ToString("N")[..24];
            var unwitnessedContactId = "contact-unwitnessed-" + Guid.NewGuid().ToString("N")[..8];
            var unwitnessedContact = new Contact(unwitnessedContactId, "Unwitnessed Legacy", ["legacy@example.test"], IsFavorite: false, SourceAccountId: null);
            var unwitnessedFp = LocalImportFingerprint.ForContact(unwitnessedContact);
            await store.RecordLocalImportOwnershipAsync(
                unwitnessedRun, LocalImportOwnedItemKind.Contact, unwitnessedContactId, unwitnessedFp,
                LocalImportOwnedItemState.Planned, now, CancellationToken.None);
            await using (var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString()))
            {
                await conn.OpenAsync();
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    UPDATE local_import_owned_items
                    SET state = 'Committed', contact_creation_token = $tok
                    WHERE run_fingerprint = $run AND item_kind = 'Contact' AND local_id = $id;
                    """;
                cmd.Parameters.AddWithValue("$tok", Guid.NewGuid().ToString("N"));
                cmd.Parameters.AddWithValue("$run", unwitnessedRun);
                cmd.Parameters.AddWithValue("$id", unwitnessedContactId);
                Assert.Equal(1, await cmd.ExecuteNonQueryAsync());
            }

            await using (var writer2 = store.AccountWriter.TryAcquire("acct-restored-2")!)
            {
                Assert.NotNull(writer2);
                var denied = await ((IRestoredAccountReservationStore)store).ReserveRestoredAccountAsync(
                    writer2,
                    new RestoredAccountReservationRequest(
                        Guid.NewGuid().ToString("N"),
                        Guid.NewGuid().ToString("N"),
                        new MailAccount("acct-restored-2", "Blocked Beta", "blocked@example.test", MailProviderKind.ImapSmtp, IsEnabled: false)),
                    CancellationToken.None);
                Assert.Equal(RestoredAccountReservationOutcome.NotEligible, denied.Outcome);
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TryDelete(root);
        }
    }

    [Fact]
    public async Task L1173_delete_local_data_holds_unconfirmed_stop_and_tombstones_complete_and_compact_retired_stop()
    {
        var root = CreateScratchDirectory("w51-stop-");
        try
        {
            var dbPath = Path.Combine(root, "tapal.db");
            var store = new SqliteLocalMailStore(new TapalStoreOptions(
                dbPath, Path.Combine(root, "blobs"), EncryptAtRest: false, EnableFullTextSearch: true));
            await store.InitializeAsync(CancellationToken.None);

            // 1. Account A: incomplete / Unconfirmed Stop holds DeleteAccountLocalDataForIntentAsync cleanly.
            const string heldAccountId = "acct-stop-held";
            var heldIncarnation = Guid.NewGuid().ToString("N");
            var heldAccount = new MailAccount(heldAccountId, "Held Stop", "held-stop@example.test", MailProviderKind.ImapSmtp, true)
            {
                AccountIncarnationId = heldIncarnation
            };
            await store.UpsertAccountAsync(heldAccount, CancellationToken.None);
            await store.UpsertFoldersAsync(
                [new MailFolder("held-inbox", heldAccountId, "Inbox", WellKnownFolder.Inbox, "INBOX", 1, 0)],
                CancellationToken.None);
            var heldMsg = new MailMessage(
                new MailMessageSummary("msg-held-1", heldAccountId, "held-inbox", "s@example.test",
                    [heldAccount.PrimaryAddress], [], "Held Subject", "Body", DateTimeOffset.UtcNow,
                    false, false, false, "thread-held-1", "101"),
                "Body", "<p>Body</p>", [], [], false);
            var heldLoc = new RemoteMessageLocation("INBOX", "101", 1);
            await ((IProviderMessageIdentityStore)store).UpsertProviderMessageAsync(heldMsg, heldLoc, null, CancellationToken.None);

            var heldFetch = await ((IProviderContentFetchStore)store).BeginProviderContentFetchAsync(
                new ProviderContentFetchRequest(heldAccountId, heldMsg.Summary.Id, "held-inbox", ProviderContentFetchRoute.Imap, "101", heldLoc),
                CancellationToken.None);
            var heldTicket = Assert.IsType<ProviderContentFetchTicket>(heldFetch.Ticket);
            var heldStopOpId = Guid.NewGuid();
            await ((IProviderContentStopPreclaimStore)store).PrepareProviderContentStopRosterAsync(
                new ProviderContentStopRosterRequest(heldStopOpId, heldAccountId, heldIncarnation, [heldTicket]),
                CancellationToken.None);
            _ = await ((IProviderContentStopPreclaimStore)store).CommitProviderContentStopPreclaimAsync(
                new ProviderContentStopClaimRequest(heldStopOpId, heldAccountId, heldIncarnation, 0, heldTicket),
                CancellationToken.None);

            var heldGen = (await store.ObserveAccountRemovalAsync(heldAccountId, CancellationToken.None))!.LocalGeneration;
            var heldRemOp = Guid.NewGuid();
            await store.BeginAccountRemovalSqlIntentAsync(
                new AccountRemovalSqlIntentStart(
                    heldAccountId, heldRemOp, heldGen, AccountRemovalSqlMode.DeleteLocalData,
                    new AccountRemovalSqlReviewedIdentity(heldAccount.PrimaryAddress, heldIncarnation, heldAccount.ProviderKind)),
                CancellationToken.None);
            await store.AdvanceAccountRemovalSqlIntentAsync(heldAccountId, heldRemOp, heldGen, CancellationToken.None);
            await store.DeleteAccountPersonalInformationForIntentAsync(heldAccountId, heldRemOp, heldGen, CancellationToken.None);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                store.DeleteAccountLocalDataForIntentAsync(heldAccountId, heldRemOp, heldGen, CancellationToken.None));
            Assert.Contains(await store.ListAccountsAsync(CancellationToken.None), a => a.Id == heldAccountId);

            // 2. Account B: LiveComplete + CompactRetired Stop ops retire into token-free tombstones.
            const string delAccountId = "acct-stop-del";
            var delIncarnation = Guid.NewGuid().ToString("N");
            var delAccount = new MailAccount(delAccountId, "Deleted Stop", "del-stop@example.test", MailProviderKind.ImapSmtp, true)
            {
                AccountIncarnationId = delIncarnation
            };
            await store.UpsertAccountAsync(delAccount, CancellationToken.None);
            await store.UpsertFoldersAsync(
                [new MailFolder("del-inbox", delAccountId, "Inbox", WellKnownFolder.Inbox, "INBOX", 2, 0)],
                CancellationToken.None);

            var msgLive = new MailMessage(
                new MailMessageSummary("msg-live-1", delAccountId, "del-inbox", "s@example.test",
                    [delAccount.PrimaryAddress], [], "Live Stop", "Body", DateTimeOffset.UtcNow,
                    false, false, false, "thread-del-1", "201"),
                "Body", "<p>Body</p>", [], [], false);
            var locLive = new RemoteMessageLocation("INBOX", "201", 1);
            await ((IProviderMessageIdentityStore)store).UpsertProviderMessageAsync(msgLive, locLive, null, CancellationToken.None);
            var ticketLive = Assert.IsType<ProviderContentFetchTicket>((await ((IProviderContentFetchStore)store).BeginProviderContentFetchAsync(
                new ProviderContentFetchRequest(delAccountId, msgLive.Summary.Id, "del-inbox", ProviderContentFetchRoute.Imap, "201", locLive),
                CancellationToken.None)).Ticket);

            var msgRet = new MailMessage(
                new MailMessageSummary("msg-ret-1", delAccountId, "del-inbox", "s@example.test",
                    [delAccount.PrimaryAddress], [], "Retired Stop", "Body", DateTimeOffset.UtcNow,
                    false, false, false, "thread-del-2", "202"),
                "Body", "<p>Body</p>", [], [], false);
            var locRet = new RemoteMessageLocation("INBOX", "202", 1);
            await ((IProviderMessageIdentityStore)store).UpsertProviderMessageAsync(msgRet, locRet, null, CancellationToken.None);
            var ticketRet = Assert.IsType<ProviderContentFetchTicket>((await ((IProviderContentFetchStore)store).BeginProviderContentFetchAsync(
                new ProviderContentFetchRequest(delAccountId, msgRet.Summary.Id, "del-inbox", ProviderContentFetchRoute.Imap, "202", locRet),
                CancellationToken.None)).Ticket);

            var stopOpLive = Guid.NewGuid();
            await ((IProviderContentStopPreclaimStore)store).PrepareProviderContentStopRosterAsync(
                new ProviderContentStopRosterRequest(stopOpLive, delAccountId, delIncarnation, [ticketLive]),
                CancellationToken.None);
            var capLive = await ((IProviderContentStopPreclaimStore)store).CommitProviderContentStopPreclaimAsync(
                new ProviderContentStopClaimRequest(stopOpLive, delAccountId, delIncarnation, 0, ticketLive),
                CancellationToken.None);
            await ((IProviderContentStopEffectStore)store).AbandonClaimedProviderContentAttemptAsync(capLive, CancellationToken.None);

            var stopOpRet = Guid.NewGuid();
            await ((IProviderContentStopPreclaimStore)store).PrepareProviderContentStopRosterAsync(
                new ProviderContentStopRosterRequest(stopOpRet, delAccountId, delIncarnation, [ticketRet]),
                CancellationToken.None);
            var capRet = await ((IProviderContentStopPreclaimStore)store).CommitProviderContentStopPreclaimAsync(
                new ProviderContentStopClaimRequest(stopOpRet, delAccountId, delIncarnation, 0, ticketRet),
                CancellationToken.None);
            await ((IProviderContentStopEffectStore)store).AbandonClaimedProviderContentAttemptAsync(capRet, CancellationToken.None);

            // Retire stopOpRet through 0091 ordinary retirement before beginning account removal.
            await using (var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString()))
            {
                await conn.OpenAsync();
                string createdAt;
                string readyAt;
                await using (var readCmd = conn.CreateCommand())
                {
                    readCmd.CommandText = "SELECT created_at_utc, ready_at_utc FROM provider_content_stop_operations WHERE operation_id = $op;";
                    readCmd.Parameters.AddWithValue("$op", stopOpRet.ToString("N"));
                    await using var reader = await readCmd.ExecuteReaderAsync();
                    Assert.True(await reader.ReadAsync());
                    createdAt = reader.GetString(0);
                    readyAt = reader.GetString(1);
                }

                await using var retireCmd = conn.CreateCommand();
                retireCmd.CommandText = """
                    INSERT INTO provider_content_stop_ordinary_retirement_admissions (
                        operation_id, account_id, account_incarnation_id,
                        expected_ticket_count, expected_created_at_utc, expected_ready_at_utc, retired_at_utc)
                    VALUES ($op, $acct, $inc, 1, $created, $ready, $now);
                    """;
                retireCmd.Parameters.AddWithValue("$op", stopOpRet.ToString("N"));
                retireCmd.Parameters.AddWithValue("$acct", delAccountId);
                retireCmd.Parameters.AddWithValue("$inc", delIncarnation);
                retireCmd.Parameters.AddWithValue("$created", createdAt);
                retireCmd.Parameters.AddWithValue("$ready", readyAt);
                retireCmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
                await retireCmd.ExecuteNonQueryAsync();
            }

            var delGen = (await store.ObserveAccountRemovalAsync(delAccountId, CancellationToken.None))!.LocalGeneration;
            var delRemOp = Guid.NewGuid();
            await store.BeginAccountRemovalSqlIntentAsync(
                new AccountRemovalSqlIntentStart(
                    delAccountId, delRemOp, delGen, AccountRemovalSqlMode.DeleteLocalData,
                    new AccountRemovalSqlReviewedIdentity(delAccount.PrimaryAddress, delIncarnation, delAccount.ProviderKind)),
                CancellationToken.None);
            await store.AdvanceAccountRemovalSqlIntentAsync(delAccountId, delRemOp, delGen, CancellationToken.None);
            await store.DeleteAccountPersonalInformationForIntentAsync(delAccountId, delRemOp, delGen, CancellationToken.None);
            _ = await store.DeleteAccountLocalDataForIntentAsync(delAccountId, delRemOp, delGen, CancellationToken.None);

            Assert.DoesNotContain(await store.ListAccountsAsync(CancellationToken.None), a => a.Id == delAccountId);

            var tombstones = await store.ReadProviderContentStopRemovalTombstonesAsync(delAccountId, CancellationToken.None);
            Assert.Equal(2, tombstones.Count);
            Assert.Contains(tombstones, t => t.OperationId == stopOpLive.ToString("N") && t.AccountId == delAccountId
                && t.AccountIncarnationId == delIncarnation && t.RemovalOperationId == delRemOp.ToString("N")
                && t.RemovalLocalGeneration == delGen && t.TotalTickets == 1);
            Assert.Contains(tombstones, t => t.OperationId == stopOpRet.ToString("N") && t.AccountId == delAccountId
                && t.AccountIncarnationId == delIncarnation && t.RemovalOperationId == delRemOp.ToString("N")
                && t.RemovalLocalGeneration == delGen && t.TotalTickets == 1);

            await using (var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString()))
            {
                await conn.OpenAsync();
                await using var checkCmd = conn.CreateCommand();
                checkCmd.CommandText = """
                    SELECT
                        (SELECT COUNT(*) FROM provider_content_stop_operations WHERE account_id = $acct)
                      + (SELECT COUNT(*) FROM provider_content_stop_tickets WHERE operation_id IN ($live, $ret))
                      + (SELECT COUNT(*) FROM provider_content_stop_retired_operations WHERE account_id = $acct)
                      + (SELECT COUNT(*) FROM provider_content_stop_retired_tokens WHERE operation_id IN ($live, $ret))
                      + (SELECT COUNT(*) FROM provider_content_stop_removal_admissions WHERE account_id = $acct);
                    """;
                checkCmd.Parameters.AddWithValue("$acct", delAccountId);
                checkCmd.Parameters.AddWithValue("$live", stopOpLive.ToString("N"));
                checkCmd.Parameters.AddWithValue("$ret", stopOpRet.ToString("N"));
                Assert.Equal(0L, Convert.ToInt64(await checkCmd.ExecuteScalarAsync()));

                // Evidence-retained fetch tickets remain non-current after deletion.
                checkCmd.CommandText = "SELECT COUNT(*) FROM provider_content_fetch_tickets WHERE account_id = $acct AND is_current = 0;";
                Assert.Equal(2L, Convert.ToInt64(await checkCmd.ExecuteScalarAsync()));

                // Trigger fence blocks reuse of either tombstoned operation_id.
                await using var reuseCmd = conn.CreateCommand();
                reuseCmd.CommandText = """
                    INSERT INTO provider_content_stop_operations
                        (operation_id, account_id, account_incarnation_id, total_tickets, state, created_at_utc, ready_at_utc)
                    VALUES ($op, $acct, $inc, 1, 'Preparing', '2026-12-23T00:00:00Z', NULL);
                    """;
                reuseCmd.Parameters.AddWithValue("$op", stopOpLive.ToString("N"));
                reuseCmd.Parameters.AddWithValue("$acct", delAccountId);
                reuseCmd.Parameters.AddWithValue("$inc", delIncarnation);
                await Assert.ThrowsAsync<SqliteException>(() => reuseCmd.ExecuteNonQueryAsync());
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TryDelete(root);
        }
    }

    [Fact]
    public async Task L2677_plaintext_local_task_recovery_planner_inspects_real_sqlite_without_mutation()
    {
        var root = CreateScratchDirectory("w51-tasks-");
        try
        {
            var dbPath = Path.Combine(root, "local-tasks.db");
            await using (var seed = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = dbPath,
                Pooling = false,
                Mode = SqliteOpenMode.ReadWriteCreate
            }.ToString()))
            {
                await seed.OpenAsync();
                await using var cmd = seed.CreateCommand();
                cmd.CommandText = """
                    CREATE TABLE local_task_lists (
                        id TEXT PRIMARY KEY NOT NULL,
                        name TEXT NOT NULL
                    );
                    CREATE TABLE local_tasks (
                        id TEXT PRIMARY KEY NOT NULL,
                        title TEXT NOT NULL,
                        notes TEXT NULL,
                        status TEXT NOT NULL,
                        created_at_utc TEXT NOT NULL,
                        updated_at_utc TEXT NOT NULL,
                        due_at_utc TEXT NULL,
                        reminder_at_utc TEXT NULL,
                        completed_at_utc TEXT NULL,
                        source_message_id TEXT NULL,
                        source_account_id TEXT NULL,
                        source_message_subject TEXT NULL,
                        source_sender TEXT NULL,
                        writeback_review_state TEXT NULL,
                        writeback_provider_account_id TEXT NULL,
                        reminder_notified_at_utc TEXT NULL,
                        native_scheduled_at_utc TEXT NULL,
                        native_scheduled_for_utc TEXT NULL
                    );
                    INSERT INTO local_task_lists (id, name) VALUES ('list-1', 'Inbox');
                    INSERT INTO local_tasks (id, title, notes, status, created_at_utc, updated_at_utc, source_account_id)
                    VALUES ('task-1', 'Review receipt', NULL, 'Pending', '2026-12-23T00:00:00Z', '2026-12-23T00:00:00Z', 'acct-known');
                    """;
                await cmd.ExecuteNonQueryAsync();
            }

            var beforeSha = SHA256.HashData(await File.ReadAllBytesAsync(dbPath));
            var beforeFiles = Directory.EnumerateFiles(root).Select(Path.GetFileName).Order(StringComparer.Ordinal).ToArray();

            var clean = PlaintextLocalTaskRecoveryPlanner.InspectNonMutating(dbPath, new HashSet<string>(StringComparer.Ordinal) { "acct-known" });
            Assert.Equal(PlaintextLocalTaskRecoveryDisposition.ReadyForReviewedMigration, clean.Disposition);
            Assert.False(clean.MutatedDisk);
            Assert.Equal(1, clean.VerifiedTaskCount);
            Assert.Equal(1, clean.VerifiedListCount);
            Assert.Equal(0, clean.OrphanAccountReferenceCount);
            Assert.Equal(beforeSha, SHA256.HashData(await File.ReadAllBytesAsync(dbPath)));
            Assert.Equal(beforeFiles, Directory.EnumerateFiles(root).Select(Path.GetFileName).Order(StringComparer.Ordinal).ToArray());

            var orphan = PlaintextLocalTaskRecoveryPlanner.InspectNonMutating(dbPath, new HashSet<string>(StringComparer.Ordinal) { "acct-other" });
            Assert.Equal(PlaintextLocalTaskRecoveryDisposition.HeldSchemaOrReferenceViolation, orphan.Disposition);
            Assert.Equal(1, orphan.OrphanAccountReferenceCount);
            Assert.False(orphan.MutatedDisk);

            var journalPath = dbPath + "-journal";
            await File.WriteAllBytesAsync(journalPath, [1, 2, 3, 4]);
            var withJournal = PlaintextLocalTaskRecoveryPlanner.InspectNonMutating(dbPath);
            Assert.Equal(PlaintextLocalTaskRecoveryDisposition.HeldRollbackJournalPresent, withJournal.Disposition);
            Assert.True(withJournal.HasRollbackJournal);
            Assert.False(withJournal.MutatedDisk);
            File.Delete(journalPath);

            var walPath = dbPath + "-wal";
            await File.WriteAllBytesAsync(walPath, [5, 6, 7, 8]);
            var withWal = PlaintextLocalTaskRecoveryPlanner.InspectNonMutating(dbPath);
            Assert.Equal(PlaintextLocalTaskRecoveryDisposition.HeldUncheckpointedWalOrShm, withWal.Disposition);
            Assert.True(withWal.HasWalFile);
            Assert.False(withWal.MutatedDisk);
            File.Delete(walPath);

            var nonSqlitePath = Path.Combine(root, "corrupt-tasks.db");
            await File.WriteAllBytesAsync(nonSqlitePath, Encoding.UTF8.GetBytes("not-a-sqlite-header"));
            var corrupt = PlaintextLocalTaskRecoveryPlanner.InspectNonMutating(nonSqlitePath);
            Assert.Equal(PlaintextLocalTaskRecoveryDisposition.HeldNotPlaintextSqliteOrUnreadable, corrupt.Disposition);
            Assert.False(corrupt.MutatedDisk);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TryDelete(root);
        }
    }

    private static string CreateScratchDirectory(string prefix)
    {
        var path = Path.Combine(AppContext.BaseDirectory, ".w51-scratch", $"{prefix}{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
            var parent = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(parent) && Directory.Exists(parent) && !Directory.EnumerateFileSystemEntries(parent).Any())
            {
                Directory.Delete(parent, recursive: false);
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
