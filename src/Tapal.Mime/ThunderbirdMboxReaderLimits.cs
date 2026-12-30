namespace Tapal.Mime;

/// <summary>Explicit encoded-wire limits for the conservative Thunderbird interpretation.</summary>
public sealed record ThunderbirdMboxReaderLimits(
    int MaximumRecordBytes,
    int MaximumEnvelopeBytes,
    int MaximumHeaderLookaheadBytes)
{
    internal void Validate()
    {
        if (MaximumRecordBytes <= 0 || MaximumRecordBytes > Array.MaxLength)
            throw new ArgumentOutOfRangeException(nameof(MaximumRecordBytes));
        if (MaximumEnvelopeBytes < 6 || MaximumEnvelopeBytes > MaximumRecordBytes)
            throw new ArgumentOutOfRangeException(nameof(MaximumEnvelopeBytes));
        if (MaximumHeaderLookaheadBytes <= 0 || MaximumHeaderLookaheadBytes > MaximumRecordBytes)
            throw new ArgumentOutOfRangeException(nameof(MaximumHeaderLookaheadBytes));
    }
}

public enum ThunderbirdMboxHeldReason
{
    MissingInitialEnvelope,
    UnterminatedEnvelope,
    EnvelopeLimit,
    HeaderLookaheadLimit,
    MissingHeaderSeparator,
    InvalidCandidateHeaders,
    MissingInterRecordFraming,
    RecordLimit
}

/// <summary>
/// The current record and following remainder were not returned. Offsets are
/// relative to the borrowed stream position at reader construction. No inferred
/// message count or recoverable next boundary is supplied.
/// </summary>
public sealed class ThunderbirdMboxHeldException : IOException
{
    public ThunderbirdMboxHeldException(long recordOffset, long ambiguityOffset,
        ThunderbirdMboxHeldReason reason, string message) : base(message)
    {
        RecordOffset = recordOffset;
        AmbiguityOffset = ambiguityOffset;
        Reason = reason;
    }

    public long RecordOffset { get; }
    public long AmbiguityOffset { get; }
    public ThunderbirdMboxHeldReason Reason { get; }
}
