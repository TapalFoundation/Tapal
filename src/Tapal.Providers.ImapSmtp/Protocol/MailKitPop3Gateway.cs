using MailKit.Net.Pop3;
using MailKit.Security;
using Tapal.Core.Domain;
using Tapal.Providers.ImapSmtp.Configuration;

namespace Tapal.Providers.ImapSmtp.Protocol;

public sealed class MailKitPop3Gateway : IPop3Gateway
{
    public async Task<IReadOnlyList<RemoteMessage>> ImportMessagesAsync(
        ImapSmtpAccountSettings settings,
        string secret,
        int limit,
        CancellationToken cancellationToken)
    {
        if (settings.Pop3 is null)
        {
            return [];
        }

        using var client = new Pop3Client();
        await client.ConnectAsync(
            settings.Pop3.Host,
            settings.Pop3.Port,
            MailKitSecurityMapper.ToMailKit(settings.Pop3.Security),
            cancellationToken);

        if (settings.Credential.Kind == Core.Domain.MailAuthenticationKind.OAuth2Bearer)
        {
            await client.AuthenticateAsync(new SaslMechanismOAuth2(settings.Credential.UserName, secret), cancellationToken);
        }
        else
        {
            await client.AuthenticateAsync(settings.Credential.UserName, secret, cancellationToken);
        }

        var messages = new List<RemoteMessage>();
        var start = Math.Max(0, client.Count - Math.Max(1, limit));
        for (var index = start; index < client.Count; index++)
        {
            var message = await client.GetMessageAsync(index, cancellationToken);
            using var raw = new MemoryStream();
            message.WriteTo(raw);

            var attachments = message.Attachments
                .OfType<MimeKit.MimePart>()
                .Select(part =>
                {
                    if (part.Content is null)
                    {
                        return new RemoteAttachment(
                            part.FileName ?? "attachment",
                            part.ContentType.MimeType,
                            []);
                    }

                    using var memory = new MemoryStream();
                    part.Content.DecodeTo(memory);
                    return new RemoteAttachment(
                        part.FileName ?? "attachment",
                        part.ContentType.MimeType,
                        memory.ToArray());
                })
                .ToArray();

            messages.Add(new RemoteMessage(
                Summary: new RemoteMessageSummary(
                    ProviderMessageId: message.MessageId ?? $"pop3-{index}",
                    ThreadId: message.InReplyTo,
                    From: message.From.Mailboxes.FirstOrDefault()?.Address ?? string.Empty,
                    To: message.To.Mailboxes.Select(mailbox => mailbox.Address).ToArray(),
                    Cc: message.Cc.Mailboxes.Select(mailbox => mailbox.Address).ToArray(),
                    Subject: message.Subject ?? string.Empty,
                    BodyPreview: message.TextBody?.Split('\n').FirstOrDefault() ?? string.Empty,
                    Date: message.Date == DateTimeOffset.MinValue ? DateTimeOffset.UtcNow : message.Date,
                    IsRead: false,
                    IsFlagged: false,
                    HasAttachments: attachments.Length > 0),
                PlainTextBody: message.TextBody ?? string.Empty,
                HtmlBody: message.HtmlBody,
                RawMime: raw.ToArray(),
                Parts: [],
                Attachments: attachments));
        }

        await client.DisconnectAsync(true, cancellationToken);
        return messages;
    }
}
