// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Net;

namespace Tapal.Providers.OAuth;

public sealed record OAuthIdTokenClaimPolicyResult(
    bool IsValid,
    string? ResolvedClientAudience,
    string? RefusalReason);

public sealed record OAuthUserInfoCorroborationResult(
    bool IsCorroborated,
    string? RefusalReason);

public sealed record OAuthGrantedScopePolicyResult(
    bool IsAdmitted,
    IReadOnlyList<string> GrantedScopes,
    string? RefusalReason);

/// <summary>
/// Enforces remaining OAuth transport, loopback, ID-token <c>azp</c>/temporal,
/// Graph <c>/me</c> or OIDC UserInfo corroboration, and provider-returned granted-scope
/// custody (<c>L1898</c>).
/// </summary>
public static class OAuthProtocolCustodyPolicy
{
    public static readonly TimeSpan DefaultMaxClockSkew = TimeSpan.FromMinutes(5);

    public static HttpClient CreateHardenedTokenHttpClient() =>
        new(new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false
        });

    public static bool TryValidateTokenEndpointUri(Uri? endpointUri, out string? refusalReason)
    {
        if (endpointUri is null || !endpointUri.IsAbsoluteUri)
        {
            refusalReason = "token_endpoint_not_absolute";
            return false;
        }

        if (!string.Equals(endpointUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            refusalReason = "token_endpoint_requires_https";
            return false;
        }

        if (!string.IsNullOrEmpty(endpointUri.UserInfo))
        {
            refusalReason = "token_endpoint_forbids_userinfo";
            return false;
        }

        if (string.IsNullOrWhiteSpace(endpointUri.IdnHost) || !endpointUri.IsDefaultPort)
        {
            refusalReason = "token_endpoint_requires_default_port_and_host";
            return false;
        }

        refusalReason = null;
        return true;
    }

    public static bool IsNonRedirectingResponse(HttpResponseMessage response, out string? refusalReason)
    {
        ArgumentNullException.ThrowIfNull(response);
        var code = (int)response.StatusCode;
        if (code is >= 300 and < 400)
        {
            refusalReason = $"token_endpoint_redirect_rejected_{(int)response.StatusCode}";
            return false;
        }

        refusalReason = null;
        return true;
    }

    public static OAuthIdTokenClaimPolicyResult ValidateIdTokenClaims(
        string? audience,
        IReadOnlyList<string>? audiences,
        string? authorizedPartyAzp,
        string expectedClientId,
        DateTimeOffset? issuedAtUtc,
        DateTimeOffset? notBeforeUtc,
        DateTimeOffset? expiresAtUtc,
        DateTimeOffset utcNow,
        TimeSpan? maxClockSkew = null)
    {
        if (string.IsNullOrWhiteSpace(expectedClientId))
        {
            return new(false, null, "missing_expected_client_id");
        }

        var skew = maxClockSkew ?? DefaultMaxClockSkew;
        if (skew < TimeSpan.Zero || skew > TimeSpan.FromMinutes(15))
        {
            return new(false, null, "invalid_clock_skew_budget");
        }

        var normalizedAudiences = new List<string>();
        if (audiences is { Count: > 0 })
        {
            foreach (var item in audiences)
            {
                if (!string.IsNullOrWhiteSpace(item))
                    normalizedAudiences.Add(item.Trim());
            }
        }
        else if (!string.IsNullOrWhiteSpace(audience))
        {
            normalizedAudiences.Add(audience.Trim());
        }

        if (normalizedAudiences.Count == 0 ||
            !normalizedAudiences.Contains(expectedClientId, StringComparer.Ordinal))
        {
            return new(false, null, "id_token_audience_mismatch");
        }

        // OIDC Core: when multiple audiences are present or azp is supplied, azp MUST match expectedClientId.
        if (normalizedAudiences.Count > 1)
        {
            if (string.IsNullOrWhiteSpace(authorizedPartyAzp) ||
                !string.Equals(authorizedPartyAzp, expectedClientId, StringComparison.Ordinal))
            {
                return new(false, null, "id_token_azp_required_and_must_match_client_id");
            }
        }
        else if (!string.IsNullOrWhiteSpace(authorizedPartyAzp) &&
                 !string.Equals(authorizedPartyAzp, expectedClientId, StringComparison.Ordinal))
        {
            return new(false, null, "id_token_azp_mismatch");
        }

        if (expiresAtUtc is not { } exp || exp <= utcNow.Subtract(skew))
        {
            return new(false, null, "id_token_expired");
        }

        if (notBeforeUtc is { } nbf && nbf > utcNow.Add(skew))
        {
            return new(false, null, "id_token_not_yet_valid");
        }

        if (issuedAtUtc is { } iat && iat > utcNow.Add(skew))
        {
            return new(false, null, "id_token_issued_in_future");
        }

        return new(true, expectedClientId, null);
    }

    public static OAuthUserInfoCorroborationResult CorroboratePrincipalWithUserInfo(
        string expectedSubjectOrOid,
        string? expectedEmail,
        string? observedGraphOrUserInfoId,
        string? observedGraphOrUserInfoEmail)
    {
        if (string.IsNullOrWhiteSpace(expectedSubjectOrOid) ||
            string.IsNullOrWhiteSpace(observedGraphOrUserInfoId))
        {
            return new(false, "userinfo_missing_subject_or_oid");
        }

        if (!string.Equals(expectedSubjectOrOid.Trim(), observedGraphOrUserInfoId.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return new(false, "userinfo_subject_or_oid_mismatch");
        }

        if (!string.IsNullOrWhiteSpace(expectedEmail))
        {
            if (string.IsNullOrWhiteSpace(observedGraphOrUserInfoEmail) ||
                !string.Equals(expectedEmail.Trim(), observedGraphOrUserInfoEmail.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return new(false, "userinfo_email_mismatch");
            }
        }

        return new(true, null);
    }

    public static OAuthGrantedScopePolicyResult EvaluateGrantedScopes(
        IReadOnlyCollection<string> requiredScopes,
        IReadOnlyCollection<string>? providerReturnedScopes)
    {
        ArgumentNullException.ThrowIfNull(requiredScopes);
        if (requiredScopes.Count == 0)
        {
            return new(false, [], "required_scopes_empty");
        }

        if (providerReturnedScopes is null || providerReturnedScopes.Count == 0)
        {
            // Never treat requested scope metadata as permission proof when the provider returned nothing.
            return new(false, [], "provider_returned_scopes_missing");
        }

        var granted = providerReturnedScopes
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();

        if (granted.Length == 0)
        {
            return new(false, [], "provider_returned_scopes_missing");
        }

        var grantedSet = new HashSet<string>(granted, StringComparer.Ordinal);
        foreach (var required in requiredScopes)
        {
            if (!grantedSet.Contains(required))
            {
                return new(false, granted, $"missing_required_scope:{required}");
            }
        }

        return new(true, granted, null);
    }
}
