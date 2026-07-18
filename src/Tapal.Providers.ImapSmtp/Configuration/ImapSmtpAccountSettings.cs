using Tapal.Core.Domain;

namespace Tapal.Providers.ImapSmtp.Configuration;

public enum MailTransportSecurity
{
    Auto,
    None,
    StartTls,
    SslTls
}

public sealed record MailServerEndpoint(
    string Host,
    int Port,
    MailTransportSecurity Security);

public sealed record MailCredentialReference(
    MailAuthenticationKind Kind,
    string UserName,
    string SecretName);

public sealed record ImapSmtpAccountSettings(
    string AccountId,
    string DisplayName,
    string EmailAddress,
    MailServerEndpoint? Imap,
    MailServerEndpoint? Smtp,
    MailServerEndpoint? Pop3,
    MailCredentialReference Credential,
    bool PreferPop3Import = false,
    int MaxMessagesPerFolder = 250);

public sealed record ProviderProfile(
    string Id,
    string DisplayName,
    MailServerEndpoint Imap,
    MailServerEndpoint Smtp,
    MailAuthenticationKind[] SupportedAuthentication,
    string Notes);

public static class WellKnownProviderProfiles
{
    public static IReadOnlyList<ProviderProfile> All { get; } =
    [
        new(
            "icloud",
            "iCloud Mail",
            new MailServerEndpoint("imap.mail.me.com", 993, MailTransportSecurity.SslTls),
            new MailServerEndpoint("smtp.mail.me.com", 587, MailTransportSecurity.StartTls),
            [MailAuthenticationKind.AppPassword],
            "Requires an Apple app-specific password."),
        new(
            "yahoo",
            "Yahoo Mail",
            new MailServerEndpoint("imap.mail.yahoo.com", 993, MailTransportSecurity.SslTls),
            new MailServerEndpoint("smtp.mail.yahoo.com", 465, MailTransportSecurity.SslTls),
            [MailAuthenticationKind.AppPassword, MailAuthenticationKind.OAuth2Bearer],
            "Yahoo supports app passwords and OAuth2 depending on account configuration."),
        new(
            "fastmail",
            "Fastmail",
            new MailServerEndpoint("imap.fastmail.com", 993, MailTransportSecurity.SslTls),
            new MailServerEndpoint("smtp.fastmail.com", 465, MailTransportSecurity.SslTls),
            [MailAuthenticationKind.AppPassword],
            "Fastmail app passwords are the recommended Tapal setup path."),
        new(
            "gmail-imap",
            "Gmail over IMAP",
            new MailServerEndpoint("imap.gmail.com", 993, MailTransportSecurity.SslTls),
            new MailServerEndpoint("smtp.gmail.com", 587, MailTransportSecurity.StartTls),
            [MailAuthenticationKind.AppPassword, MailAuthenticationKind.OAuth2Bearer],
            "Native Gmail API sign-in is preferred. Use this advanced IMAP fallback only when provider policy requires it."),
        new(
            "outlook-imap",
            "Outlook.com over IMAP",
            new MailServerEndpoint("outlook.office365.com", 993, MailTransportSecurity.SslTls),
            new MailServerEndpoint("smtp.office365.com", 587, MailTransportSecurity.StartTls),
            [MailAuthenticationKind.OAuth2Bearer],
            "Native Microsoft Graph sign-in is preferred. Use this advanced IMAP fallback only when provider policy requires it."),
        new(
            "godaddy-professional",
            "GoDaddy Professional Email",
            new MailServerEndpoint("imap.secureserver.net", 993, MailTransportSecurity.SslTls),
            new MailServerEndpoint("smtpout.secureserver.net", 465, MailTransportSecurity.SslTls),
            [MailAuthenticationKind.BasicPassword, MailAuthenticationKind.AppPassword],
            "GoDaddy Professional Email uses secureserver.net IMAP/SMTP settings and may require SMTP sign-in to be enabled."),
        new(
            "godaddy-microsoft-365",
            "GoDaddy Microsoft 365",
            new MailServerEndpoint("outlook.office365.com", 993, MailTransportSecurity.SslTls),
            new MailServerEndpoint("smtp.office365.com", 587, MailTransportSecurity.StartTls),
            [MailAuthenticationKind.OAuth2Bearer],
            "Prefer the Microsoft Graph OAuth provider for GoDaddy Microsoft 365 accounts.")
    ];
}
