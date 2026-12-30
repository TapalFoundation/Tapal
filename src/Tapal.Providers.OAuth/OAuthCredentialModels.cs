using System.Net;
using System.Text.Json.Serialization;
using Tapal.Core.Contracts;

namespace Tapal.Providers.OAuth;

public sealed record OAuthTokenMetadata(
    int FormatVersion,
    string ProviderId,
    string TokenType,
    DateTimeOffset ExpiresAt,
    IReadOnlyList<string> GrantedScopes,
    string RefreshTokenSecretName,
    IReadOnlyList<string>? RefreshRequestScopes = null)
{
    public const int CurrentFormatVersion = 1;

    // Additive evidence only. Old metadata and omitted scope responses have
    // no binding, so requested/fallback scopes cannot become positive evidence.
    // The fingerprint stays in the same secret metadata value, never the UI.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ReportedScopeAccessTokenSha256 { get; init; }
}

internal sealed record OAuthTokenEndpointResponse(
    [property: JsonPropertyName("access_token")] string? AccessToken,
    [property: JsonPropertyName("refresh_token")] string? RefreshToken,
    [property: JsonPropertyName("expires_in")] long? ExpiresIn,
    [property: JsonPropertyName("refresh_token_expires_in")] long? RefreshTokenExpiresIn,
    [property: JsonPropertyName("token_type")] string? TokenType,
    [property: JsonPropertyName("scope")] string? Scope,
    [property: JsonPropertyName("error")] string? Error,
    [property: JsonPropertyName("error_description")] string? ErrorDescription,
    [property: JsonPropertyName("id_token")] string? IdToken = null);

public sealed class OAuthReconnectRequiredException : InvalidOperationException, IOAuthFailure
{
    public OAuthReconnectRequiredException(string providerId, string message)
        : base(message)
    {
        ProviderId = providerId;
    }

    public OAuthReconnectRequiredException(string providerId, string message, Exception innerException)
        : base(message, innerException)
    {
        ProviderId = providerId;
    }

    public string ProviderId { get; }

    OAuthFailureKind IOAuthFailure.Kind => OAuthFailureKind.ReconnectRequired;
}

public sealed class OAuthConfigurationException : InvalidOperationException
{
    public OAuthConfigurationException(string message)
        : base(message)
    {
    }
}

public sealed class OAuthTokenEndpointFailureException : InvalidOperationException, IOAuthFailure
{
    public OAuthTokenEndpointFailureException(string providerId, HttpStatusCode statusCode, string message)
        : base(message)
    {
        ProviderId = providerId;
        StatusCode = statusCode;
    }

    public string ProviderId { get; }

    public HttpStatusCode StatusCode { get; }

    OAuthFailureKind IOAuthFailure.Kind => StatusCode == HttpStatusCode.TooManyRequests
        ? OAuthFailureKind.RateLimited
        : OAuthFailureKind.TokenEndpointRejected;
}
