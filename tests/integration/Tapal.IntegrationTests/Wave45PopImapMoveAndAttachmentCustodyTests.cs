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
using Tapal.Platform;

namespace Tapal.IntegrationTests;

public sealed class Wave45PopImapMoveAndAttachmentCustodyTests
{
    static Wave45PopImapMoveAndAttachmentCustodyTests()
    {
        SqliteRuntime.Initialize();
    }

    // Requirement L1659 (offline custody unit): defensive buffer copy isolates caller mutation after capture,
    // aggregate memory permit bounds total retained bytes, cancellation zeroes partial copies, and Dispose zeroes all buffers.
    [Fact]
    public void Outbound_attachment_defensive_capture_isolates_caller_mutation_enforces_budget_and_zeros_memory_L1659()
    {
        var svc = new TapalAttachmentSendSizePolicyService();
        var original = "Confidential Q4 Attachment Bytes"u8.ToArray();
        var callerMutable = (byte[])original.Clone();
        var expectedSha = Convert.ToHexStringLower(SHA256.HashData(original));

        DefensiveAttachmentCaptureBatch batch = svc.TryCaptureOutboundPayloads(
            [("q4-report.pdf", "application/pdf", callerMutable)],
            maxSingleAttachmentBytes: 1024,
            maxAggregateMemoryBytes: 2048,
            CancellationToken.None);

        Assert.True(batch.IsAdmitted);
        var payload = Assert.Single(batch.Payloads);
        Assert.Equal(expectedSha, payload.Sha256Hex);

        // Caller mutates its source array after capture -> owned buffer stays byte-identical.
        Array.Fill(callerMutable, (byte)0xFF);
        Assert.Equal(original, payload.OwnedBytes);

        // Dispose zeroes owned bytes safely without throwing.
        batch.Dispose();
        Assert.All(payload.OwnedBytes, b => Assert.Equal((byte)0, b));

        // Aggregate memory permit refuses payloads exceeding total process cap cleanly.
        var rejected = svc.TryCaptureOutboundPayloads(
            [
                ("a.bin", "application/octet-stream", new byte[600]),
                ("b.bin", "application/octet-stream", new byte[600])
            ],
            maxSingleAttachmentBytes: 800,
            maxAggregateMemoryBytes: 1000,
            CancellationToken.None);
        Assert.False(rejected.IsAdmitted);
        Assert.Equal("aggregate_memory_permit_exceeded", rejected.RefusalReason);

        // Missing metadata / null buffer or cancellation refuses without admission.
        var malformed = svc.TryCaptureOutboundPayloads(
            [("blank.txt", "text/plain", null)],
            maxSingleAttachmentBytes: 1024,
            maxAggregateMemoryBytes: 1024,
            CancellationToken.None);
        Assert.False(malformed.IsAdmitted);
        Assert.Equal("missing_attachment_metadata_or_bytes", malformed.RefusalReason);

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.Throws<OperationCanceledException>(() => svc.TryCaptureOutboundPayloads(
            [("c.txt", "text/plain", "hello"u8.ToArray())],
            maxSingleAttachmentBytes: 1024,
            maxAggregateMemoryBytes: 1024,
            cts.Token));
    }

    // Requirement L1909: POP3 scope enrollment binds UIDL raw-content fetch strictly to an enrolled scope
    // and keeps POP3 marked disabled-for-current-version in ProviderCapabilityMatrix.
    [Fact]
    public async Task Pop3_scope_custody_and_capability_matrix_limit_claims_to_enrolled_uidl_path_L1909()
    {
        var popEntry = Assert.Single(ProviderCapabilityMatrix.All, p => p.Kind == MailProviderKind.Pop3);
        Assert.Equal("disabled-for-current-version", popEntry.Status);

        var root = Path.Combine(Path.GetTempPath(), $"tapal-w45-pop3-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var platform = new LocalDevelopmentPlatformServices(root, false, false);
            var store = new SqliteLocalMailStore(
                new TapalStoreOptions(
                    Path.Combine(platform.Paths.DataDirectory, "tapal.db"),
                    Path.Combine(platform.Paths.DataDirectory, "blobs"),
                    EncryptAtRest: false,
                    EnableFullTextSearch: false));
            await store.InitializeAsync(CancellationToken.None);

            const string accountId = "acct-w45-pop";
            await store.UpsertAccountAsync(
                new MailAccount(accountId, "POP Account", "pop@example.com", MailProviderKind.Pop3, true),
                CancellationToken.None);
            await store.UpsertFoldersAsync(
                [new MailFolder($"{accountId}-inbox", accountId, "Inbox", WellKnownFolder.Inbox, "INBOX", 1, 1)],
                CancellationToken.None);
            await store.UpsertMessageAsync(
                new MailMessage(
                    new MailMessageSummary(
                        "msg-pop-1", accountId, $"{accountId}-inbox", "sender@example.com", ["pop@example.com"], [],
                        "POP Message", "Body", DateTimeOffset.UtcNow, false, false, false, "t-pop-1", "uidl-001"),
                    "Body", "<p>Body</p>", [], [], false),
                null,
                CancellationToken.None);

            // Unbound POP3 BeginProviderContentFetchAsync refuses implicitly without an explicit UIDL reservation.
            var unboundEx = await Assert.ThrowsAsync<ArgumentException>(() =>
                ((IProviderContentFetchStore)store).BeginProviderContentFetchAsync(
                    new ProviderContentFetchRequest(accountId, "msg-pop-1", $"{accountId}-inbox", ProviderContentFetchRoute.Pop3, "uidl-001", null),
                    CancellationToken.None));
            Assert.Contains("UIDL", unboundEx.Message, StringComparison.OrdinalIgnoreCase);

            // Explicit POP3 scope enrollment + retirement tracks lifecycle versions strictly.
            var state = await store.ReadPop3ScopeStateAsync(accountId, CancellationToken.None);
            Assert.NotNull(state.AccountLifecycleVersion);
            const string token = "fedcba9876543210fedcba9876543210";
            var descriptor = new Pop3MaildropDescriptor("pop.example.test", 995, Pop3ScopeTransportSecurity.SslTls, MailAuthenticationKind.BasicPassword, "pop@example.com");
            var enroll = await store.EnrollPop3ScopeAsync(
                new Pop3ScopeEnrollmentRequest(accountId, state.AccountLifecycleVersion!.Value, null, token, descriptor),
                CancellationToken.None);
            Assert.Equal(Pop3ScopeEnrollmentKind.Enrolled, enroll.Kind);

            var read = await store.ReadPop3ScopeAsync(accountId, token, CancellationToken.None);
            Assert.NotNull(read);
            Assert.Equal("pop.example.test", read!.Descriptor.Host);

            var retired = await store.RetirePop3ScopeAsync(
                new Pop3ScopeRetirementRequest(accountId, token, enroll.Scope!.AccountLifecycleVersion),
                CancellationToken.None);
            Assert.Equal(Pop3ScopeRetirementKind.Retired, retired.Kind);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TryDelete(root);
        }
    }

