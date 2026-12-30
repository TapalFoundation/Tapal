using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Avalonia.Media.Imaging;
using Tapal.App.Services;
using Tapal.Core.Domain;

namespace Tapal.App.ViewModels;

internal static class AvatarIdentity
{
    private const int MaxPhotoBytes = 5 * 1024 * 1024;
    private const int MaxEncodedPhotoCharacters = ((MaxPhotoBytes + 2) / 3) * 4;
    private const int MaxPhotoDimension = 4096;
    private const long MaxPhotoPixels = 16_000_000;

    private static readonly char[] InitialSplitters =
    [
        ' ',
        '.',
        '-',
        '_',
        '@',
        '+',
        '\'',
        '"',
        '(',
        ')',
        '[',
        ']',
        '{',
        '}',
        ',',
        ';',
        ':',
        '/',
        '<',
        '>'
    ];

    private static readonly string[] Palette =
    [
        "#451911",
        "#5A2118",
        "#6B271C",
        "#7B2D20",
        "#8A3223",
        "#9E3A26",
        "#7C2B1F",
        "#6A2419",
        "#542018",
        "#3B1510"
    ];

    public static string BuildInitials(string? displayName, string? emailAddress)
    {
        var source = string.IsNullOrWhiteSpace(displayName)
            ? emailAddress
            : displayName;
        if (string.IsNullOrWhiteSpace(source))
        {
            return "@";
        }

        var emailLocalPart = source.IndexOf('@', StringComparison.Ordinal) is var atIndex && atIndex > 0
            ? source[..atIndex]
            : source;
        var tokens = emailLocalPart
            .Split(InitialSplitters, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(token => token.Any(char.IsLetterOrDigit))
            .ToArray();
        if (tokens.Length == 0)
        {
            return "@";
        }

        var initials = new StringBuilder(capacity: 2);
        foreach (var token in tokens)
        {
            var character = token.FirstOrDefault(char.IsLetterOrDigit);
            if (character == default)
            {
                continue;
            }

            initials.Append(char.ToUpperInvariant(character));
            if (initials.Length == 2)
            {
                return initials.ToString();
            }
        }

        if (initials.Length == 1)
        {
            var fallback = tokens[0].Skip(1).FirstOrDefault(char.IsLetterOrDigit);
            if (fallback != default)
            {
                initials.Append(char.ToUpperInvariant(fallback));
            }
        }

        return initials.Length == 0
            ? "@"
            : initials.ToString();
    }

    public static string StableColor(string seed)
    {
        if (string.IsNullOrWhiteSpace(seed))
        {
            return Palette[0];
        }

        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(seed.Trim().ToLowerInvariant()));
        var index = BitConverter.ToUInt32(bytes, 0) % Palette.Length;
        return Palette[index];
    }

