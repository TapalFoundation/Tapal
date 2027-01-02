using Tapal.Core.Domain;
using Tapal.Core.Contracts;

namespace Tapal.Providers.ImapSmtp.Configuration;

public sealed record ProviderSetupRecommendation(
    string Id,
    string DisplayName,
    ProviderProfile? Profile,
    MailProviderKind PreferredProviderKind,
    bool RequiresManualServerEntry,
    string Notes);

public static class ProviderProfileResolver
{
    private static readonly string[] GmailOAuthScopes =
    [
        "https://www.googleapis.com/auth/gmail.modify",
        "https://www.googleapis.com/auth/gmail.send",
        "https://www.googleapis.com/auth/gmail.compose",
        "https://www.googleapis.com/auth/contacts",
        "https://www.googleapis.com/auth/calendar.events.readonly",
        "openid",
        "email"
    ];

    private static readonly string[] MicrosoftOAuthScopes =
    [
        "offline_access",
        "User.Read",
        "Mail.ReadWrite",
        "Mail.Send",
        "Calendars.ReadWrite",
        "Contacts.ReadWrite"
    ];

    private static readonly IReadOnlyDictionary<string, string> DomainProfiles =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["icloud.com"] = "icloud",
            ["me.com"] = "icloud",
            ["mac.com"] = "icloud",
            ["yahoo.com"] = "yahoo",
            ["ymail.com"] = "yahoo",
            ["rocketmail.com"] = "yahoo",
            ["fastmail.com"] = "fastmail",
            ["zoho.com"] = "zoho",
            ["zohomail.com"] = "zoho",
            ["gmx.com"] = "gmx-com",
            ["mailbox.org"] = "mailbox-org",
            ["gmail.com"] = "gmail-imap",
            ["googlemail.com"] = "gmail-imap",
            ["outlook.com"] = "outlook-imap",
            ["hotmail.com"] = "outlook-imap",
            ["live.com"] = "outlook-imap",
            ["msn.com"] = "outlook-imap",
            ["godaddy.com"] = "godaddy-professional",
            ["secureserver.net"] = "godaddy-professional"
        };

    public static IReadOnlyList<ProviderDiscoveryResult> SupportedProviders { get; } =
        WellKnownProviderProfiles.All
            .Select(ToDiscoveryResult)
            .Concat(
            [
                new ProviderDiscoveryResult(
                    Id: "gmail",
                    DisplayName: "Gmail",
                    PreferredProviderKind: MailProviderKind.Gmail,
                    SetupFlow: AccountSetupFlow.OAuth,
                    Source: ProviderDiscoverySource.NativeOAuthProvider,
                    Incoming: null,
                    Outgoing: null,
                    SupportedAuthentication: [MailAuthenticationKind.OAuth2Bearer],
                    OAuthScopes: GmailOAuthScopes,
                    RequiresManualServerEntry: false,
                    UserAction: "Sign in with Google to let Tapal sync Gmail labels, threads, drafts, send, and message state.",
                    Notes: "Production path for Gmail accounts."),
                new ProviderDiscoveryResult(
                    Id: "microsoft-graph",
                    DisplayName: "Outlook / Microsoft 365",
                    PreferredProviderKind: MailProviderKind.MicrosoftGraph,
                    SetupFlow: AccountSetupFlow.OAuth,
                    Source: ProviderDiscoverySource.NativeOAuthProvider,
                    Incoming: null,
                    Outgoing: null,
                    SupportedAuthentication: [MailAuthenticationKind.OAuth2Bearer],
                    OAuthScopes: MicrosoftOAuthScopes,
                    RequiresManualServerEntry: false,
                    UserAction: "Sign in with Microsoft to let Tapal sync Outlook.com, Hotmail, Microsoft 365, and GoDaddy Microsoft 365 mail.",
                    Notes: "Production path for Microsoft-hosted mail.")
            ])
            .OrderBy(provider => provider.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToArray();

    public static ProviderSetupRecommendation Resolve(string emailAddressOrDomain)
    {
        var domain = ExtractDomain(emailAddressOrDomain);
        if (domain is not null &&
            DomainProfiles.TryGetValue(domain, out var profileId) &&
            TryGetProfile(profileId, out var profile))
        {
            return new ProviderSetupRecommendation(
                Id: profile.Id,
                DisplayName: profile.DisplayName,
                Profile: profile,
                PreferredProviderKind: PreferredKind(profile.Id),
                RequiresManualServerEntry: false,
                Notes: SetupNotes(profile));
        }

        return new ProviderSetupRecommendation(
            Id: "custom-imap-smtp",
            DisplayName: "Custom IMAP/SMTP",
            Profile: null,
            PreferredProviderKind: MailProviderKind.ImapSmtp,
            RequiresManualServerEntry: true,
            Notes: "Enter custom IMAP, SMTP, and optional POP3 settings. Tapal will still sync through the same local store and queued operation path.");
    }

    public static ProviderDiscoveryResult Discover(string emailAddressOrDomain) =>
        Discover(emailAddressOrDomain, oauthAvailability: null);

    public static ProviderDiscoveryResult Discover(
        string emailAddressOrDomain,
        IOAuthProviderAvailability? oauthAvailability)
    {
        var domain = ExtractDomain(emailAddressOrDomain);
        if (domain is "gmail.com" or "googlemail.com")
        {
            var gmailProfileId = oauthAvailability is not null && !oauthAvailability.IsProviderConfigured("gmail")
                ? "gmail-imap"
                : "gmail";
            return SupportedProviders.Single(provider => provider.Id == gmailProfileId);
        }

        if (domain is "outlook.com" or "hotmail.com" or "live.com" or "msn.com")
        {
            return SupportedProviders.Single(provider => provider.Id == "microsoft-graph");
        }

        var recommendation = Resolve(emailAddressOrDomain);
        if (recommendation.Profile is not null)
        {
            return ToDiscoveryResult(recommendation.Profile);
        }

        return new ProviderDiscoveryResult(
            Id: "custom-imap-smtp",
            DisplayName: "Custom IMAP/SMTP",
            PreferredProviderKind: MailProviderKind.ImapSmtp,
            SetupFlow: AccountSetupFlow.ManualPassword,
            Source: ProviderDiscoverySource.Manual,
            Incoming: null,
            Outgoing: null,
            SupportedAuthentication: [MailAuthenticationKind.BasicPassword, MailAuthenticationKind.AppPassword, MailAuthenticationKind.OAuth2Bearer],
            OAuthScopes: [],
            RequiresManualServerEntry: true,
            UserAction: "Enter the IMAP and SMTP settings from your mail host.",
            Notes: "Tapal will use the generic provider engine and local operation queue.");
    }

    public static ImapSmtpAccountSettings CreateSettings(
        string accountId,
        string displayName,
        string emailAddress,
        ProviderProfile profile,
        MailCredentialReference credential,
        MailServerEndpoint? pop3 = null,
        bool preferPop3Import = false,
        int maxMessagesPerFolder = 250) =>
        new(
            AccountId: accountId,
            DisplayName: displayName,
            EmailAddress: emailAddress,
            Imap: profile.Imap,
            Smtp: profile.Smtp,
            Pop3: pop3,
            Credential: credential,
            PreferPop3Import: preferPop3Import,
            MaxMessagesPerFolder: maxMessagesPerFolder);

    private static bool TryGetProfile(string id, out ProviderProfile profile)
    {
        profile = WellKnownProviderProfiles.All.FirstOrDefault(item => item.Id == id)!;
        return profile is not null;
    }

    private static string? ExtractDomain(string value)
    {
        var trimmed = value.Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            return null;
        }

        var atIndex = trimmed.LastIndexOf('@');
        var domain = atIndex >= 0 ? trimmed[(atIndex + 1)..] : trimmed;
        return string.IsNullOrWhiteSpace(domain) ? null : domain.Trim().Trim('.').ToLowerInvariant();
    }

    private static MailProviderKind PreferredKind(string profileId) =>
        profileId switch
        {
            "gmail-imap" => MailProviderKind.Gmail,
            "outlook-imap" or "godaddy-microsoft-365" => MailProviderKind.MicrosoftGraph,
            _ => MailProviderKind.ImapSmtp
        };

    private static string SetupNotes(ProviderProfile profile) =>
        profile.Id switch
        {
            "gmail-imap" => $"{profile.Notes} Prefer the native Gmail API backend when OAuth consent is configured.",
            "outlook-imap" => $"{profile.Notes} Prefer the native Microsoft Graph backend for Microsoft accounts.",
            "godaddy-microsoft-365" => $"{profile.Notes} IMAP may be disabled by policy; Microsoft Graph is the reliable production path.",
            _ => profile.Notes
        };

    private static ProviderDiscoveryResult ToDiscoveryResult(ProviderProfile profile)
    {
        var setupFlow = PreferredKind(profile.Id) is MailProviderKind.Gmail or MailProviderKind.MicrosoftGraph
            && profile.SupportedAuthentication.Contains(MailAuthenticationKind.OAuth2Bearer)
            ? AccountSetupFlow.OAuth
            : profile.Id == "gmx-com"
                ? AccountSetupFlow.ManualPassword
                : profile.SupportedAuthentication.Contains(MailAuthenticationKind.AppPassword)
                    ? AccountSetupFlow.AppPassword
                    : AccountSetupFlow.ManualPassword;

        return new ProviderDiscoveryResult(
            Id: profile.Id,
            DisplayName: profile.DisplayName,
            PreferredProviderKind: PreferredKind(profile.Id),
            SetupFlow: setupFlow,
            Source: ProviderDiscoverySource.BuiltInProfile,
            Incoming: ToIncoming(profile.Imap, "IMAP"),
            Outgoing: ToOutgoing(profile.Smtp),
            SupportedAuthentication: profile.SupportedAuthentication,
            OAuthScopes: profile.Id switch
            {
                "gmail-imap" => GmailOAuthScopes,
                "outlook-imap" or "godaddy-microsoft-365" => MicrosoftOAuthScopes,
                _ => []
            },
            RequiresManualServerEntry: false,
            UserAction: SetupNotes(profile),
            Notes: profile.Notes);
    }

    private static IncomingServerConfig ToIncoming(MailServerEndpoint endpoint, string protocol) =>
        new(endpoint.Host, endpoint.Port, endpoint.Security.ToString(), protocol);

    private static OutgoingServerConfig ToOutgoing(MailServerEndpoint endpoint) =>
        new(endpoint.Host, endpoint.Port, endpoint.Security.ToString(), RequiresAuthentication: true);
}

public sealed class WellKnownProviderDiscoveryService : IProviderDiscoveryService
{
    public ProviderDiscoveryResult Resolve(string emailAddressOrDomain) =>
        ProviderProfileResolver.Discover(emailAddressOrDomain);

    public IReadOnlyList<ProviderDiscoveryResult> SupportedProviders =>
        ProviderProfileResolver.SupportedProviders;
}
