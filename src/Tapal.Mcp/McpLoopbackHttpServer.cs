using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Tapal.Mcp;

public sealed record McpLoopbackServerStatus(
    bool IsRunning,
    Uri? Endpoint,
    string Detail);

public interface IMcpLoopbackServer
{
    bool IsRunning { get; }

    Uri? Endpoint { get; }

    Task<McpLoopbackServerStatus> StartAsync(
        string host,
        int port,
        CancellationToken cancellationToken);

    /// <summary>
    /// Stops admission and joins the accept loop and every admitted request.
    /// Caller cancellation or the finite join deadline stops only this wait,
    /// not the shared drain. Dependent services must remain alive until
    /// JoinStoppedAsync succeeds.
    /// </summary>
    Task StopAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Joins the shared stop drain after StopAsync has closed admission. Unlike
    /// StopAsync, this has no internal timeout; cancellation ends only this
    /// caller's wait. A successful return proves the accept loop and admitted
    /// handlers of that stop have finished.
    /// </summary>
    Task JoinStoppedAsync(CancellationToken cancellationToken);
}

public sealed class McpLoopbackHttpServer : IMcpLoopbackServer
{
    public const int MaximumRequestBodyBytes = 1024 * 1024;

    private const int MaximumConcurrentRequests = 16;
    private const int MaximumActiveSessions = 64;
    private const int MaximumSessionHeaderLength = 128;
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan SessionIdleTimeout = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan StopJoinTimeout = TimeSpan.FromSeconds(5);
    private readonly McpJsonRpcEndpoint endpoint;
    private readonly object gate = new();
    private readonly SemaphoreSlim requestSlots = new(MaximumConcurrentRequests, MaximumConcurrentRequests);
    private readonly HashSet<Task> admittedHandlers = [];
    private readonly Dictionary<string, HttpSessionEntry> activeSessions = new(StringComparer.Ordinal);
    private HttpListener? listener;
    private CancellationTokenSource? listenerCancellation;
    private Task? listenerTask;
    private Task? stoppingTask;

    private sealed class HttpSessionEntry
    {
        internal HttpSessionEntry(
            string sessionId,
            McpAlternateProtocolSession session,
            McpStdioRequestLedger ledger,
            DateTimeOffset nowUtc)
        {
            SessionId = sessionId;
            Session = session;
            Ledger = ledger;
            LastSeenUtc = nowUtc;
        }

        internal object Sync { get; } = new();
        internal string SessionId { get; }
        internal McpAlternateProtocolSession Session { get; }
        internal McpStdioRequestLedger Ledger { get; }
        internal DateTimeOffset LastSeenUtc { get; set; }
        internal bool Closed { get; private set; }

        internal void Close()
        {
            lock (Sync)
            {
                Closed = true;
                Session.Close();
                Ledger.Close();
            }
        }
    }

    public McpLoopbackHttpServer(McpJsonRpcEndpoint endpoint)
    {
        this.endpoint = endpoint;
    }

    public bool IsRunning => listener?.IsListening == true;

    public Uri? Endpoint { get; private set; }

    public Task<McpLoopbackServerStatus> StartAsync(
        string host,
        int port,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!LoopbackBindingPolicy.IsAllowedHost(host))
        {
            throw new InvalidOperationException("Tapal MCP HTTP can only bind to loopback hosts.");
        }