    public static Bitmap? TryLoadAdmittedPhoto(string? photoUri, Func<string?, bool>? isCachedProviderPhotoUri)
    {
        if (photoUri is null || photoUri.Length > MaxEncodedPhotoCharacters + 65 ||
            string.IsNullOrWhiteSpace(photoUri))
        {
            return null;
        }

        try
        {
            var normalized = photoUri.Trim();
            if (normalized.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase))
            {
                var comma = normalized.IndexOf(',', StringComparison.Ordinal);
                if (comma < 0 || comma > 64 ||
                    !normalized[..comma].EndsWith(";base64", StringComparison.OrdinalIgnoreCase) ||
                    normalized.Length - comma - 1 > MaxEncodedPhotoCharacters)
                {
                    return null;
                }

                var contentType = normalized["data:".Length..(comma - ";base64".Length)];
                byte[]? bytes = null;
                try
                {
                    bytes = Convert.FromBase64String(normalized[(comma + 1)..]);
                    if (bytes.Length is 0 or > MaxPhotoBytes)
                    {
                        return null;
                    }

                    var admittedType = ContactPhotoImageAdmission.Admit(bytes, contentType);
                    if (!HasBoundedDimensions(bytes, admittedType))
                    {
                        return null;
                    }

                    return BoundedImagePreview.TryDecode(bytes);
                }
                finally
                {
                    if (bytes is not null)
                    {
                        CryptographicOperations.ZeroMemory(bytes);
                    }
                }
            }

            if (normalized.StartsWith("file:", StringComparison.OrdinalIgnoreCase) ||
                !Path.IsPathFullyQualified(normalized) ||
                isCachedProviderPhotoUri?.Invoke(normalized) != true)
            {
                return null;
            }

            var file = new FileInfo(normalized);
            if (!file.Exists || file.Length is <= 0 or > MaxPhotoBytes ||
                (file.Attributes & FileAttributes.ReparsePoint) != 0 ||
                (file.Directory?.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                return null;
            }

            using var cachedFile = new FileStream(normalized, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (cachedFile.Length is <= 0 or > MaxPhotoBytes)
            {
                return null;
            }

            byte[]? cachedBytes = null;
            try
            {
                cachedBytes = new byte[checked((int)cachedFile.Length)];
                cachedFile.ReadExactly(cachedBytes);
                if (cachedFile.ReadByte() != -1)
                {
                    return null;
                }

                var cachedType = ContactPhotoImageAdmission.Admit(cachedBytes, null);
                if (!HasBoundedDimensions(cachedBytes, cachedType))
                {
                    return null;
                }

                return BoundedImagePreview.TryDecode(cachedBytes);
            }
            finally
            {
                if (cachedBytes is not null)
                {
                    CryptographicOperations.ZeroMemory(cachedBytes);
                }
            }
        }
        catch (Exception exception) when (exception is FormatException or IOException or UnauthorizedAccessException or
                   NotSupportedException or InvalidOperationException or ArgumentException or
                   ContactPhotoContentRejectedException)
        {
            return null;
        }
    }

    private static bool HasBoundedDimensions(ReadOnlySpan<byte> bytes, string contentType) =>
        contentType switch
        {
            "image/png" => Bounded(
                BinaryPrimitives.ReadUInt32BigEndian(bytes[16..]),
                BinaryPrimitives.ReadUInt32BigEndian(bytes[20..])),
            "image/gif" => HasBoundedGifDimensions(bytes),
            "image/jpeg" => HasBoundedJpegDimensions(bytes),
            "image/webp" => HasBoundedWebpDimensions(bytes),
            "image/bmp" => HasBoundedBmpDimensions(bytes),
            _ => false
        };

    private static bool Bounded(long width, long height) =>
        width is > 0 and <= MaxPhotoDimension &&
        height is > 0 and <= MaxPhotoDimension &&
        width * height <= MaxPhotoPixels;

    private static bool HasBoundedJpegDimensions(ReadOnlySpan<byte> bytes)
    {
        var offset = 2;
        var sawFrame = false;
        while (offset < bytes.Length - 2)
        {
            if (bytes[offset++] != 0xff)
            {
                return false;
            }

            while (offset < bytes.Length - 2 && bytes[offset] == 0xff)
            {
                offset++;
            }

            if (offset >= bytes.Length - 2)
            {
                return false;
            }

            var marker = bytes[offset++];
            if (offset + 2 > bytes.Length - 2)
            {
                return false;
            }

            var length = BinaryPrimitives.ReadUInt16BigEndian(bytes[offset..]);
            if (length < 2 || offset + length > bytes.Length - 2)
            {
                return false;
            }

            if (marker is >= 0xc0 and <= 0xcf and not (0xc4 or 0xc8 or 0xcc))
            {
                if (length < 8 || !Bounded(
                        BinaryPrimitives.ReadUInt16BigEndian(bytes[(offset + 5)..]),
                        BinaryPrimitives.ReadUInt16BigEndian(bytes[(offset + 3)..])))
                {
                    return false;
                }

                sawFrame = true;
            }

            if (marker == 0xda)
            {
                return sawFrame;
            }

            offset += length;
        }

        return false;
    }

    private static bool HasBoundedGifDimensions(ReadOnlySpan<byte> bytes)
    {
        var canvasWidth = BinaryPrimitives.ReadUInt16LittleEndian(bytes[6..]);
        var canvasHeight = BinaryPrimitives.ReadUInt16LittleEndian(bytes[8..]);
        if (!Bounded(canvasWidth, canvasHeight))
        {
            return false;
        }

        var offset = 13;
        if ((bytes[10] & 0x80) != 0)
        {
            offset += 3 * (1 << ((bytes[10] & 0x07) + 1));
        }

        while (offset < bytes.Length)
        {
            var marker = bytes[offset++];
            if (marker == 0x3b)
            {
                return offset == bytes.Length;
            }

            if (marker == 0x21)
            {
                if (offset >= bytes.Length)
                {
                    return false;
                }

                offset++; // Extension label.
            }
            else if (marker == 0x2c)
            {
                if (offset + 9 > bytes.Length)
                {
                    return false;
                }

                var left = BinaryPrimitives.ReadUInt16LittleEndian(bytes[offset..]);
                var top = BinaryPrimitives.ReadUInt16LittleEndian(bytes[(offset + 2)..]);
                var width = BinaryPrimitives.ReadUInt16LittleEndian(bytes[(offset + 4)..]);
                var height = BinaryPrimitives.ReadUInt16LittleEndian(bytes[(offset + 6)..]);
                if (!Bounded(width, height) || left + width > canvasWidth || top + height > canvasHeight)
                {
                    return false;
                }

                var packed = bytes[offset + 8];
                offset += 9;
                if ((packed & 0x80) != 0)
                {
                    offset += 3 * (1 << ((packed & 0x07) + 1));
                }

                if (offset >= bytes.Length)
                {
                    return false;
                }

                offset++; // LZW minimum code size.
            }
            else
            {
                return false;
            }

            while (offset < bytes.Length)
            {
                var length = bytes[offset++];
                if (length == 0)
                {
                    break;
                }

                if (length > bytes.Length - offset)
                {
                    return false;
                }

                offset += length;
            }
        }

        return false;
    }

    private static bool HasBoundedWebpDimensions(ReadOnlySpan<byte> bytes)
    {
        var offset = 12;
        var sawImage = false;
        while (offset + 8 <= bytes.Length)
        {
            var type = bytes.Slice(offset, 4);
            var length = BinaryPrimitives.ReadUInt32LittleEndian(bytes[(offset + 4)..]);
            if (length > (uint)(bytes.Length - offset - 8))
            {
                return false;
            }

            var payload = bytes.Slice(offset + 8, (int)length);
            if (type.SequenceEqual("VP8X"u8))
            {
                if (payload.Length != 10 || (payload[0] & 0x02) != 0 ||
                    !Bounded(1L + payload[4] + (payload[5] << 8) + (payload[6] << 16),
                        1L + payload[7] + (payload[8] << 8) + (payload[9] << 16)))
                {
                    return false;
                }
            }
            else if (type.SequenceEqual("VP8 "u8) && payload.Length >= 10)
            {
                sawImage = true;
                if (!Bounded(BinaryPrimitives.ReadUInt16LittleEndian(payload[6..]) & 0x3fff,
                        BinaryPrimitives.ReadUInt16LittleEndian(payload[8..]) & 0x3fff))
                {
                    return false;
                }
            }
            else if (type.SequenceEqual("VP8L"u8) && payload.Length >= 5)
            {
                sawImage = true;
                if (!Bounded(1 + payload[1] + ((payload[2] & 0x3f) << 8),
                        1 + ((payload[2] & 0xc0) >> 6) + (payload[3] << 2) + ((payload[4] & 0x0f) << 10)))
                {
                    return false;
                }
            }
            else if (type.SequenceEqual("ANMF"u8))
            {
                return false; // Animated frames need a separate frame-level decoder budget.
            }

            offset += 8 + (int)length + (int)(length & 1);
        }

        return sawImage && offset == bytes.Length;
    }

    private static bool HasBoundedBmpDimensions(ReadOnlySpan<byte> bytes)
    {
        var dibLength = BinaryPrimitives.ReadUInt32LittleEndian(bytes[14..]);
        return dibLength == 12
            ? Bounded(BinaryPrimitives.ReadUInt16LittleEndian(bytes[18..]),
                BinaryPrimitives.ReadUInt16LittleEndian(bytes[20..]))
            : Bounded(BinaryPrimitives.ReadInt32LittleEndian(bytes[18..]),
                Math.Abs((long)BinaryPrimitives.ReadInt32LittleEndian(bytes[22..])));
    }
}
