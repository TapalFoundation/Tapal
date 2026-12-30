using System.Text.Json;

namespace Tapal.App.Services;

/// <summary>
/// Finite, pre-binding JSON admission for the diagnostic private receipt read.
/// This deliberately accepts only the current authenticated document shape.
/// Older or plaintext documents remain recovery holds.
/// </summary>
internal static class ContactMergeRecoveryJsonValidator
{
    internal const int MaximumFileBytes = 32 * 1024 * 1024;
    internal const int MaximumResolutions = 16_384;
    internal const int MaximumReceipts = 4_096;
    private const int MaximumNestedItems = 4_096;
    private const int MaximumTokens = 1_000_000;
    private const int MaximumStringBytes = 64 * 1024;
    private const int MaximumDepth = 32;
    private const int MaximumObjectMembers = 16;

    private enum ObjectShape { Envelope, Document, Resolution, Provenance, Receipt }
    private enum ValueShape
    {
        Integer, String, Ciphertext, NullableString, Strings, NullableStrings,
        Resolutions, Provenances, Receipts
    }

    internal static void ValidateEnvelope(ReadOnlyMemory<byte> json) => Validate(json, ObjectShape.Envelope);

    internal static void ValidatePayload(ReadOnlyMemory<byte> json) => Validate(json, ObjectShape.Document);

    private static void Validate(ReadOnlyMemory<byte> json, ObjectShape shape)
    {
        var reader = new Utf8JsonReader(json.Span, new JsonReaderOptions { MaxDepth = MaximumDepth });
        var tokens = 0;
        if (!Next(ref reader, ref tokens) || reader.TokenType != JsonTokenType.StartObject)
            throw Unsupported();
        ReadObject(ref reader, shape, ref tokens);
        if (Next(ref reader, ref tokens)) throw Unsupported();
    }

