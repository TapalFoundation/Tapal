using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Tapal.Core.Calendar;
using Tapal.Core.Domain;

namespace Tapal.Providers.Gmail;

public sealed partial class GmailHttpApiClient : IGmailApiClient, IGmailOperationReconciliationClient, IGmailOperationStateClient, IGmailPersonalInformationStateClient, IGmailContactPhotoClient
{
    private const string ContactPersonFields = "names,emailAddresses,organizations,biographies,metadata";
    private const string ContactUpdatePersonFields = "names,emailAddresses,organizations,biographies";

    private readonly HttpClient httpClient;
    private readonly Uri baseUri;
    private readonly Uri calendarBaseUri;
    private readonly Uri peopleBaseUri;

    public GmailHttpApiClient(
        HttpClient httpClient,
        Uri? baseUri = null,
        Uri? calendarBaseUri = null,
        Uri? peopleBaseUri = null)
    {
        this.httpClient = httpClient;
        this.baseUri = baseUri ?? new Uri("https://gmail.googleapis.com/gmail/v1/");
        this.calendarBaseUri = calendarBaseUri ?? new Uri("https://www.googleapis.com/calendar/v3/");
        this.peopleBaseUri = peopleBaseUri ?? new Uri("https://people.googleapis.com/v1/");
    }

    public async Task<IReadOnlyList<GmailLabel>> ListLabelsAsync(
        GmailAccountSettings settings,
        string accessToken,
        CancellationToken cancellationToken)
    {
        var response = await SendJsonAsync<GmailLabelsResponse>(
            Request(HttpMethod.Get, "users/me/labels", accessToken),
            cancellationToken);

        return (response.Labels ?? [])
            .Select(label => new GmailLabel(
                label.Id ?? label.Name ?? "label",
                label.Name ?? label.Id ?? "Label",
                label.Type ?? "user",
                label.Color?.BackgroundColor))
            .ToArray();
    }

    public async Task<IReadOnlyList<GmailMessageSummary>> ListMessageSummariesAsync(
        GmailAccountSettings settings,
        string accessToken,
        string labelId,
        int limit,
        string? searchQuery,
        CancellationToken cancellationToken)
    {
        var query = $"labelIds={Uri.EscapeDataString(labelId)}&maxResults={Math.Max(1, limit).ToString(CultureInfo.InvariantCulture)}";
        if (!string.IsNullOrWhiteSpace(searchQuery))
        {
            query += $"&q={Uri.EscapeDataString(searchQuery)}";
        }

        var list = await SendJsonAsync<GmailMessageListResponse>(
            Request(HttpMethod.Get, $"users/me/messages?{query}", accessToken),
            cancellationToken);
        var summaries = new List<GmailMessageSummary>();
        foreach (var reference in list.Messages ?? [])
        {
            if (string.IsNullOrWhiteSpace(reference.Id))
            {
                continue;
            }

            var message = await ReadMessageDtoAsync(reference.Id, "metadata", accessToken, cancellationToken);
            summaries.Add(ToSummary(message));
        }

        return summaries;
    }

    public async Task<GmailMessage?> GetMessageAsync(
        GmailAccountSettings settings,
        string accessToken,
        string messageId,
        CancellationToken cancellationToken)
    {
        var message = await ReadMessageDtoAsync(messageId, "full", accessToken, cancellationToken);
        var raw = await ReadRawMimeAsync(messageId, accessToken, cancellationToken);
        var parts = FlattenParts(message.Payload).ToArray();
        var attachments = new List<GmailAttachment>();

        foreach (var part in parts.Where(part => !string.IsNullOrWhiteSpace(part.FileName)))
        {
            var content = await ReadAttachmentBytesAsync(message.Id ?? messageId, part, accessToken, cancellationToken);
            attachments.Add(new GmailAttachment(
                part.Body?.AttachmentId ?? part.PartId ?? part.FileName ?? $"attachment-{attachments.Count + 1}",
                part.FileName ?? "attachment",
                part.MimeType ?? "application/octet-stream",
                content));
        }

        return new GmailMessage(
            Summary: ToSummary(message),
            PlainTextBody: ExtractBody(parts, "text/plain"),
            HtmlBody: ExtractBody(parts, "text/html"),
            RawMime: raw,
            Parts: parts.Select((part, index) => new MimePart(
                part.MimeType ?? "application/octet-stream",
                part.FileName,
                part.Body?.Size ?? 0,
                $"gmail/{messageId}/part/{index}")).ToArray(),
            Attachments: attachments);
    }

    public async Task<GmailMessageState> GetMessageStateAsync(
        GmailAccountSettings settings,
        string accessToken,
        string messageId,
        CancellationToken cancellationToken)
    {
        using var response = await httpClient.SendAsync(
            Request(
                HttpMethod.Get,
                $"users/me/messages/{Uri.EscapeDataString(messageId)}?format=metadata&fields=id,labelIds",
                accessToken),
            cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return new GmailMessageState(Exists: false, LabelIds: []);
        }

        await EnsureSuccessAsync(response, cancellationToken);
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        var message = await JsonSerializer.DeserializeAsync(
                stream,
                JsonTypeInfo<GmailMessageDto>(),
                cancellationToken)
            ?? throw new InvalidOperationException("Gmail returned an empty message-state response.");
        return new GmailMessageState(
            Exists: !string.IsNullOrWhiteSpace(message.Id),
            LabelIds: message.LabelIds ?? []);
    }

