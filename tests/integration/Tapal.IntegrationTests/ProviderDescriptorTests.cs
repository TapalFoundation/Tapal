using System.Net;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Providers.Gmail;
using Tapal.Providers.Graph;
using Tapal.Providers.ImapSmtp;
using Tapal.Providers.ImapSmtp.Configuration;

namespace Tapal.IntegrationTests;

public sealed class ProviderDescriptorTests
{
    [Fact]
    public void Provider_descriptors_cover_the_native_backend_sequence()
    {
        var ids = new[]
        {
            ImapSmtpProvider.Descriptor.Id,
            GmailProvider.Descriptor.Id,
            GraphProvider.Descriptor.Id
        };

        Assert.Equal(["imap-smtp", "gmail", "microsoft-graph"], ids);
        Assert.Equal("phase-7-native-backend", GmailProvider.Descriptor.Status);
        Assert.Equal("phase-7-native-backend", GraphProvider.Descriptor.Status);
    }

    [Fact]
    public void Provider_capability_matrix_covers_phase_seven_provider_targets()
    {
        var matrix = ProviderCapabilityMatrix.All.ToDictionary(item => item.Id);

        Assert.Contains("gmail", matrix.Keys);
        Assert.Contains("microsoft-graph", matrix.Keys);
        Assert.Contains("icloud", matrix.Keys);
        Assert.Contains("yahoo", matrix.Keys);
        Assert.Contains("zoho", matrix.Keys);
        Assert.Contains("godaddy-professional", matrix.Keys);
        Assert.Contains("godaddy-microsoft-365", matrix.Keys);
        Assert.Contains("imap-smtp", matrix.Keys);
        Assert.Contains("pop3", matrix.Keys);
        Assert.DoesNotContain("apple-mail-import", matrix.Keys);
        Assert.DoesNotContain("thunderbird-import", matrix.Keys);
        Assert.True(matrix["gmail"].Capabilities.SupportsLabels);
        Assert.True(matrix["microsoft-graph"].Capabilities.SupportsServerSearch);
        Assert.True(matrix["imap-smtp"].Capabilities.SupportsServerSearch);
        Assert.Equal("disabled-for-current-version", matrix["pop3"].Status);
    }

    [Fact]
    public void Provider_profile_resolver_returns_actionable_setup_paths()
    {
        var icloud = ProviderProfileResolver.Resolve("reader@icloud.com");
        var yahoo = ProviderProfileResolver.Resolve("reader@yahoo.com");
        var gmail = ProviderProfileResolver.Resolve("reader@gmail.com");
        var godaddy = ProviderProfileResolver.Resolve("reader@godaddy.com");
        var zoho = ProviderProfileResolver.Resolve("reader@zoho.com");
        var custom = ProviderProfileResolver.Resolve("reader@example.invalid");

        Assert.Equal("icloud", icloud.Id);
        Assert.Equal("yahoo", yahoo.Id);
        Assert.Equal("godaddy-professional", godaddy.Id);
        Assert.Equal("zoho", zoho.Id);
        Assert.False(zoho.RequiresManualServerEntry);
        Assert.Equal("imap.zoho.com", zoho.Profile?.Imap.Host);
        Assert.Equal(MailProviderKind.Gmail, gmail.PreferredProviderKind);
        Assert.True(custom.RequiresManualServerEntry);
    }

