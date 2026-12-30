// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using CommunityToolkit.Mvvm.Input;
using Innvt.Framework.Chat.Abstractions;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private string peerChatE2eeTrustSummary =
        "E2EE device trust requires explicit cross-signing or key verification; display names alone never authorize decryption.";
    private string peerChatKeyBackupStatus =
        "Room-key backup is separate from account sign-in and local backup; unconfigured until verified recovery setup completes.";
    private string peerChatCallsReadinessSummary =
        "Calls unavailable: real-time audio/video requires an explicit MatrixRTC/LiveKit SFU + TURN capability check and bound native media backend.";
    private string peerChatScreenShareGuardSummary =
        "Screen capture stays off by default until an explicitly consented window/display source is chosen in an admitted call.";

    public string PeerChatE2eeTrustSummary
    {
        get => peerChatE2eeTrustSummary;
        private set
        {
            if (string.Equals(peerChatE2eeTrustSummary, value, StringComparison.Ordinal)) return;
            peerChatE2eeTrustSummary = value;
            OnPropertyChanged(nameof(PeerChatE2eeTrustSummary));
        }
    }

    public string PeerChatKeyBackupStatus
    {
        get => peerChatKeyBackupStatus;
        private set
        {
            if (string.Equals(peerChatKeyBackupStatus, value, StringComparison.Ordinal)) return;
            peerChatKeyBackupStatus = value;
            OnPropertyChanged(nameof(PeerChatKeyBackupStatus));
        }
    }

    public string PeerChatCallsReadinessSummary
    {
        get => peerChatCallsReadinessSummary;
        private set
        {
            if (string.Equals(peerChatCallsReadinessSummary, value, StringComparison.Ordinal)) return;
            peerChatCallsReadinessSummary = value;
            OnPropertyChanged(nameof(PeerChatCallsReadinessSummary));
        }
    }

    public string PeerChatScreenShareGuardSummary
    {
        get => peerChatScreenShareGuardSummary;
        private set
        {
            if (string.Equals(peerChatScreenShareGuardSummary, value, StringComparison.Ordinal)) return;
            peerChatScreenShareGuardSummary = value;
            OnPropertyChanged(nameof(PeerChatScreenShareGuardSummary));
        }
    }

    [RelayCommand]
    private void EvaluatePeerChatPrejoinReadiness()
    {
        var accountId = PeerChatSelectedAccount?.Original.Version.Source.AccountId ?? "unconfigured-chat-account";
        var storeEpoch = PeerChatSelectedAccount?.Original.Version.Source.OriginalStoreEpoch ?? "local-epoch";
        var storeNamespace = PeerChatSelectedAccount?.Original.Version.Source.StoreNamespace ?? "peer-chat";
        var incarnation = PeerChatSelectedAccount?.Original.Version.Source.Incarnation ?? "unconfigured";
        var userId = PeerChatSelectedAccount?.Original.Provider.UserId ?? "unverified-user";
        var deviceId = PeerChatSelectedAccount?.Original.Provider.DeviceId ?? "unverified-device";
        var snapshot = new PeerChatDeviceVerificationSnapshot(
            new PeerChatAccountReference(storeEpoch, storeNamespace, accountId, incarnation),
            userId,
            deviceId,
            PeerChatDeviceTrustState.Unverified,
            PeerChatKeyBackupState.NotConfigured,
            DateTimeOffset.UtcNow);

        var trust = PeerChatPolicyEngine.EvaluateDeviceTrust(snapshot, PeerChatEncryptionState.Required);
        PeerChatE2eeTrustSummary = trust.IsEncryptionDeliveryPermitted
            ? $"Verified E2EE delivery ready for device {deviceId}."
            : $"E2EE fail-closed ({trust.RefusalReason ?? "unverified_device"}): device {deviceId} requires verification before key sharing.";

        var backup = PeerChatKeyBackupPolicy.EvaluateKeyBackupOperation(
            snapshot,
            isIdentityReset: false,
            hasIrreversibleLossConfirmation: false,
            preservesOriginalEncryptedRecords: true,
            treatsCopiedAccountAsAuth: false);
        PeerChatKeyBackupStatus = backup.IsPermitted
            ? backup.DisclosureSummary
            : $"Key backup held ({backup.RefusalReason ?? "unverified"}): {backup.DisclosureSummary}";

        var callDecision = PeerChatPolicyEngine.EvaluateCallPrejoin(
            new PeerChatCallPrejoinRequest(
                accountId,
                RoomId: "none",
                Topology: PeerChatCallTopology.OneToOne,
                ServerCapabilities: new PeerChatCallServerCapabilityReport(
                    SupportsMatrixRtcDiscovery: false,
                    SupportsSfu: false,
                    SupportsTurn: false,
                    SupportsEndToEndMediaEncryption: false,
                    IsNativeMediaBackendBound: false),
                RequestAudio: false,
                RequestVideo: false,
                RequestScreenShare: false,
                AudioPermission: PeerChatMediaPermissionState.NotRequested,
                VideoPermission: PeerChatMediaPermissionState.NotRequested,
                ScreenSharePermission: PeerChatMediaPermissionState.NotRequested,
                SelectedAudioInputDeviceId: null,
                SelectedVideoInputDeviceId: null,
                SelectedScreenSourceId: null,
                AvailableDevices: []));

        PeerChatCallsReadinessSummary = callDecision.IsAdmitted
            ? "Prejoin ready (all capture tracks remain muted until user toggle)."
            : $"CallsUnavailable ({callDecision.RefusalReason ?? "matrix_rtc_unbound"}): native MatrixRTC/LiveKit SFU + TURN media backend required.";

        PeerChatScreenShareGuardSummary =
            $"ScreenShareEnabled={callDecision.ScreenShareEnabled}; explicit window/display selection and OS capture grant required before sharing.";
    }
}