    public async Task<GmailSendResult> SendAsync(
        GmailAccountSettings settings,
        string accessToken,
        GmailDraftRequest request,
        CancellationToken cancellationToken)
    {
        var response = await SendJsonAsync<GmailSendResponse>(
            Request(
                HttpMethod.Post,
                "users/me/messages/send",
                accessToken,
                new GmailRawMessageRequest(ToRawMime(request))),
            cancellationToken);

        return new GmailSendResult(
            Sent: true,
            ProviderMessageId: response.Id ?? string.Empty,
            CompletedAt: DateTimeOffset.UtcNow);
    }

    public async Task<bool> ContainsOperationIdentityAsync(
        GmailAccountSettings settings,
        string accessToken,
        string operationIdentity,
        MessageOperationKind kind,
        CancellationToken cancellationToken)
    {
        var messageId = $"<{ProviderOperationIdentity.ToMessageId(operationIdentity)}>";
        var query = $"rfc822msgid:{messageId}";
        var response = await SendJsonAsync<GmailMessageListResponse>(
            Request(
                HttpMethod.Get,
                $"users/me/messages?maxResults=2&q={Uri.EscapeDataString(query)}",
                accessToken),
            cancellationToken);
        return response.Messages?.Count > 0;
    }

    public async Task<ProviderOperationFallbackMatchResult> FindFallbackMatchesAsync(
        GmailAccountSettings settings,
        string accessToken,
        ProviderOperationFallbackCriteria criteria,
        MessageOperationKind kind,
        CancellationToken cancellationToken)
    {
        const int candidateLimit = 20;
        var location = kind == MessageOperationKind.SaveDraft ? "drafts" : "sent";
        var query = $"in:{location} from:{criteria.SearchFrom} " +
                    $"after:{criteria.WindowStart.ToUnixTimeSeconds()} before:{criteria.WindowEnd.ToUnixTimeSeconds()}";
        var response = await SendJsonAsync<GmailMessageListResponse>(
            Request(
                HttpMethod.Get,
                $"users/me/messages?maxResults={candidateLimit + 1}&q={Uri.EscapeDataString(query)}",
                accessToken),
            cancellationToken);
        var references = response.Messages ?? [];
        if (!string.IsNullOrWhiteSpace(response.NextPageToken) || references.Count > candidateLimit)
        {
            return new ProviderOperationFallbackMatchResult(0, SearchComplete: false);
        }

        var exactMatches = 0;
        foreach (var reference in references)
        {
            if (string.IsNullOrWhiteSpace(reference.Id))
            {
                continue;
            }

            var message = await GetMessageAsync(settings, accessToken, reference.Id, cancellationToken);
            if (message is not null &&
                ProviderOperationFallbackFingerprint.Matches(
                    criteria,
                    message.RawMime,
                    message.Summary.Date))
            {
                exactMatches++;
                if (exactMatches > 1)
                {
                    break;
                }
            }
        }

        return new ProviderOperationFallbackMatchResult(exactMatches, SearchComplete: true);
    }

    public async Task<string> CreateDraftAsync(
        GmailAccountSettings settings,
        string accessToken,
        GmailDraftRequest request,
        CancellationToken cancellationToken)
    {
        var response = await SendJsonAsync<GmailDraftResponse>(
            Request(
                HttpMethod.Post,
                "users/me/drafts",
                accessToken,
                new GmailDraftCreateRequest(new GmailRawMessageRequest(ToRawMime(request)))),
            cancellationToken);

        return response.Id ?? string.Empty;
    }

    public async Task ModifyLabelsAsync(
        GmailAccountSettings settings,
        string accessToken,
        GmailLabelMutation mutation,
        CancellationToken cancellationToken)
    {
        await SendNoContentAsync(
            Request(
                HttpMethod.Post,
                $"users/me/messages/{Uri.EscapeDataString(mutation.MessageId)}/modify",
                accessToken,
                new GmailModifyRequest(mutation.AddLabelIds, mutation.RemoveLabelIds)),
            cancellationToken,
            messageRequired: true);
    }

    public async Task TrashAsync(
        GmailAccountSettings settings,
        string accessToken,
        string messageId,
        CancellationToken cancellationToken)
    {
        await SendNoContentAsync(
            Request(
                HttpMethod.Post,
                $"users/me/messages/{Uri.EscapeDataString(messageId)}/trash",
                accessToken),
            cancellationToken,
            messageRequired: true);
    }

    public async Task DeleteAsync(
        GmailAccountSettings settings,
        string accessToken,
        string messageId,
        CancellationToken cancellationToken)
    {
        await SendNoContentAsync(
            Request(
                HttpMethod.Delete,
                $"users/me/messages/{Uri.EscapeDataString(messageId)}",
                accessToken),
            cancellationToken,
            messageRequired: true);
    }

    public async Task<IReadOnlyList<CalendarEvent>> ListCalendarEventsAsync(
        GmailAccountSettings settings,
        string accessToken,
        GmailPimSyncOptions options,
        CancellationToken cancellationToken) =>
        (await ListCalendarEventSyncResultAsync(settings, accessToken, options, cancellationToken)).Items;

