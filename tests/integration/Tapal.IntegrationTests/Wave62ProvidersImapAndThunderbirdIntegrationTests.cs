// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Net;
using System.Text;
using Tapal.Core.Domain;
using Tapal.Import.Thunderbird;
using Tapal.Providers.Dav;
using Tapal.Providers.ImapSmtp;
using Tapal.Providers.ImapSmtp.Configuration;

namespace Tapal.IntegrationTests;

public sealed class Wave62ProvidersImapAndThunderbirdIntegrationTests
{
    [Fact]
    public async Task DavHttpPersonalInformationClient_enforces_https_principal_no_redirect_and_etag_extraction()
    {
        const string validReport = """
            <?xml version="1.0" encoding="utf-8"?>
            <d:multistatus xmlns:d="DAV:" xmlns:c="urn:ietf:params:xml:ns:caldav">
              <d:response>
                <d:href>/cal/evt-1.ics</d:href>
                <d:propstat>
                  <d:status>HTTP/1.1 200 OK</d:status>
                  <d:prop>
                    <d:getetag>"etag-w62-1"</d:getetag>
                    <c:calendar-data>BEGIN:VCALENDAR
            VERSION:2.0
            END:VCALENDAR</c:calendar-data>
                  </d:prop>
                </d:propstat>
              </d:response>
            </d:multistatus>
            """;

        var okHandler = new StubDavHandler(_ => new HttpResponseMessage((HttpStatusCode)207)
        {
            Content = new StringContent(validReport, Encoding.UTF8, "application/xml")
        });
        var client = new DavHttpPersonalInformationClient(new HttpClient(okHandler));
        var validSettings = new DavAccountSettings(
            "alice@example.test", "Alice", new Uri("https://dav.example.test/cal/"), null,
            "tapal.dav.sec", MailAuthenticationKind.AppPassword);

        var objects = await client.ListCalendarObjectsAsync(
            validSettings, "dav-pass-1", new DavSyncOptions(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1)),
            CancellationToken.None);
        var item = Assert.Single(objects);
        Assert.Equal("/cal/evt-1.ics", item.ResourceId);
        Assert.Equal("\"etag-w62-1\"", item.ETag);

