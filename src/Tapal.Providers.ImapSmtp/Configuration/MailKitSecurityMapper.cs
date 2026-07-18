using MailKit.Security;

namespace Tapal.Providers.ImapSmtp.Configuration;

public static class MailKitSecurityMapper
{
    public static SecureSocketOptions ToMailKit(MailTransportSecurity security) =>
        security switch
        {
            MailTransportSecurity.None => SecureSocketOptions.None,
            MailTransportSecurity.StartTls => SecureSocketOptions.StartTls,
            MailTransportSecurity.SslTls => SecureSocketOptions.SslOnConnect,
            _ => SecureSocketOptions.Auto
        };
}
