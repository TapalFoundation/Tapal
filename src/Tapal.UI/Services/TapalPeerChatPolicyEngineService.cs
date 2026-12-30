// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using Innvt.Framework.Chat.Abstractions;
using Innvt.Framework.Chat.Matrix;

namespace Tapal.App.Services;

public sealed record PeerChatSpaceModerationOutcome(
    bool IsAllowed,
    bool PreservesSourceLink,
    string? HonestStateMessage,
    string? RefusalReason = null);

public sealed record PeerChatTimelineMutationVerdict(
    bool IsAccepted,
    bool BlockedPlaintextDowngrade,
    bool BlocksUnrelatedDomainTrigger,
    PeerChatTimelineReconciliationOutcome? Outcome,
    string? StableEventLink,
    string? RefusalReason = null);

public sealed record PeerChatMediaTransferStateRecord(
    string TransferId,
    string AccountId,
    string ConversationId,
    bool CanTransmitOrOpen,
    bool DisclosesPlaintextThumbnailOrScanner,
    bool InfersDeliveryOrEncryptionFromProgressOrName,
    bool IsCanceled,
    bool AccessRevoked,
    string? RefusalReason = null);

/// <summary>
/// Tapal host unifying Wave 12H/12I PeerChat evaluators (<c>C1473-S01..S10</c>) across
/// room/Space membership (<c>L3081</c>), timeline relations & receipts (<c>L3082</c>),
/// safe rich-text & private media (<c>L3083</c>), device trust & verification (<c>L3086</c>),
/// durable outbox & restart recovery (<c>L3088</c>), local encrypted search & notification privacy (<c>L3089</c>),
/// and call session prejoin/lifecycle (<c>C1473-S08</c>).
/// </summary>
public sealed class TapalPeerChatPolicyEngineService
{
    public PeerChatMembershipActionDecision EvaluateRoomMembershipAction(
        PeerChatMembershipSnapshot snapshot,
        PeerChatModerationActionKind action,
        long? expectedRevision = null,
        long? observedRevision = null) =>
        PeerChatRoomMembershipPolicyEvaluator.EvaluateMembershipAction(
            snapshot,
            action,
            expectedRevision,
            observedRevision);

    public PeerChatHistoryAccessVerdict EvaluateRoomHistoryAccess(
        PeerChatRoomHierarchySnapshot room,
        PeerChatMembershipState memberState) =>
        PeerChatRoomMembershipPolicyEvaluator.EvaluateHistoryAccess(room, memberState);

    public PeerChatSpaceModerationOutcome EvaluateSpaceMembershipScope(
        PeerChatRoomHierarchySnapshot room,
        PeerChatMembershipSnapshot membership,
        PeerChatModerationActionKind action,
        bool isUserIgnoredOrBlocked,
        bool isFederatedExternalMember,
        bool federationAllowed)
    {
        ArgumentNullException.ThrowIfNull(room);
        ArgumentNullException.ThrowIfNull(membership);

        if (isFederatedExternalMember && !federationAllowed)
        {
            return new(false, PreservesSourceLink: true,
                HonestStateMessage: "Federated membership unavailable under private-network room policy.",
                RefusalReason: "federated_membership_forbidden");
        }

        if (isUserIgnoredOrBlocked && action is PeerChatModerationActionKind.Invite or PeerChatModerationActionKind.Join)
        {
            return new(false, PreservesSourceLink: true,
                HonestStateMessage: "Action blocked because participant is ignored or blocked.",
                RefusalReason: "ignored_or_blocked_participant");
        }

        var actionDecision = EvaluateRoomMembershipAction(membership, action);
        var historyAccess = EvaluateRoomHistoryAccess(room, membership.State);
        if (!actionDecision.IsLocallyPermitted)
        {
            return new(false, PreservesSourceLink: true,
                HonestStateMessage: $"Room {room.Kind} action refused ({actionDecision.RefusalReason}).",
                RefusalReason: actionDecision.RefusalReason);
        }

        if (!historyAccess.CanReadVisibleHistory && membership.State == PeerChatMembershipState.Joined)
        {
            return new(false, PreservesSourceLink: true,
                HonestStateMessage: $"History visibility gate active ({historyAccess.RefusalReason}).",
                RefusalReason: historyAccess.RefusalReason);
        }

        return new(true, PreservesSourceLink: true,
            HonestStateMessage: $"Room {room.CanonicalAlias ?? room.Conversation.ConversationId} action admitted pending server authority.");
    }

