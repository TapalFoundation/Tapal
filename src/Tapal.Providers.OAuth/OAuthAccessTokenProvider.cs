using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Tapal.Core.Contracts;
using Tapal.Platform;

namespace Tapal.Providers.OAuth;

public sealed class OAuthAccessTokenProvider : IOAuthAccessTokenProvider, IOAuthCredentialRevocationService,
    IOAuthAccessTokenScopeObserver
{
    private static readonly TimeSpan RefreshSkew = TimeSpan.FromMinutes(2);
    private const int MaxTokenResponseBytes = 64 * 1024;

    private readonly HttpClient httpClient;
    private readonly ISecretStore secretStore;
    private readonly IOAuthProviderRegistrationSource registrationSource;
    private readonly TimeProvider timeProvider;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> refreshLocks = new(StringComparer.Ordinal);

    public OAuthAccessTokenProvider(
        HttpClient httpClient,
        ISecretStore secretStore,
        IOAuthProviderRegistrationSource registrationSource,
        TimeProvider? timeProvider = null)
    {
        this.httpClient = httpClient;
        this.secretStore = secretStore;
        this.registrationSource = registrationSource;
        this.timeProvider = timeProvider ?? TimeProvider.System;
    }

    public Task<string> GetAccessTokenAsync(
        string providerId,
        string credentialSecretName,
        CancellationToken cancellationToken) =>
        GetAccessTokenCoreAsync(
            providerId,
            credentialSecretName,
            rejectedAccessToken: null,
            cancellationToken);

    public Task<string> RefreshRejectedAccessTokenAsync(
        string providerId,
        string credentialSecretName,
        string rejectedAccessToken,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rejectedAccessToken);
        return GetAccessTokenCoreAsync(
            providerId,
            credentialSecretName,
            rejectedAccessToken,
            cancellationToken);
    }

    public async Task<OAuthAccessTokenScopeObservation> ObserveAccessTokenScopesAsync(
        string providerId, string credentialSecretName, string accessToken,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerId);
        ArgumentException.ThrowIfNullOrWhiteSpace(accessToken);
        ValidateSecretName(credentialSecretName);
        HostOAuthInteractiveCapability.RequireProviderAccess(cancellationToken);
        var refreshLock = refreshLocks.GetOrAdd(credentialSecretName, _ => new SemaphoreSlim(1, 1));
        await refreshLock.WaitAsync(cancellationToken);
        try
        {
            var currentToken = await secretStore.ReadAsync(credentialSecretName, cancellationToken);
            var metadata = await ReadMetadataAsync(credentialSecretName, cancellationToken);
            if (metadata is null) return OAuthAccessTokenScopeObservation.Unknown;
            ValidateMetadata(providerId, credentialSecretName, metadata);
            if (!string.Equals(currentToken, accessToken, StringComparison.Ordinal) ||
                !string.Equals(metadata.TokenType, "Bearer", StringComparison.OrdinalIgnoreCase) ||
                metadata.ExpiresAt <= timeProvider.GetUtcNow() ||
                metadata.ReportedScopeAccessTokenSha256 is not { Length: 64 } binding ||
                !ValidReportedScopes(metadata.GrantedScopes) ||
                !string.Equals(binding, AccessTokenScopeBinding(accessToken), StringComparison.Ordinal))
                return OAuthAccessTokenScopeObservation.Unknown;
            return new(true, Array.AsReadOnly(metadata.GrantedScopes.ToArray()));
        }
        finally { refreshLock.Release(); }
    }

    private async Task<string> GetAccessTokenCoreAsync(
        string providerId,
        string credentialSecretName,
        string? rejectedAccessToken,
        CancellationToken cancellationToken)
    {
        ValidateSecretName(credentialSecretName);
        HostOAuthInteractiveCapability.RequireProviderAccess(cancellationToken);
        var refreshLock = refreshLocks.GetOrAdd(credentialSecretName, _ => new SemaphoreSlim(1, 1));
        await refreshLock.WaitAsync(cancellationToken);
        try
        {
            var accessToken = await secretStore.ReadAsync(credentialSecretName, cancellationToken);
            var metadata = await ReadMetadataAsync(credentialSecretName, cancellationToken);
            if (metadata is null)
            {
                if (rejectedAccessToken is not null)
                {
                    throw Reconnect(
                        providerId,
                        "The provider rejected this legacy sign-in session and Tapal cannot refresh it. Sign in again.");
                }

                return !string.IsNullOrWhiteSpace(accessToken)
                    ? accessToken
                    : throw Reconnect(providerId, "Tapal no longer has a usable sign-in session for this account.");
            }

            ValidateMetadata(providerId, credentialSecretName, metadata);
            var currentTokenIsFresh = !string.IsNullOrWhiteSpace(accessToken) &&
                                      metadata.ExpiresAt > timeProvider.GetUtcNow().Add(RefreshSkew);
            if (currentTokenIsFresh &&
                (rejectedAccessToken is null ||
                 !string.Equals(accessToken, rejectedAccessToken, StringComparison.Ordinal)))
            {
                return accessToken!;
            }

            return await RefreshAsync(metadata, credentialSecretName, cancellationToken);
        }
        finally
        {
            refreshLock.Release();
        }
    }

    public Task<OAuthCredentialRevocationResult> RevokeAsync(
        string providerId,
        string credentialSecretName,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerId);
        ValidateSecretName(credentialSecretName);
        cancellationToken.ThrowIfCancellationRequested();
        // A name and provider ID do not prove which configured account owns this
        // grant. Remote revocation can invalidate a shared grant, and deleting
        // the three local entries can destroy a credential another account uses.
        // An exact account-generation, cross-process retirement protocol must
        // replace this command before either effect is allowed.
        var remoteSupported = registrationSource.TryGetRegistration(providerId, out var registration) &&
            registration.RevocationEndpoint is not null;
        return Task.FromResult(new OAuthCredentialRevocationResult(
            false,
            remoteSupported,
            false,
            "Tapal could not verify exclusive ownership of this sign-in session. Provider access and saved credentials were retained for account-removal recovery."));
    }

    public Task DeleteLocalCredentialAsync(string credentialSecretName, CancellationToken cancellationToken)
    {
        ValidateSecretName(credentialSecretName);
        cancellationToken.ThrowIfCancellationRequested();
        // This public name-only command has no account selection or durable
        // retirement witness. Do not delete a potentially shared credential;
        // a future custody-bound command must replace this surface.
        throw new NotSupportedException(
            "Local OAuth credential deletion requires verified shared credential custody.");
    }

    internal async Task<OAuthTokenEndpointResponse> ExchangeAndStoreCredentialAsync(
        OAuthProviderRegistration registration,
        string credentialSecretName,
        IReadOnlyList<string> requestedScopes,
        Func<CancellationToken, Task<OAuthTokenEndpointResponse>> exchangeToken,
        CancellationToken cancellationToken)
    {
        ValidateSecretName(credentialSecretName);
        ArgumentNullException.ThrowIfNull(exchangeToken);
        var refreshLock = refreshLocks.GetOrAdd(credentialSecretName, _ => new SemaphoreSlim(1, 1));
        await refreshLock.WaitAsync(cancellationToken);
        try
        {
            // An exchange can return identical token bytes with a narrower
            // report. Retire old provenance durably before entering it, under
            // this same owner; an uncertain first write never starts exchange.
            var previousMetadata = await ReadMetadataAsync(
                credentialSecretName, cancellationToken, allowInvalidMetadata: true);
            await InvalidateReportedScopeAsync(credentialSecretName, previousMetadata, cancellationToken);
            var token = await exchangeToken(cancellationToken);
            ValidateTokenResponse(registration, token, requireRefreshToken: registration.RequiresRefreshToken);
            var refreshSecretName = RefreshSecretName(credentialSecretName);
            var grantedScopes = ParseScopes(token.Scope, requestedScopes);
            var metadata = new OAuthTokenMetadata(
                OAuthTokenMetadata.CurrentFormatVersion,
                registration.ProviderId,
                token.TokenType ?? "Bearer",
                ExpiresAt(token.ExpiresIn),
                grantedScopes,
                refreshSecretName,
                registration.ProviderId == "microsoft-graph"
                    ? requestedScopes.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray()
                    : null)
            {
                ReportedScopeAccessTokenSha256 = ReportedScopeBinding(token)
            };

            // A failed multi-entry write can have stored any prefix of this tuple.
            // The name may also be selected by another configured account; an
            // unconditional rollback delete could destroy its live credential.
            // Retain uncertain entries for custody review and preserve the first
            // write failure rather than attempting an unproven compensating delete.
            await secretStore.SaveAsync(credentialSecretName, token.AccessToken!, cancellationToken);
            await secretStore.SaveAsync(refreshSecretName, token.RefreshToken!, cancellationToken);
            await secretStore.SaveAsync(
                MetadataSecretName(credentialSecretName),
                OAuthJsonSerializer.Serialize(metadata),
                cancellationToken);
            return token;
        }
        finally
        {
            refreshLock.Release();
        }
    }

    private async Task<string> RefreshAsync(
        OAuthTokenMetadata metadata,
        string credentialSecretName,
        CancellationToken cancellationToken)
    {
        if (!registrationSource.TryGetRegistration(metadata.ProviderId, out var registration))
        {
            throw new OAuthConfigurationException(
                $"Secure sign-in is not configured for {metadata.ProviderId} in the current build.");
        }

        var refreshToken = await secretStore.ReadAsync(metadata.RefreshTokenSecretName, cancellationToken);
        if (string.IsNullOrWhiteSpace(refreshToken))
        {
            throw Reconnect(metadata.ProviderId, "The saved sign-in session cannot be refreshed. Sign in again.");
        }

        // A Microsoft access-token response can list fewer scopes than the
        // original authorization request. Keep the original request separate
        // from the reported access-token grants so a later refresh still asks
        // for its previously requested OIDC openid/UserInfo capability.
        var refreshScopes = metadata.RefreshRequestScopes ?? metadata.GrantedScopes;
        if (refreshScopes.Count == 0 ||
            refreshScopes.Any(scope => !registration.AllowedScopes.Contains(scope)))
            throw Reconnect(metadata.ProviderId,
                "The saved sign-in permissions cannot be refreshed safely. Sign in again.");

        if (!OAuthProtocolCustodyPolicy.TryValidateTokenEndpointUri(registration.TokenEndpoint, out var endpointRefusal))
        {
            throw new OAuthConfigurationException(
                $"Token endpoint for provider '{registration.ProviderId}' was rejected: {endpointRefusal}.");
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, registration.TokenEndpoint)
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["client_id"] = registration.ClientId,
                ["grant_type"] = "refresh_token",
                ["refresh_token"] = refreshToken,
                ["scope"] = string.Join(' ', refreshScopes)
            })
        };
        // Never let a failed replacement tuple reuse an earlier scope report,
        // even if this exchange returns the same access-token string.
        await InvalidateReportedScopeAsync(credentialSecretName, metadata, cancellationToken);
        using var response = await httpClient.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken);
        if (response.StatusCode == System.Net.HttpStatusCode.TooManyRequests ||
            (int)response.StatusCode >= 500 ||
            !OAuthProtocolCustodyPolicy.IsNonRedirectingResponse(response, out _))
        {
            throw TokenFailure(registration, response.StatusCode);
        }

        var token = await ReadTokenResponseAsync(response, cancellationToken);
        if (!response.IsSuccessStatusCode || !string.IsNullOrWhiteSpace(token.Error))
        {
            throw TokenFailure(registration, token, response.StatusCode);
        }

        ValidateTokenResponse(registration, token, requireRefreshToken: false);
        var nextRefreshToken = string.IsNullOrWhiteSpace(token.RefreshToken)
            ? refreshToken
            : token.RefreshToken;
        var nextScopes = ParseScopes(token.Scope, metadata.GrantedScopes);
        var nextMetadata = metadata with
        {
            TokenType = token.TokenType ?? metadata.TokenType,
            ExpiresAt = ExpiresAt(token.ExpiresIn),
            GrantedScopes = nextScopes,
            // An omitted response scope keeps legacy refresh behavior but is
            // not positive reported-scope evidence for the replacement token.
            ReportedScopeAccessTokenSha256 = ReportedScopeBinding(token)
        };

        await secretStore.SaveAsync(credentialSecretName, token.AccessToken!, cancellationToken);
        await secretStore.SaveAsync(metadata.RefreshTokenSecretName, nextRefreshToken, cancellationToken);
        await secretStore.SaveAsync(
            MetadataSecretName(credentialSecretName),
            OAuthJsonSerializer.Serialize(nextMetadata),
            cancellationToken);
        return token.AccessToken!;
    }

    private async Task InvalidateReportedScopeAsync(string credentialSecretName,
        OAuthTokenMetadata? metadata, CancellationToken cancellationToken)
    {
        if (metadata?.ReportedScopeAccessTokenSha256 is null) return;
        // Preserve the ordinary credential tuple. Only its optional report
        // provenance is cleared; no rollback deletion or replacement grant.
        await secretStore.SaveAsync(MetadataSecretName(credentialSecretName),
            OAuthJsonSerializer.Serialize(metadata with { ReportedScopeAccessTokenSha256 = null }),
            cancellationToken);
    }

    private async Task<OAuthTokenMetadata?> ReadMetadataAsync(
        string credentialSecretName,
        CancellationToken cancellationToken,
        bool allowInvalidMetadata = false)
    {
        var serialized = await secretStore.ReadAsync(MetadataSecretName(credentialSecretName), cancellationToken);
        if (string.IsNullOrWhiteSpace(serialized))
        {
            return null;
        }

        try
        {
            return OAuthJsonSerializer.DeserializeMetadata(serialized) ??
                   throw new JsonException("OAuth token metadata was empty.");
        }
        catch (JsonException) when (allowInvalidMetadata)
        {
            // Same-name sign-in can repair malformed legacy metadata; it never
            // supplied valid report provenance. Storage failures still escape.
            return null;
        }
        catch (JsonException exception)
        {
            throw new OAuthReconnectRequiredException(
                "unknown",
                "The saved sign-in session is damaged. Sign in again.",
                exception);
        }
    }

    private static void ValidateMetadata(string providerId, string credentialSecretName, OAuthTokenMetadata metadata)
    {
        if (metadata.FormatVersion != OAuthTokenMetadata.CurrentFormatVersion ||
            !string.Equals(metadata.ProviderId, providerId, StringComparison.OrdinalIgnoreCase) ||
            metadata.GrantedScopes is null || metadata.GrantedScopes.Count == 0 ||
            metadata.RefreshRequestScopes is { Count: 0 } ||
            !string.Equals(metadata.RefreshTokenSecretName,
                RefreshSecretName(credentialSecretName), StringComparison.Ordinal))
        {
            throw Reconnect(providerId, "The saved sign-in session is not valid for this provider. Sign in again.");
        }
    }

    private static void ValidateTokenResponse(
        OAuthProviderRegistration registration,
        OAuthTokenEndpointResponse token,
        bool requireRefreshToken)
    {
        if (string.IsNullOrWhiteSpace(token.AccessToken) ||
            token.ExpiresIn is null or <= 0 ||
            (!string.IsNullOrWhiteSpace(token.TokenType) &&
             !string.Equals(token.TokenType, "Bearer", StringComparison.OrdinalIgnoreCase)))
        {
            throw Reconnect(registration.ProviderId, $"{registration.DisplayName} returned an incomplete sign-in session. Sign in again.");
        }

        if (requireRefreshToken && string.IsNullOrWhiteSpace(token.RefreshToken))
        {
            throw Reconnect(registration.ProviderId, $"{registration.DisplayName} did not grant offline access. Sign in again and approve the requested access.");
        }
    }

    internal static async Task<OAuthTokenEndpointResponse> ReadTokenResponseAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        var declaredLength = response.Content.Headers.ContentLength;
        if (declaredLength > MaxTokenResponseBytes)
        {
            throw new InvalidOperationException("The secure sign-in response was unexpectedly large.");
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var limited = new MemoryStream();
        var buffer = new byte[4096];
        while (limited.Length <= MaxTokenResponseBytes)
        {
            var read = await stream.ReadAsync(buffer, cancellationToken);
            if (read == 0)
            {
                break;
            }

            limited.Write(buffer, 0, read);
        }

        if (limited.Length > MaxTokenResponseBytes)
        {
            throw new InvalidOperationException("The secure sign-in response was unexpectedly large.");
        }

        limited.Position = 0;
        try
        {
            return await OAuthJsonSerializer.DeserializeTokenResponseAsync(limited, cancellationToken) ??
                   new OAuthTokenEndpointResponse(null, null, null, null, null, null, "invalid_response", null);
        }
        catch (JsonException exception)
        {
            throw new InvalidOperationException("The secure sign-in response was invalid.", exception);
        }
    }

    internal static Exception TokenFailure(
        OAuthProviderRegistration registration,
        OAuthTokenEndpointResponse token,
        System.Net.HttpStatusCode statusCode)
    {
        if (statusCode == System.Net.HttpStatusCode.TooManyRequests || (int)statusCode >= 500)
        {
            return TokenFailure(registration, statusCode);
        }

        if (string.Equals(token.Error, "invalid_client", StringComparison.Ordinal))
        {
            return new OAuthConfigurationException(
                $"{registration.DisplayName} rejected this Tapal build's sign-in configuration.");
        }

        if (token.Error is "invalid_grant" or "interaction_required" or "login_required" or "access_denied")
        {
            var message = token.Error == "access_denied"
                ? $"{registration.DisplayName} sign-in was cancelled or denied."
                : $"The {registration.DisplayName} sign-in session expired or was revoked. Sign in again.";
            return Reconnect(registration.ProviderId, message);
        }

        return new OAuthTokenEndpointFailureException(
            registration.ProviderId,
            statusCode,
            $"{registration.DisplayName} could not complete sign-in right now (HTTP {(int)statusCode}). Try again.");
    }

    internal static OAuthTokenEndpointFailureException TokenFailure(
        OAuthProviderRegistration registration,
        System.Net.HttpStatusCode statusCode) =>
        new(
            registration.ProviderId,
            statusCode,
            $"{registration.DisplayName} sign-in is temporarily unavailable (HTTP {(int)statusCode}). Try again.");

    internal static string MetadataSecretName(string credentialSecretName) =>
        $"{credentialSecretName}.metadata";

    internal static string RefreshSecretName(string credentialSecretName) =>
        $"{credentialSecretName}.refresh";

    private DateTimeOffset ExpiresAt(long? expiresInSeconds)
    {
        var boundedSeconds = Math.Clamp(expiresInSeconds ?? 3600, 60, 86_400);
        return timeProvider.GetUtcNow().AddSeconds(boundedSeconds);
    }

    private static readonly UTF8Encoding ScopeBindingUtf8 = new(false, true);

    private static string? AccessTokenScopeBinding(string accessToken)
    {
        if (accessToken.Length > MaxTokenResponseBytes) return null;
        byte[]? bytes = null;
        try
        {
            bytes = ScopeBindingUtf8.GetBytes(accessToken);
            return Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        }
        catch (EncoderFallbackException) { return null; }
        finally
        {
            if (bytes is not null) CryptographicOperations.ZeroMemory(bytes);
        }
    }

    private static string? ReportedScopeBinding(OAuthTokenEndpointResponse token)
    {
        var raw = token.Scope;
        if (raw is null || raw.Length is 0 or > MaxTokenResponseBytes ||
            raw[0] == ' ' || raw[^1] == ' ' || raw.Contains("  ", StringComparison.Ordinal) ||
            raw.Any(character => character != ' ' && !ScopeCharacter(character)) ||
            !ValidReportedScopes(ParseScopes(raw, Array.Empty<string>()))) return null;
        return AccessTokenScopeBinding(token.AccessToken!);
    }

    private static bool ValidReportedScopes(IReadOnlyList<string> scopes) =>
        scopes.Count is > 0 and <= 512 && scopes.All(scope =>
            scope is { Length: > 0 and <= 2048 } && scope.All(ScopeCharacter));

    private static bool ScopeCharacter(char value) =>
        value == '!' || value is >= '#' and <= '[' or >= ']' and <= '~';

    private static IReadOnlyList<string> ParseScopes(
        string? scope,
        IReadOnlyList<string> fallback)
    {
        var values = string.IsNullOrWhiteSpace(scope)
            ? fallback
            : scope.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return values.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
    }

    private static void ValidateSecretName(string credentialSecretName)
    {
        if (string.IsNullOrWhiteSpace(credentialSecretName) ||
            credentialSecretName.Length > 512 ||
            credentialSecretName.Any(char.IsControl))
        {
            throw new ArgumentException("Credential secret name is invalid.", nameof(credentialSecretName));
        }
    }

    private static OAuthReconnectRequiredException Reconnect(string providerId, string message) =>
        new(providerId, message);
}
