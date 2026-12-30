using System.Buffers.Binary;
using Tapal.Core.Domain;

namespace Tapal.App.Services;

/// <summary>
/// Managed, finite source-header admission before native codec construction.
/// The complete encoded input is already capped by BoundedImagePreview. This
/// does not bound codec-private memory, work, or compressed image complexity.
/// Animated PNG/GIF/WebP and formats outside these five raster types fall back
/// to metadata; saving or opening the original attachment is a separate action.
/// </summary>
internal static class SupportedRasterHeaderAdmission
{
    internal const int MaximumSourceEdge = 8_192;
    internal const long MaximumSourcePixels = 32_000_000;

    internal static bool TryAdmit(ReadOnlySpan<byte> bytes, out int width, out int height)
    {
        width = height = 0;
        string kind;
        try { kind = ContactPhotoImageAdmission.Admit(bytes, null); }
        catch (ContactPhotoContentRejectedException) { return false; }

        var valid = kind switch
        {
            "image/png" => TryPng(bytes, out width, out height),
            "image/jpeg" => TryJpeg(bytes, out width, out height),
            "image/gif" => TryGif(bytes, out width, out height),
            "image/webp" => TryWebp(bytes, out width, out height),
            "image/bmp" => TryBmp(bytes, out width, out height),
            _ => false
        };
        return valid && IsBounded(width, height);
    }

    private static bool IsBounded(long width, long height) =>
        width is > 0 and <= MaximumSourceEdge &&
        height is > 0 and <= MaximumSourceEdge &&
        width * height <= MaximumSourcePixels;

    private static bool TryPng(ReadOnlySpan<byte> bytes, out int width, out int height)
    {
        width = height = 0;
        if (bytes.Length < 33) return false;
        var rawWidth = BinaryPrimitives.ReadUInt32BigEndian(bytes[16..]);
        var rawHeight = BinaryPrimitives.ReadUInt32BigEndian(bytes[20..]);
        if (!IsBounded(rawWidth, rawHeight)) return false;
        width = (int)rawWidth;
        height = (int)rawHeight;
        if (!IsBounded(width, height)) return false;
        var offset = 8;
        while (offset + 12 <= bytes.Length)
        {
            var length = BinaryPrimitives.ReadUInt32BigEndian(bytes[offset..]);
            if (length > (uint)(bytes.Length - offset - 12)) return false;
            var type = bytes.Slice(offset + 4, 4);
            if (type.SequenceEqual("acTL"u8) || type.SequenceEqual("fcTL"u8) ||
                type.SequenceEqual("fdAT"u8)) return false;
            offset += 12 + (int)length;
            if (type.SequenceEqual("IEND"u8)) return offset == bytes.Length;
        }
        return false;
    }

    private static bool TryJpeg(ReadOnlySpan<byte> bytes, out int width, out int height)
    {
        width = height = 0;
        var offset = 2;
        var foundFrame = false;
        while (offset < bytes.Length - 2)
        {
            if (bytes[offset++] != 0xff) return false;
            while (offset < bytes.Length - 2 && bytes[offset] == 0xff) offset++;
            if (offset >= bytes.Length - 2) return false;
            var marker = bytes[offset++];
            if (offset + 2 > bytes.Length - 2) return false;
            var length = BinaryPrimitives.ReadUInt16BigEndian(bytes[offset..]);
            if (length < 2 || length > bytes.Length - 2 - offset) return false;
            if (marker is >= 0xc0 and <= 0xcf and not (0xc4 or 0xc8 or 0xcc))
            {
                if (foundFrame || length < 8) return false;
                height = BinaryPrimitives.ReadUInt16BigEndian(bytes[(offset + 3)..]);
                width = BinaryPrimitives.ReadUInt16BigEndian(bytes[(offset + 5)..]);
                if (!IsBounded(width, height)) return false;
                foundFrame = true;
            }
            if (marker == 0xda) return foundFrame;
            offset += length;
        }
        return false;
    }

