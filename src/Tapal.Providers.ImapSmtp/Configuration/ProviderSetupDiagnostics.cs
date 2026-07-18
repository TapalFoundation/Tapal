using Tapal.Core.Domain;

namespace Tapal.Providers.ImapSmtp.Configuration;

public enum ProviderDiagnosticSeverity
{
    Pass,
    Info,
    Warning,
    Blocked
}

public sealed record ProviderDiagnosticItem(
    string Area,
    ProviderDiagnosticSeverity Severity,
    string Detail);

public sealed record ProviderDiagnosticsReport(
    string Summary,
    IReadOnlyList<ProviderDiagnosticItem> Items)
{
    public int BlockingIssueCount => Items.Count(item => item.Severity == ProviderDiagnosticSeverity.Blocked);

    public int WarningCount => Items.Count(item => item.Severity == ProviderDiagnosticSeverity.Warning);
}

public sealed record ProviderDiagnosticsRequest(
    string EmailAddress,
    ProviderProfile Provider,
    MailServerEndpoint Imap,
    MailServerEndpoint Smtp,
    MailAuthenticationKind AuthenticationKind,
    string CredentialUserName = "",
    string Secret = "");

public interface IProviderSetupDiagnosticsService
{
    Task<ProviderDiagnosticsReport> RunAsync(
        ProviderDiagnosticsRequest request,
        CancellationToken cancellationToken);
}

public static class ProviderSetupDiagnostics
{
    public static ProviderDiagnosticsReport Analyze(ProviderDiagnosticsRequest request)
    {
        var items = new List<ProviderDiagnosticItem>
        {
            DiagnoseMxAndDns(request),
            DiagnoseTls(request),
            DiagnoseImapCapabilities(request),
            DiagnoseSmtpSendProbe(request),
            DiagnoseAuthenticationGuidance(request),
            DiagnoseAuthFailureClass(request),
            DiagnoseFolderMapping(request),
            DiagnoseTimeoutGuidance(request)
        };

        return Summarize("Provider diagnostics", items);
    }

    public static ProviderDiagnosticsReport Summarize(
        string title,
        IReadOnlyList<ProviderDiagnosticItem> items)
    {
        var blockers = items.Count(item => item.Severity == ProviderDiagnosticSeverity.Blocked);
        var warnings = items.Count(item => item.Severity == ProviderDiagnosticSeverity.Warning);
        var summary = blockers > 0
            ? $"{title}: {blockers} blocking issue(s), {warnings} warning(s)."
            : $"{title}: no blockers, {warnings} warning(s).";

        return new ProviderDiagnosticsReport(summary, items);
    }

    private static ProviderDiagnosticItem DiagnoseMxAndDns(ProviderDiagnosticsRequest request)
    {
        var domain = ExtractDomain(request.EmailAddress);
        if (domain is null)
        {
            return new ProviderDiagnosticItem(
                "MX/DNS hint",
                ProviderDiagnosticSeverity.Info,
                "Enter an email domain so Tapal can compare the provider profile with the expected mail host family.");
        }

        var discovery = ProviderProfileResolver.Discover(domain);
        if (discovery.Source == ProviderDiscoverySource.NativeOAuthProvider)
        {
            return new ProviderDiagnosticItem(
                "MX/DNS hint",
                ProviderDiagnosticSeverity.Pass,
                $"{domain} is recognized as {discovery.DisplayName}; the native OAuth provider remains the production path.");
        }

        if (discovery.Source == ProviderDiscoverySource.BuiltInProfile)
        {
            return new ProviderDiagnosticItem(
                "MX/DNS hint",
                ProviderDiagnosticSeverity.Pass,
                $"{domain} maps to the built-in {discovery.DisplayName} setup profile.");
        }

        return new ProviderDiagnosticItem(
            "MX/DNS hint",
            ProviderDiagnosticSeverity.Warning,
            $"{domain} has no built-in profile yet; live MX lookup and host verification are required before certification.");
    }

    private static ProviderDiagnosticItem DiagnoseTls(ProviderDiagnosticsRequest request)
    {
        if (request.Imap.Security == MailTransportSecurity.None ||
            request.Smtp.Security == MailTransportSecurity.None)
        {
            return new ProviderDiagnosticItem(
                "TLS validation",
                ProviderDiagnosticSeverity.Blocked,
                "One or more servers are configured without TLS. Production account setup requires SSL/TLS or STARTTLS.");
        }

        if (request.Imap.Security == MailTransportSecurity.Auto ||
            request.Smtp.Security == MailTransportSecurity.Auto)
        {
            return new ProviderDiagnosticItem(
                "TLS validation",
                ProviderDiagnosticSeverity.Warning,
                "Auto security needs a live certificate probe before this account can be certified.");
        }

        return new ProviderDiagnosticItem(
            "TLS validation",
            ProviderDiagnosticSeverity.Pass,
            $"Incoming uses {request.Imap.Security}; outgoing uses {request.Smtp.Security}.");
    }

