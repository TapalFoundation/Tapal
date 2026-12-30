using System.Text.Json;
using Tapal.Core.Domain;

namespace Tapal.App.Services;

public sealed partial class AccountConfigurationStore
{
    // Pure same-payload validation; this helper never opens a source or grants
    // access. The actual ingress reserves its owned copying destinations through
    // the supplied budget callback before names, converter copies or DTO arrays.
    internal static AccountConfigurationPayload CapturePhotoValidatedPayload(
        JsonElement actualFullRoot, ProfileTransferDocumentProjection retainedSourceProjection,
        long actualObservedSourceFileBytes, Action<long, int> reserveActualOwnedDestinations)
    {
        ArgumentNullException.ThrowIfNull(retainedSourceProjection);
        ArgumentNullException.ThrowIfNull(reserveActualOwnedDestinations);
        if (actualObservedSourceFileBytes <= 0 || actualObservedSourceFileBytes > MaximumAccountConfigurationFileBytes ||
            actualFullRoot.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array))
            throw new InvalidDataException("The photo account context has no bounded supported full payload.");
        // Allocation-free shape observation precedes any converter/Name calls.
        // The genuine caller supplies the physical same-read length; a caller
        // number never substitutes for that source owner's identity.
        long nodes = 0, members = 0;
        CountPhotoPayloadShape(actualFullRoot, 0, ref nodes, ref members);
        if (actualFullRoot.ValueKind == JsonValueKind.Array && actualFullRoot.GetArrayLength() > MaximumConfiguredAccounts)
            throw new InvalidDataException("The photo account array exceeds its existing limit.");
        // Source normalization, converter ParseValue/GetRawText, typed UTF8
        // parsing, extension clones and modeled UTF16 strings are included.
        // Reference destinations include exact member-name arrays plus the
        // bounded account/receipt arrays and existing validation collections.
        var ownedPayloadBytes = checked(10 * actualObservedSourceFileBytes);
        var retainedReferences = checked((int)(16 * nodes + members +
            16L * (MaximumConfiguredAccounts + MaximumTerminalReceipts) + 32));
        reserveActualOwnedDestinations(ownedPayloadBytes, retainedReferences);
        RequireUniquePhotoPayloadMembers(actualFullRoot);
        if (actualFullRoot.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in actualFullRoot.EnumerateObject())
            {
                if (string.Equals(property.Name, "accounts", StringComparison.OrdinalIgnoreCase))
                {
                    if (property.Value.ValueKind != JsonValueKind.Array || property.Value.GetArrayLength() > MaximumConfiguredAccounts)
                        throw new InvalidDataException("The photo account array exceeds its existing limit.");
                }
                else if (string.Equals(property.Name, "terminalRemovalReceipts", StringComparison.OrdinalIgnoreCase))
                {
                    if (property.Value.ValueKind != JsonValueKind.Array || property.Value.GetArrayLength() > MaximumTerminalReceipts)
                        throw new InvalidDataException("The photo terminal receipt array exceeds its existing limit.");
                }
            }
        }
        return retainedSourceProjection.RunCapture(() =>
        {
            var actual = JsonSerializer.Deserialize(actualFullRoot,
                AppJsonSerializer.TypeInfo<AccountConfigurationPayload>(ConfigurationJsonOptions)) ??
                throw new InvalidDataException("The photo account context payload is missing.");
            if (!ConfigurationPayloadIsValid(actual))
                throw new InvalidDataException("The photo account context payload is invalid.");
            return actual;
        });
    }
    private static void CountPhotoPayloadShape(JsonElement element, int depth, ref long nodes, ref long members)
    {
        if (depth > ProfileTransferDocumentArchiveCodec.MaximumDepth || ++nodes > ProfileTransferDocumentArchiveCodec.MaximumTokens)
            throw new InvalidDataException("The photo account context exceeds the existing document shape limit.");
        if (element.ValueKind == JsonValueKind.Object)
            foreach (var property in element.EnumerateObject())
            { members = checked(members + 1); CountPhotoPayloadShape(property.Value, depth + 1, ref nodes, ref members); }
        else if (element.ValueKind == JsonValueKind.Array)
            foreach (var item in element.EnumerateArray()) CountPhotoPayloadShape(item, depth + 1, ref nodes, ref members);
    }
    private static void RequireUniquePhotoPayloadMembers(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var count = 0; foreach (var ignored in element.EnumerateObject()) count++;
            var names = new string[count];
            var index = 0; foreach (var property in element.EnumerateObject()) names[index++] = property.Name;
            // The serializer's case-insensitive recognized-field behavior is
            // preserved. Ambiguous duplicates refuse before its last-wins parse.
            Array.Sort(names, StringComparer.OrdinalIgnoreCase);
            for (index = 1; index < names.Length; index++)
                if (StringComparer.OrdinalIgnoreCase.Equals(names[index - 1], names[index]))
                    throw new InvalidDataException("Duplicate photo account context members are unsupported and left unchanged.");
            Array.Clear(names);
            foreach (var property in element.EnumerateObject()) RequireUniquePhotoPayloadMembers(property.Value);
        }
        else if (element.ValueKind == JsonValueKind.Array)
            foreach (var item in element.EnumerateArray()) RequireUniquePhotoPayloadMembers(item);
    }
}
