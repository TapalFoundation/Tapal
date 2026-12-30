// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Tapal.Core.Contracts;

namespace Tapal.Providers.Graph;

public sealed partial class GraphMailSyncService
{
    private async Task ObserveGraphDraftScopeAsync(GraphAccountSettings settings,
        string accessToken, CancellationToken cancellationToken)
    {
        if (oauthAccessTokenProvider is not IOAuthAccessTokenScopeObserver observer) return;
        var observation = await observer.ObserveAccessTokenScopesAsync(
            "microsoft-graph", settings.CredentialSecretName, accessToken, cancellationToken);
        // Existing ordinary Draft remains provider-admitted when a legacy or
        // omitted response supplies no local evidence. Unknown grants no
        // tracked-draft capability, and never means a provider rejection.
        if (!observation.IsProviderReportedForExactToken) return;
        if (observation.ReportedScopes.Contains("Mail.ReadWrite", StringComparer.Ordinal) ||
            observation.ReportedScopes.Contains("https://graph.microsoft.com/Mail.ReadWrite", StringComparer.Ordinal))
            return;
        throw new GraphDraftScopeHeldException();
    }

    private sealed class GraphDraftScopeHeldException() : InvalidOperationException(
        "Microsoft Graph draft creation is held because the selected sign-in did not report Mail.ReadWrite. " +
        "Renew sign-in, then review this queued draft before retrying.");
}
