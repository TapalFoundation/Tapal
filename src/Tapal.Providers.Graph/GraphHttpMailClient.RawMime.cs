using System.Net;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using Tapal.Providers.Shared;

namespace Tapal.Providers.Graph;

public sealed partial class GraphHttpMailClient : IGraphRawMimeClient
{
    public Task<GraphRawMimeContent> GetRawMimeAsync(GraphAccountSettings settings, string accessToken,
        string messageId, CancellationToken cancellationToken)
        => GetRawMimeBoundedAsync(settings, accessToken, messageId,
            GraphRawMimeContent.MaximumRawBytes, cancellationToken);

    private Task<GraphRawMimeContent> GetFallbackRawMimeAsync(GraphAccountSettings settings,
        string accessToken, string messageId, CancellationToken cancellationToken)
        => GetRawMimeBoundedAsync(settings, accessToken, messageId,
            Tapal.Core.Domain.ProviderOperationFallbackFingerprint.MaximumCandidateRawBytes, cancellationToken);

    private Task<GraphRawMimeContent> GetRawMimeBoundedAsync(GraphAccountSettings settings,
        string accessToken, string messageId, int maximumRawBytes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentException.ThrowIfNullOrWhiteSpace(accessToken);
        if (messageId is null || messageId.Length is 0 or > 4096 || string.IsNullOrWhiteSpace(messageId))
            throw new ArgumentException("A bounded Graph message identity is required.", nameof(messageId));
        for (var index = 0; index < messageId.Length; index++)
        {
            var value = messageId[index];
            if (char.IsControl(value)) throw new ArgumentException("Graph message identity contains a control character.", nameof(messageId));
            if (char.IsHighSurrogate(value))
            {
                if (++index >= messageId.Length || !char.IsLowSurrogate(messageId[index]))
                    throw new ArgumentException("Graph message identity contains invalid Unicode.", nameof(messageId));
            }
            else if (char.IsLowSurrogate(value))
                throw new ArgumentException("Graph message identity contains invalid Unicode.", nameof(messageId));
        }
        cancellationToken.ThrowIfCancellationRequested();
        return GetOwnedRawMimeCoreAsync(accessToken, messageId, maximumRawBytes, cancellationToken);
    }

    private async Task<GraphRawMimeContent> GetOwnedRawMimeCoreAsync(string accessToken,
        string messageId, int maximumRawBytes, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(GraphLargeBodyDeadline);
        try
        {
            return await GetOwnedRawMimeCoreWithDeadlineAsync(accessToken, messageId,
                maximumRawBytes, deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException error) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException(deadline.IsCancellationRequested
                ? "Microsoft Graph raw-message response exceeded its read deadline."
                : "Microsoft Graph raw-message transport timed out or was canceled without caller cancellation.", error);
        }
    }

