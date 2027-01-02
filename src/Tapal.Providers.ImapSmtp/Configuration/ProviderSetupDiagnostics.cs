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

public enum ProviderDiagnosticsCompletion
{
    Complete,
    HeldByPreflight,
    TimedOut,
    Cancelled
}

public sealed record ProviderDiagnosticsReport(
    string Summary,
    IReadOnlyList<ProviderDiagnosticItem> Items,
    ProviderDiagnosticsCompletion Completion = ProviderDiagnosticsCompletion.Complete)
{
    public int BlockingIssueCount => Items.Count(item => item.Severity == ProviderDiagnosticSeverity.Blocked);

    public int WarningCount => Items.Count(item => item.Severity == ProviderDiagnosticSeverity.Warning);

    public bool HasUnavailableLiveChecks => Items.Any(item =>
        item.Area.StartsWith("Live ", StringComparison.Ordinal) &&
        item.Severity == ProviderDiagnosticSeverity.Info);
}

public sealed record ProviderDiagnosticsRequest(
    string EmailAddress,
    ProviderProfile Provider,
    MailServerEndpoint Imap,
    MailServerEndpoint Smtp,
    MailAuthenticationKind AuthenticationKind,
    string CredentialUserName = "",
    string Secret = "")
{
    // Record-generated ToString() would include Secret in incidental logging.
    public override string ToString() => "ProviderDiagnosticsRequest { [REDACTED] }";
}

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
        IReadOnlyList<ProviderDiagnosticItem> items,
        ProviderDiagnosticsCompletion completion = ProviderDiagnosticsCompletion.Complete)
    {
        var blockers = items.Count(item => item.Severity == ProviderDiagnosticSeverity.Blocked);
        var warnings = items.Count(item => item.Severity == ProviderDiagnosticSeverity.Warning);
        var unavailableLiveChecks = items.Count(item =>
            item.Area.StartsWith("Live ", StringComparison.Ordinal) &&
            item.Severity == ProviderDiagnosticSeverity.Info);
        var availabilitySuffix = unavailableLiveChecks > 0
            ? $" {unavailableLiveChecks} live check(s) unavailable."
            : string.Empty;
        var summary = completion switch
        {
            ProviderDiagnosticsCompletion.HeldByPreflight =>
                $"{title}: live checks held by {blockers} setup blocker(s); {warnings} warning(s).",
            ProviderDiagnosticsCompletion.TimedOut =>
                $"{title}: time limit reached; results are partial ({blockers} blocker(s), {warnings} warning(s)).",
            ProviderDiagnosticsCompletion.Cancelled =>
                $"{title}: stopped by you; no complete live result is available.",
            _ => blockers > 0
                ? $"{title}: {blockers} blocking issue(s), {warnings} warning(s).{availabilitySuffix}"
                : $"{title}: no blockers, {warnings} warning(s).{availabilitySuffix}"
        };

        return new ProviderDiagnosticsReport(summary, items, completion);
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
        if (!MailKitSecurityMapper.IsCredentialTransportSecure(request.Imap.Security) ||
            !MailKitSecurityMapper.IsCredentialTransportSecure(request.Smtp.Security))
        {
            return new ProviderDiagnosticItem(
                "TLS validation",
                ProviderDiagnosticSeverity.Blocked,
                "Choose explicit SSL/TLS or STARTTLS for both servers. Automatic or unencrypted transport cannot carry mail credentials.");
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
            $"Live setup checks can verify SMTP sign-in on {request.Smtp.Host}:{request.Smtp.Port} without sending a message. Run them before sending if you want this check; they are not a send requirement.");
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
                request.AuthenticationKind == MailAuthenticationKind.AppPassword
                    ? ProviderDiagnosticSeverity.Pass
                    : ProviderDiagnosticSeverity.Warning,
                request.AuthenticationKind == MailAuthenticationKind.AppPassword
                    ? "Gmail App Password connects directly over encrypted IMAP (SSL/TLS) and SMTP (STARTTLS)."
                    : "Choose App password when connecting Gmail over IMAP/SMTP.");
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
    private static readonly TimeSpan ReportTimeout = TimeSpan.FromSeconds(30);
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
        cancellationToken.ThrowIfCancellationRequested();
        var preflight = ProviderSetupDiagnostics.Analyze(request);
        cancellationToken.ThrowIfCancellationRequested();
        var items = preflight.Items.ToList();
        if (preflight.BlockingIssueCount > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            items.Add(new ProviderDiagnosticItem(
                "Live probe",
                ProviderDiagnosticSeverity.Warning,
                "Live DNS, TLS, IMAP, and SMTP probes are skipped until blocking setup fields are fixed."));
            return ProviderSetupDiagnostics.Summarize(
                "Live provider diagnostics",
                items,
                ProviderDiagnosticsCompletion.HeldByPreflight);
        }

        using var reportBudget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        reportBudget.CancelAfter(ReportTimeout);
        try
        {
            var probeToken = reportBudget.Token;
            items.Add(await AwaitProbeAsync(token => ProbeMxAsync(request, token), probeToken));
            items.Add(await AwaitProbeAsync(token => ProbeDnsAsync(request, token), probeToken));
            items.Add(await AwaitProbeAsync(token => networkDiagnosticsClient.ProbeImapAsync(request, token), probeToken));
            items.Add(await AwaitProbeAsync(token => networkDiagnosticsClient.ProbeSmtpAsync(request, token), probeToken));
            items.Add(await AwaitProbeAsync(token => networkDiagnosticsClient.ProbeImapAuthenticationAsync(request, token), probeToken));
            items.Add(await AwaitProbeAsync(token => networkDiagnosticsClient.ProbeSmtpAuthenticationAsync(request, token), probeToken));
            probeToken.ThrowIfCancellationRequested();
            return ProviderSetupDiagnostics.Summarize("Live provider diagnostics", items);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && reportBudget.IsCancellationRequested)
        {
            items.Add(new ProviderDiagnosticItem(
                "Live report time limit",
                ProviderDiagnosticSeverity.Warning,
                "The 30-second report limit was reached. No further checks were started; the active check was asked to stop. Completed checks are only a partial result."));
            return ProviderSetupDiagnostics.Summarize(
                "Live provider diagnostics",
                items,
                ProviderDiagnosticsCompletion.TimedOut);
        }
    }

    private static async Task<ProviderDiagnosticItem> AwaitProbeAsync(
        Func<CancellationToken, Task<ProviderDiagnosticItem>> probe,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var item = await probe(cancellationToken).WaitAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        return item;
    }

    private async Task<ProviderDiagnosticItem> ProbeMxAsync(
        ProviderDiagnosticsRequest request,
        CancellationToken cancellationToken)
    {
        var domain = ProviderSetupDiagnostics.ExtractDomain(request.EmailAddress);
        // The concrete Linux client queries only nameserver entries from this
        // file; it cannot claim the host's effective split-DNS resolver view.
        var resolverScope = networkDiagnosticsClient is MailKitProviderNetworkDiagnosticsClient &&
            OperatingSystem.IsLinux() && !OperatingSystem.IsAndroid()
                ? " through a DNS server listed in /etc/resolv.conf"
                : string.Empty;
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
                    $"No MX records were returned for {domain}{resolverScope}; verify the custom server settings before certification.");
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
                $"MX for {domain}{resolverScope}: {string.Join("; ", visibleRecords)}{suffix}.");
        }
        catch (PlatformNotSupportedException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return new ProviderDiagnosticItem(
                "Live MX lookup",
                ProviderDiagnosticSeverity.Info,
                "Live MX lookup is unavailable on this platform. Check the mail domain and custom server settings with your provider.");
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return new ProviderDiagnosticItem(
                "Live MX lookup",
                ProviderDiagnosticSeverity.Warning,
                $"MX lookup{resolverScope} could not be completed before authentication. Check the mail domain and network settings.");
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
                if (addresses.Length == 0)
                {
                    return new ProviderDiagnosticItem(
                        "Live DNS resolution",
                        ProviderDiagnosticSeverity.Warning,
                        "DNS returned no address for a configured mail server. Check both server names and network settings.");
                }
                resolutions.Add($"{host}: {addresses.Length} address(es)");
            }

            return new ProviderDiagnosticItem(
                "Live DNS resolution",
                ProviderDiagnosticSeverity.Pass,
                string.Join("; ", resolutions));
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return new ProviderDiagnosticItem(
                "Live DNS resolution",
                ProviderDiagnosticSeverity.Warning,
                "DNS resolution could not be completed. Check the server names and network settings.");
        }
    }
}