    [Fact]
    public void Provider_discovery_prefers_native_oauth_for_gmail_and_microsoft()
    {
        var service = new WellKnownProviderDiscoveryService();
        var gmail = service.Resolve("reader@gmail.com");
        var microsoft = service.Resolve("reader@outlook.com");
        var godaddyProfessional = service.Resolve("reader@godaddy.com");
        var zoho = service.Resolve("reader@zohomail.com");
        var custom = service.Resolve("reader@example.invalid");

        Assert.Equal("gmail", gmail.Id);
        Assert.Equal(MailProviderKind.Gmail, gmail.PreferredProviderKind);
        Assert.Equal(AccountSetupFlow.OAuth, gmail.SetupFlow);
        Assert.Contains(gmail.OAuthScopes, scope => scope.Contains("gmail.modify", StringComparison.Ordinal));

        Assert.Equal("microsoft-graph", microsoft.Id);
        Assert.Equal(MailProviderKind.MicrosoftGraph, microsoft.PreferredProviderKind);
        Assert.Equal(AccountSetupFlow.OAuth, microsoft.SetupFlow);
        Assert.Contains("Mail.ReadWrite", microsoft.OAuthScopes);

        Assert.Equal("godaddy-professional", godaddyProfessional.Id);
        Assert.Equal(AccountSetupFlow.AppPassword, godaddyProfessional.SetupFlow);
        Assert.Equal("imap.secureserver.net", godaddyProfessional.Incoming?.Host);

        Assert.Equal("zoho", zoho.Id);
        Assert.Equal(AccountSetupFlow.AppPassword, zoho.SetupFlow);
        Assert.Equal("imap.zoho.com", zoho.Incoming?.Host);
        Assert.Equal(993, zoho.Incoming?.Port);
        Assert.Equal("smtp.zoho.com", zoho.Outgoing?.Host);
        Assert.Equal(465, zoho.Outgoing?.Port);

        Assert.True(custom.RequiresManualServerEntry);
        Assert.Equal(ProviderDiscoverySource.Manual, custom.Source);
    }

    [Fact]
    public void Provider_setup_diagnostics_cover_phase_two_preflight_categories()
    {
        var fastmail = WellKnownProviderProfiles.All.Single(profile => profile.Id == "fastmail");
        var report = ProviderSetupDiagnostics.Analyze(
            new ProviderDiagnosticsRequest(
                "reader@fastmail.com",
                fastmail,
                fastmail.Imap,
                fastmail.Smtp,
                MailAuthenticationKind.AppPassword));

        Assert.Equal(0, report.BlockingIssueCount);
        Assert.Contains(report.Items, item => item.Area == "MX/DNS hint" && item.Severity == ProviderDiagnosticSeverity.Pass);
        Assert.Contains(report.Items, item => item.Area == "TLS validation" && item.Severity == ProviderDiagnosticSeverity.Pass);
        Assert.Contains(report.Items, item => item.Area == "IMAP capability report");
        Assert.Contains(report.Items, item => item.Area == "SMTP test send");
        Assert.Contains(report.Items, item => item.Area == "App-password guidance" && item.Severity == ProviderDiagnosticSeverity.Pass);
        Assert.Contains(report.Items, item => item.Area == "Auth failure classification");
        Assert.Contains(report.Items, item => item.Area == "Folder mapping preview");
        Assert.Contains(report.Items, item => item.Area == "Server timeout guidance");

        var unsafeReport = ProviderSetupDiagnostics.Analyze(
            new ProviderDiagnosticsRequest(
                "reader@example.invalid",
                fastmail,
                fastmail.Imap with { Security = MailTransportSecurity.None },
                fastmail.Smtp,
                MailAuthenticationKind.BasicPassword));

        Assert.True(unsafeReport.BlockingIssueCount > 0);
        Assert.Contains(unsafeReport.Items, item => item.Area == "TLS validation" && item.Severity == ProviderDiagnosticSeverity.Blocked);
    }

    [Fact]
    public async Task Live_provider_diagnostics_skip_network_probes_until_preflight_blockers_are_fixed()
    {
        var custom = new ProviderProfile(
            "custom-imap-smtp",
            "Custom IMAP/SMTP",
            new MailServerEndpoint(string.Empty, 993, MailTransportSecurity.SslTls),
            new MailServerEndpoint(string.Empty, 587, MailTransportSecurity.StartTls),
            [MailAuthenticationKind.AppPassword],
            "Custom test profile.");
        var service = new LiveProviderSetupDiagnosticsService();

        var report = await service.RunAsync(
            new ProviderDiagnosticsRequest(
                "reader@example.invalid",
                custom,
                custom.Imap,
                custom.Smtp,
                MailAuthenticationKind.AppPassword),
            CancellationToken.None);

        Assert.True(report.BlockingIssueCount > 0);
        Assert.Contains("Live provider diagnostics", report.Summary, StringComparison.Ordinal);
        Assert.Contains(report.Items, item => item.Area == "Live probe" && item.Severity == ProviderDiagnosticSeverity.Warning);
        Assert.DoesNotContain(report.Items, item => item.Area == "Live DNS resolution");
    }

