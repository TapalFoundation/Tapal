using System.Net.Http.Headers;
using System.Text;
using Tapal.Core.Calendar;
using Tapal.Core.Domain;

namespace Tapal.Providers.Dav;

public sealed class DavHttpPersonalInformationClient : IDavPersonalInformationClient
{
    private static readonly HttpMethod Report = new("REPORT");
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
        return ExtractBlocks(text, "BEGIN:VCALENDAR", "END:VCALENDAR")
            .Take(options.MaxCalendarObjects)
            .Select((raw, index) => new DavCalendarObject($"calendar-{index}", raw))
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
        return ExtractBlocks(text, "BEGIN:VCARD", "END:VCARD")
            .Take(options.MaxContacts)
            .Select((raw, index) => new DavAddressBookObject($"contact-{index}", raw))
            .ToArray();
    }

    public async Task PutCalendarEventAsync(
        DavAccountSettings settings,
        string secret,
        CalendarEvent eventToSave,
        CancellationToken cancellationToken)
    {
        if (settings.CalendarEndpoint is null)
        {
            throw new InvalidOperationException("CalDAV endpoint is not configured.");
        }

        var uri = new Uri(settings.CalendarEndpoint, $"{Uri.EscapeDataString(eventToSave.Id)}.ics");
        await SendAsync(uri, HttpMethod.Put, settings, secret, ToIcs(eventToSave), "text/calendar", cancellationToken);
    }

    public async Task DeleteCalendarEventAsync(
        DavAccountSettings settings,
        string secret,
        string eventId,
        CancellationToken cancellationToken)
    {
        if (settings.CalendarEndpoint is null)
        {
            throw new InvalidOperationException("CalDAV endpoint is not configured.");
        }

        var uri = new Uri(settings.CalendarEndpoint, $"{Uri.EscapeDataString(eventId)}.ics");
        await SendAsync(uri, HttpMethod.Delete, settings, secret, null, null, cancellationToken);
    }

    private async Task<string> SendAsync(
        Uri uri,
        HttpMethod method,
        DavAccountSettings settings,
        string secret,
        string? body,
        string? contentType,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, uri);
        if (settings.AuthenticationKind == MailAuthenticationKind.OAuth2Bearer)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secret);
        }
        else
        {
            request.Headers.Authorization = new AuthenticationHeaderValue(
                "Basic",
                Convert.ToBase64String(Encoding.UTF8.GetBytes($"{settings.AccountId}:{secret}")));
        }

        request.Headers.Add("Depth", "1");
        if (body is not null)
        {
            request.Content = new StringContent(body, Encoding.UTF8, contentType ?? "application/xml");
        }

        using var response = await httpClient.SendAsync(request, cancellationToken);
        var text = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"DAV request failed with {(int)response.StatusCode} {response.ReasonPhrase}: {text}");
        }

        return text;
    }

    private static IEnumerable<string> ExtractBlocks(string text, string startToken, string endToken)
    {
        var index = 0;
        while (index < text.Length)
        {
            var start = text.IndexOf(startToken, index, StringComparison.OrdinalIgnoreCase);
            if (start < 0)
            {
                yield break;
            }

            var end = text.IndexOf(endToken, start, StringComparison.OrdinalIgnoreCase);
            if (end < 0)
            {
                yield break;
            }

            end += endToken.Length;
            yield return text[start..end];
            index = end;
        }
    }

    private static string ToDavDate(DateTimeOffset value) =>
        value.UtcDateTime.ToString("yyyyMMdd'T'HHmmss'Z'", System.Globalization.CultureInfo.InvariantCulture);

    private static string ToIcs(CalendarEvent calendarEvent)
        => new IcsCalendarService().GeneratePublish(calendarEvent);
}
