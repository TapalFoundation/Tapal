using System.Security.Cryptography;
using MimeKit;

namespace Tapal.Mime;

internal static class MimeTransferDecoder
{
    private const int BufferSize = 32 * 1024;

    // The source belongs to the caller. The returned bytes belong to the caller,
    // which must clear them when finished with the decoded MIME content.
    internal static async Task<byte[]> DecodeAsync(
        Stream source, ContentEncoding encoding, int maximumBytes, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentOutOfRangeException.ThrowIfNegative(maximumBytes);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maximumBytes, Array.MaxLength);
        ct.ThrowIfCancellationRequested();
        if (!source.CanSeek)
            throw new NotSupportedException("MIME transfer decoding requires a seekable source stream.");
        if (encoding is not (ContentEncoding.Default or ContentEncoding.SevenBit or
            ContentEncoding.EightBit or ContentEncoding.Binary or ContentEncoding.Base64 or
            ContentEncoding.QuotedPrintable))
            throw new NotSupportedException($"MIME transfer encoding '{encoding}' is not supported.");

        var originalPosition = source.Position;
        var input = new byte[BufferSize];
        var output = new DecodedBuffer(maximumBytes);
        var decoder = new Decoder(encoding, maximumBytes, ct);
        byte[]? result = null;
        try
        {
            try
            {
                source.Position = 0;
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    var count = await source.ReadAsync(input.AsMemory(), ct).ConfigureAwait(false);
                    if (count == 0) break;
                    for (var index = 0; index < count; index++) decoder.Accept(input[index], output);
                }

                ct.ThrowIfCancellationRequested();
                decoder.Complete();
                result = output.ToArray(ct);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(input);
                output.Dispose();
                decoder.Clear();
                source.Position = originalPosition;
            }

