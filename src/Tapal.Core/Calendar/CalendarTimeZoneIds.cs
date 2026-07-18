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
