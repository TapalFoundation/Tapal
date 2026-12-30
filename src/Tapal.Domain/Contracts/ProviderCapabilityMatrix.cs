using Tapal.Core.Domain;

namespace Tapal.Core.Contracts;

public sealed record ProviderCapabilityProfile(
    string Id,
    string DisplayName,
    MailProviderKind Kind,
    ProviderCapabilities Capabilities,
    string Status,
    IReadOnlyList<string> SetupNotes);

public static class ProviderCapabilityMatrix
{
    public static IReadOnlyList<ProviderCapabilityProfile> All { get; } =
    [
        new(
            "gmail",
            "Gmail API",
            MailProviderKind.Gmail,
            new ProviderCapabilities(
                SupportsThreading: true,
                SupportsLabels: true,
                SupportsServerSearch: true,
                SupportsIdle: false,
                SupportsDrafts: true,
                SupportsHtmlCompose: true,
                SupportsAttachments: true,
                SupportsCalendarInvites: true,
                SupportsContacts: true,
                SupportsPermanentDelete: true),
            "phase-7-native-backend",
            ["OAuth2 required", "Native labels and threads", "Rate limits surfaced with retry-after"]),
        new(
            "microsoft-graph",
            "Microsoft Graph Mail",
            MailProviderKind.MicrosoftGraph,
            new ProviderCapabilities(
                SupportsThreading: true,
                SupportsLabels: true,
                SupportsServerSearch: true,
                SupportsIdle: false,
                SupportsDrafts: true,
                SupportsHtmlCompose: true,
                SupportsAttachments: true,
                SupportsCalendarInvites: true,
                SupportsContacts: true,
                SupportsPermanentDelete: true),
            "phase-7-native-backend",
            ["OAuth2 required", "Outlook.com, Hotmail, M365, Exchange Online", "Categories mapped to Tapal labels"]),
        new(
            "imap-smtp",
            "Generic IMAP/SMTP/POP",
            MailProviderKind.ImapSmtp,
            new ProviderCapabilities(
                SupportsThreading: false,
                SupportsLabels: false,
                SupportsServerSearch: true,
                SupportsIdle: false,
                SupportsDrafts: true,
                SupportsHtmlCompose: true,
                SupportsAttachments: true,
                SupportsCalendarInvites: false,
                SupportsContacts: false,
                SupportsPermanentDelete: true),
            "phase-7-hardened",
            ["Custom IMAP/SMTP supported", "POP3 import mode", "iCloud, Yahoo, Fastmail, Zoho, GMX.com, and mailbox.org setup profiles"]),
        new(
            "icloud",
            "iCloud Mail",
            MailProviderKind.ImapSmtp,
            new ProviderCapabilities(false, false, true, false, true, true, true, false, false, true),
            "phase-7-profile",
            ["IMAP/SMTP with Apple app-specific password"]),
        new(
            "yahoo",
            "Yahoo Mail",
            MailProviderKind.ImapSmtp,
            new ProviderCapabilities(false, false, true, false, true, true, true, false, false, true),
            "phase-7-profile",
            ["IMAP/SMTP with app password or OAuth2 where available"]),
        new(
            "fastmail",
            "Fastmail",
            MailProviderKind.ImapSmtp,
            new ProviderCapabilities(false, false, true, false, true, true, true, false, false, true),
            "phase-7-profile",
            ["IMAP/SMTP with Fastmail app password", "Works through the generic provider engine"]),
        new(
            "zoho",
            "Zoho Mail",
            MailProviderKind.ImapSmtp,
            new ProviderCapabilities(false, false, true, false, true, true, true, false, false, true),
            "phase-7-profile",
            ["IMAP/SMTP with Zoho app-specific password", "Account-specific datacenter settings remain authoritative"]),
        new(
            "gmx-com",
            "GMX.com",
            MailProviderKind.ImapSmtp,
            new ProviderCapabilities(false, false, true, false, true, true, true, false, false, true),
            "profile-source-only",
            ["IMAP/SMTP uses GMX.com settings", "POP3/IMAP access must be enabled", "App password when two-factor authentication is enabled", "Live actions not certified"]),
        new(
            "mailbox-org",
            "mailbox.org",
            MailProviderKind.ImapSmtp,
            new ProviderCapabilities(false, false, true, false, true, true, true, false, false, true),
            "profile-source-only",
            ["IMAP/SMTP uses mailbox.org settings", "Use main address as login", "App password with IMAP and SMTP permissions when two-factor authentication is enabled", "Live actions not certified"]),
        new(
            "godaddy-professional",
            "GoDaddy Professional Email",
            MailProviderKind.ImapSmtp,
            new ProviderCapabilities(false, false, true, false, true, true, true, false, false, true),
            "v0.3.0-profile",
            ["IMAP/SMTP through secureserver.net", "Requires provider password or app password", "SMTP sign-in may need to be enabled"]),
        new(
            "godaddy-microsoft-365",
            "GoDaddy Microsoft 365",
            MailProviderKind.MicrosoftGraph,
            new ProviderCapabilities(true, true, true, false, true, true, true, true, true, true),
            "v0.3.0-oauth-first",
            ["Use Microsoft Graph OAuth where available", "IMAP may be disabled by tenant policy"]),
        new(
            "gmail-imap",
            "Gmail over IMAP",
            MailProviderKind.ImapSmtp,
            new ProviderCapabilities(false, false, true, false, true, true, true, false, false, true),
            "phase-7-profile",
            ["Fallback path when Gmail API OAuth consent is not configured", "Native Gmail API is preferred"]),
        new(
            "outlook-imap",
            "Outlook over IMAP",
            MailProviderKind.ImapSmtp,
            new ProviderCapabilities(false, false, true, false, true, true, true, false, false, true),
            "phase-7-profile",
            ["Fallback path for Microsoft accounts", "Native Microsoft Graph is preferred"]),
        new(
            "pop3",
            "POP3 Account",
            MailProviderKind.Pop3,
            new ProviderCapabilities(false, false, false, false, false, false, true, false, false, false),
            "disabled-for-current-version",
            ["POP support remains provider-engine work and is hidden from the current app UI"])
    ];
}
