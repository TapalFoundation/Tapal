// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Net;
using System.Net.Sockets;

namespace Tapal.App.Services;

public sealed record AlternativeRouteConfiguration(
    string AccountId,
    string DestinationHost,
    int Port,
    bool UsesTlsWithStrictCertificateValidation,
    bool IsTapalHostedRelay,
    bool IsProviderSupported,
    string CredentialPolicy,
    string PrivacyDataPathDisclosure,
    string ExternalCostDisclosure);

public sealed record AlternativeRouteVerdict(
    bool IsAllowed,
    bool IsFailClosedUnsupported,
    string? RefusalReason,
    string DiagnosisSummary);

/// <summary>Opt-in direct-provider / user-chosen alternative routing for failing accounts (<c>L2565</c>).</summary>
public sealed class TapalAlternativeAccountRouteService
{
    private readonly Dictionary<string, AlternativeRouteConfiguration> _activeRoutes = new(StringComparer.Ordinal);

    public AlternativeRouteVerdict TryConfigureAndAdmit(AlternativeRouteConfiguration config)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (config.IsTapalHostedRelay)
        {
            return new(false, true, "tapal_relay_forbidden", "Tapal never silently routes mail through a Tapal-hosted relay.");
        }

        if (!config.UsesTlsWithStrictCertificateValidation)
        {
            return new(false, true, "tls_or_cert_validation_required", "Alternative route refused: strict TLS and certificate validation are mandatory.");
        }

        if (!config.IsProviderSupported || string.IsNullOrWhiteSpace(config.DestinationHost) || config.Port is < 1 or > 65535)
        {
            return new(false, true, "unsupported_route_or_host", "Selected route unsupported; failed closed without altering primary account route.");
        }

        _activeRoutes[config.AccountId] = config;
        return new(true, false, null,
            $"Direct route configured for {config.DestinationHost}:{config.Port}. Cost={config.ExternalCostDisclosure}; Data={config.PrivacyDataPathDisclosure}.");
    }

    public bool TryRevert(string accountId) => !string.IsNullOrWhiteSpace(accountId) && _activeRoutes.Remove(accountId);
    public bool HasActiveRoute(string accountId) => _activeRoutes.ContainsKey(accountId);
}

public enum LinkReputationStatus
{
    ConsentRequired = 0,
    NoKnownWarningNotGuaranteedSafe = 1,
    SuspiciousWarning = 2,
    MaliciousBlocked = 3,
    Unsupported = 4,
    Offline = 5,
    Failed = 6
}

public sealed record LinkReputationCheckResult(
    LinkReputationStatus Status,
    string MinimizedUrlSubmitted,
    bool IsLabeledGuaranteedSafe,
    bool AllowsSafeOpenOrCopy,
    string DisclosureSummary);

/// <summary>Optional direct link-reputation review with query-token minimization and no "safe" overclaim (<c>L2607</c>).</summary>
public sealed class TapalLinkReputationReviewService
{
    public static string MinimizeUrlForCheck(string rawUrl)
    {
        if (!Uri.TryCreate(rawUrl, UriKind.Absolute, out var uri))
        {
            return string.Empty;
        }

        var builder = new UriBuilder(uri.Scheme, uri.Host, uri.IsDefaultPort ? -1 : uri.Port, uri.AbsolutePath)
        {
            Query = string.Empty,
            Fragment = string.Empty,
            UserName = string.Empty,
            Password = string.Empty
        };
        return builder.Uri.GetLeftPart(UriPartial.Path);
    }

    public LinkReputationCheckResult EvaluateCheck(
        string rawUrl,
        string providerName,
        string costDisclosure,
        bool userConsented,
        bool providerSupported,
        bool isOnline,
        bool checkSucceeded,
        bool warningFound,
        bool criticalMalicious)
    {
        var minimized = MinimizeUrlForCheck(rawUrl);
        if (string.IsNullOrEmpty(minimized))
        {
            return new(LinkReputationStatus.Unsupported, string.Empty, false, false, "Invalid URL cannot be submitted.");
        }

        if (!userConsented)
        {
            return new(LinkReputationStatus.ConsentRequired, minimized, false, true,
                $"Consent required before submitting {minimized} to {providerName} ({costDisclosure}).");
        }

        if (!providerSupported)
        {
            return new(LinkReputationStatus.Unsupported, minimized, false, true, "No certified reputation provider selected.");
        }

        if (!isOnline)
        {
            return new(LinkReputationStatus.Offline, minimized, false, true, "Offline; external reputation check unavailable.");
        }

        if (!checkSucceeded)
        {
            return new(LinkReputationStatus.Failed, minimized, false, true, "Reputation check failed; destination confidence remains unverified.");
        }

        if (criticalMalicious)
        {
            return new(LinkReputationStatus.MaliciousBlocked, minimized, false, false, "Destination flagged malicious by provider.");
        }

        if (warningFound)
        {
            return new(LinkReputationStatus.SuspiciousWarning, minimized, false, true, "Suspicious warning detected; review domain carefully before Open or Copy.");
        }

        return new(
            LinkReputationStatus.NoKnownWarningNotGuaranteedSafe,
            minimized,
            IsLabeledGuaranteedSafe: false,
            AllowsSafeOpenOrCopy: true,
            DisclosureSummary: "No warning returned, which does NOT guarantee destination safety.");
    }
}

