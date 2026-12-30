namespace Tapal.Core.Calendar;

public static class CalendarTimeZoneIds
{
    private static readonly IReadOnlyDictionary<string, string> Aliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["Z"] = "UTC",
        ["UTC"] = "UTC",
        ["Etc/UTC"] = "UTC",
        ["Etc/GMT"] = "UTC",
        ["GMT"] = "UTC",
        ["US/Eastern"] = "America/New_York",
        ["EST5EDT"] = "America/New_York",
        ["Eastern Standard Time"] = "America/New_York",
        ["US/Central"] = "America/Chicago",
        ["CST6CDT"] = "America/Chicago",
        ["Central Standard Time"] = "America/Chicago",
        ["US/Mountain"] = "America/Denver",
        ["MST7MDT"] = "America/Denver",
        ["Mountain Standard Time"] = "America/Denver",
        ["US/Pacific"] = "America/Los_Angeles",
        ["PST8PDT"] = "America/Los_Angeles",
        ["Pacific Standard Time"] = "America/Los_Angeles",
        ["Asia/Calcutta"] = "Asia/Kolkata",
        ["India Standard Time"] = "Asia/Kolkata"
    };

    public static string Normalize(string value)
    {
        var sanitized = Sanitize(value);
        return Aliases.TryGetValue(sanitized, out var canonical)
            ? canonical
            : sanitized;
    }

    public static bool TryFind(string? timeZoneId, out TimeZoneInfo timeZone) =>
        TryFind(timeZoneId, out timeZone, out _);

    // ICS generation must not silently sanitize a source identifier into a
    // different unquoted TZID parameter. General calendar lookup remains unchanged.
    internal static bool TryFindForIcsGeneration(
        string? timeZoneId, out TimeZoneInfo timeZone, out string normalizedId)
    {
        if (!string.IsNullOrWhiteSpace(timeZoneId)) RequireSafeIcsIdentifier(timeZoneId);
        var found = TryFind(timeZoneId, out timeZone, out normalizedId);
        if (found) RequireSafeIcsIdentifier(normalizedId);
        return found;
    }

    private static void RequireSafeIcsIdentifier(string value)
    {
        if (value.Length > CalendarTemporalLimits.MaximumTimeZoneIdCharacters ||
            !string.Equals(value, value.Trim(), StringComparison.Ordinal) ||
            value.Any(character => char.IsControl(character) || char.IsSurrogate(character) ||
                (char.IsWhiteSpace(character) && character != ' ') ||
                character is ':' or ';' or ',' or '"' or '^' or '\\'))
            throw new IcsGenerationException(IcsGenerationFailureReason.UnsupportedTemporalForm,
                "This time-zone identifier cannot be emitted as a verified ICS parameter.");
    }

    public static bool TryFind(string? timeZoneId, out TimeZoneInfo timeZone, out string normalizedId)
    {
        normalizedId = string.IsNullOrWhiteSpace(timeZoneId)
            ? string.Empty
            : Normalize(timeZoneId);
        if (!string.IsNullOrWhiteSpace(normalizedId) &&
            TryFindSystemTimeZone(normalizedId, out timeZone))
        {
            return true;
        }

        timeZone = TimeZoneInfo.Utc;
        return false;
    }

    private static bool TryFindSystemTimeZone(string timeZoneId, out TimeZoneInfo timeZone)
    {
        try
        {
            timeZone = TimeZoneInfo.FindSystemTimeZoneById(timeZoneId);
            return true;
        }
        catch (TimeZoneNotFoundException)
        {
        }
        catch (InvalidTimeZoneException)
        {
        }

        timeZone = TimeZoneInfo.Utc;
        return false;
    }

    private static string Sanitize(string value) =>
        value.Trim()
            .Replace("\r", string.Empty, StringComparison.Ordinal)
            .Replace("\n", string.Empty, StringComparison.Ordinal)
            .Replace(";", string.Empty, StringComparison.Ordinal)
            .Replace(":", string.Empty, StringComparison.Ordinal);
}
