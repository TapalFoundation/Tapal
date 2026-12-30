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
using Xunit;

namespace Tapal.IntegrationTests;

public sealed class Wave47CleaningAndEmlRecoveryIntegrationTests
{
    static Wave47CleaningAndEmlRecoveryIntegrationTests()
    {
        SqliteRuntime.Initialize();
    }

    // Requirement L1330: non-exact-move Cleaning actions admit durable active intents, prevent overlapping
    // concurrent scopes before mutation, cleanly retire confirmed batches across restart, and retain
    // active-intent overlap holds across restart when outcomes remain EffectUnconfirmed.
    [Fact]
    public async Task Cleaning_batch_intent_admission_finalization_and_unconfirmed_retention_across_restart_L1330()
    {
        var root = Path.Combine(
            AppContext.BaseDirectory,
            ".w47-scratch",
            $"tapal-w47-int-clean-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var platform = new LocalDevelopmentPlatformServices(root, false, false);
            var store = new CleaningOperationBatchStore(platform);
            var now = new DateTimeOffset(2026, 12, 23, 15, 30, 0, TimeSpan.Zero);

            var operations = new (string OperationKind, string ActionKey, string ActionLabel)[]
            {
                (nameof(MessageOperationKind.Archive), "archive", "Archive"),
                (nameof(MessageOperationKind.Move), "junk", "Move to Junk"),
                (nameof(MessageOperationKind.Delete), "trash", "Move to Trash"),
                (nameof(MessageOperationKind.MarkRead), "mark-read", "Mark as read"),
                (nameof(MessageOperationKind.ApplyLabel), "label", "Apply label"),
                ("SafeSender", "safe-sender", "Mark safe sender")
            };

            for (var index = 0; index < operations.Length; index++)
            {
                var (operationKind, actionKey, actionLabel) = operations[index];
                var batchId = Guid.NewGuid().ToString("N");
                var msgId = $"msg-w47-clean-{index}";
                var intent = new CleaningOperationBatchActiveIntent(
                    Id: batchId,
                    AdmittedAtUtc: now.AddSeconds(index),
                    GroupId: $"group-w47-{index}",
                    GroupTitle: $"Cleaning Group {index}",
                    ActionKey: actionKey,
                    ActionLabel: actionLabel,
                    Items:
                    [
                        new CleaningOperationBatchIntentItem(
                            AccountId: "acct-w47-clean",
                            MessageId: msgId,
                            OperationKind: operationKind,
                            TargetFolderId: null,
                            TargetLabelId: null,
                            TargetProviderPath: null,
                            TargetDisplayName: null)
                    ],
                    SenderAddresses: []);

                var admitted = await store.AdmitNewAsync(intent, CancellationToken.None);
                Assert.Equal(batchId, admitted.Id);

                // Overlapping scope must fail closed prior to any mutation.
                var overlapping = intent with { Id = Guid.NewGuid().ToString("N") };
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    store.AdmitNewAsync(overlapping, CancellationToken.None));

                var finalized = await store.FinalizeAdmittedAsync(
                    new CleaningOperationBatchRecord(
                        Id: batchId,
                        StartedAtUtc: intent.AdmittedAtUtc,
                        CompletedAtUtc: intent.AdmittedAtUtc.AddSeconds(2),
                        GroupId: intent.GroupId,
                        GroupTitle: intent.GroupTitle,
                        ActionKey: intent.ActionKey,
                        ActionLabel: intent.ActionLabel,
                        State: CleaningOperationBatchState.Completed,
                        RequestedCount: 1,
                        CompletedCount: 1,
                        SkippedCount: 0,
                        FailedCount: 0,
                        Items:
                        [
                            new CleaningOperationBatchItem(
                                msgId,
                                "acct-w47-clean",
                                operationKind,
                                CleaningOperationItemState.CompletedLocalOnly,
                                $"{actionLabel} committed locally.",
                                null)
                        ]),
                    CancellationToken.None);

                Assert.Equal(CleaningOperationBatchState.Completed, finalized.State);

                // Re-open fresh store after simulated restart: clean batch retires active intent and persists history.
                store = new CleaningOperationBatchStore(platform);
                Assert.Null(await store.ReadActiveIntentAsync(batchId, CancellationToken.None));
                var activeAfterClean = await store.ListActiveIntentsAsync(CancellationToken.None);
                Assert.DoesNotContain(activeAfterClean, active => active.Id == batchId);
                var recent = await store.ListRecentAsync(CancellationToken.None);
                Assert.Contains(recent, record => record.Id == batchId && record.State == CleaningOperationBatchState.Completed);
            }

            // Unconfirmed outcome must retain the active intent hold across restart and reject overlapping admission.
            var heldBatchId = Guid.NewGuid().ToString("N");
            var heldMsgId = "msg-w47-unconfirmed";
            var heldIntent = new CleaningOperationBatchActiveIntent(
                Id: heldBatchId,
                AdmittedAtUtc: now.AddMinutes(5),
                GroupId: "group-w47-held",
                GroupTitle: "Held Group",
                ActionKey: "mark-read",
                ActionLabel: "Mark as read",
                Items:
                [
                    new CleaningOperationBatchIntentItem(
                        AccountId: "acct-w47-clean",
                        MessageId: heldMsgId,
                        OperationKind: nameof(MessageOperationKind.MarkRead),
                        TargetFolderId: null,
                        TargetLabelId: null,
                        TargetProviderPath: null,
                        TargetDisplayName: null)
                ],
                SenderAddresses: []);

            await store.AdmitNewAsync(heldIntent, CancellationToken.None);
            var unconfirmedRecord = await store.FinalizeAdmittedAsync(
                new CleaningOperationBatchRecord(
                    Id: heldBatchId,
                    StartedAtUtc: heldIntent.AdmittedAtUtc,
                    CompletedAtUtc: heldIntent.AdmittedAtUtc.AddSeconds(3),
                    GroupId: heldIntent.GroupId,
                    GroupTitle: heldIntent.GroupTitle,
                    ActionKey: heldIntent.ActionKey,
                    ActionLabel: heldIntent.ActionLabel,
                    State: CleaningOperationBatchState.Partial,
                    RequestedCount: 1,
                    CompletedCount: 0,
                    SkippedCount: 0,
                    FailedCount: 0,
                    Items:
                    [
                        new CleaningOperationBatchItem(
                            heldMsgId,
                            "acct-w47-clean",
                            nameof(MessageOperationKind.MarkRead),
                            CleaningOperationItemState.EffectUnconfirmed,
                            "Mark-read outcome could not be confirmed.",
                            null)
                    ])
                {
                    UnconfirmedCount = 1
                },
                CancellationToken.None);

            Assert.Equal(CleaningOperationBatchState.Partial, unconfirmedRecord.State);
            Assert.Equal(1, unconfirmedRecord.UnconfirmedCount);

            var restartedAfterHold = new CleaningOperationBatchStore(platform);
            var retainedHold = await restartedAfterHold.ReadActiveIntentAsync(heldBatchId, CancellationToken.None);
            Assert.NotNull(retainedHold);
            Assert.Equal(heldBatchId, retainedHold!.Id);

            var overlappingHeldScope = heldIntent with { Id = Guid.NewGuid().ToString("N") };
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                restartedAfterHold.AdmitNewAsync(overlappingHeldScope, CancellationToken.None));
        }
        finally
        {
            TryDelete(root);
        }
    }

    // Requirement L2051: TapalSelectedOriginalEmlRecoveryService.RecoverToPrivateFileGuardedAsync binds
    // SQLite 0084 witnesses, serializes gate/move publication, writes 0600 exact MIME bytes, and leaves
    // zero destination or .tmp files on closed gate, stale witness, canceled stream, or ceiling excess.
    [Fact]
    public async Task Selected_original_eml_guarded_recovery_with_sqlite_0084_witness_enforces_no_partial_file_L2051()
    {
        var root = Path.Combine(
            AppContext.BaseDirectory,
            ".w47-scratch",
            $"tapal-w47-int-eml-{Guid.NewGuid():N}");
        var exportDir = Path.Combine(root, "exports");
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(exportDir);

        try
        {
            using var fixture = StoreFixture.Create(Path.Combine(root, "store"));
            await fixture.Store.InitializeAsync(CancellationToken.None);

            const string accountId = "acct-w47-eml";
            var incarnation = Guid.NewGuid().ToString("N");
            await fixture.Store.UpsertAccountAsync(
                new MailAccount(accountId, "EML Owner", "eml@example.test", MailProviderKind.ImapSmtp, true)
                {
                    AccountIncarnationId = incarnation
                },
                CancellationToken.None);
            await fixture.Store.UpsertFoldersAsync(
                [new MailFolder("folder-w47-inbox", accountId, "Inbox", WellKnownFolder.Inbox, "INBOX", 1, 1)],
                CancellationToken.None);

            const string msgId = "msg-w47-eml-1";
            var summary = new MailMessageSummary(
                Id: msgId,
                AccountId: accountId,
                FolderId: "folder-w47-inbox",
                From: "sender@example.test",
                To: ["eml@example.test"],
                Cc: [],
                Subject: "Original MIME Custody Check",
                BodyPreview: "Preview of original MIME message.",
                Date: new DateTimeOffset(2026, 12, 23, 15, 0, 0, TimeSpan.Zero),
                IsRead: false,
                IsFlagged: false,
                HasAttachments: false,
                ThreadId: "thread-w47-eml",
                ProviderMessageId: "pid-w47-eml-1");
            const string rawMimeText = "Message-ID: <w47-eml-1@example.test>\r\nSubject: Original MIME Custody Check\r\nContent-Type: text/plain; charset=utf-8\r\n\r\nExact raw MIME body bytes.\r\n";
            var rawMimeBytes = Encoding.UTF8.GetBytes(rawMimeText);

            await fixture.Store.UpsertMessageAsync(
                new MailMessage(summary, "Exact raw MIME body bytes.", "<p>Exact raw MIME body bytes.</p>", [], [], false),
                rawMimeStorageKey: null,
                CancellationToken.None);
            await fixture.Store.SaveRawMimeAsync(msgId, new MemoryStream(rawMimeBytes), CancellationToken.None);

            var stored = Assert.IsType<MailMessage>(await fixture.Store.ReadMessageAsync(msgId, CancellationToken.None));
            var token0084 = stored.Summary.LocalIncarnationToken!;
            var snapshot = Assert.IsType<MailReaderSnapshot>(await fixture.Store.ReadSelectedMessageSnapshotAsync(
                accountId, msgId, token0084, 64 * 1024, CancellationToken.None));
            Assert.False(string.IsNullOrWhiteSpace(snapshot.RawPointerWitness));

            var source = new SelectedOriginalMessageSource(accountId, incarnation, msgId, token0084);
            var streamBuffer = new MemoryStream();
            var streamResult = await fixture.Store.StreamOriginalSelectedRawMimeAsync(
                source, snapshot.RawPointerWitness!, streamBuffer, CancellationToken.None);
            Assert.Equal(SelectedOriginalRawMimeStreamStatus.Complete, streamResult.Status);
            Assert.Equal(rawMimeBytes, streamBuffer.ToArray());

            var witness = new SelectedOriginalEmlWitness(
                accountId, msgId, token0084, snapshot.RawPointerWitness!, IsLegacyPlaintext: false);
            var recovery = new TapalSelectedOriginalEmlRecoveryService();
            var gate = new object();

            // 1. Valid witness + open gate publishes exact bytes at 0600 with SHA-256 and zero leftover .tmp files.
            var validDest = Path.Combine(exportDir, "valid-original.eml");
            var beforeInLock = false;
            var afterInLock = false;
            streamBuffer.Position = 0;
            var validOutcome = await recovery.RecoverToPrivateFileGuardedAsync(
                witness,
                witness,
                streamBuffer,
                validDest,
                configuredCeilingBytes: null,
                publicationGate: gate,
                canPublish: () => Monitor.IsEntered(gate),
                beforeMove: () => beforeInLock = Monitor.IsEntered(gate) && !File.Exists(validDest),
                afterMove: () => afterInLock = Monitor.IsEntered(gate) && File.Exists(validDest),
                cancellationToken: CancellationToken.None);

            Assert.True(validOutcome.IsPublished);
            Assert.True(beforeInLock);
            Assert.True(afterInLock);
            Assert.Equal(rawMimeBytes.LongLength, validOutcome.BytesWritten);
            Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(rawMimeBytes)), validOutcome.Sha256Hex);
            Assert.Equal(rawMimeBytes, await File.ReadAllBytesAsync(validDest));
            if (!OperatingSystem.IsWindows())
            {
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(validDest));
            }
            Assert.Empty(Directory.GetFiles(exportDir, "*.tmp", SearchOption.AllDirectories));

            // 2. Closed publication gate leaves zero destination or temp files.
            var closedDest = Path.Combine(exportDir, "closed-gate.eml");
            streamBuffer.Position = 0;
            var closedOutcome = await recovery.RecoverToPrivateFileGuardedAsync(
                witness, witness, streamBuffer, closedDest, null, gate,
                canPublish: () => false, cancellationToken: CancellationToken.None);
            Assert.False(closedOutcome.IsPublished);
            Assert.False(File.Exists(closedDest));
            Assert.Empty(Directory.GetFiles(exportDir, "*.tmp", SearchOption.AllDirectories));

            // 3. Stale 0084 witness leaves zero destination or temp files.
            var staleDest = Path.Combine(exportDir, "stale-witness.eml");
            var staleStoreWitness = witness with { MessageIncarnationToken0084 = Guid.NewGuid().ToString("N") };
            streamBuffer.Position = 0;
            var staleOutcome = await recovery.RecoverToPrivateFileGuardedAsync(
                witness, staleStoreWitness, streamBuffer, staleDest, null, gate,
                canPublish: () => true, cancellationToken: CancellationToken.None);
            Assert.False(staleOutcome.IsPublished);
            Assert.False(File.Exists(staleDest));
            Assert.Empty(Directory.GetFiles(exportDir, "*.tmp", SearchOption.AllDirectories));

            // 4a. Pre-canceled CancellationToken throws before touching disk and leaves zero destination/temp files.
            var preCanceledDest = Path.Combine(exportDir, "pre-canceled.eml");
            using var preCts = new CancellationTokenSource();
            preCts.Cancel();
            streamBuffer.Position = 0;
            await Assert.ThrowsAsync<OperationCanceledException>(() => recovery.RecoverToPrivateFileGuardedAsync(
                witness, witness, streamBuffer, preCanceledDest, null, gate,
                canPublish: () => true, cancellationToken: preCts.Token));
            Assert.False(File.Exists(preCanceledDest));
            Assert.Empty(Directory.GetFiles(exportDir, "*.tmp", SearchOption.AllDirectories));

            // 4b. Mid-stream cancellation returns IsPublished == false and cleans up any partial temp file.
            var midCanceledDest = Path.Combine(exportDir, "mid-canceled.eml");
            using var midCts = new CancellationTokenSource();
            using var cancelingStream = new CancelingAfterFirstReadStream(rawMimeBytes, midCts);
            var midCanceledOutcome = await recovery.RecoverToPrivateFileGuardedAsync(
                witness, witness, cancelingStream, midCanceledDest, null, gate,
                canPublish: () => true, cancellationToken: midCts.Token);
            Assert.False(midCanceledOutcome.IsPublished);
            Assert.False(File.Exists(midCanceledDest));
            Assert.Empty(Directory.GetFiles(exportDir, "*.tmp", SearchOption.AllDirectories));

            // 5. Over-ceiling stream refuses without publishing a partial file or leaving temp artifacts.
            var overCeilingDest = Path.Combine(exportDir, "over-ceiling.eml");
            streamBuffer.Position = 0;
            var overCeilingOutcome = await recovery.RecoverToPrivateFileGuardedAsync(
                witness, witness, streamBuffer, overCeilingDest, configuredCeilingBytes: 10, gate,
                canPublish: () => true, cancellationToken: CancellationToken.None);
            Assert.False(overCeilingOutcome.IsPublished);
            Assert.False(File.Exists(overCeilingDest));
            Assert.Empty(Directory.GetFiles(exportDir, "*.tmp", SearchOption.AllDirectories));
        }
        finally
        {
            TryDelete(root);
        }
    }

    private sealed class CancelingAfterFirstReadStream(byte[] payload, CancellationTokenSource cts) : Stream
    {
        private int offset;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => payload.Length;
        public override long Position { get => offset; set => throw new NotSupportedException(); }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (offset > 0)
            {
                cts.Cancel();
                cancellationToken.ThrowIfCancellationRequested();
                return ValueTask.FromResult(0);
            }

            var chunk = Math.Min(8, Math.Min(buffer.Length, payload.Length));
            payload.AsMemory(0, chunk).CopyTo(buffer);
            offset += chunk;
            cts.Cancel();
            return ValueTask.FromResult(chunk);
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() { }
    }

    private sealed class StoreFixture : IDisposable
    {
        private StoreFixture(string root, SqliteLocalMailStore store)
        {
            Root = root;
            Store = store;
        }

        public string Root { get; }
        public SqliteLocalMailStore Store { get; }

        public static StoreFixture Create(string root)
        {
            Directory.CreateDirectory(root);
            var dbPath = Path.Combine(root, "tapal.db");
            return new StoreFixture(
                root,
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
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