public enum ReadReceiptTruthState
{
    Disabled = 0,
    RequestedUnconfirmed = 1,
    ObservedByProviderMdn = 2,
    Unsupported = 3
}

public sealed record ReadReceiptIdentityEvaluation(
    string IdentityId,
    bool IsDefaultOff,
    bool IsEnabledForIdentity,
    ReadReceiptTruthState State,
    string PrivacyAndUncertaintyDisclosure);

/// <summary>Per-identity default-off read receipts separating provider MDN receipts from local read/awaiting states (<c>L2609</c>).</summary>
public sealed class TapalReadReceiptPolicyService
{
    private readonly Dictionary<string, bool> _perIdentityEnabled = new(StringComparer.Ordinal);

    public ReadReceiptIdentityEvaluation EvaluateIdentity(
        string identityId,
        bool providerSupportsDirectMdn,
        bool sentWithRequest,
        bool providerMdnObserved,
        bool hasExplicitRevokeConsent = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(identityId);
        var enabled = !hasExplicitRevokeConsent && _perIdentityEnabled.TryGetValue(identityId, out var val) && val;

        if (!providerSupportsDirectMdn)
        {
            return new(identityId, IsDefaultOff: true, enabled, ReadReceiptTruthState.Unsupported,
                "Provider lacks certified direct read-receipt support; local read/unread and Awaiting Replies never count as recipient-open proof.");
        }

        if (!enabled)
        {
            return new(identityId, IsDefaultOff: true, false, ReadReceiptTruthState.Disabled,
                "Read receipts are off by default for this sending identity.");
        }

        var state = providerMdnObserved
            ? ReadReceiptTruthState.ObservedByProviderMdn
            : sentWithRequest
                ? ReadReceiptTruthState.RequestedUnconfirmed
                : ReadReceiptTruthState.Disabled;

        return new(identityId, IsDefaultOff: true, true, state,
            "Direct provider MDN routing disclosed; recipient delivery/open remains uncertain even when requested.");
    }

    public void SetEnabled(string identityId, bool enabled)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(identityId);
        _perIdentityEnabled[identityId] = enabled;
    }
}

public enum LargeFileHandoffStatus
{
    ConnectorNotCertified = 0,
    AdmittedLinkHandoff = 1,
    HoldSendPreserveDraft = 2
}

public sealed record LargeFileCloudHandoffResult(
    LargeFileHandoffStatus Status,
    bool CanProceedToSend,
    bool DraftPreservedForRecovery,
    string DisclosureSummary);

/// <summary>Large-file cloud-link handoff strictly via certified user connector without a Tapal server (<c>L2628</c>).</summary>
public sealed class TapalLargeFileCloudHandoffService
{
    public LargeFileCloudHandoffResult EvaluateHandoff(
        string connectorName,
        bool isCertifiedConnector,
        bool userConfirmedUpload,
        bool isOnline,
        bool uploadCompleted,
        long totalBytes,
        string audienceAndExpiryDisclosure,
        string costDisclosure)
    {
        if (!isCertifiedConnector || string.IsNullOrWhiteSpace(connectorName))
        {
            return new(LargeFileHandoffStatus.ConnectorNotCertified, false, true,
                "No certified large-file cloud connector is enabled; cannot claim Mail Drop/Drive/OneDrive handoff.");
        }

        if (!userConfirmedUpload || !isOnline || !uploadCompleted)
        {
            return new(LargeFileHandoffStatus.HoldSendPreserveDraft, false, true,
                $"Send held and draft preserved for recovery ({connectorName}, {totalBytes} B; audience={audienceAndExpiryDisclosure}; cost={costDisclosure}).");
        }

        return new(LargeFileHandoffStatus.AdmittedLinkHandoff, true, true,
            $"Uploaded {totalBytes} B to user-selected {connectorName} as external cloud link (not attached bytes); audience={audienceAndExpiryDisclosure}; cost={costDisclosure}.");
    }
}

public sealed record SenderEnrichmentVerdict(
    bool UsesExternalLookup,
    string DisplayMode,
    IReadOnlyList<string> OutboundFields,
    string DisclosureSummary);

/// <summary>Free local initials / authorized provider photos by default; opt-in third-party enrichment only (<c>L2682</c>).</summary>
public sealed class TapalSenderEnrichmentPolicyService
{
    private readonly Dictionary<string, string> _cachedEntries = new(StringComparer.Ordinal);
    private bool _thirdPartyEnabled;

    public bool IsThirdPartyEnrichmentEnabled => _thirdPartyEnabled;
    public int CachedEntryCount => _cachedEntries.Count;

