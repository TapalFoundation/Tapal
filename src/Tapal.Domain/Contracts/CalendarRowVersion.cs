using Tapal.Core.Domain;

namespace Tapal.Core.Contracts;

/// <summary>
/// Observed stored-row generation, not historical creation or import ownership.
/// EventId is exact and unnormalized; Incarnation is 32 lowercase hexadecimal
/// characters and Revision is a nonnegative Int64. Constructed values are
/// borrowed/unvalidated until their read boundary or CaptureAligned admits them.
/// </summary>
public sealed record CalendarRowVersion(string EventId, string Incarnation, long Revision)
{
    /// <summary>
    /// Captures optional-source metadata into an immutable ordinal-aligned list.
    /// The metadata-only retained-text budget charges each ID plus incarnation;
    /// readers must separately include metadata in their whole-source budgets.
    /// This does not validate event content, source scope or family closure and
    /// does not prove that versions were read from storage with these events.
    /// </summary>
    public static IReadOnlyList<CalendarRowVersion> CaptureAligned(
        IReadOnlyList<CalendarEvent> events, IReadOnlyList<CalendarRowVersion> versions,
        CalendarSourceReadLimits limits, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(versions);
        ArgumentNullException.ThrowIfNull(limits);
        limits.Validate();
        cancellationToken.ThrowIfCancellationRequested();
        var count = events.Count;
        var versionCount = versions.Count;
        if (count < 0 || count > limits.MaximumRows || versionCount != count)
            throw new ArgumentException("Calendar row versions do not describe the complete source snapshot.", nameof(versions));
        var captured = new CalendarRowVersion[count];
        var distinct = new HashSet<string>(StringComparer.Ordinal);
        long retainedCharacters = 0;
        for (var index = 0; index < count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var item = events[index];
            var version = versions[index];
            if (item is null || version is null || version.EventId is not { } id ||
                id.Length == 0 || id.Length > limits.MaximumFieldCharacters ||
                version.Incarnation is not { Length: 32 } incarnation || incarnation.Length > limits.MaximumFieldCharacters || version.Revision < 0)
                throw new ArgumentException("Calendar row version metadata is invalid.", nameof(versions));
            var characters = (long)id.Length + incarnation.Length;
            if (characters > limits.MaximumRetainedCharacters - retainedCharacters)
                throw new ArgumentException("Calendar row version metadata exceeds its retained-text limit.", nameof(versions));
            retainedCharacters += characters;
            var nonWhitespace = false;
            for (var character = 0; character < id.Length; character++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var value = id[character];
                if (char.IsControl(value) || char.IsLowSurrogate(value))
                    throw new ArgumentException("Calendar row identity contains an invalid character.", nameof(versions));
                if (!char.IsWhiteSpace(value)) nonWhitespace = true;
                if (char.IsHighSurrogate(value) &&
                    (++character >= id.Length || !char.IsLowSurrogate(id[character])))
                    throw new ArgumentException("Calendar row identity contains malformed Unicode.", nameof(versions));
            }
            if (!nonWhitespace || !string.Equals(item.Id, id, StringComparison.Ordinal) || !distinct.Add(id))
                throw new ArgumentException("Calendar row versions are not uniquely aligned with source identities.", nameof(versions));
            foreach (var character in incarnation)
                if (character is not ((>= '0' and <= '9') or (>= 'a' and <= 'f')))
                    throw new ArgumentException("Calendar row incarnation must be exact lowercase hexadecimal.", nameof(versions));
            // Reuse the already-owned event identity after exact comparison.
            captured[index] = new CalendarRowVersion(item.Id, incarnation, version.Revision);
        }
        if (events.Count != count || versions.Count != versionCount)
            throw new ArgumentException("Calendar row metadata changed during capture.", nameof(versions));
        // Count checks cannot detect arbitrary same-count concurrent replacement.
        // Callers must stabilize borrowed collections until capture completes.
        cancellationToken.ThrowIfCancellationRequested();
        return Array.AsReadOnly(captured);
    }
}

/// <summary>Same-read stored identity only; a current publication and original action owner are still required.</summary>
public sealed record CalendarRowObservation(string DatabaseEpoch, CalendarRowVersion Version)
{
    public static bool IsValidDatabaseEpoch(string? epoch) => epoch is { Length: 32 } &&
        epoch.All(value => value is (>= '0' and <= '9') or (>= 'a' and <= 'f')) &&
        epoch.Any(value => value != '0');
}
