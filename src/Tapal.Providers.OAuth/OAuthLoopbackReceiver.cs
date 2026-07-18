using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Tapal.Providers.OAuth;

public sealed record OAuthCallbackResult(
    string? Code,
    string? State,
    string? Error,
    string? ErrorDescription);

public interface IOAuthLoopbackSession : IAsyncDisposable
{
    Uri RedirectUri { get; }

    Task<OAuthCallbackResult> WaitForCallbackAsync(CancellationToken cancellationToken);
}

public interface IOAuthLoopbackReceiver
{
    Task<IOAuthLoopbackSession> StartAsync(CancellationToken cancellationToken);
}

public sealed class TcpOAuthLoopbackReceiver : IOAuthLoopbackReceiver
{
    public Task<IOAuthLoopbackSession> StartAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start(1);
        var endpoint = (IPEndPoint)listener.LocalEndpoint;
        IOAuthLoopbackSession session = new Session(
            listener,
            new Uri($"http://127.0.0.1:{endpoint.Port}/oauth/callback/"));
        return Task.FromResult(session);
    }

    private sealed class Session(TcpListener listener, Uri redirectUri) : IOAuthLoopbackSession
    {
        private const int MaxRequestBytes = 16 * 1024;
        private int completed;

        public Uri RedirectUri { get; } = redirectUri;

        public async Task<OAuthCallbackResult> WaitForCallbackAsync(CancellationToken cancellationToken)
        {
            if (Interlocked.Exchange(ref completed, 1) != 0)
            {
                throw new InvalidOperationException("This secure sign-in callback session has already been used.");
            }

            using var cancellationRegistration = cancellationToken.Register(listener.Stop);
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(cancellationToken);
            }
            catch (ObjectDisposedException) when (cancellationToken.IsCancellationRequested)
            {
                throw new OperationCanceledException(cancellationToken);
            }
            catch (SocketException) when (cancellationToken.IsCancellationRequested)
            {
                throw new OperationCanceledException(cancellationToken);
            }

            using (client)
            {
                if (client.Client.RemoteEndPoint is not IPEndPoint remote || !IPAddress.IsLoopback(remote.Address))
                {
                    throw new InvalidOperationException("Secure sign-in rejected a non-loopback callback.");
                }

                var stream = client.GetStream();
                var request = await ReadRequestHeadersAsync(stream, cancellationToken);
                var result = ParseRequest(request);
                await WriteResponseAsync(stream, result.Error is null, cancellationToken);
                return result;
            }
        }

        public ValueTask DisposeAsync()
        {
            listener.Stop();
            return ValueTask.CompletedTask;
        }

        private OAuthCallbackResult ParseRequest(string request)
        {
            var firstLineEnd = request.IndexOf("\r\n", StringComparison.Ordinal);
            var firstLine = firstLineEnd >= 0 ? request[..firstLineEnd] : request;
            var parts = firstLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 3 || !string.Equals(parts[0], "GET", StringComparison.Ordinal))
            {
                throw new InvalidOperationException("Secure sign-in received an invalid callback request.");
            }

            if (!Uri.TryCreate(RedirectUri, parts[1], out var callbackUri) ||
                !string.Equals(callbackUri.AbsolutePath, RedirectUri.AbsolutePath, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("Secure sign-in received an unexpected callback path.");
            }

            var query = ParseQuery(callbackUri.Query);
            return new OAuthCallbackResult(
                Value(query, "code"),
                Value(query, "state"),
                Value(query, "error"),
                Value(query, "error_description"));
        }

        private static async Task<string> ReadRequestHeadersAsync(
            NetworkStream stream,
            CancellationToken cancellationToken)
        {
            var buffer = new byte[2048];
            using var request = new MemoryStream();
            while (request.Length < MaxRequestBytes)
            {
                var read = await stream.ReadAsync(buffer, cancellationToken);
                if (read == 0)
                {
                    break;
                }

                request.Write(buffer, 0, read);
                if (ContainsHeaderTerminator(request.GetBuffer().AsSpan(0, checked((int)request.Length))))
                {
                    return Encoding.ASCII.GetString(request.GetBuffer(), 0, checked((int)request.Length));
                }
            }

            throw new InvalidOperationException("Secure sign-in callback headers were incomplete or too large.");
        }

        private static bool ContainsHeaderTerminator(ReadOnlySpan<byte> bytes)
        {
            for (var index = 3; index < bytes.Length; index++)
            {
                if (bytes[index - 3] == '\r' && bytes[index - 2] == '\n' &&
                    bytes[index - 1] == '\r' && bytes[index] == '\n')
                {
                    return true;
                }
            }

            return false;
        }

        private static async Task WriteResponseAsync(
            NetworkStream stream,
            bool succeeded,
            CancellationToken cancellationToken)
        {
            var title = succeeded ? "Sign-in complete" : "Sign-in needs attention";
            var detail = succeeded
                ? "Return to Tapal. You can close this browser tab."
                : "Return to Tapal to review the sign-in message.";
            var body = $"<!doctype html><html><head><meta charset=\"utf-8\"><title>{title}</title></head>" +
                       $"<body><main><h1>{title}</h1><p>{detail}</p></main></body></html>";
            var bodyBytes = Encoding.UTF8.GetBytes(body);
            var headers = Encoding.ASCII.GetBytes(
                "HTTP/1.1 200 OK\r\n" +
                "Content-Type: text/html; charset=utf-8\r\n" +
                $"Content-Length: {bodyBytes.Length}\r\n" +
                "Cache-Control: no-store\r\n" +
                "Pragma: no-cache\r\n" +
                "X-Content-Type-Options: nosniff\r\n" +
                "Connection: close\r\n\r\n");
            await stream.WriteAsync(headers, cancellationToken);
            await stream.WriteAsync(bodyBytes, cancellationToken);
            await stream.FlushAsync(cancellationToken);
        }

        private static IReadOnlyDictionary<string, string> ParseQuery(string query)
        {
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var pair in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var separator = pair.IndexOf('=');
                var rawName = separator >= 0 ? pair[..separator] : pair;
                var rawValue = separator >= 0 ? pair[(separator + 1)..] : string.Empty;
                var name = Decode(rawName);
                if (name.Length == 0 || result.ContainsKey(name))
                {
                    continue;
                }

                result[name] = Decode(rawValue);
            }

            return result;
        }

        private static string Decode(string value) =>
            Uri.UnescapeDataString(value.Replace('+', ' '));

        private static string? Value(IReadOnlyDictionary<string, string> values, string name) =>
            values.TryGetValue(name, out var value) && !string.IsNullOrWhiteSpace(value)
                ? value
                : null;
    }
}
