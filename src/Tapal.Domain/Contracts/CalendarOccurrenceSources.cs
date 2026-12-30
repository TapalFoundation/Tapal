using Tapal.Core.Domain;

namespace Tapal.Core.Contracts;

public enum CalendarOccurrenceAccountScope { SelectedAccounts, AllAccounts }

/// <summary>AllAccounts selects nonlocal rows; IncludeLocal independently selects null-account rows.</summary>
public sealed record CalendarOccurrenceSourceScope(CalendarOccurrenceAccountScope AccountScope,
    IReadOnlyList<string> AccountIds, bool IncludeLocal)
{
    public CalendarOccurrenceSourceScope ValidateAndSnapshot(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!Enum.IsDefined(AccountScope)) throw new ArgumentOutOfRangeException(nameof(AccountScope));
        ArgumentNullException.ThrowIfNull(AccountIds);
        var count = AccountIds.Count;
        if (count is < 0 or > 64 || (AccountScope == CalendarOccurrenceAccountScope.AllAccounts && count != 0))
            throw new ArgumentException("Calendar account scope is invalid or exceeds its limit.", nameof(AccountIds));
        var result = new string[count];
        var unique = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var id = AccountIds[index];
            if (id is null || id.Length > 65536 || string.IsNullOrWhiteSpace(id) || !unique.Add(id))
                throw new ArgumentException("Calendar account scope contains an invalid or repeated identity.", nameof(AccountIds));
            for (var character = 0; character < id.Length; character++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (char.IsControl(id[character]) || char.IsLowSurrogate(id[character]))
                    throw new ArgumentException("Calendar account scope contains an invalid identity character.", nameof(AccountIds));
                if (char.IsHighSurrogate(id[character]) &&
                    (++character >= id.Length || !char.IsLowSurrogate(id[character])))
                    throw new ArgumentException("Calendar account scope contains malformed Unicode.", nameof(AccountIds));
            }
            result[index] = id;
        }
        if (AccountIds.Count != count)
            throw new ArgumentException("Calendar account scope changed during capture.", nameof(AccountIds));
        // This detects observable count changes, not arbitrary same-count
        // concurrent replacement; callers own and must stabilize borrowed input.
        return this with { AccountIds = Array.AsReadOnly(result) };
    }
}

/// <summary>Local acquisition policy, independent of recurrence execution and occurrence paging limits.</summary>
public sealed record CalendarSourceReadLimits(int MaximumRows, long MaximumEncodedBytes,
    long MaximumRetainedCharacters, int MaximumFieldCharacters,
    int MaximumAttendeesPerRow, int MaximumReminderOffsetsPerRow)
{
    public static CalendarSourceReadLimits Default { get; } = new(100000, 128L * 1024 * 1024,
        64L * 1024 * 1024, 65536, 256, 64);

    public void Validate()
    {
        foreach (var value in new[] { MaximumRows, MaximumFieldCharacters, MaximumAttendeesPerRow, MaximumReminderOffsetsPerRow })
            if (value <= 0 || value > Array.MaxLength) throw new ArgumentOutOfRangeException(nameof(CalendarSourceReadLimits));
        if (MaximumEncodedBytes <= 0 || MaximumRetainedCharacters <= 0)
            throw new ArgumentOutOfRangeException(nameof(CalendarSourceReadLimits));
    }
}

public enum CalendarSourceReadStatus { Complete, LimitExceeded, InvalidSource }
public enum CalendarSourceReadFailureReason
{
    RowLimit, EncodedByteLimit, RetainedCharacterLimit, FieldLimit,
    CollectionLimit, InvalidStoredValue, InvalidTemporalMetadata
}

/// <summary>Owned immutable rows for one complete explicit scope; not a page or a resolved occurrence set.</summary>
public sealed record CalendarOccurrenceSourceSnapshot(CalendarOccurrenceSourceScope Scope,
    IReadOnlyList<CalendarEvent> Events)
{
    /// <summary>
    /// Optional same-read, ordinal-aligned row observations. Null means versions
    /// were not supplied: display remains possible, but no mutation guard may be
    /// inferred. Producers must provide owned immutable collections; borrowed
    /// metadata can be captured with CalendarRowVersion.CaptureAligned. Versions
    /// alone are neither a complete family guard nor mutation/rollback authority.
    /// </summary>
    public IReadOnlyList<CalendarRowVersion>? RowVersions { get; init; }
    /// <summary>Optional original database epoch observed with these rows in the same read transaction.</summary>
    public string? DatabaseEpoch { get; init; }
}

/// <summary>Failure has no partial snapshot. RowsExamined is acquisition work, not an occurrence total.</summary>
public sealed record CalendarSourceReadResult(CalendarSourceReadStatus Status,
    CalendarOccurrenceSourceSnapshot? Snapshot, long RowsExamined, CalendarSourceReadFailureReason? Failure);
