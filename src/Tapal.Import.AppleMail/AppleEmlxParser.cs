using System.Text;
using System.Security.Cryptography;
using Tapal.Core.Domain;
using Tapal.Core.Mime;

namespace Tapal.Import.AppleMail;

public sealed class AppleEmlxParser
{
    public async Task<AppleMailParsedMessage> ParseAsync(
        string path,
        string accountId,
        string folderId,
        CancellationToken cancellationToken)
    {
        var bytes = await File.ReadAllBytesAsync(path, cancellationToken);
        var lineEnd = Array.IndexOf(bytes, (byte)'\n');
        if (lineEnd < 0)
        {
            throw new InvalidDataException($"Invalid .emlx file without length prefix: {path}");
        }

        var lengthText = Encoding.ASCII.GetString(bytes, 0, lineEnd).Trim();
        var rawStart = lineEnd + 1;
        var rawLength = int.TryParse(lengthText, out var parsedLength)
            ? Math.Min(parsedLength, bytes.Length - rawStart)
            : bytes.Length - rawStart;
        var rawMime = DecodeMessageBytes(bytes.AsSpan(rawStart, rawLength));
        var fallbackId = $"raw-{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(NormalizeRaw(rawMime)))).ToLowerInvariant()}";
        var parsed = SimpleMimeParser.Parse(rawMime, fallbackId);
        var providerMessageId = string.Equals(parsed.MessageId, fallbackId, StringComparison.Ordinal)
            ? null
            : parsed.MessageId;
        var storageMessageId = NamespacedMessageId(accountId, parsed.MessageId);
        var preview = FirstLine(parsed.PlainTextBody);
        var summary = new MailMessageSummary(
            Id: storageMessageId,
            AccountId: accountId,
            FolderId: folderId,
            From: parsed.From,
            To: parsed.To,
            Cc: parsed.Cc,
            Subject: parsed.Subject,
            BodyPreview: preview,
            Date: parsed.Date,
            IsRead: true,
            IsFlagged: false,
            HasAttachments: parsed.Attachments.Count > 0,
            ThreadId: providerMessageId,
            ProviderMessageId: providerMessageId);

        return new AppleMailParsedMessage(
            new MailMessage(
                summary,
                parsed.PlainTextBody,
                parsed.HtmlBody,
                [new MimePart("message/rfc822", null, rawMime.Length, $"apple-mail/{summary.Id}.eml")],
                [],
                IsBodyTruncated: false),
            rawMime,
            path,
            parsed.Attachments);
    }

    private static string DecodeMessageBytes(ReadOnlySpan<byte> bytes)
    {
        try
        {
            return Encoding.UTF8.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            return Encoding.Latin1.GetString(bytes);
        }
    }

    private static string NamespacedMessageId(string accountId, string sourceIdentity)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes($"{accountId}\u001f{sourceIdentity}"));
        return $"apple-import-{Convert.ToHexString(bytes)[..24].ToLowerInvariant()}";
    }

    private static string NormalizeRaw(string raw) =>
        raw.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .TrimEnd('\n');

    private static string FirstLine(string value) =>
        value.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? string.Empty;
}
