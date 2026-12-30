using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Tapal.Core.Domain;

namespace Tapal.Providers.Dav;

public sealed class DavHttpPersonalInformationClient : IDavPersonalInformationClient
{
    private const int MaximumSuccessResponseBytes = 32 * 1024 * 1024;
    private const int MaximumObjectCharacters = 8 * 1024 * 1024;
    private const int MaximumAggregateObjectCharacters = 24 * 1024 * 1024;
    private const int MaximumHrefCharacters = 4096;
    private static readonly TimeSpan RequestDeadline = TimeSpan.FromMinutes(2);
    private static readonly HttpMethod Report = new("REPORT");
    private static readonly XNamespace DavNamespace = "DAV:";
    private static readonly XName CalendarDataName = XNamespace.Get("urn:ietf:params:xml:ns:caldav") + "calendar-data";
    private static readonly XName AddressDataName = XNamespace.Get("urn:ietf:params:xml:ns:carddav") + "address-data";
    private readonly HttpClient httpClient;

    public DavHttpPersonalInformationClient(HttpClient httpClient)
    {
        this.httpClient = httpClient;
    }

    public async Task<IReadOnlyList<DavCalendarObject>> ListCalendarObjectsAsync(
        DavAccountSettings settings,
        string secret,
        DavSyncOptions options,
        CancellationToken cancellationToken)
    {
        if (settings.CalendarEndpoint is null)
        {
            return [];
        }

        var body = $$"""
            <?xml version="1.0" encoding="utf-8" ?>
            <c:calendar-query xmlns:d="DAV:" xmlns:c="urn:ietf:params:xml:ns:caldav">
              <d:prop><d:getetag/><c:calendar-data/></d:prop>
              <c:filter>
                <c:comp-filter name="VCALENDAR">
                  <c:comp-filter name="VEVENT">
                    <c:time-range start="{{ToDavDate(options.StartsAfter)}}" end="{{ToDavDate(options.EndsBefore)}}"/>
                  </c:comp-filter>
                </c:comp-filter>
              </c:filter>
            </c:calendar-query>
            """;
        var text = await SendAsync(settings.CalendarEndpoint, Report, settings, secret, body, "application/xml", cancellationToken);
        return (await ParseReportObjectsAsync(text, CalendarDataName, options.MaxCalendarObjects, cancellationToken))
            .Select(item => new DavCalendarObject(item.Href, item.Raw, item.ETag))
            .ToArray();
    }

    public async Task<IReadOnlyList<DavAddressBookObject>> ListAddressBookObjectsAsync(
        DavAccountSettings settings,
        string secret,
        DavSyncOptions options,
        CancellationToken cancellationToken)
    {
        if (settings.ContactsEndpoint is null)
        {
            return [];
        }

        var body = """
            <?xml version="1.0" encoding="utf-8" ?>
            <card:addressbook-query xmlns:d="DAV:" xmlns:card="urn:ietf:params:xml:ns:carddav">
              <d:prop><d:getetag/><card:address-data/></d:prop>
            </card:addressbook-query>
            """;
        var text = await SendAsync(settings.ContactsEndpoint, Report, settings, secret, body, "application/xml", cancellationToken);
        return (await ParseReportObjectsAsync(text, AddressDataName, options.MaxContacts, cancellationToken))
            .Select(item => new DavAddressBookObject(item.Href, item.Raw, item.ETag))
            .ToArray();
    }

    public Task PutCalendarEventAsync(
        DavAccountSettings settings,
        string secret,
        CalendarEvent eventToSave,
        CancellationToken cancellationToken) =>
        Task.FromException(new NotSupportedException(
            "Calendar server changes are paused until this account can safely confirm them. The event was not sent."));

    public Task DeleteCalendarEventAsync(
        DavAccountSettings settings,
        string secret,
        string eventId,
        CancellationToken cancellationToken) =>
        Task.FromException(new NotSupportedException(
            "Calendar server changes are paused until this account can safely confirm them. The deletion was not sent."));

