using System.Security.Cryptography;

namespace Tapal.Mime;

/// <summary>
/// Owns an exact encoded record, including envelope and closing framing. The caller
/// must dispose each returned record. Copies borrow their destinations and leave
/// them open. Single-consumer, not thread-safe: await copies before other operations
/// or disposal. Decoded MIME is a dialect projection, not proof of the pre-MBOX
/// original: a writer may have added a final LF, and mboxo quoting is ambiguous.
/// </summary>
public sealed class OwnedMboxRecord : IDisposable
{
    private readonly byte[] wire;
    private readonly int length;
    private readonly int envelopeLength;
    private readonly int framingLength;
    private readonly MboxDialect dialect;
    private readonly long offset;
    private readonly bool endedAtEof;
    private readonly int decodedLength;
    private readonly bool mboxoQuoteAmbiguity;
    private bool disposed;

    // Ownership transfers only on successful construction. The array may have
    // unused capacity, which is excluded from copies and cleared on disposal.
    internal OwnedMboxRecord(byte[] wire, int length, int envelopeLength, int framingLength,
        MboxDialect dialect, long offset, bool endedAtEof, CancellationToken cancellationToken)
    {
        this.wire = wire;
        this.length = length;
        this.envelopeLength = envelopeLength;
        this.framingLength = framingLength;
        this.dialect = dialect;
        this.offset = offset;
        this.endedAtEof = endedAtEof;
        decodedLength = length - envelopeLength - framingLength;
        var end = length - framingLength;
        for (var line = envelopeLength; line < end;)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var remaining = wire.AsSpan(line, end - line);
            if (RemovesQuote(remaining, dialect))
            {
                decodedLength--;
                if (dialect == MboxDialect.MboxO) mboxoQuoteAmbiguity = true;
            }
            var lf = remaining.IndexOf((byte)'\n');
            line = lf < 0 ? end : line + lf + 1;
        }
    }

    /// <summary>Offset relative to the borrowed stream position when the reader was created.</summary>
    public long SourceOffset { get { ThrowIfDisposed(); return offset; } }
    public int EncodedLength { get { ThrowIfDisposed(); return length; } }
    public int EnvelopeLength { get { ThrowIfDisposed(); return envelopeLength; } }
    public int FramingLength { get { ThrowIfDisposed(); return framingLength; } }
    public int DecodedMimeLength { get { ThrowIfDisposed(); return decodedLength; } }
    public MboxDialect Dialect { get { ThrowIfDisposed(); return dialect; } }
    public MboxFraming Framing { get { ThrowIfDisposed(); return MboxFraming.RequireTrailingEmptyLine; } }
    public bool EndedAtEndOfFile { get { ThrowIfDisposed(); return endedAtEof; } }

    /// <summary>
    /// True when selected mboxo decoding removed a quote that could have been literal
    /// in the original. False is not an original-byte fidelity certificate.
    /// </summary>
    public bool HasMboxoQuoteAmbiguity { get { ThrowIfDisposed(); return mboxoQuoteAmbiguity; } }

    public Task CopyOriginalRecordToAsync(Stream destination, CancellationToken cancellationToken)
    {
        ValidateDestination(destination, cancellationToken);
        return CopyRangeAsync(destination, 0, length, cancellationToken);
    }

    public Task CopyEnvelopeToAsync(Stream destination, CancellationToken cancellationToken)
    {
        ValidateDestination(destination, cancellationToken);
        return CopyRangeAsync(destination, 0, envelopeLength, cancellationToken);
    }

    public Task CopyFramingToAsync(Stream destination, CancellationToken cancellationToken)
    {
        ValidateDestination(destination, cancellationToken);
        return CopyRangeAsync(destination, length - framingLength, framingLength, cancellationToken);
    }

    /// <summary>
    /// Omits the envelope and one framing line, then removes one leading quote
    /// from ^&gt;+From-space lines for mboxrd, or only ^&gt;From-space for mboxo.
    /// All other octets and line endings are copied unchanged, including headers.
    /// Content-Length is never interpreted. No MIME validity claim is made.
    /// </summary>
    public Task CopyDecodedMimeToAsync(Stream destination, CancellationToken cancellationToken)
    {
        ValidateDestination(destination, cancellationToken);
        return CopyDecodedCoreAsync(destination, cancellationToken);
    }

    private async Task CopyDecodedCoreAsync(Stream destination, CancellationToken cancellationToken)
    {
        var end = length - framingLength;
        var start = envelopeLength;
        for (var line = start; line < end;)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (RemovesQuote(wire.AsSpan(line, end - line), dialect))
            {
                await CopyRangeAsync(destination, start, line - start, cancellationToken);
                start = line + 1;
            }
            var lf = wire.AsSpan(line, end - line).IndexOf((byte)'\n');
            line = lf < 0 ? end : line + lf + 1;
        }
        await CopyRangeAsync(destination, start, end - start, cancellationToken);
    }

    private async Task CopyRangeAsync(Stream destination, int start, int count, CancellationToken cancellationToken)
    {
        const int chunkSize = 64 * 1024;
        for (var offset = 0; offset < count;)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var size = Math.Min(chunkSize, count - offset);
            await destination.WriteAsync(wire.AsMemory(start + offset, size), cancellationToken);
            offset += size;
        }
    }

    private static bool RemovesQuote(ReadOnlySpan<byte> line, MboxDialect dialect)
    {
        if (line.IsEmpty || line[0] != (byte)'>') return false;
        if (dialect == MboxDialect.MboxO) return line[1..].StartsWith("From "u8);
        var quotes = line.IndexOfAnyExcept((byte)'>');
        return quotes >= 1 && line[quotes..].StartsWith("From "u8);
    }

    private void ValidateDestination(Stream destination, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(destination);
        if (!destination.CanWrite) throw new ArgumentException("A writable destination is required.", nameof(destination));
        cancellationToken.ThrowIfCancellationRequested();
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        CryptographicOperations.ZeroMemory(wire);
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(disposed, this);
}
