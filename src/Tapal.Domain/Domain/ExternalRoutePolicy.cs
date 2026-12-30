// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
namespace Tapal.Core.Domain;

public enum ExternalRouteCategory
{
    LinkReputation,
    ContactsEnrichment,
    LargeFileCloudHandoff,
    AppConnector,
    NonMatrixCalling
}

public enum ExternalRouteDecisionKind
{
    Allowed,
    DisabledByDefault,
    MissingEndpoint,
    InvalidOrInsecureEndpoint,
    RequiresExplicitUserInvocation
}

public sealed record ExternalRouteEndpointConfig(
    ExternalRouteCategory Category,
    bool IsEnabled,
    string? EndpointUrl,
    string? DisplayLabel = null)
{
    public static ExternalRouteEndpointConfig DisabledDefault(ExternalRouteCategory category) =>
        new(category, IsEnabled: false, EndpointUrl: null, DisplayLabel: null);
}

public sealed record ExternalRouteDecision(
    ExternalRouteDecisionKind Kind,
    Uri? ResolvedEndpoint = null,
    string? Reason = null)
{
    public bool IsAllowed => Kind == ExternalRouteDecisionKind.Allowed;
}

/// <summary>
/// Enforces Human-approved Q1 policy: external integrations are generic opt-in
/// user-configured routes, disabled by default, HTTPS-only without embedded credentials,
/// and admitted only on explicit user invocation.
/// </summary>
public static class ExternalRoutePolicy
{
    public const int MaximumEndpointCharacters = 2048;

    public static ExternalRouteDecision Evaluate(
        ExternalRouteEndpointConfig config,
        bool explicitUserInvocation)
    {
        ArgumentNullException.ThrowIfNull(config);

        if (!config.IsEnabled)
        {
            return new ExternalRouteDecision(
                ExternalRouteDecisionKind.DisabledByDefault,
                Reason: $"{config.Category} route is disabled by default.");
        }

        if (!explicitUserInvocation)
        {
            return new ExternalRouteDecision(
                ExternalRouteDecisionKind.RequiresExplicitUserInvocation,
                Reason: $"{config.Category} route requires explicit user invocation.");
        }

        if (string.IsNullOrWhiteSpace(config.EndpointUrl))
        {
            return new ExternalRouteDecision(
                ExternalRouteDecisionKind.MissingEndpoint,
                Reason: $"{config.Category} route requires a user-configured HTTPS endpoint.");
        }

        var trimmed = config.EndpointUrl.Trim();
        if (trimmed.Length > MaximumEndpointCharacters || ContainsControlOrWhitespace(trimmed))
        {
            return new ExternalRouteDecision(
                ExternalRouteDecisionKind.InvalidOrInsecureEndpoint,
                Reason: "Configured endpoint exceeds bounds or contains invalid whitespace/control characters.");
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) ||
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(uri.Host) ||
            !string.IsNullOrEmpty(uri.UserInfo))
        {
            return new ExternalRouteDecision(
                ExternalRouteDecisionKind.InvalidOrInsecureEndpoint,
                Reason: "Configured endpoint must be an absolute HTTPS URI without embedded credentials.");
        }

        return new ExternalRouteDecision(ExternalRouteDecisionKind.Allowed, ResolvedEndpoint: uri);
    }

    private static bool ContainsControlOrWhitespace(string value)
    {
        foreach (var ch in value)
        {
            if (char.IsControl(ch) || char.IsWhiteSpace(ch))
                return true;
        }

        return false;
    }
}
