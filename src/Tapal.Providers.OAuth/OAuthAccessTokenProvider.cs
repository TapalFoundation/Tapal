using System.Collections.Concurrent;
using System.Text.Json;
using Tapal.Core.Contracts;
using Tapal.Platform;

namespace Tapal.Providers.OAuth;

public sealed class OAuthAccessTokenProvider : IOAuthAccessTokenProvider, IOAuthCredentialRevocationService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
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

    private async Task<string> GetAccessTokenCoreAsync(
        string providerId,
        string credentialSecretName,
        string? rejectedAccessToken,
        CancellationToken cancellationToken)
    {
        ValidateSecretName(credentialSecretName);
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

            ValidateMetadata(providerId, metadata);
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

    public async Task<OAuthCredentialRevocationResult> RevokeAsync(
        string providerId,
        string credentialSecretName,
        CancellationToken cancellationToken)
    {
        ValidateSecretName(credentialSecretName);
        var metadata = await ReadMetadataAsync(credentialSecretName, cancellationToken);
        var refreshSecretName = metadata?.RefreshTokenSecretName ?? RefreshSecretName(credentialSecretName);
        var refreshToken = await secretStore.ReadAsync(refreshSecretName, cancellationToken);
        var accessToken = await secretStore.ReadAsync(credentialSecretName, cancellationToken);

        if (!registrationSource.TryGetRegistration(providerId, out var registration))
        {
            return new OAuthCredentialRevocationResult(
                false,
                false,
                false,
                "Secure sign-in is not configured for this provider in the current build.");
        }

        if (registration.RevocationEndpoint is not null &&
            !string.IsNullOrWhiteSpace(refreshToken ?? accessToken))
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, registration.RevocationEndpoint)
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["token"] = refreshToken ?? accessToken!
                })
            };
            using var response = await httpClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return new OAuthCredentialRevocationResult(
                    false,
                    true,
                    false,
                    $"{registration.DisplayName} did not confirm sign-in revocation. Tapal kept the local session so you can retry safely.");
            }
        }

        await DeleteCredentialAsync(credentialSecretName, refreshSecretName, cancellationToken);
        var remoteSupported = registration.RevocationEndpoint is not null;
        return new OAuthCredentialRevocationResult(
            true,
            remoteSupported,
            remoteSupported,
            remoteSupported
                ? $"{registration.DisplayName} access was revoked and removed from this Mac."
                : $"Tapal removed the local {registration.DisplayName} session. Provider-wide session revocation is not available from this connection path.");
    }

    internal async Task StoreCredentialAsync(
        OAuthProviderRegistration registration,
        string credentialSecretName,
        OAuthTokenEndpointResponse token,
        IReadOnlyList<string> requestedScopes,
        CancellationToken cancellationToken)
    {
        ValidateTokenResponse(registration, token, requireRefreshToken: registration.RequiresRefreshToken);
        var refreshSecretName = RefreshSecretName(credentialSecretName);
        var grantedScopes = ParseScopes(token.Scope, requestedScopes);
        var metadata = new OAuthTokenMetadata(
            OAuthTokenMetadata.CurrentFormatVersion,
            registration.ProviderId,
            token.TokenType ?? "Bearer",
            ExpiresAt(token.ExpiresIn),
            grantedScopes,
            refreshSecretName);

        await secretStore.SaveAsync(credentialSecretName, token.AccessToken!, cancellationToken);
        try
        {
            await secretStore.SaveAsync(refreshSecretName, token.RefreshToken!, cancellationToken);
            await secretStore.SaveAsync(
                MetadataSecretName(credentialSecretName),
                JsonSerializer.Serialize(metadata, JsonOptions),
                cancellationToken);
        }
        catch
        {
            await DeleteCredentialAsync(credentialSecretName, refreshSecretName, CancellationToken.None);
            throw;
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

        using var request = new HttpRequestMessage(HttpMethod.Post, registration.TokenEndpoint)
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["client_id"] = registration.ClientId,
                ["grant_type"] = "refresh_token",
                ["refresh_token"] = refreshToken,
                ["scope"] = string.Join(' ', metadata.GrantedScopes)
            })
        };
        using var response = await httpClient.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken);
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
            GrantedScopes = nextScopes
        };

        await secretStore.SaveAsync(credentialSecretName, token.AccessToken!, cancellationToken);
        await secretStore.SaveAsync(metadata.RefreshTokenSecretName, nextRefreshToken, cancellationToken);
        await secretStore.SaveAsync(
            MetadataSecretName(credentialSecretName),
            JsonSerializer.Serialize(nextMetadata, JsonOptions),
            cancellationToken);
        return token.AccessToken!;
    }

    private async Task<OAuthTokenMetadata?> ReadMetadataAsync(
        string credentialSecretName,
        CancellationToken cancellationToken)
    {
        var serialized = await secretStore.ReadAsync(MetadataSecretName(credentialSecretName), cancellationToken);
        if (string.IsNullOrWhiteSpace(serialized))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<OAuthTokenMetadata>(serialized, JsonOptions) ??
                   throw new JsonException("OAuth token metadata was empty.");
        }
        catch (JsonException exception)
        {
            throw new OAuthReconnectRequiredException(
                "unknown",
                "The saved sign-in session is damaged. Sign in again.",
                exception);
        }
    }

    private async Task DeleteCredentialAsync(
        string credentialSecretName,
        string refreshSecretName,
        CancellationToken cancellationToken)
    {
        await secretStore.DeleteAsync(credentialSecretName, cancellationToken);
        await secretStore.DeleteAsync(refreshSecretName, cancellationToken);
        await secretStore.DeleteAsync(MetadataSecretName(credentialSecretName), cancellationToken);
    }

    private static void ValidateMetadata(string providerId, OAuthTokenMetadata metadata)
    {
        if (metadata.FormatVersion != OAuthTokenMetadata.CurrentFormatVersion ||
            !string.Equals(metadata.ProviderId, providerId, StringComparison.OrdinalIgnoreCase) ||
            metadata.GrantedScopes.Count == 0 ||
            string.IsNullOrWhiteSpace(metadata.RefreshTokenSecretName))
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
        return await JsonSerializer.DeserializeAsync<OAuthTokenEndpointResponse>(limited, JsonOptions, cancellationToken) ??
               new OAuthTokenEndpointResponse(null, null, null, null, null, null, "invalid_response", null);
    }

    internal static Exception TokenFailure(
        OAuthProviderRegistration registration,
        OAuthTokenEndpointResponse token,
        System.Net.HttpStatusCode statusCode)
    {
        if (string.Equals(token.Error, "invalid_client", StringComparison.Ordinal))
        {
            return new OAuthConfigurationException(
                $"{registration.DisplayName} rejected this Tapal build's sign-in configuration.");
        }

        var message = token.Error switch
        {
            "invalid_grant" or "interaction_required" or "login_required" =>
                $"The {registration.DisplayName} sign-in session expired or was revoked. Sign in again.",
            "access_denied" => $"{registration.DisplayName} sign-in was cancelled or denied.",
            _ => $"{registration.DisplayName} could not refresh sign-in right now (HTTP {(int)statusCode}). Try again."
        };
        return Reconnect(registration.ProviderId, message);
    }

    internal static string MetadataSecretName(string credentialSecretName) =>
        $"{credentialSecretName}.metadata";

    internal static string RefreshSecretName(string credentialSecretName) =>
        $"{credentialSecretName}.refresh";

    private DateTimeOffset ExpiresAt(long? expiresInSeconds)
    {
        var boundedSeconds = Math.Clamp(expiresInSeconds ?? 3600, 60, 86_400);
        return timeProvider.GetUtcNow().AddSeconds(boundedSeconds);
    }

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
