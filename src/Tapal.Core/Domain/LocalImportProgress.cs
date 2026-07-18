namespace Tapal.Core.Domain;

public sealed record LocalImportProgress(
    int ProcessedCount,
    int ImportedCount,
    int DuplicateCount,
    int ConflictCount,
    int ReviewCount);
