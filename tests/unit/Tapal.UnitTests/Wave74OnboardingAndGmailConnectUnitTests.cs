// SPDX-License-Identifier: Apache-2.0
// Copyright (c) 2027 Tapal Foundation contributors.

using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Text;
using Tapal.Core.Contracts;
using Tapal.Platform;
using Tapal.Providers.OAuth;

namespace Tapal.UnitTests;

public sealed class Wave74OnboardingAndGmailConnectUnitTests
{
    private static readonly DateTimeOffset FixedNow = new(2027, 1, 2, 0, 0, 0, TimeSpan.Zero);

    private static readonly string[] GmailScopes =
    [
        "https://www.googleapis.com/auth/gmail.modify",
        "https://www.googleapis.com/auth/gmail.send"
    ];

    [Fact]
    public async Task OAuthAuthorizationService_pre_exchange_failures_set_NoLocalCredentialWritten_true()
    {
        var secretStore = new InMemorySecretStore();
        var registrations = new MutableRegistrationSource(null);
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json")
        });
        using var httpClient = new HttpClient(handler);
        var timeProvider = new FixedTimeProvider(FixedNow);
        var browser = new FakeBrowserLauncher();
        var callbackResultFactory = (string state) => new OAuthCallbackResult("code-1", state, null, null);
        var receiver = new FakeLoopbackReceiver(browser, s => callbackResultFactory(s));
        var tokenProvider = new OAuthAccessTokenProvider(httpClient, secretStore, registrations, timeProvider);
        var authService = new OAuthAuthorizationService(httpClient, registrations, browser, receiver, tokenProvider);

        // Case 1: Missing registration ("Secure sign-in is not configured...")
        var missingResult = await authService.AuthorizeAsync(
            new OAuthAuthorizationRequest("gmail", "reader@gmail.com", GmailScopes, "cred-missing"),
            CancellationToken.None);
        Assert.False(missingResult.Succeeded);
        Assert.True(missingResult.NoLocalCredentialWritten);
        Assert.Contains("not configured", missingResult.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(handler.RequestUris);
        Assert.Null(await secretStore.ReadAsync("cred-missing", CancellationToken.None));

        // Case 2: Validation failure (disallowed scope) caught by Validate() prior to browser launch
        registrations.Update(CreateGmailRegistration(new Uri("https://accounts.example.test/token")));
        var invalidResult = await authService.AuthorizeAsync(
            new OAuthAuthorizationRequest("gmail", "reader@gmail.com", ["https://evil.example/scope"], "cred-invalid"),
            CancellationToken.None);
        Assert.False(invalidResult.Succeeded);
        Assert.True(invalidResult.NoLocalCredentialWritten);
        Assert.Empty(handler.RequestUris);
        Assert.Null(await secretStore.ReadAsync("cred-invalid", CancellationToken.None));

        // Case 3: User denied consent / callback error prior to token exchange
        callbackResultFactory = state => new OAuthCallbackResult(string.Empty, state, "access_denied", "Cancelled by user");
        var deniedResult = await authService.AuthorizeAsync(
            new OAuthAuthorizationRequest("gmail", "reader@gmail.com", GmailScopes, "cred-denied"),
            CancellationToken.None);
        Assert.False(deniedResult.Succeeded);
        Assert.True(deniedResult.NoLocalCredentialWritten);
        Assert.Empty(handler.RequestUris);
        Assert.Null(await secretStore.ReadAsync("cred-denied", CancellationToken.None));

        // Case 4: Browser launch throws before token exchange begins
        browser.ThrowOnOpen = new InvalidOperationException("Browser unavailable");
        var browserFailureResult = await authService.AuthorizeAsync(
            new OAuthAuthorizationRequest("gmail", "reader@gmail.com", GmailScopes, "cred-browser"),
            CancellationToken.None);
        Assert.False(browserFailureResult.Succeeded);
        Assert.True(browserFailureResult.NoLocalCredentialWritten);
        Assert.Empty(handler.RequestUris);
        Assert.Null(await secretStore.ReadAsync("cred-browser", CancellationToken.None));
    }

    [Fact]
    public void EnvironmentOAuthProviderRegistrationSource_reports_provider_availability()
    {
        var unconfigured = new EnvironmentOAuthProviderRegistrationSource(_ => null);
        Assert.False(unconfigured.IsProviderConfigured("gmail"));
        Assert.False(unconfigured.IsProviderConfigured("microsoft-graph"));
        Assert.False(((IOAuthProviderAvailability)unconfigured).IsProviderConfigured("gmail"));

        var gmailOnly = new EnvironmentOAuthProviderRegistrationSource(
            name => name == "TAPAL_GMAIL_OAUTH_CLIENT_ID" ? "client-id.apps.googleusercontent.com" : null);
        Assert.True(gmailOnly.IsProviderConfigured("gmail"));
        Assert.False(gmailOnly.IsProviderConfigured("microsoft-graph"));

        var registrations = new MutableRegistrationSource(
            CreateGmailRegistration(new Uri("https://accounts.example.test/token")));
        IOAuthProviderAvailability availability = registrations;
        Assert.True(availability.IsProviderConfigured("gmail"));
        Assert.False(availability.IsProviderConfigured("microsoft-graph"));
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

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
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

    private sealed class MutableRegistrationSource(OAuthProviderRegistration? initial) : IOAuthProviderRegistrationSource
    {
        private OAuthProviderRegistration? current = initial;

        public void Update(OAuthProviderRegistration? updated) => current = updated;

        public bool TryGetRegistration(string providerId, out OAuthProviderRegistration registration)
        {
            if (current is not null && string.Equals(providerId, current.ProviderId, StringComparison.Ordinal))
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
        public Exception? ThrowOnOpen { get; set; }

        public Uri? LastAuthorizationUri { get; private set; }

        public Task OpenAsync(Uri authorizationUri, CancellationToken cancellationToken)
        {
            if (ThrowOnOpen is not null)
            {
                throw ThrowOnOpen;
            }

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
            public Uri RedirectUri { get; } = new("http://127.0.0.1:49155/oauth/callback/");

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
