using System.Security.Cryptography;
using System.Runtime.CompilerServices;
using System.Text;
using Tapal.Core.Domain;
using Tapal.Core.Mime;

namespace Tapal.Import.Thunderbird;

public sealed class ThunderbirdMboxParser
{
    public async Task<IReadOnlyList<MailMessage>> ParseMboxAsync(
        string path,
        string accountId,
        string folderId,
        int? maxMessages,
        CancellationToken cancellationToken)
    {
        var parsed = await ParseMboxEntriesAsync(path, accountId, folderId, maxMessages, cancellationToken);
        return parsed.Select(message => message.Message).ToArray();
    }

    public async Task<IReadOnlyList<ThunderbirdParsedMessage>> ParseMboxEntriesAsync(
        string path,
        string accountId,
        string folderId,
        int? maxMessages,
        CancellationToken cancellationToken)
    {
        var limit = Math.Max(0, maxMessages ?? int.MaxValue);
        if (limit == 0)
        {
            return [];
        }

        var messages = new List<ThunderbirdParsedMessage>(Math.Min(limit, 256));
        await foreach (var message in EnumerateMboxEntriesAsync(
                           path,
                           accountId,
                           folderId,
                           limit,
                           cancellationToken))
        {
            messages.Add(message);
        }

        return messages;
    }

    public async IAsyncEnumerable<ThunderbirdParsedMessage> EnumerateMboxEntriesAsync(
        string path,
        string accountId,
        string folderId,
        int? maxMessages,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var raw in EnumerateRawMboxMessagesAsync(path, maxMessages, cancellationToken))
        {
            yield return ToParsedMessage(raw, accountId, folderId);
        }
    }

    public async IAsyncEnumerable<string> EnumerateRawMboxMessagesAsync(
        string path,
        int? maxMessages,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var limit = Math.Max(0, maxMessages ?? int.MaxValue);
        if (limit == 0)
        {
            yield break;
        }

        await using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 81920,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var reader = new StreamReader(stream, detectEncodingFromByteOrderMarks: true);
        var current = new StringBuilder();
        var yielded = 0;
        while (await reader.ReadLineAsync(cancellationToken) is { } line)
        {
            if (line.StartsWith("From ", StringComparison.Ordinal) && current.Length > 0)
            {
                var raw = current.ToString().TrimEnd('\r', '\n');
                current.Clear();
                if (!string.IsNullOrWhiteSpace(raw))
                {
                    yield return raw;
                    yielded++;
                    if (yielded >= limit)
                    {
                        yield break;
                    }
                }

                continue;
            }

            if (!line.StartsWith("From ", StringComparison.Ordinal))
            {
                current.AppendLine(line.StartsWith(">From ", StringComparison.Ordinal) ? line[1..] : line);
            }
        }

        if (current.Length > 0 && yielded < limit)
        {
            var raw = current.ToString().TrimEnd('\r', '\n');
            if (!string.IsNullOrWhiteSpace(raw))
            {
                yield return raw;
            }
        }
    }

    public async Task<MailMessage> ParseEmlAsync(
        string path,
        string accountId,
        string folderId,
        CancellationToken cancellationToken)
    {
        var parsed = await ParseEmlEntryAsync(path, accountId, folderId, cancellationToken);
        return parsed.Message;
    }

    public async Task<ThunderbirdParsedMessage> ParseEmlEntryAsync(
        string path,
        string accountId,
        string folderId,
        CancellationToken cancellationToken)
    {
        var content = await File.ReadAllTextAsync(path, cancellationToken);
        return ToParsedMessage(content, accountId, folderId);
    }

    private static ThunderbirdParsedMessage ToParsedMessage(
        string raw,
        string accountId,
        string folderId)
    {
        var fallbackId = $"raw-{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(NormalizeRaw(raw)))).ToLowerInvariant()}";
        var parsed = SimpleMimeParser.Parse(raw, fallbackId);
        var providerMessageId = string.Equals(parsed.MessageId, fallbackId, StringComparison.Ordinal)
            ? null
            : parsed.MessageId;
        var storageMessageId = NamespacedMessageId(accountId, parsed.MessageId);
        var summary = new MailMessageSummary(
            storageMessageId,
            accountId,
            folderId,
            parsed.From,
            parsed.To,
            parsed.Cc,
            parsed.Subject,
            FirstLine(parsed.PlainTextBody),
            parsed.Date,
            IsRead: true,
            IsFlagged: false,
            HasAttachments: parsed.Attachments.Count > 0,
            ThreadId: providerMessageId,
            ProviderMessageId: providerMessageId);
        return new ThunderbirdParsedMessage(
            new MailMessage(
                summary,
                parsed.PlainTextBody,
                parsed.HtmlBody,
                [new MimePart("message/rfc822", null, raw.Length, $"thunderbird/{summary.Id}.eml")],
                [],
                IsBodyTruncated: false),
            raw,
            parsed.Attachments);
    }

    private static string NamespacedMessageId(string accountId, string sourceIdentity)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes($"{accountId}\u001f{sourceIdentity}"));
        return $"thunderbird-import-{Convert.ToHexString(bytes)[..24].ToLowerInvariant()}";
    }

    private static string NormalizeRaw(string raw) =>
        raw.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .TrimEnd('\n');

    private static string FirstLine(string value) =>
        value.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? string.Empty;
}
