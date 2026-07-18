using MailKit.Net.Smtp;
using MailKit.Security;
using Tapal.Core.Domain;
using Tapal.Providers.ImapSmtp.Configuration;

namespace Tapal.Providers.ImapSmtp.Protocol;

public sealed class MailKitSmtpGateway : ISmtpGateway
{
    public async Task<SendMailResult> SendAsync(
        ImapSmtpAccountSettings settings,
        string secret,
        SendMailRequest request,
        CancellationToken cancellationToken)
    {
        if (settings.Smtp is null)
        {
            return new SendMailResult(false, string.Empty, DateTimeOffset.UtcNow, "SMTP endpoint is not configured.");
        }

        using var client = new SmtpClient();
        await client.ConnectAsync(
            settings.Smtp.Host,
            settings.Smtp.Port,
            MailKitSecurityMapper.ToMailKit(settings.Smtp.Security),
            cancellationToken);

        if (settings.Credential.Kind == Core.Domain.MailAuthenticationKind.OAuth2Bearer)
        {
            await client.AuthenticateAsync(new SaslMechanismOAuth2(settings.Credential.UserName, secret), cancellationToken);
        }
        else
        {
            await client.AuthenticateAsync(settings.Credential.UserName, secret, cancellationToken);
        }

        var message = MimeKitMessageMapper.ToMimeMessage(request);
        await client.SendAsync(message, cancellationToken);
        await client.DisconnectAsync(true, cancellationToken);

        return new SendMailResult(true, message.MessageId ?? string.Empty, DateTimeOffset.UtcNow);
    }
}
