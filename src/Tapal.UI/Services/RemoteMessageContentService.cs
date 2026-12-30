using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace Tapal.App.Services;

public enum RemoteImageLoadOutcome
{
    Loaded,
    Blocked,
    Failed
}

/// <summary>Loaded Content is caller-owned and must be cleared after decoding or rejection.</summary>
public sealed record RemoteImageLoadResult(
    RemoteImageLoadOutcome Outcome,
    byte[]? Content,
    string ContentType,
    string Host,
    string Detail)
{
    public static RemoteImageLoadResult Blocked(string host, string detail) =>
        new(RemoteImageLoadOutcome.Blocked, null, string.Empty, host, detail);

    public static RemoteImageLoadResult Failed(string host, string detail) =>
        new(RemoteImageLoadOutcome.Failed, null, string.Empty, host, detail);
}

public interface IRemoteMessageContentService
{
    Task<RemoteImageLoadResult> LoadImageAsync(
        RemoteMessageImageSource source,
        CancellationToken cancellationToken);
}

public sealed class RemoteMessageContentService : IRemoteMessageContentService, IDisposable
{
    public const int MaximumImageBytes = 5 * 1024 * 1024;
    public const int MaximumRedirects = 3;
    public const int MaximumImageDimension = 8_192;
    public const long MaximumImagePixels = 16_000_000;

    private static readonly HashSet<string> AllowedContentTypes =
        new(StringComparer.OrdinalIgnoreCase)
        {
            "image/bmp",
            "image/gif",
            "image/jpeg",
            "image/png"
        };

    private readonly HttpClient httpClient;
    private readonly Func<string, CancellationToken, Task<IPAddress[]>> dnsResolver;

    public RemoteMessageContentService()
    {
        dnsResolver = ResolveHostAsync;
        httpClient = new HttpClient(CreateProductionHandler(dnsResolver), disposeHandler: true)
        {
            Timeout = TimeSpan.FromSeconds(12)
        };
    }

    public RemoteMessageContentService(
        HttpMessageHandler handler,
        Func<string, CancellationToken, Task<IPAddress[]>> dnsResolver)
    {
        ArgumentNullException.ThrowIfNull(handler);
        this.dnsResolver = dnsResolver ?? throw new ArgumentNullException(nameof(dnsResolver));
        httpClient = new HttpClient(handler, disposeHandler: true)
        {
            Timeout = TimeSpan.FromSeconds(12)
        };
    }

