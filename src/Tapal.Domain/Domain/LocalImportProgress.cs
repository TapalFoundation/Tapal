namespace Tapal.Core.Domain;

public sealed record LocalImportProgress(
    int ProcessedCount,
    int ImportedCount,
    int DuplicateCount,
    int ConflictCount,
    int ReviewCount)
{
    /// <summary>Known source skips, excluding duplicates and review-only observations.</summary>
    public int? SourceSkippedCount { get; init; }
}
