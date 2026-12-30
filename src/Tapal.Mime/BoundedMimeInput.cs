using System.Security.Cryptography;

namespace Tapal.Mime;

/// <summary>
/// Reads one bounded MIME payload from the current position of a borrowed stream.
/// The stream stays open, is never rewound and need not support seeking. On failure
/// or cancellation its position reflects the bytes already consumed. The returned
/// document owns its buffers and must be disposed by the caller.
/// </summary>
public static class BoundedMimeInput
{
    private const int ChunkSize = 32 * 1024;
    private const int MaximumEmlxLengthDigits = 10;

    /// <summary>
    /// Reads through EOF without text decoding or newline normalization. Detecting
    /// oversize input consumes at most one byte beyond MaximumRawBytes. Empty input
    /// follows ByteMimeParser's diagnostic policy; it is not silently discarded.
    /// </summary>
    public static Task<OwnedMimeImportDocument> ReadEmlAsync(
        Stream source, MimeImportLimits limits, CancellationToken cancellationToken) =>
        ReadEmlAsync(source, limits, cancellationToken, includeCleaningEvidence: false);

    public static async Task<OwnedMimeImportDocument> ReadEmlAsync(
        Stream source, MimeImportLimits limits, CancellationToken cancellationToken,
        bool includeCleaningEvidence)
    {
        Validate(source, limits, cancellationToken);
        var raw = await ReadToEndBoundedAsync(source, limits.MaximumRawBytes, cancellationToken);
        try
        {
            return await (includeCleaningEvidence
                ? ByteMimeParser.ParseWithIngestionCleaningEvidenceAsync(raw, limits, cancellationToken)
                : ByteMimeParser.ParseAsync(raw, limits, cancellationToken));
        }
        finally
        {
            // The parser takes its own snapshot. Never expose this input buffer.
            CryptographicOperations.ZeroMemory(raw);
        }
    }

    /// <summary>
    /// Reads 1-10 ASCII decimal digits followed by LF or CRLF, then exactly the
    /// declared MIME payload bytes. The decimal-prefix cap is a resource policy,
    /// separate from MaximumRawBytes; excess leading zeroes are rejected too.
    /// Trailing EMLX metadata is permitted but not read, parsed or validated. On
    /// success the stream is positioned at the first byte after the MIME payload.
    /// </summary>
    public static Task<OwnedMimeImportDocument> ReadEmlxAsync(
        Stream source, MimeImportLimits limits, CancellationToken cancellationToken) =>
        ReadEmlxAsync(source, limits, cancellationToken, includeCleaningEvidence: false);

    public static async Task<OwnedMimeImportDocument> ReadEmlxAsync(
        Stream source, MimeImportLimits limits, CancellationToken cancellationToken,
        bool includeCleaningEvidence)
    {
        Validate(source, limits, cancellationToken);
        var length = await ReadEmlxLengthAsync(source, limits.MaximumRawBytes, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        var raw = new byte[length];
        try
        {
            try
            {
                await source.ReadExactlyAsync(raw.AsMemory(), cancellationToken);
            }
            catch (EndOfStreamException exception)
            {
                cancellationToken.ThrowIfCancellationRequested();
                throw new InvalidDataException("The EMLX MIME payload is shorter than its declared length.", exception);
            }
            cancellationToken.ThrowIfCancellationRequested();
            return await (includeCleaningEvidence
                ? ByteMimeParser.ParseWithIngestionCleaningEvidenceAsync(raw, limits, cancellationToken)
                : ByteMimeParser.ParseAsync(raw, limits, cancellationToken));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(raw);
        }
    }

    private static void Validate(Stream source, MimeImportLimits limits, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(limits);
        limits.Validate();
        cancellationToken.ThrowIfCancellationRequested();
        if (!source.CanRead) throw new ArgumentException("The MIME input stream must be readable.", nameof(source));
    }

    private static async Task<int> ReadEmlxLengthAsync(
        Stream source, int maximumRawBytes, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var next = new byte[1];
        var digits = 0;
        var length = 0;
        var needsLineFeed = false;
        try
        {
            // At most twelve one-byte reads avoid reading ahead into payload or
            // metadata on nonseekable streams. Payload reads are buffered.
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var count = await source.ReadAsync(next.AsMemory(), cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                if (count == 0)
                    throw new InvalidDataException("The EMLX file has no complete length-prefix line.");
                var value = next[0];
                if (needsLineFeed)
                {
                    if (value != '\n')
                        throw new InvalidDataException("The EMLX length-prefix CR must be followed by LF.");
                    return length;
                }
                if (value is (byte)'\r' or (byte)'\n')
                {
                    if (digits == 0) throw new InvalidDataException("The EMLX length prefix is empty.");
                    if (value == '\n') return length;
                    needsLineFeed = true;
                    continue;
                }
                if (value < '0' || value > '9')
                    throw new InvalidDataException("The EMLX length prefix must contain only ASCII decimal digits.");
                if (digits == MaximumEmlxLengthDigits)
                    throw new InvalidDataException("The EMLX length prefix exceeds the 10-digit resource limit.");
                digits++;
                var digit = value - '0';
                if (length > maximumRawBytes / 10 ||
                    (length == maximumRawBytes / 10 && digit > maximumRawBytes % 10))
                    throw new InvalidDataException("The declared EMLX MIME payload exceeds the raw-byte limit.");
                length = length * 10 + digit;
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(next);
        }
    }

    private static async Task<byte[]> ReadToEndBoundedAsync(
        Stream source, int maximumBytes, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var chunks = new List<byte[]>();
        var probe = new byte[1];
        byte[]? result = null;
        var length = 0;
        var ended = false;
        try
        {
            while (length < maximumBytes && !ended)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var chunk = new byte[Math.Min(ChunkSize, maximumBytes - length)];
                chunks.Add(chunk);
                var filled = 0;
                while (filled < chunk.Length)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var count = await source.ReadAsync(chunk.AsMemory(filled), cancellationToken);
                    cancellationToken.ThrowIfCancellationRequested();
                    if (count == 0)
                    {
                        ended = true;
                        break;
                    }
                    filled += count;
                    length += count;
                }
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (!ended)
            {
                var count = await source.ReadAsync(probe.AsMemory(), cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                if (count != 0) throw new InvalidDataException("The EML document exceeds the raw-byte limit.");
            }
            cancellationToken.ThrowIfCancellationRequested();
            result = new byte[length];
            var offset = 0;
            foreach (var chunk in chunks)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var count = Math.Min(chunk.Length, length - offset);
                Buffer.BlockCopy(chunk, 0, result, offset, count);
                offset += count;
            }
            cancellationToken.ThrowIfCancellationRequested();
            return result;
        }
        catch
        {
            if (result is not null) CryptographicOperations.ZeroMemory(result);
            throw;
        }
        finally
        {
            foreach (var chunk in chunks) CryptographicOperations.ZeroMemory(chunk);
            CryptographicOperations.ZeroMemory(probe);
        }
    }
}
