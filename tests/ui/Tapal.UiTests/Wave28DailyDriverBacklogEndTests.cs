// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Security.Cryptography;
using Microsoft.Extensions.DependencyInjection;
using Tapal.App.Composition;
using Tapal.App.Controls;
using Tapal.App.Services;
using Tapal.App.ViewModels;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.UiTests;

public sealed class Wave28DailyDriverBacklogEndTests
{
    [Fact]
    public async Task AppCompositionRoot_resolves_all_Wave28_singletons_and_exercises_typed_states_matrix_and_backlog_services()
    {
        var root = Path.Combine("/private/tmp", $"tapal-w28-di-{Guid.NewGuid():N}");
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

            Assert.NotNull(services.GetRequiredService<TapalSchemaCompatibilityRegistryService>());
            Assert.NotNull(services.GetRequiredService<TapalSelectedOriginalEmlRecoveryService>());
            Assert.NotNull(services.GetRequiredService<TapalAppWideStateMatrixService>());
            Assert.NotNull(services.GetRequiredService<TapalAutoAdvancePreferenceService>());
            Assert.NotNull(services.GetRequiredService<TapalFolderLabelOrganizationService>());
            Assert.NotNull(services.GetRequiredService<TapalMessageTrustBandService>());
            Assert.NotNull(services.GetRequiredService<TapalMessageToLocalNoteService>());
            Assert.NotNull(services.GetRequiredService<TapalInboxCorrectionAndBatchFreezeService>());
            Assert.NotNull(services.GetRequiredService<TapalCleaningSavedChoiceLifecycleService>());

            var vm = await ExecuteOnActorAsync(actor, () => services.GetRequiredService<MainWindowViewModel>());

            // 1. L900: 11 canonical §15.2-15.3 typed workflow domains.
            var overview = await ExecuteOnActorAsync(actor, () => vm.GetWorkflowTypedStateOverview());
            Assert.Equal(11, overview.Domains.Count);
            Assert.Equal(Enum.GetValues<WorkflowDomainKind>().Length, overview.Domains.Select(d => d.Domain).Distinct().Count());
            Assert.Equal(0, overview.BlockingCount);

            // 2. L1459: Complete 7 surfaces x 8 conditions = 56 state matrix cells.
            var matrix = await ExecuteOnActorAsync(actor, () => vm.CompleteAppStateMatrix);
            Assert.Equal(56, matrix.Count);
            Assert.All(matrix, cell =>
            {
                Assert.True(cell.PreservesLocalWork);
                Assert.True(cell.UsesRedactedCopyOnly);
                Assert.False(string.IsNullOrWhiteSpace(cell.Headline));
                Assert.False(string.IsNullOrWhiteSpace(cell.RecoveryActionId));
                Assert.False(string.IsNullOrWhiteSpace(cell.AccessibilityAnnouncement));
            });

            // 3. L2627: All 9 AutoAdvance scenarios (safe default StayOnList, single committed advance, fail-closed boundaries).
            await ExecuteOnActorAsync(actor, () =>
            {
                Assert.Equal(AutoAdvanceBehavior.StayOnList, vm.AutoAdvancePreference.DefaultBehavior);
                vm.UpdateAutoAdvancePreference(AutoAdvanceBehavior.NextOlder);
                return true;
            });

            var baselineCtx = new AutoAdvanceEvaluationContext(
                AccountId: "acct-1",
                AccountIncarnationId: "inc-1",
                SourceMessageId: "m-2",
                SourceMessageIncarnation: "tok-2",
                FolderId: "inbox",
                ViewGeneration: 10,
                FocusGeneration: 10,
                IsBulkOperation: false,
                IsHeadlessOrNoHandoff: false,
                HasConfirmedSingleRowCommittedEffect: true,
                HasNoEffectOrUnconfirmedOutcome: false,
                IsProtectedMailOrUnresolvedReview: false,
                DidAccountFolderOrFilterChange: false,
                DidDataContextAbaOccur: false,
                DidFocusChangeAfterAction: false,
                DidReloadFail: false,
                WasPageRetired: false,
                NewerNeighborMessageId: "m-1",
                OlderNeighborMessageId: "m-3");

            await ExecuteOnActorAsync(actor, () =>
            {
                Assert.Equal("m-3", vm.TryEvaluatePostActionAutoAdvance(baselineCtx).TargetMessageId);
                Assert.False(vm.TryEvaluatePostActionAutoAdvance(baselineCtx with { OlderNeighborMessageId = null }).ShouldAdvance);
                Assert.False(vm.TryEvaluatePostActionAutoAdvance(baselineCtx with { HasNoEffectOrUnconfirmedOutcome = true }).ShouldAdvance);
                Assert.False(vm.TryEvaluatePostActionAutoAdvance(baselineCtx with { IsBulkOperation = true }).ShouldAdvance);
                Assert.False(vm.TryEvaluatePostActionAutoAdvance(baselineCtx with { IsHeadlessOrNoHandoff = true }).ShouldAdvance);
                Assert.False(vm.TryEvaluatePostActionAutoAdvance(baselineCtx with { IsProtectedMailOrUnresolvedReview = true }).ShouldAdvance);
                Assert.False(vm.TryEvaluatePostActionAutoAdvance(baselineCtx with { DidAccountFolderOrFilterChange = true }).ShouldAdvance);
                Assert.False(vm.TryEvaluatePostActionAutoAdvance(baselineCtx with { DidDataContextAbaOccur = true }).ShouldAdvance);
                Assert.False(vm.TryEvaluatePostActionAutoAdvance(baselineCtx with { DidFocusChangeAfterAction = true }).ShouldAdvance);
                Assert.False(vm.TryEvaluatePostActionAutoAdvance(baselineCtx with { DidReloadFail = true }).ShouldAdvance);
                Assert.False(vm.TryEvaluatePostActionAutoAdvance(baselineCtx with { WasPageRetired = true }).ShouldAdvance);
                vm.ResetAutoAdvancePreference();
                Assert.False(vm.TryEvaluatePostActionAutoAdvance(baselineCtx).ShouldAdvance);
                return true;
            });

            // 4. L2652: Account-incarnation-bound folder/label visual overlay & non-destructive reset.
            await ExecuteOnActorAsync(actor, () =>
            {
                var key = new CanonicalFolderPinKey("acct-1", "inc-1", "folder-work", IsSmartView: false);
                var spec = new FolderVisualOverlaySpec(key, "#9E3A26", IsFavoritePinned: true, 1, SnapshotGeneration: 4, true, true);
                Assert.False(vm.TryApplyFolderVisualOverlay(spec, "acct-1", "inc-1", currentSnapshotGeneration: 5).IsAdmitted);
                Assert.True(vm.TryApplyFolderVisualOverlay(spec, "acct-1", "inc-1", currentSnapshotGeneration: 4).IsAdmitted);
                Assert.Single(vm.FolderVisualOverlays);
                var providerDeleted = vm.ResetFolderVisualOverlaysWithoutProviderDeletion("acct-1", "inc-1");
                Assert.Equal(0, providerDeleted);
                Assert.Empty(vm.FolderVisualOverlays);
                return true;
            });

            // 5. L2655: Trust band & Copy/Open/Cancel sender/row/view-generation equality.
            await ExecuteOnActorAsync(actor, () =>
            {
                var sig = new MessageTrustSignals("acct-1", "inc-1", "m-1", "tok-1", "sender@example.org", 12,
                    true, true, true, false, false, IsSafeSenderOrRemoteContentOptIn: true);
                var band = vm.BuildMessageTrustBand(sig);
                Assert.True(band.IsExpandableBandVisible);
                Assert.True(band.AttachmentAndLinkProtectionRemainsActive);
                Assert.True(vm.EvaluateMessageTrustLinkAction(sig, sig, "https://example.org/doc", TrustLinkActionKind.Copy).IsAdmitted);
                Assert.False(vm.EvaluateMessageTrustLinkAction(sig, sig with { SenderAddress = "other@example.org" }, "https://example.org/doc", TrustLinkActionKind.Copy).IsAdmitted);
                Assert.False(vm.EvaluateMessageTrustLinkAction(sig, sig with { ViewGeneration = 13 }, "https://example.org/doc", TrustLinkActionKind.Open).IsAdmitted);
                Assert.True(vm.EvaluateMessageTrustLinkAction(sig, sig, "javascript:alert(1)", TrustLinkActionKind.Cancel).IsAdmitted);
                return true;
            });

            // 6. L2878: Mail-to-local-note draft reuse of JournalMailReference & stale source truth.
            await ExecuteOnActorAsync(actor, () =>
            {
                var claim = new MailSourceLifetimeClaim("acct-1", "inc-1", "m-9", "tok-9");
                var draft = vm.CreateLocalNoteDraftFromMessage("epoch-1", claim, "Review item", "Body notes");
                Assert.False(draft.IsProviderSynchronized);
                Assert.True(vm.EvaluateLocalNoteSourceReturn(draft, claim).CanReturnToSource);
                Assert.False(vm.EvaluateLocalNoteSourceReturn(draft, claim with { MessageLocalIncarnationToken = "tok-10" }).CanReturnToSource);
                return true;
            });

            // 7. L3280 & L3281: Inbox correction CAS/Undo/FutureMail gate + reviewed batch freeze diff.
            await ExecuteOnActorAsync(actor, () =>
            {
                var gen1 = new InboxCorrectionGeneration(1);
                var badFuture = new InboxCorrectionRecord("acct-1", "inc-1", "m-1", "tok-1",
                    InboxCorrectionAction.ManualPriority, InboxCorrectionScope.FutureMail, gen1, HasSeparateRulePreviewApproval: false);
                Assert.False(vm.ApplyLocalInboxCorrection(badFuture, gen1, null).IsCommitted);

                var goodSingle = badFuture with { Scope = InboxCorrectionScope.ThisMessage };
                var committed = vm.ApplyLocalInboxCorrection(goodSingle, gen1, InboxCorrectionAction.UseAutomatic);
                Assert.True(committed.IsCommitted);
                Assert.Equal(2, committed.NewGeneration.Value);
                Assert.Equal(InboxFocusPlacement.Priority, committed.ResultingPlacement);
                Assert.Equal(InboxClassificationSource.UserCorrection, committed.ResultingSource);
                Assert.NotNull(committed.DurableUndoSlot);

                var diff = vm.ComputeReviewedBatchDiff(
                    new HashSet<string>(["m-1", "m-2"]),
                    new HashSet<string>(["m-1", "m-3"]),
                    gen1,
                    committed.NewGeneration);
                Assert.False(diff.SnapshotMatched);
                Assert.True(diff.RequiresRefreshBeforeApply);
                Assert.Equal(["m-3"], diff.AddedDuringConcurrentSync);
                Assert.Equal(["m-2"], diff.RemovedDuringConcurrentSync);
                return true;
            });

            // 8. L2671: Throwing observer containment on DestructiveConfirmation & DeleteCommand.
            await ExecuteOnActorAsync(actor, () =>
            {
                vm.DestructiveConfirmation.PropertyChanged += (_, _) => throw new InvalidOperationException("Observer boom");
                vm.DeleteCommand.Execute(null);
                Assert.False(vm.IsDestructiveConfirmationOpen);
                return true;
            });

            // 9. L2895: AssistantBirdHost VM state, PII anchor redaction, hide/dock & shutdown quiescence.
            await ExecuteOnActorAsync(actor, () =>
            {
                Assert.True(vm.IsAssistantBirdDocked);
                Assert.False(vm.IsAssistantBirdHidden);
                var epoch = vm.AdvanceAssistantBirdNavigationEpoch();
                Assert.True(vm.UpdateAssistantBirdState(TapalAssistantBirdState.Working, "Sorting", "private@secret.org", epoch));
                Assert.Equal("Selected item", vm.AssistantBirdAnchorLabel);
                Assert.False(vm.UpdateAssistantBirdState(TapalAssistantBirdState.Done, "Done", "Workspace", epoch - 1));
                vm.ToggleAssistantBirdVisibilityCommand.Execute(null);
                Assert.True(vm.IsAssistantBirdHidden);
                Assert.Equal(TapalAssistantBirdState.Rest, vm.AssistantBirdState);
                vm.SuspendAssistantBirdDecorativeWork(isShutdown: true);
                Assert.False(vm.UpdateAssistantBirdState(TapalAssistantBirdState.Listening));
                return true;
            });

            // 10. L2363 & L4022: Brand asset & token parity validation against disk SVG/PNG bytes.
            var brandBridge = services.GetRequiredService<TapalDesignTokenBrandBridgeService>();
            var repoRoot = FindRepositoryRoot();
            var svgPath = Path.Combine(repoRoot, "src", "Tapal.UI", "Assets", "tapal-bird-logo.svg");
            var pngPath = Path.Combine(repoRoot, "src", "Tapal.UI", "Assets", "tapal-bird.png");
            var svgText = await File.ReadAllTextAsync(svgPath);
            var svgSha = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(svgPath))).ToLowerInvariant();
            var pngSha = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(pngPath))).ToLowerInvariant();

            var parity = brandBridge.EvaluateBrandAssetAndTokenParity(
                svgText, svgSha, svgSha, pngSha, pngSha,
                lightSurfaceHex: "#FEFEFE",
                darkSurfaceHex: "#0A0B0E",
                functionalStatusPaletteHex: ["#0B57D0", "#2E7D32", "#B3261E"]);
            Assert.True(parity.IsValid);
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

    private static string FindRepositoryRoot()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null)
        {
            if (File.Exists(Path.Combine(current.FullName, "Tapal.slnx")))
            {
                return current.FullName;
            }

            current = current.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate Tapal.slnx.");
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
