namespace Tapal.Core.Contracts;

/// <summary>
/// Actual read-only observation on the original producer's already held
/// established connection and lifecycle. Only Data creates the concrete
/// retained reader. It serializes and joins admitted reads, refuses new
/// admission during writer phases or after close, and never acquires another
/// lifecycle owner or creates/repairs a database or original history.
///
/// Positive snapshots carry exact epoch/head and CompleteJournalRowCount from
/// that same finite read transaction. Every retained original still requires
/// full canonical roster/receipt/disposition comparison; neither a count nor
/// a public implementation/data value establishes authority, fresh enrollment,
/// absence of an effect, replay/reissue or current Undo permission. Missing or
/// ambiguous results remain held. The reader remains Data's resource; callers
/// must await actual reads and never retain it beyond the encompassing producer.
/// </summary>
public interface IRetainedRuleOriginalContinuityJournalReader
{
    Task<RuleOriginalExecutionObservation> ObserveAsync(
        RuleOriginalExecutionObservationRequest request,
        CancellationToken cancellationToken);
}