    public void EnableWithExplicitConsent(bool consentGranted) => _thirdPartyEnabled = consentGranted;

    public void RevokeAndClearCache()
    {
        _thirdPartyEnabled = false;
        _cachedEntries.Clear();
    }

    public SenderEnrichmentVerdict ResolveForSender(
        string senderEmail,
        bool hasAuthorizedProviderPhoto,
        string? vendorName,
        string? accountScope,
        string? costDisclosure,
        bool isOnline,
        bool isSupported)
    {
        if (!_thirdPartyEnabled)
        {
            return new(false, hasAuthorizedProviderPhoto ? "AuthorizedProviderPhoto" : "LocalInitials",
                Array.Empty<string>(), "Free default active: no arbitrary third-party sender queries permitted.");
        }

        if (!isSupported || !isOnline || string.IsNullOrWhiteSpace(vendorName) || string.IsNullOrWhiteSpace(accountScope))
        {
            return new(false, "LocalInitialsFallback", Array.Empty<string>(),
                "External sender enrichment offline or unsupported; falling back locally without leakage.");
        }

        _cachedEntries[senderEmail] = vendorName;
        return new(true, "ThirdPartyEnriched", ["EmailAddress"],
            $"Opt-in lookup to {vendorName} for {accountScope} ({costDisclosure ?? "disclosed vendor terms"}).");
    }
}

public sealed record OutboundWebhookEndpointPolicyResult(
    bool IsAllowed,
    string? RefusalReason,
    string RedactedPayloadPreview,
    string? IdempotencyKey,
    string AuditSummary);

/// <summary>Disabled-by-default outbound developer webhook policy with SSRF block, dry-run, redaction, and per-action approval (<c>L2844</c>).</summary>
public sealed class TapalOutboundWebhookPolicyService
{
    private bool _enabled;
    private readonly List<string> _auditLog = [];

    public bool IsEnabled => _enabled;
    public IReadOnlyList<string> AuditLog => _auditLog;

    public void SetEnabled(bool enabled) => _enabled = enabled;
    public void RevokeAndDisable()
    {
        _enabled = false;
        _auditLog.Add($"revoked:{DateTimeOffset.UtcNow:O}");
    }

    public OutboundWebhookEndpointPolicyResult EvaluateDispatch(
        string endpointUrl,
        string triggerName,
        string schemaId,
        string accountScope,
        string rawPayload,
        bool isLocalDevModeExplicitlyOwned,
        bool isDryRun,
        bool hasPerActionApproval,
        string costAndDataDisclosure)
    {
        var redacted = RedactSecrets(rawPayload);
        if (!_enabled)
        {
            return new(false, "webhook_disabled_by_default", redacted, null, "Outbound developer webhook is disabled.");
        }

        if (!Uri.TryCreate(endpointUrl, UriKind.Absolute, out var uri))
        {
            return new(false, "invalid_endpoint_url", redacted, null, "Invalid webhook URL.");
        }

        if (IsUnsafeLocalOrPrivateTarget(uri) && !(isLocalDevModeExplicitlyOwned && uri.IsLoopback))
        {
            return new(false, "ssrf_local_or_private_network_blocked", redacted, null,
                "Unsafe local or RFC1918/link-local target blocked outside explicit local developer mode.");
        }

        if (!isLocalDevModeExplicitlyOwned && !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return new(false, "https_required", redacted, null, "HTTPS required for outbound webhook.");
        }

        var idempotencyKey = $"whk-{triggerName}-{schemaId}-{accountScope}";
        if (isDryRun)
        {
            return new(true, null, redacted, idempotencyKey,
                $"Dry-run preview for {triggerName} ({schemaId}): data={costAndDataDisclosure}");
        }

        if (!hasPerActionApproval)
        {
            return new(false, "per_action_approval_required", redacted, idempotencyKey,
                "Explicit per-action approval required before outbound webhook transmission.");
        }

        var audit = $"Dispatched trigger={triggerName} schema={schemaId} scope={accountScope} idempotency={idempotencyKey}";
        _auditLog.Add(audit);
        return new(true, null, redacted, idempotencyKey, audit);
    }

    private static bool IsUnsafeLocalOrPrivateTarget(Uri uri)
    {
        var host = uri.Host;
        if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)) return true;
        if (IPAddress.TryParse(host, out var ip))
        {
            if (IPAddress.IsLoopback(ip)) return true;
            if (ip.AddressFamily == AddressFamily.InterNetwork)
            {
                var b = ip.GetAddressBytes();
                if (b[0] == 10 || b[0] == 127 || (b[0] == 172 && b[1] is >= 16 and <= 31) ||
                    (b[0] == 192 && b[1] == 168) || (b[0] == 169 && b[1] == 254))
                    return true;
            }
            else if (ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal)
            {
                return true;
            }
        }
        return false;
    }

    private static string RedactSecrets(string payload) =>
        payload.Replace("Bearer ", "Bearer [REDACTED] ", StringComparison.OrdinalIgnoreCase);
}
