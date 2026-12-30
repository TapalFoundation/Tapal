// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using Microsoft.Extensions.DependencyInjection;
using Tapal.App.Composition;
using Tapal.App.Services;
using Tapal.App.ViewModels;
using Tapal.Bootstrap;
using Tapal.Core.Domain;
using Tapal.Providers.ImapSmtp.Configuration;

namespace Tapal.UiTests;

public sealed class Wave30OwnershipAndCustodyEndTests
{
    [Fact]
    public async Task AppCompositionRoot_resolves_all_Wave30_singletons_and_verifies_backlog_policies()
    {
        var root = Path.Combine("/private/tmp", $"tapal-w30-ui-{Guid.NewGuid():N}");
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

            // 1. Verify all 12 Wave 30 singletons resolve cleanly via DI.
            var cleanupPolicy = services.GetRequiredService<TapalCleanupExclusionsPolicyService>();
            var modelRetirement = services.GetRequiredService<TapalLegacyModelRetirementPolicyService>();
            var osAiDisclosure = services.GetRequiredService<TapalOsLocalEnrichmentDisclosureService>();
            var domainStrictness = services.GetRequiredService<TapalDomainStrictnessBoundaryService>();
            var contentOwnership = services.GetRequiredService<TapalAccountContentAndImportOwnershipService>();
            var readerActions = services.GetRequiredService<TapalReaderActionsOwnershipService>();
            var labelMove = services.GetRequiredService<TapalLabelSaveAndMoveOwnershipService>();
            var rulesHelper = services.GetRequiredService<TapalRulesAndHelperOwnershipService>();
            var focusCorrection = services.GetRequiredService<TapalFocusAndCorrectionOwnershipService>();
            var runtimeGuards = services.GetRequiredService<TapalRuntimeGuardsAndTransportService>();
            var composerImport = services.GetRequiredService<TapalComposerAndImportCustodyService>();
            var queueProfile = services.GetRequiredService<TapalQueueAndProfileCustodyService>();

            // 2. L2124 + L3664/L3663 (CMP-009): legacy local-model retirement & OS local enrichment disclosure.
            var legacyDisp = modelRetirement.EvaluateLegacyReference("legacy-gguf-pref-1", isRetiredLocalPickerRoute: true);
            Assert.True(legacyDisp.PreservedReadOnlyForHistory);
            Assert.False(legacyDisp.CanTraverseOrReadWeights);
            Assert.False(legacyDisp.CanExecuteInApp);
            Assert.False(legacyDisp.CanDeleteUserFiles);

            var disclosure = osAiDisclosure.BuildDisclosure("macOS", isHardwareSupported: true, isPermissionGranted: false);
            Assert.False(disclosure.AppOwnsWeightsOrRuntime);
            Assert.True(disclosure.NormalMailRemainsUsableWithoutAi);
            Assert.False(disclosure.SilentlySwitchesToServerOrCloud);
            Assert.True(disclosure.CanDisableOrRevoke);

            // 3. L2247: Domain strictness bounds (MIME, MCP invite identity, DAV 207 REPORT).
            var mimeMissingDate = domainStrictness.ValidateMimeMessageEnvelope(2048, 4096, false, null);
            Assert.True(mimeMissingDate.IsAdmitted);
            Assert.True(mimeMissingDate.UsedExplicitMissingDateSentinel);
            Assert.False(domainStrictness.ValidateMimeMessageEnvelope(TapalDomainStrictnessBoundaryService.MaximumMimeHeaderBytes + 1, 100, true, DateTimeOffset.UtcNow).IsAdmitted);
            Assert.False(domainStrictness.ValidateOwnerBoundMcpInvite("acct-1", "", "part-1", "a@b.org").IsAdmitted);
            Assert.True(domainStrictness.ValidateOwnerBoundMcpInvite("acct-1", "inc-1", "part-1", "User@Example.org").IsAdmitted);
            Assert.False(domainStrictness.ValidateDavReportBoundary(true, "acct-1", hasCollectionCompatibility: false).IsAdmitted);

            // 4. L917 + L1128 + L1139 + L1146: Import source summary, A2-M1/P1 & LoadMessagesAsync hold/recovery.
            var importOk = contentOwnership.AdmitSourceSelectionBeforePropertyChanging("/tmp/in.eml", 7, pickerOwnsSelection: true, thunderbirdInvalidated: false);
            Assert.True(importOk.IsAdmitted);
            Assert.Equal(8, importOk.SourceGeneration);
            Assert.False(contentOwnership.AdmitSourceSelectionBeforePropertyChanging("/tmp/in.eml", 8, pickerOwnsSelection: false, thunderbirdInvalidated: false).IsAdmitted);

            Assert.False(contentOwnership.ReserveMutationEntryLease(1, detachPreviousCtsBeforeCancel: false).IsAdmitted);
            var lease = contentOwnership.ReserveMutationEntryLease(1, detachPreviousCtsBeforeCancel: true);
            Assert.True(lease.IsAdmitted);
            Assert.Equal(2, lease.StaleIntentWitness);

            Assert.True(contentOwnership.ValidateProducerFactPublication("acct-1", "acct-1", 4, 4, isDisposedOrSuperseded: false).IsPublished);
            Assert.False(contentOwnership.ValidateProducerFactPublication("acct-1", "acct-2", 4, 4, isDisposedOrSuperseded: false).IsPublished);
            Assert.True(contentOwnership.EvaluateLoadMessagesHoldRecovery(false, true, true).ShouldPreserveHold);

            // 5. L1176 + L1181 + L1229: Forward, Link Handoff, MailReaderCompletion.
            Assert.True(readerActions.AdmitForwardPreparation("a1", "a1", "me@example.org", 1, 1024, allAttachmentReadsJoined: true).IsAdmitted);
            Assert.False(readerActions.AdmitForwardPreparation("a1", "a2", "me@example.org", 1, 1024, allAttachmentReadsJoined: true).IsAdmitted);
            Assert.Equal(MessageLinkHandoffOutcomeKind.Unknown,
                readerActions.AdmitAndRecordBrowserLinkHandoff("m-1", 5, 5, "https://example.org", null).OutcomeKind);
            Assert.False(readerActions.AdmitAndRecordBrowserLinkHandoff("m-1", 5, 6, "https://example.org", true).IsAdmitted);
            Assert.False(readerActions.EvaluateReaderCompletion(true, false, false, false, 1, 1).CanMarkListReady);
            Assert.True(readerActions.EvaluateReaderCompletion(true, true, false, false, 2, 2).CanMarkListReady);

            // 6. L1248/1236 + L1269 + L1276/1274 + L1279: Label Save, Stage C/E Move & Undo, Blocked Sender refresh.
            var resolved = labelMove.ResolveLabelTargetAcrossItemsRebuild(
                "acct-a", "inc-a", "lbl-work",
                [("acct-b", "inc-b", "lbl-work"), ("acct-a", "inc-a", "lbl-work")]);
            Assert.True(resolved.IsAdmitted);
            Assert.False(resolved.UsedFirstRowFallback);
            Assert.False(labelMove.ResolveLabelTargetAcrossItemsRebuild(
                "acct-a", "inc-a", "lbl-missing",
                [("acct-b", "inc-b", "lbl-missing")]).IsAdmitted);

            var rowNoEffect = labelMove.RecordStageCRowOutcome("m-1", "tok-1", "w-1", effectCommitted: false, provenNoEffect: true, postCommitUiFaulted: true);
            Assert.True(labelMove.EvaluateStampAwareUndo(rowNoEffect, "w-1", "tok-1").ShouldRearmUndoStack);
            Assert.False(labelMove.EvaluateStampAwareUndo(rowNoEffect, "w-2", "tok-1").ShouldRearmUndoStack);

            var blk = labelMove.ClassifyBlockedSenderRefreshOutcome(4, 1, refreshResult: false, refreshFaulted: false);
            Assert.Equal(4, blk.AcknowledgedMoveCount);
            Assert.True(blk.IsViewUnconfirmed);
            Assert.False(blk.ShouldReplayMoves);

            // 7. L1328 + L1329 + L1338: Rules Ledger, McpClients actor, FileDevelopmentSecretStore cleanup truth.
            var cancelledRule = rulesHelper.ReservePreEffectSlot(10, 256, cancelledBeforeEffect: true);
            Assert.True(cancelledRule.IsAdmitted);
            Assert.True(cancelledRule.ProvenNoEffectWhenCancelledBeforeEffect);
            Assert.Equal(10, cancelledRule.ReservedSlotCount);
            Assert.True(rulesHelper.AdmitMcpClientsMutation(true, false, "headless").IsAdmitted);
            Assert.False(rulesHelper.AdmitMcpClientsMutation(false, false, "headless").IsAdmitted);

            // 8. L3243/3242 (CMP-002) + L3290: VIP-aware Focus & Inbox CAS/Undo/FutureMail gate.
            var t0 = DateTimeOffset.UtcNow;
            var vm = await ExecuteOnActorAsync(actor, () => services.GetRequiredService<MainWindowViewModel>());
            await ExecuteOnActorAsync(actor, () =>
            {
                var ordered = vm.ProjectVipAwareFocusItems(
                    [
                        new("acct-1", "m-std", false, false, false, t0.AddMinutes(5)),
                        new("acct-1", "m-vip", false, true, false, t0),
                        new("acct-1", "m-flag", true, false, false, t0.AddMinutes(-1)),
                        new("acct-other", "m-foreign", true, true, true, t0.AddMinutes(10)),
                    ],
                    "acct-1",
                    capturedViewportGeneration: 3,
                    currentViewportGeneration: 3);
                Assert.Equal(["m-flag", "m-vip", "m-std"], ordered.Select(x => x.MessageId).ToArray());

                Assert.False(vm.TryCommitInboxLocalCorrection(
                    new("acct-1", "inc-1", "m-1", "tok-1", "FutureMail", 1, 10, HasSeparateRulePreviewApproval: false), 1).IsCommitted);
                var committed = vm.TryCommitInboxLocalCorrection(
                    new("acct-1", "inc-1", "m-1", "tok-1", "ThisMessage", 1, 10, HasSeparateRulePreviewApproval: false), 1);
                Assert.True(committed.IsCommitted);
                Assert.True(committed.DurableUndoAvailable);
                Assert.Equal(2, committed.NextCasGeneration);

                // Verify extracted DTO types from MainWindowViewModel.WorkspaceCardModels.cs (L1956)
                var chip = new SearchFilterChipViewModel("from", "From", "alice@example.org");
                Assert.Contains("alice@example.org", chip.DisplayText, StringComparison.Ordinal);
                var mcp = new McpStatusViewModel("Ready", "12 tools", "stdio");
                Assert.Equal("Ready", mcp.State);
                var folderOpt = new ContactProviderFolderOptionViewModel(
                    new ContactProviderFolderOption("all", "All Contacts", "Unified", null, "All Contacts"));
                Assert.True(folderOpt.Matches(null));
                return true;
            });

            // 9. L1664 + L1837 + L1839 + L1861 + L1877: Runtime & Transport guards.
            Assert.True(runtimeGuards.EvaluateDesignPreviewRetirement(true, true, true).IsDisposedCleanly);
            Assert.False(runtimeGuards.AdmitConcurrentMimeFetch(TapalRuntimeGuardsAndTransportService.MaxSingleMimePayloadBytes + 1, 0).IsAdmitted);
            Assert.False(runtimeGuards.AdmitConcurrentMimeFetch(16 * 1024 * 1024, 120L * 1024 * 1024).IsAdmitted);
            Assert.False(runtimeGuards.ClassifyDirectMboxVariant("mboxrd").IsOriginalPreContainerWireArchive);
            Assert.False(runtimeGuards.IsMcpDescriptorSafeForDiscovery(true, false, false, false));
            Assert.True(runtimeGuards.EvaluateLoopbackMcpRequest("/mcp/", true, true).IsRequestAdmitted);
            Assert.False(runtimeGuards.EvaluateLoopbackMcpRequest("/mcp/?debug=1", true, true).IsRequestAdmitted);

            // 10. L2038 + L2046 + L2055 + L2095 + L2104: Composer & Import custody.
            var oversizedPicker = composerImport.EvaluateMaterializedPickerBatch(500);
            Assert.True(oversizedPicker.IsAdmitted);
            Assert.Equal(TapalComposerAndImportCustodyService.MaxPickerItemsPerBatch, oversizedPicker.AdmittedCount);
            Assert.Equal(500 - TapalComposerAndImportCustodyService.MaxPickerItemsPerBatch, oversizedPicker.TruncatedCount);
            Assert.False(composerImport.EvaluateRecoveryRestoreEpoch("snap-1", 1, 2, 1, 1, false).IsApplied);
            Assert.False(composerImport.AdmitComposerAttachmentCandidate(0, 0, 0, TapalComposerAndImportCustodyService.MaxPerFileBytes + 1, 0).IsAdmitted);
            Assert.False(composerImport.CanImportReloadOverwriteHeadline(1, 2));

            // 11. L2139 + L2521 + L2542 + L2551 + L2556 + L2594 + L2919 + L3227 + L3510 + L3625: Queue & Profile custody.
            var mergeRetention = queueProfile.EvaluateLegacyContactMergeDecisions([("d1", "Acct", true, false), ("d2", "acct", false, true)]);
            Assert.Equal(1, mergeRetention.PreservedAmbiguousCount);
            Assert.True(mergeRetention.PreservedLegacyV0V2Documents);

            Assert.False(queueProfile.EvaluateQueueWriteTransition(true, false, true, false).IsAdmitted);
            Assert.True(queueProfile.EvaluateQueueWriteTransition(false, false, true, true).AdmittedOnlyAsNonActionableSummary);
            Assert.True(queueProfile.AdmitSampleMailAssociationWrite(true, false));
            Assert.False(queueProfile.ClassifyLegacyContactPhotoMarker(false, out var preserveBytes));
            Assert.True(preserveBytes);

            Assert.False(vm.ValidateRightRailModulePreferenceDocument(null, ioUnavailableOrUnsafe: true, payloadMalformed: false).IsAdmitted);
            Assert.True(vm.ValidateRightRailModulePreferenceDocument(RightRailModulePreferenceService.Defaults(), false, false).IsAdmitted);
            Assert.True(queueProfile.CanExportOriginalMessageBytesNoOverwrite("acct-1", "/tmp/out.eml", destinationAlreadyExists: false));
            Assert.False(queueProfile.CanExportOriginalMessageBytesNoOverwrite("acct-1", "/tmp/out.eml", destinationAlreadyExists: true));
            Assert.False(queueProfile.EvaluateComposerCaptureStreamingBudget(TapalQueueAndProfileCustodyService.MaxProfileComposerPlaintextBytes + 1, 1024, 1).IsAdmitted);

            // Verify explicit desktop profile CLI parsing (L3510)
            var newReq = RuleProfileStartupRequest.Parse(["--create-new-profile"]);
            Assert.True(newReq!.CreateNew);
            var existingId = new string('a', 64);
            var selReq = RuleProfileStartupRequest.Parse(["--profile", existingId]);
            Assert.Equal(existingId, selReq!.ExistingProfileId);
            Assert.NotNull(cleanupPolicy);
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
