using System.Security.Cryptography;

namespace Tapal.Mime;

/// <summary>A selected interpretation, never a guess based on a filename.</summary>
public enum MboxImportPolicy
{
    StrictMboxRdV1 = 1,
    StrictMboxOV1 = 2,
    ThunderbirdConservativeV1 = 3
}

public enum MboxImportWarning
{
    MboxOQuoteAmbiguity,
    MissingFinalFraming
}

public sealed record MboxImportOptions(
    MboxImportPolicy Policy,
    MimeImportLimits MimeLimits,
    MboxReaderLimits WireLimits,
    int MaximumThunderbirdHeaderBytes)
{
    public bool IncludeCleaningEvidence { get; init; }

    public static MboxImportOptions ForLocalFile(MboxImportPolicy policy) => new(
        policy, MimeImportLimits.LocalFileDefault,
        new MboxReaderLimits(96 * 1024 * 1024, 8 * 1024), 64 * 1024);
}

/// <summary>
/// Adapts explicitly selected MBOX wire interpretation to the owned MIME parser.
/// Borrows the source and leaves it open. Await a read before another read or
/// disposal; dispose every returned document separately. A failed read faults
/// this reader, preventing continuation from an uncertain source position.
/// </summary>
public sealed class MboxImportReader : IDisposable
{
    private readonly MboxImportOptions options;
    private readonly ByteMboxReader? strict;
    private readonly ThunderbirdMboxReader? thunderbird;
    private long nextRecordOffset;
    // 0 idle, 1 reading, 2 disposed, 3 faulted.
    private int state;

    /// <summary>
    /// Start of the first record not yet returned, relative to the source's
    /// initial position. On failure this remains the held remainder's start;
    /// it is not permission to resume a changed source or a failed reader.
    /// </summary>
    public long NextRecordOffset => Volatile.Read(ref nextRecordOffset);