        // Non-HTTPS endpoint must refuse BEFORE sending Authorization.
        var httpSettings = validSettings with { CalendarEndpoint = new Uri("http://dav.example.test/cal/") };
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.ListCalendarObjectsAsync(httpSettings, "dav-pass-1", new DavSyncOptions(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(1)), CancellationToken.None));

        // 3xx redirect response must be rejected cleanly.
        var redirectHandler = new StubDavHandler(_ => new HttpResponseMessage(HttpStatusCode.Found));
        var redirectClient = new DavHttpPersonalInformationClient(new HttpClient(redirectHandler));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            redirectClient.ListCalendarObjectsAsync(validSettings, "dav-pass-1", new DavSyncOptions(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(1)), CancellationToken.None));

        // Invalid Basic AccountId containing ':' must refuse.
        var badPrincipal = validSettings with { AccountId = "alice:bad" };
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.ListCalendarObjectsAsync(badPrincipal, "dav-pass-1", new DavSyncOptions(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(1)), CancellationToken.None));
    }

    [Fact]
    public void ImapBoundedParserAdmissionGuard_prices_localized_utf8_folders_literals_envelopes_and_depth()
    {
        var guard = new ImapBoundedParserAdmissionGuard(maxAggregateBytes: 4096, maxRecursionDepth: 3, maxFolderNameUtf8Bytes: 256, maxLiteralBytes: 1024, maxEnvelopeAddresses: 4);

        var localizedFolder = "Archive/\u0D2E\u0D32\u0D2F\u0D3E\u0D33\u0D02/\u65E5\u672C\u8A9E";
        Assert.True(guard.TryAdmitFolderName(localizedFolder).IsAdmitted);

        var oversizedFolder = new string('\u0D2E', 100); // > 256 UTF-8 bytes
        Assert.Equal(ImapParserAdmissionVerdict.FolderIdentityOversized, guard.TryAdmitFolderName(oversizedFolder).Verdict);

        Assert.True(guard.TryAdmitLiteral(256).IsAdmitted);
        Assert.Equal(ImapParserAdmissionVerdict.LiteralOversized, guard.TryAdmitLiteral(2048).Verdict);

        Assert.True(guard.TryAdmitEnvelopeAddressBatch(4, 120).IsAdmitted);
        Assert.Equal(ImapParserAdmissionVerdict.EnvelopeLimitExceeded, guard.TryAdmitEnvelopeAddressBatch(5, 100).Verdict);

        Assert.True(guard.TryEnterRecursionFrame(out var f1, out _));
        Assert.True(guard.TryEnterRecursionFrame(out var f2, out _));
        Assert.True(guard.TryEnterRecursionFrame(out var f3, out _));
        Assert.False(guard.TryEnterRecursionFrame(out var f4, out var depthFail));
        Assert.Null(f4);
        Assert.Equal(ImapParserAdmissionVerdict.DepthExceeded, depthFail.Verdict);
        f3!.Dispose();
        f2!.Dispose();
        f1!.Dispose();
        guard.Reset();
        Assert.Equal(0, guard.AllocatedBytes);
    }

    [Fact]
    public void ThunderbirdDiagnosticRedactor_scrubs_user_paths_server_keys_and_rule_text_from_support_output()
    {
        var secretPath = "/" + "Users/alice/Library/Thunderbird/Profiles/p1/Mail/secret.example.org";
        var discovery = new ThunderbirdMailboxDiscoveryResult(
            ProfileDirectory: "/" + "Users/alice/Library/Thunderbird/Profiles/p1",
            Preferences: [],
            Roots: [],
            Mailboxes: [],
            Diagnostics:
            [
                new ThunderbirdDiscoveryDiagnostic(
                    ThunderbirdDiscoveryCode.ExternalRootApprovalRequired,
                    secretPath,
                    "mail.secret-company.example",
                    "Rule SecretFilter failed on folder path " + secretPath,
                    RequiresReview: true)
            ],
            IsComplete: true,
            EntriesExamined: 1);

        var redacted = ThunderbirdDiagnosticRedactor.RedactDiscovery(discovery);
        var entry = Assert.Single(redacted);
        Assert.StartsWith("path-sha256:", entry.PathToken, StringComparison.Ordinal);
        Assert.StartsWith("server-sha256:", entry.ServerToken, StringComparison.Ordinal);
        Assert.DoesNotContain("alice", entry.PathToken, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("secret-company", entry.ServerToken, StringComparison.OrdinalIgnoreCase);

        var redactedRule = ThunderbirdDiagnosticRedactor.RedactRuleReview(
            "CEO Confidential Salary Filter",
            "Contains keyword secret-bonus",
            "unsupported_action_held");
        Assert.StartsWith("rule-sha256:", redactedRule.RuleHashToken, StringComparison.Ordinal);
        Assert.Equal("unsupported_action_held", redactedRule.DispositionCode);
        Assert.DoesNotContain("Salary", redactedRule.RuleHashToken, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ImapSmtpProvider_well_known_catalog_exposes_gmx_and_mailbox_org_profiles()
    {
        var gmx = WellKnownProviderProfiles.All.Single(p => p.Id == "gmx-com");
        var mailboxOrg = WellKnownProviderProfiles.All.Single(p => p.Id == "mailbox-org");
        Assert.Equal("imap.gmx.com", gmx.Imap.Host);
        Assert.Equal("imap.mailbox.org", mailboxOrg.Imap.Host);
        Assert.True(WellKnownProviderProfiles.All.Count >= 10);
    }

    private sealed class StubDavHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }
}
