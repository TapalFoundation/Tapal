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
    bool HasAttachments);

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

public sealed record RemoteMessageState(
    bool Exists,
    bool IsRead,
    bool IsFlagged,
    bool IsDeleted);

public sealed record SendMailResult(
    bool Sent,
    string ProviderMessageId,
    DateTimeOffset CompletedAt,
    string? ErrorMessage = null);

public static class MimeKitMessageMapper
{
    public static SendMailRequest FromMimeMessage(MimeMessage message) =>
        new(
            From: message.From.Mailboxes.FirstOrDefault()?.Address ?? string.Empty,
            To: message.To.Mailboxes.Select(mailbox => mailbox.Address).ToArray(),
            Cc: message.Cc.Mailboxes.Select(mailbox => mailbox.Address).ToArray(),
            Bcc: message.Bcc.Mailboxes.Select(mailbox => mailbox.Address).ToArray(),
            Subject: message.Subject ?? string.Empty,
            PlainTextBody: message.TextBody ?? string.Empty,
            HtmlBody: message.HtmlBody,
            Attachments: message.Attachments
                .OfType<MimeKit.MimePart>()
                .Select(part => new RemoteAttachment(
                    part.FileName ?? "attachment",
                    part.ContentType.MimeType,
                    ReadAttachment(part)))
                .ToArray(),
            ClientOperationId: message.Headers[ProviderOperationIdentity.HeaderName]);

    public static MimeMessage ToMimeMessage(SendMailRequest request)
    {
        var message = new MimeMessage();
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

        var builder = new BodyBuilder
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

    private static byte[] ReadAttachment(MimeKit.MimePart part)
    {
        if (part.Content is null)
        {
            return [];
        }

        using var memory = new MemoryStream();
        part.Content.DecodeTo(memory);
        return memory.ToArray();
    }
}
