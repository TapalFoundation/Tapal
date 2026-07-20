using System.Net;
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

    Task StopAsync(CancellationToken cancellationToken);
}

public sealed class McpLoopbackHttpServer : IMcpLoopbackServer
{
    private readonly McpJsonRpcEndpoint endpoint;
    private readonly object gate = new();
    private HttpListener? listener;
    private CancellationTokenSource? listenerCancellation;
    private Task? listenerTask;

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
            if (IsRunning)
            {
                return Task.FromResult(new McpLoopbackServerStatus(true, Endpoint, "Already running"));
            }

            var path = "mcp/";
            var prefix = $"http://{host}:{port}/{path}";
            var nextListener = new HttpListener();
            nextListener.Prefixes.Add(prefix);
            nextListener.Start();

            listener = nextListener;
            listenerCancellation = new CancellationTokenSource();
            Endpoint = new Uri(prefix);
            listenerTask = Task.Run(() => ListenAsync(nextListener, listenerCancellation.Token));
            return Task.FromResult(new McpLoopbackServerStatus(true, Endpoint, "Started"));
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        HttpListener? currentListener;
        CancellationTokenSource? currentCancellation;
        Task? currentTask;
        lock (gate)
        {
            currentListener = listener;
            currentCancellation = listenerCancellation;
            currentTask = listenerTask;
            listener = null;
            listenerCancellation = null;
            listenerTask = null;
            Endpoint = null;
        }

        currentCancellation?.Cancel();
        currentListener?.Stop();
        currentListener?.Close();
        if (currentTask is not null)
        {
            try
            {
                await currentTask;
            }
            catch (OperationCanceledException)
            {
            }
            catch (HttpListenerException)
            {
            }
        }

        currentCancellation?.Dispose();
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

            _ = Task.Run(() => HandleContextAsync(context, cancellationToken), cancellationToken);
        }
    }

    private async Task HandleContextAsync(
        HttpListenerContext context,
        CancellationToken cancellationToken)
    {
        try
        {
            var requestHost = context.Request.Url?.Host ?? string.Empty;
            if (!LoopbackBindingPolicy.IsAllowedHost(requestHost))
            {
                await WriteJsonAsync(
                    context,
                    HttpStatusCode.BadRequest,
                    McpJson.Object(("error", "Host must be loopback.")),
                    cancellationToken);
                return;
            }

            if (context.Request.HttpMethod != "POST")
            {
                await WriteJsonAsync(
                    context,
                    HttpStatusCode.MethodNotAllowed,
                    McpJson.Object(("error", "Use POST /mcp for JSON-RPC.")),
                    cancellationToken);
                return;
            }

            using var reader = new StreamReader(context.Request.InputStream, context.Request.ContentEncoding);
            var body = await reader.ReadToEndAsync(cancellationToken);
            using var document = JsonDocument.Parse(body);
            var response = await endpoint.HandleAsync(
                document.RootElement,
                BearerToken(context.Request.Headers["Authorization"]),
                cancellationToken);
            await WriteRawJsonAsync(
                context,
                HttpStatusCode.OK,
                response is null ? "{}" : endpoint.Serialize(response),
                cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            await WriteJsonAsync(
                context,
                HttpStatusCode.InternalServerError,
                McpJson.Object(("error", exception.Message)),
                CancellationToken.None);
        }
    }

    private static string? BearerToken(string? authorization)
    {
        const string prefix = "Bearer ";
        return authorization?.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) == true
            ? authorization[prefix.Length..].Trim()
            : null;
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
        context.Response.ContentLength64 = bytes.Length;
        await context.Response.OutputStream.WriteAsync(bytes, cancellationToken);
        context.Response.Close();
    }
}
