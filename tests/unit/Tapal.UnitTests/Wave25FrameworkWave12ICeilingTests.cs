// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using Innvt.Framework.Abstractions.Lifecycle;
using Innvt.Framework.Abstractions.Presentation;
using Innvt.Framework.Abstractions.Productivity;
using Innvt.Framework.Chat.Abstractions;
using Innvt.Framework.Core.Lifecycle;
using Innvt.Framework.Core.Presentation;
using Innvt.Framework.Core.Productivity;

namespace Tapal.UnitTests;

public sealed class Wave25FrameworkWave12ICeilingTests
{
    [Fact]
    public void AppLifecycleTransitionCoordinator_enforces_pre_transition_drain_snapshot_and_constant_time_rollback()
    {
        var digest = new string('a', 64);
        var proof = new AppPreTransitionSnapshotProof("snap-v1", true, true, true, true, true, digest);

        var ok = AppLifecycleTransitionCoordinator.EvaluatePreTransitionGate(new AppPreTransitionGateRequest(
            "tapal",
            AppLifecycleTransitionKind.InPlaceUpdate,
            new AppSemanticVersion(1, 0, 0),
            new AppSemanticVersion(1, 1, 0),
            AppWorkDrainStatus.Drained,
            UnresolvedFormRecoveryCount: 0,
            HasUnknownHeldOutcomes: false,
            SnapshotProof: proof));
        Assert.True(ok.IsApproved);
        Assert.True(ok.MustPreserveCurrentCredentials);

        var dirtyForms = AppLifecycleTransitionCoordinator.EvaluatePreTransitionGate(new AppPreTransitionGateRequest(
            "tapal",
            AppLifecycleTransitionKind.SchemaMigration,
            new AppSemanticVersion(1, 0, 0),
            new AppSemanticVersion(1, 1, 0),
            AppWorkDrainStatus.Drained,
            UnresolvedFormRecoveryCount: 2,
            HasUnknownHeldOutcomes: false,
            SnapshotProof: proof));
        Assert.False(dirtyForms.IsApproved);
        Assert.Equal("unresolved_form_recovery_inputs", dirtyForms.RefusalReason);

        var badDigestRollback = AppLifecycleTransitionCoordinator.EvaluateRollback(new AppReleaseRollbackRequest(
            "tapal",
            new AppSemanticVersion(1, 1, 0),
            new AppSemanticVersion(1, 0, 0),
            digest,
            new string('f', 64),
            "op-123",
            proof));
        Assert.False(badDigestRollback.IsApproved);

        var okRollback = AppLifecycleTransitionCoordinator.EvaluateRollback(new AppReleaseRollbackRequest(
            "tapal",
            new AppSemanticVersion(1, 1, 0),
            new AppSemanticVersion(1, 0, 0),
            digest,
            digest,
            "op-123",
            proof));
        Assert.True(okRollback.IsApproved);
        Assert.True(okRollback.MustPreserveLaterCredentialRotations);
    }

    [Fact]
    public void DesignTokenBrandOverlayEvaluator_validates_contrast_json_and_figma_variable_bridge()
    {
        var validProfile = new DesignBrandOverlayProfile(
            1,
            DesignTokenBrandOverlayEvaluator.BrandOverlayModeV1,
            new DesignBrandColorPair("#0B57D0", "#7CACF8"),
            new DesignBrandColorPair("#FFFFFF", "#062E6F"),
            "Tapal");
        var eval = DesignTokenBrandOverlayEvaluator.EvaluateBrandOverlay(validProfile);
        Assert.True(eval.IsValid);
        Assert.True(eval.LightContrastRatio >= 4.5);
        Assert.True(eval.DarkContrastRatio >= 4.5);

        var lowContrast = DesignTokenBrandOverlayEvaluator.EvaluateBrandOverlay(new DesignBrandOverlayProfile(
            1,
            DesignTokenBrandOverlayEvaluator.BrandOverlayModeV1,
            new DesignBrandColorPair("#CCCCCC", "#444444"),
            new DesignBrandColorPair("#FFFFFF", "#000000")));
        Assert.False(lowContrast.IsValid);
        Assert.Equal("light_contrast_below_minimum", lowContrast.RefusalReason);

        var sha = new string('c', 64);
        var roles = new HashSet<string>(StringComparer.Ordinal) { "accent.primary", "accent.onAccent" };
        var bridgeOk = DesignTokenBrandOverlayEvaluator.ValidateFigmaVariableBridge(
            [new DesignFigmaVariableBridgeEntry("accent.primary", "Col", "Var", "Light", sha, DesignFeatureReviewTag.Approved)],
            roles,
            sha);
        Assert.True(bridgeOk.IsValid);

        var badRole = DesignTokenBrandOverlayEvaluator.ValidateFigmaVariableBridge(
            [new DesignFigmaVariableBridgeEntry("unknown.role", "Col", "Var", "Light", sha, DesignFeatureReviewTag.Pending)],
            roles,
            sha);
        Assert.False(badRole.IsValid);
    }

