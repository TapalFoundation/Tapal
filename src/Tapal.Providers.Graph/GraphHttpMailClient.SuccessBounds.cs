using System.Runtime.ExceptionServices;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Tapal.Providers.Graph;

public sealed partial class GraphHttpMailClient
{
    private static readonly TimeSpan GraphSmallBodyDeadline = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan GraphLargeBodyDeadline = TimeSpan.FromMinutes(10);
    private const int MaxGraphListPages = 64;
    private const int MaxGraphPaginatedBytes = 64 * 1024 * 1024;
    private const int MaxGraphPaginatedItems = 10_000;
    private const int MaxGraphCursorCharacters = 32 * 1024;
    private const int MaxGraphContactCursorStateCharacters = 16 * 1024 * 1024;
    private const int MaxGraphContactCursorFolders = MaxGraphListPages * 100;
    private const int MaxGraphContactCursorPayloadCharacters = 2 * 1024 * 1024;

    private static void ValidateGraphContactCursorState(IReadOnlyDictionary<string, string> links)
    {
        if (links.Count is 0 or > MaxGraphContactCursorFolders)
            throw new InvalidDataException("Microsoft Graph contact cursor has an invalid folder count.");
        var characters = 0;
        foreach (var (folderId, cursor) in links)
        {
            if (string.IsNullOrWhiteSpace(folderId) || string.IsNullOrWhiteSpace(cursor) ||
                folderId.Length > MaxGraphCursorCharacters || cursor.Length > MaxGraphCursorCharacters ||
                folderId.Length > MaxGraphContactCursorPayloadCharacters - characters)
                throw new InvalidDataException("Microsoft Graph contact cursor exceeds its retained size limit.");
            characters += folderId.Length;
            if (cursor.Length > MaxGraphContactCursorPayloadCharacters - characters)
                throw new InvalidDataException("Microsoft Graph contact cursor exceeds its retained size limit.");
            characters += cursor.Length;
        }
    }

    private sealed class GraphPageBudget(Uri serviceBase, int maximumPages)
    {
        private readonly HashSet<string> seen = new(StringComparer.Ordinal);
        private int pages;
        private int responseBytes;
        private int items;

        public void ValidateCursor(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || path.Length > MaxGraphCursorCharacters)
                throw new InvalidDataException("Microsoft Graph returned an invalid or oversized page cursor.");
            if (!Uri.TryCreate(serviceBase, path, out var resolved) ||
                !string.Equals(resolved.Scheme, serviceBase.Scheme, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(resolved.Host, serviceBase.Host, StringComparison.OrdinalIgnoreCase) ||
                resolved.Port != serviceBase.Port || resolved.UserInfo.Length != 0 ||
                resolved.Fragment.Length != 0)
                throw new InvalidDataException("Microsoft Graph returned a page cursor outside the configured API origin.");
        }

        public void ValidateCollectionRoute(string path, string expectedCollectionPath)
        {
            ValidateCursor(path);
            // Compare the URI that Request will actually send. Query and opaque
            // skip/delta tokens may change, but the issuing collection may not.
            var actual = new Uri(serviceBase, path).AbsolutePath;
            var expected = new Uri(serviceBase, expectedCollectionPath).AbsolutePath;
            if (!string.Equals(actual, expected, StringComparison.Ordinal))
                throw new InvalidDataException(
                    "Microsoft Graph page cursor changed collections.");
        }

        public void Admit(string path, string expectedCollectionPath)
        {
            ValidateCollectionRoute(path, expectedCollectionPath);
            if (pages >= maximumPages)
                throw new InvalidDataException("Microsoft Graph pagination exceeded its page budget.");
            if (!seen.Add(path))
                throw new InvalidDataException("Microsoft Graph pagination repeated a page cursor.");
            pages++;
        }

        public void CheckContinuation(string? path, string expectedCollectionPath,
            bool willFollow = true)
        {
            if (path is null) return;
            ValidateCollectionRoute(path, expectedCollectionPath);
            // A caller item limit can end a read intentionally. Its continuation
            // is not consumed, so it need not fit the remaining page budget.
            if (!willFollow) return;
            if (pages >= maximumPages)
                throw new InvalidDataException("Microsoft Graph pagination exceeded its page budget.");
            if (seen.Contains(path))
                throw new InvalidDataException("Microsoft Graph pagination repeated a page cursor.");
        }

        public void AcceptBodyBytes(int count)
        {
            if (count < 0 || count > MaxGraphPaginatedBytes - responseBytes)
                throw new InvalidDataException("Microsoft Graph pagination exceeded its aggregate response-byte budget.");
            responseBytes += count;
        }

        public void AcceptItems(int count)
        {
            if (count < 0 || count > MaxGraphPaginatedItems - items)
                throw new InvalidDataException("Microsoft Graph pagination exceeded its aggregate item budget.");
            items += count;
        }
    }

