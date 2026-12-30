namespace Tapal.Core.Contracts;

/// <summary>
/// Disjoint observations per attempted content target, not distinct mailbox
/// messages. AlreadyCommitted is historical acknowledgement, never a new write.
/// </summary>
public sealed record ProviderContentSyncOutcomes(
    int CompleteCommitted,
    int RawRetainedCommitted,
    int AlreadyCommitted,
    int Held,
    int NotAdmitted,
    int Pending,
    int Uncertain,
    int Unsupported,
    int FailedBeforePublication)
{
    public static ProviderContentSyncOutcomes Empty { get; } = new(0, 0, 0, 0, 0, 0, 0, 0, 0);

    /// <summary>Account recovery work can be held without guessing target counts.</summary>
    public bool RecoveryReviewRequired { get; init; }

    public bool RequiresAttention => RecoveryReviewRequired || RawRetainedCommitted != 0 ||
        Held != 0 || NotAdmitted != 0 || Pending != 0 || Uncertain != 0 ||
        Unsupported != 0 || FailedBeforePublication != 0;

    public void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfNegative(CompleteCommitted);
        ArgumentOutOfRangeException.ThrowIfNegative(RawRetainedCommitted);
        ArgumentOutOfRangeException.ThrowIfNegative(AlreadyCommitted);
        ArgumentOutOfRangeException.ThrowIfNegative(Held);
        ArgumentOutOfRangeException.ThrowIfNegative(NotAdmitted);
        ArgumentOutOfRangeException.ThrowIfNegative(Pending);
        ArgumentOutOfRangeException.ThrowIfNegative(Uncertain);
        ArgumentOutOfRangeException.ThrowIfNegative(Unsupported);
        ArgumentOutOfRangeException.ThrowIfNegative(FailedBeforePublication);
    }
}

/// <summary>Preserves acknowledged progress; the inner error retains private fault classification.</summary>
public sealed class ProviderSyncFailedException : Exception
{
    public ProviderSyncFailedException(ProviderSyncSummary summary, Exception original)
        : base("Provider sync stopped before completion; acknowledged progress is retained.", original)
    {
        ArgumentNullException.ThrowIfNull(summary);
        ArgumentNullException.ThrowIfNull(original);
        summary.Validate();
        Summary = summary;
    }

    public ProviderSyncSummary Summary { get; }
}

/// <summary>CompletedAt in the partial summary is observation time, not successful-run completion.</summary>
public sealed class ProviderSyncCanceledException : OperationCanceledException
{
    public ProviderSyncCanceledException(ProviderSyncSummary summary, OperationCanceledException original)
        : base("Provider sync was canceled; acknowledged progress is retained.", original,
            original?.CancellationToken ?? default)
    {
        ArgumentNullException.ThrowIfNull(summary);
        ArgumentNullException.ThrowIfNull(original);
        summary.Validate();
        Summary = summary;
    }

    public ProviderSyncSummary Summary { get; }
}
