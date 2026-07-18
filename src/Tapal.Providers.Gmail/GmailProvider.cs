using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.Providers.Gmail;

public static class GmailProvider
{
    public static ProviderDescriptor Descriptor { get; } =
        new(
            Id: "gmail",
            DisplayName: "Gmail API",
            Kind: MailProviderKind.Gmail,
            Capabilities: new ProviderCapabilities(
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
            Status: "phase-7-native-backend");
}
