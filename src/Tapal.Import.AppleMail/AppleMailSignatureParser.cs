using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Tapal.Platform;

namespace Tapal.Import.AppleMail;

public sealed record AppleMailSignatureParseResult(
    IReadOnlyList<AppleMailSignature> Signatures,
    IReadOnlyList<string> Errors)
{
    public bool IsComplete { get; init; } = true;
    public int ReviewCount { get; init; }
}

/// <summary>Explicit resource policy; these are not Apple signature format maxima.</summary>
public sealed record AppleMailSignatureLimits(
    LocalSourceTextLimits Input,
    int MaximumFiles,
    int MaximumRetainedCharacters,
    int MaximumTitleCharacters,
    int MaximumErrors)
{
    public static AppleMailSignatureLimits Default { get; } = new(
        new LocalSourceTextLimits(1024 * 1024, 1024 * 1024, 256 * 1024, 16384),
        256, 32 * 1024 * 1024, 4096, 256);

    public void Validate()
    {
        ArgumentNullException.ThrowIfNull(Input);
        Input.Validate();
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaximumFiles);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MaximumFiles, Array.MaxLength);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaximumRetainedCharacters);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MaximumRetainedCharacters, Array.MaxLength);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaximumTitleCharacters);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MaximumTitleCharacters, Input.MaximumCharacters);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaximumErrors);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MaximumErrors, Array.MaxLength);
    }
}

public sealed class AppleMailSignatureParser
{
    private static readonly Regex HtmlTitleRegex = new(
        @"<title[^>]*>(?<value>.*?)</title>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(250));

    public Task<AppleMailSignatureParseResult> ParseAsync(
        IReadOnlyList<string> signatureFiles,
        CancellationToken cancellationToken) =>
        ParseAsync(signatureFiles, AppleMailSignatureLimits.Default, cancellationToken);

    public Task<AppleMailSignatureParseResult> ParseAsync(
        IReadOnlyList<string> signatureFiles,
        AppleMailSignatureLimits limits,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(signatureFiles);
        ArgumentNullException.ThrowIfNull(limits);
        limits.Validate();
        var count = signatureFiles.Count;
        if (count > limits.MaximumFiles)
        {
            return Task.FromResult(new AppleMailSignatureParseResult([], [
                "Apple Mail signature source-file limit exceeded; no signature files were processed."])
            { IsComplete = false, ReviewCount = 1 });
        }

        // Snapshot before returning a task; exact lexical identity does not merge
        // distinct files on case-sensitive volumes. Preserve lexical names for IDs.
        var files = new List<string>(count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var file = signatureFiles[index];
            if (string.IsNullOrWhiteSpace(file) || file.Length > 32768 || file.Contains('\0'))
                throw new ArgumentException("A signature source path is missing or exceeds the path policy.", nameof(signatureFiles));
            if (seen.Add(file)) files.Add(file);
        }
        return ParseCoreAsync(files.ToArray(), limits with { Input = limits.Input with { } }, cancellationToken);
    }

    private static async Task<AppleMailSignatureParseResult> ParseCoreAsync(
        string[] files, AppleMailSignatureLimits limits, CancellationToken cancellationToken)
    {
        var signatures = new List<AppleMailSignature>();
        var errors = new List<string>();
        var reviewCount = 0;
        long retainedCharacters = 0;
        void Review(string detail)
        {
            reviewCount = checked(reviewCount + 1);
            if (errors.Count < limits.MaximumErrors)
                errors.Add(detail.Length <= 2048 ? detail : detail[..2047] + "…");
            else
                errors[^1] = "Further Apple Mail signature details omitted; ReviewCount includes every observed issue.";
        }

        foreach (var file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            AppleMailSignature? signature;
            try
            {
                var text = await BoundedLocalTextReader.ReadAsync(file, limits.Input,
                    SourceDirectoryLinkPolicy.Reject, cancellationToken);
                signature = ParseFile(file, text, limits, cancellationToken);
            }
            catch (Exception exception) when (
                exception is not SourceAdmissionException { Reason: SourceAdmissionFailureReason.UnsupportedPlatform } &&
                (exception is IOException or UnauthorizedAccessException or InvalidDataException or FormatException or RegexMatchTimeoutException))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var detail = exception is RegexMatchTimeoutException
                    ? "signature title parsing exceeded its work limit"
                    : "source could not be admitted or parsed";
                Review($"{Path.GetFileName(file)}: Apple Mail signature import skipped: {detail}");
                continue;
            }

            if (signature is null) continue;
            // Count all retained projected strings, not only the HTML body.
            var size = (long)signature.SourceId.Length + signature.SourceFile.Length +
                signature.Name.Length + signature.SignatureHtml.Length;
            if (size > limits.MaximumRetainedCharacters - retainedCharacters)
            {
                Review("Apple Mail signature retained-character limit reached; this file and remaining sources were not imported. Earlier complete signatures were retained.");
                break;
            }
            cancellationToken.ThrowIfCancellationRequested();
            retainedCharacters += size;
            signatures.Add(signature);
        }
        cancellationToken.ThrowIfCancellationRequested();
        return new AppleMailSignatureParseResult(Array.AsReadOnly(signatures.ToArray()), Array.AsReadOnly(errors.ToArray()))
        { IsComplete = reviewCount == 0, ReviewCount = reviewCount };
    }