    private async Task<GraphRawMimeContent> GetOwnedRawMimeCoreWithDeadlineAsync(string accessToken,
        string messageId, int maximumRawBytes, CancellationToken ct)
    {
        HttpRequestMessage? request = null;
        HttpResponseMessage? response = null;
        Stream? source = null;
        byte[]? candidate = null;
        Exception? failure = null;
        var transferred = false;
        try
        {
            try
            {
                request = Request(HttpMethod.Get, $"me/messages/{Uri.EscapeDataString(messageId)}/$value", accessToken);
                response = await SendAdmittedHeadersAsync(request, ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (!response.IsSuccessStatusCode)
                {
                    // Status and Retry-After classify this outcome. The error
                    // body may contain private mail or HTML, so never read it.
                    throw GraphResponseFailure(response, messageRequired: true);
                }
                if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentRange is not null)
                    throw new InvalidDataException("Microsoft Graph returned a partial or unsupported raw-message response.");
                // A configured HttpClient handler may already decode and remove
                // Content-Encoding. Residual encodings are not MIME bytes and
                // are held rather than silently preserved as the mail original.
                if (response.Content.Headers.ContentEncoding.Any(value => !string.Equals(value, "identity", StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidDataException("Microsoft Graph raw-message transfer encoding is unsupported.");
                var declaredLength = response.Content.Headers.ContentLength;
                if (declaredLength is < 0 || declaredLength.GetValueOrDefault() > maximumRawBytes)
                    throw new InvalidDataException("Microsoft Graph raw-message response exceeds its declared byte limit.");
                source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                candidate = await ReadGraphBoundedBytesAsync(source, maximumRawBytes,
                    "raw-message", ct, declaredLength).ConfigureAwait(false);
                if (declaredLength is not null && declaredLength.Value != candidate.LongLength)
                    throw new InvalidDataException("Microsoft Graph raw-message response length does not match its declaration.");
            }
            catch (Exception error) { failure = error; }
            finally
            {
                // Do not transfer plaintext until every transport owner is closed.
                // Preserve a substantive error if disposal itself also fails.
                if (source is not null)
                {
                    try { await source.DisposeAsync().ConfigureAwait(false); }
                    catch (Exception error) { CleanupFailure(error, "Stream"); }
                }
                if (response is not null)
                {
                    try { response.Dispose(); }
                    catch (Exception error) { CleanupFailure(error, "Response"); }
                }
                if (request is not null)
                {
                    try { request.Dispose(); }
                    catch (Exception error) { CleanupFailure(error, "Request"); }
                }
            }
            if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
            ct.ThrowIfCancellationRequested();
            var result = new GraphRawMimeContent(messageId, candidate!);
            transferred = true;
            return result;
        }
        finally
        {
            if (!transferred && candidate is not null) CryptographicOperations.ZeroMemory(candidate);
        }

        void CleanupFailure(Exception error, string resource)
        {
            if (failure is null) failure = error;
            else failure.Data["GraphRaw" + resource + "CleanupFailure"] = error.GetType().FullName;
        }
    }

    private static async Task<byte[]> ReadGraphBoundedBytesAsync(Stream source, int maximumBytes,
        string contentKind, CancellationToken ct, long? declaredLength = null)
    {
        // A valid declared length permits one owned response array. The older
        // chunk-plus-result path temporarily retained two full payload copies.
        // Still read through EOF: a lying Content-Length must not truncate the
        // content that this method admits as a complete Graph response.
        if (declaredLength is long expected)
        {
            if (expected < 0 || expected > maximumBytes)
                throw new InvalidDataException($"Microsoft Graph {contentKind} response exceeds its declared byte limit.");
            ct.ThrowIfCancellationRequested();
            var exact = new byte[(int)expected];
            var declaredLengthProbe = new byte[1];
            try
            {
                var used = 0;
                while (used < exact.Length)
                {
                    ct.ThrowIfCancellationRequested();
                    var read = await source.ReadAsync(exact.AsMemory(used), ct).ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                    if (read == 0)
                        throw new InvalidDataException($"Microsoft Graph {contentKind} response length does not match its declaration.");
                    used += read;
                }
                ct.ThrowIfCancellationRequested();
                if (await source.ReadAsync(declaredLengthProbe.AsMemory(), ct).ConfigureAwait(false) != 0)
                    throw new InvalidDataException($"Microsoft Graph {contentKind} response exceeds its declared byte limit.");
                ct.ThrowIfCancellationRequested();
                return exact;
            }
            catch
            {
                CryptographicOperations.ZeroMemory(exact);
                throw;
            }
            finally { CryptographicOperations.ZeroMemory(declaredLengthProbe); }
        }

        var chunks = new List<(byte[] Bytes, int Count)>();
        byte[]? current = null;
        byte[]? result = null;
        var probe = new byte[1];
        var total = 0;
        try
        {
            while (total < maximumBytes)
            {
                ct.ThrowIfCancellationRequested();
                current = new byte[Math.Min(64 * 1024, maximumBytes - total)];
                var used = 0;
                while (used < current.Length)
                {
                    var read = await source.ReadAsync(current.AsMemory(used), ct).ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                    if (read == 0) break;
                    used += read;
                }
                chunks.Add((current, used));
                var capacity = current.Length;
                current = null;
                total += used;
                if (used < capacity) break;
            }
            if (total == maximumBytes)
            {
                var trailing = await source.ReadAsync(probe.AsMemory(), ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (trailing != 0) throw new InvalidDataException($"Microsoft Graph {contentKind} response exceeds the byte limit.");
            }
            ct.ThrowIfCancellationRequested();
            result = new byte[total];
            var offset = 0;
            foreach (var chunk in chunks)
            {
                ct.ThrowIfCancellationRequested();
                chunk.Bytes.AsSpan(0, chunk.Count).CopyTo(result.AsSpan(offset));
                offset += chunk.Count;
            }
            ct.ThrowIfCancellationRequested();
            return result;
        }
        catch
        {
            if (result is not null) CryptographicOperations.ZeroMemory(result);
            throw;
        }
        finally
        {
            if (current is not null) CryptographicOperations.ZeroMemory(current);
            foreach (var chunk in chunks) CryptographicOperations.ZeroMemory(chunk.Bytes);
            CryptographicOperations.ZeroMemory(probe);
        }
    }

}
