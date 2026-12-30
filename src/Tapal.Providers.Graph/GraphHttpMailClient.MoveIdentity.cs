using System.Net;
using System.Runtime.ExceptionServices;
using System.Text.Json;

namespace Tapal.Providers.Graph;

public sealed partial class GraphHttpMailClient : IGraphMoveIdentityClient
{
    private const int MaxGraphIdentityResponseBytes = 16 * 1024;

    public async Task<GraphImmutableMessageLocation> GetImmutableMessageLocationAsync(
        GraphAccountSettings settings,
        string accessToken,
        string messageId,
        CancellationToken cancellationToken)
    {
        RequireIdentity(messageId, nameof(messageId));
        using var request = Request(
            HttpMethod.Get,
            $"me/messages/{Uri.EscapeDataString(messageId)}?$select=id,parentFolderId",
            accessToken);
        request.Headers.Add("Prefer", "IdType=\"ImmutableId\"");
        using var response = await SendGraphHeadersWithDeadlineAsync(
            request, GraphSmallBodyDeadline, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken, messageRequired: true);
        if (response.StatusCode != HttpStatusCode.OK)
            throw new InvalidDataException("Microsoft Graph returned an unexpected message observation status.");

        using var document = await ReadBoundedGraphIdentityJsonAsync(response, cancellationToken);
        var immutableId = ReadUniqueString(document.RootElement, "id");
        var folderId = ReadUniqueString(document.RootElement, "parentFolderId");
        if (!IsValidIdentity(immutableId) || !IsValidIdentity(folderId))
        {
            throw new InvalidDataException(
                "Microsoft Graph returned a message without an immutable ID or parent folder.");
        }

        return new GraphImmutableMessageLocation(immutableId!, folderId!);
    }

    public Task<string> TranslateRestIdToImmutableAsync(
        GraphAccountSettings settings,
        string accessToken,
        string restId,
        CancellationToken cancellationToken) =>
        TranslateSingleIdAsync(accessToken, restId, "restId", "restImmutableEntryId", cancellationToken);

    public Task<string> TranslateImmutableIdToRestAsync(
        GraphAccountSettings settings,
        string accessToken,
        string immutableId,
        CancellationToken cancellationToken) =>
        TranslateSingleIdAsync(accessToken, immutableId, "restImmutableEntryId", "restId", cancellationToken);

    private async Task<string> TranslateSingleIdAsync(
        string accessToken,
        string inputId,
        string sourceIdType,
        string targetIdType,
        CancellationToken cancellationToken) =>
        (await TranslateSingleIdCoreAsync(accessToken, inputId, sourceIdType,
            targetIdType, observeRefusal: false, cancellationToken)).Id ??
        throw new InvalidDataException("Microsoft Graph did not return the required ID translation.");

    // Only the optional tracked-Sent read selects clean unavailability. The
    // original move-identity APIs keep their exact required-result behavior.
    private async Task<GraphIdentityTranslationResult> TranslateSingleIdCoreAsync(
        string accessToken, string inputId, string sourceIdType, string targetIdType,
        bool observeRefusal, CancellationToken cancellationToken, GraphTrackedSentExchange? observation = null)
    {
        RequireIdentity(inputId, nameof(inputId));
        if (observation is not null) observation.RequestFactoryEntered = true;
        var request = Request(HttpMethod.Post, "me/translateExchangeIds", accessToken,
            new GraphTranslateExchangeIdsRequest([inputId], sourceIdType, targetIdType));
        observation?.RecordRequest(request);
        HttpResponseMessage? response = null;
        if (observation is null)
        {
            using (request)
            {
                response = await SendGraphHeadersWithDeadlineAsync(request, GraphSmallBodyDeadline, cancellationToken);
                using (response) return await ReadOriginalResultAsync();
            }
        }
        Exception? first = null;
        try
        {
            response = await SendGraphHeadersWithDeadlineAsync(request, GraphSmallBodyDeadline,
                cancellationToken, observation);
            return await ReadOriginalResultAsync();
        }
        catch (Exception error)
        { first = error; observation.RecordEffectiveFailure(error); throw; }
        finally { RetireTrackedResponseAndRequest(response, request, observation, first); }

        async Task<GraphIdentityTranslationResult> ReadOriginalResultAsync()
        {
            var actualResponse = response ?? throw new InvalidDataException("The original Graph translation response is absent.");
            cancellationToken.ThrowIfCancellationRequested();
            if (observeRefusal && !actualResponse.IsSuccessStatusCode)
            {
                var failure = GraphResponseFailure(actualResponse, messageRequired: false);
                var refused = new GraphIdentityTranslationResult(null, (int)actualResponse.StatusCode, failure);
                observation?.RecordEffectiveFailure(failure);
                observation?.RecordParsedTranslation(refused);
                return refused;
            }
            await EnsureSuccessAsync(actualResponse, cancellationToken);
            if (actualResponse.StatusCode != HttpStatusCode.OK)
                throw new InvalidDataException("Microsoft Graph returned an unexpected ID translation status.");
            var body = ReadBoundedGraphIdentityJsonAsync(actualResponse, cancellationToken, observation);
            if (observation is not null) observation.BodyTask = body;
            var document = await body;
            if (observation is null)
            {
                using (document) return CaptureOriginal(document);
            }
            Exception? bodyFirst = null;
            try
            {
                var actual = CaptureOriginal(document);
                observation.RecordParsedTranslation(actual); // SAME result before document/response cleanup.
                return actual;
            }
            catch (Exception error)
            { bodyFirst = error; observation.RecordEffectiveFailure(error); throw; }
            finally
            {
                try { document.Dispose(); observation.IdentityDocumentRetired = true; }
                catch (Exception cleanup)
                {
                    observation.RecordRetirementFailure(cleanup);
                    if (bodyFirst is not null) ExceptionDispatchInfo.Capture(bodyFirst).Throw();
                    throw;
                }
            }
        }
        GraphIdentityTranslationResult CaptureOriginal(JsonDocument document)
        {
            var value = ReadUniqueProperty(document.RootElement, "value");
            if (value is null || value.Value.ValueKind != JsonValueKind.Array || value.Value.GetArrayLength() != 1)
                throw new InvalidDataException("Microsoft Graph returned an ambiguous ID translation.");
            var item = value.Value[0];
            var sourceId = ReadUniqueString(item, "sourceId");
            var targetId = ReadUniqueString(item, "targetId");
            if (!string.Equals(sourceId, inputId, StringComparison.Ordinal) || !IsValidIdentity(targetId))
                throw new InvalidDataException("Microsoft Graph did not return one exact ID translation for the requested message.");
            return new(targetId);
        }
    }

