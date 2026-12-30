using System.Text.Json;
using System.Text.Json.Serialization;

namespace Tapal.Data.Store;

/// <summary>
/// In-memory, single-use authority for one normally acknowledged Stop preclaim.
/// An observed Unconfirmed journal row cannot create or restore this object.
/// </summary>
[JsonConverter(typeof(ProviderContentStopEffectCapabilityJsonConverter))]
public sealed class ProviderContentStopEffectCapability
{
    private readonly object issuer;
    private readonly object issuerKey;
    private readonly ProviderContentStopClaimRequest request;
    private int consumed;

    internal ProviderContentStopEffectCapability(
        object issuer, object issuerKey, ProviderContentStopClaimRequest request)
    {
        this.issuer = issuer;
        this.issuerKey = issuerKey;
        this.request = request with
        {
            Ticket = request.Ticket with
            {
                ImapLocation = request.Ticket.ImapLocation is { } location ? location with { } : null
            }
        };
    }

    internal ProviderContentStopClaimRequest ConsumeFor(object expectedIssuer, object expectedIssuerKey)
    {
        if (!ReferenceEquals(issuer, expectedIssuer) ||
            !ReferenceEquals(issuerKey, expectedIssuerKey))
            throw new InvalidOperationException("The Stop preclaim belongs to another store instance.");
        if (Interlocked.Exchange(ref consumed, 1) != 0)
            throw new InvalidOperationException("The Stop preclaim has already been used.");
        return request;
    }
}

public sealed class ProviderContentStopEffectCapabilityJsonConverter
    : JsonConverter<ProviderContentStopEffectCapability>
{
    public override ProviderContentStopEffectCapability Read(
        ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        throw new NotSupportedException("A Stop effect capability cannot be restored from JSON.");

    public override void Write(Utf8JsonWriter writer,
        ProviderContentStopEffectCapability value, JsonSerializerOptions options) =>
        throw new NotSupportedException("A Stop effect capability cannot be serialized.");
}
