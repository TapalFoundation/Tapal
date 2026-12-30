// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
namespace Tapal.Core.Domain;

public enum ProfileTransferTransportKind
{
    EncryptedLocalBundle,
    QrDirectPeerToPeer,
    OsShareFallback,
    Unavailable
}

public sealed record ProfileTransferDeliveryPlan(
    ProfileTransferTransportKind Transport,
    bool UsesTapalRelayServer,
    bool RequiresExplicitKeyOrPassphrase,
    string Explanation);

/// <summary>
/// Enforces Human-approved Q4 transfer policy: encrypted local bundle primary,
/// optional local direct QR E2E without any Tapal relay server, and OS Share
/// fallback on constrained mobile hosts when direct StorageProvider CanSave is false.
/// </summary>
public static class ProfileTransferDeliveryPolicy
{
    public static ProfileTransferDeliveryPlan ResolveExportChannel(
        bool canSaveDirectly,
        bool osShareAvailable,
        bool qrDirectPeerOptIn)
    {
        if (qrDirectPeerOptIn)
        {
            return new ProfileTransferDeliveryPlan(
                ProfileTransferTransportKind.QrDirectPeerToPeer,
                UsesTapalRelayServer: false,
                RequiresExplicitKeyOrPassphrase: true,
                "Direct local peer-to-peer QR E2E session with no Tapal relay server.");
        }

        if (canSaveDirectly)
        {
            return new ProfileTransferDeliveryPlan(
                ProfileTransferTransportKind.EncryptedLocalBundle,
                UsesTapalRelayServer: false,
                RequiresExplicitKeyOrPassphrase: true,
                "Encrypted local transfer bundle saved directly through storage provider.");
        }

        if (osShareAvailable)
        {
            return new ProfileTransferDeliveryPlan(
                ProfileTransferTransportKind.OsShareFallback,
                UsesTapalRelayServer: false,
                RequiresExplicitKeyOrPassphrase: true,
                "OS share sheet fallback for encrypted bundle because direct storage saving is unavailable.");
        }

        return new ProfileTransferDeliveryPlan(
            ProfileTransferTransportKind.Unavailable,
            UsesTapalRelayServer: false,
            RequiresExplicitKeyOrPassphrase: true,
            "No local save, OS share fallback, or direct QR channel is available.");
    }
}
