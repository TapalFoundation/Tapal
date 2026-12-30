// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Globalization;

namespace Tapal.App.Services;

public sealed record MailMergeComposerDecision(
    bool IsAdmitted,
    bool VisibleInDefaultSoloShell,
    bool RequiresGateProofActivation,
    int PerRecipientReceiptCount,
    bool EquatesQueueAcceptanceWithDelivery,
    string? UnsupportedOrRefusalReason = null);

public sealed record ConfidentialDeliveryComposerDecision(
    bool ShouldShowOptionForProvider,
    bool CallsFeatureTapalSecureSendOrE2ee,
    bool DisclosesEligibilityLimitsAndCost,
    string? RefusalReason = null);

/// <summary>
/// Policy guards for optional GateProof client-direct mail merge (<c>L2640</c>) and certified
/// direct-provider confidential delivery (<c>L2641</c>), keeping solo defaults clean and preventing overclaims.
/// </summary>
public sealed class TapalDirectComposerExtensionsPolicyService
{
    public const int MaxDirectMailMergeRecipients = 50;

    public MailMergeComposerDecision EvaluateClientDirectMailMerge(
        bool gateProofEnabled,
        bool providerTermsAllowDirectMerge,
        IReadOnlyList<string> perRecipientAddresses,
        bool includesUnsubscribeOrOptOutFooter,
        bool hasSamplePreviewed,
        int senderDailyRemainingQuota)
    {
        ArgumentNullException.ThrowIfNull(perRecipientAddresses);

        if (!gateProofEnabled)
        {
            return new(false, VisibleInDefaultSoloShell: false, RequiresGateProofActivation: true,
                0, EquatesQueueAcceptanceWithDelivery: false, UnsupportedOrRefusalReason: "gateproof_opt_in_required");
        }

        if (!providerTermsAllowDirectMerge)
        {
            return new(false, VisibleInDefaultSoloShell: false, RequiresGateProofActivation: true,
                0, EquatesQueueAcceptanceWithDelivery: false, UnsupportedOrRefusalReason: "provider_terms_unsupported_no_relay");
        }

        if (perRecipientAddresses.Count == 0
            || perRecipientAddresses.Count > MaxDirectMailMergeRecipients
            || perRecipientAddresses.Count > senderDailyRemainingQuota)
        {
            return new(false, VisibleInDefaultSoloShell: false, RequiresGateProofActivation: true,
                0, EquatesQueueAcceptanceWithDelivery: false, UnsupportedOrRefusalReason: "recipient_count_or_provider_quota_exceeded");
        }

        if (!includesUnsubscribeOrOptOutFooter || !hasSamplePreviewed)
        {
            return new(false, VisibleInDefaultSoloShell: false, RequiresGateProofActivation: true,
                0, EquatesQueueAcceptanceWithDelivery: false, UnsupportedOrRefusalReason: "opt_out_and_sample_preview_required");
        }

        return new(
            IsAdmitted: true,
            VisibleInDefaultSoloShell: false,
            RequiresGateProofActivation: true,
            PerRecipientReceiptCount: perRecipientAddresses.Count,
            EquatesQueueAcceptanceWithDelivery: false);
    }

    public ConfidentialDeliveryComposerDecision EvaluateConfidentialDeliveryOption(
        bool providerHasCertifiedConfidentialApi,
        bool attemptsToClaimTapalSecureSendOrE2ee,
        bool disclosesExpiryRevocationForwardLimitsAndCost)
    {
        if (!providerHasCertifiedConfidentialApi)
        {
            return new(false, CallsFeatureTapalSecureSendOrE2ee: false,
                DisclosesEligibilityLimitsAndCost: false,
                RefusalReason: "unsupported_provider_hidden");
        }

        if (attemptsToClaimTapalSecureSendOrE2ee || !disclosesExpiryRevocationForwardLimitsAndCost)
        {
            return new(false, CallsFeatureTapalSecureSendOrE2ee: attemptsToClaimTapalSecureSendOrE2ee,
                DisclosesEligibilityLimitsAndCost: disclosesExpiryRevocationForwardLimitsAndCost,
                RefusalReason: "confidential_delivery_must_not_overclaim_e2ee_or_omit_limits");
        }

        return new(true, CallsFeatureTapalSecureSendOrE2ee: false, DisclosesEligibilityLimitsAndCost: true);
    }
}

public enum ClientConnectorAccessTier
{
    ReadOnly = 0,
    DraftOnly = 1,
    ReviewedWrite = 2
}

public sealed record ClientConnectorPermissionRecord(
    string ConnectorId,
    string VendorName,
    string AccountId,
    string AccountIncarnationId,
    long PermissionGeneration,
    string DataScope,
    string ProcessorDestination,
    ClientConnectorAccessTier Tier,
    bool UsesOnlyMailOAuthScope,
    bool UsesTapalRelay,
    bool IsCustomInboundMessagingChannel,
    bool HasNoRelayIdentityAndConsentProof,
    bool IsRevoked = false,
    DateTimeOffset? ExpiresAtUtc = null);

public sealed record ClientConnectorExecutionVerdict(
    bool IsAdmitted,
    bool RequiresPreviewAndExplicitConfirmation,
    bool FailsClosedWhenOfflineOrUnsupported,
    string RedactedReceiptSummary,
    string? RefusalReason = null);

/// <summary>
/// Client-direct App Connections capability/permission registry strictly separated from Manual Helper
/// App Setup (<c>L2852</c>), plus no-relay opt-in connectors defaulting to draft/read-only (<c>L2856</c>).
/// </summary>
public sealed class TapalClientDirectAppConnectionsService
{
    private readonly Dictionary<string, ClientConnectorPermissionRecord> _registry = new(StringComparer.Ordinal);

