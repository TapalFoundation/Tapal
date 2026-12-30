using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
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

public interface IOAuthStateBoundLoopbackSession : IOAuthLoopbackSession
{
    Task<OAuthCallbackResult> WaitForStateBoundCallbackAsync(
        string expectedState, CancellationToken cancellationToken);
}

public interface IOAuthLoopbackReceiver
{
    Task<IOAuthLoopbackSession> StartAsync(CancellationToken cancellationToken);
}

public sealed class TcpOAuthLoopbackReceiver : IOAuthLoopbackReceiver
{
    // Queue a modest burst of local preconnects without displacing the browser callback.
    private const int AcceptBacklog = 16;

    public Task<IOAuthLoopbackSession> StartAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (MobileOAuthAdmission.IsUnavailable)
        {
            throw new OAuthConfigurationException(MobileOAuthAdmission.UnavailableMessage);
        }

        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start(AcceptBacklog);
        var endpoint = (IPEndPoint)listener.LocalEndpoint;
        IOAuthLoopbackSession session = new Session(
            listener,
            new Uri($"http://127.0.0.1:{endpoint.Port}/oauth/callback/"));
        return Task.FromResult(session);
    }

    internal static async Task<OAuthCallbackResult> RunCallbackStreamLoopAsync(
        Uri redirectUri,
        Func<CancellationToken, Task<(bool IsLoopback, Stream? Stream, IDisposable? Lease)>> acceptNextPeerAsync,
        string? expectedState,
        int maxRejectedConnections,
        TimeSpan maxRejectionWindow,
        TimeSpan perConnectionTimeout,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(redirectUri);
        ArgumentNullException.ThrowIfNull(acceptNextPeerAsync);

        long? firstRejectionTimestamp = null;
        for (var rejected = 0; rejected < maxRejectedConnections; rejected++)
        {
            if (firstRejectionTimestamp is { } started &&
                Stopwatch.GetElapsedTime(started) >= maxRejectionWindow)
            {
                break;
            }

            var (isLoopback, stream, lease) = await acceptNextPeerAsync(cancellationToken).ConfigureAwait(false);
            using (lease)
            {
                if (!isLoopback || stream is null)
                {
                    firstRejectionTimestamp ??= Stopwatch.GetTimestamp();
                    continue;
                }

                OAuthCallbackResult result;
                using var peerTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                peerTimeout.CancelAfter(perConnectionTimeout);
                try
                {
                    var request = await Session.ReadRequestHeadersAsync(stream, peerTimeout.Token).ConfigureAwait(false);
                    result = Session.ParseRequest(request, redirectUri);
                    if (expectedState is not null && !Session.FixedTimeEquals(expectedState, result.State))
                    {
                        await Session.TryWriteRejectedResponseAsync(stream, peerTimeout.Token).ConfigureAwait(false);
                        firstRejectionTimestamp ??= Stopwatch.GetTimestamp();
                        continue;
                    }
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    // A stalled local peer cannot occupy the whole sign-in timeout.
                    firstRejectionTimestamp ??= Stopwatch.GetTimestamp();
                    continue;
                }
                catch (Exception exception) when (
                    exception is InvalidOperationException or FormatException or IOException or SocketException)
                {
                    try
                    {
                        await Session.TryWriteRejectedResponseAsync(stream, peerTimeout.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                    {
                        // A stalled rejected peer cannot consume the remaining sign-in window.
                    }
                    firstRejectionTimestamp ??= Stopwatch.GetTimestamp();
                    continue;
                }

                // The callback bytes are already admitted. A browser disconnect while
                // receiving the local completion page must not discard its valid code.
                try
                {
                    await Session.WriteResponseAsync(stream, result.Error is null, cancellationToken).ConfigureAwait(false);
                }
                catch (IOException)
                {
                }
                catch (SocketException)
                {
                }

                return result;
            }
        }

        throw new InvalidOperationException("Secure sign-in received too many invalid callback requests. Try again.");
    }

    private sealed class Session(TcpListener listener, Uri redirectUri) : IOAuthStateBoundLoopbackSession
    {
        private const int MaxRequestBytes = 16 * 1024;
        // Keep work finite in both probe count and cumulative rejection elapsed time so
        // hostile local peers cannot pin a callback listener until the session deadline.
        private const int MaxRejectedConnections = 64;
        private static readonly TimeSpan PerConnectionTimeout = TimeSpan.FromSeconds(2);
        private static readonly TimeSpan MaxRejectionWindow = TimeSpan.FromSeconds(30);
        private int completed;

        public Uri RedirectUri { get; } = redirectUri;

        public Task<OAuthCallbackResult> WaitForCallbackAsync(CancellationToken cancellationToken) =>
            WaitForCallbackCoreAsync(expectedState: null, cancellationToken);

        public Task<OAuthCallbackResult> WaitForStateBoundCallbackAsync(
            string expectedState, CancellationToken cancellationToken)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(expectedState);
            return WaitForCallbackCoreAsync(expectedState, cancellationToken);
        }

        private async Task<OAuthCallbackResult> WaitForCallbackCoreAsync(
            string? expectedState, CancellationToken cancellationToken)
        {
            if (Interlocked.Exchange(ref completed, 1) != 0)
            {
                throw new InvalidOperationException("This secure sign-in callback session has already been used.");
            }

            using var cancellationRegistration = cancellationToken.Register(listener.Stop);
            return await RunCallbackStreamLoopAsync(
                RedirectUri,
                AcceptTcpPeerAsync,
                expectedState,
                MaxRejectedConnections,
                MaxRejectionWindow,
                PerConnectionTimeout,
                cancellationToken).ConfigureAwait(false);

            async Task<(bool IsLoopback, Stream? Stream, IDisposable? Lease)> AcceptTcpPeerAsync(CancellationToken ct)
            {
                TcpClient client;
                try
                {
                    client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                }
                catch (ObjectDisposedException) when (ct.IsCancellationRequested)
                {
                    throw new OperationCanceledException(ct);
                }
                catch (SocketException) when (ct.IsCancellationRequested)
                {
                    throw new OperationCanceledException(ct);
                }

                if (client.Client.RemoteEndPoint is not IPEndPoint remote || !IPAddress.IsLoopback(remote.Address))
                {
                    client.Dispose();
                    return (false, null, null);
                }

                return (true, client.GetStream(), client);
            }
        }

        public ValueTask DisposeAsync()
        {
            listener.Stop();
            return ValueTask.CompletedTask;
        }

        internal static bool FixedTimeEquals(string expected, string? actual)
        {
            if (actual is null) return false;
            var expectedBytes = Encoding.ASCII.GetBytes(expected);
            var actualBytes = Encoding.ASCII.GetBytes(actual);
            try
            {
                return expectedBytes.Length == actualBytes.Length &&
                    CryptographicOperations.FixedTimeEquals(expectedBytes, actualBytes);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(expectedBytes);
                CryptographicOperations.ZeroMemory(actualBytes);
            }
        }

        internal static OAuthCallbackResult ParseRequest(string request, Uri redirectUri)
        {
            var firstLineEnd = request.IndexOf("\r\n", StringComparison.Ordinal);
            if (firstLineEnd < 0)
            {
                throw new InvalidOperationException("Secure sign-in received an invalid callback request.");
            }

            var firstLine = request[..firstLineEnd];
            var parts = firstLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 3 ||
                !string.Equals(parts[0], "GET", StringComparison.Ordinal) ||
                !string.Equals(parts[2], "HTTP/1.1", StringComparison.Ordinal))
            {
                throw new InvalidOperationException("Secure sign-in received an invalid callback request.");
            }

            // Browser callbacks use origin-form. Reject absolute-form, network-path and
            // normalized aliases before Uri can resolve them against the loopback base.
            var target = parts[1];
            var rawPathEnd = target.IndexOf('?');
            var rawPath = rawPathEnd < 0 ? target : target[..rawPathEnd];
            if (!target.StartsWith("/", StringComparison.Ordinal) ||
                target.StartsWith("//", StringComparison.Ordinal) ||
                target.Contains('#') || target.Contains('\\') ||
                !string.Equals(rawPath, redirectUri.AbsolutePath, StringComparison.Ordinal) ||
                !Uri.TryCreate(redirectUri, target, out var callbackUri) ||
                !string.Equals(callbackUri.Scheme, redirectUri.Scheme, StringComparison.Ordinal) ||
                !string.Equals(callbackUri.Host, redirectUri.Host, StringComparison.Ordinal) ||
                callbackUri.Port != redirectUri.Port ||
                !string.Equals(callbackUri.AbsolutePath, redirectUri.AbsolutePath, StringComparison.Ordinal) ||
                callbackUri.Fragment.Length != 0)
            {
                throw new InvalidOperationException("Secure sign-in received an unexpected callback path.");
            }

            var headerBlock = request[(firstLineEnd + 2)..];
            var headerEnd = headerBlock.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            if (headerEnd < 0)
            {
                throw new InvalidOperationException("Secure sign-in received incomplete callback headers.");
            }

            var hostCount = 0;
            foreach (var header in headerBlock[..headerEnd].Split("\r\n", StringSplitOptions.None))
            {
                if (header.Length == 0 || char.IsWhiteSpace(header[0]))
                {
                    throw new InvalidOperationException("Secure sign-in received invalid callback headers.");
                }

                var separator = header.IndexOf(':');
                if (separator <= 0)
                {
                    throw new InvalidOperationException("Secure sign-in received invalid callback headers.");
                }

                if (!string.Equals(header[..separator], "Host", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                hostCount++;
                if (hostCount != 1 ||
                    !string.Equals(header[(separator + 1)..].Trim(),
                        $"{redirectUri.Host}:{redirectUri.Port}", StringComparison.Ordinal))
                {
                    throw new InvalidOperationException("Secure sign-in received an unexpected callback host.");
                }
            }

            if (hostCount != 1)
            {
                throw new InvalidOperationException("Secure sign-in received no callback host.");
            }

            var query = ParseQuery(callbackUri.Query);
            return new OAuthCallbackResult(
                Value(query, "code"),
                Value(query, "state"),
                Value(query, "error"),
                Value(query, "error_description"));
        }

        internal static async Task<string> ReadRequestHeadersAsync(
            Stream stream,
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

                if (request.Length + read > MaxRequestBytes)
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

        internal static async Task TryWriteRejectedResponseAsync(
            Stream stream,
            CancellationToken cancellationToken)
        {
            var response = Encoding.ASCII.GetBytes(
                "HTTP/1.1 400 Bad Request\r\n" +
                "Content-Length: 0\r\n" +
                "Cache-Control: no-store\r\n" +
                "Connection: close\r\n\r\n");
            try
            {
                await stream.WriteAsync(response, cancellationToken);
                await stream.FlushAsync(cancellationToken);
            }
            catch (IOException)
            {
                // The rejected peer may have disconnected; keep the callback session open.
            }
            catch (SocketException)
            {
                // The rejected peer may have disconnected; keep the callback session open.
            }
        }

        internal static async Task WriteResponseAsync(
            Stream stream,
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
                    throw new InvalidOperationException("Secure sign-in received duplicate or empty callback parameters.");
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
