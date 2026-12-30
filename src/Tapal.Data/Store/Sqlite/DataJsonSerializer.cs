using System.Text.Json;
using System.Text.Json.Serialization;

namespace Tapal.Data.Store.Sqlite;

internal static class DataJsonSerializer
{
    public static string SerializeStrings(IEnumerable<string> values) =>
        JsonSerializer.Serialize(values.ToArray(), DataJsonSerializerContext.Default.StringArray);

    public static string[]? DeserializeStrings(string json) =>
        JsonSerializer.Deserialize(json, DataJsonSerializerContext.Default.StringArray);

    public static string SerializeIntegers(IEnumerable<int> values) =>
        JsonSerializer.Serialize(values.ToArray(), DataJsonSerializerContext.Default.Int32Array);

    public static int[]? DeserializeIntegers(string json) =>
        JsonSerializer.Deserialize(json, DataJsonSerializerContext.Default.Int32Array);

    public static string SerializeRecoveryEvidence(LocalStoreRecoveryEvidence document) =>
        JsonSerializer.Serialize(document, LocalStoreRecoveryJsonSerializerContext.Default.LocalStoreRecoveryEvidence);
}

internal sealed record LocalStoreRecoveryEvidence(
    string RecoveryId,
    string PreservedAt,
    int ItemCount,
    string Purpose,
    int FormatVersion,
    string DatabaseDirectory,
    string DatabaseFileName);

[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(int[]))]
internal sealed partial class DataJsonSerializerContext : JsonSerializerContext;

[JsonSourceGenerationOptions(
    GenerationMode = JsonSourceGenerationMode.Metadata,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    WriteIndented = true)]
[JsonSerializable(typeof(LocalStoreRecoveryEvidence))]
internal sealed partial class LocalStoreRecoveryJsonSerializerContext : JsonSerializerContext;
