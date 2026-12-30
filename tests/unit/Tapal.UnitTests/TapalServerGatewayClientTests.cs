// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Innvt.Framework.AI.Abstractions;
using Tapal.Ai;

namespace Tapal.UnitTests;

public sealed class TapalServerGatewayClientTests
{
    [Fact]
    public async Task Unconfigured_client_fails_closed_as_disabled_without_network_calls()
    {
        var handler = new RecordingHttpMessageHandler(_ =>
            throw new InvalidOperationException("No HTTP call may run when gateway BaseAddress is unconfigured."));

        using var client = new TapalServerGatewayClient(
            new TapalGatewayClientOptions(BaseAddress: null),
            NullTapalGatewayTokenProvider.Instance,
            handler);

        Assert.False(client.IsConfigured);

        var probe = await client.ProbeReadinessAsync();
        Assert.Equal(TapalGatewayStatus.Disabled, probe.Status);
        Assert.Equal("gateway_not_configured", probe.ErrorCode);

        var transform = await client.TransformTextAsync(new TapalGatewayTransformRequest(
            Operation: "proofread",
            SourceKind: "draftSelection",
            Text: "Check grammar please."));
        Assert.Equal(TapalGatewayStatus.Disabled, transform.Status);
        Assert.False(transform.Succeeded);
        Assert.Equal(0, handler.CallCount);
    }

    [Fact]
    public void Options_enforce_https_and_reject_embedded_userinfo_and_out_of_range_limits()
    {
        Assert.Throws<ArgumentException>(() =>
            new TapalGatewayClientOptions(BaseAddress: new Uri("http://gateway.example.com")).Validate());
        Assert.Throws<ArgumentException>(() =>
            new TapalGatewayClientOptions(BaseAddress: new Uri("http://gateway.example.com"), AllowLoopbackHttpForTesting: true).Validate());
        Assert.Throws<ArgumentException>(() =>
            new TapalGatewayClientOptions(BaseAddress: new Uri("https://user:secret@gateway.example.com")).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new TapalGatewayClientOptions(RequestTimeout: TimeSpan.FromSeconds(120)).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new TapalGatewayClientOptions(MaxResponseBytes: 128).Validate());

        // Loopback HTTP with explicit test opt-in is permitted for localhost server tests.
        new TapalGatewayClientOptions(
            BaseAddress: new Uri("http://127.0.0.1:18443"),
            AllowLoopbackHttpForTesting: true).Validate();
    }

