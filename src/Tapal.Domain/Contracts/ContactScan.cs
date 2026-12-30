using Tapal.Core.Domain;

namespace Tapal.Core.Contracts;

/// <summary>
/// Admission limits for one complete, point-in-time local contact read.
/// The total byte ceiling also bounds native SQLite text before row sorting;
/// non-UTF-8 databases may conservatively hold a valid smaller UTF-8 result.
/// </summary>
public sealed record ContactScanLimits(int MaximumRows, long MaximumUtf8Bytes,
    int MaximumRowUtf8Bytes, int MaximumFieldUtf8Bytes)
{
    public static ContactScanLimits Default { get; } = new(100_000, 64L * 1024 * 1024,
        1024 * 1024, 1024 * 1024);

    public void Validate()
    {
        // Callers may lower these bounds, but may not make this acquisition
        // effectively unbounded. Native SQLite text bytes are capped as well.
        if (MaximumRows is < 1 or > 100_000 ||
            MaximumUtf8Bytes is < 1 or > 64L * 1024 * 1024 ||
            MaximumRowUtf8Bytes is < 1 or > 1024 * 1024 ||
            MaximumFieldUtf8Bytes is < 1 or > 1024 * 1024)
            throw new ArgumentOutOfRangeException(nameof(ContactScanLimits));
    }
}

public enum ContactScanStatus { Complete, HeldTooLarge, InvalidSource }

/// <summary>
/// Complete owns every projected contact at one SQLite read snapshot. A held
/// result contains no prefix. It is not an action-time mutation authority.
/// </summary>
public sealed record ContactScanResult(ContactScanStatus Status,
    IReadOnlyList<Contact>? Contacts, long RowsExamined, string? Reason);