    public async Task<GmailPimReadResult<CalendarEvent>> ListCalendarEventSyncResultAsync(
        GmailAccountSettings settings,
        string accessToken,
        GmailPimSyncOptions options,
        CancellationToken cancellationToken)
    {
        var limit = Math.Max(1, options.MaxEvents);
        var events = new List<CalendarEvent>(Math.Min(limit, 256));
        var deletedProviderIds = new List<string>();
        string? pageToken = null;
        string? nextSyncToken = null;
        var usesSyncToken = !string.IsNullOrWhiteSpace(options.CalendarSyncToken);

        do
        {
            var remaining = limit - events.Count;
            var queryParts = new List<string>
            {
                $"maxResults={Math.Min(remaining, 2500).ToString(CultureInfo.InvariantCulture)}",
                "singleEvents=false"
            };
            if (usesSyncToken)
            {
                queryParts.Add($"syncToken={Uri.EscapeDataString(options.CalendarSyncToken!)}");
            }
            else
            {
                queryParts.Add($"timeMin={Uri.EscapeDataString(ToProviderInstant(options.StartsAfter))}");
                queryParts.Add($"timeMax={Uri.EscapeDataString(ToProviderInstant(options.EndsBefore))}");
                queryParts.Add("showDeleted=false");
            }

            if (!string.IsNullOrWhiteSpace(pageToken))
            {
                queryParts.Add($"pageToken={Uri.EscapeDataString(pageToken)}");
            }

            var response = await SendJsonAsync<GmailCalendarEventsResponse>(
                CalendarRequest(HttpMethod.Get, $"calendars/primary/events?{string.Join('&', queryParts)}", accessToken),
                cancellationToken);
            deletedProviderIds.AddRange((response.Items ?? [])
                .Where(item => string.Equals(item.Status, "cancelled", StringComparison.OrdinalIgnoreCase))
                .Select(item => item.Id)
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Select(id => id!));
            events.AddRange((response.Items ?? [])
                .Where(item => !string.IsNullOrWhiteSpace(item.Id))
                .Where(item => !string.Equals(item.Status, "cancelled", StringComparison.OrdinalIgnoreCase))
                .Select(ToCalendarEvent)
                .Take(remaining));
            pageToken = response.NextPageToken;
            nextSyncToken = response.NextSyncToken;
        }
        while (events.Count < limit && !string.IsNullOrWhiteSpace(pageToken));

        var isComplete = string.IsNullOrWhiteSpace(pageToken);
        return new GmailPimReadResult<CalendarEvent>(
            events,
            isComplete ? nextSyncToken : null,
            isComplete && !string.IsNullOrWhiteSpace(nextSyncToken) ? "google-calendar-nextSyncToken" : null,
            isComplete,
            deletedProviderIds.Distinct(StringComparer.Ordinal).ToArray());
    }

    public async Task<IReadOnlyList<Contact>> ListContactsAsync(
        GmailAccountSettings settings,
        string accessToken,
        GmailPimSyncOptions options,
        CancellationToken cancellationToken) =>
        (await ListContactSyncResultAsync(settings, accessToken, options, cancellationToken)).Items;

    public async Task<GmailPimReadResult<Contact>> ListContactSyncResultAsync(
        GmailAccountSettings settings,
        string accessToken,
        GmailPimSyncOptions options,
        CancellationToken cancellationToken)
    {
        var limit = Math.Max(1, options.MaxContacts);
        var contacts = new List<Contact>(Math.Min(limit, 256));
        var deletedProviderIds = new List<string>();
        string? pageToken = null;
        string? nextSyncToken = null;
        var usesSyncToken = !string.IsNullOrWhiteSpace(options.ContactsSyncToken);

        do
        {
            var remaining = limit - contacts.Count;
            var queryParts = new List<string>
            {
                $"pageSize={Math.Min(remaining, 1000).ToString(CultureInfo.InvariantCulture)}",
                "requestSyncToken=true",
                "personFields=names,emailAddresses,organizations,biographies,metadata,photos"
            };
            if (usesSyncToken)
            {
                queryParts.Add($"syncToken={Uri.EscapeDataString(options.ContactsSyncToken!)}");
            }

            if (!string.IsNullOrWhiteSpace(pageToken))
            {
                queryParts.Add($"pageToken={Uri.EscapeDataString(pageToken)}");
            }

            var response = await SendJsonAsync<GooglePeopleConnectionsResponse>(
                PeopleRequest(HttpMethod.Get, $"people/me/connections?{string.Join('&', queryParts)}", accessToken),
                cancellationToken);
            deletedProviderIds.AddRange((response.Connections ?? [])
                .Where(person => person.Metadata?.Deleted == true)
                .Select(person => person.ResourceName)
                .Where(resourceName => !string.IsNullOrWhiteSpace(resourceName))
                .Select(resourceName => resourceName!));
            contacts.AddRange((response.Connections ?? [])
                .Where(person => person.Metadata?.Deleted != true)
                .Select(ToContact)
                .Where(contact => contact.EmailAddresses.Count > 0 || !string.IsNullOrWhiteSpace(contact.DisplayName))
                .Take(remaining));
            pageToken = response.NextPageToken;
            nextSyncToken = response.NextSyncToken;
        }
        while (contacts.Count < limit && !string.IsNullOrWhiteSpace(pageToken));

        var isComplete = string.IsNullOrWhiteSpace(pageToken);
        return new GmailPimReadResult<Contact>(
            contacts,
            isComplete ? nextSyncToken : null,
            isComplete && !string.IsNullOrWhiteSpace(nextSyncToken) ? "google-people-nextSyncToken" : null,
            isComplete,
            deletedProviderIds.Distinct(StringComparer.Ordinal).ToArray());
    }

    public async Task<string?> UpsertCalendarEventAsync(
        GmailAccountSettings settings,
        string accessToken,
        CalendarEvent calendarEvent,
        CancellationToken cancellationToken)
    {
        var response = await SendJsonAsync<GmailCalendarEventResponse>(
            CalendarRequest(
                HttpMethod.Post,
                "calendars/primary/events?sendUpdates=none",
                accessToken,
                ToCalendarEventRequest(calendarEvent)),
            cancellationToken);
        return response.Id;
    }

