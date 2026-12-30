// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using Innvt.Framework.Abstractions.Services;
using Innvt.Framework.Core.Services;

namespace Tapal.App.Services;

public enum OfflineDomainOutcomeState
{
    Accepted = 0,
    Queued = 1,
    Uncertain = 2,
    Conflict = 3
}

public sealed record OfflineCollaborationTransitionResult(
    bool ModeSwitchAllowed,
    SovereignHostingMode ActiveMode,
    OfflineDomainOutcomeState OutcomeState,
    bool UploadedLocalHistory,
    bool ActivatedRestoredCredentialWithoutAuthority,
    bool PreservedDraftsAndPendingIntents,
    bool GrantsRemoteOrModelMutationAuthority,
    string? DiagnosticCode,
    string DisclosureSummary);

/// <summary>
/// Tapal host over all 7 Wave 12G Sovereign Foundation Evaluators (<c>C1472</c>) uniting
/// open-source baseline validation, LocalOnly/PersonalServer/OrganizationServer/Federated
/// mode coordination, original start-authority egress gating, portable exits, privacy disclosure
/// matrices, self-host preflight, domain interoperability registries, and per-domain offline/conflict
/// isolation (<c>TAPAL-SOVEREIGN-SERVICE-CONFIGURATION-1</c>, <c>TAPAL-SOVEREIGN-OFFLINE-COLLABORATION-1</c>).
/// </summary>
public sealed class TapalSovereignFoundationService
{
    private readonly TapalSyncCursorConflictService _syncConflictService;

    public TapalSovereignFoundationService(TapalSyncCursorConflictService? syncConflictService = null)
    {
        _syncConflictService = syncConflictService ?? new TapalSyncCursorConflictService();
    }

    public SovereignBaselineEvaluationResult EvaluateDefaultTapalBaseline() =>
        SovereignOpenSourceBaselineEvaluator.Evaluate(
        [
            new("tapal-app", SovereignLicenseFamily.Apache2, SovereignServiceDependencyKind.CoreRequiredSelfHost,
                "LICENSE / ThirdPartyNotices.txt", "Tapal Core Maintainers", RequiresActivationServer: false, DisablesCoreBaselineWhenAbsent: false),
            new("innvt-framework", SovereignLicenseFamily.Mit, SovereignServiceDependencyKind.CoreRequiredSelfHost,
                "Innvt Framework MIT LICENSE", "Innvt Framework Maintainers", RequiresActivationServer: false, DisablesCoreBaselineWhenAbsent: false),
            new("mailkit-mimekit", SovereignLicenseFamily.Mit, SovereignServiceDependencyKind.CoreRequiredSelfHost,
                "MailKit/MimeKit MIT Notice", "Upstream + Tapal Security", RequiresActivationServer: false, DisablesCoreBaselineWhenAbsent: false),
            new("avalonia-ui", SovereignLicenseFamily.Mit, SovereignServiceDependencyKind.CoreRequiredSelfHost,
                "Avalonia MIT Notice", "Upstream + Tapal UI", RequiresActivationServer: false, DisablesCoreBaselineWhenAbsent: false),
            new("tapal-private-gateway", SovereignLicenseFamily.ProprietaryOrSourceVisible, SovereignServiceDependencyKind.OptionalCommercial,
                "Optional Server Notice", "Tapal Server Team", RequiresActivationServer: false, DisablesCoreBaselineWhenAbsent: false)
        ]);

    public SovereignBaselineEvaluationResult EvaluateOpenSourceBaseline(
        IReadOnlyList<SovereignBaselineComponentDescriptor> components) =>
        SovereignOpenSourceBaselineEvaluator.Evaluate(components);

    public SovereignTopologyProfile GetHostingTopology(SovereignHostingMode mode) =>
        SovereignHostingModeCoordinator.GetTopologyProfile(mode);

    public SovereignModeTransitionResult TryTransitionHostingMode(SovereignModeTransitionRequest request) =>
        SovereignHostingModeCoordinator.TryTransition(request);

    public SovereignModeDecision ClassifyDomainOperation(
        SovereignHostingMode mode,
        OperationOnlineRequirement requirement,
        bool isServerReachable = true) =>
        SovereignHostingModeCoordinator.ClassifyOperation(mode, requirement, isServerReachable);

    public SovereignEgressAdmissionResult EvaluateFreshProviderEgress(SovereignEgressAdmissionRequest request) =>
        SovereignIdentityAuthorityEvaluator.EvaluateFreshEgress(request);

    public PortableExitPlanResult EvaluatePortableExitPlan(PortableExitPlanRequest request) =>
        PortableExitPlanEvaluator.Evaluate(request);

    public PrivacyMatrixEvaluationResult ValidatePrivacyDisclosureMatrix(
        SovereignHostingMode mode,
        int currentContextRevision,
        IReadOnlyList<PrivacyDependencyDisclosureEntry> entries) =>
        PrivacyDisclosureMatrixValidator.Evaluate(mode, currentContextRevision, entries);

    public SelfHostPreflightResult EvaluateSelfHostPreflight(SelfHostPreflightConfig config) =>
        SelfHostDeploymentPreflightEvaluator.Evaluate(config);

