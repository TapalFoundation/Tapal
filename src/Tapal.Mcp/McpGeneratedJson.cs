using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Tapal.Ai;
using Tapal.Core.Intelligence;

namespace Tapal.Mcp;

internal static class McpGeneratedJson
{
    public static JsonNode ToNode<T>(T value)
    {
        var typeInfo = McpJsonSerializerContext.Default.GetTypeInfo(typeof(T)) as JsonTypeInfo<T> ??
            throw new InvalidOperationException($"No generated MCP JSON contract exists for '{typeof(T).Name}'.");
        return JsonSerializer.SerializeToNode(value, typeInfo) ??
            throw new InvalidOperationException($"MCP JSON projection for '{typeof(T).Name}' was empty.");
    }
}

[JsonSourceGenerationOptions(
    GenerationMode = JsonSourceGenerationMode.Metadata,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(MailCategorizationResult))]
[JsonSerializable(typeof(BulkCleanupPreview))]
[JsonSerializable(typeof(AiMailboxOverview))]
[JsonSerializable(typeof(AiConnectorDescriptor))]
[JsonSerializable(typeof(AiAccountDigest))]
[JsonSerializable(typeof(AiThreadSummary))]
[JsonSerializable(typeof(AiFollowUpSuggestion[]))]
[JsonSerializable(typeof(AiUnsubscribeSuggestion[]))]
[JsonSerializable(typeof(AiMeetingExtraction[]))]
[JsonSerializable(typeof(AiEmbeddingIndexSummary))]
[JsonSerializable(typeof(AiWorkflowResult))]
[JsonSerializable(typeof(AvaCapabilitiesSnapshot))]
[JsonSerializable(typeof(AvaProviderCapabilityDescriptor))]
internal sealed partial class McpJsonSerializerContext : JsonSerializerContext;