    private static AppleMailSignature? ParseFile(string file, string text,
        AppleMailSignatureLimits limits, CancellationToken cancellationToken)
    {
        var normalized = NormalizeNewlines(text, cancellationToken);
        var separator = -1;
        for (var index = 0; index + 1 < normalized.Length; index++)
        {
            if ((index & 16383) == 0) cancellationToken.ThrowIfCancellationRequested();
            if (normalized[index] == '\n' && normalized[index + 1] == '\n')
            { separator = index; break; }
        }
        var start = separator >= 0 && HasPreambleMarker(normalized.AsSpan(0, separator), cancellationToken)
            ? separator + 2 : 0;
        var end = normalized.Length;
        while (start < end && char.IsWhiteSpace(normalized[start]))
        {
            if ((start & 16383) == 0) cancellationToken.ThrowIfCancellationRequested();
            start++;
        }
        while (end > start && char.IsWhiteSpace(normalized[end - 1]))
        {
            if ((end & 16383) == 0) cancellationToken.ThrowIfCancellationRequested();
            end--;
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (start == end) return null;
        if (end - start > limits.Input.MaximumCharacters)
            throw new InvalidDataException("Normalized signature HTML exceeds its character limit.");
        var html = normalized[start..end];
        var match = HtmlTitleRegex.Match(html);
        cancellationToken.ThrowIfCancellationRequested();
        var name = match.Success ? System.Net.WebUtility.HtmlDecode(match.Groups["value"].Value).Trim() : string.Empty;
        cancellationToken.ThrowIfCancellationRequested();
        var fileName = Path.GetFileNameWithoutExtension(file);
        if (string.IsNullOrWhiteSpace(name)) name = fileName;
        if (name.Length > limits.MaximumTitleCharacters)
            throw new InvalidDataException("Signature title exceeds its character limit.");
        return new AppleMailSignature(StableId(fileName, html, cancellationToken), file, name, html);
    }

    private static string NormalizeNewlines(string text, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var buffer = new char[text.Length];
        try
        {
            var length = 0;
            var work = 0;
            for (var index = 0; index < text.Length; index++)
            {
                if ((work++ & 16383) == 0) cancellationToken.ThrowIfCancellationRequested();
                var value = text[index];
                if (value == '\r')
                {
                    if (index + 1 < text.Length && text[index + 1] == '\n') index++;
                    value = '\n';
                }
                buffer[length++] = value;
            }
            cancellationToken.ThrowIfCancellationRequested();
            return new string(buffer, 0, length);
        }
        finally { Array.Clear(buffer); }
    }

    private static bool HasPreambleMarker(ReadOnlySpan<char> preamble, CancellationToken cancellationToken)
    {
        for (var offset = 0; offset < preamble.Length; offset += 16384)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Overlap includes markers that cross a chunk boundary.
            var chunk = preamble.Slice(offset, Math.Min(16400, preamble.Length - offset));
            if (chunk.Contains("Content-", StringComparison.OrdinalIgnoreCase) ||
                chunk.Contains("Message-Id:", StringComparison.OrdinalIgnoreCase) ||
                chunk.Contains("Mime-Version:", StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    private static string StableId(string fileName, string html, CancellationToken cancellationToken)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[32768];
        byte[]? digest = null;
        try
        {
            void Append(string value)
            {
                var encoder = Encoding.UTF8.GetEncoder();
                var offset = 0;
                bool complete;
                do
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    encoder.Convert(value.AsSpan(offset), buffer.AsSpan(), true,
                        out var consumed, out var written, out complete);
                    hash.AppendData(buffer.AsSpan(0, written));
                    offset += consumed;
                } while (!complete);
            }
            Append(fileName);
            buffer[0] = 0x1f;
            hash.AppendData(buffer.AsSpan(0, 1));
            Append(html);
            cancellationToken.ThrowIfCancellationRequested();
            digest = hash.GetHashAndReset();
            return Convert.ToHexStringLower(digest.AsSpan(0, 8));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(buffer);
            if (digest is not null) CryptographicOperations.ZeroMemory(digest);
        }
    }
}
