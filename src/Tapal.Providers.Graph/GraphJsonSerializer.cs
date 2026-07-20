using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Tapal.Providers.Graph;

internal static class GraphJsonSerializer
{
    public static string Serialize<T>(T value) =>
        JsonSerializer.Serialize(value, TypeInfo<T>());

    public static T? Deserialize<T>(string json) =>
        JsonSerializer.Deserialize(json, TypeInfo<T>());

    private static JsonTypeInfo<T> TypeInfo<T>() =>
        GraphJsonSerializerContext.Default.GetTypeInfo(typeof(T)) as JsonTypeInfo<T> ??
        throw new InvalidOperationException($"No generated Microsoft Graph JSON contract exists for '{typeof(T).Name}'.");
}

internal sealed record GraphPimSyncCheckpointState(
    string Provider,
    string Resource,
    string Mode,
    DateTimeOffset StartsAfterUtc,
    DateTimeOffset EndsBeforeUtc,
    int MaxItems,
    int ImportedCount,
    int DeletedCount,
    string? ContactFolderId,
    string? ProviderSyncCursor,
    string? ProviderSyncCursorKind,
    bool IsComplete,
    DateTimeOffset CompletedAtUtc);

[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(GraphDraftRequest))]
[JsonSerializable(typeof(GraphMoveOperation))]
[JsonSerializable(typeof(GraphDeleteOperation))]
[JsonSerializable(typeof(GraphReadOperation))]
[JsonSerializable(typeof(GraphFlagOperation))]
[JsonSerializable(typeof(GraphPimSyncCheckpointState))]
internal sealed partial class GraphJsonSerializerContext : JsonSerializerContext;