    private static ProviderDiagnosticItem DiagnoseImapCapabilities(ProviderDiagnosticsRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Imap.Host) || request.Imap.Port <= 0)
        {
            return new ProviderDiagnosticItem(
                "IMAP capability report",
                ProviderDiagnosticSeverity.Blocked,
                "Enter an IMAP host and port before Tapal can probe CAPABILITY, IDLE, UIDPLUS, MOVE, and folder flags.");
        }

        return new ProviderDiagnosticItem(
            "IMAP capability report",
            ProviderDiagnosticSeverity.Info,
            $"First connection to {request.Imap.Host}:{request.Imap.Port} will record CAPABILITY, IDLE support, UIDPLUS/MOVE support, and special-use folders.");
    }

    private static ProviderDiagnosticItem DiagnoseSmtpSendProbe(ProviderDiagnosticsRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Smtp.Host) || request.Smtp.Port <= 0)
        {
            return new ProviderDiagnosticItem(
                "SMTP test send",
                ProviderDiagnosticSeverity.Blocked,
                "Enter an SMTP host and port before Tapal can run the authenticated send handshake.");
        }

        return new ProviderDiagnosticItem(
            "SMTP test send",
            ProviderDiagnosticSeverity.Info,
            $"Tapal will verify authenticated SMTP on {request.Smtp.Host}:{request.Smtp.Port} before the first real send leaves the outbox.");
    }

    private static ProviderDiagnosticItem DiagnoseAuthenticationGuidance(ProviderDiagnosticsRequest request)
    {
        var providerId = request.Provider.Id;
        if (request.AuthenticationKind == MailAuthenticationKind.OAuth2Bearer)
        {
            return new ProviderDiagnosticItem(
                "App-password guidance",
                ProviderDiagnosticSeverity.Pass,
                "OAuth bearer authentication selected; token refresh and reconnect UX still gate production certification.");
        }

        if (providerId is "icloud" or "yahoo" or "fastmail")
        {
            return new ProviderDiagnosticItem(
                "App-password guidance",
                request.AuthenticationKind == MailAuthenticationKind.AppPassword
                    ? ProviderDiagnosticSeverity.Pass
                    : ProviderDiagnosticSeverity.Warning,
                $"{request.Provider.DisplayName} should use a provider app password instead of the primary account password.");
        }

        if (providerId is "gmail-imap")
        {
            return new ProviderDiagnosticItem(
                "App-password guidance",
                ProviderDiagnosticSeverity.Warning,
                "Gmail over IMAP should be treated as fallback only; native Gmail OAuth is the production path.");
        }

        if (providerId is "outlook-imap" or "godaddy-microsoft-365")
        {
            return new ProviderDiagnosticItem(
                "App-password guidance",
                ProviderDiagnosticSeverity.Warning,
                "Microsoft-hosted mail should use Microsoft Graph OAuth where available; tenant policy may disable IMAP.");
        }

        return new ProviderDiagnosticItem(
            "App-password guidance",
            ProviderDiagnosticSeverity.Info,
            "Confirm whether this server requires an app password, OAuth bearer token, or primary account password before certification.");
    }

    private static ProviderDiagnosticItem DiagnoseAuthFailureClass(ProviderDiagnosticsRequest request)
    {
        var detail = request.AuthenticationKind switch
        {
            MailAuthenticationKind.OAuth2Bearer =>
                "OAuth failures are classified as AuthExpired or ManualActionRequired with reconnect prompts.",
            MailAuthenticationKind.AppPassword =>
                "App-password failures are classified as NeedsAppPassword with provider-specific recovery guidance.",
            _ =>
                "Password failures are classified as ServerRejected unless the provider profile requires app-password recovery."
        };

        return new ProviderDiagnosticItem(
            "Auth failure classification",
            ProviderDiagnosticSeverity.Info,
            detail);
    }

    private static ProviderDiagnosticItem DiagnoseFolderMapping(ProviderDiagnosticsRequest request) =>
        new(
            "Folder mapping preview",
            ProviderDiagnosticSeverity.Info,
            $"{request.Provider.DisplayName} will map INBOX plus discovered Sent, Drafts, Archive, Trash, Junk, and custom folders into Tapal's local folder model.");

    private static ProviderDiagnosticItem DiagnoseTimeoutGuidance(ProviderDiagnosticsRequest request) =>
        new(
            "Server timeout guidance",
            ProviderDiagnosticSeverity.Info,
            "Slow, offline, rate-limited, and locked-account responses must surface as sync health events with retry and reconnect guidance.");

    public static string? ExtractDomain(string value)
    {
        var trimmed = value.Trim();
        if (trimmed.Length == 0)
        {
            return null;
        }

        var atIndex = trimmed.LastIndexOf('@');
        var domain = atIndex >= 0 ? trimmed[(atIndex + 1)..] : trimmed;
        domain = domain.Trim().Trim('.').ToLowerInvariant();
        return domain.Length == 0 ? null : domain;
    }
}

