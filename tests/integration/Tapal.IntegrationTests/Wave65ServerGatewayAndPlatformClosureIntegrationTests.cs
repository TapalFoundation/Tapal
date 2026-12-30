// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Tapal.Ai;

namespace Tapal.IntegrationTests;

public sealed class Wave65ServerGatewayAndPlatformClosureIntegrationTests
{
    [Fact]
    public async Task Server_gateway_client_communicates_over_real_loopback_tcp_and_preserves_fail_closed_defaults()
    {
        // 1. Unconfigured default keeps all local-first non-AI journeys disabled without HTTP traffic.
        using (var disabledClient = new TapalServerGatewayClient())
        {
            Assert.False(disabledClient.IsConfigured);
            var disabledProbe = await disabledClient.ProbeReadinessAsync();
            Assert.Equal(TapalGatewayStatus.Disabled, disabledProbe.Status);
            Assert.Equal("gateway_not_configured", disabledProbe.ErrorCode);
        }

        // 2. Non-HTTPS plaintext URI is refused unless explicit AllowLoopbackHttpForTesting is opted in.
        Assert.Throws<ArgumentException>(() =>
            new TapalServerGatewayClient(
                new TapalGatewayClientOptions(new Uri("http://127.0.0.1:18443"), AllowLoopbackHttpForTesting: false)));

        // 3. Real TCP loopback listener validates OpenAPI wire requests & status mapping end-to-end.
        const string secretBearer = "w65-loopback-secret-token-never-leak";
        const string sensitiveText = "Private draft paragraph for proofreading.";
        var capturedRequests = new List<RecordedHttpRequest>();
        var capabilityMode = "ready";
        var transformMode = "ok";

        await using var server = new LoopbackHttpServer(req =>
        {
            capturedRequests.Add(req);
            if (req.Path == "/api/version" && req.Method == "GET")
            {
                return HttpJsonResponse(200, new
                {
                    service = "Tapal Server",
                    version = "0.1.0-wave65",
                    environment = "Development",
                    generatedAtUtc = DateTimeOffset.UtcNow
                });
            }

            if (req.Path == "/api/v1/assistant/text-transform/capabilities" && req.Method == "GET")
            {
                return capabilityMode switch
                {
                    "ready" => HttpJsonResponse(200, new
                    {
                        schemaVersion = 1,
                        executionLocation = "server",
                        processor = "wave65-loopback-host",
                        upstreamProcessors = Array.Empty<string>(),
                        noticeRevision = "2026-10",
                        region = "local",
                        retention = "zero",
                        training = "none",
                        cancellation = "supported",
                        deletion = "immediate",
                        dataFields = new[] { "text", "operation", "sourceLanguage", "targetLanguage", "tone", "length" },
                        supportedOperations = new[] { "translate", "proofread", "rewrite" },
                        supportedTones = new[] { "preserve", "neutral", "formal", "friendly" },
                        supportedLengths = new[] { "preserve", "shorter", "longer" },
                        supportedLanguages = new[] { "en", "fr" },
                        supportsLanguageDetection = false,
                        ready = true,
                        unavailableReason = (string?)null
                    }),
                    "unconfigured" => HttpJsonResponse(503, new
                    {
                        schemaVersion = 1,
                        code = "feature_not_configured",
                        requestId = (string?)null,
                        recovery = "keep_original_text"
                    }),
                    "unauthorized" => HttpJsonResponse(401, new
                    {
                        schemaVersion = 1,
                        code = "unauthenticated",
                        requestId = (string?)null,
                        recovery = "authenticate"
                    }),
                    _ => HttpJsonResponse(429, new
                    {
                        schemaVersion = 1,
                        code = "busy",
                        requestId = (string?)null,
                        recovery = "try_later_explicitly"
                    })
                };
            }

            if (req.Path == "/api/v1/assistant/text-transform" && req.Method == "POST")
            {
                using var doc = JsonDocument.Parse(req.Body);
                var root = doc.RootElement;
                var reqId = root.GetProperty("requestId").GetString()!;
                Assert.True(Guid.TryParseExact(reqId, "D", out _));
                Assert.Equal(1, root.GetProperty("schemaVersion").GetInt32());
                Assert.Equal("2026-10", root.GetProperty("noticeRevision").GetString());

                return transformMode switch
                {
                    "ok" => HttpJsonResponse(200, new
                    {
                        schemaVersion = 1,
                        requestId = reqId,
                        operation = root.GetProperty("operation").GetString(),
                        suggestedText = "Private draft paragraph for proofreading (reviewed).",
                        noticeRevision = "2026-10",
                        sourceLanguage = "en",
                        targetLanguage = (string?)null,
                        reviewRequired = true,
                        limitations = new[] { "unverified_machine_suggestion" }
                    }),
                    "busy" => HttpJsonResponse(429, new
                    {
                        schemaVersion = 1,
                        code = "busy",
                        requestId = reqId,
                        recovery = "try_later_explicitly"
                    }, extraHeaders: "Retry-After: 5\r\n"),
                    _ => HttpJsonResponse(401, new
                    {
                        schemaVersion = 1,
                        code = "unauthenticated",
                        requestId = reqId,
                        recovery = "authenticate"
                    })
                };
            }

            return HttpJsonResponse(404, new { schemaVersion = 1, code = "not_found", requestId = (string?)null, recovery = "keep_original_text" });
        });

        using var client = new TapalServerGatewayClient(
            new TapalGatewayClientOptions(server.BaseUri, AllowLoopbackHttpForTesting: true),
            new StaticTokenProvider(secretBearer));

        Assert.True(client.IsConfigured);

        // Ready probe over real TCP loopback.
        var readyProbe = await client.ProbeReadinessAsync();
        Assert.Equal(TapalGatewayStatus.Ready, readyProbe.Status);
        Assert.Equal("Tapal Server", readyProbe.ServiceName);
        Assert.NotNull(readyProbe.Capabilities);
        Assert.Contains("proofread", readyProbe.Capabilities!.SupportedOperations);

        // 503 feature_not_configured probe.
        capabilityMode = "unconfigured";
        var unconfigProbe = await client.ProbeReadinessAsync();
        Assert.Equal(TapalGatewayStatus.Unavailable, unconfigProbe.Status);
        Assert.Equal("feature_not_configured", unconfigProbe.ErrorCode);

        // 401 unauthorized probe.
        capabilityMode = "unauthorized";
        var unauthProbe = await client.ProbeReadinessAsync();
        Assert.Equal(TapalGatewayStatus.Unauthorized, unauthProbe.Status);

        // 429 rate-limited probe.
        capabilityMode = "busy";
        var busyProbe = await client.ProbeReadinessAsync();
        Assert.Equal(TapalGatewayStatus.RateLimited, busyProbe.Status);

        // Authenticated transform roundtrip over real TCP loopback.
        transformMode = "ok";
        var okResult = await client.TransformTextAsync(
            new TapalGatewayTransformRequest(
                "proofread",
                "draftSelection",
                sensitiveText,
                SourceLanguage: "en",
                Tone: "preserve",
                Length: "preserve",
                NoticeRevision: "2026-10"));
        Assert.True(okResult.Succeeded);
        Assert.Equal(TapalGatewayStatus.Ready, okResult.Status);
        Assert.True(okResult.ReviewRequired);
        Assert.Contains("reviewed", okResult.SuggestedText, StringComparison.Ordinal);

        var postReq = Assert.Single(capturedRequests, r => r.Path == "/api/v1/assistant/text-transform" && r.Method == "POST");
        Assert.Equal($"Bearer {secretBearer}", postReq.Authorization);

        // 429 with Retry-After preserves backoff and never leaks token.
        transformMode = "busy";
        var busyResult = await client.TransformTextAsync(
            new TapalGatewayTransformRequest("proofread", "draftSelection", sensitiveText, "en"));
        Assert.Equal(TapalGatewayStatus.RateLimited, busyResult.Status);
        Assert.Equal(TimeSpan.FromSeconds(5), busyResult.RetryAfter);
        Assert.DoesNotContain(secretBearer, busyResult.Detail, StringComparison.Ordinal);

        // 401 never leaks bearer token into ErrorCode or Detail.
        transformMode = "unauthenticated";
        var unauthResult = await client.TransformTextAsync(
            new TapalGatewayTransformRequest("proofread", "draftSelection", sensitiveText, "en"));
        Assert.Equal(TapalGatewayStatus.Unauthorized, unauthResult.Status);
        Assert.Equal("unauthenticated", unauthResult.ErrorCode);
        Assert.DoesNotContain(secretBearer, unauthResult.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Three_repo_OpenAPI_contracts_are_byte_identical_and_non_AI_Server_routes_remain_zero()
    {
        var tapalRoot = FindTapalWorkspaceRoot();
        var serverSpec = Path.Combine(tapalRoot, "Repositories", "Server", "src", "Tapal.Api", "openapi", "TapalServer.json");
        var appSpec = Path.Combine(tapalRoot, "Repositories", "App", "contracts", "tapal-server.openapi.json");
        var websiteSpec = Path.Combine(tapalRoot, "Repositories", "Website", "contracts", "tapal-server.openapi.json");
        var dispositionDoc = Path.Combine(tapalRoot, "Repositories", "Server", "docs", "architecture", "non-ai-gateway-disposition.md");

        Assert.True(File.Exists(serverSpec), $"Missing {serverSpec}");
        Assert.True(File.Exists(appSpec), $"Missing {appSpec}");
        Assert.True(File.Exists(websiteSpec), $"Missing {websiteSpec}");
        Assert.True(File.Exists(dispositionDoc), $"Missing {dispositionDoc}");

        var serverBytes = await File.ReadAllBytesAsync(serverSpec);
        var appBytes = await File.ReadAllBytesAsync(appSpec);
        var websiteBytes = await File.ReadAllBytesAsync(websiteSpec);

        Assert.Equal(serverBytes, appBytes);
        Assert.Equal(serverBytes, websiteBytes);

        using var doc = JsonDocument.Parse(appBytes);
        var pathNames = doc.RootElement
            .GetProperty("paths")
            .EnumerateObject()
            .Select(p => p.Name)
            .OrderBy(p => p, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(
            [
                "/api/v1/assistant/text-transform",
                "/api/v1/assistant/text-transform/capabilities",
                "/api/version",
            ],
            pathNames);
    }

    [Fact]
    public async Task Multiplatform_projects_and_staged_mobile_smoke_scripts_preserve_app_isolation_and_privacy_bounds()
    {
        var appRoot = FindAppRoot();
        var iosCsproj = await File.ReadAllTextAsync(Path.Combine(appRoot, "src", "Tapal.Platform.iOS", "Tapal.Platform.iOS.csproj"));
        var iosPlist = await File.ReadAllTextAsync(Path.Combine(appRoot, "src", "Tapal.Platform.iOS", "Info.plist"));
        var androidCsproj = await File.ReadAllTextAsync(Path.Combine(appRoot, "src", "Tapal.Platform.Android", "Tapal.Platform.Android.csproj"));
        var androidManifest = await File.ReadAllTextAsync(Path.Combine(appRoot, "src", "Tapal.Platform.Android", "Properties", "AndroidManifest.xml"));
        var desktopCsproj = await File.ReadAllTextAsync(Path.Combine(appRoot, "src", "Tapal.Platform.Desktop", "Tapal.Platform.Desktop.csproj"));

        foreach (var content in new[] { iosCsproj, androidCsproj, desktopCsproj })
        {
            Assert.DoesNotContain("Tapal.Server", content, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(".gguf", content, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(".onnx", content, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(".safetensors", content, StringComparison.OrdinalIgnoreCase);
        }

        Assert.Contains("<ApplicationId>com.tapal.app</ApplicationId>", iosCsproj, StringComparison.Ordinal);
        Assert.Contains("<string>com.tapal.app</string>", iosPlist, StringComparison.Ordinal);
        Assert.Contains("<ApplicationId>com.tapal.app</ApplicationId>", androidCsproj, StringComparison.Ordinal);
        Assert.Contains("android:allowBackup=\"false\"", androidManifest, StringComparison.Ordinal);

        var iosScript = Path.Combine(appRoot, "scripts", "stage-ios-simulator-smoke-wave65.sh");
        var androidScript = Path.Combine(appRoot, "scripts", "stage-android-emulator-smoke-wave65.sh");
        Assert.True(File.Exists(iosScript), $"Missing {iosScript}");
        Assert.True(File.Exists(androidScript), $"Missing {androidScript}");
        var iosCommands = StripShellComments(await File.ReadAllTextAsync(iosScript));
        var androidCommands = StripShellComments(await File.ReadAllTextAsync(androidScript));
        Assert.DoesNotContain("simctl erase", iosCommands, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("pm clear", androidCommands, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("pm uninstall", androidCommands, StringComparison.OrdinalIgnoreCase);
    }

    private static string StripShellComments(string script) =>
        string.Join('\n', script.Split('\n').Where(line => !line.TrimStart().StartsWith('#')));

    private static string HttpJsonResponse(int statusCode, object payload, string extraHeaders = "")
    {
        var json = JsonSerializer.Serialize(payload, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var bodyBytes = Encoding.UTF8.GetByteCount(json);
        var reason = statusCode switch
        {
            200 => "OK",
            401 => "Unauthorized",
            404 => "Not Found",
            429 => "Too Many Requests",
            503 => "Service Unavailable",
            _ => "Status"
        };
        return $"HTTP/1.1 {statusCode} {reason}\r\n" +
               $"Content-Type: application/json; charset=utf-8\r\n" +
               $"Cache-Control: no-store\r\n" +
               $"Content-Length: {bodyBytes}\r\n" +
               $"Connection: close\r\n" +
               extraHeaders +
               "\r\n" +
               json;
    }

    private static string FindAppRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "scripts", "package-tapal.sh")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate Tapal App repository root.");
    }

    private static string FindTapalWorkspaceRoot()
    {
        var appRoot = new DirectoryInfo(FindAppRoot());
        var root = appRoot.Parent?.Parent ?? throw new DirectoryNotFoundException("Could not locate Tapal root directory.");
        return root.FullName;
    }

    private sealed class StaticTokenProvider(string? token) : ITapalGatewayTokenProvider
    {
        public Task<string?> GetBearerTokenAsync(CancellationToken ct = default) => Task.FromResult(token);
    }

    private sealed record RecordedHttpRequest(string Method, string Path, string? Authorization, string Body);

    private sealed class LoopbackHttpServer : IAsyncDisposable
    {
        private readonly TcpListener listener;
        private readonly Func<RecordedHttpRequest, string> responder;
        private readonly CancellationTokenSource cts = new();
        private readonly Task acceptLoop;

        public LoopbackHttpServer(Func<RecordedHttpRequest, string> responder)
        {
            this.responder = responder;
            listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            BaseUri = new Uri($"http://127.0.0.1:{port}/");
            acceptLoop = Task.Run(ServeAsync);
        }

        public Uri BaseUri { get; }

        private async Task ServeAsync()
        {
            while (!cts.IsCancellationRequested)
            {
                TcpClient? tcp = null;
                try
                {
                    tcp = await listener.AcceptTcpClientAsync(cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }

                using (tcp)
                {
                    await HandleConnectionAsync(tcp).ConfigureAwait(false);
                }
            }
        }

        private async Task HandleConnectionAsync(TcpClient tcp)
        {
            await using var stream = tcp.GetStream();
            var headerBytes = new MemoryStream();
            var one = new byte[1];
            var matchCount = 0;
            while (headerBytes.Length < 65536)
            {
                var read = await stream.ReadAsync(one.AsMemory(0, 1), cts.Token).ConfigureAwait(false);
                if (read == 0) return;
                headerBytes.WriteByte(one[0]);
                matchCount = (matchCount, one[0]) switch
                {
                    (0, (byte)'\r') => 1,
                    (1, (byte)'\n') => 2,
                    (2, (byte)'\r') => 3,
                    (3, (byte)'\n') => 4,
                    (_, (byte)'\r') => 1,
                    _ => 0,
                };
                if (matchCount == 4) break;
            }

            var headerText = Encoding.ASCII.GetString(headerBytes.ToArray());
            var lines = headerText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
            if (lines.Length == 0) return;
            var requestLineParts = lines[0].Split(' ', 3);
            var method = requestLineParts[0];
            var path = requestLineParts.Length > 1 ? requestLineParts[1] : "/";

            string? auth = null;
            var contentLength = 0;
            var isChunked = false;
            for (var i = 1; i < lines.Length; i++)
            {
                var colon = lines[i].IndexOf(':');
                if (colon <= 0) continue;
                var key = lines[i][..colon].Trim();
                var value = lines[i][(colon + 1)..].Trim();
                if (key.Equals("Authorization", StringComparison.OrdinalIgnoreCase)) auth = value;
                else if (key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)) int.TryParse(value, out contentLength);
                else if (key.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase) &&
                         value.Contains("chunked", StringComparison.OrdinalIgnoreCase)) isChunked = true;
            }

            var body = string.Empty;
            if (isChunked)
            {
                body = await ReadChunkedBodyAsync(stream, cts.Token).ConfigureAwait(false);
            }
            else if (contentLength > 0)
            {
                var bodyBuf = new byte[contentLength];
                await ReadExactAsync(stream, bodyBuf, 0, contentLength, cts.Token).ConfigureAwait(false);
                body = Encoding.UTF8.GetString(bodyBuf);
            }

            var rawResponse = responder(new RecordedHttpRequest(method, path, auth, body));
            var respBytes = Encoding.UTF8.GetBytes(rawResponse);
            await stream.WriteAsync(respBytes, cts.Token).ConfigureAwait(false);
            await stream.FlushAsync(cts.Token).ConfigureAwait(false);
        }

        private static async Task<string> ReadChunkedBodyAsync(NetworkStream stream, CancellationToken ct)
        {
            using var ms = new MemoryStream();
            while (true)
            {
                var line = await ReadAsciiLineAsync(stream, ct).ConfigureAwait(false);
                var semi = line.IndexOf(';');
                var hex = (semi >= 0 ? line[..semi] : line).Trim();
                if (hex.Length == 0) continue;
                var chunkSize = Convert.ToInt32(hex, 16);
                if (chunkSize == 0)
                {
                    while ((await ReadAsciiLineAsync(stream, ct).ConfigureAwait(false)).Length > 0) { }
                    break;
                }

                var chunkBuf = new byte[chunkSize];
                await ReadExactAsync(stream, chunkBuf, 0, chunkSize, ct).ConfigureAwait(false);
                ms.Write(chunkBuf, 0, chunkSize);
                var crlf = new byte[2];
                await ReadExactAsync(stream, crlf, 0, 2, ct).ConfigureAwait(false);
            }
            return Encoding.UTF8.GetString(ms.ToArray());
        }

        private static async Task<string> ReadAsciiLineAsync(NetworkStream stream, CancellationToken ct)
        {
            var lineBytes = new MemoryStream();
            var one = new byte[1];
            while (lineBytes.Length < 4096)
            {
                var n = await stream.ReadAsync(one.AsMemory(0, 1), ct).ConfigureAwait(false);
                if (n == 0) break;
                lineBytes.WriteByte(one[0]);
                var buf = lineBytes.GetBuffer();
                var len = (int)lineBytes.Length;
                if (len >= 2 && buf[len - 2] == (byte)'\r' && buf[len - 1] == (byte)'\n')
                    return Encoding.ASCII.GetString(buf, 0, len - 2);
            }
            return Encoding.ASCII.GetString(lineBytes.ToArray());
        }

        private static async Task ReadExactAsync(NetworkStream stream, byte[] buffer, int offset, int count, CancellationToken ct)
        {
            var read = 0;
            while (read < count)
            {
                var n = await stream.ReadAsync(buffer.AsMemory(offset + read, count - read), ct).ConfigureAwait(false);
                if (n == 0) break;
                read += n;
            }
        }

        public async ValueTask DisposeAsync()
        {
            cts.Cancel();
            listener.Stop();
            try { await acceptLoop.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            cts.Dispose();
        }
    }
}
