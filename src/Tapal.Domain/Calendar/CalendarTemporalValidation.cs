using System.Text;

namespace Tapal.Core.Calendar;

internal static class CalendarTemporalValidation
{
    internal static CalendarTemporalMetadata Snapshot(CalendarTemporalMetadata metadata, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        token.ThrowIfCancellationRequested();
        if (metadata.Version != CalendarTemporalLimits.CurrentVersion)
            throw new ArgumentException("Unsupported calendar temporal metadata version.", nameof(metadata));
        ValidateValue(metadata.Start, token);
        if (!Enum.IsDefined(metadata.EndForm)) throw new ArgumentException("Unknown calendar end form.", nameof(metadata));
        switch (metadata.EndForm)
        {
            case CalendarTemporalEndForm.ExplicitEnd:
                if (metadata.End is null || metadata.Duration is not null)
                    throw new ArgumentException("An explicit end requires only an end value.", nameof(metadata));
                ValidateValue(metadata.End, token);
                if (metadata.Start.Kind is CalendarTemporalKind.Zoned or CalendarTemporalKind.Utc
                    ? metadata.End.Kind is not (CalendarTemporalKind.Zoned or CalendarTemporalKind.Utc)
                    : metadata.End.Kind != metadata.Start.Kind)
                    throw new ArgumentException("Calendar start/end value kinds are incompatible.", nameof(metadata));
                if (metadata.Start.Kind == metadata.End.Kind &&
                    (metadata.Start.Kind is CalendarTemporalKind.Utc or CalendarTemporalKind.Floating or CalendarTemporalKind.Date) &&
                    metadata.End.Value <= metadata.Start.Value)
                    throw new ArgumentException("An explicit end must follow the start.", nameof(metadata));
                break;
            case CalendarTemporalEndForm.ExplicitDuration:
                if (metadata.End is not null || metadata.Duration is null)
                    throw new ArgumentException("A duration end requires only its nominal/elapsed duration.", nameof(metadata));
                if (metadata.Duration.NominalDays < 0 || metadata.Duration.ElapsedSeconds < 0 ||
                    metadata.Duration.ElapsedSeconds > CalendarTemporalLimits.MaximumElapsedSeconds)
                    throw new ArgumentException("Calendar duration is outside supported bounds.", nameof(metadata));
                if (metadata.Start.Kind == CalendarTemporalKind.Date &&
                    (metadata.Duration.NominalDays <= 0 || metadata.Duration.ElapsedSeconds != 0))
                    throw new ArgumentException("A date event duration must contain positive whole days only.", nameof(metadata));
                break;
            case CalendarTemporalEndForm.DerivedDefault:
                if (metadata.End is not null || metadata.Duration is not null)
                    throw new ArgumentException("A default end has no explicit end or duration.", nameof(metadata));
                break;
        }
        if (metadata.RecurrenceId is not null) ValidateRecurrenceValue(metadata.Start, metadata.RecurrenceId, token);
        var zones = SnapshotZones(metadata.TimeZones, token);
        var dates = SnapshotValues(metadata.Start, metadata.RecurrenceDates, token);
        var exclusions = SnapshotValues(metadata.Start, metadata.ExclusionDates, token);
        var identifierCharacters = 0;
        ChargeIdentifier(metadata.Start);
        if (metadata.End is not null) ChargeIdentifier(metadata.End);
        if (metadata.RecurrenceId is not null) ChargeIdentifier(metadata.RecurrenceId);
        foreach (var value in dates) ChargeIdentifier(value);
        foreach (var value in exclusions) ChargeIdentifier(value);
        token.ThrowIfCancellationRequested();
        return metadata with
        {
            TimeZones = Array.AsReadOnly(zones),
            RecurrenceDates = Array.AsReadOnly(dates),
            ExclusionDates = Array.AsReadOnly(exclusions)
        };

        void ChargeIdentifier(CalendarTemporalValue value)
        {
            token.ThrowIfCancellationRequested();
            var length = value.TimeZoneId?.Length ?? 0;
            if (length > CalendarTemporalLimits.MaximumAggregateValueTimeZoneIdCharacters - identifierCharacters)
                throw new ArgumentException("Calendar temporal-value timezone identifier budget exceeded.", nameof(metadata));
            identifierCharacters += length;
        }
    }

