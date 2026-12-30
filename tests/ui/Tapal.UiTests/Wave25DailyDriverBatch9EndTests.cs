// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using Innvt.Framework.Abstractions.Lifecycle;
using Innvt.Framework.Abstractions.Presentation;
using Innvt.Framework.Abstractions.Productivity;
using Innvt.Framework.Abstractions.Services;
using Innvt.Framework.Avalonia.Presentation;
using Innvt.Framework.Chat.Abstractions;
using Innvt.Framework.Chat.Matrix;
using Innvt.Framework.Core.Services;
using Microsoft.Extensions.DependencyInjection;
using Tapal.App.Composition;
using Tapal.App.Services;
using Tapal.App.ViewModels;
using Tapal.Core.Contracts;

namespace Tapal.UiTests;

public sealed class Wave25DailyDriverBatch9EndTests
{
    [Fact]
    public async Task AppCompositionRoot_resolves_all_Wave25_singletons_and_adopts_Wave12H_12I_surfaces()
    {
        var root = Path.Combine("/private/tmp", $"tapal-w25-di-{Guid.NewGuid():N}");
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

            var updateService = services.GetRequiredService<TapalUpdateManifestEvaluationService>();
            var multiDevice = services.GetRequiredService<TapalMultiDeviceSurfaceCoordinator>();
            var advisory = services.GetRequiredService<TapalPeerChatAdvisoryGuardService>();
            var enterpriseChat = services.GetRequiredService<TapalChatEnterprisePolicyService>();
            var brandBridge = services.GetRequiredService<TapalDesignTokenBrandBridgeService>();
            var productivity = services.GetRequiredService<TapalProductivityWorkflowService>();
            var peerChatEngine = services.GetRequiredService<TapalPeerChatPolicyEngineService>();
            var pollsLocation = services.GetRequiredService<TapalPeerChatPollsAndLocationPolicyService>();
            var keyBackup = services.GetRequiredService<TapalPeerChatKeyBackupPolicyService>();
            var moduleAdoption = services.GetRequiredService<TapalOptionalModuleCompositionService>();
            var portability = services.GetRequiredService<TapalSovereignPortabilityAndOperationsService>();
            var pagingDrafts = services.GetRequiredService<TapalQueryPagingDraftService>();
            var modalInput = services.GetRequiredService<TapalModalOverlayInputService>();
            var principalLin = services.GetRequiredService<TapalWorkspacePrincipalLinearizationService>();
            var boundedExec = services.GetRequiredService<TapalBoundedExecutionAndDiagnosticsService>();
            var mergeConflict = services.GetRequiredService<TapalOfflineMergeConflictService>();
            var multiClean = services.GetRequiredService<TapalMultiAccountCleaningBatchService>();
            var rawMime = services.GetRequiredService<TapalRawMimeProjectionGuardService>();
            var exportGuard = services.GetRequiredService<TapalMailExportPolicyGuardService>();
            var pickedImport = services.GetRequiredService<TapalPickedImportBudgetAndProvenanceService>();
            var directComposer = services.GetRequiredService<TapalDirectComposerExtensionsPolicyService>();
            var clientConnectors = services.GetRequiredService<TapalClientDirectAppConnectionsService>();
            var sharedWorkspace = services.GetRequiredService<TapalSharedWorkspacePolicyService>();
            var unicodeTemporal = services.GetRequiredService<TapalUnicodeMailAndTemporalSemanticsService>();

            Assert.NotNull(advisory);
            Assert.NotNull(enterpriseChat);

            // AppLifecycleTransitionCoordinator pre-transition & rollback gates
            var validDigest = new string('a', 64);
            var gateReq = updateService.BuildTapalPreTransitionGateRequest(
                AppLifecycleTransitionKind.InPlaceUpdate,
                new AppSemanticVersion(1, 0, 0),
                new AppSemanticVersion(1, 1, 0),
                AppWorkDrainStatus.Drained,
                unresolvedFormRecoveryCount: 0,
                hasUnknownHeldOutcomes: false,
                snapshotProof: new AppPreTransitionSnapshotProof("snap-pre-update", true, true, true, true, true, validDigest));
            Assert.True(updateService.EvaluatePreTransitionGate(gateReq).IsApproved);
            Assert.False(updateService.EvaluateReleaseRollback(new AppReleaseRollbackRequest(
                "tapal",
                new AppSemanticVersion(1, 1, 0),
                new AppSemanticVersion(1, 0, 0),
                validDigest,
                new string('b', 64),
                "op-token",
                gateReq.SnapshotProof)).IsApproved);

            // ContinuityTransportRoutingCoordinator + NativeSurfaceGeometryEpochGuard
            var candidate = new ContinuityTransportRouteCandidate("route-1", "issuer-1", 10, "dev-b", "acct-1", true);
            Assert.Equal(ContinuityTransportRoutePhase.RouteCandidateRegistered,
                multiDevice.RegisterTransportRoute(candidate).Phase);
            var lockedAccept = multiDevice.TryAcceptTransportRoute(
                "route-1", "issuer-1", 10, new ContinuityRecipientIdentity("dev-b", "acct-1", true, true), isDeviceUnlocked: false);
            Assert.Equal(ContinuityTransportRoutePhase.AcceptedByAuthenticatedRecipient, lockedAccept.Phase);
            Assert.False(lockedAccept.CanRevealPrivateProjection);
            Assert.Equal(ContinuityTransportRoutePhase.Retired, multiDevice.RetireTransportRoute("route-1").Phase);

            var gEpoch = multiDevice.CurrentSurfaceGeometryEpoch;
            var viewToken = new object();
            Assert.True(multiDevice.TryAdmitSurfaceMeasurement(gEpoch, viewToken, new NativeSurfacePixelRect(0, 0, 640, 480), out _));
            multiDevice.InvalidateSurfaceGeometry(new object());
            Assert.False(multiDevice.TryAdmitSurfaceMeasurement(gEpoch, viewToken, new NativeSurfacePixelRect(0, 0, 640, 480), out _));

            // DesignTokenBrandOverlayEvaluator + ValidateFigmaVariableBridge
            var overlayEval = brandBridge.EvaluateBrandOverlay(brandBridge.CreateDefaultTapalBrandOverlay());
            Assert.True(overlayEval.IsValid);
            Assert.True(overlayEval.LightContrastRatio >= 4.5);
            Assert.True(overlayEval.DarkContrastRatio >= 4.5);

            var roles = brandBridge.ParseCanonicalColorRolesJson("{\"schemaVersion\":1,\"colours\":{\"accent.primary\":{\"light\":\"#0B57D0\",\"dark\":\"#7CACF8\"}}}");
            Assert.True(brandBridge.ValidateTapalFigmaVariableBridge(
                [new DesignFigmaVariableBridgeEntry("accent.primary", "VariableCollectionId:1:1", "VariableID:1:2", "Light", validDigest, DesignFeatureReviewTag.Approved)],
                roles,
                validDigest).IsValid);

            // ProductivityWorkflowCoordinator read window & conditional mutation
            var taskId = new ProductivityRecordIdentity("tasks", "t-1", "inc-1", 2);
            var taskItem = new PortableTaskItemSnapshot(taskId, "Review Wave 25", ProductivityTaskStatus.InProgress,
                ProductivityTaskPriority.High, null, DateTimeOffset.UtcNow);
            Assert.True(productivity.TryValidateTaskReadWindow(
                new ProductivityWindowResult<PortableTaskItemSnapshot>(ProductivityWorkflowDisposition.Available, QueryReadCoverageKind.Complete, "ep-25", [taskItem]),
                "ep-25",
                out _));
            var unknownMut = productivity.EvaluateConditionalTaskMutation(
                taskId, taskId, ProductivityMutationDisposition.UnknownEffect, null);
            Assert.Equal(ProductivityMutationDisposition.UnknownEffect, unknownMut.Disposition);

            // QueryPagingDraftCoordinator, ModalOverlayInputPolicyEvaluator, WorkspacePrincipalLinearizationCoordinator
            var initialCriteria = new QueryCriteriaKey("acct-1", "inbox", "wave25", 1);
            var draft = new EditableDraftSnapshot("draft-1", "Important note", 1, true);
            var qState = pagingDrafts.CreateInitial(initialCriteria, draft);
            qState = pagingDrafts.ApplyPageResult(qState, initialCriteria, new QueryCursorToken("cur-1", initialCriteria, 1), false);
            var nextCriteria = initialCriteria with { FilterQuery = "other" };
            var updatedQ = pagingDrafts.UpdateCriteria(qState, nextCriteria);
            Assert.Null(updatedQ.NextCursor);
            Assert.True(updatedQ.WasCursorInvalidatedByCriteriaChange);
            Assert.Equal("Important note", updatedQ.EditableDraft.RawText);

            var modalEscapeBusy = modalInput.Evaluate(new ModalOverlayInputRequest(
                true, true, HasPendingInFlightOperation: true, TargetIsInsideModal: true, IsPointerOverEditableControl: false,
                ModalOverlayInputKind.Escape, "prior-btn"));
            Assert.False(modalEscapeBusy.ShouldInvokeSynchronousClose);
            Assert.True(modalEscapeBusy.PreservesInFlightOperationCustody);

            var wpDesc = new WorkspacePrincipalDescriptor("ws-1", "owner-1", 1, "policy-1", true);
            Assert.True(principalLin.TryBeginOriginalUse(wpDesc, 1).IsTransitionAccepted);
            Assert.False(principalLin.TryCommitConfiguration("ws-1", 1, relyOnlyOnPointwiseIsCurrentCheck: true).IsTransitionAccepted);
            principalLin.CompleteOriginalUse("ws-1");
            Assert.True(principalLin.TryCommitConfiguration("ws-1", 1, relyOnlyOnPointwiseIsCurrentCheck: false).IsTransitionAccepted);

            // Check remaining DI services execute cleanly
            Assert.NotNull(peerChatEngine);
            Assert.NotNull(pollsLocation);
            Assert.NotNull(keyBackup);
            Assert.NotNull(moduleAdoption);
            Assert.NotNull(portability);
            Assert.NotNull(boundedExec);
            Assert.NotNull(mergeConflict);
            Assert.NotNull(multiClean);
            Assert.NotNull(rawMime);
            Assert.NotNull(exportGuard);
            Assert.NotNull(pickedImport);
            Assert.NotNull(directComposer);
            Assert.NotNull(clientConnectors);
            Assert.NotNull(sharedWorkspace);
            Assert.NotNull(unicodeTemporal);
        }
        finally
        {
            await actor.CloseAdmission();
            try { Directory.Delete(root, true); } catch { }
        }
    }

    [Fact]
    public void PeerChat_Wave12H_12I_engines_and_Sovereign_portability_operations_enforce_Batch9_contracts()
    {
        var acctRef = new PeerChatAccountReference("ep-1", "tapal-chat", "acct-1", "inc-1");
        var convRef = new PeerChatConversationReference(acctRef, "!room:example.org", "room-inc-1");
        var msgRef = new PeerChatMessageReference(convRef, "$ev1", "msg-inc-1");
        var now = DateTimeOffset.UtcNow;

        var engine = new TapalPeerChatPolicyEngineService();
        // L3081 Room/Space membership & federation policy
        var spaceRoom = new PeerChatRoomHierarchySnapshot(convRef, PeerChatRoomKind.Space, PeerChatHistoryVisibility.Joined, "!parent:example.org", "#eng:example.org", 3);
        var joinedMod = new PeerChatMembershipSnapshot(convRef, "@alice:example.org", PeerChatMembershipState.Joined, PeerChatMemberRole.Moderator, CanInvite: true, CanModerate: true, now);
        Assert.False(engine.EvaluateSpaceMembershipScope(spaceRoom, joinedMod, PeerChatModerationActionKind.Invite, false, true, federationAllowed: false).IsAllowed);
        Assert.True(engine.EvaluateSpaceMembershipScope(spaceRoom, joinedMod, PeerChatModerationActionKind.Kick, false, false, federationAllowed: false).IsAllowed);

        // L3082 Timeline relation & edit downgrade block
        var badEdit = engine.ReconcileTimelineRelation(
            convRef, convRef,
            new PeerChatEventRelation(PeerChatRelationKind.EditRevision, "$ev1", "@alice:example.org", now),
            msgRef, targetExists: true, targetOriginalSenderId: "@alice:example.org",
            targetRedacted: false, targetDecryptable: true, targetWasEncrypted: true, replacementIsEncrypted: false);
        Assert.False(badEdit.IsAccepted);
        Assert.True(badEdit.BlockedPlaintextDowngrade);

        var okReply = engine.ReconcileTimelineRelation(
            convRef, convRef,
            new PeerChatEventRelation(PeerChatRelationKind.Reply, "$ev1", "@bob:example.org", now),
            msgRef, targetExists: true, targetOriginalSenderId: "@alice:example.org",
            targetRedacted: false, targetDecryptable: true, targetWasEncrypted: true, replacementIsEncrypted: true);
        Assert.True(okReply.IsAccepted);
        Assert.StartsWith("innvt-chat://", okReply.StableEventLink, StringComparison.Ordinal);

        // L3083 Rich composer & private media
        var sanitized = engine.SanitizeComposerRichText("Hello @bob", new PeerChatRichTextPolicy(512, AllowMentions: true, AllowCodeBlocks: true, AllowQuotes: true));
        Assert.True(sanitized.IsAccepted);
        var mediaRevoked = engine.EvaluatePrivateMediaTransfer("tr-1", "acct-1", "!room:example.org",
            new PeerChatAttachmentTransferDescriptor("att-1", "report.pdf", "application/pdf", 1024, true),
            explicitPermissionGranted: true, accessRevoked: true, exposesPlaintextToScanner: false);
        Assert.False(mediaRevoked.CanTransmitOrOpen);
        Assert.False(mediaRevoked.InfersDeliveryOrEncryptionFromProgressOrName);

        // L3086 Device trust (no display name/homeserver assertion; block plaintext downgrade)
        var devMismatch = new PeerChatDeviceVerificationSnapshot(acctRef, "@bob:example.org", "DEV-B", PeerChatDeviceTrustState.KeyChangedMismatch, PeerChatKeyBackupState.EnabledReady, now);
        Assert.False(engine.EvaluateDeviceTrust(devMismatch, PeerChatEncryptionState.Required).IsEncryptionDeliveryPermitted);

        // L3088 Outbox & restart safety + backoff gap recovery
        var outboxEntry = new PeerChatOutboxEntry(convRef, "tx-99", PeerChatOutboxDeliveryState.Sending, now);
        var ambiguous = engine.ReconcileOutboxSendAttempt(outboxEntry,
            new MatrixSendReceipt(MatrixSendOutcome.PossibleEntryUnknown, "!room:example.org", "tx-99", null, null, null, new TimeoutException(), null, true), now);
        var restart = engine.EvaluateOutboxRestartRecovery(ambiguous);
        Assert.True(restart.IsAutomaticReplayForbidden);
        Assert.True(restart.RequiresManualConfirmationBeforeRetry);

        // L3089 Search scope (no plaintext server search on E2EE) + notification privacy
        var badSearch = engine.EvaluateLocalSearchScope(
            new PeerChatSearchScopeSnapshot(acctRef, null, "secret", true, IsIndexCoverageComplete: false, 0, 20),
            PeerChatEncryptionState.Required, requestsServerSidePlaintextSearch: true);
        Assert.False(badSearch.IsPermitted);
        var lockNote = engine.EvaluateNotificationPrivacy(
            new PeerChatNotificationPolicy(acctRef, PeerChatNotificationMode.AllMessages, AllowLockScreenPreviews: false, OsNotificationPermissionGranted: true),
            acctRef, isScreenLocked: true, isMentionForOwner: true, requestedBackgroundMarkRead: false);
        Assert.True(lockNote.ShouldDisplayNotification);
        Assert.False(lockNote.ShowMessageBodyPreview);

        // C1473-S08 Call prejoin stays honestly non-native when unbound (L3090/L3165 stay pending)
        var prejoin = engine.EvaluateCallPrejoin(new PeerChatCallPrejoinRequest(
            "acct-1", "!room:example.org", PeerChatCallTopology.OneToOne,
            new PeerChatCallServerCapabilityReport(true, true, true, true, IsNativeMediaBackendBound: false, IsWebExperimentalOnly: true),
            true, false, false, PeerChatMediaPermissionState.Granted, PeerChatMediaPermissionState.NotRequested, PeerChatMediaPermissionState.NotRequested,
            "mic-1", null, null, [new PeerChatMediaDeviceDescriptor("mic-1", PeerChatMediaDeviceKind.AudioInput, "Built-in Mic")]));
        Assert.True(prejoin.IsAdmitted);
        Assert.False(prejoin.IsNativeParityQualified);

        // L3084 Polls & Location privacy, L3087 Key backup, L3815 Optional module adoption
        var pollsLoc = new TapalPeerChatPollsAndLocationPolicyService();
        Assert.True(pollsLoc.EvaluatePollAction(new ChatPollActionRequest("acct-1", "!r", "p1", "@a", "@a", 1, PollProtocolVariant.Msc3381Experimental, false, true, ["opt-1"])).ShowsUnsupportedOrIncompleteNotice);
        Assert.False(pollsLoc.EvaluateLocationShare(new ChatLocationShareRequest("acct-1", "!r", "@r members", ChatLocationSharingScope.LiveBounded, PeerChatMediaPermissionState.Denied, true, false, TimeSpan.FromMinutes(15))).IsPermitted);
        Assert.False(pollsLoc.EvaluateLocationShare(new ChatLocationShareRequest("acct-1", "!r", "@r members", ChatLocationSharingScope.LiveBounded, PeerChatMediaPermissionState.Granted, true, false, TimeSpan.FromMinutes(15))).ErasesRemoteCopiesOnExpiry);

        var keyBackup = new TapalPeerChatKeyBackupPolicyService();
        Assert.False(keyBackup.EvaluateKeyBackupOperation(
            new PeerChatDeviceVerificationSnapshot(acctRef, "@a", "D1", PeerChatDeviceTrustState.VerifiedExplicitly, PeerChatKeyBackupState.EnabledReady, now),
            isIdentityReset: true, hasIrreversibleLossConfirmation: false, preservesOriginalEncryptedRecords: true, treatsCopiedAccountAsAuth: false).IsPermitted);

        var modules = new TapalOptionalModuleCompositionService().EvaluateModules(false, false, false, true, false, false, false);
        Assert.All(modules, m => Assert.False(m.IsBackendReady));

        // L3075 & L3077 Sovereign Portability & Operations
        var sov = new TapalSovereignPortabilityAndOperationsService();
        var exitBad = sov.PlanPortableExportOrMigration(SovereignBackupArtifactClass.PortableOpenFormatExit, "tapal-mbox-v1", 3,
            isCopyFirstReadOnlySource: true, hasVerifiedPreview: true, attemptsSilentCredentialOrIdRebinding: true, 2, true, true, null);
        Assert.False(exitBad.IsAllowed);
        var exitOk = sov.PlanPortableExportOrMigration(SovereignBackupArtifactClass.PortableOpenFormatExit, "tapal-mbox-v1", 3,
            isCopyFirstReadOnlySource: true, hasVerifiedPreview: true, attemptsSilentCredentialOrIdRebinding: false, 2, true, true,
            new AppPreTransitionSnapshotProof("snap-exit", true, true, true, true, true, new string('c', 64)));
        Assert.True(exitOk.IsAllowed);
        Assert.NotEmpty(exitOk.MandatoryDisclosures);
        Assert.NotEmpty(exitOk.SupportedInteropSpecs);
    }

    [Fact]
    public void Batch9_Architecture_OfflineMerge_Cleaning_Export_PickedImport_DirectComposer_Connectors_Workspace_and_Unicode_pass()
    {
        // L853 Bounded execution + redacted correlated diagnostics
        using var exec = new TapalBoundedExecutionAndDiagnosticsService(maxQueueCapacity: 2);
        var a1 = exec.TryAdmitOperation("sync-a", "corr-1");
        Assert.True(a1.IsAdmitted);
        Assert.True(exec.TryAdmitOperation("sync-a", "corr-1").IsCoalescedDuplicate);
        Assert.True(exec.TryAdmitOperation("sync-b", "corr-2").IsAdmitted);
        Assert.True(exec.TryAdmitOperation("sync-c", "corr-3").RejectedByQueueBackpressure);
        var evt = exec.RecordDiagnostic("corr-1", "sync", "Token Bearer abc.123 failed for user@example.com in /Users/jp/secret");
        Assert.DoesNotContain("abc.123", evt.RedactedMessage, StringComparison.Ordinal);
        Assert.DoesNotContain("user@example.com", evt.RedactedMessage, StringComparison.Ordinal);

        // L1323 Offline merge conflict resolution
        var mergeSvc = new TapalOfflineMergeConflictService();
        var conflict = mergeSvc.EvaluateIncomingMerge("c-1", "mail-inbox",
            new SyncIncomingEventEnvelope("ev-1", 5, "tok-5", HasConcurrentLocalEdit: true), DateTimeOffset.UtcNow, isFinancialOrAuditDomain: true);
        Assert.False(conflict.IsResolved);
        Assert.Equal(OfflineMergeResolutionAction.HoldForReview, conflict.PendingAction);
        var resolved = mergeSvc.ApplyResolutionDecision("c-1", OfflineMergeResolutionAction.FieldMerge, hasExplicitUserConfirmation: true);
        Assert.True(resolved.IsResolved);
        Assert.False(resolved.UsedSilentLastWriteWins);

        // L1479, L1780, L1936, L2060, L2061, L2062, L2065
        var multiClean = new TapalMultiAccountCleaningBatchService().EvaluateCrossAccountApply(
        [
            new("a1", "inc-1", true, true, "Trash", 12, 2, true),
            new("a2", "inc-2", true, false, null, 4, 0, true)
        ]);
        Assert.False(multiClean.InferredAllAccountSuccessFromLocalMatch);
        Assert.Equal(1, multiClean.SucceededAccountCount);
        Assert.Equal(1, multiClean.SkippedAccountCount);

        var rawPartial = new TapalRawMimeProjectionGuardService().ClassifyAcrossSurfaces(RawMimeProjectionState.RawRetainedPartial, 0, false);
        Assert.False(rawPartial.AllowsAutomationsOrBulkActions);
        Assert.False(rawPartial.TreatsZeroExposedAttachmentsAsVerifiedEmpty);

        var exportGuard = new TapalMailExportPolicyGuardService();
        Assert.False(exportGuard.EvaluateRoute(MailExportRouteKind.SelectedOriginalEmlRecovery, 3, 1024, true).IsAdmitted);
        Assert.False(exportGuard.EvaluateRoute(MailExportRouteKind.LegacyAccountBound64MiBEml, 1, TapalMailExportPolicyGuardService.LegacyAccountEmlMaxBytes + 1, true).IsAdmitted);

        var picked = new TapalPickedImportBudgetAndProvenanceService();
        var scratch = new byte[] { 1, 2, 3, 4 };
        var streamVerdict = picked.EvaluatePickedMboxStreamRead(1000, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(10), true, false, scratch);
        Assert.True(streamVerdict.WithinWholeFileBudget && streamVerdict.ZeroedTemporaryBuffers);
        Assert.All(scratch, b => Assert.Equal((byte)0, b));
        Assert.Equal(PickedImportRunLifecycleState.InterruptedRequiresFreshGrant,
            picked.ReconcileGrantRunAndCommits("r-1", "g-1", hasActiveOneShotStreamGrant: false, priorRunCrashedOrGrantExpired: true, attemptsResumeByNameUriSizeOrPartialHash: true, 10, 5).State);
        Assert.Equal(PickedImportRunLifecycleState.HeldRemainder,
            picked.ReconcileGrantRunAndCommits("r-2", "g-2", true, false, false, 10, 4).State);
        Assert.True(picked.EvaluatePickedFolderEnumeration(isLocalGrantDurable: false, 10, 1, 1024, true).VisiblyHeldNonlocalOrExpiringGrant);

        // L2640, L2641, L2852, L2856, L3071
        var composerExt = new TapalDirectComposerExtensionsPolicyService();
        Assert.False(composerExt.EvaluateClientDirectMailMerge(false, true, ["a@b.com"], true, true, 10).VisibleInDefaultSoloShell);
        Assert.False(composerExt.EvaluateConfidentialDeliveryOption(false, false, false).ShouldShowOptionForProvider);

        var conn = new TapalClientDirectAppConnectionsService();
        Assert.False(conn.RegisterConnector(new ClientConnectorPermissionRecord("c1", "TodoApp", "a1", "inc1", 1, "tasks", "api.example", ClientConnectorAccessTier.ReadOnly, UsesOnlyMailOAuthScope: true, false, false, false)).IsAdmitted);
        Assert.True(conn.RegisterConnector(new ClientConnectorPermissionRecord("c2", "TodoApp", "a1", "inc1", 1, "tasks", "api.example", ClientConnectorAccessTier.DraftOnly, false, false, false, true)).IsAdmitted);
        Assert.False(conn.EvaluateConnectorAction("c2", "a1", "inc1", 1, ClientConnectorAccessTier.DraftOnly, isOnline: false, hasExplicitUserPreviewConfirmation: true, DateTimeOffset.UtcNow).IsAdmitted);

        var ws = new TapalSharedWorkspacePolicyService().EvaluateWorkspaceSlice(true, true, false, claimsFullTeamMode: false);
        Assert.True(ws.IsAdmitted);
        Assert.False(ws.VisibleInSoloMode);

        // L3624 Unicode EAI/IDN/Bidi/Timezone
        var uni = new TapalUnicodeMailAndTemporalSemanticsService();
        Assert.False(uni.EvaluateRecipientOrSenderAddress("अभि", "अभि@example.org", providerSupportsSmtpUtf8: false).CanSendOverProvider);
        var eaiOk = uni.EvaluateRecipientOrSenderAddress("अभि", "अभि@münchen.de", providerSupportsSmtpUtf8: true);
        Assert.True(eaiOk.CanSendOverProvider);
        Assert.Contains('\u2068', eaiOk.BidiIsolatedDisplayHeader);
        Assert.StartsWith("xn--", eaiOk.PunycodeDomain, StringComparison.Ordinal);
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
}
