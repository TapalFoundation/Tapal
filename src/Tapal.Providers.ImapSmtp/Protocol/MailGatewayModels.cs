using System.Security.Cryptography;
using MimeKit;
using Tapal.Core.Domain;
using DomainMimePart = Tapal.Core.Domain.MimePart;

namespace Tapal.Providers.ImapSmtp.Protocol;

public sealed record RemoteMailFolder(
    string Id,
    string DisplayName,
    string ProviderPath,
    WellKnownFolder Kind,
    long TotalCount,
    long UnreadCount,
    bool SupportsIdle);

public sealed record RemoteMessageSummary(
    string ProviderMessageId,
    string? ThreadId,
    string From,
    IReadOnlyList<string> To,
    IReadOnlyList<string> Cc,
    string Subject,
    string BodyPreview,
    DateTimeOffset Date,
    bool IsRead,
    bool IsFlagged,
    bool HasAttachments,
    uint? UidValidity = null);

public sealed record RemoteMessageSearchQuery(
    string? Text,
    string? From,
    string? To,
    DateOnly? After,
    DateOnly? Before,
    bool UnreadOnly,
    bool FlaggedOnly,
    bool HasAttachments);

public sealed record RemoteMessage(
    RemoteMessageSummary Summary,
    string PlainTextBody,
    string? HtmlBody,
    byte[] RawMime,
    IReadOnlyList<DomainMimePart> Parts,
    IReadOnlyList<RemoteAttachment> Attachments);

/// <summary>Acknowledged move; a null destination requires identity reconciliation before further mutations.</summary>
public sealed record RemoteMessageMoveResult(
    RemoteMessageLocation? Destination,
    uint SourceUidValidity,
    uint? DestinationUidValidity);

public sealed record RemoteMessageState(
    bool Exists,
    bool IsRead,
    bool IsFlagged,
    bool IsDeleted)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasPositiveReadObservation { get; init; }
}

public sealed record SendMailResult(
    bool Sent,
    string ProviderMessageId,
    DateTimeOffset CompletedAt,
    string? ErrorMessage = null);

public static class MimeKitMessageMapper
{
    /// <summary>
    /// Projects a parsed MIME message into an outbound request. Decoded
    /// attachment arrays belong to the returned request; callers handling
    /// sensitive content should clear them when finished.
    /// </summary>
    public static SendMailRequest FromMimeMessage(MimeMessage message) =>
        FromMimeMessage(message, CancellationToken.None);

    public static SendMailRequest FromMimeMessage(MimeMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        cancellationToken.ThrowIfCancellationRequested();
        var attachments = new List<RemoteAttachment>();
        var transferred = false;
        try
        {
            var count = 0;
            var aggregateBytes = 0;
            foreach (var entity in message.Attachments)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (++count > DraftRequestCapture.MaximumAttachments)
                    throw AttachmentLimit();
                if (entity is not MimeKit.MimePart part) continue;

                var remainingBytes = DraftRequestCapture.MaximumAggregateAttachmentBytes - aggregateBytes;
                var maximumBytes = Math.Min(DraftRequestCapture.MaximumAttachmentBytes, remainingBytes);
                var content = BoundedMimeAttachmentDecoder.Decode(part, maximumBytes, cancellationToken);
                var owned = false;
                try
                {
                    attachments.Add(new RemoteAttachment(
                        part.FileName ?? "attachment", part.ContentType.MimeType, content));
                    aggregateBytes += content.Length;
                    owned = true;
                }
                finally
                {
                    if (!owned) CryptographicOperations.ZeroMemory(content);
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            var request = new SendMailRequest(
                From: message.From.Mailboxes.FirstOrDefault()?.Address ?? string.Empty,
                To: message.To.Mailboxes.Select(mailbox => mailbox.Address).ToArray(),
                Cc: message.Cc.Mailboxes.Select(mailbox => mailbox.Address).ToArray(),
                Bcc: message.Bcc.Mailboxes.Select(mailbox => mailbox.Address).ToArray(),
                Subject: message.Subject ?? string.Empty,
                PlainTextBody: message.TextBody ?? string.Empty,
                HtmlBody: message.HtmlBody,
                Attachments: attachments.ToArray(),
                ClientOperationId: message.Headers[ProviderOperationIdentity.HeaderName]);
            cancellationToken.ThrowIfCancellationRequested();
            transferred = true;
            return request;
        }
        finally
        {
            if (!transferred)
                foreach (var attachment in attachments)
                    CryptographicOperations.ZeroMemory(attachment.Content);
        }
    }

    public static MimeMessage ToMimeMessage(SendMailRequest request)
    {
        var message = new MimeMessage();
        BodyBuilder? builder = null;
        try
        {
            message.From.Add(MailboxAddress.Parse(request.From));
            message.To.AddRange(request.To.Select(MailboxAddress.Parse));
            message.Cc.AddRange(request.Cc.Select(MailboxAddress.Parse));
            message.Bcc.AddRange(request.Bcc.Select(MailboxAddress.Parse));
            message.Subject = request.Subject;
            if (!string.IsNullOrWhiteSpace(request.ClientOperationId))
            {
                message.MessageId = ProviderOperationIdentity.ToMessageId(request.ClientOperationId);
                message.Headers[ProviderOperationIdentity.HeaderName] = request.ClientOperationId;
            }

            builder = new BodyBuilder
            {
                TextBody = request.PlainTextBody,
                HtmlBody = request.HtmlBody
            };

            foreach (var attachment in request.Attachments)
            {
                builder.Attachments.Add(
                    attachment.FileName,
                    attachment.Content,
                    ContentType.Parse(attachment.ContentType));
            }

            message.Body = builder.ToMessageBody();
            return message;
        }
        catch
        {
            // A malformed later attachment can fail before the body is assigned.
            // Dispose the already-created entities as well as the message while
            // preserving the original construction error for the caller.
            if (builder is not null)
            {
                foreach (var entity in builder.Attachments)
                {
                    try { entity.Dispose(); }
                    catch { }
                }
            }
            try { message.Dispose(); }
            catch { }
            throw;
        }
    }

    private static InvalidDataException AttachmentLimit() =>
        new("The MIME attachment projection exceeds the outbound draft limits.");
}
