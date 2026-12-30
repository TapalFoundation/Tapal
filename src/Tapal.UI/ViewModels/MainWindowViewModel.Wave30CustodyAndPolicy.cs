// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using Tapal.App.Services;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private TapalRuntimeGuardsAndTransportService? runtimeGuardsAndTransportService;
    private TapalComposerAndImportCustodyService? composerAndImportCustodyService;
    private TapalQueueAndProfileCustodyService? queueAndProfileCustodyService;

    internal TapalRuntimeGuardsAndTransportService RuntimeGuardsAndTransport =>
        runtimeGuardsAndTransportService ??= new TapalRuntimeGuardsAndTransportService();

    internal TapalComposerAndImportCustodyService ComposerAndImportCustody =>
        composerAndImportCustodyService ??= new TapalComposerAndImportCustodyService();

    internal TapalQueueAndProfileCustodyService QueueAndProfileCustody =>
        queueAndProfileCustodyService ??= new TapalQueueAndProfileCustodyService();

    public RightRailModulePreferencePolicyResult ValidateRightRailModulePreferenceDocument(
        RightRailModulePreferenceDocument? candidate,
        bool ioUnavailableOrUnsafe,
        bool payloadMalformed) =>
        QueueAndProfileCustody.EvaluateRightRailPreferenceState(candidate, ioUnavailableOrUnsafe, payloadMalformed);

    public InboxLocalCorrectionCommitReceipt TryCommitInboxLocalCorrection(
        InboxLocalCorrectionProposal proposal,
        long currentCasGeneration) =>
        FocusAndCorrectionOwnership.EvaluateAndCommitLocalCorrection(proposal, currentCasGeneration);
}
