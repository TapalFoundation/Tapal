// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using Innvt.Framework.Abstractions.Lifecycle;
using Innvt.Framework.Abstractions.Presentation;
using Innvt.Framework.Chat.Abstractions;
using Innvt.Framework.Chat.Matrix;
using Innvt.Framework.Core.Services;
using Tapal.App.Services;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private TapalDesignTokenBrandBridgeService? designTokenBrandBridgeService;
    private TapalProductivityWorkflowService? productivityWorkflowService;
    private TapalPeerChatPolicyEngineService? peerChatPolicyEngineService;
    private TapalPeerChatPollsAndLocationPolicyService? peerChatPollsAndLocationPolicyService;
    private TapalPeerChatKeyBackupPolicyService? peerChatKeyBackupPolicyService;
    private TapalOptionalModuleCompositionService? optionalModuleCompositionService;
    private TapalSovereignPortabilityAndOperationsService? sovereignPortabilityService;
    private TapalQueryPagingDraftService? queryPagingDraftService;
    private TapalModalOverlayInputService? modalOverlayInputService;
    private TapalWorkspacePrincipalLinearizationService? workspacePrincipalLinearizationService;
    private TapalBoundedExecutionAndDiagnosticsService? boundedExecutionAndDiagnosticsService;
    private TapalOfflineMergeConflictService? offlineMergeConflictService;
    private TapalMultiAccountCleaningBatchService? multiAccountCleaningBatchService;
    private TapalRawMimeProjectionGuardService? rawMimeProjectionGuardService;
    private TapalMailExportPolicyGuardService? mailExportPolicyGuardService;
    private TapalPickedImportBudgetAndProvenanceService? pickedImportBudgetService;
    private TapalDirectComposerExtensionsPolicyService? directComposerExtensionsService;
    private TapalClientDirectAppConnectionsService? clientDirectAppConnectionsService;
    private TapalSharedWorkspacePolicyService? sharedWorkspacePolicyService;
    private TapalUnicodeMailAndTemporalSemanticsService? unicodeMailTemporalService;

    internal TapalDesignTokenBrandBridgeService DesignTokenBrandBridge =>
        designTokenBrandBridgeService ??= new TapalDesignTokenBrandBridgeService();

    internal TapalProductivityWorkflowService ProductivityWorkflow =>
        productivityWorkflowService ??= new TapalProductivityWorkflowService();

    internal TapalPeerChatPolicyEngineService PeerChatPolicyEngine =>
        peerChatPolicyEngineService ??= new TapalPeerChatPolicyEngineService();

    internal TapalPeerChatPollsAndLocationPolicyService PeerChatPollsAndLocation =>
        peerChatPollsAndLocationPolicyService ??= new TapalPeerChatPollsAndLocationPolicyService();

    internal TapalPeerChatKeyBackupPolicyService PeerChatKeyBackupPolicy =>
        peerChatKeyBackupPolicyService ??= new TapalPeerChatKeyBackupPolicyService();

    internal TapalOptionalModuleCompositionService OptionalModuleComposition =>
        optionalModuleCompositionService ??= new TapalOptionalModuleCompositionService();

    internal TapalSovereignPortabilityAndOperationsService SovereignPortability =>
        sovereignPortabilityService ??= new TapalSovereignPortabilityAndOperationsService();

    internal TapalQueryPagingDraftService QueryPagingDrafts =>
        queryPagingDraftService ??= new TapalQueryPagingDraftService();

    internal TapalModalOverlayInputService ModalOverlayInput =>
        modalOverlayInputService ??= new TapalModalOverlayInputService();

    internal TapalWorkspacePrincipalLinearizationService WorkspacePrincipalLinearization =>
        workspacePrincipalLinearizationService ??= new TapalWorkspacePrincipalLinearizationService();

    internal TapalBoundedExecutionAndDiagnosticsService BoundedExecutionAndDiagnostics =>
        boundedExecutionAndDiagnosticsService ??= new TapalBoundedExecutionAndDiagnosticsService();

    internal TapalOfflineMergeConflictService OfflineMergeConflicts =>
        offlineMergeConflictService ??= new TapalOfflineMergeConflictService();

    internal TapalMultiAccountCleaningBatchService MultiAccountCleaningBatches =>
        multiAccountCleaningBatchService ??= new TapalMultiAccountCleaningBatchService();

    internal TapalRawMimeProjectionGuardService RawMimeProjectionGuard =>
        rawMimeProjectionGuardService ??= new TapalRawMimeProjectionGuardService();

    internal TapalMailExportPolicyGuardService MailExportPolicyGuard =>
        mailExportPolicyGuardService ??= new TapalMailExportPolicyGuardService();

    internal TapalPickedImportBudgetAndProvenanceService PickedImportBudgets =>
        pickedImportBudgetService ??= new TapalPickedImportBudgetAndProvenanceService();

    internal TapalDirectComposerExtensionsPolicyService DirectComposerExtensions =>
        directComposerExtensionsService ??= new TapalDirectComposerExtensionsPolicyService();

    internal TapalClientDirectAppConnectionsService ClientDirectAppConnections =>
        clientDirectAppConnectionsService ??= new TapalClientDirectAppConnectionsService();

    internal TapalSharedWorkspacePolicyService SharedWorkspacePolicy =>
        sharedWorkspacePolicyService ??= new TapalSharedWorkspacePolicyService();

    internal TapalUnicodeMailAndTemporalSemanticsService UnicodeMailAndTemporal =>
        unicodeMailTemporalService ??= new TapalUnicodeMailAndTemporalSemanticsService();

    public DesignBrandOverlayEvaluationResult EvaluateTapalBrandOverlay() =>
        DesignTokenBrandBridge.EvaluateBrandOverlay(DesignTokenBrandBridge.CreateDefaultTapalBrandOverlay());

    public DesignFigmaBridgeValidationResult ValidateTapalFigmaBridge(
        IReadOnlyList<DesignFigmaVariableBridgeEntry> entries,
        IReadOnlySet<string> canonicalRoles,
        string expectedTokenSourceSha256Hex) =>
        DesignTokenBrandBridge.ValidateTapalFigmaVariableBridge(entries, canonicalRoles, expectedTokenSourceSha256Hex);

    public ModalOverlayInputDecision EvaluateModalOverlayInput(ModalOverlayInputRequest request) =>
        ModalOverlayInput.Evaluate(request);

    public QueryPagingDraftState CreateInitialQueryPagingState(QueryCriteriaKey criteria, EditableDraftSnapshot draft) =>
        QueryPagingDrafts.CreateInitial(criteria, draft);

    public QueryPagingDraftState UpdateQueryPagingCriteria(QueryPagingDraftState state, QueryCriteriaKey nextCriteria) =>
        QueryPagingDrafts.UpdateCriteria(state, nextCriteria);

    public QueryPagingDraftState UpdateQueryEditableDraft(QueryPagingDraftState state, EditableDraftSnapshot draft) =>
        QueryPagingDrafts.UpdateEditableDraft(state, draft);

    public QueryPagingDraftState ApplyQueryPageResult(
        QueryPagingDraftState state,
        QueryCriteriaKey requestCriteria,
        QueryCursorToken? nextCursor,
        bool hasPartialPageNoticeFailure,
        bool isEmptyPage = false) =>
        QueryPagingDrafts.ApplyPageResult(state, requestCriteria, nextCursor, hasPartialPageNoticeFailure, isEmptyPage);

    public PeerChatCallPrejoinDecision EvaluatePeerChatCallPrejoin(PeerChatCallPrejoinRequest request) =>
        PeerChatPolicyEngine.EvaluateCallPrejoin(request);

    public PeerChatOutboxEntry ReconcilePeerChatOutboxAttempt(
        PeerChatOutboxEntry entry,
        MatrixSendReceipt receipt,
        DateTimeOffset observedAtUtc) =>
        PeerChatPolicyEngine.ReconcileOutboxSendAttempt(entry, receipt, observedAtUtc);

    public SovereignPortabilityPlanOutcome EvaluateSovereignPortabilityPlan(
        SovereignBackupArtifactClass artifactClass,
        string formatId,
        int targetSchemaVersion,
        bool isCopyFirstReadOnlySource,
        bool hasVerifiedPreview,
        bool attemptsSilentCredentialOrIdRebinding,
        long unavailableEncryptedHistoryCount,
        bool providerIdentityChangesOnExit,
        bool roomOwnershipHandoverRequired,
        AppPreTransitionSnapshotProof? wholeInstanceRollbackProof) =>
        SovereignPortability.PlanPortableExportOrMigration(
            artifactClass,
            formatId,
            targetSchemaVersion,
            isCopyFirstReadOnlySource,
            hasVerifiedPreview,
            attemptsSilentCredentialOrIdRebinding,
            unavailableEncryptedHistoryCount,
            providerIdentityChangesOnExit,
            roomOwnershipHandoverRequired,
            wholeInstanceRollbackProof);

    public IReadOnlyList<TapalOptionalModuleStatus> EvaluateOptionalModuleReadiness(
        bool isLocalAiOptedIn = false,
        bool hasAiConsent = false,
        bool isAvaCoreReady = false,
        bool isPeerChatOptedIn = false,
        bool hasPeerChatConsent = false,
        bool isMatrixTransportConfigured = false,
        bool hasNativeCallMediaBackend = false) =>
        OptionalModuleComposition.EvaluateModules(
            isLocalAiOptedIn,
            hasAiConsent,
            isAvaCoreReady,
            isPeerChatOptedIn,
            hasPeerChatConsent,
            isMatrixTransportConfigured,
            hasNativeCallMediaBackend);

    public OfflineMergeConflictEntry EvaluateOfflineMergeConflict(
        string conflictId,
        string streamId,
        SyncIncomingEventEnvelope incomingEvent,
        DateTimeOffset observedUtc,
        bool isFinancialOrAuditDomain) =>
        OfflineMergeConflicts.EvaluateIncomingMerge(conflictId, streamId, incomingEvent, observedUtc, isFinancialOrAuditDomain);

    public UnicodeMailAddressEvaluation EvaluateUnicodeMailSend(
        string displayName,
        string emailAddress,
        bool providerSupportsSmtpUtf8) =>
        UnicodeMailAndTemporal.EvaluateRecipientOrSenderAddress(displayName, emailAddress, providerSupportsSmtpUtf8);
}
