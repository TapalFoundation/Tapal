using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.Providers.Graph;

public static class GraphProvider
{
    public static ProviderDescriptor Descriptor { get; } =
        new(
            Id: "microsoft-graph",
            DisplayName: "Microsoft Graph Mail",
            Kind: MailProviderKind.MicrosoftGraph,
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