    public DomainInteropMatrixValidationResult GetAndValidateDefaultDomainInteropMatrix() =>
        DomainInteropConformanceRegistry.ValidateMatrix(DomainInteropConformanceRegistry.CreateDefaultMatrix());

    public OfflineCollaborationTransitionResult EvaluateOfflineCollaborationTransition(
        SovereignModeTransitionRequest modeRequest,
        SovereignEgressAdmissionRequest? egressRequest,
        SyncIncomingEventEnvelope? incomingEvent,
        DateTimeOffset observedUtc,
        bool isFinancialOrAuditDomain,
        bool remoteEventRequestsMutationAuthority,
        string? streamId = null)
    {
        ArgumentNullException.ThrowIfNull(modeRequest);
        var transition = SovereignHostingModeCoordinator.TryTransition(modeRequest);
        if (!transition.IsAllowed)
        {
            return new OfflineCollaborationTransitionResult(
                ModeSwitchAllowed: false,
                ActiveMode: modeRequest.FromMode,
                OutcomeState: OfflineDomainOutcomeState.Uncertain,
                UploadedLocalHistory: false,
                ActivatedRestoredCredentialWithoutAuthority: false,
                PreservedDraftsAndPendingIntents: true,
                GrantsRemoteOrModelMutationAuthority: false,
                DiagnosticCode: transition.RefusalReason,
                DisclosureSummary: $"Mode switch held without uploading local history or activating credentials: {transition.RefusalReason}.");
        }

        if (remoteEventRequestsMutationAuthority)
        {
            return new OfflineCollaborationTransitionResult(
                ModeSwitchAllowed: true,
                ActiveMode: transition.ResultingMode,
                OutcomeState: OfflineDomainOutcomeState.Conflict,
                UploadedLocalHistory: false,
                ActivatedRestoredCredentialWithoutAuthority: false,
                PreservedDraftsAndPendingIntents: true,
                GrantsRemoteOrModelMutationAuthority: false,
                DiagnosticCode: "remote_event_cannot_grant_mutation_authority",
                DisclosureSummary: "Remote events, Chat reactions, bots, and AI models cannot grant provider/admin mutation authority.");
        }

        if (egressRequest is not null)
        {
            var egress = SovereignIdentityAuthorityEvaluator.EvaluateFreshEgress(egressRequest);
            if (!egress.IsAllowed)
            {
                return new OfflineCollaborationTransitionResult(
                    ModeSwitchAllowed: true,
                    ActiveMode: transition.ResultingMode,
                    OutcomeState: egress.RequiresOnlineRevocationConfirmation
                        ? OfflineDomainOutcomeState.Queued
                        : OfflineDomainOutcomeState.Conflict,
                    UploadedLocalHistory: false,
                    ActivatedRestoredCredentialWithoutAuthority: false,
                    PreservedDraftsAndPendingIntents: true,
                    GrantsRemoteOrModelMutationAuthority: false,
                    DiagnosticCode: egress.RefusalReason,
                    DisclosureSummary: $"Egress gated while drafts and source links preserved: {egress.RefusalReason}.");
            }
        }

        if (incomingEvent is not null)
        {
            var policy = isFinancialOrAuditDomain
                ? SyncConflictResolutionPolicy.FailClosedManualReview
                : SyncConflictResolutionPolicy.DomainValidatedMerge;
            var effectiveStreamId = string.IsNullOrWhiteSpace(streamId) ? "sovereign-collab" : streamId;
            var eventResult = _syncConflictService.EvaluateIncomingEvent(
                effectiveStreamId, incomingEvent, observedUtc, policy);

            var outcomeState = !eventResult.Accepted || eventResult.Conflict != SyncConflictKind.None
                ? OfflineDomainOutcomeState.Conflict
                : OfflineDomainOutcomeState.Accepted;

            return new OfflineCollaborationTransitionResult(
                ModeSwitchAllowed: true,
                ActiveMode: transition.ResultingMode,
                OutcomeState: outcomeState,
                UploadedLocalHistory: false,
                ActivatedRestoredCredentialWithoutAuthority: false,
                PreservedDraftsAndPendingIntents: true,
                GrantsRemoteOrModelMutationAuthority: false,
                DiagnosticCode: eventResult.Conflict == SyncConflictKind.None ? null : eventResult.Conflict.ToString(),
                DisclosureSummary: $"Event classified as {outcomeState} under {policy}; drafts/pending intents intact.");
        }

        return new OfflineCollaborationTransitionResult(
            ModeSwitchAllowed: true,
            ActiveMode: transition.ResultingMode,
            OutcomeState: OfflineDomainOutcomeState.Accepted,
            UploadedLocalHistory: false,
            ActivatedRestoredCredentialWithoutAuthority: false,
            PreservedDraftsAndPendingIntents: true,
            GrantsRemoteOrModelMutationAuthority: false,
            DiagnosticCode: null,
            DisclosureSummary: $"Mode transitioned to {transition.ResultingMode} without automatic history upload or credential activation.");
    }
}
