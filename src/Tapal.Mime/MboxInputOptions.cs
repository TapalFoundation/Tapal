namespace Tapal.Mime;

/// <summary>Explicit quoting rules; these do not select framing or infer file provenance.</summary>
public enum MboxDialect
{
    MboxRd,
    MboxO
}

public enum MboxFraming
{
    /// <summary>
    /// Requires an initial LF-terminated From-space envelope and one closing empty
    /// LF or CRLF line per record, including at EOF. Exactly that last empty line
    /// is framing; any earlier empty lines belong to MIME. No preamble is allowed.
    /// This is a selected strict contract, not a universal property of MBOX files.
    /// </summary>
    RequireTrailingEmptyLine
}

/// <summary>
/// Limits count original encoded bytes, including envelope and closing framing.
/// The envelope limit includes its LF/CRLF terminator. Decoded MIME cannot exceed
/// the encoded record limit. No implicit resource policy or disk spool is used.
/// </summary>
public sealed record MboxReaderLimits(int MaximumRecordBytes, int MaximumEnvelopeBytes)
{
    internal void Validate()
    {
        if (MaximumRecordBytes <= 0 || MaximumRecordBytes > Array.MaxLength)
            throw new ArgumentOutOfRangeException(nameof(MaximumRecordBytes));
        if (MaximumEnvelopeBytes < 6 || MaximumEnvelopeBytes > MaximumRecordBytes)
            throw new ArgumentOutOfRangeException(nameof(MaximumEnvelopeBytes));
    }
}
