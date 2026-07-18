using System.Text.RegularExpressions;

namespace Tapal.Import.AppleMail;

public sealed record AppleMailSignatureParseResult(
    IReadOnlyList<AppleMailSignature> Signatures,
    IReadOnlyList<string> Errors);

public sealed class AppleMailSignatureParser
{
    private static readonly Regex HtmlTitleRegex = new(
        @"<title[^>]*>(?<value>.*?)</title>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant);

    public async Task<AppleMailSignatureParseResult> ParseAsync(
        IReadOnlyList<string> signatureFiles,
        CancellationToken cancellationToken)
    {
        var signatures = new List<AppleMailSignature>();
        var errors = new List<string>();
        foreach (var file in signatureFiles.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                var text = await File.ReadAllTextAsync(file, cancellationToken);
                var signature = ParseFile(file, text);
                if (signature is not null)
                {
                    signatures.Add(signature);
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                errors.Add($"{file}: Apple Mail signature import skipped: {exception.Message}");
            }
        }

        return new AppleMailSignatureParseResult(signatures, errors);
    }

    private static AppleMailSignature? ParseFile(string file, string text)
    {
        var html = StripSignaturePreamble(text).Trim();
        if (string.IsNullOrWhiteSpace(html))
        {
            return null;
        }

        var fileName = Path.GetFileNameWithoutExtension(file);
        var name = TitleFromHtml(html);
        if (string.IsNullOrWhiteSpace(name))
        {
            name = fileName;
        }

        return new AppleMailSignature(
            SourceId: StableId(fileName, html),
            SourceFile: file,
            Name: name,
            SignatureHtml: html);
    }

    private static string StripSignaturePreamble(string text)
    {
        var normalized = text.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n');
        var separator = normalized.IndexOf("\n\n", StringComparison.Ordinal);
        if (separator < 0)
        {
            return normalized;
        }

        var preamble = normalized[..separator];
        return preamble.Contains("Content-", StringComparison.OrdinalIgnoreCase) ||
            preamble.Contains("Message-Id:", StringComparison.OrdinalIgnoreCase) ||
            preamble.Contains("Mime-Version:", StringComparison.OrdinalIgnoreCase)
                ? normalized[(separator + 2)..]
                : normalized;
    }

    private static string TitleFromHtml(string html)
    {
        var match = HtmlTitleRegex.Match(html);
        return match.Success
            ? System.Net.WebUtility.HtmlDecode(match.Groups["value"].Value).Trim()
            : string.Empty;
    }

    private static string StableId(params string[] parts)
    {
        var joined = string.Join('\u001f', parts);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(joined)))[..16].ToLowerInvariant();
    }
}
