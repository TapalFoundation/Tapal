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
    UserCancelled
}

public sealed record CleaningUnsubscribeExecutionResult(
    bool Succeeded,
    int? StatusCode,
    string Detail);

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
            "Tapal.CleaningUnsubscribeHistory.v1");
    }

    public async Task<IReadOnlyList<CleaningUnsubscribeHistoryItem>> ListRecentAsync(CancellationToken cancellationToken)
    {
        var document = await fileStore.LoadAsync<CleaningUnsubscribeHistoryDocument>(
            AppJsonSerializer.TypeInfo<CleaningUnsubscribeHistoryDocument>(JsonOptions),
            candidate => candidate.SchemaVersion == CurrentSchemaVersion && candidate.Items is not null,
            cancellationToken);
        return document?.SchemaVersion == CurrentSchemaVersion
            ? document.Items
                .OrderByDescending(item => item.OccurredAtUtc)
                .Take(MaxPersistedItems)
                .ToArray()
            : [];
    }

    public async Task<CleaningUnsubscribeHistoryItem> AppendAsync(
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
                target,
                detail,
                statusCode);
            var items = (await ListRecentAsync(cancellationToken))
                .Prepend(item)
                .Take(MaxPersistedItems)
                .ToArray();

            var document = new CleaningUnsubscribeHistoryDocument(CurrentSchemaVersion, items);
            await fileStore.SaveAsync(
                document,
                AppJsonSerializer.TypeInfo<CleaningUnsubscribeHistoryDocument>(JsonOptions),
                cancellationToken);
            return item;
        }
        finally
        {
            mutationGate.Release();
        }
    }
}

public sealed class CleaningUnsubscribeService : ICleaningUnsubscribeService
{
    private readonly HttpClient httpClient;

    public CleaningUnsubscribeService(HttpClient httpClient)
    {
        this.httpClient = httpClient;
    }

    public async Task<CleaningUnsubscribeExecutionResult> ExecuteOneClickAsync(
        string target,
        CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(target, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && !IsLoopbackHttp(uri)))
        {
            return new CleaningUnsubscribeExecutionResult(
                false,
                null,
                "One-click unsubscribe requires HTTPS, except loopback test endpoints.");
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
            using var response = await httpClient.SendAsync(request, cancellationToken);
            return new CleaningUnsubscribeExecutionResult(
                response.IsSuccessStatusCode,
                (int)response.StatusCode,
                response.IsSuccessStatusCode
                    ? "One-click unsubscribe request accepted."
                    : $"One-click unsubscribe failed with HTTP {(int)response.StatusCode}.");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            return new CleaningUnsubscribeExecutionResult(false, null, exception.Message);
        }
    }

    private static bool IsLoopbackHttp(Uri uri) =>
        uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback;
}
