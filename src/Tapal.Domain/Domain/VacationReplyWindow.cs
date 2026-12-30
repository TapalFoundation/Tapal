// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Globalization;
namespace Tapal.Core.Domain;

/// <summary>A mail-reply window value, not a schedule, permission or delivery receipt.</summary>
public readonly record struct VacationReplyWindow(DateTimeOffset StartsAt, DateTimeOffset EndsAt)
{
    private static readonly string[] OffsetFormats =
    ["yyyy-MM-dd'T'HH:mmzzz", "yyyy-MM-dd'T'HH:mm:sszzz", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFzzz"];

    // Moved from the original Gmail policy without changing accepted legacy text.
    public static bool TryReadExplicitOffset(string? raw, out DateTimeOffset value)
    {
        value = default;
        if (raw is null || raw.Length > 40) return false;
        var text = raw.Trim();
        if (text.EndsWith('Z')) text = text[..^1] + "+00:00";
        return DateTimeOffset.TryParseExact(text, OffsetFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out value);
    }

    public static bool TryCaptureUtc(string? start, string? end, DateTimeOffset now, out VacationReplyWindow window)
    {
        window = default;
        if (start is null || end is null || !start.Trim().EndsWith('Z') || !end.Trim().EndsWith('Z') ||
            !TryReadExplicitOffset(start, out var from) || !TryReadExplicitOffset(end, out var through) ||
            from.Offset != TimeSpan.Zero || through.Offset != TimeSpan.Zero || from >= through || through <= now)
            return false;
        window = new(from, through); return true;
    }
}
