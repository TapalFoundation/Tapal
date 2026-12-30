using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Tapal.Core.Calendar;

internal static class CalendarOccurrenceIdentity
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    // The normalized slot is in the master's scale; child SourceScope is not compared as authority.
    internal static string Create(string? accountId, string masterId, bool series,
        CalendarTemporalValue slot, IReadOnlyList<CalendarTimeZoneDefinition> definitions)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Add("occurrence-v1"); Add(accountId is null ? "local" : "account"); Add(accountId ?? "");
        Add(masterId); Add(series ? "series" : "single");
        Add(((int)slot.Kind).ToString(CultureInfo.InvariantCulture));
        Add(slot.Value.Ticks.ToString(CultureInfo.InvariantCulture)); Add(slot.TimeZoneId ?? "");
        var definition = slot.Kind == CalendarTemporalKind.Zoned
            ? definitions.SingleOrDefault(x => string.Equals(x.TimeZoneId, slot.TimeZoneId, StringComparison.Ordinal)) : null;
        Add(definition is null ? "system-or-civil" : "source");
        if (definition is not null)
        {
            Add(definition.SourceScope);
            Add(definition.ComponentText);
        }
        return "occurrence-v1:" + Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();

        void Add(string value)
        {
            var bytes = StrictUtf8.GetBytes(value);
            try
            {
                Span<byte> length = stackalloc byte[4];
                System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(length, bytes.Length);
                hash.AppendData(length); hash.AppendData(bytes);
            }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
    }
}
