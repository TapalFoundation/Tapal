using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.Providers.ImapSmtp;

public static class ImapSmtpProvider
{
    public static ProviderDescriptor Descriptor { get; } =
        new(
            Id: "imap-smtp",
            DisplayName: "Generic IMAP/SMTP/POP",
            Kind: MailProviderKind.ImapSmtp,
            Capabilities: new ProviderCapabilities(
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
            Status: "phase-7-hardened");
}
