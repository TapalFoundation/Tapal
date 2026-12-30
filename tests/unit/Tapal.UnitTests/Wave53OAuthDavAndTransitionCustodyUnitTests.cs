// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using Tapal.Core.Contracts;
using Tapal.Platform;
using Tapal.Providers.OAuth;

namespace Tapal.UnitTests;

public sealed class Wave53OAuthDavAndTransitionCustodyUnitTests
{
    private static readonly DateTimeOffset FixedNow = new(2026, 12, 24, 0, 0, 0, TimeSpan.Zero);

    private static readonly string[] GmailScopes =
    [
        "https://www.googleapis.com/auth/gmail.modify",
        "https://www.googleapis.com/auth/gmail.send"
    ];

    [Fact]
    public async Task OAuth_transport_hardening_rejects_non_https_userinfo_custom_ports_and_redirects_L1898()
    {
        using var hardenedClient = OAuthProtocolCustodyPolicy.CreateHardenedTokenHttpClient();
        Assert.NotNull(hardenedClient);

        Assert.False(OAuthProtocolCustodyPolicy.TryValidateTokenEndpointUri(null, out var nullReason));
        Assert.Equal("token_endpoint_not_absolute", nullReason);

        Assert.False(OAuthProtocolCustodyPolicy.TryValidateTokenEndpointUri(
            new Uri("/token", UriKind.Relative), out var relativeReason));
        Assert.Equal("token_endpoint_not_absolute", relativeReason);

        Assert.False(OAuthProtocolCustodyPolicy.TryValidateTokenEndpointUri(
            new Uri("http://oauth2.googleapis.com/token"), out var httpReason));
        Assert.Equal("token_endpoint_requires_https", httpReason);

        Assert.False(OAuthProtocolCustodyPolicy.TryValidateTokenEndpointUri(
            new Uri("https://user:secret@oauth2.googleapis.com/token"), out var userInfoReason));
        Assert.Equal("token_endpoint_forbids_userinfo", userInfoReason);

        Assert.False(OAuthProtocolCustodyPolicy.TryValidateTokenEndpointUri(
            new Uri("https://oauth2.googleapis.com:8443/token"), out var portReason));
        Assert.Equal("token_endpoint_requires_default_port_and_host", portReason);

        Assert.True(OAuthProtocolCustodyPolicy.TryValidateTokenEndpointUri(
            new Uri("https://oauth2.googleapis.com/token"), out var okReason));
        Assert.Null(okReason);

        foreach (var redirectCode in new[]
        {
            HttpStatusCode.MovedPermanently,
            HttpStatusCode.Found,
            HttpStatusCode.TemporaryRedirect,
            HttpStatusCode.PermanentRedirect
        })
        {
            using var redirectResponse = new HttpResponseMessage(redirectCode);
            Assert.False(OAuthProtocolCustodyPolicy.IsNonRedirectingResponse(redirectResponse, out var redirectReason));
            Assert.Equal($"token_endpoint_redirect_rejected_{(int)redirectCode}", redirectReason);
        }

        using (var okResponse = new HttpResponseMessage(HttpStatusCode.OK))
        {
            Assert.True(OAuthProtocolCustodyPolicy.IsNonRedirectingResponse(okResponse, out var none));
            Assert.Null(none);
        }

        // AuthorizeAsync must refuse non-HTTPS TokenEndpoint before any HTTP request executes.
        var secretStore = new InMemorySecretStore();
        var insecureRegistration = CreateGmailRegistration(new Uri("http://insecure.example.test/token"));
        var registrations = new MutableRegistrationSource(insecureRegistration);
        var handler = new RecordingHandler(_ => JsonResponse(HttpStatusCode.OK, "{}"));
        using var httpClient = new HttpClient(handler);
        var timeProvider = new FixedTimeProvider(FixedNow);
        var browser = new FakeBrowserLauncher();
        var receiver = new FakeLoopbackReceiver(browser, state => new OAuthCallbackResult("code-1", state, null, null));
        var tokenProvider = new OAuthAccessTokenProvider(httpClient, secretStore, registrations, timeProvider);
        var authService = new OAuthAuthorizationService(httpClient, registrations, browser, receiver, tokenProvider);

        var insecureAuth = await authService.AuthorizeAsync(
            new OAuthAuthorizationRequest("gmail", "reader@gmail.test", GmailScopes, "cred-w53"),
            CancellationToken.None);
        Assert.False(insecureAuth.Succeeded);
        Assert.Contains("configuration needs attention", insecureAuth.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(handler.RequestUris);
        Assert.Null(await secretStore.ReadAsync("cred-w53", CancellationToken.None));

        // 302 redirect on token endpoint must never follow or store tokens.
        var redirectHandler = new RecordingHandler(_ =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.Found);
            resp.Headers.Location = new Uri("https://attacker.example.test/steal");
            return resp;
        });
        registrations.Update(CreateGmailRegistration(new Uri("https://accounts.example.test/token")));
        using var redirectHttp = new HttpClient(redirectHandler);
        var redirectTokenProvider = new OAuthAccessTokenProvider(redirectHttp, secretStore, registrations, timeProvider);
        var redirectAuthService = new OAuthAuthorizationService(
            redirectHttp, registrations, browser, receiver, redirectTokenProvider);