    private sealed record GraphIdentityTranslationResult(string? Id,
        int? HttpStatus = null, Exception? Failure = null);

    private static async Task<JsonDocument> ReadBoundedGraphIdentityJsonAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken, GraphTrackedSentExchange? observation = null)
    {
        ValidateGraphSuccessFraming(response, MaxGraphIdentityResponseBytes, "identity");
        var declaredLength = response.Content.Headers.ContentLength;

        var bytes = new byte[MaxGraphIdentityResponseBytes + 1];
        var count = 0;
        using (var bodyDeadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            bodyDeadline.CancelAfter(GraphSmallBodyDeadline);
            try
            {
                await ReadOriginalGraphResponseStreamAsync(response, ReadOriginalBodyAsync,
                    cancellationToken, bodyDeadline, observation,
                    "Microsoft Graph identity response body exceeded its read deadline.",
                    "Microsoft Graph identity response body transport timed out or was canceled without caller cancellation.");
                async Task<bool> ReadOriginalBodyAsync(Stream stream)
                {
                    while (count < bytes.Length)
                    {
                        var read = await stream.ReadAsync(bytes.AsMemory(count), bodyDeadline.Token);
                        if (read == 0) break;
                        count += read;
                    }
                    bodyDeadline.Token.ThrowIfCancellationRequested();
                    return true;
                }
            }
            catch (OperationCanceledException error) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException(bodyDeadline.IsCancellationRequested
                    ? "Microsoft Graph identity response body exceeded its read deadline."
                    : "Microsoft Graph identity response body transport timed out or was canceled without caller cancellation.", error);
            }
        }

        if (count > MaxGraphIdentityResponseBytes)
            throw new InvalidDataException("Microsoft Graph returned an oversized identity response.");
        if (declaredLength is not null && declaredLength.Value != count)
            throw new InvalidDataException("Microsoft Graph identity response length does not match its declaration.");

        try
        {
            var actual = JsonDocument.Parse(bytes.AsMemory(0, count),
                new JsonDocumentOptions { MaxDepth = 8 });
            if (observation is not null) observation.IdentityDocument = actual;
            return actual;
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("Microsoft Graph returned a malformed identity response.", exception);
        }
    }

    private static string? ReadUniqueString(JsonElement element, string name)
    {
        var property = ReadUniqueProperty(element, name);
        return property.HasValue && property.Value.ValueKind == JsonValueKind.String
            ? property.Value.GetString()
            : null;
    }

    private static JsonElement? ReadUniqueProperty(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Microsoft Graph returned a malformed identity response.");

        JsonElement? value = null;
        foreach (var property in element.EnumerateObject())
        {
            if (!property.NameEquals(name))
                continue;
            if (value.HasValue)
                throw new InvalidDataException("Microsoft Graph returned an ambiguous identity response.");
            value = property.Value;
        }

        return value;
    }

    private static void RequireIdentity(string value, string name)
    {
        if (!IsValidIdentity(value))
            throw new ArgumentException("A nonempty provider ID of at most 4096 characters is required.", name);
    }

    private static bool IsValidIdentity(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= 4096;

    private sealed record GraphTranslateExchangeIdsRequest(
        IReadOnlyList<string> InputIds,
        string SourceIdType,
        string TargetIdType);
}