    [Fact]
    public async Task Live_provider_diagnostics_include_mx_lookup_before_endpoint_probes()
    {
        var fastmail = WellKnownProviderProfiles.All.Single(profile => profile.Id == "fastmail");
        var networkClient = new FakeProviderNetworkDiagnosticsClient(
            [
                new MailExchangeRecord(10, "in1-smtp.messagingengine.com"),
                new MailExchangeRecord(20, "in2-smtp.messagingengine.com")
            ]);
        var service = new LiveProviderSetupDiagnosticsService(networkClient);

        var report = await service.RunAsync(
            new ProviderDiagnosticsRequest(
                "reader@fastmail.com",
                fastmail,
                fastmail.Imap,
                fastmail.Smtp,
                MailAuthenticationKind.AppPassword),
            CancellationToken.None);

        Assert.Equal(0, report.BlockingIssueCount);
        Assert.Contains("fastmail.com", networkClient.MailExchangeLookupDomains);
        Assert.Contains(report.Items, item =>
            item.Area == "Live MX lookup" &&
            item.Severity == ProviderDiagnosticSeverity.Pass &&
            item.Detail.Contains("messagingengine.com", StringComparison.Ordinal));
        Assert.Contains(report.Items, item => item.Area == "Live DNS resolution" && item.Severity == ProviderDiagnosticSeverity.Pass);
        Assert.Contains(report.Items, item => item.Area == "Live IMAP capability report" && item.Severity == ProviderDiagnosticSeverity.Pass);
        Assert.Contains(report.Items, item => item.Area == "Live SMTP handshake" && item.Severity == ProviderDiagnosticSeverity.Pass);
        Assert.Contains(report.Items, item => item.Area == "Authenticated IMAP sign-in" && item.Severity == ProviderDiagnosticSeverity.Pass);
        Assert.Contains(report.Items, item => item.Area == "Authenticated SMTP sign-in" && item.Severity == ProviderDiagnosticSeverity.Pass);
    }

    private sealed class FakeProviderNetworkDiagnosticsClient(
        IReadOnlyList<MailExchangeRecord> mailExchangeRecords) : IProviderNetworkDiagnosticsClient
    {
        public List<string> MailExchangeLookupDomains { get; } = [];

        public Task<IReadOnlyList<MailExchangeRecord>> LookupMailExchangesAsync(
            string domain,
            CancellationToken cancellationToken)
        {
            MailExchangeLookupDomains.Add(domain);
            return Task.FromResult(mailExchangeRecords);
        }

        public Task<IPAddress[]> ResolveHostAddressesAsync(
            string host,
            CancellationToken cancellationToken) =>
            Task.FromResult(new[] { IPAddress.Loopback });

        public Task<ProviderDiagnosticItem> ProbeImapAsync(
            ProviderDiagnosticsRequest request,
            CancellationToken cancellationToken) =>
            Task.FromResult(new ProviderDiagnosticItem(
                "Live IMAP capability report",
                ProviderDiagnosticSeverity.Pass,
                "Connected to fake IMAP endpoint. Capabilities: IDLE, UIDPLUS."));

        public Task<ProviderDiagnosticItem> ProbeSmtpAsync(
            ProviderDiagnosticsRequest request,
            CancellationToken cancellationToken) =>
            Task.FromResult(new ProviderDiagnosticItem(
                "Live SMTP handshake",
                ProviderDiagnosticSeverity.Pass,
                "Connected to fake SMTP endpoint; PLAIN, XOAUTH2; no message was sent."));

        public Task<ProviderDiagnosticItem> ProbeImapAuthenticationAsync(
            ProviderDiagnosticsRequest request,
            CancellationToken cancellationToken) =>
            Task.FromResult(new ProviderDiagnosticItem(
                "Authenticated IMAP sign-in",
                ProviderDiagnosticSeverity.Pass,
                "Authenticated to fake IMAP endpoint."));

        public Task<ProviderDiagnosticItem> ProbeSmtpAuthenticationAsync(
            ProviderDiagnosticsRequest request,
            CancellationToken cancellationToken) =>
            Task.FromResult(new ProviderDiagnosticItem(
                "Authenticated SMTP sign-in",
                ProviderDiagnosticSeverity.Pass,
                "Authenticated to fake SMTP endpoint; no message was sent."));
    }
}
