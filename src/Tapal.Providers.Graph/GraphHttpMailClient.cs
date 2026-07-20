using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Tapal.Core.Calendar;
using Tapal.Core.Domain;

namespace Tapal.Providers.Graph;

public sealed partial class GraphHttpMailClient : IGraphMailClient, IGraphOperationReconciliationClient, IGraphOperationStateClient, IGraphPersonalInformationStateClient, IGraphContactPhotoClient, IGraphContactFolderClient
{
    private readonly HttpClient httpClient;
    private readonly Uri baseUri;

    public GraphHttpMailClient(HttpClient httpClient, Uri? baseUri = null)
    {
        this.httpClient = httpClient;
        this.baseUri = baseUri ?? new Uri("https://graph.microsoft.com/v1.0/");
    }

    public async Task<IReadOnlyList<GraphMailFolder>> ListFoldersAsync(
        GraphAccountSettings settings,
        string accessToken,
        CancellationToken cancellationToken)
    {
        var response = await SendJsonAsync<GraphCollectionResponse<GraphFolderDto>>(
            Request(HttpMethod.Get, "me/mailFolders?$top=100", accessToken),
            cancellationToken);

        return (response.Value ?? []).Select(folder => new GraphMailFolder(
            Id: folder.Id ?? string.Empty,
            DisplayName: folder.DisplayName ?? "Folder",
            Kind: FolderKind(folder.DisplayName, folder.WellKnownName),
            TotalCount: folder.TotalItemCount,
            UnreadCount: folder.UnreadItemCount,
            ParentFolderId: folder.ParentFolderId)).ToArray();
    }

    public async Task<IReadOnlyList<GraphCategory>> ListCategoriesAsync(
        GraphAccountSettings settings,
        string accessToken,
        CancellationToken cancellationToken)
    {
        var response = await SendJsonAsync<GraphCollectionResponse<GraphCategoryDto>>(
            Request(HttpMethod.Get, "me/outlook/masterCategories", accessToken),
            cancellationToken);

        return (response.Value ?? []).Select(category => new GraphCategory(
            Id: category.Id ?? category.DisplayName ?? "category",
            DisplayName: category.DisplayName ?? category.Id ?? "Category",
            Color: category.Color)).ToArray();
    }

    public async Task<IReadOnlyList<GraphMessageSummary>> ListMessagesAsync(
        GraphAccountSettings settings,
        string accessToken,
        string folderId,
        int limit,
        GraphMessageQuery? query,
        CancellationToken cancellationToken)
    {
        var select = "$select=id,parentFolderId,conversationId,from,toRecipients,ccRecipients,subject,bodyPreview,receivedDateTime,isRead,flag,hasAttachments,categories";
        var queryString = BuildMessageQueryString(select, limit, query);
        var response = await SendJsonAsync<GraphCollectionResponse<GraphMessageDto>>(
            Request(
                HttpMethod.Get,
                $"me/mailFolders/{Uri.EscapeDataString(folderId)}/messages?{queryString}",
                accessToken),
            cancellationToken);

        return (response.Value ?? []).Select(ToSummary).ToArray();
    }

    public async Task<GraphMessage?> GetMessageAsync(
        GraphAccountSettings settings,
        string accessToken,
        string messageId,
        CancellationToken cancellationToken)
    {
        var message = await SendJsonAsync<GraphMessageDto>(
            Request(
                HttpMethod.Get,
                $"me/messages/{Uri.EscapeDataString(messageId)}?$expand=attachments",
                accessToken),
            cancellationToken);
        var raw = await ReadRawMimeAsync(messageId, accessToken, cancellationToken);
        var attachments = (message.Attachments ?? []).Select(attachment => new GraphAttachment(
            attachment.Id ?? attachment.Name ?? "attachment",
            attachment.Name ?? "attachment",
            attachment.ContentType ?? "application/octet-stream",
            DecodeBase64(attachment.ContentBytes))).ToArray();

        return new GraphMessage(
            Summary: ToSummary(message),
            PlainTextBody: string.Equals(message.Body?.ContentType, "html", StringComparison.OrdinalIgnoreCase)
                ? string.Empty
                : message.Body?.Content ?? string.Empty,
            HtmlBody: string.Equals(message.Body?.ContentType, "html", StringComparison.OrdinalIgnoreCase)
                ? message.Body?.Content
                : null,
            RawMime: raw,
            Parts: attachments.Select((attachment, index) => new MimePart(
                attachment.ContentType,
                attachment.FileName,
                attachment.Content.LongLength,
                $"graph/{messageId}/attachment/{index}")).ToArray(),
            Attachments: attachments);
    }

    public async Task<GraphMessageState> GetMessageStateAsync(
        GraphAccountSettings settings,
        string accessToken,
        string messageId,
        CancellationToken cancellationToken)
    {
        using var response = await httpClient.SendAsync(
            Request(
                HttpMethod.Get,
                $"me/messages/{Uri.EscapeDataString(messageId)}?$select=id,parentFolderId,isRead,flag,categories",
                accessToken),
            cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return new GraphMessageState(
                Exists: false,
                FolderId: null,
                IsRead: false,
                IsFlagged: false,
                CategoryIds: []);
        }

        await EnsureSuccessAsync(response, cancellationToken);
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        var message = await JsonSerializer.DeserializeAsync(
                stream,
                JsonTypeInfo<GraphMessageDto>(),
                cancellationToken)
            ?? throw new InvalidOperationException("Microsoft Graph returned an empty message-state response.");
        return new GraphMessageState(
            Exists: !string.IsNullOrWhiteSpace(message.Id),
            FolderId: message.ParentFolderId,
            IsRead: message.IsRead,
            IsFlagged: string.Equals(message.Flag?.FlagStatus, "flagged", StringComparison.OrdinalIgnoreCase),
            CategoryIds: message.Categories ?? []);
    }

    public async Task<GraphSendResult> SendAsync(
        GraphAccountSettings settings,
        string accessToken,
        GraphDraftRequest request,
        CancellationToken cancellationToken)
    {
        await SendNoContentAsync(
            Request(
                HttpMethod.Post,
                "me/sendMail",
                accessToken,
                new GraphSendMailRequest(ToOutgoingMessage(request), SaveToSentItems: true)),
            cancellationToken);

        return new GraphSendResult(true, $"graph-send-{Guid.NewGuid():N}", DateTimeOffset.UtcNow);
    }