        var redirectedAuth = await redirectAuthService.AuthorizeAsync(
            new OAuthAuthorizationRequest("gmail", "reader@gmail.test", GmailScopes, "cred-w53-redirect"),
            CancellationToken.None);
        Assert.False(redirectedAuth.Succeeded);
        Assert.Single(redirectHandler.RequestUris);
        Assert.Null(await secretStore.ReadAsync("cred-w53-redirect", CancellationToken.None));

        // Store a short-lived credential via HTTPS exchange, then switch registration to http:// and advance time:
        // refresh path in OAuthAccessTokenProvider must throw OAuthConfigurationException with zero outbound traffic.
        var refreshHandler = new RecordingHandler(_ => JsonResponse(
            HttpStatusCode.OK,
            JsonSerializer.Serialize(new
            {
                access_token = "short-lived-access",
                refresh_token = "refresh-token-w53",
                expires_in = 10,
                token_type = "Bearer",
                scope = string.Join(' ', GmailScopes)
            })));
        using var refreshHttp = new HttpClient(refreshHandler);
        var refreshProvider = new OAuthAccessTokenProvider(refreshHttp, secretStore, registrations, timeProvider);
        var refreshAuthService = new OAuthAuthorizationService(
            refreshHttp, registrations, browser, receiver, refreshProvider);

        var seeded = await refreshAuthService.AuthorizeAsync(
            new OAuthAuthorizationRequest("gmail", "reader@gmail.test", GmailScopes, "cred-w53-refresh"),
            CancellationToken.None);
        Assert.True(seeded.Succeeded);
        Assert.Single(refreshHandler.RequestUris);