    public PeerChatTimelineMutationVerdict ReconcileTimelineRelation(
        PeerChatConversationReference activeConversation,
        PeerChatConversationReference eventConversation,
        PeerChatEventRelation relation,
        PeerChatMessageReference sourceMessageReference,
        bool targetExists,
        string? targetOriginalSenderId,
        bool targetRedacted,
        bool targetDecryptable,
        bool targetWasEncrypted,
        bool replacementIsEncrypted,
        bool attemptsUnrelatedDomainAction = false,
        bool outOfOrderPending = false)
    {
        ArgumentNullException.ThrowIfNull(relation);
        ArgumentNullException.ThrowIfNull(sourceMessageReference);

        if (attemptsUnrelatedDomainAction)
        {
            return new(false, BlockedPlaintextDowngrade: false, BlocksUnrelatedDomainTrigger: true,
                Outcome: null, StableEventLink: null, RefusalReason: "reaction_or_relation_cannot_trigger_unrelated_domain_action");
        }

        if (relation.Kind == PeerChatRelationKind.EditRevision)
        {
            var downgradeCheck = MatrixAdvisoryRegressionGuards.ValidateEncryptedReplacement(
                activeConversation.ConversationId,
                eventConversation.ConversationId,
                targetOriginalSenderId,
                relation.ActorSenderId,
                relation.TargetEventId,
                relation.TargetEventId,
                sourceMessageReference.MessageId,
                targetWasEncrypted,
                replacementIsEncrypted);
            if (!downgradeCheck.IsAllowed)
            {
                return new(false, BlockedPlaintextDowngrade: true, BlocksUnrelatedDomainTrigger: false,
                    Outcome: null, StableEventLink: null, RefusalReason: downgradeCheck.AdvisoryId);
            }
        }

        var outcome = PeerChatTimelineReconciler.ReconcileRelation(
            activeConversation,
            eventConversation,
            relation,
            targetExists,
            targetOriginalSenderId,
            targetRedacted,
            targetDecryptable,
            outOfOrderPending);
        var hasLink = PeerChatTimelineReconciler.TryBuildStableEventLink(sourceMessageReference, out var stableLink);
        return new(
            IsAccepted: outcome.Status == PeerChatTimelineReconciliationStatus.Applied,
            BlockedPlaintextDowngrade: false,
            BlocksUnrelatedDomainTrigger: false,
            Outcome: outcome,
            StableEventLink: hasLink ? stableLink : null,
            RefusalReason: outcome.Status == PeerChatTimelineReconciliationStatus.Applied ? null : outcome.Reason);
    }

    public bool ValidateReadReceipt(
        PeerChatReadReceiptSnapshot receipt,
        PeerChatConversationReference expectedConversation) =>
        PeerChatTimelineReconciler.ValidateReadReceipt(receipt, expectedConversation);

    public bool TryBuildStableEventLink(PeerChatMessageReference message, out string stableLink) =>
        PeerChatTimelineReconciler.TryBuildStableEventLink(message, out stableLink);

    public PeerChatSanitizedRichText SanitizeComposerRichText(string rawInput, PeerChatRichTextPolicy policy) =>
        PeerChatRichTextSanitizer.Sanitize(rawInput, policy);

    public PeerChatMediaTransferStateRecord EvaluatePrivateMediaTransfer(
        string transferId,
        string accountId,
        string conversationId,
        PeerChatAttachmentTransferDescriptor attachment,
        bool explicitPermissionGranted,
        bool accessRevoked,
        bool exposesPlaintextToScanner,
        bool isCanceled = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(transferId);
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        ArgumentException.ThrowIfNullOrWhiteSpace(conversationId);

        if (isCanceled)
        {
            return new(transferId, accountId, conversationId, CanTransmitOrOpen: false,
                DisclosesPlaintextThumbnailOrScanner: false, InfersDeliveryOrEncryptionFromProgressOrName: false,
                IsCanceled: true, AccessRevoked: accessRevoked, RefusalReason: "transfer_canceled");
        }

        if (!explicitPermissionGranted)
        {
            return new(transferId, accountId, conversationId, CanTransmitOrOpen: false,
                DisclosesPlaintextThumbnailOrScanner: false, InfersDeliveryOrEncryptionFromProgressOrName: false,
                IsCanceled: false, AccessRevoked: accessRevoked, RefusalReason: "explicit_media_permission_required");
        }

        var verdict = PeerChatAttachmentTransferPolicyEvaluator.Evaluate(attachment, accessRevoked, exposesPlaintextToScanner);
        return new(
            TransferId: transferId,
            AccountId: accountId,
            ConversationId: conversationId,
            CanTransmitOrOpen: verdict.IsAllowed,
            DisclosesPlaintextThumbnailOrScanner: verdict.DisclosesPlaintextThumbnailOrScannerAudience,
            InfersDeliveryOrEncryptionFromProgressOrName: false,
            IsCanceled: false,
            AccessRevoked: accessRevoked,
            RefusalReason: verdict.RefusalReason);
    }

