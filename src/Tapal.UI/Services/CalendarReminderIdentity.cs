using System.Collections.Frozen;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Tapal.Core.Calendar;

namespace Tapal.App.Services;

public enum CalendarReminderDeliveryState { New, Delivered, LegacyAmbiguous, DeliveryUncertain }

/// <summary>A schedule receipt identity, separate from stable original occurrence identity.</summary>
public sealed class CalendarReminderIdentity
{
    private const string Prefix = "reminder-v2:";
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    private CalendarReminderIdentity(string key, int minutesBefore, DateTimeOffset reminderAtUtc,
        IReadOnlyList<string> legacyKeys)
    {
        Key = key;
        MinutesBefore = minutesBefore;
        ReminderAtUtc = reminderAtUtc;
        LegacyKeys = legacyKeys;
    }

    public string Key { get; }
    public int MinutesBefore { get; }
    public DateTimeOffset ReminderAtUtc { get; }
    /// <summary>Private lookup evidence only. Never use these strings as new notification identifiers.</summary>
    public IReadOnlyList<string> LegacyKeys { get; }

    public static CalendarReminderIdentity Create(CalendarOccurrence occurrence, int minutesBefore)
    {
        ArgumentNullException.ThrowIfNull(occurrence);
        ArgumentNullException.ThrowIfNull(occurrence.Timing);
        ArgumentNullException.ThrowIfNull(occurrence.SourceEvent);
        if (!IsVersionedHash(occurrence.OccurrenceKey, "occurrence-v1:"))
            throw new ArgumentException("A validated occurrence identity is required.", nameof(occurrence));
        if (minutesBefore is < 0 or > 10080) throw new ArgumentOutOfRangeException(nameof(minutesBefore));
        var reminderAt = occurrence.Timing.StartsAt.ToUniversalTime().AddMinutes(-minutesBefore);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Add("calendar-reminder-v2");
        Add(occurrence.OccurrenceKey);
        Add(minutesBefore.ToString(CultureInfo.InvariantCulture));
        Add(reminderAt.UtcTicks.ToString(CultureInfo.InvariantCulture));
        var key = Prefix + Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();

        var uid = occurrence.SourceEvent.ExternalUid;
        if (uid?.Length > 65536)
            throw new ArgumentException("The legacy reminder source identity is oversized.", nameof(occurrence));
        var source = string.IsNullOrWhiteSpace(uid) ? occurrence.SourceEvent.Id : uid;
        if (source is null || source.Length > 65536 || string.IsNullOrWhiteSpace(source))
            throw new ArgumentException("The legacy reminder source identity is invalid or oversized.", nameof(occurrence));
        // The old interpolation used CurrentCulture for its date, but invariant
        // minutes. Keep that spelling and the invariant alternative; neither is
        // proof of the culture used by every historical installation.
        var current = Legacy(CultureInfo.CurrentCulture);
        var invariant = Legacy(CultureInfo.InvariantCulture);
        var legacy = string.Equals(current, invariant, StringComparison.Ordinal)
            ? Array.AsReadOnly(new[] { current }) : Array.AsReadOnly(new[] { current, invariant });
        return new(key, minutesBefore, reminderAt, legacy);

        string Legacy(CultureInfo culture) => source + "|" +
            occurrence.Timing.StartsAt.UtcDateTime.ToString("yyyyMMddTHHmmssZ", culture) + "|" +
            minutesBefore.ToString(CultureInfo.InvariantCulture);
        void Add(string value)
        {
            var bytes = StrictUtf8.GetBytes(value);
            try
            {
                Span<byte> length = stackalloc byte[4];
                System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(length, bytes.Length);
                hash.AppendData(length);
                hash.AppendData(bytes);
            }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
    }

    public static bool IsV2Key(string? key) => IsVersionedHash(key, Prefix);

    private static bool IsVersionedHash(string? value, string prefix)
    {
        if (value is null || value.Length != prefix.Length + 64 || !value.StartsWith(prefix, StringComparison.Ordinal)) return false;
        foreach (var character in value.AsSpan(prefix.Length))
            if (character is not (>= '0' and <= '9' or >= 'a' and <= 'f')) return false;
        return true;
    }
}

/// <summary>
/// Immutable evidence from the bounded retained ledger. New means no supported
/// retained match; it is not proof of lifetime non-delivery or exactly-once delivery.
/// </summary>
public sealed class CalendarReminderDeliveryHistory
{
    private readonly FrozenSet<string> keys;
    private readonly FrozenSet<string> uncertainKeys;

    internal CalendarReminderDeliveryHistory(IEnumerable<string> keys, IEnumerable<string>? uncertainKeys = null)
    {
        this.keys = keys.ToFrozenSet(StringComparer.Ordinal);
        this.uncertainKeys = (uncertainKeys ?? []).ToFrozenSet(StringComparer.Ordinal);
        HasUnresolvedLegacyHistory = this.keys.Any(key => !CalendarReminderIdentity.IsV2Key(key) && !RecognizableLegacy(key));
    }

    public bool HasUnresolvedLegacyHistory { get; }
    public IReadOnlySet<string> DeliveredKeys => keys;
    public IReadOnlySet<string> UncertainKeys => uncertainKeys;

    public CalendarReminderDeliveryState GetState(CalendarReminderIdentity identity)
    {
        ArgumentNullException.ThrowIfNull(identity);
        if (keys.Contains(identity.Key)) return CalendarReminderDeliveryState.Delivered;
        if (uncertainKeys.Contains(identity.Key)) return CalendarReminderDeliveryState.DeliveryUncertain;
        if (HasUnresolvedLegacyHistory || identity.LegacyKeys.Any(keys.Contains)) return CalendarReminderDeliveryState.LegacyAmbiguous;
        return CalendarReminderDeliveryState.New;
    }

    private static bool RecognizableLegacy(string key)
    {
        // Source IDs may themselves contain '|'; only the last two separators
        // delimit the old timestamp and offset. Do not interpret source identity.
        var last = key.LastIndexOf('|');
        if (last <= 0) return false;
        var previous = key.LastIndexOf('|', last - 1);
        if (previous <= 0 || previous > 65536 || last - previous - 1 != 16) return false;
        if (key.AsSpan(0, previous).Trim().IsEmpty) return false;
        var timestamp = key.AsSpan(previous + 1, 16);
        for (var index = 0; index < timestamp.Length; index++)
        {
            if (index == 8 ? timestamp[index] != 'T' : index == 15 ? timestamp[index] != 'Z' : timestamp[index] is < '0' or > '9')
                return false;
        }
        if (!DateTime.TryParseExact(timestamp, "yyyyMMddTHHmmssZ", CultureInfo.InvariantCulture, DateTimeStyles.None, out _) &&
            !DateTime.TryParseExact(timestamp, "yyyyMMddTHHmmssZ", CultureInfo.CurrentCulture, DateTimeStyles.None, out _)) return false;
        var lead = key.AsSpan(last + 1);
        if (lead.Length is < 1 or > 5 || lead.Length > 1 && lead[0] == '0') return false;
        foreach (var character in lead) if (character is < '0' or > '9') return false;
        return int.TryParse(lead, NumberStyles.None, CultureInfo.InvariantCulture, out var minutes) && minutes is >= 0 and <= 10080;
    }
}
