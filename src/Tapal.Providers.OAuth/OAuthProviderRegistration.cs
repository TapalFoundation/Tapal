using System.Collections.ObjectModel;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.Providers.OAuth;

public sealed record OAuthProviderRegistration(
    string ProviderId,
    string DisplayName,
    string ClientId,
    Uri AuthorizationEndpoint,
    Uri TokenEndpoint,
    Uri? RevocationEndpoint,
    IReadOnlySet<string> AllowedScopes,
    IReadOnlyDictionary<string, string> AuthorizationParameters,
    bool RequiresRefreshToken);

public interface IOAuthProviderRegistrationSource : IOAuthProviderAvailability
{
    bool TryGetRegistration(string providerId, out OAuthProviderRegistration registration);

    bool IOAuthProviderAvailability.IsProviderConfigured(string providerId) =>
        TryGetRegistration(providerId, out _);
}

public sealed class EnvironmentOAuthProviderRegistrationSource : IOAuthProviderRegistrationSource
{
    private static readonly IReadOnlySet<string> GmailScopes = new HashSet<string>(StringComparer.Ordinal)
    {
        "https://www.googleapis.com/auth/gmail.modify",
        "https://www.googleapis.com/auth/gmail.send",
        "https://www.googleapis.com/auth/gmail.compose",
        GmailVacationReplyPolicy.SettingsScope, // Optional purpose; baseline requests unchanged.
        "https://www.googleapis.com/auth/contacts",
        "https://www.googleapis.com/auth/calendar.events",
        "https://www.googleapis.com/auth/calendar.events.readonly",
        "openid",
        "email"
    };

    private static readonly IReadOnlySet<string> MicrosoftScopes = new HashSet<string>(StringComparer.Ordinal)
    {
        "openid",
        "profile",
        "offline_access",
        "User.Read",
        "Mail.ReadWrite",
        "Mail.Send",
        // Optional, explicit native-reply purposes only; NOT baseline requested scopes.
        "MailboxSettings.Read",
        "MailboxSettings.ReadWrite",
        "Calendars.ReadWrite",
        "Contacts.ReadWrite"
    };

    private readonly IReadOnlyDictionary<string, OAuthProviderRegistration> registrations;

    public EnvironmentOAuthProviderRegistrationSource()
        : this(ReadConfigurationValue)
    {
    }

    internal EnvironmentOAuthProviderRegistrationSource(Func<string, string?> readEnvironmentVariable)
    {
        var values = new Dictionary<string, OAuthProviderRegistration>(StringComparer.OrdinalIgnoreCase);
        AddGmail(values, readEnvironmentVariable("TAPAL_GMAIL_OAUTH_CLIENT_ID"));
        AddMicrosoft(
            values,
            readEnvironmentVariable("TAPAL_MICROSOFT_OAUTH_CLIENT_ID"),
            readEnvironmentVariable("TAPAL_MICROSOFT_OAUTH_TENANT"));
        registrations = new ReadOnlyDictionary<string, OAuthProviderRegistration>(values);
    }

    public bool TryGetRegistration(string providerId, out OAuthProviderRegistration registration) =>
        registrations.TryGetValue(providerId, out registration!);

    public bool IsProviderConfigured(string providerId) =>
        TryGetRegistration(providerId, out _);

    private static string? ReadConfigurationValue(string name)
    {
        var environmentValue = Environment.GetEnvironmentVariable(name);
        if (!string.IsNullOrWhiteSpace(environmentValue))
        {
            return environmentValue;
        }

        return name switch
        {
            "TAPAL_GMAIL_OAUTH_CLIENT_ID" => GeneratedOAuthBuildConfiguration.GmailClientId,
            "TAPAL_MICROSOFT_OAUTH_CLIENT_ID" => GeneratedOAuthBuildConfiguration.MicrosoftClientId,
            "TAPAL_MICROSOFT_OAUTH_TENANT" => GeneratedOAuthBuildConfiguration.MicrosoftTenant,
            _ => null
        };
    }

    private static void AddGmail(
        IDictionary<string, OAuthProviderRegistration> values,
        string? clientId)
    {
        if (!IsSafeClientId(clientId))
        {
            return;
        }

        values["gmail"] = new OAuthProviderRegistration(
            "gmail",
            "Google",
            clientId!,
            new Uri("https://accounts.google.com/o/oauth2/v2/auth"),
            new Uri("https://oauth2.googleapis.com/token"),
            new Uri("https://oauth2.googleapis.com/revoke"),
            GmailScopes,
            new ReadOnlyDictionary<string, string>(new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["access_type"] = "offline",
                ["include_granted_scopes"] = "true",
                ["prompt"] = "consent"
            }),
            RequiresRefreshToken: true);
    }

    private static void AddMicrosoft(
        IDictionary<string, OAuthProviderRegistration> values,
        string? clientId,
        string? tenant)
    {
        if (!IsSafeClientId(clientId))
        {
            return;
        }

        var safeTenant = SafeMicrosoftTenant(tenant);
        values["microsoft-graph"] = new OAuthProviderRegistration(
            "microsoft-graph",
            "Microsoft",
            clientId!,
            new Uri($"https://login.microsoftonline.com/{safeTenant}/oauth2/v2.0/authorize"),
            new Uri($"https://login.microsoftonline.com/{safeTenant}/oauth2/v2.0/token"),
            RevocationEndpoint: null,
            MicrosoftScopes,
            new ReadOnlyDictionary<string, string>(new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["response_mode"] = "query",
                ["prompt"] = "select_account"
            }),
            RequiresRefreshToken: true);
    }

    private static bool IsSafeClientId(string? clientId) =>
        !string.IsNullOrWhiteSpace(clientId) &&
        clientId.Length <= 512 &&
        clientId.All(character => !char.IsWhiteSpace(character) && !char.IsControl(character));

    private static string SafeMicrosoftTenant(string? tenant)
    {
        if (string.IsNullOrWhiteSpace(tenant))
        {
            return "common";
        }

        var normalized = tenant.Trim();
        if (normalized is "common" or "organizations" or "consumers" || Guid.TryParse(normalized, out _))
        {
            return normalized;
        }

        return "common";
    }
}
