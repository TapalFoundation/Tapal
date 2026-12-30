// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

namespace Tapal.Core.Providers;

public enum GraphTransportCustodyMode
{
    AppOwnedFactory = 0,
    CallerInjectedOutsideReleaseGuarantee = 1
}

public sealed record GraphOriginCustodyDecision(
    bool Admitted,
    GraphTransportCustodyMode CustodyMode,
    string GuaranteeNotice,
    string? RefusalReason);

/// <summary>
/// Enforces fixed Microsoft Graph HTTPS origin custody for /me, /organization, and
/// /oidc/userinfo endpoints and distinguishes app-owned factory guarantees from caller-injected handlers.
/// </summary>
public static class GraphOriginCustodyPolicy
{
    public const string CanonicalGraphHost = "graph.microsoft.com";

    private static readonly string[] SupportedPaths =
    [
        "/v1.0/me",
        "/me",
        "/v1.0/organization",
        "/organization",
        "/oidc/userinfo"
    ];

    public static GraphOriginCustodyDecision ValidateOriginEndpoint(Uri? uri, GraphTransportCustodyMode custodyMode)
    {
        if (uri is null || !uri.IsAbsoluteUri)
            return new(false, custodyMode, "Graph origin unavailable.", "graph_uri_not_absolute");

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            return new(false, custodyMode, "Non-HTTPS Graph endpoints are prohibited.", "graph_https_required");

        if (!string.IsNullOrEmpty(uri.UserInfo))
            return new(false, custodyMode, "Embedded credentials in Graph URI are prohibited.", "graph_userinfo_forbidden");

        var isCanonicalHost = string.Equals(uri.Host, CanonicalGraphHost, StringComparison.OrdinalIgnoreCase);
        if (!isCanonicalHost && custodyMode == GraphTransportCustodyMode.AppOwnedFactory)
        {
            return new(false, custodyMode,
                $"App-owned Graph transport refuses non-canonical host '{uri.Host}'.",
                "graph_non_canonical_origin_refused");
        }

        var path = uri.AbsolutePath.TrimEnd('/');
        if (!SupportedPaths.Any(p => string.Equals(path, p, StringComparison.OrdinalIgnoreCase) ||
                                     path.StartsWith(p + "/", StringComparison.OrdinalIgnoreCase)))
        {
            return new(false, custodyMode,
                $"Unsupported Graph userinfo/org endpoint path '{uri.AbsolutePath}'.",
                "graph_unsupported_identity_path");
        }

        var notice = custodyMode == GraphTransportCustodyMode.AppOwnedFactory
            ? "Protected by App-owned SocketsHttpHandler (redirects and cookies disabled; fixed origin)."
            : "Caller-injected HttpClient operates outside release handler origin-custody guarantee.";
        return new(true, custodyMode, notice, null);
    }

    public static GraphOriginCustodyDecision ValidateResponseOrigin(
        Uri expectedUri,
        int statusCode,
        Uri? effectiveRequestUri,
        GraphTransportCustodyMode custodyMode)
    {
        ArgumentNullException.ThrowIfNull(expectedUri);
        if (statusCode is >= 300 and <= 399)
        {
            return new(false, custodyMode,
                "3xx redirects are rejected on bearer-authenticated Graph requests.",
                "graph_redirect_forbidden");
        }

        if (effectiveRequestUri is not null &&
            (!string.Equals(effectiveRequestUri.Scheme, expectedUri.Scheme, StringComparison.OrdinalIgnoreCase) ||
             !string.Equals(effectiveRequestUri.Host, expectedUri.Host, StringComparison.OrdinalIgnoreCase) ||
             effectiveRequestUri.Port != expectedUri.Port))
        {
            return new(false, custodyMode,
                "Graph response origin drifted from expected request origin.",
                "graph_response_origin_drift");
        }

        return new(true, custodyMode, "Graph response origin matches admitted endpoint.", null);
    }
}

public enum ConnectedAppFreshnessState
{
    Fresh = 0,
    Throttled429Partial = 1,
    PermissionDenied = 2,
    OfflineHeld = 3,
    Disconnected = 4
}

public sealed record MicrosoftToDoConnectionBinding(
    string ConnectionId,
    string AccountId,
    string AccountIncarnationId,
    string PrincipalId,
    string CredentialSecretName,
    bool HasSeparateTasksReadScope,
    bool UserOptedIn,
    bool IsMobileHost);