        lock (gate)
        {
            if (stoppingTask is { } previousStop)
            {
                if (!previousStop.IsCompletedSuccessfully)
                {
                    return Task.FromResult(new McpLoopbackServerStatus(
                        false, null, "The previous listener is still stopping or needs review."));
                }

                stoppingTask = null;
            }

            if (IsRunning)
            {
                return Task.FromResult(new McpLoopbackServerStatus(true, Endpoint, "Already running"));
            }

            if (listener is not null)
            {
                return Task.FromResult(new McpLoopbackServerStatus(
                    false, null, "The previous listener must be stopped before restarting."));
            }

            var path = "mcp/";
            var prefix = $"http://{host}:{port}/{path}";
            var nextListener = new HttpListener();
            CancellationTokenSource? nextCancellation = null;
            Task? nextTask = null;
            try
            {
                nextListener.Prefixes.Add(prefix);
                nextListener.Start();
                nextCancellation = new CancellationTokenSource();
                var nextEndpoint = new Uri(prefix);
                var nextToken = nextCancellation.Token;
                nextTask = Task.Run(() => ListenAsync(nextListener, nextToken));

                // The accept task can start before these assignments, but it
                // cannot admit a handler until it acquires this same gate.
                listener = nextListener;
                listenerCancellation = nextCancellation;
                Endpoint = nextEndpoint;
                listenerTask = nextTask;
                return Task.FromResult(new McpLoopbackServerStatus(true, nextEndpoint, "Started"));
            }
            catch
            {
                listener = null;
                listenerCancellation = null;
                listenerTask = null;
                Endpoint = null;
                try { nextCancellation?.Cancel(); }
                catch (Exception) { }
                try { nextListener.Close(); }
                catch (Exception) { }

                if (nextTask is null)
                {
                    nextCancellation?.Dispose();
                }
                else
                {
                    // Do not dispose the token source while the unpublished
                    // accept task may still be unwinding after listener close.
                    _ = nextTask.ContinueWith(
                        static (finished, state) =>
                        {
                            _ = finished.Exception;
                            ((CancellationTokenSource)state!).Dispose();
                        },
                        nextCancellation,
                        CancellationToken.None,
                        TaskContinuationOptions.ExecuteSynchronously,
                        TaskScheduler.Default);
                }

                throw;
            }
        }
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        HttpListener? currentListener = null;
        CancellationTokenSource? currentCancellation = null;
        Task? currentTask = null;
        TaskCompletionSource? completion = null;
        Task stop;
        lock (gate)
        {
            if (stoppingTask is { } pendingStop)
            {
                stop = pendingStop;
            }
            else if (listener is null)
            {
                stop = Task.CompletedTask;
            }
            else
            {
                currentListener = listener;
                currentCancellation = listenerCancellation;
                currentTask = listenerTask;
                listener = null;
                listenerCancellation = null;
                listenerTask = null;
                Endpoint = null;
                completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                stoppingTask = stop = completion.Task;
            }
        }

