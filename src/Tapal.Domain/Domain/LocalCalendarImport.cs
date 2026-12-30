using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Tapal.Core.Calendar;

namespace Tapal.Core.Domain;

/// <summary>
/// A complete, already validated local event projection. SourceAccountId must
/// be null. Known temporal metadata is authoritative; compatibility instants
/// must match its explicit UTC-context resolution. This is not an ICS parser
/// or recurrence engine. No creation ownership or rollback receipt is granted.
/// </summary>
public sealed record LocalCalendarImportRequest(CalendarEvent Event);

public enum LocalCalendarImportDisposition
{
    Created,
    Duplicate,
    Conflict,
    SourceHeld
}

public enum LocalCalendarImportConflictReason
{
    ChangedContent,
    AmbiguousIdentity,
    ProviderOwnedIdentity,
    UnverifiableIdentity,
    MissingCanonicalMaster,
    CandidateLimit
}

/// <summary>Only Created acknowledges a committed insert; Duplicate does not adopt an existing row.</summary>
public sealed record LocalCalendarImportResult(LocalCalendarImportDisposition Disposition, string? EventId)
{
    public LocalCalendarImportConflictReason? ConflictReason { get; init; }
}

/// <summary>Legacy timed and typed-temporal exact-UID identities; neither grants creation ownership.</summary>
public static class LocalCalendarImportIdentity
{
    public static string CreateId(string uid, DateTimeOffset? recurrenceOriginalStartsAt)
    {
        ValidateUid(uid, CancellationToken.None);
        var recurrence = recurrenceOriginalStartsAt is { } original
            ? "instant:" + original.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)
            : "master";
        var encoded = "local-calendar-timed-v1:" + uid.Length.ToString(CultureInfo.InvariantCulture) + ":" + uid +
            recurrence.Length.ToString(CultureInfo.InvariantCulture) + ":" + recurrence;
        return "local-calendar-timed-v1-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(encoded))).ToLowerInvariant();
    }

    /// <summary>
    /// Typed temporal identity. The required third argument avoids ambiguity with
    /// the legacy two-argument CreateId(uid, null) master overload. It grants no ownership.
    /// </summary>
    public static string CreateId(string uid, CalendarTemporalMetadata metadata, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        ValidateUid(uid, cancellationToken);
        var snapshot = metadata.ValidateAndSnapshot(cancellationToken);
        var encoded = new StringBuilder("local-calendar-temporal-v2:");
        Add(uid);
        var recurrence = snapshot.RecurrenceId;
        if (recurrence is null) Add("master");
        else
        {
            Add(recurrence.Kind.ToString());
            Add(recurrence.Kind == CalendarTemporalKind.Date
                ? recurrence.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                : recurrence.Value.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff", CultureInfo.InvariantCulture));
            Add(recurrence.TimeZoneId ?? "");
            var definition = recurrence.Kind == CalendarTemporalKind.Zoned
                ? snapshot.TimeZones.FirstOrDefault(zone => string.Equals(zone.TimeZoneId, recurrence.TimeZoneId, StringComparison.Ordinal))
                : null;
            if (definition is null) Add("no-source-definition");
            else
            {
                Add("source-definition");
                Add(definition.SourceScope);
                cancellationToken.ThrowIfCancellationRequested();
                Add(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(definition.ComponentText))));
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        var result = "local-calendar-temporal-v2-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(encoded.ToString())));
        cancellationToken.ThrowIfCancellationRequested();
        return result;

        void Add(string value)
        {
            encoded.Append(value.Length.ToString(CultureInfo.InvariantCulture));
            encoded.Append(':');
            encoded.Append(value);
        }
    }

    private static void ValidateUid(string uid, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(uid);
        if (uid.Length > 65536) throw new ArgumentException("Calendar UID exceeds the import field limit.", nameof(uid));
        for (var index = 0; index < uid.Length; index++)
        {
            if ((index & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
            if (char.IsControl(uid[index]) || char.IsLowSurrogate(uid[index]) ||
                (char.IsHighSurrogate(uid[index]) && (++index == uid.Length || !char.IsLowSurrogate(uid[index]))))
                throw new ArgumentException("Calendar UID contains unsupported characters.", nameof(uid));
        }
        cancellationToken.ThrowIfCancellationRequested();
    }
}
