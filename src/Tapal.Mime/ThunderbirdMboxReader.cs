using System.Security.Cryptography;

namespace Tapal.Mime;

/// <summary>
/// Implements the explicitly selected ThunderbirdConservativeV1 interpretation,
/// not general dialect inference or complete Mozilla recovery emulation. Initial
/// headers require a separator; subsequent boundaries additionally require a
/// preceding empty body line and two distinct valid header field names. Uncertain
/// boundaries hold the current record and remainder. Final framing is optional.
/// The source is borrowed and remains open. Do not access it until disposal;
/// disposal does not rewind read-ahead (up to the next envelope and bounded header
/// block plus 32 KiB). One record plus one pending envelope/header block can be
/// retained. Reads start at the source's current position. Concurrent operations
/// and disposal during a read are rejected. Any failure permanently faults the
/// reader; source I/O and cancellation exceptions retain their original types.
/// </summary>
public sealed class ThunderbirdMboxReader : IDisposable
{
    private readonly Stream source;
    private readonly ThunderbirdMboxReaderLimits limits;
    private readonly byte[] input = new byte[32 * 1024];
    private readonly byte[] prefix = new byte[5];
    private int inputStart;
    private int inputEnd;
    private bool sourceEnded;
    private bool ended;
    private long nextOffset;
    private Buffer? pending;
    private int pendingEnvelopeLength;
    private int pendingBodyOffset;
    // 0 idle, 1 reading, 2 disposed, 3 failed.
    private int state;

