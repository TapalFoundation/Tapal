// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using Tapal.App.Services;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private TapalMessageTrustBandService? messageTrustBandService;

    internal TapalMessageTrustBandService TrustBandService =>
        messageTrustBandService ??= new TapalMessageTrustBandService();

    public MessageTrustBandView BuildMessageTrustBand(MessageTrustSignals signals) =>
        TrustBandService.BuildTrustBand(signals);

    public TrustLinkActionDecision EvaluateMessageTrustLinkAction(
        MessageTrustSignals captured,
        MessageTrustSignals current,
        string candidateUrl,
        TrustLinkActionKind action) =>
        TrustBandService.EvaluateExternalLinkAction(captured, current, candidateUrl, action);
}
