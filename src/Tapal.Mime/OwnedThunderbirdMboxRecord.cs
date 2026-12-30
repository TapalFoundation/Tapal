using System.Security.Cryptography;

namespace Tapal.Mime;

/// <summary>
/// Owns the exact wire record and exposes its explicitly selected conservative
/// Thunderbird projection. The projection preserves headers and all line endings,
/// drops the envelope and at most one framing line, and undoes body-only mboxrd
/// quoting. It does not certify bytes preceding the original container writer.
/// Single-consumer, not thread-safe; await copies before disposal. Destinations
/// are borrowed and remain open. Returned records survive reader disposal.
/// </summary>
public sealed class OwnedThunderbirdMboxRecord : IDisposable
{
    private readonly byte[] wire;
    private readonly int length;
    private readonly int envelopeLength;
    private readonly int bodyOffset;
    private readonly int framingLength;
    private readonly long offset;
    private readonly bool endedAtEof;
    private readonly int decodedLength;
    private bool disposed;

    // Ownership transfers only after successful construction.
    internal OwnedThunderbirdMboxRecord(byte[] wire, int length, int envelopeLength,
        int bodyOffset, int framingLength, long offset, bool endedAtEof,
        CancellationToken cancellationToken)
    {
        this.wire = wire;
        this.length = length;
        this.envelopeLength = envelopeLength;
        this.bodyOffset = bodyOffset;
        this.framingLength = framingLength;
        this.offset = offset;
        this.endedAtEof = endedAtEof;
        decodedLength = length - envelopeLength - framingLength;
        var end = length - framingLength;
        for (var line = bodyOffset; line < end;)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var remaining = wire.AsSpan(line, end - line);
            if (RemovesQuote(remaining, cancellationToken)) decodedLength--;
            var lf = remaining.IndexOf((byte)'\n');
            line = lf < 0 ? end : line + lf + 1;
        }
    }

    public long SourceOffset { get { ThrowIfDisposed(); return offset; } }
    public int EncodedLength { get { ThrowIfDisposed(); return length; } }
    public int EnvelopeLength { get { ThrowIfDisposed(); return envelopeLength; } }
    public int FramingLength { get { ThrowIfDisposed(); return framingLength; } }
    public int DecodedMimeLength { get { ThrowIfDisposed(); return decodedLength; } }
    public bool EndedAtEndOfFile { get { ThrowIfDisposed(); return endedAtEof; } }
    /// <summary>True only for an accepted EOF record without a closing empty line.</summary>
    public bool MissingFinalFraming { get { ThrowIfDisposed(); return endedAtEof && framingLength == 0; } }

    public Task CopyOriginalRecordToAsync(Stream destination, CancellationToken cancellationToken)
    {
        ValidateDestination(destination, cancellationToken);
        return CopyRangeAsync(destination, 0, length, cancellationToken);
    }

    public Task CopyDecodedMimeToAsync(Stream destination, CancellationToken cancellationToken)
    {
        ValidateDestination(destination, cancellationToken);
        return CopyDecodedCoreAsync(destination, cancellationToken);
    }

    private async Task CopyDecodedCoreAsync(Stream destination, CancellationToken cancellationToken)
    {
        var end = length - framingLength;
        var start = envelopeLength;
        for (var line = bodyOffset; line < end;)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (RemovesQuote(wire.AsSpan(line, end - line), cancellationToken))
            {
                await CopyRangeAsync(destination, start, line - start, cancellationToken);
                start = line + 1;
            }
            var lf = wire.AsSpan(line, end - line).IndexOf((byte)'\n');
            line = lf < 0 ? end : line + lf + 1;
        }
        await CopyRangeAsync(destination, start, end - start, cancellationToken);
    }

    private async Task CopyRangeAsync(Stream destination, int start, int count,
        CancellationToken cancellationToken)
    {
        const int chunkSize = 64 * 1024;
        for (var position = 0; position < count;)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var size = Math.Min(chunkSize, count - position);
            await destination.WriteAsync(wire.AsMemory(start + position, size), cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            position += size;
        }
    }

    private static bool RemovesQuote(ReadOnlySpan<byte> line, CancellationToken cancellationToken)
    {
        var count = 0;
        while (count < line.Length && line[count] == (byte)'>')
        {
            if ((count & 32767) == 0) cancellationToken.ThrowIfCancellationRequested();
            count++;
        }
        return count > 0 && line[count..].StartsWith("From "u8);
    }

    private void ValidateDestination(Stream destination, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(destination);
        if (!destination.CanWrite) throw new ArgumentException("A writable destination is required.", nameof(destination));
        cancellationToken.ThrowIfCancellationRequested();
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(disposed, this);

    public void Dispose()
    {
        if (disposed) return;
        CryptographicOperations.ZeroMemory(wire);
        disposed = true;
    }
}