public sealed record ConnectedToDoTaskItem(
    string ConnectionId,
    string ListId,
    string TaskId,
    string Title,
    bool IsCompleted,
    DateTimeOffset ObservedAtUtc);

public sealed record ConnectedAppSearchSectionResult(
    string SectionLabel,
    string SourceLabel,
    ConnectedAppFreshnessState Freshness,
    bool MergedIntoLocalMailHits,
    int ResultCount,
    IReadOnlyList<ConnectedToDoTaskItem> Items,
    string StatusBanner);

public sealed record ConnectedToDoDisconnectReceipt(
    string ConnectionId,
    string AccountId,
    bool LocalDisconnectRecorded,
    bool RemoteConsentRevoked,
    bool SecretRetiredLocally,
    DateTimeOffset DisconnectedAtUtc,
    string Notice);

/// <summary>
/// Read-only opt-in Microsoft To Do connection policy (<c>Tasks.Read</c>) keeping external
/// Connected Apps sections strictly separate from local mail hits and modeling truthful local disconnect.
/// </summary>
public static class MicrosoftToDoReadOnlyConnectionPolicy
{
    public const int MaxLists = 64;
    public const int MaxTasksPerList = 200;

    public static (bool Admitted, string? RefusalReason) ValidateReadAdmission(MicrosoftToDoConnectionBinding binding)
    {
        ArgumentNullException.ThrowIfNull(binding);

        if (binding.IsMobileHost)
            return (false, "Microsoft To Do Connected Apps remain held on mobile until approved callback identities are certified.");

        if (!binding.UserOptedIn || !binding.HasSeparateTasksReadScope)
            return (false, "Microsoft To Do read requires explicit user opt-in and separate delegated Tasks.Read scope.");

        if (string.IsNullOrWhiteSpace(binding.AccountId) ||
            string.IsNullOrWhiteSpace(binding.AccountIncarnationId) ||
            string.IsNullOrWhiteSpace(binding.PrincipalId) ||
            string.IsNullOrWhiteSpace(binding.CredentialSecretName))
        {
            return (false, "Microsoft To Do connection requires exact account, incarnation, principal, and secret custody binding.");
        }

        return (true, null);
    }

    public static ConnectedAppSearchSectionResult BuildContextualSection(
        string sourceLabel,
        ConnectedAppFreshnessState freshness,
        IReadOnlyList<ConnectedToDoTaskItem> items,
        DateTimeOffset observedAtUtc)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceLabel);
        ArgumentNullException.ThrowIfNull(items);

        var bounded = items.Take(MaxTasksPerList).ToArray();
        var banner = freshness switch
        {
            ConnectedAppFreshnessState.Fresh => $"{sourceLabel}: updated {observedAtUtc:u} ({bounded.Length} item(s), read-only).",
            ConnectedAppFreshnessState.Throttled429Partial => $"{sourceLabel}: provider rate-limited (429); partial read-only results shown.",
            ConnectedAppFreshnessState.PermissionDenied => $"{sourceLabel}: Tasks.Read permission denied; reconnect to restore.",
            ConnectedAppFreshnessState.OfflineHeld => $"{sourceLabel}: offline; showing no unverified external tasks.",
            _ => $"{sourceLabel}: disconnected locally."
        };

        return new ConnectedAppSearchSectionResult(
            SectionLabel: "Connected Apps",
            SourceLabel: sourceLabel.Trim(),
            Freshness: freshness,
            MergedIntoLocalMailHits: false,
            ResultCount: bounded.Length,
            Items: bounded,
            StatusBanner: banner);
    }

    public static ConnectedToDoDisconnectReceipt DisconnectLocally(
        MicrosoftToDoConnectionBinding binding,
        bool secretRetiredLocally,
        DateTimeOffset disconnectedAtUtc)
    {
        ArgumentNullException.ThrowIfNull(binding);
        return new ConnectedToDoDisconnectReceipt(
            binding.ConnectionId,
            binding.AccountId,
            LocalDisconnectRecorded: true,
            RemoteConsentRevoked: false,
            SecretRetiredLocally: secretRetiredLocally,
            DisconnectedAtUtc: disconnectedAtUtc,
            Notice: "Disconnected Microsoft To Do locally. Remote Microsoft account app consent must be revoked in your Microsoft account settings if desired.");
    }
}
