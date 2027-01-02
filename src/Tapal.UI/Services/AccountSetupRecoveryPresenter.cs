namespace Tapal.App.Services;

public enum AccountSetupRecoveryKind
{
    Cancelled,
    Offline,
    Credentials,
    ProviderPolicy,
    Configuration,
    Duplicate,
    Unexpected
}

public sealed record AccountSetupRecoveryPresentation(
    AccountSetupRecoveryKind Kind,
    string Title,
    string Detail,
    string StatusText,
    string RetryLabel,
    bool CanRetry,
    bool CanReviewSetup,
    string AuditCode);

public static class AccountSetupRecoveryPresenter
{
    public static AccountSetupRecoveryPresentation Present(
        string? providerMessage,
        string? providerDisplayName,
        bool usesSecureBrowserSignIn)
    {
        var normalized = providerMessage?.Trim().ToLowerInvariant() ?? string.Empty;
        var provider = string.IsNullOrWhiteSpace(providerDisplayName)
            ? "Your mail service"
            : providerDisplayName.Trim();

        if (ContainsAny(normalized, "cancel", "canceled", "cancelled", "declined", "closed the sign-in"))
        {
            return new AccountSetupRecoveryPresentation(
                AccountSetupRecoveryKind.Cancelled,
                "Sign-in was not completed",
                "Nothing was connected or changed. Start secure sign-in again whenever you are ready.",
                "Account setup stopped safely",
                "Try secure sign-in again",
                CanRetry: true,
                CanReviewSetup: false,
                AuditCode: "cancelled");
        }

        if (ContainsAny(normalized, "already exists", "already connected", "duplicate account"))
        {
            return new AccountSetupRecoveryPresentation(
                AccountSetupRecoveryKind.Duplicate,
                "This mailbox is already connected",
                "Nothing new was added. Continue into Tapal, then use Accounts settings to review or reconnect this mailbox.",
                "Mailbox already connected",
                "Try again",
                CanRetry: false,
                CanReviewSetup: false,
                AuditCode: "duplicate");
        }

        if (ContainsAny(
                normalized,
                "admin consent",
                "administrator approval",
                "organization policy",
                "blocked by policy",
                "access is disabled",
                "not allowed by your organization"))
        {
            return new AccountSetupRecoveryPresentation(
                AccountSetupRecoveryKind.ProviderPolicy,
                $"{provider} needs approval",
                "Your mail service or organization is blocking access. Ask its administrator for approval, or review another supported sign-in path. Nothing was connected.",
                "Mail-service approval needed",
                "Try again after approval",
                CanRetry: true,
                CanReviewSetup: true,
                AuditCode: "provider-policy");
        }

        if (ContainsAny(
                normalized,
                "is not configured",
                "not configured for",
                "not configured in",
                "sign-in configuration"))
        {
            return new AccountSetupRecoveryPresentation(
                AccountSetupRecoveryKind.Configuration,
                $"Secure sign-in isn't enabled for {provider} in this build",
                "Nothing was connected or changed. Use an app password or another mail setup option instead.",
                "Sign-in setup unavailable",
                "Try again",
                CanRetry: false,
                CanReviewSetup: true,
                AuditCode: "configuration");
        }

        if (ContainsAny(
                normalized,
                "authentication",
                "credential",
                "password",
                "unauthorized",
                "forbidden",
                "invalid_grant",
                "invalid grant",
                "token expired",
                "sign-in failed",
                "login failed"))
        {
            var detail = usesSecureBrowserSignIn
                ? "Restart secure sign-in and approve the requested mail access. Tapal did not connect the mailbox or keep retrying in the background."
                : "Check whether this provider requires an app password, then enter a fresh sign-in detail and try again. Tapal did not connect the mailbox.";

            return new AccountSetupRecoveryPresentation(
                AccountSetupRecoveryKind.Credentials,
                $"{provider} did not accept the sign-in",
                detail,
                "Sign-in needs attention",
                usesSecureBrowserSignIn ? "Try secure sign-in again" : "Try again",
                CanRetry: true,
                CanReviewSetup: !usesSecureBrowserSignIn,
                AuditCode: "credentials");
        }

        if (ContainsAny(
                normalized,
                "certificate",
                "ssl",
                "tls",
                "invalid port",
                "port must",
                "server setting",
                "host setting",
                "invalid endpoint",
                "configuration"))
        {
            return new AccountSetupRecoveryPresentation(
                AccountSetupRecoveryKind.Configuration,
                "Check the mail-service details",
                "Nothing was connected. Review the provider, incoming and outgoing servers, ports, and security choices before trying again.",
                "Mail-service details need attention",
                "Try again",
                CanRetry: false,
                CanReviewSetup: true,
                AuditCode: "configuration");
        }

        if (ContainsAny(
                normalized,
                "offline",
                "network",
                "timed out",
                "timeout",
                "dns",
                "name resolution",
                "unreachable",
                "connection refused",
                "could not connect",
                "socket"))
        {
            return new AccountSetupRecoveryPresentation(
                AccountSetupRecoveryKind.Offline,
                $"Tapal could not reach {provider}",
                "Your existing mail is safe. Check the internet connection, then try again. Tapal will not keep retrying setup in the background.",
                "Mail service could not be reached",
                "Try again",
                CanRetry: true,
                CanReviewSetup: !usesSecureBrowserSignIn,
                AuditCode: "offline");
        }

        return new AccountSetupRecoveryPresentation(
            AccountSetupRecoveryKind.Unexpected,
            "Tapal could not finish connecting this mailbox",
            "Nothing was connected or changed. Try once more, or review the mail-service choices before continuing without this mailbox.",
            "Account setup needs attention",
            "Try again",
            CanRetry: true,
            CanReviewSetup: true,
            AuditCode: "unexpected");
    }

    private static bool ContainsAny(string value, params string[] candidates) =>
        candidates.Any(candidate => value.Contains(candidate, StringComparison.Ordinal));
}
