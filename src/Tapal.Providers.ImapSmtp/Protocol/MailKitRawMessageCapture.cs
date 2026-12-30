using System.Security.Cryptography;
using MimeKit;
using Tapal.Core.Domain;

namespace Tapal.Providers.ImapSmtp.Protocol;

internal static class MailKitRawMessageCapture
{
    internal const int MaximumMessageBytes = 64 * 1024 * 1024;
    internal const long MaximumPopBatchRawBytes = 256L * 1024 * 1024;
    internal const int MaximumPopBatchDecodedAttachmentBytes = ProviderContentPayloadLimits.MaximumAggregateAttachmentBytes;
    internal const int MaximumPopBatchAttachments = ProviderContentPayloadLimits.MaximumAttachments;

    // Bounds our copy after MailKit returns its stream, not MailKit's network
    // buffering, parsed MIME objects or total process memory.
    internal static async Task<byte[]> ReadAsync(Stream source, int maximumBytes, CancellationToken ct)
    {
        var chunks = new List<(byte[] Bytes, int Count)>();
        byte[]? current = null;
        byte[]? result = null;
        var probe = new byte[1];
        var total = 0;
        try
        {
            ArgumentOutOfRangeException.ThrowIfNegative(maximumBytes);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(maximumBytes, MaximumMessageBytes);
            ct.ThrowIfCancellationRequested();
            while (total < maximumBytes)
            {
                current = new byte[Math.Min(64 * 1024, maximumBytes - total)];
                var used = 0;
                while (used < current.Length)
                {
                    var read = await source.ReadAsync(current.AsMemory(used), ct).ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                    if (read == 0) break;
                    used += read;
                }
                chunks.Add((current, used));
                var capacity = current.Length;
                current = null;
                total += used;
                if (used < capacity) break;
            }
            if (total == maximumBytes)
            {
                var trailing = await source.ReadAsync(probe.AsMemory(), ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (trailing != 0)
                    throw new InvalidDataException($"The fetched message exceeds the {maximumBytes}-byte raw MIME limit.");
            }
            ct.ThrowIfCancellationRequested();
            result = new byte[total];
            var offset = 0;
            foreach (var chunk in chunks)
            {
                ct.ThrowIfCancellationRequested();
                chunk.Bytes.AsSpan(0, chunk.Count).CopyTo(result.AsSpan(offset));
                offset += chunk.Count;
            }
            ct.ThrowIfCancellationRequested();
            return result;
        }
        catch
        {
            if (result is not null) CryptographicOperations.ZeroMemory(result);
            throw;
        }
        finally
        {
            if (current is not null) CryptographicOperations.ZeroMemory(current);
            foreach (var chunk in chunks) CryptographicOperations.ZeroMemory(chunk.Bytes);
            CryptographicOperations.ZeroMemory(probe);
        }
    }

    internal static async Task<IReadOnlyList<RemoteAttachment>> ReadAttachmentsAsync(
        MimeMessage message, int maximumAttachments, int maximumAggregateBytes, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentOutOfRangeException.ThrowIfNegative(maximumAttachments);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maximumAttachments, ProviderContentPayloadLimits.MaximumAttachments);
        ArgumentOutOfRangeException.ThrowIfNegative(maximumAggregateBytes);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maximumAggregateBytes, ProviderContentPayloadLimits.MaximumAggregateAttachmentBytes);
        var attachments = new List<RemoteAttachment>();
        var examined = 0;
        var aggregateBytes = 0;
        try
        {
            // This legacy projection retains only MimePart attachments. Count all
            // advertised occurrences, including ignored MessageParts, so the
            // enumeration itself also has a finite budget.
            foreach (var entity in message.Attachments)
            {
                ct.ThrowIfCancellationRequested();
                if (examined >= maximumAttachments)
                    throw new InvalidDataException("The fetched message exceeds its decoded attachment count limit.");
                examined++;
                if (entity is not MimeKit.MimePart part) continue;
                var remainingBytes = maximumAggregateBytes - aggregateBytes;
                var maximumPartBytes = Math.Min(ProviderContentPayloadLimits.MaximumAttachmentBytes, remainingBytes);
                var bytes = await BoundedMimeAttachmentDecoder.DecodeAsync(part, maximumPartBytes, ct)
                    .ConfigureAwait(false);
                var transferred = false;
                try
                {
                    attachments.Add(new RemoteAttachment(part.FileName ?? "attachment", part.ContentType.MimeType, bytes));
                    aggregateBytes += bytes.Length;
                    transferred = true;
                }
                finally
                {
                    if (!transferred) CryptographicOperations.ZeroMemory(bytes);
                }
            }
            ct.ThrowIfCancellationRequested();
            return attachments;
        }
        catch
        {
            ClearAttachments(attachments);
            throw;
        }
    }

    internal static void ClearAttachments(IReadOnlyList<RemoteAttachment>? attachments)
    {
        if (attachments is not null)
            foreach (var attachment in attachments) CryptographicOperations.ZeroMemory(attachment.Content);
    }

    internal static void Clear(RemoteMessage message)
    {
        CryptographicOperations.ZeroMemory(message.RawMime);
        ClearAttachments(message.Attachments);
    }
}
