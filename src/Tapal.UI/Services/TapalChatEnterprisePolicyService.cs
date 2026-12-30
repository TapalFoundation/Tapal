// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using Innvt.Framework.Abstractions.Services;
using Innvt.Framework.Chat.Abstractions;
using Innvt.Framework.Core.Services;

namespace Tapal.App.Services;

public enum ChatPolicyScopeKind
{
    OrdinaryConversation = 0,
    ServerAdministration = 1,
    DeliberateExtraDecryptionRecipient = 2
}

public sealed record ChatEnterpriseCapabilityRequest(
    string CapabilityId,
    string EditionOrLicense,
    ChatPolicyScopeKind ScopeKind,
    bool HasOrganizationPolicy,
    bool HasServerAuthority,
    bool RequiresHiddenAuditing,
    bool ClaimsUniversalComplianceOrGuaranteedErasure,
    bool RequiresPaidProprietaryComponent,
    bool SupportsRequestedFeature,
    string? ExtraDecryptionRecipientDisclosure = null);

public sealed record ChatEnterprisePolicyVerdict(
    bool IsAllowed,
    bool IsUnsupportedOrDenied,
    string? RefusalReason,
    ChatPolicyScopeKind SeparatedScope,
    string RecordedEditionLicense,
    string DisclosureSummary);

/// <summary>
/// Implements <c>TAPAL-CHAT-ENTERPRISE-CAPABILITY-POLICY-1</c> separating ordinary conversation,
/// server administration, and deliberate extra decryption recipients while blocking hidden auditing,
/// universal compliance/zero-metadata claims, and mandatory paid proprietary dependencies.
/// </summary>
public sealed class TapalChatEnterprisePolicyService
{
    public SovereignBaselineEvaluationResult EvaluateBaselineIndependence(
        IReadOnlyList<SovereignBaselineComponentDescriptor> components) =>
        SovereignOpenSourceBaselineEvaluator.Evaluate(components);

    public SelfHostPreflightResult EvaluateEnterpriseSelfHostPreflight(SelfHostPreflightConfig config) =>
        SelfHostDeploymentPreflightEvaluator.Evaluate(config);

    public ChatEnterprisePolicyVerdict EvaluateCapabilityPolicy(ChatEnterpriseCapabilityRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.CapabilityId)
            || string.IsNullOrWhiteSpace(request.EditionOrLicense)
            || !Enum.IsDefined(request.ScopeKind))
        {
            return new(false, true, "invalid_enterprise_capability_descriptor", request.ScopeKind,
                request.EditionOrLicense ?? string.Empty, "Capability descriptor invalid.");
        }

        if (request.RequiresPaidProprietaryComponent)
        {
            return new(false, true, "proprietary_paid_component_forbidden_in_sovereign_baseline",
                request.ScopeKind, request.EditionOrLicense,
                "Paid proprietary dependencies (e.g. Element Pro) are refused for the free open-source baseline.");
        }

        if (request.RequiresHiddenAuditing)
        {
            return new(false, true, "hidden_auditing_prohibited", request.ScopeKind,
                request.EditionOrLicense,
                "Hidden auditing is forbidden; auditing or extra decryption recipients must be visibly disclosed.");
        }

        if (request.ClaimsUniversalComplianceOrGuaranteedErasure)
        {
            return new(false, true, "universal_compliance_or_guaranteed_erasure_overclaim_refused",
                request.ScopeKind, request.EditionOrLicense,
                "No universal compliance, guaranteed remote erasure, or zero-metadata claim is permitted.");
        }

        if (request.ScopeKind == ChatPolicyScopeKind.DeliberateExtraDecryptionRecipient
            && string.IsNullOrWhiteSpace(request.ExtraDecryptionRecipientDisclosure))
        {
            return new(false, true, "extra_decryption_recipient_disclosure_required",
                request.ScopeKind, request.EditionOrLicense,
                "Deliberate extra decryption recipients require explicit recipient disclosure separate from conversation permissions.");
        }

        if (!request.SupportsRequestedFeature)
        {
            return new(false, true, "unsupported_by_current_server_or_edition", request.ScopeKind,
                request.EditionOrLicense,
                $"Capability {request.CapabilityId} is unsupported under {request.EditionOrLicense}.");
        }

        if (request.ScopeKind == ChatPolicyScopeKind.ServerAdministration
            && (!request.HasOrganizationPolicy || !request.HasServerAuthority))
        {
            return new(false, true, "missing_organization_policy_or_server_authority", request.ScopeKind,
                request.EditionOrLicense,
                "Server administration requires explicit organization policy and verified server authority.");
        }

        return new(
            IsAllowed: true,
            IsUnsupportedOrDenied: false,
            RefusalReason: null,
            SeparatedScope: request.ScopeKind,
            RecordedEditionLicense: request.EditionOrLicense,
            DisclosureSummary:
                $"Capability={request.CapabilityId}; Scope={request.ScopeKind}; Edition={request.EditionOrLicense}; No hidden auditing or remote erasure guarantees.");
    }

    /// <summary>Evaluates Wave 12H C1473-S12 governance independence and plaintext-audit disclosure boundaries.</summary>
    public PeerChatGovernancePolicyVerdict EvaluateGovernanceBoundary(PeerChatGovernanceRequest request) =>
        PeerChatGovernancePolicyEvaluator.Evaluate(request);
}