public sealed class LiveProviderSetupDiagnosticsService : IProviderSetupDiagnosticsService
{
    private readonly IProviderNetworkDiagnosticsClient networkDiagnosticsClient;

    public LiveProviderSetupDiagnosticsService()
        : this(new MailKitProviderNetworkDiagnosticsClient())
    {
    }

    public LiveProviderSetupDiagnosticsService(IProviderNetworkDiagnosticsClient networkDiagnosticsClient)
    {
        this.networkDiagnosticsClient = networkDiagnosticsClient ??
            throw new ArgumentNullException(nameof(networkDiagnosticsClient));
    }

    public async Task<ProviderDiagnosticsReport> RunAsync(
        ProviderDiagnosticsRequest request,
        CancellationToken cancellationToken)
    {
        var preflight = ProviderSetupDiagnostics.Analyze(request);
        var items = preflight.Items.ToList();
        if (preflight.BlockingIssueCount > 0)
        {
            items.Add(new ProviderDiagnosticItem(
                "Live probe",
                ProviderDiagnosticSeverity.Warning,
                "Live DNS, TLS, IMAP, and SMTP probes are skipped until blocking setup fields are fixed."));
            return ProviderSetupDiagnostics.Summarize("Live provider diagnostics", items);
        }

        items.Add(await ProbeMxAsync(request, cancellationToken));
        items.Add(await ProbeDnsAsync(request, cancellationToken));
        items.Add(await networkDiagnosticsClient.ProbeImapAsync(request, cancellationToken));
        items.Add(await networkDiagnosticsClient.ProbeSmtpAsync(request, cancellationToken));
        items.Add(await networkDiagnosticsClient.ProbeImapAuthenticationAsync(request, cancellationToken));
        items.Add(await networkDiagnosticsClient.ProbeSmtpAuthenticationAsync(request, cancellationToken));

        return ProviderSetupDiagnostics.Summarize("Live provider diagnostics", items);
    }

    private async Task<ProviderDiagnosticItem> ProbeMxAsync(
        ProviderDiagnosticsRequest request,
        CancellationToken cancellationToken)
    {
        var domain = ProviderSetupDiagnostics.ExtractDomain(request.EmailAddress);
        if (domain is null)
        {
            return new ProviderDiagnosticItem(
                "Live MX lookup",
                ProviderDiagnosticSeverity.Info,
                "Enter an email domain before Tapal can look up live MX records.");
        }

        try
        {
            var records = await networkDiagnosticsClient.LookupMailExchangesAsync(domain, cancellationToken);
            if (records.Count == 0)
            {
                return new ProviderDiagnosticItem(
                    "Live MX lookup",
                    ProviderDiagnosticSeverity.Warning,
                    $"No MX records were returned for {domain}; verify the custom server settings before certification.");
            }

            var visibleRecords = records
                .OrderBy(record => record.Preference)
                .ThenBy(record => record.Host, StringComparer.OrdinalIgnoreCase)
                .Take(6)
                .Select(record => $"{record.Preference} {record.Host}");
            var suffix = records.Count > 6 ? $" (+{records.Count - 6} more)" : string.Empty;

            return new ProviderDiagnosticItem(
                "Live MX lookup",
                ProviderDiagnosticSeverity.Pass,
                $"MX for {domain}: {string.Join("; ", visibleRecords)}{suffix}.");
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return new ProviderDiagnosticItem(
                "Live MX lookup",
                ProviderDiagnosticSeverity.Warning,
                $"MX lookup failed before authentication: {exception.Message}");
        }
    }

    private async Task<ProviderDiagnosticItem> ProbeDnsAsync(
        ProviderDiagnosticsRequest request,
        CancellationToken cancellationToken)
    {
        var hosts = new[] { request.Imap.Host, request.Smtp.Host }
            .Where(host => !string.IsNullOrWhiteSpace(host))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (hosts.Length == 0)
        {
            return new ProviderDiagnosticItem(
                "Live DNS resolution",
                ProviderDiagnosticSeverity.Blocked,
                "Enter IMAP and SMTP hosts before live DNS resolution can run.");
        }

        try
        {
            var resolutions = new List<string>();
            foreach (var host in hosts)
            {
                var addresses = await networkDiagnosticsClient.ResolveHostAddressesAsync(host, cancellationToken);
                resolutions.Add($"{host}: {addresses.Length} address(es)");
            }

            return new ProviderDiagnosticItem(
                "Live DNS resolution",
                ProviderDiagnosticSeverity.Pass,
                string.Join("; ", resolutions));
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return new ProviderDiagnosticItem(
                "Live DNS resolution",
                ProviderDiagnosticSeverity.Warning,
                $"DNS resolution failed: {exception.Message}");
        }
    }
}
