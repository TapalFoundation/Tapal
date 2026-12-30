// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using Innvt.Framework.Abstractions.Lifecycle;
using Innvt.Framework.Chat.Abstractions;
using Innvt.Framework.Core.Lifecycle;

namespace Tapal.App.Services;

public enum PollProtocolVariant
{
    Unsupported = 0,
    Msc3381Experimental = 1,
    Stable = 2
}

public enum ChatLocationSharingScope
{
    OneTime = 0,
    LiveBounded = 1
}

public sealed record ChatPollActionRequest(
    string AccountId,
    string RoomId,
    string PollId,
    string SenderId,
    string ExpectedCreatorId,
    long PollRevision,
    PollProtocolVariant ProtocolVariant,
    bool IsClosingPoll,
    bool ResultsComplete,
    IReadOnlyList<string>? SelectedOptionIds = null);

public sealed record ChatPollActionDecision(
    bool IsAdmitted,
    bool ShowsUnsupportedOrIncompleteNotice,
    PollProtocolVariant Variant,
    string StatusMessage,
    string? RefusalReason = null);

public sealed record ChatLocationShareRequest(
    string AccountId,
    string RoomId,
    string RecipientDisclosure,
    ChatLocationSharingScope Scope,
    PeerChatMediaPermissionState LocationPermission,
    bool UserInitiatedExplicitAction,
    bool AllowsBackgroundCollection,
    TimeSpan? ExpiryDuration);

public sealed record ChatLocationShareVerdict(
    bool IsPermitted,
    bool ErasesRemoteCopiesOnExpiry,
    string DisclosureNotice,
    string? RefusalReason = null);

/// <summary>
/// Capability-qualified Chat polls (tracking MSC3381 vs stable variants) and intentional
/// permission-gated location sharing (<c>TAPAL-CHAT-POLLS-LOCATION-PRIVACY-1</c>, <c>L3084</c>).
/// </summary>
public sealed class TapalPeerChatPollsAndLocationPolicyService
{
    public ChatPollActionDecision EvaluatePollAction(ChatPollActionRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.AccountId)
            || string.IsNullOrWhiteSpace(request.RoomId)
            || string.IsNullOrWhiteSpace(request.PollId)
            || request.PollRevision < 0)
        {
            return new(false, true, request.ProtocolVariant, "Poll context invalid.", "invalid_poll_identity");
        }

        if (request.ProtocolVariant == PollProtocolVariant.Unsupported)
        {
            return new(false, true, PollProtocolVariant.Unsupported,
                "Polls are unsupported by the connected server capability report.",
                "poll_protocol_unsupported");
        }

        if (request.IsClosingPoll
            && !string.Equals(request.SenderId, request.ExpectedCreatorId, StringComparison.Ordinal))
        {
            return new(false, false, request.ProtocolVariant,
                "Only the verified poll creator may close this poll.",
                "poll_close_unauthorized_sender");
        }

        if (!request.IsClosingPoll && (request.SelectedOptionIds is null || request.SelectedOptionIds.Count == 0))
        {
            return new(false, !request.ResultsComplete, request.ProtocolVariant,
                "Select at least one poll option.",
                "empty_poll_vote");
        }

        var partialNotice = !request.ResultsComplete || request.ProtocolVariant == PollProtocolVariant.Msc3381Experimental;
        return new(
            IsAdmitted: true,
            ShowsUnsupportedOrIncompleteNotice: partialNotice,
            Variant: request.ProtocolVariant,
            StatusMessage: request.ResultsComplete
                ? $"Poll {request.PollId} evaluated under {request.ProtocolVariant}."
                : $"Poll {request.PollId} results incomplete ({request.ProtocolVariant}).");
    }

    public ChatLocationShareVerdict EvaluateLocationShare(ChatLocationShareRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!request.UserInitiatedExplicitAction || request.AllowsBackgroundCollection)
        {
            return new(false, ErasesRemoteCopiesOnExpiry: false,
                DisclosureNotice: "Silent or background location collection is prohibited.",
                RefusalReason: "silent_or_background_location_forbidden");
        }

        if (request.LocationPermission != PeerChatMediaPermissionState.Granted)
        {
            return new(false, ErasesRemoteCopiesOnExpiry: false,
                DisclosureNotice: "Location permission must be explicitly granted by OS before sharing.",
                RefusalReason: "location_permission_not_granted");
        }

        if (string.IsNullOrWhiteSpace(request.RecipientDisclosure))
        {
            return new(false, ErasesRemoteCopiesOnExpiry: false,
                DisclosureNotice: "Room/recipient audience must be disclosed before sending location.",
                RefusalReason: "recipient_disclosure_missing");
        }

        if (request.Scope == ChatLocationSharingScope.LiveBounded
            && (!request.ExpiryDuration.HasValue || request.ExpiryDuration.Value <= TimeSpan.Zero || request.ExpiryDuration.Value > TimeSpan.FromHours(8)))
        {
            return new(false, ErasesRemoteCopiesOnExpiry: false,
                DisclosureNotice: "Live location sharing requires a positive bounded stop/expiry duration (max 8h).",
                RefusalReason: "invalid_live_location_expiry");
        }

        return new(
            IsPermitted: true,
            ErasesRemoteCopiesOnExpiry: false,
            DisclosureNotice:
                $"Intentional {request.Scope} location share to {request.RecipientDisclosure}. Stopping or expiry stops future updates only and does NOT erase remote copies already delivered.");
    }
}

