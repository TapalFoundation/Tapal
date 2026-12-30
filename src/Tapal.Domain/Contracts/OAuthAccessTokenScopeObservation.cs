// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
namespace Tapal.Core.Contracts;

/// <summary>
/// A local observation of scopes explicitly reported for one exact access
/// token. This is neither provider authorization nor a transferable account,
/// request or future token capability. Unknown is distinct from missing scope.
/// </summary>
public sealed record OAuthAccessTokenScopeObservation(
    bool IsProviderReportedForExactToken, IReadOnlyList<string> ReportedScopes)
{
    public static OAuthAccessTokenScopeObservation Unknown { get; } =
        new(false, Array.Empty<string>());
}

public interface IOAuthAccessTokenScopeObserver
{
    /// <summary>
    /// Observes the already-selected token under the original credential
    /// owner. It does not refresh, contact the provider or return secrets.
    /// </summary>
    Task<OAuthAccessTokenScopeObservation> ObserveAccessTokenScopesAsync(
        string providerId, string credentialSecretName, string accessToken,
        CancellationToken cancellationToken);
}
