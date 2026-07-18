using System.Text.Json.Serialization;

namespace Tapal.Providers.OAuth;

public sealed record OAuthTokenMetadata(
    int FormatVersion,
    string ProviderId,
    string TokenType,
    DateTimeOffset ExpiresAt,
    IReadOnlyList<string> GrantedScopes,
    string RefreshTokenSecretName)
{
    public const int CurrentFormatVersion = 1;
}

internal sealed record OAuthTokenEndpointResponse(
    [property: JsonPropertyName("access_token")] string? AccessToken,
    [property: JsonPropertyName("refresh_token")] string? RefreshToken,
    [property: JsonPropertyName("expires_in")] long? ExpiresIn,
    [property: JsonPropertyName("refresh_token_expires_in")] long? RefreshTokenExpiresIn,
    [property: JsonPropertyName("token_type")] string? TokenType,
    [property: JsonPropertyName("scope")] string? Scope,
    [property: JsonPropertyName("error")] string? Error,
    [property: JsonPropertyName("error_description")] string? ErrorDescription);

public sealed class OAuthReconnectRequiredException : InvalidOperationException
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
}

public sealed class OAuthConfigurationException : InvalidOperationException
{
    public OAuthConfigurationException(string message)
        : base(message)
    {
    }
}
