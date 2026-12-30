// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using Microsoft.Data.Sqlite;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Data.Store.Sqlite;
using Tapal.Platform;

namespace Tapal.IntegrationTests;

public sealed class Wave53StopD2e2AndD3dDurableCustodyIntegrationTests
{
    static Wave53StopD2e2AndD3dDurableCustodyIntegrationTests()
    {
        SqliteRuntime.Initialize();
    }

    [Fact]
    public async Task D2e2_complete_journal_lifecycle_reads_complete_across_reopen_and_rejects_second_preclaim_L1164_L1162_L1157()
    {
        var root = CreateScratchDirectory("w53-d2e2-");
        try
        {
            var dbPath = Path.Combine(root, "tapal.db");
            var blobsPath = Path.Combine(root, "blobs");
            var platform = new LocalDevelopmentPlatformServices(root);
            var headStore = new SecretStoreProviderContentStopHistoryHeadStore(platform.SecretStore);

            var store = new SqliteLocalMailStore(new TapalStoreOptions(
                dbPath, blobsPath, EncryptAtRest: false, EnableFullTextSearch: true));
            await store.InitializeAsync(CancellationToken.None);

            const string accountId = "acct-w53-d2e2";
            var incarnation = Guid.NewGuid().ToString("N");
            var account = new MailAccount(accountId, "D2e2 Account", "d2e2@example.test", MailProviderKind.ImapSmtp, true)
            {
                AccountIncarnationId = incarnation
            };
            await store.UpsertAccountAsync(account, CancellationToken.None);
            await store.UpsertFoldersAsync(
                [new MailFolder("d2e2-inbox", accountId, "Inbox", WellKnownFolder.Inbox, "INBOX", 1, 0)],
                CancellationToken.None);

            var loc = await SeedImapMessageAsync(store, account, "d2e2-inbox", "msg-d2e2-1", "601");
            var ticket = await BeginImapFetchTicketAsync(store, account, "d2e2-inbox", "msg-d2e2-1", "601", loc);

            var stopOpId = Guid.NewGuid();
            var admission = await store.PrepareProviderContentStopRosterWithRetentionAsync(
                new ProviderContentStopRosterRequest(stopOpId, accountId, incarnation, [ticket]),
                DateTimeOffset.UtcNow,
                headStore,
                allowInitialBootstrapOnEmptyHistory: true,
                CancellationToken.None);
            Assert.True(admission.Admitted);

            var capability = await ((IProviderContentStopPreclaimStore)store).CommitProviderContentStopPreclaimAsync(
                new ProviderContentStopClaimRequest(stopOpId, accountId, incarnation, 0, ticket),
                CancellationToken.None);
            var abandon = await ((IProviderContentStopEffectStore)store).AbandonClaimedProviderContentAttemptAsync(
                capability, CancellationToken.None);
            Assert.Equal(ProviderContentAbandonmentKind.FetchCancelled, abandon.Kind);

            // Second preclaim on the already-claimed/settled slot must fail closed.
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                ((IProviderContentStopPreclaimStore)store).CommitProviderContentStopPreclaimAsync(
                    new ProviderContentStopClaimRequest(stopOpId, accountId, incarnation, 0, ticket),
                    CancellationToken.None));

            // Reopen a fresh SQLite store instance and confirm durable Complete receipt without exposing raw fetch tokens.
            SqliteConnection.ClearAllPools();
            var reopened = new SqliteLocalMailStore(new TapalStoreOptions(
                dbPath, blobsPath, EncryptAtRest: false, EnableFullTextSearch: true));
            await reopened.InitializeAsync(CancellationToken.None);

            var durable = await reopened.ReadProviderContentStopDurableReceiptAsync(
                stopOpId,
                accountId,
                incarnation,
                headStore,
                allowInitialBootstrapOnEmptyHistory: false,
                CancellationToken.None);

            Assert.Equal(ProviderContentStopDurableReadKind.Complete, durable.Kind);
            Assert.Equal(ProviderContentStopReceiptReadKind.Complete, durable.LiveOrRetiredResult?.Kind);
            var receipt = durable.LiveOrRetiredResult!.Operation!;
            Assert.Equal(stopOpId, receipt.OperationId);
            Assert.Equal(accountId, receipt.AccountId);
            Assert.Equal(incarnation, receipt.AccountIncarnationId);
            var ticketReceipt = Assert.Single(receipt.Tickets);
            Assert.Equal(ProviderContentStopClaimState.Acknowledged, ticketReceipt.State);
            Assert.Equal(ProviderContentAbandonmentKind.FetchCancelled, ticketReceipt.ResultKind);
            Assert.False(ticketReceipt.RequiresReview);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TryDelete(root);
        }
    }

    [Fact]
    public async Task D3d_durable_receipt_observes_post_delete_local_data_removal_tombstones_and_backup_rollback_L1171()
    {
        var root = CreateScratchDirectory("w53-d3d-");
        try
        {
            var dbPath = Path.Combine(root, "tapal.db");
            var blobsPath = Path.Combine(root, "blobs");
            var platform = new LocalDevelopmentPlatformServices(root);
            var headStore = new SecretStoreProviderContentStopHistoryHeadStore(platform.SecretStore);

            var store = new SqliteLocalMailStore(new TapalStoreOptions(
                dbPath, blobsPath, EncryptAtRest: false, EnableFullTextSearch: true));
            await store.InitializeAsync(CancellationToken.None);

            const string accountId = "acct-w53-d3d";
            var incarnation = Guid.NewGuid().ToString("N");
            var account = new MailAccount(accountId, "D3d Account", "d3d@example.test", MailProviderKind.ImapSmtp, true)
            {
                AccountIncarnationId = incarnation
            };
            await store.UpsertAccountAsync(account, CancellationToken.None);
            await store.UpsertFoldersAsync(
                [new MailFolder("d3d-inbox", accountId, "Inbox", WellKnownFolder.Inbox, "INBOX", 2, 0)],
                CancellationToken.None);

            var loc1 = await SeedImapMessageAsync(store, account, "d3d-inbox", "msg-d3d-1", "701");
            var loc2 = await SeedImapMessageAsync(store, account, "d3d-inbox", "msg-d3d-2", "702");
            var ticket1 = await BeginImapFetchTicketAsync(store, account, "d3d-inbox", "msg-d3d-1", "701", loc1);
            var ticket2 = await BeginImapFetchTicketAsync(store, account, "d3d-inbox", "msg-d3d-2", "702", loc2);

            // Operation #1 completes cleanly and snapshots tapal.db bytes BEFORE operation #2.
            var stopOp1 = Guid.NewGuid();
            var adm1 = await store.PrepareProviderContentStopRosterWithRetentionAsync(
                new ProviderContentStopRosterRequest(stopOp1, accountId, incarnation, [ticket1]),
                DateTimeOffset.UtcNow,
                headStore,
                allowInitialBootstrapOnEmptyHistory: true,
                CancellationToken.None);
            Assert.True(adm1.Admitted);
            var cap1 = await ((IProviderContentStopPreclaimStore)store).CommitProviderContentStopPreclaimAsync(
                new ProviderContentStopClaimRequest(stopOp1, accountId, incarnation, 0, ticket1),
                CancellationToken.None);
            await ((IProviderContentStopEffectStore)store).AbandonClaimedProviderContentAttemptAsync(
                cap1, CancellationToken.None);

            SqliteConnection.ClearAllPools();
            await using (var ckConn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString()))
            {
                await ckConn.OpenAsync();
                await using var ckCmd = ckConn.CreateCommand();
                ckCmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
                await ckCmd.ExecuteNonQueryAsync();
            }
            SqliteConnection.ClearAllPools();
            var backupAfterOp1 = await File.ReadAllBytesAsync(dbPath);

            // Operation #2 completes cleanly, advancing external head to generation 2.
            var stopOp2 = Guid.NewGuid();
            var adm2 = await store.PrepareProviderContentStopRosterWithRetentionAsync(
                new ProviderContentStopRosterRequest(stopOp2, accountId, incarnation, [ticket2]),
                DateTimeOffset.UtcNow,
                headStore,
                allowInitialBootstrapOnEmptyHistory: false,
                CancellationToken.None);
            Assert.True(adm2.Admitted);
            var head2 = await headStore.ReadTrustedHeadAsync(CancellationToken.None);
            Assert.Equal(2L, head2!.MonotonicGeneration);
            var cap2 = await ((IProviderContentStopPreclaimStore)store).CommitProviderContentStopPreclaimAsync(
                new ProviderContentStopClaimRequest(stopOp2, accountId, incarnation, 0, ticket2),
                CancellationToken.None);
            await ((IProviderContentStopEffectStore)store).AbandonClaimedProviderContentAttemptAsync(
                cap2, CancellationToken.None);

            // Exact DeleteLocalData removal converts both live Stop operations to token-free 0123 tombstones.
            var delGen = (await store.ObserveAccountRemovalAsync(accountId, CancellationToken.None))!.LocalGeneration;
            var delRemOp = Guid.NewGuid();
            await store.BeginAccountRemovalSqlIntentAsync(
                new AccountRemovalSqlIntentStart(
                    accountId, delRemOp, delGen, AccountRemovalSqlMode.DeleteLocalData,
                    new AccountRemovalSqlReviewedIdentity(account.PrimaryAddress, incarnation, account.ProviderKind)),
                CancellationToken.None);
            await store.AdvanceAccountRemovalSqlIntentAsync(accountId, delRemOp, delGen, CancellationToken.None);
            await store.DeleteAccountPersonalInformationForIntentAsync(accountId, delRemOp, delGen, CancellationToken.None);
            _ = await store.DeleteAccountLocalDataForIntentAsync(accountId, delRemOp, delGen, CancellationToken.None);
            _ = await store.RecordTrustedStopHistoryHeadAsync(headStore, CancellationToken.None);

            var obs1 = await store.ReadProviderContentStopDurableReceiptAsync(
                stopOp1, accountId, incarnation, headStore, allowInitialBootstrapOnEmptyHistory: false, CancellationToken.None);
            var obs2 = await store.ReadProviderContentStopDurableReceiptAsync(
                stopOp2, accountId, incarnation, headStore, allowInitialBootstrapOnEmptyHistory: false, CancellationToken.None);

            Assert.Equal(ProviderContentStopDurableReadKind.RemovedAccountTombstone, obs1.Kind);
            Assert.NotNull(obs1.RemovalTombstone);
            Assert.Equal(stopOp1, obs1.RemovalTombstone!.OperationId);
            Assert.Equal(delRemOp, obs1.RemovalTombstone.RemovalOperationId);
            Assert.Equal("LiveComplete", obs1.RemovalTombstone.SourceKind);
            Assert.Equal(1, obs1.RemovalTombstone.TicketCount);

            Assert.Equal(ProviderContentStopDurableReadKind.RemovedAccountTombstone, obs2.Kind);
            Assert.NotNull(obs2.RemovalTombstone);
            Assert.Equal(stopOp2, obs2.RemovalTombstone!.OperationId);
            Assert.Equal(delRemOp, obs2.RemovalTombstone.RemovalOperationId);
            Assert.Equal("LiveComplete", obs2.RemovalTombstone.SourceKind);

            // Restoring the older pre-op2 snapshot while keeping SecretStore external head detects backup rollback.
            SqliteConnection.ClearAllPools();
            if (File.Exists(dbPath + "-wal")) File.Delete(dbPath + "-wal");
            if (File.Exists(dbPath + "-shm")) File.Delete(dbPath + "-shm");
            await File.WriteAllBytesAsync(dbPath, backupAfterOp1);

            var rolledBack = await store.ReadProviderContentStopDurableReceiptAsync(
                stopOp1, accountId, incarnation, headStore, allowInitialBootstrapOnEmptyHistory: false, CancellationToken.None);
            Assert.Equal(ProviderContentStopDurableReadKind.HeldBackupRollback, rolledBack.Kind);
            Assert.Equal(
                ProviderContentStopRollbackDisposition.HeldBackupRollbackSuspected,
                rolledBack.RollbackVerdict?.Disposition);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TryDelete(root);
        }
    }

    private static async Task<RemoteMessageLocation> SeedImapMessageAsync(
        SqliteLocalMailStore store,
        MailAccount account,
        string folderId,
        string messageId,
        string uid)
    {
        var msg = new MailMessage(
            new MailMessageSummary(
                messageId, account.Id, folderId, "sender@example.test",
                [account.PrimaryAddress], [], "Subject " + uid, "Body", DateTimeOffset.UtcNow,
                false, false, false, "thread-" + uid, uid),
            "Body", "<p>Body</p>", [], [], false);
        var loc = new RemoteMessageLocation("INBOX", uid, 1);
        await ((IProviderMessageIdentityStore)store).UpsertProviderMessageAsync(msg, loc, null, CancellationToken.None);
        return loc;
    }

    private static async Task<ProviderContentFetchTicket> BeginImapFetchTicketAsync(
        SqliteLocalMailStore store,
        MailAccount account,
        string folderId,
        string messageId,
        string uid,
        RemoteMessageLocation loc)
    {
        var begin = await ((IProviderContentFetchStore)store).BeginProviderContentFetchAsync(
            new ProviderContentFetchRequest(account.Id, messageId, folderId, ProviderContentFetchRoute.Imap, uid, loc),
            CancellationToken.None);
        return Assert.IsType<ProviderContentFetchTicket>(begin.Ticket);
    }

    private static string CreateScratchDirectory(string prefix)
    {
        var path = Path.Combine(AppContext.BaseDirectory, ".w53-scratch", $"{prefix}{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
            var parent = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(parent) && Directory.Exists(parent) && !Directory.EnumerateFileSystemEntries(parent).Any())
                Directory.Delete(parent, recursive: false);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
