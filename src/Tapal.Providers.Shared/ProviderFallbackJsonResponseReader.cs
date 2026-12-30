using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Tapal.Providers.Shared;

// Fallback search/metadata responses are small projections. A provider that
// returns a larger or partial document cannot establish a complete search.
internal static class ProviderFallbackJsonResponseReader
{
    internal const int MaximumBytes = 256 * 1024;

    internal static async Task<T> ReadAsync<T>(HttpResponseMessage response,
        JsonTypeInfo<T> typeInfo, CancellationToken cancellationToken)
    {
        if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentRange is not null ||
            response.Content.Headers.ContentLength is < 0 or > MaximumBytes ||
            response.Content.Headers.ContentEncoding.Any(value =>
                !string.Equals(value, "identity", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("Provider fallback JSON is partial or exceeds its admitted shape.");

        var bytes = new byte[MaximumBytes + 1];
        using var bodyDeadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        bodyDeadline.CancelAfter(TimeSpan.FromMinutes(2));
        try
        {
            await using var source = await response.Content.ReadAsStreamAsync(bodyDeadline.Token);
            var length = 0;
            while (length < bytes.Length)
            {
                bodyDeadline.Token.ThrowIfCancellationRequested();
                var read = await source.ReadAsync(bytes.AsMemory(length), bodyDeadline.Token);
                bodyDeadline.Token.ThrowIfCancellationRequested();
                if (read == 0) break;
                length += read;
            }
            if (length > MaximumBytes ||
                (response.Content.Headers.ContentLength is long declared && declared != length))
                throw new InvalidDataException("Provider fallback JSON exceeds its byte limit or declared length.");
            bodyDeadline.Token.ThrowIfCancellationRequested();
            return JsonSerializer.Deserialize(bytes.AsSpan(0, length), typeInfo) ??
                throw new InvalidDataException("Provider fallback JSON is empty.");
        }
        catch (OperationCanceledException error) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException(
                "Provider fallback JSON response body timed out or was canceled without caller cancellation.",
                error);
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }
}
