namespace Tapal.Core.Contracts;

public enum RuleSelectedProfileSqlMigrationObservation
{
    CompleteTargetCatalogObserved,
    SuffixCommitAcknowledged
}

/// <summary>
/// Closed actual SQL migration observations, never enrollment, restore, live
/// continuity authority, replay permission, or proof of provider readiness.
/// A successful DDL commit remains known if later reconciliation/retirement fails.
/// </summary>
public sealed record RuleSelectedProfileForwardMigrationResult(
    RuleContinuityProfileBinding Binding, int PriorCatalogCount, int TargetCatalogCount,
    IReadOnlyList<string> AppliedSuffixIds, RuleSelectedProfileSqlMigrationObservation SqlObservation,
    long OriginalJournalHead, int CompleteOriginalCount)
{
    public bool FreshUnchangedHistoryVerifiedAtRead { get; init; }
}

public sealed class RuleSelectedProfileForwardMigrationKnownException(
    RuleSelectedProfileForwardMigrationResult actualKnown, Exception firstFailure)
    : Exception("Selected-profile SQL migration was observed; later reconciliation or retirement needs review.", firstFailure)
{
    public RuleSelectedProfileForwardMigrationResult Result { get; } = actualKnown;
}
