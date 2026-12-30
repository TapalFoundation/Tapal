using MailKit.Security;

namespace Tapal.Providers.ImapSmtp.Configuration;

public static class MailKitSecurityMapper
{
    public static bool IsCredentialTransportSecure(MailTransportSecurity security) =>
        security is MailTransportSecurity.StartTls or MailTransportSecurity.SslTls;

    public static SecureSocketOptions ToMailKit(MailTransportSecurity security) =>
        security switch
        {
            MailTransportSecurity.StartTls => SecureSocketOptions.StartTls,
            MailTransportSecurity.SslTls => SecureSocketOptions.SslOnConnect,
            // Auto uses opportunistic STARTTLS on non-implicit-TLS ports. Never
            // let an account carrying credentials select a plaintext-capable mode.
            _ => throw new InvalidOperationException(
                "Mail credentials require explicit STARTTLS or SSL/TLS transport.")
        };

    public static void RequireSecureConnection(bool isSecure, bool isEncrypted)
    {
        if (!isSecure || !isEncrypted)
            throw new InvalidOperationException("Mail authentication requires an encrypted connection.");
    }
}
