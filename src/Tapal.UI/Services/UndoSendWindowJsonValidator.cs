using System.Text.Json;

namespace Tapal.App.Services;

// Strict pre-binding shape for this new encrypted-only preference. A plaintext
// document has no migration path and cannot be activated by a settings read.
internal static class UndoSendWindowJsonValidator
{
    internal static void ValidateEnvelope(ReadOnlyMemory<byte> json) => Validate(json, envelope: true);
    internal static void ValidatePayload(ReadOnlyMemory<byte> json) => Validate(json, envelope: false);

    private static void Validate(ReadOnlyMemory<byte> json, bool envelope)
    {
        try
        {
            using var documentOwner = ProfileDocumentPhysicalScope<JsonDocument>.Acquire(() => JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 4 }));
            var document = documentOwner.Actual;
            try
            {
                if (document.RootElement.ValueKind != JsonValueKind.Object) throw Unsupported();
                var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var property in document.RootElement.EnumerateObject())
                {
                    if (!names.Add(property.Name)) throw Unsupported();
                    var name = property.Name.ToLowerInvariant();
                    var value = property.Value;
                    if (envelope)
                    {
                        switch (name)
                        {
                            case "envelopeversion":
                                if (value.ValueKind != JsonValueKind.Number ||
                                    !value.TryGetInt32(out var version) || version != 1) throw Unsupported();
                                break;
                            case "algorithm":
                                if (value.ValueKind != JsonValueKind.String ||
                                    value.GetString() != "AES-256-GCM") throw Unsupported();
                                break;
                            case "nonce":
                            case "ciphertext":
                            case "tag":
                                if (value.ValueKind != JsonValueKind.String ||
                                    string.IsNullOrEmpty(value.GetString())) throw Unsupported();
                                break;
                            default: throw Unsupported();
                        }
                    }
                    else
                    {
                        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var number))
                            throw Unsupported();
                        switch (name)
                        {
                            case "schemaversion" when number == UndoSendWindowPreferenceService.CurrentSchemaVersion: break;
                            case "seconds" when UndoSendWindowPreferenceService.IsAllowed(number): break;
                            default: throw Unsupported();
                        }
                    }
                }
                if (envelope)
                {
                    if (names.Count != 5 || !Has(names, "envelopeVersion") || !Has(names, "algorithm") ||
                        !Has(names, "nonce") || !Has(names, "ciphertext") || !Has(names, "tag")) throw Unsupported();
                }
                else if (names.Count != 2 || !Has(names, "schemaVersion") || !Has(names, "seconds"))
                    throw Unsupported();
            }
            catch (Exception bodyFailure)
            {
                var knownBody = bodyFailure is JsonException malformed
                    ? new InvalidDataException("The Undo Send setting has malformed JSON and was left unchanged.", malformed)
                    : bodyFailure;
                documentOwner.RecordBodyFailure(knownBody);
                throw;
            }
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("The Undo Send setting has malformed JSON and was left unchanged.", exception);
        }
    }

    private static bool Has(HashSet<string> names, string name) => names.Contains(name);
    private static InvalidDataException Unsupported() =>
        new("The Undo Send setting has an unsupported shape and was left unchanged.");
}
