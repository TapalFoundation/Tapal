using System.Text.Json;
using Tapal.Core.Domain;

namespace Tapal.Mcp;

internal sealed class McpOrdinaryArgumentLimitException : Exception
{
    internal McpOrdinaryArgumentLimitException() : base("MCP list or message identifier exceeds its finite limit.") { }
}

internal sealed class McpOrdinaryBatchShapeException : Exception
{
    internal McpOrdinaryBatchShapeException() : base("mail_batch requires an operations array of tool/name objects with optional object arguments.") { }
}

/// <summary>
/// Checks ordinary list arguments while JSON values are still borrowed. Draft and
/// calendar mutation payloads keep their stricter dedicated codecs.
/// </summary>
internal static class McpOrdinaryArgumentAdmission
{
    internal const int MaximumMessageIds = 100;
    internal const int MaximumAccountIds = 100;
    internal const int MaximumIdentifierCharacters = 1024;
    private const int MaximumListCharacters = 128 * 1024;
    private const int MaximumRecipientCharacters = 4096;
    private const int MaximumBatchOperations = 25;

    internal static void Validate(string tool, IReadOnlyDictionary<string, JsonElement> arguments)
    {
        if (McpDraftCodec.IsTool(tool) || McpCalendarMutationCodec.IsTool(tool)) return;
        foreach (var (name, value) in arguments)
            ValidateValue(name, value);
        ValidateMessageIdCombination(arguments);
        if (tool == "mail_batch")
        {
            if (!arguments.TryGetValue("operations", out var operations))
                throw new McpOrdinaryBatchShapeException();
            ValidateBatch(operations);
        }
    }

    internal static int ValidateList(string name, JsonElement value)
    {
        var recipients = name is "to" or "cc" or "bcc";
        var maximumItems = recipients ? DraftRequestCapture.MaximumRecipients :
            (name is "accountIds" or "accounts" ? MaximumAccountIds : MaximumMessageIds);
        var maximumEntryCharacters = recipients ? MaximumRecipientCharacters : MaximumIdentifierCharacters;
        var maximumCharacters = recipients
            ? DraftRequestCapture.MaximumRecipients * MaximumRecipientCharacters : MaximumListCharacters;
        if (value.ValueKind == JsonValueKind.Array)
        {
            if (value.GetArrayLength() > maximumItems) throw new McpOrdinaryArgumentLimitException();
            var characters = 0;
            foreach (var item in value.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String) continue;
                var text = item.GetString() ?? string.Empty;
                if (text.Length > maximumEntryCharacters ||
                    characters > maximumCharacters - text.Length)
                    throw new McpOrdinaryArgumentLimitException();
                characters += text.Length;
            }
            return value.GetArrayLength();
        }
        else if (value.ValueKind == JsonValueKind.String)
        {
            var text = value.GetString() ?? string.Empty;
            if (text.Length > maximumCharacters) throw new McpOrdinaryArgumentLimitException();
            var items = 0;
            var segmentLength = 0;
            foreach (var character in text)
            {
                if (character is ',' or ';' or '\r' or '\n')
                {
                    if (segmentLength > 0 && ++items > maximumItems)
                        throw new McpOrdinaryArgumentLimitException();
                    segmentLength = 0;
                }
                else if (++segmentLength > maximumEntryCharacters)
                {
                    throw new McpOrdinaryArgumentLimitException();
                }
            }
            if (segmentLength > 0 && ++items > maximumItems)
                throw new McpOrdinaryArgumentLimitException();
            return items;
        }
        return 0;
    }

    internal static void ValidateIdentifier(JsonElement value)
    {
        if ((value.ValueKind is JsonValueKind.String or JsonValueKind.Number) &&
            value.ToString().Length > MaximumIdentifierCharacters)
            throw new McpOrdinaryArgumentLimitException();
    }

    private static void ValidateValue(string name, JsonElement value)
    {
        if (name is "messageIds" or "ids" or "accountIds" or "accounts" or "to" or "cc" or "bcc")
            ValidateList(name, value);
        else if (name is "messageId" or "id")
            ValidateIdentifier(value);
    }

    private static void ValidateMessageIdCombination(IReadOnlyDictionary<string, JsonElement> arguments)
    {
        if (!arguments.TryGetValue("messageId", out var single) || !HasSingleIdentifier(single))
        {
            if (!arguments.TryGetValue("id", out single) || !HasSingleIdentifier(single)) return;
        }
        if (!arguments.TryGetValue("messageIds", out var list) || !IsList(list))
        {
            if (!arguments.TryGetValue("ids", out list) || !IsList(list)) return;
        }
        if (ValidateList("messageIds", list) >= MaximumMessageIds)
            throw new McpOrdinaryArgumentLimitException();
    }

    private static void ValidateMessageIdCombination(JsonElement arguments)
    {
        if (!arguments.TryGetProperty("messageId", out var single) || !HasSingleIdentifier(single))
        {
            if (!arguments.TryGetProperty("id", out single) || !HasSingleIdentifier(single)) return;
        }
        if (!arguments.TryGetProperty("messageIds", out var list) || !IsList(list))
        {
            if (!arguments.TryGetProperty("ids", out list) || !IsList(list)) return;
        }
        if (ValidateList("messageIds", list) >= MaximumMessageIds)
            throw new McpOrdinaryArgumentLimitException();
    }

    private static bool IsList(JsonElement value) =>
        value.ValueKind is JsonValueKind.Array or JsonValueKind.String;

    private static bool HasSingleIdentifier(JsonElement value) =>
        value.ValueKind switch
        {
            JsonValueKind.String => !string.IsNullOrWhiteSpace(value.GetString()),
            JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => true,
            _ => false
        };

    private static void ValidateBatch(JsonElement operations)
    {
        if (operations.ValueKind != JsonValueKind.Array)
            throw new McpOrdinaryBatchShapeException();
        if (operations.GetArrayLength() > MaximumBatchOperations)
            throw new McpOrdinaryArgumentLimitException();
        foreach (var operation in operations.EnumerateArray())
        {
            if (operation.ValueKind != JsonValueKind.Object)
                throw new McpOrdinaryBatchShapeException();

            // Match BatchAsync precedence: a present tool wins over name, even
            // when name is also present as an ignored extra field.
            string? tool;
            if (operation.TryGetProperty("tool", out var toolValue))
            {
                if (toolValue.ValueKind != JsonValueKind.String)
                    throw new McpOrdinaryBatchShapeException();
                tool = toolValue.GetString() ?? throw new McpOrdinaryBatchShapeException();
            }
            else if (operation.TryGetProperty("name", out var nameValue) &&
                     nameValue.ValueKind == JsonValueKind.String)
            {
                tool = nameValue.GetString() ?? throw new McpOrdinaryBatchShapeException();
            }
            else
            {
                throw new McpOrdinaryBatchShapeException();
            }

            if (!operation.TryGetProperty("arguments", out var nested)) continue;
            if (nested.ValueKind != JsonValueKind.Object)
                throw new McpOrdinaryBatchShapeException();
            if (McpDraftCodec.IsTool(tool) || McpCalendarMutationCodec.IsTool(tool)) continue;
            foreach (var property in nested.EnumerateObject())
                ValidateValue(property.Name, property.Value);
            ValidateMessageIdCombination(nested);
        }
    }
}
