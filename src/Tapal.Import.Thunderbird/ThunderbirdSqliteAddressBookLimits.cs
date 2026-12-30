namespace Tapal.Import.Thunderbird;

/// <summary>Bounds query work/projection; does not certify source-file or WAL admission.</summary>
public sealed record ThunderbirdSqliteAddressBookLimits(
    int MaximumTables,
    int MaximumColumns,
    int MaximumRows,
    int MaximumCellBytes,
    int MaximumRowBytes,
    int MaximumSqlBytes,
    long MaximumObservedTextBytes,
    long MaximumVirtualMachineSteps,
    int ProgressInterval,
    int BusyTimeoutSeconds)
{
    public static ThunderbirdSqliteAddressBookLimits Default { get; } = new(
        128, 128, 1_000_000, 256 * 1024, 4 * 1024 * 1024, 64 * 1024,
        64 * 1024 * 1024, 50_000_000, 1000, 2);

    public void Validate()
    {
        if (MaximumTables <= 0 || MaximumColumns <= 0 || MaximumColumns > 2000 || MaximumRows <= 0 ||
            MaximumCellBytes <= 0 || MaximumCellBytes > Array.MaxLength ||
            MaximumRowBytes < MaximumCellBytes || MaximumRowBytes > Array.MaxLength ||
            MaximumSqlBytes <= 0 || MaximumSqlBytes > Array.MaxLength ||
            MaximumObservedTextBytes <= 0 || MaximumVirtualMachineSteps <= 0 ||
            ProgressInterval <= 0 || ProgressInterval > MaximumVirtualMachineSteps ||
            BusyTimeoutSeconds <= 0 || BusyTimeoutSeconds > 60)
            throw new ArgumentOutOfRangeException(nameof(ThunderbirdSqliteAddressBookLimits));
    }
}
