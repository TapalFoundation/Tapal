namespace Tapal.Core.Domain;

public enum LocalImportMessageRollbackDisposition
{
    Removed,
    AlreadyMissing,
    PreservedChanged,
    PreservedUnverified,
    ReceiptChanged
}

/// <summary>Verification limits, not import limits. Over-budget mail is preserved.</summary>
public sealed record LocalImportMessageRollbackLimits(
    int MaximumBlobBytes, long MaximumAggregateBytes, int MaximumAttachments)
{
    public static LocalImportMessageRollbackLimits Default { get; } = new(
        64 * 1024 * 1024, 256L * 1024 * 1024, 4096);
}
