using System.Net;
using System.Net.Sockets;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using Tapal.Platform;

namespace Tapal.App.Services;

public enum CleaningUnsubscribeState
{
    Requested,
    Failed,
    Deferred,
    UserCancelled,
    Uncertain,
    Opened,
    Confirmed
}

public enum CleaningUnsubscribeOutcome
{
    Accepted,
    Rejected,
    Uncertain
}

public sealed record CleaningUnsubscribeExecutionResult(
    CleaningUnsubscribeOutcome Outcome,
    int? StatusCode,
    string Detail)
{
    public bool Succeeded => Outcome == CleaningUnsubscribeOutcome.Accepted;
}

public sealed record CleaningUnsubscribeHistoryItem(
    string Id,
    DateTimeOffset OccurredAtUtc,
    string GroupId,
    string GroupTitle,
    string Method,
    CleaningUnsubscribeState State,
    string Target,
    string Detail,
    int? StatusCode);

public sealed record CleaningUnsubscribeHistoryDocument(
    int SchemaVersion,
    IReadOnlyList<CleaningUnsubscribeHistoryItem> Items);

public interface ICleaningUnsubscribeService
{
    Task<CleaningUnsubscribeExecutionResult> ExecuteOneClickAsync(
        string target,
        CancellationToken cancellationToken);
}

public sealed class CleaningUnsubscribeHistoryStore
{
    public const int CurrentSchemaVersion = 1;

    private const int MaxPersistedItems = 100;
    private const int MaxDocumentBytes = 16 * 1024 * 1024;
    private const string RedactedTarget = "[redacted unsubscribe target]";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly EncryptedPrivateJsonFileStore fileStore;
    private readonly SemaphoreSlim mutationGate = new(1, 1);

    public CleaningUnsubscribeHistoryStore(IPlatformServices platformServices)
    {
        fileStore = new EncryptedPrivateJsonFileStore(
            platformServices,
            Path.Combine(platformServices.Paths.ConfigDirectory, "cleaning-unsubscribe-history.json"),
            "tapal.cleaning-unsubscribe-history.key.v1",
            "Tapal.CleaningUnsubscribeHistory.v1",
            actualProfileOwner: this);
    }

    public Task<IReadOnlyList<CleaningUnsubscribeHistoryItem>> ListRecentAsync(CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => ListRecentAsyncProfileDocumentCore1(cancellationToken), cancellationToken);

    private async Task<IReadOnlyList<CleaningUnsubscribeHistoryItem>> ListRecentAsyncProfileDocumentCore1(CancellationToken cancellationToken)
    {
        var document = await fileStore.LoadAsync<CleaningUnsubscribeHistoryDocument>(
            AppJsonSerializer.TypeInfo<CleaningUnsubscribeHistoryDocument>(JsonOptions),
            candidate => candidate.SchemaVersion == CurrentSchemaVersion &&
                         candidate.Items is not null &&
                         candidate.Items.All(item => item is not null),
            // Keep legacy plaintext read-only here; the generic migration would
            // re-encrypt raw token URLs before this store can redact them.
            legacyMigration: (_, _) => Task.CompletedTask,
            cancellationToken: cancellationToken,
            maximumFileBytes: MaxDocumentBytes);
        return document?.SchemaVersion == CurrentSchemaVersion
            ? document.Items
                .OrderByDescending(item => item.OccurredAtUtc)
                .Take(MaxPersistedItems)
                .Select(RedactItem)
                .ToArray()
            : [];
    }

    public Task<CleaningUnsubscribeHistoryItem> AppendAsync(
        string groupId,
        string groupTitle,
        string method,
        CleaningUnsubscribeState state,
        string target,
        string detail,
        int? statusCode,
        CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => AppendAsyncProfileDocumentCore2(groupId, groupTitle, method, state, target, detail, statusCode, cancellationToken), cancellationToken);

