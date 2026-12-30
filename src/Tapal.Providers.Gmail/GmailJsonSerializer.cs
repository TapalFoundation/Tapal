using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Tapal.Providers.Gmail;

internal static class GmailJsonSerializer
{
    public static string Serialize<T>(T value) =>
        JsonSerializer.Serialize(value, TypeInfo<T>());

    public static T? Deserialize<T>(string json) =>
        JsonSerializer.Deserialize(json, TypeInfo<T>());

    private static JsonTypeInfo<T> TypeInfo<T>() =>
        GmailJsonSerializerContext.Default.GetTypeInfo(typeof(T)) as JsonTypeInfo<T> ??
        throw new InvalidOperationException($"No generated Gmail JSON contract exists for '{typeof(T).Name}'.");
}

internal sealed record GmailPimSyncCheckpointState(
    string Provider,
    string Resource,
    string Mode,
    DateTimeOffset StartsAfterUtc,
    DateTimeOffset EndsBeforeUtc,
    int MaxItems,
    int ImportedCount,
    int DeletedCount,
    string? ProviderSyncCursor,
    string? ProviderSyncCursorKind,
    bool IsComplete,
    DateTimeOffset CompletedAtUtc,
    string? AccountIncarnationId = null,
    string? GoogleSubject = null,
    int PageSize = 0,
    int QueryShapeVersion = 0);

[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(GmailDraftRequest))]
[JsonSerializable(typeof(GmailLabelMutation))]
[JsonSerializable(typeof(GmailDeleteOperation))]
[JsonSerializable(typeof(GmailPimSyncCheckpointState))]
internal sealed partial class GmailJsonSerializerContext : JsonSerializerContext;
