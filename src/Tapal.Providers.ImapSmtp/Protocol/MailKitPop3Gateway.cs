using MailKit.Net.Pop3;
using MailKit.Security;
using Tapal.Core.Domain;
using Tapal.Providers.ImapSmtp.Configuration;

namespace Tapal.Providers.ImapSmtp.Protocol;

public sealed partial class MailKitPop3Gateway : IPop3Gateway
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

        var messages = new List<RemoteMessage>();
        long retainedRawBytes = 0;
        var retainedDecodedAttachmentBytes = 0;
        var retainedAttachments = 0;
        try
        {
            using (var client = new Pop3Client())
            {
                await client.ConnectAsync(
                    settings.Pop3.Host,
                    settings.Pop3.Port,
                    MailKitSecurityMapper.ToMailKit(settings.Pop3.Security),
                    cancellationToken);
                MailKitSecurityMapper.RequireSecureConnection(client.IsSecure, client.IsEncrypted);

                if (settings.Credential.Kind == Core.Domain.MailAuthenticationKind.OAuth2Bearer)
                {
                    await client.AuthenticateAsync(new SaslMechanismOAuth2(settings.Credential.UserName, secret), cancellationToken);
                }
                else
                {
                    await client.AuthenticateAsync(settings.Credential.UserName, secret, cancellationToken);
                }

                var messageCount = client.Count;
                var start = Math.Max(0, messageCount - Math.Max(1, limit));
                for (var index = start; index < messageCount; index++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var remaining = MailKitRawMessageCapture.MaximumPopBatchRawBytes - retainedRawBytes;
                    if (remaining <= 0)
                        throw new InvalidDataException("The selected POP messages exceed the retained raw MIME batch limit.");
                    byte[]? rawBytes = null;
                    IReadOnlyList<RemoteAttachment>? attachments = null;
                    try
                    {
                        await using (var source = await client.GetStreamAsync(index, headersOnly: false, cancellationToken: cancellationToken))
                            rawBytes = await MailKitRawMessageCapture.ReadAsync(source,
                                (int)Math.Min(MailKitRawMessageCapture.MaximumMessageBytes, remaining), cancellationToken);
                        retainedRawBytes += rawBytes.Length;
                        using var input = new MemoryStream(rawBytes, writable: false);
                        using var message = await MimeKit.MimeMessage.LoadAsync(input, cancellationToken);
                        attachments = await MailKitRawMessageCapture.ReadAttachmentsAsync(message,
                            MailKitRawMessageCapture.MaximumPopBatchAttachments - retainedAttachments,
                            MailKitRawMessageCapture.MaximumPopBatchDecodedAttachmentBytes - retainedDecodedAttachmentBytes,
                            cancellationToken);
                        foreach (var attachment in attachments)
                            retainedDecodedAttachmentBytes += attachment.Content.Length;
                        retainedAttachments += attachments.Count;
                        messages.Add(new RemoteMessage(
                            Summary: new RemoteMessageSummary(
                                // Existing compatibility identity is unchanged;
                                // server UIDL identity is a separate prerequisite.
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
                                HasAttachments: attachments.Count > 0),
                            PlainTextBody: message.TextBody ?? string.Empty,
                            HtmlBody: message.HtmlBody,
                            RawMime: rawBytes,
                            Parts: [],
                            Attachments: attachments));
                        rawBytes = null;
                        attachments = null;
                    }
                    catch
                    {
                        if (rawBytes is not null) System.Security.Cryptography.CryptographicOperations.ZeroMemory(rawBytes);
                        MailKitRawMessageCapture.ClearAttachments(attachments);
                        throw;
                    }
                }

                await client.DisconnectAsync(true, cancellationToken);
            }
            cancellationToken.ThrowIfCancellationRequested();
            return messages;
        }
        catch
        {
            // No prefix is returned when a later transfer, projection, close or
            // aggregate limit fails. All arrays still belong to this operation.
            foreach (var message in messages) MailKitRawMessageCapture.Clear(message);
            throw;
        }
    }
}