    [Fact]
    public void ProductivityWorkflowCoordinator_enforces_epoch_bounds_and_unknown_effect_preservation()
    {
        var id = new ProductivityRecordIdentity("tasks", "rec-1", "inc-1", 4);
        var task = new PortableTaskItemSnapshot(id, "Verify epoch", ProductivityTaskStatus.Open,
            ProductivityTaskPriority.Normal, null, DateTimeOffset.UtcNow);
        var window = new ProductivityWindowResult<PortableTaskItemSnapshot>(
            ProductivityWorkflowDisposition.Available, QueryReadCoverageKind.Complete, "ep-1", [task]);

        Assert.True(ProductivityWorkflowCoordinator.TryValidateReadWindow(window, "ep-1", out _));
        Assert.False(ProductivityWorkflowCoordinator.TryValidateReadWindow(window, "ep-2", out var err));
        Assert.Equal("stale_query_epoch", err);

        var drift = ProductivityWorkflowCoordinator.EvaluateConditionalMutation(
            id,
            id with { Revision = 5 },
            ProductivityMutationDisposition.Acknowledged,
            task);
        Assert.Equal(ProductivityMutationDisposition.RevisionConflict, drift.Disposition);

        var unknown = ProductivityWorkflowCoordinator.EvaluateConditionalMutation(
            id,
            id,
            ProductivityMutationDisposition.UnknownEffect,
            task);
        Assert.Equal(ProductivityMutationDisposition.UnknownEffect, unknown.Disposition);
        Assert.Null(unknown.UpdatedSnapshot);
    }