    private async Task<CleaningUnsubscribeHistoryItem> AppendAsyncProfileDocumentCore2(
        string groupId,
        string groupTitle,
        string method,
        CleaningUnsubscribeState state,
        string target,
        string detail,
        int? statusCode,
        CancellationToken cancellationToken)
    {
        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            var item = new CleaningUnsubscribeHistoryItem(
                $"unsubscribe-{DateTimeOffset.UtcNow:yyyyMMddHHmmssfffffff}",
                DateTimeOffset.UtcNow,
                groupId,
                groupTitle,
                method,
                state,
                RedactedTarget,
                string.Equals(method, "One-click", StringComparison.OrdinalIgnoreCase)
                    ? SafeOneClickDetail(state, statusCode)
                    : detail,
                statusCode);
            var items = (await ListRecentAsync(cancellationToken))
                .Prepend(item)
                .Take(MaxPersistedItems)
                .ToArray();

            var document = new CleaningUnsubscribeHistoryDocument(CurrentSchemaVersion, items);
            await fileStore.SaveAsync(
                document,
                AppJsonSerializer.TypeInfo<CleaningUnsubscribeHistoryDocument>(JsonOptions),
                cancellationToken,
                maximumFileBytes: MaxDocumentBytes);
            return item;
        }
        finally
        {
            mutationGate.Release();
        }
    }

    private static CleaningUnsubscribeHistoryItem RedactItem(CleaningUnsubscribeHistoryItem item) =>
        item with
        {
            Target = RedactedTarget,
            Detail = string.Equals(item.Method, "One-click", StringComparison.OrdinalIgnoreCase)
                ? SafeOneClickDetail(item.State, item.StatusCode)
                : item.Detail
        };

    private static string SafeOneClickDetail(CleaningUnsubscribeState state, int? statusCode) =>
        state switch
        {
            CleaningUnsubscribeState.Requested => "One-click request accepted by the endpoint.",
            CleaningUnsubscribeState.Opened => "Manual unsubscribe link was handed off to the browser; outcome requires user confirmation.",
            CleaningUnsubscribeState.Confirmed => "User confirmed completion of manual web unsubscribe.",
            CleaningUnsubscribeState.Uncertain => "One-click request outcome is unknown. Check the subscription before any manual retry.",
            CleaningUnsubscribeState.Failed when statusCode is { } code =>
                $"Previous one-click attempt returned HTTP {code}. Check the subscription before any manual retry.",
            CleaningUnsubscribeState.Failed => "Previous one-click attempt has no confirmed result. Check the subscription before any manual retry.",
            CleaningUnsubscribeState.UserCancelled => "User cancelled before sending.",
            _ => "One-click unsubscribe action recorded."
        };
}

public sealed class CleaningUnsubscribeService : ICleaningUnsubscribeService
{
    private readonly HttpClient httpClient;