    public async Task DeleteCalendarEventAsync(
        GmailAccountSettings settings,
        string accessToken,
        string eventId,
        CancellationToken cancellationToken)
    {
        await SendNoContentAsync(
            CalendarRequest(
                HttpMethod.Delete,
                $"calendars/primary/events/{Uri.EscapeDataString(eventId)}?sendUpdates=none",
                accessToken),
            cancellationToken);
    }

    public async Task<string?> UpsertContactAsync(
        GmailAccountSettings settings,
        string accessToken,
        Contact contact,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(contact.ExternalUid))
        {
            var created = await SendJsonAsync<GooglePersonDto>(
                PeopleRequest(
                    HttpMethod.Post,
                    $"./people:createContact?personFields={ContactPersonFields}",
                    accessToken,
                    ToGooglePersonRequest(contact, null)),
                cancellationToken);
            return created.ResourceName;
        }

        var resourceName = contact.ExternalUid!;
        var latest = await SendJsonAsync<GooglePersonDto>(
            PeopleRequest(
                HttpMethod.Get,
                $"{resourceName}?personFields={ContactPersonFields}",
                accessToken),
            cancellationToken);
        var updated = await SendJsonAsync<GooglePersonDto>(
            PeopleRequest(
                HttpMethod.Patch,
                $"{resourceName}:updateContact?updatePersonFields={ContactUpdatePersonFields}&personFields={ContactPersonFields}",
                accessToken,
                ToGooglePersonRequest(contact, latest.Metadata)),
            cancellationToken);
        return updated.ResourceName;
    }

    public async Task DeleteContactAsync(
        GmailAccountSettings settings,
        string accessToken,
        string contactId,
        CancellationToken cancellationToken)
    {
        await SendNoContentAsync(
            PeopleRequest(
                HttpMethod.Delete,
                $"{contactId}:deleteContact",
                accessToken),
            cancellationToken);
    }

    public async Task<ContactPhotoDownload> DownloadContactPhotoAsync(
        GmailAccountSettings settings,
        string accessToken,
        Contact contact,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(contact.PhotoUri) ||
            !Uri.TryCreate(contact.PhotoUri, UriKind.Absolute, out var photoUri) ||
            photoUri.Scheme is not ("https" or "http"))
        {
            throw new InvalidOperationException("No Gmail contact photo URL is available for this card.");
        }

        using var response = await httpClient.SendAsync(
            AbsoluteRequest(HttpMethod.Get, photoUri, accessToken),
            cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken);
        return new ContactPhotoDownload(
            bytes,
            response.Content.Headers.ContentType?.MediaType ?? "image/jpeg");
    }

    private async Task<GmailMessageDto> ReadMessageDtoAsync(
        string messageId,
        string format,
        string accessToken,
        CancellationToken cancellationToken) =>
        await SendJsonAsync<GmailMessageDto>(
            Request(
                HttpMethod.Get,
                $"users/me/messages/{Uri.EscapeDataString(messageId)}?format={Uri.EscapeDataString(format)}",
                accessToken),
            cancellationToken);

    private async Task<byte[]> ReadRawMimeAsync(
        string messageId,
        string accessToken,
        CancellationToken cancellationToken)
    {
        var raw = await SendJsonAsync<GmailRawMessageResponse>(
            Request(
                HttpMethod.Get,
                $"users/me/messages/{Uri.EscapeDataString(messageId)}?format=raw",
                accessToken),
            cancellationToken);
        return DecodeBase64Url(raw.Raw);
    }

    private async Task<byte[]> ReadAttachmentBytesAsync(
        string messageId,
        GmailPartDto part,
        string accessToken,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(part.Body?.Data))
        {
            return DecodeBase64Url(part.Body.Data);
        }

        if (string.IsNullOrWhiteSpace(part.Body?.AttachmentId))
        {
            return [];
        }

        var response = await SendJsonAsync<GmailAttachmentResponse>(
            Request(
                HttpMethod.Get,
                $"users/me/messages/{Uri.EscapeDataString(messageId)}/attachments/{Uri.EscapeDataString(part.Body.AttachmentId)}",
                accessToken),
            cancellationToken);
        return DecodeBase64Url(response.Data);
    }

    private HttpRequestMessage Request(
        HttpMethod method,
        string relativePath,
        string accessToken,
        object? body = null)
        => Request(baseUri, method, relativePath, accessToken, body);

    private HttpRequestMessage CalendarRequest(
        HttpMethod method,
        string relativePath,
        string accessToken,
        object? body = null)
        => Request(calendarBaseUri, method, relativePath, accessToken, body);

    private HttpRequestMessage PeopleRequest(
        HttpMethod method,
        string relativePath,
        string accessToken,
        object? body = null)
        => Request(peopleBaseUri, method, relativePath, accessToken, body);

    private static HttpRequestMessage Request(
        Uri requestBaseUri,
        HttpMethod method,
        string relativePath,
        string accessToken,
        object? body = null)
    {
        var request = new HttpRequestMessage(method, new Uri(requestBaseUri, relativePath));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        if (body is not null)
        {
            request.Content = new StringContent(
                JsonSerializer.Serialize(body, JsonTypeInfo(body.GetType())),
                Encoding.UTF8,
                "application/json");
        }

        return request;
    }

    private static HttpRequestMessage AbsoluteRequest(
        HttpMethod method,
        Uri uri,
        string accessToken)
    {
        var request = new HttpRequestMessage(method, uri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        return request;
    }

    private static GmailCalendarEventRequest ToCalendarEventRequest(CalendarEvent calendarEvent)
    {
        var recurrence = string.IsNullOrWhiteSpace(calendarEvent.RecurrenceRule)
            ? []
            : new[] { $"RRULE:{calendarEvent.RecurrenceRule.Trim()}" };
        var reminderOverrides = CalendarReminderOffsets(calendarEvent)
            .Take(5)
            .Select(minutes => new GmailCalendarReminderOverride("popup", Math.Max(0, minutes)))
            .ToArray();
        return new GmailCalendarEventRequest(
            Summary: calendarEvent.Summary,
            Location: calendarEvent.Location,
            Description: null,
            Start: ToGmailCalendarDateTime(calendarEvent.StartsAt, calendarEvent.TimeZoneId),
            End: ToGmailCalendarDateTime(calendarEvent.EndsAt, calendarEvent.TimeZoneId),
            Attendees: calendarEvent.AttendeeEmails
                .Where(email => !string.IsNullOrWhiteSpace(email))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(email => new GmailCalendarAttendee(email.Trim()))
                .ToArray(),
            Recurrence: recurrence,
            Reminders: reminderOverrides.Length == 0
                ? null
                : new GmailCalendarReminders(false, reminderOverrides),
            Transparency: string.Equals(calendarEvent.AvailabilityStatus, "Free", StringComparison.OrdinalIgnoreCase)
                ? "transparent"
                : "opaque",
            Visibility: "default");
    }

    private static CalendarEvent ToCalendarEvent(GmailCalendarEventDto item)
    {
        var startTimeZone = item.Start?.TimeZone;
        var endTimeZone = item.End?.TimeZone ?? startTimeZone;
        var startsAt = ParseProviderDateTime(item.Start?.DateTime, item.Start?.Date, startTimeZone);
        var endsAt = ParseProviderDateTime(item.End?.DateTime, item.End?.Date, endTimeZone ?? startTimeZone);
        var reminderOffsets = item.Reminders?.Overrides?
            .Select(reminder => reminder.Minutes)
            .Where(minutes => minutes >= 0)
            .Distinct()
            .Order()
            .ToArray() ?? [];
        return new CalendarEvent(
            Id: item.Id ?? Guid.NewGuid().ToString("N"),
            ExternalUid: item.Id,
            Summary: string.IsNullOrWhiteSpace(item.Summary) ? "(No title)" : item.Summary!,
            StartsAt: startsAt,
            EndsAt: endsAt == default ? startsAt : endsAt,
            Location: item.Location,
            OrganizerEmail: item.Organizer?.Email,
            AttendeeEmails: (item.Attendees ?? [])
                .Select(attendee => attendee.Email)
                .Where(email => !string.IsNullOrWhiteSpace(email))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray()!,
            RecurrenceRule: NormalizeProviderRecurrence(item.Recurrence),
            ReminderMinutesBefore: reminderOffsets.Length == 0 ? null : reminderOffsets[0],
            TimeZoneId: string.IsNullOrWhiteSpace(startTimeZone)
                ? endTimeZone
                : CalendarTimeZoneIds.Normalize(startTimeZone),
            AvailabilityStatus: string.Equals(item.Transparency, "transparent", StringComparison.OrdinalIgnoreCase)
                ? "Free"
                : "Busy",
            ReminderOffsetsMinutesBefore: reminderOffsets);
    }

    private static Contact ToContact(GooglePersonDto person)
    {
        var emails = (person.EmailAddresses ?? [])
            .Select(email => email.Value?.Trim())
            .Where(email => !string.IsNullOrWhiteSpace(email))
            .Select(email => email!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var displayName = person.Names?
            .Select(name => name.DisplayName)
            .FirstOrDefault(name => !string.IsNullOrWhiteSpace(name))
            ?? emails.FirstOrDefault()
            ?? "(No name)";
        return new Contact(
            Id: string.IsNullOrWhiteSpace(person.ResourceName)
                ? emails.FirstOrDefault() ?? Guid.NewGuid().ToString("N")
                : person.ResourceName!,
            DisplayName: displayName,
            EmailAddresses: emails,
            Organization: person.Organizations?
                .Select(organization => organization.Name)
                .FirstOrDefault(name => !string.IsNullOrWhiteSpace(name)),
            Notes: person.Biographies?
                .Select(biography => biography.Value)
                .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)),
            ExternalUid: string.IsNullOrWhiteSpace(person.ResourceName) ? null : person.ResourceName,
            PhotoUri: person.Photos?
                .Select(photo => photo.Url?.Trim())
                .FirstOrDefault(url => !string.IsNullOrWhiteSpace(url)));
    }

    private static GooglePersonRequestDto ToGooglePersonRequest(
        Contact contact,
        GooglePersonMetadataDto? metadata)
    {
        var emails = contact.EmailAddresses
            .Select(email => email.Trim())
            .Where(email => !string.IsNullOrWhiteSpace(email))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(email => new GoogleEmailDto(email))
            .ToArray();
        GoogleOrganizationDto[] organizations = string.IsNullOrWhiteSpace(contact.Organization)
            ? []
            : [new GoogleOrganizationDto(contact.Organization.Trim())];
        GoogleBiographyDto[] biographies = string.IsNullOrWhiteSpace(contact.Notes)
            ? []
            : [new GoogleBiographyDto(contact.Notes.Trim())];

        return new GooglePersonRequestDto(
            string.IsNullOrWhiteSpace(contact.ExternalUid) ? null : contact.ExternalUid,
            metadata?.Sources is null ? null : new GooglePersonRequestMetadataDto(metadata.Sources),
            [new GoogleNameRequestDto(string.IsNullOrWhiteSpace(contact.DisplayName) ? emails.FirstOrDefault()?.Value ?? string.Empty : contact.DisplayName.Trim())],
            emails,
            organizations,
            biographies);
    }

    private static GmailCalendarDateTime ToGmailCalendarDateTime(DateTimeOffset value, string? timeZoneId)
    {
        if (!string.IsNullOrWhiteSpace(timeZoneId) &&
            CalendarTimeZoneIds.TryFind(timeZoneId, out var timeZone, out var normalizedTimeZoneId))
        {
            var localTime = TimeZoneInfo.ConvertTime(value, timeZone).DateTime;
            return new GmailCalendarDateTime($"{localTime:yyyy-MM-dd'T'HH:mm:ss}", normalizedTimeZoneId);
        }

        return new GmailCalendarDateTime(value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture), null);
    }

    private static DateTimeOffset ParseProviderDateTime(string? dateTime, string? date, string? timeZoneId)
    {
        var value = string.IsNullOrWhiteSpace(dateTime) ? date : dateTime;
        if (string.IsNullOrWhiteSpace(value))
        {
            return default;
        }

        if (!string.IsNullOrWhiteSpace(timeZoneId) &&
            !value.EndsWith('Z') &&
            !value.Contains('+', StringComparison.Ordinal) &&
            !value[10..].Contains('-', StringComparison.Ordinal) &&
            DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var localTime) &&
            CalendarTimeZoneIds.TryFind(timeZoneId, out var timeZone))
        {
            var unspecified = DateTime.SpecifyKind(localTime, DateTimeKind.Unspecified);
            return new DateTimeOffset(unspecified, timeZone.GetUtcOffset(unspecified)).ToUniversalTime();
        }

        return DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)
            ? parsed.ToUniversalTime()
            : default;
    }

    private static string? NormalizeProviderRecurrence(IReadOnlyList<string>? recurrence) =>
        recurrence?
            .FirstOrDefault(value => value.StartsWith("RRULE:", StringComparison.OrdinalIgnoreCase))
            ?.Replace("RRULE:", string.Empty, StringComparison.OrdinalIgnoreCase)
            .Trim();

    private static string ToProviderInstant(DateTimeOffset value) =>
        value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    private static IReadOnlyList<int> CalendarReminderOffsets(CalendarEvent calendarEvent)
    {
        var offsets = calendarEvent.ReminderOffsetsMinutesBefore ?? [];
        var values = offsets.Count > 0
            ? offsets
            : calendarEvent.ReminderMinutesBefore is null
                ? []
                : [calendarEvent.ReminderMinutesBefore.Value];
        return values
            .Where(value => value >= 0 && value <= 40320)
            .Distinct()
            .Order()
            .ToArray();
    }

    private async Task<T> SendJsonAsync<T>(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        using var response = await httpClient.SendAsync(request, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        var result = await JsonSerializer.DeserializeAsync(stream, JsonTypeInfo<T>(), cancellationToken);
        return result ?? throw new InvalidOperationException("Gmail API returned an empty JSON response.");
    }

    private static JsonTypeInfo JsonTypeInfo(Type type) =>
        GmailHttpJsonSerializerContext.Default.GetTypeInfo(type) ??
        throw new InvalidOperationException($"No generated Gmail JSON contract exists for '{type.Name}'.");

    private static JsonTypeInfo<T> JsonTypeInfo<T>() =>
        GmailHttpJsonSerializerContext.Default.GetTypeInfo(typeof(T)) as JsonTypeInfo<T> ??
        throw new InvalidOperationException($"No generated Gmail JSON contract exists for '{typeof(T).Name}'.");

    private async Task SendNoContentAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken,
        bool messageRequired = false)
    {
        using var response = await httpClient.SendAsync(request, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken, messageRequired);
    }

    private static async Task EnsureSuccessAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken,
        bool messageRequired = false)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            throw new ProviderAuthenticationRejectedException("gmail", "Gmail");
        }

        if (messageRequired && response.StatusCode == HttpStatusCode.NotFound)
        {
            throw new ProviderMessageNotFoundException("gmail", "Gmail");
        }

        if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)
        {
            throw new GmailRateLimitException(response.Headers.RetryAfter?.Delta, TrimBody(body));
        }

        throw new InvalidOperationException($"Gmail API returned {(int)response.StatusCode} {response.ReasonPhrase}: {TrimBody(body)}");
    }

    private static GmailMessageSummary ToSummary(GmailMessageDto message)
    {
        var headers = HeaderMap(message.Payload);
        return new GmailMessageSummary(
            Id: message.Id ?? string.Empty,
            ThreadId: message.ThreadId ?? message.Id ?? string.Empty,
            LabelIds: message.LabelIds ?? [],
            From: Header(headers, "From"),
            To: SplitAddresses(Header(headers, "To")),
            Cc: SplitAddresses(Header(headers, "Cc")),
            Subject: Header(headers, "Subject"),
            Snippet: message.Snippet ?? string.Empty,
            Date: ParseGmailDate(message.InternalDate, Header(headers, "Date")),
            IsUnread: message.LabelIds?.Contains("UNREAD", StringComparer.Ordinal) ?? false,
            IsStarred: message.LabelIds?.Contains("STARRED", StringComparer.Ordinal) ?? false,
            HasAttachments: FlattenParts(message.Payload).Any(part => !string.IsNullOrWhiteSpace(part.FileName)));
    }

    private static IReadOnlyDictionary<string, string> HeaderMap(GmailPartDto? payload) =>
        (payload?.Headers ?? [])
            .Where(header => !string.IsNullOrWhiteSpace(header.Name))
            .GroupBy(header => header.Name!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First().Value ?? string.Empty, StringComparer.OrdinalIgnoreCase)
        ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    private static string Header(IReadOnlyDictionary<string, string> headers, string name) =>
        headers.TryGetValue(name, out var value) ? value : string.Empty;

    private static IReadOnlyList<string> SplitAddresses(string value) =>
        value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static DateTimeOffset ParseGmailDate(string? internalDate, string dateHeader)
    {
        if (long.TryParse(internalDate, NumberStyles.Integer, CultureInfo.InvariantCulture, out var milliseconds))
        {
            return DateTimeOffset.FromUnixTimeMilliseconds(milliseconds);
        }

        return DateTimeOffset.TryParse(dateHeader, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)
            ? parsed
            : DateTimeOffset.UtcNow;
    }

    private static IEnumerable<GmailPartDto> FlattenParts(GmailPartDto? part)
    {
        if (part is null)
        {
            yield break;
        }

        yield return part;
        foreach (var child in (part.Parts ?? []).SelectMany(FlattenParts))
        {
            yield return child;
        }
    }

    private static string ExtractBody(IEnumerable<GmailPartDto> parts, string mimeType)
    {
        var body = parts.FirstOrDefault(part =>
            string.Equals(part.MimeType, mimeType, StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(part.Body?.Data));
        return body is null ? string.Empty : Encoding.UTF8.GetString(DecodeBase64Url(body.Body!.Data));
    }

    private static string ToRawMime(GmailDraftRequest request)
    {
        var boundary = $"tapal-{Guid.NewGuid():N}";
        var builder = new StringBuilder();
        builder.AppendLine($"From: {request.From}");
        builder.AppendLine($"To: {string.Join(", ", request.To)}");
        if (request.Cc.Count > 0)
        {
            builder.AppendLine($"Cc: {string.Join(", ", request.Cc)}");
        }

        if (request.Bcc.Count > 0)
        {
            builder.AppendLine($"Bcc: {string.Join(", ", request.Bcc)}");
        }

        builder.AppendLine($"Subject: {request.Subject}");
        if (!string.IsNullOrWhiteSpace(request.ClientOperationId))
        {
            builder.AppendLine($"Message-ID: <{ProviderOperationIdentity.ToMessageId(request.ClientOperationId)}>");
            builder.AppendLine($"{ProviderOperationIdentity.HeaderName}: {request.ClientOperationId}");
        }

        builder.AppendLine("MIME-Version: 1.0");

        if (request.Attachments.Count == 0)
        {
            builder.AppendLine($"Content-Type: {(string.IsNullOrWhiteSpace(request.HtmlBody) ? "text/plain" : "text/html")}; charset=utf-8");
            builder.AppendLine("Content-Transfer-Encoding: 8bit");
            builder.AppendLine();
            builder.AppendLine(string.IsNullOrWhiteSpace(request.HtmlBody) ? request.PlainTextBody : request.HtmlBody);
            return Base64Url(Encoding.UTF8.GetBytes(builder.ToString()));
        }

        builder.AppendLine($"Content-Type: multipart/mixed; boundary=\"{boundary}\"");
        builder.AppendLine();
        builder.AppendLine($"--{boundary}");
        builder.AppendLine($"Content-Type: {(string.IsNullOrWhiteSpace(request.HtmlBody) ? "text/plain" : "text/html")}; charset=utf-8");
        builder.AppendLine("Content-Transfer-Encoding: 8bit");
        builder.AppendLine();
        builder.AppendLine(string.IsNullOrWhiteSpace(request.HtmlBody) ? request.PlainTextBody : request.HtmlBody);

        foreach (var attachment in request.Attachments)
        {
            builder.AppendLine($"--{boundary}");
            builder.AppendLine($"Content-Type: {attachment.ContentType}; name=\"{attachment.FileName}\"");
            builder.AppendLine("Content-Transfer-Encoding: base64");
            builder.AppendLine($"Content-Disposition: attachment; filename=\"{attachment.FileName}\"");
            builder.AppendLine();
            builder.AppendLine(Convert.ToBase64String(attachment.Content, Base64FormattingOptions.InsertLineBreaks));
        }

        builder.AppendLine($"--{boundary}--");
        return Base64Url(Encoding.UTF8.GetBytes(builder.ToString()));
    }

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] DecodeBase64Url(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return [];
        }

        var padded = value.Replace('-', '+').Replace('_', '/');
        padded = padded.PadRight(padded.Length + ((4 - padded.Length % 4) % 4), '=');
        return Convert.FromBase64String(padded);
    }

    private static string TrimBody(string body) =>
        body.Length <= 500 ? body : body[..500];

    private sealed record GmailLabelsResponse(IReadOnlyList<GmailLabelDto>? Labels);

    private sealed record GmailLabelDto(string? Id, string? Name, string? Type, GmailLabelColorDto? Color);

    private sealed record GmailLabelColorDto(string? BackgroundColor);

    private sealed record GmailMessageListResponse(
        IReadOnlyList<GmailMessageReference>? Messages,
        string? NextPageToken = null);

    private sealed record GmailMessageReference(string? Id);

    private sealed record GmailRawMessageRequest(string Raw);

    private sealed record GmailDraftCreateRequest(GmailRawMessageRequest Message);

    private sealed record GmailSendResponse(string? Id);

    private sealed record GmailDraftResponse(string? Id);

    private sealed record GmailModifyRequest(IReadOnlyList<string> AddLabelIds, IReadOnlyList<string> RemoveLabelIds);

    private sealed record GmailRawMessageResponse(string? Raw);

    private sealed record GmailAttachmentResponse(string? Data);

    private sealed record GmailMessageDto(
        string? Id,
        string? ThreadId,
        IReadOnlyList<string>? LabelIds,
        string? Snippet,
        string? InternalDate,
        GmailPartDto? Payload);

    private sealed record GmailPartDto(
        string? PartId,
        string? MimeType,
        string? FileName,
        IReadOnlyList<GmailHeaderDto>? Headers,
        GmailBodyDto? Body,
        IReadOnlyList<GmailPartDto>? Parts);

    private sealed record GmailHeaderDto(string? Name, string? Value);

    private sealed record GmailBodyDto(string? AttachmentId, string? Data, long Size);

    private sealed record GmailCalendarEventResponse(string? Id);

    private sealed record GmailCalendarEventsResponse(
        IReadOnlyList<GmailCalendarEventDto>? Items,
        string? NextPageToken,
        string? NextSyncToken);

    private sealed record GmailCalendarEventDto(
        string? Id,
        string? ICalUid,
        string? Summary,
        string? Location,
        GmailCalendarDateTimeDto? Start,
        GmailCalendarDateTimeDto? End,
        GmailCalendarOrganizerDto? Organizer,
        IReadOnlyList<GmailCalendarAttendeeDto>? Attendees,
        IReadOnlyList<string>? Recurrence,
        GmailCalendarRemindersDto? Reminders,
        string? Transparency,
        string? Status);

    private sealed record GmailCalendarDateTimeDto(string? DateTime, string? Date, string? TimeZone);

    private sealed record GmailCalendarOrganizerDto(string? Email);

    private sealed record GmailCalendarAttendeeDto(string? Email);

    private sealed record GmailCalendarRemindersDto(
        bool UseDefault,
        IReadOnlyList<GmailCalendarReminderOverride>? Overrides);

    private sealed record GmailCalendarEventRequest(
        string Summary,
        string? Location,
        string? Description,
        GmailCalendarDateTime Start,
        GmailCalendarDateTime End,
        IReadOnlyList<GmailCalendarAttendee> Attendees,
        IReadOnlyList<string> Recurrence,
        GmailCalendarReminders? Reminders,
        string Transparency,
        string Visibility);

    private sealed record GmailCalendarDateTime(string DateTime, string? TimeZone);

    private sealed record GmailCalendarAttendee(string Email);

    private sealed record GmailCalendarReminders(
        bool UseDefault,
        IReadOnlyList<GmailCalendarReminderOverride> Overrides);

    private sealed record GmailCalendarReminderOverride(string Method, int Minutes);

    private sealed record GooglePeopleConnectionsResponse(
        IReadOnlyList<GooglePersonDto>? Connections,
        string? NextPageToken,
        string? NextSyncToken);

    private sealed record GooglePersonDto(
        string? ResourceName,
        GooglePersonMetadataDto? Metadata,
        IReadOnlyList<GoogleNameDto>? Names,
        IReadOnlyList<GoogleEmailDto>? EmailAddresses,
        IReadOnlyList<GoogleOrganizationDto>? Organizations,
        IReadOnlyList<GoogleBiographyDto>? Biographies,
        IReadOnlyList<GooglePhotoDto>? Photos);

    private sealed record GooglePersonRequestDto(
        string? ResourceName,
        GooglePersonRequestMetadataDto? Metadata,
        IReadOnlyList<GoogleNameRequestDto> Names,
        IReadOnlyList<GoogleEmailDto> EmailAddresses,
        IReadOnlyList<GoogleOrganizationDto> Organizations,
        IReadOnlyList<GoogleBiographyDto> Biographies);

    private sealed record GooglePersonRequestMetadataDto(IReadOnlyList<GooglePersonSourceDto> Sources);

    private sealed record GooglePersonMetadataDto(bool Deleted, IReadOnlyList<GooglePersonSourceDto>? Sources = null);

    private sealed record GooglePersonSourceDto(string? Type, string? Id, string? Etag);

    private sealed record GoogleNameDto(string? DisplayName);

    private sealed record GoogleNameRequestDto(string UnstructuredName);

    private sealed record GoogleEmailDto(string? Value);

    private sealed record GoogleOrganizationDto(string? Name);

    private sealed record GoogleBiographyDto(string? Value);

    private sealed record GooglePhotoDto(string? Url);

    [JsonSourceGenerationOptions(
        GenerationMode = JsonSourceGenerationMode.Metadata,
        PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true)]
    [JsonSerializable(typeof(GmailLabelsResponse))]
    [JsonSerializable(typeof(GmailMessageListResponse))]
    [JsonSerializable(typeof(GmailSendResponse))]
    [JsonSerializable(typeof(GmailDraftResponse))]
    [JsonSerializable(typeof(GmailCalendarEventsResponse))]
    [JsonSerializable(typeof(GooglePeopleConnectionsResponse))]
    [JsonSerializable(typeof(GmailCalendarEventResponse))]
    [JsonSerializable(typeof(GooglePersonDto))]
    [JsonSerializable(typeof(GmailMessageDto))]
    [JsonSerializable(typeof(GmailRawMessageResponse))]
    [JsonSerializable(typeof(GmailAttachmentResponse))]
    [JsonSerializable(typeof(GmailRawMessageRequest))]
    [JsonSerializable(typeof(GmailDraftCreateRequest))]
    [JsonSerializable(typeof(GmailModifyRequest))]
    [JsonSerializable(typeof(GmailCalendarEventRequest))]
    [JsonSerializable(typeof(GooglePersonRequestDto))]
    private sealed partial class GmailHttpJsonSerializerContext : JsonSerializerContext;
}
