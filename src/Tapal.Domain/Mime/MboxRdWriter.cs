using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Tapal.Core.Mime;

/// <summary>
/// Writes the named mboxrd variant: an ASCII/LF envelope, byte-preserved MIME
/// with one added quote on every ^>*From line, and one framing blank line.
/// A missing final LF is added and reported; that normalization is not reversible.
/// The destination and source buffer remain owned by the caller.
/// </summary>
public static class MboxRdWriter
{
    private static readonly byte[] Quote = [(byte)'>'];
    private static readonly byte[] LineFeed = [(byte)'\n'];

    public static async Task<bool> WriteMessageAsync(Stream destination, ReadOnlyMemory<byte> rawMime,
        string envelopeSender, DateTimeOffset date, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentNullException.ThrowIfNull(envelopeSender);
        if (!destination.CanWrite) throw new ArgumentException("A writable MBOX destination is required.", nameof(destination));
        cancellationToken.ThrowIfCancellationRequested();
        var utc = date.ToUniversalTime();
        // asctime uses a space-padded day, with a fixed-width invariant timestamp.
        var timestamp = utc.ToString("ddd MMM ", CultureInfo.InvariantCulture) +
            utc.Day.ToString(CultureInfo.InvariantCulture).PadLeft(2) +
            utc.ToString(" HH:mm:ss yyyy", CultureInfo.InvariantCulture);
        var envelope = Encoding.ASCII.GetBytes($"From {SenderToken(envelopeSender)} {timestamp}\n");
        try { await destination.WriteAsync(envelope, cancellationToken); }
        finally { CryptographicOperations.ZeroMemory(envelope); }

        var copyStart = 0;
        var lineStart = 0;
        while (lineStart < rawMime.Length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (NeedsQuote(rawMime.Span[lineStart..]))
            {
                await WriteRangeAsync(destination, rawMime[copyStart..lineStart], cancellationToken);
                await destination.WriteAsync(Quote, cancellationToken);
                copyStart = lineStart;
            }
            var newline = rawMime.Span[lineStart..].IndexOf((byte)'\n');
            if (newline < 0) break;
            lineStart += newline + 1;
        }
        await WriteRangeAsync(destination, rawMime[copyStart..], cancellationToken);

        var addedFinalLineFeed = rawMime.IsEmpty || rawMime.Span[^1] != (byte)'\n';
        if (addedFinalLineFeed) await destination.WriteAsync(LineFeed, cancellationToken);
        await destination.WriteAsync(LineFeed, cancellationToken);
        return addedFinalLineFeed;
    }

    private static bool NeedsQuote(ReadOnlySpan<byte> line)
    {
        var prefixLength = line.IndexOfAnyExcept((byte)'>');
        return prefixLength >= 0 && line[prefixLength..].StartsWith("From "u8);
    }

    private static async Task WriteRangeAsync(Stream destination, ReadOnlyMemory<byte> bytes,
        CancellationToken cancellationToken)
    {
        const int chunkSize = 64 * 1024;
        for (var offset = 0; offset < bytes.Length;)
        {
            var length = Math.Min(chunkSize, bytes.Length - offset);
            await destination.WriteAsync(bytes.Slice(offset, length), cancellationToken);
            offset += length;
        }
    }

    private static string SenderToken(string value)
    {
        var candidate = value.Trim();
        var open = candidate.LastIndexOf('<');
        var close = candidate.LastIndexOf('>');
        if (open >= 0 && close > open) candidate = candidate[(open + 1)..close];
        candidate = candidate.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? string.Empty;
        if (candidate.Length == 0) return "MAILER-DAEMON";
        // This is generated envelope metadata, not the original MIME From field.
        // Enforce a single ASCII token; never let controls create another record.
        return new string(candidate.Select(c => c is >= '!' and <= '~' ? c : '-').ToArray());
    }
}
