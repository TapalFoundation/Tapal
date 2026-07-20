using System.Collections;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Tapal.Mcp;

internal static class McpJson
{
    public static JsonObject Object(params (string Name, object? Value)[] properties)
    {
        var result = new JsonObject();
        foreach (var (name, value) in properties)
        {
            result[name] = Node(value);
        }

        return result;
    }

    public static JsonArray Array(IEnumerable values)
    {
        var result = new JsonArray();
        foreach (var value in values)
        {
            result.Add(Node(value));
        }

        return result;
    }

    public static JsonNode? Node(object? value) =>
        value switch
        {
            null => null,
            JsonNode node => node.DeepClone(),
            JsonElement element => JsonNode.Parse(element.GetRawText()),
            string text => JsonValue.Create(text),
            bool boolean => JsonValue.Create(boolean),
            byte number => JsonValue.Create(number),
            short number => JsonValue.Create(number),
            int number => JsonValue.Create(number),
            long number => JsonValue.Create(number),
            float number => JsonValue.Create(number),
            double number => JsonValue.Create(number),
            decimal number => JsonValue.Create(number),
            DateTimeOffset instant => JsonValue.Create(instant),
            DateTime instant => JsonValue.Create(instant),
            Guid guid => JsonValue.Create(guid),
            Uri uri => JsonValue.Create(uri.ToString()),
            Enum enumeration => JsonValue.Create(Convert.ToString(enumeration, CultureInfo.InvariantCulture)),
            IEnumerable values => Array(values),
            _ => throw new InvalidOperationException(
                $"MCP JSON value '{value.GetType().Name}' requires an explicit JSON projection.")
        };

    public static JsonElement Element(JsonNode value)
    {
        using var document = JsonDocument.Parse(value.ToJsonString());
        return document.RootElement.Clone();
    }
}
