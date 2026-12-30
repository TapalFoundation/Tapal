// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using Microsoft.Extensions.DependencyInjection;
using Tapal.App.Composition;
using Tapal.App.Services;
using Tapal.App.ViewModels;
using Tapal.Bootstrap;

namespace Tapal.UiTests;

public sealed class Wave36OwnershipAndCustodyEndTests
{
    [Fact]
    public async Task AppCompositionRoot_resolves_all_Wave36_singletons_and_enforces_custody_invariants()
    {
        var root = Path.Combine("/private/tmp", $"tapal-w36-ui-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var actor = new StatusPresentationHeadlessActor();
        try
        {
            await using var services = await ExecuteOnActorAsync(actor, () => AppCompositionRoot.Build(
                root,
                prefersReducedMotion: false,
                prefersDarkTheme: false,
                liveUiPresentationActor: false,
                headlessPresentationActor: actor.Binding,
                mcpPresentationHost: actor));

            var transitionCustody = services.GetRequiredService<TapalSearchAndReturnTransitionCustodyService>();
            var lifetimeStop = services.GetRequiredService<TapalLifetimeAndStopRosterCustodyService>();
            var filesPayload = services.GetRequiredService<TapalFilesIncarnationAndPayloadCustodyService>();
            var moveRulesNotify = services.GetRequiredService<TapalMoveRulesAndNotificationOwnershipService>();
            var attachmentExportSound = services.GetRequiredService<TapalAttachmentExportAndSoundCustodyService>();
            var vm = await ExecuteOnActorAsync(actor, () => services.GetRequiredService<MainWindowViewModel>());

            // 1. L3270 + L3275: Search / Return composite transition & Save/Reset synchronous callback refusal.
            var w1 = transitionCustody.CapturePreStartingWitness(10, "acct-1", "inbox", "Focus", "budget", "all", 3, 7, true);
            var wSame = w1;
            var wSupersededIntent = w1 with { SearchFieldIntentRevision = 4 };
            var wSupersededMode = w1 with { InboxMode = "Grouped" };
            Assert.True(transitionCustody.EvaluateCompositeTransitionContinuation(w1, wSame, ownedAdvanceOnly: true, hostIsReady: true).IsAdmitted);
            Assert.False(transitionCustody.EvaluateCompositeTransitionContinuation(w1, wSupersededIntent, ownedAdvanceOnly: true, hostIsReady: true).IsAdmitted);
            Assert.False(transitionCustody.EvaluateCompositeTransitionContinuation(w1, wSupersededMode, ownedAdvanceOnly: true, hostIsReady: true).IsAdmitted);
            await ExecuteOnActorAsync(actor, () =>
            {
                Assert.False(vm.EvaluateMailCompositeTransition(w1, wSame).IsAdmitted); // VM not initialized in bare Build
                return true;
            });

            var syncRefusal = transitionCustody.AdmitSaveOrResetRequest(
                insideSynchronousStartingOrNotifyCallback: true,
                hasValidHostOrUnboundPublisher: true,
                coreReachedPreparedStartBarrier: true,
                pendingAccountKeysCount: 1);
            Assert.False(syncRefusal.IsAdmitted());
            Assert.True(syncRefusal.EnteredInsideSynchronousCallback);

            var uncertainHold = transitionCustody.SettleModeOrReturnReceipt(
                presentedCommitOrdinal: 4,
                latestCommittedOrdinal: 5,
                priorSaveMovedBeforeFailureWithoutConfirm: true,
                currentCommitFromSameSerialPump: false,
                canCurrentMailModuleReceive: true);
            Assert.False(uncertainHold.IsSettled);
            Assert.True(uncertainHold.EffectUnconfirmed);
            Assert.True(uncertainHold.HoldPreviousPresentationUntilFreshCommit);

            var settledSamePump = transitionCustody.SettleModeOrReturnReceipt(4, 5, true, true, true);
            Assert.True(settledSamePump.IsSettled);
            Assert.Equal(5, settledSamePump.CommittedOrdinal);

            // 2. L1044 + L1114 + L1119 + L1127 + L1137: Lifetime & Stop Roster custody.
            Assert.True(lifetimeStop.AdmitBoundedSmartAddressRead(7, isDisposing: false, hasOwnedCloseToken: true).IsAdmitted);
            Assert.False(lifetimeStop.AdmitBoundedSmartAddressRead(8, isDisposing: false, hasOwnedCloseToken: true).IsAdmitted);
            Assert.False(lifetimeStop.AdmitBoundedSmartAddressRead(0, isDisposing: true, hasOwnedCloseToken: true).IsAdmitted);

            await ExecuteOnActorAsync(actor, () =>
            {
                Assert.True(vm.VerifyStopRosterCommonIncarnation("acct-1",
                    [("t-1", "acct-1", "inc-a"), ("t-2", "acct-1", "inc-a")]).CanOfferJournalStop);
                Assert.False(vm.VerifyStopRosterCommonIncarnation("acct-1",
                    [("t-1", "acct-1", "inc-a"), ("t-2", "acct-1", "inc-b")]).CanOfferJournalStop);
                Assert.False(vm.VerifyStopRosterCommonIncarnation("acct-1",
                    [("t-1", "acct-1", null)]).CanOfferJournalStop);
                Assert.True(vm.VerifyFilesAttachmentRowEffectAdmission(true, "row-1", "row-1", 2, 2).IsEffectAuthorized);
                Assert.False(vm.VerifyFilesAttachmentRowEffectAdmission(true, null, null, 2, 2).IsEffectAuthorized);
                Assert.False(vm.VerifyFilesAttachmentRowEffectAdmission(true, "row-1", "row-2", 2, 2).IsEffectAuthorized);
                var vmMoveSettlement = vm.SettleExplicitMoveRefreshOutcome(4, true, 1, finalRefreshSucceeded: false, publicationOwnerCurrent: true);
                Assert.Equal(4, vmMoveSettlement.AcknowledgedMoves);
                Assert.True(vmMoveSettlement.UndoAvailable);
                Assert.True(vmMoveSettlement.ViewUnconfirmedDisclosed);
                Assert.False(vmMoveSettlement.ReplayedMoves);
                Assert.True(vm.EvaluateRecoveryRestoreHeadlineOwnership(5, 5, 1, false, "recovery.restored").IsOperationOwnedHeadlineAdmitted);
                Assert.True(vm.EvaluateRecoveryRestoreHeadlineOwnership(5, 5, 3, false, "recovery.restored").PreventedRecursiveResetCycle);
                Assert.False(vm.EvaluateRecoveryRestoreHeadlineOwnership(5, 5, 0, true, "recovery.restored").IsOperationOwnedHeadlineAdmitted);
                return true;
            });

            Assert.False(lifetimeStop.AdvanceStopProducerAndPublicationSequence(false, false, true, false, false).OverallCompletionSignaled);
            Assert.False(lifetimeStop.AdvanceStopProducerAndPublicationSequence(true, true, true, true, true).AvoidedActorSelfDrain);
            Assert.True(lifetimeStop.AdvanceStopProducerAndPublicationSequence(true, true, true, true, false).OverallCompletionSignaled);

            var now = new DateTimeOffset(2026, 12, 22, 12, 0, 0, TimeSpan.Zero);
            var oldCreated = now.AddDays(-95);
            var retainedPass = lifetimeStop.EvaluateRetentionAndPreclaimAdmission(
                now,
                [(oldCreated, oldCreated.AddMinutes(1), oldCreated.AddSeconds(-5), true)],
                currentIncarnationCount: 5,
                currentGlobalCount: 10,
                maxIncarnationCap: 5,
                maxGlobalCap: 20,
                priorRetirementCommitAmbiguous: false);
            Assert.True(retainedPass.IsAdmitted);
            Assert.Equal(1, retainedPass.RetiredCompleteRosters);
            Assert.Equal(4, retainedPass.RemainingPerIncarnationCount);

            var futureIssuerRefusal = lifetimeStop.EvaluateRetentionAndPreclaimAdmission(
                now,
                [(oldCreated, oldCreated, oldCreated.AddMinutes(1), true)],
                currentIncarnationCount: 1,
                currentGlobalCount: 1,
                maxIncarnationCap: 10,
                maxGlobalCap: 20,
                priorRetirementCommitAmbiguous: false);
            Assert.False(futureIssuerRefusal.IsAdmitted);

            Assert.False(lifetimeStop.EvaluateUnclaimedSlotExpiryEligibility("op-1", 2, false, true, true).CanAllowNormalExpiry);
            Assert.True(lifetimeStop.EvaluateUnclaimedSlotExpiryEligibility("op-1", 2, true, true, false).CanAllowNormalExpiry);

            // 3. L1212 + L1226 + L1231 + L3483: Files incarnation, FTS invalidation, rearm & returned payloads.
            Assert.True(filesPayload.VerifyAttachmentRowIncarnationForEffect(true, "row-1", "row-1", 2, 2).IsEffectAuthorized);

            Assert.True(filesPayload.ValidateFilesCohortAcrossPageAdvance(11, 11, true, true, 500).IsCrossPageCohortValid);
            Assert.False(filesPayload.ValidateFilesCohortAcrossPageAdvance(11, 12, true, true, 500).IsCrossPageCohortValid);
            Assert.False(filesPayload.ValidateFilesCohortAcrossPageAdvance(11, 11, false, true, 500).IsCrossPageCohortValid);
            Assert.True(filesPayload.ValidateFilesCohortAcrossPageAdvance(11, 11, true, true, (long)int.MaxValue + 1).OverflowDetected);

            Assert.False(filesPayload.EvaluateFilesTicketRearmAfterRouteOrVisibilityChange(5, 5, true, true, true, false).IsAdmitted);
            Assert.True(filesPayload.EvaluateFilesTicketRearmAfterRouteOrVisibilityChange(5, 5, true, true, true, true).IsAdmitted);

            var payloadBarrier = filesPayload.EvaluateReturnedPayloadTransferAndShutdownBarrier(true, true, false, 1);
            Assert.False(payloadBarrier.CanClearWriterOwnedBuffer);
            Assert.False(payloadBarrier.PostUiPreLowerBarrierReady);
            Assert.Equal(1, payloadBarrier.UnjoinedNestedChildCount);
            Assert.True(filesPayload.EvaluateReturnedPayloadTransferAndShutdownBarrier(true, true, true, 0).PostUiPreLowerBarrierReady);

            // 4. L1295 + L2153 + L2215 + L2227 + L2698: Explicit move, Notification snapshot, Rules CAS, Delete lifecycle.
            var moveSettlement = moveRulesNotify.SettleExplicitFolderMoveWithRefreshResult(4, true, 1, finalMailboxRefreshSucceeded: false, publicationOwnerStillCurrent: true);
            Assert.Equal(4, moveSettlement.AcknowledgedMoves);
            Assert.True(moveSettlement.UndoAvailable);
            Assert.True(moveSettlement.ViewUnconfirmedDisclosed);
            Assert.False(moveSettlement.ReplayedMoves);

            Assert.True(moveRulesNotify.ResolveNotificationAccountPolicySnapshot("   ", false, false, true, false).RejectedWhitespaceOnlyAccountId);
            Assert.False(moveRulesNotify.ResolveNotificationAccountPolicySnapshot("acct-1", true, false, false, true).IsConsistentSnapshot);
            var localIso = moveRulesNotify.ResolveNotificationAccountPolicySnapshot("acct-local", true, false, true, true);
            Assert.True(localIso.IsConsistentSnapshot);
            Assert.Equal("LocalAccountIsolatedNoGlobalInherit", localIso.EffectivePolicyScope);

            Assert.False(moveRulesNotify.EvaluateRulesCrossIngressAndDraftCustody(true, false, true, true, false, 1, 2).IsAdmitted);
            Assert.False(moveRulesNotify.EvaluateRulesCrossIngressAndDraftCustody(true, false, true, true, true, 2, 2).CanCopyAsNewOrRebaseSameId);
            Assert.True(moveRulesNotify.EvaluateRulesCrossIngressAndDraftCustody(true, false, true, true, false, 2, 2).CanCopyAsNewOrRebaseSameId);

            Assert.False(moveRulesNotify.ClassifyAdmittedDeleteMoveLifecycle(true, false, false, false, false, false).IsJoinedOnExit);
            Assert.Equal("QueuedOfflinePendingProvider", moveRulesNotify.ClassifyAdmittedDeleteMoveLifecycle(false, false, true, false, true, false).ClassifiedOutcome);

            // 5. L2037 + L2045 + L2064 + L2094 + L2752 + L3409: Attachment, export save, sound library & reply deadline recovery.
            var nonlocalGrant = attachmentExportSound.ClassifyAcceptedStorageSource(true, false, true);
            Assert.True(nonlocalGrant.IsAdmitted);
            Assert.True(nonlocalGrant.DistinctFromTypedPath);
            Assert.Equal("NonlocalStreamGranted", nonlocalGrant.AccessClassification);
            Assert.False(attachmentExportSound.ClassifyAcceptedStorageSource(true, false, false).IsAdmitted);

            var staleNotice = attachmentExportSound.BuildStaleAcceptedOrTypedOutcomeNotice(3, 4, true, false, 1, 2);
            Assert.True(staleNotice.ShouldPublishToNoticeList);
            Assert.True(staleNotice.PathFree);
            Assert.False(staleNotice.WroteGlobalStatusOnSupersededDraft);

            Assert.True(attachmentExportSound.AdmitRecoveryRestoreHeadline(5, 5, 1, false, "recovery.restored").IsOperationOwnedHeadlineAdmitted);

            Assert.True(attachmentExportSound.VerifyCalendarExportSaveCopy(true, true, true, false).IsVerifiedSuccess);
            Assert.False(attachmentExportSound.VerifyCalendarExportSaveCopy(true, false, true, false).IsVerifiedSuccess);
            Assert.False(attachmentExportSound.VerifyCalendarExportSaveCopy(true, true, true, true).PathFreeCopyPreserved);

            Assert.False(attachmentExportSound.AdmitImportedSoundAsset("abcd", 1024, 8, 1024, false, false, true, true).IsAdmitted);
            Assert.True(attachmentExportSound.AdmitImportedSoundAsset("abcd", 1024, 8, 1024, false, true, true, true).ReusedExistingBytes);
            Assert.False(attachmentExportSound.AdmitImportedSoundAsset("abcd", 1024, 1, 1024, true, false, true, true).IsAdmitted);

            var inertRestore = attachmentExportSound.EvaluateReplyDeadlineProtectedRecovery(true, true, true, false, false, 50);
            Assert.True(inertRestore.RestoredInertRequiresFreshReobservation);
            Assert.False(inertRestore.CanConsumeCheckpointOnCancelOrClose);
            var activeReobserved = attachmentExportSound.EvaluateReplyDeadlineProtectedRecovery(true, true, true, true, true, 50);
            Assert.False(activeReobserved.RestoredInertRequiresFreshReobservation);
            Assert.True(activeReobserved.CanConsumeCheckpointOnCancelOrClose);
        }
        finally
        {
            await actor.CloseAdmission();
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    private static async Task<T> ExecuteOnActorAsync<T>(StatusPresentationHeadlessActor host, Func<T> action)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var submission = host.TrySubmitNormal(() =>
        {
            try { tcs.SetResult(action()); }
            catch (Exception ex) { tcs.SetException(ex); }
        });
        if (submission.Admission != StatusActorAdmission.Accepted || submission.Receipt is null)
        {
            throw new InvalidOperationException($"Headless actor refused turn: {submission.Admission}");
        }

        Assert.Equal(StatusActorTurnOutcome.Completed, await submission.Receipt.Settlement);
        return await tcs.Task;
    }
}

file static class ModeReceiptSettlementVerdictExtensions
{
    public static bool IsAdmitted(this ModeReceiptSettlementVerdict verdict) =>
        verdict.IsSettled && !verdict.EnteredInsideSynchronousCallback;
}