    private static void ValidateGraphSuccessFraming(HttpResponseMessage response,
        int maximumBytes, string contentKind)
    {
        var declaredLength = response.Content.Headers.ContentLength;
        if (maximumBytes <= 0 || response.StatusCode == HttpStatusCode.PartialContent ||
            response.Content.Headers.ContentRange is not null ||
            declaredLength < 0 || declaredLength > maximumBytes ||
            response.Content.Headers.ContentEncoding.Any(value =>
                !string.Equals(value, "identity", StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidDataException(
                $"Microsoft Graph {contentKind} response is partial, encoded, or exceeds its declared byte limit.");
        }
    }

    private static async Task<T> ReadBoundedGraphJsonAsync<T>(HttpResponseMessage response,
        JsonTypeInfo<T> typeInfo, int maximumBytes, CancellationToken cancellationToken,
        GraphPageBudget? pageBudget = null, bool caseInsensitiveRootProperties = false,
        bool caseInsensitiveAllProperties = false,
        Action<T>? retainParsed = null, IGraphResponseObservation? trackedObservation = null,
        Action<ReadOnlyMemory<byte>>? admitBeforeModel=null)
    {
        ValidateGraphSuccessFraming(response, maximumBytes, "JSON");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(maximumBytes > MaxGraphJsonResponseBytes
            ? GraphLargeBodyDeadline : GraphSmallBodyDeadline);
        try
        {
            return await ReadOriginalGraphResponseStreamAsync(response, ReadOriginalBodyAsync,
                cancellationToken, deadline, trackedObservation,
                "Microsoft Graph JSON response body exceeded its read deadline.").ConfigureAwait(false);
        }
        catch (OperationCanceledException error) when
            (!cancellationToken.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new TimeoutException("Microsoft Graph JSON response body exceeded its read deadline.", error);
        }

        async Task<T> ReadOriginalBodyAsync(Stream stream)
        {
            var bytes = await ReadGraphBoundedBytesAsync(stream, maximumBytes,
                "JSON", deadline.Token, response.Content.Headers.ContentLength);
            try
            {
                if (response.Content.Headers.ContentLength is long declared && declared != bytes.LongLength)
                    throw new InvalidDataException("Microsoft Graph JSON response length does not match its declaration.");
                deadline.Token.ThrowIfCancellationRequested();
                pageBudget?.AcceptBodyBytes(bytes.Length);
                try
                {
                    admitBeforeModel?.Invoke(bytes);
                    RejectDuplicateGraphJsonProperties(bytes, deadline.Token,
                        caseInsensitiveRootProperties, caseInsensitiveAllProperties);
                    var parsed = JsonSerializer.Deserialize(bytes.AsSpan(), typeInfo) ??
                        throw new InvalidDataException("Microsoft Graph returned an empty JSON response.");
                    retainParsed?.Invoke(parsed); // SAME object, before zeroing and stream/response cleanup.
                    return parsed;
                }
                catch (JsonException error)
                {
                    throw new InvalidDataException("Microsoft Graph returned malformed JSON.", error);
                }
            }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
    }

    // One original stream/retirement owner serves both bounded Graph JSON
    // readers. Ordinary unobserved calls keep the same await-using behavior.
    private static async Task<T> ReadOriginalGraphResponseStreamAsync<T>(HttpResponseMessage response,
        Func<Stream, Task<T>> readOriginalBody, CancellationToken originalToken,
        CancellationTokenSource deadline, IGraphResponseObservation? observation,
        string deadlineMessage, string? transportMessage = null)
    {
        if (observation is null)
        {
            await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token);
            return await readOriginalBody(stream).ConfigureAwait(false);
        }
        Stream? actualStream = null;
        Exception? first = null;
        var read = observation as GraphTrackedSentExchange;
        try
        {
            if (read is not null) read.StreamCallEntered = true;
            var actual = response.Content.ReadAsStreamAsync(deadline.Token);
            if (read is not null) read.StreamTask = actual;
            actualStream = await actual ?? throw new InvalidDataException(
                "Microsoft Graph did not return the actual response stream.");
            observation.RecordActualResponseStream(actualStream);
            return await readOriginalBody(actualStream).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            first = error is OperationCanceledException && !originalToken.IsCancellationRequested &&
                (deadline.IsCancellationRequested || transportMessage is not null)
                ? new TimeoutException(deadline.IsCancellationRequested ? deadlineMessage : transportMessage, error)
                : error;
            observation.RecordEffectiveFailure(first);
            ExceptionDispatchInfo.Capture(first).Throw(); throw;
        }
        finally
        {
            if (actualStream is not null)
            {
                try
                {
                    var returned = actualStream.DisposeAsync();
                    if (read is not null)
                    {
                        var actualRetirement = returned.AsTask();
                        read.StreamRetirementTask = actualRetirement;
                        await actualRetirement.ConfigureAwait(false);
                        read.StreamRetirementReturned = true;
                    }
                    else await returned.ConfigureAwait(false);
                }
                catch (Exception cleanup)
                {
                    observation.RecordRetirementFailure(cleanup);
                    if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
                    throw;
                }
            }
        }
    }

    private static void RejectDuplicateGraphJsonProperties(ReadOnlySpan<byte> bytes,
        CancellationToken cancellationToken, bool caseInsensitiveRootProperties = false,
        bool caseInsensitiveAllProperties = false)
    {
        var reader = new Utf8JsonReader(bytes,
            new JsonReaderOptions { MaxDepth = 64 });
        var objects = new Stack<HashSet<string>>();
        while (reader.Read())
        {
            cancellationToken.ThrowIfCancellationRequested();
            switch (reader.TokenType)
            {
                case JsonTokenType.StartObject:
                    objects.Push(new HashSet<string>(caseInsensitiveAllProperties ||
                        (objects.Count == 0 && caseInsensitiveRootProperties)
                        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal));
                    break;
                case JsonTokenType.EndObject:
                    objects.Pop();
                    break;
                case JsonTokenType.PropertyName:
                    if (objects.Count == 0 ||
                        !objects.Peek().Add(reader.GetString() ?? string.Empty))
                        throw new InvalidDataException("Microsoft Graph JSON response has a duplicate property.");
                    break;
            }
        }
    }
}
