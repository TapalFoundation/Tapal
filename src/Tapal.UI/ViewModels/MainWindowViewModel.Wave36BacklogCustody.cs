// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using Tapal.App.Services;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private TapalSearchAndReturnTransitionCustodyService? searchAndReturnTransitionCustodyService;
    private TapalLifetimeAndStopRosterCustodyService? lifetimeAndStopRosterCustodyService;
    private TapalFilesIncarnationAndPayloadCustodyService? filesIncarnationAndPayloadCustodyService;
    private TapalMoveRulesAndNotificationOwnershipService? moveRulesAndNotificationOwnershipService;
    private TapalAttachmentExportAndSoundCustodyService? attachmentExportAndSoundCustodyService;

    internal TapalSearchAndReturnTransitionCustodyService SearchAndReturnTransitionCustody =>
        searchAndReturnTransitionCustodyService ??= new TapalSearchAndReturnTransitionCustodyService();

    internal TapalLifetimeAndStopRosterCustodyService LifetimeAndStopRosterCustody =>
        lifetimeAndStopRosterCustodyService ??= new TapalLifetimeAndStopRosterCustodyService();

    internal TapalFilesIncarnationAndPayloadCustodyService FilesIncarnationAndPayloadCustody =>
        filesIncarnationAndPayloadCustodyService ??= new TapalFilesIncarnationAndPayloadCustodyService();

    internal TapalMoveRulesAndNotificationOwnershipService MoveRulesAndNotificationOwnership =>
        moveRulesAndNotificationOwnershipService ??= new TapalMoveRulesAndNotificationOwnershipService();

    internal TapalAttachmentExportAndSoundCustodyService AttachmentExportAndSoundCustody =>
        attachmentExportAndSoundCustodyService ??= new TapalAttachmentExportAndSoundCustodyService();

    public CompositeTransitionAdmissionVerdict EvaluateMailCompositeTransition(
        CompositeTransitionWitness captured,
        CompositeTransitionWitness current,
        bool ownedAdvanceOnly = true) =>
        SearchAndReturnTransitionCustody.EvaluateCompositeTransitionContinuation(
            captured,
            current,
            ownedAdvanceOnly,
            initialized && !disposed);

    public StopRosterInvariantsVerdict VerifyStopRosterCommonIncarnation(
        string selectedFlightAccountId,
        IReadOnlyList<(string TicketId, string AccountId, string? AccountIncarnationId)> roster) =>
        LifetimeAndStopRosterCustody.ValidateStopRosterCommonIncarnation(selectedFlightAccountId, roster);

    public FilesAttachmentRowAdmission VerifyFilesAttachmentRowEffectAdmission(
        bool tupleMatches,
        string? capturedRowIncarnationToken,
        string? currentRowIncarnationToken,
        long capturedAccountGeneration,
        long currentAccountGeneration) =>
        FilesIncarnationAndPayloadCustody.VerifyAttachmentRowIncarnationForEffect(
            tupleMatches,
            capturedRowIncarnationToken,
            currentRowIncarnationToken,
            capturedAccountGeneration,
            currentAccountGeneration);

    public ExplicitMoveRefreshSettlement SettleExplicitMoveRefreshOutcome(
        int movedCount,
        bool undoAvailable,
        int imapHoldCount,
        bool finalRefreshSucceeded,
        bool publicationOwnerCurrent) =>
        MoveRulesAndNotificationOwnership.SettleExplicitFolderMoveWithRefreshResult(
            movedCount,
            undoAvailable,
            imapHoldCount,
            finalRefreshSucceeded,
            publicationOwnerCurrent);

    public RecoveryRestoreHeadlineVerdict EvaluateRecoveryRestoreHeadlineOwnership(
        long capturedOperationRevision,
        long currentOperationRevision,
        long resetCallbackDepth,
        bool newerDraftTookOwnership,
        string candidateHeadlineKey) =>
        AttachmentExportAndSoundCustody.AdmitRecoveryRestoreHeadline(
            capturedOperationRevision,
            currentOperationRevision,
            resetCallbackDepth,
            newerDraftTookOwnership,
            candidateHeadlineKey);
}
