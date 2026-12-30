// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Security.Cryptography;
using Tapal.App.Services;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Platform;

namespace Tapal.IntegrationTests;

public sealed class Wave20InboxModeAndCleaningBatchTests
{
    [Fact]
    public async Task L3139_inbox_mode_cross_instance_writes_reset_and_restart_preserve_all_account_truth()
    {
        var root = Directory.CreateTempSubdirectory("tapal-w20-inboxmode-").FullName;
        try
        {
            var platformA = new LocalDevelopmentPlatformServices(root, false, false);
            var platformB = new LocalDevelopmentPlatformServices(root, false, false);
            var serviceA = new InboxModePreferenceService(platformA);
            var serviceB = new InboxModePreferenceService(platformB);

            // Acquire two tickets against distinct accounts on two separate service instances pointing at the same file.
            var t1 = serviceA.AdmitSave("acct-case-a", InboxPresentationMode.Focus);
            var t2 = serviceB.AdmitSave("acct-case-b", InboxPresentationMode.Grouped);

            var r1Task = t1.CommitAsync();
            var r2Task = t2.CommitAsync();
            var receipts = await Task.WhenAll(r1Task, r2Task);
            Assert.All(receipts, r => Assert.Equal(InboxModeCommitStatus.Committed, r.Status));

            // External cross-process lifecycle lock blocks same-path commits until released.
            var prefPath = Path.Combine(platformA.Paths.ConfigDirectory, "inbox-mode-preferences.json");
            Task<InboxModeCommitReceipt> lockedCommitTask;
            await using (await OwnerOnlyCrossProcessFileLock.AcquireAsync(
                             prefPath,
                             CancellationToken.None,
                             lockExtension: ".lifecycle.lock"))
            {
                var blockedTicket = serviceA.AdmitSave("acct-locked", InboxPresentationMode.Focus);
                lockedCommitTask = blockedTicket.CommitAsync();
                await Task.Delay(120);
                Assert.False(lockedCommitTask.IsCompleted);
            }
            var lockedReceipt = await lockedCommitTask;
            Assert.Equal(InboxModeCommitStatus.Committed, lockedReceipt.Status);

            // Fresh instance after restart must observe BOTH accounts committed by serviceA and serviceB.
            var serviceC = new InboxModePreferenceService(new LocalDevelopmentPlatformServices(root, false, false));
            var (loaded, recovered) = await serviceC.LoadWithStatusAsync(CancellationToken.None);
            Assert.False(recovered);
            Assert.Equal(InboxPresentationMode.Focus, InboxModePreferenceService.ModeFor(loaded, "acct-case-a"));
            Assert.Equal(InboxPresentationMode.Grouped, InboxModePreferenceService.ModeFor(loaded, "acct-case-b"));

            // Reset supersedes queued/pending older saves and establishes clean Classic baseline; post-Reset save survives restart.
            var unactivatedOlder = serviceA.AdmitSave("acct-stale", InboxPresentationMode.Focus);
            var resetTicket = serviceA.AdmitReset();
            var resetReceipt = await resetTicket.CommitAsync();
            Assert.Equal(InboxModeCommitStatus.Committed, resetReceipt.Status);
            var olderReceipt = await unactivatedOlder.CommitAsync();
            Assert.Equal(InboxModeCommitStatus.Superseded, olderReceipt.Status);

            var postResetTicket = serviceB.AdmitSave("acct-after-reset", InboxPresentationMode.Focus);
            var postResetReceipt = await postResetTicket.CommitAsync();
            Assert.Equal(InboxModeCommitStatus.Committed, postResetReceipt.Status);

            var serviceAfterRestart = new InboxModePreferenceService(new LocalDevelopmentPlatformServices(root, false, false));
            var (reloaded, recoveredAfterRestart) = await serviceAfterRestart.LoadWithStatusAsync(CancellationToken.None);
            Assert.False(recoveredAfterRestart);
            Assert.Equal(InboxPresentationMode.Classic, InboxModePreferenceService.ModeFor(reloaded, "acct-case-a"));
            Assert.Equal(InboxPresentationMode.Classic, InboxModePreferenceService.ModeFor(reloaded, "acct-case-b"));
            Assert.Equal(InboxPresentationMode.Classic, InboxModePreferenceService.ModeFor(reloaded, "acct-stale"));
            Assert.Equal(InboxPresentationMode.Focus, InboxModePreferenceService.ModeFor(reloaded, "acct-after-reset"));

            await serviceA.CloseAsync();
            await serviceB.CloseAsync();
            await serviceC.CloseAsync();
            await serviceAfterRestart.CloseAsync();
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task L1142_cleaning_stage_a_unique_intent_no_replay_finalize_retire_and_v1_history_preserved()
    {
        var root = Directory.CreateTempSubdirectory("tapal-w20-stagea-").FullName;
        try
        {
            var platform = new LocalDevelopmentPlatformServices(root, false, false);
            var store = new CleaningOperationBatchStore(platform);
            var now = new DateTimeOffset(2026, 12, 17, 10, 0, 0, TimeSpan.Zero);

            // Seed historical v1 batch before new Stage A admission.
            var legacyBatch = new CleaningOperationBatchRecord(
                "legacy-v1-batch",
                now.AddHours(-2),
                now.AddHours(-2),
                "sender:legacy@example.com",
                "Legacy Newsletter",
                "archive",
                "Archive",
                CleaningOperationBatchState.Completed,
                1,
                1,
                0,
                0,
                [
                    new CleaningOperationBatchItem(
                        "msg-legacy-1",
                        "acct-1",
                        "Archive",
                        CleaningOperationItemState.CompletedLocalOnly,
                        "Archived locally.",
                        null)
                ]);
            await store.SaveAsync(legacyBatch, CancellationToken.None);

            // Admit unique active intent before any side effect.
            var batchId1 = Guid.NewGuid().ToString("N");
            var intent1 = new CleaningOperationBatchActiveIntent(
                batchId1,
                now,
                "sender:news@example.com",
                "Daily Digest",
                "archive",
                "Archive",
                [
                    new CleaningOperationBatchIntentItem(
                        "acct-1",
                        "msg-1",
                        "Archive",
                        "acct-1-archive",
                        null,
                        null,
                        "Archive")
                ],
                []);
            var firstAdmit = await store.AdmitAsync(intent1, CancellationToken.None);
            Assert.True(firstAdmit.NewlyAdmitted);
            Assert.Equal(batchId1, firstAdmit.Intent.Id);

            // Identical retained ID must NOT auto-replay (returns NewlyAdmitted == false; AdmitNewAsync holds).
            var duplicateAdmit = await store.AdmitAsync(intent1, CancellationToken.None);
            Assert.False(duplicateAdmit.NewlyAdmitted);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                store.AdmitNewAsync(intent1, CancellationToken.None));

            // New ID overlapping an unresolved row or sender scope holds fail-closed.
            var overlappingId = Guid.NewGuid().ToString("N");
            var overlappingIntent = intent1 with { Id = overlappingId };
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                store.AdmitAsync(overlappingIntent, CancellationToken.None));

            // Reload across new instance: active intent remains present before finalization.
            var crossInstanceStore = new CleaningOperationBatchStore(new LocalDevelopmentPlatformServices(root, false, false));
            var activeBeforeFinalize = await crossInstanceStore.ListActiveIntentsAsync(CancellationToken.None);
            Assert.Single(activeBeforeFinalize);
            Assert.Equal(batchId1, activeBeforeFinalize[0].Id);

            // Finalize history first, then verify intent is retired cleanly and v1 history is preserved.
            var finalizedRecord = new CleaningOperationBatchRecord(
                batchId1,
                now,
                now.AddSeconds(3),
                intent1.GroupId,
                intent1.GroupTitle,
                intent1.ActionKey,
                intent1.ActionLabel,
                CleaningOperationBatchState.Completed,
                1,
                1,
                0,
                0,
                [
                    new CleaningOperationBatchItem(
                        "msg-1",
                        "acct-1",
                        "Archive",
                        CleaningOperationItemState.CompletedLocalOnly,
                        "Archived locally.",
                        null)
                ]);
            var savedFinal = await crossInstanceStore.FinalizeAdmittedAsync(finalizedRecord, CancellationToken.None);
            Assert.Equal(batchId1, savedFinal.Id);

            var activeAfterFinalize = await store.ListActiveIntentsAsync(CancellationToken.None);
            Assert.Empty(activeAfterFinalize);

            var history = await store.ListRecentAsync(CancellationToken.None);
            Assert.Equal(2, history.Count);
            Assert.Contains(history, b => b.Id == batchId1);
            Assert.Contains(history, b => b.Id == "legacy-v1-batch");
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task L1148_cleaning_stage_d_unconfirmed_state_roundtrip_progress_and_notification_store()
    {
        var root = Directory.CreateTempSubdirectory("tapal-w20-staged-").FullName;
        try
        {
            var platform = new LocalDevelopmentPlatformServices(root, false, false);
            var store = new CleaningOperationBatchStore(platform);
            var notifications = new CleanupOutcomeNotificationStateStore(platform);
            var now = new DateTimeOffset(2026, 12, 17, 10, 15, 0, TimeSpan.Zero);

            var intentId = Guid.NewGuid().ToString("N");
            var intent = new CleaningOperationBatchActiveIntent(
                intentId,
                now,
                "sender:promo@example.com",
                "Promo Alerts",
                "archive",
                "Archive",
                [
                    new CleaningOperationBatchIntentItem("acct-1", "msg-unc-1", "Archive", "acct-1-archive", null, null, "Archive"),
                    new CleaningOperationBatchIntentItem("acct-1", "msg-ok-2", "Archive", "acct-1-archive", null, null, "Archive")
                ],
                []);
            await store.AdmitNewAsync(intent, CancellationToken.None);

            var unconfirmedRecord = new CleaningOperationBatchRecord(
                intentId,
                now,
                now.AddSeconds(2),
                intent.GroupId,
                intent.GroupTitle,
                intent.ActionKey,
                intent.ActionLabel,
                CleaningOperationBatchState.Partial,
                RequestedCount: 2,
                CompletedCount: 1,
                SkippedCount: 0,
                FailedCount: 0,
                Items:
                [
                    new CleaningOperationBatchItem(
                        "msg-unc-1",
                        "acct-1",
                        "Archive",
                        CleaningOperationItemState.EffectUnconfirmed,
                        "Commit succeeded locally; cleanup refresh interrupted without an exact queue ID.",
                        QueueOperationId: null),
                    new CleaningOperationBatchItem(
                        "msg-ok-2",
                        "acct-1",
                        "Archive",
                        CleaningOperationItemState.CompletedLocalOnly,
                        "Archived locally.",
                        QueueOperationId: null)
                ])
            {
                UnconfirmedCount = 1
            };

            await store.FinalizeAdmittedAsync(unconfirmedRecord, CancellationToken.None);

            // Because UnconfirmedCount > 0, active intent MUST stay retained (not silently retired) for review.
            var remainingIntents = await store.ListActiveIntentsAsync(CancellationToken.None);
            Assert.Single(remainingIntents);
            Assert.Equal(intentId, remainingIntents[0].Id);

            // Reload from a fresh store instance and verify UnconfirmedCount & QueueOperationId == null roundtrip.
            var reloaded = new CleaningOperationBatchStore(new LocalDevelopmentPlatformServices(root, false, false));
            var history = await reloaded.ListRecentAsync(CancellationToken.None);
            var roundtripped = Assert.Single(history, b => b.Id == intentId);
            Assert.Equal(1, roundtripped.UnconfirmedCount);
            Assert.Equal(0, roundtripped.FailedCount);
            Assert.Contains(roundtripped.Items, item =>
                item.MessageId == "msg-unc-1" &&
                item.State == CleaningOperationItemState.EffectUnconfirmed &&
                item.QueueOperationId is null);

            // Progress calculator keeps unconfirmed effects distinct from failures/resolved and disallows blind retry.
            var progress = CleaningOperationProgressCalculator.Build(roundtripped, [], now);
            Assert.Equal(1, progress.Unconfirmed);
            Assert.Equal(1, progress.ReviewCount);
            Assert.Equal(0, progress.Failed);
            Assert.Contains("unconfirmed", progress.Detail, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Do not repeat", progress.RecoveryLabel, StringComparison.OrdinalIgnoreCase);

            // CleanupOutcomeNotificationStateStore initializes baseline then surfaces NeedsReview cleanly on transition.
            var initial = await notifications.ObserveAsync([], isCompleteSnapshot: true, suppressNotifications: false, now, CancellationToken.None);
            Assert.True(initial.Persisted);

            var alert = await notifications.ObserveAsync(
                [
                    new CleanupOutcomeNotificationCandidate(
                        intentId,
                        "Promo Alerts",
                        "Archive",
                        CleanupOutcomeNotificationKind.NeedsReview,
                        RequestedCount: 2,
                        ResolvedCount: 1,
                        AttentionCount: 1,
                        AccountIds: ["acct-1"])
                ],
                isCompleteSnapshot: true,
                suppressNotifications: false,
                now.AddSeconds(5),
                CancellationToken.None);
            Assert.True(alert.Persisted);
            var surfaced = Assert.Single(alert.Pending);
            Assert.Equal(CleanupOutcomeNotificationKind.NeedsReview, surfaced.Outcome);
            Assert.Equal(1, surfaced.AttentionCount);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }
}
