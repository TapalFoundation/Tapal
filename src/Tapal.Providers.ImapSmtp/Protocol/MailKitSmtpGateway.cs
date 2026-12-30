using MailKit.Net.Smtp;
using MailKit.Security;
using Tapal.Core.Domain;
using Tapal.Data.Store;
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

        using var captured = OutboundMimeRequestCapture.Capture(request, cancellationToken);
        using var client = new SmtpClient();
        await client.ConnectAsync(
            settings.Smtp.Host,
            settings.Smtp.Port,
            MailKitSecurityMapper.ToMailKit(settings.Smtp.Security),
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

        cancellationToken.ThrowIfCancellationRequested();
        using var message = MimeKitMessageMapper.ToMimeMessage(captured.Request);
        await client.SendAsync(message, cancellationToken);
        // A later disconnect or disposal fault cannot erase this actual send return.
        OperationReplayCompletionFlight.Record(ClaimedProviderObservation.Acknowledged);
        await client.DisconnectAsync(true, cancellationToken);

        return new SendMailResult(true, message.MessageId ?? string.Empty, DateTimeOffset.UtcNow);
    }
}
