// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Globalization;
using System.Text.Json;

namespace Tapal.Data.Store.Sqlite;

// Scalar evidence only. This parser issues no read, key, file, namespace or SQL
// capability; the genuine Root/Census collector binds its actual copied family.
internal static class HistoricalRecoveryEvidenceParser
{
    internal readonly record struct Evidence(int Format, int ItemCount, DateTimeOffset PreservedAt)
    {
        internal string? DatabaseFileName { get; init; }
    }
    internal static Evidence Parse(ReadOnlySpan<byte> exactWire, string actualEpisodeName)
    {
        // Both actual writers use UTF8. A genuine old File.WriteAllTextAsync BOM
        // is accepted independently of the newer explicit no-preamble writer.
        if (exactWire.StartsWith<byte>([0xef, 0xbb, 0xbf])) exactWire = exactWire[3..];
        var reader = new Utf8JsonReader(exactWire, isFinalBlock: true, state: default);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) throw Invalid();
        var seen = 0; var count = -1; var format = 0; DateTimeOffset preserved = default;
        string? actualFileName = null;
        Span<char> timestamp = stackalloc char[64];
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType != JsonTokenType.PropertyName) throw Invalid();
            var bit = reader.ValueTextEquals("recoveryId"u8) ? 1
                : reader.ValueTextEquals("preservedAt"u8) ? 2
                : reader.ValueTextEquals("itemCount"u8) ? 4
                : reader.ValueTextEquals("purpose"u8) ? 8
                : reader.ValueTextEquals("formatVersion"u8) ? 16
                : reader.ValueTextEquals("databaseDirectory"u8) ? 32
                : reader.ValueTextEquals("databaseFileName"u8) ? 64 : 0;
            if (bit == 0 || (seen & bit) != 0 || !reader.Read()) throw Invalid();
            seen |= bit;
            switch (bit)
            {
                case 1:
                    if (reader.TokenType != JsonTokenType.String || !reader.ValueTextEquals(actualEpisodeName.AsSpan())) throw Invalid();
                    break;
                case 2:
                    if (reader.TokenType != JsonTokenType.String) throw Invalid();
                    // Worst possible decoded UTF16 units <= raw UTF8 bytes. The
                    // writer's O-form is fixed length; refuse before CopyString.
                    if (reader.ValueSpan.Length > timestamp.Length) throw Invalid();
                    var written = reader.CopyString(timestamp);
                    if (!DateTimeOffset.TryParseExact(timestamp[..written], "O", CultureInfo.InvariantCulture,
                        DateTimeStyles.None, out preserved) || preserved.Offset != TimeSpan.Zero) throw Invalid();
                    break;
                case 4:
                    if (reader.TokenType != JsonTokenType.Number || !reader.TryGetInt32(out count) || count is < 0 or > 4) throw Invalid();
                    break;
                case 8:
                    if (reader.TokenType != JsonTokenType.String || !reader.ValueTextEquals("Tapal local mailbox recovery evidence"u8)) throw Invalid();
                    break;
                case 16:
                    if (reader.TokenType != JsonTokenType.Number || !reader.TryGetInt32(out format) || format != 2) throw Invalid();
                    break;
                case 32:
                    if (reader.TokenType != JsonTokenType.String || !reader.ValueTextEquals("database"u8)) throw Invalid();
                    break;
                case 64:
                    if (reader.TokenType != JsonTokenType.String) throw Invalid();
                    // Root preholds decoded metadata/name overlap before this
                    // original JSON reader's one scalar string factory. Only a
                    // matching genuine census name can bind the resulting value.
                    if (reader.ValueSpan.Length > 6 * 32766) throw Invalid();
                    actualFileName = reader.GetString() ?? throw Invalid();
                    RequireDatabaseFileName(actualFileName);
                    break;
            }
        }
        if (reader.TokenType != JsonTokenType.EndObject || reader.Read() || reader.BytesConsumed != exactWire.Length) throw Invalid();
        if (seen == 15 && format == 0) format = 1; // Genuine committed four-field flat family.
        else if (seen != 127 || format != 2) throw Invalid(); // No hybrids/unknown future layouts.
        RequireActualEpisodeName(actualEpisodeName, preserved);
        return new(format, count, preserved) { DatabaseFileName = format == 2 ? actualFileName : null };
    }
    internal static void RequireDatabaseFileName(string actual)
    {
        if (actual.Length is < 1 or > 32766 || actual is "." or ".." ||
            actual.IndexOfAny(['/', '\0']) >= 0) throw Invalid();
        for (var i = 0; i < actual.Length; ++i)
        {
            if (char.IsLowSurrogate(actual[i])) throw Invalid();
            if (char.IsHighSurrogate(actual[i]) && (++i >= actual.Length || !char.IsLowSurrogate(actual[i]))) throw Invalid();
        }
    }
    internal static void RequireActualEpisodeName(string actual, DateTimeOffset? preserved = null)
    {
        const string prefix = "local-mailbox-";
        const int dateLength = 14;
        if (actual.Length != prefix.Length + dateLength + 1 + 32 || !actual.StartsWith(prefix, StringComparison.Ordinal) ||
            actual[prefix.Length + dateLength] != '-') throw Invalid();
        var date = actual.AsSpan(prefix.Length, dateLength);
        for (var i = 0; i < date.Length; ++i) if (date[i] is < '0' or > '9') throw Invalid();
        var key = actual.AsSpan(prefix.Length + dateLength + 1);
        for (var i = 0; i < key.Length; ++i) if (key[i] is not (>= '0' and <= '9' or >= 'a' and <= 'f')) throw Invalid();
        if (!DateTime.TryParseExact(date, "yyyyMMddHHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)) throw Invalid();
        if (preserved is { } actualTime)
        {
            Span<char> stamp = stackalloc char[dateLength];
            if (!actualTime.TryFormat(stamp, out var count, "yyyyMMddHHmmss", CultureInfo.InvariantCulture) ||
                count != dateLength || !stamp.SequenceEqual(date)) throw Invalid();
        }
    }
    private static InvalidDataException Invalid() => new("The actual recovery metadata layout or configured file-family binding is unsupported or conflicting.");
}
