using System.Security.Cryptography;

namespace Tapal.Mime;

/// <summary>
/// Reads explicitly selected quoting and strict framing contracts without decoding
/// text, inferring a dialect, or interpreting Content-Length. The source is borrowed
/// and stays open. Reads begin at its current position and may read ahead up to
/// 32 KiB plus a five-byte envelope prefix beyond a returned record. Do not access
/// the source until the reader is disposed.
/// Disposal does not rewind read-ahead. Concurrent reads and disposal during a read
/// are rejected. After any read failure/cancellation the reader cannot be reused.
/// Returned records are independent, caller-owned, and survive reader disposal.
/// </summary>
public sealed class ByteMboxReader : IDisposable
{
    private readonly Stream source;
    private readonly MboxDialect dialect;
    private readonly MboxReaderLimits limits;
    private readonly byte[] input = new byte[32 * 1024];
    private readonly byte[] prefix = new byte[5];
    private int inputStart;
    private int inputEnd;
    private bool sourceEnded;
    private bool nextEnvelopePrefix;
    private bool ended;
    private long nextOffset;
    // 0 idle, 1 reading, 2 disposed, 3 failed. This guards reader operations,
    // not external concurrent mutation or access to the borrowed source.
    private int state;

    public ByteMboxReader(Stream source, MboxDialect dialect, MboxFraming framing, MboxReaderLimits limits)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(limits);
        if (!source.CanRead) throw new ArgumentException("A readable MBOX source is required.", nameof(source));
        if (dialect is not MboxDialect.MboxRd and not MboxDialect.MboxO)
            throw new ArgumentOutOfRangeException(nameof(dialect));
        if (framing != MboxFraming.RequireTrailingEmptyLine)
            throw new ArgumentOutOfRangeException(nameof(framing));
        limits.Validate();
        this.source = source;
        this.dialect = dialect;
        this.limits = limits;
    }

    /// <summary>
    /// Returns null only at a clean empty-mailbox/end-of-mailbox boundary. Any bare
    /// From-space at an LF line start begins the next envelope; no date/header
    /// lookahead or malformed Thunderbird recovery heuristic is applied. Missing
    /// initial envelope, incomplete envelope, missing closing framing, and limit
    /// violations throw InvalidDataException without returning a partial record.
    /// </summary>
    public Task<OwnedMboxRecord?> ReadNextAsync(CancellationToken cancellationToken)
    {
        var previous = Interlocked.CompareExchange(ref state, 1, 0);
        ObjectDisposedException.ThrowIf(previous == 2, this);
        if (previous == 1) throw new InvalidOperationException("A MBOX read is already in progress.");
        if (previous == 3) throw new InvalidOperationException("A failed MBOX reader cannot be reused.");
        return ReadCoreAsync(cancellationToken);
    }

    private async Task<OwnedMboxRecord?> ReadCoreAsync(CancellationToken cancellationToken)
    {
        var succeeded = false;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (ended) { succeeded = true; return null; }
            using var record = new RecordBuffer(limits.MaximumRecordBytes);
            if (nextEnvelopePrefix)
            {
                record.Append("From "u8);
                nextEnvelopePrefix = false;
            }
            else
            {
                var count = await ReadPrefixAsync(cancellationToken);
                if (count == 0) { ended = true; succeeded = true; return null; }
                if (count != 5 || !prefix.AsSpan().SequenceEqual("From "u8))
                    throw new InvalidDataException("MBOX input must begin with a From-space envelope; preambles are unsupported.");
                record.Append(prefix);
            }
            if (!await AppendLineRemainderAsync(record, limits.MaximumEnvelopeBytes, cancellationToken))
                throw new InvalidDataException("The MBOX envelope has no terminating LF.");
            var envelopeLength = record.Count;

            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var count = await ReadPrefixAsync(cancellationToken);
                if (count == 0) { ended = true; break; }
                if (count == 5 && prefix.AsSpan().SequenceEqual("From "u8))
                {
                    nextEnvelopePrefix = true;
                    break;
                }
                record.Append(prefix.AsSpan(0, count));
                if (prefix[count - 1] == (byte)'\n') continue;
                if (!await AppendLineRemainderAsync(record, limits.MaximumRecordBytes, cancellationToken))
                {
                    ended = true;
                    break;
                }
            }

            var framingLength = ClosingFramingLength(record.Bytes.AsSpan(envelopeLength, record.Count - envelopeLength));
            if (framingLength == 0)
                throw new InvalidDataException("The MBOX record lacks its required closing empty LF or CRLF line.");
            var followingOffset = checked(nextOffset + record.Count);
            cancellationToken.ThrowIfCancellationRequested();
            var result = new OwnedMboxRecord(record.Bytes, record.Count, envelopeLength, framingLength,
                dialect, nextOffset, ended, cancellationToken);
            record.Relinquish();
            nextOffset = followingOffset;
            succeeded = true;
            return result;
        }
        finally
        {
            if (!succeeded)
            {
                CryptographicOperations.ZeroMemory(input);
                CryptographicOperations.ZeroMemory(prefix);
            }
            Interlocked.Exchange(ref state, succeeded ? 0 : 3);
        }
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

    private async Task<bool> AppendLineRemainderAsync(RecordBuffer record, int maximumBytes,
        CancellationToken cancellationToken)
    {
        while (await EnsureInputAsync(cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var lf = input.AsSpan(inputStart, inputEnd - inputStart).IndexOf((byte)'\n');
            var count = lf < 0 ? inputEnd - inputStart : lf + 1;
            if (record.Count > maximumBytes - count)
                throw new InvalidDataException("The encoded MBOX record or envelope exceeds its byte limit.");
            record.Append(input.AsSpan(inputStart, count));
            inputStart += count;
            if (lf >= 0) return true;
        }
        return false;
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

    private static int ClosingFramingLength(ReadOnlySpan<byte> payload)
    {
        if (payload.IsEmpty || payload[^1] != (byte)'\n') return 0;
        if (payload.Length == 1 || payload[^2] == (byte)'\n') return 1;
        if (payload[^2] == (byte)'\r' && (payload.Length == 2 || payload[^3] == (byte)'\n')) return 2;
        return 0;
    }

    public void Dispose()
    {
        while (true)
        {
            var observed = Volatile.Read(ref state);
            if (observed == 2) return;
            if (observed == 1) throw new InvalidOperationException("Await the active MBOX read before disposing its reader.");
            if (Interlocked.CompareExchange(ref state, 2, observed) != observed) continue;
            CryptographicOperations.ZeroMemory(input);
            CryptographicOperations.ZeroMemory(prefix);
            return;
        }
    }

    private sealed class RecordBuffer(int maximumBytes) : IDisposable
    {
        private byte[] bytes = [];
        public byte[] Bytes => bytes;
        public int Count { get; private set; }

        public void Append(ReadOnlySpan<byte> value)
        {
            if (value.Length > maximumBytes - Count)
                throw new InvalidDataException("The encoded MBOX record exceeds its byte limit.");
            var needed = Count + value.Length;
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