    public PeerChatDeviceTrustVerdict EvaluateDeviceTrust(
        PeerChatDeviceVerificationSnapshot snapshot,
        PeerChatEncryptionState conversationEncryption,
        bool trustClaimBasedOnlyOnDisplayNameOrHomeserver = false)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (trustClaimBasedOnlyOnDisplayNameOrHomeserver)
        {
            return new(false, true, "cached_display_name_or_homeserver_assertion_forbidden_for_device_trust");
        }

        return PeerChatDeviceTrustPolicyEvaluator.Evaluate(snapshot, conversationEncryption);
    }

    public PeerChatOutboxEntry ReconcileOutboxSendAttempt(
        PeerChatOutboxEntry entry,
        MatrixSendReceipt receipt,
        DateTimeOffset observedAtUtc) =>
        MatrixOutboxReconciler.ReconcileSendAttempt(entry, receipt, observedAtUtc);

    public MatrixOutboxRecoveryDecision EvaluateOutboxRestartRecovery(PeerChatOutboxEntry entry) =>
        MatrixOutboxReconciler.EvaluateRestartRecovery(entry);

    public PeerChatSyncBackoffDecision ComputeSyncBackoff(
        PeerChatSyncCursorBoundary boundary,
        bool cursorGapDetected) =>
        PeerChatSyncBackoffPolicy.ComputeRetry(boundary, cursorGapDetected);

    public PeerChatSearchScopeVerdict EvaluateLocalSearchScope(
        PeerChatSearchScopeSnapshot scope,
        PeerChatEncryptionState roomEncryption,
        bool requestsServerSidePlaintextSearch) =>
        PeerChatSearchScopeEvaluator.EvaluateSearchScope(scope, roomEncryption, requestsServerSidePlaintextSearch);

    public IReadOnlyList<PeerChatSearchResultCandidate> FilterAuthorizedSearchResults(
        PeerChatSearchScopeSnapshot scope,
        IEnumerable<PeerChatSearchResultCandidate> candidates) =>
        PeerChatSearchScopeEvaluator.FilterAuthorizedResults(scope, candidates);

    public PeerChatNotificationDecision EvaluateNotificationPrivacy(
        PeerChatNotificationPolicy policy,
        PeerChatAccountReference messageAccount,
        bool isScreenLocked,
        bool isMentionForOwner,
        bool requestedBackgroundMarkRead = false) =>
        PeerChatNotificationPrivacyEvaluator.Evaluate(
            policy,
            messageAccount,
            isScreenLocked,
            isMentionForOwner,
            requestedBackgroundMarkRead);

    public PeerChatCallPrejoinDecision EvaluateCallPrejoin(PeerChatCallPrejoinRequest request) =>
        PeerChatCallSessionPolicyEvaluator.EvaluatePrejoin(request);

    public PeerChatCallPolicyDecision EvaluateCallParticipantUpdate(
        IReadOnlyList<PeerChatCallParticipantState>? roster,
        PeerChatCallParticipantState? candidate,
        bool hasExplicitScreenShareConsent) =>
        PeerChatCallSessionPolicyEvaluator.EvaluateParticipantUpdate(roster, candidate, hasExplicitScreenShareConsent);

    public PeerChatCallPolicyDecision EvaluateCallLifecycleTransition(
        PeerChatCallLifecycleState current,
        PeerChatCallLifecycleState target) =>
        PeerChatCallSessionPolicyEvaluator.EvaluateTransition(current, target);

    public PeerChatCallRetirementReceipt EvaluateCallRetirement(
        string? sessionId,
        int activeMediaTracksRemaining,
        int activeCallbacksRemaining,
        Exception? firstCleanupFailure = null) =>
        PeerChatCallSessionPolicyEvaluator.EvaluateRetirement(
            sessionId,
            activeMediaTracksRemaining,
            activeCallbacksRemaining,
            firstCleanupFailure);
}
