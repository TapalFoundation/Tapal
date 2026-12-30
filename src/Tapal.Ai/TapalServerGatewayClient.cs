// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Tapal.Ai;

public enum TapalGatewayStatus
{
    Disabled,
    Ready,
    Offline,
    Unavailable,
    Unauthorized,
    RateLimited,
    Error,
    Cancelled
}

public sealed record TapalGatewayClientOptions(
    Uri? BaseAddress = null,
    bool AllowLoopbackHttpForTesting = false,
    TimeSpan? RequestTimeout = null,
    int MaxResponseBytes = 256 * 1024,
    string NoticeRevision = "2026-10")
{
    public TimeSpan EffectiveTimeout => RequestTimeout ?? TimeSpan.FromSeconds(15);

    public void Validate()
    {
        if (BaseAddress is not null)
        {
            if (!BaseAddress.IsAbsoluteUri)
                throw new ArgumentException("Gateway base address must be an absolute URI.", nameof(BaseAddress));
            if (!string.IsNullOrEmpty(BaseAddress.UserInfo))
                throw new ArgumentException("Gateway base address must not embed credentials.", nameof(BaseAddress));

            var isHttps = string.Equals(BaseAddress.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
            var isAllowedLoopbackHttp =
                AllowLoopbackHttpForTesting &&
                string.Equals(BaseAddress.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
                BaseAddress.IsLoopback;
            if (!isHttps && !isAllowedLoopbackHttp)
                throw new ArgumentException("Gateway base address must use HTTPS (except explicit loopback test hosts).", nameof(BaseAddress));
        }

        if (EffectiveTimeout <= TimeSpan.Zero || EffectiveTimeout > TimeSpan.FromSeconds(60))
            throw new ArgumentOutOfRangeException(nameof(RequestTimeout), "Gateway request timeout must be between 0 and 60 seconds.");

        if (MaxResponseBytes is < 1024 or > 1024 * 1024)
            throw new ArgumentOutOfRangeException(nameof(MaxResponseBytes), "Gateway maximum response bytes must be between 1 KiB and 1 MiB.");

        if (string.IsNullOrWhiteSpace(NoticeRevision))
            throw new ArgumentException("Gateway notice revision must be non-blank.", nameof(NoticeRevision));
    }
}

public interface ITapalGatewayTokenProvider
{
    Task<string?> GetBearerTokenAsync(CancellationToken ct = default);
}

public sealed class NullTapalGatewayTokenProvider : ITapalGatewayTokenProvider
{
    public static NullTapalGatewayTokenProvider Instance { get; } = new();

    public Task<string?> GetBearerTokenAsync(CancellationToken ct = default) => Task.FromResult<string?>(null);
}

public sealed record TapalGatewayCapabilities(
    int SchemaVersion,
    string ExecutionLocation,
    string Processor,
    IReadOnlyList<string> UpstreamProcessors,
    string NoticeRevision,
    string? Region,
    string Retention,
    string Training,
    string Cancellation,
    string Deletion,
    IReadOnlyList<string> DataFields,
    IReadOnlyList<string> SupportedOperations,
    IReadOnlyList<string> SupportedTones,
    IReadOnlyList<string> SupportedLengths,
    IReadOnlyList<string> SupportedLanguages,
    bool SupportsLanguageDetection,
    bool Ready,
    string? UnavailableReason);

public sealed record TapalGatewayProbeResult(
    TapalGatewayStatus Status,
    string? ServiceName,
    string? ServiceVersion,
    TapalGatewayCapabilities? Capabilities,
    string? ErrorCode,
    string Detail);

public sealed record TapalGatewayTransformRequest(
    string Operation,
    string SourceKind,
    string Text,
    string? SourceLanguage = null,
    string? TargetLanguage = null,
    string Tone = "preserve",
    string Length = "preserve",
    string? NoticeRevision = null,
    string? RequestId = null);

public sealed record TapalGatewayTransformResult(
    TapalGatewayStatus Status,
    string? RequestId,
    string? Operation,
    string? SuggestedText,
    bool ReviewRequired,
    IReadOnlyList<string> Limitations,
    string? SourceLanguage,
    string? TargetLanguage,
    TimeSpan? RetryAfter,
    string? ErrorCode,
    string Detail)
{
    public bool Succeeded => Status == TapalGatewayStatus.Ready && !string.IsNullOrEmpty(SuggestedText);
}

public interface ITapalGatewayClient : IDisposable
{
    bool IsConfigured { get; }
    TapalGatewayClientOptions Options { get; }
    Task<TapalGatewayProbeResult> ProbeReadinessAsync(CancellationToken ct = default);
    Task<TapalGatewayTransformResult> TransformTextAsync(TapalGatewayTransformRequest request, CancellationToken ct = default);
}

public sealed class TapalServerGatewayClient : ITapalGatewayClient
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly TapalGatewayClientOptions options;
    private readonly ITapalGatewayTokenProvider tokenProvider;
    private readonly HttpClient httpClient;
    private readonly CancellationTokenSource lifetimeCts = new();
    private int disposed;

    public TapalServerGatewayClient(
        TapalGatewayClientOptions? options = null,
        ITapalGatewayTokenProvider? tokenProvider = null,
        HttpMessageHandler? messageHandler = null,
        bool disposeHandler = true)
    {
        this.options = options ?? new TapalGatewayClientOptions();
        this.options.Validate();
        this.tokenProvider = tokenProvider ?? NullTapalGatewayTokenProvider.Instance;

        var handler = messageHandler ?? new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false
        };
        httpClient = new HttpClient(handler, disposeHandler)
        {
            BaseAddress = this.options.BaseAddress,
            Timeout = Timeout.InfiniteTimeSpan
        };
        httpClient.DefaultRequestHeaders.Accept.Clear();
        httpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    public bool IsConfigured => options.BaseAddress is not null && Volatile.Read(ref disposed) == 0;

    public TapalGatewayClientOptions Options => options;

    public async Task<TapalGatewayProbeResult> ProbeReadinessAsync(CancellationToken ct = default)
    {
        if (Volatile.Read(ref disposed) != 0)
        {
            return new TapalGatewayProbeResult(
                TapalGatewayStatus.Disabled, null, null, null, "gateway_disposed",
                "Private gateway client is shutting down.");
        }

        if (options.BaseAddress is null)
        {
            return new TapalGatewayProbeResult(
                TapalGatewayStatus.Disabled, null, null, null, "gateway_not_configured",
                "No private server gateway endpoint is configured.");
        }

        if (ct.IsCancellationRequested)
        {
            return new TapalGatewayProbeResult(
                TapalGatewayStatus.Cancelled, null, null, null, "cancelled",
                "Gateway readiness check was cancelled.");
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetimeCts.Token);
        linked.CancelAfter(options.EffectiveTimeout);
        var token = linked.Token;

        try
        {
            string? serviceName = null;
            string? serviceVersion = null;
            using (var versionReq = new HttpRequestMessage(HttpMethod.Get, "api/version"))
            using (var versionResp = await httpClient.SendAsync(versionReq, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false))
            {
                if (versionResp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                {
                    return new TapalGatewayProbeResult(
                        TapalGatewayStatus.Unauthorized, null, null, null, "unauthorized",
                        "Private gateway rejected caller credentials.");
                }

                if ((int)versionResp.StatusCode == 429)
                {
                    return new TapalGatewayProbeResult(
                        TapalGatewayStatus.RateLimited, null, null, null, "busy",
                        "Private gateway is rate limiting requests.");
                }

                if (versionResp.IsSuccessStatusCode)
                {
                    var versionBytes = await ReadBoundedBytesAsync(versionResp, options.MaxResponseBytes, token).ConfigureAwait(false);
                    if (versionBytes is not null)
                    {
                        var versionDto = JsonSerializer.Deserialize<VersionDto>(versionBytes, JsonOptions);
                        serviceName = versionDto?.Service;
                        serviceVersion = versionDto?.Version;
                    }
                }
            }

            using var capReq = new HttpRequestMessage(HttpMethod.Get, "api/v1/assistant/text-transform/capabilities");
            using var capResp = await httpClient.SendAsync(capReq, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);

            if (capResp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                return new TapalGatewayProbeResult(
                    TapalGatewayStatus.Unauthorized, serviceName, serviceVersion, null, "unauthorized",
                    "Private gateway rejected caller credentials.");
            }

            if ((int)capResp.StatusCode == 429)
            {
                return new TapalGatewayProbeResult(
                    TapalGatewayStatus.RateLimited, serviceName, serviceVersion, null, "busy",
                    "Private gateway is temporarily rate-limited.");
            }

            var capBytes = await ReadBoundedBytesAsync(capResp, options.MaxResponseBytes, token).ConfigureAwait(false);
            if (capBytes is null)
            {
                return new TapalGatewayProbeResult(
                    TapalGatewayStatus.Error, serviceName, serviceVersion, null, "response_too_large",
                    "Private gateway returned an oversized capability payload.");
            }

            if (capResp.IsSuccessStatusCode)
            {
                var caps = JsonSerializer.Deserialize<TapalGatewayCapabilities>(capBytes, JsonOptions);
                if (caps is null)
                {
                    return new TapalGatewayProbeResult(
                        TapalGatewayStatus.Error, serviceName, serviceVersion, null, "invalid_response",
                        "Private gateway returned an empty capability response.");
                }

                if (!caps.Ready)
                {
                    return new TapalGatewayProbeResult(
                        TapalGatewayStatus.Unavailable, serviceName, serviceVersion, caps,
                        caps.UnavailableReason ?? "feature_not_configured",
                        string.IsNullOrWhiteSpace(caps.UnavailableReason)
                            ? "Private gateway assistant backend is not ready."
                            : caps.UnavailableReason);
                }

                return new TapalGatewayProbeResult(
                    TapalGatewayStatus.Ready, serviceName, serviceVersion, caps, null,
                    $"Private gateway {serviceName ?? "server"} is ready.");
            }

            var errDto = TryParseError(capBytes);
            var status = MapErrorStatus(capResp.StatusCode);
            return new TapalGatewayProbeResult(
                status, serviceName, serviceVersion, null,
                errDto?.Code ?? MapStatusCodeName(capResp.StatusCode),
                FormatErrorDetail(status, errDto));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested || lifetimeCts.IsCancellationRequested)
        {
            return new TapalGatewayProbeResult(
                TapalGatewayStatus.Cancelled, null, null, null, "cancelled",
                "Private gateway check was cancelled.");
        }
        catch (OperationCanceledException)
        {
            return new TapalGatewayProbeResult(
                TapalGatewayStatus.Unavailable, null, null, null, "request_timeout",
                "Private gateway request timed out before readiness was confirmed.");
        }
        catch (HttpRequestException)
        {
            return new TapalGatewayProbeResult(
                TapalGatewayStatus.Offline, null, null, null, "gateway_offline",
                "Private gateway could not be reached.");
        }
        catch (JsonException)
        {
            return new TapalGatewayProbeResult(
                TapalGatewayStatus.Error, null, null, null, "invalid_json",
                "Private gateway returned malformed JSON metadata.");
        }
    }

    public async Task<TapalGatewayTransformResult> TransformTextAsync(TapalGatewayTransformRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (Volatile.Read(ref disposed) != 0)
        {
            return Failure(TapalGatewayStatus.Disabled, null, request.Operation, null, "gateway_disposed",
                "Private gateway client is shutting down.");
        }

        if (options.BaseAddress is null)
        {
            return Failure(TapalGatewayStatus.Disabled, null, request.Operation, null, "gateway_not_configured",
                "No private server gateway endpoint is configured.");
        }

        if (ct.IsCancellationRequested)
        {
            return Failure(TapalGatewayStatus.Cancelled, null, request.Operation, null, "cancelled",
                "Private gateway transform was cancelled.");
        }

        var requestId = string.IsNullOrWhiteSpace(request.RequestId) ? Guid.NewGuid().ToString("D") : request.RequestId.Trim();

        if (string.IsNullOrWhiteSpace(request.Text))
        {
            return Failure(TapalGatewayStatus.Error, requestId, request.Operation, null, "invalid_request",
                "Input text is required before sending a private gateway request.");
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetimeCts.Token);
        linked.CancelAfter(options.EffectiveTimeout);
        var token = linked.Token;

        try
        {
            var bearer = await tokenProvider.GetBearerTokenAsync(token).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(bearer) || bearer.IndexOfAny(['\r', '\n']) >= 0)
            {
                return Failure(TapalGatewayStatus.Unauthorized, requestId, request.Operation, null, "missing_bearer_token",
                    "Caller authentication credentials are missing or invalid for private gateway requests.");
            }

            var wireRequest = new TransformRequestDto(
                SchemaVersion: 1,
                RequestId: requestId,
                Operation: request.Operation,
                SourceKind: request.SourceKind,
                Text: request.Text,
                SourceLanguage: request.SourceLanguage,
                TargetLanguage: request.TargetLanguage,
                Tone: request.Tone,
                Length: request.Length,
                NoticeRevision: string.IsNullOrWhiteSpace(request.NoticeRevision) ? options.NoticeRevision : request.NoticeRevision!);

            using var httpReq = new HttpRequestMessage(HttpMethod.Post, "api/v1/assistant/text-transform")
            {
                Content = JsonContent.Create(wireRequest, options: JsonOptions)
            };
            httpReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer.Trim());

            using var httpResp = await httpClient.SendAsync(httpReq, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            var retryAfter = ParseRetryAfter(httpResp.Headers.RetryAfter);
            var bodyBytes = await ReadBoundedBytesAsync(httpResp, options.MaxResponseBytes, token).ConfigureAwait(false);
            if (bodyBytes is null)
            {
                return Failure(TapalGatewayStatus.Error, requestId, request.Operation, retryAfter, "response_too_large",
                    "Private gateway returned an oversized response.");
            }

            if (httpResp.IsSuccessStatusCode)
            {
                var ok = JsonSerializer.Deserialize<TransformResponseDto>(bodyBytes, JsonOptions);
                if (ok is null || string.IsNullOrEmpty(ok.SuggestedText))
                {
                    return Failure(TapalGatewayStatus.Error, requestId, request.Operation, null, "invalid_backend_result",
                        "Private gateway returned an incomplete suggestion payload.");
                }

                return new TapalGatewayTransformResult(
                    Status: TapalGatewayStatus.Ready,
                    RequestId: ok.RequestId,
                    Operation: ok.Operation,
                    SuggestedText: ok.SuggestedText,
                    ReviewRequired: ok.ReviewRequired,
                    Limitations: ok.Limitations ?? Array.Empty<string>(),
                    SourceLanguage: ok.SourceLanguage,
                    TargetLanguage: ok.TargetLanguage,
                    RetryAfter: null,
                    ErrorCode: null,
                    Detail: "Suggestion prepared via private gateway. Review before applying or sending.");
            }

            var errDto = TryParseError(bodyBytes);
            var mappedStatus = MapErrorStatus(httpResp.StatusCode);
            return Failure(
                mappedStatus,
                errDto?.RequestId ?? requestId,
                request.Operation,
                retryAfter,
                errDto?.Code ?? MapStatusCodeName(httpResp.StatusCode),
                FormatErrorDetail(mappedStatus, errDto));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested || lifetimeCts.IsCancellationRequested)
        {
            return Failure(TapalGatewayStatus.Cancelled, requestId, request.Operation, null, "cancelled",
                "Private gateway transform was cancelled.");
        }
        catch (OperationCanceledException)
        {
            return Failure(TapalGatewayStatus.Unavailable, requestId, request.Operation, null, "request_timeout",
                "Private gateway transform timed out.");
        }
        catch (HttpRequestException)
        {
            return Failure(TapalGatewayStatus.Offline, requestId, request.Operation, null, "gateway_offline",
                "Private gateway could not be reached.");
        }
        catch (JsonException)
        {
            return Failure(TapalGatewayStatus.Error, requestId, request.Operation, null, "invalid_json",
                "Private gateway returned malformed JSON.");
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
            return;

        try { lifetimeCts.Cancel(); } catch { }
        lifetimeCts.Dispose();
        httpClient.Dispose();
    }

    private static TapalGatewayTransformResult Failure(
        TapalGatewayStatus status,
        string? requestId,
        string? operation,
        TimeSpan? retryAfter,
        string errorCode,
        string detail) =>
        new(status, requestId, operation, null, true, Array.Empty<string>(), null, null, retryAfter, errorCode, detail);

    private static async Task<byte[]?> ReadBoundedBytesAsync(HttpResponseMessage response, int maxBytes, CancellationToken ct)
    {
        if (response.Content.Headers.ContentLength is { } contentLength && contentLength > maxBytes)
            return null;

        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var ms = new MemoryStream();
        var buffer = new byte[Math.Min(16 * 1024, maxBytes + 1)];
        while (true)
        {
            var remaining = maxBytes + 1 - (int)ms.Length;
            if (remaining <= 0)
                return null;
            var read = await stream.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, remaining)), ct).ConfigureAwait(false);
            if (read == 0)
                break;
            ms.Write(buffer, 0, read);
            if (ms.Length > maxBytes)
                return null;
        }
        return ms.ToArray();
    }

    private static ErrorDto? TryParseError(byte[] bytes)
    {
        if (bytes.Length == 0) return null;
        try { return JsonSerializer.Deserialize<ErrorDto>(bytes, JsonOptions); }
        catch (JsonException) { return null; }
    }

    private static TimeSpan? ParseRetryAfter(RetryConditionHeaderValue? header)
    {
        if (header is null) return null;
        if (header.Delta is { } delta) return delta >= TimeSpan.Zero ? delta : TimeSpan.Zero;
        if (header.Date is { } date)
        {
            var diff = date - DateTimeOffset.UtcNow;
            return diff >= TimeSpan.Zero ? diff : TimeSpan.Zero;
        }
        return null;
    }

    private static TapalGatewayStatus MapErrorStatus(HttpStatusCode code) => (int)code switch
    {
        401 or 403 => TapalGatewayStatus.Unauthorized,
        429 => TapalGatewayStatus.RateLimited,
        502 or 503 or 504 => TapalGatewayStatus.Unavailable,
        _ => TapalGatewayStatus.Error
    };

    private static string MapStatusCodeName(HttpStatusCode code) => (int)code switch
    {
        401 => "unauthenticated",
        403 => "forbidden",
        429 => "busy",
        502 => "invalid_backend_result",
        503 => "upstream_unavailable",
        504 => "deadline_exceeded",
        _ => $"http_{(int)code}"
    };

    private static string FormatErrorDetail(TapalGatewayStatus status, ErrorDto? err)
    {
        if (err is not null && !string.IsNullOrWhiteSpace(err.Recovery))
            return err.Recovery;
        return status switch
        {
            TapalGatewayStatus.Unauthorized => "Private gateway refused caller authorization.",
            TapalGatewayStatus.RateLimited => "Private gateway is temporarily rate-limited. Wait before retrying.",
            TapalGatewayStatus.Unavailable => "Private gateway assistant service is currently unavailable.",
            _ => "Private gateway returned an error for this request."
        };
    }

    private sealed record VersionDto(
        [property: JsonPropertyName("service")] string Service,
        [property: JsonPropertyName("version")] string Version,
        [property: JsonPropertyName("environment")] string Environment,
        [property: JsonPropertyName("generatedAtUtc")] DateTimeOffset GeneratedAtUtc);

    private sealed record TransformRequestDto(
        [property: JsonPropertyName("schemaVersion")] int SchemaVersion,
        [property: JsonPropertyName("requestId")] string RequestId,
        [property: JsonPropertyName("operation")] string Operation,
        [property: JsonPropertyName("sourceKind")] string SourceKind,
        [property: JsonPropertyName("text")] string Text,
        [property: JsonPropertyName("sourceLanguage")] string? SourceLanguage,
        [property: JsonPropertyName("targetLanguage")] string? TargetLanguage,
        [property: JsonPropertyName("tone")] string Tone,
        [property: JsonPropertyName("length")] string Length,
        [property: JsonPropertyName("noticeRevision")] string NoticeRevision);

    private sealed record TransformResponseDto(
        [property: JsonPropertyName("schemaVersion")] int SchemaVersion,
        [property: JsonPropertyName("requestId")] string RequestId,
        [property: JsonPropertyName("operation")] string Operation,
        [property: JsonPropertyName("suggestedText")] string SuggestedText,
        [property: JsonPropertyName("noticeRevision")] string NoticeRevision,
        [property: JsonPropertyName("sourceLanguage")] string? SourceLanguage,
        [property: JsonPropertyName("targetLanguage")] string? TargetLanguage,
        [property: JsonPropertyName("reviewRequired")] bool ReviewRequired,
        [property: JsonPropertyName("limitations")] IReadOnlyList<string>? Limitations);

    private sealed record ErrorDto(
        [property: JsonPropertyName("schemaVersion")] int SchemaVersion,
        [property: JsonPropertyName("code")] string Code,
        [property: JsonPropertyName("requestId")] string? RequestId,
        [property: JsonPropertyName("recovery")] string Recovery);
}