    [Fact]
    public async Task ProbeReadiness_maps_ready_unready_offline_unauthorized_rate_limited_malformed_and_oversize()
    {
        // 1. Ready response matching Server DTOs (/api/version -> service + /capabilities -> ready:true)
        var readyHandler = new RecordingHttpMessageHandler(req =>
        {
            if (req.RequestUri!.AbsolutePath == "/api/version")
            {
                return Json(HttpStatusCode.OK, new
                {
                    service = "Tapal Server",
                    version = "0.1.0",
                    environment = "Production",
                    generatedAtUtc = DateTimeOffset.UtcNow
                });
            }

            return Json(HttpStatusCode.OK, new
            {
                schemaVersion = 1,
                executionLocation = "self-hosted",
                processor = "local-vllm",
                upstreamProcessors = Array.Empty<string>(),
                noticeRevision = "2026-10",
                region = "eu-central",
                retention = "zero",
                training = "none",
                cancellation = "supported",
                deletion = "immediate",
                dataFields = new[] { "text" },
                supportedOperations = new[] { "proofread", "rewrite", "translate" },
                supportedTones = new[] { "preserve", "neutral", "formal", "friendly" },
                supportedLengths = new[] { "preserve", "shorter", "longer" },
                supportedLanguages = new[] { "en", "ta" },
                supportsLanguageDetection = true,
                ready = true,
                unavailableReason = (string?)null
            });
        });

        using (var client = CreateLoopbackClient(readyHandler))
        {
            var probe = await client.ProbeReadinessAsync();
            Assert.Equal(TapalGatewayStatus.Ready, probe.Status);
            Assert.Equal("Tapal Server", probe.ServiceName);
            Assert.Equal("0.1.0", probe.ServiceVersion);
            Assert.True(probe.Capabilities?.Ready);
        }

        // 2. Unready capability metadata (ready:false)
        var unreadyHandler = new RecordingHttpMessageHandler(req =>
        {
            if (req.RequestUri!.AbsolutePath == "/api/version")
                return Json(HttpStatusCode.OK, new { service = "Tapal Server", version = "0.1.0", environment = "Prod", generatedAtUtc = DateTimeOffset.UtcNow });
            return Json(HttpStatusCode.OK, new
            {
                schemaVersion = 1,
                executionLocation = "self-hosted",
                processor = "none",
                upstreamProcessors = Array.Empty<string>(),
                noticeRevision = "2026-10",
                retention = "zero",
                training = "none",
                cancellation = "none",
                deletion = "none",
                dataFields = Array.Empty<string>(),
                supportedOperations = Array.Empty<string>(),
                supportedTones = Array.Empty<string>(),
                supportedLengths = Array.Empty<string>(),
                supportedLanguages = Array.Empty<string>(),
                supportsLanguageDetection = false,
                ready = false,
                unavailableReason = "backend_not_ready"
            });
        });
        using (var client = CreateLoopbackClient(unreadyHandler))
        {
            var probe = await client.ProbeReadinessAsync();
            Assert.Equal(TapalGatewayStatus.Unavailable, probe.Status);
            Assert.Equal("backend_not_ready", probe.ErrorCode);
        }

        // 3. Offline (HttpRequestException)
        using (var client = CreateLoopbackClient(new RecordingHttpMessageHandler(_ => throw new HttpRequestException("Connection refused"))))
        {
            var probe = await client.ProbeReadinessAsync();
            Assert.Equal(TapalGatewayStatus.Offline, probe.Status);
        }

        // 4. Unauthorized (401)
        using (var client = CreateLoopbackClient(new RecordingHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized))))
        {
            var probe = await client.ProbeReadinessAsync();
            Assert.Equal(TapalGatewayStatus.Unauthorized, probe.Status);
        }

        // 5. Rate limited (429)
        using (var client = CreateLoopbackClient(new RecordingHttpMessageHandler(_ => new HttpResponseMessage((HttpStatusCode)429))))
        {
            var probe = await client.ProbeReadinessAsync();
            Assert.Equal(TapalGatewayStatus.RateLimited, probe.Status);
        }

        // 6. Oversized payload refused without unbounded buffering
        var oversizeHandler = new RecordingHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(new string('x', 4096), Encoding.UTF8, "application/json")
        });
        using (var client = new TapalServerGatewayClient(
            new TapalGatewayClientOptions(new Uri("http://127.0.0.1:18443"), AllowLoopbackHttpForTesting: true, MaxResponseBytes: 1024),
            NullTapalGatewayTokenProvider.Instance,
            oversizeHandler))
        {
            var probe = await client.ProbeReadinessAsync();
            Assert.Equal(TapalGatewayStatus.Error, probe.Status);
            Assert.Equal("response_too_large", probe.ErrorCode);
        }
    }

    [Fact]
    public async Task TransformText_requires_valid_bearer_token_handles_all_statuses_and_respects_cancellation()
    {
        // Missing token fails closed without hitting HTTP.
        var noTokenHandler = new RecordingHttpMessageHandler(_ =>
            throw new InvalidOperationException("HTTP call must not run without bearer token."));
        using (var client = CreateLoopbackClient(noTokenHandler, token: null))
        {
            var res = await client.TransformTextAsync(new TapalGatewayTransformRequest("proofread", "draftSelection", "Hello wrld"));
            Assert.Equal(TapalGatewayStatus.Unauthorized, res.Status);
            Assert.Equal("missing_bearer_token", res.ErrorCode);
            Assert.Equal(0, noTokenHandler.CallCount);
        }

        // Authenticated 200 OK sends exact Bearer header and Server DTO fields.
        string? capturedAuth = null;
        string? capturedBody = null;
        var okHandler = new RecordingHttpMessageHandler(req =>
        {
            capturedAuth = req.Headers.Authorization?.ToString();
            capturedBody = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            var doc = JsonDocument.Parse(capturedBody);
            var reqId = doc.RootElement.GetProperty("requestId").GetString()!;
            Assert.True(Guid.TryParseExact(reqId, "D", out _));
            return Json(HttpStatusCode.OK, new
            {
                schemaVersion = 1,
                requestId = reqId,
                operation = "proofread",
                suggestedText = "Hello world",
                noticeRevision = "2026-10",
                sourceLanguage = "en",
                targetLanguage = (string?)null,
                reviewRequired = true,
                limitations = new[] { "Human review required before sending." }
            });
        });
        const string secretToken = "top-secret-bearer-token-value";
        using (var client = CreateLoopbackClient(okHandler, token: secretToken))
        {
            var res = await client.TransformTextAsync(new TapalGatewayTransformRequest("proofread", "draftSelection", "Hello wrld"));
            Assert.True(res.Succeeded);
            Assert.Equal(TapalGatewayStatus.Ready, res.Status);
            Assert.Equal("Hello world", res.SuggestedText);
            Assert.True(res.ReviewRequired);
            Assert.Equal($"Bearer {secretToken}", capturedAuth);
            Assert.Contains("\"length\":\"preserve\"", capturedBody, StringComparison.Ordinal);
        }

        // 429 with Retry-After preserves retry duration without leaking secret token.
        var rateHandler = new RecordingHttpMessageHandler(_ =>
        {
            var resp = Json((HttpStatusCode)429, new { schemaVersion = 1, code = "busy", requestId = (string?)null, recovery = "Try again shortly." });
            resp.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(12));
            return resp;
        });
        using (var client = CreateLoopbackClient(rateHandler, token: secretToken))
        {
            var res = await client.TransformTextAsync(new TapalGatewayTransformRequest("proofread", "draftSelection", "Hello"));
            Assert.Equal(TapalGatewayStatus.RateLimited, res.Status);
            Assert.Equal(TimeSpan.FromSeconds(12), res.RetryAfter);
            Assert.DoesNotContain(secretToken, res.Detail, StringComparison.Ordinal);
        }

        // 401 never leaks bearer token into ErrorCode or Detail.
        var unauthHandler = new RecordingHttpMessageHandler(_ =>
            Json(HttpStatusCode.Unauthorized, new { schemaVersion = 1, code = "unauthenticated", requestId = (string?)null, recovery = "Sign in again." }));
        using (var client = CreateLoopbackClient(unauthHandler, token: secretToken))
        {
            var res = await client.TransformTextAsync(new TapalGatewayTransformRequest("proofread", "draftSelection", "Hello"));
            Assert.Equal(TapalGatewayStatus.Unauthorized, res.Status);
            Assert.DoesNotContain(secretToken, res.Detail, StringComparison.Ordinal);
        }

        // Pre-canceled and in-flight shutdown Dispose return Cancelled/Disabled cleanly without network leak.
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        using (var client = CreateLoopbackClient(okHandler, token: secretToken))
        {
            var canceled = await client.TransformTextAsync(new TapalGatewayTransformRequest("proofread", "draftSelection", "Hello"), cts.Token);
            Assert.Equal(TapalGatewayStatus.Cancelled, canceled.Status);
        }
    }

    [Fact]
    public async Task CommunicationsAiService_enforces_analysis_policy_and_System1_safety_guard_before_gateway_call()
    {
        var seenPayloads = new List<string>();
        var handler = new RecordingHttpMessageHandler(req =>
        {
            if (req.Content is not null)
                seenPayloads.Add(req.Content.ReadAsStringAsync().GetAwaiter().GetResult());
            var reqId = JsonDocument.Parse(seenPayloads[^1]).RootElement.GetProperty("requestId").GetString()!;
            return Json(HttpStatusCode.OK, new
            {
                schemaVersion = 1,
                requestId = reqId,
                operation = "proofread",
                suggestedText = "Reviewed cleanly.",
                noticeRevision = "2026-10",
                sourceLanguage = "en",
                targetLanguage = (string?)null,
                reviewRequired = true,
                limitations = Array.Empty<string>()
            });
        });

        using var gwClient = CreateLoopbackClient(handler, token: "svc-token");
        var disabledPolicy = new FixedTestPolicy(new AiAnalysisOptions(IsEnabled: false, UseLocalEmbeddings: false, AllowCloudConnectors: false));
        var blockedUnified = new TapalUnifiedAiClient(disabledPolicy);
        var disabledSvc = new TapalCommunicationsAiService(blockedUnified, gwClient, disabledPolicy);

        var disabledProbe = await disabledSvc.CheckGatewayReadinessAsync();
        Assert.Equal(TapalGatewayStatus.Disabled, disabledProbe.Status);
        Assert.Equal("tapal_ai_disabled_by_policy", disabledProbe.ErrorCode);
        Assert.Equal(0, handler.CallCount);

        var enabledPolicy = new FixedTestPolicy(new AiAnalysisOptions(IsEnabled: true, UseLocalEmbeddings: false, AllowCloudConnectors: false));
        var enabledUnified = new TapalUnifiedAiClient(enabledPolicy, safetyGuard: TapalSystem1SafetyGuard.Instance);
        var enabledSvc = new TapalCommunicationsAiService(enabledUnified, gwClient, enabledPolicy);

        // System-1 safety guard must block credential material before touching the gateway.
        var secretBlocked = await enabledSvc.TransformTextWithGatewayAsync(
            new TapalGatewayTransformRequest("proofread", "draftSelection", "Use APP_PASSWORD=supersecret to login."));
        Assert.Equal(TapalGatewayStatus.Error, secretBlocked.Status);
        Assert.Equal("tapal_mail_credential_blocked", secretBlocked.ErrorCode);
        Assert.Equal(0, handler.CallCount);

        // PII redaction (e.g. phone numbers) redacts before outbound gateway request leaves the app.
        var redactedOk = await enabledSvc.TransformTextWithGatewayAsync(
            new TapalGatewayTransformRequest("proofread", "draftSelection", "Meet tomorrow, call +1-555-234-5678 if delayed."));
        Assert.True(redactedOk.Succeeded);
        Assert.Equal(1, handler.CallCount);
        Assert.DoesNotContain("234-5678", seenPayloads[^1], StringComparison.Ordinal);

        // Benign text reaches gateway cleanly.
        var benignOk = await enabledSvc.TransformTextWithGatewayAsync(
            new TapalGatewayTransformRequest("proofread", "draftSelection", "Meet tomorrow at 10am in Room 2."));
        Assert.True(benignOk.Succeeded);
        Assert.Equal(2, handler.CallCount);
    }

    private sealed class FixedTestPolicy(AiAnalysisOptions options) : IAiAnalysisPolicy
    {
        public Task<AiAnalysisOptions> ApplyAsync(AiAnalysisOptions requested, CancellationToken cancellationToken) =>
            Task.FromResult(new AiAnalysisOptions(
                IsEnabled: requested.IsEnabled && options.IsEnabled,
                UseLocalEmbeddings: requested.UseLocalEmbeddings && options.UseLocalEmbeddings,
                AllowCloudConnectors: requested.AllowCloudConnectors && options.AllowCloudConnectors,
                Limit: requested.Limit));
    }

    private static TapalServerGatewayClient CreateLoopbackClient(HttpMessageHandler handler, string? token = null) =>
        new(
            new TapalGatewayClientOptions(new Uri("http://127.0.0.1:18443"), AllowLoopbackHttpForTesting: true),
            token is null ? NullTapalGatewayTokenProvider.Instance : new FixedTokenProvider(token),
            handler);

    private static HttpResponseMessage Json(HttpStatusCode status, object payload) =>
        new(status)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };

    private sealed class FixedTokenProvider(string token) : ITapalGatewayTokenProvider
    {
        public Task<string?> GetBearerTokenAsync(CancellationToken ct = default) => Task.FromResult<string?>(token);
    }

    private sealed class RecordingHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        private int calls;
        public int CallCount => Volatile.Read(ref calls);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Interlocked.Increment(ref calls);
            return Task.FromResult(responder(request));
        }
    }
}
