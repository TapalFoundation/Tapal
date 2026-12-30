using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Avalonia.Platform;
using SkiaSharp;

namespace Tapal.App.Services;

/// <summary>
/// Builds a bounded, text-only PDF from the already-approved printable message
/// projection. The embedded Inter font makes the supported Unicode repertoire
/// independent of whichever fonts happen to be installed on a device.
/// </summary>
internal static class PrintablePdfComposer
{
    internal const int MaximumInputCharacters = 128 * 1024;
    private const int MaximumPages = 64;
    private const int MaximumPdfBytes = 4 * 1024 * 1024;
    private const int LinesPerPage = 48;
    private const int MaximumCharactersPerPhysicalLine = 512;
    private const float PageWidth = 612;
    private const float PageHeight = 792;
    private const float LeftMargin = 48;
    private const float RightMargin = 48;
    private const float FirstBaseline = 60;
    private const float LineHeight = 14;
    private const float FontSize = 10.5f;
    private static readonly Uri InterRegularFont = new("avares://Avalonia.Fonts.Inter/Assets/Inter-Regular.ttf");

    internal enum Failure
    {
        None,
        UnsupportedText,
        TooLarge,
        RendererUnavailable
    }

    internal static bool TryCreate(string text, out byte[] pdf, out Failure failure)
    {
        pdf = [];
        failure = Failure.None;
        if (text is null)
        {
            failure = Failure.UnsupportedText;
            return false;
        }
        if (text.Length > MaximumInputCharacters)
        {
            failure = Failure.TooLarge;
            return false;
        }

        // A simple, left-to-right font run cannot safely shape combining marks,
        // bidi scripts, emoji sequences, or arbitrary fallback fonts. Keep the
        // advertised repertoire narrow; never substitute a missing glyph.
        foreach (var character in text)
        {
            if (character is '\r' or '\n') continue;
            if (!IsSupportedCharacter(character))
            {
                failure = Failure.UnsupportedText;
                return false;
            }
        }

        try
        {
            using var fontStream = AssetLoader.Open(InterRegularFont, null);
            using var typeface = SKTypeface.FromStream(fontStream, 0);
            if (typeface is null)
            {
                failure = Failure.RendererUnavailable;
                return false;
            }
            using var font = new SKFont(typeface, FontSize, 1, 0);
            using var paint = new SKPaint { Color = SKColors.Black, IsAntialias = true };
            foreach (var character in text)
            {
                if (character is '\r' or '\n') continue;
                if (font.GetGlyph(character) == 0)
                {
                    failure = Failure.UnsupportedText;
                    return false;
                }
            }

            if (!TryWrap(text, font, paint, out var lines))
            {
                failure = Failure.TooLarge;
                return false;
            }

            using var output = new BoundedPdfStream(MaximumPdfBytes);
            try
            {
                using var document = SKDocument.CreatePdf(output);
                if (document is null)
                {
                    failure = Failure.RendererUnavailable;
                    return false;
                }
                var pageCount = Math.Max(1, (lines.Count + LinesPerPage - 1) / LinesPerPage);
                for (var page = 0; page < pageCount; page++)
                {
                    var canvas = document.BeginPage(PageWidth, PageHeight);
                    if (canvas is null)
                    {
                        failure = Failure.RendererUnavailable;
                        return false;
                    }
                    for (var line = 0; line < LinesPerPage; line++)
                    {
                        var index = page * LinesPerPage + line;
                        if (index == lines.Count) break;
                        canvas.DrawText(lines[index], LeftMargin, FirstBaseline + line * LineHeight, SKTextAlign.Left, font, paint);
                    }
                    document.EndPage();
                }
                document.Close();
                var written = output.GetBuffer().AsSpan(0, checked((int)output.Length));
                if (!written.StartsWith("%PDF-"u8) ||
                    written[^Math.Min(written.Length, 64)..].IndexOf("%%EOF"u8) < 0)
                {
                    failure = Failure.RendererUnavailable;
                    return false;
                }
                pdf = output.ToArray();
                return true;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(output.GetBuffer());
            }
        }
        catch (PdfLimitExceededException)
        {
            failure = Failure.TooLarge;
            return false;
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or
            ArgumentException or NotSupportedException or DllNotFoundException or EntryPointNotFoundException or TypeInitializationException)
        {
            // The caller reports a content-free error; do not expose message text
            // through native-renderer diagnostics or an audit event.
            failure = Failure.RendererUnavailable;
            return false;
        }
    }

    private static bool IsSupportedCharacter(char character)
    {
        var category = CharUnicodeInfo.GetUnicodeCategory(character);
        if (category is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.Surrogate or
            UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or
            UnicodeCategory.EnclosingMark or UnicodeCategory.OtherNotAssigned or UnicodeCategory.PrivateUse or
            UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
            return false;

        return character is >= '\u0020' and <= '\u024f' or
            >= '\u0370' and <= '\u052f' or
            >= '\u1e00' and <= '\u1eff' or
            >= '\u2000' and <= '\u206f' or
            >= '\u20a0' and <= '\u20cf';
    }

    private static bool TryWrap(string text, SKFont font, SKPaint paint, out List<string> lines)
    {
        lines = [];
        var normalized = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        var current = new StringBuilder();
        var currentAdvance = 0f;
        // Measuring each whole growing prefix is quadratic on a long unbroken
        // line. Sum one-glyph advances, with a small layout reserve, and verify
        // every completed line with a single full-run measurement.
        var usableWidth = PageWidth - LeftMargin - RightMargin - 8;
        foreach (var character in normalized)
        {
            if (character == '\n')
            {
                if (!AddLine(current.ToString(), font, paint, lines)) return false;
                current.Clear();
                currentAdvance = 0;
                continue;
            }

            var glyphAdvance = font.MeasureText(character.ToString(), paint);
            if (!float.IsFinite(glyphAdvance) || glyphAdvance <= 0 || glyphAdvance > usableWidth)
                return false;
            if (current.Length == MaximumCharactersPerPhysicalLine ||
                currentAdvance + glyphAdvance > usableWidth)
            {
                if (!AddLine(current.ToString(), font, paint, lines)) return false;
                current.Clear();
                currentAdvance = 0;
            }
            current.Append(character);
            currentAdvance += glyphAdvance;
        }
        return AddLine(current.ToString(), font, paint, lines);
    }

    private static bool AddLine(string line, SKFont font, SKPaint paint, List<string> lines)
    {
        if (lines.Count == MaximumPages * LinesPerPage) return false;
        var measuredWidth = font.MeasureText(line, paint);
        if (!float.IsFinite(measuredWidth) || measuredWidth < 0 ||
            measuredWidth > PageWidth - LeftMargin - RightMargin)
            return false;
        lines.Add(line);
        return true;
    }

    private sealed class BoundedPdfStream(int maximumBytes) : MemoryStream
    {
        public override int Capacity
        {
            get => base.Capacity;
            set
            {
                if (value > maximumBytes) throw new PdfLimitExceededException();
                base.Capacity = value;
            }
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            Admit(count);
            base.Write(buffer, offset, count);
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            Admit(buffer.Length);
            base.Write(buffer);
        }

        public override void WriteByte(byte value)
        {
            Admit(1);
            base.WriteByte(value);
        }

        public override void SetLength(long value)
        {
            if (value > maximumBytes) throw new PdfLimitExceededException();
            base.SetLength(value);
        }

        private void Admit(int count)
        {
            if (count > maximumBytes || Position > maximumBytes - count)
                throw new PdfLimitExceededException();
        }
    }

    private sealed class PdfLimitExceededException : IOException { }
}