    [Fact]
    public void PeerChatPolicyEvaluators_and_CallSessionPolicyEvaluator_enforce_S01_through_S12()
    {
        var now = DateTimeOffset.UtcNow;
        var acct = new PeerChatAccountReference("e1", "chat", "acct-1", "inc-1");
        var conv = new PeerChatConversationReference(acct, "!room:example.org", "r-inc");
        var msg = new PeerChatMessageReference(conv, "$e1", "m-inc");

        var banAction = PeerChatRoomMembershipPolicyEvaluator.EvaluateMembershipAction(
            new PeerChatMembershipSnapshot(conv, "@u:ex", PeerChatMembershipState.Banned, PeerChatMemberRole.Member, true, true, now),
            PeerChatModerationActionKind.Join);
        Assert.False(banAction.IsLocallyPermitted);

        var rel = PeerChatTimelineReconciler.ReconcileRelation(
            conv, conv, new PeerChatEventRelation(PeerChatRelationKind.Reply, "$e1", "@a:ex", now),
            targetExists: true, targetOriginalSenderId: "@a:ex", targetRedacted: false, targetDecryptable: true);
        Assert.Equal(PeerChatTimelineReconciliationStatus.Applied, rel.Status);
        Assert.True(PeerChatTimelineReconciler.TryBuildStableEventLink(msg, out var stableLink));
        Assert.Contains("innvt-chat://", stableLink, StringComparison.Ordinal);

        var ext = PeerChatExtensionConsentEvaluator.Evaluate(
            new PeerChatExtensionConsentSnapshot(acct, "bot-1", true, true, true, now),
            acct,
            PeerChatExtensionActionKind.FinancialPosting);
        Assert.False(ext.IsAllowed);

        var dedupe = new BoundedExtensionEventDeduplicator(2);
        Assert.True(dedupe.TryAdmitEvent("acct-1", "ev-1"));
        Assert.False(dedupe.TryAdmitEvent("acct-1", "ev-1"));
        Assert.True(dedupe.TryAdmitEvent("acct-1", "ev-2"));
        Assert.True(dedupe.TryAdmitEvent("acct-1", "ev-3")); // evicts ev-1
        Assert.True(dedupe.TryAdmitEvent("acct-1", "ev-1"));

        var gov = PeerChatGovernancePolicyEvaluator.Evaluate(new PeerChatGovernanceRequest(
            new PeerChatGovernanceCapabilitySnapshot("org-1", false, false, true, 30),
            RequiresPaidLicenseAssetForCoreSelfHost: false,
            DisclosesAuditPlaintextRecipients: false,
            ClaimsAutomaticComplianceOrZeroMetadata: false,
            CoversContentScanning: false));
        Assert.False(gov.IsPolicyValid);

        var backoff = PeerChatSyncBackoffPolicy.ComputeRetry(
            new PeerChatSyncCursorBoundary(acct, PeerChatSyncLifecycleState.IncrementalSync, "s1", "p1", now, 2),
            cursorGapDetected: true);
        Assert.Equal(PeerChatSyncLifecycleState.GapRecoveryRequired, backoff.NextState);

        var callRetire = PeerChatCallSessionPolicyEvaluator.EvaluateRetirement("call-1", 0, 1, null);
        Assert.True(callRetire.IsHeldUnknown);
        Assert.False(callRetire.IsCleanlyRetired);
    }

    [Fact]
    public void ContinuityRouting_QueryPagingDraft_ModalOverlay_and_WorkspaceLinearization_pass()
    {
        var routing = new ContinuityTransportRoutingCoordinator();
        var cand = new ContinuityTransportRouteCandidate("r1", "iss-1", 1, "dev-2", "acct-1", true);
        Assert.Equal(ContinuityTransportRoutePhase.RefusedForeignOrStale,
            routing.RegisterRouteCandidate(cand, usedNonceOnlyWithoutIssuer: true).Phase);
        Assert.Equal(ContinuityTransportRoutePhase.RouteCandidateRegistered,
            routing.RegisterRouteCandidate(cand).Phase);

        var c1 = new QueryCriteriaKey("acct-1", "inbox", "q1", 1);
        var d1 = new EditableDraftSnapshot("d1", "Keep typing", 2, true);
        var st = QueryPagingDraftCoordinator.CreateInitial(c1, d1);
        st = QueryPagingDraftCoordinator.ApplyPageFailure(st, c1, "page error", failedAfterAcceptedRows: true);
        Assert.True(st.HasPartialPageNoticeFailure);
        Assert.Equal("Keep typing", st.EditableDraft.RawText);

        var modalTab = ModalOverlayInputPolicyEvaluator.Evaluate(new ModalOverlayInputRequest(
            true, true, false, TargetIsInsideModal: false, false, ModalOverlayInputKind.TabForward, "btn"));
        Assert.True(modalTab.ShouldConsumeInModal);
        Assert.True(modalTab.ShouldTrapFocusInsideModal);

        var lin = new WorkspacePrincipalLinearizationCoordinator(new WorkspacePrincipalDescriptor("ws", "own", 1, "pol", true));
        Assert.False(lin.BeginRevocationOrTransfer(new WorkspacePrincipalDescriptor("ws", "own2", 1, "pol", true)).IsTransitionAccepted);
        Assert.True(lin.BeginRevocationOrTransfer(new WorkspacePrincipalDescriptor("ws", "own2", 2, "pol", true)).IsTransitionAccepted);
    }
}
