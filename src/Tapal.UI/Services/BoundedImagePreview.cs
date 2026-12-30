using System.Runtime.InteropServices;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Threading;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using SkiaSharp;

namespace Tapal.App.Services;

/// <summary>
/// Decodes one supported, managed-header-admitted raster image into a
/// caller-bounded display buffer. At most two calls can construct or use a
/// native codec at once in this process; a busy caller uses its normal fallback.
/// A codec that cannot meet the requested size returns no bitmap so the caller can show its fallback.
/// This bounds source dimensions, concurrent decoder entry, managed output and
/// Avalonia bitmap dimensions. It does not bound codec-private native memory,
/// framebuffer padding, decode CPU time or bitmaps retained after handoff.
/// </summary>
internal static class BoundedImagePreview
{
    private const int MaximumEncodedBytes = 25 * 1024 * 1024;
    private const int MaximumEdge = 2_048;
    private const int MaximumPixels = 2_097_152;
    private static readonly SemaphoreSlim DecodeSlots = new(2, 2);

    internal static Bitmap? TryDecode(byte[] encoded)
    {
        ArgumentNullException.ThrowIfNull(encoded);
        if (encoded.Length is 0 or > MaximumEncodedBytes) return null;
        if (!DecodeSlots.Wait(0)) return null;
        var retirementFailed = false;
        try { return TryDecodeWithinSlot(encoded, ref retirementFailed); }
        finally
        {
            // A faulted native retirement leaves its occupancy unknown. Keep
            // this slot charged until process exit instead of admitting more
            // decoder work on an unproved release.
            if (!retirementFailed) DecodeSlots.Release();
        }
    }

    private static Bitmap? TryDecodeWithinSlot(byte[] encoded, ref bool retirementFailed)
    {
        // Managed signature, source-header and finite container checks precede
        // codec construction. JPEG entropy/scan validation is left to Skia;
        // this admission is not a complete decoder or a native memory proof.
        if (!SupportedRasterHeaderAdmission.TryAdmit(
                encoded, out var sourceWidth, out var sourceHeight)) return null;

        MemoryStream? input = null;
        SKCodec? codec = null;
        WriteableBitmap? bitmap = null;
        ILockedFramebuffer? framebuffer = null;
        byte[]? pixels = null;
        Exception? producerFailure = null;
        try
        {
            input = new MemoryStream(encoded, writable: false);
            codec = SKCodec.Create(input);
            if (codec is null) return null;
            var source = codec.Info;
            if (source.Width != sourceWidth || source.Height != sourceHeight ||
                source.Width <= 0 || source.Height <= 0) return null;

            var originalPixels = (long)source.Width * source.Height;
            var desiredScale = Math.Min(1d, Math.Min(
                Math.Min((double)MaximumEdge / source.Width,
                    (double)MaximumEdge / source.Height),
                Math.Sqrt((double)MaximumPixels / originalPixels)));
            var size = desiredScale < 1d
                ? codec.GetScaledDimensions((float)desiredScale)
                : new SKSizeI(source.Width, source.Height);
            if (size.Width <= 0 || size.Height <= 0 ||
                size.Width > MaximumEdge || size.Height > MaximumEdge ||
                (long)size.Width * size.Height > MaximumPixels) return null;

            var stride = checked(size.Width * 4);
            var pixelBytes = checked(stride * size.Height);
            var output = new SKImageInfo(size.Width, size.Height,
                SKColorType.Bgra8888, SKAlphaType.Premul);
            if ((long)output.BytesSize64 != pixelBytes) return null;

            pixels = new byte[pixelBytes];
            if (codec.GetPixels(output, pixels) != SKCodecResult.Success)
                return null;
            bitmap = new WriteableBitmap(new PixelSize(size.Width, size.Height),
                new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
            framebuffer = bitmap.Lock();
            try
            {
                if (framebuffer.Size.Width != size.Width ||
                    framebuffer.Size.Height != size.Height ||
                    framebuffer.RowBytes < stride ||
                    !framebuffer.Format.Equals(PixelFormat.Bgra8888) ||
                    !framebuffer.AlphaFormat.Equals(AlphaFormat.Premul))
                    return null;
                for (var row = 0; row < size.Height; row++)
                    Marshal.Copy(pixels, checked(row * stride),
                        IntPtr.Add(framebuffer.Address,
                            checked(row * framebuffer.RowBytes)), stride);
            }
            catch (Exception error)
            {
                // Preserve a copy/validation fault before lock retirement can
                // itself fail and replace the exception during unwinding.
                producerFailure = error;
                throw;
            }
            finally
            {
                Exception? framebufferFailure = null;
                TryDisposeOwned(ref framebuffer, ref retirementFailed, ref framebufferFailure);
                if (producerFailure is null && framebufferFailure is not null)
                    ExceptionDispatchInfo.Capture(framebufferFailure).Throw();
            }

            // The caller receives the bitmap only after every decoder/input
            // resource has acknowledged retirement. A fault keeps bitmap
            // ownership here, where the finally below still retires it.
            DisposeOwned(ref codec, ref retirementFailed);
            DisposeOwned(ref input, ref retirementFailed);
            var adopted = bitmap;
            bitmap = null;
            return adopted;
        }
        catch (Exception error)
        {
            producerFailure = error;
            throw;
        }
        finally
        {
            Exception? cleanupFailure = null;
            try
            {
                // Attempt each resource once. Keep the first failure rather
                // than replacing it with a later cleanup fault.
                TryDisposeOwned(ref framebuffer, ref retirementFailed, ref cleanupFailure);
                TryDisposeOwned(ref codec, ref retirementFailed, ref cleanupFailure);
                TryDisposeOwned(ref input, ref retirementFailed, ref cleanupFailure);
                TryDisposeOwned(ref bitmap, ref retirementFailed, ref cleanupFailure);
            }
            finally
            {
                if (pixels is not null) CryptographicOperations.ZeroMemory(pixels);
            }
            if (producerFailure is null && cleanupFailure is not null)
                ExceptionDispatchInfo.Capture(cleanupFailure).Throw();
        }
    }

    private static void DisposeOwned<T>(ref T? resource, ref bool retirementFailed)
        where T : class, IDisposable
    {
        var retiring = resource;
        resource = null;
        if (retiring is null) return;
        try { retiring.Dispose(); }
        catch
        {
            retirementFailed = true;
            throw;
        }
    }

    private static void TryDisposeOwned<T>(ref T? resource,
        ref bool retirementFailed, ref Exception? firstFailure)
        where T : class, IDisposable
    {
        try { DisposeOwned(ref resource, ref retirementFailed); }
        catch (Exception error) { firstFailure ??= error; }
    }
}
