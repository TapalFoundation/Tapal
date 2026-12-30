// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Tapal.Platform;
using Tapal.Providers.OAuth;

namespace Tapal.UnitTests;

public sealed class OAuthAccessTokenScopeObservationTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 17, 0, 0, 0, TimeSpan.Zero);
    private static readonly string[] ReadWrite = ["Mail.ReadWrite", "Mail.Send"];

    [Fact]
    public async Task Refresh_explicit_report_is_bound_to_replacement_token_and_is_not_an_http_observation()
    {
        var secrets = new InMemorySecretStore();
        await SeedAsync(secrets, expired: true);
        using var handler = new TokenHandler("Mail.ReadWrite Mail.Send");
        using var http = new HttpClient(handler);
        var provider = Provider(http, secrets);
        var token = await provider.GetAccessTokenAsync("microsoft-graph", "credential", CancellationToken.None);

        var observed = await provider.ObserveAccessTokenScopesAsync(
            "microsoft-graph", "credential", token, CancellationToken.None);
        Assert.True(observed.IsProviderReportedForExactToken);
        Assert.Equal(ReadWrite, observed.ReportedScopes);
        Assert.Equal(1, handler.Calls);
        var old = await provider.ObserveAccessTokenScopesAsync(
            "microsoft-graph", "credential", "old-token", CancellationToken.None);
        Assert.False(old.IsProviderReportedForExactToken);
        Assert.Empty(old.ReportedScopes);
        Assert.Equal(1, handler.Calls);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("Mail.ReadWrite\t")]
    public async Task Omitted_or_invalid_scope_keeps_ordinary_token_but_has_no_positive_report(string? scope)
    {
        var secrets = new InMemorySecretStore();
        await SeedAsync(secrets, expired: true, bound: true);
        using var handler = new TokenHandler(scope);
        using var http = new HttpClient(handler);
        var provider = Provider(http, secrets);
        var token = await provider.GetAccessTokenAsync("microsoft-graph", "credential", CancellationToken.None);
        Assert.Equal("new-token", token);
        var observed = await provider.ObserveAccessTokenScopesAsync(
            "microsoft-graph", "credential", token, CancellationToken.None);
        Assert.False(observed.IsProviderReportedForExactToken);
        Assert.Empty(observed.ReportedScopes);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task Explicit_narrower_report_does_not_become_the_requested_readwrite_scope()
    {
        var secrets = new InMemorySecretStore();
        await SeedAsync(secrets, expired: true);
        using var handler = new TokenHandler("Mail.Send");
        using var http = new HttpClient(handler);
        var provider = Provider(http, secrets);
        var token = await provider.GetAccessTokenAsync("microsoft-graph", "credential", CancellationToken.None);
        var observed = await provider.ObserveAccessTokenScopesAsync(
            "microsoft-graph", "credential", token, CancellationToken.None);
        Assert.True(observed.IsProviderReportedForExactToken);
        Assert.Equal(["Mail.Send"], observed.ReportedScopes);
        Assert.Equal(1, handler.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Legacy_raw_or_unbound_metadata_stays_usable_but_unknown(bool withMetadata)
    {
        var secrets = new InMemorySecretStore();
        if (withMetadata) await SeedAsync(secrets, expired: false);
        else await secrets.SaveAsync("credential", "old-token", CancellationToken.None);
        using var handler = new TokenHandler("Mail.ReadWrite Mail.Send");
        using var http = new HttpClient(handler);
        var provider = Provider(http, secrets);
        var token = await provider.GetAccessTokenAsync("microsoft-graph", "credential", CancellationToken.None);
        Assert.Equal("old-token", token);
        var observed = await provider.ObserveAccessTokenScopesAsync(
            "microsoft-graph", "credential", token, CancellationToken.None);
        Assert.False(observed.IsProviderReportedForExactToken);
        Assert.Empty(observed.ReportedScopes);
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task Partial_token_tuple_write_cannot_reuse_old_metadata_scope_binding()
    {
        var secrets = new OAuthScopeWriteFaultStore();
        await SeedAsync(secrets, expired: false, bound: true);
        secrets.Arm(failWrite: 4, persistBeforeFailure: false);
        using var handler = new TokenHandler("Mail.Send");
        using var http = new HttpClient(handler);
        var provider = Provider(http, secrets);
        var failure = await Assert.ThrowsAsync<IOException>(() =>
            provider.RefreshRejectedAccessTokenAsync(
                "microsoft-graph", "credential", "old-token", CancellationToken.None));
        Assert.Same(secrets.OriginalFailure, failure);
        Assert.Equal("new-token", await secrets.ReadAsync("credential", CancellationToken.None));
        var observed = await provider.ObserveAccessTokenScopesAsync(
            "microsoft-graph", "credential", "new-token", CancellationToken.None);
        Assert.False(observed.IsProviderReportedForExactToken);
        Assert.Empty(observed.ReportedScopes);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task Observation_waits_for_existing_refresh_owner_and_cancellation_does_not_issue_another_request()
    {
        var secrets = new InMemorySecretStore();
        await SeedAsync(secrets, expired: false, bound: true);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handler = new TokenHandler("Mail.ReadWrite Mail.Send", async token =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(token);
        });
        using var http = new HttpClient(handler);
        var provider = Provider(http, secrets);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var refresh = provider.RefreshRejectedAccessTokenAsync(
            "microsoft-graph", "credential", "old-token", deadline.Token);
        try
        {
            await entered.Task.WaitAsync(deadline.Token);
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
            var observation = provider.ObserveAccessTokenScopesAsync(
                "microsoft-graph", "credential", "old-token", stop.Token);
            Assert.False(observation.IsCompleted);
            stop.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => observation);
        }
        finally { release.TrySetResult(); await refresh; }
        Assert.Equal(1, handler.Calls);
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
    public async Task Same_token_refresh_write_failures_cannot_reuse_the_old_report_after_tuple_reload(
        int failWrite, bool persistBeforeFailure)
    {
        var secrets = new OAuthScopeWriteFaultStore();
        await SeedAsync(secrets, expired: false, bound: true);
        secrets.Arm(failWrite, persistBeforeFailure);
        using var handler = new TokenHandler("Mail.Send", async _ =>
        {
            var atEntry = JsonSerializer.Deserialize<OAuthTokenMetadata>(
                (await secrets.ReadAsync("credential.metadata", CancellationToken.None))!);
            Assert.Null(atEntry!.ReportedScopeAccessTokenSha256);
        }, accessToken: "old-token");
        using var http = new HttpClient(handler);
        var failure = await Assert.ThrowsAsync<IOException>(() =>
            Provider(http, secrets).RefreshRejectedAccessTokenAsync(
                "microsoft-graph", "credential", "old-token", CancellationToken.None));
        Assert.Same(secrets.OriginalFailure, failure);
        Assert.Equal(failWrite == 1 ? 0 : 1, handler.Calls);
        Assert.Equal("credential.metadata", secrets.AttemptedWrites[0]);

        // Reconstruct the three persisted strings in a fresh secret store and
        // owner. No in-memory invalidation flag may be needed after a restart.
        var reloaded = await secrets.ReloadAsync();
        var freshOwner = Provider(http, reloaded);
        Assert.Equal("old-token", await freshOwner.GetAccessTokenAsync(
            "microsoft-graph", "credential", CancellationToken.None));
        var observed = await freshOwner.ObserveAccessTokenScopesAsync(
            "microsoft-graph", "credential", "old-token", CancellationToken.None);
        var retainedOldReport = failWrite == 1 && !persistBeforeFailure;
        var storedNewReport = failWrite == 4 && persistBeforeFailure;
        Assert.Equal(retainedOldReport || storedNewReport, observed.IsProviderReportedForExactToken);
        string[] expectedScopes = retainedOldReport ? ReadWrite : storedNewReport ? ["Mail.Send"] : [];
        Assert.Equal(expectedScopes, observed.ReportedScopes);
        Assert.Equal(failWrite == 1 ? 0 : 1, handler.Calls);
    }

    [Fact]
    public async Task Same_token_success_keeps_only_the_new_narrow_report_after_tuple_reload()
    {
        var secrets = new OAuthScopeWriteFaultStore();
        await SeedAsync(secrets, expired: false, bound: true);
        using var handler = new TokenHandler("Mail.Send", accessToken: "old-token");
        using var http = new HttpClient(handler);
        Assert.Equal("old-token", await Provider(http, secrets).RefreshRejectedAccessTokenAsync(
            "microsoft-graph", "credential", "old-token", CancellationToken.None));
        var freshOwner = Provider(http, await secrets.ReloadAsync());
        var observed = await freshOwner.ObserveAccessTokenScopesAsync(
            "microsoft-graph", "credential", "old-token", CancellationToken.None);
        Assert.True(observed.IsProviderReportedForExactToken);
        Assert.Equal(["Mail.Send"], observed.ReportedScopes);
        Assert.Equal(1, handler.Calls);
    }

    private static OAuthAccessTokenProvider Provider(HttpClient http, ISecretStore secrets) =>
        new(http, secrets, new RegistrationSource(), new FixedTimeProvider());

    private static async Task SeedAsync(ISecretStore secrets, bool expired, bool bound = false)
    {
        await secrets.SaveAsync("credential", "old-token", CancellationToken.None);
        await secrets.SaveAsync("credential.refresh", "refresh-token", CancellationToken.None);
        var metadata = new OAuthTokenMetadata(1, "microsoft-graph", "Bearer",
            expired ? Now.AddMinutes(-1) : Now.AddHours(1), ReadWrite, "credential.refresh", ReadWrite)
        {
            ReportedScopeAccessTokenSha256 = bound
                ? Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("old-token"))).ToLowerInvariant()
                : null
        };
        await secrets.SaveAsync("credential.metadata", JsonSerializer.Serialize(metadata), CancellationToken.None);
    }

    private sealed class FixedTimeProvider : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class RegistrationSource : IOAuthProviderRegistrationSource
    {
        public bool TryGetRegistration(string providerId, out OAuthProviderRegistration registration)
        {
            registration = new("microsoft-graph", "Microsoft Graph", "test-client",
                new Uri("https://login.example.test/authorize"), new Uri("https://login.example.test/token"),
                null, new HashSet<string>(ReadWrite, StringComparer.Ordinal),
                new Dictionary<string, string>(), true);
            return providerId == "microsoft-graph";
        }
    }

    private sealed class TokenHandler(string? scope, Func<CancellationToken, Task>? beforeReturn = null,
        string accessToken = "new-token")
        : HttpMessageHandler
    {
        public int Calls { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Calls++;
            if (beforeReturn is not null) await beforeReturn(token);
            return new(HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = new StringContent(JsonSerializer.Serialize(new
                {
                    access_token = accessToken, refresh_token = "new-refresh", expires_in = 3600,
                    token_type = "Bearer", scope
                }), Encoding.UTF8, "application/json")
            };
        }
    }

}

// Shared only by the two OAuth source fixtures: it models both store failure
// positions, retaining the exact persisted strings for a fresh-owner reload.
internal sealed class OAuthScopeWriteFaultStore : ISecretStore
{
    private readonly InMemorySecretStore inner = new();
    private readonly List<string> attemptedWrites = [];
    private int? failWrite;
    private bool persistBeforeFailure;
    public IOException OriginalFailure { get; } = new("Original scope tuple write failed.");
    public IReadOnlyList<string> AttemptedWrites => attemptedWrites;

    public void Arm(int failWrite, bool persistBeforeFailure)
    {
        this.failWrite = failWrite;
        this.persistBeforeFailure = persistBeforeFailure;
        attemptedWrites.Clear();
    }

    public async Task SaveAsync(string name, string secret, CancellationToken token)
    {
        attemptedWrites.Add(name);
        var fail = attemptedWrites.Count == failWrite;
        if (fail && !persistBeforeFailure) throw OriginalFailure;
        await inner.SaveAsync(name, secret, token);
        if (fail) throw OriginalFailure;
    }

    public Task<string?> ReadAsync(string name, CancellationToken token) => inner.ReadAsync(name, token);
    public Task DeleteAsync(string name, CancellationToken token) => inner.DeleteAsync(name, token);

    public async Task<InMemorySecretStore> ReloadAsync()
    {
        var reloaded = new InMemorySecretStore();
        foreach (var name in new[] { "credential", "credential.refresh", "credential.metadata" })
        {
            var value = await inner.ReadAsync(name, CancellationToken.None);
            if (value is not null) await reloaded.SaveAsync(name, value, CancellationToken.None);
        }
        return reloaded;
    }
}