    public ClientConnectorExecutionVerdict RegisterConnector(ClientConnectorPermissionRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (string.IsNullOrWhiteSpace(record.ConnectorId)
            || string.IsNullOrWhiteSpace(record.AccountId)
            || string.IsNullOrWhiteSpace(record.AccountIncarnationId)
            || record.PermissionGeneration <= 0)
        {
            return new(false, true, true, "Invalid connector identity or permission generation.", "invalid_connector_identity");
        }

        if (record.UsesOnlyMailOAuthScope)
        {
            return new(false, true, true, "Mail OAuth scopes never grant external connector access.", "mail_oauth_scope_cannot_authorize_connector");
        }

        if (record.UsesTapalRelay)
        {
            return new(false, true, true, "Tapal-hosted relay forbidden for client-direct connectors.", "tapal_relay_forbidden");
        }

        if (record.IsCustomInboundMessagingChannel && !record.HasNoRelayIdentityAndConsentProof)
        {
            return new(false, true, true, "Custom inbound messaging requires explicit no-relay identity/reply/consent proof.", "custom_inbound_channel_unproven");
        }

        _registry[record.ConnectorId] = record;
        return new(true, RequiresPreviewAndExplicitConfirmation: true, FailsClosedWhenOfflineOrUnsupported: true,
            $"Registered {record.VendorName} ({record.Tier}) for account generation {record.PermissionGeneration}.");
    }

    public ClientConnectorExecutionVerdict EvaluateConnectorAction(
        string connectorId,
        string expectedAccountId,
        string expectedIncarnationId,
        long expectedGeneration,
        ClientConnectorAccessTier requestedTier,
        bool isOnline,
        bool hasExplicitUserPreviewConfirmation,
        DateTimeOffset nowUtc)
    {
        if (!isOnline)
        {
            return new(false, true, true, "Connector failed closed offline.", "offline_fail_closed");
        }

        if (!_registry.TryGetValue(connectorId, out var entry) || entry.IsRevoked)
        {
            return new(false, true, true, "Connector missing or revoked.", "connector_missing_or_revoked");
        }

        if (!string.Equals(entry.AccountId, expectedAccountId, StringComparison.Ordinal)
            || !string.Equals(entry.AccountIncarnationId, expectedIncarnationId, StringComparison.Ordinal)
            || entry.PermissionGeneration != expectedGeneration)
        {
            return new(false, true, true, "Stale account incarnation or permission generation held.", "stale_incarnation_or_generation");
        }

        if (entry.ExpiresAtUtc.HasValue && entry.ExpiresAtUtc.Value <= nowUtc.ToUniversalTime())
        {
            return new(false, true, true, "Connector permission expired.", "connector_permission_expired");
        }

        if (requestedTier > entry.Tier)
        {
            return new(false, true, true, $"Requested tier {requestedTier} exceeds consented tier {entry.Tier}.", "tier_escalation_refused");
        }

        if (!hasExplicitUserPreviewConfirmation)
        {
            return new(false, true, true, "Per-action external preview and confirmation required.", "explicit_preview_confirmation_required");
        }

        return new(true, RequiresPreviewAndExplicitConfirmation: true, FailsClosedWhenOfflineOrUnsupported: true,
            $"Executed {entry.VendorName} tier={requestedTier} destination={entry.ProcessorDestination} at {nowUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)}.");
    }

    public bool RevokeConnector(string connectorId)
    {
        if (string.IsNullOrWhiteSpace(connectorId) || !_registry.TryGetValue(connectorId, out var entry))
        {
            return false;
        }

        _registry[connectorId] = entry with { IsRevoked = true };
        return true;
    }
}

public sealed record SharedWorkspaceSliceVerdict(
    bool IsAdmitted,
    bool VisibleInSoloMode,
    bool ClaimsFullTeamModeCertification,
    string TruthfulStateNotice,
    string? RefusalReason = null);

/// <summary>
/// Bounded opt-in provider-native shared workspace slice kept out of solo mode (<c>L3071</c>).
/// </summary>
public sealed class TapalSharedWorkspacePolicyService
{
    public SharedWorkspaceSliceVerdict EvaluateWorkspaceSlice(
        bool hasDirectProviderSharedWorkspaceSupport,
        bool hasVerifiedSharedIdentityAndRoles,
        bool requiresTapalHostingOrMandatoryPaidBaseline,
        bool claimsFullTeamMode)
    {
        if (requiresTapalHostingOrMandatoryPaidBaseline)
        {
            return new(false, VisibleInSoloMode: false, ClaimsFullTeamModeCertification: false,
                "Tapal hosting or mandatory paid baseline prohibited.", "mandatory_hosting_or_fee_forbidden");
        }

        if (!hasDirectProviderSharedWorkspaceSupport || !hasVerifiedSharedIdentityAndRoles)
        {
            return new(false, VisibleInSoloMode: false, ClaimsFullTeamModeCertification: false,
                "Shared workspace state unavailable without verified provider roles and direct route.",
                "shared_workspace_unsupported_or_unverified");
        }

        if (claimsFullTeamMode)
        {
            return new(false, VisibleInSoloMode: false, ClaimsFullTeamModeCertification: false,
                "Bounded slice cannot claim certified full Team Mode.", "full_team_mode_overclaim_refused");
        }

        return new(true, VisibleInSoloMode: false, ClaimsFullTeamModeCertification: false,
            "Bounded direct-provider shared-workspace slice active with redacted audit and conflict recovery.");
    }
}