    private static bool TryGif(ReadOnlySpan<byte> bytes, out int width, out int height)
    {
        width = BinaryPrimitives.ReadUInt16LittleEndian(bytes[6..]);
        height = BinaryPrimitives.ReadUInt16LittleEndian(bytes[8..]);
        if (!IsBounded(width, height)) return false;
        var offset = 13;
        if ((bytes[10] & 0x80) != 0)
            offset += 3 * (1 << ((bytes[10] & 0x07) + 1));
        var frames = 0;
        while (offset < bytes.Length)
        {
            var block = bytes[offset++];
            if (block == 0x3b) return frames == 1 && offset == bytes.Length;
            if (block == 0x21)
            {
                if (offset >= bytes.Length) return false;
                offset++; // Extension label.
            }
            else if (block == 0x2c)
            {
                if (++frames != 1 || offset + 9 > bytes.Length) return false;
                var left = BinaryPrimitives.ReadUInt16LittleEndian(bytes[offset..]);
                var top = BinaryPrimitives.ReadUInt16LittleEndian(bytes[(offset + 2)..]);
                var frameWidth = BinaryPrimitives.ReadUInt16LittleEndian(bytes[(offset + 4)..]);
                var frameHeight = BinaryPrimitives.ReadUInt16LittleEndian(bytes[(offset + 6)..]);
                if (!IsBounded(frameWidth, frameHeight) ||
                    left + frameWidth > width || top + frameHeight > height) return false;
                var packed = bytes[offset + 8];
                offset += 9;
                if ((packed & 0x80) != 0)
                    offset += 3 * (1 << ((packed & 0x07) + 1));
                if (offset >= bytes.Length) return false;
                offset++; // LZW minimum code size.
            }
            else return false;
            if (!SkipGifSubBlocks(bytes, ref offset)) return false;
        }
        return false;
    }

    private static bool SkipGifSubBlocks(ReadOnlySpan<byte> bytes, ref int offset)
    {
        while (offset < bytes.Length)
        {
            var length = bytes[offset++];
            if (length == 0) return true;
            if (length > bytes.Length - offset) return false;
            offset += length;
        }
        return false;
    }

    private static bool TryWebp(ReadOnlySpan<byte> bytes, out int width, out int height)
    {
        width = height = 0;
        var canvasWidth = 0;
        var canvasHeight = 0;
        var sawImage = false;
        var offset = 12;
        while (offset + 8 <= bytes.Length)
        {
            var type = bytes.Slice(offset, 4);
            var length = BinaryPrimitives.ReadUInt32LittleEndian(bytes[(offset + 4)..]);
            if (length > (uint)(bytes.Length - offset - 8)) return false;
            var payload = bytes.Slice(offset + 8, (int)length);
            if (type.SequenceEqual("VP8X"u8))
            {
                if (offset != 12 || payload.Length != 10 || (payload[0] & 0x02) != 0)
                    return false;
                canvasWidth = 1 + payload[4] + (payload[5] << 8) + (payload[6] << 16);
                canvasHeight = 1 + payload[7] + (payload[8] << 8) + (payload[9] << 16);
                if (!IsBounded(canvasWidth, canvasHeight)) return false;
            }
            else if (type.SequenceEqual("VP8 "u8))
            {
                if (sawImage || payload.Length < 10) return false;
                width = BinaryPrimitives.ReadUInt16LittleEndian(payload[6..]) & 0x3fff;
                height = BinaryPrimitives.ReadUInt16LittleEndian(payload[8..]) & 0x3fff;
                sawImage = true;
            }
            else if (type.SequenceEqual("VP8L"u8))
            {
                if (sawImage || payload.Length < 5) return false;
                width = 1 + payload[1] + ((payload[2] & 0x3f) << 8);
                height = 1 + ((payload[2] & 0xc0) >> 6) + (payload[3] << 2) +
                    ((payload[4] & 0x0f) << 10);
                sawImage = true;
            }
            else if (type.SequenceEqual("ANIM"u8) || type.SequenceEqual("ANMF"u8))
                return false;
            if (sawImage && !IsBounded(width, height)) return false;
            offset += 8 + (int)length + (int)(length & 1);
        }
        if (!sawImage || offset != bytes.Length) return false;
        if (canvasWidth != 0) { width = canvasWidth; height = canvasHeight; }
        return IsBounded(width, height);
    }

    private static bool TryBmp(ReadOnlySpan<byte> bytes, out int width, out int height)
    {
        width = height = 0;
        var dibLength = BinaryPrimitives.ReadUInt32LittleEndian(bytes[14..]);
        if (dibLength == 12)
        {
            width = BinaryPrimitives.ReadUInt16LittleEndian(bytes[18..]);
            height = BinaryPrimitives.ReadUInt16LittleEndian(bytes[20..]);
            return IsBounded(width, height);
        }
        if (dibLength < 40) return false;
        var signedWidth = BinaryPrimitives.ReadInt32LittleEndian(bytes[18..]);
        var signedHeight = BinaryPrimitives.ReadInt32LittleEndian(bytes[22..]);
        var compression = BinaryPrimitives.ReadUInt32LittleEndian(bytes[30..]);
        if (signedWidth <= 0 || signedHeight == int.MinValue ||
            compression is not (0 or 3 or 6)) return false;
        width = signedWidth;
        height = (int)Math.Abs((long)signedHeight);
        return IsBounded(width, height);
    }
}