public sealed record ChatKeyBackupRecoveryDecision(
    bool IsPermitted,
    PeerChatKeyBackupState BackupState,
    bool PreservesOriginalEncryptedRecords,
    bool RequiresIrreversibleLossConfirmation,
    bool LogsOrExportsRecoveryMaterial,
    string RecoveryArtifactKind,
    string DisclosureSummary,
    string? RefusalReason = null);

/// <summary>
/// PeerChat room-key backup, recovery-key lifecycle, verified-device onboarding, and
/// explicit identity-reset boundary (<c>TAPAL-CHAT-KEY-BACKUP-RECOVERY-1</c>, <c>L3087</c>).
/// </summary>
public sealed class TapalPeerChatKeyBackupPolicyService
{
    public ChatKeyBackupRecoveryDecision EvaluateKeyBackupOperation(
        PeerChatDeviceVerificationSnapshot deviceSnapshot,
        bool isIdentityReset,
        bool hasIrreversibleLossConfirmation,
        bool preservesOriginalEncryptedRecords,
        bool treatsCopiedAccountAsAuth,
        AppPreTransitionSnapshotProof? preResetBackupProof = null)
    {
        ArgumentNullException.ThrowIfNull(deviceSnapshot);

        if (treatsCopiedAccountAsAuth)
        {
            return new(false, deviceSnapshot.BackupState, PreservesOriginalEncryptedRecords: true,
                RequiresIrreversibleLossConfirmation: true, LogsOrExportsRecoveryMaterial: false,
                RecoveryArtifactKind: "room_key_backup",
                DisclosureSummary: "A copied account or profile snapshot never substitutes for verified cryptographic authentication.",
                RefusalReason: "copied_account_cannot_authenticate_backup");
        }

        if (!preservesOriginalEncryptedRecords)
        {
            return new(false, deviceSnapshot.BackupState, PreservesOriginalEncryptedRecords: false,
                RequiresIrreversibleLossConfirmation: true, LogsOrExportsRecoveryMaterial: false,
                RecoveryArtifactKind: "room_key_backup",
                DisclosureSummary: "Original encrypted records must be preserved through partial restore, rotation, or key loss.",
                RefusalReason: "original_encrypted_records_must_be_preserved");
        }

        if (isIdentityReset)
        {
            if (!hasIrreversibleLossConfirmation)
            {
                return new(false, PeerChatKeyBackupState.RecoveryResetRequired, PreservesOriginalEncryptedRecords: true,
                    RequiresIrreversibleLossConfirmation: true, LogsOrExportsRecoveryMaterial: false,
                    RecoveryArtifactKind: "identity_and_key_backup_reset",
                    DisclosureSummary: "Disclose irreversible message-history loss and obtain explicit confirmation before resetting identity keys.",
                    RefusalReason: "irreversible_loss_confirmation_required");
            }

            var drainProof = preResetBackupProof is null
                ? new AppPreTransitionGateVerdict(true, MustPreserveCurrentCredentials: false)
                : AppLifecycleTransitionCoordinator.EvaluatePreTransitionGate(
                    new AppPreTransitionGateRequest(
                        AppId: "tapal",
                        TransitionKind: AppLifecycleTransitionKind.Shutdown,
                        CurrentVersion: new AppSemanticVersion(1, 0, 0),
                        TargetVersion: new AppSemanticVersion(1, 0, 0),
                        WorkDrainStatus: AppWorkDrainStatus.Drained,
                        UnresolvedFormRecoveryCount: 0,
                        HasUnknownHeldOutcomes: false,
                        SnapshotProof: preResetBackupProof));

            if (!drainProof.IsApproved)
            {
                return new(false, PeerChatKeyBackupState.RecoveryResetRequired, true, true, false,
                    "identity_and_key_backup_reset", "Pre-reset gate refused.", drainProof.RefusalReason);
            }
        }

        var trustVerdict = PeerChatDeviceTrustPolicyEvaluator.Evaluate(deviceSnapshot, PeerChatEncryptionState.Required);
        if (!isIdentityReset && !trustVerdict.IsEncryptionDeliveryPermitted)
        {
            return new(false, deviceSnapshot.BackupState, PreservesOriginalEncryptedRecords: true,
                RequiresIrreversibleLossConfirmation: deviceSnapshot.BackupState == PeerChatKeyBackupState.RecoveryResetRequired,
                LogsOrExportsRecoveryMaterial: false,
                RecoveryArtifactKind: "room_key_backup",
                DisclosureSummary: "Room-key backup access requires verified device trust or explicit recovery key; password reset is distinct.",
                RefusalReason: trustVerdict.RefusalReason);
        }

        return new(
            IsPermitted: true,
            BackupState: deviceSnapshot.BackupState,
            PreservesOriginalEncryptedRecords: true,
            RequiresIrreversibleLossConfirmation: isIdentityReset,
            LogsOrExportsRecoveryMaterial: false,
            RecoveryArtifactKind: isIdentityReset ? "identity_and_key_backup_reset" : "room_key_backup",
            DisclosureSummary: "Room-key backup separated from password recovery and local database backup; zero recovery material logged.");
    }
}

