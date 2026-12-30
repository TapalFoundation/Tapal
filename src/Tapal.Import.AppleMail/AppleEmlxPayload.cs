namespace Tapal.Import.AppleMail;

/// <summary>Extracts the declared MIME octets without interpreting trailing EMLX metadata.</summary>
public static class AppleEmlxPayload
{
    /// <summary>
    /// Returns a borrowed slice of <paramref name="fileContent"/>. The caller retains
    /// ownership of the backing memory and must keep it alive and unchanged while used.
    /// A decimal length followed by LF or CRLF is required; truncated payloads fail.
    /// </summary>
    public static ReadOnlyMemory<byte> Extract(ReadOnlyMemory<byte> fileContent)
    {
        var bytes = fileContent.Span;
        var lineEnd = bytes.IndexOf((byte)'\n');
        if (lineEnd < 0)
            throw new InvalidDataException("The EMLX file has no length-prefix line.");

        var digits = bytes[..lineEnd];
        if (!digits.IsEmpty && digits[^1] == (byte)'\r') digits = digits[..^1];
        if (digits.IsEmpty)
            throw new InvalidDataException("The EMLX length prefix is empty.");

        var length = 0;
        foreach (var digit in digits)
        {
            if (digit < (byte)'0' || digit > (byte)'9')
                throw new InvalidDataException("The EMLX length prefix must contain only decimal digits.");
            var value = digit - (byte)'0';
            if (length > (int.MaxValue - value) / 10)
                throw new InvalidDataException("The EMLX MIME payload length is too large.");
            length = length * 10 + value;
        }

        var rawStart = lineEnd + 1;
        if (length > bytes.Length - rawStart)
            throw new InvalidDataException("The EMLX MIME payload is shorter than its declared length.");
        return fileContent.Slice(rawStart, length);
    }
}