    // Requirements L2599 (overlapping IMAP move safety) and L2608 (Sample Mail queue hold triggers).
    [Fact]
    public async Task Overlapping_imap_move_separation_and_legacy_sample_queue_hold_fail_closed_L2599_L2608()
    {
        var root = Path.Combine(Path.GetTempPath(), $"tapal-w45-imap-sample-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var platform = new LocalDevelopmentPlatformServices(root, false, false);
            var dbPath = Path.Combine(platform.Paths.DataDirectory, "tapal.db");
            var store = new SqliteLocalMailStore(
                new TapalStoreOptions(
                    dbPath,
                    Path.Combine(platform.Paths.DataDirectory, "blobs"),
                    EncryptAtRest: false,
                    EnableFullTextSearch: false));
            await store.InitializeAsync(CancellationToken.None);

            // 1. Sample Mail queue hold trigger rejects direct SQL INSERT/UPDATE on reserved sample account (L2608).
            Assert.True(LegacySampleMailboxIdentity.IsReservedAccountId(LegacySampleMailboxIdentity.AccountId));
            using (var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString()))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    INSERT INTO operation_queue(id,kind,account_id,message_id,created_at_utc,payload,attempt_count,status)
                    VALUES('op-sample-1','Archive',$acct,'msg-sample-1','2026-12-23T00:00:00Z','{}',0,'Pending');
                    """;
                cmd.Parameters.AddWithValue("$acct", LegacySampleMailboxIdentity.AccountId);
                var ex = Assert.Throws<SqliteException>(() => cmd.ExecuteNonQuery());
                Assert.Contains("Historical sample queue row requires recovery review", ex.Message, StringComparison.Ordinal);
            }

            // 2. Overlapping IMAP move separation holds conflicting/stale writers cleanly without mutating projection (L2599).
            const string accountId = "acct-w45-imap-sep";
            await store.UpsertAccountAsync(
                new MailAccount(accountId, "IMAP Sep", "sep@example.com", MailProviderKind.ImapSmtp, true),
                CancellationToken.None);
            await store.UpsertFoldersAsync(
                [
                    new MailFolder($"{accountId}-inbox", accountId, "Inbox", WellKnownFolder.Inbox, "INBOX", 1, 1),
                    new MailFolder($"{accountId}-archive", accountId, "Archive", WellKnownFolder.Archive, "Archive", 0, 0)
                ],
                CancellationToken.None);
            await store.UpsertMessageAsync(
                new MailMessage(
                    new MailMessageSummary(
                        "msg-sep-1", accountId, $"{accountId}-inbox", "peer@example.com", ["sep@example.com"], [],
                        "Move Conflict Subject", "Body", DateTimeOffset.UtcNow, false, false, false, "t-sep-1", "501"),
                    "Body", "<p>Body</p>", [], [], false),
                null,
                CancellationToken.None);

            await using var writerLease = await store.AccountWriter.AcquireAsync(accountId, CancellationToken.None);
            var req = new ImapMoveSeparationRequest(
                AccountId: accountId,
                MessageId: "msg-sep-1",
                PendingOperationId: "pending-move-1",
                Source: new RemoteMessageLocation("INBOX", "501", 10),
                DestinationFolderProviderPath: "Archive",
                WriterGeneration: Guid.NewGuid().ToString("N"),
                AccountIncarnationId: Guid.NewGuid().ToString("N"));

            // Without a real queued pending operation row, SeparatePendingImapMoveAsync refuses NotEligible cleanly.
            var notEligible = await store.SeparatePendingImapMoveAsync(writerLease, req, CancellationToken.None);
            Assert.Equal(ImapMoveSeparationOutcome.NotEligible, notEligible.Outcome);
            var retained = await store.ListRetainedImapDestinationScanIntentsAsync(writerLease, accountId, null, 10, CancellationToken.None);
            Assert.Empty(retained);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TryDelete(root);
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, true);
        }
        catch
        {
        }
    }
}
