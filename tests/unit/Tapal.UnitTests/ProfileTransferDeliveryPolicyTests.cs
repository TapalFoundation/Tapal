// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Tapal.Core.Domain;

namespace Tapal.UnitTests;

public sealed class ProfileTransferDeliveryPolicyTests
{
    [Fact]
    public void Primary_channel_uses_encrypted_local_bundle_when_direct_save_is_available()
    {
        var plan = ProfileTransferDeliveryPolicy.ResolveExportChannel(
            canSaveDirectly: true,
            osShareAvailable: true,
            qrDirectPeerOptIn: false);

        Assert.Equal(ProfileTransferTransportKind.EncryptedLocalBundle, plan.Transport);
        Assert.False(plan.UsesTapalRelayServer);
        Assert.True(plan.RequiresExplicitKeyOrPassphrase);
    }

    [Fact]
    public void Mobile_falls_back_to_os_share_when_can_save_is_false()
    {
        var plan = ProfileTransferDeliveryPolicy.ResolveExportChannel(
            canSaveDirectly: false,
            osShareAvailable: true,
            qrDirectPeerOptIn: false);

        Assert.Equal(ProfileTransferTransportKind.OsShareFallback, plan.Transport);
        Assert.False(plan.UsesTapalRelayServer);
        Assert.True(plan.RequiresExplicitKeyOrPassphrase);
    }

    [Fact]
    public void Qr_direct_opt_in_selects_peer_to_peer_without_relay_server()
    {
        var plan = ProfileTransferDeliveryPolicy.ResolveExportChannel(
            canSaveDirectly: true,
            osShareAvailable: false,
            qrDirectPeerOptIn: true);

        Assert.Equal(ProfileTransferTransportKind.QrDirectPeerToPeer, plan.Transport);
        Assert.False(plan.UsesTapalRelayServer);
        Assert.True(plan.RequiresExplicitKeyOrPassphrase);
    }

    [Fact]
    public void Fails_closed_as_unavailable_when_neither_save_nor_share_nor_qr_exists()
    {
        var plan = ProfileTransferDeliveryPolicy.ResolveExportChannel(
            canSaveDirectly: false,
            osShareAvailable: false,
            qrDirectPeerOptIn: false);

        Assert.Equal(ProfileTransferTransportKind.Unavailable, plan.Transport);
        Assert.False(plan.UsesTapalRelayServer);
    }
}
