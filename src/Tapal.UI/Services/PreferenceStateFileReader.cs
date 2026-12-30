using System.Text.Json;

namespace Tapal.App.Services;

internal static class PreferenceStateFileReader
{
    internal readonly record struct RequiredField(string Name, JsonValueKind Kind, int SinceVersion);

    private const string UnavailableMessage =
        "Local preference state is unavailable. Existing data was retained until storage is repaired.";

    public static async Task<string?> ReadExistingTextAsync(
        string path,
        CancellationToken cancellationToken)
    {
        try
        {
            // Use the same conservative absence, alias, link and accessibility
            // policy as other owner-only state without exposing its
            // notification-specific diagnostic to preference callers.
            return await NotificationStateFileReader.ReadExistingTextAsync(path, cancellationToken);
        }
        catch (InvalidDataException)
        {
            throw new InvalidDataException(UnavailableMessage);
        }
    }

    // Positional-record deserialization supplies false/null for omitted fields.
    // Validate the versioned on-disk shape first so a damaged notification
    // policy cannot acquire enabled default categories on load or be silently
    // replaced by an ordinary settings save.
    public static int ValidateDocument(
        string text,
        int currentVersion,
        IReadOnlyList<RequiredField> fields)
    {
        using var documentOwner = ProfileDocumentPhysicalScope<JsonDocument>.Acquire(() => JsonDocument.Parse(text));
        var document = documentOwner.Actual;
        try
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                throw new JsonException("Preference state must be an object.");

            var properties = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
            foreach (var property in document.RootElement.EnumerateObject())
                if (!properties.TryAdd(property.Name, property.Value))
                    throw new JsonException("Preference state contains duplicate properties.");

            if (!properties.TryGetValue("schemaVersion", out var schema) ||
                schema.ValueKind != JsonValueKind.Number ||
                !schema.TryGetInt32(out var version) ||
                version < 1 || version > currentVersion)
                throw new JsonException("Preference state has an unsupported schema.");

            foreach (var field in fields)
            {
                if (field.SinceVersion > version) continue;
                if (!properties.TryGetValue(field.Name, out var value) ||
                    (field.Kind == JsonValueKind.True
                        ? value.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
                        : value.ValueKind != field.Kind))
                    throw new JsonException("Preference state has an incomplete field.");
            }

            return version;
        }
        catch (Exception documentBodyFailure)
        {
            documentOwner.RecordBodyFailure(documentBodyFailure);
            throw;
        }
    }
}