    public ThunderbirdMboxReader(Stream source, ThunderbirdMboxReaderLimits limits)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(limits);
        if (!source.CanRead) throw new ArgumentException("A readable MBOX source is required.", nameof(source));
        limits.Validate();
        this.source = source;
        this.limits = limits;
    }

    public Task<OwnedThunderbirdMboxRecord?> ReadNextAsync(CancellationToken cancellationToken)
    {
        var previous = Interlocked.CompareExchange(ref state, 1, 0);
        ObjectDisposedException.ThrowIf(previous == 2, this);
        if (previous == 1) throw new InvalidOperationException("A MBOX read is already in progress.");
        if (previous == 3) throw new InvalidOperationException("A failed MBOX reader cannot be reused.");
        return ReadCoreAsync(cancellationToken);
    }

    private async Task<OwnedThunderbirdMboxRecord?> ReadCoreAsync(CancellationToken cancellationToken)
    {
        var succeeded = false;
        Buffer? record = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (ended) { succeeded = true; return null; }
            int envelopeLength;
            int bodyOffset;
            if (pending is not null)
            {
                record = pending;
                pending = null;
                envelopeLength = pendingEnvelopeLength;
                bodyOffset = pendingBodyOffset;
            }
            else
            {
                record = new Buffer(limits.MaximumRecordBytes);
                var count = await ReadPrefixAsync(cancellationToken);
                if (count == 0) { ended = true; succeeded = true; return null; }
                if (count != 5 || !prefix.AsSpan().SequenceEqual("From "u8))
                    throw Held(nextOffset, ThunderbirdMboxHeldReason.MissingInitialEnvelope,
                        "The mailbox does not begin with a From-space envelope.");
                Append(record, prefix, nextOffset);
                envelopeLength = await ReadEnvelopeAsync(record, nextOffset, cancellationToken);
                bodyOffset = await ReadHeadersAsync(record, nextOffset, envelopeLength, false, cancellationToken);
            }

            while (true)
            {
                var count = await ReadPrefixAsync(cancellationToken);
                if (count == 0) { ended = true; break; }
                if (count == 5 && prefix.AsSpan().SequenceEqual("From "u8))
                {
                    var candidateOffset = checked(nextOffset + record.Count);
                    if (ClosingFramingLength(record.Bytes.AsSpan(bodyOffset, record.Count - bodyOffset)) == 0)
                        throw Held(candidateOffset, ThunderbirdMboxHeldReason.MissingInterRecordFraming,
                            "A possible next message lacks preceding framing; the current record and remainder need review.");
                    pending = new Buffer(limits.MaximumRecordBytes);
                    Append(pending, prefix, candidateOffset);
                    pendingEnvelopeLength = await ReadEnvelopeAsync(pending, candidateOffset, cancellationToken);
                    pendingBodyOffset = await ReadHeadersAsync(pending, candidateOffset,
                        pendingEnvelopeLength, true, cancellationToken);
                    break;
                }
                Append(record, prefix.AsSpan(0, count), checked(nextOffset + record.Count));
                if (prefix[count - 1] != (byte)'\n' &&
                    !await AppendLineAsync(record, limits.MaximumRecordBytes, nextOffset,
                        ThunderbirdMboxHeldReason.RecordLimit, cancellationToken))
                {
                    ended = true;
                    break;
                }
            }

            var framing = ClosingFramingLength(record.Bytes.AsSpan(bodyOffset, record.Count - bodyOffset));
            var followingOffset = checked(nextOffset + record.Count);
            cancellationToken.ThrowIfCancellationRequested();
            var result = new OwnedThunderbirdMboxRecord(record.Bytes, record.Count, envelopeLength,
                bodyOffset, framing, nextOffset, ended, cancellationToken);
            record.Relinquish();
            nextOffset = followingOffset;
            succeeded = true;
            return result;
        }
        finally
        {
            record?.Dispose();
            if (!succeeded) ClearBuffers();
            Interlocked.Exchange(ref state, succeeded ? 0 : 3);
        }
    }

    private async Task<int> ReadEnvelopeAsync(Buffer record, long offset, CancellationToken cancellationToken)
    {
        if (!await AppendLineAsync(record, limits.MaximumEnvelopeBytes, offset,
                ThunderbirdMboxHeldReason.EnvelopeLimit, cancellationToken))
            throw Held(offset, ThunderbirdMboxHeldReason.UnterminatedEnvelope,
                "The MBOX envelope has no terminating LF.");
        return record.Count;
    }

    private async Task<int> ReadHeadersAsync(Buffer record, long offset, int envelopeLength,
        bool validateCandidate, CancellationToken cancellationToken)
    {
        var maximumEnd = (int)Math.Min(limits.MaximumRecordBytes,
            (long)envelopeLength + limits.MaximumHeaderLookaheadBytes);
        var firstNameOffset = -1;
        var firstNameLength = 0;
        var twoDistinctNames = false;
        while (true)
        {
            var lineStart = record.Count;
            if (!await AppendLineAsync(record, maximumEnd, offset,
                    ThunderbirdMboxHeldReason.HeaderLookaheadLimit, cancellationToken))
                throw Held(checked(offset + record.Count), ThunderbirdMboxHeldReason.MissingHeaderSeparator,
                    "The message headers have no terminating empty line.");
            var contentLength = record.Count - lineStart - 1;
            if (contentLength > 0 && record.Bytes[lineStart + contentLength - 1] == (byte)'\r') contentLength--;
            if (contentLength == 0)
            {
                if (validateCandidate && !twoDistinctNames)
                    throw Held(offset, ThunderbirdMboxHeldReason.InvalidCandidateHeaders,
                        "A possible message boundary does not have two distinct valid header fields.");
                return record.Count;
            }
            if (validateCandidate)
            {
                var fieldLength = ValidateHeaderLine(record.Bytes.AsSpan(lineStart, contentLength),
                    firstNameOffset >= 0, cancellationToken);
                if (fieldLength < 0)
                    throw Held(checked(offset + lineStart), ThunderbirdMboxHeldReason.InvalidCandidateHeaders,
                        "A possible message boundary has malformed header lines.");
                if (fieldLength > 0)
                {
                    if (firstNameOffset < 0) { firstNameOffset = lineStart; firstNameLength = fieldLength; }
                    else if (!SameAsciiName(record.Bytes.AsSpan(firstNameOffset, firstNameLength),
                                 record.Bytes.AsSpan(lineStart, fieldLength), cancellationToken)) twoDistinctNames = true;
                }
            }
        }
    }

    // Returns zero for continuation, positive name length for a field, -1 invalid.
    private static int ValidateHeaderLine(ReadOnlySpan<byte> line, bool hasPreviousField,
        CancellationToken cancellationToken)
    {
        for (var index = 0; index < line.Length; index++)
        {
            if ((index & 32767) == 0) cancellationToken.ThrowIfCancellationRequested();
            var value = line[index];
            if ((value < 32 && value != 9) || value == 127) return -1;
        }
        if (line[0] is 32 or 9) return hasPreviousField ? 0 : -1;
        var colon = line.IndexOf((byte)':');
        if (colon <= 0) return -1;
        for (var i = 0; i < colon; i++)
        {
            if ((i & 32767) == 0) cancellationToken.ThrowIfCancellationRequested();
            if (line[i] < 33 || line[i] > 126) return -1;
        }
        return colon;
    }

    private static bool SameAsciiName(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right,
        CancellationToken cancellationToken)
    {
        if (left.Length != right.Length) return false;
        for (var i = 0; i < left.Length; i++)
        {
            if ((i & 32767) == 0) cancellationToken.ThrowIfCancellationRequested();
            var a = left[i]; var b = right[i];
            if (a is >= 65 and <= 90) a += 32;
            if (b is >= 65 and <= 90) b += 32;
            if (a != b) return false;
        }
        return true;
    }

    private async Task<bool> AppendLineAsync(Buffer record, int maximumEnd, long offset,
        ThunderbirdMboxHeldReason limitReason, CancellationToken cancellationToken)
    {
        while (await EnsureInputAsync(cancellationToken))
        {
            var lf = input.AsSpan(inputStart, inputEnd - inputStart).IndexOf((byte)'\n');
            var count = lf < 0 ? inputEnd - inputStart : lf + 1;
            if (record.Count > maximumEnd - count)
                throw Held(checked(offset + maximumEnd),
                    maximumEnd == limits.MaximumRecordBytes ? ThunderbirdMboxHeldReason.RecordLimit : limitReason,
                    "The encoded record, envelope or header lookahead exceeds its configured byte limit.");
            Append(record, input.AsSpan(inputStart, count), checked(offset + record.Count));
            inputStart += count;
            if (lf >= 0) return true;
        }
        return false;
    }

    private void Append(Buffer record, ReadOnlySpan<byte> bytes, long offset)
    {
        if (bytes.Length > limits.MaximumRecordBytes - record.Count)
            throw Held(checked(offset + limits.MaximumRecordBytes - record.Count),
                ThunderbirdMboxHeldReason.RecordLimit, "The encoded record exceeds its byte limit.");
        record.Append(bytes);
    }

    private async ValueTask<int> ReadPrefixAsync(CancellationToken cancellationToken)
    {
        var count = 0;
        while (count < prefix.Length && await EnsureInputAsync(cancellationToken))
        {
            var value = input[inputStart++];
            prefix[count++] = value;
            if (value == (byte)'\n') break;
        }
        return count;
    }

    private async ValueTask<bool> EnsureInputAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (inputStart < inputEnd) return true;
        if (sourceEnded) return false;
        inputStart = 0;
        inputEnd = await source.ReadAsync(input.AsMemory(), cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        sourceEnded = inputEnd == 0;
        return !sourceEnded;
    }

    private ThunderbirdMboxHeldException Held(long ambiguityOffset, ThunderbirdMboxHeldReason reason,
        string message) => new(nextOffset, ambiguityOffset, reason, message);

    private static int ClosingFramingLength(ReadOnlySpan<byte> body)
    {
        if (body.IsEmpty || body[^1] != (byte)'\n') return 0;
        if (body.Length == 1 || body[^2] == (byte)'\n') return 1;
        if (body[^2] == (byte)'\r' && (body.Length == 2 || body[^3] == (byte)'\n')) return 2;
        return 0;
    }

    private void ClearBuffers()
    {
        CryptographicOperations.ZeroMemory(input);
        CryptographicOperations.ZeroMemory(prefix);
        pending?.Dispose();
        pending = null;
    }

    public void Dispose()
    {
        while (true)
        {
            var observed = Volatile.Read(ref state);
            if (observed == 2) return;
            if (observed == 1) throw new InvalidOperationException("Await the active MBOX read before disposing its reader.");
            if (Interlocked.CompareExchange(ref state, 2, observed) != observed) continue;
            ClearBuffers();
            return;
        }
    }

    private sealed class Buffer(int maximumBytes) : IDisposable
    {
        private byte[] bytes = [];
        public byte[] Bytes => bytes;
        public int Count { get; private set; }

        public void Append(ReadOnlySpan<byte> value)
        {
            var needed = checked(Count + value.Length);
            if (needed > bytes.Length)
            {
                var capacity = (int)Math.Min(maximumBytes, Math.Max(needed, Math.Max(256L, bytes.LongLength * 2)));
                var replacement = new byte[capacity];
                bytes.AsSpan(0, Count).CopyTo(replacement);
                CryptographicOperations.ZeroMemory(bytes);
                bytes = replacement;
            }
            value.CopyTo(bytes.AsSpan(Count));
            Count = needed;
        }

        public void Relinquish() => bytes = [];
        public void Dispose() => CryptographicOperations.ZeroMemory(bytes);
    }
}
