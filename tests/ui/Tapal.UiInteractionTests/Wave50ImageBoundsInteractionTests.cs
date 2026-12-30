// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Buffers.Binary;
using System.IO.Compression;
using System.Reflection;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using SkiaSharp;
using Tapal.App.Services;

namespace Tapal.UiInteractionTests;

public sealed class Wave50ImageBoundsInteractionTests
{
    [AvaloniaFact]
    public void L1232_skia_bounded_image_preview_scales_over_2048_edge_and_enforces_two_slot_decode_semaphore()
    {
        var locatorType = typeof(Dispatcher).Assembly.GetType("Avalonia.AvaloniaLocator", throwOnError: true)!;
        var enterScope = locatorType.GetMethod("EnterScope", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)!;
        using var scope = (IDisposable)enterScope.Invoke(null, null)!;
        var skiaPlatformType = Type.GetType("Avalonia.Skia.SkiaPlatform, Avalonia.Skia", throwOnError: true)!;
        var initZero = skiaPlatformType.GetMethod(
            "Initialize",
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static,
            binder: null,
            types: Type.EmptyTypes,
            modifiers: null);
        if (initZero is not null)
        {
            initZero.Invoke(null, null);
        }
        else
        {
            var initOne = skiaPlatformType
                .GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
                .First(m => m.Name == "Initialize" && m.GetParameters().Length == 1);
            initOne.Invoke(null, [Activator.CreateInstance(initOne.GetParameters()[0].ParameterType)]);
        }

        var validSmall = EncodeUncompressedPng(16, 16, 0x10, 0x80, 0x40, 0xFF);
        var wideUnscalablePng = EncodeUncompressedPng(2200, 32, 0x30, 0x60, 0x90, 0xFF);
        var exactPixelCapPng = EncodeUncompressedPng(2048, 1024, 0x20, 0x50, 0x80, 0xFF);
        var overPixelCapPng = EncodeUncompressedPng(2048, 1025, 0x20, 0x50, 0x80, 0xFF);
        var scalableWideJpeg = EncodeSolidJpeg(4096, 512, new SKColor(0x30, 0x60, 0x90, 0xFF));

        // 1. Oversized JPEG (> 2048 source edge, 0.5x exact IDCT step) downscales within <= 2048 edge and <= 2,097,152 pixels.
        using (var scaledJpeg = BoundedImagePreview.TryDecode(scalableWideJpeg))
        {
            Assert.NotNull(scaledJpeg);
            Assert.True(scaledJpeg.PixelSize.Width is > 0 and <= 2048);
            Assert.True(scaledJpeg.PixelSize.Height is > 0 and <= 2048);
            Assert.True((long)scaledJpeg.PixelSize.Width * scaledJpeg.PixelSize.Height <= 2_097_152L);
        }

        // 2. Exact 2048x1024 (2,097,152 px / 8 MiB BGRA) PNG decodes; unscalable >2048 PNG and >2,097,152 px PNG fail closed to null.
        using (var exactPng = BoundedImagePreview.TryDecode(exactPixelCapPng))
        {
            Assert.NotNull(exactPng);
            Assert.Equal((2048, 1024), (exactPng.PixelSize.Width, exactPng.PixelSize.Height));
        }

        Assert.Null(BoundedImagePreview.TryDecode(wideUnscalablePng));
        Assert.Null(BoundedImagePreview.TryDecode(overPixelCapPng));

        // 3. Empty / > 25 MiB / corrupt payloads fail closed to null.
        Assert.Null(BoundedImagePreview.TryDecode([]));
        Assert.Null(BoundedImagePreview.TryDecode(new byte[(25 * 1024 * 1024) + 1]));
        Assert.Null(BoundedImagePreview.TryDecode([0x89, 0x50, 0x4E, 0x47, 0x00]));

        // 4. Process-wide 2-slot concurrency semaphore returns busy fallback null instead of blocking/throwing.
        var slotsField = typeof(BoundedImagePreview).GetField("DecodeSlots", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(slotsField);
        var semaphore = Assert.IsType<SemaphoreSlim>(slotsField.GetValue(null));

        var acquired = 0;
        try
        {
            Assert.True(semaphore.Wait(TimeSpan.FromSeconds(5)));
            acquired++;
            Assert.True(semaphore.Wait(TimeSpan.FromSeconds(5)));
            acquired++;
            Assert.Null(BoundedImagePreview.TryDecode(validSmall));
        }
        finally
        {
            if (acquired > 0)
                semaphore.Release(acquired);
        }

        using var afterRelease = BoundedImagePreview.TryDecode(validSmall);
        Assert.NotNull(afterRelease);
        Assert.Equal((16, 16), (afterRelease.PixelSize.Width, afterRelease.PixelSize.Height));
    }

    private static byte[] EncodeSolidJpeg(int width, int height, SKColor color)
    {
        using var bitmap = new SKBitmap(width, height, SKColorType.Rgba8888, SKAlphaType.Opaque);
        bitmap.Erase(color);
        using var image = SKImage.FromBitmap(bitmap);
        using var encoded = image.Encode(SKEncodedImageFormat.Jpeg, 85);
        return encoded.ToArray();
    }

    private static byte[] EncodeUncompressedPng(int width, int height, byte r, byte g, byte b, byte a)
    {
        using var ms = new MemoryStream();
        ms.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        Span<byte> ihdr = stackalloc byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr[0..4], width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr[4..8], height);
        ihdr[8] = 8;
        ihdr[9] = 6;
        WriteChunk(ms, "IHDR"u8, ihdr);

        var rowBytes = 1 + (width * 4);
        var raw = new byte[rowBytes * height];
        for (var y = 0; y < height; y++)
        {
            var rowStart = y * rowBytes;
            raw[rowStart] = 0;
            for (var x = 0; x < width; x++)
            {
                var px = rowStart + 1 + (x * 4);
                raw[px] = r;
                raw[px + 1] = g;
                raw[px + 2] = b;
                raw[px + 3] = a;
            }
        }

        using var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, CompressionLevel.Fastest, leaveOpen: true))
            zlib.Write(raw, 0, raw.Length);
        WriteChunk(ms, "IDAT"u8, compressed.ToArray());
        WriteChunk(ms, "IEND"u8, []);
        return ms.ToArray();
    }

    private static void WriteChunk(Stream output, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> len = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(len, data.Length);
        output.Write(len);
        output.Write(type);
        output.Write(data);
        uint crc = 0xFFFFFFFF;
        foreach (var b in type) crc = UpdateCrc(crc, b);
        foreach (var b in data) crc = UpdateCrc(crc, b);
        Span<byte> crcBytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crcBytes, crc ^ 0xFFFFFFFF);
        output.Write(crcBytes);

        static uint UpdateCrc(uint c, byte b)
        {
            c ^= b;
            for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            return c;
        }
    }
}
