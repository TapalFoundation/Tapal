// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using Microsoft.Data.Sqlite;
using Tapal.App.Services;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Data.Store.Sqlite;
using Tapal.Platform;

namespace Tapal.IntegrationTests;

public sealed class Wave52StopD4bRetentionAndRollbackFenceIntegrationTests
{
    static Wave52StopD4bRetentionAndRollbackFenceIntegrationTests()
    {
        SqliteRuntime.Initialize();
    }

    [Fact]
    public async Task D4b_retire_expired_90_day_whole_operations_only_and_preserve_unconfirmed_incomplete_and_future_rosters()
    {
        var root = CreateScratchDirectory("w52-d4b-");
        try
        {
            var dbPath = Path.Combine(root, "tapal.db");
            var store = new SqliteLocalMailStore(new TapalStoreOptions(
                dbPath, Path.Combine(root, "blobs"), EncryptAtRest: false, EnableFullTextSearch: true));
            await store.InitializeAsync(CancellationToken.None);

            const string accountId = "acct-w52-d4b";
            var incarnation = Guid.NewGuid().ToString("N");
            var account = new MailAccount(accountId, "D4b Account", "d4b@example.test", MailProviderKind.ImapSmtp, true)
            {
                AccountIncarnationId = incarnation
            };
            await store.UpsertAccountAsync(account, CancellationToken.None);
            await store.UpsertFoldersAsync(
                [new MailFolder("d4b-inbox", accountId, "Inbox", WellKnownFolder.Inbox, "INBOX", 3, 0)],
                CancellationToken.None);

            // Seed all 3 messages before issuing fetch tickets so provider_fetch_provider_message_locations_insert
            // does not mark earlier tickets Stale while seeding subsequent inbox messages.
            var loc1 = await SeedImapMessageAsync(store, account, "d4b-inbox", "msg-d4b-1", "301");
            var loc2 = await SeedImapMessageAsync(store, account, "d4b-inbox", "msg-d4b-2", "302");
            var loc3 = await SeedImapMessageAsync(store, account, "d4b-inbox", "msg-d4b-3", "303");

            var ticket1 = await BeginImapFetchTicketAsync(store, account, "d4b-inbox", "msg-d4b-1", "301", loc1);
            var ticket2 = await BeginImapFetchTicketAsync(store, account, "d4b-inbox", "msg-d4b-2", "302", loc2);
            var ticket3 = await BeginImapFetchTicketAsync(store, account, "d4b-inbox", "msg-d4b-3", "303", loc3);

            // (a) Complete acknowledged Stop operation
            var opCompleteId = Guid.NewGuid();
            await ((IProviderContentStopPreclaimStore)store).PrepareProviderContentStopRosterAsync(
                new ProviderContentStopRosterRequest(opCompleteId, accountId, incarnation, [ticket1]),
                CancellationToken.None);
            var cap1 = await ((IProviderContentStopPreclaimStore)store).CommitProviderContentStopPreclaimAsync(
                new ProviderContentStopClaimRequest(opCompleteId, accountId, incarnation, 0, ticket1),
                CancellationToken.None);
            var abandon1 = await ((IProviderContentStopEffectStore)store).AbandonClaimedProviderContentAttemptAsync(
                cap1, CancellationToken.None);
            Assert.Equal(ProviderContentAbandonmentKind.FetchCancelled, abandon1.Kind);

            // (b) Incomplete Unconfirmed Stop operation
            var opUnconfirmedId = Guid.NewGuid();
            await ((IProviderContentStopPreclaimStore)store).PrepareProviderContentStopRosterAsync(
                new ProviderContentStopRosterRequest(opUnconfirmedId, accountId, incarnation, [ticket2]),
                CancellationToken.None);
            _ = await ((IProviderContentStopPreclaimStore)store).CommitProviderContentStopPreclaimAsync(
                new ProviderContentStopClaimRequest(opUnconfirmedId, accountId, incarnation, 0, ticket2),
                CancellationToken.None);

            // (c) Incomplete NotAttempted Stop operation
            var opNotAttemptedId = Guid.NewGuid();
            await ((IProviderContentStopPreclaimStore)store).PrepareProviderContentStopRosterAsync(
                new ProviderContentStopRosterRequest(opNotAttemptedId, accountId, incarnation, [ticket3]),
                CancellationToken.None);

            // 1. Cutoff only +10 days ahead -> all 3 under-age/incomplete -> zero retired.
            var tooYoung = await store.RetireExpiredProviderContentStopOperationsAsync(
                accountId, incarnation, DateTimeOffset.UtcNow.AddDays(10), CancellationToken.None);
            Assert.Equal(ProviderContentStopRetentionOutcomeKind.NothingEligible, tooYoung.Outcome);
            Assert.Equal(0, tooYoung.RetiredOperationCount);
            Assert.Equal(3, tooYoung.SkippedUnderAgeOrIncompleteCount);

            // 2. Clock set in the past (-1 day) -> all 3 look future-timestamped -> zero retired, zero mutation.
            var futureClock = await store.RetireExpiredProviderContentStopOperationsAsync(
                accountId, incarnation, DateTimeOffset.UtcNow.AddDays(-1), CancellationToken.None);
            Assert.Equal(ProviderContentStopRetentionOutcomeKind.NothingEligible, futureClock.Outcome);
            Assert.Equal(0, futureClock.RetiredOperationCount);
            Assert.Equal(3, futureClock.SkippedMalformedOrFutureCount);

            // 3. Cutoff +95 days ahead -> ONLY (a) retires to 0091 compact replay tombstones; (b) & (c) stay live.
            var retired = await store.RetireExpiredProviderContentStopOperationsAsync(
                accountId, incarnation, DateTimeOffset.UtcNow.AddDays(95), CancellationToken.None);
            Assert.Equal(ProviderContentStopRetentionOutcomeKind.Retired, retired.Outcome);
            Assert.Equal(1, retired.RetiredOperationCount);
            Assert.Equal(1, retired.RetiredTicketCount);
            Assert.Equal(2, retired.SkippedUnderAgeOrIncompleteCount);
            Assert.Equal(2L, retired.CapacityAfter.LiveAccountIncarnationOperations);
            Assert.Equal(1L, retired.CapacityAfter.RetiredAccountIncarnationOperations);
            Assert.Equal(1L, retired.CapacityAfter.RetiredGlobalTokens);

            var readRetired = await ((IProviderContentStopReceiptReader)store).ReadProviderContentStopOperationAsync(
                opCompleteId, accountId, incarnation, CancellationToken.None);
            Assert.Equal(ProviderContentStopReceiptReadKind.Retired, readRetired.Kind);

            // Replay fence stays enforced on the retired token.
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                ((IProviderContentStopPreclaimStore)store).PrepareProviderContentStopRosterAsync(
                    new ProviderContentStopRosterRequest(Guid.NewGuid(), accountId, incarnation, [ticket1]),
                    CancellationToken.None));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TryDelete(root);
        }
    }

    [Fact]
    public async Task L1180_non_marker_ordinary_retirement_preserves_pending_generic_blob_admission_without_fetch_update()
    {
        var root = CreateScratchDirectory("w52-nomarker-");
        try
        {
            var dbPath = Path.Combine(root, "tapal.db");
            var store = new SqliteLocalMailStore(new TapalStoreOptions(
                dbPath, Path.Combine(root, "blobs"), EncryptAtRest: false, EnableFullTextSearch: true));
            await store.InitializeAsync(CancellationToken.None);

            const string accountId = "acct-w52-nomarker";
            var incarnation = Guid.NewGuid().ToString("N");
            var account = new MailAccount(accountId, "No Marker Account", "nomarker@example.test", MailProviderKind.ImapSmtp, true)
            {
                AccountIncarnationId = incarnation
            };
            await store.UpsertAccountAsync(account, CancellationToken.None);
            await store.UpsertFoldersAsync(
                [new MailFolder("nm-inbox", accountId, "Inbox", WellKnownFolder.Inbox, "INBOX", 1, 0)],
                CancellationToken.None);

            var nmLoc = await SeedImapMessageAsync(store, account, "nm-inbox", "msg-nm-1", "401");
            var ticket = await BeginImapFetchTicketAsync(store, account, "nm-inbox", "msg-nm-1", "401", nmLoc);
            var stopOpId = Guid.NewGuid();
            await ((IProviderContentStopPreclaimStore)store).PrepareProviderContentStopRosterAsync(
                new ProviderContentStopRosterRequest(stopOpId, accountId, incarnation, [ticket]),
                CancellationToken.None);
            var claim = await ((IProviderContentStopPreclaimStore)store).CommitProviderContentStopPreclaimAsync(
                new ProviderContentStopClaimRequest(stopOpId, accountId, incarnation, 0, ticket),
                CancellationToken.None);
            await ((IProviderContentStopEffectStore)store).AbandonClaimedProviderContentAttemptAsync(claim, CancellationToken.None);

            var genericOpId = Guid.NewGuid().ToString("N");
            var prep = await ((IGenericBlobPublicationPreparer)store).PrepareGenericBlobPublicationAsync(
                new GenericBlobPublicationPreparation(genericOpId, accountId, "msg-nm-1", GenericBlobPublicationKind.RawMime, 65536),
                CancellationToken.None);
            Assert.Equal(GenericBlobPreparationKind.Prepared, prep.Kind);
            Assert.Equal(true, prep.TargetIsCurrent);

            var retired = await store.RetireExpiredProviderContentStopOperationsAsync(
                accountId, incarnation, DateTimeOffset.UtcNow.AddDays(95), CancellationToken.None);
            Assert.Equal(ProviderContentStopRetentionOutcomeKind.Retired, retired.Outcome);
            Assert.Equal(1, retired.RetiredOperationCount);

            // Because 0091 does NOT write markers onto provider_content_fetch_tickets,
            // generic_blob_target_admissions.is_current remains 1 after Stop retirement.
            await using var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString());
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT is_current FROM generic_blob_target_admissions WHERE operation_id = $op;";
            cmd.Parameters.AddWithValue("$op", genericOpId);
            Assert.Equal(1L, Convert.ToInt64(await cmd.ExecuteScalarAsync()));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TryDelete(root);
        }
    }

    [Fact]
    public async Task L1182_external_trusted_head_detects_sqlcipher_backup_rollback_and_refuses_stop_admission()
    {
        var root = CreateScratchDirectory("w52-rollback-");
        try
        {
            var dbPath = Path.Combine(root, "tapal.db");
            var store = new SqliteLocalMailStore(new TapalStoreOptions(
                dbPath, Path.Combine(root, "blobs"), EncryptAtRest: false, EnableFullTextSearch: true));
            await store.InitializeAsync(CancellationToken.None);

            const string accountId = "acct-w52-rollback";
            var incarnation = Guid.NewGuid().ToString("N");
            var account = new MailAccount(accountId, "Rollback Account", "rollback@example.test", MailProviderKind.ImapSmtp, true)
            {
                AccountIncarnationId = incarnation
            };
            await store.UpsertAccountAsync(account, CancellationToken.None);
            await store.UpsertFoldersAsync(
                [new MailFolder("rb-inbox", accountId, "Inbox", WellKnownFolder.Inbox, "INBOX", 3, 0)],
                CancellationToken.None);

            var rbLoc1 = await SeedImapMessageAsync(store, account, "rb-inbox", "msg-rb-1", "501");
            var rbLoc2 = await SeedImapMessageAsync(store, account, "rb-inbox", "msg-rb-2", "502");
            var rbLoc3 = await SeedImapMessageAsync(store, account, "rb-inbox", "msg-rb-3", "503");

            var t1 = await BeginImapFetchTicketAsync(store, account, "rb-inbox", "msg-rb-1", "501", rbLoc1);
            var t2 = await BeginImapFetchTicketAsync(store, account, "rb-inbox", "msg-rb-2", "502", rbLoc2);
            var t3 = await BeginImapFetchTicketAsync(store, account, "rb-inbox", "msg-rb-3", "503", rbLoc3);

            var platform = new LocalDevelopmentPlatformServices(root);
            var headStore = new SecretStoreProviderContentStopHistoryHeadStore(platform.SecretStore);

            var adm1 = await store.PrepareProviderContentStopRosterWithRetentionAsync(
                new ProviderContentStopRosterRequest(Guid.NewGuid(), accountId, incarnation, [t1]),
                DateTimeOffset.UtcNow,
                headStore,
                allowInitialBootstrapOnEmptyHistory: true,
                CancellationToken.None);
            Assert.True(adm1.Admitted);
            var head1 = await headStore.ReadTrustedHeadAsync(CancellationToken.None);
            Assert.Equal(1L, head1!.MonotonicGeneration);

            SqliteConnection.ClearAllPools();
            // Ensure WAL checkpoint before snapshotting raw SQLite bytes.
            await using (var ckConn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString()))
            {
                await ckConn.OpenAsync();
                await using var ckCmd = ckConn.CreateCommand();
                ckCmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
                await ckCmd.ExecuteNonQueryAsync();
            }
            SqliteConnection.ClearAllPools();
            var backupAfterOp1 = await File.ReadAllBytesAsync(dbPath);

            var adm2 = await store.PrepareProviderContentStopRosterWithRetentionAsync(
                new ProviderContentStopRosterRequest(Guid.NewGuid(), accountId, incarnation, [t2]),
                DateTimeOffset.UtcNow,
                headStore,
                allowInitialBootstrapOnEmptyHistory: false,
                CancellationToken.None);
            Assert.True(adm2.Admitted);
            var head2 = await headStore.ReadTrustedHeadAsync(CancellationToken.None);
            Assert.Equal(2L, head2!.MonotonicGeneration);

            // Simulate restoring the valid older backup lacking Stop operation #2.
            SqliteConnection.ClearAllPools();
            if (File.Exists(dbPath + "-wal")) File.Delete(dbPath + "-wal");
            if (File.Exists(dbPath + "-shm")) File.Delete(dbPath + "-shm");
            await File.WriteAllBytesAsync(dbPath, backupAfterOp1);

            var fence = await store.EvaluateStopHistoryRollbackFenceAsync(
                headStore, allowInitialBootstrapOnEmptyHistory: false, CancellationToken.None);
            Assert.Equal(ProviderContentStopRollbackDisposition.HeldBackupRollbackSuspected, fence.Disposition);
            Assert.False(fence.AllowsStopAdmission);

            var blockedAdm3 = await store.PrepareProviderContentStopRosterWithRetentionAsync(
                new ProviderContentStopRosterRequest(Guid.NewGuid(), accountId, incarnation, [t3]),
                DateTimeOffset.UtcNow,
                headStore,
                allowInitialBootstrapOnEmptyHistory: false,
                CancellationToken.None);
            Assert.False(blockedAdm3.Admitted);
            Assert.Equal(ProviderContentStopRollbackDisposition.HeldBackupRollbackSuspected, blockedAdm3.RollbackVerdict?.Disposition);
            Assert.Equal(1L, blockedAdm3.CapacityAfter?.LiveAccountIncarnationOperations);

            // Corrupt external trusted head secret -> fail closed as HeldInvalidExternalHead.
            await platform.SecretStore.SaveAsync(
                SecretStoreProviderContentStopHistoryHeadStore.DefaultSecretName,
                "{corrupt",
                CancellationToken.None);
            var invalidVerdict = await store.EvaluateStopHistoryRollbackFenceAsync(
                headStore, allowInitialBootstrapOnEmptyHistory: false, CancellationToken.None);
            Assert.Equal(ProviderContentStopRollbackDisposition.HeldInvalidExternalHead, invalidVerdict.Disposition);
            Assert.False(invalidVerdict.AllowsStopAdmission);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TryDelete(root);
        }
    }

    [Fact]
    public async Task L2677_SqliteLocalTaskStore_runtime_recovery_inspects_plaintext_db_and_rollback_journal_non_mutating()
    {
        var root = CreateScratchDirectory("w52-task-runtime-");
        try
        {
            var platform = new LocalDevelopmentPlatformServices(root);
            var taskStore = new SqliteLocalTaskStore(platform, new LocalTaskStore(platform), encryptAtRest: true);

            Directory.CreateDirectory(platform.Paths.DataDirectory);
            var dbPath = Path.Combine(platform.Paths.DataDirectory, "local-tasks.db");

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
                    CREATE TABLE local_task_lists (id TEXT PRIMARY KEY NOT NULL, name TEXT NOT NULL);
                    CREATE TABLE local_tasks (
                        id TEXT PRIMARY KEY NOT NULL, title TEXT NOT NULL, notes TEXT NULL, status TEXT NOT NULL,
                        created_at_utc TEXT NOT NULL, updated_at_utc TEXT NOT NULL, due_at_utc TEXT NULL,
                        reminder_at_utc TEXT NULL, completed_at_utc TEXT NULL, source_message_id TEXT NULL,
                        source_account_id TEXT NULL, source_message_subject TEXT NULL, source_sender TEXT NULL,
                        writeback_review_state TEXT NULL, writeback_provider_account_id TEXT NULL,
                        reminder_notified_at_utc TEXT NULL, native_scheduled_at_utc TEXT NULL, native_scheduled_for_utc TEXT NULL
                    );
                    INSERT INTO local_tasks (id, title, status, created_at_utc, updated_at_utc, source_account_id)
                    VALUES ('t-w52', 'Audit plaintext tasks', 'Open', '2026-12-24T00:00:00Z', '2026-12-24T00:00:00Z', 'acct-w52');
                    """;
                await cmd.ExecuteNonQueryAsync();
            }

            var plan = taskStore.InspectPlaintextRecoveryPlan(new HashSet<string>(StringComparer.Ordinal) { "acct-w52" });
            Assert.Equal(PlaintextLocalTaskRecoveryDisposition.ReadyForReviewedMigration, plan.Disposition);
            Assert.False(plan.MutatedDisk);
            Assert.Equal(1, plan.VerifiedTaskCount);

            await File.WriteAllBytesAsync(dbPath + "-journal", [0x01, 0x02]);
            var postGuard = taskStore.EvaluatePostTerminalRollbackJournalGuard();
            Assert.Equal(PlaintextLocalTaskRecoveryDisposition.HeldRollbackJournalPresent, postGuard.Disposition);
            Assert.True(postGuard.HasRollbackJournal);
            Assert.False(postGuard.MutatedDisk);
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
        var path = Path.Combine(AppContext.BaseDirectory, ".w52-scratch", $"{prefix}{Guid.NewGuid():N}");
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
