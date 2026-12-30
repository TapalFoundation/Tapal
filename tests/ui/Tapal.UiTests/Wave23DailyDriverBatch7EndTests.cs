// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using Innvt.Framework.Abstractions.Lifecycle;
using Innvt.Framework.Abstractions.Presentation;
using Innvt.Framework.Abstractions.Services;
using Innvt.Framework.Chat.Abstractions;
using Innvt.Framework.Chat.Matrix;
using Innvt.Framework.Core.Buffers;
using Innvt.Framework.Core.Lifetime;
using Innvt.Framework.Core.Services;
using Microsoft.Extensions.DependencyInjection;
using Tapal.App.Composition;
using Tapal.App.Services;
using Tapal.App.ViewModels;
using Tapal.Bootstrap;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Core.Intelligence;
using Tapal.Data.Store;
using Tapal.Platform;
using Tapal.Providers.ImapSmtp.Configuration;

namespace Tapal.UiTests;

public sealed class Wave23DailyDriverBatch7EndTests
{
    private static readonly TimeZoneInfo UtcZone = TimeZoneInfo.Utc;

    [Fact]
    public async Task AppCompositionRoot_resolves_Wave23_services_and_hosts_Wave12F_wrappers()
    {
        var root = Path.Combine("/private/tmp", $"tapal-w23-di-{Guid.NewGuid():N}");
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

            var streamService = services.GetRequiredService<TapalBoundedStreamReconciliationService>();
            var cursorService = services.GetRequiredService<TapalSyncCursorConflictService>();
            var notificationLifecycle = services.GetRequiredService<TapalNotificationPolicyLifecycleService>();
            var deliveryTruth = services.GetRequiredService<TapalNotificationDeliveryTruthService>();
            var actionCatalog = services.GetRequiredService<TapalMailActionDescriptorCatalog>();
            var budgetService = services.GetRequiredService<TapalAdaptiveActionBudgetService>();
            var macroService = services.GetRequiredService<TapalQuickActionMacroService>();
            var newSenderService = services.GetRequiredService<TapalNewSenderControlService>();
            var sanitizer = services.GetRequiredService<TapalOutboundAttachmentMetadataSanitizer>();
            var railService = services.GetRequiredService<TapalAccountRailPersonalizationService>();
            var remoteDisclosure = services.GetRequiredService<TapalRemoteContentDisclosureCatalog>();
            var syncCoordinator = services.GetRequiredService<BackgroundSyncCoordinator>();
            var diagnosticsBundle = services.GetRequiredService<DiagnosticsBundleService>();

            Assert.NotNull(deliveryTruth);
            Assert.NotNull(actionCatalog);
            Assert.NotNull(budgetService);
            Assert.NotNull(macroService);
            Assert.NotNull(newSenderService);
            Assert.NotNull(sanitizer);
            Assert.NotNull(railService);
            Assert.NotNull(remoteDisclosure);
            Assert.NotNull(notificationLifecycle);

            // 1. FixedCapacityByteStream reconciliation + bounded diagnostics staging.
            var staged = await diagnosticsBundle.StageBoundedExportPayloadAsync(
                "tapal-bounded-stage"u8.ToArray(),
                capacity: 64,
                static (bytes, _) =>
                {
                    Assert.Equal("tapal-bounded-stage", Encoding.UTF8.GetString(bytes.Span));
                    return Task.CompletedTask;
                });
            Assert.True(staged.Result);
            Assert.Equal(ByteStreamClearStatus.Cleared, staged.ClearReceipt.Status);

            var activeStream = streamService.CreateBoundedStream(32);
            await activeStream.WriteAsync(new byte[] { 10, 20 });
            var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var consumeTask = activeStream.ConsumeWrittenOnceAsync<TaskCompletionSource<bool>, int>(gate, async (mem, tcs, _) =>
            {
                await tcs.Task.ConfigureAwait(false);
                return mem.Length;
            });
            var originalTask = activeStream.OriginalConsumerTask!;
            var wrongTask = await streamService.ReconcileObservedConsumerAsync(activeStream, Task.CompletedTask);
            Assert.False(wrongTask.IsSettled);
            Assert.Equal(ByteStreamReconciliationStatus.RefusedWrongTask, wrongTask.Status);

            gate.SetResult(true);
            Assert.Equal(2, await consumeTask);
            var settled = await streamService.ReconcileObservedConsumerAsync(activeStream, originalTask);
            Assert.True(settled.IsSettled);
            Assert.True(settled.IsSafeToReleaseMemory);
            Assert.Equal(ByteStreamClearStatus.Cleared, activeStream.ClearOwnedCapacity().Status);

            // 2. SyncCursorConflictCoordinator wired into BackgroundSyncCoordinator.
            var now = new DateTimeOffset(2026, 12, 18, 10, 0, 0, TimeSpan.Zero);
            var sse = syncCoordinator.EvaluateIncomingSyncEvent(
                "acct-w23",
                new SyncIncomingEventEnvelope("e-sse", 1, "sdk-1", IsSseHintOnly: true),
                now);
            Assert.False(sse.AdvancedSdkCursor);
            var ok = syncCoordinator.EvaluateIncomingSyncEvent(
                "acct-w23",
                new SyncIncomingEventEnvelope("e-1", 1, "sdk-1"),
                now);
            Assert.True(ok.Accepted);
            Assert.True(ok.AdvancedSdkCursor);
            Assert.False(ok.AdvancedMaterializedCursor);
            var mat = syncCoordinator.AcknowledgeMaterializedSyncCursor("acct-w23", "mat-1", 1, now);
            Assert.Equal("mat-1", mat.DurableCursor);

            var standalone = cursorService.EvaluateIncomingEvent(
                "stream-fin",
                new SyncIncomingEventEnvelope("fin-1", 1, "s1", IsFinancialOrAuditDomain: true, HasConcurrentLocalEdit: true),
                now,
                SyncConflictResolutionPolicy.LastWriteWins);
            Assert.False(standalone.Accepted);
            Assert.True(standalone.RequiresManualReview);
            Assert.Equal(SyncConflictResolutionPolicy.FailClosedManualReview, standalone.RecommendedPolicy);

            // 3. MatrixPeerChatSyncSource.SendTextMessageAsync (encrypted fail-closed + plaintext PUT outcomes).
            var encryptedPutCalled = false;
            var encryptedResult = await new MatrixPeerChatSyncSource(
                    new MockMatrixSessionOwner(
                        new("matrix", "https://matrix.example.org", "@me:matrix.example.org", "DEV1", "Me"),
                        PeerChatEncryptionState.Required,
                        req =>
                        {
                            var path = req.RequestUri!.AbsolutePath;
                            if (path.EndsWith("/versions", StringComparison.Ordinal))
                                return JsonResponse("{\"versions\":[\"v1.10\"]}");
                            if (path.EndsWith("/whoami", StringComparison.Ordinal))
                                return JsonResponse("{\"user_id\":\"@me:matrix.example.org\",\"device_id\":\"DEV1\",\"is_guest\":false}");
                            if (req.Method == HttpMethod.Put)
                                encryptedPutCalled = true;
                            return new HttpResponseMessage(HttpStatusCode.OK);
                        }))
                .SendTextMessageAsync(new MatrixTextMessageDraft("!enc:matrix.example.org", "txn-1", "hi"), CancellationToken.None);
            Assert.False(encryptedPutCalled);
            Assert.Equal(MatrixSendOutcome.NotEntered, encryptedResult.Outcome);
            Assert.False(encryptedResult.EnteredTransport);
            Assert.Equal(MatrixWireFailure.UnsupportedSyncData, encryptedResult.Failure);

            var plaintextResult = await new MatrixPeerChatSyncSource(
                    new MockMatrixSessionOwner(
                        new("matrix", "https://matrix.example.org", "@me:matrix.example.org", "DEV1", "Me"),
                        PeerChatEncryptionState.NotRequired,
                        req =>
                        {
                            var path = req.RequestUri!.AbsolutePath;
                            if (path.EndsWith("/versions", StringComparison.Ordinal))
                                return JsonResponse("{\"versions\":[\"v1.10\"]}");
                            if (path.EndsWith("/whoami", StringComparison.Ordinal))
                                return JsonResponse("{\"user_id\":\"@me:matrix.example.org\",\"device_id\":\"DEV1\",\"is_guest\":false}");
                            if (req.Method == HttpMethod.Put && path.Contains("/send/m.room.message/", StringComparison.Ordinal))
                                return JsonResponse("{\"event_id\":\"$evt123\"}");
                            return new HttpResponseMessage(HttpStatusCode.NotFound);
                        }))
                .SendTextMessageAsync(new MatrixTextMessageDraft("!plain:matrix.example.org", "txn-2", "Hello Matrix"), CancellationToken.None);
            Assert.Equal(MatrixSendOutcome.Acknowledged, plaintextResult.Outcome);
            Assert.Equal("$evt123", plaintextResult.ProviderEventId);
            Assert.True(plaintextResult.EnteredTransport);

            var rejectedResult = await new MatrixPeerChatSyncSource(
                    new MockMatrixSessionOwner(
                        new("matrix", "https://matrix.example.org", "@me:matrix.example.org", "DEV1", "Me"),
                        PeerChatEncryptionState.NotRequired,
                        req =>
                        {
                            var path = req.RequestUri!.AbsolutePath;
                            if (path.EndsWith("/versions", StringComparison.Ordinal))
                                return JsonResponse("{\"versions\":[\"v1.10\"]}");
                            if (path.EndsWith("/whoami", StringComparison.Ordinal))
                                return JsonResponse("{\"user_id\":\"@me:matrix.example.org\",\"device_id\":\"DEV1\",\"is_guest\":false}");
                            return new HttpResponseMessage(HttpStatusCode.Forbidden);
                        }))
                .SendTextMessageAsync(new MatrixTextMessageDraft("!plain:matrix.example.org", "txn-3", "Blocked"), CancellationToken.None);
            Assert.Equal(MatrixSendOutcome.RejectedByServer, rejectedResult.Outcome);
            Assert.Equal(MatrixWireFailure.Forbidden, rejectedResult.Failure);
        }
        finally
        {
            await actor.CloseAdmission();
            try { Directory.Delete(root, true); } catch { }
        }
    }

    [Fact]
    public void Notifications_P0_focus_awaiting_replies_lifecycle_and_delivery_truth_satisfy_Batch7()
    {
        var now = new DateTimeOffset(2026, 12, 18, 23, 0, 0, TimeSpan.Zero); // Inside default quiet hours 22:00..07:00
        var prefs = NotificationPreferenceService.Defaults() with
        {
            FocusMode = "Deep Work",
            QuietHoursEnabled = true,
            QuietHoursStart = "22:00",
            QuietHoursEnd = "07:00",
            NotifyNewslettersAndPromotions = true,
            NotifyDailyBrief = true
        };

        // L2490: Unverified security-pattern mail MUST NEVER bypass quiet hours or promote to P0!
        var unverifiedSec = NotificationPolicyEvaluator.EvaluateWithFocusReconciliation(
            new AccountNotificationPolicyRequest(
                "acct-1", "msg-sec-1",
                NotificationPolicyCategoryV2.Security,
                HasVerifiedProviderOrLocalEvidence: false,
                IsUnverifiedSecurityPatternMail: true,
                "Verify password", "Urgent click link",
                "Security alert", "Review inside Tapal"),
            prefs,
            now,
            UtcZone);
        Assert.False(unverifiedSec.P0Classification.AllowsQuietHoursBypass);
        Assert.Equal(P0EventSeverity.None, unverifiedSec.P0Classification.Severity);
        Assert.False(unverifiedSec.ShouldDeliverToOs);
        Assert.False(unverifiedSec.CanMutateFromNotificationWithoutReview);

        // Verified SendFailure carries typed P0 review obligation even when OS delivery is quiet-held.
        var sendFailure = NotificationPolicyEvaluator.EvaluateWithFocusReconciliation(
            new AccountNotificationPolicyRequest(
                "acct-1", "outbox-9",
                NotificationPolicyCategoryV2.SendFailure,
                HasVerifiedProviderOrLocalEvidence: true,
                IsUnverifiedSecurityPatternMail: false,
                "Send uncertain", "Inspect Sent",
                "Tapal needs review for one outgoing item", "Inspect Sent"),
            prefs,
            now,
            UtcZone);
        Assert.Equal(P0EventSeverity.VerifiedSendOrDraftFailure, sendFailure.P0Classification.Severity);
        Assert.True(sendFailure.P0Classification.RequiresInAppReview);
        Assert.True(sendFailure.VisibleInApp);
        Assert.False(sendFailure.ShouldDeliverToOs); // Separate OS vs in-app obligation!
        Assert.StartsWith("tapal://outbox/send-failure-review", sendFailure.SafeDeepLinkRoute, StringComparison.Ordinal);

        // L2297: H4-251..290 focus & Awaiting Replies evidence semantics.
        Assert.False(TapalNotificationPolicyLifecycleService.EvaluatesVerifiedReplyDetection(AwaitingRepliesEvidenceKind.LocalReminderOnly));
        Assert.True(TapalNotificationPolicyLifecycleService.EvaluatesVerifiedReplyDetection(AwaitingRepliesEvidenceKind.VerifiedOutboundWithThreadReply));

        var followUpDuringDeepWork = NotificationPolicyEvaluator.EvaluateWithFocusReconciliation(
            new AccountNotificationPolicyRequest(
                "acct-1", "followup-1",
                NotificationPolicyCategoryV2.FollowUp,
                HasVerifiedProviderOrLocalEvidence: false,
                IsUnverifiedSecurityPatternMail: false,
                "Follow up", "Check thread", "Follow up reminder", "Open thread"),
            prefs with { QuietHoursEnabled = false },
            now,
            UtcZone);
        Assert.False(followUpDuringDeepWork.ShouldDeliverToOs);
        Assert.Equal(NotificationPolicyReasonCode.FocusMode, followUpDuringDeepWork.ReasonCode);

        // L2658: 12 categories + 10-state lifecycle + corrected provider state revokes stale alerts & clears badge.
        var lifecycle = new TapalNotificationPolicyLifecycleService();
        Assert.Equal(12, Enum.GetValues<NotificationPolicyCategoryV2>().Length);
        Assert.Equal(10, Enum.GetValues<NotificationLifecycleState>().Length);

        var activePrefs = NotificationPreferenceService.Defaults();
        var dayTime = new DateTimeOffset(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);
        var vipReq = new AccountNotificationPolicyRequest(
            "acct-1", "msg-vip-42",
            NotificationPolicyCategoryV2.DirectMail,
            HasVerifiedProviderOrLocalEvidence: true,
            IsUnverifiedSecurityPatternMail: false,
            "VIP Subject", "Body", "Priority message", "Open Tapal", SourceLabel: "Maya", GroupKey: "acct-1:vip");
        var deliveredDecision = TapalNotificationPolicyLifecycleService.EvaluateReconciledPolicy(vipReq, activePrefs, dayTime, UtcZone);
        lifecycle.RecordEvent("n-1", vipReq, deliveredDecision, dayTime);
        lifecycle.RecordEvent("n-2", vipReq, deliveredDecision, dayTime.AddSeconds(5));
        Assert.Equal(2, lifecycle.GetAccountBadgeCount("acct-1"));

        var snoozed = lifecycle.TransitionState("n-1", NotificationLifecycleState.Snoozed, dayTime.AddMinutes(1));
        Assert.Equal(NotificationLifecycleState.Snoozed, snoozed.State);
        Assert.Equal(1, lifecycle.GetAccountBadgeCount("acct-1"));

        var revoked = lifecycle.ReconcileCorrectedProviderState("acct-1", "msg-vip-42", dayTime.AddMinutes(2));
        Assert.Equal(2, revoked);
        Assert.Equal(0, lifecycle.GetAccountBadgeCount("acct-1"));

        // L3598/L3599 CMP-013: Direct device vs certified Provider native delivery truth.
        var truthService = new TapalNotificationDeliveryTruthService();
        var fetchTruth = truthService.EvaluateAccountTruth(
            "acct-1", "Work", NotificationDeliveryMode.CertifiedProviderNativePush,
            hasCertifiedNativePushSupport: false, lastSuccessfulCheckUtc: dayTime,
            fetchInterval: TimeSpan.FromMinutes(15), osBatteryOrBackgroundNote: "macOS App Nap may delay periodic checks",
            previewPrivacyMode: "Private", isOnline: true);
        Assert.Equal(NotificationDeliveryMode.DirectDeviceFetch, fetchTruth.Mode);
        Assert.False(fetchTruth.IsInstantPushClaimed);
        Assert.Equal(dayTime.AddMinutes(15), fetchTruth.NextPossibleCheckUtc);
        Assert.DoesNotContain("Tapal server", fetchTruth.ExpectedDelaySummary, StringComparison.OrdinalIgnoreCase);

        var switchBlocked = truthService.ExplainModeChange(fetchTruth, NotificationDeliveryMode.CertifiedProviderNativePush, hasCertifiedNativePushSupport: false);
        Assert.False(switchBlocked.IsModeChangePermitted);

        var pushTruth = truthService.EvaluateAccountTruth(
            "acct-2", "Certified Push", NotificationDeliveryMode.CertifiedProviderNativePush,
            hasCertifiedNativePushSupport: true, lastSuccessfulCheckUtc: dayTime,
            fetchInterval: TimeSpan.FromMinutes(15), osBatteryOrBackgroundNote: string.Empty,
            previewPrivacyMode: "Sender only", isOnline: false);
        Assert.Equal(NotificationDeliveryMode.CertifiedProviderNativePush, pushTruth.Mode);
        Assert.True(pushTruth.IsInstantPushClaimed);
        Assert.Contains("offline", pushTruth.OfflineAndClosedAppLimitDisclosure, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Actions_budgets_QuickActions_NewSender_Sanitizer_Rail_and_RemoteDisclosure_satisfy_Batch7()
    {
        var root = Path.Combine("/private/tmp", $"tapal-w23-vm-{Guid.NewGuid():N}");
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

            var vm = await ExecuteOnActorAsync(actor, () => services.GetRequiredService<MainWindowViewModel>());
            await ExecuteOnActorAsync(actor, () => vm.InitializeAsync());
            if (await ExecuteOnActorAsync(actor, () => vm.IsFirstRunOnboardingActive))
            {
                await ExecuteOnActorAsync(actor, () => vm.SkipOnboardingCommand.ExecuteAsync(null));
            }

            // 1. L2295: 6-surface Mail Action Descriptor Parity.
            var actionCatalog = services.GetRequiredService<TapalMailActionDescriptorCatalog>();
            Assert.True(actionCatalog.ValidateFullSurfaceParity(out var gaps), string.Join("; ", gaps));
            var unsubBlocked = actionCatalog.GetRequired(MailActionId.Unsubscribe).EvaluateAvailability(
                new MailActionExecutionContext("acct-1", "imap", true, 1, true, true, false, false, true));
            Assert.False(unsubBlocked.IsEnabled);
            Assert.Contains("List-Unsubscribe", unsubBlocked.DisabledReason, StringComparison.Ordinal);

            // 2. L3595/L3596 CMP-012: Adaptive action budgets, reorder/reset, gesture safety, Trash vs pre-commit receipt, review freeze.
            var budgets = services.GetRequiredService<TapalAdaptiveActionBudgetService>();
            var listPartition = budgets.PartitionSurfaceActions(AdaptiveActionSurface.List);
            Assert.Equal(3, listPartition.MaxVisibleActions);
            Assert.Equal(3, listPartition.VisibleActions.Count);
            Assert.True(listPartition.OverflowActions.Count >= 1);
            Assert.Contains("More actions", listPartition.OverflowMenuLabel, StringComparison.Ordinal);

            budgets.ReorderSurfaceActions(AdaptiveActionSurface.List, [MailActionId.SnoozeOrRemind, MailActionId.Archive, MailActionId.ToggleRead, MailActionId.DeleteToTrash]);
            Assert.Equal(MailActionId.SnoozeOrRemind, budgets.PartitionSurfaceActions(AdaptiveActionSurface.List).VisibleActions[0]);
            budgets.ResetSurfaceActions(AdaptiveActionSurface.List);
            Assert.Equal(MailActionId.Archive, budgets.PartitionSurfaceActions(AdaptiveActionSurface.List).VisibleActions[0]);

            Assert.False(TapalAdaptiveActionBudgetService.ValidateGestureReversibility(
                new GestureSafetySpec("Swipe Left", MailActionId.DeletePermanently, false, false, MailActionId.DeletePermanently), out _));
            Assert.True(TapalAdaptiveActionBudgetService.ValidateGestureReversibility(
                new GestureSafetySpec("Swipe Right", MailActionId.Archive, true, true, MailActionId.Archive), out _));

            var trashUndoReceipt = TapalAdaptiveActionBudgetService.BuildDestructiveReceipt(
                MailActionId.DeleteToTrash, isStillPreCommitPending: true, wasMovedToTrashWithUndoEntry: true);
            Assert.Equal(DestructiveOutcomeDisposition.TrashRecoverable, trashUndoReceipt.Disposition);
            Assert.False(trashUndoReceipt.IsPreCommitDelay); // Explicitly NOT a pre-commit delay!
            Assert.True(trashUndoReceipt.IsMovedToTrashWithUndoStack);

            var preCommit = TapalAdaptiveActionBudgetService.BuildDestructiveReceipt(
                MailActionId.Archive, isStillPreCommitPending: true, wasMovedToTrashWithUndoEntry: false);
            Assert.True(preCommit.IsPreCommitDelay);
            Assert.Equal(DestructiveOutcomeDisposition.StillCancellablePreCommit, preCommit.Disposition);

            var freezeTicket = TapalAdaptiveActionBudgetService.FreezeSelectionForReview(
                "Unread", "Today", ["m1", "m2"], DateTimeOffset.UtcNow);
            var diffExplanation = TapalAdaptiveActionBudgetService.ExplainPostReviewRefreshDiff(
                freezeTicket, ["m2", "m3", "m4"]);
            Assert.Equal(2, diffExplanation.AddedCount);
            Assert.Equal(1, diffExplanation.RemovedCount);

            // 3. L3324/L3325 CMP-006: Safe Quick Actions + EncompassingPreludeCoordinator on MainWindowViewModel.
            var quickActions = vm.GetOrCreateQuickActionMacroService();
            var macro = quickActions.CreateMacro(
                "Triage & Delete Forever",
                "acct-1",
                "selected",
                [MailActionId.ToggleRead, MailActionId.DeletePermanently],
                "Ctrl+Alt+T");
            Assert.Throws<InvalidOperationException>(() => quickActions.AssignShortcut(
                quickActions.DuplicateMacro(macro.MacroId, "Copy").MacroId, "Ctrl+Alt+T"));

            macro = quickActions.ReorderStep(macro.MacroId, 0, 1);
            Assert.Equal(MailActionId.DeletePermanently, macro.Steps[0].ActionId);

            await ExecuteOnActorAsync(actor, () =>
            {
                vm.SyncQuickActionMacrosFromService();
                vm.SelectedQuickActionMacro = vm.QuickActionMacros.First(m => m.MacroId == macro.MacroId);
            });

            var unreviewedRun = await ExecuteOnActorTaskAsync(actor, () =>
                vm.RunSelectedQuickActionGuardedAsync(isDryRun: false));
            Assert.Equal(EncompassingOperationOutcome.Completed, unreviewedRun.Outcome);
            Assert.True(unreviewedRun.Result!.BlockedForReview);
            Assert.False(unreviewedRun.Result!.Executed);

            var dryRun = await ExecuteOnActorTaskAsync(actor, () =>
                vm.RunSelectedQuickActionGuardedAsync(isDryRun: true));
            Assert.True(dryRun.Result!.WasDryRun);
            Assert.False(dryRun.Result!.Executed);

            var exportedMacrosJson = quickActions.ExportJson();
            Assert.Contains("Triage", exportedMacrosJson, StringComparison.Ordinal);
            var reimported = quickActions.ImportJson(exportedMacrosJson);
            Assert.Contains(reimported, m => m.Name == "Triage & Delete Forever");
            Assert.All(reimported, m => Assert.False(m.HasReviewedSensitiveConsequences));

            // 4. L3212/L3213 CMP-003: New Sender Control Center via MainWindowViewModel.
            var nowUtc = DateTimeOffset.UtcNow;
            await ExecuteOnActorAsync(actor, () =>
            {
                var senderService = vm.GetOrCreateNewSenderControlService();
                senderService.SetAccountScreeningMode("acct-1", NewSenderScreeningMode.InsideInbox);
                Assert.Equal(NewSenderScreeningMode.InsideInbox, senderService.GetAccountScreeningMode("acct-1"));

                var preview = vm.PreviewNewSenderDecision("acct-1", "Promo@Vendor.Example", NewSenderDecisionAction.BlockDomain);
                Assert.Contains("Removes this message", preview.ThisMessageConsequence, StringComparison.Ordinal);
                Assert.Contains("Existing messages", preview.ExistingMessagesConsequence, StringComparison.Ordinal);
                Assert.Contains("@vendor.example", preview.FutureMailConsequence, StringComparison.Ordinal);
                Assert.Contains("encrypted local sender history", preview.DataSourceDisclosure, StringComparison.OrdinalIgnoreCase);

                vm.ApplyNewSenderDecision("acct-1", "Promo@Vendor.Example", NewSenderDecisionAction.BlockDomain, nowUtc);
                vm.NewSenderSearchQuery = "vendor.example";
                var match = Assert.Single(vm.FilteredManagedNewSenders);
                Assert.Equal(NewSenderDispositionStatus.BlockedDomain, match.Status);

                var recovered = vm.RecoverManagedNewSender("acct-1", "Promo@Vendor.Example", nowUtc.AddMinutes(1));
                Assert.NotNull(recovered);
                Assert.Equal(NewSenderDispositionStatus.Accepted, recovered!.Status);
                Assert.Empty(vm.FilteredManagedNewSenders);
            });

            // 5. L2620: Binary JPEG & PNG outbound metadata scrubbing + SHA-256 capture recheck + unsupported PDF.
            var originalJpeg = BuildMinimalJpegWithExifAndComment("GPS:37.77,-122.41");
            var originalJpegClone = originalJpeg.ToArray();
            var jpegOutcome = await ExecuteOnActorAsync(actor, () =>
                vm.PrepareSanitizedAttachmentForRoute(
                    "att-jpeg-1",
                    "photo.jpg",
                    "image/jpeg",
                    originalJpeg,
                    OutboundAttachmentRoute.PickerDropPath,
                    stripMetadata: true));
            Assert.Equal(OutboundAttachmentSanitizationStatus.Scrubbed, jpegOutcome.Receipt.Status);
            Assert.Equal(["APP1(EXIF/XMP)", "COM"], jpegOutcome.Preview.StrippedFieldsOrSegments);
            Assert.True(jpegOutcome.ChosenBytes.Length < originalJpeg.Length);
            Assert.Equal(originalJpegClone, originalJpeg); // Original caller bytes completely untouched!
            Assert.DoesNotContain("GPS:", Encoding.ASCII.GetString(jpegOutcome.ChosenBytes), StringComparison.Ordinal);
            Assert.True(vm.VerifySanitizedAttachmentCapture(jpegOutcome.ChosenBytes, jpegOutcome.Receipt, out _));

            var tampered = jpegOutcome.ChosenBytes.ToArray();
            tampered[^1] ^= 0xFF;
            Assert.False(vm.VerifySanitizedAttachmentCapture(tampered, jpegOutcome.Receipt, out _));

            var originalPng = BuildMinimalPngWithMetadata("Author:Secret");
            var pngOutcome = await ExecuteOnActorAsync(actor, () =>
                vm.PrepareSanitizedAttachmentForRoute(
                    "att-png-1",
                    "diagram.png",
                    "image/png",
                    originalPng,
                    OutboundAttachmentRoute.Forward,
                    stripMetadata: true));
            Assert.Equal(OutboundAttachmentSanitizationStatus.Scrubbed, pngOutcome.Receipt.Status);
            Assert.Equal(["tEXt", "eXIf"], pngOutcome.Preview.StrippedFieldsOrSegments);
            Assert.DoesNotContain("Author:Secret", Encoding.ASCII.GetString(pngOutcome.ChosenBytes), StringComparison.Ordinal);

            var pdfBytes = "%PDF-1.7 fake body"u8.ToArray();
            var pdfOutcome = await ExecuteOnActorAsync(actor, () =>
                vm.PrepareSanitizedAttachmentForRoute(
                    "att-pdf-1",
                    "statement.pdf",
                    "application/pdf",
                    pdfBytes,
                    OutboundAttachmentRoute.SendScheduleRecheck,
                    stripMetadata: true));
            Assert.Equal(OutboundAttachmentSanitizationStatus.UnsupportedFormatDisclosed, pdfOutcome.Receipt.Status);
            Assert.False(pdfOutcome.Preview.IsSupportedForScrubbing);
            Assert.Equal(pdfBytes, pdfOutcome.ChosenBytes);

            // 6. L2550: Account rail device-local personalization overrides preserve immutable identity.
            var rail = services.GetRequiredService<TapalAccountRailPersonalizationService>();
            var entry = rail.ApplyAccountOverride("acct-1", "alice@company.example", "Work Primary", "AccentTeal", "Pinned Work", isFavoritePinned: true);
            Assert.Equal("alice@company.example", entry.ImmutableProviderEmail);
            Assert.Equal("Work Primary", entry.EffectiveLabel);
            Assert.Throws<ArgumentException>(() => rail.ApplyAccountOverride("acct-1", "alice@company.example", "Bad", "#123456", null, false));
            rail.PreviewLayout(84, AccountRailBadgeDensity.Compact);
            Assert.Equal(84, rail.EffectivePreviewLayout.CollapsedWidthDip);
            rail.ApplyPreviewedLayout();
            Assert.Equal(84, rail.CurrentLayout.CollapsedWidthDip);
            rail.ResetAll("acct-1");
            Assert.Equal(TapalAccountRailPersonalizationService.DefaultCollapsedWidthDip, rail.CurrentLayout.CollapsedWidthDip);

            // 7. L2593: Remote content & external-avatar data-path disclosures never imply Tapal proxy.
            var disclosureCatalog = services.GetRequiredService<TapalRemoteContentDisclosureCatalog>();
            foreach (var surface in Enum.GetValues<RemoteContentDisclosureSurface>())
            {
                var blocked = disclosureCatalog.GetDisclosure(surface, blockRemoteContent: true, false, false);
                var directOnce = disclosureCatalog.GetDisclosure(surface, blockRemoteContent: true, allowRemoteOnceForCurrentMessage: true, false);
                Assert.False(blocked.ImpliesTapalProxy);
                Assert.False(blocked.ClaimsUniversalTrackerProtection);
                Assert.Contains("blocked", blocked.FetchAndNetworkPathSummary, StringComparison.OrdinalIgnoreCase);
                Assert.Contains("directly", directOnce.FetchAndNetworkPathSummary, StringComparison.OrdinalIgnoreCase);
                Assert.Contains("Allow once", directOnce.AllowOnceVsAllowSenderScope, StringComparison.Ordinal);
            }

            // 9. L2650 CP-011: DailyBriefPreferenceService + DailyBriefNotificationStateStore calm brief prioritization & correction reset.
            var dailyBriefPrefs = services.GetRequiredService<DailyBriefPreferenceService>();
            var savedCorrection = await dailyBriefPrefs.SaveSenderCorrectionAsync(
                "vip-partner@example.com", "VIP Partner", DailyBriefLane.Now, CancellationToken.None);
            Assert.Equal(DailyBriefLane.Now, savedCorrection.Lane);
            var loadedBrief = await dailyBriefPrefs.LoadAsync(CancellationToken.None);
            Assert.Contains(loadedBrief.SenderCorrections, c => c.EmailAddress == "vip-partner@example.com");
            Assert.True(await dailyBriefPrefs.RemoveSenderCorrectionAsync("vip-partner@example.com", CancellationToken.None));

            // 8. QueryReadFeedback & Matrix compose fail-closed defaults on MainWindowViewModel.
            await ExecuteOnActorAsync(actor, () =>
            {
                vm.BeginMailQueryRead(hasActiveFilter: false);
                Assert.Equal(QueryReadFeedbackKind.InitialLoading, vm.MailQueryReadFeedback.Kind);
                vm.NoteUnrelatedMailMutationStatus("Snoozed 1 reminder locally");
                vm.CancelMailQueryRead(canRetryRead: true);
                Assert.Equal(QueryReadFeedbackKind.Cancelled, vm.MailQueryReadFeedback.Kind);
                Assert.Equal("Snoozed 1 reminder locally", vm.MailQueryReadFeedback.UnrelatedMutationStatus);
                Assert.False(vm.CanSendPeerChatTextMessage);
            });

            await ExecuteOnActorAsync(actor, () => vm.DisposeAsync().AsTask());
        }
        finally
        {
            await actor.CloseAdmission();
            try { Directory.Delete(root, true); } catch { }
        }
    }

    private static HttpResponseMessage JsonResponse(string json)
    {
        var bytes = Encoding.UTF8.GetBytes(json);
        var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
        content.Headers.ContentLength = bytes.Length;
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = content
        };
    }

    private static byte[] BuildMinimalJpegWithExifAndComment(string markerPayload)
    {
        var exifPayload = Encoding.ASCII.GetBytes("Exif\0\0" + markerPayload);
        var commentPayload = Encoding.ASCII.GetBytes(markerPayload);
        using var ms = new MemoryStream();
        ms.Write([0xFF, 0xD8]); // SOI
        ms.Write([0xFF, 0xE0, 0x00, 0x10]); // APP0 JFIF (16 bytes total incl length)
        ms.Write("JFIF\0\x01\x01\0\0\x01\0\x01\0\0"u8);
        ms.WriteByte(0xFF);
        ms.WriteByte(0xE1); // APP1 EXIF
        WriteBigEndianUInt16(ms, checked((ushort)(exifPayload.Length + 2)));
        ms.Write(exifPayload);
        ms.WriteByte(0xFF);
        ms.WriteByte(0xFE); // COM
        WriteBigEndianUInt16(ms, checked((ushort)(commentPayload.Length + 2)));
        ms.Write(commentPayload);
        ms.Write([0xFF, 0xDA, 0x00, 0x08, 0x01, 0x01, 0x00, 0x00, 0x3F, 0x00]); // Minimal SOS header
        ms.Write([0xAA, 0xBB, 0xFF, 0xD9]); // Entropy + EOI
        return ms.ToArray();
    }

    private static byte[] BuildMinimalPngWithMetadata(string textPayload)
    {
        using var ms = new MemoryStream();
        ms.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        WritePngChunk(ms, "IHDR", new byte[13]);
        WritePngChunk(ms, "tEXt", Encoding.ASCII.GetBytes(textPayload));
        WritePngChunk(ms, "eXIf", Encoding.ASCII.GetBytes("EXIF1234"));
        WritePngChunk(ms, "IDAT", [0x01, 0x02, 0x03]);
        WritePngChunk(ms, "IEND", []);
        return ms.ToArray();
    }

    private static void WriteBigEndianUInt16(Stream s, ushort value)
    {
        Span<byte> buf = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(buf, value);
        s.Write(buf);
    }

    private static void WritePngChunk(Stream s, string type, byte[] data)
    {
        Span<byte> len = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(len, data.Length);
        s.Write(len);
        s.Write(Encoding.ASCII.GetBytes(type));
        s.Write(data);
        s.Write([0x00, 0x00, 0x00, 0x00]); // Dummy CRC sufficient for structural parser tests
    }

    private sealed class MockMatrixSessionOwner(
        PeerChatAccountDraft account,
        PeerChatEncryptionState roomState,
        Func<HttpRequestMessage, HttpResponseMessage> responder) : IMatrixAuthenticatedSessionOwner, IMatrixRequestScope
    {
        public PeerChatAccountDraft OriginalAccount { get; } = account;
        public object OriginalSessionScope { get; } = new();

        public Task<T> RunAsync<T>(PeerChatAccountDraft expectedAccount, object expectedSessionScope,
            Func<IMatrixRequestScope, CancellationToken, Task<T>> operation, CancellationToken cancellationToken)
        {
            Assert.Equal(OriginalAccount, expectedAccount);
            Assert.Same(OriginalSessionScope, expectedSessionScope);
            return operation(this, cancellationToken);
        }

        public void RequireCurrent() { }

        public Task<HttpResponseMessage> SendHeadersAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));

        public PeerChatEncryptionState ReadRoomEncryption(string providerRoomId) => roomState;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static async Task<T> ExecuteOnActorAsync<T>(StatusPresentationHeadlessActor host, Func<T> action)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sub = host.TrySubmitNormal(() =>
        {
            try { tcs.SetResult(action()); }
            catch (Exception ex) { tcs.SetException(ex); }
        });
        Assert.Equal(StatusActorAdmission.Accepted, sub.Admission);
        await sub.Receipt!.Settlement;
        return await tcs.Task;
    }

    private static Task ExecuteOnActorAsync(StatusPresentationHeadlessActor host, Action action) =>
        ExecuteOnActorAsync<bool>(host, () => { action(); return true; });

    private static Task ExecuteOnActorAsync(StatusPresentationHeadlessActor host, Func<Task> asyncAction) =>
        ExecuteOnActorAsync<Task>(host, asyncAction).Unwrap();

    private static Task<T> ExecuteOnActorTaskAsync<T>(StatusPresentationHeadlessActor host, Func<Task<T>> asyncAction) =>
        ExecuteOnActorAsync<Task<T>>(host, asyncAction).Unwrap();
}