        if (completion is not null)
        {
            // The shared drain continues if one caller gives up waiting. A later
            // StopAsync can join it; StartAsync holds until it succeeds.
            _ = stop.ContinueWith(
                static finished => _ = finished.Exception,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            // Cancellation callbacks and native listener close can block before
            // the drain's first await. Queue them off this caller so its finite
            // join deadline also covers that synchronous work.
            var drainWorker = Task.Run(() => DrainStoppedListenerAsync(
                currentListener!, currentCancellation!, currentTask!, completion));
            _ = drainWorker.ContinueWith(
                static (finished, state) =>
                {
                    var drainCompletion = (TaskCompletionSource)state!;
                    if (finished.IsFaulted)
                        drainCompletion.TrySetException(finished.Exception!);
                    else if (finished.IsCanceled)
                        drainCompletion.TrySetCanceled();
                },
                completion,
                CancellationToken.None,
                TaskContinuationOptions.NotOnRanToCompletion | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        // A pre-canceled caller still initiates or observes the shared drain.
        // A timed-out caller must retain dependencies and may retry this join;
        // the admitted tool, response and request slot remain handler-owned.
        cancellationToken.ThrowIfCancellationRequested();
        return stop.WaitAsync(StopJoinTimeout, cancellationToken);
    }

    public Task JoinStoppedAsync(CancellationToken cancellationToken)
    {
        Task stop;
        lock (gate)
        {
            if (listener is not null)
                throw new InvalidOperationException("The MCP listener has not been stopped.");
            stop = stoppingTask ?? Task.CompletedTask;
        }

        return stop.WaitAsync(cancellationToken);
    }

    private async Task DrainStoppedListenerAsync(
        HttpListener stoppedListener,
        CancellationTokenSource stoppedCancellation,
        Task acceptLoop,
        TaskCompletionSource completion)
    {
        Exception? failure = null;
        try
        {
            try { stoppedCancellation.Cancel(); }
            catch (Exception exception) { failure = exception; }
            try { stoppedListener.Stop(); }
            catch (Exception exception) { failure ??= exception; }
            try { stoppedListener.Close(); }
            catch (Exception exception) { failure ??= exception; }

            try { await acceptLoop.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            catch (HttpListenerException) { }
            catch (ObjectDisposedException) { }
            catch (Exception exception) { failure ??= exception; }

            // The accept loop has exited, so no new handler can be registered
            // for this listener. Every admitted request now has one tracked task.
            Task[] handlers = [];
            try
            {
                lock (gate)
                {
                    handlers = admittedHandlers.ToArray();
                }
            }
            catch (Exception exception) { failure ??= exception; }

            try { await Task.WhenAll(handlers).ConfigureAwait(false); }
            catch (Exception exception) { failure ??= exception; }

            CloseAllSessions();
        }
        finally
        {
            try { stoppedCancellation.Dispose(); }
            catch (Exception exception) { failure ??= exception; }
            if (failure is null)
            {
                completion.TrySetResult();
            }
            else
            {
                completion.TrySetException(failure);
            }
        }
    }

    private async Task ListenAsync(
        HttpListener activeListener,
        CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested && activeListener.IsListening)
        {
            HttpListenerContext context;
            try
            {
                context = await activeListener.GetContextAsync();
            }
            catch (HttpListenerException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }

            TaskCompletionSource? completion = null;
            lock (gate)
            {
                if (ReferenceEquals(listener, activeListener) &&
                    !cancellationToken.IsCancellationRequested)
                {
                    completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    admittedHandlers.Add(completion.Task);
                }
            }

            if (completion is null)
            {
                // Stop won the admission race after GetContextAsync returned.
                // This request never enters the shared tool or store path.
                try { context.Response.Close(); }
                catch (Exception) { }
                break;
            }

            _ = RunTrackedHandlerAsync(context, cancellationToken, completion);
        }
    }

    private async Task RunTrackedHandlerAsync(
        HttpListenerContext context,
        CancellationToken cancellationToken,
        TaskCompletionSource completion)
    {
        try
        {
            await HandleContextAsync(context, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // HandleContextAsync already attempts a safe error response. Keep
            // unexpected faults observed and, above all, joinable by StopAsync.
            try { context.Response.Close(); }
            catch (Exception) { }
        }
        finally
        {
            lock (gate)
            {
                admittedHandlers.Remove(completion.Task);
            }

            completion.TrySetResult();
        }
    }

    private async Task HandleContextAsync(
        HttpListenerContext context,
        CancellationToken cancellationToken)
    {
        var slotAcquired = false;
        try
        {
            slotAcquired = await requestSlots.WaitAsync(TimeSpan.Zero, cancellationToken);
            if (!slotAcquired)
            {
                await TryWriteErrorAsync(
                    context,
                    HttpStatusCode.TooManyRequests,
                    "Too many concurrent MCP requests.");
                return;
            }

            using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutSource.CancelAfter(RequestTimeout);
            var requestCancellation = timeoutSource.Token;
            var requestHost = context.Request.Url?.Host ?? string.Empty;
            if (!LoopbackBindingPolicy.IsAllowedHost(requestHost))
            {
                await WriteJsonAsync(
                    context,
                    HttpStatusCode.BadRequest,
                    McpJson.Object(("error", "Host must be loopback.")),
                    requestCancellation);
                return;
            }

            if (!IsAllowedOrigin(context.Request))
            {
                await WriteJsonAsync(
                    context,
                    HttpStatusCode.Forbidden,
                    McpJson.Object(("error", "Origin is not permitted for this MCP endpoint.")),
                    requestCancellation);
                return;
            }

            if (context.Request.Url is not { AbsolutePath: "/mcp/", Query: "" })
            {
                await WriteJsonAsync(
                    context,
                    HttpStatusCode.NotFound,
                    McpJson.Object(("error", "MCP endpoint was not found.")),
                    requestCancellation);
                return;
            }

            if (context.Request.HttpMethod == "DELETE")
            {
                await HandleDeleteSessionAsync(context, requestCancellation);
                return;
            }

            if (context.Request.HttpMethod != "POST")
            {
                await WriteJsonAsync(
                    context,
                    HttpStatusCode.MethodNotAllowed,
                    McpJson.Object(("error", "Use POST /mcp/ for JSON-RPC.")),
                    requestCancellation);
                return;
            }

            var body = await ReadBoundedBodyAsync(context.Request.InputStream, requestCancellation);
            if (body is null)
            {
                await WriteJsonAsync(
                    context,
                    HttpStatusCode.RequestEntityTooLarge,
                    McpJson.Object(("error", "MCP request body is too large.")),
                    requestCancellation);
                return;
            }

            using var document = JsonDocument.Parse(
                body,
                new JsonDocumentOptions { MaxDepth = 64 });
            var requestRoot = document.RootElement;
            var bearerToken = BearerToken(context.Request.Headers["Authorization"]);

            // Preserve endpoint-native JSON-RPC envelope validation errors (-32600)
            // and silent non-initialized notifications before session lookup.
            var hasValidEnvelope = McpStdioRequestLedger.IsRequestEnvelope(requestRoot) ||
                (requestRoot.ValueKind == JsonValueKind.Object &&
                 !requestRoot.TryGetProperty("id", out _) &&
                 requestRoot.TryGetProperty("jsonrpc", out var notifVersion) &&
                 notifVersion.ValueKind == JsonValueKind.String && notifVersion.GetString() == "2.0" &&
                 requestRoot.TryGetProperty("method", out var notifMethod) &&
                 notifMethod.ValueKind == JsonValueKind.String &&
                 notifMethod.GetString() == "notifications/initialized");
            if (!hasValidEnvelope)
            {
                var malformedOrIgnored = await endpoint.HandleAsync(
                    requestRoot,
                    bearerToken,
                    requestCancellation);
                await WriteRpcResponseAsync(context, malformedOrIgnored, sessionIdHeader: null, requestCancellation);
                return;
            }

            if (!TryReadSessionHeader(context.Request, out var incomingSessionId))
            {
                var idNode = McpJsonRpcEndpoint.TryParseRequestId(requestRoot, out var hasInvalidHeaderId, out _, out _);
                if (hasInvalidHeaderId)
                {
                    await WriteRpcResponseAsync(
                        context,
                        McpJsonRpcEndpoint.CreateRpcError(idNode, -32600, "Invalid MCP session header."),
                        sessionIdHeader: null,
                        requestCancellation);
                }
                else
                {
                    await WriteJsonAsync(
                        context,
                        HttpStatusCode.BadRequest,
                        McpJson.Object(("error", "Invalid Mcp-Session-Id header.")),
                        requestCancellation);
                }

                return;
            }

            var rpcIdNode = McpJsonRpcEndpoint.TryParseRequestId(requestRoot, out var hasId, out var idElement, out var method);
            if (hasId && !McpStdioRequestLedger.IsBoundedId(idElement))
            {
                // Preserve exact auth/policy order before invalid-ID framing if unauthenticated,
                // or delegate malformed id (float/object) to HandleAsync.
                var fallbackIdCheck = McpJsonRpcEndpoint.TryParseRequestId(requestRoot, out _, out _, out _);
                if (fallbackIdCheck is null)
                {
                    var invalidEnvelopeResponse = await endpoint.HandleAsync(requestRoot, bearerToken, requestCancellation);
                    await WriteRpcResponseAsync(context, invalidEnvelopeResponse, sessionIdHeader: null, requestCancellation);
                    return;
                }
            }

            var client = await endpoint.AuthenticateClientAsync(bearerToken, requestCancellation);
            var permission = client is null
                ? HelperAccessPermission.Allowed
                : await endpoint.CheckAdmissionAsync(requestCancellation);

            if (!hasId)
            {
                // notifications/initialized
                if (client is not null &&
                    permission == HelperAccessPermission.Allowed &&
                    incomingSessionId is not null &&
                    TryGetActiveSession(incomingSessionId, out var initNotifyEntry))
                {
                    lock (initNotifyEntry.Sync)
                    {
                        if (!initNotifyEntry.Closed && initNotifyEntry.Ledger.MatchesIdentity(client))
                        {
                            initNotifyEntry.LastSeenUtc = DateTimeOffset.UtcNow;
                            var paramsElement = requestRoot.TryGetProperty("params", out var p) ? p : (JsonElement?)null;
                            initNotifyEntry.Session.AcceptInitialized(paramsElement, client);
                        }
                    }
                }

                await WriteRpcResponseAsync(context, response: null, sessionIdHeader: null, requestCancellation);
                return;
            }

            if (client is null)
            {
                await WriteRpcResponseAsync(
                    context,
                    McpJsonRpcEndpoint.CreateRpcError(rpcIdNode, -32001, "MCP client token is missing, invalid, or revoked."),
                    sessionIdHeader: null,
                    requestCancellation);
                return;
            }

            if (permission != HelperAccessPermission.Allowed)
            {
                await WriteRpcResponseAsync(
                    context,
                    McpJsonRpcEndpoint.CreateRpcError(rpcIdNode, -32003, HelperAccessAdmission.DenialMessage(permission)),
                    sessionIdHeader: null,
                    requestCancellation);
                return;
            }

            if (!McpStdioRequestLedger.IsBoundedId(idElement))
            {
                await WriteRpcResponseAsync(
                    context,
                    McpJsonRpcEndpoint.CreateRpcError(rpcIdNode, -32600, "MCP request ID is invalid or exceeds the session limit."),
                    sessionIdHeader: null,
                    requestCancellation);
                return;
            }

            string? responseSessionHeader = null;
            JsonNode? response;
            if (method == "initialize" && incomingSessionId is null)
            {
                var paramsElement = requestRoot.TryGetProperty("params", out var p) ? p : (JsonElement?)null;
                if (!McpAlternateInitializeParameters.TryRead(paramsElement, out _))
                {
                    await WriteRpcResponseAsync(
                        context,
                        McpJsonRpcEndpoint.CreateRpcError(rpcIdNode, -32602, "Invalid initialize params."),
                        sessionIdHeader: null,
                        requestCancellation);
                    return;
                }

                if (!TryAllocateSession(client, out var createdEntry))
                {
                    await WriteRpcResponseAsync(
                        context,
                        McpJsonRpcEndpoint.CreateRpcError(rpcIdNode, -32002, "Too many active MCP sessions."),
                        sessionIdHeader: null,
                        requestCancellation);
                    return;
                }

                McpStdioRequestIdDecision initIdDecision;
                lock (createdEntry.Sync)
                {
                    initIdDecision = createdEntry.Ledger.Reserve(idElement);
                }

                if (initIdDecision != McpStdioRequestIdDecision.Accepted)
                {
                    RemoveAndCloseSession(createdEntry);
                    await WriteRpcResponseAsync(
                        context,
                        McpJsonRpcEndpoint.CreateRpcError(rpcIdNode, -32600, "MCP request ID is invalid or exceeds the session limit."),
                        sessionIdHeader: null,
                        requestCancellation);
                    return;
                }

                response = await endpoint.HandleSessionAsync(
                    requestRoot,
                    bearerToken,
                    createdEntry.Session,
                    requestCancellation);
                if (response is JsonObject responseObj && responseObj.ContainsKey("result"))
                {
                    responseSessionHeader = createdEntry.SessionId;
                }
                else
                {
                    RemoveAndCloseSession(createdEntry);
                }
            }
            else
            {
                if (incomingSessionId is null || !TryGetActiveSession(incomingSessionId, out var sessionEntry))
                {
                    await WriteRpcResponseAsync(
                        context,
                        McpJsonRpcEndpoint.CreateRpcError(rpcIdNode, -32002, "MCP session is not ready."),
                        sessionIdHeader: null,
                        requestCancellation);
                    return;
                }

                JsonNode? immediateError = null;
                lock (sessionEntry.Sync)
                {
                    if (sessionEntry.Closed)
                    {
                        immediateError = McpJsonRpcEndpoint.CreateRpcError(rpcIdNode, -32002, "MCP session is not ready.");
                    }
                    else if (!sessionEntry.Ledger.MatchesIdentity(client))
                    {
                        immediateError = McpJsonRpcEndpoint.CreateRpcError(
                            rpcIdNode, -32001, "MCP client identity is no longer valid for this MCP session.");
                    }
                    else
                    {
                        sessionEntry.LastSeenUtc = DateTimeOffset.UtcNow;
                        var idDecision = sessionEntry.Ledger.Reserve(idElement);
                        if (idDecision != McpStdioRequestIdDecision.Accepted)
                        {
                            var message = idDecision switch
                            {
                                McpStdioRequestIdDecision.Duplicate => "MCP request ID was already used in this MCP session.",
                                McpStdioRequestIdDecision.Exhausted => "MCP session request-ID capacity is exhausted; start a new session.",
                                McpStdioRequestIdDecision.Closed => "MCP session is not ready.",
                                _ => "MCP request ID is invalid or exceeds the session limit."
                            };
                            var code = idDecision == McpStdioRequestIdDecision.Closed ? -32002 : -32600;
                            immediateError = McpJsonRpcEndpoint.CreateRpcError(rpcIdNode, code, message);
                        }
                        else if (method == "initialize")
                        {
                            immediateError = McpJsonRpcEndpoint.CreateRpcError(rpcIdNode, -32002, "MCP session is not ready for initialize.");
                        }
                        else
                        {
                            var readiness = sessionEntry.Session.CheckReady(client);
                            if (readiness != McpAlternateSessionDecision.Accepted)
                            {
                                var code = readiness is McpAlternateSessionDecision.WrongIdentity or McpAlternateSessionDecision.InvalidIdentity
                                    ? -32001
                                    : -32002;
                                immediateError = McpJsonRpcEndpoint.CreateRpcError(rpcIdNode, code, "MCP session is not ready.");
                            }
                        }
                    }
                }

                response = immediateError ?? await endpoint.HandleSessionAsync(
                    requestRoot,
                    bearerToken,
                    sessionEntry.Session,
                    requestCancellation);
            }

            await WriteRpcResponseAsync(context, response, responseSessionHeader, requestCancellation);
        }
        catch (JsonException)
        {
            await TryWriteErrorAsync(
                context,
                HttpStatusCode.BadRequest,
                "MCP request body must contain valid JSON.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            await TryWriteErrorAsync(
                context,
                HttpStatusCode.RequestTimeout,
                "MCP request timed out.");
        }
        catch (OperationCanceledException)
        {
            // Stop closed the listener. The response may already be unavailable.
        }
        catch (Exception)
        {
            await TryWriteErrorAsync(
                context,
                HttpStatusCode.InternalServerError,
                "Tapal could not process the MCP request.");
        }
        finally
        {
            try
            {
                context.Response.Close();
            }
            catch (Exception)
            {
                // A stopped listener or disconnected client has no response to close.
            }

            if (slotAcquired)
            {
                requestSlots.Release();
            }
        }
    }

    private static async Task TryWriteErrorAsync(
        HttpListenerContext context,
        HttpStatusCode statusCode,
        string message)
    {
        try
        {
            // The request timeout may have fired already; give the terminal error a
            // separate, bounded opportunity to reach a still-connected client.
            using var responseTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await WriteJsonAsync(
                context,
                statusCode,
                McpJson.Object(("error", message)),
                responseTimeout.Token);
        }
        catch (Exception)
        {
            // A closed response cannot be repaired. The handler's finally still
            // releases its slot and closes any remaining response resources.
        }
    }

    private static async Task<byte[]?> ReadBoundedBodyAsync(
        Stream input,
        CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream(capacity: Math.Min(MaximumRequestBodyBytes, 64 * 1024));
        var chunk = new byte[16 * 1024];
        while (true)
        {
            var read = await input.ReadAsync(chunk, cancellationToken);
            if (read == 0)
            {
                return buffer.ToArray();
            }

            if (buffer.Length + read > MaximumRequestBodyBytes)
            {
                return null;
            }

            await buffer.WriteAsync(chunk.AsMemory(0, read), cancellationToken);
        }
    }

    private static string? BearerToken(string? authorization)
    {
        const string prefix = "Bearer ";
        return authorization?.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) == true
            ? authorization[prefix.Length..].Trim()
            : null;
    }

    private static bool IsAllowedOrigin(HttpListenerRequest request)
    {
        // Native local clients normally omit Origin. Browser-originated calls
        // may come only from the exact loopback origin receiving this request.
        var origins = request.Headers.GetValues("Origin");
        if (origins is null) return true;
        if (origins.Length != 1 ||
            !Uri.TryCreate(origins[0], UriKind.Absolute, out var origin) ||
            request.Url is not { } destination ||
            origin.UserInfo.Length != 0 || origin.AbsolutePath != "/" ||
            origin.Query.Length != 0 || origin.Fragment.Length != 0)
            return false;

        return string.Equals(origin.Scheme, destination.Scheme, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(origin.IdnHost, destination.IdnHost, StringComparison.OrdinalIgnoreCase) &&
            origin.Port == destination.Port &&
            LoopbackBindingPolicy.IsAllowedHost(origin.Host);
    }

    private static Task WriteJsonAsync(
        HttpListenerContext context,
        HttpStatusCode statusCode,
        JsonNode value,
        CancellationToken cancellationToken) =>
        WriteRawJsonAsync(
            context,
            statusCode,
            value.ToJsonString(new JsonSerializerOptions(JsonSerializerDefaults.Web)),
            cancellationToken);

    private static async Task WriteRawJsonAsync(
        HttpListenerContext context,
        HttpStatusCode statusCode,
        string json,
        CancellationToken cancellationToken)
    {
        var bytes = Encoding.UTF8.GetBytes(json);
        context.Response.StatusCode = (int)statusCode;
        context.Response.ContentType = "application/json; charset=utf-8";
        context.Response.Headers["Cache-Control"] = "no-store";
        context.Response.Headers["X-Content-Type-Options"] = "nosniff";
        context.Response.ContentLength64 = bytes.Length;
        await context.Response.OutputStream.WriteAsync(bytes, cancellationToken);
        context.Response.Close();
    }

    private async Task WriteRpcResponseAsync(
        HttpListenerContext context,
        JsonNode? response,
        string? sessionIdHeader,
        CancellationToken cancellationToken)
    {
        if (response is null)
        {
            context.Response.StatusCode = (int)HttpStatusCode.Accepted;
            context.Response.Headers["Cache-Control"] = "no-store";
            context.Response.Headers["X-Content-Type-Options"] = "nosniff";
            context.Response.ContentLength64 = 0;
            return;
        }

        if (!string.IsNullOrEmpty(sessionIdHeader))
        {
            context.Response.Headers["Mcp-Session-Id"] = sessionIdHeader;
        }

        await WriteRawJsonAsync(
            context,
            HttpStatusCode.OK,
            endpoint.Serialize(response),
            cancellationToken);
    }

    private async Task HandleDeleteSessionAsync(
        HttpListenerContext context,
        CancellationToken cancellationToken)
    {
        var bearerToken = BearerToken(context.Request.Headers["Authorization"]);
        var client = await endpoint.AuthenticateClientAsync(bearerToken, cancellationToken);
        if (client is null)
        {
            await WriteJsonAsync(context, HttpStatusCode.Unauthorized, McpJson.Object(("error", "Unauthorized.")), cancellationToken);
            return;
        }

        if (await endpoint.CheckAdmissionAsync(cancellationToken) != HelperAccessPermission.Allowed)
        {
            await WriteJsonAsync(context, HttpStatusCode.Forbidden, McpJson.Object(("error", "Forbidden.")), cancellationToken);
            return;
        }

        if (!TryReadSessionHeader(context.Request, out var sessionId) ||
            sessionId is null ||
            !TryGetActiveSession(sessionId, out var entry))
        {
            await WriteJsonAsync(context, HttpStatusCode.NotFound, McpJson.Object(("error", "MCP session not found.")), cancellationToken);
            return;
        }

        bool ownsSession;
        lock (entry.Sync)
        {
            ownsSession = !entry.Closed && entry.Ledger.MatchesIdentity(client);
        }

        if (!ownsSession)
        {
            await WriteJsonAsync(context, HttpStatusCode.Forbidden, McpJson.Object(("error", "Forbidden.")), cancellationToken);
            return;
        }

        RemoveAndCloseSession(entry);
        context.Response.StatusCode = (int)HttpStatusCode.NoContent;
        context.Response.Headers["Cache-Control"] = "no-store";
        context.Response.Headers["X-Content-Type-Options"] = "nosniff";
        context.Response.ContentLength64 = 0;
        context.Response.Close();
    }

    private static bool TryReadSessionHeader(HttpListenerRequest request, out string? sessionId)
    {
        sessionId = null;
        var values = request.Headers.GetValues("Mcp-Session-Id");
        if (values is null) return true;
        if (values.Length != 1) return false;
        var raw = values[0];
        if (string.IsNullOrWhiteSpace(raw) || raw.Length > MaximumSessionHeaderLength) return false;
        foreach (var ch in raw)
        {
            if (char.IsControl(ch) || char.IsWhiteSpace(ch) || ch > 0x7E) return false;
        }

        sessionId = raw;
        return true;
    }

    private bool TryAllocateSession(AgentClient client, out HttpSessionEntry entry)
    {
        entry = null!;
        if (!McpStdioRequestLedger.TryCreate(client, out var ledger) || ledger is null)
            return false;

        var now = DateTimeOffset.UtcNow;
        var sessionId = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        var session = new McpAlternateProtocolSession();
        var candidate = new HttpSessionEntry(sessionId, session, ledger, now);

        lock (gate)
        {
            PruneExpiredSessionsUnderGate(now);
            if (activeSessions.Count >= MaximumActiveSessions)
            {
                candidate.Close();
                return false;
            }

            activeSessions[sessionId] = candidate;
            entry = candidate;
            return true;
        }
    }

    private bool TryGetActiveSession(string sessionId, out HttpSessionEntry entry)
    {
        var now = DateTimeOffset.UtcNow;
        lock (gate)
        {
            PruneExpiredSessionsUnderGate(now);
            return activeSessions.TryGetValue(sessionId, out entry!);
        }
    }

    private void RemoveAndCloseSession(HttpSessionEntry entry)
    {
        lock (gate)
        {
            if (activeSessions.TryGetValue(entry.SessionId, out var current) && ReferenceEquals(current, entry))
            {
                activeSessions.Remove(entry.SessionId);
            }
        }

        entry.Close();
    }

    private void CloseAllSessions()
    {
        HttpSessionEntry[] snapshot;
        lock (gate)
        {
            snapshot = activeSessions.Values.ToArray();
            activeSessions.Clear();
        }

        foreach (var entry in snapshot)
        {
            entry.Close();
        }
    }

    private void PruneExpiredSessionsUnderGate(DateTimeOffset nowUtc)
    {
        if (activeSessions.Count == 0) return;
        List<HttpSessionEntry>? toClose = null;
        foreach (var pair in activeSessions)
        {
            var expiredOrClosed = pair.Value.Closed || (nowUtc - pair.Value.LastSeenUtc) > SessionIdleTimeout;
            if (!expiredOrClosed) continue;
            toClose ??= [];
            toClose.Add(pair.Value);
        }

        if (toClose is null) return;
        foreach (var item in toClose)
        {
            activeSessions.Remove(item.SessionId);
            item.Close();
        }
    }
}
