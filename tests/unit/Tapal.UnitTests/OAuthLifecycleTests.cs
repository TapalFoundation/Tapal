using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Tapal.Core.Contracts;
using Tapal.Platform;
using Tapal.Providers.OAuth;

namespace Tapal.UnitTests;

public sealed class OAuthLifecycleTests
{
    private static readonly DateTimeOffset Now = new(2026, 7, 11, 0, 0, 0, TimeSpan.Zero);
    private static readonly string[] GmailScopes =
    [
        "https://www.googleapis.com/auth/gmail.modify",
        "https://www.googleapis.com/auth/gmail.send"
    ];

    [Fact]
    public async Task Authorization_uses_pkce_validates_state_and_stores_tokens_separately()
    {
        var secretStore = new InMemorySecretStore();
        var registration = GmailRegistration();
        var registrations = new FakeRegistrationSource(registration);
        var handler = new RecordingHandler(_ => JsonResponse(
            HttpStatusCode.OK,
            """
            {
              "access_token": "access-value",
              "refresh_token": "refresh-value",
              "expires_in": 3600,
              "token_type": "Bearer",
              "scope": "https://www.googleapis.com/auth/gmail.modify https://www.googleapis.com/auth/gmail.send"
            }
            """));
        var browser = new FakeBrowserLauncher();
        var receiver = new FakeLoopbackReceiver(browser, state => new OAuthCallbackResult("authorization-code", state, null, null));
        var httpClient = new HttpClient(handler);
        var tokenProvider = new OAuthAccessTokenProvider(httpClient, secretStore, registrations, new FixedTimeProvider(Now));
        var service = new OAuthAuthorizationService(httpClient, registrations, browser, receiver, tokenProvider);

        var result = await service.AuthorizeAsync(
            new OAuthAuthorizationRequest(
                "gmail",
                "reader@gmail.com",
                GmailScopes,
                "mail.account.test.oauth"),
            CancellationToken.None);

        Assert.True(result.Succeeded, result.ErrorMessage);
        Assert.Equal("mail.account.test.oauth", result.AccessTokenSecretName);
        Assert.Equal("mail.account.test.oauth.refresh", result.RefreshTokenSecretName);
        Assert.Equal("access-value", await secretStore.ReadAsync("mail.account.test.oauth", CancellationToken.None));
        Assert.Equal("refresh-value", await secretStore.ReadAsync("mail.account.test.oauth.refresh", CancellationToken.None));
        Assert.NotNull(await secretStore.ReadAsync("mail.account.test.oauth.metadata", CancellationToken.None));
        var observedScopes = await tokenProvider.ObserveAccessTokenScopesAsync(
            "gmail", "mail.account.test.oauth", "access-value", CancellationToken.None);
        Assert.True(observedScopes.IsProviderReportedForExactToken);
        Assert.Equal(GmailScopes.Order(StringComparer.Ordinal), observedScopes.ReportedScopes);

        Assert.NotNull(browser.AuthorizationUri);
        var authorizationUri = browser.AuthorizationUri!;
        var authorizationQuery = ParseForm(authorizationUri.Query.TrimStart('?'));
        Assert.Equal("code", authorizationQuery["response_type"]);
        Assert.Equal("S256", authorizationQuery["code_challenge_method"]);
        Assert.True(authorizationQuery["code_challenge"].Length >= 43);
        Assert.True(authorizationQuery["state"].Length >= 43);
        Assert.Equal("reader@gmail.com", authorizationQuery["login_hint"]);
        Assert.Equal("offline", authorizationQuery["access_type"]);
        Assert.Equal("consent", authorizationQuery["prompt"]);

        var tokenRequest = Assert.Single(handler.Requests);
        Assert.Equal(registration.TokenEndpoint, tokenRequest.Uri);
        var tokenForm = ParseForm(tokenRequest.Body);
        Assert.Equal("authorization_code", tokenForm["grant_type"]);
        Assert.Equal("authorization-code", tokenForm["code"]);
        Assert.True(tokenForm["code_verifier"].Length >= 43);
        Assert.Equal(receiver.RedirectUri.AbsoluteUri, tokenForm["redirect_uri"]);
        Assert.DoesNotContain("client_secret", tokenForm.Keys);
        Assert.DoesNotContain("access-value", tokenRequest.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("refresh-value", tokenRequest.Body, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(1, true)]
    [InlineData(2, false)]
    [InlineData(2, true)]
    [InlineData(3, false)]
    [InlineData(3, true)]
    [InlineData(4, false)]
    [InlineData(4, true)]
    public async Task Same_name_reconsent_with_identical_token_never_reuses_old_report_after_tuple_reload(
        int failWrite, bool persistBeforeFailure)
    {
        var secrets = new OAuthScopeWriteFaultStore();
        await SaveCredentialAsync(secrets, "credential", "old-token", "old-refresh", Now.AddHours(1));
        var previous = JsonSerializer.Deserialize<OAuthTokenMetadata>(
            (await secrets.ReadAsync("credential.metadata", CancellationToken.None))!)!;
        await secrets.SaveAsync("credential.metadata", JsonSerializer.Serialize(previous with
        {
            ReportedScopeAccessTokenSha256 = Convert.ToHexString(
                SHA256.HashData(Encoding.UTF8.GetBytes("old-token"))).ToLowerInvariant()
        }), CancellationToken.None);
        secrets.Arm(failWrite, persistBeforeFailure);
        var registrations = new FakeRegistrationSource(GmailRegistration());
        using var handler = new RecordingHandler(async (_, _) =>
        {
            var atEntry = JsonSerializer.Deserialize<OAuthTokenMetadata>(
                (await secrets.ReadAsync("credential.metadata", CancellationToken.None))!);
            Assert.Null(atEntry!.ReportedScopeAccessTokenSha256);
            return JsonResponse(HttpStatusCode.OK, JsonSerializer.Serialize(new
            {
                access_token = "old-token", refresh_token = "new-refresh", expires_in = 3600,
                token_type = "Bearer", scope = GmailScopes[1]
            }));
        });
        using var http = new HttpClient(handler);
        var browser = new FakeBrowserLauncher();
        var receiver = new FakeLoopbackReceiver(browser,
            state => new OAuthCallbackResult("authorization-code", state, null, null));
        var owner = new OAuthAccessTokenProvider(http, secrets, registrations, new FixedTimeProvider(Now));
        var service = new OAuthAuthorizationService(http, registrations, browser, receiver, owner);
        var failure = await Assert.ThrowsAsync<IOException>(() => service.AuthorizeAsync(
            new OAuthAuthorizationRequest("gmail", "reader@gmail.com", GmailScopes, "credential"),
            CancellationToken.None));
        Assert.Same(secrets.OriginalFailure, failure);
        Assert.Equal(failWrite == 1 ? 0 : 1, handler.Requests.Count);
        Assert.Equal("credential.metadata", secrets.AttemptedWrites[0]);

        var freshOwner = new OAuthAccessTokenProvider(http, await secrets.ReloadAsync(),
            registrations, new FixedTimeProvider(Now));
        Assert.Equal("old-token", await freshOwner.GetAccessTokenAsync("gmail", "credential", CancellationToken.None));
        var observed = await freshOwner.ObserveAccessTokenScopesAsync(
            "gmail", "credential", "old-token", CancellationToken.None);
        var retainedOldReport = failWrite == 1 && !persistBeforeFailure;
        var storedNewReport = failWrite == 4 && persistBeforeFailure;
        Assert.Equal(retainedOldReport || storedNewReport, observed.IsProviderReportedForExactToken);
        string[] expectedScopes = retainedOldReport ? GmailScopes : storedNewReport ? [GmailScopes[1]] : [];
        Assert.Equal(expectedScopes, observed.ReportedScopes);
        Assert.Equal(failWrite == 1 ? 0 : 1, handler.Requests.Count);
    }

    [Fact]
    public async Task Authorization_blocks_unexpected_scopes_before_opening_browser()
    {
        var harness = AuthorizationHarness();

        var result = await harness.Service.AuthorizeAsync(
            new OAuthAuthorizationRequest(
                "gmail",
                "reader@gmail.com",
                ["https://www.googleapis.com/auth/drive"],
                "mail.account.test.oauth"),
            CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Contains("blocked", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Null(harness.Browser.AuthorizationUri);
        Assert.Empty(harness.Handler.Requests);
    }

    [Fact]
    public async Task Authorization_rejects_state_mismatch_without_exchanging_or_storing_tokens()
    {
        var secretStore = new InMemorySecretStore();
        var registration = GmailRegistration();
        var registrations = new FakeRegistrationSource(registration);
        var browser = new FakeBrowserLauncher();
        var receiver = new FakeLoopbackReceiver(browser, _ => new OAuthCallbackResult("code", "attacker-state", null, null));
        var handler = new RecordingHandler(_ => JsonResponse(HttpStatusCode.OK, "{}"));
        var httpClient = new HttpClient(handler);
        var tokenProvider = new OAuthAccessTokenProvider(httpClient, secretStore, registrations);
        var service = new OAuthAuthorizationService(httpClient, registrations, browser, receiver, tokenProvider);

        var result = await service.AuthorizeAsync(
            new OAuthAuthorizationRequest("gmail", "reader@gmail.com", GmailScopes, "mail.account.test.oauth"),
            CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Contains("invalid state", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(handler.Requests);
        Assert.Null(await secretStore.ReadAsync("mail.account.test.oauth", CancellationToken.None));
        Assert.Null(await secretStore.ReadAsync("mail.account.test.oauth.refresh", CancellationToken.None));
    }

    [Fact]
    public async Task Access_token_provider_preserves_legacy_raw_tokens_without_refresh_metadata()
    {
        var secretStore = new InMemorySecretStore();
        await secretStore.SaveAsync("legacy", "legacy-access-token", CancellationToken.None);
        var handler = new RecordingHandler(_ => JsonResponse(HttpStatusCode.InternalServerError, "{}"));
        var provider = new OAuthAccessTokenProvider(
            new HttpClient(handler),
            secretStore,
            new FakeRegistrationSource(GmailRegistration()),
            new FixedTimeProvider(Now));

        var token = await provider.GetAccessTokenAsync("gmail", "legacy", CancellationToken.None);

        Assert.Equal("legacy-access-token", token);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Expired_access_token_refreshes_once_for_concurrent_callers_and_rotates_secrets()
    {
        var secretStore = new InMemorySecretStore();
        await SaveExpiredCredentialAsync(secretStore, "credential", "old-access", "old-refresh");
        var requestCount = 0;
        var handler = new RecordingHandler(async (_, cancellationToken) =>
        {
            Interlocked.Increment(ref requestCount);
            await Task.Delay(40, cancellationToken);
            return JsonResponse(
                HttpStatusCode.OK,
                """
                {
                  "access_token": "new-access",
                  "refresh_token": "new-refresh",
                  "expires_in": 3600,
                  "token_type": "Bearer",
                  "scope": "https://www.googleapis.com/auth/gmail.modify https://www.googleapis.com/auth/gmail.send"
                }
                """);
        });
        var provider = new OAuthAccessTokenProvider(
            new HttpClient(handler),
            secretStore,
            new FakeRegistrationSource(GmailRegistration()),
            new FixedTimeProvider(Now));

        var tokens = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ =>
            provider.GetAccessTokenAsync("gmail", "credential", CancellationToken.None)));

        Assert.All(tokens, token => Assert.Equal("new-access", token));
        Assert.Equal(1, requestCount);
        Assert.Equal("new-access", await secretStore.ReadAsync("credential", CancellationToken.None));
        Assert.Equal("new-refresh", await secretStore.ReadAsync("credential.refresh", CancellationToken.None));
        var refreshForm = ParseForm(Assert.Single(handler.Requests).Body);
        Assert.Equal("refresh_token", refreshForm["grant_type"]);
        Assert.Equal("old-refresh", refreshForm["refresh_token"]);
        Assert.DoesNotContain("client_secret", refreshForm.Keys);
    }

    [Fact]
    public async Task Provider_rejected_unexpired_token_forces_one_coalesced_refresh()
    {
        var secretStore = new InMemorySecretStore();
        await SaveCredentialAsync(
            secretStore,
            "credential",
            "provider-rejected-access",
            "refresh-value",
            Now.AddMinutes(30));
        var requestCount = 0;
        var handler = new RecordingHandler(async (_, cancellationToken) =>
        {
            Interlocked.Increment(ref requestCount);
            await Task.Delay(40, cancellationToken);
            return JsonResponse(
                HttpStatusCode.OK,
                """
                {
                  "access_token": "renewed-access",
                  "expires_in": 3600,
                  "token_type": "Bearer",
                  "scope": "https://www.googleapis.com/auth/gmail.modify https://www.googleapis.com/auth/gmail.send"
                }
                """);
        });
        var provider = new OAuthAccessTokenProvider(
            new HttpClient(handler),
            secretStore,
            new FakeRegistrationSource(GmailRegistration()),
            new FixedTimeProvider(Now));

        var tokens = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ =>
            provider.RefreshRejectedAccessTokenAsync(
                "gmail",
                "credential",
                "provider-rejected-access",
                CancellationToken.None)));

        Assert.All(tokens, token => Assert.Equal("renewed-access", token));
        Assert.Equal(1, requestCount);
        Assert.Equal("renewed-access", await secretStore.ReadAsync("credential", CancellationToken.None));
        Assert.Equal("refresh-value", await secretStore.ReadAsync("credential.refresh", CancellationToken.None));
    }

    [Fact]
    public async Task Invalid_grant_requires_reconnect_without_exposing_provider_response_or_deleting_retry_state()
    {
        var secretStore = new InMemorySecretStore();
        await SaveExpiredCredentialAsync(secretStore, "credential", "old-access", "old-refresh");
        var handler = new RecordingHandler(_ => JsonResponse(
            HttpStatusCode.BadRequest,
            """
            {
              "error": "invalid_grant",
              "error_description": "private provider transcript with tenant and token details"
            }
            """));
        var provider = new OAuthAccessTokenProvider(
            new HttpClient(handler),
            secretStore,
            new FakeRegistrationSource(GmailRegistration()),
            new FixedTimeProvider(Now));

        var exception = await Assert.ThrowsAsync<OAuthReconnectRequiredException>(() =>
            provider.GetAccessTokenAsync("gmail", "credential", CancellationToken.None));

        Assert.Contains("expired or was revoked", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("private provider transcript", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("old-access", await secretStore.ReadAsync("credential", CancellationToken.None));
        Assert.Equal("old-refresh", await secretStore.ReadAsync("credential.refresh", CancellationToken.None));
    }

    [Fact]
    public async Task Google_revocation_requires_exclusive_ownership_and_retains_local_secrets()
    {
        var secretStore = new InMemorySecretStore();
        await SaveExpiredCredentialAsync(secretStore, "credential", "access", "refresh");
        var handler = new RecordingHandler(_ => JsonResponse(HttpStatusCode.OK, "{}"));
        var provider = new OAuthAccessTokenProvider(
            new HttpClient(handler),
            secretStore,
            new FakeRegistrationSource(GmailRegistration()),
            new FixedTimeProvider(Now));

        var result = await provider.RevokeAsync("gmail", "credential", CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.True(result.RemoteRevocationSupported);
        Assert.False(result.RemoteRevocationCompleted);
        Assert.Contains("exclusive ownership", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("retained", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("access", await secretStore.ReadAsync("credential", CancellationToken.None));
        Assert.Equal("refresh", await secretStore.ReadAsync("credential.refresh", CancellationToken.None));
        Assert.NotNull(await secretStore.ReadAsync("credential.metadata", CancellationToken.None));
    }

    [Fact]
    public async Task Loopback_receiver_accepts_one_local_callback_and_returns_no_store_page()
    {
        var receiver = new TcpOAuthLoopbackReceiver();
        await using var session = await receiver.StartAsync(CancellationToken.None);
        var callbackTask = session.WaitForCallbackAsync(CancellationToken.None);
        using var client = new HttpClient(new System.Net.Http.SocketsHttpHandler { UseProxy = false });

        var response = await client.GetAsync(
            new Uri(session.RedirectUri, "?code=provider-code&state=expected-state"));
        var html = await response.Content.ReadAsStringAsync();
        var callback = await callbackTask;

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("no-store", response.Headers.CacheControl?.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Return to Tapal", html, StringComparison.Ordinal);
        Assert.Equal("provider-code", callback.Code);
        Assert.Equal("expected-state", callback.State);
    }

    private static AuthorizationTestHarness AuthorizationHarness()
    {
        var secretStore = new InMemorySecretStore();
        var registrations = new FakeRegistrationSource(GmailRegistration());
        var handler = new RecordingHandler(_ => JsonResponse(HttpStatusCode.OK, "{}"));
        var browser = new FakeBrowserLauncher();
        var receiver = new FakeLoopbackReceiver(browser, state => new OAuthCallbackResult("code", state, null, null));
        var client = new HttpClient(handler);
        var provider = new OAuthAccessTokenProvider(client, secretStore, registrations);
        return new AuthorizationTestHarness(
            new OAuthAuthorizationService(client, registrations, browser, receiver, provider),
            browser,
            handler);
    }

    private static OAuthProviderRegistration GmailRegistration() =>
        new(
            "gmail",
            "Google",
            "test-client.apps.googleusercontent.com",
            new Uri("https://accounts.example.test/authorize"),
            new Uri("https://accounts.example.test/token"),
            new Uri("https://accounts.example.test/revoke"),
            new HashSet<string>(GmailScopes, StringComparer.Ordinal),
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["access_type"] = "offline",
                ["include_granted_scopes"] = "true",
                ["prompt"] = "consent"
            },
            true);

    private static async Task SaveExpiredCredentialAsync(
        ISecretStore secretStore,
        string name,
        string accessToken,
        string refreshToken) =>
        await SaveCredentialAsync(
            secretStore,
            name,
            accessToken,
            refreshToken,
            Now.AddMinutes(-1));

    private static async Task SaveCredentialAsync(
        ISecretStore secretStore,
        string name,
        string accessToken,
        string refreshToken,
        DateTimeOffset expiresAt)
    {
        await secretStore.SaveAsync(name, accessToken, CancellationToken.None);
        await secretStore.SaveAsync($"{name}.refresh", refreshToken, CancellationToken.None);
        await secretStore.SaveAsync(
            $"{name}.metadata",
            JsonSerializer.Serialize(new OAuthTokenMetadata(
                OAuthTokenMetadata.CurrentFormatVersion,
                "gmail",
                "Bearer",
                expiresAt,
                GmailScopes,
                $"{name}.refresh")),
            CancellationToken.None);
    }

    private static HttpResponseMessage JsonResponse(HttpStatusCode statusCode, string body) =>
        new(statusCode)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };

    private static IReadOnlyDictionary<string, string> ParseForm(string body) =>
        body.Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(pair => pair.Split('=', 2))
            .ToDictionary(
                pair => Decode(pair[0]),
                pair => pair.Length == 2 ? Decode(pair[1]) : string.Empty,
                StringComparer.Ordinal);

    private static string Decode(string value) =>
        Uri.UnescapeDataString(value.Replace('+', ' '));

    private sealed record AuthorizationTestHarness(
        OAuthAuthorizationService Service,
        FakeBrowserLauncher Browser,
        RecordingHandler Handler);

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class FakeRegistrationSource(params OAuthProviderRegistration[] registrations)
        : IOAuthProviderRegistrationSource
    {
        private readonly IReadOnlyDictionary<string, OAuthProviderRegistration> values =
            registrations.ToDictionary(item => item.ProviderId, StringComparer.OrdinalIgnoreCase);

        public bool TryGetRegistration(string providerId, out OAuthProviderRegistration registration) =>
            values.TryGetValue(providerId, out registration!);
    }

    private sealed class FakeBrowserLauncher : IOAuthBrowserLauncher
    {
        private readonly TaskCompletionSource<Uri> opened = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Uri? AuthorizationUri { get; private set; }

        public Task<Uri> Opened => opened.Task;

        public Task OpenAsync(Uri authorizationUri, CancellationToken cancellationToken)
        {
            AuthorizationUri = authorizationUri;
            opened.TrySetResult(authorizationUri);
            return Task.CompletedTask;
        }
    }

    private sealed class FakeLoopbackReceiver(
        FakeBrowserLauncher browser,
        Func<string, OAuthCallbackResult> callbackFactory) : IOAuthLoopbackReceiver
    {
        public Uri RedirectUri { get; } = new("http://127.0.0.1:49152/oauth/callback/");

        public Task<IOAuthLoopbackSession> StartAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IOAuthLoopbackSession>(new Session(RedirectUri, browser, callbackFactory));

        private sealed class Session(
            Uri redirectUri,
            FakeBrowserLauncher browser,
            Func<string, OAuthCallbackResult> callbackFactory) : IOAuthLoopbackSession
        {
            public Uri RedirectUri { get; } = redirectUri;

            public async Task<OAuthCallbackResult> WaitForCallbackAsync(CancellationToken cancellationToken)
            {
                var authorizationUri = await browser.Opened.WaitAsync(cancellationToken);
                var state = ParseForm(authorizationUri.Query.TrimStart('?'))["state"];
                return callbackFactory(state);
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public RecordingHandler(Func<HttpRequestMessage, HttpResponseMessage> responseFactory)
        {
            ResponseFactory = request => responseFactory(request);
        }

        public RecordingHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responseFactory)
        {
            ResponseFactory = request => responseFactory(request, CancellationToken.None).GetAwaiter().GetResult();
            AsyncResponseFactory = responseFactory;
        }

        public Func<HttpRequestMessage, HttpResponseMessage> ResponseFactory { get; set; }

        private Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? AsyncResponseFactory { get; }

        public List<RecordedRequest> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var body = request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add(new RecordedRequest(request.Method, request.RequestUri!, body));
            return AsyncResponseFactory is null
                ? ResponseFactory(request)
                : await AsyncResponseFactory(request, cancellationToken);
        }
    }

    private sealed record RecordedRequest(HttpMethod Method, Uri Uri, string Body);
}