    private static void ReadObject(ref Utf8JsonReader reader, ObjectShape shape, ref int tokens)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (Next(ref reader, ref tokens))
        {
            if (reader.TokenType == JsonTokenType.EndObject)
            {
                RequireMembers(shape, names);
                return;
            }
            if (reader.TokenType != JsonTokenType.PropertyName ||
                reader.ValueSpan.Length > MaximumStringBytes ||
                names.Count >= MaximumObjectMembers)
                throw Unsupported();
            var name = reader.GetString() ?? throw Unsupported();
            if (!names.Add(name)) throw Unsupported();
            var memberShape = MemberShape(shape, name);
            if (!Next(ref reader, ref tokens)) throw Unsupported();
            ReadValue(ref reader, memberShape, ref tokens);
            if (shape == ObjectShape.Document && Is(name, "schemaVersion") &&
                reader.TokenType == JsonTokenType.Number && reader.GetInt32() != 3)
                throw Unsupported();
            if (shape == ObjectShape.Envelope && Is(name, "envelopeVersion") &&
                reader.TokenType == JsonTokenType.Number && reader.GetInt32() != 1)
                throw Unsupported();
        }
        throw Unsupported();
    }

    private static ValueShape MemberShape(ObjectShape shape, string name)
    {
        if (shape == ObjectShape.Envelope)
        {
            if (Is(name, "envelopeVersion")) return ValueShape.Integer;
            if (Is(name, "algorithm") || Is(name, "nonce") || Is(name, "tag")) return ValueShape.String;
            if (Is(name, "ciphertext")) return ValueShape.Ciphertext;
        }
        else if (shape == ObjectShape.Document)
        {
            if (Is(name, "schemaVersion")) return ValueShape.Integer;
            if (Is(name, "resolutions")) return ValueShape.Resolutions;
            if (Is(name, "removalReceipts")) return ValueShape.Receipts;
        }
        else if (shape == ObjectShape.Resolution)
        {
            if (Is(name, "resolutionKey") || Is(name, "createdAtUtc") || Is(name, "note"))
                return ValueShape.String;
            if (Is(name, "contactIds") || Is(name, "providerLinkIds") || Is(name, "emailAddresses"))
                return ValueShape.Strings;
            if (Is(name, "sourceAccountIds")) return ValueShape.NullableStrings;
            if (Is(name, "provenanceVersion")) return ValueShape.Integer;
            if (Is(name, "contactProvenance")) return ValueShape.Provenances;
        }
        else if (shape == ObjectShape.Provenance)
        {
            if (Is(name, "contactId")) return ValueShape.String;
            if (Is(name, "sourceAccountId") || Is(name, "providerLinkId"))
                return ValueShape.NullableString;
            if (Is(name, "emailAddresses")) return ValueShape.Strings;
        }
        else if (shape == ObjectShape.Receipt)
        {
            if (Is(name, "accountId") || Is(name, "operationId") ||
                Is(name, "localGeneration") || Is(name, "completedAtUtc"))
                return ValueShape.String;
            if (Is(name, "removedResolutionCount")) return ValueShape.Integer;
        }
        throw Unsupported();
    }

    private static void ReadValue(ref Utf8JsonReader reader, ValueShape shape, ref int tokens)
    {
        switch (shape)
        {
            case ValueShape.Integer:
                if (reader.TokenType != JsonTokenType.Number || !reader.TryGetInt32(out _)) throw Unsupported();
                return;
            case ValueShape.String:
            case ValueShape.Ciphertext:
            case ValueShape.NullableString:
                if (reader.TokenType == JsonTokenType.Null && shape == ValueShape.NullableString) return;
                if (reader.TokenType != JsonTokenType.String ||
                    (shape != ValueShape.Ciphertext && reader.ValueSpan.Length > MaximumStringBytes))
                    throw Unsupported();
                return;
            case ValueShape.NullableStrings:
            case ValueShape.Provenances:
                if (reader.TokenType == JsonTokenType.Null) return;
                break;
        }
        if (reader.TokenType != JsonTokenType.StartArray) throw Unsupported();
        var limit = shape switch
        {
            ValueShape.Resolutions => MaximumResolutions,
            ValueShape.Receipts => MaximumReceipts,
            _ => MaximumNestedItems
        };
        var count = 0;
        while (Next(ref reader, ref tokens))
        {
            if (reader.TokenType == JsonTokenType.EndArray) return;
            if (++count > limit) throw Unsupported();
            if (shape is ValueShape.Strings or ValueShape.NullableStrings)
            {
                if (reader.TokenType != JsonTokenType.String ||
                    reader.ValueSpan.Length > MaximumStringBytes) throw Unsupported();
                continue;
            }
            if (reader.TokenType != JsonTokenType.StartObject) throw Unsupported();
            ReadObject(ref reader, shape switch
            {
                ValueShape.Resolutions => ObjectShape.Resolution,
                ValueShape.Provenances => ObjectShape.Provenance,
                ValueShape.Receipts => ObjectShape.Receipt,
                _ => throw Unsupported()
            }, ref tokens);
        }
        throw Unsupported();
    }

    private static void RequireMembers(ObjectShape shape, HashSet<string> names)
    {
        string[] required = shape switch
        {
            ObjectShape.Envelope => ["envelopeVersion", "algorithm", "nonce", "ciphertext", "tag"],
            ObjectShape.Document => ["schemaVersion", "resolutions", "removalReceipts"],
            ObjectShape.Resolution => ["resolutionKey", "contactIds", "providerLinkIds",
                "emailAddresses", "createdAtUtc", "note"],
            ObjectShape.Provenance => ["contactId", "emailAddresses"],
            ObjectShape.Receipt => ["accountId", "operationId", "localGeneration",
                "removedResolutionCount", "completedAtUtc"],
            _ => throw Unsupported()
        };
        if (required.Any(member => !names.Contains(member))) throw Unsupported();
    }

    private static bool Next(ref Utf8JsonReader reader, ref int tokens)
    {
        if (!reader.Read()) return false;
        if (++tokens > MaximumTokens) throw Unsupported();
        return true;
    }

    private static bool Is(string candidate, string expected) =>
        string.Equals(candidate, expected, StringComparison.OrdinalIgnoreCase);

    private static InvalidDataException Unsupported() =>
        new("The private account-removal receipt document has an unsupported JSON shape and was left unchanged.");
}