    public async Task<bool> ContainsOperationIdentityAsync(
        GraphAccountSettings settings,
        string accessToken,
        string operationIdentity,
        MessageOperationKind kind,
        CancellationToken cancellationToken)
    {
        var folder = kind == MessageOperationKind.SaveDraft ? "drafts" : "sentitems";
        var nextPath = $"me/mailFolders/{folder}/messages?$top=50&$select=id,internetMessageHeaders&$orderby=lastModifiedDateTime desc";
        for (var page = 0; page < 5 && !string.IsNullOrWhiteSpace(nextPath); page++)
        {
            var response = await SendJsonAsync<GraphCollectionResponse<GraphMessageDto>>(
                Request(HttpMethod.Get, nextPath, accessToken),
                cancellationToken);
            if ((response.Value ?? []).Any(message =>
                    (message.InternetMessageHeaders ?? []).Any(header =>
                        string.Equals(header.Name, ProviderOperationIdentity.HeaderName, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(header.Value, operationIdentity, StringComparison.Ordinal))))
            {
                return true;
            }

            nextPath = response.ODataNextLink;
        }

        return false;
    }

    public async Task<ProviderOperationFallbackMatchResult> FindFallbackMatchesAsync(
        GraphAccountSettings settings,
        string accessToken,
        ProviderOperationFallbackCriteria criteria,
        MessageOperationKind kind,
        CancellationToken cancellationToken)
    {
        const int candidateLimit = 20;
        var folder = kind == MessageOperationKind.SaveDraft ? "drafts" : "sentitems";
        var timestampProperty = kind == MessageOperationKind.SaveDraft
            ? "lastModifiedDateTime"
            : "sentDateTime";
        var windowStart = criteria.WindowStart.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
        var windowEnd = criteria.WindowEnd.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
        var filter = $"{timestampProperty} ge {windowStart} and {timestampProperty} le {windowEnd}";
        var path = $"me/mailFolders/{folder}/messages?$top={candidateLimit + 1}" +
                   $"&$select=id,lastModifiedDateTime,sentDateTime" +
                   $"&$filter={Uri.EscapeDataString(filter)}" +
                   $"&$orderby={timestampProperty}%20desc";
        var response = await SendJsonAsync<GraphCollectionResponse<GraphMessageDto>>(
            Request(HttpMethod.Get, path, accessToken),
            cancellationToken);
        var candidates = response.Value ?? [];
        if (!string.IsNullOrWhiteSpace(response.ODataNextLink) || candidates.Count > candidateLimit)
        {
            return new ProviderOperationFallbackMatchResult(0, SearchComplete: false);
        }

        var exactMatches = 0;
        foreach (var candidate in candidates)
        {
            if (string.IsNullOrWhiteSpace(candidate.Id))
            {
                continue;
            }

            var timestampText = kind == MessageOperationKind.SaveDraft
                ? candidate.LastModifiedDateTime
                : candidate.SentDateTime;
            if (!DateTimeOffset.TryParse(
                    timestampText,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal,
                    out var timestamp))
            {
                continue;
            }

            var message = await GetMessageAsync(settings, accessToken, candidate.Id, cancellationToken);
            if (message is not null &&
                ProviderOperationFallbackFingerprint.Matches(criteria, message.RawMime, timestamp))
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
        GraphAccountSettings settings,
        string accessToken,
        GraphDraftRequest request,
        CancellationToken cancellationToken)
    {
        var response = await SendJsonAsync<GraphMessageDto>(
            Request(HttpMethod.Post, "me/messages", accessToken, ToOutgoingMessage(request)),
            cancellationToken);
        return response.Id ?? string.Empty;
    }

    public async Task MoveAsync(
        GraphAccountSettings settings,
        string accessToken,
        GraphMoveOperation operation,
        CancellationToken cancellationToken)
    {
        await SendNoContentAsync(
            Request(
                HttpMethod.Post,
                $"me/messages/{Uri.EscapeDataString(operation.MessageId)}/move",
                accessToken,
                new GraphMoveRequest(operation.DestinationFolderId)),
            cancellationToken,
            messageRequired: true);
    }

    public async Task DeleteAsync(
        GraphAccountSettings settings,
        string accessToken,
        GraphDeleteOperation operation,
        CancellationToken cancellationToken)
    {
        await SendNoContentAsync(
            Request(HttpMethod.Delete, $"me/messages/{Uri.EscapeDataString(operation.MessageId)}", accessToken),
            cancellationToken,
            messageRequired: true);
    }

    public async Task SetReadAsync(
        GraphAccountSettings settings,
        string accessToken,
        GraphReadOperation operation,
        CancellationToken cancellationToken)
    {
        await SendNoContentAsync(
            Request(
                HttpMethod.Patch,
                $"me/messages/{Uri.EscapeDataString(operation.MessageId)}",
                accessToken,
                new GraphReadPatch(operation.IsRead)),
            cancellationToken,
            messageRequired: true);
    }

    public async Task SetFlagAsync(
        GraphAccountSettings settings,
        string accessToken,
        GraphFlagOperation operation,
        CancellationToken cancellationToken)
    {
        await SendNoContentAsync(
            Request(
                HttpMethod.Patch,
                $"me/messages/{Uri.EscapeDataString(operation.MessageId)}",
                accessToken,
                new GraphFlagPatch(new GraphFlagDto(operation.IsFlagged ? "flagged" : "notFlagged"))),
            cancellationToken,
            messageRequired: true);
    }

    public async Task SetCategoriesAsync(
        GraphAccountSettings settings,
        string accessToken,
        GraphCategoryUpdateOperation operation,
        CancellationToken cancellationToken)
    {
        await SendNoContentAsync(
            Request(
                HttpMethod.Patch,
                $"me/messages/{Uri.EscapeDataString(operation.MessageId)}",
                accessToken,
                new GraphCategoriesPatch(operation.Categories)),
            cancellationToken,
            messageRequired: true);
    }

    public async Task<IReadOnlyList<CalendarEvent>> ListCalendarEventsAsync(
        GraphAccountSettings settings,
        string accessToken,
        GraphPimSyncOptions options,
        CancellationToken cancellationToken)
    {
        var limit = Math.Max(1, options.MaxEvents);
        var events = new List<CalendarEvent>(Math.Min(limit, 256));
        var select = "$select=id,iCalUId,subject,start,end,location,organizer,attendees,recurrence,reminderMinutesBeforeStart,isReminderOn,showAs";
        var query = string.Join('&',
            $"startDateTime={Uri.EscapeDataString(ToProviderInstant(options.StartsAfter))}",
            $"endDateTime={Uri.EscapeDataString(ToProviderInstant(options.EndsBefore))}",
            $"$top={limit.ToString(CultureInfo.InvariantCulture)}",
            select);
        var nextPath = $"me/calendarView?{query}";

        do
        {
            var remaining = limit - events.Count;
            var response = await SendJsonAsync<GraphCollectionResponse<GraphCalendarEventDto>>(
                Request(HttpMethod.Get, nextPath, accessToken),
                cancellationToken);
            events.AddRange((response.Value ?? [])
                .Where(item => !string.IsNullOrWhiteSpace(item.Id))
                .Select(ToCalendarEvent)
                .Take(remaining));
            nextPath = response.ODataNextLink;
        }
        while (events.Count < limit && !string.IsNullOrWhiteSpace(nextPath));

        return events;
    }

    public async Task<GraphPimReadResult<CalendarEvent>> ListCalendarEventSyncResultAsync(
        GraphAccountSettings settings,
        string accessToken,
        GraphPimSyncOptions options,
        CancellationToken cancellationToken)
    {
        var limit = Math.Max(1, options.MaxEvents);
        var events = new List<CalendarEvent>(Math.Min(limit, 256));
        var deletedProviderIds = new List<string>();
        var nextPath = string.IsNullOrWhiteSpace(options.CalendarDeltaLink)
            ? $"me/calendarView/delta?startDateTime={Uri.EscapeDataString(ToProviderInstant(options.StartsAfter))}&endDateTime={Uri.EscapeDataString(ToProviderInstant(options.EndsBefore))}"
            : options.CalendarDeltaLink!;
        string? deltaLink = null;

        do
        {
            var remaining = limit - events.Count;
            var response = await SendJsonAsync<GraphCollectionResponse<GraphCalendarEventDto>>(
                Request(HttpMethod.Get, nextPath, accessToken),
                cancellationToken);
            deletedProviderIds.AddRange((response.Value ?? [])
                .Where(item => item.Removed is not null)
                .Select(item => item.Id)
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Select(id => id!));
            events.AddRange((response.Value ?? [])
                .Where(item => !string.IsNullOrWhiteSpace(item.Id))
                .Where(item => item.Removed is null)
                .Select(ToCalendarEvent)
                .Take(remaining));
            nextPath = response.ODataNextLink;
            deltaLink = response.ODataDeltaLink;
            if (string.IsNullOrWhiteSpace(nextPath))
            {
                return new GraphPimReadResult<CalendarEvent>(
                    events,
                    deltaLink,
                    string.IsNullOrWhiteSpace(deltaLink) ? null : "graph-odata-deltaLink",
                    true,
                    deletedProviderIds.Distinct(StringComparer.Ordinal).ToArray());
            }
        }
        while (events.Count < limit && !string.IsNullOrWhiteSpace(nextPath));

        return new GraphPimReadResult<CalendarEvent>(
            events,
            IsComplete: string.IsNullOrWhiteSpace(nextPath),
            DeletedProviderIds: deletedProviderIds.Distinct(StringComparer.Ordinal).ToArray());
    }

    public async Task<IReadOnlyList<Contact>> ListContactsAsync(
        GraphAccountSettings settings,
        string accessToken,
        GraphPimSyncOptions options,
        CancellationToken cancellationToken)
    {
        var limit = Math.Max(1, options.MaxContacts);
        var contacts = new List<Contact>(Math.Min(limit, 256));
        var select = "$select=id,displayName,emailAddresses,companyName,personalNotes";
        var query = string.Join('&',
            $"$top={limit.ToString(CultureInfo.InvariantCulture)}",
            select);
        var contactsPath = string.IsNullOrWhiteSpace(options.ContactFolderId)
            ? "me/contacts"
            : $"me/contactFolders/{Uri.EscapeDataString(options.ContactFolderId!)}/contacts";
        var nextPath = $"{contactsPath}?{query}";

        do
        {
            var remaining = limit - contacts.Count;
            var response = await SendJsonAsync<GraphCollectionResponse<GraphContactDto>>(
                Request(HttpMethod.Get, nextPath, accessToken),
                cancellationToken);
            contacts.AddRange((response.Value ?? [])
                .Select(ToContact)
                .Where(contact => contact.EmailAddresses.Count > 0 || !string.IsNullOrWhiteSpace(contact.DisplayName))
                .Take(remaining));
            nextPath = response.ODataNextLink;
        }
        while (contacts.Count < limit && !string.IsNullOrWhiteSpace(nextPath));

        return contacts;
    }

    public async Task<GraphPimReadResult<Contact>> ListContactSyncResultAsync(
        GraphAccountSettings settings,
        string accessToken,
        GraphPimSyncOptions options,
        CancellationToken cancellationToken)
    {
        var limit = Math.Max(1, options.MaxContacts);
        var contacts = new List<Contact>(Math.Min(limit, 256));
        var deletedProviderIds = new List<string>();
        var folderDeltaLinks = ParseContactDeltaLinks(options.ContactsDeltaLink);
        var selectedFolderId = string.IsNullOrWhiteSpace(options.ContactFolderId)
            ? null
            : options.ContactFolderId!.Trim();
        var folderDeltaPaths = selectedFolderId is not null
            ? SelectedContactFolderDeltaPaths(selectedFolderId, folderDeltaLinks)
            : folderDeltaLinks.Count == 0
                ? (await ListContactFolderDeltaStartPathsAsync(settings, accessToken, cancellationToken)).ToDictionary(
                folder => folder.FolderId,
                folder => folder.DeltaPath,
                StringComparer.Ordinal)
                : folderDeltaLinks.ToDictionary(
                    item => item.Key,
                    item => item.Value,
                    StringComparer.Ordinal);

        foreach (var (folderId, firstDeltaPath) in folderDeltaPaths)
        {
            var nextPath = firstDeltaPath;
            string? deltaLink = null;
            do
            {
                if (contacts.Count >= limit)
                {
                    return new GraphPimReadResult<Contact>(
                        contacts,
                        SerializeContactDeltaLinks(folderDeltaLinks),
                        folderDeltaLinks.Count == 0 ? null : "graph-contact-folder-deltaLinks",
                        false,
                        deletedProviderIds.Distinct(StringComparer.Ordinal).ToArray());
                }

                var remaining = limit - contacts.Count;
                var response = await SendJsonAsync<GraphCollectionResponse<GraphContactDto>>(
                    Request(HttpMethod.Get, nextPath, accessToken),
                    cancellationToken);
                deletedProviderIds.AddRange((response.Value ?? [])
                    .Where(item => item.Removed is not null)
                    .Select(item => item.Id)
                    .Where(id => !string.IsNullOrWhiteSpace(id))
                    .Select(id => id!));
                contacts.AddRange((response.Value ?? [])
                    .Where(item => item.Removed is null)
                    .Select(ToContact)
                    .Where(contact => contact.EmailAddresses.Count > 0 || !string.IsNullOrWhiteSpace(contact.DisplayName))
                    .Take(remaining));
                nextPath = response.ODataNextLink;
                deltaLink = response.ODataDeltaLink;
            }
            while (!string.IsNullOrWhiteSpace(nextPath));

            if (!string.IsNullOrWhiteSpace(deltaLink))
            {
                folderDeltaLinks[folderId] = deltaLink!;
            }
        }

        var providerCursor = SerializeContactDeltaLinks(folderDeltaLinks);
        return new GraphPimReadResult<Contact>(
            contacts,
            providerCursor,
            string.IsNullOrWhiteSpace(providerCursor) ? null : "graph-contact-folder-deltaLinks",
            true,
            deletedProviderIds.Distinct(StringComparer.Ordinal).ToArray());
    }

    public async Task<string?> UpsertCalendarEventAsync(
        GraphAccountSettings settings,
        string accessToken,
        CalendarEvent calendarEvent,
        CancellationToken cancellationToken)
    {
        var response = await SendJsonAsync<GraphCalendarEventResponse>(
            Request(HttpMethod.Post, "me/events", accessToken, ToCalendarEventRequest(calendarEvent)),
            cancellationToken);
        return response.Id;
    }

    public async Task DeleteCalendarEventAsync(
        GraphAccountSettings settings,
        string accessToken,
        string eventId,
        CancellationToken cancellationToken)
    {
        await SendNoContentAsync(
            Request(HttpMethod.Delete, $"me/events/{Uri.EscapeDataString(eventId)}", accessToken),
            cancellationToken);
    }

    public async Task<string?> UpsertContactAsync(
        GraphAccountSettings settings,
        string accessToken,
        Contact contact,
        CancellationToken cancellationToken)
    {
        var requestBody = ToGraphContactRequest(contact);
        var response = string.IsNullOrWhiteSpace(contact.ExternalUid)
            ? await SendJsonAsync<GraphContactDto>(
                Request(HttpMethod.Post, NewContactPath(settings), accessToken, requestBody),
                cancellationToken)
            : await SendJsonAsync<GraphContactDto>(
                Request(
                    HttpMethod.Patch,
                    $"me/contacts/{Uri.EscapeDataString(contact.ExternalUid!)}",
                    accessToken,
                    requestBody),
                cancellationToken);
        return response.Id;
    }

    public async Task<IReadOnlyList<GraphContactFolderInfo>> ListContactFoldersAsync(
        GraphAccountSettings settings,
        string accessToken,
        CancellationToken cancellationToken)
    {
        var folders = new List<GraphContactFolderInfo>();
        var nextPath = "me/contactFolders?$top=100&$select=id,displayName";
        do
        {
            var response = await SendJsonAsync<GraphCollectionResponse<GraphContactFolderDto>>(
                Request(HttpMethod.Get, nextPath, accessToken),
                cancellationToken);
            folders.AddRange((response.Value ?? [])
                .Where(folder => !string.IsNullOrWhiteSpace(folder.Id))
                .Select(folder => new GraphContactFolderInfo(
                    folder.Id!,
                    string.IsNullOrWhiteSpace(folder.DisplayName) ? "Contacts" : folder.DisplayName!)));
            nextPath = response.ODataNextLink;
        }
        while (!string.IsNullOrWhiteSpace(nextPath));

        return folders;
    }

    public async Task DeleteContactAsync(
        GraphAccountSettings settings,
        string accessToken,
        string contactId,
        CancellationToken cancellationToken)
    {
        await SendNoContentAsync(
            Request(HttpMethod.Delete, $"me/contacts/{Uri.EscapeDataString(contactId)}", accessToken),
            cancellationToken);
    }

    public async Task<ContactPhotoDownload> DownloadContactPhotoAsync(
        GraphAccountSettings settings,
        string accessToken,
        Contact contact,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(contact.ExternalUid))
        {
            throw new InvalidOperationException("No Microsoft Graph contact id is available for this card.");
        }

        using var response = await httpClient.SendAsync(
            Request(
                HttpMethod.Get,
                $"me/contacts/{Uri.EscapeDataString(contact.ExternalUid)}/photo/$value",
                accessToken),
            cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken);
        return new ContactPhotoDownload(
            bytes,
            response.Content.Headers.ContentType?.MediaType ?? "image/jpeg");
    }

    private async Task<byte[]> ReadRawMimeAsync(
        string messageId,
        string accessToken,
        CancellationToken cancellationToken)
    {
        using var response = await httpClient.SendAsync(
            Request(HttpMethod.Get, $"me/messages/{Uri.EscapeDataString(messageId)}/$value", accessToken),
            cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        return await response.Content.ReadAsByteArrayAsync(cancellationToken);
    }

    private static string BuildMessageQueryString(string select, int limit, GraphMessageQuery? query)
    {
        var parameters = new List<string>
        {
            select,
            $"$top={Math.Max(1, limit).ToString(CultureInfo.InvariantCulture)}"
        };

        if (!string.IsNullOrWhiteSpace(query?.Filter))
        {
            parameters.Add($"$filter={Uri.EscapeDataString(query.Filter)}");
        }

        if (!string.IsNullOrWhiteSpace(query?.Search))
        {
            parameters.Add($"$search={Uri.EscapeDataString(query.Search)}");
        }

        return string.Join('&', parameters);
    }

    private HttpRequestMessage Request(
        HttpMethod method,
        string relativePath,
        string accessToken,
        object? body = null)
    {
        var request = new HttpRequestMessage(method, new Uri(baseUri, relativePath));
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

    private async Task<T> SendJsonAsync<T>(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        using var response = await httpClient.SendAsync(request, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        var result = await JsonSerializer.DeserializeAsync(stream, JsonTypeInfo<T>(), cancellationToken);
        return result ?? throw new InvalidOperationException("Microsoft Graph returned an empty JSON response.");
    }

    private static JsonTypeInfo JsonTypeInfo(Type type) =>
        GraphHttpJsonSerializerContext.Default.GetTypeInfo(type) ??
        throw new InvalidOperationException($"No generated Microsoft Graph JSON contract exists for '{type.Name}'.");

    private static JsonTypeInfo<T> JsonTypeInfo<T>() =>
        GraphHttpJsonSerializerContext.Default.GetTypeInfo(typeof(T)) as JsonTypeInfo<T> ??
        throw new InvalidOperationException($"No generated Microsoft Graph JSON contract exists for '{typeof(T).Name}'.");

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
            throw new ProviderAuthenticationRejectedException("microsoft-graph", "Microsoft Graph");
        }

        if (messageRequired && response.StatusCode == HttpStatusCode.NotFound)
        {
            throw new ProviderMessageNotFoundException("microsoft-graph", "Microsoft Graph");
        }

        if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)
        {
            throw new GraphRateLimitException(response.Headers.RetryAfter?.Delta, TrimBody(body));
        }

        throw new InvalidOperationException($"Microsoft Graph returned {(int)response.StatusCode} {response.ReasonPhrase}: {TrimBody(body)}");
    }

    private static GraphMessageSummary ToSummary(GraphMessageDto message) =>
        new(
            Id: message.Id ?? string.Empty,
            FolderId: message.ParentFolderId ?? string.Empty,
            ConversationId: message.ConversationId,
            From: message.From?.EmailAddress?.Address ?? string.Empty,
            To: (message.ToRecipients ?? []).Select(recipient => recipient.EmailAddress?.Address ?? string.Empty)
                .Where(address => !string.IsNullOrWhiteSpace(address))
                .ToArray(),
            Cc: (message.CcRecipients ?? []).Select(recipient => recipient.EmailAddress?.Address ?? string.Empty)
                .Where(address => !string.IsNullOrWhiteSpace(address))
                .ToArray(),
            Subject: message.Subject ?? string.Empty,
            BodyPreview: message.BodyPreview ?? string.Empty,
            Date: DateTimeOffset.TryParse(message.ReceivedDateTime, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)
                ? parsed
                : DateTimeOffset.UtcNow,
            IsRead: message.IsRead,
            IsFlagged: string.Equals(message.Flag?.FlagStatus, "flagged", StringComparison.OrdinalIgnoreCase),
            HasAttachments: message.HasAttachments,
            CategoryIds: message.Categories ?? []);

    private static GraphOutgoingMessage ToOutgoingMessage(GraphDraftRequest request) =>
        new(
            Subject: request.Subject,
            Body: new GraphBodyDto(string.IsNullOrWhiteSpace(request.HtmlBody) ? "text" : "html", string.IsNullOrWhiteSpace(request.HtmlBody) ? request.PlainTextBody : request.HtmlBody),
            ToRecipients: request.To.Select(ToRecipient).ToArray(),
            CcRecipients: request.Cc.Select(ToRecipient).ToArray(),
            BccRecipients: request.Bcc.Select(ToRecipient).ToArray(),
            Attachments: request.Attachments.Select(attachment => new GraphOutgoingAttachment(
                attachment.FileName,
                attachment.ContentType,
                Convert.ToBase64String(attachment.Content))).ToArray(),
            InternetMessageHeaders: string.IsNullOrWhiteSpace(request.ClientOperationId)
                ? []
                : [new GraphInternetMessageHeader(ProviderOperationIdentity.HeaderName, request.ClientOperationId)]);

    private static GraphRecipientDto ToRecipient(string address) =>
        new(new GraphEmailAddressDto(null, address));

    private static GraphCalendarEventRequest ToCalendarEventRequest(CalendarEvent calendarEvent)
    {
        var reminderOffsets = CalendarReminderOffsets(calendarEvent);
        return new GraphCalendarEventRequest(
            Subject: calendarEvent.Summary,
            Body: new GraphBodyDto("text", string.Empty),
            Start: ToGraphDateTime(calendarEvent.StartsAt, calendarEvent.TimeZoneId),
            End: ToGraphDateTime(calendarEvent.EndsAt, calendarEvent.TimeZoneId),
            Location: string.IsNullOrWhiteSpace(calendarEvent.Location)
                ? null
                : new GraphCalendarLocation(calendarEvent.Location.Trim()),
            Attendees: calendarEvent.AttendeeEmails
                .Where(email => !string.IsNullOrWhiteSpace(email))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(email => new GraphCalendarAttendee(new GraphEmailAddressDto(null, email.Trim()), "required"))
                .ToArray(),
            IsReminderOn: reminderOffsets.Count > 0,
            ReminderMinutesBeforeStart: reminderOffsets.Count == 0 ? null : reminderOffsets[0],
            ShowAs: GraphShowAs(calendarEvent.AvailabilityStatus),
            Recurrence: GraphRecurrence(calendarEvent),
            TransactionId: SafeGraphTransactionId(calendarEvent.ExternalUid ?? calendarEvent.Id));
    }

    private static CalendarEvent ToCalendarEvent(GraphCalendarEventDto item)
    {
        var startsAt = ParseGraphDateTime(item.Start);
        var endsAt = ParseGraphDateTime(item.End);
        var reminderOffsets = item.IsReminderOn && item.ReminderMinutesBeforeStart is not null
            ? new[] { Math.Max(0, item.ReminderMinutesBeforeStart.Value) }
            : [];
        var timeZoneId = string.IsNullOrWhiteSpace(item.Start?.TimeZone)
            ? item.End?.TimeZone
            : CalendarTimeZoneIds.Normalize(item.Start.TimeZone);
        return new CalendarEvent(
            Id: item.Id ?? Guid.NewGuid().ToString("N"),
            ExternalUid: item.Id,
            Summary: string.IsNullOrWhiteSpace(item.Subject) ? "(No title)" : item.Subject!,
            StartsAt: startsAt,
            EndsAt: endsAt == default ? startsAt : endsAt,
            Location: item.Location?.DisplayName,
            OrganizerEmail: item.Organizer?.EmailAddress?.Address,
            AttendeeEmails: (item.Attendees ?? [])
                .Select(attendee => attendee.EmailAddress?.Address)
                .Where(email => !string.IsNullOrWhiteSpace(email))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray()!,
            RecurrenceRule: ToRecurrenceRule(item.Recurrence),
            ReminderMinutesBefore: reminderOffsets.Length == 0 ? null : reminderOffsets[0],
            TimeZoneId: string.IsNullOrWhiteSpace(timeZoneId) ? null : timeZoneId,
            AvailabilityStatus: AvailabilityFromGraph(item.ShowAs),
            ReminderOffsetsMinutesBefore: reminderOffsets);
    }

    private static Contact ToContact(GraphContactDto item)
    {
        var emails = (item.EmailAddresses ?? [])
            .Select(email => email.Address?.Trim())
            .Where(address => !string.IsNullOrWhiteSpace(address))
            .Select(address => address!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var displayName = string.IsNullOrWhiteSpace(item.DisplayName)
            ? emails.FirstOrDefault() ?? "(No name)"
            : item.DisplayName!.Trim();
        return new Contact(
            Id: string.IsNullOrWhiteSpace(item.Id)
                ? emails.FirstOrDefault() ?? Guid.NewGuid().ToString("N")
                : item.Id!,
            DisplayName: displayName,
            EmailAddresses: emails,
            Organization: string.IsNullOrWhiteSpace(item.CompanyName) ? null : item.CompanyName!.Trim(),
            Notes: string.IsNullOrWhiteSpace(item.PersonalNotes) ? null : item.PersonalNotes!.Trim(),
            ExternalUid: string.IsNullOrWhiteSpace(item.Id) ? null : item.Id);
    }

    private static GraphContactRequest ToGraphContactRequest(Contact contact)
    {
        var displayName = string.IsNullOrWhiteSpace(contact.DisplayName)
            ? contact.EmailAddresses.FirstOrDefault() ?? string.Empty
            : contact.DisplayName.Trim();
        return new GraphContactRequest(
            GivenName: displayName,
            EmailAddresses: contact.EmailAddresses
                .Select(email => email.Trim())
                .Where(email => !string.IsNullOrWhiteSpace(email))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(email => new GraphEmailAddressDto(displayName, email))
                .ToArray(),
            CompanyName: string.IsNullOrWhiteSpace(contact.Organization) ? null : contact.Organization.Trim(),
            PersonalNotes: string.IsNullOrWhiteSpace(contact.Notes) ? null : contact.Notes.Trim());
    }

    private static GraphDateTimeTimeZone ToGraphDateTime(DateTimeOffset value, string? timeZoneId)
    {
        if (!string.IsNullOrWhiteSpace(timeZoneId) &&
            CalendarTimeZoneIds.TryFind(timeZoneId, out var timeZone, out var normalizedTimeZoneId))
        {
            var localTime = TimeZoneInfo.ConvertTime(value, timeZone).DateTime;
            return new GraphDateTimeTimeZone($"{localTime:yyyy-MM-dd'T'HH:mm:ss}", ToGraphTimeZoneId(normalizedTimeZoneId));
        }

        return new GraphDateTimeTimeZone(
            value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture),
            "UTC");
    }

    private static DateTimeOffset ParseGraphDateTime(GraphDateTimeTimeZone? value)
    {
        if (string.IsNullOrWhiteSpace(value?.DateTime))
        {
            return default;
        }

        if (!string.IsNullOrWhiteSpace(value.TimeZone) &&
            CalendarTimeZoneIds.TryFind(value.TimeZone, out var timeZone) &&
            DateTime.TryParse(value.DateTime, CultureInfo.InvariantCulture, DateTimeStyles.None, out var localTime))
        {
            var unspecified = DateTime.SpecifyKind(localTime, DateTimeKind.Unspecified);
            return new DateTimeOffset(unspecified, timeZone.GetUtcOffset(unspecified)).ToUniversalTime();
        }

        return DateTimeOffset.TryParse(value.DateTime, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)
            ? parsed.ToUniversalTime()
            : default;
    }

    private static string ToGraphTimeZoneId(string normalizedTimeZoneId) =>
        normalizedTimeZoneId switch
        {
            "America/New_York" => "Eastern Standard Time",
            "America/Chicago" => "Central Standard Time",
            "America/Denver" => "Mountain Standard Time",
            "America/Los_Angeles" => "Pacific Standard Time",
            "Asia/Kolkata" => "India Standard Time",
            "UTC" => "UTC",
            _ => normalizedTimeZoneId
        };

    private static string GraphShowAs(string? availabilityStatus) =>
        availabilityStatus?.Trim().ToLowerInvariant() switch
        {
            "free" => "free",
            "tentative" => "tentative",
            "outofoffice" => "oof",
            _ => "busy"
        };

    private static string AvailabilityFromGraph(string? showAs) =>
        showAs?.Trim().ToLowerInvariant() switch
        {
            "free" => "Free",
            "tentative" => "Tentative",
            "oof" or "workingelsewhere" => "OutOfOffice",
            _ => "Busy"
        };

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

    private static GraphCalendarRecurrence? GraphRecurrence(CalendarEvent calendarEvent)
    {
        if (string.IsNullOrWhiteSpace(calendarEvent.RecurrenceRule))
        {
            return null;
        }

        var rule = calendarEvent.RecurrenceRule
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(part => part.Split('=', 2, StringSplitOptions.TrimEntries))
            .Where(parts => parts.Length == 2)
            .ToDictionary(parts => parts[0].ToUpperInvariant(), parts => parts[1].ToUpperInvariant(), StringComparer.OrdinalIgnoreCase);
        if (!rule.TryGetValue("FREQ", out var frequency))
        {
            return null;
        }

        var interval = PositiveInteger(rule.GetValueOrDefault("INTERVAL"), 1);
        var pattern = frequency switch
        {
            "DAILY" => new GraphRecurrencePattern("daily", interval, null, null, null),
            "WEEKLY" => new GraphRecurrencePattern("weekly", interval, GraphDaysOfWeek(rule.GetValueOrDefault("BYDAY"), calendarEvent.StartsAt.DayOfWeek), null, null),
            "MONTHLY" => new GraphRecurrencePattern("absoluteMonthly", interval, null, calendarEvent.StartsAt.Day, null),
            _ => null
        };
        if (pattern is null)
        {
            return null;
        }

        var startDate = calendarEvent.StartsAt.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        if (rule.TryGetValue("COUNT", out var count) &&
            int.TryParse(count, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedCount) &&
            parsedCount > 0)
        {
            return new GraphCalendarRecurrence(
                pattern,
                new GraphRecurrenceRange("numbered", startDate, null, parsedCount, null));
        }

        if (rule.TryGetValue("UNTIL", out var until) &&
            TryParseRecurrenceUntil(until, out var endDate))
        {
            return new GraphCalendarRecurrence(
                pattern,
                new GraphRecurrenceRange("endDate", startDate, endDate, null, null));
        }

        return new GraphCalendarRecurrence(
            pattern,
            new GraphRecurrenceRange("noEnd", startDate, null, null, null));
    }

    private static string? ToRecurrenceRule(GraphCalendarRecurrence? recurrence)
    {
        if (recurrence?.Pattern is null)
        {
            return null;
        }

        var parts = new List<string>();
        switch (recurrence.Pattern.Type?.Trim().ToLowerInvariant())
        {
            case "daily":
                parts.Add("FREQ=DAILY");
                break;
            case "weekly":
                parts.Add("FREQ=WEEKLY");
                if (recurrence.Pattern.DaysOfWeek is { Count: > 0 })
                {
                    parts.Add($"BYDAY={string.Join(',', recurrence.Pattern.DaysOfWeek.Select(ToIcsDayOfWeek))}");
                }
                break;
            case "absolutemonthly":
                parts.Add("FREQ=MONTHLY");
                if (recurrence.Pattern.DayOfMonth is > 0)
                {
                    parts.Add($"BYMONTHDAY={recurrence.Pattern.DayOfMonth.Value.ToString(CultureInfo.InvariantCulture)}");
                }
                break;
            default:
                return null;
        }

        if (recurrence.Pattern.Interval > 1)
        {
            parts.Add($"INTERVAL={recurrence.Pattern.Interval.ToString(CultureInfo.InvariantCulture)}");
        }

        var range = recurrence.Range;
        if (range is not null &&
            string.Equals(range.Type, "numbered", StringComparison.OrdinalIgnoreCase) &&
            range.NumberOfOccurrences is > 0)
        {
            parts.Add($"COUNT={range.NumberOfOccurrences.Value.ToString(CultureInfo.InvariantCulture)}");
        }
        else if (range is not null &&
            string.Equals(range.Type, "endDate", StringComparison.OrdinalIgnoreCase) &&
            DateTime.TryParse(range.EndDate, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var endDate))
        {
            parts.Add($"UNTIL={endDate:yyyyMMdd}");
        }

        return string.Join(';', parts);
    }

    private static string ToIcsDayOfWeek(string graphDay) =>
        graphDay.Trim().ToLowerInvariant() switch
        {
            "monday" => "MO",
            "tuesday" => "TU",
            "wednesday" => "WE",
            "thursday" => "TH",
            "friday" => "FR",
            "saturday" => "SA",
            _ => "SU"
        };

    private static string ToProviderInstant(DateTimeOffset value) =>
        value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    private static string NewContactPath(GraphAccountSettings settings) =>
        string.IsNullOrWhiteSpace(settings.ContactFolderId)
            ? "me/contacts"
            : $"me/contactFolders/{Uri.EscapeDataString(settings.ContactFolderId!)}/contacts";

    private static GraphContactFolderDeltaStartPath ContactFolderDeltaStartPath(string folderId) =>
        new(
            folderId,
            $"me/contactFolders/{Uri.EscapeDataString(folderId)}/contacts/delta?$select=id,displayName,emailAddresses,companyName,personalNotes");

    private static Dictionary<string, string> SelectedContactFolderDeltaPaths(
        string selectedFolderId,
        IReadOnlyDictionary<string, string> folderDeltaLinks)
    {
        if (folderDeltaLinks.TryGetValue(selectedFolderId, out var deltaLink) &&
            !string.IsNullOrWhiteSpace(deltaLink))
        {
            return new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [selectedFolderId] = deltaLink
            };
        }

        var startPath = ContactFolderDeltaStartPath(selectedFolderId);
        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [startPath.FolderId] = startPath.DeltaPath
        };
    }

    private async Task<IReadOnlyList<GraphContactFolderDeltaStartPath>> ListContactFolderDeltaStartPathsAsync(
        GraphAccountSettings settings,
        string accessToken,
        CancellationToken cancellationToken)
    {
        var folders = await ListContactFoldersAsync(settings, accessToken, cancellationToken);
        return folders
            .Select(folder => ContactFolderDeltaStartPath(folder.Id))
            .ToArray();
    }

    private static Dictionary<string, string> ParseContactDeltaLinks(string? providerState)
    {
        if (string.IsNullOrWhiteSpace(providerState))
        {
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }

        try
        {
            var state = JsonSerializer.Deserialize(providerState, JsonTypeInfo<GraphContactDeltaCursorState>());
            return (state?.Folders ?? [])
                .Where(item => !string.IsNullOrWhiteSpace(item.Key) && !string.IsNullOrWhiteSpace(item.Value))
                .ToDictionary(item => item.Key, item => item.Value, StringComparer.Ordinal);
        }
        catch (JsonException)
        {
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }
    }

    private static string? SerializeContactDeltaLinks(IReadOnlyDictionary<string, string> links)
    {
        var folders = links
            .Where(item => !string.IsNullOrWhiteSpace(item.Key) && !string.IsNullOrWhiteSpace(item.Value))
            .ToDictionary(item => item.Key, item => item.Value, StringComparer.Ordinal);
        return folders.Count == 0
            ? null
            : JsonSerializer.Serialize(
                new GraphContactDeltaCursorState(folders),
                JsonTypeInfo<GraphContactDeltaCursorState>());
    }

    private static int PositiveInteger(string? value, int defaultValue) =>
        int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed > 0
            ? parsed
            : defaultValue;

    private static IReadOnlyList<string> GraphDaysOfWeek(string? byDay, DayOfWeek fallback)
    {
        var days = string.IsNullOrWhiteSpace(byDay)
            ? [fallback]
            : byDay.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(part => part.Length > 2 ? part[^2..] : part)
                .Select(ParseDayOfWeek)
                .Where(day => day is not null)
                .Select(day => day!.Value)
                .Distinct()
                .ToArray();
        return days.Select(GraphDayOfWeek).ToArray();
    }

    private static DayOfWeek? ParseDayOfWeek(string value) =>
        value.ToUpperInvariant() switch
        {
            "SU" => DayOfWeek.Sunday,
            "MO" => DayOfWeek.Monday,
            "TU" => DayOfWeek.Tuesday,
            "WE" => DayOfWeek.Wednesday,
            "TH" => DayOfWeek.Thursday,
            "FR" => DayOfWeek.Friday,
            "SA" => DayOfWeek.Saturday,
            _ => null
        };

    private static string GraphDayOfWeek(DayOfWeek day) =>
        day switch
        {
            DayOfWeek.Monday => "monday",
            DayOfWeek.Tuesday => "tuesday",
            DayOfWeek.Wednesday => "wednesday",
            DayOfWeek.Thursday => "thursday",
            DayOfWeek.Friday => "friday",
            DayOfWeek.Saturday => "saturday",
            _ => "sunday"
        };

    private static bool TryParseRecurrenceUntil(string value, out string endDate)
    {
        if (DateTimeOffset.TryParseExact(
                value,
                ["yyyyMMdd'T'HHmmss'Z'", "yyyyMMdd'T'HHmmss", "yyyyMMdd"],
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var parsed))
        {
            endDate = parsed.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            return true;
        }

        endDate = string.Empty;
        return false;
    }

    private static string SafeGraphTransactionId(string value)
    {
        var sanitized = new string(value
            .Where(character => char.IsLetterOrDigit(character) || character is '-' or '_')
            .Take(120)
            .ToArray());
        return string.IsNullOrWhiteSpace(sanitized)
            ? $"tapal-{Guid.NewGuid():N}"
            : sanitized;
    }

    private static WellKnownFolder FolderKind(string? displayName, string? wellKnownName)
    {
        var value = (wellKnownName ?? displayName ?? string.Empty).ToLowerInvariant();
        return value switch
        {
            "inbox" => WellKnownFolder.Inbox,
            "sentitems" or "sent items" or "sent" => WellKnownFolder.Sent,
            "drafts" => WellKnownFolder.Drafts,
            "deleteditems" or "deleted items" or "trash" => WellKnownFolder.Trash,
            "junkemail" or "junk email" or "spam" => WellKnownFolder.Junk,
            "archive" => WellKnownFolder.Archive,
            _ => WellKnownFolder.Custom
        };
    }

    private static byte[] DecodeBase64(string? value) =>
        string.IsNullOrWhiteSpace(value) ? [] : Convert.FromBase64String(value);

    private static string TrimBody(string body) =>
        body.Length <= 500 ? body : body[..500];

    private sealed record GraphCollectionResponse<T>(IReadOnlyList<T>? Value)
    {
        [JsonPropertyName("@odata.nextLink")]
        public string? ODataNextLink { get; init; }

        [JsonPropertyName("@odata.deltaLink")]
        public string? ODataDeltaLink { get; init; }
    }

    private sealed record GraphFolderDto(
        string? Id,
        string? DisplayName,
        string? WellKnownName,
        string? ParentFolderId,
        long TotalItemCount,
        long UnreadItemCount);

    private sealed record GraphCategoryDto(string? Id, string? DisplayName, string? Color);

    private sealed record GraphContactFolderDto(string? Id, string? DisplayName);

    private sealed record GraphContactFolderDeltaStartPath(string FolderId, string DeltaPath);

    private sealed record GraphContactDeltaCursorState(
        [property: JsonPropertyName("Folders")] Dictionary<string, string>? Folders);

    private sealed record GraphContactDto(
        string? Id,
        string? DisplayName,
        IReadOnlyList<GraphEmailAddressDto>? EmailAddresses,
        string? CompanyName,
        string? PersonalNotes,
        [property: JsonPropertyName("@removed")] GraphRemovedDto? Removed);

    private sealed record GraphContactRequest(
        string GivenName,
        IReadOnlyList<GraphEmailAddressDto> EmailAddresses,
        string? CompanyName,
        string? PersonalNotes);

    private sealed record GraphMessageDto(
        string? Id,
        string? ParentFolderId,
        string? ConversationId,
        GraphRecipientDto? From,
        IReadOnlyList<GraphRecipientDto>? ToRecipients,
        IReadOnlyList<GraphRecipientDto>? CcRecipients,
        string? Subject,
        string? BodyPreview,
        string? ReceivedDateTime,
        string? SentDateTime,
        string? LastModifiedDateTime,
        bool IsRead,
        GraphFlagDto? Flag,
        bool HasAttachments,
        IReadOnlyList<string>? Categories,
        GraphBodyDto? Body,
        IReadOnlyList<GraphAttachmentDto>? Attachments,
        IReadOnlyList<GraphInternetMessageHeader>? InternetMessageHeaders);

    private sealed record GraphRecipientDto(GraphEmailAddressDto? EmailAddress);

    private sealed record GraphEmailAddressDto(string? Name, string? Address);

    private sealed record GraphFlagDto(string? FlagStatus);

    private sealed record GraphBodyDto(string? ContentType, string? Content);

    private sealed record GraphAttachmentDto(string? Id, string? Name, string? ContentType, string? ContentBytes);

    private sealed record GraphSendMailRequest(GraphOutgoingMessage Message, bool SaveToSentItems);

    private sealed record GraphOutgoingMessage(
        string Subject,
        GraphBodyDto Body,
        IReadOnlyList<GraphRecipientDto> ToRecipients,
        IReadOnlyList<GraphRecipientDto> CcRecipients,
        IReadOnlyList<GraphRecipientDto> BccRecipients,
        IReadOnlyList<GraphOutgoingAttachment> Attachments,
        IReadOnlyList<GraphInternetMessageHeader> InternetMessageHeaders);

    private sealed record GraphInternetMessageHeader(string Name, string Value);

    private sealed record GraphOutgoingAttachment(
        string Name,
        string ContentType,
        string ContentBytes)
    {
        [JsonPropertyName("@odata.type")]
        public string ODataType { get; init; } = "#microsoft.graph.fileAttachment";
    }

    private sealed record GraphMoveRequest(string DestinationId);

    private sealed record GraphReadPatch(bool IsRead);

    private sealed record GraphFlagPatch(GraphFlagDto Flag);

    private sealed record GraphCategoriesPatch(IReadOnlyList<string> Categories);

    private sealed record GraphCalendarEventResponse(string? Id);

    private sealed record GraphCalendarEventDto(
        string? Id,
        string? ICalUId,
        string? Subject,
        GraphDateTimeTimeZone? Start,
        GraphDateTimeTimeZone? End,
        GraphCalendarLocation? Location,
        GraphCalendarAttendee? Organizer,
        IReadOnlyList<GraphCalendarAttendee>? Attendees,
        bool IsReminderOn,
        int? ReminderMinutesBeforeStart,
        string? ShowAs,
        GraphCalendarRecurrence? Recurrence,
        [property: JsonPropertyName("@removed")] GraphRemovedDto? Removed);

    private sealed record GraphRemovedDto(string? Reason);

    private sealed record GraphCalendarEventRequest(
        string Subject,
        GraphBodyDto Body,
        GraphDateTimeTimeZone Start,
        GraphDateTimeTimeZone End,
        GraphCalendarLocation? Location,
        IReadOnlyList<GraphCalendarAttendee> Attendees,
        bool IsReminderOn,
        int? ReminderMinutesBeforeStart,
        string ShowAs,
        GraphCalendarRecurrence? Recurrence,
        string TransactionId);

    private sealed record GraphDateTimeTimeZone(string DateTime, string TimeZone);

    private sealed record GraphCalendarLocation(string DisplayName);

    private sealed record GraphCalendarAttendee(GraphEmailAddressDto EmailAddress, string Type);

    private sealed record GraphCalendarRecurrence(
        GraphRecurrencePattern Pattern,
        GraphRecurrenceRange Range);

    private sealed record GraphRecurrencePattern(
        string Type,
        int Interval,
        IReadOnlyList<string>? DaysOfWeek,
        int? DayOfMonth,
        string? FirstDayOfWeek);

    private sealed record GraphRecurrenceRange(
        string Type,
        string StartDate,
        string? EndDate,
        int? NumberOfOccurrences,
        string? RecurrenceTimeZone);

    [JsonSourceGenerationOptions(
        GenerationMode = JsonSourceGenerationMode.Metadata,
        PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true)]
    [JsonSerializable(typeof(GraphCollectionResponse<GraphFolderDto>))]
    [JsonSerializable(typeof(GraphCollectionResponse<GraphCategoryDto>))]
    [JsonSerializable(typeof(GraphCollectionResponse<GraphMessageDto>))]
    [JsonSerializable(typeof(GraphCollectionResponse<GraphCalendarEventDto>))]
    [JsonSerializable(typeof(GraphCollectionResponse<GraphContactDto>))]
    [JsonSerializable(typeof(GraphCollectionResponse<GraphContactFolderDto>))]
    [JsonSerializable(typeof(GraphMessageDto))]
    [JsonSerializable(typeof(GraphCalendarEventResponse))]
    [JsonSerializable(typeof(GraphContactDto))]
    [JsonSerializable(typeof(GraphSendMailRequest))]
    [JsonSerializable(typeof(GraphOutgoingMessage))]
    [JsonSerializable(typeof(GraphMoveRequest))]
    [JsonSerializable(typeof(GraphReadPatch))]
    [JsonSerializable(typeof(GraphFlagPatch))]
    [JsonSerializable(typeof(GraphCategoriesPatch))]
    [JsonSerializable(typeof(GraphCalendarEventRequest))]
    [JsonSerializable(typeof(GraphContactRequest))]
    [JsonSerializable(typeof(GraphContactDeltaCursorState))]
    private sealed partial class GraphHttpJsonSerializerContext : JsonSerializerContext;
}
