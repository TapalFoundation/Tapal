using System.Security.Cryptography;
using System.Runtime.CompilerServices;
using System.Text;
using Tapal.Core.Domain;
using Tapal.Core.Mime;
using Tapal.Mime;
using Tapal.Platform;

namespace Tapal.Import.Thunderbird;

public sealed class ThunderbirdMboxParser
{
    // This compatibility API materializes text and attachments in memory. The
    // production Thunderbird importer uses the separate owned-byte pipeline.
    private const int MaximumSourceBytes = 32 * 1024 * 1024;
    private const int MaximumRecordBytes = 8 * 1024 * 1024;
    private const int MaximumMessages = 4096;
    private const int MaximumDecodedBytes = 16 * 1024 * 1024;
    private static readonly MimeImportLimits MimeLimits = new(
        MaximumRecordBytes, 64, 4096, MaximumRecordBytes,
        MaximumDecodedBytes, 4 * 1024 * 1024);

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
            yield return await ToParsedMessageAsync(raw, accountId, folderId, cancellationToken);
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

        var source = await ReadBoundedSourceAsync(path, MaximumSourceBytes, cancellationToken);
        try
        {
            using var reader = new StreamReader(new MemoryStream(source, writable: false),
                detectEncodingFromByteOrderMarks: true);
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
                        if (yielded == MaximumMessages)
                            throw new InvalidDataException("The legacy Thunderbird parser exceeds its message-count limit.");
                        EnsureRecordBound(raw);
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
                    var bodyLine = line.StartsWith(">From ", StringComparison.Ordinal) ? line[1..] : line;
                    if (bodyLine.Length > MaximumRecordBytes - current.Length - Environment.NewLine.Length)
                        throw new InvalidDataException("A legacy Thunderbird MBOX record exceeds its character limit.");
                    current.AppendLine(bodyLine);
                }
            }

            if (current.Length > 0 && yielded < limit)
            {
                var raw = current.ToString().TrimEnd('\r', '\n');
                if (!string.IsNullOrWhiteSpace(raw))
                {
                    if (yielded == MaximumMessages)
                        throw new InvalidDataException("The legacy Thunderbird parser exceeds its message-count limit.");
                    EnsureRecordBound(raw);
                    yield return raw;
                }
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(source);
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
        var content = await ReadBoundedTextAsync(path, MaximumRecordBytes, cancellationToken);
        return await ToParsedMessageAsync(content, accountId, folderId, cancellationToken);
    }

    private static async Task<ThunderbirdParsedMessage> ToParsedMessageAsync(
        string raw,
        string accountId,
        string folderId,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        EnsureRecordBound(raw);
        // The legacy string parser has no decoded-byte or entity admission. Run
        // the bounded byte parser first, then verify its eventual legacy output.
        var encoded = Encoding.UTF8.GetBytes(raw);
        try
        {
            using var admitted = await ByteMimeParser.ParseAsync(encoded, MimeLimits, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
        }
        finally
        {
            CryptographicOperations.ZeroMemory(encoded);
        }
        var fallbackId = $"raw-{Convert.ToHexString(HashUtf8(NormalizeRaw(raw))).ToLowerInvariant()}";
        var parsed = SimpleMimeParser.Parse(raw, fallbackId);
        EnsureDecodedBound(parsed);
        cancellationToken.ThrowIfCancellationRequested();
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

    private static void EnsureRecordBound(string raw)
    {
        if (raw.Length > MaximumRecordBytes || Encoding.UTF8.GetByteCount(raw) > MaximumRecordBytes)
            throw new InvalidDataException("A legacy Thunderbird MIME record exceeds its byte limit.");
    }

    private static void EnsureDecodedBound(ParsedMimeMessage parsed)
    {
        long total = Encoding.UTF8.GetByteCount(parsed.MessageId) +
            Encoding.UTF8.GetByteCount(parsed.From) +
            Encoding.UTF8.GetByteCount(parsed.Subject) +
            Encoding.UTF8.GetByteCount(parsed.PlainTextBody);
        foreach (var address in parsed.To) total += Encoding.UTF8.GetByteCount(address);
        foreach (var address in parsed.Cc) total += Encoding.UTF8.GetByteCount(address);
        foreach (var address in parsed.Bcc) total += Encoding.UTF8.GetByteCount(address);
        if (parsed.HtmlBody is not null) total += Encoding.UTF8.GetByteCount(parsed.HtmlBody);
        if (total > MaximumDecodedBytes)
            throw new InvalidDataException("A legacy Thunderbird MIME projection exceeds its decoded-byte limit.");
        foreach (var attachment in parsed.Attachments)
        {
            if (attachment.Content.Length > MaximumRecordBytes)
                throw new InvalidDataException("A legacy Thunderbird attachment exceeds its decoded-byte limit.");
            total += attachment.Content.Length;
            if (total > MaximumDecodedBytes)
                throw new InvalidDataException("A legacy Thunderbird MIME projection exceeds its decoded-byte limit.");
        }
    }

    private static async Task<string> ReadBoundedTextAsync(string path, int maximumBytes,
        CancellationToken cancellationToken)
    {
        var bytes = await ReadBoundedSourceAsync(path, maximumBytes, cancellationToken);
        try
        {
            using var reader = new StreamReader(new MemoryStream(bytes, writable: false),
                detectEncodingFromByteOrderMarks: true);
            return await reader.ReadToEndAsync(cancellationToken);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    private static async Task<byte[]> ReadBoundedSourceAsync(string path, int maximumBytes,
        CancellationToken cancellationToken)
    {
        await using var source = RegularFileSource.OpenRead(path, maximumBytes, cancellationToken,
            SourceDirectoryLinkPolicy.Reject);
        var observedLength = source.Length;
        if (observedLength < 0 || observedLength > maximumBytes)
            throw new InvalidDataException("The legacy Thunderbird source changed or exceeds its byte limit.");
        var length = checked((int)observedLength);
        var bytes = new byte[length];
        try
        {
            await source.ReadExactlyAsync(bytes, cancellationToken);
            var probe = new byte[1];
            try
            {
                if (await source.ReadAsync(probe, cancellationToken) != 0)
                    throw new InvalidDataException("The legacy Thunderbird source changed or exceeds its byte limit.");
            }
            finally { CryptographicOperations.ZeroMemory(probe); }
            return bytes;
        }
        catch
        {
            CryptographicOperations.ZeroMemory(bytes);
            throw;
        }
    }

    private static string NamespacedMessageId(string accountId, string sourceIdentity)
    {
        var bytes = HashUtf8($"{accountId}\u001f{sourceIdentity}");
        return $"thunderbird-import-{Convert.ToHexString(bytes)[..24].ToLowerInvariant()}";
    }

    private static byte[] HashUtf8(string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        try { return SHA256.HashData(bytes); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private static string NormalizeRaw(string raw) =>
        raw.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .TrimEnd('\n');

    private static string FirstLine(string value)
    {
        var start = 0;
        while (start < value.Length && (value[start] == '\r' || value[start] == '\n')) start++;
        var end = start;
        while (end < value.Length && value[end] != '\r' && value[end] != '\n') end++;
        return start == value.Length ? string.Empty : value[start..end];
    }
}