    public async Task<RemoteImageLoadResult> LoadImageAsync(
        RemoteMessageImageSource source,
        CancellationToken cancellationToken)
    {
        if (!source.CanLoad || source.IsLikelyTracker)
        {
            return RemoteImageLoadResult.Blocked(source.Host, source.SafetyReason);
        }

        if (!Uri.TryCreate(source.Source, UriKind.Absolute, out var current))
        {
            return RemoteImageLoadResult.Blocked(source.Host, "The image address is invalid.");
        }

        for (var redirect = 0; redirect <= MaximumRedirects; redirect++)
        {
            var validation = await ValidatePublicImageUriAsync(current, cancellationToken);
            if (!validation.Allowed)
            {
                return RemoteImageLoadResult.Blocked(validation.Host, validation.Detail);
            }

            using var request = new HttpRequestMessage(HttpMethod.Get, current);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("image/png"));
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("image/jpeg"));
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("image/gif"));
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("image/bmp"));

            HttpResponseMessage response;
            try
            {
                response = await httpClient.SendAsync(
                    request,
                    HttpCompletionOption.ResponseHeadersRead,
                    cancellationToken);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return RemoteImageLoadResult.Failed(validation.Host, "The remote image request timed out.");
            }
            catch (HttpRequestException)
            {
                return RemoteImageLoadResult.Failed(validation.Host, "The remote image could not be downloaded securely.");
            }

            using (response)
            {
                if (IsRedirect(response.StatusCode))
                {
                    if (redirect == MaximumRedirects || response.Headers.Location is null)
                    {
                        return RemoteImageLoadResult.Blocked(validation.Host, "The image used too many redirects or an invalid redirect.");
                    }

                    current = response.Headers.Location.IsAbsoluteUri
                        ? response.Headers.Location
                        : new Uri(current, response.Headers.Location);
                    continue;
                }

                if (!response.IsSuccessStatusCode)
                {
                    return RemoteImageLoadResult.Failed(validation.Host, "The remote image service did not return an image.");
                }

                var contentType = response.Content.Headers.ContentType?.MediaType?.Trim() ?? string.Empty;
                if (!AllowedContentTypes.Contains(contentType))
                {
                    return RemoteImageLoadResult.Blocked(validation.Host, "The response was not a supported raster image.");
                }

                if (response.Content.Headers.ContentLength is > MaximumImageBytes)
                {
                    return RemoteImageLoadResult.Blocked(validation.Host, "The remote image exceeds Tapal's 5 MB safety limit.");
                }

                byte[] bytes;
                try
                {
                    await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
                    bytes = await ReadBoundedAsync(stream, cancellationToken);
                }
                catch (RemoteImageTooLargeException)
                {
                    return RemoteImageLoadResult.Blocked(validation.Host, "The remote image exceeds Tapal's 5 MB safety limit.");
                }
                catch (InvalidDataException)
                {
                    return RemoteImageLoadResult.Blocked(validation.Host, "The remote image response could not be read safely.");
                }
                catch (IOException)
                {
                    return RemoteImageLoadResult.Failed(validation.Host, "The remote image download was interrupted.");
                }

                var transferred = false;
                try
                {
                    if (!TryReadSafeRasterDimensions(bytes, contentType, out var width, out var height))
                    {
                        return RemoteImageLoadResult.Blocked(validation.Host, "The response did not contain a valid supported raster image.");
                    }

                    if (width <= 2 && height <= 2)
                    {
                        return RemoteImageLoadResult.Blocked(validation.Host, "A tracking-pixel-sized image remains blocked.");
                    }

                    if (width > MaximumImageDimension ||
                        height > MaximumImageDimension ||
                        (long)width * height > MaximumImagePixels)
                    {
                        return RemoteImageLoadResult.Blocked(validation.Host, "The image dimensions exceed Tapal's safe preview budget.");
                    }

                    var loaded = new RemoteImageLoadResult(
                        RemoteImageLoadOutcome.Loaded,
                        bytes,
                        contentType,
                        validation.Host,
                        $"Loaded a {width} by {height} image from {validation.Host}.");
                    transferred = true;
                    return loaded;
                }
                finally
                {
                    if (!transferred) CryptographicOperations.ZeroMemory(bytes);
                }
            }
        }

        return RemoteImageLoadResult.Blocked(source.Host, "The remote image redirect could not be resolved safely.");
    }

    public void Dispose() => httpClient.Dispose();

    public static bool IsPublicAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var bytes = address.GetAddressBytes();
            return bytes[0] != 0 &&
                   bytes[0] != 10 &&
                   bytes[0] != 127 &&
                   !(bytes[0] == 100 && bytes[1] is >= 64 and <= 127) &&
                   !(bytes[0] == 169 && bytes[1] == 254) &&
                   !(bytes[0] == 172 && bytes[1] is >= 16 and <= 31) &&
                   !(bytes[0] == 192 && bytes[1] == 0 && bytes[2] is 0 or 2) &&
                   !(bytes[0] == 192 && bytes[1] == 168) &&
                   !(bytes[0] == 198 && bytes[1] is 18 or 19) &&
                   !(bytes[0] == 198 && bytes[1] == 51 && bytes[2] == 100) &&
                   !(bytes[0] == 203 && bytes[1] == 0 && bytes[2] == 113) &&
                   bytes[0] < 224;
        }

        if (address.AddressFamily != AddressFamily.InterNetworkV6)
        {
            return false;
        }

        var ipv6 = address.GetAddressBytes();
        return ipv6[0] is >= 0x20 and <= 0x3F &&
               !(ipv6[0] == 0x20 && ipv6[1] == 0x01 && ipv6[2] == 0x0D && ipv6[3] == 0xB8);
    }

    private static SocketsHttpHandler CreateProductionHandler(
        Func<string, CancellationToken, Task<IPAddress[]>> resolver) =>
        new()
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.None,
            ConnectTimeout = TimeSpan.FromSeconds(5),
            MaxConnectionsPerServer = 4,
            MaxResponseHeadersLength = 32,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            UseCookies = false,
            UseProxy = false,
            ConnectCallback = async (context, cancellationToken) =>
            {
                var addresses = await resolver(context.DnsEndPoint.Host, cancellationToken);
                if (addresses.Length == 0 || addresses.Any(address => !IsPublicAddress(address)))
                {
                    throw new HttpRequestException("Remote image host did not resolve exclusively to public addresses.");
                }

                Exception? lastFailure = null;
                foreach (var address in addresses)
                {
                    var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
                    try
                    {
                        await socket.ConnectAsync(
                            new IPEndPoint(address, context.DnsEndPoint.Port),
                            cancellationToken);
                        return new NetworkStream(socket, ownsSocket: true);
                    }
                    catch (Exception exception) when (exception is SocketException or OperationCanceledException)
                    {
                        socket.Dispose();
                        lastFailure = exception;
                    }
                }

                throw new HttpRequestException("Remote image host could not be reached.", lastFailure);
            }
        };

    private async Task<RemoteUriValidation> ValidatePublicImageUriAsync(
        Uri uri,
        CancellationToken cancellationToken)
    {
        if (!uri.IsAbsoluteUri ||
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            !string.IsNullOrWhiteSpace(uri.UserInfo) ||
            !uri.IsDefaultPort && uri.Port != 443)
        {
            return new RemoteUriValidation(false, SafeHost(uri), "Remote images must use a standard HTTPS address without embedded credentials.");
        }

        var host = SafeHost(uri);
        if (string.IsNullOrWhiteSpace(host) ||
            uri.IsLoopback ||
            host.EndsWith(".local", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".internal", StringComparison.OrdinalIgnoreCase) ||
            !host.Contains('.', StringComparison.Ordinal))
        {
            return new RemoteUriValidation(false, host, "Remote images cannot contact this device, a private network, or a single-label host.");
        }

        IPAddress[] addresses;
        try
        {
            addresses = await dnsResolver(host, cancellationToken);
        }
        catch (Exception exception) when (exception is SocketException or ArgumentException)
        {
            return new RemoteUriValidation(false, host, "The remote image host could not be resolved safely.");
        }

        return addresses.Length > 0 && addresses.All(IsPublicAddress)
            ? new RemoteUriValidation(true, host, string.Empty)
            : new RemoteUriValidation(false, host, "The remote image host resolves to a local, private, or non-routable address.");
    }

    private sealed class RemoteImageTooLargeException : IOException { }

    private static async Task<byte[]> ReadBoundedAsync(Stream stream, CancellationToken cancellationToken)
    {
        using var output = new MemoryStream();
        var buffer = new byte[32 * 1024];
        try
        {
            while (true)
            {
                var read = await stream.ReadAsync(buffer, cancellationToken);
                if (read == 0)
                {
                    break;
                }

                if (output.Length + read > MaximumImageBytes)
                {
                    throw new RemoteImageTooLargeException();
                }

                output.Write(buffer, 0, read);
            }

            return output.ToArray();
        }
        finally
        {
            CryptographicOperations.ZeroMemory(buffer);
            CryptographicOperations.ZeroMemory(output.GetBuffer());
        }
    }

    private static bool TryReadSafeRasterDimensions(
        ReadOnlySpan<byte> bytes,
        string contentType,
        out int width,
        out int height)
    {
        width = 0;
        height = 0;
        if (contentType.Equals("image/png", StringComparison.OrdinalIgnoreCase) &&
            bytes.Length >= 24 &&
            bytes[0] == 137 &&
            bytes[1] == 80 &&
            bytes[2] == 78 &&
            bytes[3] == 71 &&
            bytes[4] == 13 &&
            bytes[5] == 10 &&
            bytes[6] == 26 &&
            bytes[7] == 10)
        {
            width = BinaryPrimitives.ReadInt32BigEndian(bytes.Slice(16, 4));
            height = BinaryPrimitives.ReadInt32BigEndian(bytes.Slice(20, 4));
            return width > 0 && height > 0;
        }

        if (contentType.Equals("image/gif", StringComparison.OrdinalIgnoreCase) &&
            bytes.Length >= 10 &&
            (bytes[..6].SequenceEqual("GIF87a"u8) || bytes[..6].SequenceEqual("GIF89a"u8)))
        {
            width = BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(6, 2));
            height = BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(8, 2));
            return width > 0 && height > 0;
        }

        if (contentType.Equals("image/bmp", StringComparison.OrdinalIgnoreCase) &&
            bytes.Length >= 26 && bytes[0] == (byte)'B' && bytes[1] == (byte)'M')
        {
            var headerLength = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(14, 4));
            if (headerLength > bytes.Length - 14)
            {
                return false;
            }

            // BITMAPCOREHEADER stores unsigned 16-bit dimensions. Modern DIB
            // headers use signed 32-bit height (negative means top-down pixels).
            if (headerLength == 12)
            {
                width = BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(18, 2));
                height = BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(20, 2));
                return width > 0 && height > 0;
            }

            if (headerLength < 40)
            {
                return false;
            }

            width = BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(18, 4));
            var signedHeight = BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(22, 4));
            if (signedHeight == int.MinValue)
            {
                return false;
            }

            height = Math.Abs(signedHeight);
            return width > 0 && height > 0;
        }

        return contentType.Equals("image/jpeg", StringComparison.OrdinalIgnoreCase) &&
               TryReadJpegDimensions(bytes, out width, out height);
    }

    private static bool TryReadJpegDimensions(ReadOnlySpan<byte> bytes, out int width, out int height)
    {
        width = 0;
        height = 0;
        if (bytes.Length < 4 || bytes[0] != 0xFF || bytes[1] != 0xD8)
        {
            return false;
        }

        var offset = 2;
        while (offset + 4 <= bytes.Length)
        {
            while (offset < bytes.Length && bytes[offset] == 0xFF)
            {
                offset++;
            }

            if (offset >= bytes.Length)
            {
                return false;
            }

            var marker = bytes[offset++];
            if (marker is 0xD8 or 0xD9)
            {
                continue;
            }

            if (offset + 2 > bytes.Length)
            {
                return false;
            }

            var segmentLength = BinaryPrimitives.ReadUInt16BigEndian(bytes.Slice(offset, 2));
            if (segmentLength < 2 || offset + segmentLength > bytes.Length)
            {
                return false;
            }

            if (marker is 0xC0 or 0xC1 or 0xC2 or 0xC3 or 0xC5 or 0xC6 or 0xC7 or 0xC9 or 0xCA or 0xCB or 0xCD or 0xCE or 0xCF)
            {
                if (segmentLength < 7)
                {
                    return false;
                }

                height = BinaryPrimitives.ReadUInt16BigEndian(bytes.Slice(offset + 3, 2));
                width = BinaryPrimitives.ReadUInt16BigEndian(bytes.Slice(offset + 5, 2));
                return width > 0 && height > 0;
            }

            offset += segmentLength;
        }

        return false;
    }

    private static bool IsRedirect(HttpStatusCode statusCode) =>
        statusCode is HttpStatusCode.Moved or
            HttpStatusCode.Redirect or
            HttpStatusCode.RedirectMethod or
            HttpStatusCode.TemporaryRedirect or
            HttpStatusCode.PermanentRedirect;

    private static string SafeHost(Uri uri) =>
        uri.IsAbsoluteUri ? uri.IdnHost.TrimEnd('.').ToLowerInvariant() : string.Empty;

    private static Task<IPAddress[]> ResolveHostAsync(string host, CancellationToken cancellationToken) =>
        Dns.GetHostAddressesAsync(host, cancellationToken);

    private sealed record RemoteUriValidation(bool Allowed, string Host, string Detail);
}
