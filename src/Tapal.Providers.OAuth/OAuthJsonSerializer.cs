using System.Text.Json;
using System.Text.Json.Serialization;

namespace Tapal.Providers.OAuth;

internal static class OAuthJsonSerializer
{
    public static string Serialize(OAuthTokenMetadata value) =>
        JsonSerializer.Serialize(value, OAuthJsonSerializerContext.Default.OAuthTokenMetadata);

    public static OAuthTokenMetadata? DeserializeMetadata(string json) =>
        JsonSerializer.Deserialize(json, OAuthJsonSerializerContext.Default.OAuthTokenMetadata);

    public static ValueTask<OAuthTokenEndpointResponse?> DeserializeTokenResponseAsync(
        Stream json,
        CancellationToken cancellationToken) =>
        JsonSerializer.DeserializeAsync(
            json,
            OAuthJsonSerializerContext.Default.OAuthTokenEndpointResponse,
            cancellationToken);
}

[JsonSourceGenerationOptions(
    GenerationMode = JsonSourceGenerationMode.Metadata,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(OAuthTokenMetadata))]
[JsonSerializable(typeof(OAuthTokenEndpointResponse))]
internal sealed partial class OAuthJsonSerializerContext : JsonSerializerContext;