        registrations.Update(insecureRegistration);
        timeProvider.Advance(TimeSpan.FromMinutes(10));
        await Assert.ThrowsAsync<OAuthConfigurationException>(() =>
            refreshProvider.GetAccessTokenAsync("gmail", "cred-w53-refresh", CancellationToken.None));
        Assert.Single(refreshHandler.RequestUris);
    }

    [Fact]
    public void OAuth_id_token_claims_userinfo_corroboration_and_granted_scopes_enforced_L1898()
    {
        var now = FixedNow;

        var singleAud = OAuthProtocolCustodyPolicy.ValidateIdTokenClaims(
            audience: "client-123",
            audiences: null,
            authorizedPartyAzp: null,
            expectedClientId: "client-123",
            issuedAtUtc: now.AddMinutes(-1),
            notBeforeUtc: now.AddMinutes(-1),
            expiresAtUtc: now.AddMinutes(30),
            utcNow: now);
        Assert.True(singleAud.IsValid);
        Assert.Equal("client-123", singleAud.ResolvedClientAudience);

        var multiNoAzp = OAuthProtocolCustodyPolicy.ValidateIdTokenClaims(
            audience: null,
            audiences: ["client-123", "other-resource"],
            authorizedPartyAzp: null,
            expectedClientId: "client-123",
            issuedAtUtc: now,
            notBeforeUtc: now,
            expiresAtUtc: now.AddMinutes(30),
            utcNow: now);
        Assert.False(multiNoAzp.IsValid);
        Assert.Equal("id_token_azp_required_and_must_match_client_id", multiNoAzp.RefusalReason);

        var multiWrongAzp = OAuthProtocolCustodyPolicy.ValidateIdTokenClaims(
            audience: null,
            audiences: ["client-123", "other-resource"],
            authorizedPartyAzp: "wrong-azp",
            expectedClientId: "client-123",
            issuedAtUtc: now,
            notBeforeUtc: now,
            expiresAtUtc: now.AddMinutes(30),
            utcNow: now);
        Assert.False(multiWrongAzp.IsValid);
        Assert.Equal("id_token_azp_required_and_must_match_client_id", multiWrongAzp.RefusalReason);

        var singleWrongAzp = OAuthProtocolCustodyPolicy.ValidateIdTokenClaims(
            audience: "client-123",
            audiences: null,
            authorizedPartyAzp: "other-azp",
            expectedClientId: "client-123",
            issuedAtUtc: now,
            notBeforeUtc: now,
            expiresAtUtc: now.AddMinutes(30),
            utcNow: now);
        Assert.False(singleWrongAzp.IsValid);
        Assert.Equal("id_token_azp_mismatch", singleWrongAzp.RefusalReason);

        var multiValidAzp = OAuthProtocolCustodyPolicy.ValidateIdTokenClaims(
            audience: null,
            audiences: ["client-123", "other-resource"],
            authorizedPartyAzp: "client-123",
            expectedClientId: "client-123",
            issuedAtUtc: now,
            notBeforeUtc: now,
            expiresAtUtc: now.AddMinutes(30),
            utcNow: now);
        Assert.True(multiValidAzp.IsValid);

        var expiredBeyondSkew = OAuthProtocolCustodyPolicy.ValidateIdTokenClaims(
            "client-123", null, null, "client-123",
            now.AddHours(-1), now.AddHours(-1), now.AddMinutes(-6), now);
        Assert.False(expiredBeyondSkew.IsValid);
        Assert.Equal("id_token_expired", expiredBeyondSkew.RefusalReason);

        var expiredWithinSkew = OAuthProtocolCustodyPolicy.ValidateIdTokenClaims(
            "client-123", null, null, "client-123",
            now.AddHours(-1), now.AddHours(-1), now.AddMinutes(-4), now);
        Assert.True(expiredWithinSkew.IsValid);

        var futureNbf = OAuthProtocolCustodyPolicy.ValidateIdTokenClaims(
            "client-123", null, null, "client-123",
            now, now.AddMinutes(10), now.AddHours(1), now);
        Assert.False(futureNbf.IsValid);
        Assert.Equal("id_token_not_yet_valid", futureNbf.RefusalReason);

        var futureIat = OAuthProtocolCustodyPolicy.ValidateIdTokenClaims(
            "client-123", null, null, "client-123",
            now.AddMinutes(10), now, now.AddHours(1), now);
        Assert.False(futureIat.IsValid);
        Assert.Equal("id_token_issued_in_future", futureIat.RefusalReason);

        // UserInfo / Graph /me corroboration.
        var okUserInfo = OAuthProtocolCustodyPolicy.CorroboratePrincipalWithUserInfo(
            "oid-1234", "alice@company.example", "OID-1234", "Alice@Company.Example");
        Assert.True(okUserInfo.IsCorroborated);

        Assert.Equal(
            "userinfo_subject_or_oid_mismatch",
            OAuthProtocolCustodyPolicy.CorroboratePrincipalWithUserInfo(
                "oid-1234", "alice@company.example", "oid-other", "alice@company.example").RefusalReason);
        Assert.Equal(
            "userinfo_email_mismatch",
            OAuthProtocolCustodyPolicy.CorroboratePrincipalWithUserInfo(
                "oid-1234", "alice@company.example", "oid-1234", "mallory@company.example").RefusalReason);
        Assert.Equal(
            "userinfo_missing_subject_or_oid",
            OAuthProtocolCustodyPolicy.CorroboratePrincipalWithUserInfo(
                "oid-1234", "alice@company.example", null, "alice@company.example").RefusalReason);

        // Provider-returned granted scopes: never silently treat missing/empty returned scopes as sufficient.
        Assert.Equal(
            "provider_returned_scopes_missing",
            OAuthProtocolCustodyPolicy.EvaluateGrantedScopes(GmailScopes, null).RefusalReason);
        Assert.Equal(
            "provider_returned_scopes_missing",
            OAuthProtocolCustodyPolicy.EvaluateGrantedScopes(GmailScopes, []).RefusalReason);

        var narrowed = OAuthProtocolCustodyPolicy.EvaluateGrantedScopes(GmailScopes, [GmailScopes[0]]);
        Assert.False(narrowed.IsAdmitted);
        Assert.Equal($"missing_required_scope:{GmailScopes[1]}", narrowed.RefusalReason);

        var fullGrant = OAuthProtocolCustodyPolicy.EvaluateGrantedScopes(
            GmailScopes,
            [GmailScopes[1], GmailScopes[0], "openid"]);
        Assert.True(fullGrant.IsAdmitted);
        Assert.Equal([GmailScopes[0], GmailScopes[1], "openid"], fullGrant.GrantedScopes);
    }

    [Fact]
    public async Task Loopback_receiver_rejects_non_get_and_wrong_path_with_no_store_and_accepts_valid_callback_L1898()
    {
        // (a) Verify TcpOAuthLoopbackReceiver binds a loopback callback URI and disposes cleanly.
        var receiver = new TcpOAuthLoopbackReceiver();
        Uri boundRedirectUri;
        await using (var session = await receiver.StartAsync(CancellationToken.None))
        {
            boundRedirectUri = session.RedirectUri;
            Assert.Equal("http", boundRedirectUri.Scheme);
            Assert.Equal("127.0.0.1", boundRedirectUri.Host);
            Assert.Equal("/oauth/callback/", boundRedirectUri.AbsolutePath);
            Assert.True(boundRedirectUri.Port > 0);
        }

        var hostHeader = $"{boundRedirectUri.Host}:{boundRedirectUri.Port}";

        // (b) Exercise RunCallbackStreamLoopAsync directly over in-memory duplex streams:
        // rejects POST, wrong path, and wrong state with HTTP 400 + Cache-Control: no-store,
        // keeps session alive, then accepts valid GET with expected state and returns 200 OK.
        var responseStreams = new List<MemoryStream>();
        var rawRequests = new[]
        {
            $"POST /oauth/callback/ HTTP/1.1\r\nHost: {hostHeader}\r\n\r\n",
            $"GET /wrong/path?code=bad&state=ok-state HTTP/1.1\r\nHost: {hostHeader}\r\n\r\n",
            $"GET /oauth/callback/?code=bad&state=wrong-state HTTP/1.1\r\nHost: {hostHeader}\r\n\r\n",
            $"GET /oauth/callback/?code=ok-code&state=ok-state HTTP/1.1\r\nHost: {hostHeader}\r\n\r\n"
        };
        var idx = 0;

        var callback = await TcpOAuthLoopbackReceiver.RunCallbackStreamLoopAsync(
            boundRedirectUri,
            _ =>
            {
                var reqStream = new MemoryStream(Encoding.ASCII.GetBytes(rawRequests[idx++]));
                var respStream = new MemoryStream();
                responseStreams.Add(respStream);
                return Task.FromResult<(bool IsLoopback, Stream? Stream, IDisposable? Lease)>(
                    (true, new DuplexTestStream(reqStream, respStream), null));
            },
            expectedState: "ok-state",
            maxRejectedConnections: 64,
            maxRejectionWindow: TimeSpan.FromSeconds(30),
            perConnectionTimeout: TimeSpan.FromSeconds(2),
            CancellationToken.None);

        Assert.Equal("ok-code", callback.Code);
        Assert.Equal("ok-state", callback.State);
        Assert.Equal(4, responseStreams.Count);

        for (var i = 0; i < 3; i++)
        {
            var rejectedText = Encoding.UTF8.GetString(responseStreams[i].ToArray());
            Assert.StartsWith("HTTP/1.1 400 Bad Request\r\n", rejectedText, StringComparison.Ordinal);
            Assert.Contains("Cache-Control: no-store", rejectedText, StringComparison.OrdinalIgnoreCase);
        }

        var acceptedText = Encoding.UTF8.GetString(responseStreams[3].ToArray());
        Assert.StartsWith("HTTP/1.1 200 OK\r\n", acceptedText, StringComparison.Ordinal);
        Assert.Contains("Cache-Control: no-store", acceptedText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Return to Tapal", acceptedText, StringComparison.Ordinal);

        // (c) maxRejectedConnections budget exhaustion refuses further attempts cleanly.
        var capError = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            TcpOAuthLoopbackReceiver.RunCallbackStreamLoopAsync(
                boundRedirectUri,
                _ => Task.FromResult<(bool IsLoopback, Stream? Stream, IDisposable? Lease)>((
                    true,
                    new DuplexTestStream(
                        new MemoryStream(Encoding.ASCII.GetBytes($"POST /oauth/callback/ HTTP/1.1\r\nHost: {hostHeader}\r\n\r\n")),
                        new MemoryStream()),
                    null)),
                expectedState: "ok-state",
                maxRejectedConnections: 2,
                maxRejectionWindow: TimeSpan.FromSeconds(30),
                perConnectionTimeout: TimeSpan.FromSeconds(2),
                CancellationToken.None));
        Assert.Contains("too many invalid callback requests", capError.Message, StringComparison.OrdinalIgnoreCase);

        // (d) Cumulative maxRejectionWindow exhaustion aborts on next probe once elapsed >= budget.
        var probeCount = 0;
        var windowError = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            TcpOAuthLoopbackReceiver.RunCallbackStreamLoopAsync(
                boundRedirectUri,
                async ct =>
                {
                    if (Interlocked.Increment(ref probeCount) >= 2)
                    {
                        await Task.Delay(60, ct);
                    }
                    return (
                        true,
                        new DuplexTestStream(
                            new MemoryStream(Encoding.ASCII.GetBytes($"GET /wrong/path HTTP/1.1\r\nHost: {hostHeader}\r\n\r\n")),
                            new MemoryStream()),
                        null);
                },
                expectedState: "ok-state",
                maxRejectedConnections: 64,
                maxRejectionWindow: TimeSpan.FromMilliseconds(40),
                perConnectionTimeout: TimeSpan.FromSeconds(2),
                CancellationToken.None));
        Assert.Contains("too many invalid callback requests", windowError.Message, StringComparison.OrdinalIgnoreCase);
        Assert.InRange(probeCount, 1, 3);
    }

    private sealed class DuplexTestStream(MemoryStream input, MemoryStream output) : Stream
    {
        public override bool CanRead => input.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => output.CanWrite;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => output.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) => output.FlushAsync(cancellationToken);
        public override int Read(byte[] buffer, int offset, int count) => input.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            input.ReadAsync(buffer, cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => output.Write(buffer, offset, count);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            output.WriteAsync(buffer, cancellationToken);
    }

    [Fact]
    public void Architecture_docs_record_explicit_dav_disposition_and_credential_transition_matrix_L1667_L1826()
    {
        var root = LocateRepoRoot();

        var davDoc = File.ReadAllText(Path.Combine(root, "docs", "architecture", "dav-capability-disposition.md"));
        Assert.Contains("Unavailable", davDoc, StringComparison.Ordinal);
        Assert.Contains("TapalDavCapabilityRoutePolicy", davDoc, StringComparison.Ordinal);
        Assert.Contains("account_incarnation_id", davDoc, StringComparison.Ordinal);
        Assert.Contains("L1668", davDoc, StringComparison.Ordinal);

        var transitionDoc = File.ReadAllText(
            Path.Combine(root, "docs", "architecture", "credential-selection-transition-matrix.md"));
        foreach (var route in new[]
        {
            "InitialSelection",
            "ReconnectSameIdentity",
            "ProfileOrAuthChange",
            "UsernameOrPrincipalChange",
            "AccountRecreation",
            "MergeRoute"
        })
        {
            Assert.Contains(route, transitionDoc, StringComparison.Ordinal);
        }
        Assert.Contains("merge_route_unsupported_without_prior_anchor", transitionDoc, StringComparison.Ordinal);
    }

    private static OAuthProviderRegistration CreateGmailRegistration(Uri tokenEndpoint) =>
        new(
            "gmail",
            "Google",
            "test-client.apps.googleusercontent.com",
            new Uri("https://accounts.example.test/authorize"),
            tokenEndpoint,
            new Uri("https://accounts.example.test/revoke"),
            new HashSet<string>(GmailScopes, StringComparer.Ordinal),
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["access_type"] = "offline",
                ["prompt"] = "consent"
            },
            true);

    private static HttpResponseMessage JsonResponse(HttpStatusCode statusCode, string json) =>
        new(statusCode)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

    private static string LocateRepoRoot()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null)
        {
            if (File.Exists(Path.Combine(current.FullName, "Tapal.slnx")))
            {
                return current.FullName;
            }
            current = current.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate Tapal.slnx.");
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset current = now;
        public void Advance(TimeSpan delta) => current = current.Add(delta);
        public override DateTimeOffset GetUtcNow() => current;
    }

    private sealed class InMemorySecretStore : ISecretStore
    {
        private readonly ConcurrentDictionary<string, string> secrets = new(StringComparer.Ordinal);

        public Task SaveAsync(string name, string secret, CancellationToken cancellationToken)
        {
            secrets[name] = secret;
            return Task.CompletedTask;
        }

        public Task<string?> ReadAsync(string name, CancellationToken cancellationToken) =>
            Task.FromResult(secrets.TryGetValue(name, out var value) ? value : null);

        public Task DeleteAsync(string name, CancellationToken cancellationToken)
        {
            secrets.TryRemove(name, out _);
            return Task.CompletedTask;
        }
    }

    private sealed class MutableRegistrationSource(OAuthProviderRegistration initial) : IOAuthProviderRegistrationSource
    {
        private OAuthProviderRegistration current = initial;
        public void Update(OAuthProviderRegistration updated) => current = updated;

        public bool TryGetRegistration(string providerId, out OAuthProviderRegistration registration)
        {
            if (string.Equals(providerId, current.ProviderId, StringComparison.Ordinal))
            {
                registration = current;
                return true;
            }

            registration = default!;
            return false;
        }
    }

    private sealed class FakeBrowserLauncher : IOAuthBrowserLauncher
    {
        public Uri? LastAuthorizationUri { get; private set; }

        public Task OpenAsync(Uri authorizationUri, CancellationToken cancellationToken)
        {
            LastAuthorizationUri = authorizationUri;
            return Task.CompletedTask;
        }
    }

    private sealed class FakeLoopbackReceiver(
        FakeBrowserLauncher browser,
        Func<string, OAuthCallbackResult> callbackFactory) : IOAuthLoopbackReceiver
    {
        public Task<IOAuthLoopbackSession> StartAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IOAuthLoopbackSession>(new Session(browser, callbackFactory));

        private sealed class Session(
            FakeBrowserLauncher browser,
            Func<string, OAuthCallbackResult> callbackFactory) : IOAuthLoopbackSession
        {
            public Uri RedirectUri { get; } = new("http://127.0.0.1:49154/oauth/callback/");

            public Task<OAuthCallbackResult> WaitForCallbackAsync(CancellationToken cancellationToken)
            {
                var uri = browser.LastAuthorizationUri
                    ?? throw new InvalidOperationException("Browser was not opened before callback wait.");
                var state = string.Empty;
                foreach (var pair in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
                {
                    var eq = pair.IndexOf('=');
                    if (eq > 0 && pair[..eq] == "state")
                    {
                        state = Uri.UnescapeDataString(pair[(eq + 1)..]);
                        break;
                    }
                }
                return Task.FromResult(callbackFactory(state));
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class RecordingHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        public List<Uri?> RequestUris { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            RequestUris.Add(request.RequestUri);
            return Task.FromResult(responder(request));
        }
    }
}