    private async Task<string> SendAsync(
        Uri uri,
        HttpMethod method,
        DavAccountSettings settings,
        string secret,
        string? body,
        string? contentType,
        CancellationToken cancellationToken)
    {
        if (!uri.IsAbsoluteUri ||
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            !string.IsNullOrEmpty(uri.UserInfo))
        {
            throw new InvalidOperationException("DAV endpoints must use HTTPS without embedded URL credentials.");
        }

        if (string.IsNullOrWhiteSpace(secret) || secret.Any(char.IsControl))
            throw new InvalidOperationException("DAV credential contains invalid or empty control characters.");

        using var request = new HttpRequestMessage(method, uri);
        if (settings.AuthenticationKind == MailAuthenticationKind.OAuth2Bearer)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secret);
        }
        else
        {
            if (string.IsNullOrWhiteSpace(settings.AccountId) ||
                settings.AccountId.Contains(':', StringComparison.Ordinal) ||
                settings.AccountId.Any(char.IsControl))
            {
                throw new InvalidOperationException("DAV Basic principal account identity is invalid or missing.");
            }

            request.Headers.Authorization = new AuthenticationHeaderValue(
                "Basic",
                Convert.ToBase64String(Encoding.UTF8.GetBytes($"{settings.AccountId}:{secret}")));
        }

        request.Headers.Add("Depth", "1");
        if (body is not null)
        {
            request.Content = new StringContent(body, Encoding.UTF8, contentType ?? "application/xml");
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(RequestDeadline);
        try
        {
            // ResponseContentRead buffers the whole body before this method can
            // enforce a limit. Keep headers and body under one finite deadline.
            using var response = await AwaitWithLateDisposalAsync(
                httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token),
                deadline.Token);
            deadline.Token.ThrowIfCancellationRequested();

            var statusCode = (int)response.StatusCode;
            if (statusCode is >= 300 and <= 399)
                throw new InvalidOperationException("DAV redirect responses are refused to protect credentials and account authority.");

            if (response.RequestMessage?.RequestUri is { } effectiveUri &&
                (!string.Equals(effectiveUri.Scheme, uri.Scheme, StringComparison.OrdinalIgnoreCase) ||
                 !string.Equals(effectiveUri.Host, uri.Host, StringComparison.OrdinalIgnoreCase) ||
                 effectiveUri.Port != uri.Port))
            {
                throw new InvalidOperationException("DAV response origin drifted from the admitted HTTPS endpoint.");
            }

            if (!response.IsSuccessStatusCode)
                throw new InvalidOperationException(
                    $"DAV request failed with HTTP status {statusCode}. Review the account connection and retry.");

            // A successful PUT/DELETE has no required response body. REPORT
            // requires a complete multistatus body, including each resource.
            if (method == Report && statusCode != 207)
                throw new InvalidDataException("DAV REPORT did not return a complete multistatus response.");
            if (method != Report)
                return string.Empty;

            return await ReadBoundedResponseTextAsync(response, deadline.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException(deadline.IsCancellationRequested
                ? "DAV response exceeded its two-minute request deadline."
                : "DAV response transport timed out or canceled without caller cancellation.");
        }
    }

    private static async Task<string> ReadBoundedResponseTextAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        if (response.Content.Headers.ContentLength > MaximumSuccessResponseBytes)
            throw new InvalidDataException("DAV response exceeds its 32 MiB byte limit.");

        await using var stream = await AwaitWithLateDisposalAsync(
            response.Content.ReadAsStreamAsync(cancellationToken), cancellationToken);
        using var captured = new MemoryStream();
        var buffer = new byte[8192];
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var remaining = MaximumSuccessResponseBytes - (int)captured.Length;
                // Read one extra byte at the cap to distinguish exact EOF from
                // a larger response; never append the probe to the buffer.
                var requested = remaining == 0 ? 1 : Math.Min(buffer.Length, remaining);
                var read = await ReadWithLateZeroAsync(stream, buffer, requested, cancellationToken);
                if (read == 0)
                    break;
                if (remaining == 0)
                    throw new InvalidDataException("DAV response exceeds its 32 MiB byte limit.");

                captured.Write(buffer, 0, read);
            }

            // Decode only bytes admitted under the response cap.
            using var boundedContent = new ByteArrayContent(captured.GetBuffer(), 0, (int)captured.Length);
            boundedContent.Headers.ContentType = response.Content.Headers.ContentType;
            return await boundedContent.ReadAsStringAsync(cancellationToken);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(buffer);
            if (captured.TryGetBuffer(out var segment))
                CryptographicOperations.ZeroMemory(segment.AsSpan().Slice(0, (int)captured.Length));
        }
    }

    private static async Task<int> ReadWithLateZeroAsync(
        Stream stream, byte[] buffer, int requested, CancellationToken cancellationToken)
    {
        var work = stream.ReadAsync(buffer.AsMemory(0, requested), cancellationToken).AsTask();
        try
        {
            return await work.WaitAsync(cancellationToken);
        }
        catch
        {
            // If a stream ignores cancellation, it may write into the temporary
            // read buffer after the caller has left its finally block.
            _ = work.ContinueWith(static (completed, state) =>
                {
                    CryptographicOperations.ZeroMemory((byte[])state!);
                    if (completed.IsFaulted)
                        _ = completed.Exception;
                },
                buffer,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            throw;
        }
    }

    private static async Task<T> AwaitWithLateDisposalAsync<T>(Task<T> work, CancellationToken cancellationToken)
        where T : IDisposable
    {
        try
        {
            return await work.WaitAsync(cancellationToken);
        }
        catch
        {
            // A handler that ignores cancellation may complete after the wait
            // ended. Its later response/stream still needs an owner.
            _ = work.ContinueWith(static completed =>
                {
                    if (completed.Status == TaskStatus.RanToCompletion)
                    {
                        try { completed.Result.Dispose(); }
                        catch { /* The timed-out request already has no safe caller to report cleanup to. */ }
                    }
                    else if (completed.IsFaulted)
                        _ = completed.Exception;
                },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            throw;
        }
    }

    private static async Task<IReadOnlyList<(string Href, string Raw, string? ETag)>> ParseReportObjectsAsync(
        string text, XName dataName, int maximumObjects, CancellationToken cancellationToken)
    {
        if (maximumObjects < 0 || maximumObjects > 1000)
            throw new InvalidDataException("DAV REPORT object limit is unavailable.");

        XDocument document;
        try
        {
            using var reader = XmlReader.Create(new StringReader(text), new XmlReaderSettings
            {
                Async = true,
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersInDocument = MaximumSuccessResponseBytes,
                MaxCharactersFromEntities = 1024 * 1024
            });
            document = await XDocument.LoadAsync(reader, LoadOptions.None, cancellationToken);
        }
        catch (XmlException)
        {
            throw new InvalidDataException("DAV REPORT XML is malformed or exceeds its parsing limit.");
        }

        var root = document.Root;
        if (root is null || root.Name != DavNamespace + "multistatus")
            throw IncompleteReport();
        RequireChildren(root, DavNamespace + "response");

        var results = new List<(string Href, string Raw, string? ETag)>();
        var seenHrefs = new HashSet<string>(StringComparer.Ordinal);
        var remainingCharacters = MaximumAggregateObjectCharacters;
        foreach (var response in root.Elements())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (results.Count >= maximumObjects)
                throw new InvalidDataException("DAV REPORT exceeds the requested object limit.");
            RequireChildren(response, DavNamespace + "href", DavNamespace + "propstat");
            var href = ReadSingleLeaf(response, DavNamespace + "href");
            if (href.Length is 0 or > MaximumHrefCharacters ||
                href.Any(char.IsControl) || href.Any(char.IsWhiteSpace) ||
                !seenHrefs.Add(href))
                throw IncompleteReport();

            var propstat = SingleChild(response, DavNamespace + "propstat");
            RequireChildren(propstat, DavNamespace + "status", DavNamespace + "prop");
            var status = ReadSingleLeaf(propstat, DavNamespace + "status");
            var statusParts = status.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
            if (statusParts.Length < 2 ||
                !statusParts[0].StartsWith("HTTP/", StringComparison.OrdinalIgnoreCase) ||
                statusParts[1] != "200")
                throw IncompleteReport();

            var properties = SingleChild(propstat, DavNamespace + "prop");
            RequireChildren(properties, DavNamespace + "getetag", dataName);
            var data = ReadSingleLeaf(properties, dataName);
            if (data.Length is 0 or > MaximumObjectCharacters || data.Length > remainingCharacters)
                throw new InvalidDataException("DAV REPORT contains an unavailable or oversized object.");
            remainingCharacters -= data.Length;
            var etags = properties.Elements(DavNamespace + "getetag").ToArray();
            if (etags.Length > 1 || (etags.Length == 1 && string.IsNullOrWhiteSpace(ReadLeaf(etags[0]))))
                throw IncompleteReport();

            var etag = etags.Length == 1 ? ReadLeaf(etags[0]).Trim() : null;
            results.Add((href, data, etag));
        }

        return results;
    }

    private static void RequireChildren(XElement parent, params XName[] allowed)
    {
        foreach (var node in parent.Nodes())
        {
            if (node is XElement child && allowed.Contains(child.Name))
                continue;
            if (node is XText text && string.IsNullOrWhiteSpace(text.Value))
                continue;
            throw IncompleteReport();
        }
    }

    private static XElement SingleChild(XElement parent, XName name)
    {
        var matches = parent.Elements(name).ToArray();
        return matches.Length == 1 ? matches[0] : throw IncompleteReport();
    }

    private static string ReadSingleLeaf(XElement parent, XName name) =>
        ReadLeaf(SingleChild(parent, name));

    private static string ReadLeaf(XElement element)
    {
        if (element.Nodes().Any(node => node is not XText))
            throw IncompleteReport();
        return element.Value;
    }

    private static InvalidDataException IncompleteReport() =>
        new("DAV REPORT contains unavailable or incomplete resources.");

    private static string ToDavDate(DateTimeOffset value) =>
        value.UtcDateTime.ToString("yyyyMMdd'T'HHmmss'Z'", System.Globalization.CultureInfo.InvariantCulture);

}