    public MboxImportReader(Stream source, MboxImportOptions options)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(options.MimeLimits);
        ArgumentNullException.ThrowIfNull(options.WireLimits);
        options.MimeLimits.Validate();
        options.WireLimits.Validate();
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.MaximumThunderbirdHeaderBytes);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(
            options.MaximumThunderbirdHeaderBytes, options.WireLimits.MaximumRecordBytes);
        this.options = options;
        switch (options.Policy)
        {
            case MboxImportPolicy.StrictMboxRdV1:
            case MboxImportPolicy.StrictMboxOV1:
                strict = new ByteMboxReader(source,
                    options.Policy == MboxImportPolicy.StrictMboxRdV1 ? MboxDialect.MboxRd : MboxDialect.MboxO,
                    MboxFraming.RequireTrailingEmptyLine, options.WireLimits);
                break;
            case MboxImportPolicy.ThunderbirdConservativeV1:
                thunderbird = new ThunderbirdMboxReader(source, new ThunderbirdMboxReaderLimits(
                    options.WireLimits.MaximumRecordBytes, options.WireLimits.MaximumEnvelopeBytes,
                    options.MaximumThunderbirdHeaderBytes));
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(options), "Select a supported MBOX interpretation.");
        }
    }

    public Task<OwnedMboxImportDocument?> ReadNextAsync(CancellationToken cancellationToken)
    {
        var previous = Interlocked.CompareExchange(ref state, 1, 0);
        ObjectDisposedException.ThrowIf(previous == 2, this);
        if (previous == 1) throw new InvalidOperationException("A MBOX import read is already in progress.");
        if (previous == 3) throw new InvalidOperationException("The failed MBOX import reader cannot be reused.");
        return ReadCoreAsync(cancellationToken);
    }

    private async Task<OwnedMboxImportDocument?> ReadCoreAsync(CancellationToken cancellationToken)
    {
        IDisposable? record = null;
        OwnedMimeImportDocument? mime = null;
        var transferred = false;
        var succeeded = false;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            Func<Stream, CancellationToken, Task> copyWire;
            Func<Stream, CancellationToken, Task> copyMime;
            long offset;
            int encodedLength;
            int decodedLength;
            bool endedAtEof;
            var warnings = new List<MboxImportWarning>(1);
            if (strict is not null)
            {
                var value = await strict.ReadNextAsync(cancellationToken);
                if (value is null) { succeeded = true; return null; }
                record = value;
                copyWire = value.CopyOriginalRecordToAsync;
                copyMime = value.CopyDecodedMimeToAsync;
                offset = value.SourceOffset;
                encodedLength = value.EncodedLength;
                decodedLength = value.DecodedMimeLength;
                endedAtEof = value.EndedAtEndOfFile;
                if (value.HasMboxoQuoteAmbiguity) warnings.Add(MboxImportWarning.MboxOQuoteAmbiguity);
            }
            else
            {
                var value = await thunderbird!.ReadNextAsync(cancellationToken);
                if (value is null) { succeeded = true; return null; }
                record = value;
                copyWire = value.CopyOriginalRecordToAsync;
                copyMime = value.CopyDecodedMimeToAsync;
                offset = value.SourceOffset;
                encodedLength = value.EncodedLength;
                decodedLength = value.DecodedMimeLength;
                endedAtEof = value.EndedAtEndOfFile;
                if (value.MissingFinalFraming) warnings.Add(MboxImportWarning.MissingFinalFraming);
            }

            if (decodedLength <= 0 || decodedLength > options.MimeLimits.MaximumRawBytes)
                throw new InvalidDataException("The decoded MBOX message is empty or exceeds the MIME input limit.");
            string wireFingerprint;
            using (var hash = new WireHashStream())
            {
                await copyWire(hash, cancellationToken);
                if (hash.BytesWritten != encodedLength)
                    throw new InvalidDataException("The MBOX wire length changed during capture.");
                wireFingerprint = "mbox-wire-v1:sha256:" + hash.Finish();
            }
            var raw = new byte[decodedLength];
            try
            {
                using (var destination = new MemoryStream(raw, writable: true))
                {
                    await copyMime(destination, cancellationToken);
                    if (destination.Position != decodedLength)
                        throw new InvalidDataException("The decoded MBOX length changed during capture.");
                }
                mime = await (options.IncludeCleaningEvidence
                    ? ByteMimeParser.ParseWithIngestionCleaningEvidenceAsync(raw, options.MimeLimits, cancellationToken)
                    : ByteMimeParser.ParseAsync(raw, options.MimeLimits, cancellationToken));
            }
            finally { CryptographicOperations.ZeroMemory(raw); }

            cancellationToken.ThrowIfCancellationRequested();
            var result = new OwnedMboxImportDocument(record, copyWire, mime, options.Policy,
                offset, encodedLength, wireFingerprint, endedAtEof, Array.AsReadOnly(warnings.ToArray()));
            Volatile.Write(ref nextRecordOffset, checked(offset + encodedLength));
            transferred = true;
            succeeded = true;
            return result;
        }
        finally
        {
            try
            {
                if (!transferred)
                {
                    try { mime?.Dispose(); }
                    finally { record?.Dispose(); }
                }
            }
            finally { Interlocked.Exchange(ref state, succeeded ? 0 : 3); }
        }
    }

    public void Dispose()
    {
        while (true)
        {
            var observed = Volatile.Read(ref state);
            if (observed == 2) return;
            if (observed == 1) throw new InvalidOperationException("Await the active MBOX import read before disposal.");
            if (Interlocked.CompareExchange(ref state, 2, observed) != observed) continue;
            try { strict?.Dispose(); }
            finally { thunderbird?.Dispose(); }
            return;
        }
    }

    private sealed class WireHashStream : Stream
    {
        private readonly IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        public long BytesWritten { get; private set; }
        public string Finish() => Convert.ToHexStringLower(hash.GetHashAndReset());
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => BytesWritten;
        public override long Position { get => BytesWritten; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));
        public override void Write(ReadOnlySpan<byte> buffer)
        {
            hash.AppendData(buffer);
            BytesWritten = checked(BytesWritten + buffer.Length);
        }
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Write(buffer.Span);
            return ValueTask.CompletedTask;
        }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            if (disposing) hash.Dispose();
            base.Dispose(disposing);
        }
    }
}