            return result!;
        }
        catch
        {
            // Position restoration can itself fail after the result was made.
            if (result is not null) CryptographicOperations.ZeroMemory(result);
            throw;
        }
    }

    private sealed class Decoder(ContentEncoding encoding, int maximumBytes, CancellationToken ct)
    {
        private int count;
        private int first;
        private int second;
        private int third;
        private bool needsSecondPadding;
        private bool finished;
        private DecodedBuffer? whitespace;
        private bool whitespaceOverflow;

        public void Accept(byte value, DecodedBuffer output)
        {
            switch (encoding)
            {
                case ContentEncoding.Base64:
                    AcceptBase64(value, output);
                    break;
                case ContentEncoding.QuotedPrintable:
                    AcceptQuotedPrintable(value, output);
                    break;
                default:
                    if (encoding == ContentEncoding.SevenBit && value > 127)
                        throw new FormatException("Invalid MIME 7bit content: a high-bit byte was present.");
                    output.Append(value);
                    break;
            }
        }

        private void AcceptBase64(byte value, DecodedBuffer output)
        {
            if (value is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n') return;
            if (finished) throw InvalidBase64();
            if (needsSecondPadding)
            {
                if (value != '=') throw InvalidBase64();
                needsSecondPadding = false;
                finished = true;
                return;
            }

            if (value == '=')
            {
                if (count == 2 && (second & 15) == 0)
                {
                    output.Append((byte)((first << 2) | (second >> 4)));
                    needsSecondPadding = true;
                }
                else if (count == 3 && (third & 3) == 0)
                {
                    output.Append((byte)((first << 2) | (second >> 4)));
                    output.Append((byte)(((second & 15) << 4) | (third >> 2)));
                    finished = true;
                }
                else throw InvalidBase64();
                count = 0;
                return;
            }

            var digit = value switch
            {
                >= (byte)'A' and <= (byte)'Z' => value - 'A',
                >= (byte)'a' and <= (byte)'z' => value - 'a' + 26,
                >= (byte)'0' and <= (byte)'9' => value - '0' + 52,
                (byte)'+' => 62,
                (byte)'/' => 63,
                _ => -1
            };
            if (digit < 0) throw InvalidBase64();
            switch (count++)
            {
                case 0: first = digit; break;
                case 1: second = digit; break;
                case 2: third = digit; break;
                default:
                    output.Append((byte)((first << 2) | (second >> 4)));
                    output.Append((byte)(((second & 15) << 4) | (third >> 2)));
                    output.Append((byte)(((third & 3) << 6) | digit));
                    count = 0;
                    break;
            }
        }

        private void AcceptQuotedPrintable(byte value, DecodedBuffer output)
        {
            switch (count)
            {
                case 0:
                    if (value is (byte)' ' or (byte)'\t')
                    {
                        // Delay transport padding until a non-padding byte proves
                        // it is content. Oversized trailing runs need no allocation
                        // beyond the remaining decoded allowance.
                        if ((whitespace?.Length ?? 0) < output.Remaining)
                            (whitespace ??= new DecodedBuffer(output.Remaining)).Append(value);
                        else whitespaceOverflow = true;
                    }
                    else if (value is (byte)'\r' or (byte)'\n')
                    {
                        ClearWhitespace();
                        if (value == '\r') count = 4;
                        else output.Append(value);
                    }
                    else
                    {
                        if (value < 33 || value > 126) throw InvalidQuotedPrintable();
                        FlushWhitespace(output);
                        if (value == '=') count = 1;
                        else output.Append(value);
                    }
                    break;
                case 1:
                    if (value == '\n') count = 0;
                    else if (value == '\r') count = 2;
                    else if (value is (byte)' ' or (byte)'\t') count = 5;
                    else
                    {
                        first = Hex(value);
                        if (first < 0) throw InvalidQuotedPrintable();
                        count = 3;
                    }
                    break;
                case 2:
                    if (value != '\n') throw InvalidQuotedPrintable();
                    count = 0;
                    break;
                case 3:
                    var digit = Hex(value);
                    if (digit < 0) throw InvalidQuotedPrintable();
                    output.Append((byte)((first << 4) | digit));
                    count = 0;
                    break;
                case 4:
                    if (value != '\n') throw InvalidQuotedPrintable();
                    output.Append((byte)'\r');
                    output.Append((byte)'\n');
                    count = 0;
                    break;
                case 5:
                    // Transport padding after '=' belongs only to a soft break.
                    // Whitespace before '=' was already flushed as content.
                    if (value is (byte)' ' or (byte)'\t') break;
                    if (value == '\r') count = 2;
                    else if (value == '\n') count = 0;
                    else throw InvalidQuotedPrintable();
                    break;
            }
        }

        private void FlushWhitespace(DecodedBuffer output)
        {
            if (whitespaceOverflow)
                throw new InvalidDataException($"MIME decoded content exceeds the {maximumBytes}-byte limit.");
            whitespace?.CopyTo(output, ct);
            ClearWhitespace();
        }

        private void ClearWhitespace()
        {
            whitespace?.Dispose();
            whitespace = null;
            whitespaceOverflow = false;
        }

        public void Complete()
        {
            if (encoding == ContentEncoding.Base64 && (count != 0 || needsSecondPadding))
                throw InvalidBase64();
            if (encoding == ContentEncoding.QuotedPrintable && count != 0)
                throw InvalidQuotedPrintable();
            ClearWhitespace();
        }

        public void Clear()
        {
            count = first = second = third = 0;
            needsSecondPadding = finished = false;
            ClearWhitespace();
        }

        private static int Hex(byte value) => value switch
        {
            >= (byte)'0' and <= (byte)'9' => value - '0',
            >= (byte)'A' and <= (byte)'F' => value - 'A' + 10,
            >= (byte)'a' and <= (byte)'f' => value - 'a' + 10,
            _ => -1
        };

        private static FormatException InvalidBase64() =>
            new("Invalid MIME base64 content: invalid alphabet, grouping, padding or unused bits.");

        private static FormatException InvalidQuotedPrintable() =>
            new("Invalid MIME quoted-printable content: invalid literal byte, line ending or escape.");
    }

    private sealed class DecodedBuffer(int maximumBytes) : IDisposable
    {
        private readonly List<byte[]> chunks = [];
        private int length;
        private int position;

        public int Length => length;
        public int Remaining => maximumBytes - length;

        public void Append(byte value)
        {
            if (length >= maximumBytes)
                throw new InvalidDataException($"MIME decoded content exceeds the {maximumBytes}-byte limit.");
            if (chunks.Count == 0 || position == chunks[^1].Length)
            {
                var chunk = new byte[Math.Min(BufferSize, maximumBytes - length)];
                chunks.Add(chunk);
                position = 0;
            }

            chunks[^1][position++] = value;
            length++;
        }

        public byte[] ToArray(CancellationToken ct)
        {
            var result = new byte[length];
            try
            {
                var offset = 0;
                foreach (var chunk in chunks)
                {
                    ct.ThrowIfCancellationRequested();
                    var count = Math.Min(chunk.Length, length - offset);
                    Buffer.BlockCopy(chunk, 0, result, offset, count);
                    offset += count;
                }
                ct.ThrowIfCancellationRequested();
                return result;
            }
            catch
            {
                CryptographicOperations.ZeroMemory(result);
                throw;
            }
        }

        public void CopyTo(DecodedBuffer destination, CancellationToken ct)
        {
            var remaining = length;
            foreach (var chunk in chunks)
            {
                ct.ThrowIfCancellationRequested();
                var count = Math.Min(chunk.Length, remaining);
                for (var index = 0; index < count; index++) destination.Append(chunk[index]);
                remaining -= count;
            }
        }

        public void Dispose()
        {
            foreach (var chunk in chunks) CryptographicOperations.ZeroMemory(chunk);
            chunks.Clear();
            length = position = 0;
        }
    }
}
