using System.Buffers.Binary;

namespace Tapal.Core.Domain;

/// <summary>
/// Admits the image formats that Tapal can name and cache as contact photos.
/// This checks container signatures and framing; it is not an image decoder.
/// </summary>
public static class ContactPhotoImageAdmission
{
    public static string Admit(ReadOnlySpan<byte> bytes, string? declaredContentType)
    {
        var recognized = Recognize(bytes);
        if (recognized is null)
        {
            throw new ContactPhotoContentRejectedException();
        }

        var declared = declaredContentType?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(declared) || declared == "application/octet-stream")
        {
            return recognized;
        }

        declared = declared switch
        {
            "image/jpg" => "image/jpeg",
            "image/x-ms-bmp" => "image/bmp",
            _ => declared
        };
        if (!string.Equals(declared, recognized, StringComparison.Ordinal))
        {
            throw new ContactPhotoContentRejectedException();
        }

        return recognized;
    }

    private static string? Recognize(ReadOnlySpan<byte> bytes)
    {
        if (IsJpeg(bytes)) return "image/jpeg";
        if (IsPng(bytes)) return "image/png";
        if (IsGif(bytes)) return "image/gif";
        if (IsWebp(bytes)) return "image/webp";
        if (IsBmp(bytes)) return "image/bmp";
        return null;
    }

    private static bool IsJpeg(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 16 || bytes[0] != 0xff || bytes[1] != 0xd8 ||
            bytes[^2] != 0xff || bytes[^1] != 0xd9)
        {
            return false;
        }

        var offset = 2;
        var hasFrame = false;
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
            if (marker is 0x00 or 0xd8 or 0xd9 or >= 0xd0 and <= 0xd7)
            {
                return false;
            }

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
                if (length < 8 ||
                    BinaryPrimitives.ReadUInt16BigEndian(bytes[(offset + 3)..]) == 0 ||
                    BinaryPrimitives.ReadUInt16BigEndian(bytes[(offset + 5)..]) == 0)
                {
                    return false;
                }

                hasFrame = true;
            }

            if (marker == 0xda)
            {
                return hasFrame && length >= 6 && offset + length < bytes.Length - 2;
            }

            offset += length;
        }

        return false;
    }

    private static bool IsPng(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 57 ||
            bytes[0] != 0x89 || !bytes.Slice(1, 3).SequenceEqual("PNG"u8) ||
            bytes[4] != 0x0d || bytes[5] != 0x0a ||
            bytes[6] != 0x1a || bytes[7] != 0x0a)
        {
            return false;
        }

        var offset = 8;
        var first = true;
        var sawData = false;
        while (offset + 12 <= bytes.Length)
        {
            var length = BinaryPrimitives.ReadUInt32BigEndian(bytes[offset..]);
            if (length > (uint)(bytes.Length - offset - 12))
            {
                return false;
            }

            var type = bytes.Slice(offset + 4, 4);
            if (first)
            {
                if (length != 13 || !type.SequenceEqual("IHDR"u8) ||
                    BinaryPrimitives.ReadUInt32BigEndian(bytes[(offset + 8)..]) == 0 ||
                    BinaryPrimitives.ReadUInt32BigEndian(bytes[(offset + 12)..]) == 0)
                {
                    return false;
                }

                first = false;
            }
            else if (type.SequenceEqual("IHDR"u8))
            {
                return false;
            }

            if (type.SequenceEqual("IDAT"u8))
            {
                sawData |= length != 0;
            }

            offset += checked((int)length + 12);
            if (type.SequenceEqual("IEND"u8))
            {
                return sawData && length == 0 && offset == bytes.Length;
            }
        }

        return false;
    }

    private static bool IsGif(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 20 ||
            (!bytes[..6].SequenceEqual("GIF87a"u8) && !bytes[..6].SequenceEqual("GIF89a"u8)) ||
            BinaryPrimitives.ReadUInt16LittleEndian(bytes[6..]) == 0 ||
            BinaryPrimitives.ReadUInt16LittleEndian(bytes[8..]) == 0)
        {
            return false;
        }

        var offset = 13;
        var hasGlobalPalette = (bytes[10] & 0x80) != 0;
        if (hasGlobalPalette)
        {
            offset += 3 * (1 << ((bytes[10] & 0x07) + 1));
        }

        var sawImage = false;
        while (offset < bytes.Length)
        {
            var introducer = bytes[offset++];
            if (introducer == 0x3b)
            {
                return sawImage && offset == bytes.Length;
            }

            if (introducer == 0x2c)
            {
                if (offset + 9 > bytes.Length ||
                    BinaryPrimitives.ReadUInt16LittleEndian(bytes[(offset + 4)..]) == 0 ||
                    BinaryPrimitives.ReadUInt16LittleEndian(bytes[(offset + 6)..]) == 0)
                {
                    return false;
                }

                var packed = bytes[offset + 8];
                if (!hasGlobalPalette && (packed & 0x80) == 0)
                {
                    return false;
                }

                offset += 9;
                if ((packed & 0x80) != 0)
                {
                    offset += 3 * (1 << ((packed & 0x07) + 1));
                }

                if (offset >= bytes.Length || bytes[offset] is < 2 or > 8)
                {
                    return false;
                }

                offset++;
                if (!SkipGifSubBlocks(bytes, ref offset, requireData: true))
                {
                    return false;
                }

                sawImage = true;
            }
            else if (introducer == 0x21)
            {
                if (offset >= bytes.Length)
                {
                    return false;
                }

                offset++; // Extension label precedes its sub-block sequence.
                if (!SkipGifSubBlocks(bytes, ref offset, requireData: false))
                {
                    return false;
                }
            }
            else
            {
                return false;
            }
        }

        return false;
    }

    private static bool SkipGifSubBlocks(ReadOnlySpan<byte> bytes, ref int offset, bool requireData)
    {
        var sawData = false;
        while (offset < bytes.Length)
        {
            var length = bytes[offset++];
            if (length == 0)
            {
                return !requireData || sawData;
            }

            if (length > bytes.Length - offset)
            {
                return false;
            }

            offset += length;
            sawData = true;
        }

        return false;
    }

    private static bool IsWebp(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 26 ||
            !bytes[..4].SequenceEqual("RIFF"u8) ||
            BinaryPrimitives.ReadUInt32LittleEndian(bytes[4..]) != (uint)(bytes.Length - 8) ||
            !bytes.Slice(8, 4).SequenceEqual("WEBP"u8))
        {
            return false;
        }

        var offset = 12;
        var sawImage = false;
        var extended = false;
        while (offset + 8 <= bytes.Length)
        {
            if (offset != 12 && !extended)
            {
                return false;
            }

            var type = bytes.Slice(offset, 4);
            var length = BinaryPrimitives.ReadUInt32LittleEndian(bytes[(offset + 4)..]);
            if (length > (uint)(bytes.Length - offset - 8))
            {
                return false;
            }

            var payload = bytes.Slice(offset + 8, (int)length);
            if (offset == 12)
            {
                extended = type.SequenceEqual("VP8X"u8);
                if (!extended && !type.SequenceEqual("VP8 "u8) && !type.SequenceEqual("VP8L"u8))
                {
                    return false;
                }
            }

            if (type.SequenceEqual("VP8 "u8))
            {
                if (!IsVp8Payload(payload))
                {
                    return false;
                }

                sawImage = true;
            }
            else if (type.SequenceEqual("VP8L"u8))
            {
                if (!IsVp8LosslessPayload(payload))
                {
                    return false;
                }

                sawImage = true;
            }
            else if (type.SequenceEqual("VP8X"u8))
            {
                if (offset != 12 || payload.Length != 10)
                {
                    return false;
                }
            }
            else if (type.SequenceEqual("ANMF"u8) && extended)
            {
                if (!HasWebpAnimatedFrameImage(payload))
                {
                    return false;
                }

                sawImage = true;
            }

            offset += 8 + (int)length;
            if ((length & 1) != 0)
            {
                if (offset >= bytes.Length || bytes[offset] != 0) return false;
                offset++;
            }
        }

        return sawImage && offset == bytes.Length;
    }

    private static bool HasWebpAnimatedFrameImage(ReadOnlySpan<byte> payload)
    {
        // ANMF begins with a 16-byte frame header, followed by RIFF-style chunks.
        if (payload.Length < 16)
        {
            return false;
        }

        var offset = 16;
        var sawImage = false;
        while (offset + 8 <= payload.Length)
        {
            var type = payload.Slice(offset, 4);
            var length = BinaryPrimitives.ReadUInt32LittleEndian(payload[(offset + 4)..]);
            if (length > (uint)(payload.Length - offset - 8))
            {
                return false;
            }

            var chunk = payload.Slice(offset + 8, (int)length);
            if (type.SequenceEqual("VP8 "u8))
            {
                if (!IsVp8Payload(chunk)) return false;
                sawImage = true;
            }
            else if (type.SequenceEqual("VP8L"u8))
            {
                if (!IsVp8LosslessPayload(chunk)) return false;
                sawImage = true;
            }

            offset += 8 + (int)length;
            if ((length & 1) != 0)
            {
                if (offset >= payload.Length || payload[offset] != 0) return false;
                offset++;
            }
        }

        return sawImage && offset == payload.Length;
    }

    private static bool IsVp8Payload(ReadOnlySpan<byte> payload) =>
        payload.Length >= 10 &&
        payload[3] == 0x9d && payload[4] == 0x01 && payload[5] == 0x2a &&
        (BinaryPrimitives.ReadUInt16LittleEndian(payload[6..]) & 0x3fff) != 0 &&
        (BinaryPrimitives.ReadUInt16LittleEndian(payload[8..]) & 0x3fff) != 0;

    private static bool IsVp8LosslessPayload(ReadOnlySpan<byte> payload) =>
        payload.Length > 5 && payload[0] == 0x2f;

    private static bool IsBmp(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 26 || !bytes[..2].SequenceEqual("BM"u8) ||
            BinaryPrimitives.ReadUInt32LittleEndian(bytes[2..]) != (uint)bytes.Length)
        {
            return false;
        }

        var dataOffset = BinaryPrimitives.ReadUInt32LittleEndian(bytes[10..]);
        var dibLength = BinaryPrimitives.ReadUInt32LittleEndian(bytes[14..]);
        if (dibLength < 12 || dibLength > (uint)(bytes.Length - 14) ||
            dataOffset < 14 + dibLength || dataOffset >= (uint)bytes.Length)
        {
            return false;
        }

        if (dibLength == 12)
        {
            return BinaryPrimitives.ReadUInt16LittleEndian(bytes[18..]) != 0 &&
                   BinaryPrimitives.ReadUInt16LittleEndian(bytes[20..]) != 0;
        }

        return dibLength >= 40 &&
               BinaryPrimitives.ReadInt32LittleEndian(bytes[18..]) > 0 &&
               BinaryPrimitives.ReadInt32LittleEndian(bytes[22..]) != 0;
    }
}

public sealed class ContactPhotoContentRejectedException : Exception
{
    public ContactPhotoContentRejectedException()
        : base("Provider contact photo is not a supported image or its declared type does not match its bytes.")
    {
    }
}
