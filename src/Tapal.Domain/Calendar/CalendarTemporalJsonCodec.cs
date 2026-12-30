// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Tapal.Core.Calendar;

/// <summary>Strict, bounded, canonical persistence codec. Null is handled by callers as legacy unknown.</summary>
public static class CalendarTemporalJsonCodec
{
    public const int MaximumBytes = 32 * 1024 * 1024;
    private const int MaximumNodes = 150_000;

    public static string Serialize(CalendarTemporalMetadata metadata, CancellationToken cancellationToken)
    {
        var snapshot = metadata.ValidateAndSnapshot(cancellationToken);
        var json = JsonSerializer.Serialize(snapshot, CalendarTemporalJsonContext.Default.CalendarTemporalMetadata);
        cancellationToken.ThrowIfCancellationRequested();
        if (Encoding.UTF8.GetByteCount(json) > MaximumBytes)
            throw new InvalidDataException("Calendar temporal metadata exceeds its serialized byte limit.");
        return json;
    }

    public static CalendarTemporalMetadata Deserialize(string json, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (json.Length > MaximumBytes || Encoding.UTF8.GetByteCount(json) > MaximumBytes)
            throw new InvalidDataException("Calendar temporal metadata exceeds its serialized byte limit.");
        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 16 });
            var nodes = 0;
            Inspect(document.RootElement);
            Require(document.RootElement, "version", "start", "end", "recurrenceId", "endForm", "duration",
                "timeZones", "recurrenceDates", "exclusionDates");
            CheckValue(document.RootElement.GetProperty("start"), nullable: false);
            CheckValue(document.RootElement.GetProperty("end"), nullable: true);
            CheckValue(document.RootElement.GetProperty("recurrenceId"), nullable: true);
            var duration = document.RootElement.GetProperty("duration");
            if (duration.ValueKind != JsonValueKind.Null) Require(duration, "nominalDays", "elapsedSeconds");
            foreach (var zone in document.RootElement.GetProperty("timeZones").EnumerateArray())
                Require(zone, "sourceScope", "timeZoneId", "componentText");
            foreach (var name in new[] { "recurrenceDates", "exclusionDates" })
                foreach (var value in document.RootElement.GetProperty(name).EnumerateArray()) CheckValue(value, nullable: false);
            var metadata = JsonSerializer.Deserialize(json, CalendarTemporalJsonContext.Default.CalendarTemporalMetadata)
                ?? throw new InvalidDataException("Calendar temporal metadata is null.");
            cancellationToken.ThrowIfCancellationRequested();
            return metadata.ValidateAndSnapshot(cancellationToken);

            void Inspect(JsonElement value)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (++nodes > MaximumNodes) throw new InvalidDataException("Calendar temporal metadata exceeds its node limit.");
                if (value.ValueKind == JsonValueKind.Object)
                {
                    var names = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var property in value.EnumerateObject())
                    {
                        if (!names.Add(property.Name)) throw new InvalidDataException("Calendar temporal metadata contains duplicate properties.");
                        Inspect(property.Value);
                    }
                }
                else if (value.ValueKind == JsonValueKind.Array)
                    foreach (var item in value.EnumerateArray()) Inspect(item);
            }
        }
        catch (Exception error) when (error is JsonException or ArgumentException or InvalidOperationException or FormatException or OverflowException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new InvalidDataException("Calendar temporal metadata is invalid or unsupported.", error);
        }
    }

    private static void CheckValue(JsonElement value, bool nullable)
    {
        if (nullable && value.ValueKind == JsonValueKind.Null) return;
        Require(value, "kind", "value", "timeZoneId");
    }

    private static void Require(JsonElement value, params string[] names)
    {
        if (value.ValueKind != JsonValueKind.Object || names.Any(name => !value.TryGetProperty(name, out _)))
            throw new InvalidDataException("Calendar temporal metadata lacks required properties.");
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(CalendarTemporalMetadata))]
internal sealed partial class CalendarTemporalJsonContext : JsonSerializerContext;