    internal static void ValidateValue(CalendarTemporalValue value, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(value);
        token.ThrowIfCancellationRequested();
        if (!Enum.IsDefined(value.Kind)) throw new ArgumentException("Unknown calendar temporal value kind.", nameof(value));
        if (value.Kind == CalendarTemporalKind.Utc)
        {
            if (value.Value.Kind != DateTimeKind.Utc || value.TimeZoneId is not null)
                throw new ArgumentException("UTC values require UTC DateTime kind and no timezone identifier.", nameof(value));
        }
        else
        {
            if (value.Value.Kind != DateTimeKind.Unspecified)
                throw new ArgumentException("Civil calendar values require an unspecified DateTime kind.", nameof(value));
            if (value.Kind == CalendarTemporalKind.Zoned)
                ValidateIdentifier(value.TimeZoneId, token);
            else if (value.TimeZoneId is not null)
                throw new ArgumentException("Floating and date values cannot have a timezone identifier.", nameof(value));
            if (value.Kind == CalendarTemporalKind.Date && value.Value.TimeOfDay != TimeSpan.Zero)
                throw new ArgumentException("Date-only calendar values cannot contain a time.", nameof(value));
        }
    }

    internal static CalendarTimeZoneDefinition[] SnapshotZones(IReadOnlyList<CalendarTimeZoneDefinition> zones, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(zones);
        var count = zones.Count;
        if (count is < 0 or > CalendarTemporalLimits.MaximumTimeZones)
            throw new ArgumentException("Calendar timezone definition limit exceeded.", nameof(zones));
        var result = new CalendarTimeZoneDefinition[count];
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var characters = 0;
        for (var index = 0; index < count; index++)
        {
            token.ThrowIfCancellationRequested();
            var zone = zones[index];
            ArgumentNullException.ThrowIfNull(zone);
            ValidateIdentifier(zone.TimeZoneId, token);
            if (!ids.Add(zone.TimeZoneId)) throw new ArgumentException("Repeated scoped timezone identifier.", nameof(zones));
            if (zone.SourceScope is null || zone.SourceScope.Length != CalendarTemporalLimits.SourceScopeCharacters ||
                zone.SourceScope.Any(c => !(c is >= '0' and <= '9' or >= 'a' and <= 'f')))
                throw new ArgumentException("Timezone scope must be an opaque lowercase SHA-256 identifier.", nameof(zones));
            ArgumentNullException.ThrowIfNull(zone.ComponentText);
            if (zone.ComponentText.Length == 0 || zone.ComponentText.Length > CalendarTemporalLimits.MaximumTimeZoneCharacters ||
                zone.ComponentText.Length > CalendarTemporalLimits.MaximumAggregateTimeZoneCharacters - characters)
                throw new ArgumentException("Calendar timezone text limit exceeded.", nameof(zones));
            characters += zone.ComponentText.Length;
            ValidateZoneFraming(zone.ComponentText, zone.TimeZoneId, token);
            result[index] = zone;
        }
        token.ThrowIfCancellationRequested();
        return result;
    }

    private static CalendarTemporalValue[] SnapshotValues(CalendarTemporalValue start,
        IReadOnlyList<CalendarTemporalValue> values, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(values);
        var count = values.Count;
        if (count is < 0 or > CalendarTemporalLimits.MaximumRecurrenceValues)
            throw new ArgumentException("Calendar recurrence value limit exceeded.", nameof(values));
        var result = new CalendarTemporalValue[count];
        for (var index = 0; index < count; index++)
        {
            token.ThrowIfCancellationRequested();
            var value = values[index];
            ValidateRecurrenceValue(start, value, token);
            result[index] = value;
        }
        return result;
    }

    private static void ValidateRecurrenceValue(CalendarTemporalValue start, CalendarTemporalValue value, CancellationToken token)
    {
        ValidateValue(value, token);
        if ((start.Kind == CalendarTemporalKind.Date) != (value.Kind == CalendarTemporalKind.Date))
            throw new ArgumentException("Recurrence values must use the start's date versus date-time type.", nameof(value));
    }

