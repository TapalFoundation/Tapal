// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using Innvt.Framework.Chat.Abstractions;
using Innvt.Framework.Chat.Matrix;

namespace Tapal.App.Services;

public sealed record ChatIntegrationGrant(
    string GrantId,
    string ServiceOrBotId,
    string AccountId,
    string RoomId,
    string ContentScopeDescription,
    string DecryptionAudienceDescription,
    string HostingAndCostDisclosure,
    string EmbeddedOriginUrl,
    bool IsOwnerCredentialControlled,
    bool IsRevoked = false,
    DateTimeOffset? GrantedAtUtc = null);

public sealed record ChatIntegrationDispatchVerdict(
    bool IsAllowed,
    string? RefusalReason,
    bool GrantsProviderOrAdminMutationAuthority,
    bool RequiresOriginSandboxing,
    string? RedactedAuditSummary);

/// <summary>
/// Tapal Peer Chat advisory regression guard and integration-audience consent host
/// (<c>GHSA-h97m-27fx-42rx</c>, <c>GHSA-wfq4-36m3-9g42</c>, <c>GHSA-45pr-7vv7-f64m</c>,
/// and <c>TAPAL-CHAT-INTEGRATION-AUDIENCE-CONSENT-1</c>).
/// </summary>
public sealed class TapalPeerChatAdvisoryGuardService
{
    private readonly Dictionary<string, ChatIntegrationGrant> _grants = new(StringComparer.Ordinal);
    private readonly BoundedExtensionEventDeduplicator _eventDeduplicator = new();

    public IReadOnlyCollection<ChatIntegrationGrant> ActiveGrants =>
        _grants.Values.Where(static g => !g.IsRevoked).ToArray();

    public MatrixAdvisoryGuardDecision ValidateEncryptedReplacement(
        string? originalRoomId,
        string? replacementRoomId,
        string? originalSender,
        string? replacementSender,
        string? originalEventId,
        string? targetEventId,
        string? replacementEventId,
        bool originalWasEncrypted,
        bool replacementIsEncrypted) =>
        MatrixAdvisoryRegressionGuards.ValidateEncryptedReplacement(
            originalRoomId,
            replacementRoomId,
            originalSender,
            replacementSender,
            originalEventId,
            targetEventId,
            replacementEventId,
            originalWasEncrypted,
            replacementIsEncrypted);

    public MatrixAdvisoryGuardDecision ValidateVerifiedSenderBinding(
        string? claimedOuterSender,
        string? authenticatedKeyOwner,
        bool keyOwnershipVerified) =>
        MatrixAdvisoryRegressionGuards.ValidateVerifiedSenderBinding(
            claimedOuterSender,
            authenticatedKeyOwner,
            keyOwnershipVerified);

    public MatrixAdvisoryGuardDecision ValidateIdentityKeyBundle(MatrixIdentityKeyBundle? bundle) =>
        MatrixAdvisoryRegressionGuards.ValidateIdentityKeyBundle(bundle);

    public ChatIntegrationGrant RegisterScopedGrant(ChatIntegrationGrant grant)
    {
        ArgumentNullException.ThrowIfNull(grant);
        ArgumentException.ThrowIfNullOrWhiteSpace(grant.GrantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(grant.ServiceOrBotId);
        ArgumentException.ThrowIfNullOrWhiteSpace(grant.AccountId);
        ArgumentException.ThrowIfNullOrWhiteSpace(grant.RoomId);
        ArgumentException.ThrowIfNullOrWhiteSpace(grant.DecryptionAudienceDescription);
        ArgumentException.ThrowIfNullOrWhiteSpace(grant.HostingAndCostDisclosure);
        ArgumentException.ThrowIfNullOrWhiteSpace(grant.EmbeddedOriginUrl);

        if (!grant.IsOwnerCredentialControlled)
        {
            throw new InvalidOperationException("Integration credentials must remain owner-controlled.");
        }

        if (!Uri.TryCreate(grant.EmbeddedOriginUrl, UriKind.Absolute, out var uri)
            || !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Embedded integration origin must use an explicit HTTPS origin.");
        }

        var normalized = grant with { GrantedAtUtc = grant.GrantedAtUtc ?? DateTimeOffset.UtcNow };
        _grants[normalized.GrantId] = normalized;
        return normalized;
    }

    public bool RevokeGrant(string grantId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(grantId);
        if (!_grants.TryGetValue(grantId, out var existing))
        {
            return false;
        }

        _grants[grantId] = existing with { IsRevoked = true };
        return true;
    }

    public ChatIntegrationDispatchVerdict EvaluateIntegrationDispatch(
        string grantId,
        string accountId,
        string roomId,
        string eventId,
        string originUrl,
        string? claimedOuterSender,
        string? authenticatedKeyOwner,
        bool keyOwnershipVerified)
    {
        if (string.IsNullOrWhiteSpace(grantId)
            || !_grants.TryGetValue(grantId, out var grant)
            || grant.IsRevoked)
        {
            return new(false, "integration_grant_missing_or_revoked", false, true, null);
        }

        if (!string.Equals(grant.AccountId, accountId, StringComparison.Ordinal)
            || !string.Equals(grant.RoomId, roomId, StringComparison.Ordinal))
        {
            return new(false, "integration_account_or_room_scope_mismatch", false, true, null);
        }

        if (!string.Equals(grant.EmbeddedOriginUrl, originUrl, StringComparison.OrdinalIgnoreCase))
        {
            return new(false, "embedded_origin_mismatch", false, true, null);
        }

        var senderCheck = MatrixAdvisoryRegressionGuards.ValidateVerifiedSenderBinding(
            claimedOuterSender,
            authenticatedKeyOwner,
            keyOwnershipVerified);
        if (!senderCheck.IsAllowed)
        {
            return new(false, senderCheck.AdvisoryId ?? "sender_identity_mismatch", false, true, null);
        }

        if (string.IsNullOrWhiteSpace(eventId) || !_eventDeduplicator.TryAdmitEvent(accountId, $"{roomId}:{eventId}"))
        {
            return new(false, "duplicate_or_missing_integration_event", false, true, null);
        }

        return new(
            IsAllowed: true,
            RefusalReason: null,
            GrantsProviderOrAdminMutationAuthority: false,
            RequiresOriginSandboxing: true,
            RedactedAuditSummary:
                $"Integration {grant.ServiceOrBotId} evaluated for room scope; audience={grant.DecryptionAudienceDescription}; cost={grant.HostingAndCostDisclosure}; output treated strictly as untrusted content.");
    }

    /// <summary>Evaluates Wave 12H C1473-S11 scoped extension consent independently of integration UI labels.</summary>
    public PeerChatExtensionConsentVerdict EvaluateExtensionConsent(
        PeerChatExtensionConsentSnapshot consent,
        PeerChatAccountReference activeAccount,
        PeerChatExtensionActionKind requestedAction) =>
        PeerChatExtensionConsentEvaluator.Evaluate(consent, activeAccount, requestedAction);

    /// <summary>Bounded FIFO replay deduplication helper for extension/bridge events (<c>C1473-S11</c>).</summary>
    public bool TryAdmitBoundedExtensionEvent(string accountId, string eventId) =>
        _eventDeduplicator.TryAdmitEvent(accountId, eventId);
}
