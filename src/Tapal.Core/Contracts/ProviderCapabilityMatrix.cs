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
                SupportsIdle: true,
                SupportsDrafts: true,
                SupportsHtmlCompose: true,
                SupportsAttachments: true,
                SupportsCalendarInvites: true,
                SupportsContacts: false,
                SupportsPermanentDelete: true),
            "phase-7-hardened",
            ["Custom IMAP/SMTP supported", "POP3 import mode", "iCloud, Yahoo, Fastmail setup profiles"]),
        new(
            "icloud",
            "iCloud Mail",
            MailProviderKind.ImapSmtp,
            new ProviderCapabilities(false, false, true, true, true, true, true, true, false, true),
            "phase-7-profile",
            ["IMAP/SMTP with Apple app-specific password"]),
        new(
            "yahoo",
            "Yahoo Mail",
            MailProviderKind.ImapSmtp,
            new ProviderCapabilities(false, false, true, true, true, true, true, true, false, true),
            "phase-7-profile",
            ["IMAP/SMTP with app password or OAuth2 where available"]),
        new(
            "fastmail",
            "Fastmail",
            MailProviderKind.ImapSmtp,
            new ProviderCapabilities(false, false, true, true, true, true, true, true, false, true),
            "phase-7-profile",
            ["IMAP/SMTP with Fastmail app password", "Works through the generic provider engine"]),
        new(
            "godaddy-professional",
            "GoDaddy Professional Email",
            MailProviderKind.ImapSmtp,
            new ProviderCapabilities(false, false, true, true, true, true, true, true, false, true),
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
            new ProviderCapabilities(false, false, true, true, true, true, true, true, false, true),
            "phase-7-profile",
            ["Fallback path when Gmail API OAuth consent is not configured", "Native Gmail API is preferred"]),
        new(
            "outlook-imap",
            "Outlook over IMAP",
            MailProviderKind.ImapSmtp,
            new ProviderCapabilities(false, false, true, true, true, true, true, true, false, true),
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