public sealed record TapalOptionalModuleStatus(
    string ModuleId,
    bool IsOptedIn,
    bool HasExplicitConsent,
    bool IsBackendReady,
    bool IsNativeParityQualified,
    string FallbackSummary,
    string? BlockedReason = null);

/// <summary>
/// Explicit composition/adapter registry for optional shared modules (<c>INNVT-FRAMEWORK-OPTIONAL-MODULE-ADOPTION-1</c>, <c>L3815</c>):
/// Ava AI runtime via Framework.AI.Abstractions and Framework.Modules.Chat / Matrix.
/// </summary>
public sealed class TapalOptionalModuleCompositionService
{
    public IReadOnlyList<TapalOptionalModuleStatus> EvaluateModules(
        bool isLocalAiOptedIn,
        bool hasAiConsent,
        bool isAvaCoreReady,
        bool isPeerChatOptedIn,
        bool hasPeerChatConsent,
        bool isMatrixTransportConfigured,
        bool hasNativeCallMediaBackend)
    {
        var aiReady = isLocalAiOptedIn && hasAiConsent && isAvaCoreReady;
        var chatReady = isPeerChatOptedIn && hasPeerChatConsent && isMatrixTransportConfigured;

        return Array.AsReadOnly(
        [
            new TapalOptionalModuleStatus(
                ModuleId: "innvt.framework.ai.ava",
                IsOptedIn: isLocalAiOptedIn,
                HasExplicitConsent: hasAiConsent,
                IsBackendReady: aiReady,
                IsNativeParityQualified: aiReady,
                FallbackSummary: "Ordinary mail/calendar/tasks continue offline without AI enrichment when disabled or unconsented.",
                BlockedReason: !isLocalAiOptedIn ? "opted_out" : !hasAiConsent ? "consent_required" : !isAvaCoreReady ? "ava_core_not_ready" : null),
            new TapalOptionalModuleStatus(
                ModuleId: "innvt.framework.modules.chat",
                IsOptedIn: isPeerChatOptedIn,
                HasExplicitConsent: hasPeerChatConsent,
                IsBackendReady: chatReady,
                IsNativeParityQualified: false, // Calls/RTC remain gated pending native WebRTC/LiveKit media parity
                FallbackSummary: "Read-only policy guards and fail-closed outbox recovery active; live calls remain gated pending native media backend.",
                BlockedReason: !isPeerChatOptedIn ? "opted_out" : !hasPeerChatConsent ? "consent_required" : !isMatrixTransportConfigured ? "matrix_account_not_configured" : !hasNativeCallMediaBackend ? "calls_native_media_backend_unbound" : null)
        ]);
    }
}