    private static void ValidateIdentifier(string? value, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > CalendarTemporalLimits.MaximumTimeZoneIdCharacters ||
            !string.Equals(value, value.Trim(), StringComparison.Ordinal))
            throw new ArgumentException("Calendar timezone identifier is missing or exceeds its bounds.", nameof(value));
        ValidateScalars(value, allowLineBreaks: false, token);
    }

    private static void ValidateScalars(string value, bool allowLineBreaks, CancellationToken token)
    {
        for (var index = 0; index < value.Length; index++)
        {
            if ((index & 255) == 0) token.ThrowIfCancellationRequested();
            var c = value[index];
            if ((char.IsControl(c) && !(allowLineBreaks && c is '\r' or '\n' or '\t')) ||
                char.IsLowSurrogate(c) || (char.IsHighSurrogate(c) &&
                    (++index == value.Length || !char.IsLowSurrogate(value[index]))))
                throw new ArgumentException("Calendar temporal text contains unsupported characters.", nameof(value));
        }
    }

    // Structural admission only, not a custom timezone interpretation engine.
    // It prevents public/persisted descriptors from injecting sibling calendar events.
    private static void ValidateZoneFraming(string text, string expectedId, CancellationToken token)
    {
        ValidateScalars(text, allowLineBreaks: true, token);
        var logical = new StringBuilder();
        var depth = 0;
        var completed = false;
        var idSeen = false;
        string? childName = null;
        var index = 0;
        var lines = 0;
        var haveLine = false;
        while (index < text.Length)
        {
            token.ThrowIfCancellationRequested();
            if (++lines > CalendarTemporalLimits.MaximumTimeZoneLines) throw new ArgumentException("Timezone line limit exceeded.");
            var start = index;
            while (index < text.Length && text[index] is not ('\r' or '\n'))
            { if ((index & 255) == 0) token.ThrowIfCancellationRequested(); index++; }
            var length = index - start;
            if (index < text.Length && text[index++] == '\r' && (index == text.Length || text[index++] != '\n'))
                throw new ArgumentException("Bare carriage return in timezone definition.");
            if (length > 0 && text[start] is ' ' or '\t')
            {
                if (!haveLine || logical.Length == 0) throw new ArgumentException("Invalid folded timezone line.");
                start++; length--;
            }
            else
            {
                if (haveLine) Process(logical.ToString());
                logical.Clear();
            }
            if (length > CalendarTemporalLimits.MaximumTimeZoneLogicalLineCharacters - logical.Length)
                throw new ArgumentException("Timezone logical line limit exceeded.");
            logical.Append(text, start, length);
            haveLine = true;
        }
        if (haveLine) Process(logical.ToString());
        if (!completed || depth != 0 || !idSeen) throw new ArgumentException("Incomplete timezone definition.");
        return;

        void Process(string line)
        {
            token.ThrowIfCancellationRequested();
            if (line.Length == 0 && completed) return;
            var colon = line.IndexOf(':');
            if (colon <= 0) throw new ArgumentException("Invalid timezone content line.");
            var name = line[..colon];
            var value = line[(colon + 1)..];
            if (name.Equals("BEGIN", StringComparison.OrdinalIgnoreCase))
            {
                if (completed || (depth == 0 && !value.Equals("VTIMEZONE", StringComparison.OrdinalIgnoreCase)) ||
                    (depth == 1 && !value.Equals("STANDARD", StringComparison.OrdinalIgnoreCase) && !value.Equals("DAYLIGHT", StringComparison.OrdinalIgnoreCase)) || depth >= 2)
                    throw new ArgumentException("Unexpected timezone component structure.");
                if (depth == 1) childName = value;
                depth++;
            }
            else if (name.Equals("END", StringComparison.OrdinalIgnoreCase))
            {
                if (depth == 0 || (depth == 1 && !value.Equals("VTIMEZONE", StringComparison.OrdinalIgnoreCase)) ||
                    (depth == 2 && !value.Equals(childName, StringComparison.OrdinalIgnoreCase)))
                    throw new ArgumentException("Mismatched timezone component end.");
                depth--;
                if (depth == 0) completed = true;
            }
            else
            {
                if (depth == 0 || completed) throw new ArgumentException("Content outside timezone definition.");
                var semicolon = name.IndexOf(';');
                var tokenName = semicolon < 0 ? name : name[..semicolon];
                if (tokenName.Length == 0 || !tokenName.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'))
                    throw new ArgumentException("Invalid timezone property name.");
                if (tokenName.Equals("BEGIN", StringComparison.OrdinalIgnoreCase) || tokenName.Equals("END", StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException("Parameterized timezone framing is unsupported.");
                if (tokenName.Equals("TZID", StringComparison.OrdinalIgnoreCase))
                {
                    if (depth != 1 || idSeen || semicolon >= 0 || !string.Equals(DecodeIdentifier(value), expectedId, StringComparison.Ordinal))
                        throw new ArgumentException("Timezone definition identifier mismatch.");
                    idSeen = true;
                }
            }
        }

        string DecodeIdentifier(string value)
        {
            var decoded = new StringBuilder();
            for (var offset = 0; offset < value.Length; offset++)
            {
                if ((offset & 255) == 0) token.ThrowIfCancellationRequested();
                var c = value[offset];
                if (c == '\\')
                {
                    if (++offset == value.Length) throw new ArgumentException("Incomplete timezone identifier escape.");
                    c = value[offset] switch
                    {
                        '\\' => '\\', ',' => ',', ';' => ';', 'n' or 'N' => '\n',
                        _ => throw new ArgumentException("Unsupported timezone identifier escape.")
                    };
                }
                else if (c is ',' or ';') throw new ArgumentException("Unescaped timezone identifier delimiter.");
                if (decoded.Length >= CalendarTemporalLimits.MaximumTimeZoneIdCharacters)
                    throw new ArgumentException("Timezone identifier character limit exceeded.");
                decoded.Append(c);
            }
            return decoded.ToString();
        }
    }
}