    public CleaningUnsubscribeService()
        : this(new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            Credentials = null,
            PreAuthenticate = false,
            ConnectCallback = ConnectPublicEndpointAsync
        }))
    {
    }

    // An injected client is only for callers supplying an equally restricted handler.
    // Production composition uses the constructor above so redirects cannot send the
    // opaque header token or POST body to a second destination.
    public CleaningUnsubscribeService(HttpClient httpClient)
    {
        this.httpClient = httpClient;
    }

    public Task<CleaningUnsubscribeExecutionResult> ExecuteOneClickAsync(
        string target,
        CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => ExecuteOneClickAsyncProfileDocumentCore3(target, cancellationToken), cancellationToken);

    private async Task<CleaningUnsubscribeExecutionResult> ExecuteOneClickAsyncProfileDocumentCore3(
        string target,
        CancellationToken cancellationToken)
    {
        if (!TryGetAdmissibleOneClickUri(target, out var uri))
        {
            return new CleaningUnsubscribeExecutionResult(
                CleaningUnsubscribeOutcome.Rejected,
                null,
                "One-click unsubscribe requires a public HTTPS endpoint without embedded credentials or a fragment. Nothing was sent.");
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, uri)
        {
            Content = new FormUrlEncodedContent(
            [
                new KeyValuePair<string, string>("List-Unsubscribe", "One-Click")
            ])
        };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/plain"));

        try
        {
            using var response = await httpClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken);
            var statusCode = (int)response.StatusCode;
            if (response.RequestMessage?.RequestUri is { } responseUri && responseUri != uri)
            {
                return new CleaningUnsubscribeExecutionResult(
                    CleaningUnsubscribeOutcome.Uncertain,
                    statusCode,
                    "The HTTP client changed the unsubscribe destination. The request status is unknown; check the subscription before any manual retry.");
            }

            if (response.IsSuccessStatusCode)
            {
                return new CleaningUnsubscribeExecutionResult(
                    CleaningUnsubscribeOutcome.Accepted,
                    statusCode,
                    "One-click unsubscribe request accepted by the endpoint.");
            }

            if (statusCode is 400 or 401 or 403 or 404 or 405 or 410 or 422)
            {
                return new CleaningUnsubscribeExecutionResult(
                    CleaningUnsubscribeOutcome.Rejected,
                    statusCode,
                    $"The endpoint rejected the one-click request with HTTP {statusCode}.");
            }

            return new CleaningUnsubscribeExecutionResult(
                CleaningUnsubscribeOutcome.Uncertain,
                statusCode,
                statusCode is >= 300 and < 400
                    ? $"The endpoint returned HTTP {statusCode}. Tapal did not follow its redirect. The request status is unknown; check the subscription before any manual retry."
                    : $"The endpoint returned HTTP {statusCode} without a confirmed result. Check the subscription before any manual retry.");
        }
        catch (Exception)
        {
            return new CleaningUnsubscribeExecutionResult(
                CleaningUnsubscribeOutcome.Uncertain,
                null,
                "Tapal could not verify whether the one-click request reached the endpoint. Check the subscription before any manual retry.");
        }
    }

    internal static bool TryGetAdmissibleOneClickUri(string target, out Uri uri)
    {
        uri = null!;
        if (!Uri.TryCreate(target, UriKind.Absolute, out var parsed) ||
            parsed.Scheme != Uri.UriSchemeHttps ||
            !string.IsNullOrEmpty(parsed.UserInfo) ||
            !string.IsNullOrEmpty(parsed.Fragment) ||
            parsed.IsLoopback ||
            string.IsNullOrWhiteSpace(parsed.IdnHost) ||
            (IPAddress.TryParse(parsed.IdnHost.Trim('[', ']'), out var literalAddress) &&
             !IsPublicAddress(literalAddress)))
        {
            return false;
        }

        uri = parsed;
        return true;
    }

    private static async ValueTask<Stream> ConnectPublicEndpointAsync(
        SocketsHttpConnectionContext context,
        CancellationToken cancellationToken)
    {
        var addresses = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, cancellationToken);
        if (addresses.Length == 0 || addresses.Any(address => !IsPublicAddress(address)))
        {
            throw new HttpRequestException("Unsubscribe destination did not resolve exclusively to public addresses.");
        }

        SocketException? lastSocketError = null;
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
            catch (SocketException exception)
            {
                lastSocketError = exception;
                socket.Dispose();
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }

        throw new HttpRequestException("Unsubscribe destination was unreachable.", lastSocketError);
    }

    private static bool IsPublicAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        var bytes = address.GetAddressBytes();
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            return bytes[0] is not (0 or 10 or 127) &&
                   bytes[0] < 224 &&
                   !(bytes[0] == 100 && bytes[1] is >= 64 and <= 127) &&
                   !(bytes[0] == 169 && bytes[1] == 254) &&
                   !(bytes[0] == 172 && bytes[1] is >= 16 and <= 31) &&
                   !(bytes[0] == 192 && bytes[1] == 0 && bytes[2] is 0 or 2) &&
                   // The deprecated 6to4 relay block is not an ordinary
                   // public unsubscribe destination. IANA also marks its
                   // 192.88.99.2 relay anycast as not globally reachable.
                   !(bytes[0] == 192 && bytes[1] == 88 && bytes[2] == 99) &&
                   !(bytes[0] == 192 && bytes[1] == 168) &&
                   !(bytes[0] == 198 &&
                     ((bytes[1] is 18 or 19) || (bytes[1] == 51 && bytes[2] == 100))) &&
                   !(bytes[0] == 203 && bytes[1] == 0 && bytes[2] == 113);
        }

        // Conservatively exclude IANA's reserved 2001::/23 protocol block,
        // including its more-specific globally reachable anycast allocations.
        // This static boundary still needs registry maintenance and final
        // network validation; it is not a live routability oracle.
        return address.AddressFamily == AddressFamily.InterNetworkV6 &&
               (bytes[0] & 0xe0) == 0x20 &&
               !(bytes[0] == 0x20 && bytes[1] == 0x01 && bytes[2] == 0x0d && bytes[3] == 0xb8) &&
               !(bytes[0] == 0x20 && bytes[1] == 0x01 && bytes[2] <= 0x01) &&
               !(bytes[0] == 0x3f && bytes[1] == 0xff && (bytes[2] & 0xf0) == 0x00) &&
               !(bytes[0] == 0x20 && bytes[1] == 0x02);
    }
}
