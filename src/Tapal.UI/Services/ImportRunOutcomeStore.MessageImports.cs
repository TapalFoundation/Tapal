using System.Text.Json.Serialization;
using Tapal.Core.Domain;

namespace Tapal.App.Services;

/// <summary>
/// Acknowledged message results and review observations, never an estimate of the
/// number of unseen messages in a held remainder. Legacy totals are projections.
/// </summary>
public sealed record ImportRunMessageCounts(
    int CreatedMessageCount,
    int VerifiedDuplicateMessageCount,
    int HeldRecordCount,
    int HeldRemainderCount,
    int SkippedSourceFileCount,
    int WarningObservationCount,
    int PreservedLegacyCandidateCount)
{
    public static ImportRunMessageCounts Empty { get; } = new(0, 0, 0, 0, 0, 0, 0);

    // Profile imports can also acknowledge contacts and rules. These remain
    // distinct from messages and from observations about message source bytes.
    public int AdditionalImportedItemCount { get; init; }
    public int AdditionalReviewObservationCount { get; init; }

    [JsonIgnore]
    public int LegacyImportedCount => checked(CreatedMessageCount + AdditionalImportedItemCount);

    [JsonIgnore]
    public int LegacySkippedCount => checked(VerifiedDuplicateMessageCount + SkippedSourceFileCount);

    [JsonIgnore]
    public int LegacyReviewCount => checked(HeldRecordCount + HeldRemainderCount +
        SkippedSourceFileCount + WarningObservationCount + PreservedLegacyCandidateCount +
        AdditionalReviewObservationCount);

    public void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfNegative(CreatedMessageCount);
        ArgumentOutOfRangeException.ThrowIfNegative(VerifiedDuplicateMessageCount);
        ArgumentOutOfRangeException.ThrowIfNegative(HeldRecordCount);
        ArgumentOutOfRangeException.ThrowIfNegative(HeldRemainderCount);
        ArgumentOutOfRangeException.ThrowIfNegative(SkippedSourceFileCount);
        ArgumentOutOfRangeException.ThrowIfNegative(WarningObservationCount);
        ArgumentOutOfRangeException.ThrowIfNegative(PreservedLegacyCandidateCount);
        ArgumentOutOfRangeException.ThrowIfNegative(AdditionalImportedItemCount);
        ArgumentOutOfRangeException.ThrowIfNegative(AdditionalReviewObservationCount);
        _ = LegacyImportedCount;
        _ = LegacySkippedCount;
        _ = LegacyReviewCount;
    }

    internal bool Includes(ImportRunMessageCounts previous) =>
        CreatedMessageCount >= previous.CreatedMessageCount &&
        VerifiedDuplicateMessageCount >= previous.VerifiedDuplicateMessageCount &&
        HeldRecordCount >= previous.HeldRecordCount &&
        HeldRemainderCount >= previous.HeldRemainderCount &&
        SkippedSourceFileCount >= previous.SkippedSourceFileCount &&
        WarningObservationCount >= previous.WarningObservationCount &&
        PreservedLegacyCandidateCount >= previous.PreservedLegacyCandidateCount &&
        AdditionalImportedItemCount >= previous.AdditionalImportedItemCount &&
        AdditionalReviewObservationCount >= previous.AdditionalReviewObservationCount;
}

public sealed partial class ImportRunOutcomeStore
{
    /// <summary>
    /// Captures the actual interpretation before the caller begins message writes.
    /// Source paths/wire observations live in the separate private SQL provenance
    /// tables; capped notification history is not their archival authority.
    /// </summary>
    public Task<ImportRunHandle?> StartWithSourcePolicyAsync(
        ImportRunKind kind,
        LocalImportSourcePolicy policy,
        DateTimeOffset startedAtUtc,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(policy);
        if (kind is not (ImportRunKind.Mbox or ImportRunKind.Thunderbird))
            throw new ArgumentOutOfRangeException(nameof(kind));
        policy.Validate();
        // Policy contains only immutable scalar values, so no borrowed arrays or
        // mutable option objects can alter its meaning after the first await.
        return StartCoreAsync(kind, policy, startedAtUtc, cancellationToken);
    }

    public Task<bool> CheckpointMessageImportAsync(
        ImportRunHandle handle,
        ImportRunMessageCounts counts,
        DateTimeOffset checkpointAtUtc,
        CancellationToken cancellationToken) =>
        WriteMessageImportAsync(handle, ImportRunOutcome.Running, counts, checkpointAtUtc, cancellationToken);

    public Task<bool> CompleteMessageImportAsync(
        ImportRunHandle handle,
        ImportRunOutcome outcome,
        ImportRunMessageCounts counts,
        DateTimeOffset completedAtUtc,
        CancellationToken cancellationToken)
    {
        if (outcome is not (ImportRunOutcome.Completed or ImportRunOutcome.NeedsReview or
            ImportRunOutcome.Failed or ImportRunOutcome.Interrupted))
            throw new ArgumentOutOfRangeException(nameof(outcome));
        return WriteMessageImportAsync(handle, outcome, counts, completedAtUtc, cancellationToken);
    }

    private async Task<bool> WriteMessageImportAsync(
        ImportRunHandle handle,
        ImportRunOutcome outcome,
        ImportRunMessageCounts counts,
        DateTimeOffset observedAtUtc,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(handle);
        ArgumentNullException.ThrowIfNull(counts);
        counts.Validate();
        if (handle.SourcePolicy is null || handle.Kind is not (ImportRunKind.Mbox or ImportRunKind.Thunderbird))
            throw new ArgumentException("A policy-bound message import handle is required.", nameof(handle));
        handle.SourcePolicy.Validate();
        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            var states = await ReadStatesAsync(cancellationToken);
            if (states is null || !states.TryGetValue(handle.RunFingerprint, out var existing) ||
                !MatchesHandle(existing, handle) || existing.Outcome != ImportRunOutcome.Running ||
                existing.MessageCounts is null || !counts.Includes(existing.MessageCounts))
                return false;

            // A completed operation with holds/warnings/skips is visibly NeedsReview.
            // Failed/Interrupted remain distinct even if no result was acknowledged.
            if (outcome == ImportRunOutcome.Completed && counts.LegacyReviewCount != 0)
                outcome = ImportRunOutcome.NeedsReview;
            states[handle.RunFingerprint] = existing with
            {
                Outcome = outcome,
                MessageCounts = counts,
                ImportedCount = counts.LegacyImportedCount,
                SkippedCount = counts.LegacySkippedCount,
                ReviewCount = counts.LegacyReviewCount,
                IsPending = outcome != ImportRunOutcome.Running,
                IsDelivered = false,
                UpdatedAtUtc = observedAtUtc.ToUniversalTime()
            };
            return await TryWriteAsync(states.Values, cancellationToken);
        }
        finally { mutationGate.Release(); }
    }
}
