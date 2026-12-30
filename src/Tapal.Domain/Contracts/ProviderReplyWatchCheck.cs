// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
namespace Tapal.Core.Contracts;

/// <summary>Positive local checks only; none of these outcomes establishes provider coverage or absence.</summary>
public enum ProviderReplyWatchCheckKind { CheckedPositiveOnly, Held, Incomplete }

public sealed record ProviderReplyWatchCheckResult(
    ProviderReplyWatchCheckKind Kind, int ComparedWatches, int RepliesObserved)
{
    public const int MaximumCandidatesPerProviderInvocation = 8;
    public const int MaximumComparedWatches = 8;
    public const int MaximumOriginalRawBytes = 8 * 1024 * 1024;
    public const int MaximumOriginalReads = MaximumComparedWatches + 1;
    public const int MaximumSeconds = 30;

    public void Validate()
    {
        if (!Enum.IsDefined(Kind) || ComparedWatches is < 0 or > MaximumComparedWatches ||
            RepliesObserved < 0 || RepliesObserved > ComparedWatches)
            throw new InvalidDataException("The positive reply-check observation is invalid.");
    }
}

/// <summary>One provider invocation's bounded checks; never a complete mailbox or restart-continuity claim.</summary>
public sealed record ProviderReplyWatchCheckSummary(
    int CheckedOriginals, int HeldOriginals, int IncompleteOriginals,
    int ComparedWatches, int RepliesObserved)
{
    public bool OriginalObservationUnavailable { get; init; }
    public void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfNegative(CheckedOriginals);
        ArgumentOutOfRangeException.ThrowIfNegative(HeldOriginals);
        ArgumentOutOfRangeException.ThrowIfNegative(IncompleteOriginals);
        ArgumentOutOfRangeException.ThrowIfNegative(ComparedWatches);
        ArgumentOutOfRangeException.ThrowIfNegative(RepliesObserved);
        if (RepliesObserved > ComparedWatches ||
            ComparedWatches > ((long)CheckedOriginals + HeldOriginals + IncompleteOriginals) *
                ProviderReplyWatchCheckResult.MaximumComparedWatches)
            throw new InvalidDataException("The positive reply-check counts are invalid.");
    }
}
